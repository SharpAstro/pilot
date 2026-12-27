using Microsoft.Extensions.Hosting;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// Keeps the node's <see cref="PullRequestsRow"/>: the open PRs of the repos pilot works in, no more (<see cref="TrackedRepos"/>:
/// the <see cref="RepoCatalog"/>'s clones with a GitHub origin, and any repo a flight or PR review of this node has been in),
/// read in as few batched GitHub searches as the query length limit allows (<see cref="IGitHub.OpenPullRequestsInAsync"/>) every
/// <see cref="Interval"/> and on a <see cref="Verbs.RefreshPullRequests"/>, and put on the event stream for every client. The row says
/// what the read cost in GraphQL points, and the log line of each read too. A batch that fails keeps the PRs last read of its repos
/// and says so for each of its orgs in <see cref="PullRequestsRow.Errors"/>, never failing the rest; a read GitHub's rate limit stops
/// keeps what was read before, says so in <see cref="PullRequestsRow.Note"/>, and nothing is read again until the limit resets. One
/// refresh runs at a time, and one asked for while another runs gets that one's answer.
/// </summary>
public sealed class PullRequestWatch(NodeState state, RepoCatalog repos, IGitHub github, TimeProvider time) : BackgroundService
{
    /// <summary>How long a rate-limited watch waits when GitHub does not say when its points come back.</summary>
    public static readonly TimeSpan UnknownReset = TimeSpan.FromMinutes(5);

    /// <summary>The node's view of GitHub's GraphQL budget, which a rate limit met by a search marks refused until its reset (#1403). Its own on the watch's clock by default, so a test never marks the process-wide one; the node wires the shared budget.</summary>
    public GhBudget Budget { get; init; } = new GhBudget(time);

    private readonly object _gate = new();
    private Task<PullRequestsRow?>? _running;
    private bool _runningAsked;
    private bool _runningLive;
    private DateTimeOffset? _lastLive;
    private string? _viewer;
    private DateTimeOffset? _limitedUntil;
    private DateTimeOffset? _lastRead;
    private bool _opened;
    private CancellationTokenSource? _sleeping;
    private PageViews _views = new();

    /// <summary>Where this says what it would have said on stderr: the node's log (pilot #416), nothing for one built without.</summary>
    public TextWriter Error { get; set; } = TextWriter.Null;

    /// <summary>This node's machine name: the <see cref="PullRequestRepoRead.By"/> of each repo it reads.</summary>
    public string Machine { get; init; } = "";

    /// <summary>
    /// The other nodes of the fleet (#834): before each read the watch asks each reachable one for its PR read and takes the repos
    /// <see cref="PrReadShare"/> says it may, searching GitHub only for the rest. A node that is held here but not of the fleet
    /// (<see cref="IFleetPeer.InFleet"/>) is not asked. Null: this node reads every repo itself.
    /// </summary>
    public IFleet? Fleet { get; init; }

    /// <summary>The peers' latest PR reads kept from their event streams (#834): taken first, so only a peer it holds nothing of is asked at read time. Null: every peer is asked.</summary>
    public PeerPullRequests? Held { get; init; }

    /// <summary>The file of the open PRs' heads the status line reads (#1809), written after every read; null writes nothing.</summary>
    public PrHeadsFile? Heads { get; init; }

    /// <summary>The repos (<c>owner/name</c>) a flight in the flying state is in: the ones this node flies in.</summary>
    public static HashSet<string> FlyingRepos(FlightRow[] flights) =>
        new(flights.Where(f => f.State == FlightState.Flying).Select(f => RepoCatalog.GitHubOf(Path.Combine(f.RepoPath, ".git"))).OfType<string>(), StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Said after each read: the repos it answered for (a repo whose batch failed or was stopped is not among them) and their open PRs, labels included, whichever node of the fleet read them. A shared list saves the
    /// reading and decides nothing: a listener that acts on a PR reads that one PR itself first. Listeners must not block.
    /// </summary>
    public event Action<string[], PullRequestRow[]>? Looked;

    /// <summary>As <see cref="Looked"/>, said of the repos this node searched GitHub for itself in that read alone, for a listener that leaves the rest to the node that read them.</summary>
    public event Action<string[], PullRequestRow[]>? LookedHere;

    /// <summary>How long it waits between reads while a client shows the Pull requests page.</summary>
    public TimeSpan Interval { get; init; } = DefaultInterval;

    /// <summary>The default <see cref="Interval"/>.</summary>
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromSeconds(60);

    /// <summary>How old the read of a repo a live interactive session works in may get before it is read again alone (#1809), whatever the idle interval.</summary>
    public TimeSpan LiveInterval { get; init; } = DefaultLiveInterval;

    /// <summary>The default <see cref="LiveInterval"/>.</summary>
    public static readonly TimeSpan DefaultLiveInterval = TimeSpan.FromSeconds(60);

    /// <summary>How old the read of a repo this node flies in (<see cref="FlyingRepos"/>) may get before the live read takes it again (#1810): RepoWatch's interval, so RepoWatch never lists it itself.</summary>
    public TimeSpan FlyingInterval { get; init; } = RepoWatch.DefaultInterval;

    /// <summary>The counter scope of a live read's search, so the gh counter shows its calls apart from the full read's. Its count covers both the live sessions' repos and the flying repos, which share one search.</summary>
    public const string LiveScope = "PullRequestWatch.LiveSessions";

    /// <summary>How long it waits between reads while no client does (<see cref="NodeSettings.PrWatchIdleKey"/>); asked at each wait, so a saved setting counts. Unset, it is <see cref="Interval"/>: the node sets it.</summary>
    public Func<TimeSpan>? Idle { get; init; }

    /// <summary>The pages the node's clients show: one showing <see cref="ClientPages.PullRequests"/> makes the watch read every <see cref="Interval"/>, and one opening it reads at once.</summary>
    public PageViews Views
    {
        get => _views;
        init
        {
            _views = value;
            value.Changed += (page, shown) =>
            {
                if (page == ClientPages.PullRequests)
                {
                    PageChanged(shown);
                }
            };
        }
    }

    /// <summary>Reads the repos afresh and puts the row on the stream; joins the refresh already running, if one is; asks GitHub nothing while its rate limit holds. Null when the node has no GitHub repo to read.</summary>
    public async Task<PullRequestsRow?> RefreshAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            Task<PullRequestsRow?> joined;
            Task<PullRequestsRow?>? mine = null;
            lock (_gate)
            {
                // A read already running for a person is joined. One on the watch's pace may have taken a peer's read or left a repo to its
                // reader, which a person who asked for fresh PRs must not get, so it is waited out and a read of the person's own follows.
                if (_running is not { } alreadyRunning || _runningAsked)
                {
                    mine = RunAsync("refresh asked", asked: true);
                    joined = mine;
                }
                else
                {
                    joined = alreadyRunning;
                }
            }
            if (mine is not null)
            {
                return await mine.WaitAsync(cancellationToken);
            }
            try
            {
                await joined.WaitAsync(cancellationToken);
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                // The pace's read failed; the person's read is its own.
            }
        }
    }

    /// <summary>The read the watch makes on its pace (a minute while the page is viewed, else the idle interval), here for a test to ask at a time it sets: it may take a peer's read and leave a repo to its reader, as a refresh may not.</summary>
    public Task<PullRequestsRow?> ReadOnPaceAsync(CancellationToken cancellationToken) => RunFullAsync("on pace").WaitAsync(cancellationToken);

    // A full read on the watch's pace: a live read running is waited out first and never answers for it.
    private async Task<PullRequestsRow?> RunFullAsync(string why)
    {
        while (true)
        {
            Task<PullRequestsRow?> running;
            bool mine;
            lock (_gate)
            {
                mine = !_runningLive;
                running = mine ? RunAsync(why) : _running ?? RunAsync(why);
            }
            if (mine)
            {
                return await running;
            }
            try
            {
                await running;
            }
            catch (Exception)
            {
                // The live read's failure is its own; the full read follows.
            }
        }
    }

    // A live read, unless a read is running (the caller waits for that one and counts again).
    private Task<PullRequestsRow?>? TryRunLive()
    {
        lock (_gate)
        {
            if (_running is not null)
            {
                return null;
            }
            _runningAsked = false;
            _runningLive = true;
            return _running = ProcessGate.Run(ReadLiveAsync);
        }
    }

    /// <summary>Wakes the wait in progress to count again, as the idle interval was saved changed.</summary>
    public void PaceChanged() => Wake();

    // A read, or the one already running, which a later ask joins and keeps its reason.
    private Task<PullRequestsRow?> RunAsync(string why, bool asked = false)
    {
        lock (_gate)
        {
            // A background read even when a command asked for it: its gh starts share the budget (ProcessGate), never the command's priority.
            if (_running is null)
            {
                _runningAsked = asked;
                _running = ProcessGate.Run(() => ReadAsync(why, asked));
            }
            return _running;
        }
    }

    private void PageChanged(bool shown)
    {
        if (shown)
        {
            lock (_gate)
            {
                // A read in progress is the one it joins; only when none runs does opening the page ask for one.
                _opened = _running is null || _runningLive;
            }
        }
        Wake();
    }

    private void Wake()
    {
        CancellationTokenSource? sleeping;
        lock (_gate)
        {
            sleeping = _sleeping;
        }
        try
        {
            sleeping?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        try
        {
            while (!stopping.IsCancellationRequested)
            {
                var viewed = Views.Count(ClientPages.PullRequests) > 0;
                bool opened;
                lock (_gate)
                {
                    opened = _opened;
                    _opened = false;
                }
                var fullWait = opened ? TimeSpan.Zero : WaitFor(viewed);
                if (fullWait <= TimeSpan.Zero)
                {
                    try
                    {
                        using (GhCallCounter.Scope("PullRequestWatch"))
                        {
                            await RunFullAsync(opened ? "page opened" : _lastRead is null ? "node started" : viewed ? "page open" : "idle interval").WaitAsync(stopping);
                        }
                    }
                    catch (Exception ex) when (!stopping.IsCancellationRequested)
                    {
                        // A read that failed is not read again at once: the pace goes on from now.
                        _lastRead = time.GetUtcNow();
                        await Error.WriteLineAsync($"pull request watch: one read failed, reading again: {ex.Message}");
                    }
                    continue;
                }
                var liveWait = LiveWait(viewed);
                if (liveWait <= TimeSpan.Zero)
                {
                    try
                    {
                        if (TryRunLive() is { } live)
                        {
                            await live.WaitAsync(stopping);
                        }
                        else
                        {
                            // A refresh is reading: it is waited out, and what is due is counted again.
                            Task<PullRequestsRow?>? other;
                            lock (_gate)
                            {
                                other = _running;
                            }
                            if (other is not null)
                            {
                                await other.WaitAsync(stopping);
                            }
                        }
                    }
                    catch (Exception ex) when (!stopping.IsCancellationRequested)
                    {
                        await Error.WriteLineAsync($"pull request watch: one live read failed, reading again later: {ex.Message}");
                    }
                    continue;
                }
                var wait = fullWait < liveWait ? fullWait : liveWait;
                using var sleeping = CancellationTokenSource.CreateLinkedTokenSource(stopping);
                lock (_gate)
                {
                    _sleeping = sleeping;
                    // Opened between the check above and here: it is not slept through.
                    if (_opened)
                    {
                        // Not left for Wake to cancel once the using above has disposed it.
                        _sleeping = null;
                        continue;
                    }
                }
                try
                {
                    await Task.Delay(wait, time, sleeping.Token);
                }
                catch (OperationCanceledException) when (!stopping.IsCancellationRequested)
                {
                    // Woken: the page opened or closed, or the idle interval was saved; what is due is counted again.
                }
                finally
                {
                    lock (_gate)
                    {
                        _sleeping = null;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
        }
    }

    // How long until the next read: a minute (or the idle interval) after the last, and no sooner than a rate limit resets.
    private TimeSpan WaitFor(bool viewed)
    {
        var now = time.GetUtcNow();
        var due = _lastRead is { } last ? last + (viewed ? Interval : Idle?.Invoke() ?? Interval) : now;
        if (_limitedUntil is { } until && until > due)
        {
            due = until;
        }
        return due - now;
    }

    private string[] LiveRepos(DateTimeOffset now) => LiveSessionRepos.Of(state.Sessions(), now);

    // The repos the live read covers, each with the interval its stamp may reach: live sessions' repos at LiveInterval, flying repos at
    // FlyingInterval (the shorter when a repo is both), owner/name only, each once.
    private Dictionary<string, TimeSpan> LiveSet(DateTimeOffset now, FlightRow[] flights)
    {
        var set = new Dictionary<string, TimeSpan>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in LiveRepos(now).Where(r => OwnerOf(r) is not null))
        {
            set[r] = LiveInterval;
        }
        foreach (var r in FlyingRepos(flights).Where(r => OwnerOf(r) is not null))
        {
            set[r] = set.TryGetValue(r, out var live) && live < FlyingInterval ? live : FlyingInterval;
        }
        return set;
    }

    // How long until a live repo's read is older than LiveInterval (zero: now); with no live repo, a LiveInterval, to count them again.
    // A shown Pull requests page reads every Interval, which stamps the live repos, so no live read falls due then.
    private TimeSpan LiveWait(bool viewed)
    {
        if (viewed && Interval <= LiveInterval)
        {
            return TimeSpan.MaxValue;
        }
        var now = time.GetUtcNow();
        var live = LiveSet(now, state.Flights());
        if (live.Count == 0)
        {
            return LiveInterval;
        }
        var stamps = (state.PullRequests()?.RepoReads ?? []).GroupBy(s => s.Repo, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Max(s => s.ReadAt), StringComparer.OrdinalIgnoreCase);
        var due = live.Select(r => stamps.TryGetValue(r.Key, out var at) ? at + r.Value : now).Min();
        // A failed or empty live read is tried again no sooner than an interval later, and nothing is asked before a limit resets.
        if (_lastLive is { } last && last + LiveInterval > due)
        {
            due = last + LiveInterval;
        }
        if (_limitedUntil is { } until && until > due)
        {
            due = until;
        }
        return due - now;
    }

    /// <summary>
    /// The GitHub <c>owner/name</c> of every repo pilot works in, sorted, each once: the repo of every flight, landed ones too
    /// (its legs flew in it), the repo of every archived flight (PIL1774), and every repo a PR review was run on. Nothing org-wide, and not every clone under the repo roots:
    /// a root that holds other people's clones (WebAssembly's wabt and wasi-libc, a work org's repos) listed all their PRs,
    /// which pilot never touched (the owner, 2026-10-29: "why do we have web assembly in here?").
    /// </summary>
    public static string[] TrackedRepos(FlightRow[] flights, PrReviewRow[] reviews, IEnumerable<string> archivedRepoPaths) =>
    [
        .. flights.Select(f => f.RepoPath).Concat(archivedRepoPaths).Distinct(StringComparer.OrdinalIgnoreCase).Select(p => RepoCatalog.GitHubOf(Path.Combine(p, ".git")))
            .Concat(reviews.Select(r => r.Repo))
            .OfType<string>()
            .Where(r => OwnerOf(r) is not null)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase),
    ];

    private async Task<PullRequestsRow?> ReadAsync(string why, bool asked)
    {
        try
        {
            var flights = state.Flights();
            var catalog = repos.Repos();
            // The repos flown and reviewed in, and the ones the catalog tracks besides (an idea, a PILOT.md): one rule with the repo read.
            var tracked = TrackedRepos(flights, state.PrReviews(), state.ArchivedFlightsByRepo().Keys)
                .Concat(repos.Tracked().Select(r => r.GitHub).OfType<string>().Where(r => OwnerOf(r) is not null))
                // The repos live interactive sessions work in (#1809), a clone outside the catalog included: read and kept while a session is active there.
                .Concat(LiveRepos(time.GetUtcNow()).Where(r => OwnerOf(r) is not null))
                .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
            var orgs = tracked.Select(r => OwnerOf(r)).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
            var held = state.PullRequests();
            // A node with no GitHub repo has nothing to say, and says nothing until it has.
            if (tracked.Length == 0 && held is null)
            {
                return null;
            }
            // What was read of a repo before stands where it is not read now; a repo no longer tracked is gone with its PRs.
            var scope = new HashSet<string>(tracked, StringComparer.OrdinalIgnoreCase);
            var heldPrs = (held?.PullRequests ?? []).Where(p => scope.Contains(p.Repo)).ToArray();
            var now = time.GetUtcNow();
            var closedSince = now - ClosedWindow;
            var heldClosed = (held?.Closed ?? []).Where(c => scope.Contains(c.Repo) && !IsOlder(c, closedSince)).ToArray();

            if (_limitedUntil is { } until && now < until && held is not null)
            {
                // Rate-limited and not reset yet: GitHub is asked nothing, and the row shows what it held (less any repo no longer
                // tracked), as old as it is.
                var waiting = held with { Orgs = orgs, PullRequests = [.. heldPrs.Select(p => p with { Flight = FlightOf(p, catalog, flights) })], Closed = heldClosed, Cost = 0 };
                state.PutPullRequests(waiting);
                await SaveHeadsAsync(waiting);
                return waiting;
            }
            _limitedUntil = null;

            var prs = new List<PullRequestRow>();
            var read = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var errors = new List<PullRequestsError>();
            var gone = new HashSet<(string Repo, int Number)>(GoneComparer.Instance);
            var closed = new List<ClosedPullRequest>();
            var cost = 0;
            var closedCost = 0;
            int? remaining = null;
            DateTimeOffset? limitedUntil = null;
            // The fleet shares the read (#834): a repo a peer read freshly is taken from its row, one left to its chosen reader keeps what
            // was held, and only the rest is searched. Merges, labels and a flight's own reads never come through here.
            // Known means read before, its PRs or its stamp showing it: a repo with no open PRs has a stamp only.
            var known = new HashSet<string>(heldPrs.Select(p => p.Repo).Concat((held?.RepoReads ?? []).Select(s => s.Repo).Where(scope.Contains)), StringComparer.OrdinalIgnoreCase);
            var plans = await PlanAsync(tracked, flights, now, known, asked);
            var taken = plans.OfType<PrReadPlan.Taken>().ToArray();
            var readHere = plans.OfType<PrReadPlan.ReadHere>().Select(p => p.Repo).ToArray();
            var searches = PullRequestSearch.Batches(readHere);
            foreach (var batch in searches)
            {
                // The points are spent: the batches left wait for them, rather than being refused one by one.
                if (limitedUntil is not null)
                {
                    break;
                }
                try
                {
                    var answer = await github.OpenPullRequestsInAsync(batch, closedSince, CancellationToken.None);
                    prs.AddRange(answer.PullRequests);
                    closed.AddRange(answer.Closed);
                    gone.UnionWith(answer.Gone.Select(g => (g.Repo, g.Number)));
                    read.UnionWith(batch);
                    cost += answer.Cost;
                    closedCost += answer.ClosedCost;
                    remaining = answer.Remaining ?? remaining;
                    if (answer.Remaining == 0)
                    {
                        limitedUntil = answer.ResetAt ?? now + UnknownReset;
                    }
                }
                catch (RateLimitedException ex)
                {
                    limitedUntil = ex.ResetAt ?? now + UnknownReset;
                    remaining = 0;
                    // The refusal is the whole node's to heed, not only this watch's: every gh call that spends points waits for the reset too (#1403).
                    Budget.Refused(ex.ResetAt);
                    await Error.WriteLineAsync($"pull request watch: rate-limited, not reading again until {limitedUntil:u}: {ex.Message}");
                }
                catch (Exception ex) when (ex is FlightException or HttpRequestException or IOException or System.ComponentModel.Win32Exception)
                {
                    errors.AddRange(batch.Select(r => OwnerOf(r)).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).Select(org => new PullRequestsError { Org = org, Message = ex.Message }));
                    await Error.WriteLineAsync($"pull request watch: a search of {batch.Length} repos failed: {ex.Message}");
                }
            }
            _limitedUntil = limitedUntil;
            var searched = new HashSet<string>(read, StringComparer.OrdinalIgnoreCase);
            foreach (var share in taken)
            {
                prs.AddRange(share.PullRequests);
                // A peer on the previous version sends a row with no Closed, so a repo taken from it shows no closed PRs until this
                // node reads it itself: fine during a rolling update.
                closed.AddRange(share.Closed);
                read.Add(share.Repo);
            }
            // A PR the search listed but whose own state is merged or closed is not open: out of this read, out of a peer's taken row
            // (which may predate the merge), and out of what is held for a repo not read.
            // The count is what the search named in Gone. The search itself never returns a row for such a PR, and a Gone PR's repo is
            // always read, so the two filters below drop nothing today; they stand for a peer's share or held row that still carries one.
            var dropped = gone.Count;
            prs.RemoveAll(p => gone.Contains((p.Repo, p.Number)));
            var fresh = prs.ToArray();
            // Not read this time (its batch failed, or the limit stopped it): what was read of it before stands, under the error or note.
            var kept = heldPrs.Where(p => !read.Contains(p.Repo)).ToArray();
            prs.AddRange(kept.Where(p => !gone.Contains((p.Repo, p.Number))));

            // Each repo read now is stamped by this node; one kept from before keeps its old stamp.
            var flying = FlyingRepos(flights);
            var stamps = (held?.RepoReads ?? []).Where(s => scope.Contains(s.Repo) && !read.Contains(s.Repo))
                .Concat(read.Select(r => taken.FirstOrDefault(t => string.Equals(t.Repo, r, StringComparison.OrdinalIgnoreCase)) is { } share
                    ? new PullRequestRepoRead(r, share.ReadAt, share.By, flying.Contains(r))
                    : new PullRequestRepoRead(r, now, Machine, flying.Contains(r))))
                .OrderBy(s => s.Repo, StringComparer.OrdinalIgnoreCase).ToArray();
            // The closed PRs: this read's for a repo read, what was held for one not read; one closed over 7 days ago is dropped, and one
            // listed open too (the index lags) stays open only.
            var openUrls = prs.Select(p => p.Url).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var closedRows = ClosedOf(closed.Concat(heldClosed.Where(c => !read.Contains(c.Repo))), closedSince, openUrls);
            var row = new PullRequestsRow
            {
                RepoReads = stamps,
                Orgs = orgs,
                PullRequests = [.. prs.Select(p => p with { Flight = FlightOf(p, catalog, flights) })],
                Closed = closedRows,
                Errors = [.. errors.Distinct()],
                Cost = cost,
                RateRemaining = remaining,
                Note = limitedUntil is { } reset ? $"Rate-limited by GitHub until {reset.UtcDateTime:HH:mm} UTC: showing what was last read, reading again then" : null,
                ReadAt = now,
                Viewer = await ViewerAsync(),
            };
            await Error.WriteLineAsync($"pull request watch: {(taken.Length > 0 ? $"{taken.Length} {(taken.Length == 1 ? "repo" : "repos")} from peers, " : "")}{readHere.Length} read here in "
                + $"{searches.Length} {(searches.Length == 1 ? "search" : "searches")}, {cost} GraphQL {(cost == 1 ? "point" : "points")}"
                + $"{(dropped > 0 ? $", {dropped} merged or closed dropped" : "")}"
                + ClosedWords(closedRows.Length, closedCost)
                + $"{(remaining is { } left ? $", {left} left" : "")} ({why})");
            state.PutPullRequests(row);
            await SaveHeadsAsync(row);
            await SayLookedAsync(read, searched, fresh);
            return row;
        }
        finally
        {
            lock (_gate)
            {
                _lastRead = time.GetUtcNow();
                _running = null;
                _runningAsked = false;
                _runningLive = false;
            }
        }
    }

    // The live read (#1809): only the repos live interactive sessions work in, in one search, merged into the held row so every other
    // repo's PRs, stamps and errors and the row's ReadAt stay as held. It never moves the full read's pace.
    private async Task<PullRequestsRow?> ReadLiveAsync()
    {
        try
        {
            var now = time.GetUtcNow();
            var flights = state.Flights();
            var liveSessions = LiveRepos(now).Where(r => OwnerOf(r) is not null).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var flyingOnly = FlyingRepos(flights).Where(r => OwnerOf(r) is not null && !liveSessions.Contains(r, StringComparer.OrdinalIgnoreCase)).Order(StringComparer.OrdinalIgnoreCase).ToArray();
            var live = LiveSet(now, flights).Keys.Order(StringComparer.OrdinalIgnoreCase).ToArray();
            var covered = $"(live: {string.Join(", ", liveSessions)}; flying: {string.Join(", ", flyingOnly)})";
            var held = state.PullRequests();
            if (live.Length == 0 || held is null)
            {
                return held;
            }
            if ((_limitedUntil is { } until && now < until) || (Budget.HeldUntil() is { } budgetUntil && now < budgetUntil))
            {
                return held;
            }
            var catalog = repos.Repos();
            var prs = new List<PullRequestRow>();
            var read = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var gone = new HashSet<(string Repo, int Number)>(GoneComparer.Instance);
            var closed = new List<ClosedPullRequest>();
            var closedSince = now - ClosedWindow;
            var cost = 0;
            var closedCost = 0;
            int? remaining = null;
            DateTimeOffset? limitedUntil = null;
            var searches = PullRequestSearch.Batches(live);
            foreach (var batch in searches)
            {
                if (limitedUntil is not null)
                {
                    break;
                }
                try
                {
                    PullRequestSearch.Read answer;
                    using (GhCallCounter.Scope(LiveScope))
                    {
                        answer = await github.OpenPullRequestsInAsync(batch, closedSince, CancellationToken.None);
                    }
                    prs.AddRange(answer.PullRequests);
                    closed.AddRange(answer.Closed);
                    closedCost += answer.ClosedCost;
                    gone.UnionWith(answer.Gone.Select(g => (g.Repo, g.Number)));
                    read.UnionWith(batch);
                    cost += answer.Cost;
                    remaining = answer.Remaining ?? remaining;
                    if (answer.Remaining == 0)
                    {
                        limitedUntil = answer.ResetAt ?? now + UnknownReset;
                    }
                }
                catch (RateLimitedException ex)
                {
                    limitedUntil = ex.ResetAt ?? now + UnknownReset;
                    remaining = 0;
                    Budget.Refused(ex.ResetAt);
                    await Error.WriteLineAsync($"pull request watch: rate-limited, not reading again until {limitedUntil:u}: {ex.Message} {covered}");
                }
                catch (Exception ex) when (ex is FlightException or HttpRequestException or IOException or System.ComponentModel.Win32Exception)
                {
                    await Error.WriteLineAsync($"pull request watch: a live search of {batch.Length} repos failed, the held row stays: {ex.Message}");
                }
            }
            if (limitedUntil is not null)
            {
                _limitedUntil = limitedUntil;
            }
            if (read.Count == 0)
            {
                return held;
            }
            var fresh = prs.Where(p => !gone.Contains((p.Repo, p.Number))).Select(p => p with { Flight = FlightOf(p, catalog, flights) }).ToArray();
            var flying = FlyingRepos(flights);
            var openUrls = held.PullRequests.Where(p => !read.Contains(p.Repo)).Concat(fresh).Select(p => p.Url).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var closedRows = ClosedOf(closed.Concat(held.Closed.Where(c => !read.Contains(c.Repo))), closedSince, openUrls);
            var row = held with
            {
                PullRequests = [.. held.PullRequests.Where(p => !read.Contains(p.Repo)).Concat(fresh)],
                Closed = closedRows,
                RepoReads = [.. held.RepoReads.Where(s => !read.Contains(s.Repo)).Concat(read.Select(r => new PullRequestRepoRead(r, now, Machine, flying.Contains(r))))
                    .OrderBy(s => s.Repo, StringComparer.OrdinalIgnoreCase)],
                Orgs = [.. held.Orgs.Concat(read.Select(r => OwnerOf(r)).OfType<string>()).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)],
                RateRemaining = remaining ?? held.RateRemaining,
                Note = limitedUntil is { } reset ? $"Rate-limited by GitHub until {reset.UtcDateTime:HH:mm} UTC: showing what was last read, reading again then" : held.Note,
            };
            await Error.WriteLineAsync($"pull request watch: {read.Count} read here in {searches.Length} {(searches.Length == 1 ? "search" : "searches")}, "
                + $"{cost} GraphQL {(cost == 1 ? "point" : "points")}{ClosedWords(closedRows.Count(c => read.Contains(c.Repo)), closedCost)}{(remaining is { } left ? $", {left} left" : "")} {covered}");
            state.PutPullRequests(row);
            await SaveHeadsAsync(row);
            await SayLookedAsync(read, read, fresh);
            return row;
        }
        finally
        {
            lock (_gate)
            {
                // The full read's pace (_lastRead) is not moved: only the live read's own retry spacing.
                _lastLive = time.GetUtcNow();
                _running = null;
                _runningAsked = false;
                _runningLive = false;
            }
        }
    }

    // Tells the listeners of one read: all it answered for, and what of that this node searched itself.
    private async Task SayLookedAsync(HashSet<string> read, HashSet<string> searched, PullRequestRow[] prs)
    {
        try
        {
            Looked?.Invoke([.. read], prs);
            LookedHere?.Invoke([.. searched], [.. prs.Where(p => searched.Contains(p.Repo))]);
        }
        catch (Exception ex)
        {
            await Error.WriteLineAsync($"pull request watch: a listener of the read failed: {ex.Message}");
        }
    }

    /// <summary>How long a merged or closed PR stays on the row.</summary>
    public static readonly TimeSpan ClosedWindow = TimeSpan.FromDays(7);

    private static bool IsOlder(ClosedPullRequest c, DateTimeOffset since) => c.ClosedAt is { } at && at < since;

    // One entry per PR (the first listed wins: a read's own before what was held), none closed before the bound, none that is open too.
    private static ClosedPullRequest[] ClosedOf(IEnumerable<ClosedPullRequest> closed, DateTimeOffset since, HashSet<string> openUrls) =>
        [.. closed.Where(c => !IsOlder(c, since) && !openUrls.Contains(c.Url)).DistinctBy(c => c.Url, StringComparer.OrdinalIgnoreCase)
            .OrderBy(c => c.Repo, StringComparer.OrdinalIgnoreCase).ThenBy(c => c.Number)];

    // ", 46 merged or closed in 7 days (+1 point)": what the closed PRs added is the points of the calls that asked only for them.
    // A read that found none and paid nothing for them says nothing, so the line stays as it was.
    private static string ClosedWords(int count, int points) =>
        count == 0 && points == 0 ? "" : $", {count} merged or closed in 7 days (+{points} {(points == 1 ? "point" : "points")})";

    // The status line's file (#1809): after every read; a write that fails is said and never fails the read.
    private async Task SaveHeadsAsync(PullRequestsRow row)
    {
        // The row the state holds after the put: it has the PRs the node saw merge taken out, so the file never disagrees with it.
        if (Heads?.Save(state.PullRequests() ?? row, time.GetUtcNow()) is { } why)
        {
            await Error.WriteLineAsync($"pull request watch: could not write pr-heads.json: {why}");
        }
    }

    // What each repo's read is to be (#834): the peers asked in parallel, each within the fleet's read budget; one that fails is not counted.
    // A read a person asked for (a refresh) takes only a peer's read a few seconds old, and leaves nothing to a reader.
    private async Task<PrReadPlan[]> PlanAsync(string[] tracked, FlightRow[] flights, DateTimeOffset now, HashSet<string> known, bool asked)
    {
        var peers = Fleet?.Peers().Where(p => p.InFleet).ToList() ?? [];
        if (peers.Count == 0)
        {
            return [.. tracked.Select(r => (PrReadPlan)new PrReadPlan.ReadHere(r))];
        }
        var answers = await Task.WhenAll(peers.Select(async peer =>
        {
            try
            {
                if (Held?.RowOf(peer.Name) is { } kept)
                {
                    return new PrReadPeer(peer.Name, kept, [.. kept.RepoReads.Where(s => s.Flying).Select(s => s.Repo)]);
                }
                // A peer whose stream has been down past one pace is being tried by the cache, on its backoff: it is not asked
                // again at every read, and its repos are read here until its stream is up.
                if (Held?.IsDown(peer.Name) == true)
                {
                    return null;
                }
                using var budget = new CancellationTokenSource(HeldTokenFleet.ReadBudget, time);
                var row = (await peer.LoadAsync(budget.Token).WaitAsync(budget.Token)).PullRequests;
                return new PrReadPeer(peer.Name, row, [.. (row?.RepoReads ?? []).Where(s => s.Flying).Select(s => s.Repo)]);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                await Error.WriteLineAsync($"pull request watch: peer {peer.Name} did not answer, not counted: {ex.Message}");
                return null;
            }
        }));
        if (asked)
        {
            // Only a peer's read younger than FreshForRefresh is taken; nothing is left to a reader, the rest is searched here.
            return [.. PrReadShare.Plan(Machine, tracked, FlyingRepos(flights), FreshForRefresh, now, [.. answers.OfType<PrReadPeer>()], [])
                .Select(p => p is PrReadPlan.LeftTo l ? new PrReadPlan.ReadHere(l.Repo) : p)];
        }
        return PrReadShare.Plan(Machine, tracked, FlyingRepos(flights), Pace(), now, [.. answers.OfType<PrReadPeer>()], known);
    }

    /// <summary>How old a peer's read may be for a refresh a person asked for to take it instead of reading GitHub.</summary>
    public static readonly TimeSpan FreshForRefresh = TimeSpan.FromSeconds(5);

    /// <summary>One pace for the watch: a minute while a client views the page, else the idle interval. The peers' held rows age by it too.</summary>
    public TimeSpan Pace() => Views.Count(ClientPages.PullRequests) > 0 ? Interval : Idle?.Invoke() ?? Interval;

    // The login gh reads as, asked until it answers and kept: it does not change while the node runs.
    private async Task<string?> ViewerAsync()
    {
        try
        {
            return _viewer ??= await github.LoginAsync(CancellationToken.None);
        }
        catch (Exception ex) when (ex is FlightException or HttpRequestException or IOException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    // The flight whose plane's branch is the PR's head, in the clone of the repo the PR is in. A fork's branch is no plane's, whatever its name.
    private static string? FlightOf(PullRequestRow pr, RepoInfo[] catalog, FlightRow[] flights)
    {
        if (pr.Fork == true || pr.Head is not { Length: > 0 } head
            || catalog.FirstOrDefault(r => string.Equals(r.GitHub, pr.Repo, StringComparison.OrdinalIgnoreCase)) is not { } repo)
        {
            return null;
        }
        return flights.FirstOrDefault(f => f.Branch == head && SamePath(f.RepoPath, repo.Path))?.Code;
    }

    private sealed class GoneComparer : IEqualityComparer<(string Repo, int Number)>
    {
        public static readonly GoneComparer Instance = new();

        public bool Equals((string Repo, int Number) a, (string Repo, int Number) b) => a.Number == b.Number && string.Equals(a.Repo, b.Repo, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Repo, int Number) key) => HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(key.Repo), key.Number);
    }

    private static string? OwnerOf(string? repo) => repo?.IndexOf('/') is > 0 and var slash ? repo[..slash] : null;

    private static bool SamePath(string a, string b) =>
        string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}
