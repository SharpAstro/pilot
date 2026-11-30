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
        [.. report.Outcomes.Where(o => o.Status != LimitStatus.Applied).Select(o => $"containment: {what}: {o}")];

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
}
