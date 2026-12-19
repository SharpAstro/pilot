using System.Globalization;
using Microsoft.Extensions.Hosting;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// Which peers have stopped answering (PIL1312). Per peer name: since when it has failed, with no answer between. A peer failing for longer
/// than <c>stale-unreachable-hours</c> is away: every call on it is skipped at once, with no network attempt (<see cref="PresenceFleet"/>), until
/// <see cref="PeerProbe"/> gets an answer. The node says so once when a peer goes away and once when it answers again, never on every read.
/// </summary>
/// <param name="time">The clock the bound runs on.</param>
/// <param name="bound">How long a peer may fail before it is away; read at each ask, so a changed setting counts at once. The node gives it
/// <c>stale-unreachable-hours</c>, the bound after which a flight held on an unreachable node is called stale: one setting for both, since a node
/// silent that long is the same fact either way, and a person who says how long silence is tolerable says it once.</param>
/// <param name="said">Told once per change: the title and the detail of the line; the node raises a Handled card from it.</param>
/// <param name="log">Told one line when a peer goes away, and again when a later failure's error differs from the last one logged (node.log);
/// never on every probe. In memory only: nothing here is stored.</param>
public sealed class PeerPresence(TimeProvider time, Func<TimeSpan> bound, Action<string, string, string>? said = null, Action<string>? log = null)
{
    private sealed class Entry
    {
        public DateTimeOffset? FailingSince;

        public DateTimeOffset LastAsked;

        public string? Endpoint;

        public string? LastError;

        public string? LoggedError;

        public bool Announced;
    }

    /// <summary>What the ledger knows of a failing peer.</summary>
    /// <param name="Since">When it first failed, with no answer between.</param>
    /// <param name="LastAsked">When it was last asked and failed.</param>
    /// <param name="Endpoint">The address it was asked at; null when the caller did not say.</param>
    /// <param name="Error">The last error; null when the caller did not say.</param>
    public sealed record PeerFailure(DateTimeOffset Since, DateTimeOffset LastAsked, string? Endpoint, string? Error);

    /// <summary>The peer's failure so far, null when it is not failing.</summary>
    public PeerFailure? FailureOf(string name)
    {
        lock (_gate)
        {
            return _peers.TryGetValue(name, out var entry) && entry.FailingSince is { } since ? new PeerFailure(since, entry.LastAsked, entry.Endpoint, entry.LastError) : null;
        }
    }

    /// <summary>The line the node.log gets for a peer that did not answer.</summary>
    public static string LogLine(string name, string? endpoint, string? error) =>
        $"{name} ({endpoint ?? "no address"}) did not answer: {error ?? "no reason given"}";

    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _peers = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The peer answered (a refusal is an answer): it is no longer failing, and no longer away.</summary>
    public void Answered(string name)
    {
        string? title = null;
        lock (_gate)
        {
            if (!_peers.TryGetValue(name, out var entry))
            {
                return;
            }
            if (entry.Announced)
            {
                title = $"{name} answers again";
            }
            _peers.Remove(name);
        }
        if (title is not null)
        {
            said?.Invoke(PeerAway.Returned, title, "It is asked again by every read, and its PR stream opens at the next rescan.");
        }
    }

    /// <summary>The peer could not be asked: it has been failing since this first time, until it answers.</summary>
    public void Failed(string name, string? endpoint = null, string? error = null)
    {
        string? line = null;
        lock (_gate)
        {
            if (!_peers.TryGetValue(name, out var entry))
            {
                _peers[name] = entry = new Entry();
            }
            var now = time.GetUtcNow();
            entry.FailingSince ??= now;
            entry.LastAsked = now;
            entry.Endpoint = endpoint ?? entry.Endpoint;
            entry.LastError = error ?? entry.LastError;
            // Once away, a later failure is logged only when its error is another one.
            if (entry.Announced && entry.LastError is { } latest && latest != entry.LoggedError)
            {
                entry.LoggedError = latest;
                line = LogLine(name, entry.Endpoint, latest);
            }
        }
        if (line is not null)
        {
            log?.Invoke(line);
        }
    }

    /// <summary>Whether the peer has failed for longer than the bound. The first time it is, the node says so.</summary>
    public bool IsAway(string name)
    {
        string? title = null;
        string? line = null;
        lock (_gate)
        {
            if (!_peers.TryGetValue(name, out var entry) || entry.FailingSince is not { } since || time.GetUtcNow() - since <= bound())
            {
                return false;
            }
            if (!entry.Announced)
            {
                entry.Announced = true;
                title = Line(name, since);
                entry.LoggedError = entry.LastError;
                line = LogLine(name, entry.Endpoint, entry.LastError);
            }
        }
        if (line is not null)
        {
            log?.Invoke(line);
        }
        if (title is not null)
        {
            said?.Invoke(PeerAway.Kind, title, "Every read, the PR stream and a recheck leave it out without asking; a probe asks it every 10 minutes and its first answer makes it a peer again.");
        }
        return true;
    }

    /// <summary>When the peer began failing, if it is away; null otherwise.</summary>
    public DateTimeOffset? AwaySince(string name) => IsAway(name) ? Since(name) : null;

    /// <summary>Every peer away now, with since when, by name.</summary>
    public IReadOnlyList<(string Name, DateTimeOffset Since)> Away()
    {
        string[] names;
        lock (_gate)
        {
            names = [.. _peers.Keys];
        }
        return [.. names.Where(IsAway).SelectMany(n => Since(n) is { } since ? new[] { (n, since) } : []).OrderBy(a => a.n, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>The line that says a peer is away: <c>LE1 away since 2026-11-24 14:03 UTC: skipped until it answers</c>.</summary>
    public static string Line(string name, DateTimeOffset since) =>
        $"{name} away since {since.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} UTC: skipped until it answers";

    private DateTimeOffset? Since(string name)
    {
        lock (_gate)
        {
            return _peers.TryGetValue(name, out var entry) ? entry.FailingSince : null;
        }
    }
}

/// <summary>The kinds of the lines <see cref="PeerPresence"/> says.</summary>
public static class PeerAway
{
    /// <summary>A peer went away.</summary>
    public const string Kind = "peer-away";

    /// <summary>An away peer answered again.</summary>
    public const string Returned = "peer-back";

    /// <summary>What the node does with a line <see cref="PeerPresence"/> says: a Handled card on the node, <see cref="Kind"/> or <see cref="Returned"/>.</summary>
    /// <param name="state">The node state, asked for at the first line so the presence ledger can be made before it.</param>
    public static Action<string, string, string> Cards(Func<NodeState> state) => (kind, title, detail) => _ = kind == Returned
        ? state().RaiseCard(CardBin.Handled, PeerAway.Returned, Verbs.NodeTarget, title, detail)
        : state().RaiseCard(CardBin.Handled, PeerAway.Kind, Verbs.NodeTarget, title, detail);
}

/// <summary>A call on a peer that is away: skipped with no network attempt. An <see cref="IOException"/>, so every catch of an unreachable peer takes it.</summary>
public sealed class PeerAwayException(string peer, DateTimeOffset since) : IOException(PeerPresence.Line(peer, since))
{
    public string Peer { get; } = peer;

    public DateTimeOffset Since { get; } = since;
}

/// <summary>The fleet with each peer's outcomes kept in a <see cref="PeerPresence"/>, and a call on an away peer refused at once.</summary>
public sealed class PresenceFleet(IFleet inner, PeerPresence presence) : IFleet
{
    /// <summary>The fleet underneath, whose peers the probe asks.</summary>
    public IFleet Inner => inner;

    public PeerPresence Presence => presence;

    public IReadOnlyList<IFleetPeer> Peers() => [.. inner.Peers().Select(p => (IFleetPeer)new Watched(p, presence, guarded: true))];

    /// <summary>
    /// The same watched peers without the away guard: a call on an away peer goes through once, bounded by the peer's own read budget. An answer
    /// (a refusal included) makes it a peer again, a failure keeps its mark.
    /// </summary>
    public IReadOnlyList<IFleetPeer> PeersAsking() => [.. inner.Peers().Select(p => (IFleetPeer)new Watched(p, presence, guarded: false))];

    private sealed class Watched(IFleetPeer peer, PeerPresence presence, bool guarded) : IFleetPeer
    {
        public string Name => peer.Name;

        public string Endpoint => peer.Endpoint;

        public bool HasGrant => peer.HasGrant;

        public Task<NodeInfo> NodeAsync(CancellationToken cancellationToken) => CallAsync(() => peer.NodeAsync(cancellationToken), cancellationToken);

        public Task<RepoInfo[]?> ReposAsync(CancellationToken cancellationToken) => CallAsync(() => peer.ReposAsync(cancellationToken), cancellationToken);

        public Task<FleetLoad> LoadAsync(CancellationToken cancellationToken) => CallAsync(() => peer.LoadAsync(cancellationToken), cancellationToken);

        public Task<CommandResult> SendAsync(CommandRequest command, CancellationToken cancellationToken) => CallAsync(() => peer.SendAsync(command, cancellationToken), cancellationToken);

        public async IAsyncEnumerable<PullRequestsRow> PullRequestsAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Guard();
            await using var rows = peer.PullRequestsAsync(cancellationToken).GetAsyncEnumerator(cancellationToken);
            while (true)
            {
                bool more;
                try
                {
                    more = await rows.MoveNextAsync().ConfigureAwait(false);
                }
                catch (Exception ex) when (FleetAdmission.Unreachable(ex))
                {
                    Failed(ex, cancellationToken);
                    throw;
                }
                presence.Answered(Name);
                if (!more)
                {
                    yield break;
                }
                yield return rows.Current;
            }
        }

        // The peer's job rows (pilot #229), watched as its PR rows are: an away peer is skipped, a drop starts its away clock, a row is an answer.
        public async IAsyncEnumerable<PeerJobRows> JobsAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Guard();
            await using var rows = peer.JobsAsync(cancellationToken).GetAsyncEnumerator(cancellationToken);
            while (true)
            {
                bool more;
                try
                {
                    more = await rows.MoveNextAsync().ConfigureAwait(false);
                }
                catch (Exception ex) when (FleetAdmission.Unreachable(ex))
                {
                    Failed(ex, cancellationToken);
                    throw;
                }
                presence.Answered(Name);
                if (!more)
                {
                    yield break;
                }
                yield return rows.Current;
            }
        }

        public Task<string[]> JobLastLinesAsync(string remoteId, CancellationToken cancellationToken) => CallAsync(() => peer.JobLastLinesAsync(remoteId, cancellationToken), cancellationToken);

        public Task<JobRow?> FindJobAsync(string remoteId, CancellationToken cancellationToken) => CallAsync(() => peer.FindJobAsync(remoteId, cancellationToken), cancellationToken);

        public Task<RepoGitHubRead[]?> RepoGitHubReadsAsync(IReadOnlyCollection<string> repos, CancellationToken cancellationToken) => CallAsync(() => peer.RepoGitHubReadsAsync(repos, cancellationToken), cancellationToken);

        public Task<CommandResult> CancelJobAsync(string remoteId, string who, CancellationToken cancellationToken) => CallAsync(() => peer.CancelJobAsync(remoteId, who, cancellationToken), cancellationToken);

        private static string ErrorOf(Exception ex) => FleetAdmission.FirstLine(ex.Message);

        private void Guard()
        {
            if (guarded && presence.AwaySince(Name) is { } since)
            {
                throw new PeerAwayException(Name, since);
            }
        }

        // A call its caller cancelled (a shutdown, a budget) says nothing of the peer, so it starts no away clock; a caller that keeps a budget
        // of its own and still waits tells the ledger itself (FleetAdmission). A timeout of the fleet underneath is a TimeoutException, not a cancel.
        private void Failed(Exception ex, CancellationToken cancellationToken)
        {
            if (!cancellationToken.IsCancellationRequested)
            {
                presence.Failed(Name, peer.Endpoint, ErrorOf(ex));
            }
        }

        private async Task<T> CallAsync<T>(Func<Task<T>> call, CancellationToken cancellationToken)
        {
            Guard();
            try
            {
                var answer = await call().ConfigureAwait(false);
                presence.Answered(Name);
                return answer;
            }
            catch (Exception ex) when (FleetAdmission.Unreachable(ex))
            {
                Failed(ex, cancellationToken);
                throw;
            }
        }
    }
}

/// <summary>Asks each away peer every <see cref="Every"/> through the fleet underneath, which skips nothing; its first answer makes the peer a peer again.</summary>
public sealed class PeerProbe(PresenceFleet fleet, TimeProvider time) : BackgroundService
{
    /// <summary>How often an away peer is tried.</summary>
    public TimeSpan Every { get; init; } = TimeSpan.FromMinutes(10);

    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        try
        {
            while (!stopping.IsCancellationRequested)
            {
                await Task.Delay(Every, time, stopping).ConfigureAwait(false);
                await ProbeAsync(stopping).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
        }
    }

    /// <summary>Asks every peer that is away once, within the read budget.</summary>
    public async Task ProbeAsync(CancellationToken cancellationToken)
    {
        var away = fleet.Presence.Away().Select(a => a.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (away.Count == 0)
        {
            return;
        }
        foreach (var peer in fleet.Inner.Peers().Where(p => away.Contains(p.Name)))
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budget.CancelAfter(HeldTokenFleet.ReadBudget);
            try
            {
                await peer.NodeAsync(budget.Token).ConfigureAwait(false);
                fleet.Presence.Answered(peer.Name);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException && !cancellationToken.IsCancellationRequested)
            {
                // Still silent: it stays away, and only a changed error is logged again.
                fleet.Presence.Failed(peer.Name, peer.Endpoint, FleetAdmission.FirstLine(ex.Message));
            }
        }
    }
}
