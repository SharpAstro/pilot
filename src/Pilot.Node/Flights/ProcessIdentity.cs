namespace Pilot.Node.Flights;

/// <summary>
/// A process as the node knows it across reads: its pid and the time it started, which tells it from a later process that took the
/// pid (#937). One rule for the job runner, the job tree and the sweeps: two starts are the same process when both are known and lie
/// within <see cref="Tolerance"/>; a start that is unknown on either side never matches. A start is unknown when the process table
/// cannot read it, which is a process the node does not own (a protected one such as wininit): taking an unknown start for any
/// process that held the pid once made wininit a job's leftover for as long as it ran (2026-11-09).
/// </summary>
public readonly record struct ProcessIdentity(int Pid, DateTimeOffset? Start)
{
    /// <summary>How far apart two readings of one process's start may be: the same kernel time read two ways differs by a tick or so.</summary>
    public static readonly TimeSpan Tolerance = TimeSpan.FromSeconds(2);

    /// <summary>Whether a process that started at <paramref name="actual"/> is the one that started at <paramref name="expected"/>: both known, and close.</summary>
    public static bool SameStart(DateTimeOffset? actual, DateTimeOffset? expected) =>
        actual is { } a && expected is { } e && (a - e).Duration() <= Tolerance;

    /// <summary>Whether a process whose start reads <paramref name="actual"/> now is this one.</summary>
    public bool Matches(DateTimeOffset? actual) => SameStart(actual, Start);
}
