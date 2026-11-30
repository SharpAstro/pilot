using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Node.Lib.Processes;

namespace Pilot.Node.Flights;

/// <summary>
/// What a check's process is held to (PIL1494), through Node.Lib's <see cref="ContainedProcess"/>: it never outlives the node
/// (a crash included; <see cref="ContainedProcess.Release"/> clears that for a graceful stop) and runs at the job priority.
/// </summary>
internal static class ProcessContainment
{
    /// <summary>
    /// The limits for a priority. DiesWithParent always. Background (Windows: BELOW_NORMAL plus low memory priority; Linux and macOS: nice,
    /// ionice, taskpolicy) only for BelowNormal. Idle leaves Background off: Background would raise an Idle shell to below normal,
    /// and a process is never raised, so an Idle check keeps the idle class the shell was started with. Normal asks for nothing more.
    /// </summary>
    public static ProcessLimits LimitsFor(JobPriority priority) => new()
    {
        DiesWithParent = true,
        Background = priority == JobPriority.BelowNormal,
    };

    /// <summary>The lines to log for the limits that did not hold: one per limit not applied, none when all held.</summary>
    public static IReadOnlyList<string> UnheldLines(string what, ContainmentReport report) =>
        [.. report.Outcomes.Where(o => !Held(o.Status)).Select(o => Line(what, o.ToString()))];

    /// <summary>Whether a limit's status counts as held.</summary>
    public static bool Held(LimitStatus status) => status == LimitStatus.Applied;

    /// <summary>The node-log line for one limit that did not hold; <paramref name="outcome"/> is the outcome's own text, such as "memory ceiling: not available (no systemd)".</summary>
    public static string Line(string what, string outcome) => $"containment: {what}: {outcome}";

    /// <summary>Writes <see cref="UnheldLines"/> to the node log.</summary>
    public static void Log(TextWriter? log, string what, ContainmentReport report)
    {
        if (log is null)
        {
            return;
        }
        foreach (var line in UnheldLines(what, report))
        {
            log.WriteLine(line);
        }
    }

    /// <summary>
    /// Puts a running process and what it starts to the idle class on Windows, which ContainedProcess cannot: its Background only goes to
    /// below normal, and a process cannot lower itself under a job (the node's own job runs its tests at below normal) but a job object
    /// of its own with a priority limit does it, as the check's old job did. The job is made with no kill limit and its handle let go at
    /// once: the limit stays with the processes in it. False off Windows, or where the job could not be made (the check then runs at the class it was started with).
    /// </summary>
    public static bool LimitToIdle(Process process)
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }
        var job = CreateJobObjectW(0, null);
        if (job == 0)
        {
            return false;
        }
        try
        {
            var limits = new BasicLimits { LimitFlags = LimitPriorityClass, PriorityClass = JobPriority.Idle.WindowsClass() };
            return SetInformationJobObject(job, BasicLimitInformation, ref limits, (uint)Marshal.SizeOf<BasicLimits>())
                && AssignProcessToJobObject(job, process.Handle);
        }
        catch (InvalidOperationException)
        {
            return false; // ended already
        }
        finally
        {
            CloseHandle(job);
        }
    }

    /// <summary>
    /// Waits for the exit of a child started by <see cref="ContainedProcess.Start(ProcessStartInfo, ProcessLimits)"/>, never through its
    /// <see cref="Process.WaitForExitAsync(CancellationToken)"/> (#1511). On Windows ContainedProcess already runs two WaitForExitAsync calls of its own
    /// on the same Process (its output and error ends each watch the exit from the thread pool), and Process adds an Exited handler with no lock
    /// (<c>_onExited = Delegate.Combine(_onExited, value)</c>). A third waiter racing those two could lose its handler and wait for a child long gone:
    /// CheckRunnerTests (on main as well) and the concurrent git test hung the test host so until the blame timeout. Here the exit is waited for on a
    /// duplicate of the process handle registered with the thread pool: no Exited event, no blocked thread, no polling. Off Windows ContainedProcess
    /// starts no exit watcher on the caller's Process, so one WaitForExitAsync per Process is made here and shared by every caller, which never adds
    /// Exited handlers from two threads either.
    /// </summary>
    public static Task WaitForExitAsync(Process process, CancellationToken cancellationToken) =>
        OperatingSystem.IsWindows() ? WaitOnHandleAsync(process, cancellationToken) : SharedExit(process).WaitAsync(cancellationToken);

    /// <summary>
    /// The shared bounded wait for a child's exit (#1516): <see cref="WaitForExitAsync(Process, CancellationToken)"/> (so safe beside ContainedProcess's own exit
    /// watchers, for a contained child and a plain Process alike) with a deadline of its own, timed by <paramref name="time"/>, as well as the caller's token.
    /// True when the process exited in time. False when <paramref name="max"/> passed first: the whole tree is killed then (unless <paramref name="killTree"/> is false,
    /// for a process that is not this node's child to end, such as a predecessor node) and the caller says what the timeout means. When the caller's token is cancelled
    /// the tree is killed the same way and <see cref="OperationCanceledException"/> is thrown. Never a TimeoutException.
    /// </summary>
    public static Task<bool> WaitForExitAsync(Process process, TimeSpan max, TimeProvider time, CancellationToken cancellationToken, bool killTree = true) =>
        WaitBoundedAsync(token => WaitForExitAsync(process, token), killTree ? () => KillTree(process) : static () => { }, max, time, cancellationToken);

    /// <summary>The core of the bounded wait over a seam: an exit wait and a kill action. See <see cref="WaitForExitAsync(Process, TimeSpan, TimeProvider, CancellationToken, bool)"/>.</summary>
    public static async Task<bool> WaitBoundedAsync(Func<CancellationToken, Task> waitForExit, Action kill, TimeSpan max, TimeProvider time, CancellationToken cancellationToken)
    {
        // The wait itself is cancelled once this returns, so a timed-out wait leaves no handle registration behind.
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            await waitForExit(stop.Token).WaitAsync(max, time, cancellationToken);
            return true;
        }
        catch (TimeoutException)
        {
            kill();
            return false;
        }
        catch (OperationCanceledException)
        {
            kill();
            throw;
        }
        finally
        {
            await stop.CancelAsync();
        }
    }

    /// <summary>Ends a process and what it started; false when it was already gone.</summary>
    public static bool KillTree(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            return false; // already gone
        }
    }

    // One exit wait per Process off Windows. Lazy, so a Process two threads add at once still starts only the winner's WaitForExitAsync.
    private static readonly ConditionalWeakTable<Process, Lazy<Task>> Exits = new();

    private static Task SharedExit(Process process) =>
        Exits.GetValue(process, static p => new Lazy<Task>(() => p.WaitForExitAsync(CancellationToken.None))).Value;

    private static async Task WaitOnHandleAsync(Process process, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ExitHandle exit;
        try
        {
            exit = new ExitHandle(process.SafeHandle);
        }
        catch (InvalidOperationException)
        {
            // A Process that exited before it held a handle (one from GetProcessById, or one killed at once) cannot give one: it has exited, which is the answer.
            return;
        }

        using var _ = exit;
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var registration = ThreadPool.RegisterWaitForSingleObject(exit, static (state, _) => ((TaskCompletionSource)state!).TrySetResult(), ended, Timeout.Infinite, executeOnlyOnce: true);
        try
        {
            await ended.Task.WaitAsync(cancellationToken);
        }
        finally
        {
            // The thread pool holds its own reference to the handle until the registration is undone, so the handle is disposed after
            // Unregister as Process itself does with its exit watch.
            registration.Unregister(null);
        }
    }

    /// <summary>A wait handle over a duplicate of a process handle, owned here: closing it never touches the Process's own handle.</summary>
    private sealed class ExitHandle : WaitHandle
    {
        public ExitHandle(SafeProcessHandle process)
        {
            var self = GetCurrentProcess();
            if (!DuplicateHandle(self, process, self, out var duplicate, 0, false, DuplicateSameAccess))
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            }
            SafeWaitHandle = duplicate;
        }
    }

    private const uint DuplicateSameAccess = 2;

    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateHandle(nint sourceProcess, SafeProcessHandle source, nint targetProcess, out SafeWaitHandle target, uint access,
        [MarshalAs(UnmanagedType.Bool)] bool inherit, uint options);

    private const uint LimitPriorityClass = 0x20;
    private const int BasicLimitInformation = 2;

    // JOBOBJECT_BASIC_LIMIT_INFORMATION
    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimits
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateJobObjectW(nint attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(nint job, int infoClass, ref BasicLimits info, uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(nint job, nint process);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint handle);
}
