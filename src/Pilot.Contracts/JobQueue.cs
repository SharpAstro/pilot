namespace Pilot.Contracts;

/// <summary>Who holds the job queue: the running job a queued one waits behind, in one place for every client.</summary>
public static class JobQueue
{
    /// <summary>
    /// The running job holding the slot while another waits its turn (the one running longest), with how long it has run awake (#1889: the time
    /// the machine slept is left out, as <see cref="JobRow.RanAwake"/> leaves it);
    /// null with nothing queued, or nothing running to wait behind (a job short of memory waits on the machine, not on one job).
    /// </summary>
    public static (JobRow Job, TimeSpan Held)? Holder(IEnumerable<JobRow> jobs, DateTimeOffset now)
    {
        // A mirror row (JobRow.Node, pilot #229) is a job of another node: it neither waits for a slot here nor holds one.
        var all = (jobs as IReadOnlyCollection<JobRow> ?? [.. jobs]).Where(j => !j.IsMirror).ToList();
        if (!all.Any(j => j.State == JobState.Queued))
        {
            return null;
        }
        return all.Where(j => j.State == JobState.Running && j.Kept is null).OrderBy(j => j.StartedAt).FirstOrDefault() is { } job
            ? (job, job.RanAwake(now))
            : null;
    }

    /// <summary>The holder in a line: <c>j12 holds the queue (se1-pil288-leg) for 12m 4s</c>; null while there is no queue.</summary>
    public static string? HolderLine(IEnumerable<JobRow> jobs, DateTimeOffset now) =>
        Holder(jobs, now) is var (job, held)
            ? $"{job.Id} holds the queue ({job.OwnerName ?? (job.Owner is null ? "a terminal" : job.Owner)}), held for {Duration(held)}"
            : null;

    // A kept job (PIL653) holds no queue and no slot, so neither line counts it.

    /// <summary>
    /// How full the node's job slots are, from its queued rows: <c>1 running of 2 slots, 1 waiting on a sibling hold</c>; null while no
    /// job waits, or from a node that does not say its slots. A running job that is paused still counts: it holds its slot. When the
    /// node says a hold has left slots idle (<see cref="JobRow.HoldIdleSince"/>) the line adds how many and since when
    /// (<see cref="LocalMoment.Of"/> against <paramref name="now"/>, in <paramref name="zone"/>): <c>2 running of 4 slots, 2 idle behind the sibling hold since 22:43, 15 waiting on a sibling hold</c>. The hold is the
    /// build hold when no queued job waits on a sibling one.
    /// </summary>
    public static string? SlotsLine(IEnumerable<JobRow> jobs, DateTimeOffset? now = null, TimeZoneInfo? zone = null)
    {
        var all = (jobs as IReadOnlyCollection<JobRow> ?? [.. jobs]).Where(j => !j.IsMirror).ToList();
        var queued = all.Where(j => j.State == JobState.Queued).ToList();
        if (queued.Select(j => j.Slots).FirstOrDefault(s => s is not null) is not { } slots)
        {
            return null;
        }
        var running = all.Count(j => j.State == JobState.Running && j.Kept is null);
        if (queued.Any(j => j.SlotsAuto == true))
        {
            // Under auto a count of slots would mislead: what starts is judged by the free memory and cores, and the ceiling is only the most.
            var autoLine = $"{running} running, auto, at most {slots}";
            var autoSiblings = queued.Count(j => j.WaitsOnSibling == true);
            return autoSiblings > 0 ? $"{autoLine}, {autoSiblings} waiting on a sibling hold" : autoLine;
        }
        var line = $"{running} running of {slots} {(slots == 1 ? "slot" : "slots")}";
        var siblings = queued.Count(j => j.WaitsOnSibling == true);
        var idle = slots - running;
        if (idle > 0 && queued.Select(j => j.HoldIdleSince).Where(s => s is not null).Min() is { } since)
        {
            line += $", {idle} idle behind the {(siblings > 0 ? "sibling" : "build")} hold since {LocalMoment.Of(since, now ?? DateTimeOffset.UtcNow, zone)}";
        }
        return siblings > 0 ? $"{line}, {siblings} waiting on a sibling hold" : line;
    }

    /// <summary>A run's length as the node's wake says it: <c>45s</c>, <c>12m 4s</c>, <c>2h 5m</c>.</summary>
    public static string Duration(TimeSpan span) =>
        span.TotalHours >= 1 ? $"{(int)span.TotalHours}h {span.Minutes}m" : span.TotalMinutes >= 1 ? $"{(int)span.TotalMinutes}m {span.Seconds}s" : $"{Math.Max(0, (int)span.TotalSeconds)}s";
}
