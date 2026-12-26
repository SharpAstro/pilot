using Microsoft.Extensions.Hosting;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// Keeps a <see cref="RepoStatus"/> for every repo the <see cref="RepoCatalog"/> lists, read from git and gh (no fetch, no
/// model) and cached with the time it was read, so <c>GET /api/v1/repos/status</c> never waits on them. Every read goes into
/// <see cref="NodeState"/> as a <see cref="ReposRow"/> on the event stream, and a node with no row yet puts one at boot with the
/// repos the catalog knows, each marked <see cref="RepoStatus.Unread"/>. Refreshed every <see cref="Interval"/> from boot, and on demand; never more than one refresh runs at once, and one asked
/// for while another runs gets that one's answer. A git or gh call that fails leaves its part of the repo's status empty
/// and says so in its <see cref="RepoStatus.Errors"/>, never failing the rest. The git half of a round is skipped for whatever
/// the files git keeps say has not moved since the last round (RepoWatch.Git.cs); the GitHub half of a repo with no flight of this node in the air is read on its own stable phase of every <see cref="QuietPasses"/> rounds (#1503), that of any other repo every round.
/// </summary>
public sealed partial class RepoWatch(NodeState state, RepoCatalog repos, Planes planes, IGitHub github, TimeProvider time) : BackgroundService
{
    /// <summary>Where this says what it would have said on stderr: the node's log (pilot #416), nothing for one built without.</summary>
    public TextWriter Error { get; set; } = TextWriter.Null;

    private readonly object _gate = new();
    private Task<RepoStatus[]>? _running;

    // Whether the read running is an explicit refresh's, whose git status is no older than RefreshFresh (#914).
    private bool _runningStrict;
    // The repos a flight of this node is flying in, worked out once per pass (each lookup reads a clone's .git/config).
    private IReadOnlyCollection<string> _flyingRepos = [];
    private RepoStatus[]? _latest;
    private CancellationToken _stopping;

    /// <summary>How often a pass runs (every repo's git half; its GitHub half too, but see <see cref="QuietPasses"/>), unless the GitHub budget stretches it; what <see cref="GhCli.PriorityFresh"/> is set against.</summary>
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromMinutes(3);

    public TimeSpan Interval { get; init; } = DefaultInterval;

    /// <summary>The node's one record of repos with issues disabled (#1763), shared with DesignSync and FollowUpSweep.</summary>
    public required IssuesOff IssuesOff { get; init; }

    /// <summary>This node's code, whose label a look sweeps off issues it does not fly; empty sweeps nothing.</summary>
    public string Machine { get; init; } = "";

    /// <summary>
    /// The node's kept priority reads (<see cref="GhCli.Priorities"/>): when the levels of a read were read, and when a priority was last set
    /// here (#1503). A test gives its own.
    /// </summary>
    internal PriorityReadCache Priorities { get; init; } = GhCli.Priorities;

    /// <summary>How many repos are read at once.</summary>
    public int Parallelism { get; init; } = 4;

    /// <summary>
    /// Every how many passes a repo with no flight of this node in the air is read on GitHub (#1503); 1 reads every repo every pass.
    /// Each such repo has its own phase in the cycle (<see cref="PhaseOf"/>, from its GitHub name), so a pass reads about a third of them
    /// and not all at once. A repo this node flies in is read every pass, and an explicit refresh reads them all. Counted in passes, not time, so a long pass
    /// does not make it every second one; a read is never kept longer than <see cref="KeptLongest"/> times <see cref="Interval"/> times
    /// <see cref="QuietPasses"/>, so a stretched pace (GhBudget.Stretch) cannot leave a page far older than that.
    /// </summary>
    public int QuietPasses { get; init; } = 3;

    /// <summary>The most a kept GitHub read ages, as a multiple of <see cref="QuietPasses"/> intervals.</summary>
    internal const int KeptLongest = 2;

    /// <summary>
    /// The fleet, to ask the chosen reader of a repo for its last whole GitHub read instead of reading the repo here (#1503, <see cref="RepoReadShare"/>);
    /// null: no peer, every repo is read here. Only its machines are asked (<see cref="IFleetPeer.InFleet"/>), never one that is only commanded from here. A function, as the commander that holds the fleet is built after this watch.
    /// </summary>
    public Func<IFleet?>? Fleet { get; init; }

    /// <summary>The peers' PR rows, which say which of them track a repo and fly in it, so which one reads it; null: none is asked.</summary>
    public PeerPullRequests? Held { get; init; }

    /// <summary>How long a peer is given to answer a pass's ask before its repos are read here.</summary>
    public TimeSpan AskBudget { get; init; } = HeldTokenFleet.ReadBudget;

    // The reads taken from peers for the pass running, by GitHub name: each is read at most once, by the repo's own read.
    private IReadOnlyDictionary<string, (RepoGitHubRead Read, string Peer)> _taken = new Dictionary<string, (RepoGitHubRead, string)>();

    // Every clone of the pass running: the label sweep judges an issue by the flights of all clones of its GitHub repo (#2090).
    private RepoInfo[] _catalog = [];

    // The folder names and GitHub names of the tracked clones of the pass running: two clones share rows kept by either name (#2090).
    private HashSet<string> _trackedNames = [];
    private HashSet<string> _trackedGitHubNames = [];

    // Each repo's last whole GitHub read: when, and the PRs and ideas it gave, kept for the passes between (#1503).
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, KeptHalf> _gitHubHalf = new(StringComparer.OrdinalIgnoreCase);

    // Each repo's newest open-issue list, by its folder, and when it was read: what FollowUpSweep counts its follow-ups from (#1503).
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTimeOffset At, MilestoneIssue[] Issues)> _openIssues = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The repo's open issues, labels and creation times with them, as this watch last read them, and when; null for a repo it has not read
    /// (not tracked, not on GitHub, or every read failed). FollowUpSweep takes its follow-ups from it rather than listing the same issues
    /// twice more every half hour, the node's largest GitHub reader after the watch itself (#1503).
    /// A repo with issues disabled has a read too: an empty list, from the shared <see cref="IssuesOff"/> record (#1763).
    /// </summary>
    public (DateTimeOffset At, MilestoneIssue[] Issues)? OpenIssuesOf(string repoPath) =>
        _openIssues.TryGetValue(IssuesKey(repoPath), out var read) ? read : null;

    // Each repo's last whole GitHub read as GitHub gave it, by its owner/name: what a granted peer is answered from (#1503). One immutable record, written whole.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, RepoGitHubRead> _rawReads = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// This watch's last whole GitHub read of each of <paramref name="repos"/> (<c>owner/name</c>); a repo it has no whole read of (never read, a read
    /// that failed, or not tracked) is left out. It reads nothing and changes nothing: a granted peer takes it instead of reading the repo again (#1503).
    /// </summary>
    public RepoGitHubRead[] RawReadsOf(IEnumerable<string> repos) =>
        [.. repos.Select(r => r.Trim()).Where(r => r.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Select(r => _rawReads.TryGetValue(r, out var read) ? read : null).OfType<RepoGitHubRead>()];

    private static RepoGitHubIssue Wire(MilestoneIssue i) => new()
    {
        Number = i.Number,
        Title = i.Title,
        Body = i.Body,
        Open = i.Open,
        Milestone = i.Milestone,
        CreatedAt = i.CreatedAt,
        UpdatedAt = i.UpdatedAt,
        Author = i.Author,
        Url = i.Url,
        Labels = i.Labels ?? [],
        Priority = i.Priority,
    };

    private static RepoGitHubMilestone Wire(Milestone m) => new()
    {
        Number = m.Number,
        Title = m.Title,
        DueOn = m.DueOn,
        Description = m.Description,
        OpenIssues = m.OpenIssues,
        ClosedIssues = m.ClosedIssues,
    };

    private static MilestoneIssue Unwire(RepoGitHubIssue i) => new(i.Number, i.Title, i.Body, i.Open, i.Milestone, i.CreatedAt, i.UpdatedAt, i.Author, i.Url, i.Labels, i.Priority);

    private static Milestone Unwire(RepoGitHubMilestone m) => new(m.Number, m.Title, m.DueOn, m.Description, m.OpenIssues, m.ClosedIssues);

    private static string IssuesKey(string repoPath) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(repoPath));

    private readonly TaskCompletionSource _firstPass = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _readAll = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // The count of background passes made (the phase of a quiet repo is taken against it); the first pass is 0.
    private int _pass = -1;
    private bool _keptSeeded;
    // The repos whose GitHub half this watch has read, or tried and failed to, since it started.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _readSince = new(StringComparer.OrdinalIgnoreCase);
    private int _passesDone;

    /// <summary>
    /// Done once this watch has made (or failed) a GitHub read of every repo it tracks since it started, or has made <see cref="QuietPasses"/>
    /// passes, which reads each quiet repo once on its phase (#1503). FollowUpSweep and DesignSync wait for this, not for <see cref="FirstPass"/>:
    /// the first pass after a restart serves the repos not due from the restored row, so it does not hold their open issues, and a sweep that
    /// listed them itself would make the burst the phases exist to avoid.
    /// </summary>
    public Task ReadEveryRepo => _readAll.Task;

    /// <summary>
    /// The phase of a quiet repo in the cycle of <paramref name="quietPasses"/> passes: 0 to <paramref name="quietPasses"/> less one, from its
    /// GitHub name with a fixed FNV-1a (never <c>string.GetHashCode</c>, which differs per process), so it is the same on every pass and restart.
    /// </summary>
    internal static int PhaseOf(string gitHubName, int quietPasses)
    {
        if (quietPasses <= 1)
        {
            return 0;
        }
        var hash = 2166136261u;
        foreach (var c in gitHubName)
        {
            hash = (hash ^ char.ToLowerInvariant(c)) * 16777619u;
        }
        return (int)(hash % (uint)quietPasses);
    }

    /// <summary>
    /// Done once this watch's first pass has run, whether its reads succeeded or not. A node restarts on every beta update, and
    /// FollowUpSweep's first sweep, 45 s after the start, came before the watch had read the repos, so it listed each one itself again
    /// (DE1, 2026-12-02 09:19Z, the first sweep after #1684 reached it); it waits for this first.
    /// </summary>
    public Task FirstPass => _firstPass.Task;

    /// <summary>A repo's last whole GitHub read, kept for the passes between its phases.</summary>
    private sealed record KeptHalf(DateTimeOffset At, PullRequestStatus[] Prs, IdeaRow[] Ideas);

    /// <summary>
    /// The cached statuses, or a first read when there is none yet; a fresh read when <paramref name="refresh"/>.
    /// </summary>
    /// <remarks>A read that fails answers the last good rows, and throws only when there is no row at all (#2090): the row says why.</remarks>
    public async Task<RepoStatus[]> StatusAsync(bool refresh, CancellationToken cancellationToken)
    {
        if (!refresh && _latest is { } cached)
        {
            return cached;
        }
        try
        {
            return await RefreshAsync(cancellationToken, strict: refresh);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !cancellationToken.IsCancellationRequested && !_stopping.IsCancellationRequested)
        {
            if ((_latest ?? state.Repos()?.Repos) is { } last)
            {
                return last;
            }
            throw;
        }
    }

    /// <summary>
    /// Reads every repo afresh; joins the refresh already running, if one is. <paramref name="strict"/> (an explicit
    /// <c>pilot repos --refresh</c>, a pull) re-reads every repo's git status unless it was read within <see cref="RefreshFresh"/>,
    /// where a background read keeps it for <see cref="StatusInterval"/> (#914: the 15-minute memory showed a dirty repo as clean).
    /// A strict refresh that finds a background read running waits for it, then reads strictly itself.
    /// </summary>
    public async Task<RepoStatus[]> RefreshAsync(CancellationToken cancellationToken, bool strict = false)
    {
        Task<RepoStatus[]> run;
        Task<RepoStatus[]>? lenient = null;
        lock (_gate)
        {
            if (strict && _running is { } running && !_runningStrict)
            {
                lenient = running;
            }
            // A background read even when a command asked for it: its git starts share the budget (ProcessGate), never the command's priority.
            if (_running is null)
            {
                _runningStrict = strict;
                _running = ProcessGate.Run(ReadAllAsync);
            }
            run = _running;
        }
        if (lenient is not null)
        {
            await lenient.WaitAsync(cancellationToken);
            return await RefreshAsync(cancellationToken, strict: true);
        }
        return await run.WaitAsync(cancellationToken);
    }

    /// <remarks>The seed is put here, not in the background loop, so it is on the stream before anything starts after it.</remarks>
    public override Task StartAsync(CancellationToken cancellationToken)
    {
        Seed();
        return base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        _stopping = stopping;
        try
        {
            while (!stopping.IsCancellationRequested)
            {
                try
                {
                    using (GhCallCounter.Scope("RepoWatch"))
                    {
                        await RefreshAsync(stopping);
                    }
                }
                catch (Exception ex) when (!stopping.IsCancellationRequested)
                {
                    await Error.WriteLineAsync($"repo watch: one read failed, reading again: {ex.Message}");
                }
                _firstPass.TrySetResult();
                // A quarter of the pace while GitHub's budget is low or refused (#1403): the issue and PR lists are most of what the node spends.
                await Task.Delay(NodeTraffic.Shared.GhBudget.Stretch(Interval), time, stopping);
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
        }
        finally
        {
            // RefreshAsync's WaitAsync returns the moment the node stops, but the read it started (Task.Run, git children
            // in each repo folder) is still ending. Hosting's StopAsync returns when this method does, so wait for that read:
            // a test that deletes a repo folder after disposing the node found it in use (StopGateTests, run 41121644805).
            Task<RepoStatus[]>? running;
            lock (_gate)
            {
                running = _running;
            }
            if (running is not null)
            {
                try
                {
                    await running;
                }
                catch (Exception ex) when (ex is OperationCanceledException or AggregateException or InvalidOperationException)
                {
                }
            }
        }
    }

    /// <summary>Puts the repos the catalog knows, marked not read yet, when the node holds no row (a fresh node; a restored one keeps its last).</summary>
    internal void Seed()
    {
        if (state.Repos() is not null)
        {
            return;
        }
        var known = repos.Repos();
        if (known.Length == 0)
        {
            return;
        }
        var trackedPaths = new HashSet<string>(repos.Tracked().Select(r => r.Path), StringComparer.OrdinalIgnoreCase);
        state.PutRepos(new ReposRow
        {
            Repos = [.. known.Select(r => new RepoStatus
            {
                Name = r.Name, Path = r.Path, GitHub = r.GitHub, Flights = r.Flights, Tracked = trackedPaths.Contains(r.Path), Unread = true,
                // The file in the checkout only: no git run at boot; a repo without it may still have it on origin, which the first read says.
                HasPilotMd = File.Exists(System.IO.Path.Combine(r.Path, RepoCatalog.MarkerFile)) ? true : null,
            })],
            ReadAt = null,
            Since = time.GetUtcNow(),
        });
    }

    private async Task<RepoStatus[]> ReadAllAsync()
    {
        try
        {
            _failedThisPass = false;
            var flights = state.Flights();
            var catalog = repos.Repos();
            _catalog = catalog;
            // Every clone is read from git for the Repos page; only the repos pilot works in are read on GitHub too.
            var tracked = new HashSet<string>(repos.Tracked().Select(r => r.Path), StringComparer.OrdinalIgnoreCase);
            var now = time.GetUtcNow();
            if (!_keptSeeded)
            {
                // A restored node starts from the last row's GitHub reads, so its first pass reads the repos due and not all of them (#1503).
                _keptSeeded = true;
                SeedKept(tracked);
            }
            // An explicit refresh is no pass of the cycle: it reads every repo and the cycle goes on where it was.
            _pass = _runningStrict ? _pass : _pass + 1;
            _flyingRepos = PullRequestWatch.FlyingRepos(flights);
            var trackedClones = catalog.Where(r => tracked.Contains(r.Path)).ToArray();
            _trackedNames = new HashSet<string>(trackedClones.Select(r => r.Name), StringComparer.OrdinalIgnoreCase);
            _trackedGitHubNames = new HashSet<string>(trackedClones.Select(r => r.GitHub).OfType<string>(), StringComparer.OrdinalIgnoreCase);
            var statuses = new RepoStatus[catalog.Length];
            // The asks come first and never inside the loop: one per peer for all the repos left to it, in parallel (#1503).
            _taken = await AskPeersOrNoneAsync(catalog, flights, tracked, now);
            await Parallel.ForEachAsync(Enumerable.Range(0, catalog.Length),
                new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Parallelism), CancellationToken = _stopping },
                async (i, token) => statuses[i] = await ReadOrKeepAsync(catalog[i], flights, now, tracked.Contains(catalog[i].Path), token));
            ForgetGoneRepos(catalog);
            // A clone no longer under a root keeps no memory of its git half.
            foreach (var gone in _memory.Keys.Where(k => !catalog.Any(r => r.Path == k)))
            {
                _memory.TryRemove(gone, out _);
            }
            foreach (var gone in _gitHubHalf.Keys.Where(k => !catalog.Any(r => r.Path == k)))
            {
                _gitHubHalf.TryRemove(gone, out _);
            }
            _latest = statuses;
            state.PutRepos(new ReposRow { Repos = statuses, ReadAt = time.GetUtcNow() });
            Succeeded(PassKey);
            await SettleCardAsync();
            return statuses;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !_stopping.IsCancellationRequested)
        {
            await PassFailedAsync(ex);
            throw;
        }
        finally
        {
            lock (_gate)
            {
                _running = null;
            }
            NoteReadEveryRepo();
        }
    }

    // The repo's kept GitHub half when this pass leaves it unread (null: it is due, or has none to keep).
    private KeptHalf? KeptHalfOf(RepoInfo repo, FlightRow[] flights, bool catalogTracked, DateTimeOffset now) =>
        repo.GitHub is { } gitHubName && catalogTracked && !_runningStrict && QuietPasses > 1
            && !flights.Any(f => f.State != FlightState.Landed)
            && _pass % QuietPasses != PhaseOf(gitHubName, QuietPasses)
            && _gitHubHalf.TryGetValue(repo.Path, out var kept) && now - kept.At < Interval * QuietPasses * KeptLongest
            ? kept
            : null;

    /// <summary>
    /// For each repo due on GitHub this pass whose chosen reader is a peer (<see cref="RepoReadShare"/>), that peer's last whole read of it when it can stand in
    /// for this node's own (<see cref="RepoReadShare.Usable"/>). Each peer is asked once for all its repos, in parallel, within <see cref="AskBudget"/>; one that
    /// fails or is slow is skipped with a line on <see cref="Error"/>, and an explicit refresh asks none.
    /// </summary>
    private async Task<IReadOnlyDictionary<string, (RepoGitHubRead Read, string Peer)>?> AskPeersAsync(RepoInfo[] catalog, FlightRow[] flights, HashSet<string> tracked, DateTimeOffset now)
    {
        var taken = new System.Collections.Concurrent.ConcurrentDictionary<string, (RepoGitHubRead Read, string Peer)>(StringComparer.OrdinalIgnoreCase);
        // Null: no ask was tried, which says nothing about whether one would fail.
        if (_runningStrict)
        {
            return null;
        }
        if (Held is null || Fleet?.Invoke() is not { } fleet)
        {
            return taken;
        }
        // Two clones of one GitHub repo are one question, and its answer serves both (#2090).
        var due = catalog.Where(r => r.GitHub is not null && tracked.Contains(r.Path) && KeptHalfOf(r, [.. flights.Where(f => SamePath(f.RepoPath, r.Path))], true, now) is null)
            .GroupBy(r => r.GitHub ?? throw new InvalidOperationException("a due repo has no GitHub name"), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.OrdinalIgnoreCase);
        var machines = fleet.Peers().Where(p => p.InFleet).ToList();
        var rows = machines.Select(p => Held.RowOf(p.Name) is { } row ? new PrReadPeer(p.Name, row, [.. row.RepoReads.Where(s => s.Flying).Select(s => s.Repo)]) : null).OfType<PrReadPeer>().ToList();
        if (rows.Count == 0)
        {
            return taken;
        }
        if (due.Count == 0)
        {
            return null;
        }
        var asks = RepoReadShare.Plan(Machine, due.Keys, _flyingRepos, rows).OfType<RepoReadPlan.Ask>().GroupBy(a => a.Peer, StringComparer.OrdinalIgnoreCase).ToList();
        await Task.WhenAll(asks.Select(async group =>
        {
            if (machines.FirstOrDefault(p => string.Equals(p.Name, group.Key, StringComparison.OrdinalIgnoreCase)) is not { } peer)
            {
                return;
            }
            try
            {
                using var budget = new CancellationTokenSource(AskBudget, time);
                using var asking = CancellationTokenSource.CreateLinkedTokenSource(budget.Token, _stopping);
                var answer = await peer.RepoGitHubReadsAsync([.. group.Select(a => a.Repo)], asking.Token).WaitAsync(asking.Token);
                foreach (var read in answer ?? [])
                {
                    if (due.TryGetValue(read.Repo, out var clones) && group.Any(a => string.Equals(a.Repo, read.Repo, StringComparison.OrdinalIgnoreCase))
                        && RepoReadShare.Usable(read, read.Repo, now, HeldPullRequests.Bound(_flyingRepos.Contains(read.Repo, StringComparer.OrdinalIgnoreCase), Interval, QuietPasses),
                            // A priority set in either clone makes the peer's levels old.
                            _rawReads.TryGetValue(read.Repo, out var own) ? own.ReadAt : null, clones.Max(c => Priorities.LastDropAt(c.Path))))
                    {
                        taken[read.Repo] = (read, peer.Name);
                    }
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException && !_stopping.IsCancellationRequested)
            {
                await Error.WriteLineAsync($"repo watch: peer {peer.Name} did not give its GitHub reads of {group.Count()} repos, reading them here: {ex.Message}");
            }
        }));
        return taken;
    }

    /// <summary>Puts each tracked repo's PRs and ideas from the restored row into the kept reads, aged from when GitHub was last read (never the row's own time).</summary>
    private void SeedKept(HashSet<string> tracked)
    {
        foreach (var r in state.Repos()?.Repos ?? [])
        {
            if (r is { GitHub: not null, Unread: false, GitHubReadAt: { } at } && tracked.Contains(r.Path))
            {
                _gitHubHalf.TryAdd(r.Path, new KeptHalf(at, r.PullRequests, r.Ideas));
            }
        }
    }

    // Counted after every pass, failed or not: done once each tracked GitHub repo was read (or tried) or QuietPasses passes have gone.
    private void NoteReadEveryRepo()
    {
        if (_readAll.Task.IsCompleted)
        {
            return;
        }
        if (++_passesDone >= Math.Max(1, QuietPasses))
        {
            _readAll.TrySetResult();
            return;
        }
        try
        {
            if (repos.Tracked().Select(r => r.GitHub).OfType<string>().All(_readSince.ContainsKey))
            {
                _readAll.TrySetResult();
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The catalog is what failed the pass: it was counted, and the sweeps wait for QuietPasses passes, never for ever (#2090).
        }
    }

    private async Task<RepoStatus> ReadAsync(RepoInfo repo, FlightRow[] allFlights, DateTimeOffset now, bool catalogTracked, CancellationToken cancellationToken)
    {
        var errors = new List<string>();
        var flights = allFlights.Where(f => SamePath(f.RepoPath, repo.Path)).ToArray();
        var reads = new Reads(errors, cancellationToken);

        Task<T?> Ref<T>(string what, Func<Task<T?>> read) where T : class => reads.Ref(what, read);

        // The git half: kept from the last round while the files it read are as they were (RepoWatch.Git.cs).
        var side = await ReadGitAsync(repo, now, reads, cancellationToken);
        var entries = side.Entries;
        var defaultRef = side.DefaultRef;
        var dirty = side.Dirty;
        var sync = side.Sync;

        var worktrees = new List<WorktreeStatus>();
        foreach (var read in side.Worktrees)
        {
            worktrees.Add(new WorktreeStatus
            {
                Path = read.Entry.Path,
                Branch = read.Entry.Branch,
                Flight = flights.FirstOrDefault(f => SamePath(f.Worktree, read.Entry.Path))?.Code,
                Dirty = read.Dirty ?? false,
                Files = read.Diff?.Files ?? 0,
                Added = read.Diff?.Added ?? 0,
                Removed = read.Diff?.Removed ?? 0,
            });
        }

        var prs = new List<PullRequestStatus>();
        var ideas = new List<IdeaRow>();
        // A repo with no flight of this node in the air is read on GitHub every QuietPasses passes, not every pass (#1503): its rows are
        // for the pages, where a few minutes are nothing, while every node read every repo's GitHub half each pass (DE1, 2026-11-30:
        // about 300 repo watch calls a quarter, and the account's GraphQL hour ran out at 23:54). A pass between keeps the last whole
        // read's PRs and ideas and leaves the issue, milestone and idea rows as they are; an explicit refresh reads it.
        // Each repo has its own phase in the cycle of QuietPasses passes (PhaseOf), so a pass reads about a third of them and not every repo at
        // once, and a repo is read earlier only when it has no kept read (never read, or a read that failed) or the kept one is past its cap.
        var keptHalf = KeptHalfOf(repo, flights, catalogTracked, now);
        var quiet = keptHalf is not null;
        DateTimeOffset? gitHubReadAt = keptHalf?.At;
        if (keptHalf is { } half)
        {
            // The watch's read of the repo, when it is newer than the kept half's (and still fresh), stands in for the kept PRs.
            var newer = repo.GitHub is not null && HeldPullRequests.ReadAt(state.PullRequests(), repo.GitHub) is { } heldAt && heldAt > half.At
                ? HeldPullRequests.Of(state.PullRequests(), repo.GitHub, now, HeldBound(repo, allFlights))
                : null;
            prs.AddRange((newer ?? half.Prs).Select(p => p with { Flight = FlightOf(p, flights) }));
            ideas.AddRange(half.Ideas);
        }
        var errorsBefore = errors.Count;
        if (repo.GitHub is not null && !catalogTracked)
        {
            // A clone pilot does not work in (RepoCatalog.Tracked) asks GitHub nothing, and what an earlier read kept of it goes.
            // Rows kept by name, and the raw read kept by GitHub name, stay while a tracked clone has that name (#2090).
            if (!_trackedNames.Contains(repo.Name))
            {
                state.PutMilestones(repo.Name, []);
                state.PutIssues(repo.Name, []);
            }
            _gitHubHalf.TryRemove(repo.Path, out _);
            _openIssues.TryRemove(IssuesKey(repo.Path), out _);
            if (!_trackedGitHubNames.Contains(repo.GitHub))
            {
                _rawReads.TryRemove(repo.GitHub, out _);
            }
        }
        if (repo.GitHub is not null && catalogTracked && !quiet)
        {
            _readSince[repo.GitHub] = true;
            // A repo GitHub says has issues disabled (the shared IssuesOff record, #1763) is not asked its Ideas milestone, milestones or open issues: its
            // rows are empty and its open-issue read is an empty list, so FollowUpSweep and DesignSync take that and ask nothing either.
            // The off holds on an explicit refresh too: GitHub said there are no issues, and asking again within the day gains nothing.
            var issuesOff = IssuesOff.IsOff(repo.GitHub);

            // Reads one of the issue lists (Ideas, milestones, open issues); GitHub's answer that issues are disabled is a fact about the repo, not an error line.
            async Task<T?> IssueRef<T>(string what, Func<Task<T?>> read) where T : class
            {
                if (issuesOff)
                {
                    return null;
                }
                try
                {
                    return await read();
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    if (IssuesOff.Noted(repo.GitHub, ex.Message))
                    {
                        issuesOff = true;
                        await Error.WriteLineAsync($"repo watch: {repo.GitHub} has issues disabled, so its issues are not read again for {IssuesOff.For.TotalHours:0} h");
                    }
                    else
                    {
                        errors.Add($"{what}: {ex.Message}");
                    }
                    return null;
                }
            }

            // A peer's read of the repo that stands in for this node's own (#1503): its lists are used exactly as if read here, with no gh call for them.
            // Not when this node already knows the repo has issues off: it reads nothing then, as before.
            (RepoGitHubRead Read, string Peer)? fromPeer = !issuesOff && _taken.TryGetValue(repo.GitHub, out var peerRead) ? peerRead : null;
            if (fromPeer is { Read.IssuesOff: true } && IssuesOff.Noted(repo.GitHub, "has disabled issues"))
            {
                issuesOff = true;
                await Error.WriteLineAsync($"repo watch: {fromPeer.Value.Peer} says {repo.GitHub} has issues disabled, so its issues are not read again for {IssuesOff.For.TotalHours:0} h");
            }

            // Its Ideas milestone, as the issues are read: a read that fails leaves the node's rows of the repo as they were.
            var ideasRead = fromPeer is { Read.IssuesOff: false } ? fromPeer.Value.Read.Ideas.Select(Unwire).ToArray() : await IssueRef("ideas", async () => await github.MilestoneIssuesAsync(repo.Path, IdeaIds.Milestone, cancellationToken));
            if (ideasRead is { } milestone)
            {
                ideas.AddRange(IdeaRows.Of(repo.Name, milestone, allFlights, now));
                state.PutIdeas(repo.Name, ideas);
                state.ClosePictureCardsNothingIsLeftFor(repo.Name, ideas);
            }

            // Beside it, the repo's open milestones and open issues (the ones with no milestone too), each read on its own, so one that
            // fails leaves its own rows as they were.
            var milestonesRead = fromPeer is { Read.IssuesOff: false } ? fromPeer.Value.Read.Milestones.Select(Unwire).ToArray() : await IssueRef("milestones", async () => await github.MilestonesAsync(repo.Path, cancellationToken));
            if (milestonesRead is { } openMilestones)
            {
                state.PutMilestones(repo.Name, IssueRows.OfMilestones(repo.Name, openMilestones));
            }
            var openIssues = fromPeer is { Read.IssuesOff: false } ? fromPeer.Value.Read.Issues.Select(Unwire).ToArray() : await IssueRef("open issues with their milestones", async () => await github.OpenMilestoneIssuesAsync(repo.Path, cancellationToken));
            // A taken read is as old as its reader made it, never fresher.
            // Its priorities are stamped with when the levels were read, not when the issues were (#1503): the levels come from the kept
            // priority read (PriorityReadCache), which serves for GhCli.PriorityFresh, so a read made now can carry levels minutes old. With
            // no open issue there are no levels to read, so the read itself is their time; with levels not kept (a read not whole, or one a
            // priority set dropped) there is no time, and no peer takes the read as having priorities.
            var prioritiesReadAt = fromPeer is { Read.IssuesOff: false }
                ? fromPeer.Value.Read.PrioritiesReadAt
                : openIssues is null ? null
                : !openIssues.Any(i => i.Open) ? time.GetUtcNow()
                : Priorities.ReadAtOf(repo.Path, time.GetUtcNow());
            var openIssuesAt = fromPeer is { Read.IssuesOff: false } ? fromPeer.Value.Read.ReadAt : time.GetUtcNow();
            if (openIssues is not null)
            {
                state.PutIssues(repo.Name, IssueRows.OfIssues(repo.Name, openIssues, allFlights, now));
                _openIssues[IssuesKey(repo.Path)] = (openIssuesAt, openIssues);
            }
            else if (issuesOff)
            {
                // Its read is an empty list, for the sweeps that take OpenIssuesOf (nothing to ask), and its rows are empty. The holds, the
                // closed-issue hold and the node label sweep below are not given it: an empty list would read as every flight's issue closed,
                // so `issues` stays null for them, as for a failed read.
                state.PutIdeas(repo.Name, []);
                state.PutIssues(repo.Name, []);
                state.PutMilestones(repo.Name, []);
                // As old as the peer's answer when the fact came from it, never fresher.
                _openIssues[IssuesKey(repo.Path)] = (fromPeer is { Read.IssuesOff: true } said ? said.Read.ReadAt : time.GetUtcNow(), []);
            }

            // The PRs come from PullRequestWatch's latest read of the repo when it is fresh enough (#1810), else from gh pr list.
            var listed = HeldPullRequests.Of(state.PullRequests(), repo.GitHub, now, HeldBound(repo, allFlights))
                ?? await Ref("open PRs", async () => await github.OpenPullRequestsAsync(repo.Path, cancellationToken));
            prs.AddRange((listed ?? []).Select(p => p with { Flight = FlightOf(p, flights) }));

            // This node's label on an open issue no flight of this node (flying or held) is on is stale, left by a flight that
            // went without landing: taken off. Another node's label is never touched. Shortcut stories are covered by landing.
            // The open issues are the read above's (#1503): a second open-issue list of the repo each pass was a third of the repo
            // watch's issue reads (IssuesAsync x44 to x55 a quarter on DE1, 2026-11-30). When that read failed there is no second list:
            // it is the same gh issue list (limit 500, and its priorities step never throws), so a second try would fail the same way;
            // the sweeps wait for the next pass.
            IssueInfo[]? issues = openIssues is not null
                ? [.. openIssues.Select(i => new IssueInfo { Number = i.Number, Title = i.Title, Labels = i.Labels ?? [], UpdatedAt = i.UpdatedAt }).OrderByDescending(i => i.UpdatedAt)]
                : null;
            if (issues is not null)
            {
                await SweepHoldsAsync(repo, flights, issues, Ref<string[]>, cancellationToken);
                // A flight whose issue someone else closed is held at its next step (#1442), from this same read: no list of its own.
                await ClosedIssueHold.SweepAsync(state, github, time, repo.Path, flights, [.. issues.Select(i => i.Number)], listed?.Select(p => p.Number).ToArray(), cancellationToken);
            }
            if (Machine.Length > 0)
            {
                var own = PilotMarks.NodeLabel(Machine);
                // The issues are the GitHub repo's, so a flight in any clone of it keeps the label: judged by this clone's flights alone,
                // two clones took it off and put it back on every pass (#2090).
                var clones = _catalog.Where(c => string.Equals(c.GitHub, repo.GitHub, StringComparison.OrdinalIgnoreCase)).Select(c => c.Path).ToArray();
                var onRepo = allFlights.Where(f => clones.Any(path => SamePath(f.RepoPath, path))).ToArray();
                foreach (var issue in (issues ?? []).Where(i => i.Labels.Contains(own, StringComparer.OrdinalIgnoreCase)
                             && !onRepo.Any(f => f.State != FlightState.Landed && f.Tracker == TrackerKind.GitHub && f.Issue == i.Number)))
                {
                    await Ref("node label sweep", async () =>
                    {
                        // The list may be another node's read, so the one issue is read before its label is touched.
                        if ((await github.IssueLabelsOrThrowAsync(repo.Path, issue.Number, cancellationToken)).Contains(own, StringComparer.OrdinalIgnoreCase))
                        {
                            await github.RemoveIssueLabelAsync(repo.Path, issue.Number, own, cancellationToken);
                        }
                        return Array.Empty<int>();
                    });
                }
                // And put on where a flight of this node lacks it, its issue or its PR: flights made, or PRs opened, before the label
                // existed (#322) never got it, and only the other node's PRs showed whose they were (DE1's #373 and #374, 2026-10-28).
                // A held flight's issue is not read (#1293), so it gets the label once it flies.
                var missing = flights.Where(f => f.State is not (FlightState.Landed or FlightState.Held) && f.Tracker == TrackerKind.GitHub)
                    .SelectMany(f => (issues ?? []).Where(i => i.Number == f.Issue).Select(i => (i.Number, i.Labels))
                        .Concat(prs.Where(p => p.Flight == f.Code).Select(p => (p.Number, p.Labels))))
                    .Where(item => !item.Labels.Contains(own, StringComparer.OrdinalIgnoreCase)
                        && !item.Labels.Any(l => l.StartsWith(PilotMarks.NodeLabelPrefix, StringComparison.Ordinal)));
                foreach (var (number, _) in missing)
                {
                    await Ref("node label", async () =>
                    {
                        var now = await github.IssueLabelsOrThrowAsync(repo.Path, number, cancellationToken);
                        if (!now.Contains(own, StringComparer.OrdinalIgnoreCase) && !now.Any(l => l.StartsWith(PilotMarks.NodeLabelPrefix, StringComparison.Ordinal)))
                        {
                            await github.AddIssueLabelAsync(repo.Path, number, own, cancellationToken);
                        }
                        return Array.Empty<int>();
                    });
                }
            }
            // Kept for the quiet passes only when whole: a read that failed is made again next pass, never stood in for by empty lists.
            if (errors.Count == errorsBefore)
            {
                var heldAt = fromPeer is { } fp ? fp.Read.ReadAt : now;
                _gitHubHalf[repo.Path] = new KeptHalf(heldAt, [.. prs], [.. ideas]);
                gitHubReadAt = heldAt;
                // The raw read for a granted peer (#1503): whole only with each list read, or GitHub saying issues are off.
                if (fromPeer is { } taken && (!taken.Read.IssuesOff || issuesOff))
                {
                    // Kept as it came, with its reader and times, so the route answers it as the reader's read and never as a fresher one.
                    // A peer's issues-off answer too: the fact is as old as the peer's read of it.
                    _rawReads[repo.GitHub] = taken.Read with { Machine = taken.Read.Machine ?? taken.Peer };
                }
                else if (issuesOff || ideasRead is not null && milestonesRead is not null && openIssues is not null)
                {
                    _rawReads[repo.GitHub] = new RepoGitHubRead
                    {
                        Repo = repo.GitHub,
                        Issues = [.. (openIssues ?? []).Select(Wire)],
                        Milestones = [.. (milestonesRead ?? []).Select(Wire)],
                        Ideas = [.. (ideasRead ?? []).Select(Wire)],
                        IssuesOff = issuesOff,
                        ReadAt = now,
                        PrioritiesReadAt = issuesOff ? null : prioritiesReadAt,
                        Machine = Machine.Length > 0 ? Machine : null,
                    };
                }
                else
                {
                    _rawReads.TryRemove(repo.GitHub, out _);
                }
            }
            else
            {
                _gitHubHalf.TryRemove(repo.Path, out _);
                _rawReads.TryRemove(repo.GitHub, out _);
            }
        }

        // The same test as the setup-repo verb: the file in the checkout, else origin's default branch. That second look is a git run, made only
        // when the file is missing and the checkout is behind (the usual repo has the file, or nothing newer to bring it).
        var hasPilotMd = File.Exists(System.IO.Path.Combine(repo.Path, RepoCatalog.MarkerFile));
        if (!hasPilotMd && defaultRef is not null && sync?.Behind > 0)
        {
            try
            {
                hasPilotMd = (await planes.Git.RunAsync(["cat-file", "-e", $"{defaultRef}:{RepoCatalog.MarkerFile}"], repo.Path, cancellationToken)).Ok;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                errors.Add($"PILOT.md on {defaultRef}: {ex.Message}");
            }
        }

        return new RepoStatus
        {
            HasPilotMd = hasPilotMd,
            Name = repo.Name,
            Path = repo.Path,
            GitHub = repo.GitHub,
            Tracked = catalogTracked || worktrees.Any(w => w.Flight is not null) || prs.Any(p => p.Flight is not null),
            Flights = repo.Flights,
            DefaultBranch = defaultRef is null ? null : defaultRef.StartsWith("origin/", StringComparison.Ordinal) ? defaultRef["origin/".Length..] : defaultRef,
            Branch = entries?.FirstOrDefault()?.Branch,
            Dirty = dirty ?? false,
            Ahead = sync?.Ahead,
            Behind = sync?.Behind,
            Worktrees = [.. worktrees],
            PullRequests = [.. prs],
            Ideas = [.. IdeaIds.Order(ideas)],
            NotedIdeas = ideas.Count(i => i.State == IdeaState.Noted),
            Errors = [.. errors],
            UpdatedAt = now,
            GitHubReadAt = gitHubReadAt,
        };
    }

    /// <summary>
    /// The owner's hold on GitHub (#771): <c>pilot: hold</c> on a local flight's issue holds the flight (by the label, the why from the newest
    /// hold comment pilot wrote); a hold that had been labelled whose label is gone is released; a hold whose label write failed gets it again.
    /// Each change is confirmed on a fresh read of the issue's labels, so a hold or unhold that is mid-way is not undone by an older list.
    /// A read that fails leaves the rows as they were.
    /// </summary>
    private async Task SweepHoldsAsync(RepoInfo repo, FlightRow[] flights, IssueInfo[] issues,
        Func<string, Func<Task<string[]?>>, Task<string[]?>> read, CancellationToken cancellationToken)
    {
        foreach (var local in flights.Where(f => f.State is not (FlightState.Landed or FlightState.Held) && f.Tracker == TrackerKind.GitHub))
        {
            if (issues.FirstOrDefault(i => i.Number == local.Issue) is not { } issue)
            {
                continue;
            }
            var listed = issue.Labels.Contains(PilotMarks.Hold, StringComparer.OrdinalIgnoreCase);
            var hold = state.Flights().FirstOrDefault(f => f.Code == local.Code)?.OnHold;
            if (!(listed ? hold is null or { Labelled: not true } : hold is { Labelled: not null }))
            {
                continue;
            }
            // Confirmed on a fresh read that throws when gh fails (the plain read answers no labels then, which would read as a label
            // taken off); one that fails leaves the row as it was.
            var fresh = await read($"labels of #{issue.Number}", async () => await github.IssueLabelsOrThrowAsync(repo.Path, issue.Number, cancellationToken));
            if (fresh is null)
            {
                continue;
            }
            var labelled = fresh.Contains(PilotMarks.Hold, StringComparer.OrdinalIgnoreCase);
            if (state.Flights().FirstOrDefault(f => f.Code == local.Code) is not { State: not FlightState.Landed } current)
            {
                continue;
            }
            var target = Verbs.FlightTarget(current.Code);
            if (labelled && current.OnHold is null)
            {
                // The comments come from a gh call; the hold is then put on the row as it stands, not on the copy read before it.
                var comments = await read($"comments of #{issue.Number}", async () => await LabelHold.CommentsAsync(github, repo.Path, issue.Number, cancellationToken));
                await LabelHold.ApplyAsync(state, github, time, current.Code, comments, cancellationToken);
            }
            else if (!labelled && current.OnHold is { Labelled: true, Own: true } ownToo)
            {
                // The label's part ends; the flight's own ground stands (#1111).
                if (state.UpdateFlight(current.Code, f => f.OnHold is { Labelled: true, Own: true } h ? f with { OnHold = h with { Labelled = null, FromLabel = null } } : null) is not null)
                {
                    state.RaiseCard(CardBin.Handled, LegCommander.OnHoldKind, target, $"{current.Code} is held by its own ground only",
                        $"{PilotMarks.Hold} was taken off {current.Item.Noun} on GitHub, but {ownToo.By} grounded {current.Code} itself ({ownToo.Reason}), so it stays on hold until `mcp__pilot__flight_unground {current.Code}`.");
                }
            }
            else if (!labelled && current.OnHold is { Labelled: true } held)
            {
                if (state.UpdateFlight(current.Code, f => f.OnHold is { Labelled: true } ? f with { OnHold = null, OffHoldAt = time.GetUtcNow() } : null) is not null)
                {
                    state.CloseCardsAbout(target, $"{PilotMarks.Hold} was taken off {current.Item.Display}", LegCommander.OnHoldKind);
                    state.LiftHoldFromCards(current.Code);
                    state.RaiseCard(CardBin.Handled, LegCommander.OnHoldKind, target, $"{current.Code} is off hold",
                        $"{PilotMarks.Hold} was taken off {current.Item.Noun} on GitHub, so the hold by {held.By} ({held.Reason}) ends. The node takes its next due step.");
                }
            }
            else if (!labelled && current.OnHold is { Labelled: false } retry)
            {
                // The label write failed when the flight was put on hold: the hold stands, and the label is tried again.
                await read($"{PilotMarks.Hold} on #{issue.Number}", async () =>
                {
                    await github.AddIssueLabelAsync(repo.Path, issue.Number, PilotMarks.Hold, cancellationToken);
                    return Array.Empty<string>();
                });
                if (state.Flights().FirstOrDefault(f => f.Code == local.Code) is { OnHold: { } now } && now == retry
                    && (await read($"labels of #{issue.Number}", async () => await github.IssueLabelsOrThrowAsync(repo.Path, issue.Number, cancellationToken))) is { } again
                    && again.Contains(PilotMarks.Hold, StringComparer.OrdinalIgnoreCase))
                {
                    state.UpdateFlight(local.Code, f => f.OnHold == retry ? f with { OnHold = retry with { Labelled = true } } : null);
                }
            }
            else if (labelled && current.OnHold is { Labelled: not true } known)
            {
                // A flight's own ground that the label now holds too: it says so, and the label's removal then releases the label's part only.
                state.UpdateFlight(local.Code, f => f.OnHold == known ? f with { OnHold = known with { Labelled = true, FromLabel = known.Own == true ? true : known.FromLabel } } : null);
            }
        }
    }

    /// <summary>
    /// How old PullRequestWatch's read of a repo may be for this watch to take its PRs instead of listing them (#1810): for a repo a flight is
    /// flying in (the set the watch reads at <see cref="PullRequestWatch.DefaultLiveInterval"/>), one pass plus that; for any other repo what a
    /// kept read may age, <see cref="Interval"/> times <see cref="QuietPasses"/> times <see cref="KeptLongest"/> (18 minutes by default, above pr-watch-idle's 15).
    /// </summary>
    // The flight whose branch the PR comes from. A fork's branch is no flight's, whatever its name.
    private static string? FlightOf(PullRequestStatus pr, FlightRow[] flights) =>
        pr.Fork == true ? null : flights.FirstOrDefault(f => f.Branch == pr.Head)?.Code;

    private TimeSpan HeldBound(RepoInfo repo, FlightRow[] flights) =>
        // An explicit refresh takes the watch's row only when it is as fresh as the git half's, as it listed live before (#914).
        _runningStrict
            ? RefreshFresh
            : HeldPullRequests.Bound(repo.GitHub is { } name && _flyingRepos.Contains(name, StringComparer.OrdinalIgnoreCase), Interval, QuietPasses);

    private static bool SamePath(string a, string b) =>
        string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}
