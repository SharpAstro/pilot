using System.Collections.Immutable;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>One promise of CI jobs: a run of this commit on this branch is about to start and will take its jobs.</summary>
public sealed record CiReservation(string Repo, string Branch, string Head, int Jobs, DateTimeOffset At, string By);

/// <summary>
/// The reservations the keeper holds (PIL987), in memory: a push that is about to start CI asks for its jobs here first, so two nodes cannot
/// both fill the room they each saw free. Judging and making a reservation is one step under one writer. A reservation goes once its run shows in
/// the count, or after <see cref="CiCapacity.ReservationFor"/>.
/// </summary>
public sealed class CiReservations(CiCountReader reader, TimeProvider time, Func<int> share)
{
    /// <summary>The clock the reservations run on, which the keeper's own bounds share.</summary>
    internal TimeProvider Time => time;

    private readonly SemaphoreSlim _writer = new(1, 1);
    private ImmutableArray<CiReservation> _held = [];

    /// <summary>What is held now, as last written (the status line's; it makes no read). Expired ones are still in it until the next ask.</summary>
    public ImmutableArray<CiReservation> Held => _held;

    /// <summary>The jobs held now that have not run out.</summary>
    public int ReservedJobs => Live(_held, time.GetUtcNow()).Sum(r => r.Jobs);

    private static IEnumerable<CiReservation> Live(ImmutableArray<CiReservation> held, DateTimeOffset now) =>
        held.Where(r => now - r.At < CiCapacity.ReservationFor && now >= r.At);

    /// <summary>
    /// Judges <paramref name="jobs"/> against a fresh count and, when they fit, reserves them for <paramref name="head"/> on <paramref name="branch"/> of
    /// <paramref name="repo"/> (<c>owner/name</c>), as <paramref name="by"/>. One step: a second ask meets the first one's reservation. Asking again
    /// for the same commit replaces its reservation, it does not add a second.
    /// </summary>
    public async Task<CiCapacity.Verdict> ReserveAsync(string repo, string branch, string head, int jobs, string by, CancellationToken cancellationToken)
    {
        var owner = repo.Split('/')[0];
        await _writer.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var count = await reader.CountAsync(owner, cancellationToken).ConfigureAwait(false);
            var now = time.GetUtcNow();
            var kept = Live(_held, now).Where(r => count is null || !Shows(count, r)).ToImmutableArray();
            var others = kept.Where(r => !Same(r, repo, branch, head)).ToImmutableArray();
            var verdict = CiCapacity.Judge(jobs, count, now, share(), others.Sum(r => r.Jobs));
            _held = verdict.Fits ? others.Add(new CiReservation(repo, branch, head, jobs, now, by)) : kept;
            return verdict;
        }
        finally
        {
            _writer.Release();
        }
    }

    private static bool Same(CiReservation r, string repo, string branch, string head) =>
        string.Equals(r.Repo, repo, StringComparison.OrdinalIgnoreCase) && r.Branch == branch && r.Head == head;

    // Its run shows in the count: the count counts those jobs now.
    private static bool Shows(CiCapacity.Count count, CiReservation r) =>
        count.Runs.Any(run => string.Equals(run.Repo, r.Repo, StringComparison.OrdinalIgnoreCase) && run.Branch == r.Branch && run.Head == r.Head);
}

/// <summary>
/// Who keeps the reservations (PIL987): the node with the lowest name that answers, of this one and the machines of its fleet (<see cref="IFleetPeer.InFleet"/>), the next one when that node is away. This node asks the
/// keeper, locally or by <see cref="Verbs.CiReserve"/>; a peer that does not know the verb is no keeper, and a node that cannot ask the keeper gets a
/// no that says so, never a yes it could not check.
/// </summary>
public sealed class CiKeeper(string self, CiReservations local, Func<IFleet?> fleet)
{
    /// <summary>What a keeper's refusal starts with, so a refusal is told from a node that does not know the verb.</summary>
    public const string Marker = "ci-keeper: ";

    /// <summary>
    /// How long a peer that refused without the <see cref="Marker"/> is passed over. An older node refuses so for good, but so does a peer whose handler
    /// threw or that has this node in no fleet of its own; those come back, so the passing over ends and the peer is asked again.
    /// </summary>
    public static readonly TimeSpan PassedOverFor = TimeSpan.FromMinutes(30);

    // The peers passed over, and when: one is asked again once PassedOverFor has gone by.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> _noVerb = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The name of the keeper now, as this node sees it: the lowest of itself and the machines of its fleet that are not passed over for a refusal without the marker.</summary>
    public string KeeperName() => Candidates().Select(c => c.Name).First();

    private bool PassedOver(string name) => _noVerb.TryGetValue(name, out var since) && local.Time.GetUtcNow() - since < PassedOverFor;

    private IEnumerable<(string Name, IFleetPeer? Peer)> Candidates() =>
        (fleet()?.Peers() ?? []).Where(p => p.InFleet && !PassedOver(p.Name)).Select(p => (p.Name, (IFleetPeer?)p))
            .Append((self, null)).OrderBy(c => c.Item1, StringComparer.OrdinalIgnoreCase);

    /// <summary>Asks the keeper to reserve <paramref name="jobs"/>; its verdict, or a no that says the keeper could not be asked.</summary>
    public async Task<CiCapacity.Verdict> ReserveAsync(string repo, string branch, string head, int jobs, CancellationToken cancellationToken)
    {
        foreach (var (name, peer) in Candidates())
        {
            if (peer is null)
            {
                return await local.ReserveAsync(repo, branch, head, jobs, self, cancellationToken).ConfigureAwait(false);
            }
            PeerOutcome outcome;
            try
            {
                // PeerCommands scopes a minted id to the keeper and asks again once by it when the answer is late.
                outcome = await PeerCommands.SendAsync(peer, new CommandRequest
                {
                    Verb = Verbs.CiReserve, Target = Verbs.NodeTarget, Who = self,
                    Args = [repo, branch, head, jobs.ToString(System.Globalization.CultureInfo.InvariantCulture)],
                }, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (FleetAdmission.Unreachable(ex) && !cancellationToken.IsCancellationRequested)
            {
                return new CiCapacity.Verdict(false, $"CI keeper {name} could not be asked");
            }
            switch (outcome)
            {
                case PeerOutcome.NotConnected { Away: true }:
                    // Away: the next node keeps them.
                    continue;
                case PeerOutcome.NotConnected:
                    return new CiCapacity.Verdict(false, $"CI keeper {name} could not be asked");
                case PeerOutcome.Silent silent:
                    return new CiCapacity.Verdict(false, $"CI keeper {name} took the reservation and has not answered{PeerCommands.Within(silent.Waited)}");
            }
            var result = ((PeerOutcome.Answered)outcome).Result;
            if (result.Ok)
            {
                return new CiCapacity.Verdict(true, result.Way ?? "");
            }
            if (result.Error is { } error && error.StartsWith(Marker, StringComparison.Ordinal))
            {
                return new CiCapacity.Verdict(false, error[Marker.Length..]);
            }
            // It answered but not as a keeper (an older node, a handler that threw, one that has this node in no fleet): passed over for a while, the next one is asked.
            _noVerb[name] = local.Time.GetUtcNow();
        }
        return new CiCapacity.Verdict(false, "CI has no keeper");
    }

    /// <summary>A machine of the fleet asks this node, as keeper, for a reservation (<see cref="Verbs.CiReserve"/>): the arguments are the repo, the branch, the head and the jobs.</summary>
    public async Task<CommandResult> HandleAsync(CommandRequest command, Func<string?, string?, CommandResult> complete, CancellationToken cancellationToken)
    {
        var args = command.Args ?? [];
        if (args.Length < 4 || !int.TryParse(args[3], out var jobs) || jobs < 1)
        {
            return complete($"{Marker}{Verbs.CiReserve} takes the repo, the branch, the head and the jobs", null);
        }
        var verdict = await local.ReserveAsync(args[0], args[1], args[2], jobs, command.Who ?? "a peer", cancellationToken).ConfigureAwait(false);
        return verdict.Fits ? complete(null, verdict.Words) : complete(Marker + verdict.Words, null);
    }
}
