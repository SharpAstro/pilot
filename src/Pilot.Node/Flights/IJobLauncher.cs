using System.Diagnostics;

using Pilot.Contracts;
using DetachedGroupMembers = global::Node.Lib.Processes.DetachedGroupMembers;
using LimitStatus = global::Node.Lib.Processes.LimitStatus;

namespace Pilot.Node.Flights;

/// <summary>What a job's shell is started with: the job's row, as <see cref="DetachedShell.For"/> takes it.</summary>
public sealed record JobLaunch(
    string JobId,
    string Command,
    string Cwd,
    string LogPath,
    string ExitPath,
    JobPriority Priority,
    IReadOnlyDictionary<string, string>? Environment,
    string? Notice,
    KeptLoop? Loop = null,
    IReadOnlyList<ScriptReviewFile>? Files = null);

/// <summary>
/// What a kept job's wrapper does after each run of the line (PIL653): ends when a stop was asked (the <paramref name="Marker"/> or the
/// <paramref name="StopFile"/> exists) or when <paramref name="Max"/> restarts were made or when the <paramref name="Condition"/> exits non-zero,
/// else writes the restart line, sleeps <paramref name="Pause"/> and runs the line again.
/// </summary>
/// <param name="Condition">The command that says the night is not done by exiting 0, run in the job's folder as the line is.</param>
/// <param name="Max">The most restarts.</param>
/// <param name="Marker">The node's stop marker, <see cref="KeptJob.MarkerOf"/>.</param>
/// <param name="StopFile">The job's own stop file, a full path, or null.</param>
/// <param name="Pause">The sleep before each rerun (30 s; a test sets it short).</param>
public sealed record KeptLoop(string Condition, int Max, string Marker, string? StopFile, TimeSpan Pause);

/// <summary>
/// A started job shell: its process (<see cref="JobProcess"/>), the script its row keeps for a later node to delete, the shell the
/// line runs under, and, when the launcher knows when the process ends, <see cref="Exited"/>, which wakes the watch at once.
/// </summary>
/// <param name="Process">The shell's process, as the node follows and kills it.</param>
/// <param name="Script">The line's own script (Windows), or null.</param>
/// <param name="Shell">What really runs the line, as the row and the first line of the log say.</param>
/// <param name="Exited">Completes when the process has ended, or null when the launcher does not say: the watch then looks every <see cref="JobRunner.FollowEvery"/>.</param>
/// <param name="Held">What Node.Lib reported held at the start, one line per hold (<c>priority: applied (the whole tree)</c>); null when the launcher says nothing.</param>
/// <param name="NotHeld">The lines of <paramref name="Held"/> whose hold did not apply, which the node logs once each.</param>
public sealed record LaunchedJob(JobProcess Process, string? Script, string Shell, Task? Exited = null, string[]? Held = null, string[]? NotHeld = null);

/// <summary>
/// What <see cref="JobRunner"/> does with a job's shell: start it detached, find it again after a restart, end its whole tree and
/// delete the scripts it left. The real one is <see cref="DetachedShell"/> (<see cref="RealJobLauncher"/>); a test puts an
/// in-memory one, so a job's start, its log and exit file, its kill and its reattach need no real process (#933).
/// </summary>
public interface IJobLauncher
{
    /// <summary>
    /// Starts the job's shell, which writes its output to <see cref="JobLaunch.LogPath"/> and its exit code to
    /// <see cref="JobLaunch.ExitPath"/> when it ends. Throws what a process start throws (<see cref="System.ComponentModel.Win32Exception"/>,
    /// <see cref="InvalidOperationException"/>, <see cref="IOException"/>); nothing is left behind then.
    /// </summary>
    LaunchedJob Start(JobLaunch launch);

    /// <summary>The process of a job a previous node started, found by its pid and the time it started; one that is gone or taken by another process is not alive.</summary>
    JobProcess Attach(int pid, DateTimeOffset startedAt);

    /// <summary>
    /// Puts a handle to the starter of a job this node has taken up into its wrapper, so that number stays taken while the job runs (#2299).
    /// For a job whose node before it put none in; only when the wrapper's start matches the row. The default does nothing.
    /// </summary>
    void KeepStarter(int pid, DateTimeOffset startedAt) { }

    /// <summary>Ends a job's whole tree through the group Node.Lib made for it, found by name (a Windows job object, a Linux systemd scope), which finds a descendant whose parent already exited.</summary>
    void TerminateJob(string jobId, string logPath, int? pid = null);

    /// <summary>
    /// The members of a job's group and the CPU time the group has used in all, ended processes included, found by the name
    /// <see cref="TerminateJob"/> ends it by; null when there is no group to read (this launcher or OS does not read one, or the
    /// job's direct child has exited and the name went with it).
    /// </summary>
    DetachedGroupMembers? ReadGroup(string jobId, string logPath, int? pid) => null;

    /// <summary>Deletes a job's script and its wrapper once it has ended; a path of null, or files already gone, is nothing.</summary>
    void DeleteScripts(string? script);
}

/// <summary>What a <see cref="JobProcess"/> is, when it is not a real process the node holds: whether it lives, and how it ends.</summary>
public interface IJobProcessProbe
{
    /// <summary>Whether the process is still running.</summary>
    bool IsAlive();

    /// <summary>Ends the process and everything it started.</summary>
    void Kill();
}

/// <summary>The real launcher: <see cref="DetachedShell"/>, which starts a job through Node.Lib's <c>DetachedProcess</c>.</summary>
public sealed class RealJobLauncher : IJobLauncher
{
    public static readonly RealJobLauncher Instance = new();

    public LaunchedJob Start(JobLaunch launch)
    {
        DetachedShell? shell = null;
        try
        {
            shell = DetachedShell.For(launch.JobId, launch.Command, launch.Cwd, launch.LogPath, launch.ExitPath, launch.Priority, launch.Environment, launch.Notice, launch.Loop, launch.Files);
            var started = shell.Start();
            var outcomes = shell.Report?.Outcomes.ToArray();
            return new LaunchedJob(new JobProcess(started.Id, StartOf(started), started), shell.Script, shell.Shell,
                Held: outcomes?.Select(o => o.ToString()).ToArray(),
                NotHeld: outcomes?.Where(o => o.Status != LimitStatus.Applied).Select(o => o.ToString()).ToArray());
        }
        catch
        {
            shell?.Dispose();
            throw;
        }
    }

    public JobProcess Attach(int pid, DateTimeOffset startedAt) => new(pid, startedAt);

    public void KeepStarter(int pid, DateTimeOffset startedAt)
    {
        try
        {
            using var wrapper = Process.GetProcessById(pid);
            if (ProcessIdentity.SameStart(StartOf(wrapper), startedAt))
            {
                StarterNumber.KeepParentIn(wrapper);
            }
        }
        catch (ArgumentException)
        {
            // Gone already: the watch finds it so.
        }
    }

    public void TerminateJob(string jobId, string logPath, int? pid = null) => _ = DetachedShell.TerminateJob(jobId, logPath, pid);

    // Windows only: on Linux Node.Lib's read runs systemctl and reads all of /proc, too dear for every running job every
    // TreeEvery, and the parent ids that lose a job's tree are MSYS's.
    public DetachedGroupMembers? ReadGroup(string jobId, string logPath, int? pid) =>
        OperatingSystem.IsWindows() && DetachedShell.ReadGroup(jobId, logPath, pid) is var group && (group.Found || group.CpuTime is not null) ? group : null;

    public void DeleteScripts(string? script) => DetachedShell.DeleteScripts(script);

    /// <summary>When <paramref name="process"/> started, in UTC; now when it cannot be read (it ended already, and the watch finds it so).</summary>
    private static DateTimeOffset StartOf(Process process)
    {
        try
        {
            return new DateTimeOffset(process.StartTime.ToUniversalTime(), TimeSpan.Zero);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return DateTimeOffset.UtcNow;
        }
    }
}
