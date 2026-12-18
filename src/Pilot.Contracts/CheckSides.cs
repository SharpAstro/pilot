namespace Pilot.Contracts;

/// <summary>
/// PIL987: the words that say which side a check ran on and why, read by every view (the job queue, the flight's page and panel, the terminal UI, pilot status) from
/// one place. The node writes them once, from the one function that chose the side; nothing here words a side itself, it only finds the words that were written.
/// </summary>
public static class CheckSides
{
    /// <summary>The words for a check job: the row's own (a check on CI), else its leg's rerun or last check; null for a job that is no check, or under a fixed max-jobs.</summary>
    public static string? Words(JobRow job, IEnumerable<LegRow> legs)
    {
        if (job.Kind != JobKind.Check)
        {
            return null;
        }
        if (job.Side is { Length: > 0 } own)
        {
            return own;
        }
        var leg = legs.FirstOrDefault(l => string.Equals(l.Flight, job.Flight, StringComparison.OrdinalIgnoreCase) && string.Equals(l.Name, job.Leg, StringComparison.Ordinal));
        return leg?.Recheck?.Side is { Length: > 0 } rerun ? rerun : leg?.CheckSide is { Length: > 0 } kept ? kept : null;
    }

    /// <summary>The words for a leg: its running rerun's, else the last check's; null under a fixed max-jobs.</summary>
    public static string? Words(LegRow leg) =>
        leg.Recheck?.Side is { Length: > 0 } rerun ? rerun : leg.CheckSide is { Length: > 0 } kept ? kept : null;

    /// <summary>The CI run's page when the check runs on CI and the run is found; the view shows it as a link that leaves the app.</summary>
    public static string? RunUrl(JobRow job) => job.Ci?.Url is { Length: > 0 } url ? url : null;
}
