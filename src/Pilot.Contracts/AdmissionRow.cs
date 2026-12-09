namespace Pilot.Contracts;

/// <summary>
/// What the node's admission says now, carried on the snapshot so every client shows the same Opus count and queue without
/// recomputing them: the Opus sessions counted against the cap, the cap, the flights that bypass it, and whether peers were
/// left out of the count. Who waits for what is on the rows' <c>Queued</c> (flights and legs).
/// </summary>
public sealed record AdmissionRow
{
    /// <summary>The Opus sessions counted now (the fleet's, when peers were counted).</summary>
    public int OpusCount { get; init; }

    /// <summary>The cap (<c>opus-cap</c>); 0 is no cap.</summary>
    public int OpusCap { get; init; }

    /// <summary>Whether a repo is held to one flight at a time (<c>one-flight-per-repo</c>).</summary>
    public bool OneFlightPerRepo { get; init; }

    /// <summary>The Opus sessions counted, as <c>label</c> or <c>label on node</c>.</summary>
    public string[] Counted { get; init; } = [];

    /// <summary>Flight codes marked <c>pilot: priority</c>: they bypass the cap and the repo hold.</summary>
    public string[] Priority { get; init; } = [];

    /// <summary>Why peers were not counted (<c>peers not counted: ...</c>); null when every peer was read or there is none.</summary>
    public string? PeersNotCounted { get; init; }

    /// <summary>Idle sessions left out of the count because they wait on a person or a job, as <c>label (idle, card c12 open)</c>. Optional: absent from an older node.</summary>
    /// <remarks>The source-generated reader sets every init property, so a journal written before this field existed hands it null:
    /// the setter turns that into empty, or the node fails to start serializing it back (RespectNullableAnnotations).</remarks>
    public string[] WaitingOnPerson { get; init => field = value ?? []; } = [];

    /// <summary>Peers that are away (PIL1312), one line each (<c>LE1 away since 2026-11-24 14:03 UTC: skipped until it answers</c>), said once here instead of as "did not answer" on every line. Optional: an older store hands it null.</summary>
    public string[] PeersAway { get; init => field = value ?? []; } = [];

    /// <summary>The line the clients show: <c>Opus 2/3</c>, or <c>Opus 2 (no cap)</c>, with <c>, peers not counted</c> when so.</summary>
    public string Line() =>
        (OpusCap > 0 ? $"Opus {OpusCount}/{OpusCap}" : $"Opus {OpusCount} (no cap)") + (PeersNotCounted is null ? "" : ", peers not counted");
}

/// <summary>One flight waiting for admission and why: its own planner or reviewer's wait, else its first queued leg's. <c>AskedAt</c> is when the node last asked for that reason (PIL1749), for <see cref="FlightPhases.WithAsOf"/>.</summary>
public sealed record QueuedFlight(string Code, string? Title, string Why, bool Priority, DateTimeOffset Since, IssuePriority? Level = null, bool FromField = false, DateTimeOffset? AskedAt = null)
{
    /// <summary>
    /// The flights waiting for admission, by Priority (Urgent, High, Medium, unset, Low), then the flights whose only step left is their
    /// review (<see cref="ReviewNext"/>, #1521), then in the order they formed; the one read every client shows, in the order admission
    /// lets them go. Admission also puts the flights others wait for (its dependents count, which AdmissionGate makes from each flight's
    /// Connections, PeerConnections and PackageWaits, a peer's flights included) before the review-next ones; this read does not take those
    /// waits into account, so a flight others wait for is listed by its level and age here.
    /// </summary>
    public static QueuedFlight[] Of(IEnumerable<FlightRow> flights, IEnumerable<LegRow> legs, AdmissionRow? admission)
    {
        var all = legs as IReadOnlyCollection<LegRow> ?? [.. legs];
        return [.. flights
            .Where(f => f.State != FlightState.Landed)
            .Select(f => (Flight: f, Why: f.Queued ?? all.Where(l => l.Flight == f.Code && l.State == LegState.Planned && l.Queued is not null).OrderBy(l => l.Order).Select(l => l.Queued).FirstOrDefault()))
            .Where(x => x.Why is not null)
            .Select(x =>
            {
                var priority = admission?.Priority.Contains(x.Flight.Code) == true;
                return (Queued: new QueuedFlight(x.Flight.Code, x.Flight.Title, x.Why!, priority, x.Flight.CreatedAt, LevelOf(x.Flight, admission), x.Flight.HasPriorityField, FlightPhases.QueuedAtOf(x.Flight, all.Where(l => l.Flight == x.Flight.Code))),
                    ReviewNext: ReviewNext(x.Flight, all.Where(l => l.Flight == x.Flight.Code)));
            })
            .OrderBy(x => IssuePriorities.Rank(x.Queued.Level)).ThenBy(x => x.ReviewNext ? 0 : 1).ThenBy(x => x.Queued.Since)
            .Select(x => x.Queued)];
    }

    /// <summary>
    /// PIL1521: whether the flight's PR waits only for its review to start: not landed or held, PR open, at least one leg and every leg
    /// done, and no review running (none kept, or the one let go while its start is queued, which is how a queued review is recorded:
    /// <see cref="FlightRow.Queued"/> set and <see cref="FlightRow.Review"/> null). The step closest to landing, so admission lets it go
    /// before a flight whose next step is a leg, a go-around or a planner. <paramref name="legs"/> are the flight's own.
    /// </summary>
    public static bool ReviewNext(FlightRow flight, IEnumerable<LegRow> legs)
    {
        if (flight.State is FlightState.Landed or FlightState.Held || flight.FoldedInto is not null || flight.OnHold is not null
            || flight.PullRequest is null && flight.PullRequestUrl is null || flight.Review is not null)
        {
            return false;
        }
        var any = false;
        foreach (var leg in legs)
        {
            if (leg.State != LegState.Done)
            {
                return false;
            }
            any = true;
        }
        return any;
    }

    /// <summary>
    /// A flight's level: the Priority field's value where its repo has the field; without it, a flight in the admission's Priority
    /// list (marked <c>pilot: priority</c>) ranks as High, and any other as unset (null). Shared by the admission queue and the job queue.
    /// </summary>
    public static IssuePriority? LevelOf(FlightRow flight, AdmissionRow? admission) =>
        flight.HasPriorityField ? flight.IssuePriority : admission?.Priority.Contains(flight.Code) == true ? IssuePriority.High : null;
}

/// <summary>The admission changed: a new count, cap, priority set or note.</summary>
public sealed record AdmissionChangedEvent : NodeEvent
{
    public required AdmissionRow Admission { get; init; }
}
