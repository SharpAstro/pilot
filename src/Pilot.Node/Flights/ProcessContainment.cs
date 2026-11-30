using System.Diagnostics;
using System.Runtime.InteropServices;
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
