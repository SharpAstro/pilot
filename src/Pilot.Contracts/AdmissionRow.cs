using System.Text.Json.Serialization;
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

    /// <summary>
    /// The peers' flights that wait for a flight of this node, directly or through others (#2188), so a client that holds this node's snapshot alone orders
    /// them as admission does (<see cref="QueueOrder.Of"/>). Empty from an older node, whose flights are then ordered by its own rows alone.
    /// </summary>
    public PeerWaiter[] PeerWaiters { get; init => field = value ?? []; } = [];

    /// <summary>The line the clients show: <c>Opus 2/3</c>, or <c>Opus 2 (no cap)</c>, with <c>, peers not counted</c> when so.</summary>
    public string Line() =>
        (OpusCap > 0 ? $"Opus {OpusCount}/{OpusCap}" : $"Opus {OpusCount} (no cap)") + (PeersNotCounted is null ? "" : ", peers not counted");
}

/// <summary>A flight a <see cref="PeerWaiter"/> waits for; an empty <see cref="Node"/> is the node whose admission lists it.</summary>
public sealed record QueueWait(string Node, string Code);

/// <summary>A peer's flight that waits for one of this node's (<see cref="AdmissionRow.PeerWaiters"/>), with what <see cref="QueueOrder.Of"/> needs of it.</summary>
public sealed record PeerWaiter
{
    public required string Node { get; init; }

    public required string Code { get; init; }

    public IssuePriority? Level { get; init; }

    /// <summary>The rank of the person's place while it counts (<see cref="QueueOrder.LiveRank"/>).</summary>
    public int? Rank { get; init; }

    public bool Given { get; init; }

    public bool ReviewNext { get; init; }

    public DateTimeOffset? Since { get; init; }

    public QueueWait[] Waits { get; init => field = value ?? []; } = [];

    /// <summary>The repo the flight flies in (<see cref="QueueItem.Repo"/>); null from a node that does not say.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Repo { get; init; }

    /// <summary>The item of the order, with the waits on the listing node named <paramref name="listingNode"/>.</summary>
    public QueueItem ToItem(string listingNode) =>
        new(Node, Code, Level, Rank, Given, ReviewNext, Since, [.. Waits.Select(w => (w.Node.Length == 0 ? listingNode : w.Node, w.Code))])
        { Repo = Repo ?? "" };

    // By value, waits included, so a sweep that finds the same list adds no delta.
    public bool Equals(PeerWaiter? other) => other is not null && Node == other.Node && Code == other.Code && Level == other.Level && Rank == other.Rank
        && Given == other.Given && ReviewNext == other.ReviewNext && Since == other.Since && Repo == other.Repo && Waits.SequenceEqual(other.Waits);

    public override int GetHashCode() => HashCode.Combine(Node, Code, Level, Rank, Given, ReviewNext, Since, HashCode.Combine(Repo, Waits.Length));
}

/// <summary>One flight waiting for admission and why: its own planner or reviewer's wait, else its first queued leg's. <c>AskedAt</c> is when the node last asked for that reason (PIL1749), for <see cref="FlightPhases.WithAsOf"/>.</summary>
public sealed record QueuedFlight(string Code, string? Title, string Why, bool Priority, DateTimeOffset Since, IssuePriority? Level = null, bool FromField = false, DateTimeOffset? AskedAt = null)
{
    /// <summary>The priority mark a client shows after the code (<c>urgent</c>, <c>high</c>, ..., else <c>priority</c>); null for none.</summary>
    public string? MarkName() => this is { FromField: true, Level: { } level } ? IssuePriorities.Name(level).ToLowerInvariant() : Priority ? "priority" : null;

    /// <summary>
    /// The flights waiting for admission, the one read every client shows, in the order admission lets them go: <see cref="QueueOrder.Of"/> over every
    /// flight that is not landed, with the peers' flights that wait for one of them (<see cref="AdmissionRow.PeerWaiters"/>), then the queued ones of it.
    /// </summary>
    public static QueuedFlight[] Of(IEnumerable<FlightRow> flights, IEnumerable<LegRow> legs, AdmissionRow? admission)
    {
        var all = legs as IReadOnlyCollection<LegRow> ?? [.. legs];
        var legsOf = all.ToLookup(l => l.Flight, StringComparer.Ordinal);
        var live = flights.Where(f => f.State != FlightState.Landed).ToArray();
        // The empty name is this node: a snapshot does not say what it is called, and a peer's waits on it are listed without it.
        var spots = QueueOrder.Of(live.Select(f => QueueOrder.ItemOf("", f, legsOf[f.Code], LevelOf(f, admission)))
            .Concat(admission?.PeerWaiters.Select(w => w.ToItem("")) ?? []));
        var position = spots.Where(s => s.Node.Length == 0).ToDictionary(s => s.Code, s => s.Position, StringComparer.OrdinalIgnoreCase);
        return [.. live
            .Select(f => (Flight: f, Why: f.Queued ?? legsOf[f.Code].Where(l => l.State == LegState.Planned && l.Queued is not null).OrderBy(l => l.Order).Select(l => l.Queued).FirstOrDefault()))
            .Where(x => x.Why is not null)
            .OrderBy(x => position[x.Flight.Code])
            .Select(x =>
            {
                var why = x.Why ?? throw new InvalidOperationException($"flight {x.Flight.Code} passed the queued filter with no reason");
                var priority = admission?.Priority.Contains(x.Flight.Code) == true;
                return new QueuedFlight(x.Flight.Code, x.Flight.Title, why, priority, x.Flight.CreatedAt, LevelOf(x.Flight, admission), x.Flight.HasPriorityField,
                    FlightPhases.QueuedAtOf(x.Flight, legsOf[x.Flight.Code]));
            })];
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
    /// Whether the node owes <paramref name="flight"/> the fix of its review (pilot #2134): a flying flight, not on hold and not being
    /// moved, whose review asks for changes, or passed with notes it still holds for, and is marked <see cref="ReviewRow.FixDue"/>. A
    /// notes leg waits while an overlap card is open, so such a flight is owed nothing until it is answered.
    /// </summary>
    public static bool FixDue(FlightRow flight) =>
        flight is { State: FlightState.Flying, FoldedInto: null, OnHold: null, MoveUnknown: null, Review: { FixDue: true } review }
        && (review.State == ReviewState.Changes
            || review.State == ReviewState.Passed && flight.Holding is not null && !flight.Overlaps.Any(o => o.Answer == OverlapAnswer.Pending));

    /// <summary>
    /// A flight's level: the Priority field's value where its repo has the field; without it, a flight in the admission's Priority
    /// list (marked <c>pilot: priority</c>) ranks as High, and any other as unset (null). Shared by the admission queue and the job queue.
    /// </summary>
    public static IssuePriority? LevelOf(FlightRow flight, AdmissionRow? admission) =>
        flight.HasPriorityField ? flight.IssuePriority : admission?.Priority.Contains(flight.Code) == true ? IssuePriority.High : null;
}

/// <summary>
/// PIL1780: the queued flights that wait for the same reason on the same node, so a client says the reason once with its flights under it.
/// <c>Why</c> is <see cref="QueuedFlight.Why"/> (no as-of), <c>AskedAt</c> the newest <see cref="QueuedFlight.AskedAt"/> among the members,
/// and <c>Members</c> the items in the order they were given.
/// </summary>
public sealed record QueuedGroup<T>(string? Node, string Why, DateTimeOffset? AskedAt, T[] Members)
{
    /// <summary>The as-of note of the group (the same wording as a single flight's, <see cref="FlightPhases.AsOfNote"/>), null when no member has a time.</summary>
    public string? AsOf(TimeZoneInfo zone, DateTimeOffset now) => FlightPhases.AsOfNote(AskedAt, zone, now);

    /// <summary>The reason with its as-of note, as <see cref="FlightPhases.WithAsOf"/> says it.</summary>
    public string WhyAsOf(TimeZoneInfo zone, DateTimeOffset now) => FlightPhases.WithAsOf(Why, AskedAt, zone, now);
}

/// <summary>Groups queued flights by node and exact reason (PIL1780).</summary>
public static class QueuedGroup
{
    /// <summary>
    /// Groups <paramref name="items"/> that share the same node (<paramref name="node"/>, null for one node's own output) and exactly the
    /// same <see cref="QueuedFlight.Why"/> (ordinal). Groups come in the order of their first member and members keep the input order;
    /// a group is never merged across nodes.
    /// </summary>
    public static QueuedGroup<T>[] Of<T>(IEnumerable<T> items, Func<T, string?> node, Func<T, QueuedFlight> flight)
    {
        var groups = new List<(string? Node, string Why, List<T> Members, DateTimeOffset? AskedAt)>();
        var index = new Dictionary<(string?, string), int>();
        foreach (var item in items)
        {
            var queued = flight(item);
            var key = (node(item), queued.Why);
            if (!index.TryGetValue(key, out var i))
            {
                i = groups.Count;
                index[key] = i;
                groups.Add((key.Item1, queued.Why, [], null));
            }
            var group = groups[i];
            group.Members.Add(item);
            groups[i] = group with { AskedAt = queued.AskedAt is { } at && (group.AskedAt is not { } old || at > old) ? at : group.AskedAt };
        }
        return [.. groups.Select(g => new QueuedGroup<T>(g.Node, g.Why, g.AskedAt, [.. g.Members]))];
    }

    /// <summary>The groups of one node's queue, as <see cref="QueuedFlight.Of"/> orders it.</summary>
    public static QueuedGroup<QueuedFlight>[] Of(IEnumerable<QueuedFlight> queued) => Of(queued, _ => null, q => q);
}

/// <summary>The admission changed: a new count, cap, priority set or note.</summary>
public sealed record AdmissionChangedEvent : NodeEvent
{
    public required AdmissionRow Admission { get; init; }
}
