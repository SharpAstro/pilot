using System.Diagnostics;
using Node.Lib.Processes;
using Pilot.Contracts;
using Pilot.Node.Sessions;

namespace Pilot.Node.Flights;

/// <summary>What a leg's check said: its exit code and the last of what it wrote.</summary>
public sealed record CheckRun(int ExitCode, string Tail)
{
    public bool Passed => ExitCode == 0;

    /// <summary>Stopped by its running-time budget, not by its own exit.</summary>
    public bool StoppedByBudget { get; init; }

    /// <summary>The script review that kept this check from running (#224): set only on a check refused or left unreviewed, whose tail names the line and the reason.</summary>
    public ScriptReviewRow? Review { get; init; }

    /// <summary>The share (0 to 1) of the check's running time the machine's CPU was above 90%.</summary>
    public double Saturation { get; init; }

    /// <summary>Stopped by its budget while the machine was saturated for most of the run: worth one more try.</summary>
    public bool StoppedSaturated => StoppedByBudget && Saturation > JobRunner.SaturatedShare;

    /// <summary>
    /// The lines xunit.v3 and vstest / Microsoft.Testing.Platform write when the test host did not answer its launch within the
    /// launch limit (#861). 'dotnet test' then often ends in 'No test matches the given testcase filter', which reads like a
    /// filter mistake; that line alone, from a host that ran, is no such sign. Only "Test process did not respond within" is a wording
    /// seen in a real run (#861); the others are the wordings of vstest and Microsoft.Testing.Platform for the same failure, matched
    /// case-insensitively, and a new wording is added here with a case in CheckRunnerTests when one is seen.
    /// </summary>
    private static readonly string[] LaunchTimeoutLines =
    [
        "Test process did not respond within",
        "Test host process did not respond within",
        "testhost did not connect",
        "test host did not connect",
        "Test host process exited before connecting",
        "Failed to connect to test host",
        "did not connect to the test host",
    ];

    /// <summary>
    /// Failed because the test host never launched (its launch limit passed, #861): worth one more try as a fresh job. False for a
    /// run that reached a test result, and for a bare 'No test matches' from a host that ran (a wrong filter).
    /// </summary>
    public bool TestHostNeverLaunched =>
        !Passed && !StoppedByBudget
        && LaunchTimeoutLines.Any(l => Tail.Contains(l, StringComparison.OrdinalIgnoreCase))
        && !Tail.Contains("Passed!", StringComparison.Ordinal) && !Tail.Contains("Failed!", StringComparison.Ordinal);
}

/// <summary>Running a leg's check command in its plane, so a test decides what it says.</summary>
public interface ICheckRunner
{
    /// <param name="flight">The flight whose leg's check this is, for the job that runs it; null for a check that is no leg's.</param>
    /// <param name="leg">The leg whose check it is.</param>
    /// <param name="environment">Variables added to the check's environment (a rerun without NuGet's HTTP cache); null adds none.</param>
    /// <param name="review">The review the line passed: the script files it names are checked before the line starts (#2128); null checks none.</param>
    Task<CheckRun> RunAsync(string command, string cwd, CancellationToken cancellationToken, string? flight = null, string? leg = null,
        IReadOnlyDictionary<string, string>? environment = null, ScriptReviewRow? review = null);

    /// <summary>
    /// True while the node is stopping, so a run that ended cancelled is the node's end (its job is left for the next node) and not
    /// a failure of the check (pilot #819). A runner with no node behind it is never stopping.
    /// </summary>
    bool NodeStopping => false;

    /// <summary>
    /// The failed run that stands for a check the script review (#224) kept from running, or null when it may run. A runner with no review
    /// never refuses. A caller that would send the check somewhere other than <see cref="RunAsync"/> (CI, PIL987) asks first.
    /// </summary>
    Task<CheckRun?> RefusalAsync(string command, string cwd, string? flight, string? leg, CancellationToken cancellationToken) => Task.FromResult<CheckRun?>(null);
}

/// <summary>
/// <see cref="ICheckRunner"/> as a node job of kind <see cref="JobKind.Check"/> (<see cref="JobRunner.CheckLimitFor"/>): it
/// waits its turn with the other jobs, counts against max-jobs and the job-memory floor, and its
/// <see cref="ShellCheckRunner.Timeout"/> counts from when it starts running.
/// </summary>
public sealed class JobCheckRunner(JobRunner jobs) : ICheckRunner
{
    public bool NodeStopping => jobs.NodeStopping;

    public Task<CheckRun> RunAsync(string command, string cwd, CancellationToken cancellationToken, string? flight = null, string? leg = null,
        IReadOnlyDictionary<string, string>? environment = null, ScriptReviewRow? review = null) =>
        jobs.RunCheckAsync(flight ?? "", leg ?? "", command, cwd, jobs.CheckLimitFor(command, cwd), cancellationToken, environment, review);
}

/// <summary>
/// Reviews each check line before the runner it wraps runs it (#224). A refused check, or one that could not be reviewed, is a failed
/// <see cref="CheckRun"/> carrying the review, and the line is never started. The line is handed over by the flight's planner, so it is always reviewed
/// (the person's CLI never reaches a check), and the merge guard and the search rule read it first, as they read any job of a session's (<see cref="MergeGuard.DecideJob"/>).
/// </summary>
/// <param name="places">The places of the search rule, this machine's in a node; null for a runner with no such rule.</param>
public sealed class ReviewedCheckRunner(ICheckRunner inner, ScriptGate gate, MergeGuard.GitQuery? git = null, SearchPlaces? places = null) : ICheckRunner
{
    public bool NodeStopping => inner.NodeStopping;

    private async Task<CheckRun?> GuardAsync(string command, string cwd) =>
        await Task.Run(() => MergeGuard.DecideJob(command, cwd, git, places: places)) is { } why ? new CheckRun(ScriptGate.NotRunExit, why) : null;

    public async Task<CheckRun?> RefusalAsync(string command, string cwd, string? flight, string? leg, CancellationToken cancellationToken) =>
        await GuardAsync(command, cwd) ?? await gate.RefusalForCheckAsync(command, cwd, flight, leg, cancellationToken);

    public async Task<CheckRun> RunAsync(string command, string cwd, CancellationToken cancellationToken, string? flight = null, string? leg = null,
        IReadOnlyDictionary<string, string>? environment = null, ScriptReviewRow? review = null)
    {
        if (await GuardAsync(command, cwd) is { } guarded)
        {
            return guarded;
        }
        var (refusal, passed) = await gate.ForCheckAsync(command, cwd, flight, leg, cancellationToken);
        return refusal ?? await inner.RunAsync(command, cwd, cancellationToken, flight, leg, environment, passed ?? review);
    }
}

/// <summary>
/// <see cref="ICheckRunner"/> by the node's shell (<see cref="ShellScript"/>: pwsh on Windows, <c>/bin/sh -c</c>
/// elsewhere). Bounded: a check that takes longer than <see cref="Timeout"/> fails, and a run that long belongs to a job
/// (phase 2, #47).
/// </summary>
public sealed class ShellCheckRunner : ICheckRunner
{
    public static readonly TimeSpan Timeout = TimeSpan.FromMinutes(30);

    private const int TailLines = 30;

    /// <summary>The node log, where a containment limit that did not hold is said; none by default.</summary>
    public TextWriter? Log { get; init; }

    /// <summary>Told the containment report of each run right after it started, so a test can read what held; none by default.</summary>
    public Action<ContainmentReport>? Contained { get; init; }

    /// <summary>The priority the check's process tree runs at (#629); Normal keeps the node's own.</summary>
    public JobPriority Priority { get; init; } = JobPriority.BelowNormal;

    public async Task<CheckRun> RunAsync(string command, string cwd, CancellationToken cancellationToken, string? flight = null, string? leg = null,
        IReadOnlyDictionary<string, string>? environment = null, ScriptReviewRow? review = null)
    {
        // No priority is given to ShellScript: Node.Lib's limits (ProcessContainment.LimitsFor) are the one source of the nice value on Linux
        // and macOS (Idle: nice 19 plus ionice -c3; BelowNormal: Background), and of the priority class on Windows.
        using var shell = ShellScript.For(command, cwd);
        var start = shell.Start;
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        start.UseShellExecute = false;
        start.CreateNoWindow = true;
        if (environment is not null)
        {
            foreach (var (name, value) in environment)
            {
                start.Environment[name] = value;
            }
        }

        // Right before the start, and held until the check has ended (#2128).
        var (pins, changed) = ScriptPin.Open(review?.Files);
        using var held = pins;
        if (changed is not null)
        {
            return new CheckRun(ScriptPin.ChangedExitCode, changed);
        }

        ProcessStarts.Observe("check", start);
        // Held by Node.Lib's ContainedProcess, so a restart or crash mid-check leaves no test host holding the plane. It has no
        // OutputDataReceived events: its stdout and stderr are streams, read here to the tail of 30 lines.
        using var contained = ContainedProcess.Start(start, ProcessContainment.LimitsFor(Priority));
        ProcessContainment.Log(Log, $"check `{command}`", contained.Report);
        Contained?.Invoke(contained.Report);
        var process = contained.Process;
        var lines = new Queue<string>();
        void Keep(string? line)
        {
            if (line is null)
            {
                return;
            }
            lock (lines)
            {
                lines.Enqueue(line);
                while (lines.Count > TailLines)
                {
                    lines.Dequeue();
                }
            }
        }
        async Task Pump(Stream? stream)
        {
            if (stream is null)
            {
                return;
            }
            try
            {
                using var reader = new StreamReader(stream);
                while (await reader.ReadLineAsync() is { } line)
                {
                    Keep(line);
                }
            }
            catch (Exception ex) when (ex is ObjectDisposedException or IOException or OperationCanceledException)
            {
                // The stream was closed under the read (a read cut at ReadGrace, then the contained process disposed): the lines so far stand.
            }
        }
        var pumps = Task.WhenAll(Pump(contained.StandardOutput), Pump(contained.StandardError));

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(Timeout);
        try
        {
            // Not process.WaitForExitAsync: on Windows it races ContainedProcess's own exit watchers and could miss the exit for good (#1511).
            await ProcessContainment.WaitForExitAsync(process, budget.Token);
        }
        catch (OperationCanceledException)
        {
            // A check given up for any reason ends with its whole tree: only the time budget's was killed before, and a
            // cancelled one went on running its tests behind the node.
            Stop(process);
            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            return new CheckRun(-1, $"the check ran past {Timeout.TotalMinutes:0} minutes and was stopped");
        }
        // The pipes close when the tree ends. A grandchild that kept them open is not waited on past ReadGrace from the exit: Node.Lib's ending
        // stream frees such a read on Windows, but it learns of the exit through Process.WaitForExitAsync and can miss it the same way (#1511),
        // and on Linux and macOS nothing else frees it.
        var cut = false;
        try
        {
            await pumps.WaitAsync(ReadGrace, cancellationToken);
        }
        catch (TimeoutException)
        {
            cut = true;
        }
        lock (lines)
        {
            if (cut)
            {
                lines.Enqueue(HeldOpenNote);
            }
            return new CheckRun(process.ExitCode, string.Join('\n', lines));
        }
    }

    /// <summary>How long the output reads may outlive the check's exit before what was read is taken as the tail.</summary>
    public static readonly TimeSpan ReadGrace = TimeSpan.FromSeconds(10);

    /// <summary>The last line of a tail whose reads were cut at <see cref="ReadGrace"/>.</summary>
    public const string HeldOpenNote = "(the check's output was still held open after it exited, by a process it started; the tail is what was read by then)";

    private static void Stop(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // It ended on its own between the cancel and the kill.
        }
    }
}
