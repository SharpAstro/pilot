namespace Pilot.Contracts;

/// <summary>
/// The person's place of a flight inside its priority level (pilot #260), written by <c>flight-order</c> on <see cref="FlightRow.QueuePlace"/>.
/// <see cref="Level"/> is the level the place was made at (null is the unset level) and <see cref="Rank"/> the place among this node's not-landed
/// flights of that level, 0 first. It counts only while the flight's level is still <see cref="Level"/> (<see cref="QueueOrder.LiveRank"/>), so a level
/// set any other way (the picker, GitHub, a stale raise, the label) drops it with no write.
/// </summary>
public sealed record QueuePlace(IssuePriority? Level, int Rank);

/// <summary>
/// The one order of waiting flights that <see cref="QueuedFlight.Of"/> and admission's ranking both use, so they cannot disagree: the level
/// (<see cref="IssuePriorities.Rank"/>), then a live place before none and by its rank. What each adds after that (the dependents rule, review-next, age,
/// code) is its own tail. A plain compare of two values per flight, so it stays a total order over the flights of several nodes.
/// </summary>
public static class QueueOrder
{
    /// <summary>The rank of the person's place while it counts (the flight's level equals the level it was made at); null when there is none or it no longer counts.</summary>
    public static int? LiveRank(QueuePlace? place, IssuePriority? level) => place is { } p && p.Level == level ? p.Rank : null;

    /// <summary>The sort key of a live rank: a placed flight before every unplaced one.</summary>
    public static int Key(int? liveRank) => liveRank ?? int.MaxValue;

    /// <summary>Compares two flights by level, then by the person's place; 0 when neither decides.</summary>
    public static int Compare(IssuePriority? levelA, int? rankA, IssuePriority? levelB, int? rankB)
    {
        var byLevel = IssuePriorities.Rank(levelA).CompareTo(IssuePriorities.Rank(levelB));
        return byLevel != 0 ? byLevel : Key(rankA).CompareTo(Key(rankB));
    }
}
