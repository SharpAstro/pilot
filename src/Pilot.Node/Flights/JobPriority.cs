namespace Pilot.Node.Flights;

/// <summary>
/// How much CPU a job's or a check's process tree yields to other work on the machine (#629). Normal is the priority the
/// node itself runs at; the others are held for the whole tree, children included.
/// </summary>
public enum JobPriority
{
    Idle,
    BelowNormal,
    Normal,
}

public static class JobPriorities
{
    /// <summary>The names a setting takes, default first.</summary>
    public static IReadOnlyList<string> Names { get; } = ["below-normal", "idle", "normal"];

    public static string Name(this JobPriority priority) => priority switch
    {
        JobPriority.Idle => "idle",
        JobPriority.Normal => "normal",
        _ => "below-normal",
    };

    public static JobPriority? Parse(string? text) => text?.Trim().ToLowerInvariant() switch
    {
        "below-normal" => JobPriority.BelowNormal,
        "idle" => JobPriority.Idle,
        "normal" => JobPriority.Normal,
        _ => null,
    };

    /// <summary>The priority Node.Lib's <see cref="Node.Lib.Processes.DetachedProcess"/> holds on the whole tree; the one place the two meet.</summary>
    public static Node.Lib.Processes.DetachedPriority Detached(this JobPriority priority) => priority switch
    {
        JobPriority.Idle => Node.Lib.Processes.DetachedPriority.Idle,
        JobPriority.BelowNormal => Node.Lib.Processes.DetachedPriority.BelowNormal,
        _ => Node.Lib.Processes.DetachedPriority.Normal,
    };

    /// <summary>The nice value: 19 for Idle, 10 for BelowNormal, null for Normal (nice is not run).</summary>
    public static int? Nice(this JobPriority priority) => priority switch
    {
        JobPriority.Idle => 19,
        JobPriority.BelowNormal => 10,
        _ => null,
    };
}
