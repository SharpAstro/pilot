using System.Text.Json.Serialization;

namespace Pilot.Contracts;

/// <summary>
/// A long run handed to the node (<c>pilot run</c>): a full test suite, a long build. The node runs it on its own,
/// never a request's; its owner (the session that handed it over) ends its turn and is woken with the result, so no
/// worker sits polling. The same model as tianwen's jobs (<c>JobDto</c>: a state, a step, an error, start and end), with
/// what a command run needs beside it.
/// </summary>
public sealed record JobRow
{
    /// <summary><c>j&lt;n&gt;</c>, unique on the node for good.</summary>
    public required string Id { get; init; }

    /// <summary>
    /// The name of the peer node the job runs on (<c>DE1</c>), set on the mirror row a session's <c>pilot run --node X</c> leaves on its own node (pilot #229);
    /// null for a job of this node. A mirror row holds no process, slot or log here: no local path runs, recovers, counts or kills it, and it only says what the
    /// owner waits on. Optional, so <see cref="NodeWire.Version"/> stays; an older node drops it (<c>FileJournal.StoreContract</c> says what then happens).
    /// </summary>
    public string? Node { get; init; }

    /// <summary>The job's id on <see cref="Node"/> (<c>j59</c>); null for a job of this node. Optional, so <see cref="NodeWire.Version"/> stays.</summary>
    public string? RemoteId { get; init; }

    /// <summary>Whether this row mirrors a job that runs on another node (<see cref="Node"/> is set), and so is none of this node's to run, recover, count or kill.</summary>
    [JsonIgnore]
    public bool IsMirror => Node is { Length: > 0 };

    /// <summary>Where a mirror row's job runs, in the words every page and the CLI use: <c>on DE1 as j59</c>; null for a job of this node. The one wording, so they cannot drift.</summary>
    [JsonIgnore]
    public string? RunsOn => IsMirror ? RemoteId is { Length: > 0 } remote ? $"on {Node} as {remote}" : $"on {Node}" : null;

    /// <summary>What it runs, as a shell would: <c>dotnet test src/TianWen.Lib.Tests</c>.</summary>
    public required string Command { get; init; }

    /// <summary>The folder it runs in.</summary>
    public required string Cwd { get; init; }

    /// <summary>The session row to wake with the result (<see cref="SessionRow.Id"/>); null for one handed over from a terminal.</summary>
    public string? Owner { get; init; }

    /// <summary>The owner's name, as the row said when the job started.</summary>
    public string? OwnerName { get; init; }

    /// <summary>The session that started it, or whose flight's check it is, where <see cref="OwnerName"/> names none: what the job sends to the node counts as that one's. Null for the person's and the node's own.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? By { get; init; }

    /// <summary>The key of the machine that asked for it, for one that another machine did (<see cref="CommandRequest.Machine"/>): it ends when that one may not command this node any more. Null for a job from here.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Machine { get; init; }

    /// <summary>The flight and leg its owner flies, when it is a worker; null otherwise.</summary>
    public string? Flight { get; init; }

    public string? Leg { get; init; }

    /// <summary>What the job is: a run handed over by a session or terminal, or a leg's check the node runs itself (its <see cref="Flight"/> and <see cref="Leg"/> say whose). A row from before this reads as a run.</summary>
    public JobKind Kind { get; init; } = JobKind.Run;

    public required JobState State { get; init; }

    /// <summary>What it is doing now (its last line of output), or what it came to once it ended.</summary>
    public string? Step { get; init; }

    /// <summary>The node's job slots (how many jobs may run at once), as last said on a queued row; null on any other row and from an older node.</summary>
    public int? Slots { get; init; }

    /// <summary>True on a queued row when <see cref="Slots"/> is the ceiling of auto (max-jobs auto, PIL986), not a fixed count: the slots line then names no idle slots; null for fixed slots and from an older node.</summary>
    public bool? SlotsAuto { get; init; }

    /// <summary>Whether a queued job waits on a sibling hold, a running job's build of a clone it shares; null elsewhere and from an older node.</summary>
    public bool? WaitsOnSibling { get; init; }

    /// <summary>
    /// On a queued row, when a sibling or build hold first left a slot of the node idle: the queue's head waits only on that hold while
    /// the node runs fewer jobs than it has slots, and it has done since this time. Null while no slot stands idle for a hold, on any
    /// other row and from an older node. Optional, so the wire version stays (PIL802).
    /// </summary>
    public DateTimeOffset? HoldIdleSince { get; init; }

    /// <summary>Why it failed (its exit code, a timeout); null unless it did.</summary>
    public string? Error { get; init; }

    /// <summary>Its exit code, once it has ended by itself.</summary>
    public int? ExitCode { get; init; }

    /// <summary>The whole of its output, on the node's machine.</summary>
    public required string LogPath { get; init; }

    /// <summary>
    /// Where its exit code is written when it ends: <see cref="LogPath"/> plus <c>.exit</c>. The job's own wrapper writes it, so
    /// a node that was away while the job ended still finds how it ended. Set when it is handed over, present once it has ended.
    /// </summary>
    public string? ExitPath { get; init; }

    /// <summary>The process id of the job's wrapper, once it has started: what a cancel, a timeout or a later node finds it by. Null while it waits.</summary>
    public int? Pid { get; init; }

    /// <summary>When that process started: a pid alone can be another process's after a reboot, so it only counts while this matches.</summary>
    public DateTimeOffset? ProcessStartedAt { get; init; }

    /// <summary>
    /// The shell that ran its line, set when it starts: <c>pwsh</c> on Windows, <c>git-bash &lt;path&gt;</c> for a line whose head is
    /// <c>bash</c> or <c>sh</c> there (never WSL's launcher), the wrapper's shell on Linux (<c>/bin/bash</c>, else <c>/bin/sh</c>). The same
    /// text is the first line of its log (<c>shell: …</c>). Null while it waits, and on a row from before the node said it; optional, so
    /// the wire version stays.
    /// </summary>
    public string? Shell { get; init; }

    /// <summary>The script file the job runs, on Windows (the node deletes it once the job has ended); null on Linux, where the wrapper is a command line.</summary>
    public string? ScriptPath { get; init; }

    /// <summary>
    /// What Node.Lib reported held when the job started, one line per hold (breakaway, priority, group, scope, output), such as
    /// <c>priority: applied (the whole tree)</c>. Null while it waits, and on a row from before the node kept it; optional, so the wire version stays.
    /// </summary>
    public string[]? Held { get; init; }

    /// <summary>
    /// What kind of command it is, for what it costs in memory (<c>repo|tool verb|target|flags</c>): set when it is handed over, and
    /// what a later run of the same kind is estimated from. Null on a row from before the node measured memory.
    /// </summary>
    public string? MemoryKey { get; init; }

    /// <summary>
    /// Environment variables the node adds to this job's process, beyond its own (a check rerun without NuGet's HTTP cache, pilot
    /// #1064). Null on a row from an older node and on any job that adds none.
    /// </summary>
    public IReadOnlyDictionary<string, string>? ExtraEnvironment { get; init; }

    /// <summary>The median, in bytes, of the samples taken every 2 s of the job's process tree: the run's value in the estimate, which a short spike does not move. Null until it has ended, or when none could be taken.</summary>
    public long? MemoryMedian { get; init; }

    /// <summary>The highest of those samples, in bytes: shown, never gated on.</summary>
    public long? MemoryPeak { get; init; }

    /// <summary>The cores the job's process tree used on average over its run (all its CPU over all the time seen, not counting time paused), read at the same looks as the memory. Null until it has ended, when fewer than two readings were taken, and on a row from before this.</summary>
    public double? CoresAverage { get; init; }

    /// <summary>The most cores it used between two looks. Null as <see cref="CoresAverage"/> is.</summary>
    public double? CoresPeak { get; init; }

    /// <summary>How long it may run before the node stops it.</summary>
    public required TimeSpan Timeout { get; init; }

    /// <summary>When it started; for a job still <see cref="JobState.Queued"/>, when it was handed over.</summary>
    public required DateTimeOffset StartedAt { get; init; }

    /// <summary>When it was handed over, if it had to wait its turn; null for a job that started at once.</summary>
    public DateTimeOffset? QueuedAt { get; init; }

    /// <summary>Null while it runs.</summary>
    public DateTimeOffset? EndedAt { get; init; }

    /// <summary>
    /// When its process tree was frozen (<c>pause-job</c>); null unless it is paused now. A paused job's <see cref="State"/> stays
    /// <see cref="JobState.Running"/>, so every "Running or Queued" check still counts it as live and it keeps its max-jobs slot.
    /// </summary>
    public DateTimeOffset? PausedAt { get; init; }

    /// <summary>The time it has spent paused so far, not counting the span that is running now (<see cref="PausedAt"/>); its timeout is pushed out by this much.</summary>
    public TimeSpan PausedFor { get; init; }

    /// <summary>Who paused it (#2015): a session's name or a client. Null unless it is paused now, and on a pause from before this.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PausedBy { get; init; }

    /// <summary>Why it waits and what would let it go on (<c>pause --why</c>, #2015), on one line. Null unless it is paused now and a reason was given.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PausedWhy { get; init; }

    /// <summary>Whether this pause has had its job-paused card (#2015): set once it is raised, so a restart or a dismissal raises no second one. Cleared with the pause.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? PauseCarded { get; init; }

    /// <summary>
    /// Who paused it and why, as said beside "paused": <c> by se1-x: waits for the GPU</c>, <c> by cli</c>, or empty with neither.
    /// The reason is cut by <see cref="ScriptText.CutLine"/> unless <paramref name="whole"/>.
    /// </summary>
    public string PausedByWords(bool whole = false)
    {
        var why = PausedWhy is { Length: > 0 } reason ? whole ? ScriptText.Collapse(reason) : ScriptText.CutLine(reason) : null;
        return PausedBy is { Length: > 0 } by ? why is null ? $" by {by}" : $" by {by}: {why}" : why is null ? "" : $": {why}";
    }

    /// <summary>
    /// The time the machine slept while this job ran here (#1889), less any part it was paused: the node's own tick came late across it, and the job's
    /// process was frozen with the machine. Its timeout is pushed out by this much, as by <see cref="PausedFor"/>; no other run time counts it.
    /// Zero for a job whose process ran on (CI, a cloud VM, a mirror of another node's job) and on a row from before this.
    /// </summary>
    public TimeSpan SleptFor { get; init; }

    /// <summary>
    /// How long the job ran awake (#1889): from <see cref="StartedAt"/> to <see cref="EndedAt"/> (or <paramref name="now"/> while it runs), less the time it
    /// slept (<see cref="SleptFor"/>). Never negative. The paused span stays in it, as every page has always counted it.
    /// </summary>
    public TimeSpan RanAwake(DateTimeOffset now)
    {
        var ran = (EndedAt ?? now) - StartedAt - SleptFor;
        return ran < TimeSpan.Zero ? TimeSpan.Zero : ran;
    }

    /// <summary>
    /// A job's run time in the one wording every page, <c>pilot jobs</c> and the node's tells share (#1889): its awake time, then the sleep beside it when
    /// it slept (<c>13m 0s (slept 2h 0m)</c>), else the awake time alone.
    /// </summary>
    public string RanWords(DateTimeOffset now) =>
        SleptWords is { } slept ? $"{JobQueue.Duration(RanAwake(now))} {slept}" : JobQueue.Duration(RanAwake(now));

    /// <summary>The sleep beside a run time (<c>(slept 2h 0m)</c>); null when the job did not sleep.</summary>
    [JsonIgnore]
    public string? SleptWords => SleptFor > TimeSpan.Zero ? $"(slept {JobQueue.Duration(SleptFor)})" : null;

    /// <summary>Whether its owner was told how it ended: false until the node said it, so a wake that failed shows.</summary>
    public bool Told { get; init; }

    /// <summary>When the node marked it <see cref="Told"/> (said, or given up on); null while untold and on a row from before this. Optional, so the wire version stays.</summary>
    public DateTimeOffset? ToldAt { get; init; }

    /// <summary>How it was told: <c>relayed</c>, <c>resumed</c>, <c>owner-ended</c>, <c>replaced-to &lt;id&gt;</c> or <c>gone</c>; null while untold and on an older row. Optional, so the wire version stays.</summary>
    public string? ToldWay { get; init; }

    /// <summary>Whether its target was mid-turn when it was told (so the tell was relayed into a busy turn); null on an older row. Optional (#756).</summary>
    public bool? ToldWhileWorking { get; init; }

    /// <summary>When the node told it a second time, because the owner sat idle without acting on the first tell; null if it never did. At most once per row, so a restart does not retell. Optional (#756).</summary>
    public DateTimeOffset? RetoldAt { get; init; }

    /// <summary>How the second tell went (as <see cref="ToldWay"/>); null until retold. Optional (#756).</summary>
    public string? RetoldWay { get; init; }

    /// <summary>Whether the card for a tell that went unanswered twice was raised; null until it is. Also set, with no card, on a row the retell sweep settled because nothing waits on it or a later job of the same command and cwd superseded it (#1415). Optional (#756).</summary>
    public bool? RetellRung { get; init; }

    /// <summary>How many failed tests the node has read in the job's output so far (each test once). Zero on a row from before this.</summary>
    public int TestsFailed { get; init; }

    /// <summary>The first failed test, as <c>Class.Method</c>; null while none failed.</summary>
    public string? FirstTestFailed { get; init; }

    /// <summary>How many tests' results the node has read in the job's output so far: passed, failed or skipped (#263). Zero on a row from before this.</summary>
    public int TestsDone { get; init; }

    /// <summary>
    /// How many tests the run holds: while it runs, what the last run of the same command counted (null when none did); once it ended, its own
    /// summary's count (null when it printed none, as a run cut short does).
    /// </summary>
    public int? TestsTotal { get; init; }

    /// <summary>
    /// How far a running test job is, in a few words: <c>312/496 tests</c>, or <c>312 tests</c> where no total is known or the run has passed it;
    /// null before its first result.
    /// </summary>
    private string? TestsSoFar() =>
        State != JobState.Running || TestsDone == 0 ? null
        : TestsTotal is { } total && TestsDone <= total ? $"{TestsDone}/{total} tests"
        : $"{TestsDone} tests";

    /// <summary>
    /// How far a running job is, in the one wording every page and the CLI use (#262): <c>412/512 frames · stacking M42</c>, <c>57%</c>, <c>312/496 tests</c>;
    /// null once it ended, and before anything was read. A row with no <see cref="Progress"/> (one from before it) keeps the test words of <see cref="TestsDone"/>.
    /// </summary>
    public string? ProgressSoFar() =>
        State != JobState.Running ? null : Progress is { } progress ? progress.Words() : TestsSoFar();

    /// <summary>
    /// The time a running job has left at its rate so far (#262): its running time (less <see cref="PausedFor"/> and <see cref="SleptFor"/>) times (Total minus Done) over Done.
    /// Null without a total, unless 0 &lt; Done &lt;= Total, and once it ended.
    /// </summary>
    public TimeSpan? TimeLeft(DateTimeOffset now)
    {
        if (State != JobState.Running || Progress is not { Total: { } total, Done: var done } || done <= 0 || done > total)
        {
            return null;
        }
        var ran = now - StartedAt - PausedFor - SleptFor;
        if (ran <= TimeSpan.Zero)
        {
            return null;
        }
        // In double minutes, so a huge total (a job printing 1/1000000000) gives no estimate instead of a TimeSpan overflow.
        var minutes = ran.TotalMinutes * ((total - done) / done);
        return double.IsFinite(minutes) && minutes <= MaxTimeLeft.TotalMinutes ? TimeSpan.FromMinutes(minutes) : null;
    }

    /// <summary>The longest time left <see cref="TimeLeft"/> still states; a longer one is no estimate worth showing.</summary>
    private static readonly TimeSpan MaxTimeLeft = TimeSpan.FromDays(365);

    /// <summary>The estimate of <see cref="TimeLeft"/> in words (<c>about 12 min left at its rate</c>); null when none.</summary>
    public string? TimeLeftWords(DateTimeOffset now) =>
        TimeLeft(now) is { } left ? $"about {Math.Max(1, (int)Math.Round(left.TotalMinutes))} min left at its rate" : null;

    /// <summary>
    /// The job's progress reading, set by the node's readers (<see cref="JobProgress"/>); null while none has read anything, and on a row from before this.
    /// Optional, so <see cref="NodeWire.Version"/> stays: an older node drops it and only loses the reading until the next step write.
    /// </summary>
    public JobProgress? Progress { get; init; }

    /// <summary>How many build errors the node has read in the job's output so far, kept apart from failed tests.</summary>
    public int BuildErrors { get; init; }

    /// <summary>The first build error, as <c>CS0234 in File.cs</c>; null while there is none.</summary>
    public string? FirstBuildError { get; init; }

    /// <summary>Whether the owner was told the job's first failure while it ran, so a node restart does not tell it again.</summary>
    public bool FailureTold { get; init; }

    /// <summary>Whether the node ends the job's whole tree at the first failed test it reads: a check, a run handed over with <c>--fail-fast</c>, a reviewer's or fixer's check run.</summary>
    public bool FailFast { get; init; }

    /// <summary>Why the job runs a <c>dotnet test</c> over a whole project or solution with no <c>--filter</c> (<c>pilot run --whole-suite "&lt;why&gt;"</c>); null for any other job.</summary>
    public string? WholeSuite { get; init; }

    /// <summary>
    /// Whether a benchmark was asked to run on the node's own machine (<c>pilot bench --local</c>, <c>pilot run --alone --local</c>), for
    /// one that needs its hardware: it is never sent to a cloud VM, and waits for a quiet CPU as a bench always did. False for any other
    /// job and on a row from before this. Optional, so <see cref="NodeWire.Version"/> stays (#823).
    /// </summary>
    public bool Local { get; init; }

    /// <summary>
    /// Whether the job opens a window (<c>pilot run --gui</c>): it waits for the node's GUI slot as well as an ordinary one. Null (not
    /// GUI) on a row from before this and for any other job. Optional, so <see cref="NodeWire.Version"/> stays.
    /// </summary>
    public bool? Gui { get; init; }

    /// <summary>
    /// The files the job left in its artifacts directory (<c>PILOT_JOB_ARTIFACTS</c>), read when it ended (finish, cancel or timeout);
    /// null while it runs, for a job that left none and on a row from before this. Optional, so <see cref="NodeWire.Version"/> stays.
    /// </summary>
    public JobArtifact[]? Artifacts { get; init; }

    /// <summary>Why <see cref="Artifacts"/> is empty when the directory held more than the per-job limit (<see cref="JobArtifact.ByteLimit"/>): names the limit and the total. Null otherwise and on an older row.</summary>
    public string? ArtifactsNote { get; init; }

    /// <summary>
    /// Set on a kept job (<c>pilot run --keep</c>, PIL653): one that holds all night, such as a training chain. It takes none of the load rules'
    /// places, outlives the session that queued it and is never rung for as a runaway or a slot hog; only <c>cancel-job</c> and its own timeout
    /// end it. Null for every other job and on a row from before this; it is not a new <see cref="JobKind"/>, which an older reader could not
    /// read. An older node drops it (<c>FileJournal.StoreContract</c> says what then happens).
    /// </summary>
    public KeptJob? Kept { get; init; }

    /// <summary>
    /// Set on a leg's check that runs on GitHub's CI instead of here (PIL987): the run, its page and how far it is. The node shows the row and runs
    /// nothing for it: no slot, memory, core, process or log here, and it is in no estimate or limit history. <c>pilot job cancel</c> cancels the
    /// run. Null for every job that runs here and on a row from before this; an older node drops it (<c>FileJournal.StoreContract</c> says what then happens).
    /// </summary>
    public JobCi? Ci { get; init; }

    /// <summary>
    /// The side a leg's check was put on and why, in the words <see cref="CheckSides"/> shows everywhere (<c>on CI: CI has 9 of 16 free (its slowest pass took 14 min)</c>); null for a job
    /// that is no check, under a fixed max-jobs, and on a row from before this. Set on the row of a check that runs on CI; a check run here has it on its leg.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Side { get; init; }

    /// <summary>Whether this row is a check that runs on CI (<see cref="Ci"/>), and so is none of this node's to start, recover, count, hold or kill.</summary>
    [JsonIgnore]
    public bool IsOnCi => Ci is not null;

    /// <summary>
    /// When this job was stopped for a reboot made ready (#916) and queued again in its old place; null when it never was. Its owner was not told it failed,
    /// its first log is kept beside the new one, and it runs again after <c>pilot node reboot done</c>.
    /// </summary>
    public DateTimeOffset? StoppedForRebootAt { get; init; }

    /// <summary>
    /// Where a benchmark ran: the Azure VM's size, image, region, price per hour, minutes, cost and evictions, or why it ran on the node's
    /// machine instead. Null for a job that is not a bench, for one still waiting, and on a row from before this. Optional, so
    /// <see cref="NodeWire.Version"/> stays: an older reader skips the field, and an older row reads it as null (#823).
    /// </summary>
    public BenchVm? BenchVm { get; init; }

    /// <summary>
    /// What the node's review of the job's script said before it ran (#224): the verdict, the line and the reason, the evidence it relied on. Null for a job
    /// not reviewed and on a row from before this. Optional, so <see cref="NodeWire.Version"/> stays: an older node drops it when it compacts the snapshot and
    /// only loses what the review said, so <c>FileJournal.StoreContract</c> is not bumped.
    /// </summary>
    public ScriptReviewRow? Review { get; init; }

    /// <summary>
    /// The failures read so far in a line: <c>1 failed so far (BranchShapeTests.ARebase)</c>, <c>2 errors so far (CS0234 in A.cs)</c>,
    /// or both; null while there are none.
    /// </summary>
    public string? FailuresSoFar()
    {
        if (TestsFailed == 0 && BuildErrors == 0)
        {
            return null;
        }
        var parts = new List<string>(2);
        if (TestsFailed > 0)
        {
            parts.Add($"{TestsFailed} failed");
        }
        if (BuildErrors > 0)
        {
            parts.Add($"{BuildErrors} {(BuildErrors == 1 ? "error" : "errors")}");
        }
        var first = TestsFailed > 0 ? FirstTestFailed : FirstBuildError;
        return $"{string.Join(", ", parts)} so far" + (first is null ? "" : $" ({first})");
    }
}

/// <summary>
/// A kept job's own state (PIL653): the restart rule it was started with, what the node read of its restarts, and the stop that was asked of it.
/// Every member is nullable, so a row from before it reads as a kept job with none of them.
/// </summary>
public sealed record KeptJob
{
    /// <summary>The longest a kept job may run: 72 h. Every other job stops at 8 h.</summary>
    public static readonly TimeSpan MaxTimeout = TimeSpan.FromHours(72);

    /// <summary>What a kept job may run when it names no timeout: 24 h.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromHours(24);

    /// <summary>How many restarts a job with <c>--restart-if</c> may make when it names no <c>--restarts</c>.</summary>
    public const int DefaultRestarts = 3;

    /// <summary>The most restarts <c>--restarts</c> may ask for, so a crash loop ends.</summary>
    public const int RestartsCap = 20;

    /// <summary>The command that says, after each run, whether the night is not done (exit 0 runs the line again); null when the job is not restarted.</summary>
    public string? RestartIf { get; init; }

    /// <summary>How many restarts the wrapper makes at most; null when the job is not restarted.</summary>
    public int? MaxRestarts { get; init; }

    /// <summary>The job's own stop file, as a full path (it was given relative to the job's folder): written by <c>stop-job</c>, read by the line at its safe points; null when it has none.</summary>
    public string? StopFile { get; init; }

    /// <summary>How many restarts the wrapper has made, read from the restart lines in its log; null until the first.</summary>
    public int? Restarts { get; init; }

    /// <summary>Who asked the job to stop (<c>pilot job &lt;id&gt; stop</c>); null until someone did.</summary>
    public string? StopAskedBy { get; init; }

    /// <summary>When the stop was asked.</summary>
    public DateTimeOffset? StopAskedAt { get; init; }

    /// <summary>The pattern (a regular expression) the node matches against the last non-empty line of <see cref="WakeFile"/> to wake the job's owner; null when the job wakes on nothing but its end and restarts.</summary>
    public string? WakeWhen { get; init; }

    /// <summary>The file read for <see cref="WakeWhen"/>, as a full path (it was given relative to the job's folder); null reads the job's own log.</summary>
    public string? WakeFile { get; init; }

    /// <summary>The last line the owner was woken for, so a node restart does not wake again for the same line; null until the first wake.</summary>
    public string? WokeLine { get; init; }

    /// <summary>When the owner was last woken by <see cref="WokeLine"/>.</summary>
    public DateTimeOffset? WokeAt { get; init; }

    /// <summary>The highest restart already told to the owner, so a runner that recovers the row does not tell it again; null until the first.</summary>
    public int? RestartTold { get; init; }

    /// <summary>How often the node reads <see cref="WakeFile"/> while the job runs.</summary>
    public static readonly TimeSpan WakeEvery = TimeSpan.FromSeconds(15);

    /// <summary>How long one match of <see cref="WakeWhen"/> may take before it counts as no match.</summary>
    public static readonly TimeSpan WakeMatchTimeout = TimeSpan.FromSeconds(1);

    /// <summary>What a stop writes into the marker and the stop file: <c>stop asked by &lt;who&gt; at &lt;time&gt;</c>. The node deletes the stop file only while it still holds exactly this.</summary>
    public static string StopText(string by, DateTimeOffset at) => $"stop asked by {by} at {at.ToUniversalTime():yyyy-MM-dd'T'HH:mm:ss'Z'}";

    /// <summary>The marker the node writes beside a job's log to say a stop was asked; the wrapper reads it.</summary>
    public static string MarkerOf(string logPath) => logPath + ".stop";

    /// <summary>The line the wrapper writes to the log before it runs the line again.</summary>
    public static string RestartLine(int restart, int of, int afterExit) => $"pilot: kept job restart {restart} of {of} after exit {afterExit}";

    /// <summary>Reads a <see cref="RestartLine"/>: which restart it is and of how many.</summary>
    public static bool TryReadRestart(string line, out int restart, out int of) => TryReadRestart(line, out restart, out of, out _);

    /// <summary>Reads a <see cref="RestartLine"/>: which restart it is, of how many, and the exit code it followed.</summary>
    public static bool TryReadRestart(string line, out int restart, out int of, out int afterExit)
    {
        restart = of = afterExit = 0;
        if (!line.StartsWith("pilot: kept job restart ", StringComparison.Ordinal))
        {
            return false;
        }
        var parts = line["pilot: kept job restart ".Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts is [var k, "of", var n, "after", "exit", var code]
            && int.TryParse(code, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out afterExit)
            && int.TryParse(k, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out restart)
            && int.TryParse(n, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out of);
    }
}

/// <summary>The node's review of a job's script (#224), as a row keeps it. Every member is nullable or defaulted, so a row from before it reads as an empty review.</summary>
public sealed record ScriptReviewRow
{
    /// <summary><c>run</c>, <c>refuse</c> or <c>unreviewed</c>.</summary>
    public string? Verdict { get; init; }

    /// <summary>The 1-based line a refusal names; null for a run.</summary>
    public int? Line { get; init; }

    /// <summary>The text of that line.</summary>
    public string? LineText { get; init; }

    /// <summary>Why it was refused, or why it could not be reviewed.</summary>
    public string? Reason { get; init; }

    /// <summary>The evidence and guard lines the review relied on.</summary>
    public string[]? EvidenceLines { get; init; }

    /// <summary>The tokens the model call used; null when none was made.</summary>
    public long? Tokens { get; init; }

    /// <summary><c>parser</c>, <c>model</c>, <c>cache</c>, <c>overruled</c> or <c>runanyway</c> (the person overruled the review).</summary>
    public string? Source { get; init; }

    /// <summary>Who overruled the review with Run anyway (#224); null when nobody did.</summary>
    public string? OverruledBy { get; init; }

    /// <summary>When it was overruled.</summary>
    public DateTimeOffset? OverruledAt { get; init; }

    /// <summary>The names of the files the script's encoded text unpacks to (#2127), never their text; null for a script with none.</summary>
    public string[]? Decoded { get; init; }

    /// <summary>What of the encoded text was not read, and why.</summary>
    public string[]? NotRead { get; init; }

    /// <summary>Each script file the review read (#2128); null for a script handed over as text.</summary>
    public ScriptReviewFile[]? Files { get; init; }

    /// <summary>
    /// Every refused line, in line order, when there is more than one (#2107); <see cref="Line"/>, <see cref="LineText"/> and <see cref="Reason"/>
    /// are its first, so a reader of the one-line shape still sees it. Null for a single refused line and on a row from before this
    /// (<see cref="ScriptReviewWords.RefusedOf"/> reads all three).
    /// </summary>
    public ScriptRefusedLine[]? Refused { get; init; }
}

/// <summary>One line a review refused, and why (#2107).</summary>
public sealed record ScriptRefusedLine
{
    /// <summary>The 1-based line.</summary>
    public int? Line { get; init; }

    public string? LineText { get; init; }

    public string? Reason { get; init; }
}

/// <summary>A script file a review read (#2128): where it was, and the SHA-256 of the bytes read.</summary>
public sealed record ScriptReviewFile
{
    public string? Path { get; init; }

    public string? Sha256 { get; init; }
}

/// <summary>The end of a job's output, as the Background tasks page shows it: the whole is in <see cref="JobRow.LogPath"/>.</summary>
public sealed record JobLog
{
    /// <summary>How many of its last lines are sent at most.</summary>
    public const int LineLimit = 200;

    /// <summary>How much of its end is read at most: a test suite's log can be megabytes.</summary>
    public const int ByteLimit = 64 * 1024;

    /// <summary>The command that prints job <paramref name="jobId"/>'s whole output through the node.</summary>
    public static string ReadCommand(string jobId) => $"pilot job {jobId} log";

    /// <summary>
    /// How a session reads job <paramref name="jobId"/>'s output (<paramref name="what"/>, say "the whole output"): the <c>pilot job</c> command,
    /// which its allow rule covers, never the log's path, which lies outside its plane and stops it on a permission prompt (#1730). One wording
    /// for every message (the node's tells, the bench card, <c>pilot job &lt;id&gt;</c>), so they cannot drift.
    /// </summary>
    public static string ReadWith(string jobId, string what) =>
        $"`{ReadCommand(jobId)}` prints {what}, and `{ReadCommand(jobId)} --grep <pattern>` only its lines matching the pattern (`-C <n>` adds context)";

    /// <summary>The command that prints job <paramref name="jobId"/>'s whole output from another node <paramref name="node"/>, where the job runs (pilot #229): the log is not on this node.</summary>
    public static string ReadCommand(string jobId, string node) => $"pilot job {jobId} log --node {node}";

    /// <summary>
    /// <see cref="ReadWith(string, string)"/> for a job that runs on <paramref name="node"/> as <paramref name="jobId"/> there (a mirror row's <see cref="JobRow.RemoteId"/>): the same
    /// wording with the command that reads it from that node, never a log path this node does not have.
    /// </summary>
    public static string ReadWith(string jobId, string what, string node) =>
        $"`{ReadCommand(jobId, node)}` prints {what}, and `{ReadCommand(jobId, node)} --grep <pattern>` only its lines matching the pattern (`-C <n>` adds context)";

    /// <summary>How a session reads <paramref name="job"/>'s output: through this node, or, for a mirror row, from the node the job runs on under its id there.</summary>
    public static string ReadWith(JobRow job, string what) =>
        job is { IsMirror: true, RemoteId: { Length: > 0 } remote, Node: { } node } ? ReadWith(remote, what, node) : ReadWith(job.Id, what);

    /// <summary>Its last lines, oldest first; empty while it has written none.</summary>
    public required string[] Lines { get; init; }

    /// <summary>How long the whole log is, in bytes.</summary>
    public required long Length { get; init; }

    /// <summary>Whether there is more before <see cref="Lines"/>.</summary>
    public bool Clipped { get; init; }

    /// <summary>For a whole-log read that clipped: what was left out and how to narrow it; null otherwise.</summary>
    public string? Note { get; init; }

    /// <summary>The process id of the job's wrapper, as <see cref="JobRow.Pid"/>; null while it waits.</summary>
    public int? Pid { get; init; }

    /// <summary>
    /// The processes under the job now, the wrapper first (depth 0) and each below it with its depth, as the node reads them from
    /// the OS; once the wrapper is gone, the ones the node saw earlier that still live. Null for a job that is not running.
    /// </summary>
    public JobProcessInfo[]? Tree { get; init; }

    /// <summary>
    /// Set when the job reads running but its wrapper has exited while a process it started lives, which holds its output:
    /// <c>process exited, output still held by 4812</c>. <c>pilot job &lt;id&gt; cancel --force</c> ends it.
    /// </summary>
    public string? Stuck { get; init; }
}

/// <summary>A process under a running job: its program, its id, and how far below the job's wrapper it is (the wrapper is 0).</summary>
public sealed record JobProcessInfo(string Name, int Pid, int Depth);

/// <summary>What a job is.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<JobKind>))]
public enum JobKind
{
    /// <summary>A long run handed over by a session or a terminal (<c>pilot run</c>).</summary>
    [JsonStringEnumMemberName("run")]
    Run,

    /// <summary>A leg's check, run by the node for the leg: it has no owner to wake.</summary>
    [JsonStringEnumMemberName("check")]
    Check,

    /// <summary>A benchmark (<c>pilot run --alone</c>): it has the node to itself, so it waits until no other job runs and the CPU is quiet, and nothing else starts beside it.</summary>
    [JsonStringEnumMemberName("bench")]
    Bench,
}

/// <summary>Where a job stands.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<JobState>))]
public enum JobState
{
    [JsonStringEnumMemberName("running")]
    Running,

    [JsonStringEnumMemberName("succeeded")]
    Succeeded,

    [JsonStringEnumMemberName("failed")]
    Failed,

    [JsonStringEnumMemberName("cancelled")]
    Cancelled,

    /// <summary>Waiting its turn: the machine's job slots are taken, or it is short of memory. Its step says which.</summary>
    [JsonStringEnumMemberName("queued")]
    Queued,
}

/// <summary>A job was handed to the node.</summary>
public sealed record JobAddedEvent : NodeEvent
{
    public required JobRow Job { get; init; }
}

/// <summary>A job moved on, ended, or its owner was told. The whole row, as it is now.</summary>
public sealed record JobChangedEvent : NodeEvent
{
    public required JobRow Job { get; init; }
}

/// <summary>
/// Ended jobs the node took out of its live state (#2038): many at once, so a first sweep over thousands never makes one event per job. Each row was
/// written to disk beside the job's log before this event, so <c>pilot job &lt;id&gt;</c> still answers for it. The job ids are never used again:
/// <see cref="HighestJobNumber"/> is the highest <c>j&lt;n&gt;</c> number the node has given so far.
/// </summary>
public sealed record JobsRemovedEvent : NodeEvent
{
    /// <summary>The <see cref="JobRow.Id"/> of each row to remove.</summary>
    public required string[] Ids { get; init; }

    /// <summary>The highest job number given so far, so a node replaying the journal or loading a snapshot goes on past every id it ever gave. Null in a mirror's view when an older node sent none.</summary>
    public long? HighestJobNumber { get; init; }
}

/// <summary>
/// Closed cards the node took out of its live state (#2038): many at once, so a first sweep over thousands never makes one event per card. Each card was
/// written to disk before this event (<c>cards/&lt;month&gt;.jsonl</c> in the node's data folder), so a command asking for it by id still finds it. The ids are never
/// used again: the highest numbers among them travel in the event.
/// </summary>
public sealed record CardsRemovedEvent : NodeEvent
{
    /// <summary>The <see cref="CardRow.Id"/> of each card to remove.</summary>
    public required string[] Ids { get; init; }

    /// <summary>The highest node-wide card number among the removed cards (<c>c&lt;n&gt;</c>), null when none was one.</summary>
    public int? HighestNodeWide { get; init; }

    /// <summary>The highest number per flight code among the removed cards (<c>&lt;code&gt;c&lt;n&gt;</c>); null when none was a flight's.</summary>
    public Dictionary<string, int>? HighestPerFlight { get; init; }
}

/// <summary>A closed card kept on the node's disk after it left the live state (#2038): the card and when it was dropped.</summary>
public sealed record DroppedCardRow
{
    /// <summary>The card as it was when it was dropped.</summary>
    public required CardRow Card { get; init; }

    /// <summary>When the node took it out of its live state.</summary>
    public required DateTimeOffset DroppedAt { get; init; }
}

/// <summary>One file in a job's artifacts directory: its name (no folders) and size in bytes.</summary>
public sealed record JobArtifact
{
    /// <summary>The most one job's artifacts may total: 256 MB. A job over it keeps none and says so on its row (<see cref="JobRow.ArtifactsNote"/>).</summary>
    public const long ByteLimit = 256L * 1024 * 1024;

    public required string Name { get; init; }

    public long Bytes { get; init; }
}

/// <summary>Where a check that runs on CI is (PIL987): the run and its progress. The counts are nullable: a run not yet listed has none.</summary>
public sealed record JobCi
{
    /// <summary><c>owner/name</c> of the repo the run is in.</summary>
    public required string Repo { get; init; }

    /// <summary>The commit the run is for: what a later finish finds the run by.</summary>
    public required string Head { get; init; }

    /// <summary>The run's id; null until it is found or dispatched.</summary>
    public long? RunId { get; init; }

    /// <summary>The run's page on GitHub; null until it is found.</summary>
    public string? Url { get; init; }

    /// <summary>The run's state in words (<c>waiting for a run</c>, <c>queued</c>, <c>in progress</c>, <c>completed</c>).</summary>
    public string? RunState { get; init; }

    /// <summary>Jobs of the run that are done; null when not read.</summary>
    public int? JobsDone { get; init; }

    /// <summary>Jobs the run has; null when not read.</summary>
    public int? JobsTotal { get; init; }
}
