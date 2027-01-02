using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Threading.Channels;
using Node.Lib;
using Node.Lib.Processes;
using Pilot.Contracts;
using Pilot.Node.Sessions;

using DetachedGroupMembers = global::Node.Lib.Processes.DetachedGroupMembers;

namespace Pilot.Node.Flights;

/// <summary>
/// The node's jobs (<c>pilot run</c>): a long run handed over by a session, which then ends its turn and is woken with the
/// result, so no worker sits polling a test suite (v2's phase 2). A job is the node's own, as tianwen's are: it runs on the
/// node's lifetime, never a request's; it is on the stream like a flight; and only <c>cancel-job</c> or its timeout end it
/// early (the node stopping does not; <c>pause-job</c> freezes it without ending it). Its owner is told how it ended, a real turn for an idle worker, and a wake that fails rings.
/// </summary>
/// <remarks>
/// <para><b>The machine is shared.</b> Several flights hand jobs to one node, and a full test suite can take gigabytes, so
/// jobs do not all start at once: at most <see cref="MaxRunning"/> run together, and a second or later one starts only while
/// the machine has free what the same kind of command used before (<see cref="JobMemory"/>). The head of the queue with
/// nothing running starts whatever the memory, so the queue never waits for memory only its own jobs could free. The rest wait
/// in the order they came, from every flight alike, each saying where it stands and what it needs in its step; their owners
/// end their turns as for any job and are woken when it ends, so a wait costs them nothing.</para>
/// <para><b>What a job needs is measured.</b> The job's process tree is sampled every <see cref="TreeEvery"/>; the run's value is
/// the median of the samples (its peak is only shown), and the estimate for a kind of command (<see cref="JobKey"/>) is the median
/// of its last runs' values, falling back to the same target with other flags, the same verb in the repo, then 1 GB.</para>
/// <para><b>A job outlives the node.</b> Its process is detached and the node follows it by its files, so a restarted node
/// finds a job its predecessor left again: on start it checks each running row's pid and start time (a reused pid is not
/// the job). One still alive is followed again (log, step, exit file) with its timeout counted from its start; one that
/// ended while the node was down is ended from its exit file, and its owner told as for any job; one gone without an exit
/// file fails, saying so, rather than leave a worker waiting for a result that will never come. Waiting jobs stay waiting,
/// in their order.</para>
/// <para><b>Pause.</b> <c>pause-job</c> freezes the job's whole process tree (every process the node reads under it, and on Linux
/// the job's process group too, since a job is its own session) and the row records <see cref="JobRow.PausedAt"/>. The state
/// stays <see cref="JobState.Running"/>, so the job keeps its slot. The row is the truth, not anything in memory: a node
/// that finds a paused job again leaves it frozen and reads it paused, and resume, cancel and a timeout reach it by pid as for
/// any job. Its timeout does not run while it is paused (<see cref="JobRow.PausedFor"/> and the open span are added back), and
/// the idle check skips it. Cancel and a timeout thaw the tree before they kill it, so nothing is left frozen behind.</para>
/// </remarks>
public sealed partial class JobRunner(NodeState state, NodeOptions options, TimeProvider time) : BackgroundService
{
    public const string UntoldKind = "job-untold";

    /// <summary>The card of a kept job that ended with nobody following it (PIL653): <c>pilot job &lt;id&gt; follow</c> closes it.</summary>
    public const string KeptEndedKind = "job-kept-ended";

    /// <summary>The Ring card for a job whose owner was told twice and still did not act (#756).</summary>
    public const string UnansweredKind = "job-told-unanswered";

    /// <summary>How long an idle owner may sit without acting on a tell before it is told again, and again before it rings (#756).</summary>
    public TimeSpan RetellAfter { get; init; } = TimeSpan.FromMinutes(4);

    /// <summary>
    /// For a tell relayed into a session mid-turn: the first <c>LastResponseAt</c> seen after the tell, which is the end of the busy
    /// turn that was already running (it cannot have acted on the tell). Only a response later than it counts as acting. In memory:
    /// a node restart takes the next one seen, which errs towards a retell.
    /// </summary>
    private readonly ConcurrentDictionary<string, DateTimeOffset> _busyTurnEnd = new(StringComparer.Ordinal);

    /// <summary>
    /// Whether sessions take turns at all (PIL791). While an outage is open a tell is not sent (the row stays untold, and the sweep tells it
    /// once the outage has ended) and a retell neither goes nor rings; when it ends, every tell and retell that fell in its window is told
    /// once more as a redo. The node shares its one; null (a bare runner) holds nothing.
    /// </summary>
    public TurnOutage? Outage { get; set; }

    /// <summary>
    /// The clock that notices the time the machine slept (#1889): a job's timeout is pushed out by <see cref="JobRow.SleptFor"/> as by its paused time.
    /// A caller that decides on the time (<see cref="TimeLeft"/>, the CPU look, the long-job window) observes the same reading of the clock it decides
    /// with, so a sleep cannot fall between the two (#2158). Null (a bare runner) counts no sleep.
    /// </summary>
    public SleepClock? Sleep
    {
        get => _sleep;
        set
        {
            _sleep = value;
            // The credit is a read-modify-write of a job's row, so it is written under the lock the runner's own writes take.
            if (value is not null)
            {
                value.RowLock = _rowLock;
            }
        }
    }

    private SleepClock? _sleep;

    /// <summary>The node log's outcome for a tell that waits for sessions to take turns again.</summary>
    internal const string HeldOutcome = "held: sessions not taking turns";

    // By job: the outage (by its start) a held tell was logged for, so a sweep every few seconds says it once per outage, not every look.
    private readonly ConcurrentDictionary<string, DateTimeOffset> _heldLogged = new(StringComparer.Ordinal);

    // The windows of outages that have ended and whose tells are not redone yet (an outage that opens again first holds the redo back), and
    // the last window seen, so each ended outage is picked up once.
    private readonly List<(DateTimeOffset Since, DateTimeOffset Until)> _redoWindows = [];
    private (DateTimeOffset Since, DateTimeOffset Until)? _windowSeen;
    private readonly object _redoLock = new();

    /// <summary>The For-you card for a running job that has used next to no CPU while others queue behind it.</summary>
    public const string IdleKind = "job-idle";

    /// <summary>The For-you card for a job left paused (#2015).</summary>
    public const string PausedKind = "job-paused";

    /// <summary>How long a job stays paused before its card: a pause over a night, resumed in the morning, raises none.</summary>
    public static readonly TimeSpan PausedRingAfter = TimeSpan.FromHours(12);

    /// <summary>The outcome of a job-idle card the node closed because the queue emptied; <see cref="RepeatDetector"/> does not count such a card.</summary>
    public const string NothingWaitsOutcome = "nothing waits behind it now";

    /// <summary>The Ring card for a queued benchmark that has waited past <see cref="BenchQuietWait"/> for a quiet CPU or for a running kept job.</summary>
    public const string BenchBusyKind = "job-bench-busy";

    /// <summary>How long a queued benchmark waits for a quiet CPU before its owner is rung and told why the CPU is busy.</summary>
    public TimeSpan BenchQuietWait { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>How long every sample must be over <see cref="BenchQuietCpu"/> before a queued benchmark gives way to the jobs behind it (pilot #2136).</summary>
    public TimeSpan BenchYieldAfter { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary><see cref="BenchYieldAfter"/> for a benchmark that has been queued past <see cref="BenchQuietWait"/>.</summary>
    public TimeSpan BenchYieldAfterLongWait { get; set; } = TimeSpan.FromMinutes(5);

    // The two loads a benchmark gives way on, fed at the start of each dispatch (BenchYields).
    private readonly SustainedLoad _outsideLoad = new();
    private readonly SustainedLoad _idleLoad = new();

    // Whether a job has run since the last look (NoteJobRan), and when a look last found that one had: a sample from before it still holds the job.
    private bool _jobRan;
    private DateTimeOffset _idleSince;

    // The samples taken since then. The first is a delta over a span the ended job ran in, and its CPU no longer counts as pilot's.
    private int _idleSamples;

    // A benchmark queued before this has a count of jobs started ahead that begins here, not at its hand-over.
    private readonly DateTimeOffset _startedAt = time.GetUtcNow();

    /// <summary>The Ring card for a running job that has held its slot past <see cref="LongJobWindow"/> while a queued job that waited past the window is held by it (#895, #1919).</summary>
    public const string LongJobKind = "job-long";

    /// <summary>
    /// How long a running job (not a benchmark) may hold its slot, and how long a queued job it holds may wait (counted from its QueuedAt),
    /// before one Ring card offers to cancel the running job. Both must pass: a waiter that starts sooner raises nothing.
    /// </summary>
    public TimeSpan LongJobWindow { get; set; } = TimeSpan.FromMinutes(20);

    // Jobs a long-job card was raised for: once per job, across restarts (seeded from the stored cards at recovery, PIL1907).
    private readonly ConcurrentDictionary<string, byte> _longJobTold = new(StringComparer.Ordinal);

    // Each queued benchmark's wait: the jobs that started ahead of it, and when its owner was last told.
    private readonly ConcurrentDictionary<string, BenchWaitNote> _benchWaits = new(StringComparer.Ordinal);

    private sealed class BenchWaitNote
    {
        public DateTimeOffset? ToldAt { get; set; }

        /// <summary>How many of <see cref="Ahead"/> the last telling counted.</summary>
        public int ToldCount { get; set; }

        public List<string> Ahead { get; } = [];

        /// <summary>The count and the last three ids, as a sentence. <paramref name="since"/> says from when they are counted, when not from the hand-over.</summary>
        public string AheadWords(string since) => Ahead.Count switch
        {
            0 => $"No job has started ahead of it{since}.",
            1 => $"1 job started ahead of it{since}: {Ahead[0]}.",
            2 => $"2 jobs started ahead of it{since}: {Ahead[0]} and {Ahead[1]}.",
            3 => $"3 jobs started ahead of it{since}: {Ahead[0]}, {Ahead[1]} and {Ahead[2]}.",
            _ => $"{Ahead.Count} jobs started ahead of it{since}, the last three {Ahead[^3]}, {Ahead[^2]} and {Ahead[^1]}.",
        };
    }

    /// <summary>How long a job may run unless its owner said otherwise.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromHours(2);

    /// <summary>The longest a job may be given.</summary>
    public static readonly TimeSpan MaxTimeout = TimeSpan.FromHours(8);

    private const int TailLines = 20;

    /// <summary>How often a running job's log and exit file are looked at.</summary>
    public TimeSpan FollowEvery { get; set; } = TimeSpan.FromMilliseconds(250);

    /// <summary>The sleep a kept job's wrapper makes before it runs the line again (PIL653): 30 s, so a crash loop is slow and a restart holds while the node is down; a test sets it short.</summary>
    public TimeSpan KeptPause { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>How often a running kept job's wake file is read (PIL653); a test shortens it.</summary>
    public TimeSpan WakeEvery { get; set; } = KeptJob.WakeEvery;

    /// <summary>
    /// How long a fail-fast job runs on after its first failed test, at most, for that test's report (its error message, up to
    /// its stack trace) to reach the log: xunit's <c>[FAIL]</c> line comes before it, often by several lines. It stops as soon as
    /// the report is in.
    /// </summary>
    public TimeSpan FailFastGrace { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>Where a job's exit code is written when it ends: its log's path plus <c>.exit</c>.</summary>
    public static string ExitPathOf(string logPath) => logPath + ".exit";

    /// <summary>Says a job's end to its owner: <see cref="NodeCommands.RunAsync"/> with a <c>say</c>.</summary>
    public Func<CommandRequest, CancellationToken, Task<CommandResult>>? Say { get; set; }

    /// <summary>
    /// Marks a say as one this runner sends again itself, so a node that finds the session left stopped does not retry it too (PIL1543).
    /// Only the end tell is marked: its row stays untold, so the next node's sweep tells it again. The early and benchmark notices,
    /// the retell and the outage redo are not marked: no one sends them again (the redo's window is kept in memory only), so the
    /// next node resumes the session with their recorded text.
    /// </summary>
    public Func<CommandRequest, CommandRequest>? MarkRetried { get; set; }

    /// <summary>The session ledger, to tell a session that ended normally from one that was replaced; null where none is kept (#601).</summary>
    public Sessions.SessionLedger? Ledger { get; set; }

    /// <summary>
    /// Completes when the session tracker has made its first poll (<see cref="Sessions.SessionTracker.FirstPoll"/>), as
    /// <see cref="Watchtower.Ready"/> does; the node sets it, and null (a bare runner) tells at once. A node that has just started holds the
    /// session rows its journal restored, and only that poll says which of them are live: a tell that judged its owner (ended, gone,
    /// replaced) before it could mark a live worker's job told with no say (pilot #810).
    /// </summary>
    public Func<Task>? Ready { get; init; }

    /// <summary>How long the tells wait for <see cref="Ready"/> in all, before they judge from the rows there are, as the sessions route does after its first-poll budget.</summary>
    public TimeSpan ReadyBudget { get; init; } = TimeSpan.FromSeconds(10);

    // The one wait for Ready that every tell shares: a poll that never ends holds the tells for ReadyBudget in all, not for each.
    private Task? _firstPollSeen;

    private Task FirstPollSeen() => LazyInitializer.EnsureInitialized(ref _firstPollSeen, async () =>
    {
        try
        {
            await (Ready is { } ready ? ready() : Task.CompletedTask).WaitAsync(ReadyBudget, time, _stopping);
        }
        catch (TimeoutException)
        {
            // The rows there are, then: a first poll that does not end is not a reason to hold a job's end for ever.
        }
    });

    /// <summary>The node log: one line per tell with its outcome and the target session's state (#756).</summary>
    public TextWriter Log { get; init; } = TextWriter.Null;

    /// <summary>The most a job's artifacts may total before none is kept (<see cref="JobArtifact.ByteLimit"/>); a test sets a small one to see the row's note come from the runner (#1085).</summary>
    internal long ArtifactByteLimit { get; set; } = JobArtifact.ByteLimit;

    private void LogTell(JobRow job, string target, SessionRow? targetRow, string outcome)
    {
        try
        {
            Log.WriteLine($"{time.GetUtcNow():O} job tell {job.Id} owner={job.Owner} target={target} outcome={outcome} state={(targetRow is null ? "no row" : targetRow.State.ToString())}");
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
        }
    }

    // The target session's context size at each job's last tell or retell, in memory like _busyTurnEnd: a node restart forgets it, and
    // the sweep then takes the size it sees as the baseline, which errs towards a retell, never away from one (#1137).
    private readonly ConcurrentDictionary<string, long> _contextAtTell = new(StringComparer.Ordinal);

    /// <summary>
    /// When a session (by name) last sent the node a command of any verb, as the node sees it; null in a bare runner. A session that sent
    /// one after a job's tell has plainly carried on, whether or not it named the job (#1137). Set by the node.
    /// </summary>
    public Func<string, DateTimeOffset?>? LastCommandAt { get; set; }

    private void MarkTold(JobRow job, string way, bool whileWorking = false, long? contextTokens = null)
    {
        if (contextTokens is { } tokens)
        {
            _contextAtTell[job.Id] = tokens;
        }
        state.PutJob(job with { Told = true, ToldAt = time.GetUtcNow(), ToldWay = way, ToldWhileWorking = whileWorking ? true : null });
    }

    /// <summary>How often a running job's step (its last line) is put on the stream, so a long run shows it is alive without a delta per line.</summary>
    public TimeSpan StepEvery { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>How many jobs run at once; the rest wait their turn. Set live by <c>set node max-jobs</c>, then <see cref="Pump"/>.</summary>
    public int MaxRunning { get; set; } = 1;

    /// <summary>
    /// Whether a heavy job (a test run, a solution, test-project or folder build) waits while another heavy job runs on the machine,
    /// whatever <see cref="MaxRunning"/> allows (the owner, 2026-11-09). On for every node; a test of another queue rule turns it off.
    /// </summary>
    public bool OneHeavyAtATime { get; set; } = true;

    /// <summary>The most jobs of one repo that run at once (<see cref="NodeSettings.JobsPerRepoKey"/>); 0 for no limit. Live.</summary>
    public int JobsPerRepo { get; set; } = NodeSettings.JobsPerRepoDefault;

    /// <summary>
    /// Whether the next job starts when what its kind needs (memory and cores, from its past runs) fits what the running jobs leave of the
    /// machine, beside <see cref="MaxRunning"/> and <see cref="JobsPerRepo"/> as hard ceilings (PIL986). Off by default: a node runs on its fixed numbers.
    /// </summary>
    public bool AutoJobs { get; set; }

    /// <summary>
    /// Whether a second heavy job of a repo may run beside the first when both kinds have history (PIL986); the fit is judged as with
    /// <see cref="AutoJobs"/>. <see cref="JobsPerRepo"/> still caps the jobs of a repo. Off by default.
    /// </summary>
    public bool AutoJobsPerRepo { get; set; }

    private bool Auto => AutoJobs || AutoJobsPerRepo;

    /// <summary>What a kind with no history is taken to need when job-memory is 0: the 8 GB a whole test run was seen to take.</summary>
    public const long NoHistoryFloor = 8L << 30;

    /// <summary>The priority every job's process tree runs at, so builds and tests yield the CPU to other work (#629); Normal keeps the node's own.</summary>
    public JobPriority Priority { get; set; } = JobPriority.BelowNormal;

    /// <summary>
    /// The least free memory a second job waits for: what it needs is its kind's measured estimate (<see cref="JobMemory"/>), or this
    /// when that is less. A floor, never a cap: as a cap, a kind measured at 8 GB started beside another with 2 GB free, the overload
    /// the gate is for (review of #357). Set live by <c>set node job-memory</c>; 0 leaves the estimate alone.
    /// </summary>
    public long MinFreeMemory { get; set; }

    /// <summary>
    /// Below this much free memory, in bytes, one heavy job runs on the whole machine, not one per repo (#1396, <c>set node heavy-memory</c>):
    /// the per-repo rule let three repos' test runs share a machine already short of memory. 0 turns it off; memory that cannot be read
    /// (<see cref="FreeMemory"/> null) never holds anything. Live.
    /// </summary>
    public long HeavyMemoryFloor { get; set; }

    /// <summary>The memory, in bytes, the processes of a job's tree hold now; null when it cannot be read. Null reads each from <see cref="ProcessTable"/>; a test puts its own.</summary>
    public Func<JobProcessInfo[], long?>? MemorySample { get; init; }

    /// <summary>The machine's free memory in bytes, or null when it cannot be read (then memory holds nothing back).</summary>
    public Func<long?> FreeMemory { get; init; } = MachineMemory.Available;

    /// <summary>How often the queue looks again, for memory that has come free.</summary>
    public TimeSpan PumpEvery { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>How long a running job may use next to no CPU, with others queued behind it, before a card says so.</summary>
    public TimeSpan IdleWindow { get; init; } = TimeSpan.FromMinutes(15);

    /// <summary>The CPU time over <see cref="IdleWindow"/> below which a job counts as near-idle.</summary>
    public TimeSpan IdleCpu { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The CPU time a running job's process tree has used in all, or null when it cannot be read. Null reads it as
    /// <see cref="ProcessTreeCpu"/> does: from the job's group (<see cref="IJobLauncher.ReadGroup"/>), else by the walk of
    /// <see cref="CpuTable"/>; a test puts its own.
    /// </summary>
    public Func<string, TimeSpan?>? JobCpu { get; init; }

    /// <summary>The process table the CPU walk reads where a job has no group reading; null reads the OS's. A test puts its own.</summary>
    public Func<List<SystemProcess>, bool>? CpuTable { get; init; }

    /// <summary>The machine's CPU use now in percent, or null when it is not sampled: a check's saturation is counted from it. A test puts its own.</summary>
    public Func<double?>? MachineCpu { get; init; }

    /// <summary>The share of the machine's CPU (percent) that is not pilot's, or null when it is not read (then a queued benchmark holds the node as before). A test puts its own; by default the node's machine sample says. A queued benchmark gives way on it only once it has lasted (<see cref="BenchYieldAfter"/>), and with the machine sample less <see cref="MachineRow.ServingCpuPercent"/>.</summary>
    public Func<double?>? MachineOutsideCpu { get; init; }

    /// <summary>The machine CPU percent a benchmark (<see cref="JobKind.Bench"/>) needs at most to start: above it the machine is not quiet.</summary>
    public double BenchQuietCpu { get; set; } = 15;

    /// <summary>The share of the looks at a check that found the machine's CPU above <see cref="SaturatedAbove"/> percent, over which the machine counts as saturated.</summary>
    public const double SaturatedShare = 0.5;

    /// <summary>The machine CPU percent above which a look counts as saturated.</summary>
    public const double SaturatedAbove = 90;

    /// <summary>
    /// What starts a job's shell, finds it again after a restart and ends its tree: the real <see cref="DetachedShell"/> in the node;
    /// a test puts an in-memory one before its first job (#933).
    /// </summary>
    public IJobLauncher Launcher { get; set; } = RealJobLauncher.Instance;

    /// <summary>The OS's process table, as the node reads a job's tree and kills it: a test puts a fake one.</summary>
    public IProcessTable ProcessTable { get; init; } = OsProcessTable.Instance;

    /// <summary>How often a running job's process tree is looked at, so a process it starts is remembered and is found again if it outlives the wrapper.</summary>
    public TimeSpan TreeEvery { get; set; } = TimeSpan.FromSeconds(2);

    // The running jobs' processes, by pid and start time: the node follows a job by its files, and holds no pipe of it.
    private readonly ConcurrentDictionary<string, JobProcess> _running = new(StringComparer.Ordinal);
    // One idle stretch of a running job: when it began, the CPU read then and last, whether it raised a card, and whether the node
    // closed that card because nothing waited. A new stretch (CPU used, progress moved, a pause) is a new mark with both clear.
    private readonly record struct IdleMark(DateTimeOffset At, TimeSpan Cpu, TimeSpan Last, bool Raised = false, bool NothingWaited = false);

    // Where each running job's idle window began and the CPU it had used then. The dispatcher's alone.
    private readonly Dictionary<string, IdleMark> _cpuMarks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ProcessTreeCpu.Tally> _cpuTallies = new(StringComparer.Ordinal);
    // What each running job's tree has held; made once, from the process table the runner was given.
    private JobTree? _tree;
    private JobTree Tree => LazyInitializer.EnsureInitialized(ref _tree, () => new JobTree(ProcessTable, GroupMembersOf));
    // Wakes a watch that is between two looks, so a cancel is seen at once and not a look later.
    private readonly ConcurrentDictionary<string, TaskCompletionSource> _nudges = new(StringComparer.Ordinal);
    // Every job this node handed over, so a recovery knows which ones a previous node left behind.
    private readonly ConcurrentDictionary<string, byte> _mine = new(StringComparer.Ordinal);
    // The watches of the running jobs, so the node's stop waits for each to let go of its job without touching its row.
    private readonly ConcurrentDictionary<string, Task> _watches = new(StringComparer.Ordinal);
    // Rows whose end this node run has already tried to tell (or is telling): the sweep tries each once, so a refused tell rings once.
    private readonly ConcurrentDictionary<string, byte> _tried = new(StringComparer.Ordinal);
    // Rows whose tell threw and rang: a retry that throws again does not ring again.
    private readonly ConcurrentDictionary<string, byte> _rang = new(StringComparer.Ordinal);
    // What the dispatcher acts on, one at a time: a job handed over, a cancel of a waiting one, and "look again" (a job
    // ended, the timer for memory). No lock anywhere: everything that decides who runs happens on the dispatcher alone.
    private readonly Channel<Signal> _signals = Channel.CreateUnbounded<Signal>(new UnboundedChannelOptions { SingleReader = true });
    // The waiting jobs, in order. The dispatcher's alone: nothing else reads or writes it.
    private readonly List<JobRow> _queue = [];
    // Cancels that reached the dispatcher before their job did (Run puts the row, then hands the job over, and a cancel
    // can land between the two): the job is cancelled before its turn when it arrives. The dispatcher's alone.
    private readonly Dictionary<string, (string Who, string? Dropped)> _withdrawnEarly = new(StringComparer.Ordinal);
    // Adoptions that reached the dispatcher before their job did (the same race as a cancel): applied when the job arrives.
    private readonly Dictionary<string, Adopted> _adoptedEarly = new(StringComparer.Ordinal);
    // Read-modify-write of a running job's row (pause, resume, the step): one at a time, so none loses another's change.
    private readonly object _rowLock = new();
    // The checks a caller awaits (RunCheckAsync), by job id: completed when the job ends however it ends.
    private readonly ConcurrentDictionary<string, TaskCompletionSource<CheckRun>> _checkWaiters = new(StringComparer.Ordinal);
    // The benchmarks a caller awaits (QueueBench), by job id: completed with the ended row when the job ends however it ends.
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JobRow>> _benchWaiters = new(StringComparer.Ordinal);
    // The running checks' ContainedProcess holds (a kill-on-close job object on Windows): a node that crashes ends them, as a check never outlives its node.
    private readonly ConcurrentDictionary<string, ContainedProcess> _holds = new(StringComparer.Ordinal);
    // The share of looks at a running check at which the machine's CPU was above 90%, kept until its row ends.
    private readonly ConcurrentDictionary<string, double> _saturation = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _checkBasis = new(StringComparer.Ordinal);
    private const string TimeoutPrefix = "stopped after its timeout";
    private CancellationToken _stopping;
    // Completes once the startup recovery has run. ExecuteAsync runs in the background, so without it a caller sharing the
    // state cannot tell whether a Queued row it puts will be seen by that recovery and failed as orphaned.
    private readonly TaskCompletionSource _recovered = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes once the startup recovery has run: from then on, only rows already present were judged orphaned.</summary>
    internal Task Recovered => _recovered.Task;

    internal abstract record Signal;

    internal sealed record HandedOver(JobRow Job) : Signal;

    internal sealed record Withdrawn(string Id, string Who, string? Dropped = null) : Signal;

    /// <summary>A job re-owned by its owner's replacement (#777): the dispatcher's own copy takes the new owner, so its next write keeps it.</summary>
    internal sealed record Adopted(string Id, string? Owner, string? OwnerName, string? Flight, string? Leg) : Signal
    {
        public JobRow Apply(JobRow job) => job with { Owner = Owner, OwnerName = OwnerName, Flight = Flight, Leg = Leg };
    }

    internal sealed record LookAgain : Signal
    {
        public static readonly LookAgain Instance = new();
    }

    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        _stopping = stopping;
        Task? lost = null;
        try
        {
            lost = await RecoverCoreAsync(stopping);
        }
        finally
        {
            _recovered.TrySetResult();
        }
        // The Azure deletes of lost cloud benches run beside the dispatcher and the leg watch, which wait on Recovered: a slow or
        // failing delete holds neither (the rows end and their owners are told when it is done). LostCloud is what a test awaits.
        _lostCloud = lost;
        _ = TickAsync(stopping);
        try
        {
            await foreach (var signal in _signals.Reader.ReadAllAsync(stopping))
            {
                Dispatch(signal);
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
        }
    }

    /// <summary>Asks the dispatcher to look again every <see cref="PumpEvery"/>, for memory that has come free.</summary>
    private async Task TickAsync(CancellationToken stopping)
    {
        using var timer = new PeriodicTimer(PumpEvery, time);
        try
        {
            while (await timer.WaitForNextTickAsync(stopping))
            {
                try
                {
                    Pump();
                    Outage?.JudgeLimit(state.Sessions(), time.GetUtcNow());
                    await TellUntoldAsync(null, stopping);
                    await RetellSilentAsync(stopping);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !stopping.IsCancellationRequested)
                {
                    // The next tick looks again.
                    Log.WriteLine($"jobs: one tick failed, looking again: {ex.Message}");
                }
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
        }
    }

    /// <summary>
    /// Tells every ended, owned, untold row that is not a check and that no live watch of this node holds, once per row per
    /// node run (a refused or failing tell has rung once and is not tried again). <paramref name="owners"/> limits it to
    /// those owners' jobs. Returns whether any row was told.
    /// </summary>
    internal async Task<bool> TellUntoldAsync(IReadOnlyCollection<string>? owners, CancellationToken cancellationToken)
    {
        if (Say is null)
        {
            return false;
        }
        // An outage that has ended since the last look: what fell in it is told once more, before the rows it held are told for the first time.
        var told = owners is null && await RedoToldInOutageAsync(cancellationToken);
        foreach (var row in state.Jobs().Where(j => j is { EndedAt: not null, Owner: not null, Told: false } && j.Kind != JobKind.Check).ToList())
        {
            if (row.Owner is not { } rowOwner)
            {
                continue;
            }
            if (owners is not null && !owners.Contains(rowOwner) || _watches.ContainsKey(row.Id) || _mirrorEnding.ContainsKey(row.Id) || !_tried.TryAdd(row.Id, 0))
            {
                continue;
            }
            // A mirror row whose tell did not go when its end was put (an outage) is told with the lines read then.
            await TellAsync(row, cancellationToken, _mirrorLast.TryGetValue(row.Id, out var mirrorLast) ? mirrorLast : null);
            if (state.Jobs().FirstOrDefault(j => j.Id == row.Id) is { Told: true })
            {
                told = true;
                _mirrorLast.TryRemove(row.Id, out _);
            }
        }
        return told;
    }

    /// <summary>
    /// A told, non-check row whose owner (or its replacement) sits idle and has not acted on the tell for <see cref="RetellAfter"/> is
    /// told once more, with a lead saying it is a repeat; a further <see cref="RetellAfter"/> of silence rings once. "Acted" is a turn
    /// after the tell: <see cref="SessionRow.LastResponseAt"/> later than <see cref="JobRow.ToldAt"/>, a context that grew since the tell, or a
    /// command the session sent since (#1137). Only a job something still waits on (<see cref="WhatWaits"/>) is retold, or a failed one of a
    /// worker, reviewer or fixer. A tell relayed into a session that
    /// was mid-turn is only acted on by a turn after that busy turn, whose end is the first response seen after the tell (the node holds
    /// no per-line transcript here). Owners that ended for good are not retold. Returns whether any row was retold (#756).
    /// </summary>
    internal async Task<bool> RetellSilentAsync(CancellationToken cancellationToken)
    {
        if (Say is null)
        {
            return false;
        }
        // A tell that fell in an outage that has ended is redone first, and its retell starts from the redo; while an outage is open a session
        // cannot act on any tell, so a silent owner is neither told again nor rung for.
        // One read for the limit and the sweep here: the sweep below reuses it unless a redo said something (its say can resume a session).
        // Each read copies and sorts every session under the state lock, a tick cost (told jobs) x (sessions) and a quarter of a core
        // (4,378 x 2,532, DE1, 2026-11-26). A tick reads twice in all: once in TickAsync to judge the limit before TellUntoldAsync, once
        // here, and again only after a redo or a retell.
        var sessions = state.Sessions();
        Outage?.JudgeLimit(sessions, time.GetUtcNow());
        var retold = await RedoToldInOutageAsync(cancellationToken);
        if (Outage is { IsOpen: true } && !(Outage.LimitUntil is { } resetAt && resetAt <= time.GetUtcNow()))
        {
            return retold;
        }
        var now = time.GetUtcNow();
        if (retold)
        {
            sessions = state.Sessions();
        }
        var index = new SessionIndex(sessions);
        var allJobs = state.Jobs();
        var told = allJobs.Where(j => j is { Owner: not null, Told: true, ToldAt: not null, EndedAt: not null, RetellRung: null } && j.Kind != JobKind.Check).ToList();
        var handOvers = told.Count == 0 ? null : new HandOvers(allJobs);
        // Rows told owner-ended or gone are settled: not visited, their baselines forgotten once. A mark goes with its job row, or once it is rung.
        var candidates = new List<JobRow>(told.Count);
        var open = new HashSet<string>(StringComparer.Ordinal);
        foreach (var j in told)
        {
            if (j.ToldWay is "owner-ended" or "gone")
            {
                if (_tellForgotten.TryAdd(j.Id, 0))
                {
                    ForgetTell(j.Id);
                }
                continue;
            }
            open.Add(j.Id);
            candidates.Add(j);
        }
        var toldIds = told.Select(j => j.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var id in _settledOwner.Keys.Where(id => !open.Contains(id)).ToList())
        {
            _settledOwner.TryRemove(id, out _);
        }
        foreach (var id in _tellForgotten.Keys.Where(id => !toldIds.Contains(id)).ToList())
        {
            _tellForgotten.TryRemove(id, out _);
        }
        foreach (var row in candidates)
        {
            if (row is not { Owner: { } rowOwner, ToldAt: { } rowTold, EndedAt: { } rowEnded })
            {
                continue;
            }
            if (_settledOwner.TryGetValue(row.Id, out var settledOn))
            {
                // Settled: its owner ended for good with nothing replacing it. Skipped while the owner's row is the very instance it was
                // judged on (rows are records the state replaces on change) and no live session of its name and role started since; a later
                // live replacement is still retold to, as before, because the row is then judged afresh below.
                if (ReferenceEquals(index.OwnerRow(rowOwner), settledOn) && !index.HasLiveReplacement(settledOn))
                {
                    continue;
                }
                _settledOwner.TryRemove(row.Id, out _);
            }
            var ownerRow = index.OwnerRow(rowOwner);
            if (ownerRow is null)
            {
                continue;
            }
            var replacement = Sessions.SessionMessenger.ReplacedBy(ownerRow, index.CandidatesOf(ownerRow));
            if (replacement is null && OwnerEnded(ownerRow, row))
            {
                ForgetTell(row.Id);
                _settledOwner[row.Id] = ownerRow;
                continue;
            }
            // The wake target once, from the rows already read: inside the lambda it ran for every row compared, each run copying every
            // session under the state lock, so a tick cost (told jobs) x (sessions)^2 and held one core and the lock flat out (DE1, 2026-11-25).
            var wakeId = index.WakeTarget(rowOwner);
            var target = replacement ?? index.ById(wakeId) ?? ownerRow;
            if (handOvers?.SupersededBy(row, target.Id) is { } later)
            {
                // A later job of the same command and cwd was handed over after this tell: the worker moved on, so the tell is settled
                // with no retell and no card (#1415). RetellRung is the mark of a row settled without one.
                state.PutJob(row with { RetellRung = true });
                ForgetTell(row.Id);
                LogTell(row, target.Id, target, $"settled: superseded by {later}");
                continue;
            }
            if (target.State != SessionState.Idle)
            {
                continue;
            }
            // A session stopped on a usage or spend limit cannot act: no retell and no ring until its reset. Read from the stored row, so it
            // holds right after a node restart, before an outage is judged again (#1416). No evidence-end argument: TurnOutage.Look moves
            // the login-change cut to the same instant whenever evidence ends a limit, so the login cut already drops every row the
            // evidence cut would (LegWatch keeps passing it to FromRows, and AccountLimitTests pins the parameter itself).
            var loginChanged = Outage?.LoginChangedAt;
            var account = state.Usage()?.Account?.Email;
            if (AccountLimit.ResetOf(target, now, loginChanged, account) is not null)
            {
                continue;
            }
            var limitReset = AccountLimit.StoppedUntil(target, loginChanged, account);
            var waits = WhatWaits(row, ownerRow);
            if (waits is null && row.RetoldAt is null && !FailedOfLeggedOwner(row, ownerRow))
            {
                // Nothing the node knows waits on this job (an ad hoc session's, or a leg that ended) and it did not fail: the first tell
                // stands, no repeat. A cancelled job is told once like a succeeded one; only a failure of a worker, reviewer or fixer is
                // retold after what waited on it ended.
                continue;
            }
            var lastTold = row.RetoldAt ?? rowTold;
            var silentSince = lastTold;
            if (row.RetoldAt is null && row.ToldWhileWorking == true)
            {
                if (target.LastResponseAt is not { } responded || responded <= lastTold)
                {
                    continue;
                }
                if (_busyTurnEnd.TryAdd(row.Id, responded))
                {
                    // The busy turn's own growth is not an act on the tell: the baseline is the context as that turn ended.
                    _contextAtTell[row.Id] = target.ContextTokens;
                }
                silentSince = _busyTurnEnd[row.Id];
            }
            if (target.LastResponseAt is { } last && last > silentSince)
            {
                continue;
            }
            // A session that took turns without a response the node saw (an interactive or ad hoc one) shows it by a context that grew
            // since the tell, or by any command it sent since (#1137).
            // A compaction shrinks the context below the baseline: the baseline drops with it, so growth after it is seen (#1147).
            if (_contextAtTell.TryGetValue(row.Id, out var baseline) && target.ContextTokens < baseline)
            {
                _contextAtTell[row.Id] = target.ContextTokens;
            }
            if (target.ContextTokens > _contextAtTell.GetOrAdd(row.Id, target.ContextTokens)
                || LastCommandAt?.Invoke(target.Name) is { } commanded && commanded > silentSince)
            {
                continue;
            }
            // The clock starts again at the latest of the tell, the limit's reset and the end of the last outage window: before it the session
            // could not act, so the acts above are judged from the tell, and only the time to wait moves (#1415).
            var clockFrom = silentSince;
            if (limitReset is { } limitResetAt && limitResetAt > clockFrom)
            {
                clockFrom = limitResetAt;
            }
            if (Outage?.LastWindow is { } window && window.Until > clockFrom)
            {
                clockFrom = window.Until;
            }
            if (now - clockFrom < RetellAfter)
            {
                continue;
            }
            // A retell the limit answered (the target's limit resets after it) did not land: it is retold once more rather than rung.
            var retellLanded = row.RetoldAt is { } retoldStamp && !(limitReset is { } spentInto && spentInto > retoldStamp);
            if (retellLanded)
            {
                state.PutJob(row with { RetellRung = true });
                // Rung or settled, the row is not looked at again: its baselines go with it (#1147: they were kept for the node's life).
                ForgetTell(row.Id);
                if (OfLandedFlight(row) || (row.State != JobState.Failed && WhatWaits(row, ownerRow) is null))
                {
                    // A succeeded or cancelled job whose leg has finished waits on nothing: no card, and the row is not looked at again.
                    continue;
                }
                state.RaiseCard(CardBin.Ring, UnansweredKind, Verbs.JobTarget(row.Id),
                    $"{row.Id} ended and {row.OwnerName ?? row.Owner} was told twice but has not acted",
                    $"told {row.ToldAt:HH:mm:ss} ({row.ToldWay}) and again {row.RetoldAt:HH:mm:ss} ({row.RetoldWay}); its session ({target.Id}) is idle and has not answered either");
                continue;
            }
            var how = HowOf(row);
            var lead = waits is null ? "" : $" and {waits}";
            var text = $"Repeat: you were told this {Took(now - rowTold)} ago and have not acted on it{lead}. Your job {row.Id} (`{ScriptText.CutLine(row.Command)}`, in {row.Cwd}) {how}, after {row.RanWords(rowEnded)}. {JobLog.ReadWith(row, "the whole output")}. Carry on from here.";
            string way;
            try
            {
                var said = await Say(new CommandRequest { Verb = Verbs.Say, Target = Verbs.SessionTarget(target.Id), Args = [text], Who = LegWatch.Who }, cancellationToken);
                way = said.Ok ? said.Way ?? SayWays.Relayed : $"refused: {LegCommander.OneLine(said.Error ?? "no reason given")}";
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return retold;
            }
            catch (Exception ex)
            {
                way = $"failed: {ex.GetType().Name}: {ex.Message}";
            }
            LogTell(row, target.Id, target, $"retell {way}");
            // Marked either way, once per row: a refused retell does not go round again, and its silence still rings above.
            _contextAtTell[row.Id] = target.ContextTokens;
            state.PutJob(row with { RetoldAt = now, RetoldWay = way });
            retold = true;
            sessions = state.Sessions();
            index = new SessionIndex(sessions);
        }
        return retold;
    }

    /// <summary>
    /// What still waits on a job's ending, as a short phrase for the retell, or null when nothing the node knows does: a worker's job
    /// whose leg is still flying, a reviewer's job while its PR review is open, a fixer's while its fix round is open. An ad hoc,
    /// planner, leg validator or watchtower session (told once, as the issue lists only the three above), and a leg that is done, failed or gone, wait on nothing (#1137).
    /// </summary>
    // A failure needs its session to act whoever it is (#1147, the owner's call): a planner's (and a leg validator's, which a planner runs)
    // and a designer's are retold too. The watchtower and an ad hoc session are told once: they are the person's.
    private static bool FailedOfLeggedOwner(JobRow row, SessionRow owner) =>
        row.State == JobState.Failed && owner.Role is SessionRole.Worker or SessionRole.Reviewer or SessionRole.Fixer or SessionRole.Planner or SessionRole.Designer;

    /// <summary>
    /// The latest hand-over of each (owner, command, cwd), built once per sweep from the job rows, so asking whether a told row was
    /// superseded costs a lookup, not a scan of every job (#1415, #1365).
    /// </summary>
    private sealed class HandOvers
    {
        private readonly Dictionary<(string Owner, string Command), List<(string Cwd, DateTimeOffset At, string Id)>> _by = [];

        public HandOvers(IEnumerable<JobRow> jobs)
        {
            foreach (var j in jobs)
            {
                if (j.Owner is null)
                {
                    continue;
                }
                var at = j.QueuedAt ?? j.StartedAt;
                if (!_by.TryGetValue((j.Owner, j.Command), out var list))
                {
                    _by[(j.Owner, j.Command)] = list = [];
                }
                var i = list.FindIndex(e => FlightCommander.SamePath(e.Cwd, j.Cwd));
                if (i < 0)
                {
                    list.Add((j.Cwd, at, j.Id));
                }
                else if (at > list[i].At)
                {
                    list[i] = (list[i].Cwd, at, j.Id);
                }
            }
        }

        /// <summary>The id of a later job of the same owner (or the session the retell goes to), command and cwd, handed over after the row was told; null if none.</summary>
        public string? SupersededBy(JobRow row, string? targetId)
        {
            if (row.ToldAt is not { } toldAt || row.Owner is not { } rowOwner)
            {
                return null;
            }
            foreach (var owner in targetId is not null && !string.Equals(targetId, rowOwner, StringComparison.Ordinal) ? new[] { rowOwner, targetId } : [rowOwner])
            {
                if (_by.TryGetValue((owner, row.Command), out var list)
                    && list.FindIndex(e => FlightCommander.SamePath(e.Cwd, row.Cwd)) is var i and >= 0
                    && list[i].At > toldAt && list[i].Id != row.Id)
                {
                    return list[i].Id;
                }
            }
            return null;
        }
    }

    /// <summary>Drops a job's retell baselines (<see cref="_contextAtTell"/>, <see cref="_busyTurnEnd"/>) once the sweep no longer looks at it.</summary>
    private void ForgetTell(string id)
    {
        _contextAtTell.TryRemove(id, out _);
        _busyTurnEnd.TryRemove(id, out _);
    }

    /// <summary>How many jobs have retell baselines kept: what a test reads to see they are pruned.</summary>
    internal int TellBaselines => _contextAtTell.Count + _busyTurnEnd.Count;

    /// <summary>Sets a job's context baseline as a tell does: what a test uses to see a settled row's baselines are dropped once, not every sweep.</summary>
    internal void KeepTellBaseline(string id, long tokens) => _contextAtTell[id] = tokens;

    // A job of a flight that has landed gets no For-you or Ring card: the landing closed its cards and nothing is left to act on (pilot #1270).
    private bool OfLandedFlight(JobRow row) =>
        row.Flight is { } code && state.Flights().Any(f => f.Code == code && f.State == FlightState.Landed);

    private string? WhatWaits(JobRow row, SessionRow owner)
    {
        switch (owner.Role)
        {
            case SessionRole.Worker:
                var flight = row.Flight ?? owner.Flight;
                var leg = row.Leg ?? owner.Leg;
                if (flight is null || leg is null || state.Flights().All(f => f.Code != flight))
                {
                    return null;
                }
                return state.Legs(flight).Any(l => l.Name == leg && l.State == LegState.Flying)
                    ? $"leg {flight}/{leg} is still flying and this job was started by its worker"
                    : null;
            case SessionRole.Reviewer:
                if (state.PrReviews().FirstOrDefault(r => r.State == PrReviewState.Reviewing && string.Equals(r.Reviewer, owner.Name, StringComparison.Ordinal)) is { } open)
                {
                    return $"the review of {open.Repo}#{open.Number} is still open and this job was started by its reviewer";
                }
                return state.Flights().FirstOrDefault(f => f.Review is { State: ReviewState.Reviewing } r && string.Equals(r.Reviewer, owner.Name, StringComparison.Ordinal)) is { } reviewed
                    ? $"the review of flight {reviewed.Code} is still open and this job was started by its reviewer"
                    : null;
            default:
                return state.PrReviews().FirstOrDefault(r => r.State != PrReviewState.Closed && r.Fixer is not null && string.Equals(r.Fixer, owner.Name, StringComparison.Ordinal)) is { } fixing
                    ? $"the fix round of {fixing.Repo}#{fixing.Number} is still open and this job was started by its fixer"
                    : null;
        }
    }

    /// <summary>
    /// Once an outage (<see cref="Outage"/>) has ended, tells once more every row whose tell (<see cref="JobRow.ToldAt"/>) or retell
    /// (<see cref="JobRow.RetoldAt"/>) fell inside its window: a session that was not taking turns never acted on it. The redo leads with
    /// that, is stamped as the row's tell, and clears <see cref="JobRow.RetoldAt"/> and <see cref="JobRow.RetellRung"/> (and the ring
    /// they raised), so the retell ladder starts from the redo. A row told outside the window, or to nobody (its owner ended), is left
    /// alone. Held back while another outage is open, then done. Returns whether any row was told again (PIL791).
    /// </summary>
    internal async Task<bool> RedoToldInOutageAsync(CancellationToken cancellationToken)
    {
        if (Outage is not { } outage || Say is null)
        {
            return false;
        }
        (DateTimeOffset Since, DateTimeOffset Until)[] windows;
        lock (_redoLock)
        {
            if (outage.LastWindow is { } ended && ended != _windowSeen)
            {
                _windowSeen = ended;
                _redoWindows.Add(ended);
            }
            if (_redoWindows.Count == 0 || outage.IsOpen)
            {
                return false;
            }
            windows = [.. _redoWindows];
            _redoWindows.Clear();
        }
        var redone = false;
        var allJobs = state.Jobs();
        var handOvers = new HandOvers(allJobs);
        foreach (var row in allJobs.Where(j => j is { Owner: not null, Told: true, ToldAt: not null, EndedAt: not null } && j.Kind != JobKind.Check).ToList())
        {
            if (row is not { Owner: { } rowOwner, ToldAt: { } rowTold, EndedAt: { } rowEnded })
            {
                continue;
            }
            // Half-open: a tell stamped at the very moment the outage ended was sent after it, and is not one to redo.
            if (row.ToldWay is "owner-ended" or "gone"
                || !windows.Any(w => InWindow(rowTold, w) || row.RetoldAt is { } retoldAt && InWindow(retoldAt, w)))
            {
                continue;
            }
            var sessions = state.Sessions();
            var ownerRow = OwnerRow(rowOwner, sessions);
            if (ownerRow is null)
            {
                continue;
            }
            var candidates = ownerRow.Role == SessionRole.Worker ? sessions.Where(s => s.Flight == ownerRow.Flight && s.Leg == ownerRow.Leg).ToArray() : sessions;
            var replacement = Sessions.SessionMessenger.ReplacedBy(ownerRow, candidates, state.CurrentWatchtower);
            if (replacement is null && EndedForJobs(ownerRow))
            {
                continue;
            }
            // The wake target once, from the rows already read: inside the lambda it ran for every row compared, each run copying every
            // session under the state lock, so a tick cost (told jobs) x (sessions)^2 and held one core and the lock flat out (DE1, 2026-11-25).
            var wakeId = WakeTarget(rowOwner, sessions);
            var target = replacement ?? sessions.FirstOrDefault(s => s.Id == wakeId) ?? ownerRow;
            if (handOvers.SupersededBy(row, target.Id) is not null)
            {
                // Superseded by a later job of the same command and cwd: settled by the retell sweep, not told again (#1415).
                continue;
            }
            var window = windows.First(w => InWindow(rowTold, w) || row.RetoldAt is { } at && InWindow(at, w));
            var how = HowOf(row);
            var predecessor = replacement is null ? "" : $"Your predecessor {ownerRow.Name} ({ownerRow.Id}), the session you replaced, started this job; its result is passed on to you.\n";
            var text = $"{predecessor}Redo: sessions were not taking turns from {window.Since.ToLocalTime():HH:mm} to {window.Until.ToLocalTime():HH:mm}, so the earlier tell of this probably never reached you. "
                + $"Your job {row.Id} (`{ScriptText.CutLine(row.Command)}`, in {row.Cwd}) {how}, after {row.RanWords(rowEnded)}. {JobLog.ReadWith(row, "the whole output")}. Carry on from here.";
            string way;
            try
            {
                var said = await Say(new CommandRequest { Verb = Verbs.Say, Target = Verbs.SessionTarget(target.Id), Args = [text], Who = LegWatch.Who }, cancellationToken);
                way = said.Ok ? said.Way ?? SayWays.Relayed : $"refused: {LegCommander.OneLine(said.Error ?? "no reason given")}";
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return redone;
            }
            catch (Exception ex)
            {
                way = $"failed: {ex.GetType().Name}: {ex.Message}";
            }
            LogTell(row, target.Id, target, $"redo {way}");
            // Marked either way, once per outage: a refused redo does not go round again, and the retell ladder takes the row from here.
            _busyTurnEnd.TryRemove(row.Id, out _);
            _contextAtTell[row.Id] = target.ContextTokens;
            state.PutJob(row with
            {
                ToldAt = time.GetUtcNow(), ToldWay = way, ToldWhileWorking = target.State == SessionState.Working ? true : null,
                RetoldAt = null, RetoldWay = null, RetellRung = null,
            });
            state.CloseCardsAbout(Verbs.JobTarget(row.Id), "its tells fell in an outage and were redone", UnansweredKind);
            redone = true;
        }
        return redone;
    }

    private static bool InWindow(DateTimeOffset at, (DateTimeOffset Since, DateTimeOffset Until) window) => at >= window.Since && at < window.Until;

    /// <summary>One owner set's untold ended jobs, told now (for an idle check); whether any was told.</summary>
    internal Task<bool> TellUntoldOf(IReadOnlyCollection<string> owners, CancellationToken cancellationToken = default) =>
        TellUntoldAsync(owners, cancellationToken);

    /// <summary>
    /// Takes up the jobs a previous node left: a running one still alive is followed again, one that ended while no node was
    /// up is ended from its exit file (failed when it left none), and a waiting one goes back on the queue in its order.
    /// </summary>
    public async Task RecoverAsync(CancellationToken cancellationToken)
    {
        await (await RecoverCoreAsync(cancellationToken));
    }

    /// <summary>The queued jobs recovery has handed to the dispatcher so far (a test seam, PIL762).</summary>
    internal int HandedOverWaiting => _recoveryHandedOver;

    private int _recoveryHandedOver;

    private Task? _lostCloud;

    /// <summary>The Azure deletes of the cloud benches a lost node left Running, which run beside the dispatcher after <see cref="Recovered"/> (#984); done when there were none.</summary>
    internal Task LostCloud => _lostCloud ?? Task.CompletedTask;

    /// <summary>Recovery with the lost cloud benches' Azure deletes started, not awaited: the returned task ends them and tells their owners.</summary>
    private async Task<Task> RecoverCoreAsync(CancellationToken cancellationToken)
    {
        var left = state.LocalJobs().Where(j => j.State is JobState.Running or JobState.Queued && !_mine.ContainsKey(j.Id)).ToList();
        // The jobs that ended while no node ran, told once every other job is back in its place: a tell waits for the tracker's
        // first poll (see TellAsync), and no live job's follow or queued job's turn waits behind it.
        var toTell = new List<(JobRow Ended, string[] Last)>();
        var lostCloud = new List<JobRow>();
        // A running check is followed like a running job: the stop released its ContainedProcess hold, so it outlived the node, and the
        // finish that comes back waits on it by id (RunCheckAsync). One with no pid or start time cannot be found again, so it is ended.
        // A queued one has not started, so it stays queued, in its place with the other carried jobs (below) (pilot #737).
        foreach (var check in left.Where(j => j.Kind == JobKind.Check && j.State == JobState.Running && j is not { Pid: not null, ProcessStartedAt: not null }).ToList())
        {
            left.Remove(check);
            _mine[check.Id] = 0;
            EndOrphanedCheck(check);
        }
        // The running ones first, so every one still alive holds its slot in _running before a queued one reaches the dispatcher:
        // handed over first, a carried queued check could start beside a carried running build in the same plane while the
        // dispatcher saw the slot free, which is the MSB3021 case MaxRunning is there to prevent (pilot #737).
        foreach (var job in left.Where(j => j.State == JobState.Running))
        {
            _mine[job.Id] = 0;
            if (job is { Kind: JobKind.Bench, Pid: null, BenchVm.Size: not null })
            {
                // A bench that ran on a VM has no process to find; what it left in Azure is deleted from here.
                lostCloud.Add(job);
                continue;
            }
            if (RecoverRunning(job) is { } gone)
            {
                toTell.Add(gone);
            }
        }
        // PIL1907: the jobs a long-job card was raised for, read back from the stored cards, so this node rings no second one for the
        // same job and closes an open one when its job ends or nothing waits. An open card is told whatever its job is doing (one that
        // ended while no node ran must still close at the first look); a closed one only while its job runs, so the first look does not
        // walk the whole card history.
        foreach (var card in state.Cards().Where(c => c.Kind == LongJobKind && c.Subject.StartsWith(Verbs.JobTargetPrefix, StringComparison.Ordinal)))
        {
            var id = card.Subject[Verbs.JobTargetPrefix.Length..];
            if (card.State == CardState.Open || _running.ContainsKey(id))
            {
                _longJobTold.TryAdd(id, 0);
            }
        }
        // Back on the queue through the dispatcher, which owns it, in the order they were handed over.
        foreach (var job in left.Where(j => j.State == JobState.Queued).OrderBy(j => j.QueuedAt ?? j.StartedAt).ThenBy(j => j.Id, StringComparer.Ordinal))
        {
            _mine[job.Id] = 0;
            _signals.Writer.TryWrite(new HandedOver(job));
            Interlocked.Increment(ref _recoveryHandedOver);
        }
        foreach (var (ended, last) in toTell)
        {
            await TellAsync(ended, cancellationToken, last);
        }
        return Task.Run(async () =>
        {
            foreach (var job in lostCloud)
            {
                // One row's fault does not stop the rest (they would stay Running with no line said); a node stopping leaves the rest
                // Running, which the next start takes up again (#984).
                try
                {
                    var ended = await EndLostCloudBenchAsync(job, cancellationToken);
                    if (ended is not null)
                    {
                        await TellAsync(ended, cancellationToken, []);
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    await Log.WriteLineAsync($"jobs: the lost cloud bench {job.Id} could not be ended: {ex.Message.Split('\n')[0].Trim()}; it stays Running and the next start tries again");
                }
            }
        }, CancellationToken.None);
    }

    private const string OrphanedCheckError = "the node restarted and nothing waits for this check any more, so it was ended";

    private void EndOrphanedCheck(JobRow check, string error = OrphanedCheckError)
    {
        if (check is { State: JobState.Running, Pid: { } pid, ProcessStartedAt: { } startedAt })
        {
            var process = Launcher.Attach(pid, startedAt);
            // Only a live process of that pid and start time is touched: its group first (the job object, or the systemd scope), then the wrapper's tree.
            if (process.IsAlive())
            {
                Launcher.TerminateJob(check.Id, check.LogPath, pid);
                process.Kill();
            }
        }
        Launcher.DeleteScripts(check.ScriptPath);
        var ended = Unpaused(check, time.GetUtcNow()) with
        {
            State = JobState.Failed,
            Error = error,
            EndedAt = time.GetUtcNow(),
        };
        state.PutJob(ended);
        // A finish that attached to the row before this ran is told, not left waiting (nothing is kept for a later one).
        if (_checkWaiters.TryRemove(ended.Id, out var waiter))
        {
            waiter.TrySetResult(ResultOf(ended, null, 0, null));
        }
    }

    /// <summary>Takes up a job a previous node left running; one that ended while no node ran is ended here and returned, for its owner to be told.</summary>
    private (JobRow Ended, string[] Last)? RecoverRunning(JobRow job)
    {
        var exitPath = job.ExitPath ?? ExitPathOf(job.LogPath);
        // A pid alone proves nothing: a process that took it since has another start time.
        var process = job is { Pid: { } pid, ProcessStartedAt: { } startedAt } ? Launcher.Attach(pid, startedAt) : null;
        // What a kept job's wrapper restarted while no node looked is in its log: the count is read again, as the watch would have read it.
        if (job.Kept is { } keptBefore && RestartsInLog(job.LogPath) is > 0 and var restarted && (keptBefore.Restarts ?? 0) < restarted)
        {
            job = job with { Kept = keptBefore with { Restarts = restarted }, Step = keptBefore.MaxRestarts is { } of ? $"restart {restarted} of {of}" : job.Step };
            state.PutJob(job);
        }
        if (process is not null && process.IsAlive())
        {
            _running[job.Id] = process;
            NoteJobRan();
            if (job is { Pid: { } wrapperPid, ProcessStartedAt: { } wrapperStartedAt })
            {
                Launcher.KeepStarter(wrapperPid, wrapperStartedAt);
            }
            if (job.Kind == JobKind.Check && job.Pid is { } checkPid && !OperatingSystem.IsLinux())
            {
                // Not on Linux: Contain cannot set PR_SET_PDEATHSIG on a running process, and Background would add the idle I/O class to a wrapper that Node.Lib's DetachedProcess already niced (for Idle it also sets the idle I/O class, ionice -c3). On macOS Idle is applied to the running wrapper (Node.Lib's SetNice and taskpolicy steps act on its main thread only, by its own report), which is what LimitsFor asks. A crash of this node must end it again, as for a check it started: the wrapper is held where it can still be
                // assigned (it sits in its own job, and nesting is allowed from Windows 8); else it is only followed. The hold covers
                // the wrapper and what it starts from now on. Children it started before the re-hold (a test host already running)
                // stay only in the first node's job, which the graceful stop let go, so a crash of this node leaves those alive.
                try
                {
                    // Contain takes the Process over and disposes it, so it is one of its own, never the launcher's.
                    var contained = ContainedProcess.Contain(System.Diagnostics.Process.GetProcessById(checkPid), ProcessContainment.LimitsFor(Priority));
                    ProcessContainment.Log(Log, $"recovered check {job.Id}", contained.Report);
                    _holds[job.Id] = contained;
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or PlatformNotSupportedException)
                {
                    // Gone since the look: the watch finds it so.
                }
            }
            _watches[job.Id] = Task.Run(() => WatchAsync(job, process, fromEnd: true), CancellationToken.None);
            return null;
        }

        // A check gone with no exit recorded was ended by the ContainedProcess hold (a kill-on-close job on Windows) of a node that crashed (a graceful stop lets it go,
        // and the wrapper writes an exit however the command ends). That run is not the check's verdict: it is ended as orphaned,
        // with no kept result, so the next finish runs the check afresh as it did before checks carried over (pilot #737).
        if (job.Kind == JobKind.Check && ReadExit(exitPath) is null)
        {
            EndOrphanedCheck(job, "ended while the node was down with no exit recorded (a crash of the node ended it), so the next finish runs it afresh");
            return null;
        }

        // Gone: how it ended is what its wrapper wrote.
        var follower = new LogFollower(job.LogPath, fromEnd: true);
        string[] last = [.. follower.Read(final: true)];
        job = Unpaused(job, EndOf(job, exitPath));
        CleanStop(job);
        var ended = ReadExit(exitPath) switch
        {
            0 => EmptyFilter.ErrorFromLog(job) is { } none
                ? job with { State = JobState.Failed, ExitCode = 0, Error = none }
                : job with { State = JobState.Succeeded, ExitCode = 0 },
            { } code => job with { State = JobState.Failed, ExitCode = code, Error = ScriptPin.LineIn(code, job.Review, last) ?? $"exit {code}" },
            null => job with { State = JobState.Failed, Error = "ended while the node was down, no exit recorded" },
        };
        ended = ended with
        {
            Step = StepOf(last, job),
            EndedAt = EndOf(job, exitPath),
        };
        ended = WithArtifacts(ended);
        _tried[job.Id] = 0;
        // A check ended while the node was down: the finish that comes back takes this result (nothing waits yet, so it is kept).
        lock (_checkEndLock)
        {
            state.PutJob(ended);
            Finish(ended, last);
        }
        Launcher.DeleteScripts(job.ScriptPath);
        return (ended, last);
    }

    /// <summary>When a job that ended while the node was down ended: when its exit file was written, else now.</summary>
    private DateTimeOffset EndOf(JobRow job, string exitPath)
    {
        try
        {
            if (File.Exists(exitPath) && new DateTimeOffset(File.GetLastWriteTimeUtc(exitPath), TimeSpan.Zero) is var written && written >= job.StartedAt)
            {
                return written;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Not readable: now will do.
        }
        return time.GetUtcNow();
    }

    /// <summary><c>run session/&lt;id&gt;|node &lt;cwd&gt; &lt;timeout seconds&gt; &lt;command…&gt;</c>: starts the job; its id is the result's <c>Made</c>.</summary>
    /// <param name="review">The script review the line passed (#224), kept on the job's row; null for a run that was not reviewed (the person's own, the node's own).</param>
    public CommandResult Run(CommandRequest command, ScriptReviewRow? review = null)
    {
        var args = command.Args ?? [];
        // A leading --alone asks for the node to itself (a benchmark); the rest is as for any run.
        var failFast = args.Length > 0 && args[0] == Verbs.FailFastArg;
        if (failFast)
        {
            args = [.. args.Skip(1)];
        }
        // --whole-suite <why> says why a dotnet test with no filter (--filter or --filter-class and its siblings) may run.
        string? wholeSuiteWhy = null;
        if (args.Length > 1 && args[0] == Verbs.WholeSuiteArg)
        {
            wholeSuiteWhy = args[1].Trim().Length > 0 ? args[1].Trim() : null;
            args = [.. args.Skip(2)];
        }
        // --gui follows --whole-suite: the job opens a window and waits for the node's GUI slot.
        var gui = args.Length > 0 && args[0] == Verbs.GuiArg;
        if (gui)
        {
            args = [.. args.Skip(1)];
        }
        // --keep follows --gui: a kept job (PIL653) holds all night, takes no slot and outlives its owner.
        var keep = args.Length > 0 && args[0] == Verbs.KeepArg;
        if (keep)
        {
            args = [.. args.Skip(1)];
        }
        // --restart-if <command>, --restarts <n> and --stop-file <path> follow --keep (PIL653); each is for a kept job only.
        string? restartIf = null, stopFileGiven = null, wakeWhen = null, wakeFileGiven = null;
        int? restartsGiven = null;
        string? restartsText = null;
        while (args.Length > 1 && args[0] is Verbs.RestartIfArg or Verbs.RestartsArg or Verbs.StopFileArg or Verbs.WakeWhenArg or Verbs.WakeFileArg)
        {
            if (args[0] == Verbs.RestartIfArg)
            {
                restartIf = args[1];
            }
            else if (args[0] == Verbs.RestartsArg)
            {
                restartsText = args[1];
            }
            else if (args[0] == Verbs.WakeWhenArg)
            {
                wakeWhen = args[1];
            }
            else if (args[0] == Verbs.WakeFileArg)
            {
                wakeFileGiven = args[1];
            }
            else
            {
                stopFileGiven = args[1];
            }
            args = [.. args.Skip(2)];
        }
        if (wakeWhen is not null || wakeFileGiven is not null)
        {
            var wakeNamed = wakeWhen is not null ? Verbs.WakeWhenArg : Verbs.WakeFileArg;
            if (!keep)
            {
                return state.Complete(command, $"{wakeNamed} is for a kept job: use it with {Verbs.KeepArg}");
            }
            if (wakeWhen is null)
            {
                return state.Complete(command, $"{Verbs.WakeFileArg} names the file {Verbs.WakeWhenArg} reads: it is refused without it");
            }
            if (WakeProblem(wakeWhen) is { } badPattern)
            {
                return state.Complete(command, badPattern);
            }
            if (wakeFileGiven is not null && wakeFileGiven.Trim().Length == 0)
            {
                return state.Complete(command, $"{Verbs.WakeFileArg} needs a path, relative to the job's folder");
            }
        }
        if (restartIf is not null || restartsText is not null || stopFileGiven is not null)
        {
            var named = restartIf is not null ? Verbs.RestartIfArg : restartsText is not null ? Verbs.RestartsArg : Verbs.StopFileArg;
            if (!keep)
            {
                return state.Complete(command, $"{named} is for a kept job: use it with {Verbs.KeepArg}");
            }
            if (restartIf is not null && restartIf.Trim().Length == 0)
            {
                return state.Complete(command, $"{Verbs.RestartIfArg} needs the command that says the night is not done (exit 0 runs the line again)");
            }
            if (restartsText is not null)
            {
                if (restartIf is null)
                {
                    return state.Complete(command, $"{Verbs.RestartsArg} says how often {Verbs.RestartIfArg} may run the line again: it is refused without it");
                }
                if (!int.TryParse(restartsText, NumberStyles.None, CultureInfo.InvariantCulture, out var asked) || asked < 1 || asked > KeptJob.RestartsCap)
                {
                    return state.Complete(command, $"{Verbs.RestartsArg} takes a whole number from 1 to {KeptJob.RestartsCap} ({KeptJob.DefaultRestarts} by default), not {restartsText}");
                }
                restartsGiven = asked;
            }
            if (stopFileGiven is not null && stopFileGiven.Trim().Length == 0)
            {
                return state.Complete(command, $"{Verbs.StopFileArg} needs a path, relative to the job's folder");
            }
        }
        var alone = args.Length > 0 && args[0] == Verbs.AloneArg;
        if (keep && (alone || gui))
        {
            return state.Complete(command, $"{Verbs.KeepArg} is for a job that holds all night: it can't run with {Verbs.AloneArg} or {Verbs.GuiArg}");
        }
        if (gui && alone)
        {
            return state.Complete(command, $"{Verbs.GuiArg} is for a job with a window: it can't run with {Verbs.AloneArg}");
        }
        if (gui && GuiRefusal() is { } noGui)
        {
            return state.Complete(command, noGui);
        }
        if (alone)
        {
            args = [.. args.Skip(1)];
        }
        // --local follows --alone: the benchmark stays on this machine (it needs its hardware), whatever cloud benches the settings turn on.
        var local = args.Length > 0 && args[0] == Verbs.LocalArg;
        if (local)
        {
            if (!alone)
            {
                return state.Complete(command, $"{Verbs.LocalArg} is for a benchmark: use it with {Verbs.AloneArg}");
            }
            args = [.. args.Skip(1)];
        }
        if (args.Length < 3)
        {
            return state.Complete(command, "run takes the folder, the timeout in seconds (0 for the default) and the command");
        }
        var cwd = args[0];
        if (!Directory.Exists(cwd))
        {
            return state.Complete(command, $"there is no folder {cwd} on {options.Machine}'s machine: pass --cwd with the full path of a folder that exists there");
        }
        if (!long.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
        {
            return state.Complete(command, $"the timeout is in whole seconds, not {args[1]}");
        }
        var timeout = seconds == 0 ? (keep ? KeptJob.DefaultTimeout : DefaultTimeout) : TimeSpan.FromSeconds(seconds);
        if (timeout > (keep ? KeptJob.MaxTimeout : MaxTimeout))
        {
            return state.Complete(command, keep
                ? $"a kept job may run {KeptJob.MaxTimeout.TotalHours:0} hours at most"
                : $"a job may run {MaxTimeout.TotalHours:0} hours at most");
        }
        string? stopFile = null;
        if (stopFileGiven is not null)
        {
            stopFile = Path.GetFullPath(stopFileGiven, cwd);
            if (File.Exists(stopFile))
            {
                return state.Complete(command, $"the stop file {stopFile} exists already: the job would stop at its first safe point. Delete it, or name another with {Verbs.StopFileArg}");
            }
        }
        var wakeFile = wakeFileGiven is not null ? Path.GetFullPath(wakeFileGiven, cwd) : null;
        var line = ShellLine.JoinForJob([.. args.Skip(2)]);
        if (line.Length == 0)
        {
            return state.Complete(command, "run needs the command to run");
        }
        if (SleepOnly.Refusal(line) is { } refusal)
        {
            return state.Complete(command, refusal);
        }
        // A bash or sh line runs Git Bash on Windows, never WSL's launcher; with none found it is refused here, running nothing.
        if (GitBash.Refusal(line) is { } noGitBash)
        {
            return state.Complete(command, noGitBash);
        }

        SessionRow? owner = null;
        if (command.Target.StartsWith(Verbs.SessionTargetPrefix, StringComparison.Ordinal))
        {
            var id = command.Target[Verbs.SessionTargetPrefix.Length..];
            owner = state.Sessions().FirstOrDefault(s => s.Id == id);
            if (owner is null)
            {
                return state.Complete(command, $"There is no session {id} to wake with the result");
            }
        }
        else if (command.Target != Verbs.NodeTarget)
        {
            return state.Complete(command, $"run takes a session to wake ({Verbs.SessionTargetPrefix}<id>) or the node, not {command.Target}");
        }

        // A PR's fixer or reviewer runs only in its own worktree (pilot #1933): a job in the repo's main checkout passes without testing the change.
        // Held here, so every transport (the CLI, the stdio MCP, the HTTP endpoint) is refused alike, with nothing queued.
        if (owner is not null && PrReviewRow.OfSession(state.PrReviews(), owner.Name) is { } prReview
            && PrReviewRow.WorktreeOfSession([prReview], owner.Name) is { Length: > 0 } prWorktree && Directory.Exists(prWorktree))
        {
            if (!Pilot.Commands.PilotCommand.IsUnder(cwd, prWorktree))
            {
                var under = Pilot.Commands.PilotCommand.IsUnder(cwd, prReview.ClonePath)
                    ? Path.GetRelativePath(prReview.ClonePath, cwd) : ".";
                var give = under == "." ? prWorktree : Path.GetFullPath(Path.Combine(prWorktree, under));
                return state.Complete(command, $"{owner.Name} works on {prReview.Repo}#{prReview.Number} in {prWorktree}, and {cwd} is outside it: a job there would not run the PR's change. Pass --cwd {give} (or no --cwd from that folder)");
            }
        }

        // A kept job outlives its flight: a flight's or PR's session is ended and its jobs with it, so it would be handed a job that is never told its end.
        if (keep && owner is { Role: SessionRole.Worker or SessionRole.Reviewer or SessionRole.Planner or SessionRole.Fixer })
        {
            return state.Complete(command, $"{Verbs.KeepArg}: a kept job outlives its flight: start it from your own session or a terminal");
        }

        // A dotnet test whose switches belong to the other runner than its folder selects fails MSB1001 at once: refused before a job is made.
        if (TestRunner.Refusal(line, cwd) is { } mismatch)
        {
            return state.Complete(command, $"{mismatch}. Run it again with the switches of that folder's runner.");
        }
        // A dotnet test over a whole project or solution is CI's, on the PR (as for a leg's check, CheckScope): refused unless the run says why.
        if (wholeSuiteWhy is null && CheckScope.WholeSuite(line) is { } whole)
        {
            return state.Complete(command, WholeSuiteRefusal(whole, owner));
        }
        // A flight's session can't approve its own whole suite: PIL801's worker gave itself a why and ran every test, the Slow ones
        // included, for 23 min on a loaded node (j4444, 2026-11-10). Only a leg planned with whole-suite=<why>, or with a step
        // naming --whole-suite (CheckScope.MayRunWholeSuite), lets its sessions run one; the owner (a terminal) and the controller still can.
        if (wholeSuiteWhy is not null && CheckScope.WholeSuite(line) is { } wholeAsked && owner is { Role: SessionRole.Worker or SessionRole.Reviewer or SessionRole.Planner } asker
            && !LegAllowsWholeSuite(asker))
        {
            return state.Complete(command, $"{WholeSuiteRefusal(wholeAsked, owner)}. A flight's session can't approve its own whole suite: its leg must be planned with {CheckScope.WholeSuiteKey}=<why>, or the owner runs it");
        }

        // A PR's fixer has no check of its own for the node to widen (InvariantChecks widens a leg's), and its runs are filtered (the
        // whole suite is refused above), so the repo-wide guards never ran before it pushed: on DE1 on 2026-12-01 #1534's fixer pushed
        // two 30 s waits that WaitBudgetTests, an Invariant guard, refused in CI, a red round the run could have caught in seconds.
        // Its filtered dotnet test runs take the guards as a leg's check does.
        var widened = false;
        if (owner is { Role: SessionRole.Fixer })
        {
            var asked = line;
            line = InvariantChecks.With(line);
            widened = !string.Equals(asked, line, StringComparison.Ordinal);
        }
        // Read as asked: a leg's check is matched by its words, before the node adds its reporting below.
        var failFastCheck = IsLegCheckOfReviewerOrFixer(owner, line);
        // Every dotnet test job says how it is getting on and names a hang, and an allowed whole suite leaves the Slow tests to CI (#964).
        line = TestRunReporting.With(line, TestRunner.IsPlatform(cwd), wholeSuiteWhy is not null);

        // A session that replaced another of its name and role takes up the predecessor's queued job of the same command in the
        // same folder, rather than queueing the same work twice (its end already goes to the replacement, #601). A running one only
        // for a reviewer, which reads the head it was started on: a replacement worker edits the plane, so a run started before
        // its edits would hand it a stale result.
        if (owner is not null && !alone && !keep)
        {
            var sessions = state.Sessions();
            var inherited = state.LocalJobs().FirstOrDefault(j => (j.State == JobState.Queued || (j.State == JobState.Running && owner.Role == SessionRole.Reviewer)) && j.Kind == JobKind.Run && j.Owner is { Length: > 0 } && j.Owner != owner.Id
                && j.Command == line && string.Equals(j.Cwd, cwd, StringComparison.OrdinalIgnoreCase) && ScriptPin.Same(j.Review, review)
                && sessions.FirstOrDefault(s => s.Id == j.Owner) is { } previous && Sessions.SessionMessenger.ReplacedBy(previous, sessions, state.CurrentWatchtower)?.Id == owner.Id);
            if (inherited is not null)
            {
                // Handed to the dispatcher, which alone writes a queued row: its copy of a waiting job is what its next pass and the start
                // put, so a row put here would go back to the predecessor at once (or bring back a job it had just cancelled). A running
                // row is read afresh by every later write, so it takes the new owner now as well.
                var adopted = new Adopted(inherited.Id, owner.Id, owner.Name, owner.Flight, owner.Leg);
                lock (_rowLock)
                {
                    if (state.Jobs().FirstOrDefault(j => j.Id == inherited.Id) is { State: JobState.Running } current)
                    {
                        state.PutJob(adopted.Apply(current));
                    }
                }
                _signals.Writer.TryWrite(adopted);
                return state.Complete(command, null, way: $"adopted job {inherited.Id}, which your predecessor queued with the same command in the same folder", made: inherited.Id);
            }
        }

        var jobId = state.NextJobId();
        var folder = Path.Combine(options.DataFolder, "jobs");
        Directory.CreateDirectory(folder);
        var logPath = Path.Combine(folder, $"{jobId}.log");
        var job = new JobRow
        {
            Id = jobId,
            Command = line,
            Cwd = cwd,
            Owner = owner?.Id,
            OwnerName = owner?.Name,
            By = owner is null && command.Agent ? command.Who : null,
            Machine = command.Machine,
            Flight = owner?.Flight,
            Leg = owner?.Leg,
            Kind = alone ? JobKind.Bench : JobKind.Run,
            Local = local,
            State = JobState.Queued,
            LogPath = logPath,
            ExitPath = ExitPathOf(logPath),
            Timeout = timeout,
            StartedAt = time.GetUtcNow(),
            MemoryKey = JobKey.Of(line, cwd).ToString(),
            FailFast = failFast || failFastCheck,
            WholeSuite = wholeSuiteWhy,
            Gui = gui ? true : null,
            Review = review,
            Kept = keep ? new KeptJob { RestartIf = restartIf, MaxRestarts = restartIf is null ? null : restartsGiven ?? KeptJob.DefaultRestarts, StopFile = stopFile, WakeWhen = wakeWhen, WakeFile = wakeFile } : null,
        };
        job = job with { QueuedAt = job.StartedAt };

        // Handed to the dispatcher, which starts it at once when nothing waits before it and the machine has room.
        _mine[jobId] = 0;
        if (alone && !local)
        {
            // What a spot VM needs of it, should the settings send it there: the words (it runs them under bash), its folder's commit is read then.
            _plans[jobId] = new CloudBenchPlan { Command = [.. args.Skip(2)] };
        }
        state.PutJob(job);
        _signals.Writer.TryWrite(new HandedOver(job));
        // Said on the result, so a guard failing in the run is not read as a stray failure: the fixer asked for a narrower line.
        return state.Complete(command, null, way: widened ? "with the repo's Invariant guards (Category=Invariant), as a leg's check runs them" : null, made: jobId);
    }

    /// <summary>Why <see cref="Run"/> would not take <paramref name="line"/> in <paramref name="cwd"/>, as far as those two say it; null when they say nothing against it. For whoever asks the person first.</summary>
    internal static string? WhyNot(string line, string cwd) =>
        SleepOnly.Refusal(line) ?? GitBash.Refusal(line) ?? TestRunner.Refusal(line, cwd) ?? (CheckScope.WholeSuite(line) is { } whole ? $"{whole} runs a whole test suite, which CI does on the PR: name the tests to run" : null);

    /// <summary>How many GUI jobs may run at once on this node (setting gui-slots); 0 turns the lane off. Live.</summary>
    public int GuiSlots { get; set; } = 1;

    /// <summary>Null when this node has an interactive desktop for GUI jobs, else why it has none; a test puts a fake.</summary>
    public Func<string?> DesktopProbe { get; set; } = () => null;

    /// <summary>Why a GUI job is refused on this node at once, or null when it may queue.</summary>
    private string? GuiRefusal() => GuiWhy() is { } why ? $"this node cannot run GUI jobs: {why}" : null;

    /// <summary>Why this node cannot run GUI jobs (the lane is off, or no interactive desktop), or null when it can.</summary>
    public string? GuiWhy() => GuiSlots <= 0 ? "the GUI lane is off (gui-slots is 0)" : DesktopProbe();

    /// <summary>Why a GUI job waits for the GUI slot, naming the GUI jobs ahead of it; null for an ordinary job or when a slot is free.</summary>
    private string? GuiHold(JobRow job) => GuiWait(job)?.Text;

    private Hold? GuiWait(JobRow job)
    {
        if (job.Gui != true)
        {
            return null;
        }
        var running = state.Jobs().Where(j => j.Gui == true && j.State == JobState.Running && j.Id != job.Id && _running.ContainsKey(j.Id)).ToList();
        if (running.Count < Math.Max(1, GuiSlots))
        {
            return null;
        }
        var ahead = string.Join(", ", running.Select(j => j.Owner is { Length: > 0 } ? $"{j.Id} ({j.OwnerName ?? j.Owner})" : j.Id));
        return new Hold($"waiting for the GUI slot: GUI job {ahead} has the window; other jobs run meanwhile", [.. running.Select(j => j.Id)]);
    }

    /// <summary>The git a refusal's suggested filter reads the flight's changes through; a test puts its own.</summary>
    public IGit Git { get; init; } = new GitCli();

    /// <summary>Whether <paramref name="session"/>'s own leg was planned to run the whole suite (<see cref="CheckScope.MayRunWholeSuite"/>).</summary>
    private bool LegAllowsWholeSuite(SessionRow session) =>
        session.Flight is { Length: > 0 } flight && session.Leg is { Length: > 0 } leg
        && state.Legs(flight).FirstOrDefault(l => l.Name == leg) is { } row
        && CheckScope.MayRunWholeSuite(row);

    /// <summary>
    /// <see cref="CheckScope.Refusal"/> for a run of a whole suite, with the filter suggested from the owner's flight's plane changes
    /// when the owner has a flight with a plane, and the way past it for a run.
    /// </summary>
    private string WholeSuiteRefusal(string segment, SessionRow? owner)
    {
        string? suggestion = null;
        if (owner?.Flight is { Length: > 0 } code && state.Flights().FirstOrDefault(f => f.Code == code) is { } flight && flight.Worktree is { Length: > 0 } plane && Directory.Exists(plane))
        {
            try
            {
                var diff = Git.RunAsync(["diff", "--name-only", $"{flight.Base}...HEAD"], plane, _stopping);
                if (diff.Wait(TimeSpan.FromSeconds(10), _stopping) && diff.Result.Ok)
                {
                    suggestion = CheckScope.Suggest(diff.Result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), plane);
                }
            }
            catch (Exception ex) when (ex is AggregateException or OperationCanceledException or System.ComponentModel.Win32Exception or IOException)
            {
                // No suggestion then: the refusal still says what to do.
            }
        }
        return $"{CheckScope.Refusal(segment, suggestion)}. For a run, the way past it is pilot run --whole-suite \"<why>\" -- <command>";
    }

    /// <summary>
    /// Whether <paramref name="owner"/> is a reviewer or a fixer and <paramref name="command"/>, trimmed, is one of its flight's legs'
    /// checks (every leg's when its session names no flight, as a PR review's does): such a run stops at its first failed test, as a check does.
    /// </summary>
    private bool IsLegCheckOfReviewerOrFixer(SessionRow? owner, string command)
    {
        if (owner is null)
        {
            return false;
        }
        var fixer = owner.Role != SessionRole.Reviewer && state.PrReviews().Any(r => r.Fixer is not null && string.Equals(r.Fixer, owner.Name, StringComparison.Ordinal));
        if (owner.Role != SessionRole.Reviewer && !fixer)
        {
            return false;
        }
        var wanted = command.Trim();
        return state.Legs(owner.Flight).Any(l => l.Check is { } check && string.Equals(check.Trim(), wanted, StringComparison.Ordinal));
    }

    /// <summary>
    /// Runs a leg's check as a job of kind <see cref="JobKind.Check"/>: it waits its turn in the same queue as any job (so
    /// <see cref="MaxRunning"/> and the memory gate hold it), has no owner and says nothing to a session, and its
    /// <paramref name="budget"/> counts from when it starts running, not from when it was queued. The result is its exit code
    /// and last lines; one stopped by its budget, cancelled or never started is -1 with why. Cancelling
    /// <paramref name="cancellationToken"/> withdraws a waiting check or kills a running one's tree.
    /// </summary>
    public Task<CheckRun> RunCheckAsync(string flight, string leg, string command, string cwd, TimeSpan budget, CancellationToken cancellationToken) =>
        RunCheckAsync(flight, leg, command, cwd, new CheckLimit(budget, "the budget it was given", 0, null), cancellationToken);

    /// <summary>The limit a check of <paramref name="command"/> in <paramref name="cwd"/> gets, from this node's job rows.</summary>
    public CheckLimit CheckLimitFor(string command, string cwd) => CheckLimit.For(state.LocalJobs(), command, cwd);

    /// <summary>
    /// Why a check of <paramref name="command"/> in <paramref name="cwd"/> would wait here if it were queued now (a hold, the job slots, the free
    /// memory or cores), or null when it would start at once. Asked without queueing anything (PIL987: whether the check is better run on CI).
    /// </summary>
    public string? WouldWaitHere(string command, string cwd) => WhyWait(new JobRow
    {
        Id = "probe", Command = command, Cwd = cwd, Kind = JobKind.Check, State = JobState.Queued, LogPath = "", Timeout = TimeSpan.Zero,
        StartedAt = time.GetUtcNow(), MemoryKey = JobKey.Of(command, cwd).ToString(),
    });

    /// <summary>Cancels the run of a check that runs on CI (a row marked <see cref="JobRow.Ci"/>): (job id, who) to null when it did, else why not; set by the node where CI checks are wired.</summary>
    public Func<string, string, string?>? CancelCi { get; set; }

    /// <summary>As above, with the limit and where it came from, so a stop can say both.</summary>
    public Task<CheckRun> RunCheckAsync(string flight, string leg, string command, string cwd, CheckLimit limit, CancellationToken cancellationToken,
        IReadOnlyDictionary<string, string>? environment = null, ScriptReviewRow? review = null)
    {
        // The look for a carried check and the attach to it (or the queueing of a new one) are one step against a watch ending a check.
        lock (_checkEndLock)
        {
            return RunCheckLockedAsync(flight, leg, command, cwd, limit, cancellationToken, environment, review);
        }
    }

    private readonly object _checkEndLock = new();

    /// <summary>
    /// Says on the leg whose open recheck this check job serves whether the job is still queued (and what it waits on) or runs, so the
    /// busy refusals and pilot status word it as it is (pilot #1020). <paramref name="waiting"/> null means it runs.
    /// </summary>
    private void NoteRecheckQueued(JobRow job, string? waiting)
    {
        if (job is not { Kind: JobKind.Check, Flight: { } code, Leg: { } name }
            || state.Legs(code).FirstOrDefault(l => l.Name == name) is not { Recheck: { Outcome: null } recheck } leg)
        {
            return;
        }
        var text = waiting is null ? null : $"job {job.Id}, {waiting}";
        if (recheck.Queued != text)
        {
            state.PutLeg(leg with { Recheck = recheck with { Queued = text } });
        }
    }

    // The jobs whose process has gone and whose ended row is being put: still in _running (their slot is not free until the row says
    // they ended), but no longer running, so a cancel finds nothing to stop.
    private readonly ConcurrentDictionary<string, byte> _ending = new(StringComparer.Ordinal);

    /// <summary>Test hook: runs inside the lock after a check's ended row is put and before its result is given or kept.</summary>
    internal Action<JobRow>? AfterEndedRow { get; set; }

    /// <summary>Test hook: runs when a job's ending is known and before its ended row is put, where a dispatch must not find its slot free.</summary>
    internal Action<JobRow>? BeforeEndedRow { get; set; }

    /// <summary>
    /// Test hook: runs under <c>_rowLock</c> between the re-read of a job's row and the put of its ended row (#1178), where a write from another thread
    /// must wait for the put.
    /// </summary>
    internal Action<JobRow>? BetweenEndReadAndPut { get; set; }

    /// <summary>Test hook: raised once a job's slot is free and the look for the next in line is asked for; any number of listeners (a helper's wait and a test's own).</summary>
    internal event Action<string>? SlotFreed;

    private async Task<CheckRun> RunCheckLockedAsync(string flight, string leg, string command, string cwd, CheckLimit limit, CancellationToken cancellationToken,
        IReadOnlyDictionary<string, string>? environment, ScriptReviewRow? review)
    {
        var budget = limit.Limit;
        // A check a previous node left queued (carried over the restart) is waited on, not queued again at the back, and so is the
        // result of one a carried run ended after this node started when nobody had taken it yet (pilot #737).
        if (TakeKeptResult(flight, leg, command, cwd, review) is { } kept)
        {
            return kept;
        }
        var done = new TaskCompletionSource<CheckRun>(TaskCreationOptions.RunContinuationsAsynchronously);
        var jobId = state.Jobs().Where(j => j is { Kind: JobKind.Check, EndedAt: null } && j.Flight == flight && j.Leg == leg && j.Command == command && j.Cwd == cwd && ScriptPin.Same(j.Review, review)
                && (j.State == JobState.Queued || _mine.ContainsKey(j.Id)))
            .OrderBy(j => j.QueuedAt ?? j.StartedAt).Select(j => j.Id)
            .FirstOrDefault(id => _checkWaiters.TryAdd(id, done));
        if (jobId is not null)
        {
            // It may have ended between the look and the waiter: no Finish will come for a waiter put after it.
            if (state.Jobs().FirstOrDefault(j => j.Id == jobId) is { EndedAt: not null } already && _checkWaiters.TryRemove(jobId, out _))
            {
                return ResultOf(already, null, 0, null);
            }
            return await WaitForCheckAsync(jobId, done, cancellationToken);
        }
        jobId = state.NextJobId();
        _checkBasis[jobId] = limit.Basis;
        var folder = Path.Combine(options.DataFolder, "jobs");
        Directory.CreateDirectory(folder);
        var logPath = Path.Combine(folder, $"{jobId}.log");
        var now = time.GetUtcNow();
        var job = new JobRow
        {
            Id = jobId,
            Command = command,
            Cwd = cwd,
            Kind = JobKind.Check,
            By = state.Legs(flight).FirstOrDefault(l => l.Name == leg)?.Worker,
            FailFast = true,
            Flight = flight,
            Leg = leg,
            State = JobState.Queued,
            LogPath = logPath,
            ExitPath = ExitPathOf(logPath),
            Timeout = budget,
            StartedAt = now,
            QueuedAt = now,
            MemoryKey = JobKey.Of(command, cwd).ToString(),
            Review = review,
            ExtraEnvironment = environment is { Count: > 0 } ? new Dictionary<string, string>(environment, StringComparer.Ordinal) : null,
        };
        _checkWaiters[jobId] = done;
        _mine[jobId] = 0;
        state.PutJob(job);
        _signals.Writer.TryWrite(new HandedOver(job));
        return await WaitForCheckAsync(jobId, done, cancellationToken);
    }

    /// <summary>
    /// Waits for a check job's result. A caller that gives up cancels the job, except when the node is stopping: then the job is left
    /// as it is for the next node, which carries a queued one over, and only this waiter goes.
    /// </summary>
    private async Task<CheckRun> WaitForCheckAsync(string jobId, TaskCompletionSource<CheckRun> done, CancellationToken cancellationToken)
    {
        using (cancellationToken.Register(() =>
        {
            if (NodeStopping)
            {
                _checkWaiters.TryRemove(jobId, out _);
                done.TrySetCanceled(cancellationToken);
            }
            else
            {
                CancelJob(jobId, "the check's caller", force: true);
            }
        }))
        {
            var run = await done.Task;
            // A caller that gave up is told so, not handed a result it did not ask for.
            cancellationToken.ThrowIfCancellationRequested();
            return run;
        }
    }

    /// <summary>
    /// The host's lifetime, so a caller's cancel can be told a shutdown from a give-up. The host raises ApplicationStopping before it
    /// stops its services, so by the time a caller's token (linked to it) fires, this runner's own stopping token is not yet
    /// cancelled: the lifetime's is the one already true then. Null in a bare runner, where only <see cref="_stopping"/> and
    /// <see cref="StopAsync"/> mark a stop.
    /// </summary>
    public Microsoft.Extensions.Hosting.IHostApplicationLifetime? Lifetime { get; init; }

    private volatile bool _stoppingNow;

    /// <summary>True once the node is stopping (the host's lifetime or this runner's own stop): a cancelled wait is then the node's end, not a caller giving up.</summary>
    public bool NodeStopping => _stoppingNow || _stopping.IsCancellationRequested || Lifetime?.ApplicationStopping.IsCancellationRequested == true;

    // Results of check jobs a carried run ended with no waiter (the worker's finish had not come back yet), kept for that finish.
    private readonly ConcurrentDictionary<string, (JobRow Row, CheckRun Run, DateTimeOffset At)> _keptResults = new(StringComparer.Ordinal);
    private static readonly TimeSpan KeptFor = TimeSpan.FromMinutes(30);

    private CheckRun? TakeKeptResult(string flight, string leg, string command, string cwd, ScriptReviewRow? review)
    {
        var now = time.GetUtcNow();
        foreach (var (id, kept) in _keptResults.ToList())
        {
            if (now - kept.At > KeptFor)
            {
                _keptResults.TryRemove(id, out _);
            }
            else if (kept.Row.Flight == flight && kept.Row.Leg == leg && kept.Row.Command == command && kept.Row.Cwd == cwd && ScriptPin.Same(kept.Row.Review, review) && _keptResults.TryRemove(id, out _))
            {
                return kept.Run;
            }
        }
        return null;
    }

    /// <summary>
    /// Queues a benchmark as a job of kind <see cref="JobKind.Bench"/> (the node to itself) and returns its id and a task that
    /// completes with the ended row when the job ends however it ends. <paramref name="owner"/>, when given, is woken as for any job.
    /// <paramref name="local"/> keeps the benchmark on this machine (<c>--local</c>) and is kept on the row as <see cref="JobRow.Local"/>.
    /// <paramref name="cloud"/> is what a spot VM needs to run it instead, when the settings send it there (#823); without it the bench runs here.
    /// <paramref name="machine"/> is the key of the machine that asked for it (<see cref="JobRow.Machine"/>), <paramref name="by"/> the session that did (<see cref="JobRow.By"/>).
    /// </summary>
    public (string Id, Task<JobRow> Ended) QueueBench(string command, string cwd, TimeSpan timeout, SessionRow? owner, bool local = false, CloudBenchPlan? cloud = null, string? machine = null, string? by = null)
    {
        var jobId = state.NextJobId();
        var folder = Path.Combine(options.DataFolder, "jobs");
        Directory.CreateDirectory(folder);
        var logPath = Path.Combine(folder, $"{jobId}.log");
        var now = time.GetUtcNow();
        var job = new JobRow
        {
            Id = jobId,
            Command = command,
            Cwd = cwd,
            Owner = owner?.Id,
            OwnerName = owner?.Name,
            By = owner is null ? by : null,
            Machine = machine,
            Flight = owner?.Flight,
            Leg = owner?.Leg,
            Kind = JobKind.Bench,
            Local = local,
            State = JobState.Queued,
            LogPath = logPath,
            ExitPath = ExitPathOf(logPath),
            Timeout = timeout,
            StartedAt = now,
            QueuedAt = now,
            MemoryKey = JobKey.Of(command, cwd).ToString(),
        };
        var done = new TaskCompletionSource<JobRow>(TaskCreationOptions.RunContinuationsAsynchronously);
        _benchWaiters[jobId] = done;
        _mine[jobId] = 0;
        if (cloud is not null && !local)
        {
            _plans[jobId] = cloud;
        }
        state.PutJob(job);
        _signals.Writer.TryWrite(new HandedOver(job));
        return (jobId, done.Task);
    }

    private void Finish(JobRow ended, string[]? last)
    {
        _plans.TryRemove(ended.Id, out _);
        _localWhy.TryRemove(ended.Id, out _);
        _seeds.TryRemove(ended.Id, out _);
        if (_benchWaiters.TryRemove(ended.Id, out var bench))
        {
            bench.TrySetResult(ended);
            return;
        }
        if (ended.Kind != JobKind.Check)
        {
            return;
        }
        _saturation.TryRemove(ended.Id, out var share);
        _checkBasis.TryRemove(ended.Id, out var basis);
        var run = ResultOf(ended, last, share, basis);
        if (_checkWaiters.TryRemove(ended.Id, out var waiter))
        {
            waiter.TrySetResult(run);
        }
        else if (ended.State != JobState.Cancelled && !_stoppingNow && !_stopping.IsCancellationRequested)
        {
            // Nobody waits: a carried check ended before the worker's finish came back, and that finish takes this result (pilot #737).
            _keptResults[ended.Id] = (ended, run, time.GetUtcNow());
        }
    }

    private static CheckRun ResultOf(JobRow ended, string[]? last, double share, string? basis)
    {
        var tail = last is { Length: > 0 } ? string.Join('\n', last.TakeLast(30)) : "";
        return ended.State switch
        {
            JobState.Succeeded => new CheckRun(0, tail),
            _ when ended.Error?.StartsWith(TimeoutPrefix, StringComparison.Ordinal) == true =>
                new CheckRun(-1, $"the check was stopped at {CheckLimit.Describe(ended.Timeout)} of running: {basis ?? "its limit"}") { StoppedByBudget = true, Saturation = share },
            // Exited 0 but ended failed: it ran no test (pilot #1157). Not a pass, and its tail says why.
            _ when ended.ExitCode == 0 => new CheckRun(-1, string.IsNullOrEmpty(tail) ? ended.Error ?? "the check ran no test" : $"{ended.Error}\n{tail}"),
            _ when ended.ExitCode is { } code => new CheckRun(code, tail),
            _ => new CheckRun(-1, string.IsNullOrEmpty(tail) ? ended.Error ?? "the check did not run" : $"{ended.Error}\n{tail}"),
        };
    }

    /// <summary>Whether the job's process is held as running: what a cancel looks for.</summary>
    internal bool IsRunning(string id) => _running.ContainsKey(id);

    /// <summary>The running jobs' root processes, as (job id, pid): what the machine sampler marks a job's tree by.</summary>
    internal List<(string Id, int Pid)> RunningPids() => [.. _running.Select(pair => (pair.Key, pair.Value.Pid))];

    /// <summary>
    /// The running jobs' groups, as (job id, what the group says): what the machine sampler counts a job's CPU by. A job whose group
    /// gives no reading (<see cref="IJobLauncher.ReadGroup"/>; no job object on Linux) is left out.
    /// </summary>
    internal List<(string Id, DetachedGroupMembers Group)> RunningGroups()
    {
        List<(string Id, DetachedGroupMembers Group)> groups = [];
        foreach (var job in state.LocalJobs())
        {
            if (_running.TryGetValue(job.Id, out var process) && Launcher.ReadGroup(job.Id, job.LogPath, process.Pid) is { } group)
            {
                groups.Add((job.Id, group));
            }
        }

        return groups;
    }

    /// <summary>Asks the dispatcher to look again: a slot or memory may have come free.</summary>
    public void Pump() => _signals.Writer.TryWrite(LookAgain.Instance);

    /// <summary>
    /// The reboot request that, while it stands, starts no job (#916): a job or check handed over is accepted and stays queued, its Step saying why,
    /// and goes once the request is cancelled or done (<see cref="Pump"/>). Jobs already running go on. Null holds nothing on it.
    /// </summary>
    public RebootHold? Reboot { get; set; }

    /// <summary>
    /// One signal, on the dispatcher: then every waiting job the machine has room for starts, in order. Internal so a test
    /// can drive the signals in an order the channel only rarely gives.
    /// </summary>
    internal void Dispatch(Signal signal)
    {
        // A dispatch before the sleep clock's own tick on wake: the span slept is counted first, so the long-job window (CheckLongJob) and a
        // holder's time left (RemainingOf) read the jobs' run time awake, not the sleep (#1889). The long-job check decides with this same
        // read, so a sleep that begins during the dispatch is left to the next one (#2158).
        var lookedAt = time.GetUtcNow();
        Sleep?.Observe(lookedAt);
        // The estimates read every job row: worked out once per dispatch and kind, not per call.
        _estimates.Clear();
        _judgeable = null;
        NoteLoad();
        if (signal is HandedOver early && _adoptedEarly.Remove(early.Job.Id, out var adoptedFirst))
        {
            signal = early with { Job = adoptedFirst.Apply(early.Job) };
        }
        switch (signal)
        {
            case HandedOver handed when _withdrawnEarly.Remove(handed.Job.Id, out var by):
                CancelBeforeItsTurn(handed.Job, by.Who, by.Dropped);
                break;
            case HandedOver { Job.Kind: JobKind.Bench } handed:
                // To a VM at once when the cloud settings say so (a job of its own, no slot, no wait), else into the queue for this machine.
                HandBench(handed.Job);
                break;
            case HandedOver { Job: { Kind: JobKind.Run, Owner: not null } } handed
                when _queue.FindIndex(j => Coalesces(j, handed.Job)) is var older and >= 0:
                // PIL1396: the owner queued the same command in the same folder again while the first still waits: the newer
                // replaces it, so a burst of fixes runs once. The newer takes the older's place in the line (it has waited that
                // long). The older leaves as a dropped job, told: nobody is woken for it, and its row names the newer.
                var replaced = _queue[older];
                _queue[older] = handed.Job with { QueuedAt = replaced.QueuedAt, StartedAt = replaced.StartedAt };
                CancelBeforeItsTurn(replaced, "the node", $"replaced by {handed.Job.Id}, queued again by its owner");
                break;
            case HandedOver handed:
                _queue.Add(handed.Job);
                break;
            case Withdrawn withdrawn when _queue.FindIndex(j => j.Id == withdrawn.Id) is var at and >= 0:
                var waiting = _queue[at];
                _queue.RemoveAt(at);
                CancelBeforeItsTurn(waiting, withdrawn.Who, withdrawn.Dropped);
                break;
            case Withdrawn { Dropped: not null } dropRace when _running.ContainsKey(dropRace.Id):
                // A drop is for queued jobs only: this one started first, and runs on.
                break;
            case Withdrawn withdrawn when _ending.ContainsKey(withdrawn.Id):
                // It ended before the cancel reached the dispatcher: nothing is left to stop.
                break;
            case Withdrawn withdrawn when _running.TryGetValue(withdrawn.Id, out var process):
                // It started before the cancel reached the dispatcher: stop it as any running job, its watch woken to see it go.
                _cancelled[withdrawn.Id] = withdrawn.Who;
                Kill(withdrawn.Id, process);
                Nudge(withdrawn.Id);
                break;
            case Withdrawn withdrawn when state.Jobs().FirstOrDefault(j => j.Id == withdrawn.Id) is { State: JobState.Queued }:
                // Its hand-over is still behind this in the channel: cancel it when it comes.
                _withdrawnEarly[withdrawn.Id] = (withdrawn.Who, withdrawn.Dropped);
                break;
            case Adopted adopted when _queue.FindIndex(j => j.Id == adopted.Id) is var slot and >= 0:
                // The waiting copy takes its new owner; the pass below puts it, and the start puts it from this copy.
                _queue[slot] = adopted.Apply(_queue[slot]);
                break;
            case Adopted adopted when _running.ContainsKey(adopted.Id):
                // It started from the copy that still had the predecessor: put the new owner again on the fresh row.
                lock (_rowLock)
                {
                    if (state.Jobs().FirstOrDefault(j => j.Id == adopted.Id) is { State: JobState.Running } row)
                    {
                        state.PutJob(adopted.Apply(row));
                    }
                }
                break;
            case Adopted adopted when state.Jobs().FirstOrDefault(j => j.Id == adopted.Id) is { State: JobState.Queued }:
                // Its hand-over is still behind this in the channel: apply it when it comes.
                _adoptedEarly[adopted.Id] = adopted;
                break;
        }

        ReorderQueue();

        StartWhatCan();

        // Each waiting job says where it stands.
        var flights = state.Flights();
        var admission = state.Admission();
        var now = time.GetUtcNow();
        // Benchmarks go by their own rule, so only the other jobs ahead count towards a priority reason.
        // Each wait is worked out once per dispatch and shared by the steps and BehindHeld.
        var holds = _queue.Select(j => WaitOf(j)).ToList();
        var whys = holds.Select(w => w?.Text).ToList();
        var idleSince = TrackHoldIdle(now);
        var ranks = _queue.Select(j => j.Kind == JobKind.Bench ? (int?)null : JobOrder.RankOf(j, flights, admission, now)).ToList();
        for (var i = 0; i < _queue.Count; i++)
        {
            var job = _queue[i];
            var why = i > 0 && ranks[i] is { } rank
                ? JobOrder.WhyHere(job, rank, JobOrder.LevelsLifted(job, JobOrder.BaseRankOf(job, flights, admission), now), JobOrder.Waited(job, now), ranks.Take(i).OfType<int>())
                : null;
            var place = why is null ? "" : $" ({why})";
            _queue[i] = job with
            {
                Step = WithLocalNote(job, Reboot?.Refusal is { } rebooting ? $"queued; {rebooting}" : i == 0 ? $"next in line: {whys[0]}" : BenchHold(job) is { } held ? $"queued, {i} ahead of it{place}; {held}" : GuiHold(job) is { } guiWait ? $"queued, {i} ahead of it{place}; {guiWait}" : BehindHeld(i, whys) is { } behind ? $"queued, {i} ahead of it{place}; {behind}" : BuildHold(job) is { } building ? $"queued, {i} ahead of it{place}; {building}" : BehindOwn(i, whys) is { } own ? $"queued, {i} ahead of it{place}; {own}" : $"queued, {i} ahead of it{place}; {Needs(job)}"),
                Slots = MaxRunning,
                SlotsAuto = AutoJobs ? true : null,
                WaitsOnSibling = SiblingHold(job) is not null,
                HoldIdleSince = idleSince,
            };
            state.PutJob(_queue[i]);
            NoteRecheckQueued(_queue[i], _queue[i].Step ?? "queued");
        }

        CheckIdle();
        CheckPaused();
        CheckLongJob(holds, lookedAt);
        CheckBenchBusy();
    }

    // When the head of the queue began to wait on a sibling or build hold with a slot free; null while no slot stands idle for one.
    private DateTimeOffset? _holdIdleSince;

    /// <summary>
    /// Whether a slot stands idle because of a sibling or build hold, and since when: the head of the queue waits only on such a hold
    /// (so a slot is free and memory is no reason), and <see cref="StartWhatCan"/> found nothing behind it that could start. The time is
    /// when that first held, kept while it goes on (the head may change, a job may start out of turn) and cleared with the first dispatch
    /// that finds no slot idle for a hold. Runs on the dispatcher, after the starts.
    /// </summary>
    private DateTimeOffset? TrackHoldIdle(DateTimeOffset now) =>
        _holdIdleSince = _queue.Count > 0 && WaitsOnlyOnAHold(_queue[0]) ? _holdIdleSince ?? now : null;

    /// <summary>
    /// Whether a job waits on a sibling or build hold and nothing else: no benchmark holds the node, a slot is free and memory allows it.
    /// A benchmark is never held this way. <see cref="StartWhatCan"/> walks past such a job to start a later one that shares nothing with it.
    /// </summary>
    private bool WaitsOnlyOnAHold(JobRow job) =>
        (SiblingHold(job) is not null || BuildHold(job) is not null || RepoHold(job) is not null || HeavyHold(job) is not null || FlightHold(job) is not null)
        && BenchHold(job) is null
        && job.Kind != JobKind.Bench
        // The repo, heavy and flight holds are holds too: a job behind one of them is walked past, so a light job or another repo's
        // starts in a free slot (review of #924: a held heavy job at the head stopped the queue).
        && WhyWait(job, ignoreSibling: true, ignoreBuild: true, ignoreHolds: true) is null;

    /// <summary>
    /// A running job (not a benchmark) that has held its slot past <see cref="LongJobWindow"/> raises one Ring card, once per job, whose
    /// choice cancels it, when a queued job has itself waited past the window (counted from its QueuedAt) and the running job is part of
    /// what holds that waiter (<see cref="HoldingWait"/>). The card says how long the longest such waiter has waited and names only those
    /// waiters, and the cores used outside pilot when they are part of that wait (PIL2120). A short waiter, or one the job does not hold,
    /// raises nothing and does not use up the job's one ring: a wait for cores that load outside pilot causes, or that jobs cause only
    /// together, holds no job (<see cref="Hold"/>), and the same job can still ring once it alone holds the waiter. The card closes
    /// when the job ends, or when no queued row has waited past the window, judged by time alone on the state's local rows (a restarted
    /// node looks before the carried rows are handed over, and a hold can change from look to look while a closed card never rings
    /// again). Once per job holds across a node restart: recovery seeds the set from the stored cards.
    /// </summary>
    private void CheckLongJob(List<Hold?> waits, DateTimeOffset now)
    {
        foreach (var told in _longJobTold.Keys.Where(id => !_running.ContainsKey(id)).ToList())
        {
            _longJobTold.TryRemove(told, out _);
            state.CloseCardsAbout(Verbs.JobTarget(told), "the job ended", LongJobKind);
        }
        if (!_longJobTold.IsEmpty && !state.LocalJobs().Any(j => j.State == JobState.Queued && JobOrder.Waited(j, now) >= LongJobWindow))
        {
            foreach (var told in _longJobTold.Keys)
            {
                state.CloseCardsAbout(Verbs.JobTarget(told), "no queued job has waited past the long-job window now", LongJobKind);
            }
        }
        if (_queue.Count == 0)
        {
            return;
        }
        var late = Enumerable.Range(0, _queue.Count).Where(i => JobOrder.Waited(_queue[i], now) >= LongJobWindow).ToList();
        if (late.Count == 0)
        {
            return;
        }
        foreach (var id in _running.Keys)
        {
            if (state.Jobs().FirstOrDefault(j => j.Id == id) is not { State: JobState.Running, Kind: not JobKind.Bench, PausedAt: null, Kept: null } job
                || now - job.StartedAt - job.SleptFor < LongJobWindow
                || OfLandedFlight(job)
                || _longJobTold.ContainsKey(id))
            {
                continue;
            }
            var held = late.Select(i => (Job: _queue[i], Wait: HoldingWait(id, i, waits, []))).Where(h => h.Wait is not null).ToList();
            var counted = held.Select(h => h.Job).ToList();
            if (counted.Count == 0 || !_longJobTold.TryAdd(id, 0))
            {
                continue;
            }
            var owner = job.OwnerName ?? job.Owner ?? "the node";
            var longest = counted.Max(q => JobOrder.Waited(q, now));
            var title = counted.Count == 1
                ? $"job {id} of {owner} has run {job.RanWords(now)}; a job behind it waited {Took(longest)}"
                : $"job {id} of {owner} has run {job.RanWords(now)}; {counted.Count} jobs wait, longest {Took(longest)}";
            var waiting = string.Join(", ", counted.Select(q => $"{q.Id} ({q.OwnerName ?? q.Owner ?? "the node"}, waited {Took(JobOrder.Waited(q, now))})"));
            // #262: the ring says how far the job is and the time left at its rate, when it reads them.
            var reading = job.ProgressSoFar() is { } words
                ? $" It reads {words}{(job.TimeLeftWords(now) is { } left ? $", {left}" : "")}."
                : "";
            // PIL2120: cancelling the job is not the whole answer when load outside pilot has some of the cores.
            var outside = held.Select(h => h.Wait?.OutsideCores).FirstOrDefault(c => c is not null) is { } cores
                ? $" Work outside pilot uses ~{JobFit.Cores(cores)} and is part of that wait."
                : "";
            state.RaiseCard(CardBin.Ring, LongJobKind, Verbs.JobTarget(id), title,
                $"`{job.Command}` is run by {owner}; {counted.Count} waiting past the window are held by it: {waiting}.{outside}{reading}",
                [new CardChoice { Label = $"Cancel job {id}", Verb = Verbs.CancelJob, Target = Verbs.JobTarget(id) }]);
        }
    }

    /// <summary>
    /// The wait by which the running job <paramref name="running"/> holds the queued job at <paramref name="at"/>, or null when it does not:
    /// its own wait when that names the job, else that of a queued job ahead which it names and which itself waits for the job. A job with
    /// no reason of its own waits behind the line, so it takes the wait of the first job ahead that the running job holds. Being one of
    /// several holders is enough; a job which holds only together with others is named by no wait (<see cref="Hold"/>).
    /// </summary>
    private Hold? HoldingWait(string running, int at, List<Hold?> waits, HashSet<int> seen)
    {
        if (!seen.Add(at))
        {
            return null;
        }
        var wait = waits[at];
        if (wait is not null && wait.Ids.Contains(running, StringComparer.Ordinal))
        {
            return wait;
        }
        return Enumerable.Range(0, at)
            .Where(i => wait is null || wait.Ids.Contains(_queue[i].Id, StringComparer.Ordinal))
            .Select(i => HoldingWait(running, i, waits, seen))
            .FirstOrDefault(found => found is not null);
    }

    /// <summary>
    /// A benchmark at the head of the queue that has waited past <see cref="BenchQuietWait"/> still waiting on a busy CPU or a running kept job (beside an ordinary job, the CPU is busy only by <see cref="OutsideBesideJobs"/>) rings its owner (a Ring card on the job, and a say) naming why and which jobs started ahead of it.
    /// It tells again, on the same card, once <see cref="BenchQuietWait"/> has passed since the last telling and another job has started ahead. The card closes when the bench starts
    /// or leaves the queue, or the CPU reads quiet; the bench keeps its place (the owner decides). With no job running, only a sample taken
    /// since the last one ended is read, and not the first of those; until then the card is neither raised, told again nor closed.
    /// </summary>
    private void CheckBenchBusy()
    {
        var head = _queue.Count > 0 && _queue[0].Kind == JobKind.Bench ? _queue[0] : null;
        foreach (var id in _benchWaits.Keys)
        {
            if (!_queue.Any(j => j.Id == id))
            {
                _benchWaits.TryRemove(id, out _);
            }
        }
        foreach (var card in state.Cards(openOnly: true).Where(c => c.Kind == BenchBusyKind).ToList())
        {
            if (head is null || card.Subject != Verbs.JobTarget(head.Id))
            {
                state.CloseCardsAbout(card.Subject, "the benchmark started or left the queue", BenchBusyKind);
            }
        }
        if (head is null)
        {
            return;
        }
        var subject = Verbs.JobTarget(head.Id);
        var cpuNow = MachineCpu is { } read ? read() : state.Machine()?.CpuPercent;
        var outside = OutsideCpu();
        var yields = BenchYields(head);
        // Load outside pilot keeps the CPU busy whether or not pilot's jobs run (they start behind a yielding bench); the total
        // reading only counts while nothing of pilot's runs, since otherwise it is pilot's own jobs the bench waits on. Beside an
        // ordinary job the load those jobs cause does not count either, as for giving way (the test hook gives no split).
        var rows = state.Jobs();
        var live = LiveRunning().Select(id => rows.FirstOrDefault(j => j.Id == id)).OfType<JobRow>().ToList();
        var kept = live.Where(j => j.Kept is not null).ToList();
        var ordinary = live.Count - kept.Count;
        // With no job running, the held sample from before a look found none still holds the job that ended (its end pumps at once), and
        // so does part of the first one after it: the card stays as it is until the second is in. A test hook's reading is current.
        if (live.Count == 0 && (MachineCpu is null || MachineOutsideCpu is null) && _idleSamples < 2)
        {
            return;
        }
        var counted = ordinary > 0 && MachineOutsideCpu is null && state.Machine() is { } machine ? OutsideBesideJobs(machine) : outside;
        var busy = (counted is { } o && o > BenchQuietCpu) || (ordinary == 0 && cpuNow is { } c && c > BenchQuietCpu);
        if (!busy && kept.Count == 0)
        {
            state.CloseCardsAbout(subject, "nothing holds the benchmark but jobs that end on their own", BenchBusyKind);
            return;
        }
        var at = time.GetUtcNow();
        if (head.QueuedAt is not { } queuedAt || at - queuedAt <= BenchQuietWait)
        {
            return;
        }
        var note = _benchWaits.GetOrAdd(head.Id, _ => new BenchWaitNote());
        var open = state.Cards(openOnly: true).FirstOrDefault(c => c.Kind == BenchBusyKind && c.Subject == subject);
        // A card from before a restart was a telling, one a person dismissed too: a new runner does not repeat it at once.
        note.ToldAt ??= state.Cards(openOnly: false).Where(c => c.Kind == BenchBusyKind && c.Subject == subject).Max(c => (DateTimeOffset?)(c.RungAgainAt ?? c.At));
        if (note.ToldAt is { } told && (at - told <= BenchQuietWait || note.Ahead.Count <= note.ToldCount))
        {
            return;
        }
        note.ToldAt = at;
        note.ToldCount = note.Ahead.Count;
        var parts = new List<string>();
        if (kept.Count > 0)
        {
            var each = kept.Select(k => $"{k.Id} (may run {Took(k.Timeout)})").ToList();
            parts.Add($"kept {(each.Count == 1 ? "job" : "jobs")} {(each.Count == 1 ? each[0] : string.Join(", ", each[..^1]) + " and " + each[^1])} {(each.Count == 1 ? "is" : "are")} running");
        }
        if (busy)
        {
            var names = state.Machine()?.OutsideNames() ?? [];
            var cpu = new List<string>();
            if (cpuNow is { } now)
            {
                cpu.Add($"the CPU is at {now:0}% now");
            }
            if (outside is { } share)
            {
                cpu.Add($"{share:0}% of it is outside pilot");
            }
            parts.Add((cpu.Count > 0 ? string.Join(", ", cpu) : "the CPU is busy") + (names.Length > 0 ? ", the busiest being " + string.Join(", ", names) : ""));
        }
        var why = string.Join("; ", parts);
        var waited = Took(at - queuedAt);
        var owner = head.OwnerName ?? head.Owner ?? "the node";
        var meanwhile = yields
            ? "Other jobs run meanwhile, and it starts once that ends."
            : $"Jobs behind it wait unless the load lasts {Took(YieldWindow(head))}, and it starts once it ends.";
        var ahead = note.AheadWords(queuedAt < _startedAt ? " since the node started" : "");
        var title = $"benchmark {head.Id} has waited {waited}: {why}";
        var detail = $"`{head.Command}` ({owner}) waits for {string.Join(" and for ", new[] { busy ? $"a quiet CPU ({BenchQuietCpu:0}% or less)" : null, kept.Count > 0 ? (kept.Count == 1 ? "a kept job to end" : "kept jobs to end") : null }.OfType<string>())}. {meanwhile} {ahead} Cancel the benchmark with `pilot job cancel {head.Id}` if it should not wait.";
        if (open is null)
        {
            // The cause is the benchmark: the title carries the time waited, and a person's dismissal holds through it (#853).
            state.RaiseCard(CardBin.Ring, BenchBusyKind, subject, title, detail, cause: head.Id);
        }
        else
        {
            // A card still held for an investigator stays marked so, or the look for stranded held cards would pass it by.
            state.UpdateCard(open.Id, title, Investigator.IsHeld(open.Detail) ? Investigator.HeldLead + detail : detail, open.Choices, open.Link);
            state.RingAgain(open.Id);
        }
        if (head.Owner is not null && Say is not null)
        {
            var text = $"Your benchmark {head.Id} (`{head.Command}`) has waited {waited}: {why}. {meanwhile} {ahead} Cancel it with 'pilot job cancel {head.Id}' if it should not wait.";
            var target = WakeTarget(head.Owner, head.OwnerName);
            _ = SayQuietlyAsync(new CommandRequest { Verb = Verbs.Say, Target = Verbs.SessionTarget(target), Args = [text], Who = LegWatch.Who });
        }
    }

    private async Task SayQuietlyAsync(CommandRequest request)
    {
        try
        {
            if (Say is { } say)
            {
                await say(request, _stopping);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The ring card already carries the news; a failed say is not worth more.
        }
    }

    /// <summary>
    /// Starts every waiting job the machine has room for. From the head while a job may start, as ever; when the job at the front
    /// waits only on a sibling-clone hold, the walk goes on down the queue and starts the first later jobs that can start now
    /// and share no clone with a held job passed over, so a job that builds nothing is not stuck behind a held head, and no
    /// job jumps a held one it shares clones with. The walk stops at the first job that waits for anything but a sibling hold
    /// (memory, a slot, a benchmark): a head waiting for memory must not be starved by smaller jobs slipping past it forever; past such a blocked
    /// head only a kept job (which takes no slot and no memory share) may start.
    /// A start fills a slot and changes memory, so the walk begins again after each one. A job started out of turn can still be
    /// running when the holder releases, so the head may then wait for a slot; once it no longer waits on a sibling hold it blocks the walk.
    /// </summary>
    private void StartWhatCan()
    {
        // One early answer: nothing starts while a reboot request stands (#916). BehindHeld and the walk below never see it.
        if (Reboot?.Stands == true)
        {
            return;
        }
        while (_queue.Count > 0)
        {
            var passed = new List<JobRow>();
            var passedClones = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var passedOrders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var at = -1;
            var blocked = false;
            for (var i = 0; i < _queue.Count; i++)
            {
                var job = _queue[i];
                // Behind a job that holds the whole queue, only a kept job still looks: it waits for no place an ordinary job waits for.
                if (blocked && job.Kept is null)
                {
                    continue;
                }
                var why = WhyWait(job);
                var shares = passed.Count > 0 && SiblingsFor(job).Any(passedClones.Contains);
                var orderHeld = OrderKey(job) is { } key && passedOrders.Contains(key);
                if (why is null && !shares && !orderHeld)
                {
                    at = i;
                    break;
                }
                // Held by a running build, or queued behind a held job it shares clones with: passed over, its clones stay claimed.
                if (why is not null && HoldsNothingBehindIt(job))
                {
                    continue;
                }
                var siblingOnly = why is null || WaitsOnlyOnAHold(job);
                if (!siblingOnly)
                {
                    blocked = true;
                    continue;
                }
                passed.Add(job);
                passedClones.UnionWith(SiblingsFor(job));
                if (OrderKey(job) is { } passedKey)
                {
                    passedOrders.Add(passedKey);
                }
            }
            if (at < 0)
            {
                return;
            }
            var next = _queue[at];
            _queue.RemoveAt(at);
            var step = passed.Count == 0
                ? null
                : $"started ahead of {passed.Count} held job{(passed.Count == 1 ? "" : "s")} ({string.Join(", ", passed.Select(j => j.Id))}) because it shares no sibling clone, build or session order with them";
            NoteRecheckQueued(next, null);
            // The total it is expected to reach is what the last run of the same command counted (#263): read once, at its start.
            if (Start(next with { State = JobState.Running, Step = step, StartedAt = time.GetUtcNow(), HoldIdleSince = null, TestsDone = 0, Progress = null, TestsTotal = TestProgress.Expected(state.LocalJobs(), next.Command) }) is { } failed)
            {
                var ended = next with { State = JobState.Failed, Error = $"it did not start: {failed}", EndedAt = time.GetUtcNow() };
                _tried[next.Id] = 0;
                state.PutJob(ended);
                Finish(ended, null);
                _ = TellAsync(ended, _stopping);
            }
            else
            {
                // Every benchmark it started from behind, not only the head: the next one's owner is told of it too.
                foreach (var waiting in _queue.Take(at).Where(j => j.Kind == JobKind.Bench))
                {
                    _benchWaits.GetOrAdd(waiting.Id, _ => new BenchWaitNote()).Ahead.Add(next.Id);
                }
            }
        }
    }

    /// <summary>
    /// Whether a job that waits holds nothing for the jobs behind it: a benchmark waiting for outside load to pass, or a GUI job waiting
    /// for the window. <see cref="StartWhatCan"/> walks past it without claiming its clones, and <see cref="BehindHeld"/> skips it, so
    /// the walk and the words about it cannot drift apart (PIL762).
    /// </summary>
    private bool HoldsNothingBehindIt(JobRow job) => BenchYields(job) || GuiHold(job) is not null;

    /// <summary>Whose queue order a job keeps: its owner (a check job, which has none, its flight and leg) and the checkout of its Cwd. Null when it has neither.</summary>
    private static string? OrderKey(JobRow job)
    {
        var who = job.Owner ?? (job.Flight is null ? null : $"{job.Flight}/{job.Leg}");
        return who is null ? null : $"{who}|{SiblingSet.CheckoutOf(job.Cwd)}";
    }

    /// <summary>The earlier queued job of the same owner in the same checkout that this one must start after. Null when none.</summary>
    private string? BehindOwn(int at, List<string?> whys)
    {
        var job = _queue[at];
        // Only when the order rule is what holds the job: it would otherwise start, and the earlier job is held on a sibling or a build.
        if (whys[at] is not null || OrderKey(job) is not { } key)
        {
            return null;
        }
        for (var i = 0; i < at; i++)
        {
            if (string.Equals(OrderKey(_queue[i]), key, StringComparison.OrdinalIgnoreCase)
                && (SiblingHold(_queue[i]) is not null || BuildHold(_queue[i]) is not null))
            {
                return $"waits behind job {_queue[i].Id}, queued earlier by this session in this plane";
            }
        }
        return null;
    }

    /// <summary>The queued job ahead of this one that is held and shares a sibling clone with it, so this one waits behind it. Null when none.</summary>
    private string? BehindHeld(int at, List<string?> whys)
    {
        var job = _queue[at];
        if (SiblingsFor(job) is not { Count: > 0 } mine)
        {
            return null;
        }
        // The clones the jobs ahead claim, as StartWhatCan does: a held job claims its own, and a job that would start but is passed over
        // (it shares a clone with a held job ahead, or keeps the session order of one) claims its own too, so a job behind it waits for it (PIL762).
        var claimed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var orders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < at; i++)
        {
            var ahead = _queue[i];
            var theirs = SiblingsFor(ahead);
            var orderHeld = OrderKey(ahead) is { } key && orders.Contains(key);
            var claims = whys[i] is not null ? !HoldsNothingBehindIt(ahead) : orderHeld || theirs.Any(claimed.Contains);
            if (!claims)
            {
                continue;
            }
            claimed.UnionWith(theirs);
            if (OrderKey(ahead) is { } aheadKey)
            {
                orders.Add(aheadKey);
            }
            var shared = theirs.Where(c => mine.Contains(c, StringComparer.OrdinalIgnoreCase)).Select(Path.GetFileName).ToList();
            if (shared.Count > 0)
            {
                return $"waits behind job {ahead.Id}, which shares its clone{(shared.Count == 1 ? "" : "s")} {string.Join(", ", shared)}";
            }
        }
        return null;
    }

    /// <summary>
    /// Puts the waiting jobs in start order on every dispatch, so a priority set while a job waits, or the wait bound passing,
    /// takes effect: benchmarks stay ahead in their own order, the rest by <see cref="JobOrder"/> (rank, queued at, id).
    /// </summary>
    private void ReorderQueue()
    {
        if (_queue.Count < 2)
        {
            return;
        }
        var benches = _queue.Where(j => j.Kind == JobKind.Bench).ToList();
        var others = JobOrder.Sort(_queue.Where(j => j.Kind != JobKind.Bench), state.Flights(), state.Admission(), time.GetUtcNow());
        _queue.Clear();
        _queue.AddRange(benches);
        _queue.AddRange(others);
    }

    // The group members the tree of a job is read with: its group's, found by the row's log path; null where there is no reading.
    private IReadOnlyList<int>? GroupMembersOf(string id) =>
        state.Jobs().FirstOrDefault(j => j.Id == id) is { } job ? MembersOf(Launcher.ReadGroup(id, job.LogPath, job.Pid)) : null;

    private static IReadOnlyList<int>? MembersOf(DetachedGroupMembers? group) => group is { Found: true } ? group.ProcessIds : null;

    // One look at the CPU a job's tree has used, for a caller's own tally (the dispatcher's and each watch's are apart).
    private TimeSpan? CpuOf(JobRow job, int pid, ProcessTreeCpu.Tally tally) =>
        ProcessTreeCpu.Of(pid, tally, () => Launcher.ReadGroup(job.Id, job.LogPath, pid), CpuTable);

    /// <summary>
    /// A running job that has used next to no CPU for <see cref="IdleWindow"/> while others queue behind it raises one
    /// For-you card, closed when the job ends or the queue empties; a card closed because the queue emptied is not raised again
    /// in the same idle stretch (#2093). The heuristic in <see cref="SleepOnly"/> misses some
    /// sleeps (a script that polls), and this catches only those whose CPU stays under <see cref="IdleCpu"/> in the window:
    /// a group reading counts every ended poll's CPU too, so a script that polls by starting a program can pass the bar.
    /// </summary>
    private void CheckIdle()
    {
        var now = time.GetUtcNow();
        foreach (var gone in _cpuMarks.Keys.Where(id => !_running.ContainsKey(id)).ToList())
        {
            _cpuMarks.Remove(gone);
            _cpuTallies.Remove(gone);
            state.CloseCardsAbout(Verbs.JobTarget(gone), "the job ended", IdleKind);
        }
        var paused = state.Jobs().Where(j => j.PausedAt is not null).Select(j => j.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var id in _running.Keys)
        {
            if (paused.Contains(id))
            {
                // Frozen is not idle: its window starts again when it is resumed.
                _cpuMarks.Remove(id);
                continue;
            }
            if (state.Jobs().FirstOrDefault(j => j.Id == id) is { Kept: not null })
            {
                // A kept job is meant to hold on all night, and may sit on its own GPU lock: it is never idle.
                _cpuMarks.Remove(id);
                continue;
            }
            if (state.Jobs().FirstOrDefault(j => j.Id == id) is { Gui: true })
            {
                // A window waits on the person; its timeout is its guard.
                _cpuMarks.Remove(id);
                continue;
            }
            var subject = Verbs.JobTarget(id);
            var read = JobCpu ?? (jobId =>
            {
                if (!_running.TryGetValue(jobId, out var p))
                {
                    return null;
                }
                if (!_cpuTallies.TryGetValue(jobId, out var tally))
                {
                    _cpuTallies[jobId] = tally = new ProcessTreeCpu.Tally();
                }
                return state.Jobs().FirstOrDefault(j => j.Id == jobId) is { } row ? CpuOf(row, p.Pid, tally) : null;
            });
            if (read(id) is not { } cpu)
            {
                continue;
            }
            var progress = state.Jobs().FirstOrDefault(j => j.Id == id)?.Progress;
            // A reading that fell means a process ended: that is work too, so the window starts again.
            if (!_cpuMarks.TryGetValue(id, out var mark) || cpu < mark.Last || cpu - mark.Cpu >= IdleCpu)
            {
                // It has worked since the window began: the window starts again.
                _cpuMarks[id] = new IdleMark(now, cpu, cpu);
                state.CloseCardsAbout(subject, "the job used CPU again", IdleKind);
            }
            else if (progress is { MovedAt: { } moved } && moved > mark.At)
            {
                // #262: the job reported progress since the window began (a GPU run reads near idle): it works, so the window starts again.
                _cpuMarks[id] = new IdleMark(now, cpu, cpu);
                state.CloseCardsAbout(subject, "the job reported progress", IdleKind);
            }
            else if (Remember(id, mark, cpu) && _queue.Count == 0)
            {
                state.CloseCardsAbout(subject, NothingWaitsOutcome, IdleKind);
                if (mark.Raised)
                {
                    _cpuMarks[id] = _cpuMarks[id] with { NothingWaited = true };
                }
            }
            else if (!mark.NothingWaited && now - mark.At >= IdleWindow && state.Jobs().FirstOrDefault(j => j.Id == id) is { } job)
            {
                var waiting = string.Join(", ", _queue.Select(q => $"{q.Id} ({q.OwnerName ?? q.Owner ?? "the node"})"));
                // #1920: the title carries the idle time, so it differs at every look; the dismissal is keyed by the job instead (a key
                // with the window's start, mark.At, would ring again after a restart, since the mark is in memory only). Another job
                // has another subject and so its own card. A card the node closed because nothing waited is no dismissal, but it is not
                // raised again for this stretch (#2093); the next stretch has a card of its own.
                // This card is raised For you, never to the ring, so Investigator.Holds never holds it and Investigator.QuietCard never
                // closes one: an investigator's quiet outcome on a job-idle card cannot happen today. If job-idle ever goes to the ring,
                // widen NodeState.IsInvestigatorsSettling to job subjects.
                var raised = state.RaiseCard(CardBin.ForYou, IdleKind, subject, $"job {id} holds the slot but has used next to no CPU for {Took(now - mark.At)}",
                    $"`{job.Command}` is run by {job.OwnerName ?? job.Owner ?? "the node"}; {_queue.Count} wait behind it: {waiting}. {LastReading(progress, now)} It may only be waiting on something; the owner can wait with `pilot leg wait` instead.",
                    [new CardChoice { Label = "Cancel the job", Verb = Verbs.CancelJob, Target = subject }],
                    summary: $"Job {id} holds the machine's slot and does almost nothing while {_queue.Count} wait behind it: cancel it if it is only waiting.",
                    cause: subject);
                // A dismissed job's raise returns the closed card: that stretch raised none.
                if (raised.State == CardState.Open)
                {
                    _cpuMarks[id] = _cpuMarks[id] with { Raised = true };
                }
            }
        }
    }

    /// <summary>What the job-idle card says of the progress reading: the last one and how long ago it moved, or that the job reported none (#262).</summary>
    private static string LastReading(JobProgress? progress, DateTimeOffset now) =>
        progress is { MovedAt: { } moved } && progress.Words() is { } words
            ? $"Its last progress reading, {words}, moved {Took(now - moved)} ago."
            : "The job reported no progress.";

    /// <summary>Notes the latest reading beside the window's mark, so a later one that is lower shows a process ended. Always true.</summary>
    private bool Remember(string id, IdleMark mark, TimeSpan cpu)
    {
        _cpuMarks[id] = mark with { Last = cpu };
        return true;
    }

    /// <summary>A waiting run of the same owner with the same command and folder as <paramref name="newer"/>; never a check or a bench, never one that started.</summary>
    private static bool Coalesces(JobRow waiting, JobRow newer) =>
        waiting is { Kind: JobKind.Run, State: JobState.Queued, Owner: not null }
        && waiting.Owner == newer.Owner
        && waiting.Command == newer.Command
        && string.Equals(waiting.Cwd, newer.Cwd, StringComparison.OrdinalIgnoreCase);

    private void CancelBeforeItsTurn(JobRow job, string who, string? dropped = null)
    {
        // A dropped job (its worker went around or ended) leaves the queue told: nobody is woken for it (#327).
        var cancelled = dropped is null
            ? job with { State = JobState.Cancelled, Error = $"cancelled by {who} before its turn", Step = null, EndedAt = time.GetUtcNow() }
            : job with { State = JobState.Cancelled, Error = $"dropped: {dropped}", Step = null, EndedAt = time.GetUtcNow(), Told = true };
        _tried[job.Id] = 0;
        state.PutJob(cancelled);
        _siblings.TryRemove(job.Id, out _);
        Finish(cancelled, null);
        if (dropped is null)
        {
            _ = TellAsync(cancelled, _stopping);
        }
    }

    /// <summary>
    /// Why a job may not start now, or null when it may. With nothing running it always may (when a slot is allowed at all):
    /// the only memory it could wait for is what its own queue's jobs hold, and a head that waits for memory nothing will
    /// free is a queue that never moves. Otherwise it starts when the machine has free what its kind of command needs.
    /// </summary>
    private string? WhyWait(JobRow job, bool ignoreSibling = false, bool ignoreBuild = false, bool ignoreHolds = false) =>
        WaitOf(job, ignoreSibling, ignoreBuild, ignoreHolds)?.Text;

    /// <summary>
    /// A reason a job waits, with the ids of the jobs it waits for (none for a flight on hold, max-jobs 0, a benchmark waiting for load
    /// outside pilot, or a wait for cores that no running job holds alone). Under auto, a wait for cores only names a running job when the
    /// cores would be there without it, so jobs which hold a waiter only together are no holders: cancelling one would not start it
    /// (<see cref="JobFit.Holders"/>). <paramref name="OutsideCores"/> are the cores used outside pilot when the text names them, else null.
    /// </summary>
    private sealed record Hold(string Text, IReadOnlyList<string> Ids, double? OutsideCores = null);

    /// <summary>The one place that decides why a job waits: <see cref="WhyWait"/> is its text, the long-job ring reads the ids.</summary>
    private Hold? WaitOf(JobRow job, bool ignoreSibling = false, bool ignoreBuild = false, bool ignoreHolds = false)
    {
        if (job.Kept is not null)
        {
            // A kept job (PIL653) takes none of the load rules' places and starts whatever the free memory: only a benchmark's hold and the
            // sibling and build holds, which are about files and not load, apply to it as to any job.
            return BenchWait(job) ?? (!ignoreSibling ? SiblingWait(job) : null) ?? (!ignoreBuild ? BuildWait(job) : null);
        }
        if (job.Kind == JobKind.Bench)
        {
            var cpuNow = MachineCpu is { } read ? read() : state.Machine()?.CpuPercent;
            var meanwhile = BenchYields(job) ? "; other jobs run meanwhile" : "";
            var live = LiveRunning();
            Hold? outsideWait = null;
            if (OutsideCpu() is { } outside && outside > BenchQuietCpu)
            {
                var names = state.Machine()?.OutsideProcesses.Where(p => p.CpuPercent >= 1).Take(MachineRow.OutsideNamed).Select(p => p.Name).ToArray() ?? [];
                var now = cpuNow is { } c ? $"{c:0}% now, " : "";
                var who = names.Length > 0 ? ": " + string.Join(", ", names) : "";
                outsideWait = new Hold($"a benchmark waits for a quiet CPU ({now}{outside:0}% outside pilot{who}; {BenchQuietCpu:0}% at most){meanwhile}", []);
                // Named while the benchmark gives way on it; a load that has not lasted is named only when no job runs.
                if (OutsideLasted(job))
                {
                    return outsideWait;
                }
            }
            if (live.Count > 0)
            {
                // Named, not "another job" (PIL759's review, #762): a benchmark behind a benchmark says which one it waits for.
                // A paused job is frozen and uses no CPU, so it is no one the bench waits for (PIL2009).
                var rows = state.Jobs();
                var keptRows = live.Select(id => rows.FirstOrDefault(j => j.Id == id)).OfType<JobRow>().Where(j => j.Kept is not null).ToList();
                var ids = live.Where(id => keptRows.All(k => k.Id != id)).ToList();
                if (keptRows.Count == 0)
                {
                    return new Hold(rows.FirstOrDefault(j => j.Kind == JobKind.Bench && ids.Contains(j.Id)) is { } bench
                        ? $"a benchmark runs alone: benchmark {bench.Id} is running"
                        : ids.Count == 1 ? $"a benchmark runs alone: job {ids[0]} is running"
                        : $"a benchmark runs alone: {ids.Count} jobs are running ({string.Join(", ", ids.Take(3))}{(ids.Count > 3 ? " and more" : "")})", ids);
                }
                var parts = new List<string>();
                if (rows.FirstOrDefault(j => j.Kind == JobKind.Bench && ids.Contains(j.Id)) is { } running)
                {
                    parts.Add($"benchmark {running.Id} is running");
                }
                else if (ids.Count == 1)
                {
                    parts.Add($"job {ids[0]} is running");
                }
                else if (ids.Count > 1)
                {
                    parts.Add($"{ids.Count} jobs are running ({string.Join(", ", ids.Take(3))}{(ids.Count > 3 ? " and more" : "")})");
                }
                parts.AddRange(keptRows.Select(k => $"kept job {k.Id} is running, may run {Took(k.Timeout)}"));
                // The ids are the kept jobs only: cancelling an ordinary job would not start a bench that still waits for a kept one.
                return new Hold($"a benchmark waits: {string.Join("; ", parts)}; other jobs run meanwhile", [.. keptRows.Select(k => k.Id)]);
            }
            return outsideWait ?? (cpuNow is { } cpu && cpu > BenchQuietCpu
                ? new Hold($"a benchmark waits for a quiet CPU ({cpu:0}% now, {BenchQuietCpu:0}% at most){meanwhile}", [])
                : null);
        }
        if (BenchWait(job) is { } holds)
        {
            return holds;
        }
        if (GuiWait(job) is { } guiHeld)
        {
            return guiHeld;
        }
        if (!ignoreHolds && FlightWait(job) is { } flightHeld)
        {
            return flightHeld;
        }
        if (!ignoreHolds && RepoWait(job) is { } repoHeld)
        {
            return repoHeld;
        }
        if (!ignoreHolds && HeavyWait(job) is { } heavyHeld)
        {
            return heavyHeld;
        }
        if (!ignoreSibling && SiblingWait(job) is { } shared)
        {
            return shared;
        }
        if (!ignoreBuild && BuildWait(job) is { } building)
        {
            return building;
        }
        // A running kept job holds no slot and counts as nothing running: as a process outside pilot does, it must not stall the queue all night.
        var counted = CountedRunning();
        if (counted.Count >= MaxRunning)
        {
            var slots = MaxRunning == 1 ? "another job is running" : $"{counted.Count} jobs are running, {MaxRunning} at a time";
            // max-jobs 0 is no job's doing: no running job holds the waiter.
            return new Hold($"{slots}; {Needs(job)}", MaxRunning <= 0 ? [] : counted);
        }
        if (counted.Count == 0)
        {
            return null;
        }
        // Deliberate: for memory every counted running job is a holder, even when the free memory went to a process outside pilot.
        // Cores are judged per job (PIL2120): only a job without which they would be there holds the waiter, not one beside load outside pilot.
        if (Auto)
        {
            return FitWait(job, counted);
        }
        var estimate = EstimateOf(job);
        var need = Math.Max(estimate.Bytes, MinFreeMemory);
        return FreeMemory() is { } free && free < need
            ? new Hold($"waiting for {MemoryEstimate.Gigabytes(need)} of free memory ({Basis(estimate, need)}; {MemoryEstimate.Gigabytes(free)} now)", counted)
            : null;
    }

    /// <summary>The running jobs the load rules count: every one but a kept job, which takes no slot, share or heavy place and is not judged against them.</summary>
    internal List<string> CountedRunning()
    {
        var kept = state.Jobs().Where(j => j.Kept is not null).Select(j => j.Id).ToHashSet(StringComparer.Ordinal);
        return [.. _running.Keys.Where(id => !kept.Contains(id))];
    }

    /// <summary>Whether a job in a plane builds into the plane's own artifacts (<see cref="NodeSettings.JobPlaneOutputKey"/>); off unless set on, live.</summary>
    public bool PlaneOutput
    {
        get => _planeOutput;
        set
        {
            if (_planeOutput == value)
            {
                return;
            }
            _planeOutput = value;
            // A queued job's set was worked out under the old value; a running job started with it and keeps it. Forget the
            // queued ones' sets, or a plane job cached as [] with the setting on would build into the sibling obj unlocked.
            foreach (var id in _siblings.Keys.Where(id => !_running.ContainsKey(id)).ToList())
            {
                _siblings.TryRemove(id, out _);
            }
        }
    }

    private bool _planeOutput = NodeSettings.JobPlaneOutputDefault;

    /// <summary>Whether a job in a plane builds through the content-keyed build cache (<see cref="NodeSettings.JobBuildCacheKey"/>, a trial); off unless set on, live.</summary>
    public bool BuildCache { get; set; } = NodeSettings.JobBuildCacheDefault;

    /// <summary>The cache root, <c>&lt;data folder&gt;\build-cache</c>.</summary>
    public string BuildCacheRoot => Flights.BuildCache.RootIn(options.DataFolder);

    // A seed is marked by its job id, and the mark goes when the job ends; between queueing and the id it is known by folder and command.
    private readonly ConcurrentDictionary<string, byte> _seeds = new();
    private readonly ConcurrentDictionary<(string Cwd, string Command), byte> _seedsQueueing = new();

    private bool IsSeed(JobRow job) => _seeds.ContainsKey(job.Id) || _seedsQueueing.ContainsKey((job.Cwd, job.Command));

    /// <summary>
    /// Queues the node's own seed build (<see cref="BuildSeed"/>) of a main clone: an ordinary below-normal job through the queue, owned by
    /// no session, that gets the build cache's variables and cached form though its folder is no plane. Null when queued, else why not.
    /// </summary>
    public string? QueueSeed(string cwd, string command)
    {
        _seedsQueueing[(cwd, command)] = 0;
        try
        {
            var result = Run(new CommandRequest { Verb = Verbs.Run, Target = Verbs.NodeTarget, Args = [cwd, "0", command], Who = BuildSeed.Who });
            if (result.Error is null && result.Made is { } id)
            {
                _seeds[id] = 0;
            }
            return result.Error;
        }
        finally
        {
            _seedsQueueing.TryRemove((cwd, command), out _);
        }
    }

    /// <summary>Where Visual Studio's MSBuild is; settable so a test gives one without a machine that has it.</summary>
    public Func<string?> MsBuild { get; set; } = Flights.BuildCache.LocateMsBuild;

    /// <summary>The clones a job's build compiles; settable so a test can give fixed sets. Answered once per job, kept until it ends.</summary>
    public Func<JobRow, IReadOnlyCollection<string>>? SiblingsOf { get; set; }

    private IReadOnlyCollection<string> SiblingsOfJob(JobRow job) => SiblingsOf is { } given ? given(job) : SiblingSet.Of(job.Command, job.Cwd, SiblingSource(job));

    /// <summary>
    /// Whether <paramref name="job"/> runs in the plane of a flight marked to build on sibling source (<see cref="FlightRow.SiblingSource"/>,
    /// the <c>pilot: sibling source</c> label): such a job gets <c>UseLocalSiblings=true</c>, which opens pilot's plane probe to the
    /// clones, and holds them. Every other plane builds on the published packages, as CI does (PIL802).
    /// </summary>
    private bool SiblingSource(JobRow job) =>
        job.Flight is { } code
        && Flights.PlaneOutput.PlaneOf(job.Cwd) is not null
        && state.Flights().FirstOrDefault(f => f.Code == code) is { SiblingSource: true };

    /// <summary>The variables the node adds to <paramref name="job"/>'s environment: the plane's output variables, and <c>UseLocalSiblings=true</c> for a sibling-source flight's plane job.</summary>
    internal Dictionary<string, string> EnvironmentOf(JobRow job)
    {
        var variables = new Dictionary<string, string>(Flights.PlaneOutput.Variables(PlaneOutput, job.Cwd), StringComparer.Ordinal);
        if (SiblingSource(job))
        {
            variables[Flights.PlaneOutput.UseLocalSiblings] = "true";
        }
        foreach (var (name, value) in Flights.BuildCache.Variables(BuildCache, job.Cwd, BuildCacheRoot, IsSeed(job)))
        {
            variables[name] = value;
        }
        if (job.ExtraEnvironment is { } extra)
        {
            foreach (var (name, value) in extra)
            {
                variables[name] = value;
            }
        }
        return variables;
    }

    /// <summary>The names a GUI job's environment carries beyond an ordinary job's: DIR.Lib#242's two, and the artifacts directory.</summary>
    public const string InspectorVariable = "DIR_INSPECTOR";
    public const string InspectorTokenVariable = "DIR_INSPECTOR_TOKEN";
    public const string ArtifactsVariable = "PILOT_JOB_ARTIFACTS";

    /// <summary>The row with what its artifacts directory holds, read as it ends; a job with no such directory is unchanged.</summary>
    private JobRow WithArtifacts(JobRow ended)
    {
        var (files, note) = JobArtifacts.Collect(ArtifactsOf(ended), ArtifactByteLimit);
        return files is null && note is null ? ended : ended with { Artifacts = files, ArtifactsNote = note };
    }

    /// <summary>The artifacts directory of a job: beside its log, named by its id.</summary>
    internal static string ArtifactsOf(JobRow job) => Path.Combine(Path.GetDirectoryName(job.LogPath) ?? "", $"{job.Id}.artifacts");

    /// <summary>
    /// A GUI job's launch-only variables: the inspector switch with a fresh token per start (never stored, journalled or logged),
    /// and a new empty artifacts directory.
    /// </summary>
    private static void AddGuiEnvironment(JobRow job, Dictionary<string, string> variables)
    {
        var artifacts = ArtifactsOf(job);
        if (Directory.Exists(artifacts))
        {
            Directory.Delete(artifacts, recursive: true);
        }
        Directory.CreateDirectory(artifacts);
        variables[InspectorVariable] = "1";
        variables[InspectorTokenVariable] = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        variables[ArtifactsVariable] = artifacts;
    }

    /// <summary>The clones <paramref name="job"/> would hold while it builds, as the queue asks for them; internal so a test can read it without running the job.</summary>
    internal IReadOnlyCollection<string> HeldBy(JobRow job) => SiblingsOfJob(job);

    private readonly ConcurrentDictionary<string, IReadOnlyCollection<string>> _siblings = new(StringComparer.Ordinal);

    private IReadOnlyCollection<string> SiblingsFor(JobRow job)
    {
        if (_siblings.TryGetValue(job.Id, out var known))
        {
            return known;
        }
        IReadOnlyCollection<string> set;
        try
        {
            // A plane job that builds into the plane's own artifacts shares nothing to hold (job-plane-output).
            set = PlaneOutput && Flights.PlaneOutput.PlaneOf(job.Cwd) is not null ? [] : SiblingsOfJob(job);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            set = [];
        }
        return _siblings[job.Id] = set;
    }

    /// <summary>Why a job may not start beside the running ones: its build shares a sibling clone with one of them. Null when it shares none.</summary>
    private string? SiblingHold(JobRow job) => SiblingWait(job)?.Text;

    private Hold? SiblingWait(JobRow job)
    {
        if (_running.IsEmpty || SiblingsFor(job) is not { Count: > 0 } mine)
        {
            return null;
        }
        foreach (var id in _running.Keys.Order(StringComparer.Ordinal))
        {
            // A job past its build has let its clones go (PIL724).
            if (_released.ContainsKey(id))
            {
                continue;
            }
            var holder = state.Jobs().FirstOrDefault(j => j.Id == id);
            var theirs = SiblingsFor(holder ?? job with { Id = id });
            var shared = mine.Where(m => theirs.Contains(m, StringComparer.OrdinalIgnoreCase)).Select(Path.GetFileName).ToList();
            if (shared.Count > 0)
            {
                var owner = holder is { } row ? row.OwnerName ?? row.Owner ?? "the node" : "the node";
                return new Hold($"waiting for job {id}'s build of the sibling clone{(shared.Count == 1 ? "" : "s")} {string.Join(", ", shared)} ({owner}){RemainingOf(holder)}", [id]);
            }
        }
        return null;
    }

    /// <summary>
    /// Why a job that only consumes a build (every dotnet test or run in it has <c>--no-build</c>) may not start: a job that builds
    /// is running in its checkout, or is queued ahead of it there, by any owner. Null for any other job or when no build is pending.
    /// A running build whose job has no sibling set is never marked past its build, so it holds until the whole job ends (the safe side).
    /// </summary>
    private string? BuildHold(JobRow job) => BuildWait(job)?.Text;

    private Hold? BuildWait(JobRow job)
    {
        if (job.Kind == JobKind.Bench || !SiblingSet.OnlyConsumesBuild(job.Command, job.Cwd))
        {
            return null;
        }
        var root = SiblingSet.CheckoutOf(job.Cwd);
        bool BuildsHere(JobRow j) => j.Id != job.Id
            && string.Equals(SiblingSet.CheckoutOf(j.Cwd), root, StringComparison.OrdinalIgnoreCase)
            && SiblingSet.BuildsAny(j.Command, j.Cwd);
        foreach (var id in _running.Keys.Order(StringComparer.Ordinal))
        {
            // A job past its build has let go of it.
            if (!_released.ContainsKey(id) && state.Jobs().FirstOrDefault(j => j.Id == id) is { } row && BuildsHere(row))
            {
                return new Hold($"waits for {id}, the build of this plane", [id]);
            }
        }
        foreach (var ahead in _queue)
        {
            if (ahead.Id == job.Id)
            {
                break;
            }
            if (BuildsHere(ahead))
            {
                return new Hold($"waits for {ahead.Id}, the build of this plane", [ahead.Id]);
            }
        }
        return null;
    }

    /// <summary>
    /// Why a job may not start while another job of its repo runs: one job per repo at a time, whatever max-jobs allows across
    /// repos. Two Pilot.Node.Tests runs of two pilot flights ran at once with max-jobs 2 and took the machine (SE1, 2026-11-09);
    /// the owner: "having 2 jobs didn't mean two jobs of the same PIL/TIA can run". Null when no job of its repo is running.
    /// </summary>
    private string? RepoHold(JobRow job) => RepoWait(job)?.Text;

    private Hold? RepoWait(JobRow job)
    {
        if (JobsPerRepo <= 0 || job.Kept is not null || SiblingSet.RepoOf(job.Cwd) is not { } repo)
        {
            return null;
        }
        var same = CountedRunning().Order(StringComparer.Ordinal)
            .Where(id => id != job.Id && state.Jobs().FirstOrDefault(j => j.Id == id) is { } row
                && string.Equals(SiblingSet.RepoOf(row.Cwd), repo, StringComparison.OrdinalIgnoreCase))
            .ToList();
        return same.Count >= JobsPerRepo
            ? new Hold($"{(JobsPerRepo == 1 ? "one job" : $"{JobsPerRepo} jobs")} per repo: {string.Join(", ", same)} of {Path.GetFileName(repo)} {(same.Count == 1 ? "is" : "are")} running", same)
            : null;
    }

    /// <summary>
    /// Why a job of a flight on hold may not start: a held flight loads the machine no more (the owner's "hold all flights" left PIL895's
    /// whole-suite run going, 2026-11-09). A leg's check waits as any job does; the release lets it start. Null for a flight not held.
    /// </summary>
    private string? FlightHold(JobRow job) => FlightWait(job)?.Text;

    private Hold? FlightWait(JobRow job) =>
        job.Flight is { } code && state.Flights().FirstOrDefault(f => f.Code == code) is { OnHold: { } hold }
            ? new Hold($"its flight {code} is on hold ({hold.Reason})", []) : null;

    /// <summary>
    /// Why a heavy job (a test run, or a build of a solution or a test project) may not start while another heavy job runs on this
    /// machine, of any repo: max-jobs 2 means two jobs, never two heavy suites (the owner, 2026-11-09). Light jobs run beside one.
    /// </summary>
    private string? HeavyHold(JobRow job) => HeavyWait(job)?.Text;

    private Hold? HeavyWait(JobRow job)
    {
        if (!OneHeavyAtATime || job.Kept is not null || !IsHeavy(job.Command))
        {
            return null;
        }
        // One reading for the whole decision (it reads /proc/meminfo on Linux, and this runs per queued heavy job on every pump).
        var free = HeavyMemoryFloor > 0 ? FreeMemory() : null;
        foreach (var id in CountedRunning().Order(StringComparer.Ordinal))
        {
            // Machine-wide while memory is low (#1396): below the floor one heavy job of any repo runs.
            if (id != job.Id && free is { } lowFree && lowFree < HeavyMemoryFloor
                && state.Jobs().FirstOrDefault(j => j.Id == id) is { } other && IsHeavy(other.Command))
            {
                return new Hold($"one heavy job on the machine while memory is low: {id} is running a test run or a solution build, {MemoryEstimate.Gigabytes(lowFree)} free is under heavy-memory {MemoryEstimate.Gigabytes(HeavyMemoryFloor)}", [id]);
            }
            // Per repo only: another repo's heavy job runs beside it (owner, 2026-11-10: "we can run 4 jobs of diff repos in parallel, the
            // rule was only that it shouldn't run 4 pilot heavies or 4 tianwen heavies"); one pilot build held nine jobs of three repos.
            if (id != job.Id && state.Jobs().FirstOrDefault(j => j.Id == id) is { } row && IsHeavy(row.Command)
                && string.Equals(SiblingSet.RepoOf(row.Cwd), SiblingSet.RepoOf(job.Cwd), StringComparison.OrdinalIgnoreCase))
            {
                // PIL986: with auto per repo on, two heavy jobs of a repo run together when the runs of both kinds say what they take
                // (the fit is judged in WhyWait); a kind with no history keeps the one heavy job per repo. Never in one checkout when
                // either builds: two builds of a plane write the same obj and bin, and a build overwrites the DLLs a --no-build test
                // host holds (MSB3021, CS2012; pilot #737). Another plane of the repo, or two jobs that only consume a build, may run together.
                if (AutoJobsPerRepo && NeedOf(job).HasHistory && NeedOf(row).HasHistory)
                {
                    var sameCheckout = string.Equals(SiblingSet.CheckoutOf(job.Cwd), SiblingSet.CheckoutOf(row.Cwd), StringComparison.OrdinalIgnoreCase);
                    if (!sameCheckout || (SiblingSet.OnlyConsumesBuild(job.Command, job.Cwd) && SiblingSet.OnlyConsumesBuild(row.Command, row.Cwd)))
                    {
                        continue;
                    }
                    return new Hold($"one heavy job of a plane at a time: {id} is running a test run or a build in this plane, and one of the two builds it", [id]);
                }
                return new Hold($"one heavy job of a repo at a time: {id} is running a test run or a solution build of it", [id]);
            }
        }
        return null;
    }

    /// <summary>Whether a job's command runs tests or builds a solution or a test project: the jobs two of which take the machine.</summary>
    internal static bool IsHeavy(string command) => DotnetCommand.IsHeavyLine(command);

    // Jobs that have let go of their sibling clones, once and for good: their tree moved past the last building segment.
    private readonly ConcurrentDictionary<string, byte> _released = new(StringComparer.Ordinal);

    /// <summary>
    /// Whether a job's process tree shows it past its last building segment. Settable so a test can say so without real processes.
    /// The default reads the command lines of the tree's processes below the wrapper.
    /// </summary>
    public Func<JobRow, JobTree.Reading, bool> PastBuild { get; set; } = (job, reading) =>
        SiblingSet.PastBuild(job.Command, job.Cwd, reading.Tree.Where(p => p.Depth > 0).Select(p => ProcessDetails.Read(p.Pid).CommandLine));

    /// <summary>Lets go of a job's clones once its tree is past its build, and wakes the queue. Returns true when it did.</summary>
    private void ReleaseIfPastBuild(JobRow job, JobTree.Reading reading)
    {
        if (_released.ContainsKey(job.Id) || SiblingsFor(job).Count == 0)
        {
            return;
        }
        bool past;
        try
        {
            past = PastBuild(job, reading);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return;
        }
        if (!past || !_released.TryAdd(job.Id, 0))
        {
            return;
        }
        lock (_rowLock)
        {
            if (state.Jobs().FirstOrDefault(j => j.Id == job.Id) is { PausedAt: null, State: JobState.Running } current)
            {
                state.PutJob(current with { Step = "build done, sibling clones released" });
            }
        }
        Pump();
    }

    /// <summary>The step's tag for a running job: it holds the sibling clones, or has released them; empty for a job with no clones.</summary>
    private string HoldTag(JobRow job) =>
        SiblingsFor(job).Count == 0 ? "" : _released.ContainsKey(job.Id) ? "[clones released] " : "[holds clones] ";

    /// <summary>What a holder's build has left, from how long the same kind of job took before; empty when there is no history.</summary>
    private string RemainingOf(JobRow? holder)
    {
        if (holder?.MemoryKey is not { } key)
        {
            return "";
        }
        var took = state.Jobs()
            .Where(j => j.State == JobState.Succeeded && j.MemoryKey == key && j.EndedAt is not null)
            .OrderByDescending(j => j.EndedAt)
            .Take(5)
            .Select(j => j.EndedAt is { } end ? (end - j.StartedAt - j.PausedFor - j.SleptFor).Ticks : null as long?)
            .OfType<long>()
            .ToList();
        if (took.Count == 0)
        {
            return "";
        }
        var left = TimeSpan.FromTicks(JobMemory.Median(took)) - (time.GetUtcNow() - holder.StartedAt - holder.SleptFor);
        return left > TimeSpan.Zero ? $", about {Took(left)} left by past runs" : ", past runs say it is nearly done";
    }

    /// <summary>Why a job other than a benchmark may not start: a benchmark runs, or heads the queue waiting for quiet. Null when none does.</summary>
    private string? BenchHold(JobRow job) => BenchWait(job)?.Text;

    private Hold? BenchWait(JobRow job)
    {
        if (job.Kind == JobKind.Bench)
        {
            return null;
        }
        var bench = state.Jobs().FirstOrDefault(j => j.Kind == JobKind.Bench && j.State == JobState.Running && _running.ContainsKey(j.Id))
            ?? (_queue.Count > 0 && _queue[0].Kind == JobKind.Bench && !BenchYields(_queue[0]) ? _queue[0] : null);
        return bench is null ? null : new Hold($"a benchmark ({bench.Id}) holds the node", [bench.Id]);
    }

    /// <summary>The CPU share not pilot's: the test hook, else the node's machine sample; null when not read.</summary>
    private double? OutsideCpu() => MachineOutsideCpu is { } read ? read() : state.Machine()?.OutsideCpuPercent;

    /// <summary>
    /// <see cref="OutsideCpu"/> less the load that gives way to a job at <paramref name="priority"/> (<see cref="JobFit.OutsidePercent"/>).
    /// The test hook gives no split, so it counts whole.
    /// </summary>
    private double? OutsideCpuFor(JobPriority priority) => MachineOutsideCpu is { } read ? read()
        : state.Machine() is { } machine ? JobFit.OutsidePercent(machine, priority) : null;

    /// <summary>The priority a job runs at: a GUI job at normal, any other at <see cref="Priority"/>. The launch and the fit both ask here.</summary>
    private JobPriority PriorityOf(JobRow job) => job.Gui == true ? JobPriority.Normal : Priority;

    /// <summary>
    /// Whether a queued benchmark yields to the jobs behind it, because draining pilot's own jobs would not quieten the CPU: the CPU
    /// outside pilot, less the share of the scanner, the indexer, the compiler server and System (<see cref="MachineRow.ServingCpuPercent"/>),
    /// or the total CPU while no ordinary job runs, has been above <see cref="BenchQuietCpu"/> in every sample for <see cref="BenchYieldAfter"/>, or for
    /// <see cref="BenchYieldAfterLongWait"/> once it has been queued past <see cref="BenchQuietWait"/> (pilot #2136). One sample never
    /// does it. A running kept job makes it yield at once. No reading means no yield (the benchmark holds the node). Kernel work of the
    /// person's own programs counts in System too, so it ends by the rule for no running job: the running jobs end, the whole CPU
    /// counts, and one job behind the benchmark starts at a time, each after the load has lasted again, until the load ends.
    /// </summary>
    private bool BenchYields(JobRow job)
    {
        if (job.Kind != JobKind.Bench)
        {
            return false;
        }
        if (OutsideLasted(job))
        {
            return true;
        }
        var rows = state.Jobs();
        var live = LiveRunning().Select(id => rows.FirstOrDefault(j => j.Id == id)).OfType<JobRow>().ToList();
        // A running kept job ends on its own time, perhaps hours off: holding the queue for it drains nothing (PIL2009).
        if (live.Any(j => j.Kept is not null))
        {
            return true;
        }
        // No ordinary job running and still waiting (a busy CPU): the queue held behind it would drain nothing either.
        return live.Count == 0 && _idleLoad.Lasted >= YieldWindow(job);
    }

    private bool OutsideLasted(JobRow job) => _outsideLoad.Lasted >= YieldWindow(job);

    /// <summary>How long a load must have lasted before <paramref name="bench"/> gives way to it.</summary>
    private TimeSpan YieldWindow(JobRow bench) =>
        bench.QueuedAt is { } queuedAt && time.GetUtcNow() - queuedAt > BenchQuietWait ? BenchYieldAfterLongWait : BenchYieldAfter;

    /// <summary>
    /// Feeds the two loads a benchmark gives way on every sample put since the last look, with or without a benchmark queued, so one
    /// that began before it counts at once. The total CPU counts only while no job runs, a kept one included, and only in samples taken
    /// since a look first found none running: an older one still holds the job that ended (pilot #2136). Only samples put since this runner
    /// started are read, never the held row, which a restart restores from the store.
    /// </summary>
    private void NoteLoad()
    {
        var now = time.GetUtcNow();
        var samples = state.TakeMachineSamples().Where(s => s.SampledAt >= _startedAt).ToList();
        // Taken before the running jobs are read, so a job that goes live in between is kept for the next look.
        var ran = Interlocked.Exchange(ref _jobRan, false);
        var running = LiveRunning().Count > 0;
        if (running)
        {
            NoteJobRan();
        }
        if (running || ran)
        {
            _idleLoad.Clear();
            _idleSince = now;
            _idleSamples = 0;
        }
        if (MachineOutsideCpu is { } readOutside)
        {
            _outsideLoad.Add(now, readOutside(), BenchQuietCpu);
        }
        else
        {
            foreach (var sample in samples)
            {
                _outsideLoad.Add(sample.SampledAt, OutsideBesideJobs(sample), BenchQuietCpu);
            }
        }
        _outsideLoad.EndIfStale(now);
        if (running)
        {
            return;
        }
        _idleSamples += samples.Count(s => s.SampledAt >= _idleSince);
        if (MachineCpu is { } read)
        {
            _idleLoad.Add(now, read(), BenchQuietCpu);
        }
        else
        {
            foreach (var sample in samples.Where(s => s.SampledAt >= _idleSince))
            {
                _idleLoad.Add(sample.SampledAt, sample.CpuPercent, BenchQuietCpu);
            }
        }
        _idleLoad.EndIfStale(now);
    }

    /// <summary>
    /// The CPU outside pilot that counts while an ordinary job runs: what the scanner, the indexer, the compiler server and System
    /// spend (<see cref="MachineRow.ServingCpuPercent"/>) pilot's own jobs cause, so it is no reason to give way. Null when not read.
    /// </summary>
    private static double? OutsideBesideJobs(MachineRow sample) =>
        sample.OutsideCpuPercent is { } share ? Math.Max(0, share - (sample.ServingCpuPercent ?? 0)) : null;

    /// <summary>
    /// Says that a job went live (started, taken up after a restart or resumed), on whatever thread that was: the next <see cref="NoteLoad"/>
    /// then knows one ran, though it may have ended before any look saw it.
    /// </summary>
    private void NoteJobRan() => Volatile.Write(ref _jobRan, true);

    /// <summary>The running jobs that are not paused: a paused job is frozen, uses no CPU and holds nothing a benchmark waits for.</summary>
    private List<string> LiveRunning()
    {
        var rows = state.Jobs();
        return [.. _running.Keys.Where(id => rows.FirstOrDefault(j => j.Id == id) is not { PausedAt: not null }).Order(StringComparer.Ordinal)];
    }

    // Worked out once per dispatch and kind: an estimate reads every job row. Cleared at the start of each dispatch, which is one thread.
    private readonly Dictionary<string, MemoryEstimate> _estimates = new(StringComparer.Ordinal);

    private MemoryEstimate EstimateOf(JobRow job)
    {
        var key = JobKey.Parse(job.MemoryKey) ?? JobKey.Of(job.Command, job.Cwd);
        var text = key.ToString();
        if (!_estimates.TryGetValue(text, out var estimate))
        {
            _estimates[text] = estimate = JobMemory.Estimate(state.LocalJobs(), key);
        }
        return estimate;
    }

    // Whether the machine can be judged now (a machine sample and a readable free memory), read once per dispatch; null until read.
    private bool? _judgeable;

    /// <summary>With no machine sample yet, or memory that cannot be read, every job is judged as one with no history rather than guessed at.</summary>
    private bool Judgeable() => _judgeable ??= state.Machine() is not null && FreeMemory() is not null;

    /// <summary>
    /// What a job needs under auto: with history (the estimate rests on its own key and carries cores) the estimate's memory, not raised to
    /// job-memory, and its cores; else the floor (job-memory, or <see cref="NoHistoryFloor"/>; a wider estimate when that is more), no cores.
    /// A fallback to another target or verb is no history: a whole suite must not be judged by a filtered run.
    /// </summary>
    private JobFit.Need NeedOf(JobRow job)
    {
        var estimate = EstimateOf(job);
        if (Judgeable() && estimate is { Basis: MemoryBasis.Key, Cores: { } cores })
        {
            return new JobFit.Need(estimate.Bytes, cores, true);
        }
        return new JobFit.Need(Math.Max(MinFreeMemory > 0 ? MinFreeMemory : NoHistoryFloor, estimate.Bytes), null, false);
    }

    /// <summary>
    /// Why the job does not fit beside the running jobs, or null when it does. A running job claims its need less what its tree holds now
    /// (never below 0), so jobs started in one dispatch cannot all take the same free memory; for cores, what <see cref="JobFit.BookedCores"/> says.
    /// A running kept job claims no place, but the cores it is booked at count as used.
    /// </summary>
    private string? FitWhy(JobRow job) => FitWait(job, [])?.Text;

    /// <summary><see cref="FitWhy"/> with the jobs among <paramref name="counted"/> that hold it, both judged on one reading of the machine.</summary>
    private Hold? FitWait(JobRow job, IReadOnlyList<string> counted)
    {
        // Without a machine sample or readable memory NeedOf gives the no-history need and Judge holds back nothing it cannot read.
        var cores = state.Machine()?.Cores;
        var outsideCores = cores is { } all && OutsideCpuFor(PriorityOf(job)) is { } percent ? percent / 100 * all : 0;
        var need = NeedOf(job);
        var claims = ClaimsOf(job);
        List<JobFit.Claim> booked = [.. claims.Select(c => c.Claim)];
        var free = FreeMemory();
        var verdict = JobFit.Judge(need, booked, free, cores, outsideCores);
        if (verdict.Why is not { } why)
        {
            return null;
        }
        // A kept job's cores are in every judgement, and it is never counted, so never a holder.
        var holders = JobFit.Holders(need, booked, free, cores, outsideCores).Select(i => claims[i].Id).Where(counted.Contains);
        return new Hold(why, [.. holders], verdict.OutsideCores);
    }

    private List<(string Id, JobFit.Claim Claim)> ClaimsOf(JobRow? except)
    {
        var rows = state.Jobs().ToDictionary(j => j.Id, StringComparer.Ordinal);
        var claims = new List<(string Id, JobFit.Claim Claim)>();
        foreach (var id in _running.Keys.Order(StringComparer.Ordinal))
        {
            if (id == except?.Id || !rows.TryGetValue(id, out var row))
            {
                continue;
            }
            var load = LoadOf(id);
            if (row.Kept is not null)
            {
                claims.Add((id, new JobFit.Claim(0, JobFit.BookedCores(load?.CoresRecent, null, load?.CoresAverage))));
                continue;
            }
            var need = NeedOf(row);
            claims.Add((id, new JobFit.Claim(Math.Max(0, need.Bytes - (load?.MemoryHeld ?? 0)), JobFit.BookedCores(load?.CoresRecent, need.Cores, load?.CoresAverage))));
        }
        return claims;
    }

    /// <summary>What the estimate rests on; when job-memory raises it, that too.</summary>
    private static string Basis(MemoryEstimate estimate, long need) =>
        need > estimate.Bytes ? $"{estimate.Describe()}, raised to the job-memory floor" : estimate.Describe();

    /// <summary>What a waiting job needs, as its step says it: the estimate with its median and peak, and the memory free now.</summary>
    private string Needs(JobRow job)
    {
        if (Auto)
        {
            return FitWhy(job) ?? JobFit.Wants(NeedOf(job));
        }
        var estimate = EstimateOf(job);
        var need = Math.Max(estimate.Bytes, MinFreeMemory);
        var now = FreeMemory() is { } free ? $", {MemoryEstimate.Gigabytes(free)} free now" : "";
        return $"needs {MemoryEstimate.Gigabytes(need)} ({Basis(estimate, need)}){now}";
    }

    /// <summary>
    /// Starts a job detached from the node through <see cref="Launcher"/> (the real one is <see cref="DetachedShell"/>: on Windows in
    /// a named job object of its own, on Linux in a systemd scope when one works; started through Node.Lib's DetachedProcess, and a start whose group did not hold fails with its reason); null when it started, else why not.
    /// </summary>
    private string? Start(JobRow job)
    {
        LaunchedJob launched;
        var exitPath = job.ExitPath ?? ExitPathOf(job.LogPath);
        try
        {
            // An exit file of an earlier run of this id would end the job at once: there is none.
            File.Delete(exitPath);
            File.Delete(KeptJob.MarkerOf(job.LogPath));
            var variables = EnvironmentOf(job);
            if (job.Gui == true)
            {
                AddGuiEnvironment(job, variables);
            }
            // The recorded command stays as given; the cached build form is what runs.
            var command = BuildCache && (Flights.PlaneOutput.PlaneOf(job.Cwd) is not null || IsSeed(job))
                ? Flights.BuildCache.With(job.Command, true, job.Cwd, BuildCacheRoot, MsBuild(), IsSeed(job), SiblingSource(job))
                : job.Command;
            launched = Launcher.Start(new JobLaunch(job.Id, command, job.Cwd, job.LogPath, exitPath, PriorityOf(job), variables,
                Flights.PlaneOutput.NoBuildNotice(PlaneOutput, job.Command, job.Cwd),
                job.Kept is { RestartIf: { } condition, MaxRestarts: { } most } kept ? new KeptLoop(condition, most, KeptJob.MarkerOf(job.LogPath), kept.StopFile, KeptPause) : null,
                job.Review?.Files));
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            return ex.Message;
        }
        var process = launched.Process;
        // A launcher that knows when its process ends wakes the watch at once, as a cancel does, instead of at its next look.
        if (launched.Exited is { } exited)
        {
            var id = job.Id;
            _ = exited.ContinueWith(_ => Nudge(id), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        // A check never outlives the node, a crash included: its wrapper (and so whatever it starts) is held by a ContainedProcess.
        if (job.Kind == JobKind.Check && !OperatingSystem.IsLinux() && process.Child is { } wrapper)
        {
            try
            {
                var contained = ContainedProcess.Contain(System.Diagnostics.Process.GetProcessById(wrapper.Id), ProcessContainment.LimitsFor(Priority));
                ProcessContainment.Log(Log, $"check {job.Id}", contained.Report);
                _holds[job.Id] = contained;
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or PlatformNotSupportedException)
            {
                // Gone since the launch, or not containable here: the watch follows it and the caller's own kill still applies.
            }
        }
        // What a later node needs to find it again, on the row before it is put. The scripts stay until the job has ended.
        job = job with { ExitPath = exitPath, Pid = process.Pid, ProcessStartedAt = process.StartedAt, ScriptPath = launched.Script, Shell = launched.Shell, Held = launched.Held };
        LogNotHeld(job.Id, launched.NotHeld);
        // In _running before the Running row is put: a cancel that sees the row must find the process.
        _running[job.Id] = process;
        NoteJobRan();
        state.PutJob(job);
        _watches[job.Id] = Task.Run(() => WatchAsync(job, process, fromEnd: false), CancellationToken.None);
        return null;
    }

    private readonly HashSet<string> _notHeldLogged = [];

    /// <summary>Names each hold that did not apply in the node's log, once per hold and reason in the node's life, so a node with no user bus does not log every job.</summary>
    private void LogNotHeld(string id, string[]? notHeld)
    {
        foreach (var outcome in notHeld ?? [])
        {
            // Keyed by the hold and its status (the text before the detail in parentheses), so a detail that varies from job to job does not log again.
            var key = outcome.IndexOf(" (", StringComparison.Ordinal) is var at and > 0 ? outcome[..at] : outcome;
            bool first;
            lock (_notHeldLogged)
            {
                first = _notHeldLogged.Add(key);
            }
            if (first)
            {
                Log?.WriteLine($"jobs: {id}: {outcome}");
            }
        }
    }

    /// <summary>Whether <paramref name="line"/> is the shell header the job's log opens with (<see cref="ShellScript.LogHeader"/>), which is no progress.</summary>
    private static bool IsShellHeader(string line, JobRow job) =>
        job.Shell is { } shell && line.TrimEnd() == ShellScript.LogHeader(shell);

    /// <summary>A job's step from its last lines: the last non-empty one, but never the shell header, so a job that wrote nothing has no step rather than its shell.</summary>
    private static string? StepOf(string[] lines, JobRow job) =>
        lines.LastOrDefault(l => l.Trim().Length > 0 && !IsShellHeader(l, job) && !ReportedProgress.IsReport(l)) is { } l ? Clip(l) : null;

    /// <summary>
    /// Ends a job's whole tree: by its group first (Windows: the named job object; Linux: the systemd scope, when there is one), which holds a descendant whose parent already exited
    /// and is found by name by a node that did not start the job; then the wrapper's tree by parent pids, which is all a Linux job without a scope has.
    /// </summary>
    private void Kill(string id, JobProcess process)
    {
        JobRow? row;
        lock (_rowLock)
        {
            row = state.Jobs().FirstOrDefault(j => j.Id == id);
            if (row?.PausedAt is not null)
            {
                // Thawed first, by pid through the same table: nothing is left frozen, and a frozen tree is never killed unseen.
                SignalTree(id, process, stop: false);
            }
        }
        if (row is not null)
        {
            // Outside the lock: ending a group is a system call per member and no row is read or written by it. The pid is for a Linux group with no scope.
            Launcher.TerminateJob(id, row.LogPath, process.Pid);
        }
        process.Kill();
    }

    /// <summary>Freezes or thaws the job's tree: every process read under it, and on Linux its process group; returns how many it reached.</summary>
    private int SignalTree(string id, JobProcess process, bool stop)
    {
        var reached = 0;
        // A freeze reads the tree again until a pass finds nothing it has not frozen: a process a running one started between
        // the read and its suspend (PIL537) would otherwise keep running through the pause. Each pid is suspended once, since
        // suspends nest on Windows and one resume must undo it. A thaw is one pass: nothing runs to start another.
        var seen = new HashSet<int>();
        for (var pass = 0; pass < (stop ? 8 : 1); pass++)
        {
            var fresh = false;
            foreach (var info in Tree.Read(id, process).Tree)
            {
                if (!seen.Add(info.Pid))
                {
                    continue;
                }
                fresh = true;
                if (stop ? ProcessTable.Suspend(info.Pid) : ProcessTable.Resume(info.Pid))
                {
                    reached++;
                }
            }
            if (!fresh)
            {
                break;
            }
        }
        // setsid made the wrapper its own group leader: its group is the job's, children that left the tree by parent pid included.
        if (ProcessTable.SignalGroup(process.Pid, stop))
        {
            reached++;
        }
        return reached;
    }

    /// <summary>The descendants of a job seen while it ran that still live: what the stray sweep finds a leftover of the job by (pilot #909).</summary>
    internal IReadOnlyList<ProcessIdentity> KnownOf(string id) => Tree.KnownOf(id);

    /// <summary>The pid of a running job's wrapper, or null.</summary>
    internal int? PidOf(string id) => _running.TryGetValue(id, out var p) ? p.Pid : null;

    /// <summary><c>pause-job job/&lt;id&gt;</c>: freezes a running job's whole process tree; it keeps its slot and its timeout stops counting.</summary>
    public CommandResult Pause(CommandRequest command) => Freeze(command, pause: true);

    /// <summary><c>resume-job job/&lt;id&gt;</c>: thaws a paused job; the span it was paused is added to <see cref="JobRow.PausedFor"/>.</summary>
    public CommandResult Resume(CommandRequest command) => Freeze(command, pause: false);

    private CommandResult Freeze(CommandRequest command, bool pause)
    {
        var id = command.Target.StartsWith(Verbs.JobTargetPrefix, StringComparison.Ordinal) ? command.Target[Verbs.JobTargetPrefix.Length..] : command.Target;
        lock (_rowLock)
        {
            var row = state.Jobs().FirstOrDefault(j => j.Id == id);
            if (row is null)
            {
                return state.Complete(command, $"There is no job {id}");
            }
            if (row.IsOnCi)
            {
                return state.Complete(command, $"job {id} runs on CI: this node holds no process of it to {(pause ? "pause" : "resume")}");
            }
            if (row.IsMirror)
            {
                return state.Complete(command, $"job {id} runs on {row.Node} (as {row.RemoteId} there): this node holds no process of it to {(pause ? "pause" : "resume")}. Do it on {row.Node}: pilot job {row.RemoteId} {(pause ? "pause" : "resume")} --node {row.Node}");
            }
            if (_cloud.ContainsKey(id))
            {
                return state.Complete(command, $"job {id} runs on a VM in the cloud, and a VM cannot be {(pause ? "paused" : "resumed")}: cancel it to stop it");
            }
            if (!_running.TryGetValue(id, out var process) || row.State != JobState.Running || _cancelled.ContainsKey(id))
            {
                return state.Complete(command, row.State == JobState.Queued ? $"job {id} is queued, not running: only a running job can be {(pause ? "paused" : "resumed")}" : $"job {id} is not running");
            }
            if (pause == (row.PausedAt is not null))
            {
                return state.Complete(command, pause ? $"job {id} is already paused" : $"job {id} is not paused");
            }
            if (!pause && state.Jobs().FirstOrDefault(j => j.Kind == JobKind.Bench && j.Id != id && j.State == JobState.Running && _running.ContainsKey(j.Id)) is { } bench)
            {
                // A bench starts beside a paused job, so nothing may thaw beside its measurement (PIL2009).
                return state.Complete(command, $"benchmark {bench.Id} runs alone: resume job {id} once it ends");
            }
            var now = time.GetUtcNow();
            if (SignalTree(id, process, stop: pause) == 0)
            {
                return state.Complete(command, pause ? $"job {id}'s process could not be paused" : $"job {id}'s process could not be resumed");
            }
            var why = pause ? OneLine(command.Why) : null;
            state.PutJob(pause
                ? row with { PausedAt = now, PausedBy = command.Who, PausedWhy = why, PauseCarded = null, Step = "paused" }
                : Unpaused(row, now) with { Step = "resumed" });
            if (!pause)
            {
                state.CloseCardsAbout(Verbs.JobTarget(id), "the job was resumed", PausedKind);
                NoteJobRan();
            }
            // The ok line repeats the reason that was kept, so a node that dropped it shows (#2015).
            return state.Complete(command, null, way: why is null ? null : $"why: {why}");
        }
    }

    // A pause's reason as it is kept: one line, with no character that would steer a terminal; null with nothing in it.
    private static string? OneLine(string? text) =>
        string.Join(' ', (text ?? "").Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) is { Length: > 0 } line
            ? ScriptText.Printable(line)
            : null;

    /// <summary>The row with the span it was paused folded into <see cref="JobRow.PausedFor"/> and no longer paused, as of <paramref name="at"/>: every way a pause ends.</summary>
    private static JobRow Unpaused(JobRow row, DateTimeOffset at) =>
        row.PausedAt is { } since ? row with { PausedAt = null, PausedBy = null, PausedWhy = null, PauseCarded = null, PausedFor = row.PausedFor + (at - since) } : row;

    /// <summary>
    /// A job left paused for <see cref="PausedRingAfter"/> raises one For-you card (#2015): once per pause, noted on the row, since a closed
    /// card leaves the live state after a few days. A card whose pause has ended is closed with how it ended.
    /// </summary>
    private void CheckPaused()
    {
        var now = time.GetUtcNow();
        var jobs = state.Jobs();
        foreach (var card in state.Cards(openOnly: true).Where(c => c.Kind == PausedKind).ToList())
        {
            var job = jobs.FirstOrDefault(j => Verbs.JobTarget(j.Id) == card.Subject);
            if (job is not { State: JobState.Running, PausedAt: not null })
            {
                state.CloseCardsAbout(card.Subject, job is { State: JobState.Running } ? "the job was resumed" : "the job ended", PausedKind);
            }
        }
        foreach (var job in jobs)
        {
            if (job is not { State: JobState.Running, PausedAt: { } since, PauseCarded: not true } || job.IsMirror || now - since < PausedRingAfter)
            {
                continue;
            }
            var subject = Verbs.JobTarget(job.Id);
            var when = LocalMoment.Of(since, now);
            state.RaiseCard(CardBin.ForYou, PausedKind, subject, $"job {job.Id} has been paused since {when}",
                $"`{job.Command}`, run for {job.OwnerName ?? job.Owner ?? "the node"}, is paused since {when}{job.PausedByWords(whole: true)}. It keeps its slot and its timeout does not run while it is paused.",
                [
                    new CardChoice { Label = $"Resume job {job.Id}", Verb = Verbs.ResumeJob, Target = subject },
                    new CardChoice { Label = $"Cancel job {job.Id}", Verb = Verbs.CancelJob, Target = subject },
                ],
                summary: $"Job {job.Id} is paused since {when}{job.PausedByWords()}: resume it, or cancel it if it is no longer wanted.",
                cause: $"{subject}@{since.UtcTicks}");
            lock (_rowLock)
            {
                if (state.Jobs().FirstOrDefault(j => j.Id == job.Id) is { } current && current.PausedAt == since)
                {
                    state.PutJob(current with { PauseCarded = true });
                }
            }
        }
    }

    /// <summary>
    /// How long a job has left of its timeout as of <paramref name="now"/>: the deadline is pushed out by every paused span, the open one
    /// included, so a paused job never runs out. The caller observes the sleep clock with the same <paramref name="now"/> first (#2158).
    /// </summary>
    private TimeSpan TimeLeft(JobRow job, DateTimeOffset now)
    {
        var row = state.Jobs().FirstOrDefault(j => j.Id == job.Id) ?? job;
        var paused = row.PausedFor + (row.PausedAt is { } since ? now - since : TimeSpan.Zero);
        return job.StartedAt + job.Timeout + paused + row.SleptFor - now;
    }

    /// <summary>
    /// <c>cancel-job job/&lt;id&gt; [force]</c>: stops it, or takes it out of the queue; its owner is told, as of any job's end.
    /// With <c>force</c> the wrapper and every process the node has seen under it are killed at once, so one that outlived the
    /// wrapper and holds the job's output dies too, and the job ends <c>cancelled (forced) by &lt;who&gt;</c>.
    /// </summary>
    public CommandResult Cancel(CommandRequest command)
    {
        var id = command.Target.StartsWith(Verbs.JobTargetPrefix, StringComparison.Ordinal) ? command.Target[Verbs.JobTargetPrefix.Length..] : command.Target;
        var args = command.Args ?? [];
        if (args.Any(a => !string.Equals(a, Verbs.ForceArg, StringComparison.OrdinalIgnoreCase)))
        {
            return state.Complete(command, $"cancel-job takes only `{Verbs.ForceArg}`, not {string.Join(' ', args)}");
        }
        return state.Complete(command, CancelJob(id, command.Who, args.Length > 0));
    }

    /// <summary>
    /// Cancels every queued or running job of <paramref name="flight"/> (its check, a worker's run) and every one owned by one of
    /// <paramref name="owners"/> (session row ids): a landed or merged flight leaves nothing of its own on the queue. Returns how many.
    /// </summary>
    public int CancelFor(string flight, IReadOnlyCollection<string> owners, string who)
    {
        var count = 0;
        Func<JobRow, bool> ofThem = j => j.State is JobState.Running or JobState.Queued && j.Kept is null
            && (string.Equals(j.Flight, flight, StringComparison.OrdinalIgnoreCase) || (j.Owner is not null && owners.Contains(j.Owner, StringComparer.Ordinal)));
        count += ForwardMirrorCancels(state.Jobs().Where(j => j.IsMirror && ofThem(j)), who);
        foreach (var job in state.LocalJobs().Where(ofThem))
        {
            if (CancelJob(job.Id, who, force: false) is null)
            {
                count++;
            }
        }
        return count;
    }

    /// <summary>
    /// Cancels <paramref name="flight"/>'s running jobs other than a leg's check, which runs to its end (a cancelled check reads as a
    /// failed one); its queued jobs are left to wait on the flight's hold (<see cref="FlightHold"/>). Returns how many were cancelled.
    /// </summary>
    public int CancelRunningFor(string flight, string who)
    {
        var count = 0;
        Func<JobRow, bool> running = j => j.State == JobState.Running && j.Kind != JobKind.Check && j.Kept is null && string.Equals(j.Flight, flight, StringComparison.OrdinalIgnoreCase);
        count += ForwardMirrorCancels(state.Jobs().Where(j => j.IsMirror && running(j)), who);
        foreach (var job in state.LocalJobs().Where(running))
        {
            if (CancelJob(job.Id, who, force: false) is null)
            {
                count++;
            }
        }
        return count;
    }

    /// <summary>Cancels every queued or running job owned by one of <paramref name="owners"/> (session row ids); returns how many.</summary>
    public int CancelOwnedBy(IReadOnlyCollection<string> owners, string who)
    {
        var count = 0;
        Func<JobRow, bool> ofOwners = j => j.State is JobState.Running or JobState.Queued && j.Kept is null && j.Owner is not null && owners.Contains(j.Owner, StringComparer.Ordinal);
        count += ForwardMirrorCancels(state.Jobs().Where(j => j.IsMirror && ofOwners(j)), who);
        foreach (var job in state.LocalJobs().Where(ofOwners))
        {
            if (CancelJob(job.Id, who, force: false) is null)
            {
                count++;
            }
        }
        return count;
    }

    /// <summary>
    /// Cancels every queued or running job that the machine with the key <paramref name="machine"/> asked for (<see cref="JobRow.Machine"/>), a kept one too: that machine may not command this node any more. Returns their ids.
    /// </summary>
    public IReadOnlyList<string> CancelFrom(string machine, string who) =>
        [.. state.LocalJobs().Where(j => j.Machine == machine && j.State is JobState.Running or JobState.Queued).Where(j => j.Machine == machine && CancelJob(j.Id, who, force: false) is null).Select(j => j.Id)];

    /// <summary>
    /// Takes the queued (not running) jobs owned by any of <paramref name="owners"/> (a session's row id, session id or earlier ids)
    /// off the queue, each ending Cancelled as <c>dropped: why</c> and told, so nobody is woken. A running job is left alone: its
    /// end goes to the replacement (#601). Returns how many were withdrawn.
    /// </summary>
    public int DropQueuedOf(IReadOnlyCollection<string> owners, string why)
    {
        var count = 0;
        Func<JobRow, bool> queued = j => j.State == JobState.Queued && j.Kept is null && j.Owner is not null && owners.Contains(j.Owner, StringComparer.Ordinal);
        count += ForwardMirrorCancels(state.Jobs().Where(j => j.IsMirror && queued(j)), "the node");
        foreach (var job in state.LocalJobs().Where(queued).ToList())
        {
            _signals.Writer.TryWrite(new Withdrawn(job.Id, "the node", why));
            count++;
        }
        return count;
    }

    /// <summary>Stops a running job or takes a queued one out; null when it did, else why not.</summary>
    private string? CancelJob(string id, string who, bool force)
    {
        // A check on CI (PIL987) holds no process, slot or queue place here: its cancel is the run's.
        if (state.Jobs().FirstOrDefault(j => j.Id == id) is { IsOnCi: true })
        {
            return CancelCi?.Invoke(id, who) ?? $"job {id} runs on CI, which this node cannot cancel here";
        }
        // A mirror row (pilot #229) holds no process here: its cancel goes to its peer (CancelAsync), never to a process or a queue of this node.
        if (state.Jobs().FirstOrDefault(j => j.Id == id) is { IsMirror: true } mirror)
        {
            return $"job {id} runs on {mirror.Node} (as {mirror.RemoteId} there): its cancel is sent to {mirror.Node}, which this synchronous path cannot do";
        }
        // A bench on a VM: the runner deletes the VM, then the row ends cancelled.
        if (_cloud.ContainsKey(id))
        {
            _cancelled[id] = who;
            CancelCloud(id);
            return null;
        }
        if (_ending.ContainsKey(id))
        {
            // Its process has gone and its ended row is being put: as on a job that has ended.
            return $"job {id} is not running";
        }
        // The row first, then the process: a start puts the process in _running before it puts the Running row, so a row read Running
        // finds its process unless it has ended since, and one read Queued is withdrawn through the dispatcher, which stops it if it has
        // started since. The other order lost a cancel that met the start between its looks: no process yet, then a Running row, and
        // "not running" while the job ran on (pilot #1433: ReviewerJobAdoptionTests cancelled j2 as j1's end started it).
        var row = state.Jobs().FirstOrDefault(j => j.Id == id);
        CancelLooked?.Invoke(id);
        if (row is { State: JobState.Queued })
        {
            // The dispatcher owns the queue: it takes the job out, or stops it if it has started since.
            _signals.Writer.TryWrite(new Withdrawn(id, who));
            return null;
        }
        if (_running.TryGetValue(id, out var process))
        {
            _cancelled[id] = who;
            if (force)
            {
                _forced[id] = 0;
                Kill(id, process);
                Tree.KillAll(id, process);
            }
            else
            {
                Kill(id, process);
            }
            Nudge(id);
            return null;
        }
        return row is not null ? $"job {id} is not running" : $"There is no job {id}";
    }

    /// <summary>Called by a cancel between its read of the job's row and its look for the job's process: a test's seam for the race of pilot #1433.</summary>
    internal Action<string>? CancelLooked { get; set; }

    /// <summary>Wakes every watch to look again now: a test moved its clock, and a real clock would have woken them at their next look.</summary>
    internal void NudgeWatches()
    {
        foreach (var id in _nudges.Keys)
        {
            Nudge(id);
        }
    }

    private void Nudge(string id)
    {
        if (_nudges.TryGetValue(id, out var nudge))
        {
            nudge.TrySetResult();
        }
    }

    /// <summary>
    /// What the job log read adds to the log's end: the wrapper's pid, the process tree under it as the OS has it (and what the
    /// node saw earlier that lives still), and, when the row reads running while the wrapper has exited and a process it
    /// started lives on, the fact that the job is held by it. A job that is not running has only its pid.
    /// </summary>
    public JobLog Describe(JobRow job, JobLog log)
    {
        JobProcess? process = null;
        if (job.State == JobState.Running)
        {
            process = _running.TryGetValue(job.Id, out var held) ? held : job is { Pid: { } pid, ProcessStartedAt: { } startedAt } ? Launcher.Attach(pid, startedAt) : null;
        }
        if (process is null)
        {
            return log with { Pid = job.Pid };
        }
        var reading = Tree.Read(job.Id, process);
        var outlived = reading.Held.ToList();
        // The ones nearest the wrapper hold it, whatever they started in turn.
        var stuck = outlived.Count > 0
            ? $"process exited, output still held by {string.Join(", ", outlived.Where(h => h.Depth == outlived.Min(x => x.Depth)).Select(h => h.Pid))}"
            : null;
        return log with { Pid = process.Pid, Tree = reading.Tree, Stuck = stuck };
    }

    private readonly ConcurrentDictionary<string, string> _cancelled = new(StringComparer.Ordinal);

    /// <summary>
    /// What a running job's tree is using, as of the last look at it: its average cores so far (null before two readings), the memory it
    /// held, and the cores it used lately (<see cref="JobCpuMeter.CoresRecent"/>, null while not measured well enough).
    /// </summary>
    public sealed record JobLoad(double? CoresAverage, long? MemoryHeld, double? CoresRecent = null);

    // The running jobs' load, written by each job's watch and read by the dispatcher's thread; removed when the job ends. Not a row member and not journalled.
    private readonly ConcurrentDictionary<string, JobLoad> _load = new(StringComparer.Ordinal);

    /// <summary>The load of a running job at the last look at its tree; null for a job not running or not yet looked at.</summary>
    public JobLoad? LoadOf(string jobId) => LoadRead?.Invoke(jobId) is { } said ? said : _load.TryGetValue(jobId, out var load) ? load : null;

    /// <summary>
    /// What a running job holds and uses, said by a test in place of its watch's looks, so it needs no real process tree; null for what the
    /// watch read. A read and not a value put beside the watch's: the job's watch runs on its own task, and its first look would overwrite one.
    /// </summary>
    internal Func<string, JobLoad?>? LoadRead { get; set; }

    // The jobs whose cancel was forced, so their row says so.
    private readonly ConcurrentDictionary<string, byte> _forced = new(StringComparer.Ordinal);

    /// <summary>
    /// Follows a job by its files, not by pipes it holds: the log is read for new lines (they are the step, put on the stream
    /// now and then, and the last lines its owner is told), until the exit file appears or the process is gone. The exit code
    /// is the one in the exit file; the process is killed by pid, with its tree, on a cancel or when its timeout runs out.
    /// The node stopping only ends the watch: the job runs on and its row stays running, for the next node to follow again
    /// (<paramref name="fromEnd"/>: a job found again, whose log is followed from its end).
    /// </summary>
    private async Task WatchAsync(JobRow job, JobProcess process, bool fromEnd)
    {
        var exitPath = job.ExitPath ?? ExitPathOf(job.LogPath);
        var tail = new CircularBuffer<string>(TailLines);
        var follower = new LogFollower(job.LogPath, fromEnd);
        var lastStep = time.GetUtcNow();
        var timedOut = false;
        int? exitCode = null;
        // What the job's process tree held at each look at it: the run's median is its value in the estimate, its peak only shown.
        var memory = new List<long>();
        // The cores it used between those looks (PIL986), from a tally this watch owns: _cpuTallies is the dispatcher's alone.
        var cores = new JobCpuMeter();
        var coresTally = new ProcessTreeCpu.Tally();
        long? heldNow = null;
        // The looks at the machine's CPU while this job ran, and how many found it above 90%.
        int looks = 0, hot = 0;

        var failures = new TestFailures();
        var empty = new EmptyFilter();
        var progress = new TestProgress { ExpectedTotal = job.TestsTotal };
        var readers = new JobProgressReaders(progress, job, state.LocalJobs());
        // When a fail-fast job read its first failed test, and the test it was stopped at.
        DateTimeOffset? failedAt = null;
        string? stoppedAt = null;
        var readingPending = false;

        void Follow(bool final)
        {
            foreach (var line in follower.Read(final))
            {
                if (job.Kept is not null && KeptJob.TryReadRestart(line, out var restart, out var restartOf, out var restartExit))
                {
                    NoteRestart(job.Id, restart, restartOf, restartExit);
                }
                var failure = failures.Read(line);
                empty.Read(line);
                var readAt = time.GetUtcNow();
                readers.Read(line, readAt);
                // A fail-fast job's tail ends with its first failed test's report: what came after is cut short by the stop, and
                // other tests' reports read in the same look would push why it failed out of the tail.
                if (!(job.FailFast && failures.PastFirstReport))
                {
                    tail.Add(line);
                }
                if (failure is { } found)
                {
                    // The grace counts from the moment the failure was read, before the row that says so is published: a clock moved on that
                    // change (the tests') or a late turn of the loop must not give the report a fresh grace (it hung a test for its ceiling).
                    if (job.FailFast)
                    {
                        failedAt ??= time.GetUtcNow();
                    }
                    NoteFailure(job, found);
                }
                // The step, put on the stream now and then: a long run shows it is alive, without a delta per line.
                var now = time.GetUtcNow();
                var isReport = ReportedProgress.IsReport(line);
                if (now - lastStep >= StepEvery && line.Trim().Length > 0 && !IsShellHeader(line, job))
                {
                    lock (_rowLock)
                    {
                        // The row as it is now (a pause may have marked it), and a paused job's step stays "paused".
                        if (state.Jobs().FirstOrDefault(j => j.Id == job.Id) is { PausedAt: null, State: JobState.Running } current)
                        {
                            // The tests read so far ride on the same write (#263): no delta per test. A report line (#262) writes the
                            // reading on the same rate limit but is never a step, so a job that only reports still carries its reading.
                            state.PutJob(isReport
                                ? current with { TestsDone = progress.Done, Progress = readers.Current }
                                : current with { Step = RestartTag(current) + HoldTag(job) + Clip(line), TestsDone = progress.Done, Progress = readers.Current });
                            lastStep = now;
                            readingPending = false;
                        }
                        else if (isReport)
                        {
                            // Kept, not dropped: a paused job resumed quiet prints no line to carry this reading, so the first look
                            // past the limit after the resume writes it (WritePendingReading). lastStep stays put on a skipped write,
                            // so that look is the first one after the resume, not a fresh limit counted from the pause.
                            readingPending = true;
                        }
                    }
                }
                else if (isReport)
                {
                    // Read inside the rate limit: a job that goes quiet after its last report line prints nothing to carry it, so the next look writes it.
                    readingPending = true;
                }
            }
        }

        // A report line the rate limit held back is written at the first look past the limit, line or no line (the race of run 50653857854:
        // both report lines read in one look at an unmoved clock, then no line ever came to carry the reading to the row).
        void WritePendingReading()
        {
            var now = time.GetUtcNow();
            if (!readingPending || now - lastStep < StepEvery)
            {
                return;
            }
            lock (_rowLock)
            {
                if (state.Jobs().FirstOrDefault(j => j.Id == job.Id) is { PausedAt: null, State: JobState.Running } current)
                {
                    state.PutJob(current with { TestsDone = progress.Done, Progress = readers.Current });
                    lastStep = now;
                    // Cleared only when the row got it: a paused row keeps the reading pending until a resume (a paused job resumed
                    // quiet prints no line to carry it).
                    readingPending = false;
                }
            }
        }

        using (var limit = CancellationTokenSource.CreateLinkedTokenSource(_stopping))
        {
            // Counted from its start, as a node that found it again does: a restart does not give a job its time anew. Looked at
            // at every turn of the loop, as the row says how long it was paused, which moves the deadline.
            var nudge = _nudges[job.Id] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var nextTree = time.GetUtcNow();
            var nextWake = time.GetUtcNow();
            try
            {
                while (true)
                {
                    if (job.Kept is { WakeWhen: not null } && time.GetUtcNow() >= nextWake)
                    {
                        nextWake = time.GetUtcNow() + WakeEvery;
                        CheckWake(job.Id);
                    }
                    // The processes under it are looked at now and then, so one that outlives the wrapper is still known.
                    if (time.GetUtcNow() >= nextTree)
                    {
                        nextTree = time.GetUtcNow() + TreeEvery;
                        // One read of the job's group serves this look's tree and its CPU.
                        var group = Launcher.ReadGroup(job.Id, job.LogPath, process.Pid);
                        var reading = Tree.Read(job.Id, process, MembersOf(group));
                        ReleaseIfPastBuild(job, reading);
                        // Nothing readable is not a sample of zero.
                        if (HeldBy(reading.Tree) is > 0 and var held)
                        {
                            memory.Add(held);
                            heldNow = held;
                        }
                        // A wake before the sleep clock's own tick: the span slept is counted first, right before the look reads the row's
                        // SleptFor, so the CPU average is taken over awake time only (#1889).
                        // The look and the sleep's share of it are of one read of the clock (#2158), and the CPU is read after it (#2117).
                        var lookAt = time.GetUtcNow();
                        Sleep?.Observe(lookAt);
                        // The CPU at the look the memory is sampled at: the job's group, else one read of the OS's process table.
                        var lookCpu = JobCpu is { } hook ? hook(job.Id) : ProcessTreeCpu.Of(process.Pid, coresTally, () => group, CpuTable);
                        var watched = state.Jobs().FirstOrDefault(j => j.Id == job.Id);
                        var pausedTotal = watched is null ? TimeSpan.Zero : watched.PausedFor + watched.SleptFor + (watched.PausedAt is { } pausedSince ? lookAt - pausedSince : TimeSpan.Zero);
                        var machineCpu = MachineCpu is { } cpuNow ? cpuNow() : state.Machine()?.CpuPercent;
                        cores.Look(lookAt, lookCpu, pausedTotal, machineCpu);
                        _load[job.Id] = new JobLoad(cores.CoresAverage, heldNow, cores.CoresRecent);
                        if (job.Kind == JobKind.Check && machineCpu is { } cpu)
                        {
                            looks++;
                            hot += cpu > SaturatedAbove ? 1 : 0;
                        }
                    }
                    // Sampled before the exit file is looked at: a process that was gone by now has left its exit file, if it was going to.
                    var alive = process.IsAlive();
                    Follow(final: false);
                    WritePendingReading();
                    if (ReadExit(exitPath) is { } code)
                    {
                        exitCode = code;
                        break;
                    }
                    if (!alive)
                    {
                        break;
                    }
                    // One read of the clock for the sleep look and for what is decided on it: a sleep that began after the look above is
                    // counted too, so the job is not stopped on wake (#1889), and one that begins after this read is seen by the next
                    // turn, which counts it first (#2158).
                    var decideAt = time.GetUtcNow();
                    Sleep?.Observe(decideAt);
                    var left = TimeLeft(job, decideAt);
                    var grace = TimeSpan.MaxValue;
                    if (job.FailFast && failures.FirstTest is { } first && !_cancelled.ContainsKey(job.Id) && left > TimeSpan.Zero)
                    {
                        // A fail-fast job read its first failed test: once that test's report says why (or the grace is over), its
                        // whole tree ends, as a timeout ends it, and the queue moves on.
                        failedAt ??= time.GetUtcNow();
                        grace = FailFastGrace - (time.GetUtcNow() - failedAt.Value);
                        if (failures.FirstTestReported || grace <= TimeSpan.Zero)
                        {
                            stoppedAt = first;
                            Kill(job.Id, process);
                            Tree.KillAll(job.Id, process);
                            await GoneAsync(process);
                            exitCode = null;
                            break;
                        }
                    }
                    if (left <= TimeSpan.Zero)
                    {
                        timedOut = true;
                        Kill(job.Id, process);
                        if (job.Kind == JobKind.Check)
                        {
                            Tree.KillAll(job.Id, process);
                        }
                        await GoneAsync(process);
                        exitCode = ReadExit(exitPath);
                        break;
                    }
                    // Between two looks, or sooner when a cancel says so, or the timeout or a fail-fast grace is due.
                    using var pause = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
                    var wait = left < FollowEvery ? left : FollowEvery;
                    if (job.Kept is { WakeWhen: not null } && nextWake - time.GetUtcNow() is var toWake && toWake > TimeSpan.Zero && toWake < wait)
                    {
                        wait = toWake;
                    }
                    var tick = Task.Delay(grace < wait ? grace : wait, time, pause.Token);
                    if (await Task.WhenAny(tick, nudge.Task) == tick)
                    {
                        await tick;
                    }
                    else
                    {
                        pause.Cancel();
                        nudge = _nudges[job.Id] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    }
                }
            }
            catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
            {
                if (job.Kind == JobKind.Check)
                {
                    // A check outlives a graceful stop as a job does: its ContainedProcess is released, so it no longer dies with the node (a crash still kills), and the next
                    // node follows it and the leg's finish waits on it by id (pilot #737).
                    if (_holds.TryRemove(job.Id, out var held))
                    {
                        held.Release();
                        held.Dispose();
                    }
                }
                // The node is stopping: the job is not, and its row stays as it is for the next node.
                process.Child?.Dispose();
                return;
            }
        }
        // The exit file is written by the wrapper just before it exits: the job is not ended while the wrapper still lives, or it
        // holds its cwd and log after the row says ended (a temp folder could not be deleted on Windows, #721).
        await GoneAsync(process);
        _ending[job.Id] = 0;
        _load.TryRemove(job.Id, out _);
        // #1833: a job whose process has gone builds nothing more, so its clones are released from here, before its ended row is put:
        // a dispatch that lands between that row and the slot freeing in the finally (the slot stays taken until the row, #985) must not
        // still see SiblingHold or BuildHold naming it, or a job queued on the hold is not looked at again.
        _released.TryAdd(job.Id, 0);
        // What the job wrote last, after the process has gone, and the whole of a last line it left without a newline.
        Follow(final: true);
        // Ended: the scripts it ran are of no use now.
        Launcher.DeleteScripts(job.ScriptPath);
        if (state.Jobs().FirstOrDefault(j => j.Id == job.Id) is { Kept: not null } keptRow)
        {
            CleanStop(keptRow);
        }
        ReleaseHold(job.Id);

        Tree.Forget(job.Id);
        // Its slot stays taken until the row says it ended (the finally below): freed before, a dispatch in between started the next one
        // beside this one's Running row, and five rows read running at max-jobs four (JobTests2, main CI after #985).
        string[] last = [];
        var ended = job;
        try
        {
            last = [.. tail.Snapshot];
            // How it ended is settled once, here; the row it is applied to is read again under _rowLock below (pilot #1175).
            var cancelled = _cancelled.TryRemove(job.Id, out var by);
            var forced = cancelled && _forced.TryRemove(job.Id, out _);
            // Stopped for a reboot made ready (#916): back to Queued in its old place, its owner told nothing and nothing finished.
            if (!cancelled && _rebootStopping.TryRemove(job.Id, out _) && !timedOut && ReadExit(exitPath) is null)
            {
                _load.TryRemove(job.Id, out _);
                RequeueForReboot(job, time.GetUtcNow());
                process.Child?.Dispose();
                return;
            }
            // The slow file reads stay outside the lock: the artifacts directory is the job's own, not part of the row.
            var (artifactFiles, artifactsNote) = JobArtifacts.Collect(ArtifactsOf(job), ArtifactByteLimit);
            var endedAt = time.GetUtcNow();
            JobRow EndOf(JobRow current)
            {
                // Ended while frozen (a cancel or timeout thaws it to kill it): the span counts, and it is no longer paused.
                var latest = Unpaused(current, endedAt);
                JobRow row;
                if (cancelled)
                {
                    row = latest with { State = JobState.Cancelled, Error = forced ? $"cancelled (forced) by {by}" : $"cancelled by {by}" };
                }
                else if (timedOut)
                {
                    row = latest with { State = JobState.Failed, Error = $"{TimeoutPrefix} of {Took(job.Timeout)}" };
                }
                else if (stoppedAt is not null)
                {
                    row = latest with { State = JobState.Failed, Error = $"stopped at its first failure: {stoppedAt}" };
                }
                else if (exitCode is { } code)
                {
                    row = code == 0
                        ? (empty.Error(latest) is { } none
                            ? latest with { State = JobState.Failed, ExitCode = 0, Error = none }
                            : latest with { State = JobState.Succeeded, ExitCode = 0 })
                        // A reviewed script file that changed says so itself (#2128), for a tell that carries no last lines.
                        : latest with { State = JobState.Failed, ExitCode = code, Error = ScriptPin.LineIn(code, latest.Review, last) ?? $"exit {code}" };
                }
                else
                {
                    row = latest with { State = JobState.Failed, Error = "its process ended without leaving an exit code" };
                }
                row = row with { Step = StepOf(last, job), EndedAt = endedAt, TestsDone = progress.Done, TestsTotal = progress.Total, Progress = readers.Current };
                if (artifactFiles is not null || artifactsNote is not null)
                {
                    row = row with { Artifacts = artifactFiles, ArtifactsNote = artifactsNote };
                }
                if (memory.Count > 0)
                {
                    row = row with { MemoryMedian = JobMemory.Median(memory), MemoryPeak = memory.Max() };
                }
                if (cores.CoresAverage is { } coresAverage)
                {
                    row = row with { CoresAverage = coresAverage, CoresPeak = cores.CoresPeak };
                }
                return row;
            }
            JobRow Fresh() => state.Jobs().FirstOrDefault(j => j.Id == job.Id) ?? job;
            ended = EndOf(Fresh());
            // This watch tells it, so the sweep leaves it alone (marked before the row shows it ended).
            _tried[job.Id] = 0;
            BeforeEndedRow?.Invoke(ended);
            try
            {
                // The row that shows a check ended and its result (given to its waiter, or kept for the finish that comes back) are one step
                // to RunCheckAsync's look for a carried check: it must not see the row ended with no result yet and queue the check again.
                lock (_checkEndLock)
                {
                    _seeds.TryRemove(ended.Id, out _); // the seed mark goes before the row shows it ended
                    // The ended row is built from the row as it is now and put in the same step under _rowLock (pilot #1175): every other
                    // write to a running row holds it and checks Running, so none can land after the end (a late Adopted put its Running
                    // copy back over the ended row), and one that landed before is carried into the ended row. Order: _checkEndLock, _rowLock.
                    lock (_rowLock)
                    {
                        ended = EndOf(Fresh());
                        BetweenEndReadAndPut?.Invoke(ended);
                        state.PutJob(ended);
                    }
                    if (looks > 0)
                    {
                        _saturation[job.Id] = (double)hot / looks;
                    }
                    AfterEndedRow?.Invoke(ended);
                    Finish(ended, last);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The job's owner is told all the same.
            }
        }
        finally
        {
            // The slot frees once the row says it ended, and its look comes now this run is in the history (with its estimate):
            // whatever happened above, the next in line may start.
            _running.TryRemove(job.Id, out _);
            // What a dispatch reads beside _running goes with it, not before: cleared while the id was still there, SiblingHold
            // recomputed this job's siblings and kept them for good.
            _siblings.TryRemove(job.Id, out _);
            _released.TryRemove(job.Id, out _);
            _watches.TryRemove(job.Id, out _);
            _nudges.TryRemove(job.Id, out _);
            _ending.TryRemove(job.Id, out _);
            _cancelled.TryRemove(job.Id, out _);
            _forced.TryRemove(job.Id, out _);
            Pump();
            SlotFreed?.Invoke(job.Id);
        }
        // A stale NuGet HTTP cache (#1064): the slot is free, so the feed lookup holds nothing; the rerun's end is what the owner hears.
        // PIL1382: a held early notice is for a job that is running on; this one ended, so it is dropped whichever way it is told.
        await SupersedeEarlyNoticeAsync(ended.Id);
        if (!await RerunStaleAsync(ended, last))
        {
            await TellAsync(ended, CancellationToken.None, last);
        }
        process.Child?.Dispose();
    }

    /// <summary>The step's lead for a restarted kept job: <c>restart 2 of 3 · </c>; empty for a job not restarted yet.</summary>
    private static string RestartTag(JobRow row) =>
        row.Kept is { Restarts: > 0 and var k, MaxRestarts: { } n } ? $"restart {k} of {n} · " : "";

    /// <summary>
    /// A restart line the wrapper wrote (PIL653) read from the log: the count goes on the row and the step says it now, and the owner is told it once
    /// (<see cref="KeptJob.RestartTold"/> is on the row, so a runner that recovers it does not tell it again).
    /// </summary>
    private void NoteRestart(string id, int restart, int of, int afterExit)
    {
        JobRow? toTell = null;
        lock (_rowLock)
        {
            if (state.Jobs().FirstOrDefault(j => j.Id == id) is { State: JobState.Running, Kept: { } kept } current && ((kept.Restarts ?? 0) < restart || (kept.RestartTold ?? 0) < restart))
            {
                var updated = current with { Kept = kept with { Restarts = Math.Max(kept.Restarts ?? 0, restart), RestartTold = Math.Max(kept.RestartTold ?? 0, restart) }, Step = $"restart {restart} of {of}" };
                state.PutJob(updated);
                if ((kept.RestartTold ?? 0) < restart)
                {
                    toTell = updated;
                }
            }
        }
        if (toTell is not null)
        {
            _ = TellKeptAsync(toTell, $"Your kept job {id} restarted ({restart} of {of}) after exit {afterExit}. {JobLog.ReadWith(id, "its whole output")}.");
        }
    }

    /// <summary>
    /// Says <paramref name="text"/> to the owner of a kept job, as a restart or a wake (PIL653): to the session now standing in for it, never to one that ended
    /// (it stays on the row, which <c>pilot job &lt;id&gt;</c> shows), and a say that fails is lost quietly, since the end of the job is told on its own.
    /// </summary>
    private async Task TellKeptAsync(JobRow job, string text)
    {
        if (job.Owner is null || Say is null || Outage is { Since: not null })
        {
            return;
        }
        try
        {
            var sessions = state.Sessions();
            var ownerRow = OwnerRow(job.Owner, sessions);
            var target = WakeTarget(job.Owner, job.OwnerName);
            if (ownerRow is not null)
            {
                var candidates = ownerRow.Role == SessionRole.Worker ? sessions.Where(s => s.Flight == ownerRow.Flight && s.Leg == ownerRow.Leg).ToArray() : sessions;
                if (Sessions.SessionMessenger.ReplacedBy(ownerRow, candidates, state.CurrentWatchtower) is { } replacement)
                {
                    target = replacement.Id;
                }
                else if (OwnerEnded(ownerRow, job))
                {
                    return;
                }
            }
            else if (Ledger?.Find([job.Owner]) is { EndedAt: not null })
            {
                return;
            }
            await Say(Retried(new CommandRequest { Verb = Verbs.Say, Target = Verbs.SessionTarget(target), Args = [text], Who = LegWatch.Who }), _stopping);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A refused or failed say of a restart or a wake: the end of the job is still told.
        }
    }

    /// <summary>Why <paramref name="pattern"/> cannot be a wake pattern, or null when it can.</summary>
    internal static string? WakeProblem(string pattern)
    {
        if (pattern.Trim().Length == 0)
        {
            return $"{Verbs.WakeWhenArg} needs a pattern, say \"^(done:|FAILED)\"";
        }
        try
        {
            _ = new System.Text.RegularExpressions.Regex(pattern, System.Text.RegularExpressions.RegexOptions.CultureInvariant, KeptJob.WakeMatchTimeout);
            return null;
        }
        catch (ArgumentException ex)
        {
            return $"{Verbs.WakeWhenArg} takes a regular expression, and {pattern} is not one: {ex.Message}";
        }
    }

    /// <summary>The last non-empty line of a file, read while another process writes it; null when the file is missing, unreadable or has none.</summary>
    internal static string? LastLineOf(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var from = Math.Max(0, stream.Length - 8192);
            stream.Seek(from, SeekOrigin.Begin);
            using var reader = new StreamReader(stream);
            string? last = null;
            while (reader.ReadLine() is { } line)
            {
                if (line.Trim().Length > 0)
                {
                    last = line.Trim();
                }
            }
            return last;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// The wake of a running kept job (PIL653): its file's last non-empty line, read now; when it matches the pattern and is not the line last woken for,
    /// the owner is told once and the line goes on the row, so a node restart does not wake for it again and a later different line wakes again.
    /// </summary>
    private void CheckWake(string id)
    {
        if (state.Jobs().FirstOrDefault(j => j.Id == id) is not { State: JobState.Running, Kept: { WakeWhen: { } pattern } kept } row
            || LastLineOf(kept.WakeFile ?? row.LogPath) is not { } last || last == kept.WokeLine)
        {
            return;
        }
        try
        {
            if (!System.Text.RegularExpressions.Regex.IsMatch(last, pattern, System.Text.RegularExpressions.RegexOptions.CultureInvariant, KeptJob.WakeMatchTimeout))
            {
                return;
            }
        }
        catch (System.Text.RegularExpressions.RegexMatchTimeoutException)
        {
            return;
        }
        JobRow? woken = null;
        lock (_rowLock)
        {
            if (state.Jobs().FirstOrDefault(j => j.Id == id) is { State: JobState.Running, Kept: { } current } now && current.WokeLine != last)
            {
                woken = now with { Kept = current with { WokeLine = last, WokeAt = time.GetUtcNow() } };
                state.PutJob(woken);
            }
        }
        if (woken is not null)
        {
            var name = woken.Kept?.WakeFile is { } file ? Path.GetFileName(file) : "its log";
            _ = TellKeptAsync(woken, $"Your kept job {id}: {name}'s last line is now \"{last}\" (it matches {pattern})");
        }
    }

    /// <summary>The restarts a kept job's wrapper has made, read from its whole log: a node that was down while it ran counts what it did not see.</summary>
    private static int RestartsInLog(string logPath)
    {
        var most = 0;
        try
        {
            using var stream = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } line)
            {
                if (KeptJob.TryReadRestart(line, out var restart, out _) && restart > most)
                {
                    most = restart;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // No log to read: no restarts known.
        }
        return most;
    }

    /// <summary>
    /// <c>stop-job job/&lt;id&gt;</c> (PIL653): asks a running kept job to stop at its next safe point. The node writes its marker beside the log, which the
    /// wrapper reads after each run so it ends and does not restart, and the job's stop file when it has one, which the line reads. Who asked and when
    /// is on the row. A job that is not kept or not running is refused, naming <c>pilot job &lt;id&gt; cancel</c>, the hard stop.
    /// </summary>
    public CommandResult Stop(CommandRequest command)
    {
        var id = command.Target.StartsWith(Verbs.JobTargetPrefix, StringComparison.Ordinal) ? command.Target[Verbs.JobTargetPrefix.Length..] : command.Target;
        lock (_rowLock)
        {
            var row = state.Jobs().FirstOrDefault(j => j.Id == id);
            if (row is null)
            {
                return state.Complete(command, $"There is no job {id}");
            }
            if (row.Kept is not { } kept)
            {
                return state.Complete(command, $"job {id} is not a kept job, which has a safe point to stop at: `pilot job {id} cancel` ends it");
            }
            if (row.State != JobState.Running || !_running.ContainsKey(id) || _cancelled.ContainsKey(id) || _ending.ContainsKey(id))
            {
                return state.Complete(command, row.State == JobState.Queued ? $"job {id} is queued, not running: `pilot job {id} cancel` takes it out" : $"job {id} is not running: there is nothing to stop (`pilot job {id} cancel` ends a job that is)");
            }
            if (kept.RestartIf is null && kept.StopFile is null)
            {
                return state.Complete(command, $"job {id} has no --restart-if and no --stop-file, so it has no safe point to stop at: `pilot job {id} cancel` ends it");
            }
            if (kept.StopAskedBy is { } earlier)
            {
                return state.Complete(command, null, way: $"a stop was asked of job {id} by {earlier} at {(kept.StopAskedAt is { } asked ? LocalMoment.Of(asked, time.GetUtcNow(), time.LocalTimeZone) : "an unknown time")}; it ends at its safe point and is not restarted");
            }
            var by = command.Who;
            var at = time.GetUtcNow();
            var text = KeptJob.StopText(by, at);
            var marker = KeptJob.MarkerOf(row.LogPath);
            try
            {
                File.WriteAllText(marker, text);
                if (kept.StopFile is { } stopFile)
                {
                    if (Path.GetDirectoryName(stopFile) is { Length: > 0 } folder)
                    {
                        Directory.CreateDirectory(folder);
                    }
                    File.WriteAllText(stopFile, text);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                CleanStop(row);
                return state.Complete(command, $"could not write the stop for job {id}: {ex.Message}. `pilot job {id} cancel` ends it");
            }
            state.PutJob(row with { Kept = kept with { StopAskedBy = by, StopAskedAt = at }, Step = $"stop asked by {by}" });
            return state.Complete(command, null, way: kept.StopFile is { } file
                ? $"asked job {id} to stop: the line ends at its next safe point (it reads {file}) and is not restarted"
                : $"asked job {id} to stop: its current run goes on to its end and no restart follows (it has no stop file, so only `pilot job {id} cancel` ends a run early)");
        }
    }

    /// <summary>
    /// A kept job ended and nobody follows it (its owner ended, or it had none): one For-you card names it, how it ended, its restarts and the two commands to
    /// read it and take it over (PIL653). Once per job: a card closed by a follow is not raised again.
    /// </summary>
    private void RaiseKeptEnded(JobRow job)
    {
        if (job.Kept is not { } kept || state.CardsOf(KeptEndedKind, Verbs.JobTarget(job.Id)).Length > 0)
        {
            return;
        }
        var row = state.Jobs().FirstOrDefault(j => j.Id == job.Id) ?? job;
        var restarts = kept.Restarts is > 0 and var k ? $"{k} {(k == 1 ? "restart" : "restarts")}" : "no restarts";
        state.RaiseCard(CardBin.ForYou, KeptEndedKind, Verbs.JobTarget(job.Id), $"Kept job {job.Id} ended with nobody following it",
            $"It {HowOf(row)} ({restarts}). `pilot job {job.Id} follow` takes it over and says how it ended; `pilot job {job.Id} log` prints its output.",
            [new CardChoice { Label = "Mark it read", Verb = Verbs.Dismiss, Target = "" }],
            summary: $"Kept job {job.Id} {HowOf(row)} ({restarts}) and nobody follows it: `pilot job {job.Id} follow` takes it over, `pilot job {job.Id} log` reads it.");
    }

    /// <summary>How a kept job stands, for <c>follow</c> and <c>pilot job</c>: its state, restarts and last wake.</summary>
    private static string KeptStand(JobRow row)
    {
        var parts = new List<string> { row.EndedAt is null ? row.State.ToString().ToLowerInvariant() : HowOf(row) };
        if (row.Kept is { } kept)
        {
            if (kept.Restarts is > 0 and var k)
            {
                parts.Add(kept.MaxRestarts is { } of ? $"restart {k} of {of}" : $"{k} restarts");
            }
            if (kept.WokeLine is { } line)
            {
                parts.Add($"last wake on \"{line}\"");
            }
        }
        return $"job {row.Id}: {string.Join(", ", parts)}";
    }

    /// <summary>
    /// <c>follow-job job/&lt;id&gt; &lt;session id&gt;</c> (PIL653): makes that session the kept job's owner, so the end, the restarts and the wakes go to it and no longer to
    /// the old owner. A kept job that ended and was not told to a live session says how it ended and is marked told to this session, which closes its card.
    /// Refused without a session (a terminal has none to wake), for a job that is not kept, and for a flight's or PR's session, which ends with its flight.
    /// </summary>
    public CommandResult FollowJob(CommandRequest command)
    {
        var id = command.Target.StartsWith(Verbs.JobTargetPrefix, StringComparison.Ordinal) ? command.Target[Verbs.JobTargetPrefix.Length..] : command.Target;
        if (command.Args is not [{ Length: > 0 } sessionId, ..])
        {
            return state.Complete(command, $"a terminal has no session to wake: run `pilot job {id} follow` from the Claude session that takes the work over");
        }
        var session = state.Sessions().FirstOrDefault(s => s.Id == sessionId);
        if (session is null)
        {
            return state.Complete(command, $"There is no session {sessionId} to wake with the job's end");
        }
        if (session.Role is SessionRole.Worker or SessionRole.Reviewer or SessionRole.Planner or SessionRole.Fixer)
        {
            return state.Complete(command, $"a kept job outlives a flight's session, which ends with its flight: follow job {id} from your own session or a terminal's Claude session");
        }
        lock (_rowLock)
        {
            var row = state.Jobs().FirstOrDefault(j => j.Id == id);
            if (row is null)
            {
                return state.Complete(command, $"There is no job {id}");
            }
            if (row.Kept is null)
            {
                return state.Complete(command, $"job {id} is not a kept job: only a kept job outlives its session and is followed (`pilot job {id}` shows it)");
            }
            if (row.EndedAt is null)
            {
                var before = row.OwnerName ?? "nobody";
                if (row.Owner == session.Id)
                {
                    return state.Complete(command, null, way: $"you already follow it: {KeptStand(row)}");
                }
                var adopted = new Adopted(id, session.Id, session.Name, session.Flight, session.Leg);
                if (row.State == JobState.Running)
                {
                    state.PutJob(adopted.Apply(row));
                }
                _signals.Writer.TryWrite(adopted);
                return state.Complete(command, null, way: $"you now follow it, so its end, its restarts and its wakes go to you and no longer to {before}: {KeptStand(row)}");
            }
            if (row.Told && row.ToldWay is not ("owner-ended" or "gone") && row.Owner is not null)
            {
                return state.Complete(command, null, way: $"it ended and was told to {row.OwnerName ?? row.Owner} ({row.ToldWay}): {KeptStand(row)}. `pilot job {id} log` prints its output");
            }
            state.PutJob(row with { Owner = session.Id, OwnerName = session.Name, Flight = session.Flight, Leg = session.Leg, Told = true, ToldAt = time.GetUtcNow(), ToldWay = $"followed by {session.Name}" });
            state.CloseCardsAbout(Verbs.JobTarget(id), $"followed by {session.Name}", KeptEndedKind);
            return state.Complete(command, null, way: $"it ended with nobody following it, and you are told now: {KeptStand(row)} after {row.RanWords(time.GetUtcNow())}. {JobLog.ReadWith(id, "its whole output")}");
        }
    }

    /// <summary>Once a kept job has ended: the node's marker goes, and the job's stop file only while it still holds the text the node wrote (a line that rewrote it keeps it).</summary>
    private static void CleanStop(JobRow row)
    {
        if (row.Kept is not { } kept)
        {
            return;
        }
        try
        {
            File.Delete(KeptJob.MarkerOf(row.LogPath));
            if (kept is { StopFile: { } stopFile, StopAskedBy: { } by, StopAskedAt: { } at } && File.Exists(stopFile) && File.ReadAllText(stopFile) == KeptJob.StopText(by, at))
            {
                File.Delete(stopFile);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Left behind: the next run of the line finds its stop file and stops, so it is said on the log of the next one, not here.
        }
    }

    /// <summary>How a job ended, in the words of its owner's tell.</summary>
    private static string HowOf(JobRow job)
    {
        var restarts = job.Kept is { Restarts: > 0 and var k } ? $" (restarted {k} {(k == 1 ? "time" : "times")})" : "";
        return job switch
        {
            { State: JobState.Succeeded, Kept.StopAskedBy: { } by } => $"stopped at its safe point, asked by {by}{restarts}",
            { State: JobState.Succeeded } => "succeeded" + restarts,
            { State: JobState.Cancelled } => job.Error ?? "was cancelled",
            { Kept.StopAskedBy: { } by } => $"failed: {job.Error} (a stop was asked by {by}){restarts}",
            _ => $"failed: {job.Error}{restarts}",
        };
    }

    /// <summary>
    /// A failed test or build error read in a running job's output: counted on its row now, and the owner told the first one,
    /// once, at once (a check has no owner, so it only gets the row). A refused say is no card: the end-of-run tell still comes.
    /// </summary>
    private void NoteFailure(JobRow job, TestFailures.Failure failure)
    {
        JobRow? toTell = null;
        lock (_rowLock)
        {
            if (state.Jobs().FirstOrDefault(j => j.Id == job.Id) is not { State: JobState.Running } current)
            {
                return;
            }
            var updated = failure.IsBuildError
                ? current with { BuildErrors = current.BuildErrors + 1, FirstBuildError = current.FirstBuildError ?? failure.Name }
                : current with { TestsFailed = current.TestsFailed + 1, FirstTestFailed = current.FirstTestFailed ?? failure.Name };
            // A fail-fast run ends at its first failed test and its end names it at once: an early word would say it twice, the
            // first time wrongly ("runs on"). A build error does not stop it, so that one is still told early.
            if (!updated.FailureTold && updated.Owner is not null && updated.Kind != JobKind.Check && !(updated.FailFast && updated.TestsFailed > 0) && !HoldsStaleMiss(updated, failure) && Say is not null)
            {
                updated = updated with { FailureTold = true };
                toTell = updated;
            }
            state.PutJob(updated);
        }
        if (toTell is not null)
        {
            _earlySays[toTell.Id] = TellFirstFailureAsync(toTell, failure);
        }
    }

    /// <summary>
    /// PIL1382: how long an early failure notice to an owner the say would resume waits before it is said. A job that ends inside
    /// it is told by its end tell alone, so an idle owner is woken once, not by two messages a second apart.
    /// </summary>
    internal static readonly TimeSpan EarlyNoticeHold = TimeSpan.FromSeconds(15);

    // Per job: the holds of early notices not yet started (cancelled by the job's end), and the early says (awaited by the end tell).
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _earlyHolds = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Task> _earlySays = new(StringComparer.Ordinal);

    /// <summary>
    /// The end tell supersedes an early notice still held (dropped, FailureTold stays so it is never said later), and waits for one
    /// already saying to return rather than racing it at the session's gate.
    /// </summary>
    private async Task SupersedeEarlyNoticeAsync(string jobId)
    {
        if (_earlyHolds.TryRemove(jobId, out var hold))
        {
            try
            {
                hold.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The notice left its hold (and disposed it) between our removal and this cancel: it is past the hold, and the
                // waiting below for its say is what keeps it from racing the end tell.
            }
        }
        if (_earlySays.TryRemove(jobId, out var said))
        {
            try
            {
                await said.WaitAsync(_stopping);
            }
            catch (Exception)
            {
                // The early notice's own failure is no reason to hold back the end tell.
            }
        }
    }

    private async Task TellFirstFailureAsync(JobRow job, TestFailures.Failure failure)
    {
        try
        {
            if (job.Owner is not { } jobOwner)
            {
                return;
            }
            var sessions = state.Sessions();
            var ownerRow = OwnerRow(jobOwner, sessions);
            var target = WakeTarget(jobOwner, job.OwnerName);
            var handed = "";
            if (ownerRow is not null)
            {
                var candidates = ownerRow.Role == SessionRole.Worker
                    ? sessions.Where(s => s.Flight == ownerRow.Flight && s.Leg == ownerRow.Leg).ToArray()
                    : sessions;
                if (Sessions.SessionMessenger.ReplacedBy(ownerRow, candidates, state.CurrentWatchtower) is { } replacement)
                {
                    target = replacement.Id;
                    handed = $"Your predecessor {ownerRow.Name} ({ownerRow.Id}), the session you replaced, started this job; what it shows so far is passed on to you.\n";
                }
                else if (OwnerEnded(ownerRow, job))
                {
                    return;
                }
            }
            else if (Ledger?.Find([jobOwner]) is { EndedAt: not null })
            {
                return;
            }
            var what = failure.IsBuildError ? $"a build error ({failure.Name})" : $"a failed test ({failure.Name})";
            var text = $"{handed}Your job {job.Id} (`{job.Command}`, in {job.Cwd}) has {what} so far, and runs on. You will be told how it ends; {JobLog.ReadWith(job.Id, "the output so far")}.";
            if ((sessions.FirstOrDefault(s => s.Id == target) ?? ownerRow) is { } sayRow && Sessions.SessionMessenger.Choose(sayRow) == SayWays.Resumed)
            {
                // An owner the say would resume: hold the notice, so a job that ends inside the window is told by its end tell alone.
                using var hold = CancellationTokenSource.CreateLinkedTokenSource(_stopping);
                _earlyHolds[job.Id] = hold;
                try
                {
                    await Task.Delay(EarlyNoticeHold, time, hold.Token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                // Taken out of the holds by the end tell first means the end tell owns the delivery.
                if (!_earlyHolds.TryRemove(job.Id, out _))
                {
                    return;
                }
            }
            if (Say is { } say)
            {
                await say(new CommandRequest { Verb = Verbs.Say, Target = Verbs.SessionTarget(target), Args = [text], Who = LegWatch.Who }, _stopping);
            }
        }
        catch (Exception)
        {
            // Not told early: no card for it, the end of the run is still told.
        }
    }

    private void ReleaseHold(string id)
    {
        if (_holds.TryRemove(id, out var hold))
        {
            hold.Dispose();
        }
    }

    /// <summary>The memory the processes of a job's tree hold in all, in bytes; null when none of it could be read.</summary>
    private long? HeldBy(JobProcessInfo[] tree)
    {
        if (MemorySample is { } sample)
        {
            return sample(tree);
        }
        long? total = null;
        foreach (var process in tree)
        {
            if (ProcessTable.MemoryOf(process.Pid) is { } bytes)
            {
                total = (total ?? 0) + bytes;
            }
        }
        return total;
    }

    /// <summary>The exit code its wrapper left in <paramref name="path"/>; null while there is none (or it is not a number yet).</summary>
    private static int? ReadExit(string path)
    {
        try
        {
            return int.TryParse(File.ReadAllText(path).Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var code) ? code : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Waits for a killed process to be gone, so its files can be read to the end and its script deleted.</summary>
    private static async Task GoneAsync(JobProcess process)
    {
        for (var i = 0; i < 200 && process.IsAlive(); i++)
        {
            await Task.Delay(50, CancellationToken.None);
        }
    }

    /// <summary>The most compiler errors a tell lists before it says how many more there are.</summary>
    internal const int CompileErrorCap = 30;

    /// <summary>
    /// For a failed heavy job whose log holds compiler errors: each distinct one, capped, and the rule to fix all of them and compile
    /// the project before the next full run (#1396). Empty for any other job, or when the log cannot be read.
    /// </summary>
    private static string CompileErrorBlock(JobRow job)
    {
        if (!IsHeavy(job.Command) || job.LogPath is not { Length: > 0 } path)
        {
            return "";
        }
        List<string> errors;
        try
        {
            errors = TestFailures.CompilerErrors(File.ReadLines(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "";
        }
        if (errors.Count == 0)
        {
            return "";
        }
        var listed = string.Join('\n', errors.Take(CompileErrorCap));
        var more = errors.Count > CompileErrorCap ? $"\nand {errors.Count - CompileErrorCap} more" : "";
        return $"\nThe compiler errors ({errors.Count} distinct):\n{listed}{more}\nYou must fix all of them and compile the project before the next full run (a light compile: build the test project with -p:BuildProjectReferences=false), not one error per full run.";
    }

    /// <summary>Says how the job ended to its owner, a real turn for an idle worker; a wake that fails rings, so the result is never lost in silence.</summary>
    internal async Task TellAsync(JobRow job, CancellationToken cancellationToken, string[]? last = null)
    {
        // A kept job that ended with no owner has nobody to tell: a card says so, once (PIL653).
        if (job.Kept is not null && job.Owner is null && !job.Told && job.EndedAt is not null)
        {
            RaiseKeptEnded(job);
            return;
        }
        // Once only: a row already told (by this node, or one before it) is never told again.
        if (job.Owner is null || Say is null || job.Told || state.Jobs().FirstOrDefault(j => j.Id == job.Id) is { Told: true })
        {
            return;
        }
        // PIL1382: an early notice still held is dropped, one already saying is waited for: this tell is the one message.
        await SupersedeEarlyNoticeAsync(job.Id);
        var took = job.RanWords(time.GetUtcNow());
        var how = HowOf(job);
        // The first build error or failed test is named here too: the early notice that this tell supersedes said it, and the
        // last 12 lines of a real run (a test summary, many errors) need not hold it.
        var firstRow = state.Jobs().FirstOrDefault(j => j.Id == job.Id) ?? job;
        // A job that succeeded and still printed an error line (a check that does it on purpose) says it as a line it printed, not as
        // a failure it had.
        var printed = job.State == JobState.Succeeded;
        if (firstRow.FirstBuildError is { Length: > 0 } firstError)
        {
            how += printed ? $" (it printed an error line, the first: {firstError}; the exit code was 0)" : $" (first build error: {firstError})";
        }
        if (firstRow.FirstTestFailed is { Length: > 0 } firstTest)
        {
            how += printed ? $" (it printed a failed-test line, the first: {firstTest}; the exit code was 0)" : $" (first failed test: {firstTest})";
        }
        var lines = (job.State == JobState.Failed ? CompileErrorBlock(job) : "") + (last is { Length: > 0 } ? "\nIts last lines:\n" + string.Join('\n', last.TakeLast(12)) : "");
        var rerun = _rerunNotes.TryGetValue(job.Id, out var note) ? $" ({note})" : "";
        var onPeer = job.IsMirror ? $" on {job.Node}, as {job.RemoteId} there" : "";
        var text = $"Your job {job.Id} (`{ScriptText.CutLine(job.Command)}`, in {job.Cwd}{onPeer}) {how}{rerun}, after {took}.{lines}\n{JobLog.ReadWith(job, "the whole output")}. Carry on from here.";
        if (Ready is not null)
        {
            // Pilot #810: the judgement of the owner below reads the session rows, and until the tracker's first poll those are the
            // ones the journal restored, not ones this node has seen. A job that died while no node ran is told right at the node's
            // start, so it raced that poll: the owner was judged ended or gone from a row nothing had checked, the job marked told
            // with no say, and a live worker never heard of it. The owner is judged only once the first poll has listed the rows
            // (bounded by ReadyBudget, and stopping with the node).
            try
            {
                await FirstPollSeen().WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                // The node is stopping before its first poll: the row stays untold for the next node's sweep.
                LogTell(job, job.Owner, null, "node stopping");
                return;
            }
        }
        var sessions = state.Sessions();
        var ownerRow = OwnerRow(job.Owner, sessions);
        var target = WakeTarget(job.Owner, job.OwnerName);
        string? replacedTo = null;
        if (ownerRow is not null)
        {
            // A session replaced by a later one of its role (a go-around, a restart) hands its jobs on: the end goes to the
            // current session, saying whose job it was (#601).
            var candidates = ownerRow.Role == SessionRole.Worker
                ? sessions.Where(s => s.Flight == ownerRow.Flight && s.Leg == ownerRow.Leg).ToArray()
                : sessions;
            if (Sessions.SessionMessenger.ReplacedBy(ownerRow, candidates, state.CurrentWatchtower) is { } replacement)
            {
                target = replacement.Id;
                replacedTo = replacement.Id;
                text = $"Your predecessor {ownerRow.Name} ({ownerRow.Id}), the session you replaced, started this job; its result is passed on to you.\n{text}";
            }
            else if (OwnerEnded(ownerRow, job))
            {
                // The owner ended (finished, crashed or stopped) and nothing took its place: nobody is waiting on this job.
                // A finished turn that came while this job was open is not one: the say below resumes the session (#893).
                LogTell(job, target, ownerRow, "owner ended");
                // The card first: a reader that sees the row told finds the card too.
                RaiseKeptEnded(job);
                MarkTold(job, "owner-ended");
                return;
            }
        }
        else if (Ledger?.Find([job.Owner]) is { EndedAt: not null })
        {
            // No row for the owner, and the ledger says its session ended: nobody is waiting on this job.
            LogTell(job, target, null, "owner ended");
            // The card first: a reader that sees the row told finds the card too.
            RaiseKeptEnded(job);
            MarkTold(job, "owner-ended");
            return;
        }
        var targetRow = sessions.FirstOrDefault(s => s.Id == target) ?? ownerRow;
        if (Outage is { Since: { } outageSince })
        {
            // Sessions are not taking turns, so this tell would be lost: the row stays untold, and the sweep tells it once the outage has
            // ended (not tried yet, so it is not skipped as one already tried). Said once per outage, not at every look of the sweep.
            _tried.TryRemove(job.Id, out _);
            if (!_heldLogged.TryGetValue(job.Id, out var logged) || logged != outageSince)
            {
                _heldLogged[job.Id] = outageSince;
                LogTell(job, target, targetRow, HeldOutcome);
            }
            return;
        }
        bool ok;
        string? error;
        string? way = null;
        var threw = false;
        try
        {
            var said = await Say(Retried(new CommandRequest { Verb = Verbs.Say, Target = Verbs.SessionTarget(target), Args = [text], Who = LegWatch.Who }), cancellationToken);
            (ok, error, way) = (said.Ok, said.Error, said.Way);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The node is stopping: the row stays untold for the next node's sweep.
            LogTell(job, target, targetRow, "node stopping");
            return;
        }
        catch (Exception ex)
        {
            // A say that throws is a say that failed: it rings like a refused one (once), rather than faulting the caller
            // silently, and unlike a refusal it is tried again by the next sweep, as the fault may have been a passing one.
            _tried.TryRemove(job.Id, out _);
            threw = true;
            (ok, error) = (false, $"{ex.GetType().Name}: {ex.Message}");
            LogTell(job, target, targetRow, $"failed: {error}");
            if (!_rang.TryAdd(job.Id, 0))
            {
                return;
            }
        }
        if (!threw)
        {
            string outcome;
            if (ok)
            {
                outcome = replacedTo is null ? way ?? "relayed" : $"{way ?? "relayed"} (replaced-to {replacedTo})";
            }
            else if (SessionMessenger.IsFolderGone(error))
            {
                outcome = $"folder gone: {LegCommander.OneLine(error ?? "")}";
            }
            else if (SessionMessenger.IsSavedStateMissing(error))
            {
                outcome = $"saved state missing: {LegCommander.OneLine(error ?? "")}";
            }
            else
            {
                outcome = $"refused: {LegCommander.OneLine(error ?? "no reason given")}";
            }
            LogTell(job, target, targetRow, outcome);
        }
        if (ok)
        {
            MarkTold(job, replacedTo is not null ? $"replaced-to {replacedTo}" : way ?? SayWays.Relayed, targetRow?.State == SessionState.Working, targetRow?.ContextTokens);
            // A card an earlier try rang ("could not be told") is out of date now it has been told.
            state.CloseCardsAbout(Verbs.JobTarget(job.Id), "told on a later try", UntoldKind);
        }
        else if (ownerRow is null && !threw)
        {
            // The node has no row for the owner and its session refused the say (it is gone): nobody is waiting on this job.
            // Marked told, quietly, so a session long gone is not rung for again on every node start.
            MarkTold(job, "gone");
        }
        else if (!threw && SessionMessenger.IsFolderGone(error))
        {
            // Nobody can be resumed in a folder that is gone, so this refusal is permanent (#1395); a landed flight's plane
            // removed is the same case. Final like an owner with no row: marked told quietly, any earlier card closed, no ring.
            MarkTold(job, "gone");
            state.CloseCardsAbout(Verbs.JobTarget(job.Id), "owner's folder is gone", UntoldKind);
        }
        else if (!threw && SessionMessenger.IsSavedStateMissing(error))
        {
            // Claude Code cannot resume a session whose saved state is missing, so the refusal is permanent (#1766), as for a gone
            // folder: marked told quietly, any earlier card closed, no ring. The leg's own worker-failed card already covers the leg (card c24661).
            MarkTold(job, "gone");
            state.CloseCardsAbout(Verbs.JobTarget(job.Id), "owner's saved state is missing", UntoldKind);
        }
        else
        {
            state.RaiseCard(CardBin.Ring, UntoldKind, Verbs.JobTarget(job.Id), $"Job {job.Id} ended and its owner could not be told",
                $"{how}; the say was refused: {error}",
                summary: $"Tell {job.OwnerName ?? job.Owner} yourself that job {job.Id} ended: its session refused the message ({LegCommander.OneLine(error ?? "no reason given")}).");
        }
    }

    private static string Took(TimeSpan span) =>
        span.TotalHours >= 1 ? $"{(int)span.TotalHours}h {span.Minutes}m" : span.TotalMinutes >= 1 ? $"{(int)span.TotalMinutes}m {span.Seconds}s" : $"{Math.Max(0, (int)span.TotalSeconds)}s";

    private static string Clip(string line) => line.Trim() is { Length: > 200 } long_ ? long_[..200] + "…" : line.Trim();

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        // The jobs are left running, and their rows Running: the next node finds them again. Each watch lets go of its job
        // (the stopping token ends it) and is waited for, so none acts on a row after the node is gone.
        _stoppingNow = true;
        await base.StopAsync(cancellationToken);
        try
        {
            await Task.WhenAll([.. _watches.Values, .. _mirrorCancels.Keys]).WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
        }
        // Checks still waiting keep their rows Queued for the next node, which puts them back in their place; only their waiters go,
        // with the callers that go with this node (pilot #737).
        foreach (var waiting in state.Jobs().Where(j => j.Kind == JobKind.Check && j.State is JobState.Queued or JobState.Running && _mine.ContainsKey(j.Id)).ToList())
        {
            if (_checkWaiters.TryRemove(waiting.Id, out var waiter))
            {
                waiter.TrySetCanceled();
            }
        }
    }

    // Told job id to the owner row it was judged ended for good on (RetellSilentAsync); in memory, empty at each node start.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SessionRow> _settledOwner = new(StringComparer.Ordinal);

    // Told job ids whose baselines were forgotten because the tell was owner-ended or gone, so that is done once, not every tick.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _tellForgotten = new(StringComparer.Ordinal);

    /// <summary>
    /// The session rows of one sweep, indexed once: by id, by session id and each earlier id (newest start first), live background rows
    /// by name and role, and the rows of a worker's flight and leg. Each lookup finds the row OwnerRow and WakeTarget find over the same rows.
    /// </summary>
    private sealed class SessionIndex
    {
        private readonly SessionRow[] _all;
        private readonly Dictionary<string, SessionRow> _byId = new(StringComparer.Ordinal);
        private readonly Dictionary<string, SessionRow> _byAnyId = new(StringComparer.Ordinal);
        private readonly Dictionary<(string, SessionRole), DateTimeOffset> _liveStart = [];
        private Dictionary<(string?, string?), SessionRow[]>? _byLeg;
        private Dictionary<(string, SessionRole), SessionRow[]>? _byNameRole;

        public SessionIndex(SessionRow[] all)
        {
            _all = all;
            foreach (var s in all)
            {
                _byId.TryAdd(s.Id, s);
                Newest(s.SessionId, s);
                foreach (var earlier in s.EarlierSessionIds ?? [])
                {
                    Newest(earlier, s);
                }
                if (s.Kind == SessionKind.Background && s.State is SessionState.Working or SessionState.Waiting or SessionState.Idle)
                {
                    var key = (s.Name, s.Role);
                    if (!_liveStart.TryGetValue(key, out var at) || s.StartedAt > at)
                    {
                        _liveStart[key] = s.StartedAt;
                    }
                }
            }
        }

        // The first of equal starts wins, as OrderByDescending(StartedAt).FirstOrDefault() does over the same order.
        private void Newest(string id, SessionRow s)
        {
            if (!_byAnyId.TryGetValue(id, out var known) || s.StartedAt > known.StartedAt)
            {
                _byAnyId[id] = s;
            }
        }

        public SessionRow? ById(string id) => _byId.GetValueOrDefault(id);

        public SessionRow? OwnerRow(string owner) => ById(owner) ?? _byAnyId.GetValueOrDefault(owner);

        public string WakeTarget(string owner) => _byId.ContainsKey(owner) ? owner : _byAnyId.GetValueOrDefault(owner)?.Id ?? owner;

        /// <summary>Whether a live background row of the row's name and role started after it: a superset of the rows ReplacedBy can pick.</summary>
        public bool HasLiveReplacement(SessionRow row) => _liveStart.TryGetValue((row.Name, row.Role), out var at) && at > row.StartedAt;

        /// <summary>
        /// The rows ReplacedBy picks a non-watchtower replacement among: for a worker the rows of its flight and leg, as before; for any other
        /// owner the rows of its name and role, the only ones ReplacedByNewest can take (it is asked with no watchtower here), in the order of the
        /// whole list, so its newest-first pick with ties to the first finds the same row. Not every session per told row.
        /// </summary>
        public SessionRow[] CandidatesOf(SessionRow owner)
        {
            if (owner.Role != SessionRole.Worker)
            {
                _byNameRole ??= _all.GroupBy(s => (s.Name, s.Role)).ToDictionary(g => g.Key, g => g.ToArray());
                return _byNameRole.GetValueOrDefault((owner.Name, owner.Role)) ?? [];
            }
            _byLeg ??= _all.GroupBy(s => (s.Flight, s.Leg)).ToDictionary(g => g.Key, g => g.ToArray());
            return _byLeg.GetValueOrDefault((owner.Flight, owner.Leg)) ?? [];
        }
    }

    /// <summary>
    /// The row to wake with a job's end: its owner's, or, once that has ended, the newest live session of the owner's name.
    /// A worker Claude Code continued as a copy is a row of its own, and the first row's session has stopped, so waking it
    /// would leave the copy, which holds the later conversation, waiting on a job it never hears of (TIA1774's j3).
    /// </summary>
    private SessionRow? OwnerRow(string owner, SessionRow[] sessions) =>
        sessions.FirstOrDefault(s => s.Id == owner)
        ?? sessions.Where(s => s.SessionId == owner || s.EarlierSessionIds?.Contains(owner) == true).OrderByDescending(s => s.StartedAt).FirstOrDefault();

    /// <summary>
    /// Whether the tracker saw a session end on its own, for good (two polls, nothing replaced it), so no one waits on its jobs.
    /// A row that is merely not live (one the node restored, a blip) is not one, and its jobs still try the session. Set by the
    /// node; null in a bare runner (#327).
    /// </summary>
    public Func<string, bool>? EndedForGood { get; set; }

    /// <summary>
    /// Whether the row ended after a finished turn (a --bg session Claude Code ended by design), as the tracker sees it. Set by the
    /// node; null in a bare runner, where no end counts so (#893).
    /// </summary>
    public Func<string, bool>? EndedAfterTurn { get; set; }

    /// <summary>
    /// Whether the owner's end was a finished turn that came while <paramref name="job"/> was still queued or running: the job's
    /// outcome is said to it, which resumes the background session, so it is not "owner ended" for this job (#893).
    /// A wound-down or stopped owner is not one, and neither is a crash.
    /// </summary>
    private bool EndedWhileJobOpen(SessionRow row, JobRow job)
    {
        if (EndedAfterTurn?.Invoke(row.Id) != true || WindDown.Why(state, Ledger, row) is not null)
        {
            return false;
        }
        var entry = Ledger?.Find([row.SessionId, row.Id, .. row.EarlierSessionIds ?? []]);
        if (entry is { EndReason: not null and not SessionEndReasons.Finished })
        {
            return false;
        }
        // The job was open at the end unless it had ended before it; with no ledger time the row's own end is what is known.
        var endedAt = entry?.EndedAt ?? row.EndedAt;
        return endedAt is not { } at || at <= (job.EndedAt ?? time.GetUtcNow());
    }

    private bool EndedNormally(SessionRow row) =>
        WindDown.Why(state, Ledger, row) is not null
        || Ledger?.Find([row.SessionId, row.Id, .. row.EarlierSessionIds ?? []]) is { EndReason: SessionEndReasons.Finished };

    /// <summary>
    /// The owner was left stopped by the node's own interrupted resume (PIL1543): its end is the node's, so its jobs' ends are told to it,
    /// which resumes it. A wound-down owner is judged as before.
    /// </summary>
    private bool LeftMidResume(SessionRow row) =>
        Ledger?.LeftMidResume([row.SessionId, row.Id, .. row.EarlierSessionIds ?? []]) == true && WindDown.Why(state, Ledger, row) is null;

    private CommandRequest Retried(CommandRequest request) => MarkRetried?.Invoke(request) ?? request;

    private bool EndedForJobs(SessionRow row) =>
        !LeftMidResume(row) && (EndedNormally(row) || EndedForGood?.Invoke(row.Id) == true);

    /// <summary>The owner ended and nothing took its place, for this job: nobody is waiting on it.</summary>
    private bool OwnerEnded(SessionRow row, JobRow job) =>
        !EndedWhileJobOpen(row, job) && EndedForJobs(row);

    internal string WakeTarget(string owner, string? ownerName) => WakeTarget(owner, state.Sessions());

    /// <summary>
    /// The row a job's tell goes to, from <paramref name="sessions"/> as the caller read them. By id only, never a namesake (#542): the
    /// owner's own row, or the row its id moved to (a continuation lists it among its earlier ids), else the owner as recorded.
    /// </summary>
    internal static string WakeTarget(string owner, IReadOnlyList<SessionRow> sessions)
    {
        if (sessions.Any(s => s.Id == owner))
        {
            return owner;
        }
        return sessions.Where(s => s.SessionId == owner || s.EarlierSessionIds?.Contains(owner) == true)
            .OrderByDescending(s => s.StartedAt).FirstOrDefault()?.Id ?? owner;
    }

}
