using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Sessions;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

internal sealed class FakeWorkers : IWorkerLauncher
{
    private int _next;

    public List<WorkerStart> Started { get; } = [];

    public List<string> Stopped { get; } = [];

    /// <summary>Run with the job id once a start is made, as the session showing up in the listing.</summary>
    public Action<string>? OnStart { get; set; }

    /// <summary>Like <see cref="OnStart"/>, for a hook that awaits (a sweep look made while the start is out).</summary>
    public Func<string, Task>? OnStartAsync { get; set; }

    /// <summary>What the next start throws, as the claude CLI refusing it; null to start it.</summary>
    public Exception? Fail { get; set; }

    /// <summary>What the next start waits for before the worker is up, as a slow claude start; null to start at once.</summary>
    public Task? Hold { get; set; }

    private int _holding;

    /// <summary>True while a test holds a start: one is set to be held, or one is waiting on its hold now.</summary>
    public bool Holding => Hold is not null || Volatile.Read(ref _holding) > 0;

    public async Task<string> StartAsync(WorkerStart start, CancellationToken cancellationToken)
    {
        if (Fail is { } fail)
        {
            throw fail;
        }
        if (Hold is { } hold)
        {
            Interlocked.Increment(ref _holding);
            Hold = null;
            try
            {
                await hold;
            }
            finally
            {
                Interlocked.Decrement(ref _holding);
            }
        }
        var job = $"job{++_next:D5}";
        List<TaskCompletionSource> seen;
        lock (_startGate)
        {
            Started.Add(start);
            seen = [.. _awaited.Where(a => a.Holds(Started)).Select(a => a.Seen)];
            _awaited.RemoveAll(a => seen.Contains(a.Seen));
        }
        OnStart?.Invoke(job);
        if (OnStartAsync is { } onStartAsync)
        {
            await onStartAsync(job);
        }
        foreach (var done in seen)
        {
            done.TrySetResult();
        }
        return job;
    }

    // The waits of WhenAsync, each answered by the start that makes its condition hold (#762: the event itself, not a 10 ms poll of Started).
    private readonly object _startGate = new();
    private readonly List<(Func<IReadOnlyList<WorkerStart>, bool> Holds, TaskCompletionSource Seen)> _awaited = [];

    /// <summary>
    /// Waits for the starts made so far to satisfy <paramref name="holds"/>: at once when they do already, else at the start that makes them.
    /// A launch in the background is waited for by its own event, and <see cref="Started"/> is never read while a start adds to it. Past
    /// <paramref name="cap"/> (<see cref="Eventually.Cap"/>) it fails naming every start made.
    /// </summary>
    public async Task WhenAsync(Func<IReadOnlyList<WorkerStart>, bool> holds, CancellationToken cancellationToken, TimeSpan? cap = null)
    {
        var seen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_startGate)
        {
            if (holds(Started))
            {
                return;
            }
            _awaited.Add((holds, seen));
        }
        try
        {
            await seen.Task.WaitAsync(cap ?? Eventually.Cap, cancellationToken);
        }
        catch (TimeoutException)
        {
            string names;
            lock (_startGate)
            {
                _awaited.RemoveAll(a => a.Seen == seen);
                names = Started.Count == 0 ? "none" : string.Join(", ", Started.Select(s => s.Name));
            }
            throw new Shouldly.ShouldAssertException($"the starts waited for were not made within {(cap ?? Eventually.Cap).TotalSeconds:0} s; started: {names}");
        }
    }

    /// <summary>Called with the job as a stop is made, before it is recorded: what a test reads the node's state with at that moment.</summary>
    public Action<string>? OnStop { get; set; }

    public Task StopAsync(string job, CancellationToken cancellationToken)
    {
        OnStop?.Invoke(job);
        Stopped.Add(job);
        return Task.CompletedTask;
    }

    /// <summary>The reason (a <c>SessionEndReasons</c> constant) and who, of each stop made with one, by job id.</summary>
    public List<(string Job, string Reason, string By)> StopReasons { get; } = [];

    public Task StopAsync(string job, string reason, string by, CancellationToken cancellationToken)
    {
        StopReasons.Add((job, reason, by));
        return StopAsync(job, cancellationToken);
    }

    /// <summary>
    /// A command runner for a watchtower under test whose <c>end-session</c> (the node's end path) lands the session's row id in
    /// <see cref="Stopped"/>, as the stop that path performs; every command completes ok.
    /// </summary>
    public Func<CommandRequest, CancellationToken, Task<CommandResult>> EndingRun(NodeState state) => (command, _) =>
    {
        if (command.Verb == Verbs.EndSession)
        {
            Stopped.Add(command.Target[Verbs.SessionTargetPrefix.Length..]);
        }
        return Task.FromResult(state.Complete(command, null));
    };
}

/// <summary>The system clock moved on by <see cref="Advance"/>; its timers are the system's.</summary>
internal sealed class ShiftedClock : TimeProvider
{
    private long _shiftTicks;

    public override DateTimeOffset GetUtcNow() => TimeProvider.System.GetUtcNow() + TimeSpan.FromTicks(Interlocked.Read(ref _shiftTicks));

    public void Advance(TimeSpan span) => Interlocked.Add(ref _shiftTicks, span.Ticks);

    /// <summary>Moves on to the next <paramref name="hour"/> o'clock UTC, so a test about a time of day does not depend on the real one.</summary>
    public void AdvanceToNext(int hour)
    {
        var now = GetUtcNow().ToUniversalTime();
        var at = new DateTimeOffset(now.Year, now.Month, now.Day, hour, 0, 0, TimeSpan.Zero);
        Advance((at > now ? at : at.AddDays(1)) - now);
    }
}

internal sealed class FakeChecks : ICheckRunner
{
    public CheckRun Next { get; set; } = new(0, "all green");

    /// <summary>Answered one per run before <see cref="Next"/> is: a first run stopped by its budget, then what the rerun says.</summary>
    public Queue<CheckRun> Script { get; } = new();

    public List<(string Command, string Cwd)> Runs { get; } = [];

    /// <summary>The extra environment each run was given, parallel to <see cref="Runs"/>; null for a run with none.</summary>
    public List<IReadOnlyDictionary<string, string>?> Environments { get; } = [];

    /// <summary>Awaited as each run begins: a check that takes as long as the test says. Null answers at once.</summary>
    public Func<Task>? OnRun { get; set; }

    /// <summary>What a run answers from the command it was given and its folder, when set and not null: a check that fails as the job runner fails it.</summary>
    public Func<string, string, CheckRun?>? Judge { get; set; }

    /// <summary>What the node says about its own stopping, as a real runner reads it from its lifetime (pilot #819).</summary>
    public bool Stopping { get; set; }

    public bool NodeStopping => Stopping;

    /// <summary>The review each run was handed, parallel to <see cref="Runs"/>; null for a run with none.</summary>
    public List<ScriptReviewRow?> Reviews { get; } = [];

    public async Task<CheckRun> RunAsync(string command, string cwd, CancellationToken cancellationToken, string? flight = null, string? leg = null, IReadOnlyDictionary<string, string>? environment = null,
        ScriptReviewRow? review = null)
    {
        Runs.Add((command, cwd));
        Reviews.Add(review);
        Environments.Add(environment);
        if (OnRun is { } wait)
        {
            await wait();
        }
        return Judge?.Invoke(command, cwd) ?? (Script.Count > 0 ? Script.Dequeue() : Next);
    }
}

internal sealed partial class FakeGitHub : IGitHub
{
    public PullRequest? Pr { get; set; }

    /// <summary>The scripted PR, for a test that has set one: throws saying so when <see cref="Pr"/> was never set.</summary>
    public PullRequest PrOrThrow => Pr ?? throw new InvalidOperationException("the fake GitHub has no PR: set Pr first");

    /// <summary>
    /// Opt-in, off by default: the real <see cref="GhCli"/> the merge path's calls go to (PullRequestAsync, PullRequestOfAsync, ChecksAsync,
    /// ChecksSummaryAsync, MergeStateAsync, MergeQueueAsync, MergeQueueMethodAsync, AllowedMergeMethodsAsync, BaseMergesByRebaseAsync, MergeAsync,
    /// CloseIssueAsync), over a scripted gh whose GraphQL answers the rate limit (<see cref="RefuseGraphQl"/>, in FakeGitHubRest.cs).
    /// </summary>
    public GhCli? Gh { get; private set; }

    /// <summary>
    /// Awaited by PullRequestAsync, MergeAsync, CreateAsync, SetDraftAsync and RerunFailedChecksAsync as each begins, with the call's
    /// name: a gh that takes as long as the test says (PIL338). Null answers at once.
    /// </summary>
    public Func<string, Task>? OnCall { get; set; }

    private Task Called(string call) => OnCall?.Invoke(call) ?? Task.CompletedTask;

    /// <summary>The open issues, by number, with their titles.</summary>
    public ConcurrentDictionary<int, string> Issues { get; } = [];

    /// <summary>Takes the next free issue number for <paramref name="title"/>; TryAdd keeps two calls at once from taking the same one.</summary>
    private int NewIssue(string title)
    {
        while (true)
        {
            var number = Issues.IsEmpty ? 1 : Issues.Keys.Max() + 1;
            if (Issues.TryAdd(number, title))
            {
                return number;
            }
        }
    }

    /// <summary>When set, IssuesAsync and OpenMilestoneIssuesAsync fail with it, as a gh that could not reach GitHub.</summary>
    public string? OpenIssuesFail { get; set; }

    /// <summary>How many times IssuesAsync was called.</summary>
    public int IssuesCalls;

    public Task<IssueInfo[]> IssuesAsync(string repoPath, CancellationToken cancellationToken) =>
        Interlocked.Increment(ref IssuesCalls) > 0 && IssuesDisabledOf.ContainsKey(RepoKey(repoPath)) ? Task.FromException<IssueInfo[]>(new FlightException($"gh could not list the issues: the 'SharpAstro/{Path.GetFileName(RepoKey(repoPath))}' repository has disabled issues"))
        : OpenIssuesFail is { } why ? Task.FromException<IssueInfo[]>(new FlightException(why)) : Task.FromResult<IssueInfo[]>([.. Issues.Select(i => new IssueInfo { Number = i.Key, Title = i.Value, Labels = IssueLabels.TryGetValue(i.Key, out var labels) ? [.. InOrder(labels)] : [] })]);

    /// <summary>Each repo's open PRs, by repo folder path; a repo with none listed has none.</summary>
    public Dictionary<string, PullRequestStatus[]> OpenPrs { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Repo folder paths whose PR listing fails, as a gh that could not reach GitHub.</summary>
    public HashSet<string> OpenPrsFail { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>How many PR listings were asked for.</summary>
    public int OpenPrCalls;

    /// <summary>Awaited by each PR listing as it begins: a gh that takes as long as the test says. Null answers at once.</summary>
    public Func<Task>? OnOpenPrs { get; set; }

    /// <summary>How many PR listings were asked for, by repo folder path (#1503: a pass's reads counted per repo).</summary>
    public ConcurrentDictionary<string, int> OpenPrCallsByRepo { get; } = new(StringComparer.OrdinalIgnoreCase);

    public async Task<PullRequestStatus[]> OpenPullRequestsAsync(string repoPath, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref OpenPrCalls);
        OpenPrCallsByRepo.AddOrUpdate(repoPath, 1, (_, n) => n + 1);
        if (OnOpenPrs is { } gate)
        {
            await gate();
        }
        return OpenPrsFail.Contains(repoPath)
            ? throw new FlightException("gh could not list the PRs: offline")
            : OpenPrs.TryGetValue(repoPath, out var prs) ? prs : [];
    }

    /// <summary>The files each open PR changes, by number; a PR with none listed changes none.</summary>
    public Dictionary<int, string[]> PrFiles { get; } = [];

    /// <summary>PR numbers whose file listing fails, as a gh that could not read them.</summary>
    public HashSet<int> PrFilesFail { get; } = [];

    public Task<string[]> PullRequestFilesAsync(string repoPath, int number, CancellationToken cancellationToken) =>
        PrFilesFail.Contains(number)
            ? Task.FromException<string[]>(new FlightException($"gh could not list the files of PR #{number}: offline"))
            : Task.FromResult(PrFiles.TryGetValue(number, out var files) ? files : []);

    /// <summary>Every open PR GitHub holds, as the search reads them: a search answers those of the repos it names.</summary>
    public ConcurrentDictionary<(string Repo, int Number), PullRequestRow> PullRequestsOnGitHub { get; } = [];

    /// <summary>Puts rows on GitHub, each under its (repo, number): a row put again replaces its earlier one.</summary>
    public void PutPullRequests(IEnumerable<PullRequestRow> rows)
    {
        foreach (var row in rows)
        {
            PullRequestsOnGitHub[(row.Repo, row.Number)] = row;
        }
    }

    public void PutPullRequest(PullRequestRow row) => PutPullRequests([row]);

    /// <summary>Takes a PR off GitHub, as a merge or a close does.</summary>
    public void RemovePullRequest(string repo, int number) => PullRequestsOnGitHub.TryRemove((repo, number), out _);

    /// <summary>PRs the search index still lists though GitHub's own state for them is the one given (MERGED or CLOSED): a lagging index.</summary>
    public ConcurrentDictionary<(string Repo, int Number), string> StaleIndex { get; } = [];

    /// <summary>Merges a PR on GitHub while the search index lags: the search still lists it, and answers it as Gone.</summary>
    public void MergeWithLaggingIndex(string repo, int number) => StaleIndex[(repo, number)] = "MERGED";

    /// <summary>Repos whose search fails, as a gh that could not reach GitHub: the whole batch that names one fails.</summary>
    public HashSet<string> SearchFail { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The PRs GitHub holds merged or closed, each under its (repo, number), with the closedAt a search answers by.</summary>
    public ConcurrentDictionary<(string Repo, int Number), ClosedPullRequest> ClosedOnGitHub { get; } = [];

    /// <summary>Puts PRs on GitHub as merged or closed, each under its (repo, number).</summary>
    public void PutClosed(IEnumerable<ClosedPullRequest> closed)
    {
        foreach (var c in closed)
        {
            ClosedOnGitHub[(c.Repo, c.Number)] = c;
        }
    }

    /// <summary>The closedSince each search named, in order.</summary>
    public ConcurrentQueue<DateTimeOffset> ClosedSinces { get; } = [];

    /// <summary>How many closed PRs one page of the closed answer holds; null pages nothing. A longer answer costs <see cref="SearchCost"/> for each page after the first, as the later calls ask only the closed search.</summary>
    public int? ClosedPageSize { get; set; }

    /// <summary>The repos of each search, in order.</summary>
    public ConcurrentQueue<string[]> Searches { get; } = [];

    /// <summary>The counter caller of each search, in order, as GhCallCounter names it under the scope the search runs in (#1809).</summary>
    public ConcurrentQueue<string> SearchCallers { get; } = [];

    /// <summary>The GraphQL points each search costs, as <c>rateLimit { cost }</c> says.</summary>
    public int SearchCost { get; set; } = 3;

    /// <summary>The points GitHub says are left after a search; null when it says nothing.</summary>
    public int? SearchRemaining { get; set; } = 4900;

    /// <summary>When on, each search is stopped by GitHub's rate limit, which comes back at the time given (null: gh cannot say).</summary>
    public (bool On, DateTimeOffset? ResetAt) RateLimited { get; set; }

    private TaskCompletionSource? _searchHold;

    /// <summary>Makes each search wait for the returned source to be set, so a refresh can be held mid-way.</summary>
    public TaskCompletionSource HoldSearches() => _searchHold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    public async Task<PullRequestSearch.Read> OpenPullRequestsInAsync(string[] repos, DateTimeOffset closedSince, CancellationToken cancellationToken)
    {
        Searches.Enqueue(repos);
        ClosedSinces.Enqueue(closedSince);
        SearchCallers.Enqueue(GhCallCounter.CallerOf("GhCli.OpenPullRequestsInAsync"));
        if (_searchHold is { } hold)
        {
            await hold.Task.WaitAsync(cancellationToken);
        }
        if (RateLimited.On)
        {
            throw new RateLimitedException("gh could not search the PRs: API rate limit exceeded", RateLimited.ResetAt);
        }
        if (repos.Any(SearchFail.Contains))
        {
            throw new FlightException($"gh could not search the PRs of {repos.Length} repos: offline");
        }
        PullRequestRow[] listed = [.. PullRequestsOnGitHub.Values.Where(p => repos.Contains(p.Repo, StringComparer.OrdinalIgnoreCase)).OrderBy(p => p.Repo, StringComparer.Ordinal).ThenBy(p => p.Number)];
        // A listed PR whose own state is not OPEN is answered as the real Parse answers it: no row, named in Gone.
        PullRequestRow[] found = [.. listed.Where(p => !StaleIndex.ContainsKey((p.Repo, p.Number)))];
        PullRequestSearch.GonePullRequest[] gone = [.. listed.Where(p => StaleIndex.ContainsKey((p.Repo, p.Number))).Select(p => new PullRequestSearch.GonePullRequest(p.Repo, p.Number, StaleIndex[(p.Repo, p.Number)]))];
        // The closed search answers by the date, as GitHub's closed:>=yyyy-MM-dd does: the watch drops what its own bound leaves out.
        ClosedPullRequest[] closed = [.. ClosedOnGitHub.Values
            .Where(c => repos.Contains(c.Repo, StringComparer.OrdinalIgnoreCase) && (c.ClosedAt is not { } at || at.UtcDateTime.Date >= closedSince.UtcDateTime.Date))
            .OrderBy(c => c.Repo, StringComparer.Ordinal).ThenBy(c => c.Number)];
        var morePages = ClosedPageSize is { } size && size > 0 ? Math.Max(0, (closed.Length - 1) / size) : 0;
        return new PullRequestSearch.Read(found, SearchCost * (1 + morePages), SearchRemaining, null, gone) { Closed = closed, ClosedCost = SearchCost * morePages };
    }

    /// <summary>Repo paths ending in one of these names are not cloned, as IsCloned says; every other repo is, with nothing on the disk.</summary>
    public ConcurrentBag<string> UnclonedRepos { get; } = [];

    public bool IsCloned(string repoPath) =>
        !UnclonedRepos.Any(n => string.Equals(Path.GetFileName(Path.TrimEndingDirectorySeparator(repoPath)), n, StringComparison.OrdinalIgnoreCase));

    /// <summary>The body of each issue created by number, as EditIssueBodyAsync leaves it.</summary>
    public ConcurrentDictionary<int, string> IssueBodies { get; } = [];

    /// <summary>The repo path each issue created was made in, by number.</summary>
    public ConcurrentDictionary<int, string> IssueRepos { get; } = [];

    public Task EditIssueBodyAsync(string repoPath, int number, string body, CancellationToken cancellationToken)
    {
        if (EditIssueBodyFails is { } why)
        {
            return Task.FromException(new FlightException(why));
        }
        IssueBodies[number] = body;
        foreach (var list in MilestoneIssuesOf.Values)
        {
            if (list.TryGetValue(number, out var found))
            {
                list[number] = found with { Body = body };
            }
        }
        return Task.CompletedTask;
    }

    /// <summary>When set, EditIssueBodyAsync fails with it.</summary>
    public string? EditIssueBodyFails { get; set; }

    /// <summary>Every issue created, as (repo path, title, body).</summary>
    public ConcurrentQueue<(string Repo, string Title, string? Body)> IssuesCreated { get; } = [];

    /// <summary>When set, CreateIssueAsync fails with it.</summary>
    public string? CreateIssueFails { get; set; }

    /// <summary>When set, CreateIssueAsync waits for it before it does anything: a command handler held, as a node busy with a session start holds one.</summary>
    public Task? CreateIssueHold { get; set; }

    /// <summary>Completed when CreateIssueAsync first reaches CreateIssueHold.</summary>
    public TaskCompletionSource CreateIssueHoldReached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async Task<IssueInfo> CreateIssueAsync(string repoPath, string title, string? body, CancellationToken cancellationToken)
    {
        if (CreateIssueHold is { } hold)
        {
            CreateIssueHoldReached.TrySetResult();
            await hold;
        }
        if (CreateIssueFails is { } why)
        {
            throw new FlightException(why);
        }
        IssuesCreated.Enqueue((repoPath, title, body));
        var number = NewIssue(title);
        IssueBodies[number] = body ?? "";
        IssueRepos[number] = repoPath;
        return new IssueInfo { Number = number, Title = title };
    }

    /// <summary>Each issue closed, with its comment, in order.</summary>
    public ConcurrentQueue<(int Number, string Comment)> ClosedIssues { get; } = [];

    /// <summary>The numbers CloseIssueAsync closed: IssueNowAsync reads such an issue the node filed as not open.</summary>
    public ConcurrentDictionary<int, bool> ClosedNumbers { get; } = [];

    /// <summary>When set, CloseIssueAsync fails with it.</summary>
    public string? CloseIssueFails { get; set; }

    public Task CloseIssueAsync(string repoPath, int number, string comment, CancellationToken cancellationToken)
    {
        if (Gh is { } gh)
        {
            return gh.CloseIssueAsync(repoPath, number, comment, cancellationToken);
        }
        if (CloseIssueFails is { } why)
        {
            return Task.FromException(new FlightException(why));
        }
        ClosedIssues.Enqueue((number, comment));
        ClosedNumbers[number] = true;
        Closed(number);
        return Task.CompletedTask;
    }

    /// <summary>When set, reading an issue's title fails with it, as a gh that could not reach GitHub (#1401).</summary>
    public string? IssueTitleFails { get; set; }

    public Task<string?> IssueTitleAsync(string repoPath, int number, CancellationToken cancellationToken) =>
        IssueTitleFails is { } failed
            ? Task.FromException<string?>(new FlightException($"gh could not read issue #{number}'s title (exit 1): {failed}"))
            : Task.FromResult(Issues.TryGetValue(number, out var title) ? title : null);

    private static string RepoKey(string repoPath) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(repoPath));

    /// <summary>Each repo's open milestones, by its folder path.</summary>
    public ConcurrentDictionary<string, ConcurrentDictionary<int, Milestone>> MilestonesOf { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Each repo's issues that are in a milestone, by its folder path: every milestone's, closed ones included; each repo's by issue number.</summary>
    public ConcurrentDictionary<string, ConcurrentDictionary<int, MilestoneIssue>> MilestoneIssuesOf { get; } = new(StringComparer.OrdinalIgnoreCase);

    private long _ideaTicks = new DateTimeOffset(2026, 10, 28, 9, 0, 0, TimeSpan.Zero).UtcTicks;

    /// <summary>The time the next issue made by CreateIssueInMilestoneAsync carries (UTC); a minute on for each.</summary>
    public DateTimeOffset IdeaClock
    {
        get => new(Interlocked.Read(ref _ideaTicks), TimeSpan.Zero);
        set => Interlocked.Exchange(ref _ideaTicks, value.UtcTicks);
    }

    /// <summary>Takes the clock's time and moves it a minute on in one step, so two calls at once never get the same time or a torn one.</summary>
    private DateTimeOffset TickIdeaClock() => new(Interlocked.Add(ref _ideaTicks, TimeSpan.TicksPerMinute) - TimeSpan.TicksPerMinute, TimeSpan.Zero);

    /// <summary>The milestones made by IdeasMilestoneAsync, as (repo folder path, title).</summary>
    public ConcurrentQueue<(string Repo, string Title)> MilestonesMade { get; } = [];

    /// <summary>Every issue moved to a milestone, in order.</summary>
    public ConcurrentQueue<(int Number, string Milestone)> Moves { get; } = [];

    /// <summary>Every issue closed as not planned, with its comment, in order.</summary>
    public ConcurrentQueue<(int Number, string Comment)> ClosedNotPlanned { get; } = [];

    /// <summary>Adds an open milestone to the repo; its number is the next one there.</summary>
    public Milestone AddMilestone(string repoPath, string title, DateTimeOffset? dueOn = null, string description = "", int openIssues = 0, int closedIssues = 0)
    {
        var list = MilestonesOf.GetOrAdd(RepoKey(repoPath), _ => []);
        while (true)
        {
            var milestone = new Milestone(list.Count + 1, title, dueOn, description, openIssues, closedIssues);
            if (list.TryAdd(milestone.Number, milestone))
            {
                return milestone;
            }
        }
    }

    /// <summary>Adds an issue (a number the fake has not given) to the repo, in <paramref name="milestone"/> or none.</summary>
    public MilestoneIssue AddIssue(string repoPath, string title, string? milestone, bool open = true, string body = "", string author = "sebgod")
    {
        var number = NewIssue(title);
        var at = TickIdeaClock();
        var issue = new MilestoneIssue(number, title, body, open, milestone, at, at, author, $"https://github.com/SharpAstro/{Path.GetFileName(RepoKey(repoPath))}/issues/{number}");
        MilestoneIssuesOf.GetOrAdd(RepoKey(repoPath), _ => [])[issue.Number] = issue;
        return issue;
    }

    private void Replace(string repoPath, MilestoneIssue issue) => MilestoneIssuesOf[RepoKey(repoPath)][issue.Number] = issue;

    /// <summary>How many open-milestone lists were asked for, per repo folder (by the same key; #1763).</summary>
    public ConcurrentDictionary<string, int> OpenMilestoneListsOf { get; } = new(StringComparer.OrdinalIgnoreCase);

    public Task<Milestone[]> MilestonesAsync(string repoPath, CancellationToken cancellationToken)
    {
        OpenMilestoneListsOf.AddOrUpdate(RepoKey(repoPath), 1, (_, n) => n + 1);
        return Task.FromResult<Milestone[]>(MilestonesOf.TryGetValue(RepoKey(repoPath), out var list) ? [.. list.Values.OrderBy(m => m.Number)] : []);
    }

    public Task<Milestone> CreateMilestoneAsync(string repoPath, string title, string description, CancellationToken cancellationToken)
    {
        MilestonesMade.Enqueue((RepoKey(repoPath), title));
        var made = AddMilestone(repoPath, title);
        made = made with { Description = description };
        MilestonesOf[RepoKey(repoPath)][made.Number] = made;
        return Task.FromResult(made);
    }

    public Task<Milestone> IdeasMilestoneAsync(string repoPath, CancellationToken cancellationToken)
    {
        if (MilestonesOf.TryGetValue(RepoKey(repoPath), out var list) && list.Values.OrderBy(m => m.Number).FirstOrDefault(m => m.Title == IdeaIds.Milestone) is { } found)
        {
            return Task.FromResult(found);
        }
        MilestonesMade.Enqueue((RepoKey(repoPath), IdeaIds.Milestone));
        return Task.FromResult(AddMilestone(repoPath, IdeaIds.Milestone));
    }

    /// <summary>When set, an issue made by CreateIssueInMilestoneAsync is left out of MilestoneIssuesAsync, as gh's list can lag a fresh issue.</summary>
    public bool HideCreatedFromLists { get; set; }

    private readonly ConcurrentDictionary<int, byte> _hidden = [];

    /// <summary>
    /// The repos (by folder, as <see cref="MilestoneIssuesOf"/> keys them) whose issues are disabled: every issue list of one fails with gh's text, as for a repo
    /// GitHub has the issues of turned off (#1763). Other repos answer as before.
    /// </summary>
    public ConcurrentDictionary<string, byte> IssuesDisabledOf { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>How many labelled issue lists were asked for, per repo folder (by the same key), so a test can tell two repos apart.</summary>
    public ConcurrentDictionary<string, int> LabelledCallsOf { get; } = new(StringComparer.OrdinalIgnoreCase);

    // gh's answer for a repo with issues disabled, as the sweeps meet it.
    private void FailIfIssuesDisabled(string repoPath)
    {
        if (IssuesDisabledOf.ContainsKey(RepoKey(repoPath)))
        {
            throw new FlightException($"gh could not list the issues: the 'SharpAstro/{Path.GetFileName(RepoKey(repoPath))}' repository has disabled issues");
        }
    }

    /// <summary>How many Ideas-milestone lists and open-issue lists were asked for, per repo folder (by the same key; #1763).</summary>
    public ConcurrentDictionary<string, int> MilestoneListsOf { get; } = new(StringComparer.OrdinalIgnoreCase);

    public ConcurrentDictionary<string, int> OpenIssueListsOf { get; } = new(StringComparer.OrdinalIgnoreCase);

    public Task<MilestoneIssue[]> MilestoneIssuesAsync(string repoPath, string milestone, CancellationToken cancellationToken)
    {
        MilestoneListsOf.AddOrUpdate(RepoKey(repoPath), 1, (_, n) => n + 1);
        FailIfIssuesDisabled(repoPath);
        return Task.FromResult<MilestoneIssue[]>(MilestoneIssuesOf.TryGetValue(RepoKey(repoPath), out var list)
            ? [.. list.Values.Where(i => i.Milestone == milestone && !_hidden.ContainsKey(i.Number)).OrderByDescending(i => i.Number).Select(Labelled)]
            : []);
    }

    /// <summary>When set, CreateIssueInMilestoneAsync fails with it, as gh does when it refuses.</summary>
    public string? CreateIssueInMilestoneFails { get; set; }

    public Task<MilestoneIssue> CreateIssueInMilestoneAsync(string repoPath, string title, string? body, string milestone, CancellationToken cancellationToken)
    {
        if (CreateIssueInMilestoneFails is { } why)
        {
            throw new FlightException(why);
        }
        IssuesCreated.Enqueue((repoPath, title, body));
        var made = AddIssue(repoPath, title, milestone, body: body ?? "");
        if (HideCreatedFromLists)
        {
            _hidden[made.Number] = 0;
        }
        return Task.FromResult(made);
    }

    /// <summary>How many times IssueNowAsync was called.</summary>
    public int IssueNowCalls { get; set; }

    public Task<MilestoneIssue?> IssueNowAsync(string repoPath, int number, CancellationToken cancellationToken)
    {
        IssueNowCalls++;
        if (MilestoneIssuesOf.TryGetValue(RepoKey(repoPath), out var list) && list.TryGetValue(number, out var found))
        {
            return Task.FromResult<MilestoneIssue?>(Labelled(found));
        }
        // An issue the node itself filed (CreateIssueAsync) is on GitHub as well: read it back with the body EditIssueBodyAsync left.
        if (IssueRepos.TryGetValue(number, out var madeIn) && RepoKey(madeIn) == RepoKey(repoPath) && Issues.TryGetValue(number, out var title))
        {
            var at = IdeaClock;
            return Task.FromResult<MilestoneIssue?>(Labelled(new MilestoneIssue(number, title, IssueBodies.GetValueOrDefault(number, ""), !ClosedNumbers.ContainsKey(number), null, at, at, "sebgod",
                $"https://github.com/SharpAstro/{Path.GetFileName(RepoKey(repoPath))}/issues/{number}")));
        }
        return Task.FromResult<MilestoneIssue?>(null);
    }

    /// <summary>The issue as GitHub reports it: with the labels it carries.</summary>
    private MilestoneIssue Labelled(MilestoneIssue issue)
    {
        if (HasPriorityField && IssuePriorities.TryGetValue(issue.Number, out var level))
        {
            issue = issue with { Priority = level };
        }
        return IssueLabels.TryGetValue(issue.Number, out var labels) ? issue with { Labels = [.. InOrder(labels)] } : issue;
    }

    /// <summary>Run once, just before the next guarded write compares updated_at: a change landing on GitHub between the node's read and its save.</summary>
    public Action? BeforeNextWrite { get; set; }

    /// <summary>Every issue saved by EditIssueAsync, as (number, title, body), in order.</summary>
    public ConcurrentQueue<(int Number, string Title, string Body)> Edits { get; } = [];

    /// <summary>Changes an issue as someone on GitHub would: its updated_at moves on.</summary>
    public MilestoneIssue ChangeElsewhere(string repoPath, int number, Func<MilestoneIssue, MilestoneIssue> change)
    {
        var at = TickIdeaClock();
        var changed = change(MilestoneIssuesOf[RepoKey(repoPath)][number]) with { UpdatedAt = at };
        Replace(repoPath, changed);
        return changed;
    }

    /// <summary>The guard of every write: true when the issue is still as it was at <paramref name="ifUpdatedAt"/>.</summary>
    private bool Guard(string repoPath, int number, DateTimeOffset ifUpdatedAt)
    {
        var before = BeforeNextWrite;
        BeforeNextWrite = null;
        before?.Invoke();
        return MilestoneIssuesOf[RepoKey(repoPath)][number].UpdatedAt == ifUpdatedAt;
    }

    /// <summary>
    /// The repo's open issues, as GitHub's one open-issue list has them: those of <see cref="MilestoneIssuesOf"/>, and the open issues
    /// <see cref="IssuesAsync"/> lists (any repo's, as it does, unless <see cref="IssueRepos"/> places one elsewhere), so the repo watch can
    /// take its open issues from this one read (#1503). <see cref="OpenIssuesFail"/> fails it as it fails that one.
    /// </summary>
    public Task<MilestoneIssue[]> OpenMilestoneIssuesAsync(string repoPath, CancellationToken cancellationToken)
    {
        OpenIssueListsOf.AddOrUpdate(RepoKey(repoPath), 1, (_, n) => n + 1);
        if (IssuesDisabledOf.ContainsKey(RepoKey(repoPath)))
        {
            return Task.FromException<MilestoneIssue[]>(new FlightException($"gh could not list the issues: the 'SharpAstro/{Path.GetFileName(RepoKey(repoPath))}' repository has disabled issues"));
        }
        if (OpenIssuesFail is { } why)
        {
            return Task.FromException<MilestoneIssue[]>(new FlightException(why));
        }
        var key = RepoKey(repoPath);
        List<MilestoneIssue> open = MilestoneIssuesOf.TryGetValue(key, out var list) ? [.. list.Values.Where(i => i.Open)] : [];
        foreach (var (number, title) in Issues)
        {
            // One the repo's milestone list knows, open or closed, is as that list has it.
            if ((list is null || !list.ContainsKey(number)) && (!IssueRepos.TryGetValue(number, out var madeIn) || RepoKey(madeIn) == key))
            {
                open.Add(new MilestoneIssue(number, title, IssueBodies.GetValueOrDefault(number, ""), true, null, IdeaClock, IdeaClock, "sebgod",
                    $"https://github.com/SharpAstro/{Path.GetFileName(key)}/issues/{number}"));
            }
        }
        return Task.FromResult<MilestoneIssue[]>([.. open.OrderByDescending(i => i.Number).Select(Labelled)]);
    }

    public Task<bool> SetIssueMilestoneAsync(string repoPath, int number, string? milestone, DateTimeOffset ifUpdatedAt, CancellationToken cancellationToken)
    {
        if (milestone is not null)
        {
            return MoveIssueAsync(repoPath, number, milestone, ifUpdatedAt, cancellationToken);
        }
        if (!Guard(repoPath, number, ifUpdatedAt))
        {
            return Task.FromResult(false);
        }
        Moves.Enqueue((number, ""));
        ChangeElsewhere(repoPath, number, i => i with { Milestone = null });
        return Task.FromResult(true);
    }

    public Task<bool> MoveIssueAsync(string repoPath, int number, string milestone, DateTimeOffset ifUpdatedAt, CancellationToken cancellationToken)
    {
        if (!Guard(repoPath, number, ifUpdatedAt))
        {
            return Task.FromResult(false);
        }
        Moves.Enqueue((number, milestone));
        ChangeElsewhere(repoPath, number, i => i with { Milestone = milestone });
        return Task.FromResult(true);
    }

    /// <summary>Every issue transferred, as (number, repo it went to as owner/name, the number it has there), in order.</summary>
    public ConcurrentQueue<(int Number, string ToRepo, int NewNumber)> Transfers { get; } = [];

    /// <summary>The fake keeps every repo of a test as a sibling folder, so a repo as owner/name is the folder of that name beside this one.</summary>
    public Task<MilestoneIssue?> TransferIssueAsync(string repoPath, int number, string toRepo, DateTimeOffset ifUpdatedAt, CancellationToken cancellationToken)
    {
        if (!Guard(repoPath, number, ifUpdatedAt))
        {
            return Task.FromResult<MilestoneIssue?>(null);
        }
        var from = MilestoneIssuesOf[RepoKey(repoPath)];
        from.TryRemove(number, out var issue);
        ArgumentNullException.ThrowIfNull(issue);
        var there = RepoKey(Path.Combine(Path.GetDirectoryName(RepoKey(repoPath)).ShouldNotBeNull(), toRepo[(toRepo.IndexOf('/') + 1)..]));
        var moved = AddIssue(there, issue.Title, null, issue.Open, issue.Body, issue.Author);
        Transfers.Enqueue((number, toRepo, moved.Number));
        return Task.FromResult<MilestoneIssue?>(moved);
    }

    public Task<bool> CloseIssueNotPlannedAsync(string repoPath, int number, string comment, DateTimeOffset ifUpdatedAt, CancellationToken cancellationToken)
    {
        if (!Guard(repoPath, number, ifUpdatedAt))
        {
            return Task.FromResult(false);
        }
        ClosedNotPlanned.Enqueue((number, comment));
        ChangeElsewhere(repoPath, number, i => i with { Open = false });
        return Task.FromResult(true);
    }

    /// <summary>When set, EditIssueAsync fails with it, as a GitHub that did not answer.</summary>
    public string? EditIssueFails { get; set; }

    public Task<bool> EditIssueAsync(string repoPath, int number, string title, string body, DateTimeOffset ifUpdatedAt, CancellationToken cancellationToken)
    {
        if (EditIssueFails is { } why)
        {
            return Task.FromException<bool>(new FlightException(why));
        }
        if (!Guard(repoPath, number, ifUpdatedAt))
        {
            return Task.FromResult(false);
        }
        Edits.Enqueue((number, title, body));
        ChangeElsewhere(repoPath, number, i => i with { Title = title, Body = body });
        return Task.FromResult(true);
    }

    /// <summary>Every picture that went up with AttachPicturesAsync, as (issue or PR number, file name, link it got, bytes), in order.</summary>
    public ConcurrentQueue<(int Number, string Name, string Url, byte[] Bytes)> Attached { get; } = [];

    /// <summary>Every call of AttachPicturesAsync, as (issue or PR number, the text as sent, how many files), in order.</summary>
    public ConcurrentQueue<(int Number, string Body, int Files)> AttachCalls { get; } = [];

    /// <summary>How many more pictures go up before the rest are refused with <see cref="AttachFails"/>, as gh stops at the first upload that fails.</summary>
    public int AttachRoom { get; set; } = int.MaxValue;

    /// <summary>What happens on GitHub while gh uploads, as a person's edit made then.</summary>
    public Action? WhileAttaching { get; set; }

    /// <summary>Why GitHub refuses to edit a PR's body; null when it takes it.</summary>
    public string? PrBodyEditFails { get; set; }

    /// <summary>What gh says of a picture past <see cref="AttachRoom"/>.</summary>
    public string AttachFails { get; set; } = "could not upload: rate limited; wait and try again";

    /// <summary>Every picture asked for with IssuePictureAsync, as (issue number, asset), in order; <see cref="Attached"/> answers it.</summary>
    public ConcurrentQueue<(int Number, string Asset)> PictureReads { get; } = [];

    public Task<AttachedPictures> AttachPicturesAsync(string repoPath, bool pullRequest, int number, string body, IReadOnlyList<string> pictures, CancellationToken cancellationToken)
    {
        AttachCalls.Enqueue((number, body, pictures.Count));
        WhileAttaching?.Invoke();
        var room = Math.Min(AttachRoom, pictures.Count);
        AttachRoom -= AttachRoom == int.MaxValue ? 0 : room;
        var saved = body;
        foreach (var picture in pictures.Take(room))
        {
            var name = Path.GetFileName(picture);
            // gh refuses a file it cannot find, and changes a name only where the text points at it.
            var url = $"https://github.com/user-attachments/assets/{Guid.NewGuid():D}";
            Attached.Enqueue((number, name, url, File.ReadAllBytes(picture)));
            saved = saved.Replace($"](./{name})", $"]({url})", StringComparison.Ordinal);
        }
        if (room > 0)
        {
            // With nothing uploaded gh writes nothing.
            if (pullRequest)
            {
                PrBodies[number] = saved;
            }
            else
            {
                ChangeElsewhere(repoPath, number, i => i with { Body = saved });
            }
        }
        var now = pullRequest ? PrBodies.GetValueOrDefault(number, "") : MilestoneIssuesOf[RepoKey(repoPath)][number].Body;
        return Task.FromResult(new AttachedPictures(now, room < pictures.Count ? AttachFails : null));
    }

    public Task<(byte[] Bytes, string Ext)?> IssuePictureAsync(string repoPath, int number, string asset, CancellationToken cancellationToken)
    {
        PictureReads.Enqueue((number, asset));
        return Task.FromResult(Attached.Where(a => IdeaImages.AssetOf(a.Url) == asset)
            .Select(a => ((byte[], string)?)(a.Bytes, Path.GetExtension(a.Name).TrimStart('.'))).FirstOrDefault());
    }

    /// <summary>The files of each orphan branch, by repo folder path and branch, as a design published before pilot#1782 left them (PIL1171): a test puts them, BranchFilesAsync reads them and DeleteBranchAsync takes them away.</summary>
    public ConcurrentDictionary<(string Repo, string Branch), ConcurrentDictionary<string, byte[]>> Branches { get; } = [];

    /// <summary>Every commit CommitFolderAsync made, as (repo folder path, branch, whether it went on from the branch's tip, folder, message, paths in the folder), in order (pilot#1782).</summary>
    public ConcurrentQueue<(string Repo, string Branch, bool Continued, string Folder, string Message, string[] Paths)> FolderCommits { get; } = [];

    /// <summary>The files each CommitFolderAsync commit holds in its folder, by (repo folder path, commit, folder): FolderFilesAtAsync answers from them when FolderAt does not.</summary>
    public ConcurrentDictionary<(string Repo, string Commit, string Folder), ConcurrentDictionary<string, byte[]>> FolderCommitFiles { get; } = [];

    /// <summary>The default branch CommitFolderAsync names, which a design's PR is opened into.</summary>
    public string DefaultBranch { get; set; } = "main";

    /// <summary>When set, the design sync's calls (commit, branch read, labelled issues, creating one) fail with it, as a GitHub that did not answer.</summary>
    public string? DesignCallsFail { get; set; }

    /// <summary>Awaited by each of the design sync's calls as it begins, with the call's token: a GitHub that takes as long as the test says. Null answers at once.</summary>
    public Func<CancellationToken, Task>? OnDesignCall { get; set; }

    private async Task DesignCall(CancellationToken cancellationToken)
    {
        if (OnDesignCall is { } gate)
        {
            await gate(cancellationToken);
        }
        if (DesignCallsFail is { } why)
        {
            throw new FlightException(why);
        }
    }

    public async Task<FolderCommit> CommitFolderAsync(string repoPath, string branch, bool continueBranch, string folder, string message, IReadOnlyDictionary<string, byte[]> files, CancellationToken cancellationToken)
    {
        await DesignCall(cancellationToken);
        FolderCommits.Enqueue((RepoKey(repoPath), branch, continueBranch, folder, message, [.. files.Keys.Order(StringComparer.Ordinal)]));
        var sha = $"commit{FolderCommits.Count}";
        FolderCommitFiles[(RepoKey(repoPath), sha, folder)] = new ConcurrentDictionary<string, byte[]>(files, StringComparer.Ordinal);
        return new FolderCommit(sha, DefaultBranch);
    }

    public async Task<IReadOnlyDictionary<string, byte[]>?> BranchFilesAsync(string repoPath, string branch, CancellationToken cancellationToken)
    {
        await DesignCall(cancellationToken);
        return Branches.TryGetValue((RepoKey(repoPath), branch), out var files) ? new Dictionary<string, byte[]>(files, StringComparer.Ordinal) : null;
    }

    /// <summary>What the design land asked, in order: <c>fileat &lt;commit&gt; &lt;path&gt;</c> and <c>delete &lt;branch&gt;</c> (PIL1208).</summary>
    public ConcurrentQueue<string> LandCalls { get; } = [];

    /// <summary>Answers FileAtAsync (repo folder path, commit, path); null answers true. The Slow test reads a real repo with it.</summary>
    public Func<string, string, string, bool>? FileAt { get; set; }

    /// <summary>Answers FolderFilesAtAsync (repo folder path, commit, folder); null has no files.</summary>
    public Func<string, string, string, IReadOnlyDictionary<string, byte[]>?>? FolderAt { get; set; }

    /// <summary>The branches DeleteBranchAsync removed, as (repo folder path, branch).</summary>
    public ConcurrentQueue<(string Repo, string Branch)> BranchesDeleted { get; } = [];

    public async Task<bool> FileAtAsync(string repoPath, string commit, string path, CancellationToken cancellationToken)
    {
        await DesignCall(cancellationToken);
        LandCalls.Enqueue($"fileat {commit} {path}");
        return FileAt?.Invoke(RepoKey(repoPath), commit, path) ?? true;
    }

    public async Task DeleteBranchAsync(string repoPath, string branch, CancellationToken cancellationToken)
    {
        await DesignCall(cancellationToken);
        LandCalls.Enqueue($"delete {branch}");
        BranchesDeleted.Enqueue((RepoKey(repoPath), branch));
        Branches.TryRemove((RepoKey(repoPath), branch), out _);
    }

    public async Task<IReadOnlyDictionary<string, byte[]>?> FolderFilesAtAsync(string repoPath, string commit, string folder, CancellationToken cancellationToken)
    {
        await DesignCall(cancellationToken);
        return FolderAt?.Invoke(RepoKey(repoPath), commit, folder)
            ?? (FolderCommitFiles.TryGetValue((RepoKey(repoPath), commit, folder), out var written) ? new Dictionary<string, byte[]>(written, StringComparer.Ordinal) : null);
    }

    /// <summary>How many labelled issue lists were asked for.</summary>
    public int LabelledCalls;

    public async Task<MilestoneIssue[]> LabelledIssuesAsync(string repoPath, string label, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref LabelledCalls);
        LabelledCallsOf.AddOrUpdate(RepoKey(repoPath), 1, (_, n) => n + 1);
        FailIfIssuesDisabled(repoPath);
        await DesignCall(cancellationToken);
        return MilestoneIssuesOf.TryGetValue(RepoKey(repoPath), out var list)
            ? [.. list.Values.Where(i => i.Open).Select(Labelled).Where(i => i.Labels?.Contains(label, StringComparer.OrdinalIgnoreCase) == true).OrderByDescending(i => i.Number)]
            : [];
    }

    /// <summary>How many lists of a label's issues in every state were asked for.</summary>
    public int AllLabelledCalls;

    public async Task<MilestoneIssue[]> AllLabelledIssuesAsync(string repoPath, string label, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref AllLabelledCalls);
        FailIfIssuesDisabled(repoPath);
        await DesignCall(cancellationToken);
        return MilestoneIssuesOf.TryGetValue(RepoKey(repoPath), out var list)
            ? [.. list.Values.Select(Labelled).Where(i => i.Labels?.Contains(label, StringComparer.OrdinalIgnoreCase) == true).OrderByDescending(i => i.Number)]
            : [];
    }

    public async Task<MilestoneIssue> CreateLabelledIssueAsync(string repoPath, string title, string body, string label, CancellationToken cancellationToken)
    {
        await DesignCall(cancellationToken);
        IssuesCreated.Enqueue((repoPath, title, body));
        var made = AddIssue(repoPath, title, null, body: body);
        IssueLabels.GetOrAdd(made.Number, _ => []).TryAdd(label, 0);
        return Labelled(made);
    }

    public ConcurrentQueue<(int Number, string Head, string Method)> Merged { get; } = [];

    /// <summary>The (repo, issue number) pairs GitHub says are closed (#753, #1978); the repo is normalised with RepoKey, seeded by <see cref="CloseOnGitHub"/>.</summary>
    public HashSet<(string Repo, int Number)> IssuesClosedOnGitHub { get; } = [];

    public void CloseOnGitHub(string repoPath, int number) => IssuesClosedOnGitHub.Add((RepoKey(repoPath), number));

    /// <summary>One branch's PR in one repo, by (RepoKey, branch), read before <see cref="PrOf"/> and <see cref="Pr"/> (#1978).</summary>
    public Dictionary<(string Repo, string Branch), PullRequest> PrIn { get; } = [];

    public void PrOfBranchIn(string repoPath, string branch, PullRequest pr) => PrIn[(RepoKey(repoPath), branch)] = pr;

    /// <summary>What GitHub says of an issue's closing, by number (#1442); a number not here answers null, as a read GitHub would not answer.</summary>
    public ConcurrentDictionary<int, IssueClosure> IssueClosures { get; } = new();

    /// <summary>How many times <see cref="IssueClosureAsync"/> was asked, to hold the sweep to reading only what it needs.</summary>
    public int IssueClosureReads;

    public Task<IssueClosure?> IssueClosureAsync(string repoPath, int number, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref IssueClosureReads);
        return Task.FromResult(IssueClosures.TryGetValue(number, out var closure) ? closure : null);
    }

    /// <summary>The merged PRs each repo folder path lists (null answers as a gh that could not say), and how many times they were asked for.</summary>
    public ConcurrentDictionary<string, MergedPullRequest[]?> MergedPrs { get; } = new(StringComparer.OrdinalIgnoreCase);

    public int MergedPrListings;

    public Task<MergedPullRequest[]?> MergedPullRequestsAsync(string repoPath, int limit, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref MergedPrListings);
        return Task.FromResult(MergedPrs.TryGetValue(repoPath, out var listed) ? listed : []);
    }

    /// <summary>The issues each PR (by <c>owner/repo#n</c>) closes on GitHub; a PR with no entry answers null, as a gh that could not say. Its state is <see cref="Prs"/>' entry's, else OPEN.</summary>
    public ConcurrentDictionary<string, int[]> ClosingIssues { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>PRs (by <c>owner/repo#n</c>) that also close an issue of another repo: their read names it, as GhCli does.</summary>
    public ConcurrentBag<string> ClosesForeignIssue { get; } = [];

    /// <summary>How many times each PR's closing issues were read, by <c>owner/repo#n</c>.</summary>
    public ConcurrentDictionary<string, int> ClosingIssueReads { get; } = new(StringComparer.OrdinalIgnoreCase);

    public Task<PrClosingIssues?> ClosingIssuesAsync(string repoPath, int number, CancellationToken cancellationToken)
    {
        var key = ClosingIssues.Keys.Concat(ClosesForeignIssue).FirstOrDefault(k => k.EndsWith("#" + number, StringComparison.Ordinal));
        if (key is null)
        {
            return Task.FromResult<PrClosingIssues?>(null);
        }
        ClosingIssueReads.AddOrUpdate(key, 1, (_, n) => n + 1);
        var state = Prs.TryGetValue(key, out var pr) ? pr.State : "OPEN";
        var issues = ClosingIssues.TryGetValue(key, out var closes) ? closes : [];
        var foreign = ClosesForeignIssue.Contains(key, StringComparer.OrdinalIgnoreCase) ? "other/repo#5" : null;
        return Task.FromResult<PrClosingIssues?>(new PrClosingIssues(issues, state, foreign));
    }

    /// <summary>Asking gh in a folder that is not cloned fails as a process start in a missing folder does (#1978), so a caller that skips IsCloned is seen.</summary>
    private void ThrowIfUncloned(string repoPath)
    {
        if (!IsCloned(repoPath))
        {
            throw new InvalidOperationException($"gh started in {repoPath}, which is not cloned");
        }
    }

    public Task<bool?> IssueClosedAsync(string repoPath, int number, CancellationToken cancellationToken)
    {
        ThrowIfUncloned(repoPath);
        return Task.FromResult<bool?>(IssueUnreadable ? null : IssuesClosedOnGitHub.Contains((RepoKey(repoPath), number)));
    }

    /// <summary>When set, reading whether an issue is closed cannot say, as a gh that failed.</summary>
    public bool IssueUnreadable { get; set; }

    /// <summary>When set, reading the PR of a branch fails with it, as a gh that could not reach GitHub.</summary>
    public string? PrFails { get; set; }

    /// <summary>One branch's PR, by branch, over <see cref="Pr"/>: flights whose PRs are told apart.</summary>
    public Dictionary<string, PullRequest> PrOf { get; } = new(StringComparer.Ordinal);

    // The labels are what the fake keeps on the PR, so a label taken off by hand is read as GitHub says it.
    public async Task<PullRequest?> PullRequestAsync(string repoPath, string branch, CancellationToken cancellationToken)
    {
        ThrowIfUncloned(repoPath);
        Counted(repoPath, nameof(PullRequestAsync));
        await Called(nameof(PullRequestAsync));
        if (Gh is { } gh)
        {
            return await gh.PullRequestAsync(repoPath, branch, cancellationToken);
        }
        if (PrFails is { } why)
        {
            throw new FlightException(why);
        }
        return (PrIn.TryGetValue((RepoKey(repoPath), branch), out var inRepo) ? inRepo : PrOf.TryGetValue(branch, out var own) ? own : Pr) is { } pr
            ? pr with { Labels = Labels.TryGetValue(pr.Number, out var labels) ? [.. InOrder(labels)] : [], Rebaseable = pr.Rebaseable ?? (pr is { State: "OPEN", Mergeable: "MERGEABLE" } && BaseRebases ? CanBeRebased : null) }
            : null;
    }

    /// <summary>Whether a merge joins a merge queue rather than merging, as on a base that has one.</summary>
    public bool Queues { get; set; }

    /// <summary>When set, MergeAsync refuses any head other than the first it took, as a queue does a PR pushed since, whose checks have not run.</summary>
    public bool MergeRefusesLaid { get; set; }

    /// <summary>When set, MergeAsync refuses with it, as GitHub does a PR that is behind or conflicts.</summary>
    public string? MergeRefuses { get; set; }

    /// <summary>When set, a merge is answered with this GitHub text: "already in the queue" counts as queued, anything else refuses.</summary>
    public string? MergeAnswers { get; set; }

    /// <summary>One GitHub text per merge call, in order (empty: that call merges); a call past the end merges. Each text is taken by exactly one call.</summary>
    public ConcurrentQueue<string> MergeScript { get; } = [];

    /// <summary>What AllowedMergeMethodsAsync answers; all three by default.</summary>
    public AllowedMergeMethods? AllowedMethods { get; set; } = new(true, true, true);

    public Task<AllowedMergeMethods?> AllowedMergeMethodsAsync(string repoPath, CancellationToken cancellationToken) =>
        Gh is { } gh ? gh.AllowedMergeMethodsAsync(repoPath, cancellationToken) : Task.FromResult(AllowedMethods);

    /// <summary>When set, MergeAsync waits for it first, so a test can hold a merge at the forge.</summary>
    public Task? MergeHold { get; set; }

    /// <summary>Completed when MergeAsync first reaches MergeHold.</summary>
    public TaskCompletionSource MergeHoldReached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async Task<bool> MergeAsync(string repoPath, int number, string head, string method, CancellationToken cancellationToken)
    {
        await Called(nameof(MergeAsync));
        if (Gh is { } gh)
        {
            return await gh.MergeAsync(repoPath, number, head, method, cancellationToken);
        }
        if (MergeHold is { } held)
        {
            MergeHoldReached.TrySetResult();
            await held;
        }
        if (MergeAnswers is not null)
        {
            var answer = Pilot.Node.Flights.MergeAnswers.Classify(1, "", MergeAnswers);
            return answer.Kind == MergeAnswerKind.Done ? true : throw new MergeRefusedException(answer.Kind, answer.Message, MergeAnswers);
        }
        // An empty scripted text is still taken: that call merges.
        if (MergeScript.TryDequeue(out var scripted) && scripted.Length > 0)
        {
            var answer = Pilot.Node.Flights.MergeAnswers.Classify(1, "", scripted);
            return answer.Kind == MergeAnswerKind.Done ? Queues : throw new MergeRefusedException(answer.Kind, answer.Message, scripted);
        }
        if (MergeRefuses is not null)
        {
            throw new FlightException(MergeRefuses);
        }
        if (MergeRefusesLaid && Pr is { } shown && head != shown.Head)
        {
            throw new FlightException("the merge queue takes no PR whose required checks have not passed");
        }
        Merged.Enqueue((number, head, method));
        return Queues;
    }

    /// <summary>What ChecksAsync answers for any PR.</summary>
    public string? Checks { get; set; }

    /// <summary>What ChecksSummaryAsync answers for any PR, and so what ChecksAsync's status is; null to derive it from <see cref="Checks"/>, with no counts.</summary>
    public ChecksSummary? Summary { get; set; }

    /// <summary>What ChecksSummaryAsync answers for one PR, by number, over <see cref="Summary"/>: null for a PR with no checks (yet).</summary>
    public Dictionary<int, ChecksSummary?> SummaryOf { get; } = [];

    public Task<string?> ChecksAsync(string repoPath, int number, CancellationToken cancellationToken)
    {
        Counted(repoPath, nameof(ChecksAsync));
        if (Gh is { } gh)
        {
            return gh.ChecksAsync(repoPath, number, cancellationToken);
        }
        return Task.FromResult(SummaryOf.TryGetValue(number, out var own) ? own?.Status : Summary?.Status ?? Checks);
    }

    public Task<ChecksSummary?> ChecksSummaryAsync(string repoPath, int number, CancellationToken cancellationToken)
    {
        Counted(repoPath, nameof(ChecksSummaryAsync));
        if (Gh is { } gh)
        {
            return gh.ChecksSummaryAsync(repoPath, number, cancellationToken);
        }
        return Task.FromResult(SummaryOf.TryGetValue(number, out var own) ? own : Summary ?? (Checks is { } status ? GhAnswers.ChecksOf(status) : null));
    }

    /// <summary>Whether the repo allows GitHub's auto-merge, as AutoMergeAllowedAsync answers.</summary>
    public bool AutoMergeAllowed { get; set; }

    /// <summary>When set, ArmAutoMergeAsync fails with it, as GitHub refusing a PR with nothing to wait for.</summary>
    public string? ArmFails { get; set; }

    /// <summary>When set, AutoMergeArmedAsync cannot say (null), as when GitHub refuses the read.</summary>
    public bool ArmedUnknown { get; set; }

    /// <summary>When set, DisarmAutoMergeAsync fails with it.</summary>
    public string? DisarmFails { get; set; }

    /// <summary>When set, DisarmAutoMergeAsync throws it (a rate limit, say), ahead of <see cref="DisarmFails"/>.</summary>
    public Exception? DisarmFailure { get; set; }

    /// <summary>Every auto-merge armed, as (PR number, head, method).</summary>
    public ConcurrentQueue<(int Number, string Head, string Method)> AutoMergeArmed { get; } = [];

    /// <summary>Every auto-merge disarmed, by PR number.</summary>
    public ConcurrentQueue<int> AutoMergeDisarmed { get; } = [];

    public Task<bool> AutoMergeAllowedAsync(string repoPath, CancellationToken cancellationToken) => Task.FromResult(AutoMergeAllowed);

    /// <summary>The repo's setting as AutoMergeSettingAsync answers: null (unknown) unless a test sets it, so every other test keeps today's check.</summary>
    public bool? AutoMergeSetting { get; set; }

    public Task<bool?> AutoMergeSettingAsync(string repoPath, CancellationToken cancellationToken) => Task.FromResult(AutoMergeSetting);

    /// <summary>Base branches GitHub protects (branch protection or a ruleset rule), by name; any other is open to a plain push.</summary>
    public HashSet<string> ProtectedBranches { get; } = new(StringComparer.Ordinal);

    /// <summary>Every branch whose protection was asked, in order.</summary>
    public ConcurrentQueue<string> ProtectionAsked { get; } = [];

    /// <summary>The merge method of the base's merge queue (REBASE, SQUASH, MERGE); null is no merge queue rule.</summary>
    public string? MergeQueueMethod { get; set; }

    public Task<string?> MergeQueueMethodAsync(string repoPath, string branch, CancellationToken cancellationToken) =>
        Gh is { } gh ? gh.MergeQueueMethodAsync(repoPath, branch, cancellationToken) : Task.FromResult(MergeQueueMethod);

    /// <summary>GraphQL's canBeRebased for every PR the fake answers: null is not read, as on a base that does not merge by rebase.</summary>
    public bool? CanBeRebased { get; set; }

    /// <summary>The base merges by rebase as the real helper reads it: the queue's <see cref="MergeQueueMethod"/>, else the repo's <see cref="AllowedMethods"/>.</summary>
    public bool BaseRebases => MergeMethods.Rebases(MergeQueueMethod, AllowedMethods);

    public Task<bool> BaseMergesByRebaseAsync(string repoPath, string branch, CancellationToken cancellationToken) =>
        Gh is { } gh ? gh.BaseMergesByRebaseAsync(repoPath, branch, cancellationToken) : Task.FromResult(BaseRebases);

    public Task<bool> BranchUnprotectedAsync(string repoPath, string branch, CancellationToken cancellationToken)
    {
        ProtectionAsked.Enqueue(branch);
        return Task.FromResult(!ProtectedBranches.Contains(branch));
    }

    /// <summary>
    /// The mergeStateStatus GitHub gives the PR when auto-merge is armed on it: BLOCKED (a required check pending) by default;
    /// CLEAN, HAS_HOOKS and UNSTABLE are immediately mergeable, which gh's own <c>pr merge --auto</c> merges at once instead of
    /// arming (gh 2.86 merge.go), so the real arm refuses them and this fake does, merging nothing.
    /// </summary>
    public string MergeStateStatus { get; set; } = "BLOCKED";

    public Task ArmAutoMergeAsync(string repoPath, int number, string head, string method, CancellationToken cancellationToken)
    {
        if (ArmFails is { } why)
        {
            return Task.FromException(new FlightException(why));
        }
        if (GhCli.ImmediatelyMergeable(MergeStateStatus))
        {
            return Task.FromException(new FlightException($"GitHub will not arm auto-merge on #{number}: it is in {MergeStateStatus.ToLowerInvariant()} status, so it has no required check to wait for"));
        }
        AutoMergeArmed.Enqueue((number, head, method));
        return Task.CompletedTask;
    }

    public Task<bool?> AutoMergeArmedAsync(string repoPath, int number, CancellationToken cancellationToken)
    {
        Counted(repoPath, nameof(AutoMergeArmedAsync));
        if (ArmedUnknown)
        {
            return Task.FromResult<bool?>(null);
        }
        return Task.FromResult<bool?>(AutoMergeArmed.Any(a => a.Number == number) && !AutoMergeDisarmed.Contains(number));
    }

    /// <summary>How many times DisarmAutoMergeAsync was called, a failed call included (counted before it throws).</summary>
    public int DisarmAttempts => _disarmAttempts;

    private int _disarmAttempts;

    public Task DisarmAutoMergeAsync(string repoPath, int number, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _disarmAttempts);
        if (DisarmFailure is { } failure)
        {
            return Task.FromException(failure);
        }
        if (DisarmFails is { } why)
        {
            return Task.FromException(new FlightException(why));
        }
        AutoMergeDisarmed.Enqueue(number);
        return Task.CompletedTask;
    }

    /// <summary>How many times the failed runs were asked to run again, each as the PR's number.</summary>
    public ConcurrentQueue<int> Reruns { get; } = [];

    public async Task<int> RerunFailedChecksAsync(string repoPath, int number, CancellationToken cancellationToken)
    {
        await Called(nameof(RerunFailedChecksAsync));
        Reruns.Enqueue(number);
        return 1;
    }

    /// <summary>The failed run of a PR's own checks, or of its merge queue entry, by PR number and whether it is the queue's; none listed reads as none.</summary>
    public Dictionary<(int Number, bool MergeGroup), FailedRun> FailedRuns { get; } = [];

    /// <summary>When set, reading a failed run yields nothing, as a gh that could not read it.</summary>
    public bool FailedRunFails { get; set; }

    /// <summary>What <c>gh run view --log-failed</c> prints per run id; a run not listed, or listed null, is one gh could not read.</summary>
    public System.Collections.Concurrent.ConcurrentDictionary<long, string?> RunLogs { get; } = new();

    /// <summary>The failed checks of each PR, by number; one not listed has none.</summary>
    public System.Collections.Concurrent.ConcurrentDictionary<int, FailedCheck[]> FailedChecks { get; } = new();

    public Task<FailedCheck[]> FailedChecksAsync(string repoPath, int number, CancellationToken cancellationToken) =>
        Task.FromResult(FailedChecks.GetValueOrDefault(number) ?? []);

    /// <summary>The <c>run_attempt</c> of each run id; one not listed is on its first attempt, as <see cref="CiRun.Attempt"/>'s default.</summary>
    public System.Collections.Concurrent.ConcurrentDictionary<long, int> RunAttempts { get; } = new();

    /// <summary>How many times a run's attempt was asked for (its attempt comes with it).</summary>
    public int RunStateReads => _runStateReads;

    private int _runStateReads;

    /// <summary>A run's state as GitHub shows it now; one not listed is completed on its <see cref="RunAttempts"/> attempt, ended at <see cref="DefaultRunEnd"/>.</summary>
    public System.Collections.Concurrent.ConcurrentDictionary<long, RunState> RunStates { get; } = new();

    /// <summary>The end (updated_at) of a run whose state was not set.</summary>
    public DateTimeOffset DefaultRunEnd { get; set; } = DateTimeOffset.UnixEpoch;

    /// <summary>When set, reading a run's state fails as a gh that could not reach GitHub.</summary>
    public bool RunStateFails { get; set; }

    public Task<RunState?> RunStateAsync(string repoPath, long runId, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _runStateReads);
        return Task.FromResult(RunStateFails ? null : RunStates.TryGetValue(runId, out var s) ? s : new RunState(RunAttempts.GetValueOrDefault(runId, 1), true, DefaultRunEnd));
    }

    /// <summary>The run ids that were asked to run again, in order.</summary>
    public ConcurrentQueue<long> RunReruns { get; } = [];

    /// <summary>The merge-group runs not completed, as the actions runs read says them (#867); null makes the read fail.</summary>
    public List<MergeGroupRun>? QueueRuns { get; set; } = [];

    /// <summary>The merge-queue branches that exist; null makes the read fail.</summary>
    public List<string>? QueueBranches { get; set; } = [];

    /// <summary>The run ids cancelled, in order; a run in <see cref="CancelRefused"/> is refused with its words instead.</summary>
    public ConcurrentQueue<long> CancelledRuns { get; } = [];

    public Dictionary<long, string> CancelRefused { get; } = [];

    public Task<MergeGroupRun[]?> OpenQueueRunsAsync(string repoPath, CancellationToken cancellationToken) =>
        Task.FromResult(QueueRuns is null ? null : QueueRuns.Where(r => !CancelledRuns.Contains(r.Id)).ToArray());

    public Task<string[]?> QueueBranchesAsync(string repoPath, CancellationToken cancellationToken) => Task.FromResult(QueueBranches?.ToArray());

    public Task CancelRunAsync(string repoPath, long runId, CancellationToken cancellationToken)
    {
        if (CancelRefused.TryGetValue(runId, out var refused))
        {
            throw new FlightException($"GitHub would not cancel run {runId}: {refused}");
        }
        CancelledRuns.Enqueue(runId);
        return Task.CompletedTask;
    }
    /// <summary>The merge queue's check timeout in minutes, as the base's rules say it (#867); null when there is none.</summary>
    public int? QueueCheckTimeout { get; set; }

    public Task<int?> QueueCheckTimeoutAsync(string repoPath, string branch, CancellationToken cancellationToken) => Task.FromResult(QueueCheckTimeout);

    public Task RerunRunAsync(string repoPath, long runId, CancellationToken cancellationToken)
    {
        RunReruns.Enqueue(runId);
        return Task.CompletedTask;
    }

    /// <summary>When set, reading a run's log fails as a gh that could not reach GitHub.</summary>
    public bool RunLogFails { get; set; }

    /// <summary>Serve a log for a run not completed too, which gh never does: for a test that stands for a log the node already read before the rerun began.</summary>
    public bool ServeLogOfRunsStillGoing { get; set; }

    /// <summary>How many run logs were asked for.</summary>
    public int RunLogReads { get; private set; }

    /// <summary>
    /// Awaited as RunFailedLogAsync begins, with the run id: a gh that takes as long as the test says (pilot #2215). A hook of its own, not
    /// <see cref="OnCall"/>, so a test that sets that one sees no new call. Null answers at once.
    /// </summary>
    public Func<long, Task>? OnRunFailedLog { get; set; }

    public async Task<string?> RunFailedLogAsync(string repoPath, long runId, CancellationToken cancellationToken)
    {
        if (OnRunFailedLog is { } hook)
        {
            await hook(runId);
        }
        RunLogReads++;
        if (RunLogFails)
        {
            throw new FlightException("gh could not reach GitHub");
        }
        // gh refuses the failed log of a run that is still in progress ("logs will be available when it is complete") and exits 1.
        return !ServeLogOfRunsStillGoing && RunStates.TryGetValue(runId, out var state) && !state.Completed ? null : RunLogs.GetValueOrDefault(runId);
    }

    public Task<FailedRun?> FailedRunAsync(string repoPath, int number, bool mergeGroup, CancellationToken cancellationToken) =>
        Task.FromResult(!FailedRunFails && FailedRuns.TryGetValue((number, mergeGroup), out var run) ? run : null);

    /// <summary>The base branch's latest completed run; null reads as unknown, as a gh that could not read it.</summary>
    public BaseRun? BaseAnswer { get; set; }

    /// <summary>The branch the base run was last asked for.</summary>
    public string? BaseAsked { get; private set; }

    public Task<BaseRun?> BaseRunAsync(string repoPath, string baseBranch, string? workflow, CancellationToken cancellationToken)
    {
        BaseAsked = baseBranch;
        return Task.FromResult(BaseAnswer);
    }

    /// <summary>The workflow runs each commit has, by commit; a commit with none listed has none.</summary>
    public Dictionary<string, WorkflowRun[]> Runs { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>When set, listing runs fails with it, as a gh that could not reach GitHub.</summary>
    public string? RunsFail { get; set; }

    public Task<WorkflowRun[]> WorkflowRunsAsync(string repoPath, string commit, CancellationToken cancellationToken) =>
        RunsFail is { } why ? Task.FromException<WorkflowRun[]>(new FlightException(why)) : Task.FromResult(RunsHook?.Invoke(commit) ?? (Runs.TryGetValue(commit, out var runs) ? runs : []));

    /// <summary>The CI runs of each branch with their runner time, by branch name; a branch with none listed has none (PIL795).</summary>
    public Dictionary<string, CiRun[]> CiRuns { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>How many times the CI runs of a branch were read.</summary>
    public int CiReads;

    /// <summary>When set, reading the CI runs fails with it, as a gh that could not reach GitHub.</summary>
    public string? CiRunsFail { get; set; }

    /// <summary>Awaited as CiRunsAsync begins: what happens while GitHub lists the runs (pilot #2215). Null answers at once.</summary>
    public Func<Task>? OnCiRuns { get; set; }

    public async Task<CiRun[]> CiRunsAsync(string repoPath, string branch, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref CiReads);
        if (OnCiRuns is { } hook)
        {
            await hook();
        }
        return CiRunsFail is { } why ? throw new FlightException(why) : CiRuns.TryGetValue(branch, out var runs) ? runs : [];
    }

    /// <summary>What MergeStateAsync answers for any PR; null to derive it from <see cref="Summary"/>/<see cref="Checks"/> and <see cref="Queue"/> as GitHub would say it, none with no checks.</summary>
    public MergeState? Merge { get; set; }

    /// <summary>What MergeStateAsync answers for one PR, by number, over <see cref="Merge"/>.</summary>
    public Dictionary<int, MergeState?> MergeOf { get; } = [];

    public Task<MergeState?> MergeStateAsync(string repoPath, int number, CancellationToken cancellationToken)
    {
        Counted(repoPath, nameof(MergeStateAsync));
        if (Gh is { } gh)
        {
            return gh.MergeStateAsync(repoPath, number, cancellationToken);
        }
        if (MergeOf.TryGetValue(number, out var own))
        {
            return Task.FromResult(own);
        }
        if (Merge is not null)
        {
            return Task.FromResult<MergeState?>(Merge);
        }
        // GitHub's own reader says it, over the checks and queue the fake holds: what the node reads is what ReadMergeState makes of them.
        // The checks are the ones ChecksSummaryAsync answers for this PR, so the two reads cannot disagree: a pending check is 0 of 1 and pending, never 1 of 1 awaiting a check.
        var summary = SummaryOf.TryGetValue(number, out var ownSummary) ? ownSummary : Summary ?? (Checks is { } held ? GhAnswers.ChecksOf(held) : null);
        if (summary is { IsUnread: true })
        {
            // GitHub gave nothing the node could read: no merge state, never a BLOCKED one derived from the unread word.
            return Task.FromResult<MergeState?>(null);
        }
        var status = summary?.Status;
        var checks = new List<(string Bucket, string? Name, string? Link)>();
        if (summary is { } s)
        {
            var failed = s.Status == ChoiceStatus.Failing ? 1 : 0;
            if (failed == 1)
            {
                checks.Add(("fail", s.FailedName ?? "gate", s.FailedLink));
            }
            for (var i = 1 + failed; i <= s.Total; i++)
            {
                checks.Add(i <= s.Done ? ("pass", $"check {i}", null) : ("pending", $"check {i}", null));
            }
        }
        var armed = AutoMergeArmed.Any(a => a.Number == number) && !AutoMergeDisarmed.Contains(number);
        var mergeState = status == ChoiceStatus.Passing ? "CLEAN" : status is null ? null : "BLOCKED";
        return Task.FromResult(GhCli.ReadMergeState(new MergeFacts("OPEN", false, mergeState, "MERGEABLE", null, armed, checks, BaseRebases ? CanBeRebased : null, BaseRebases), Queue));
    }

    /// <summary>What MergeQueueAsync answers for any PR: null, a base with no merge queue, unless set.</summary>
    public MergeQueueState? Queue { get; set; }

    public async Task<MergeQueueState?> MergeQueueAsync(string repoPath, int number, CancellationToken cancellationToken)
    {
        Counted(repoPath, nameof(MergeQueueAsync));
        await Called(nameof(MergeQueueAsync));
        if (Gh is { } gh)
        {
            return await gh.MergeQueueAsync(repoPath, number, cancellationToken);
        }
        return Queue;
    }

    /// <summary>The limit-aware queue read: the opted-in <see cref="Gh"/>'s own (so a refused GraphQL read answers as GhCli does), else <see cref="MergeQueueAsync"/>.</summary>
    public async Task<MergeQueueState?> MergeQueueOrLimitAsync(string repoPath, int number, CancellationToken cancellationToken)
    {
        if (Gh is { } gh)
        {
            Counted(repoPath, nameof(MergeQueueAsync));
            await Called(nameof(MergeQueueAsync));
            return await gh.MergeQueueOrLimitAsync(repoPath, number, cancellationToken);
        }
        return await MergeQueueAsync(repoPath, number, cancellationToken);
    }

    /// <summary>
    /// What the GitHub reads this fake answered, by repo path and call (<c>PullRequestAsync</c>, <c>MergeStateAsync</c>, <c>OpenPullRequestsByHeadAsync</c>…):
    /// a look's cost, as pilot #1293 counts it. Reads made for a batch answer are not counted: the batch is the one call.
    /// </summary>
    public ConcurrentDictionary<(string RepoPath, string Call), int> Reads { get; } = [];

    /// <summary>How many GitHub reads the fake answered for <paramref name="repoPath"/>, of every kind.</summary>
    public int ReadsOf(string repoPath) => Reads.Where(r => r.Key.RepoPath == repoPath).Sum(r => r.Value);

    private static readonly AsyncLocal<bool> InBatch = new();

    private void Counted(string repoPath, string call)
    {
        if (!InBatch.Value)
        {
            Reads.AddOrUpdate((repoPath, call), 1, (_, n) => n + 1);
        }
    }

    /// <summary>When the oldest running check of a PR (by number) started, as the batch read says it (<see cref="OpenPullRequest.CiStartedAt"/>).</summary>
    public ConcurrentDictionary<int, DateTimeOffset> CiStarted { get; } = [];

    /// <summary>How long the longest check of a PR (by number) with all checks done took, as the batch read says it (<see cref="OpenPullRequest.CiRunLength"/>).</summary>
    public ConcurrentDictionary<int, TimeSpan> CiLength { get; } = [];

    /// <summary>The branches whose open PRs <see cref="OpenPullRequestsByHeadAsync"/> lists, by repo path; a repo not named has no batch answer (null), as a gh that could not say.</summary>
    public ConcurrentDictionary<string, ConcurrentQueue<string>> OpenBranches { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>What else the batch read lists, before the PRs of <see cref="OpenBranches"/>, as GitHub lists the newest updated first: a fork's PR, or a second one of a branch.</summary>
    public OpenPullRequest[] ListedFirst { get; set; } = [];

    /// <summary>The batch read, over what the single reads answer (so the two cannot disagree), counted as one read.</summary>
    public async Task<OpenPullRequest[]?> OpenPullRequestsByHeadAsync(string repoPath, CancellationToken cancellationToken)
    {
        Counted(repoPath, nameof(OpenPullRequestsByHeadAsync));
        if (!OpenBranches.TryGetValue(repoPath, out var branches))
        {
            return null;
        }
        InBatch.Value = true;
        try
        {
            var found = new List<OpenPullRequest>();
            foreach (var branch in branches)
            {
                if (await PullRequestAsync(repoPath, branch, cancellationToken) is not { State: "OPEN" } pr)
                {
                    continue;
                }
                found.Add(new OpenPullRequest(branch, pr, await MergeStateAsync(repoPath, pr.Number, cancellationToken), await ChecksSummaryAsync(repoPath, pr.Number, cancellationToken),
                    await AutoMergeArmedAsync(repoPath, pr.Number, cancellationToken) == true, await MergeQueueAsync(repoPath, pr.Number, cancellationToken),
                    CiStarted.TryGetValue(pr.Number, out var started) ? started : null, CiLength.TryGetValue(pr.Number, out var length) ? length : null));
            }
            return [.. ListedFirst, .. found];
        }
        finally
        {
            InBatch.Value = false;
        }
    }

    /// <summary>Every dequeue the node asked for, by PR number.</summary>
    public ConcurrentQueue<int> Dequeued { get; } = [];

    /// <summary>When set, DequeueAsync fails with it.</summary>
    public string? DequeueFails { get; set; }

    /// <summary>When set, DequeueAsync fails with this exception itself (a RateLimitedException, say), before <see cref="DequeueFails"/>.</summary>
    public Exception? DequeueFailure { get; set; }

    /// <summary>Run as a dequeue is made, before it is recorded: what a test reads of the world at that moment (PIL836: whether the push came first).</summary>
    public Action? OnDequeued { get; set; }

    public Task DequeueAsync(string repoPath, int number, CancellationToken cancellationToken)
    {
        if (DequeueFailure is { } failure)
        {
            return Task.FromException(failure);
        }
        if (DequeueFails is { } why)
        {
            return Task.FromException(new FlightException(why));
        }
        OnDequeued?.Invoke();
        Dequeued.Enqueue(number);
        // The queue lets it go: the PR is not queued any more, and GitHub says it was removed by hand.
        if (Queue is { Queued: true } queued)
        {
            Queue = GhAnswers.MergeQueue("dropped", head: queued.Head, removedAt: DateTimeOffset.UtcNow, removedReason: "MANUALLY_REMOVED");
        }
        return Task.CompletedTask;
    }

    /// <summary>Every draft (true) or ready (false) the node asked for, by PR number.</summary>
    public ConcurrentQueue<(int Number, bool Draft)> DraftCalls { get; } = [];

    /// <summary>When set, SetDraftAsync fails with it, as a gh that could not reach GitHub.</summary>
    public string? DraftFails { get; set; }

    public async Task SetDraftAsync(string repoPath, int number, bool draft, CancellationToken cancellationToken)
    {
        await Called(nameof(SetDraftAsync));
        if (DraftFails is { } why)
        {
            throw new FlightException(why);
        }
        DraftCalls.Enqueue((number, draft));
        if (Pr is { } held && held.Number == number)
        {
            Pr = held with { Draft = draft };
        }
        foreach (var (key, pr) in Prs.ToList())
        {
            if (pr.Number == number)
            {
                Prs[key] = pr with { Draft = draft };
            }
        }
    }

    public ConcurrentQueue<(string Branch, string Base, string Title, string Body)> Created { get; } = [];

    /// <summary>When set, <see cref="CreateAsync"/> throws it instead of opening a PR (a refusal of GitHub's); null by default.</summary>
    public Exception? CreateThrows { get; set; }

    /// <summary>How many times <see cref="CreateAsync"/> was asked, a refused ask included.</summary>
    public int CreateAttempts => Volatile.Read(ref _createAttempts);

    private int _createAttempts;

    public async Task<PullRequest> CreateAsync(string repoPath, string branch, string baseBranch, string title, string body, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _createAttempts);
        await Called(nameof(CreateAsync));
        if (CreateThrows is { } thrown)
        {
            throw thrown;
        }
        Created.Enqueue((branch, baseBranch, title, body));
        Pr = GhAnswers.PullRequestByBranch(number: 70 + Created.Count, head: "cafe0000cafe0000", url: $"https://github.com/x/tianwen/pull/{70 + Created.Count}");
        return Pr;
    }

    /// <summary>Every draft PR opened (a merge batch's), as (number, branch, base, title); numbered from 901, apart from <see cref="Pr"/>.</summary>
    public ConcurrentQueue<(int Number, string Branch, string Base, string Title)> Drafts { get; } = [];

    public Task<int> OpenDraftAsync(string repoPath, string branch, string baseBranch, string title, string body, CancellationToken cancellationToken)
    {
        var number = 901 + Interlocked.Increment(ref _drafts) - 1;
        Drafts.Enqueue((number, branch, baseBranch, title));
        return Task.FromResult(number);
    }

    private int _drafts;

    /// <summary>Every PR closed unmerged, by number.</summary>
    public ConcurrentQueue<int> ClosedPrs { get; } = [];

    /// <summary>The comment each PR was closed with, by number.</summary>
    public ConcurrentDictionary<int, string> CloseComments { get; } = new();

    public Task ClosePullRequestAsync(string repoPath, int number, string comment, CancellationToken cancellationToken)
    {
        ClosedPrs.Enqueue(number);
        CloseComments[number] = comment;
        return Task.CompletedTask;
    }

    /// <summary>Any repo's PRs, by <c>owner/repo#n</c>, as gh pr view -R reads them.</summary>
    public ConcurrentDictionary<string, PullRequest> Prs { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>How many times each PR, by <c>owner/repo#n</c>, was read by number.</summary>
    public ConcurrentDictionary<string, int> PrReads { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Run as each PullRequestOfAsync begins, with <c>owner/name#number</c>: a test moves a PR's head the moment the node has pushed to it, as GitHub does. Null does nothing.</summary>
    public Action<string>? OnPullRequestRead { get; set; }

    public Task<PullRequest> PullRequestOfAsync(string repo, int number, CancellationToken cancellationToken)
    {
        // Taken before the read is counted: a test that waits for the count may change them right after.
        string[] shown = Labels.TryGetValue(number, out var labels) ? [.. InOrder(labels)] : [];
        PrReads.AddOrUpdate($"{repo}#{number}", 1, (_, n) => n + 1);
        if (Gh is { } gh)
        {
            return gh.PullRequestOfAsync(repo, number, cancellationToken);
        }
        OnPullRequestRead?.Invoke($"{repo}#{number}");
        // With the labels the fake keeps on the PR, as PullRequestAsync answers them.
        return Prs.TryGetValue($"{repo}#{number}", out var pr) ? Task.FromResult(pr with { Labels = shown })
            : Task.FromException<PullRequest>(new FlightException($"gh could not read {repo}#{number}: not found"));
    }

    /// <summary>Where each repo, <c>owner/name</c>, clones from: a local bare repo standing in for GitHub.</summary>
    public Dictionary<string, string> Origins { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Every clone made, by repo and path.</summary>
    public ConcurrentQueue<(string Repo, string Path)> Cloned { get; } = [];

    public async Task CloneAsync(string repo, string path, CancellationToken cancellationToken)
    {
        if (!Origins.TryGetValue(repo, out var origin))
        {
            throw new FlightException($"gh could not clone {repo}: not found");
        }
        Directory.CreateDirectory(Path.GetDirectoryName(path).ShouldNotBeNull());
        // An origin a test's model owns (PrFixTestsBase on FakeRepoGit) is cloned by the model, so the clone starts no git process.
        var folder = Path.GetDirectoryName(path).ShouldNotBeNull();
        var run = FakeRepoGit.Owning(origin) is { } fake
            ? fake.Run(["clone", "-q", origin, path], folder)
            : await new GitCli().RunAsync(["clone", "-q", origin, path], folder, cancellationToken);
        if (!run.Ok)
        {
            throw new FlightException($"gh could not clone {repo}: {run.Why}");
        }
        Cloned.Enqueue((repo, path));
    }

    /// <summary>Every <c>pilot/review</c> status set, in order: the commit, its state, its description and the page it links to.</summary>
    public ConcurrentQueue<(string Sha, string State, string Description, string? Url)> Statuses { get; } = [];

    /// <summary>When set, a status write fails with it, as GitHub refusing it.</summary>
    public string? StatusFails { get; set; }

    /// <summary>Called with the commit as a status write begins, before it is answered: what the node's own state held just before the write.</summary>
    public Action<string>? OnStatus { get; set; }

    public Task SetCommitStatusAsync(string repoPath, string sha, string state, string description, string? targetUrl, CancellationToken cancellationToken)
    {
        OnStatus?.Invoke(sha);
        if (StatusFails is { } why)
        {
            return Task.FromException(new FlightException(why));
        }
        Statuses.Enqueue((sha, state, description, targetUrl));
        return Task.CompletedTask;
    }

    /// <summary>The labels each PR carries, by number, each set read through its Keys: a pilot: label replaces any other, as the real call does; others are left.</summary>
    public ConcurrentDictionary<int, ConcurrentDictionary<string, byte>> Labels { get; } = [];

    /// <summary>Seeds the labels a PR carries, replacing any it had.</summary>
    public void SetLabels(int number, params string[] labels) => Labels[number] = LabelSet(labels);

    /// <summary>Seeds the labels an issue carries, replacing any it had.</summary>
    public void SetIssueLabels(int number, params string[] labels) => IssueLabels[number] = LabelSet(labels);

    private static ConcurrentDictionary<string, byte> LabelSet(IEnumerable<string> labels) => new(labels.Select(l => KeyValuePair.Create(l, (byte)0)));

    /// <summary>A label set as a call reads it: in ordinal order, since a concurrent set's own order follows string hashes, which change from run to run.</summary>
    private static IEnumerable<string> InOrder(ConcurrentDictionary<string, byte> labels) => labels.Keys.Order(StringComparer.Ordinal);

    /// <summary>Every pilot: label asked for, by PR number, in order.</summary>
    public ConcurrentQueue<(int Number, string Label)> LabelCalls { get; } = [];

    /// <summary>When set, a label write fails with it, as GitHub refusing it.</summary>
    public string? LabelFails { get; set; }

    /// <summary>When set with <see cref="LabelHoldOn"/>, the label write with that number (1-based, counted from when LabelHoldOn is set) waits for it before it lands, as a slow GitHub.</summary>
    public Task? LabelHold { get; set; }

    /// <summary>The 1-based number of the label write <see cref="LabelHold"/> holds; setting it restarts the count.</summary>
    public int LabelHoldOn { get => _labelHoldOn; set { _labelHoldOn = value; _labelWrites = 0; } }

    /// <summary>Completed once the held label write is reached.</summary>
    public TaskCompletionSource LabelHoldReached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private int _labelHoldOn;
    private int _labelWrites;

    public async Task SetPilotLabelAsync(string repoPath, int number, string label, CancellationToken cancellationToken)
    {
        if (LabelFails is { } why)
        {
            throw new FlightException(why);
        }
        if (LabelHold is { } held && Interlocked.Increment(ref _labelWrites) == _labelHoldOn)
        {
            LabelHoldReached.TrySetResult();
            await held;
        }
        LabelCalls.Enqueue((number, label));
        var labels = Labels.GetOrAdd(number, _ => []);
        foreach (var other in PilotMarks.LabelsToRemove(labels.Keys, label))
        {
            labels.TryRemove(other, out _);
        }
        labels.TryAdd(label, 0);
    }

    /// <summary>Every label asked to come off, by PR number, in order.</summary>
    public ConcurrentQueue<(int Number, string Label)> RemoveCalls { get; } = [];

    public Task RemoveLabelAsync(string repoPath, int number, string label, CancellationToken cancellationToken)
    {
        RemoveCalls.Enqueue((number, label));
        if (Labels.TryGetValue(number, out var set))
        {
            set.TryRemove(label, out _);
        }
        return Task.CompletedTask;
    }

    /// <summary>The labels each issue carries, by number, each set read through its Keys.</summary>
    public ConcurrentDictionary<int, ConcurrentDictionary<string, byte>> IssueLabels { get; } = [];

    /// <summary>The labels made in the repo, in order.</summary>
    public ConcurrentDictionary<string, byte> LabelsCreated { get; } = [];

    /// <summary>Every comment made on an issue, by number.</summary>
    public ConcurrentQueue<(int Number, string Body)> IssueComments { get; } = [];

    private int _labelListReads;

    /// <summary>How many times <see cref="IssueLabelsAsync"/> was asked (<see cref="IssueLabelsOrThrowAsync"/> asks it too): a held flight's issue is never read (pilot #1293).</summary>
    public int IssueLabelListReads => Volatile.Read(ref _labelListReads);

    private int _priorityReads;

    /// <summary>How many times <see cref="IssuePriorityAsync"/> was asked.</summary>
    public int PriorityReads => Volatile.Read(ref _priorityReads);

    /// <summary>Called with the count of priority reads as each one is asked: a test puts a state change between two asks of the node.</summary>
    public Action<int>? OnPriorityRead { get; set; }

    private int _issueReads;

    /// <summary>How many one-call issue reads (<see cref="IGitHub.IssueReadAsync"/>) were asked: a create reads its item once, labels and title together.</summary>
    public int IssueReads => Volatile.Read(ref _issueReads);

    /// <summary>Called as each one-call issue read is asked: a test moves its clock on by what the read cost.</summary>
    public Action? OnIssueRead { get; set; }

    public async Task<ItemRead> IssueReadAsync(string repoPath, int number, bool wantTitle, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _issueReads);
        OnIssueRead?.Invoke();
        var labels = IssueLabelsReadFails is null && IssueLabels.TryGetValue(number, out var held) ? InOrder(held).ToArray() : [];
        if (!wantTitle)
        {
            return new ItemRead(labels, null, null);
        }
        try
        {
            return new ItemRead(labels, await IssueTitleAsync(repoPath, number, cancellationToken), null);
        }
        catch (FlightException ex)
        {
            return new ItemRead(labels, null, ex.Message);
        }
    }

    /// <summary>When set, adding an issue label waits for it, as a gh call that has not come back.</summary>
    public TaskCompletionSource? LabelWriteHeld { get; set; }

    public Task<string[]> IssueLabelsAsync(string repoPath, int number, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _labelListReads);
        return Task.FromResult(IssueLabelsReadFails is null && IssueLabels.TryGetValue(number, out var labels) ? InOrder(labels).ToArray() : []);
    }

    /// <summary>When set, a label read that must tell failure from absence (<see cref="IGitHub.IssueLabelsOrThrowAsync"/>) fails with it, as gh exiting non-zero; the plain read answers none, as the real one does.</summary>
    public string? IssueLabelsReadFails { get; set; }

    public Task<string[]> IssueLabelsOrThrowAsync(string repoPath, int number, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _labelReads);
        return IssueLabelsReadFails is { } why ? Task.FromException<string[]>(new FlightException(why)) : IssueLabelsAsync(repoPath, number, cancellationToken);
    }

    private int _labelReads;

    /// <summary>How many times <see cref="IssueLabelsOrThrowAsync"/> was called: a test that says a call reads no labels counts them.</summary>
    public int IssueLabelReads => Volatile.Read(ref _labelReads);

    /// <summary>When set, adding or removing an issue label fails with it, as GitHub refusing it.</summary>
    public string? IssueLabelFails { get; set; }

    private int _labelCalls;

    /// <summary>When set to n, the n-th add or remove of an issue label from now fails once with GitHub refusing it (a call that drops between two label steps).</summary>
    public int? IssueLabelFailsOnCall { get; set; }

    private Task? OneOffLabelFailure()
    {
        if (IssueLabelFailsOnCall is { } n && Interlocked.Increment(ref _labelCalls) == n)
        {
            IssueLabelFailsOnCall = null;
            _labelCalls = 0;
            return Task.FromException(new FlightException("the connection dropped"));
        }
        return null;
    }

    public async Task AddIssueLabelAsync(string repoPath, int number, string label, CancellationToken cancellationToken)
    {
        if (LabelWriteHeld is { } held)
        {
            await held.Task.WaitAsync(cancellationToken);
        }
        await AddIssueLabelNowAsync(repoPath, number, label);
    }

    private Task AddIssueLabelNowAsync(string repoPath, int number, string label)
    {
        if (OneOffLabelFailure() is { } dropped)
        {
            return dropped;
        }
        if (IssueLabelFails is { } why)
        {
            return Task.FromException(new FlightException(why));
        }
        LabelsCreated.TryAdd(label, 0);
        IssueLabels.GetOrAdd(number, _ => []).TryAdd(label, 0);
        return Task.CompletedTask;
    }

    /// <summary>Every label asked to be made in a repo with no item, by repo path, in order.</summary>
    public ConcurrentQueue<(string Repo, string Label)> LabelsEnsured { get; } = [];

    /// <summary>When set, making a label in the repo fails with it, as GitHub refusing it.</summary>
    public string? EnsureFails { get; set; }

    /// <summary>The labels the repo has, as setup lists them; a label made by <see cref="EnsureLabelAsync"/> joins it.</summary>
    public ConcurrentDictionary<string, byte> RepoLabels { get; } = [];

    /// <summary>When set, making a label in the repo waits for it, as a gh call that has not come back.</summary>
    public TaskCompletionSource? EnsureHeld { get; set; }

    public async Task EnsureLabelAsync(string repoPath, string label, CancellationToken cancellationToken)
    {
        if (EnsureHeld is { } held)
        {
            await held.Task.WaitAsync(cancellationToken);
        }
        LabelsEnsured.Enqueue((repoPath, label));
        if (EnsureFails is { } why)
        {
            throw new FlightException(why);
        }
        RepoLabels[label] = 0;
    }

    /// <summary>How many times the Priority field was made in the org.</summary>
    public int FieldsCreated { get; private set; }

    /// <summary>When set, making the Priority field fails with it, as a token that cannot create fields; by default an org the token cannot make fields in.</summary>
    public string? FieldCreateFails { get; set; } = "the token cannot make issue fields";

    public Task<bool> EnsurePriorityFieldAsync(string repoPath, CancellationToken cancellationToken)
    {
        if (HasPriorityField)
        {
            return Task.FromResult(false);
        }
        if (FieldCreateFails is { } why)
        {
            return Task.FromException<bool>(new FlightException(why));
        }
        HasPriorityField = true;
        FieldsCreated++;
        return Task.FromResult(true);
    }

    public Task<string[]> RepoLabelsAsync(string repoPath, CancellationToken cancellationToken) => Task.FromResult(RepoLabels.Keys.ToArray());

    /// <summary>Every repo label deleted, in order.</summary>
    public ConcurrentQueue<string> LabelsDeleted { get; } = [];

    public Task DeleteRepoLabelAsync(string repoPath, string label, CancellationToken cancellationToken)
    {
        LabelsDeleted.Enqueue(label);
        RepoLabels.TryRemove(label, out _);
        return Task.CompletedTask;
    }

    public Task<int> OpenIssuesWithLabelAsync(string repoPath, string label, CancellationToken cancellationToken) =>
        Task.FromResult(IssueLabels.Values.Count(l => l.ContainsKey(label)));

    public Task RemoveIssueLabelAsync(string repoPath, int number, string label, CancellationToken cancellationToken)
    {
        if (OneOffLabelFailure() is { } dropped)
        {
            return dropped;
        }
        if (IssueLabelFails is { } why)
        {
            return Task.FromException(new FlightException(why));
        }
        if (IssueLabels.TryGetValue(number, out var labels))
        {
            labels.TryRemove(label, out _);
        }
        return Task.CompletedTask;
    }

    /// <summary>When on, the repo has the Priority field; off (the default) is a repo or org without one.</summary>
    public bool HasPriorityField { get; set; }

    /// <summary>The Priority field's value of each issue, by number; one not listed is unset.</summary>
    public ConcurrentDictionary<int, IssuePriority> IssuePriorities { get; } = [];

    /// <summary>Every write of the Priority field, as (number, level), in order.</summary>
    public ConcurrentQueue<(int Number, IssuePriority? Level)> PrioritySets { get; } = [];

    /// <summary>When set, writing the Priority field fails with it, as GitHub refusing it.</summary>
    public string? PrioritySetFails { get; set; }

    public Task<PriorityRead> IssuePriorityAsync(string repoPath, int number, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _priorityReads);
        OnPriorityRead?.Invoke(PriorityReads);
        return Task.FromResult(HasPriorityField ? new PriorityRead(true, IssuePriorities.TryGetValue(number, out var level) ? level : null) : PriorityRead.NoField);
    }

    public Task SetIssuePriorityAsync(string repoPath, int number, IssuePriority? level, CancellationToken cancellationToken)
    {
        if (PrioritySetFails is { } why)
        {
            return Task.FromException(new FlightException(why));
        }
        PrioritySets.Enqueue((number, level));
        if (level is { } set)
        {
            IssuePriorities[number] = set;
        }
        else
        {
            IssuePriorities.TryRemove(number, out _);
        }
        return Task.CompletedTask;
    }

    /// <summary>The body of each PR by number, as PullRequestBodyAsync reads it; EditPullRequestBodyAsync writes it.</summary>
    public ConcurrentDictionary<int, string> PrBodies { get; } = [];

    /// <summary>Every PR body saved, as (PR number, body), in order.</summary>
    public ConcurrentQueue<(int Number, string Body)> PrBodyEdits { get; } = [];

    /// <summary>Every issue reopened, as (issue number, comment), in order.</summary>
    public ConcurrentQueue<(int Number, string Comment)> Reopened { get; } = [];

    /// <summary>When set, PullRequestBodyAsync is refused with it, as gh refuses a PR it cannot read or edit.</summary>
    public string? PrBodyFails { get; set; }

    public Task<string?> PullRequestBodyAsync(string repoPath, int number, CancellationToken cancellationToken) =>
        PrBodyFails is { } why
            ? Task.FromException<string?>(new FlightException(why))
            : Task.FromResult<string?>(PrBodies.TryGetValue(number, out var body) ? body : "");

    public Task EditPullRequestBodyAsync(string repoPath, int number, string body, CancellationToken cancellationToken)
    {
        if (PrBodyEditFails is { } why)
        {
            return Task.FromException(new FlightException(why));
        }
        PrBodies[number] = body;
        PrBodyEdits.Enqueue((number, body));
        return Task.CompletedTask;
    }

    public Task ReopenIssueAsync(string repoPath, int number, string comment, CancellationToken cancellationToken)
    {
        if (MilestoneIssuesOf.TryGetValue(RepoKey(repoPath), out var list) && list.TryGetValue(number, out var issue))
        {
            list[number] = issue with { Open = true };
        }
        Reopened.Enqueue((number, comment));
        return Task.CompletedTask;
    }

    /// <summary>When set, CommentIssueAsync fails with it, as a GitHub that refused the comment.</summary>
    public string? CommentFails { get; set; }

    /// <summary>When set, CommentIssueAsync throws it (an exception the caller does not expect, as a GitHub client that broke).</summary>
    public Exception? CommentThrows { get; set; }

    public async Task CommentIssueAsync(string repoPath, int number, string body, CancellationToken cancellationToken)
    {
        await Called(nameof(CommentIssueAsync));
        if (CommentThrows is { } broke)
        {
            throw broke;
        }
        if (CommentFails is { } why)
        {
            throw new FlightException(why);
        }
        IssueComments.Enqueue((number, body));
        PrConversation.Enqueue((number, new PrComment(Login ?? "", body, DateTimeOffset.UtcNow, "MEMBER")));
    }

    /// <summary>The conversation comments of PRs, by number, as PrCommentsAsync lists them; a comment made through CommentIssueAsync lands here too.</summary>
    public ConcurrentQueue<(int Number, PrComment Comment)> PrConversation { get; } = [];

    /// <summary>Run as an issue's comments are read, before they are listed: what another command records while a gh call of the sweep is out.</summary>
    public Action? OnIssueComments { get; set; }

    public Task<IReadOnlyList<PrComment>> IssueCommentsAsync(string repoPath, int number, CancellationToken cancellationToken)
    {
        OnIssueComments?.Invoke();
        return PrCommentsAsync(repoPath, number, cancellationToken);
    }

    public Task<IReadOnlyList<PrComment>> PrCommentsAsync(string repoPath, int number, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<PrComment>>([.. PrConversation.Where(c => c.Number == number).Select(c => c.Comment)]);

    /// <summary>Each issue's sub-issues, by the parent's number: what GitHub says the sub_issues list holds.</summary>
    public ConcurrentDictionary<int, ConcurrentDictionary<string, SubTaskItem>> SubIssues { get; } = [];

    /// <summary>Seeds the sub-issues of a parent, each under its id, replacing any it had.</summary>
    public void SetSubIssues(int parent, params SubTaskItem[] items) => SubIssues[parent] = new(items.Select(i => KeyValuePair.Create(i.Id, i)));

    /// <summary>Every sub-issue made, as (parent, title, body), in order.</summary>
    public ConcurrentQueue<(int Parent, string Title, string? Body)> SubIssuesCreated { get; } = [];

    /// <summary>When set, the sub-issue calls fail with it, as a GitHub that refused them.</summary>
    public string? SubIssueFails { get; set; }

    public Task<SubTask> CreateSubIssueAsync(string repoPath, int parent, string title, string? body, CancellationToken cancellationToken)
    {
        if (SubIssueFails is { } why)
        {
            return Task.FromException<SubTask>(new FlightException(why));
        }
        SubIssuesCreated.Enqueue((parent, title, body));
        var number = NewIssue(title);
        var url = $"https://github.com/owner/repo/issues/{number}";
        SubIssues.GetOrAdd(parent, _ => [])[number.ToString()] = new SubTaskItem(number.ToString(), title, false, url);
        return Task.FromResult(new SubTask { Id = number.ToString(), Url = url });
    }

    private void Closed(int number)
    {
        foreach (var list in SubIssues.Values)
        {
            if (list.TryGetValue(number.ToString(), out var item))
            {
                list[item.Id] = item with { Done = true };
            }
        }
    }

    public Task CloseSubIssueAsync(string repoPath, int number, string comment, CancellationToken cancellationToken)
    {
        if (SubIssueFails is { } why)
        {
            return Task.FromException(new FlightException(why));
        }
        ClosedNotPlanned.Enqueue((number, comment));
        Closed(number);
        return Task.CompletedTask;
    }

    public Task<SubTaskItem[]> SubIssuesAsync(string repoPath, int parent, CancellationToken cancellationToken) =>
        Task.FromResult(SubIssues.TryGetValue(parent, out var list)
            ? list.Values.OrderBy(i => int.TryParse(i.Id, out var n) ? n : int.MaxValue).ThenBy(i => i.Id, StringComparer.Ordinal).ToArray()
            : Array.Empty<SubTaskItem>());

    /// <summary>The login gh says it is signed in as.</summary>
    public string? Login { get; set; } = "controller";

    public Task<string?> LoginAsync(CancellationToken cancellationToken) => Task.FromResult(Login);

    /// <summary>The number of that account, which it keeps when it is renamed.</summary>
    public string AccountNumber { get; set; } = "4711";

    public Task<GitHubAccount?> AccountAsync(CancellationToken cancellationToken) => Task.FromResult(Login is { } name ? new GitHubAccount(AccountNumber, name) : null);

    /// <summary>What the writer of an issue is to its repo, by its number; the owner for any other.</summary>
    public ConcurrentDictionary<int, string?> IssueWriters { get; } = [];

    /// <summary>How often an issue's writer was asked for.</summary>
    public int IssueWritersAsked;

    public Task<string?> IssueAssociationAsync(string repoPath, int number, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref IssueWritersAsked);
        return Task.FromResult(IssueWriters.TryGetValue(number, out var association) ? association : "OWNER");
    }

    /// <summary>The repos (<c>owner/name</c>) that the person may not push to; every other they may.</summary>
    public ConcurrentBag<string> OthersRepos { get; } = [];

    public Task<bool> MayPushAsync(string repo, CancellationToken cancellationToken) => Task.FromResult(!OthersRepos.Contains(repo, StringComparer.OrdinalIgnoreCase));

    /// <summary>Every review posted: the repo, the PR, the payload's path, and the payload as it was read when it went.</summary>
    public ConcurrentQueue<(string Repo, int Number, string Path, string Payload)> Posted { get; } = [];

    /// <summary>When set, a post fails with it: a FlightException as GitHub refusing it, anything else as a post that never said back.</summary>
    public Exception? PostFails { get; set; }

    private int _posted;

    public Task<PostedReview> PostReviewAsync(string repo, int number, string payload, CancellationToken cancellationToken)
    {
        if (PostFails is { } fails)
        {
            return Task.FromException<PostedReview>(fails);
        }
        var text = File.ReadAllText(payload);
        Posted.Enqueue((repo, number, payload, text));
        var id = 9000 + Interlocked.Increment(ref _posted);
        using var doc = System.Text.Json.JsonDocument.Parse(text);
        var state = doc.RootElement.GetProperty("event").GetString() switch { "APPROVE" => "APPROVED", "REQUEST_CHANGES" => "CHANGES_REQUESTED", _ => "COMMENTED" };
        var url = $"https://github.com/{repo}/pull/{number}#pullrequestreview-{id}";
        var commit = doc.RootElement.TryGetProperty("commit_id", out var head) ? head.GetString() ?? "" : "";
        ReviewsOnPrs.Enqueue((repo, number, new ReviewOnPr(id, state, commit, DateTimeOffset.UtcNow, Login ?? "", url)));
        AfterPost?.Invoke();
        if (PostThenFails is { } cut)
        {
            // GitHub has the review; what the node was waiting on is cut off (its stop, a dropped connection).
            return Task.FromException<PostedReview>(cut);
        }
        return Task.FromResult(new PostedReview(id, state, url));
    }

    /// <summary>Run once a post is recorded on the PR, before it answers: a node stopping while the call is out.</summary>
    public Action? AfterPost { get; set; }

    /// <summary>When set, a post is recorded on the PR and then fails with it: a review that reached GitHub and whose answer never came back.</summary>
    public Exception? PostThenFails { get; set; }

    /// <summary>Every review on a PR (repo, number, review): each post, and any a test adds for another author or head.</summary>
    public ConcurrentQueue<(string Repo, int Number, ReviewOnPr Review)> ReviewsOnPrs { get; } = [];

    /// <summary>When true, ReviewsOfAsync answers null: this GitHub cannot say what is on a PR.</summary>
    public bool ReviewsCannotSay { get; set; }

    /// <summary>When set, ReviewsOfAsync fails with it (a RateLimitedException, or a FlightException as gh failing).</summary>
    public FlightException? ReviewsFail { get; set; }

    /// <summary>How many times the reviews of a PR were listed.</summary>
    public int ReviewsListed => _reviewsListed;

    private int _reviewsListed;

    /// <summary>The custom properties a repo answers, by repo (owner/name); a repo with no entry answers null, as one GitHub cannot read.</summary>
    public ConcurrentDictionary<string, IReadOnlyDictionary<string, string>> RepoProperties { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>When set, RepoPropertiesAsync fails with it.</summary>
    public FlightException? RepoPropertiesFail { get; set; }

    /// <summary>How many times a repo's properties were read.</summary>
    public int RepoPropertiesRead => _repoPropertiesRead;

    private int _repoPropertiesRead;

    public Task<IReadOnlyDictionary<string, string>?> RepoPropertiesAsync(string repo, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _repoPropertiesRead);
        if (RepoPropertiesFail is { } fails)
        {
            return Task.FromException<IReadOnlyDictionary<string, string>?>(fails);
        }
        return Task.FromResult(RepoProperties.TryGetValue(repo, out var properties) ? properties : null);
    }

    public Task<IReadOnlyList<ReviewOnPr>?> ReviewsOfAsync(string repo, int number, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _reviewsListed);
        if (ReviewsFail is { } fails)
        {
            return Task.FromException<IReadOnlyList<ReviewOnPr>?>(fails);
        }
        return Task.FromResult<IReadOnlyList<ReviewOnPr>?>(ReviewsCannotSay ? null : [.. ReviewsOnPrs.Where(r => r.Repo == repo && r.Number == number).Select(r => r.Review)]);
    }
}

/// <summary>Legs: planned in order, flown one at a time by fresh workers, done only on a passing rerun, and a flight merged guarded on its head.</summary>
public abstract class LegCommanderTestsBase : IDisposable
{
    private protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    private protected readonly string _root = Path.Combine(Path.GetTempPath(), "p2l-" + Guid.NewGuid().ToString("N")[..8]);
    /// <summary>The state's journal, so a test can load what it holds into a fresh state as a restart does.</summary>
    private protected readonly InMemoryJournal _journal = new();
    private protected readonly NodeState _state;
    private protected readonly FakeWorkers _workers = new();
    private protected readonly FakeChecks _checks = new();
    private protected readonly FakeGitHub _github = new();
    /// <summary>The commander's clock: the system's, moved on by what a test advances it (#564's sweep guard outliving a long check).</summary>
    private protected readonly ShiftedClock _clock = new();
    private protected readonly FlightCommander _flights;
    private protected readonly LegCommander _legs;

    /// <summary>The git every commander of the test runs: <see cref="FakeRepoGit"/> (a repo with no origin), or real git for a class that is about git itself. See <see cref="TestGit"/>.</summary>
    private protected readonly IGit _git;

    private readonly TestGit _testGit;

    protected LegCommanderTestsBase(bool realGit = false)
    {
        _state = new NodeState(_journal, TimeProvider.System);
        _git = _testGit = new TestGit(_root, realGit, MakeRealRepo, withOrigin: false);
        _flights = new FlightCommander(_state, new Planes(_git), TimeProvider.System);
        var options = new NodeOptions(Path.Combine(_root, "node.sock"), Path.Combine(_root, "data"), MachinePrefix: "DU1");
        _legs = new LegCommander(_state, _workers, _checks, _github, _git, new Planes(_git), _flights, options, _clock);
    }

    private void MakeRealRepo()
    {
        Directory.CreateDirectory(Repo);
        Git(Repo, "init", "-q", "-b", "main");
        File.WriteAllText(Path.Combine(Repo, "README.md"), "hello\n");
        // A check that builds or tests needs a solution where it runs (leg plan refuses one that does not): a stub, in the plane's root.
        File.WriteAllText(Path.Combine(Repo, "Tianwen.slnx"), "<Solution />\n");
        File.WriteAllText(Path.Combine(Repo, "PILOT.md"), SeedRepo.PilotMdText);
        Git(Repo, "add", ".");
        Git(Repo, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "first");
    }

    private protected string Repo => Path.Combine(_root, "tianwen");

    /// <summary>Runs this test on git itself, before it has used the repo: for a test of a class that otherwise checks what the node decides.</summary>
    private protected void RealGit() => _testGit.UseReal();

    /// <summary>The model this test runs on; null when it runs on real git.</summary>
    private protected FakeRepoGit? RepoModel => _testGit.Fake;

    public void Dispose()
    {
        // A leg start that pulled a sibling has RepoWatch reading the repos in the background; let it finish before the folders go.
        _legs.SiblingSync?.WatchRefresh.Wait(TimeSpan.FromSeconds(30));
        if (_testGit.IsReal)
        {
            try
            {
                Git(Repo, "worktree", "prune");
            }
            catch (InvalidOperationException)
            {
            }
        }
        _testGit.Release();
        TestDirs.DeleteTree(_root);
        _testGit.Verify();
    }

    private protected static string Git(string cwd, params string[] args)
    {
        if (TestGit.Answer(cwd, args) is { } answered)
        {
            return answered;
        }
        var start = new ProcessStartInfo("git") { WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var arg in args)
        {
            start.ArgumentList.Add(arg);
        }
        using var process = TestEnvironment.Start(start).ShouldNotBeNull();
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        return process.ExitCode == 0 ? output.Trim() : throw new InvalidOperationException($"git {string.Join(' ', args)}: {error}");
    }

    private protected async Task<CommandResult> Leg(string verb, string target, params string[] args)
    {
        var result = await _legs.RunAsync(new CommandRequest { Verb = verb, Target = target, Args = args, Who = "tests" }, Ct);
        // A started leg's worker is launched after the command answers, and a loaded machine does not do that within it: every test
        // that reads what was started after a start waits here for the launch, not each one on its own. A start the test holds in
        // the launcher (LockFreeStartTests) is not waited for: it ends only when the test lets it go.
        if (verb == Verbs.StartLeg && result.Ok && target.Split('/') is [_, var code, ..])
        {
            var clock = Stopwatch.StartNew();
            while (_legs.Starting(code) && !_workers.Holding && clock.Elapsed < TimeSpan.FromSeconds(120)) // budget: a saturated machine starts git, pwsh and the launch late; only a failing test waits it out (#743)
            {
                await Task.Delay(10, Ct);
            }
        }
        return result;
    }

    private protected LegRow L(string name) => _state.Legs("TIA1").Single(l => l.Name == name);

    /// <summary>The parser leg's check as <see cref="FlightWithTwoLegs"/> plans it: its filter widened to the invariant guards.</summary>
    private protected const string PlannedCheck = "dotnet test --filter '(A)|Category=Invariant'";

    private protected async Task<FlightRow> FlightWithTwoLegs()
    {
        (await _flights.RunAsync(new CommandRequest { Verb = Verbs.CreateFlight, Target = Verbs.RepoTarget(Repo), Args = ["1", "Planets"], Who = "tests" }, Ct)).Ok.ShouldBeTrue();
        (await Leg(Verbs.PlanLeg, "flight/TIA1", "name=parser", "goal=Parse the ephemeris", "done-when=The parser tests pass",
            "check=dotnet test --filter A", "budget=4_000_000", "model=sonnet", "item=Write the parser", "item=Test it")).Ok.ShouldBeTrue();
        (await Leg(Verbs.PlanLeg, "flight/TIA1", "name=render", "goal=Draw the planets", "done-when=The capture shows them")).Ok.ShouldBeTrue();
        return _state.Flights().Single();
    }

    private protected const string UsesDirLib = """
        <Project>
          <PropertyGroup>
            <UseLocalDirLib Condition="'$(UseLocalDirLib)' == '' AND Exists('$(MSBuildThisFileDirectory)..\DIR.Lib\src\DIR.Lib\DIR.Lib.csproj')">true</UseLocalDirLib>
          </PropertyGroup>
        </Project>
        """;

    private protected void Commit(string cwd, string message) =>
        Git(cwd, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "--allow-empty", "-m", message);

    /// <summary>The repo declares DIR.Lib as a UseLocal sibling, and the clone beside it is <paramref name="behind"/> commits behind its origin.</summary>
    private protected void SiblingDirLib(int behind)
    {
        File.WriteAllText(Path.Combine(Repo, "Directory.Build.props"), UsesDirLib);
        Git(Repo, "add", ".");
        Commit(Repo, "uses DIR.Lib");
        var origin = Path.Combine(_root, "dir-lib-origin");
        Directory.CreateDirectory(origin);
        Git(origin, "init", "-q", "-b", "main");
        Commit(origin, "first");
        Git(_root, "clone", "-q", origin, "DIR.Lib");
        for (var i = 0; i < behind; i++)
        {
            Commit(origin, $"newer {i}");
        }
    }

    /// <summary>The leg commander with the node's sibling sync, as NodeApp wires it.</summary>
    private protected RepoWatch WithSiblingSync()
    {
        var git = new GitCli();
        var options = new NodeOptions(Path.Combine(_root, "node.sock"), Path.Combine(_root, "data"), MachinePrefix: "DU1", RepoRootsGiven: [_root]);
        var watch = new RepoWatch(_state, new RepoCatalog(_state, options), new Planes(git), _github, TimeProvider.System) { IssuesOff = new(TimeProvider.System), Parallelism = 1 };
        // The pull's reads share one budget (two minutes by default). Beside a saturated machine and the other classes' git starts this
        // test took 2 m 40 s and once lost its pull to that budget, so the budget is loosened: what is under test is the outcome, not the clock.
        _legs.SiblingSync = new RepoSync(git, new Planes(git), watch) { Timeout = TimeSpan.FromMinutes(10) };
        return watch;
    }

    private protected sealed class ThrowingGit : IGit
    {
        public Task<GitRun> RunAsync(IReadOnlyList<string> args, string cwd, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("git did not start");
    }

    // A flight with both legs done, reviewed and passed, and its PR open at the plane's head: the tip.
    private protected async Task<string> ReadyToMerge()
    {
        var flight = await FlightWithTwoLegs();
        _legs.Models = new RoleModels(null);
        foreach (var name in new[] { "parser", "render" })
        {
            if (L(name).State == LegState.Planned)
            {
                await Leg(Verbs.StartLeg, $"flight/TIA1/{name}");
            }
            if (L(name).State == LegState.Planned)
            {
                await Leg(Verbs.ValidateLeg, $"flight/TIA1/{name}", "go");
            }
            foreach (var i in Enumerable.Range(1, L(name).Checklist.Length))
            {
                await Leg(Verbs.Check, $"flight/TIA1/{name}", i.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            (await Leg(Verbs.FinishLeg, $"flight/TIA1/{name}", "done")).Ok.ShouldBeTrue();
        }
        var tip = Git(flight.Worktree, "rev-parse", "HEAD").Trim();
        _github.Pr = GhAnswers.PullRequestByBranch(number: 63, head: tip, url: "https://github.com/x/tianwen/pull/63");
        _state.PutFlight(_state.Flights().Single() with
        {
            PullRequest = 63,
            Review = new ReviewRow { State = ReviewState.Passed, Reviewer = "du1-tia1-review", StartedAt = DateTimeOffset.UtcNow },
        });
        return tip;
    }

    /// <summary>git as on Windows with a process sitting in the worktree: the remove succeeds and the empty folder stays.</summary>
    private protected sealed class FolderKeepingGit(IGit inner) : IGit
    {
        public async Task<GitRun> RunAsync(IReadOnlyList<string> args, string cwd, CancellationToken cancellationToken)
        {
            var run = await inner.RunAsync(args, cwd, cancellationToken);
            if (run.Ok && args is ["worktree", "remove", .., var worktree])
            {
                Directory.CreateDirectory(worktree);
            }
            return run;
        }
    }
}

/// <summary>Part 1 of LegCommanderTests: the class is split so its tests run side by side, not one after another.</summary>
[Trait("Category", "Slow")]
public sealed class LegCommanderTests1 : LegCommanderTestsBase
{
    [Fact]
    [Trait("Category", "Slow")]
    public async Task AFlightMadeWithoutATitleTakesItsIssuesAndItsResultNamesTheCode()
    {
        _github.Issues[7] = "Moons of Jupiter";
        var flights = new FlightCommander(_state, new Planes(_git), TimeProvider.System, github: _github);

        var made = await flights.RunAsync(new CommandRequest { Verb = Verbs.CreateFlight, Target = Verbs.RepoTarget(Repo), Args = ["7"], Who = "tests" }, Ct);

        made.Made.ShouldBe("TIA7");
        _state.Flights().Single().Title.ShouldBe("Moons of Jupiter");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task APlannerIsStartedInThePlaneAndItsPlannedOffersTheFirstLeg()
    {
        var flight = await FlightWithTwoLegs();

        (await Leg(Verbs.PlanFlight, "flight/TIA1")).Ok.ShouldBeTrue();
        // A second, before the tracker has listed the first, starts no second planner over the same legs.
        (await Leg(Verbs.PlanFlight, "flight/TIA1")).Error.ShouldBe("du1-tia1-plan is planning TIA1 already; wait for its planned card, or stop it first");

        var planner = _workers.Started.ShouldHaveSingleItem();
        (planner.Name, planner.Plane).ShouldBe(("du1-tia1-plan", Path.GetFileName(flight.Worktree)));
        planner.Brief.ShouldContain(RepoVoices.ReadIssue(1));
        planner.Brief.ShouldContain("leg plan TIA1 <name>");
        planner.Brief.ShouldContain("flight planned TIA1");
        planner.Brief.ShouldContain("- parser (planned): Parse the ephemeris");

        (await Leg(Verbs.Planned, "flight/TIA1", "parser first, then render")).Ok.ShouldBeTrue();

        var card = _state.Cards(openOnly: true).Single(c => c.Kind == LegCommander.PlannedKind);
        card.Title.ShouldBe("TIA1: 2 legs planned");
        card.Detail.ShouldBe("parser first, then render\n1. parser: Parse the ephemeris\n2. render: Draw the planets");
        var start = card.Choices.ShouldHaveSingleItem();
        (start.Label, start.Verb, start.Target).ShouldBe(("Start parser", Verbs.StartLeg, Verbs.LegTarget("TIA1", "parser")));
        // c3637 of the cards-panel capture is this card, as SE1 raised it for PIL795 with five legs, cards-legs first.
        CardsPanelFixture.ShouldMatch("c3637", card, names: [("TIA1: 2 legs", "PIL795: 5 legs"), ("parser", "cards-legs"), ("TIA1", "PIL795")]);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task APlannerAskedForOverASpentWindowWaitsSaysUntilWhenAndStartsByItselfOnceItHasReset()
    {
        await FlightWithTwoLegs();
        _legs.Models = new RoleModels(null);
        _state.PutUsage(new UsageRow { ReadAt = DateTimeOffset.UtcNow, FiveHour = new UsageWindow { UsedPercent = 95, ResetsAt = DateTimeOffset.UtcNow.AddHours(1) } });

        (await Leg(Verbs.PlanFlight, "flight/TIA1")).Ok.ShouldBeTrue();
        await _legs.AdvanceAllAsync(Ct);

        _workers.Started.ShouldBeEmpty();
        // The sweep holds the flight's own first leg too, which has its card; the planner's is one, said once.
        var waits = _state.Cards().Where(c => c.Kind == LegCommander.NextStepKind && c.Title.Contains("planner", StringComparison.Ordinal)).ShouldHaveSingleItem();
        (waits.Bin, waits.Subject).ShouldBe((CardBin.Handled, "flight/TIA1"));
        waits.Title.ShouldStartWith("TIA1 waits to start its planner: the 5-hour window is 95 % spent");

        // The window resets (a later reset is a new window): the sweep starts it, with no one asking again.
        _state.PutUsage(new UsageRow { ReadAt = DateTimeOffset.UtcNow, FiveHour = new UsageWindow { UsedPercent = 4, ResetsAt = DateTimeOffset.UtcNow.AddHours(6) } });
        await _legs.AdvanceAllAsync(Ct);

        // The sweep starts the flight's first leg as well, once the window allows it.
        _workers.Started.Count(w => w.Name == "du1-tia1-plan").ShouldBe(1);
        _state.Cards().Count(c => c.Kind == "planner-started").ShouldBe(1);
        await _legs.AdvanceAllAsync(Ct);
        _workers.Started.Count(w => w.Name == "du1-tia1-plan").ShouldBe(1);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task APriorityReposPlannerUsesItsOwnLimitAndOneWithNoFiguresIsStartedAtOnce()
    {
        await FlightWithTwoLegs();
        var repo = _state.Flights().Single().Repo;
        _legs.Models = new RoleModels(NodeSettings.With(new NodeSettings(), "priority-repos", [repo]).Settings);

        // 95 % is past the start limit (90) and under the priority limit (98): this repo's planner is not held by it.
        _state.PutUsage(new UsageRow { ReadAt = DateTimeOffset.UtcNow, FiveHour = new UsageWindow { UsedPercent = 95, ResetsAt = DateTimeOffset.UtcNow.AddHours(1) } });
        (await Leg(Verbs.PlanFlight, "flight/TIA1")).Ok.ShouldBeTrue();

        _workers.Started.ShouldHaveSingleItem();
        _state.Cards().Where(c => c.Kind == LegCommander.NextStepKind).ShouldBeEmpty();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task APlannerWithNoFiguresForTheWindowIsStartedAtOnce()
    {
        await FlightWithTwoLegs();
        _legs.Models = new RoleModels(null);

        (await Leg(Verbs.PlanFlight, "flight/TIA1")).Ok.ShouldBeTrue();

        _workers.Started.ShouldHaveSingleItem();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task PlannedWithNoLegToStartIsRefusedAndNoLegIsNamedPlan()
    {
        (await _flights.RunAsync(new CommandRequest { Verb = Verbs.CreateFlight, Target = Verbs.RepoTarget(Repo), Args = ["1"], Who = "tests" }, Ct)).Ok.ShouldBeTrue();

        (await Leg(Verbs.Planned, "flight/TIA1")).Error.ShouldBe("TIA1 has no leg waiting to start: plan them with plan-leg first");
        (await Leg(Verbs.PlanLeg, "flight/TIA1", "name=plan", "goal=Do the work", "done-when=Its check passes")).Error
            .ShouldBe("plan names the flight's planner, not a leg; call the leg something else");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task LegsArePlannedInOrderWithTheirChecklistAndBudget()
    {
        await FlightWithTwoLegs();

        _state.Legs("TIA1").Select(l => (l.Name, l.Order)).ShouldBe([("parser", 1), ("render", 2)]);
        var parser = L("parser");
        parser.Checklist.Select(i => i.Text).ShouldBe(["Write the parser", "Test it"]);
        (parser.Budget, parser.Model, parser.Check, parser.State).ShouldBe((4_000_000L, "sonnet", PlannedCheck, LegState.Planned));

        // Planned again: replaced in its place.
        (await Leg(Verbs.PlanLeg, "flight/TIA1", "name=parser", "goal=Parse it better", "done-when=The parser tests pass")).Ok.ShouldBeTrue();
        (L("parser").Order, L("parser").Goal).ShouldBe((1, "Parse it better"));
        (await Leg(Verbs.PlanLeg, "flight/TIA1", "name=Bad Name", "goal=Do the work", "done-when=Its check passes")).Error.ShouldNotBeNull().ShouldContain("lower-case");
        (await Leg(Verbs.PlanLeg, "flight/TIA1", "name=x")).Error.ShouldNotBeNull().ShouldContain("goal and a done-when");
        // A placeholder is no brief (PIL337 went out with goal 'x' and done-when 'y').
        (await Leg(Verbs.PlanLeg, "flight/TIA1", "name=menu", "goal=x", "done-when=y")).Error.ShouldNotBeNull().ShouldContain("not 'x' and 'y'");
        (await Leg(Verbs.PlanLeg, "flight/TIA1", "oops")).Error.ShouldNotBeNull().ShouldContain("key=value");
        // TIA1818's check, 2026-10-25: a bare | in a test filter pipes in every shell, so it is refused when planned.
        (await Leg(Verbs.PlanLeg, "flight/TIA1", "name=filter", "goal=Do the work", "done-when=Its check passes", "check=dotnet test --filter A|B"))
            .Error.ShouldNotBeNull().ShouldContain("--filter 'A|B'");
        (await Leg(Verbs.PlanLeg, "flight/TIA1", "name=filter", "goal=Do the work", "done-when=Its check passes", "check=dotnet test --filter 'A|B'")).Ok.ShouldBeTrue();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task APlannedLegIsRemovedTheLegsAfterItKeepTheirOrderAndAHandledCardSaysWhy()
    {
        await FlightWithTwoLegs();
        (await Leg(Verbs.PlanLeg, "flight/TIA1", "name=docs", "goal=Write it up", "done-when=It reads")).Ok.ShouldBeTrue();
        await Leg(Verbs.Planned, "flight/TIA1", "three legs");
        _state.Cards(openOnly: true).ShouldContain(c => c.Kind == LegCommander.PlannedKind);

        (await Leg(Verbs.RemoveLeg, "flight/TIA1/parser", "the", "render", "covers", "it")).Ok.ShouldBeTrue();

        _state.Legs("TIA1").Select(l => (l.Name, l.Order)).ShouldBe([("render", 1), ("docs", 2)]);
        var card = _state.Cards().Single(c => c.Kind == LegCommander.LegRemovedKind);
        (card.Bin, card.Title, card.Detail).ShouldBe((CardBin.Handled, "TIA1/parser removed by tests", "the render covers it"));
        // The plan's card offered to start the leg that went.
        _state.Cards(openOnly: true).ShouldNotContain(c => c.Kind == LegCommander.PlannedKind);

        // A leg planned afterwards goes at the end of what is left.
        (await Leg(Verbs.PlanLeg, "flight/TIA1", "name=polish", "goal=Do the work", "done-when=Its check passes")).Ok.ShouldBeTrue();
        L("polish").Order.ShouldBe(3);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task OnlyAPlannedLegIsRemovedAFlyingDoneOrFailedOneIsRefusedWithWhy()
    {
        await FlightWithTwoLegs();
        await Leg(Verbs.StartLeg, "flight/TIA1/parser");

        (await Leg(Verbs.RemoveLeg, "flight/TIA1/parser")).Error.ShouldBe("TIA1/parser is flying; only a planned leg is taken out");
        _state.PutLeg(L("parser") with { State = LegState.Done });
        (await Leg(Verbs.RemoveLeg, "flight/TIA1/parser")).Error.ShouldBe("TIA1/parser is done; only a planned leg is taken out");
        _state.PutLeg(L("render") with { State = LegState.Failed });
        (await Leg(Verbs.RemoveLeg, "flight/TIA1/render")).Error.ShouldBe("TIA1/render is failed; only a planned leg is taken out");
        (await Leg(Verbs.RemoveLeg, "flight/TIA1/nothing")).Error.ShouldBe("TIA1 has no leg nothing");
        (await Leg(Verbs.RemoveLeg, "flight/TIA1")).Error.ShouldNotBeNull().ShouldContain("takes a leg target");

        _state.Legs("TIA1").Select(l => (l.Name, l.State)).ShouldBe([("parser", LegState.Done), ("render", LegState.Failed)]);
        _state.Cards().ShouldNotContain(c => c.Kind == LegCommander.LegRemovedKind);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task TheFlightGoesOnPastARemovedLegToTheOneAfterIt()
    {
        await FlightWithTwoLegs();
        (await Leg(Verbs.PlanLeg, "flight/TIA1", "name=docs", "goal=Write it up", "done-when=It reads")).Ok.ShouldBeTrue();
        _state.PutLeg(L("parser") with { State = LegState.Done });

        // Not advancing (the default): the removal alone starts nothing.
        (await Leg(Verbs.RemoveLeg, "flight/TIA1/render")).Ok.ShouldBeTrue();
        _workers.Started.ShouldBeEmpty();

        _legs.Models = new RoleModels(null);
        (await Leg(Verbs.PlanLeg, "flight/TIA1", "name=render", "goal=Draw the planets", "done-when=The capture shows them")).Ok.ShouldBeTrue();
        (await Leg(Verbs.RemoveLeg, "flight/TIA1/docs")).Ok.ShouldBeTrue();

        // docs was in front of render and gone, so render, the next planned leg, is the one that starts: its validator first.
        _workers.Started.ShouldHaveSingleItem().Name.ShouldBe("du1-tia1-render-validator");
        (await Leg(Verbs.ValidateLeg, "flight/TIA1/render", "go")).Ok.ShouldBeTrue();
        L("render").State.ShouldBe(LegState.Flying);
        _workers.Started.Select(w => w.Name).ShouldBe(["du1-tia1-render-validator", "du1-tia1-render"]);
        L("render").Order.ShouldBe(2);
    }

    [Fact]
    public async Task ARemovedLegStaysRemovedWhenTheJournalIsReplayed()
    {
        var folder = Path.Combine(_root, "journal");
        using (var journal = new FileJournal(folder))
        {
            var state = new NodeState(journal, TimeProvider.System);
            var git = _git;
            var flights = new FlightCommander(state, new Planes(git), TimeProvider.System);
            var legs = new LegCommander(state, _workers, _checks, _github, git, new Planes(git), flights, new NodeOptions(Path.Combine(_root, "node.sock"), Path.Combine(_root, "data"), MachinePrefix: "DU1"), TimeProvider.System);
            (await flights.RunAsync(new CommandRequest { Verb = Verbs.CreateFlight, Target = Verbs.RepoTarget(Repo), Args = ["1", "Planets"], Who = "tests" }, Ct)).Ok.ShouldBeTrue();
            foreach (var name in new[] { "parser", "render", "docs" })
            {
                (await legs.RunAsync(new CommandRequest { Verb = Verbs.PlanLeg, Target = "flight/TIA1", Args = [$"name={name}", "goal=Do the work", "done-when=Its check passes"], Who = "tests" }, Ct)).Ok.ShouldBeTrue();
            }

            (await legs.RunAsync(new CommandRequest { Verb = Verbs.RemoveLeg, Target = "flight/TIA1/render", Args = ["not needed"], Who = "tests" }, Ct)).Ok.ShouldBeTrue();
        }

        using var again = new FileJournal(folder);
        var restored = new NodeState(again, TimeProvider.System);
        restored.Legs("TIA1").Select(l => (l.Name, l.Order)).ShouldBe([("parser", 1), ("docs", 2)]);
        restored.Cards().Single(c => c.Kind == LegCommander.LegRemovedKind).Detail.ShouldBe("not needed");
    }

    [Fact]
    public async Task AStrayCardRaisedAboutAStartedLegsNewWorkerBeforeItsRecordIsClosedByTheRecord()
    {
        await FlightWithTwoLegs();
        // The sweep rang Stop for the new session as it showed in the listing, before the start was recorded (#1724).
        _workers.OnStart = job => _state.RaiseCard(CardBin.Ring, LegWatch.StraySession, Verbs.SessionTarget(job), "a stray session", "it should not run", []);

        (await Leg(Verbs.StartLeg, "flight/TIA1/parser")).Ok.ShouldBeTrue();

        _state.Cards(openOnly: true).Count(c => c.Kind == LegWatch.StraySession).ShouldBe(0);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ALegStartedWithASiblingBehindItsOriginRaisesOneCardNamingItAndThePullAndStillStarts()
    {
        // A sibling clone beside the repo, read by the node's own repo watch: git's own.
        RealGit();
        SiblingDirLib(behind: 3);
        await FlightWithTwoLegs();

        (await Leg(Verbs.StartLeg, "flight/TIA1/parser")).Ok.ShouldBeTrue();

        _workers.Started.ShouldHaveSingleItem();
        var card = _state.Cards(openOnly: true).Single(c => c.Kind == LegCommander.SiblingBehindKind);
        (card.Bin, card.Subject).ShouldBe((CardBin.ForYou, "flight/TIA1/parser"));
        card.Title.ShouldBe("TIA1/parser builds on a sibling clone that is behind");
        card.Summary.ShouldBe("TIA1/parser started on a sibling clone older than origin, which the node could not pull. Pull it by hand and try again, or let the leg run on what it has.");
        card.Choices.Select(c => (c.Label, c.Verb)).ShouldBe([("Pull the clones again", Verbs.SyncRepos)]);
        card.Detail.ShouldBe($"DIR.Lib is 3 commits behind its origin: git -C {Path.Combine(_root, "DIR.Lib")} pull --ff-only");

        _state.Cards().Count(c => c.Kind == LegCommander.SiblingBehindKind).ShouldBe(1);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ASiblingPulledByHandSinceItWasCountedBehindGivesNeitherAHandledLineNorACard()
    {
        // A sibling clone beside the repo, read by the node's own repo watch: git's own.
        RealGit();
        SiblingDirLib(behind: 3);
        WithSiblingSync();
        var flight = await FlightWithTwoLegs();
        // SiblingWatch counts it behind and caches that; then the person pulls it before the leg starts.
        (await _legs.Siblings.BehindAsync(flight.Worktree, flight.RepoPath, Ct)).ShouldHaveSingleItem().Behind.ShouldBe(3);
        Git(Path.Combine(_root, "DIR.Lib"), "pull", "-q", "--ff-only");

        (await Leg(Verbs.StartLeg, "flight/TIA1/parser")).Ok.ShouldBeTrue();

        _workers.Started.ShouldHaveSingleItem();
        _state.Cards().Where(c => c.Kind is LegCommander.SiblingPulledKind or LegCommander.SiblingBehindKind).ShouldBeEmpty();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AfterALegStartPulledASiblingRepoWatchShowsItZeroBehind()
    {
        // A sibling clone beside the repo, read by the node's own repo watch: git's own.
        RealGit();
        SiblingDirLib(behind: 3);
        var watch = WithSiblingSync();
        var flight = await FlightWithTwoLegs();
        // The fetch inside the count brings origin/main forward, so the watch's first read has the clone 3 behind.
        await _legs.Siblings.BehindAsync(flight.Worktree, flight.RepoPath, Ct);
        (await watch.StatusAsync(refresh: true, Ct)).Single(r => r.Name == "DIR.Lib").Behind.ShouldBe(3);

        (await Leg(Verbs.StartLeg, "flight/TIA1/parser")).Ok.ShouldBeTrue();
        await _legs.SiblingSync.ShouldNotBeNull().WatchRefresh;

        (await watch.StatusAsync(refresh: false, Ct)).Single(r => r.Name == "DIR.Lib").Behind.ShouldBe(0);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AStaleSiblingWhoseOriginWentUnreachableAfterTheCountIsStillPulled()
    {
        // A sibling clone beside the repo, read by the node's own repo watch: git's own.
        RealGit();
        SiblingDirLib(behind: 3);
        WithSiblingSync();
        var flight = await FlightWithTwoLegs();
        await _legs.Siblings.BehindAsync(flight.Worktree, flight.RepoPath, Ct);
        var origin = Path.Combine(_root, "dir-lib-origin");
        Directory.Move(origin, origin + "-gone");

        (await Leg(Verbs.StartLeg, "flight/TIA1/parser")).Ok.ShouldBeTrue();

        _state.Cards().Where(c => c.Kind == LegCommander.SiblingBehindKind).ShouldBeEmpty();
        _state.Cards().Single(c => c.Kind == LegCommander.SiblingPulledKind).Detail.ShouldBe("main took 3 commits from origin/main");
        Git(Path.Combine(_root, "DIR.Lib"), "rev-list", "--count", "HEAD..origin/main").Trim().ShouldBe("0");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ALegStartPullsAStaleCleanSiblingItselfAndRingsNobody()
    {
        // A sibling clone beside the repo, read by the node's own repo watch: git's own.
        RealGit();
        SiblingDirLib(behind: 3);
        WithSiblingSync();
        await FlightWithTwoLegs();

        (await Leg(Verbs.StartLeg, "flight/TIA1/parser")).Ok.ShouldBeTrue();

        _workers.Started.ShouldHaveSingleItem();
        _state.Cards().Where(c => c.Kind == LegCommander.SiblingBehindKind).ShouldBeEmpty();
        var pulled = _state.Cards().Single(c => c.Kind == LegCommander.SiblingPulledKind);
        (pulled.Bin, pulled.Title, pulled.Detail).ShouldBe((CardBin.Handled, "Pulled DIR.Lib for TIA1/parser", "main took 3 commits from origin/main"));
        Git(Path.Combine(_root, "DIR.Lib"), "rev-list", "--count", "HEAD..@{upstream}").Trim().ShouldBe("0");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ALegStartLeavesADirtySiblingAloneAndItsCardSaysWhy()
    {
        // A sibling clone beside the repo, read by the node's own repo watch: git's own.
        RealGit();
        SiblingDirLib(behind: 2);
        File.WriteAllText(Path.Combine(_root, "DIR.Lib", "wip.txt"), "mine");
        Git(Path.Combine(_root, "DIR.Lib"), "add", "wip.txt");
        WithSiblingSync();
        await FlightWithTwoLegs();

        (await Leg(Verbs.StartLeg, "flight/TIA1/parser")).Ok.ShouldBeTrue();

        var card = _state.Cards(openOnly: true).Single(c => c.Kind == LegCommander.SiblingBehindKind);
        card.Detail.ShouldBe($"DIR.Lib is 2 commits behind its origin and was not pulled (the main checkout has uncommitted changes to tracked files): git -C {Path.Combine(_root, "DIR.Lib")} pull --ff-only");
        File.Exists(Path.Combine(_root, "DIR.Lib", "wip.txt")).ShouldBeTrue();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ALegStartedWithItsSiblingsUpToDateRaisesNoCard()
    {
        // A sibling clone beside the repo, read by the node's own repo watch: git's own.
        RealGit();
        SiblingDirLib(behind: 0);
        await FlightWithTwoLegs();

        (await Leg(Verbs.StartLeg, "flight/TIA1/parser")).Ok.ShouldBeTrue();

        _state.Cards().Where(c => c.Kind == LegCommander.SiblingBehindKind).ShouldBeEmpty();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ALegStartedInARepoWithoutUseLocalSiblingsRaisesNoCard()
    {
        await FlightWithTwoLegs();

        (await Leg(Verbs.StartLeg, "flight/TIA1/parser")).Ok.ShouldBeTrue();

        _state.Cards().Where(c => c.Kind == LegCommander.SiblingBehindKind).ShouldBeEmpty();
    }

    [Fact]
    public async Task ALegStartsWhenTheSiblingWatchCannotAsk()
    {
        await FlightWithTwoLegs();
        var legs = new LegCommander(_state, _workers, _checks, _github, _git, new Planes(_git), _flights,
            new NodeOptions(Path.Combine(_root, "node.sock"), Path.Combine(_root, "data"), MachinePrefix: "DU1"), TimeProvider.System)
        {
            Siblings = new SiblingWatch(new ThrowingGit(), TimeProvider.System),
        };
        File.WriteAllText(Path.Combine(_state.Flights().Single().Worktree, "Directory.Build.props"), UsesDirLib);
        Directory.CreateDirectory(Path.Combine(_root, "DIR.Lib", ".git"));

        (await legs.RunAsync(new CommandRequest { Verb = Verbs.StartLeg, Target = "flight/TIA1/parser", Who = "tests" }, Ct)).Ok.ShouldBeTrue();

        _state.Cards().Where(c => c.Kind == LegCommander.SiblingBehindKind).ShouldBeEmpty();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ALegStartsAFreshWorkerInThePlaneBriefedFromItAndOnlyInOrder()
    {
        var flight = await FlightWithTwoLegs();

        (await Leg(Verbs.StartLeg, "flight/TIA1/render")).Error.ShouldNotBeNull().ShouldContain("parser comes first");
        (await Leg(Verbs.StartLeg, "flight/TIA1/parser")).Ok.ShouldBeTrue();

        // The worker is launched after the command answers; a loaded machine does not do that within it.
        var clock = Stopwatch.StartNew();
        while (_legs.Starting("TIA1") && clock.Elapsed < TimeSpan.FromSeconds(120)) // budget: a saturated machine starts git, pwsh and the launch late; only a failing test waits it out (#743)
        {
            await Task.Delay(10, Ct);
        }

        var start = _workers.Started.ShouldHaveSingleItem();
        start.Name.ShouldBe("du1-tia1-parser");
        Path.GetFullPath(start.RepoPath).ShouldBe(Path.GetFullPath(Repo));
        start.Plane.ShouldBe("tia1");
        start.Model.ShouldBe("sonnet");
        start.Brief.ShouldContain("Parse the ephemeris");
        start.Brief.ShouldContain("Leave nothing behind in the plane: every change is committed before you finish");
        start.Brief.ShouldContain("1. [ ] Write the parser");
        start.Brief.ShouldContain("The parser tests pass");
        start.Brief.ShouldContain($"reruns `{PlannedCheck}`");
        start.Brief.ShouldContain(flight.Branch);
        // A leg fails only for what stops its Done-when (PIL277 failed a finished leg over a capture it could not attach).
        start.Brief.ShouldContain("Fail only for what stops the Done-when");
        (L("parser").State, L("parser").Worker, L("parser").WorkerJob).ShouldBe((LegState.Flying, "du1-tia1-parser", "job00001"));
        (await Leg(Verbs.StartLeg, "flight/TIA1/parser")).Error.ShouldNotBeNull().ShouldContain("a go-around starts it again");
    }

    [Fact]
    public async Task StepsAreTickedByNumberOrTextAndUndone()
    {
        await FlightWithTwoLegs();

        (await Leg(Verbs.Check, "flight/TIA1/parser", "2")).Ok.ShouldBeTrue();
        (await Leg(Verbs.Check, "flight/TIA1/parser", "write")).Ok.ShouldBeTrue();
        L("parser").Checklist.Select(i => i.Done).ShouldBe([true, true]);
        (await Leg(Verbs.Check, "flight/TIA1/parser", "1", "undo")).Ok.ShouldBeTrue();
        L("parser").Checklist.Select(i => i.Done).ShouldBe([false, true]);
        (await Leg(Verbs.Check, "flight/TIA1/parser", "9")).Error.ShouldNotBeNull().ShouldContain("steps 1 to 2");
        (await Leg(Verbs.Check, "flight/TIA1/render", "1")).Error.ShouldNotBeNull().ShouldContain("no checklist");
    }

    /// <summary>
    /// Several step numbers tick each in one call, as the CLI joins them ("1 2") or as separate words, and undo the same way;
    /// one number past the checklist refuses the whole call and ticks none (PIL1486's worker, 2026-11-30, was refused 2 to 11
    /// as one text and ticked them one call at a time).
    /// </summary>
    [Fact]
    public async Task SeveralStepNumbersTickEachOrNoneAtAll()
    {
        await FlightWithTwoLegs();

        (await Leg(Verbs.Check, "flight/TIA1/parser", "1 9")).Error.ShouldNotBeNull().ShouldContain("steps 1 to 2, not 9");
        L("parser").Checklist.Select(i => i.Done).ShouldBe([false, false]);
        (await Leg(Verbs.Check, "flight/TIA1/parser", "1 2")).Ok.ShouldBeTrue();
        L("parser").Checklist.Select(i => i.Done).ShouldBe([true, true]);
        (await Leg(Verbs.Check, "flight/TIA1/parser", "2,1", "undo")).Ok.ShouldBeTrue();
        L("parser").Checklist.Select(i => i.Done).ShouldBe([false, false]);
        (await Leg(Verbs.Check, "flight/TIA1/parser", "1", "2")).Ok.ShouldBeTrue();
        L("parser").Checklist.Select(i => i.Done).ShouldBe([true, true]);
        // Only separators name no number: refused as the text it is, as before (the review of #1522), never an ok that ticks nothing.
        (await Leg(Verbs.Check, "flight/TIA1/parser", ",")).Error.ShouldNotBeNull().ShouldContain("no step of TIA1/parser starts with ','");
        (await Leg(Verbs.Check, "flight/TIA1/parser", ", ,")).Error.ShouldNotBeNull().ShouldContain("starts with ', ,'");
    }
}

/// <summary>Part 2 of LegCommanderTests: the class is split so its tests run side by side, not one after another.</summary>
public sealed class LegCommanderTests2 : LegCommanderTestsBase
{
    [Fact]
    [Trait("Category", "Slow")]
    public async Task ALegIsDoneOnlyWithEveryStepTickedAndItsCheckPassingOnARerun()
    {
        var flight = await FlightWithTwoLegs();
        await Leg(Verbs.StartLeg, "flight/TIA1/parser");

        (await Leg(Verbs.FinishLeg, "flight/TIA1/parser", "done")).Error.ShouldNotBeNull().ShouldContain("steps not ticked: Write the parser; Test it");

        await Leg(Verbs.Check, "flight/TIA1/parser", "1");
        await Leg(Verbs.Check, "flight/TIA1/parser", "2");
        _checks.Next = new CheckRun(1, "Failed: 2, Passed: 40");
        var failed = await Leg(Verbs.FinishLeg, "flight/TIA1/parser", "done", "all good");
        failed.Error.ShouldNotBeNull().ShouldContain($"check `{PlannedCheck}` failed (1)");
        L("parser").State.ShouldBe(LegState.Flying);
        L("parser").Report.ShouldNotBeNull().ShouldContain("Failed: 2");
        Path.GetFullPath(_checks.Runs.Single().Cwd).ShouldBe(Path.GetFullPath(flight.Worktree));

        _checks.Next = new CheckRun(0, "Passed: 42");
        (await Leg(Verbs.FinishLeg, "flight/TIA1/parser", "done", "parser in, 42 tests")).Ok.ShouldBeTrue();
        (L("parser").State, L("parser").Report).ShouldBe((LegState.Done, "parser in, 42 tests"));
        _workers.Stopped.ShouldBe(["job00001"]);
        // The next leg may go now.
        (await Leg(Verbs.StartLeg, "flight/TIA1/render")).Ok.ShouldBeTrue();
    }

    private static CheckRun Stopped(double saturation) =>
        new(-1, "the check ran past 30 minutes of running and was stopped") { StoppedByBudget = true, Saturation = saturation };

    private async Task<FlightRow> TickedLegs()
    {
        var flight = await FlightWithTwoLegs();
        await Leg(Verbs.StartLeg, "flight/TIA1/parser");
        await Leg(Verbs.Check, "flight/TIA1/parser", "1");
        await Leg(Verbs.Check, "flight/TIA1/parser", "2");
        return flight;
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ACheckStoppedByItsBudgetOnASaturatedMachineIsRunOnceMoreAndAPassFinishesTheLeg()
    {
        await TickedLegs();
        _checks.Script.Enqueue(Stopped(0.9));
        _checks.Next = new CheckRun(0, "Passed: 42");

        (await Leg(Verbs.FinishLeg, "flight/TIA1/parser", "done", "parser in")).Ok.ShouldBeTrue();

        _checks.Runs.Count.ShouldBe(2);
        L("parser").State.ShouldBe(LegState.Done);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ASecondBudgetStopFailsTheLegAndSaysItWasRetriedOnceOnASaturatedMachine()
    {
        await TickedLegs();
        _checks.Next = Stopped(0.9);

        var failed = await Leg(Verbs.FinishLeg, "flight/TIA1/parser", "done", "parser in");

        _checks.Runs.Count.ShouldBe(2);
        failed.Error.ShouldNotBeNull().ShouldContain("stopped by its budget twice; the machine was saturated the first time, so it was retried once");
        L("parser").State.ShouldBe(LegState.Flying);
        L("parser").Report.ShouldNotBeNull().ShouldContain("retried once");
    }

    private const string HostNeverLaunched = "Catastrophic failure: Test process did not respond within 60 seconds\nNo test matches the given testcase filter `FullyQualifiedName~LegTests`";

    [Fact]
    public async Task ACheckWhoseTestHostNeverLaunchedIsRunOnceMoreAndAPassFinishesTheLeg()
    {
        await TickedLegs();
        _checks.Script.Enqueue(new CheckRun(1, HostNeverLaunched));
        _checks.Next = new CheckRun(0, "Passed: 42");

        (await Leg(Verbs.FinishLeg, "flight/TIA1/parser", "done", "parser in")).Ok.ShouldBeTrue();

        _checks.Runs.Count.ShouldBe(2);
        L("parser").State.ShouldBe(LegState.Done);
    }

    [Fact]
    public async Task ASecondTestHostThatNeverLaunchedFailsTheLegWithAPlainLine()
    {
        await TickedLegs();
        _checks.Next = new CheckRun(1, HostNeverLaunched);

        var failed = await Leg(Verbs.FinishLeg, "flight/TIA1/parser", "done", "parser in");

        _checks.Runs.Count.ShouldBe(2);
        failed.Error.ShouldNotBeNull().ShouldContain("the test host never answered its launch, twice; the check was retried once");
        L("parser").State.ShouldBe(LegState.Flying);
    }

    [Fact]
    public async Task ANoTestMatchesFromAHostThatRanIsAWrongFilterAndIsNotRunAgain()
    {
        await TickedLegs();
        _checks.Next = new CheckRun(1, "Passed! - Failed: 0, Passed: 3\nNo test matches the given testcase filter `FullyQualifiedName~Nope`");

        var failed = await Leg(Verbs.FinishLeg, "flight/TIA1/parser", "done", "parser in");

        _checks.Runs.Count.ShouldBe(1);
        failed.Error.ShouldNotBeNull().ShouldNotContain("never answered");
    }

    [Fact]
    public async Task ACheckStoppedByItsBudgetOnAQuietMachineIsNotRunAgain()
    {
        await TickedLegs();
        _checks.Next = Stopped(0.1);

        var failed = await Leg(Verbs.FinishLeg, "flight/TIA1/parser", "done", "parser in");

        _checks.Runs.Count.ShouldBe(1);
        failed.Error.ShouldNotBeNull().ShouldNotContain("retried");
        L("parser").State.ShouldBe(LegState.Flying);
    }

    [Fact]
    public async Task AnOrdinaryFailingExitIsNeverRunAgainEvenOnASaturatedMachine()
    {
        await TickedLegs();
        _checks.Next = new CheckRun(1, "Failed: 2") { Saturation = 1 };

        (await Leg(Verbs.FinishLeg, "flight/TIA1/parser", "done", "parser in")).Error.ShouldNotBeNull().ShouldContain("failed (1)");

        _checks.Runs.Count.ShouldBe(1);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ALegsCheckRunsWithoutTheLockSoOtherCommandsAreAnsweredAndARetriedFinishDoesNotRunItAgain()
    {
        await FlightWithTwoLegs();
        await Leg(Verbs.StartLeg, "flight/TIA1/parser");
        await Leg(Verbs.Check, "flight/TIA1/parser", "1");
        await Leg(Verbs.Check, "flight/TIA1/parser", "2");
        var gate = new TaskCompletionSource();
        _checks.OnRun = () => gate.Task;

        var finishing = Leg(Verbs.FinishLeg, "flight/TIA1/parser", "done", "parser in");
        for (var i = 0; i < 100 && _checks.Runs.Count == 0; i++)
        {
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
        _checks.Runs.Count.ShouldBe(1);

        // The check holds no lock: the worker's retry is answered at once, refused, and runs no second check (DE1, 2026-10-28:
        // a ten-minute check held every flight's commands, and each retry queued another).
        var retry = await Leg(Verbs.FinishLeg, "flight/TIA1/parser", "done", "parser in").WaitAsync(TimeSpan.FromSeconds(4), TestContext.Current.CancellationToken);
        retry.Error.ShouldNotBeNull().ShouldContain("rerunning parser's check since ");
        _checks.Runs.Count.ShouldBe(1);

        // The rerun is on the leg while it runs, so pilot status and the windows show it; the refusal says since when, where, and
        // that the worker ends its turn (pilot #487). The refused retry leaves the recording as the running finish made it.
        var recheck = L("parser").Recheck.ShouldNotBeNull();
        (recheck.Check, recheck.Outcome).ShouldBe((PlannedCheck, null));
        var since = $"{recheck.Since.ToLocalTime():HH:mm}";
        FlightWaiting.LegState(L("parser")).ShouldBe($"rechecking since {since}");
        retry.Error.ShouldContain($"since {since} already");
        retry.Error.ShouldContain("pilot status shows it");
        retry.Error.ShouldContain("end your turn: the node tells you the outcome");

        gate.SetResult();
        (await finishing).Ok.ShouldBeTrue();
        L("parser").State.ShouldBe(LegState.Done);
        L("parser").Recheck.ShouldBeNull();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ARefusalForALegWhoseCheckJobIsQueuedSaysQueuedAndWhatItWaitsOnAndRerunningOnlyOnceItRuns()
    {
        await FlightWithTwoLegs();
        await Leg(Verbs.StartLeg, "flight/TIA1/parser");
        await Leg(Verbs.Check, "flight/TIA1/parser", "1");
        await Leg(Verbs.Check, "flight/TIA1/parser", "2");
        var gate = new TaskCompletionSource();
        _checks.OnRun = () => gate.Task;
        var finishing = Leg(Verbs.FinishLeg, "flight/TIA1/parser", "done", "parser in");
        for (var i = 0; i < 100 && L("parser").Recheck is null; i++)
        {
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }

        // The job runner's note on the leg while the check's job is queued behind the flight's hold.
        var why = "job j7, next in line: its flight TIA1 is on hold (the owner's hold)";
        _state.PutLeg(L("parser") with { Recheck = L("parser").Recheck.ShouldNotBeNull() with { Queued = why } });
        var queued = await Leg(Verbs.FinishLeg, "flight/TIA1/parser", "done", "parser in");
        queued.Error.ShouldNotBeNull().ShouldContain("TIA1 has parser's check queued, not yet running (job j7, next in line: its flight TIA1 is on hold");
        queued.Error.ShouldNotContain("rerunning");
        FlightWaiting.LegState(L("parser")).ShouldBe($"recheck queued ({why})");

        // Once the job runs the note is gone and the words say rerunning since.
        _state.PutLeg(L("parser") with { Recheck = L("parser").Recheck.ShouldNotBeNull() with { Queued = null } });
        var running = await Leg(Verbs.FinishLeg, "flight/TIA1/parser", "done", "parser in");
        running.Error.ShouldNotBeNull().ShouldContain("rerunning parser's check since ");
        FlightWaiting.LegState(L("parser")).ShouldStartWith("rechecking since ");

        gate.SetResult();
        (await finishing).Ok.ShouldBeTrue();
    }

    private void HoldFlight() => _state.PutFlight(_state.Flights().Single() with { State = FlightState.Held });

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AConnectWhileALegsCheckRerunsStillLetsItFinishDone()
    {
        await FlightWithTwoLegs();
        await Leg(Verbs.StartLeg, "flight/TIA1/parser");
        await Leg(Verbs.Check, "flight/TIA1/parser", "1");
        await Leg(Verbs.Check, "flight/TIA1/parser", "2");

        var gate = new TaskCompletionSource();
        var runs = _checks.Runs.Count;
        _checks.OnRun = () => gate.Task;
        var finishing = Leg(Verbs.FinishLeg, "flight/TIA1/parser", "done", "parser in");
        for (var i = 0; i < 100 && _checks.Runs.Count == runs; i++)
        {
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
        HoldFlight();
        gate.SetResult();

        var result = await finishing;
        result.Error.ShouldBeNull();
        L("parser").State.ShouldBe(LegState.Done);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ALegOfAnAlreadyHeldFlightIsRecordedDone()
    {
        await FlightWithTwoLegs();
        await Leg(Verbs.StartLeg, "flight/TIA1/parser");
        await Leg(Verbs.Check, "flight/TIA1/parser", "1");
        await Leg(Verbs.Check, "flight/TIA1/parser", "2");
        HoldFlight();

        var result = await Leg(Verbs.FinishLeg, "flight/TIA1/parser", "done", "parser in");
        result.Error.ShouldBeNull();
        L("parser").State.ShouldBe(LegState.Done);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task TheNextLegOfAHeldFlightWaitsUntilItFliesAgain()
    {
        await FlightWithTwoLegs();
        await Leg(Verbs.StartLeg, "flight/TIA1/parser");
        await Leg(Verbs.Check, "flight/TIA1/parser", "1");
        await Leg(Verbs.Check, "flight/TIA1/parser", "2");
        HoldFlight();
        (await Leg(Verbs.FinishLeg, "flight/TIA1/parser", "done", "parser in")).Error.ShouldBeNull();

        var next = _state.Legs("TIA1").Single(l => l.Name != "parser").Name;
        (await Leg(Verbs.StartLeg, $"flight/TIA1/{next}")).Error.ShouldNotBeNull();
        _state.Legs("TIA1").Single(l => l.Name == next).State.ShouldBe(LegState.Planned);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ALegsRecheckIsClearedWhenItsCheckFailsTheLegChangesOrTheCheckThrows()
    {
        await FlightWithTwoLegs();
        await Leg(Verbs.StartLeg, "flight/TIA1/parser");
        await Leg(Verbs.Check, "flight/TIA1/parser", "1");
        await Leg(Verbs.Check, "flight/TIA1/parser", "2");

        async Task<Task<CommandResult>> FinishWhileRunning(TaskCompletionSource gate)
        {
            var runs = _checks.Runs.Count;
            _checks.OnRun = () => gate.Task;
            var finishing = Leg(Verbs.FinishLeg, "flight/TIA1/parser", "done", "parser in");
            for (var i = 0; i < 100 && _checks.Runs.Count == runs; i++)
            {
                await Task.Delay(20, TestContext.Current.CancellationToken);
            }
            L("parser").Recheck.ShouldNotBeNull().Outcome.ShouldBeNull();
            return finishing;
        }

        // The check fails: the leg stays flying and no longer rechecks.
        var failing = new TaskCompletionSource();
        _checks.Next = new CheckRun(1, "Failed: 2, Passed: 40");
        var failed = await FinishWhileRunning(failing);
        failing.SetResult();
        (await failed).Error.ShouldNotBeNull().ShouldContain($"check `{PlannedCheck}` failed (1)");
        (L("parser").State, L("parser").Recheck).ShouldBe((LegState.Flying, null));

        // The leg changes meanwhile (sent round): the finish records nothing, and the recheck does not outlive it.
        var changing = new TaskCompletionSource();
        var changed = await FinishWhileRunning(changing);
        _state.PutLeg(L("parser") with { GoArounds = 1 });
        changing.SetResult();
        (await changed).Error.ShouldNotBeNull().ShouldContain("changed while its check ran");
        (L("parser").State, L("parser").Recheck).ShouldBe((LegState.Flying, null));

        // The check throws: the same, and the flight is free for the next finish.
        _checks.OnRun = () => Task.FromException(new InvalidOperationException("no shell"));
        await Should.ThrowAsync<InvalidOperationException>(Leg(Verbs.FinishLeg, "flight/TIA1/parser", "done", "parser in"));
        L("parser").Recheck.ShouldBeNull();

        _checks.OnRun = null;
        _checks.Next = new CheckRun(0, "Passed: 42");
        (await Leg(Verbs.FinishLeg, "flight/TIA1/parser", "done", "parser in")).Ok.ShouldBeTrue();
    }

    // The finish of a leg whose check fails after it ran, with the deadline the reply route would have answered queued at.
    private async Task<CommandResult> FailingFinishAsync(TimeSpan runs, TimeSpan deadline, bool retried = false, string tail = "Failed: 2, Passed: 40")
    {
        await FlightWithTwoLegs();
        await Leg(Verbs.StartLeg, "flight/TIA1/parser");
        await Leg(Verbs.Check, "flight/TIA1/parser", "1");
        await Leg(Verbs.Check, "flight/TIA1/parser", "2");
        _legs.ReplyDeadline = () => deadline;
        _checks.Next = new CheckRun(1, tail);
        if (!retried)
        {
            _checks.OnRun = () => Task.Delay(runs, Ct);
            return await Leg(Verbs.FinishLeg, "flight/TIA1/parser", "done", "parser in");
        }
        var gate = new TaskCompletionSource();
        _checks.OnRun = () => gate.Task;
        var finishing = Leg(Verbs.FinishLeg, "flight/TIA1/parser", "done", "parser in");
        for (var i = 0; i < 100 && _checks.Runs.Count == 0; i++)
        {
            await Task.Delay(20, Ct);
        }
        (await Leg(Verbs.FinishLeg, "flight/TIA1/parser", "done", "parser in")).Error.ShouldNotBeNull().ShouldContain("rerunning parser's check since ");
        gate.SetResult();
        return await finishing;
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AFailedCheckThatOutlastedTheReplyDeadlineLeavesItsOutcomeOnTheLegForTheWatchToTell()
    {
        var result = await FailingFinishAsync(TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(50));

        result.Error.ShouldNotBeNull().ShouldContain($"check `{PlannedCheck}` failed (1)");
        var recheck = L("parser").Recheck.ShouldNotBeNull();
        recheck.Outcome.ShouldNotBeNull().ShouldContain("failed (1)");
        recheck.Outcome.ShouldContain("Failed: 2, Passed: 40");
        recheck.Outcome.ShouldContain("`leg finish done` again");
        L("parser").State.ShouldBe(LegState.Flying);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ALateFailedChecksOutcomeOpensWithTheHeadLineAsItsReportDoes()
    {
        // #1136: the late path's outcome (Recheck = late ? ... head + FailedOutcome) starts with the head line; a wrong switch for the repo's
        // runner is told ahead of the tail, so the worker fixes the command rather than the SDK.
        await FailingFinishAsync(TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(50), tail: "MSBUILD : error MSB1001: Unknown switch.   Switch: --project");

        var outcome = L("parser").Recheck.ShouldNotBeNull().Outcome.ShouldNotBeNull();
        outcome.ShouldStartWith("This is a wrong command for this repo's test runner");
        outcome.ShouldContain("failed (1)");
        L("parser").Report.ShouldNotBeNull().ShouldStartWith("This is a wrong command for this repo's test runner");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AFailedCheckDuringWhichARetryWasRefusedLeavesItsOutcomeOnTheLegEvenWithinTheDeadline()
    {
        var result = await FailingFinishAsync(TimeSpan.Zero, TimeSpan.FromMinutes(5), retried: true);

        result.Error.ShouldNotBeNull().ShouldContain("failed (1)");
        L("parser").Recheck.ShouldNotBeNull().Outcome.ShouldNotBeNull().ShouldContain("Failed: 2, Passed: 40");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AShortFailedCheckAnsweredInTimeLeavesNoOutcomeSoTheWorkerIsNotToldTwice()
    {
        var result = await FailingFinishAsync(TimeSpan.FromMilliseconds(20), TimeSpan.FromMinutes(5));

        result.Error.ShouldNotBeNull().ShouldContain($"check `{PlannedCheck}` failed (1)");
        (L("parser").State, L("parser").Recheck).ShouldBe((LegState.Flying, null));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ALateCheckWhoseLegChangedOrThatThrewLeavesAnOutcomeAndALateCheckThatPassesLeavesTheLegDoneWithNone()
    {
        await FlightWithTwoLegs();
        await Leg(Verbs.StartLeg, "flight/TIA1/parser");
        await Leg(Verbs.Check, "flight/TIA1/parser", "1");
        await Leg(Verbs.Check, "flight/TIA1/parser", "2");
        _legs.ReplyDeadline = () => TimeSpan.FromMilliseconds(30);

        // The leg changes while the check runs past the deadline.
        _checks.OnRun = async () =>
        {
            await Task.Delay(150, Ct);
            _state.PutLeg(L("parser") with { GoArounds = 1 });
        };
        (await Leg(Verbs.FinishLeg, "flight/TIA1/parser", "done", "parser in")).Error.ShouldNotBeNull().ShouldContain("changed while its check ran");
        L("parser").Recheck.ShouldNotBeNull().Outcome.ShouldNotBeNull().ShouldContain("leg changed");

        // The check throws past the deadline.
        _state.PutLeg(L("parser") with { Recheck = null });
        _checks.OnRun = async () =>
        {
            await Task.Delay(150, Ct);
            throw new InvalidOperationException("no shell");
        };
        await Should.ThrowAsync<InvalidOperationException>(Leg(Verbs.FinishLeg, "flight/TIA1/parser", "done", "parser in"));
        L("parser").Recheck.ShouldNotBeNull().Outcome.ShouldNotBeNull().ShouldContain("no shell");

        // It passes past the deadline: the leg is done, and the answer is the worker's (it said queued, the leg is done), no outcome.
        _state.PutLeg(L("parser") with { Recheck = null });
        _checks.OnRun = () => Task.Delay(150, Ct);
        _checks.Next = new CheckRun(0, "Passed: 42");
        (await Leg(Verbs.FinishLeg, "flight/TIA1/parser", "done", "parser in")).Ok.ShouldBeTrue();
        (L("parser").State, L("parser").Recheck).ShouldBe((LegState.Done, null));
    }

    [Fact]
    public void ARecheckStillRunningInTheJournalBecomesAnOutcomeSayingSoWhenTheNodeComesBack()
    {
        var journal = new InMemoryJournal();
        var first = new NodeState(journal, TimeProvider.System);
        first.PutLeg(new LegRow
        {
            Flight = "TIA1", Name = "parser", Order = 1, Goal = "parse", DoneWhen = "it parses", State = LegState.Flying,
            Recheck = new LegRecheck { Check = "dotnet test", Since = DateTimeOffset.UtcNow },
        });

        // Not running, and not dropped: its worker was left waiting on the answer, so the leg watch tells it the check died with the node.
        var recheck = new NodeState(journal, TimeProvider.System).Legs("TIA1").Single().Recheck.ShouldNotBeNull();
        recheck.Outcome.ShouldNotBeNull().ShouldContain("node restarted");
        recheck.Outcome.ShouldContain("`dotnet test`");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AWorkerThatFinishedItsOwnLegIsStoppedAfterAGrace()
    {
        await FlightWithTwoLegs();
        var legs = new LegCommander(_state, _workers, _checks, _github, _git, new Planes(_git), _flights,
            new NodeOptions("/s", "/d", MachinePrefix: "DU1"), TimeProvider.System) { SelfFinishGrace = TimeSpan.FromMilliseconds(50) };
        Task<CommandResult> Run(string verb, string target, string who, params string[] args) =>
            legs.RunAsync(new CommandRequest { Verb = verb, Target = target, Args = args, Who = who }, Ct);
        await Run(Verbs.StartLeg, "flight/TIA1/parser", "cli");

        (await Run(Verbs.FinishLeg, "flight/TIA1/parser", "du1-tia1-parser", "failed", "no ephemeris here")).Ok.ShouldBeTrue();
        var failed = _state.Cards(openOnly: true).ShouldHaveSingleItem();
        (failed.Bin, failed.Kind, failed.Subject, failed.Detail).ShouldBe((CardBin.Ring, "leg-failed", "flight/TIA1/parser", "no ephemeris here"));
        failed.Title.ShouldBe("TIA1/parser: no ephemeris here");
        failed.Title.ShouldNotContain("gave up");
        failed.Choices.Select(c => (c.Label, c.Verb)).ShouldBe([(Verbs.FreshWorker, Verbs.GoAround)]);
        failed.Choices.ShouldNotContain(c => c.Label.Contains("Mark done anyway"));

        _workers.Stopped.ShouldBeEmpty();
        for (var i = 0; i < 100 && _workers.Stopped.Count == 0; i++)
        {
            await Task.Delay(20, Ct);
        }
        _workers.Stopped.ShouldBe(["job00001"]);

        // The controller marks a failed leg done anyway; its worker and the watchtower may not, and only a failed leg is.
        (await Run(Verbs.FinishLeg, "flight/TIA1/parser", "du1-tia1-parser", "accepted")).Error.ShouldBe("marking TIA1/parser done anyway is the controller's, not du1-tia1-parser's");
        (await Run(Verbs.FinishLeg, "flight/TIA1/parser", "du1-watchtower", "accepted")).Error.ShouldBe("marking TIA1/parser done anyway is the controller's, not du1-watchtower's");
        (await Run(Verbs.FinishLeg, "flight/TIA1/render", "controller", "accepted")).Error.ShouldBe("TIA1/render is planned: only a failed leg is marked done anyway");
        _workers.Stopped.Clear();
        (await Run(Verbs.FinishLeg, "flight/TIA1/parser", "controller", "accepted", "the ephemeris is the issue")).Ok.ShouldBeTrue();
        // Accepted stops the leg's worker too (#1392): a failed leg's worker may still be live.
        _workers.Stopped.ShouldBe(["job00001"]);
        var parser = _state.Legs("TIA1").Single(l => l.Name == "parser");
        (parser.State, parser.Report).ShouldBe((LegState.Done, "failed, marked done anyway by controller: the ephemeris is the issue\nno ephemeris here"));
        _state.Cards(openOnly: true).ShouldBeEmpty();
        (await Run(Verbs.StartLeg, "flight/TIA1/render", "controller")).Ok.ShouldBeTrue();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AGoAroundStopsTheWorkerAndStartsAFreshOneToldWhyAndWhatThePlaneHolds()
    {
        var flight = await FlightWithTwoLegs();
        await Leg(Verbs.StartLeg, "flight/TIA1/parser");
        File.WriteAllText(Path.Combine(flight.Worktree, "parser.cs"), "class Parser {}\n");
        Git(flight.Worktree, "add", ".");
        Git(flight.Worktree, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "The parser's first cut");

        (await Leg(Verbs.GoAround, "flight/TIA1/parser")).Error.ShouldNotBeNull().ShouldContain("needs why");
        (await Leg(Verbs.GoAround, "flight/TIA1/parser", "it", "went", "in", "circles")).Ok.ShouldBeTrue();

        _workers.Stopped.ShouldBe(["job00001"]);
        var fresh = _workers.Started[^1];
        // A go-around clears the leg's failure card, if one rang.
        _state.Cards(openOnly: true).ShouldNotContain(c => c.Kind == "leg-failed");
        fresh.Name.ShouldBe("du1-tia1-parser");
        fresh.Brief.ShouldContain("## Go-around 1");
        fresh.Brief.ShouldContain("it went in circles");
        fresh.Brief.ShouldContain("The parser's first cut");
        fresh.Brief.ShouldContain("parser.cs");
        (L("parser").GoArounds, L("parser").WorkerJob, L("parser").State).ShouldBe((1, "job00002", LegState.Flying));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AFlightMergesOnlyWithEveryLegDoneAndOnTheHeadReviewedThenLands()
    {
        var flight = await FlightWithTwoLegs();
        (await Leg(Verbs.Merge, "flight/TIA1", "abc1234")).Error.ShouldNotBeNull().ShouldContain("legs not done: parser, render");

        foreach (var name in new[] { "parser", "render" })
        {
            await Leg(Verbs.StartLeg, $"flight/TIA1/{name}");
            if (name == "render")
            {
                // A later leg's validator answers before its worker starts.
                await Leg(Verbs.ValidateLeg, $"flight/TIA1/{name}", "go");
            }
            foreach (var i in Enumerable.Range(1, L(name).Checklist.Length))
            {
                await Leg(Verbs.Check, $"flight/TIA1/{name}", i.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            (await Leg(Verbs.FinishLeg, $"flight/TIA1/{name}", "done")).Ok.ShouldBeTrue();
        }

        (await Leg(Verbs.Merge, "flight/TIA1", "abc1234")).Error.ShouldBe("TIA1 has not been reviewed; open its PR with the node (flight pr), which starts the review");
        // As the reviewer's pass leaves it (its own test drives the review): this one is about the merge's guards.
        _state.PutFlight(_state.Flights().Single() with { Review = new ReviewRow { State = ReviewState.Passed, Reviewer = "du1-tia1-review", StartedAt = DateTimeOffset.UtcNow } });
        (await Leg(Verbs.Merge, "flight/TIA1", "abc1234")).Error.ShouldBe("flight/tia1 has no PR");
        _github.Pr = GhAnswers.PullRequestByBranch(number: 63, head: "def5678aaaabbbbccccdddd", url: "https://github.com/x/tianwen/pull/63");
        (await Leg(Verbs.Merge, "flight/TIA1", "abc1234")).Error.ShouldNotBeNull().ShouldContain("reviewed abc1234");
        (await Leg(Verbs.Merge, "flight/TIA1", "def56")).Error.ShouldNotBeNull().ShouldContain("7 characters");

        // A commit in the plane past the PR's head would be left behind by the merge: refused until it is pushed.
        var pushed = Git(flight.Worktree, "rev-parse", "HEAD").Trim();
        File.WriteAllText(Path.Combine(flight.Worktree, "late.md"), "a read written after the push\n");
        Git(flight.Worktree, "add", ".");
        Git(flight.Worktree, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "late read");
        _github.Pr = GhAnswers.PullRequestByBranch(number: 63, head: pushed, url: "https://github.com/x/tianwen/pull/63");
        var unpushedRefusal = await Leg(Verbs.Merge, "flight/TIA1", pushed[..8]);
        unpushedRefusal.Error.ShouldBe("TIA1's plane holds 1 commit past #63's head: open the PR again (flight pr) to push it, and review what is new before it lands");
        unpushedRefusal.Refusal.ShouldBe(MergeRefusals.Unpushed);
        var tip = Git(flight.Worktree, "rev-parse", "HEAD").Trim();
        _github.Pr = GhAnswers.PullRequestByBranch(number: 63, head: tip, url: "https://github.com/x/tianwen/pull/63");

        (await Leg(Verbs.Merge, "flight/TIA1", tip[..8], "rebase")).Ok.ShouldBeTrue();

        _github.Merged.ShouldBe([(63, tip, "rebase")]);
        _state.Flights().Single().State.ShouldBe(FlightState.Landed);
        Directory.Exists(flight.Worktree).ShouldBeFalse();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AMergeThatOnlyJoinsTheMergeQueueLeavesTheFlightFlyingUntilGitHubMergesIt()
    {
        var tip = await ReadyToMerge();
        _github.Queues = true;

        (await Leg(Verbs.Merge, "flight/TIA1", tip[..8])).Ok.ShouldBeTrue();

        _github.Merged.ShouldBe([(63, tip, "rebase")]);
        // Queued is not merged: landing now would stop its sessions and take its plane while the queue may still drop it.
        _state.Flights().Single().State.ShouldBe(FlightState.Flying);
        Directory.Exists(_state.Flights().Single().Worktree).ShouldBeTrue();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AMergePressedWhileChecksRunWaitsForThemAndTheNodeMergesOnceTheyPass()
    {
        var tip = await ReadyToMerge();
        _github.Checks = ChoiceStatus.Pending;

        // A queue takes no PR whose required checks have not passed (TIA1818's #1826): the merge waits on the flight.
        var asked = await Leg(Verbs.Merge, "flight/TIA1", tip[..8]);
        asked.Ok.ShouldBeTrue();
        _github.Merged.ShouldBeEmpty();
        _state.Flights().Single().MergeWhenGreen.ShouldBe([tip, "rebase"]);
        _state.Flights().Single().State.ShouldBe(FlightState.Flying);

        var checks = new PrChecks(_state, _github, TimeProvider.System, _flights, _legs);
        await checks.LookAsync(Ct);
        _github.Merged.ShouldBeEmpty();
        _state.Flights().Single().MergeQueue.ShouldBe("merges once its checks pass");

        _github.Checks = ChoiceStatus.Passing;
        await checks.LookAsync(Ct);

        _github.Merged.ShouldBe([(63, tip, "rebase")]);
        _state.Flights().Single().MergeWhenGreen.ShouldBeNull();
        _state.Flights().Single().State.ShouldBe(FlightState.Landed);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AWaitingMergeWhoseChecksFailIsDroppedOnACardThatOffersItAgain()
    {
        var tip = await ReadyToMerge();
        _github.Checks = ChoiceStatus.Pending;
        (await Leg(Verbs.Merge, "flight/TIA1", tip[..8])).Ok.ShouldBeTrue();

        _github.Checks = ChoiceStatus.Failing;
        await new PrChecks(_state, _github, TimeProvider.System, _flights, _legs).LookAsync(Ct);

        _github.Merged.ShouldBeEmpty();
        _state.Flights().Single().MergeWhenGreen.ShouldBeNull();
        var card = _state.Cards(openOnly: true).Single(c => c.Kind == PrChecks.MergeDropped);
        card.Detail.ShouldNotBeNull().ShouldContain("checks failed");
        card.Choices.Single().Verb.ShouldBe(Verbs.Merge);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task APlaneClaudeCodeToreDownIsCheckedOutAgainOnItsBranchBeforeTheNextWorker()
    {
        var flight = await FlightWithTwoLegs();
        File.WriteAllText(Path.Combine(flight.Worktree, "parser.cs"), "class Parser {}\n");
        Git(flight.Worktree, "add", ".");
        Git(flight.Worktree, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "The parser");
        // As Claude Code leaves a -w worktree whose job ended by itself: unregistered, its folder still there.
        Git(Repo, "worktree", "remove", "--force", flight.Worktree);
        Directory.CreateDirectory(flight.Worktree);
        File.WriteAllText(Path.Combine(flight.Worktree, "leftover.tmp"), "held\n");

        (await Leg(Verbs.StartLeg, "flight/TIA1/parser")).Ok.ShouldBeTrue();

        Git(flight.Worktree, "rev-parse", "--abbrev-ref", "HEAD").ShouldBe(flight.Branch);
        File.Exists(Path.Combine(flight.Worktree, "parser.cs")).ShouldBeTrue();
        File.Exists(Path.Combine(flight.Worktree, "leftover.tmp")).ShouldBeFalse();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AFolderGitLeavesAfterRemovingThePlaneGoesToo()
    {
        var flight = await FlightWithTwoLegs();

        (await new Planes(new FolderKeepingGit(_git)).RemoveAsync(Repo, flight.Worktree, Ct)).ShouldBeNull();

        Directory.Exists(flight.Worktree).ShouldBeFalse();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ACleanPlaneWithASubmoduleIsRemoved()
    {
        // A submodule, and a plane whose git file went: what git does to a worktree.
        RealGit();
        // git refuses "working trees containing submodules" without --force, and PDF439 did not land for it (SE1, 2026-10-29).
        var flight = await FlightWithTwoLegs();
        // Beside the repo, under the test's folder, so it goes with it.
        var sub = Path.Combine(Path.GetDirectoryName(Repo).ShouldNotBeNull(), "sub");
        Directory.CreateDirectory(sub);
        Git(sub, "init", "-q", "-b", "main");
        File.WriteAllText(Path.Combine(sub, "lib.txt"), "the lib");
        Git(sub, "add", ".");
        Git(sub, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "The lib");
        Git(flight.Worktree, "-c", "protocol.file.allow=always", "submodule", "add", "-q", sub, "lib/sub");
        Git(flight.Worktree, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "The submodule");

        (await new Planes(_git).RemoveAsync(Repo, flight.Worktree, Ct)).ShouldBeNull();

        Directory.Exists(flight.Worktree).ShouldBeFalse();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task LandingStopsEveryLiveSessionOfTheFlightNotOnlyItsCurrentWorkers()
    {
        // TIA368 landed with its planner and an earlier reviewer idle in its plane: they held the folder and could still push.
        await FlightWithTwoLegs();
        var flights = new FlightCommander(_state, new Planes(_git), TimeProvider.System, workers: _workers);
        Session("aa000001", "du1-tia1-plan", SessionRole.Planner, "TIA1", SessionState.Idle);
        Session("aa000002", "du1-tia1-review", SessionRole.Reviewer, "TIA1", SessionState.Working);
        Session("aa000003", "du1-tia1-parser", SessionRole.Worker, "TIA1", SessionState.Ended);
        Session("aa000004", "du1-tia2-plan", SessionRole.Planner, "TIA2", SessionState.Idle);

        (await flights.RunAsync(new CommandRequest { Verb = Verbs.Land, Target = Verbs.FlightTarget("TIA1"), Who = "tests" }, Ct)).Ok.ShouldBeTrue();

        _workers.Stopped.ShouldContain("aa000001");
        _workers.Stopped.ShouldContain("aa000002");
        _workers.Stopped.ShouldNotContain("aa000003");
        _workers.Stopped.ShouldNotContain("aa000004");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task WorkNotInMainLandsOnlyOnceAPassedReviewHasReadItsHead()
    {
        // TIA368 was landed by hand with a leg added after its pass: two pushed commits no reviewer had seen.
        var flight = await FlightWithTwoLegs();
        var origin = Path.Combine(_root, "origin.git");
        Git(_root, "init", "-q", "--bare", origin);
        Git(Repo, "remote", "add", "origin", origin);
        Git(Repo, "push", "-q", "origin", "main");
        File.WriteAllText(Path.Combine(flight.Worktree, "parser.cs"), "class Parser {}\n");
        Git(flight.Worktree, "add", ".");
        Git(flight.Worktree, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "the parser");
        Git(flight.Worktree, "push", "-q", "origin", "HEAD:" + flight.Branch);
        var land = new CommandRequest { Verb = Verbs.Land, Target = Verbs.FlightTarget("TIA1"), Who = "tests" };

        var refused = await _flights.RunAsync(land, Ct);
        refused.Error.ShouldNotBeNull().ShouldContain("TIA1's plane holds 1 commit not in main that no passed review has read");
        refused.Error.ShouldContain("the parser");
        _state.Flights().Single().State.ShouldBe(FlightState.Flying);

        var head = Git(flight.Worktree, "rev-parse", "HEAD");
        _state.PutFlight(_state.Flights().Single() with { Review = new ReviewRow { State = ReviewState.Passed, Reviewer = "r", ReviewedHead = head, StartedAt = DateTimeOffset.UtcNow } });
        (await _flights.RunAsync(land, Ct)).Ok.ShouldBeTrue();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task APlaneWhoseOldCommitsMainHoldsAsOneRebasedCommitLandsByContent()
    {
        // A laid PR merged through the rebase queue: main holds its change as one commit, the plane still its two older ones.
        var flight = await FlightWithTwoLegs();
        var origin = Path.Combine(_root, "origin.git");
        Git(_root, "init", "-q", "--bare", origin);
        Git(Repo, "remote", "add", "origin", origin);
        Git(Repo, "push", "-q", "origin", "main");
        File.WriteAllText(Path.Combine(flight.Worktree, "parser.cs"), "class Parser {}\n");
        Git(flight.Worktree, "add", ".");
        Git(flight.Worktree, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "parser 1");
        File.WriteAllText(Path.Combine(flight.Worktree, "parser.cs"), "class Parser { int X; }\n");
        Git(flight.Worktree, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-a", "-m", "parser 2");
        Git(flight.Worktree, "push", "-q", "origin", "HEAD:" + flight.Branch);
        File.WriteAllText(Path.Combine(Repo, "parser.cs"), "class Parser { int X; }\n");
        Git(Repo, "add", ".");
        Git(Repo, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "parser, laid");
        Git(Repo, "push", "-q", "origin", "main");

        (await _flights.RunAsync(new CommandRequest { Verb = Verbs.Land, Target = Verbs.FlightTarget("TIA1"), Who = "tests" }, Ct)).Ok.ShouldBeTrue();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task APlaneSquashMergedIntoMainLandsByContentEvenWhenMainEditedTheSameFileSince()
    {
        // PIL891: squash-merged as #929, then main's #935 changed a file the flight had touched; the plane's two commits are in main
        // by content, though neither the ids nor that file match any more. Real git: the merge is line by line, as on the node.
        RealGit();
        BaseFile();
        var flight = await FlightWithTwoLegs();
        var origin = Path.Combine(_root, "origin.git");
        Git(_root, "init", "-q", "--bare", origin);
        Git(Repo, "remote", "add", "origin", origin);
        Git(Repo, "push", "-q", "origin", "main");
        File.WriteAllText(Path.Combine(flight.Worktree, "services.cs"), "a\nb\nswe\n");
        Git(flight.Worktree, "add", ".");
        Git(flight.Worktree, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "services 1");
        File.WriteAllText(Path.Combine(flight.Worktree, "services.cs"), "a\nb\nsweep\n");
        Git(flight.Worktree, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-a", "-m", "services 2");
        Git(flight.Worktree, "push", "-q", "origin", "HEAD:" + flight.Branch);
        // The squash merge, then another PR's edit at the file's top.
        File.WriteAllText(Path.Combine(Repo, "services.cs"), "a\nb\nsweep\n");
        Git(Repo, "add", ".");
        Git(Repo, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "services (#929)");
        File.WriteAllText(Path.Combine(Repo, "services.cs"), "reboot\na\nb\nsweep\n");
        Git(Repo, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-a", "-m", "reboot (#935)");
        Git(Repo, "push", "-q", "origin", "main");
        Git(flight.Worktree, "fetch", "-q", "origin");

        var landed = await _flights.RunAsync(new CommandRequest { Verb = Verbs.Land, Target = Verbs.FlightTarget("TIA1"), Who = "tests" }, Ct);
        landed.Error.ShouldBeNull();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task APlaneWithWorkMainLacksIsStillRefusedThoughMainEditedTheSameFile()
    {
        // The other side of the merge-tree rule: a line main does not hold keeps the refusal.
        RealGit();
        BaseFile();
        var flight = await FlightWithTwoLegs();
        var origin = Path.Combine(_root, "origin.git");
        Git(_root, "init", "-q", "--bare", origin);
        Git(Repo, "remote", "add", "origin", origin);
        Git(Repo, "push", "-q", "origin", "main");
        File.WriteAllText(Path.Combine(flight.Worktree, "services.cs"), "a\nb\nsweep\nnot merged\n");
        Git(flight.Worktree, "add", ".");
        Git(flight.Worktree, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "services");
        Git(flight.Worktree, "push", "-q", "origin", "HEAD:" + flight.Branch);
        File.WriteAllText(Path.Combine(Repo, "services.cs"), "reboot\na\nb\nsweep\n");
        Git(Repo, "add", ".");
        Git(Repo, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "services, part");
        Git(Repo, "push", "-q", "origin", "main");
        Git(flight.Worktree, "fetch", "-q", "origin");

        var refused = await _flights.RunAsync(new CommandRequest { Verb = Verbs.Land, Target = Verbs.FlightTarget("TIA1"), Who = "tests" }, Ct);
        refused.Error.ShouldNotBeNull().ShouldContain("no passed review has read");
    }

    // services.cs as main has it where the flight's plane is cut: "a", "b".
    private void BaseFile()
    {
        File.WriteAllText(Path.Combine(Repo, "services.cs"), "a\nb\n");
        Git(Repo, "add", ".");
        Git(Repo, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "services");
    }

    private void Session(string id, string name, SessionRole role, string flight, SessionState state) => _state.PutSession(new SessionRow
    {
        Id = id, SessionId = id + "-0000-4000-8000-000000000000", Name = name, Kind = SessionKind.Background, Cwd = "/r/w", Role = role, Flight = flight,
        ContextTokens = 0, ContextWindow = 200_000, State = state, SpendWeighted = 0, LastResponseAt = DateTimeOffset.UtcNow, StartedAt = DateTimeOffset.UtcNow,
    });

    [Fact]
    [Trait("Category", "Slow")]
    public async Task APlaneWhoseGitFileWentIsPrunableAndStillLands()
    {
        // A submodule, and a plane whose git file went: what git does to a worktree.
        RealGit();
        var flight = await FlightWithTwoLegs();
        // Listed by git, marked prunable: the folder's .git file is gone, as a half torn-down worktree leaves it.
        File.Delete(Path.Combine(flight.Worktree, ".git"));
        Git(Repo, "worktree", "list", "--porcelain").ShouldContain("prunable");

        (await new Planes(_git).IsRegisteredAsync(Repo, flight.Worktree, Ct)).ShouldBeFalse();
        (await _flights.RunAsync(new CommandRequest { Verb = Verbs.Land, Target = Verbs.FlightTarget("TIA1"), Who = "tests" }, Ct)).Ok.ShouldBeTrue();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task NoLegFinishesAndNoFlightLandsWithItsWorkLeftWhereNobodyLooks()
    {
        var flight = await FlightWithTwoLegs();
        await Leg(Verbs.StartLeg, "flight/TIA1/parser");
        foreach (var i in Enumerable.Range(1, L("parser").Checklist.Length))
        {
            await Leg(Verbs.Check, "flight/TIA1/parser", i.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        // A file not committed: the leg is not done until it is committed.
        File.WriteAllText(Path.Combine(flight.Worktree, "parser.cs"), "class Parser {}\n");
        (await Leg(Verbs.FinishLeg, "flight/TIA1/parser", "done")).Error.ShouldBe("TIA1/parser's plane has 1 file not committed (?? parser.cs): commit real work, git restore a scratch edit to a tracked file, or delete an untracked scratch file you made, then finish");
        Git(flight.Worktree, "add", ".");
        Git(flight.Worktree, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "the parser");
        (await Leg(Verbs.FinishLeg, "flight/TIA1/parser", "done")).Ok.ShouldBeTrue();

        // That commit is on no remote and not in main: landing by hand would leave it on a branch nobody looks at.
        var land = await _flights.RunAsync(new CommandRequest { Verb = Verbs.Land, Target = Verbs.FlightTarget("TIA1"), Who = "tests" }, Ct);
        land.Error.ShouldNotBeNull().ShouldContain("TIA1's plane holds 1 commit on no remote and not in");
        land.Error.ShouldContain("the parser");
        Directory.Exists(flight.Worktree).ShouldBeTrue();
        _state.Flights().Single().State.ShouldBe(FlightState.Flying);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ALegDoneStartsTheNextAndTheLastOpensThePrHeldOnlyByASpentWindow()
    {
        await FlightWithTwoLegs();
        _legs.Models = new RoleModels(null);
        await Leg(Verbs.StartLeg, "flight/TIA1/parser");
        foreach (var i in Enumerable.Range(1, L("parser").Checklist.Length))
        {
            await Leg(Verbs.Check, "flight/TIA1/parser", i.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        // The 5-hour window spent past the start limit: the next leg waits, and says so once.
        _state.PutUsage(new UsageRow { ReadAt = DateTimeOffset.UtcNow, FiveHour = new UsageWindow { UsedPercent = 95, ResetsAt = DateTimeOffset.UtcNow.AddHours(1) } });
        (await Leg(Verbs.FinishLeg, "flight/TIA1/parser", "done")).Ok.ShouldBeTrue();
        L("render").State.ShouldBe(LegState.Planned);
        var waits = _state.Cards().Where(c => c.Kind == LegCommander.NextStepKind).ShouldHaveSingleItem();
        (waits.Kind, waits.Bin).ShouldBe((LegCommander.NextStepKind, CardBin.Handled));
        waits.Title.ShouldStartWith("TIA1 waits to start render: the 5-hour window is 95 % spent");
        waits.Summary.ShouldNotBeNull().ShouldNotContain("Do the step now");
        waits.Summary.ShouldBe("TIA1 waits for the start gate to let its next step go. The node takes the step by itself once the hold lifts; there is nothing to press.");
        await _legs.AdvanceAllAsync(Ct);
        _state.Cards().Count(c => c.Kind == LegCommander.NextStepKind).ShouldBe(1);

        // A priority repo has runway: its flights go on to 98 %, so at the same 95 % the sweep starts this one.
        var repo = _state.Flights().Single().Repo;
        _legs.Models = new RoleModels(NodeSettings.With(new NodeSettings(), "priority-repos", [repo]).Settings);
        (_legs.Models.StartLimitFor(repo), _legs.Models.StartLimitFor("other")).ShouldBe((98.0, 90.0));
        await _legs.AdvanceAllAsync(Ct);
        L("render").Validation.ShouldBe(LegValidation.Pending);
        (await Leg(Verbs.ValidateLeg, "flight/TIA1/render", "go")).Ok.ShouldBeTrue();
        L("render").State.ShouldBe(LegState.Flying);

        // The last leg done: its PR is opened by itself. This repo has no origin to push to, so the step fails: it rings once,
        // offering the step by hand, and the next sweep does not ring again. (ReviewTests opens one for real, on a bare origin.)
        // One refused attempt rings nothing (PIL575): the next sweep retries, and a second miss rings.
        (await Leg(Verbs.FinishLeg, "flight/TIA1/render", "done")).Ok.ShouldBeTrue();
        _state.Cards(openOnly: true).Where(c => c.Kind == LegCommander.NextStepKind).ShouldBeEmpty();
        await _legs.AdvanceAllAsync(Ct);
        var rung = _state.Cards(openOnly: true).Single(c => c.Kind == LegCommander.NextStepKind);
        // The golden card (#797): what happened in the title, why in the detail, a short verb on the button.
        rung.Title.ShouldBe("TIA1 could not open its PR");
        rung.Detail.ShouldNotBeNull().ShouldStartWith("The node tried to open its PR as the flight's next step and was refused, and it will not try again by itself: ");
        rung.Summary.ShouldBe("The node tried TIA1's next step and was refused. Do the step now to ask it again.");
        rung.Bin.ShouldBe(CardBin.Ring);
        rung.Choices.Single().Label.ShouldBe("Try that step again");
        rung.Choices.Single().Verb.ShouldBe(Verbs.OpenPr);
        await _legs.AdvanceAllAsync(Ct);
        _state.Cards(openOnly: true).Count(c => c.Kind == LegCommander.NextStepKind).ShouldBe(1);
        _github.Merged.ShouldBeEmpty();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ASweepWhileAValidatorsGoStartsTheLegRingsNothing()
    {
        await FlightWithTwoLegs();
        _legs.Models = new RoleModels(null);
        await Leg(Verbs.StartLeg, "flight/TIA1/parser");
        foreach (var i in Enumerable.Range(1, L("parser").Checklist.Length))
        {
            await Leg(Verbs.Check, "flight/TIA1/parser", i.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        (await Leg(Verbs.FinishLeg, "flight/TIA1/parser", "done")).Ok.ShouldBeTrue();
        L("render").Validation.ShouldBe(LegValidation.Pending);

        // The go starts render's worker, which takes its time to come up: render reads planned and validated meanwhile, and a
        // sweep in that gap asks to start it too (TIA1818's web-header, DE1 2026-10-25).
        var up = new TaskCompletionSource();
        _workers.Hold = up.Task;
        var go = Leg(Verbs.ValidateLeg, "flight/TIA1/render", "go");
        while (L("render").Validation != LegValidation.Go && !go.IsCompleted)
        {
            await Task.Yield();
        }
        var sweep = _legs.AdvanceAllAsync(Ct);
        up.SetResult();
        (await go).Ok.ShouldBeTrue();
        await sweep;

        L("render").State.ShouldBe(LegState.Flying);
        _state.Cards(openOnly: true).Where(c => c.Kind == LegCommander.NextStepKind).ShouldBeEmpty();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task APlaneAlreadyTornDownStillLands()
    {
        var flight = await FlightWithTwoLegs();
        Git(Repo, "worktree", "remove", "--force", flight.Worktree);

        (await _flights.RunAsync(new CommandRequest { Verb = Verbs.Land, Target = Verbs.FlightTarget("TIA1"), Who = "tests" }, Ct)).Ok.ShouldBeTrue();

        _state.Flights().Single().State.ShouldBe(FlightState.Landed);
        Git(Repo, "branch", "--list", flight.Branch).ShouldContain(flight.Branch);
    }

    [Fact]
    public void ALegInAnOrgWithAUiChecklistIsToldToWorkByItAndShowACapture()
    {
        var root = Directory.CreateTempSubdirectory("pilot-org-").FullName;
        try
        {
            var repo = Directory.CreateDirectory(Path.Combine(root, "tianwen")).FullName;
            var flight = new FlightRow { Code = "TIA1", Repo = "tianwen", RepoPath = repo, Issue = 1, Branch = "flight/tia1", Worktree = Path.Combine(repo, "w"), Base = "main", State = FlightState.Flying, CreatedAt = DateTimeOffset.UnixEpoch };
            var leg = new LegRow { Flight = "TIA1", Name = "header", Order = 1, Goal = "g", DoneWhen = "d", State = LegState.Planned, Checklist = [new CheckItem { Text = "a" }] };

            // No checklist beside the clones: nothing said.
            Briefs.For(flight, leg, [leg], cli: "pilot").ShouldNotContain("UI checklist");

            var checklist = Path.Combine(Directory.CreateDirectory(Path.Combine(root, ".github", "docs")).FullName, "ui-changes.md");
            File.WriteAllText(checklist, "# UI changes\n");
            var brief = Briefs.For(flight, leg, [leg], cli: "pilot");
            brief.ShouldContain($"Read the UI checklist, {checklist}");
            brief.ShouldContain("`pilot artifact <path> <title>`");
            // The artifact is the capture's whole delivery: no PNG committed or pushed for the PR.
            brief.ShouldContain("The recorded artifact is the capture's whole delivery");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ANodeOnItsOwnSocketTellsItsWorkersCliWhichOne()
    {
        var flight = new FlightRow { Code = "TIA1", Repo = "tianwen", RepoPath = "/r", Issue = 1, Branch = "flight/tia1", Worktree = "/r/w", Base = "main", State = FlightState.Flying, CreatedAt = DateTimeOffset.UnixEpoch };
        var leg = new LegRow { Flight = "TIA1", Name = "parser", Order = 1, Goal = "g", DoneWhen = "d", State = LegState.Planned, Checklist = [new CheckItem { Text = "a" }] };

        Briefs.For(flight, leg, [leg], cli: @"C:\Program Files\pilot\pilot.exe", socket: @"D:\sockets\pilot.sock")
            .ShouldContain(@"`""C:\Program Files\pilot\pilot.exe"" --node-socket ""D:\sockets\pilot.sock"" check <step number>`");
        Briefs.For(flight, leg, [leg], cli: "pilot").ShouldContain("`pilot check <step number>`");
        // Claude Code refuses, in a -w session, a pilot run wrapped in a shell and a git in a loop: the brief says so up front.
        var brief = Briefs.For(flight, leg, [leg], cli: "pilot");
        brief.ShouldContain("never wrap it in `pwsh` or `bash -c`");
        brief.ShouldContain("`pilot check 1 && pilot check 2`");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AWorkersRowIsMeasuredAgainstItsLegsBudget()
    {
        await FlightWithTwoLegs();
        using var profile = new TempProfile();
        var agents = new FakeClaudeAgents { Json = AgentRows.List(AgentRows.Background(AgentRows.SessionB, "du1-tia1-parser", "working", pid: 4343, status: "busy")) };
        var tracker = new SessionTracker(_state, agents, profile.Options(), () => false, TimeProvider.System, NullLogger<SessionTracker>.Instance);

        await tracker.PollAsync(Ct);

        var row = _state.Sessions().Single();
        (row.Role, row.Flight, row.Leg, row.Budget).ShouldBe((SessionRole.Worker, "TIA1", "parser", (long?)4_000_000));
    }

    [Fact]
    public void AWorkerStartsInTheBackgroundInAutoModeWithItsModelAndEffort() =>
        ClaudeWorkerLauncher.Arguments(new WorkerStart("du1-tia1-parser", "/r/tianwen", "tia1", "brief", "sonnet", "high"))
            .ShouldBe(["--bg", "-w", "tia1", "-n", "du1-tia1-parser", "--permission-mode", "auto", "--strict-mcp-config", "--autocompact", "auto", "--model", "sonnet", "--effort", "high", "--settings", """{"remoteControlAtStartup":false}"""]);

    [Fact]
    public void TheWatchtowerStartsInItsOwnFolderWithRemoteControlOn() =>
        ClaudeWorkerLauncher.Arguments(new WorkerStart("du1-watchtower", "/data/watchtower", null, "brief", null, null, RemoteControl: true))
            .ShouldBe(["--bg", "--remote-control", "-n", "du1-watchtower", "--permission-mode", "auto", "--strict-mcp-config", "--autocompact", "auto"]);
}
