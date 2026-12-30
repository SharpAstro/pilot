using System.Globalization;
using System.Text.RegularExpressions;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// What the node does with the follow-ups a flight recorded in other repos (PIL1340): each gets a flight of its own, with no one touching it.
/// One without <c>--package</c> gets it at the landing: local ones are made before the landing reads its consumers, connected to the landing
/// flight, so the release and PackageWait path that covers any connected flight covers them; ones only a fleet node holds are made on that node
/// once the flight has landed. One recorded with <c>--package</c> is the other way round (PIL1552): the filing flight needs the other repo's
/// release, so that repo's flight is made when it is recorded and the filing flight is connected to it, as a consumer.
/// </summary>
public sealed partial class FlightCommander
{
    /// <summary>The card kind an earlier node raised for a follow-up on another node that needed a package its landing released. Nothing raises it any more (PIL1552); stored cards still read through <see cref="CardSummaries"/>.</summary>
    public const string FollowUpPackageKind = "follow-up-package";

    [GeneratedRegex(@"already has (\S+?),", RegexOptions.CultureInvariant)]
    private static partial Regex AlreadyHas();

    private static bool Same(CrossRepoFollowUp a, CrossRepoFollowUp b) =>
        string.Equals(a.Repo, b.Repo, StringComparison.OrdinalIgnoreCase) && a.Issue == b.Issue;

    /// <summary>Where the follow-up's repo is cloned (beside the flight's repo, else by its origin under the repo roots); the beside path when cloned nowhere, which IsCloned then refuses.</summary>
    private string FollowUpPath(FlightRow flight, CrossRepoFollowUp followUp) =>
        (github is null ? null : RepoCatalog.Locate(github, Repos, flight.RepoPath, followUp.Repo))
        ?? Path.Combine(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(flight.RepoPath)) ?? "", followUp.Repo[(followUp.Repo.LastIndexOf('/') + 1)..]);

    /// <summary>Says what went wrong with a follow-up's flight on stderr and on its row; the landing goes on, and the next try makes it.</summary>
    private async Task FollowUpFailedAsync(FlightRow landing, CrossRepoFollowUp followUp, string why)
    {
        // A flight made but not connected is no "no flight yet": the stderr line says which of the two it is, as the row does.
        var what = ((state.Flights().FirstOrDefault(f => f.Code == landing.Code) ?? landing).RepoFollowUps.FirstOrDefault(f => Same(f, followUp)) ?? followUp).Flight is { } made ? $"has flight {made} but is not connected to it" : "has no flight yet";
        await Error.WriteLineAsync($"follow-up: {landing.Code}'s {followUp.Repo}#{followUp.Issue.ToString(CultureInfo.InvariantCulture)} {what}: {why}");
        SetFollowUp(landing.Code, followUp, f => f with { Problem = LegCommander.OneLine(why) });
    }

    private void SetFollowUp(string code, CrossRepoFollowUp followUp, Func<CrossRepoFollowUp, CrossRepoFollowUp> change) =>
        state.UpdateFlight(code, f => f with { RepoFollowUps = [.. f.RepoFollowUps.Select(x => Same(x, followUp) ? change(x) : x)] });

    /// <summary>A follow-up's flight that the filing flight must be connected to (a <c>--package</c> record): its code and the node that holds it.</summary>
    internal readonly record struct FollowUpFlight(CrossRepoFollowUp FollowUp, string Code, string Node);

    /// <summary>Whether <paramref name="followUp"/> is one the step makes for <paramref name="filing"/> now: any without a flight once it has landed, only a <c>--package</c> one before.</summary>
    private static bool MadeNow(FlightRow filing, CrossRepoFollowUp followUp) =>
        followUp is { Flight: null, NoFlight: null } && (filing.State == FlightState.Landed || followUp.Package);

    /// <summary>Whether <paramref name="followUp"/> is a <c>--package</c> one with a flight that <paramref name="filing"/> failed to connect to (its row says why): the next try connects again.</summary>
    internal static bool Unconnected(FlightRow filing, CrossRepoFollowUp followUp) =>
        followUp is { Package: true, Flight: { } code, Problem.Length: > 0 } && filing.State != FlightState.Landed
        && !filing.Connections.Contains(code, StringComparer.OrdinalIgnoreCase)
        && !filing.PeerConnections.Any(c => string.Equals(c.Code, code, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Makes a flight on the issue of each follow-up of <paramref name="filing"/> that has none and whose repo is cloned here with no other
    /// node's label on the issue. At the landing (<paramref name="atLand"/>) one without <c>--package</c> is connected to the landing flight; a
    /// <c>--package</c> one before the landing is added to <paramref name="toConnect"/>, for the filing flight to be connected to it under the
    /// lock. A flight already on the issue (here or on a peer) is recorded, never doubled. Every failure is said and left for the next try.
    /// A follow-up whose PILOT.md could not be read is added to <paramref name="unread"/>, so no peer is asked and the row keeps the read's words.
    /// </summary>
    private async Task EnsureLocalFollowUpFlightsAsync(FlightRow filing, bool atLand, List<FollowUpFlight>? toConnect, CancellationToken cancellationToken, List<CrossRepoFollowUp>? unread = null)
    {
        // At the landing the row still reads as flying, yet every follow-up without a flight is made now.
        foreach (var followUp in filing.RepoFollowUps.Where(f => atLand ? f is { Flight: null, NoFlight: null } : MadeNow(filing, f)).ToList())
        {
            try
            {
                if (await EnsureLocalAsync(filing, followUp, atLand, unread, cancellationToken) is { } found && followUp.Package && !atLand && filing.State != FlightState.Landed)
                {
                    toConnect?.Add(new FollowUpFlight(followUp, found.Code, found.Node));
                }
            }
            catch (Exception ex) when (ex is FlightException or IOException or InvalidOperationException or HttpRequestException or System.ComponentModel.Win32Exception)
            {
                await FollowUpFailedAsync(filing, followUp, ex.Message);
            }
        }
    }

    /// <summary>
    /// A follow-up's own follow-up passes the wait on (pilot #1718): for every live flight holding a <c>--package</c> wait whose flight is
    /// <paramref name="landed"/> (a chained row too), each follow-up of <paramref name="landed"/> that has a flight becomes a chained row
    /// (<see cref="CrossRepoFollowUp.Via"/>) on it, and the flight is connected to that one. Skips the flight itself and one it already waits on;
    /// refuses nothing, a failed connect is said on the row. Idempotent. Called under the lock, with the landing's follow-ups made.
    /// </summary>
    private async Task ChainFollowUpsAsync(string landed, CancellationToken cancellationToken)
    {
        var source = state.Flights().FirstOrDefault(f => f.Code == landed);
        if (source is null)
        {
            return;
        }
        var made = source.RepoFollowUps.Where(u => u.Flight is { Length: > 0 }).ToList();
        if (made.Count == 0)
        {
            return;
        }
        foreach (var waiter in state.Flights().Where(f => f.State != FlightState.Landed && f.Code != landed
            && f.RepoFollowUps.Any(u => u.Package && string.Equals(u.Flight, landed, StringComparison.Ordinal))).ToList())
        {
            foreach (var followUp in made)
            {
                var current = state.Flights().First(f => f.Code == waiter.Code);
                if (followUp.Flight is not { } code)
                {
                    continue;
                }
                if (string.Equals(code, waiter.Code, StringComparison.Ordinal)
                    || current.RepoFollowUps.Any(u => Same(u, followUp) || string.Equals(u.Flight, code, StringComparison.Ordinal))
                    || current.Connections.Contains(code, StringComparer.Ordinal)
                    || current.PeerConnections.Any(c => string.Equals(c.Code, code, StringComparison.Ordinal))
                    || state.Flights().FirstOrDefault(f => f.Code == code) is { } other && WaitsFor(state, other, waiter.Code))
                {
                    continue;
                }
                var row = followUp with { Package = true, Via = landed, Landed = null, Resumed = null, Point = null, Problem = null, At = time.GetUtcNow() };
                state.UpdateFlight(waiter.Code, f => f with { RepoFollowUps = [.. f.RepoFollowUps, row] });
                await ConnectFilingAsync(waiter.Code, [new FollowUpFlight(row, code, followUp.Node is { Length: > 0 } n && n != "this node" ? n : Machine)], cancellationToken);
            }
        }
    }

    /// <summary>The flight of the follow-up (made, or already there and recorded) with its node; null when none could be made here.</summary>
    private async Task<(string Code, string Node)?> EnsureLocalAsync(FlightRow filing, CrossRepoFollowUp followUp, bool atLand, List<CrossRepoFollowUp>? unread, CancellationToken cancellationToken)
    {
        var path = FollowUpPath(filing, followUp);
        var name = followUp.Repo[(followUp.Repo.LastIndexOf('/') + 1)..];
        var item = new WorkItem(TrackerKind.GitHub, followUp.Issue);
        var live = state.Flights().FirstOrDefault(f => f.State != FlightState.Landed && f.Issue == followUp.Issue && f.Tracker == TrackerKind.GitHub
            && string.Equals(f.Repo, name, StringComparison.OrdinalIgnoreCase));
        if (live is not null)
        {
            SetFollowUp(filing.Code, followUp, f => f with { Flight = live.Code, Node = Machine, Problem = null });
            return (live.Code, Machine);
        }
        if (github is null || !github.IsCloned(path))
        {
            return null;
        }
        if (await FlownByPeerAsync(path, item, "", cancellationToken) is { } peerFlight)
        {
            SetFollowUp(filing.Code, followUp, f => f with { Flight = peerFlight.Code, Node = peerFlight.Node, Problem = null });
            return (peerFlight.Code, peerFlight.Node);
        }
        if (await OtherNodeOfAsync(path, item, cancellationToken) is not null)
        {
            // Another node's label: a fleet node makes it.
            return null;
        }
        // A repo without a PILOT.md does not fly (pilot #2089): the row says so and nothing more is tried; the issue is not commented.
        string? never;
        try
        {
            never = await PilotMd.WhyNotAsync(planes, path, cancellationToken);
        }
        catch (FlightException)
        {
            unread?.Add(followUp);
            throw;
        }
        if (never is not null)
        {
            SetFollowUp(filing.Code, followUp, f => f with { NoFlight = never, Problem = null });
            return null;
        }
        var result = await CreateOneAtATimeAsync(new CommandRequest
        {
            Verb = Verbs.CreateFlight, Target = Verbs.RepoTarget(path), Who = "land", Args = [item.Display, followUp.Title],
        }, cancellationToken);
        if (result is not { Ok: true, Made: { Length: > 0 } code })
        {
            if (result.Error is { } error && AlreadyHas().Match(error) is { Success: true } has)
            {
                SetFollowUp(filing.Code, followUp, f => f with { Flight = has.Groups[1].Value, Node = Machine, Problem = null });
                return (has.Groups[1].Value, Machine);
            }
            throw new FlightException(result.Error ?? "the create made no flight");
        }
        // Recorded as soon as it exists.
        SetFollowUp(filing.Code, followUp, f => f with { Flight = code, Node = Machine, Problem = null });
        if (!followUp.Package && filing.State != FlightState.Landed && state.Flights().FirstOrDefault(f => f.Code == code) is { } made)
        {
            // Connected to the landing flight so its landing releases it (and sets its package wait for what its projects name).
            state.PutFlight(Settle(made with { Connections = [.. made.Connections, filing.Code] }));
        }
        await CommentFollowUpAsync(path, followUp, filing, code, Machine, atLand);
        return (code, Machine);
    }

    /// <summary>
    /// Connects the filing flight to the flights made for its <c>--package</c> follow-ups, the other way round from a landing: it waits for them as
    /// a consumer, so their landing and the package path hold it and bump its pin. A flight on this node is a connection (settled, so Held), a peer's
    /// goes through <see cref="ConnectPeerAsync"/>. Called under the lock; a failure is said on the row and on stderr, never refused.
    /// </summary>
    private async Task ConnectFilingAsync(string filingCode, List<FollowUpFlight> made, CancellationToken cancellationToken)
    {
        foreach (var (followUp, code, node) in made)
        {
            try
            {
                var filing = Find(Verbs.FlightTarget(filingCode));
                if (string.Equals(node, Machine, StringComparison.OrdinalIgnoreCase) && state.Flights().FirstOrDefault(f => f.Code == code) is { } other)
                {
                    Connect(filing, other);
                }
                else
                {
                    await ConnectPeerAsync(filing, code, node, cancellationToken);
                }
                SetFollowUp(filingCode, followUp, f => f with { Problem = null });
            }
            catch (FlightException ex)
            {
                await FollowUpFailedAsync(Find(Verbs.FlightTarget(filingCode)), followUp, $"{code} was made but {filingCode} was not connected to it: {ex.Message}");
            }
        }
    }

    private async Task CommentFollowUpAsync(string path, CrossRepoFollowUp followUp, FlightRow landing, string code, string node, bool atLand)
    {
        if (github is null || !github.IsCloned(path))
        {
            return;
        }
        try
        {
            await github.CommentIssueAsync(path, followUp.Issue, followUp.Package && !atLand && landing.State != FlightState.Landed
                    ? $"Flight {code} was made for this on {node}: {landing.Code} needs it as a published package and waits for it."
                    : $"Flight {code} was made for this on {node}, as {landing.Code} landed.", CancellationToken.None);
        }
        catch (FlightException ex)
        {
            await Error.WriteLineAsync($"follow-up: {code} was made, but {followUp.Repo}#{followUp.Issue.ToString(CultureInfo.InvariantCulture)} was not commented: {ex.Message}");
        }
    }

    /// <summary>
    /// A follow-up still without a flight (its repo is not cloned here, or its issue carries another node's label) is made on a fleet node that holds
    /// the repo, through that node's own create-flight: any of them once the flight has landed, a <c>--package</c> one before. One run per flight at a
    /// time (the lock is let go while peers answer, so two could comment twice); a run it skips leaves its follow-ups to the next sweep. Every failure
    /// is said and left for the next try.
    /// </summary>
    internal async Task EnsurePeerFollowUpFlightsAsync(string code, List<FollowUpFlight>? toConnect, CancellationToken cancellationToken, List<CrossRepoFollowUp>? unread = null)
    {
        var landing = state.Flights().FirstOrDefault(f => f.Code == code);
        if (landing is null || !_ensuringPeers.TryAdd(code, true))
        {
            return;
        }
        try
        {
            foreach (var followUp in landing.RepoFollowUps.Where(f => MadeNow(landing, f) && unread?.Any(u => Same(u, f)) != true).ToList())
            {
                try
                {
                    var (made, node, never) = await MakeOnPeerAsync(landing, followUp, cancellationToken);
                    if (made is null)
                    {
                        SetFollowUp(code, followUp, f => f with { NoFlight = never, Problem = null });
                        continue;
                    }
                    SetFollowUp(code, followUp, f => f with { Flight = made, Node = node, Problem = null });
                    await CommentFollowUpAsync(FollowUpPath(landing, followUp), followUp, landing, made, node, false);
                    if (followUp.Package && landing.State != FlightState.Landed)
                    {
                        toConnect?.Add(new FollowUpFlight(followUp, made, node));
                    }
                }
                catch (Exception ex) when (ex is FlightException or IOException or InvalidOperationException or HttpRequestException or System.ComponentModel.Win32Exception)
                {
                    await FollowUpFailedAsync(landing, followUp, ex.Message);
                }
            }
        }
        finally
        {
            _ensuringPeers.TryRemove(code, out _);
        }
    }

    /// <summary>
    /// Makes the flights of a flight's follow-ups that still have none (a create that failed, a peer that was away): here when the repo is cloned
    /// here, else on a fleet node. A landed flight's every follow-up; a flight still flying, only its <c>--package</c> ones, which it is then
    /// connected to. One at a time with the flight verbs. Said and left for the next try on any failure; never makes a second flight for an issue.
    /// </summary>
    public async Task EnsureFollowUpFlightsAsync(string code, CancellationToken cancellationToken)
    {
        await _one.WaitAsync(cancellationToken);
        try
        {
            await EnsureFollowUpFlightsLockedAsync(Find(Verbs.FlightTarget(code)), cancellationToken);
        }
        finally
        {
            _one.Release();
        }
    }

    private async Task EnsureFollowUpFlightsLockedAsync(FlightRow landing, CancellationToken cancellationToken)
    {
        if (!landing.RepoFollowUps.Any(f => MadeNow(landing, f) || Unconnected(landing, f)) || github is null)
        {
            return;
        }
        // Called under the lock; the creates, GitHub and the peers are asked with it let go (PIL338). A flight not landed has a --package follow-up
        // made now and is connected to it afterwards, under the lock again.
        var toConnect = new List<FollowUpFlight>();
        // A flight made earlier whose connect failed is connected again.
        toConnect.AddRange(landing.RepoFollowUps.SelectMany(f => Unconnected(landing, f) && f.Flight is { } followUpFlight ? new[] { new FollowUpFlight(f, followUpFlight, f.Node is { Length: > 0 } n ? n : Machine) } : []));
        var unread = new List<CrossRepoFollowUp>();
        await OffLockAsync(async () =>
        {
            await EnsureLocalFollowUpFlightsAsync(landing, false, toConnect, cancellationToken, unread);
            await EnsurePeerFollowUpFlightsAsync(landing.Code, toConnect, cancellationToken, unread);
            return true;
        });
        await ConnectFilingAsync(landing.Code, toConnect, cancellationToken);
        if (landing.State == FlightState.Landed)
        {
            await ChainFollowUpsAsync(landing.Code, cancellationToken);
        }
    }

    /// <summary><c>ensure-follow-ups</c> (the verb already holds the lock): the same step, answered with what is left.</summary>
    private async Task<string> EnsureFollowUpsVerbAsync(CommandRequest command, CancellationToken cancellationToken)
    {
        var flight = Find(command.Target);
        if (VerbPreconditions.EnsureFollowUps(flight) is { } refused)
        {
            throw new FlightException(refused.Why);
        }
        await EnsureFollowUpFlightsLockedAsync(flight, cancellationToken);
        var rows = Find(command.Target).RepoFollowUps;
        var left = rows.Where(f => f is { Flight: null, NoFlight: null }).ToList();
        var plain = rows.Count(f => f is { Flight: null, NoFlight: not null });
        return left.Count == 0
            ? $"every follow-up of {flight.Code} has a flight{(plain == 0 ? "" : $", but {plain.ToString(CultureInfo.InvariantCulture)} that is a plain issue no flight will make")}"
            : $"{left.Count.ToString(CultureInfo.InvariantCulture)} follow-up(s) of {flight.Code} still have no flight: {string.Join("; ", left.Select(f => $"{f.Repo}#{f.Issue.ToString(CultureInfo.InvariantCulture)} ({f.Problem ?? "not tried"})"))}";
    }

    /// <summary>The flight a peer made or has; a null code, with why, when the peer says the repo does not fly (pilot #2089), which no other peer is asked about.</summary>
    private async Task<(string? Code, string Node, string? NoFlight)> MakeOnPeerAsync(FlightRow landing, CrossRepoFollowUp followUp, CancellationToken cancellationToken)
    {
        var item = new WorkItem(TrackerKind.GitHub, followUp.Issue);
        var peers = Fleet?.PeersAsking() ?? [];
        if (peers.Count == 0)
        {
            throw new FlightException($"{followUp.Repo} is not made here (not cloned, or its issue is another node's) and this node has no peers");
        }
        var path = FollowUpPath(landing, followUp);
        var label = github is not null && github.IsCloned(path) ? await OtherNodeOfAsync(path, item, cancellationToken) : null;
        var now = time.GetUtcNow();
        var facts = await Task.WhenAll(peers.Select(p => ReadPeerAsync(p, followUp.Repo, now, cancellationToken, (Fleet as PresenceFleet)?.Presence)));
        var verdicts = FleetChoice.Judge(facts.Select(f => f.Facts), followUp.Repo)
            .OrderBy(v => label is not null && string.Equals(v.Name, label, StringComparison.OrdinalIgnoreCase) ? 0 : 1).ToList();
        var refused = new List<string>();
        foreach (var verdict in verdicts.Where(v => v.Reason is null))
        {
            var peer = facts.Single(f => ReferenceEquals(f.Facts, verdict.Facts)).Peer;
            if (verdict.Facts.Checkout is not { } checkout)
            {
                continue;
            }
            // One id for this follow-up, so a later try within the peer's retention gets the first run's answer instead of a second flight.
            var outcome = await PeerCommands.SendAsync(peer, new CommandRequest
            {
                Verb = Verbs.CreateFlight, Target = Verbs.RepoTarget(checkout), Who = "land", Args = [item.Display, followUp.Title],
                RequestId = $"follow-up-{landing.Code}-{followUp.Repo}-{followUp.Issue.ToString(CultureInfo.InvariantCulture)}",
            }, cancellationToken);
            switch (outcome)
            {
                case PeerOutcome.NotConnected notConnected:
                    refused.Add($"{verdict.Name}: unreachable ({notConnected.Why})");
                    continue;
                case PeerOutcome.Silent silent:
                    // Kept short: the row's problem is one line of 80 characters, and the node to look at must survive it.
                    throw new FlightException($"{verdict.Name} took it, no answer: pilot status --node {verdict.Name} shows if it made it");
                case PeerOutcome.Answered { Result: { Ok: true, Waiting: { Length: > 0 } } }:
                    throw new FlightException($"{verdict.Name} is still making it: pilot status --node {verdict.Name} shows if it did");
            }
            var result = ((PeerOutcome.Answered)outcome).Result;
            if (result is { Ok: true, Made: { Length: > 0 } made })
            {
                return (made, verdict.Name, null);
            }
            if (result.Error is { } error && AlreadyHas().Match(error) is { Success: true } has)
            {
                return (has.Groups[1].Value, verdict.Name, null);
            }
            if (result.Error is { } refusal && refusal.IndexOf(PilotMd.MissingPhrase, StringComparison.Ordinal) is >= 0 and var at)
            {
                return (null, verdict.Name, refusal[at..]);
            }
            refused.Add($"{verdict.Name}: refused it ({result.Error ?? "it made no flight"})");
        }
        var why = verdicts.Where(v => v.Reason is not null).Select(v => v.Said).OfType<string>().Concat(refused);
        var advice = FleetChoice.Advice(verdicts, followUp.Repo);
        throw new FlightException($"no node of the fleet takes {followUp.Repo}#{followUp.Issue.ToString(CultureInfo.InvariantCulture)}: {string.Join("; ", why)}{(advice.Length > 0 ? ". " + advice : "")}");
    }
}
