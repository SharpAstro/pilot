using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// The follow-up backlog's limit (pilot #1226): every <see cref="Interval"/> it lists each known repo's open follow-up issues (labelled
/// <c>pilot: follow-up</c> or titled <c>Follow-up of</c>) through GitHub, off the lock, matches each to a flight on this node or a reachable peer by issue number, and keeps
/// the counts per repo in node state, which status and the digest show. An issue that has had no flight for <see cref="RingAfter"/> (from its creation)
/// rings the owner once, naming the issue and the command that creates its flight.
/// <para>
/// One ring for the fleet, not one per node: every node reads the same repos, so only the node that reads a repo's pull requests (the
/// <see cref="PullRequestRepoRead.By"/> of its latest read) rings for that repo's issues; a flight on any node of the fleet counts; and a ring whose issue
/// has since closed or gained a flight, or that this node no longer owns, is closed at the next sweep, so a card does not outlive what it asked for.
/// </para>
/// </summary>
public sealed class FollowUpSweep(NodeState state, IGitHub? github, TimeProvider time) : BackgroundService
{
    /// <summary>The kind of the card that rings for an issue with no flight.</summary>
    public const string RingKind = "follow-up-no-flight";

    /// <summary>The kind of the For-you card of a landed flight whose recorded follow-ups in other repos still have no flight (PIL1340).</summary>
    public const string LandedKind = "landed-follow-up-no-flight";

    /// <summary>The ensure step a cycle runs for such a flight (its code): makes the follow-ups' flights. Null runs none, and the card still offers it.</summary>
    public Func<string, CancellationToken, Task>? EnsureFlights { get; init; }

    public const string TitlePrefix = "Follow-up of";

    public TimeSpan Interval { get; init; } = TimeSpan.FromMinutes(30);

    public TimeSpan StartDelay { get; init; } = TimeSpan.FromSeconds(45);

    public TimeSpan RingAfter { get; init; } = TimeSpan.FromDays(1);

    /// <summary>How much longer than <see cref="RingAfter"/> a granted peer that does not answer holds an issue's ring (#1248 N2.1).</summary>
    public TimeSpan PeerGrace { get; init; } = TimeSpan.FromDays(3);

    public TextWriter Error { get; set; } = TextWriter.Null;

    /// <summary>Asks whether a repo flies before a ring offers it a flight (pilot #2089); null asks nothing.</summary>
    public Planes? Planes { get; init; }

    private readonly HashSet<string> _rung = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The node's record of repos with issues disabled (#1763), shared with the design mirror: what either meets, the other skips.</summary>
    public required IssuesOff IssuesOff { get; init; }

    /// <summary>This node's name, as its pull request reads stamp it; empty rings for every repo, as before the fleet was considered.</summary>
    public string Machine { get; init; } = "";

    /// <summary>
    /// The repo watch's newest read of a repo's open issues, by the repo's folder (<see cref="RepoWatch.OpenIssuesOf"/>), and when it was read.
    /// A read younger than <see cref="Interval"/> holds every open issue with its labels and creation time, so the follow-ups are taken from it
    /// and the repo is not listed again: the sweep's two lists a repo every half hour (and an issue view for each titled follow-up) were the
    /// node's largest GitHub reader after the watch (DE1, 2026-12-01: 69 calls a quarter, #1503). A repo the watch has no fresh read of
    /// (one it does not track, a flight's repo elsewhere, a read that failed) is listed as before; null lists every repo.
    /// </summary>
    public Func<string, (DateTimeOffset At, MilestoneIssue[] Issues)?>? OpenIssues { get; init; }

    /// <summary>
    /// The GitHub names of the repos pilot works in (<see cref="RepoCatalog.Tracked"/>): only these are read, besides a flight's repo and a
    /// repo a flight recorded a follow-up in. The repo watch reads only these on GitHub, as a clone pilot does not work in asks GitHub nothing
    /// (the owner, 2026-10-30); the sweep listed every clone under a root with a GitHub name twice each half hour (FreeTypeBindings,
    /// sofa-c-mirror, a work org's repos: 24 labelled lists in DE1's 09:15Z quarter after #1684). Null reads every repo the node knows.
    /// </summary>
    public Func<IReadOnlyCollection<string>>? TrackedRepos { get; init; }

    /// <summary>
    /// What the first sweep waits for after <see cref="StartDelay"/>: until the repo watch has read every tracked repo once (<see cref="RepoWatch.ReadEveryRepo"/>, at most its QuietPasses passes), so
    /// its read of each repo stands for the sweep's lists and the sweep never lists a repo the watch is about to read; null waits for nothing.
    /// </summary>
    public Func<Task>? WatchRead { get; init; }

    /// <summary>
    /// The fleet whose flights count too. A granted peer that cannot be reached holds new rings (it may hold the flight) until it answers, or until an issue is
    /// past <see cref="RingAfter"/> and <see cref="PeerGrace"/>; null counts this node's flights only.
    /// </summary>
    public Func<IFleet?>? Fleet { get; init; }

    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        try
        {
            await Task.Delay(StartDelay, time, stopping);
            if (WatchRead?.Invoke() is { } first)
            {
                await first.WaitAsync(stopping);
            }
            while (!stopping.IsCancellationRequested)
            {
                try
                {
                    await SweepAsync(stopping);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !stopping.IsCancellationRequested)
                {
                    await Error.WriteLineAsync($"follow-up sweep failed: {ex.Message}");
                }
                await Task.Delay(Interval, time, stopping);
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
        }
    }

    /// <summary>
    /// The repos to read, each once: the node's repos with a GitHub name that pilot works in (<see cref="TrackedRepos"/>, every one when it
    /// is null), the repos its flights are in, and the repos its flights recorded a follow-up in (PIL1340), whose issues are there.
    /// </summary>
    private List<(string Repo, string Path)> Repos()
    {
        var list = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var known = state.Repos()?.Repos ?? [];
        var tracked = TrackedRepos?.Invoke() is { } names ? new HashSet<string>(names, StringComparer.OrdinalIgnoreCase) : null;
        foreach (var r in known)
        {
            if (r.GitHub is { Length: > 0 } name && (tracked is null || tracked.Contains(name)))
            {
                list.TryAdd(name, r.Path);
            }
        }
        foreach (var f in state.Flights().Where(f => f.Repo.Contains('/') && f.RepoPath.Length > 0))
        {
            list.TryAdd(f.Repo, f.RepoPath);
        }
        foreach (var name in state.Flights().SelectMany(f => f.RepoFollowUps).Select(r => r.Repo).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (known.FirstOrDefault(r => string.Equals(r.GitHub, name, StringComparison.OrdinalIgnoreCase)) is { } clone)
            {
                list.TryAdd(name, clone.Path);
            }
        }
        return [.. list.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase).Select(p => (p.Key, p.Value))];
    }

    /// <summary>One sweep: reads each repo, puts the counts, and rings for each issue past a day with no flight.</summary>
    public async Task<FollowUpsRow?> SweepAsync(CancellationToken cancellationToken = default)
    {
        using var ghScope = Pilot.Node.Flights.GhCallCounter.Scope("FollowUpSweep");
        if (github is null)
        {
            return null;
        }
        await LandedFollowUpsAsync(cancellationToken);
        var (peerFlights, peersComplete) = await PeerFlightsAsync(cancellationToken);
        var flights = peerFlights.Concat(state.Flights().Select(f => (f.Repo, f.Issue))).ToList();
        var rows = new List<FollowUpRepoRow>();
        var now = time.GetUtcNow();
        foreach (var (repo, path) in Repos())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IssuesOff.IsOff(repo))
            {
                // Marked off, by this sweep or another reader (the design mirror): a repo with issues off has no open follow-up, so its row is dropped
                // and its rings are settled, as when the sweep meets the answer itself.
                CloseSettled(repo, new HashSet<int>());
                continue;
            }
            List<(int Number, string Title, DateTimeOffset? CreatedAt, string[] Labels)> issues;
            try
            {
                issues = await OwnAsync(path, await OpenFollowUpsAsync(path, cancellationToken), cancellationToken);
            }
            catch (Exception ex) when (ex is FlightException or IOException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
            {
                // One repo gh cannot read never stops the others; unless its issues are off, its last count stays as it was.
                await Error.WriteLineAsync($"follow-up sweep: {repo} not read: {ex.Message}");
                if (IssuesOff.Noted(repo, ex.Message))
                {
                    await Error.WriteLineAsync($"follow-up sweep: {repo} has issues disabled, so it is not read again for {IssuesOff.For.TotalHours:0} h");
                    // A definite answer, not a transient one: a repo with issues off has no open follow-up, so its row is dropped
                    // (no stale count in status or the digest) and its rings are settled, as for a read that found nothing open.
                    CloseSettled(repo, new HashSet<int>());
                    continue;
                }
                KeepHeld(repo);
                continue;
            }
            if (issues.Count == 0)
            {
                // The repo was read and has no open follow-up: every ring for it is settled.
                CloseSettled(repo, new HashSet<int>());
                continue;
            }
            var withFlight = flights.Where(f => SameRepo(f.Repo, repo)).Select(f => f.Issue).ToHashSet();
            var none = issues.Where(i => !withFlight.Contains(i.Number)).OrderBy(i => i.Number).ToList();
            rows.Add(new FollowUpRepoRow { Repo = repo, Open = issues.Count, NoFlight = [.. none.Select(i => i.Number)] });
            var owns = OwnsRing(repo);
            var due = owns ? none.Where(i => i.CreatedAt is { } at && now - at > RingAfter).ToList() : [];
            // A ring offers a flight, which a repo without a PILOT.md is refused (pilot #2089): asked only when an issue is due to ring.
            if (due.Count > 0 && Planes is { } planes)
            {
                string? never;
                try
                {
                    never = await PilotMd.WhyNotAsync(planes, path, cancellationToken);
                }
                catch (FlightException ex)
                {
                    // An unread file says nothing: the rings stay as they are.
                    await Error.WriteLineAsync($"follow-up sweep: {repo}: {ex.Message}");
                    continue;
                }
                if (never is not null)
                {
                    CloseSettled(repo, new HashSet<int>(), "its repo has no PILOT.md, so it does not fly");
                    continue;
                }
            }
            // A granted peer that did not answer may hold the flight: ring nothing new, and keep the rings already open, until it answers. Not for ever:
            // an issue past RingAfter and PeerGrace rings all the same, as a peer away that long (a laptop shut for the week) holds no flight it will fly
            // soon (#1248 N2.1).
            // So does one whose label says that a machine flies it which was not asked, as it is in no fleet with this one: GitHub's word for that, and the machine may be gone.
            foreach (var issue in due.Where(i => peersComplete && !FliesOutside(i.Labels) || i.CreatedAt is { } at && now - at > RingAfter + PeerGrace))
            {
                Ring(repo, path, issue.Number, issue.Title);
            }
            CloseSettled(repo, (owns && !peersComplete ? none : due).Select(i => i.Number).ToHashSet());
        }
        var row = new FollowUpsRow { ReadAt = now, Repos = [.. rows] };
        state.PutFollowUps(row);
        return row;

        // A repo whose read failed for another reason this sweep keeps the count it had.
        void KeepHeld(string repo)
        {
            if (state.FollowUps()?.Repos.FirstOrDefault(r => string.Equals(r.Repo, repo, StringComparison.OrdinalIgnoreCase)) is { } held)
            {
                rows.Add(held);
            }
        }
    }

    /// <summary>
    /// Every landed flight with a recorded follow-up that has no flight: the ensure step runs for it, and what is still left raises one For-you card for the
    /// flight naming each such follow-up's repo and issue, with a choice that runs the step again. The card closes once every follow-up has a flight.
    /// </summary>
    private async Task LandedFollowUpsAsync(CancellationToken cancellationToken)
    {
        // A flight still flying with a --package follow-up that has no flight (its create failed at the record, a peer was away): made now, as
        // the filing flight waits for it. No card: the row says what went wrong, and the next cycle tries again.
        foreach (var flying in state.Flights().Where(f => f.State != FlightState.Landed && f.RepoFollowUps.Any(r => r is { Package: true, NoFlight: null } && (r.Flight is null || r.Problem is { Length: > 0 }))).ToList())
        {
            if (EnsureFlights is { } make)
            {
                try
                {
                    await make(flying.Code, cancellationToken);
                }
                catch (Exception ex) when (ex is FlightException or IOException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
                {
                    await Error.WriteLineAsync($"follow-up sweep: {flying.Code}'s --package follow-ups were not made: {ex.Message}");
                }
            }
        }
        foreach (var landed in state.Flights().Where(f => f.State == FlightState.Landed && f.RepoFollowUps.Length > 0).ToList())
        {
            var subject = Verbs.FlightTarget(landed.Code);
            if (landed.RepoFollowUps.Any(f => f is { Flight: null, NoFlight: null }) && EnsureFlights is { } ensure)
            {
                try
                {
                    await ensure(landed.Code, cancellationToken);
                }
                catch (Exception ex) when (ex is FlightException or IOException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
                {
                    await Error.WriteLineAsync($"follow-up sweep: {landed.Code}'s follow-ups were not made: {ex.Message}");
                }
            }
            var left = (state.Flights().FirstOrDefault(f => f.Code == landed.Code) ?? landed).RepoFollowUps.Where(f => f is { Flight: null, NoFlight: null }).ToList();
            if (left.Count == 0)
            {
                state.CloseCardsAbout(subject, "every follow-up has a flight", LandedKind);
                continue;
            }
            // One the person dismissed stays dismissed: a follow-up no node can place is released that way, not rung again every sweep.
            // Only a dismissal counts: pressing "Create the flights" also closes the card by a person, with the choice's label as the outcome.
            if (state.CardsOf(LandedKind, subject).Any(c => c.State == CardState.Open
                || (c.Outcome is { } outcome && outcome.StartsWith("dismissed", StringComparison.Ordinal) && c.ClosedBy != "node")))
            {
                continue;
            }
            var named = string.Join(", ", left.Select(f => $"{f.Repo}#{f.Issue.ToString(System.Globalization.CultureInfo.InvariantCulture)}"));
            state.RaiseCard(CardBin.ForYou, LandedKind, subject, $"{landed.Code} landed, but its follow-up {named} has no flight",
                $"{string.Join("\n", left.Select(f => f.Line()))}\n\nNothing picks them up until a flight is made on each: the button makes them. If no node can place one, dismiss this card to stop being asked",
                choices: [new CardChoice { Label = "Create the flights", Verb = Verbs.EnsureFollowUps, Target = subject }]);
        }
    }

    /// <summary>Whether this node rings for <paramref name="repo"/>: no other node's name is on the repo's latest pull request read.</summary>
    private bool OwnsRing(string repo) =>
        Machine.Length == 0
        || (state.PullRequests()?.RepoReads ?? []).Where(r => SameRepo(r.Repo, repo)).MaxBy(r => r.ReadAt) is not { } read
        || string.Equals(read.By, Machine, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Closes this node's open rings for <paramref name="repo"/> whose issue is not in <paramref name="due"/>: it closed, it has a flight somewhere
    /// in the fleet, or another node rings for the repo now. Only after the repo was read, so a failed read closes nothing.
    /// </summary>
    private void CloseSettled(string repo, IReadOnlySet<int> due, string why = "its issue closed, has a flight, or another node rings for it")
    {
        var prefix = $"follow-up:{repo}#";
        foreach (var card in state.Cards(openOnly: true).Where(c => c.Kind == RingKind && c.Subject.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
        {
            if (int.TryParse(card.Subject[prefix.Length..], out var number) && !due.Contains(number))
            {
                state.CloseCardsAbout(card.Subject, why, RingKind);
                // Closed by the node, not dismissed: it may ring again if the issue is left without a flight later or ownership returns.
                _rung.Remove(card.Subject);
            }
        }
    }

    // Whether an issue's label names a node that is neither this one nor of its fleet, whose flights are read.
    private bool FliesOutside(string[] labels) => labels.Select(PilotMarks.NodeOf).OfType<string>().Any(node => !string.Equals(node, Machine, StringComparison.OrdinalIgnoreCase)
        && !(Fleet?.Invoke()?.Peers() ?? []).Any(p => p.InFleet && string.Equals(p.Name, node, StringComparison.OrdinalIgnoreCase)));

    /// <summary>
    /// The (repo, issue) of every flight a reachable machine of the fleet last published, and whether every one of them answered. One that is only commanded from here is not asked (<see cref="IFleetPeer.InFleet"/>): neither what it
    /// says it flies nor its silence keeps a ring back.
    /// </summary>
    private async Task<(List<(string Repo, int Issue)> Flights, bool Complete)> PeerFlightsAsync(CancellationToken cancellationToken)
    {
        var found = new List<(string, int)>();
        var complete = true;
        foreach (var peer in (Fleet?.Invoke()?.Peers() ?? []).Where(p => p.InFleet))
        {
            try
            {
                found.AddRange((await peer.LoadAsync(cancellationToken)).Flights.Select(f => (f.Repo, f.Issue)));
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                // A machine of the fleet that is down counts nothing and the sweep holds its rings; its flights count again at the next sweep it answers. One that does not let this
                // machine in any more is not waited for, as one nothing is held for is not: it would hold them for good.
                complete &= !peer.HasGrant || ex is NotPairedException;
            }
        }
        return (found, complete);
    }

    /// <summary>A flight names its repo as <c>owner/name</c> or by its name alone; either matches the GitHub name.</summary>
    private static bool SameRepo(string a, string b) =>
        string.Equals(a, b, StringComparison.OrdinalIgnoreCase)
        || (!a.Contains('/') && b.EndsWith("/" + a, StringComparison.OrdinalIgnoreCase))
        || (!b.Contains('/') && a.EndsWith("/" + b, StringComparison.OrdinalIgnoreCase));

    private readonly System.Collections.Concurrent.ConcurrentDictionary<(string Path, int Number), DateTimeOffset?> _createdAt = new();

    private async Task<List<(int Number, string Title, DateTimeOffset? CreatedAt, string[] Labels)>> OpenFollowUpsAsync(string path, CancellationToken cancellationToken)
    {
        if (OpenIssues?.Invoke(path) is { } watched && time.GetUtcNow() - watched.At < Interval)
        {
            // The watch's read is every open issue: the follow-ups are those labelled or titled so, with the creation time it read.
            return [.. watched.Issues
                .Where(i => i.Open && ((i.Labels ?? []).Contains(DeferredRoutes.FollowUpLabel, StringComparer.OrdinalIgnoreCase) || i.Title.StartsWith(TitlePrefix, StringComparison.Ordinal)))
                .Select(i => (i.Number, i.Title, (DateTimeOffset?)i.CreatedAt, i.Labels ?? []))];
        }
        if (github is null)
        {
            return [];
        }
        var found = new Dictionary<int, (int, string, DateTimeOffset?, string[])>();
        foreach (var issue in await github.LabelledIssuesAsync(path, DeferredRoutes.FollowUpLabel, cancellationToken))
        {
            found[issue.Number] = (issue.Number, issue.Title, issue.CreatedAt, issue.Labels ?? []);
        }
        foreach (var issue in await github.IssuesAsync(path, cancellationToken))
        {
            if (issue.Title.StartsWith(TitlePrefix, StringComparison.Ordinal) && !found.ContainsKey(issue.Number))
            {
                // Read once per issue: a creation time never changes.
                if (!_createdAt.TryGetValue((path, issue.Number), out var created))
                {
                    created = (await github.IssueNowAsync(path, issue.Number, cancellationToken))?.CreatedAt;
                    if (created is not null)
                    {
                        _createdAt[(path, issue.Number)] = created;
                    }
                }
                found[issue.Number] = (issue.Number, issue.Title, created, issue.Labels);
            }
        }
        return [.. found.Values];
    }

    private readonly IssueOpeners? _openers = github is null ? null : new IssueOpeners(github, time);

    /// <summary>
    /// The follow-ups that are the repo's own: labelled, which takes a say in the repo, or titled so by somebody who has one (<see cref="RepoVoices"/>). A title is anybody's
    /// to give, and a ring offers the issue a flight.
    /// </summary>
    private async Task<List<(int Number, string Title, DateTimeOffset? CreatedAt, string[] Labels)>> OwnAsync(string path, List<(int Number, string Title, DateTimeOffset? CreatedAt, string[] Labels)> issues,
        CancellationToken cancellationToken)
    {
        var own = new List<(int Number, string Title, DateTimeOffset? CreatedAt, string[] Labels)>();
        foreach (var issue in issues)
        {
            if (issue.Labels.Contains(DeferredRoutes.FollowUpLabel, StringComparer.OrdinalIgnoreCase) || _openers is null || await _openers.HaveASayAsync(path, issue.Number, cancellationToken))
            {
                own.Add(issue);
            }
        }
        return own;
    }

    /// <summary>Rings once per issue, deduped by the card's subject.</summary>
    private void Ring(string repo, string path, int number, string title)
    {
        var subject = $"follow-up:{repo}#{number}";
        // A card the node closed itself (settled) does not stop a new ring; one the person dismissed does.
        if (state.Cards().Any(c => c.Kind == RingKind && c.Subject == subject && (c.State == CardState.Open || c.ClosedBy != "node")) || !_rung.Add(subject))
        {
            return;
        }
        state.RaiseCard(CardBin.ForYou, RingKind, subject, $"Follow-up issue {repo}#{number} has had no flight for over a day",
            $"{title}\n\nNothing picks it up until a flight is created on it: mcp__pilot__flight_create {number} --repo {repo}",
            choices: [new CardChoice { Label = "Create its flight", Verb = Verbs.CreateFlight, Target = Verbs.RepoTarget(path), Args = [number.ToString(System.Globalization.CultureInfo.InvariantCulture)] }]);
    }
}
