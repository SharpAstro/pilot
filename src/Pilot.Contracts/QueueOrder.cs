using System.Text.Json.Serialization;

namespace Pilot.Contracts;

/// <summary>
/// The person's place of a flight inside its priority level (pilot #260), written by <c>flight-order</c> on <see cref="FlightRow.QueuePlace"/>.
/// <see cref="Level"/> is the level the place was made at (null is the unset level) and <see cref="Rank"/> the place among this node's not-landed
/// flights of that level, 0 first. It counts only while the flight's level is still <see cref="Level"/> (<see cref="QueueOrder.LiveRank"/>), so a level
/// set any other way (the picker, GitHub, a stale raise, the label) drops it with no write.
/// </summary>
public sealed record QueuePlace(IssuePriority? Level, int Rank)
{
    /// <summary>
    /// True for the flight a <c>flight-order</c> call named: the person gave it this place. False for one only numbered with it, null on a row written
    /// before this member (read as not given). The <see cref="Rank"/> of a flight not given is only a record of what stood ahead of the given ones when
    /// they were placed, never a place of its own (<see cref="QueueOrder.Of"/>).
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Given { get; init; }
}

/// <summary>A flight that is not landed, as <see cref="QueueOrder.Of"/> orders it.</summary>
/// <param name="Level">Its own level.</param>
/// <param name="Rank">The rank of its <see cref="QueuePlace"/> while that counts (<see cref="QueueOrder.LiveRank"/>); null for none.</param>
/// <param name="Given">Whether the person gave it that place (<see cref="QueuePlace.Given"/>).</param>
/// <param name="ReviewNext">Whether only its review is left (<see cref="QueuedFlight.ReviewNext"/>).</param>
/// <param name="Since">When it was made; unknown goes last.</param>
/// <param name="Waits">The flights it waits for: connections, peer connections, packages and folds, never the repo.</param>
public sealed record QueueItem(string Node, string Code, IssuePriority? Level, int? Rank, bool Given, bool ReviewNext, DateTimeOffset? Since,
    IReadOnlyList<(string Node, string Code)> Waits);

/// <summary>Where <see cref="QueueOrder.Of"/> puts a flight.</summary>
/// <param name="Position">Its place in the one order, 0 first.</param>
/// <param name="Listed">Its place before the flights others wait for were brought forward: by level, then that level's own order. What a level is numbered by.</param>
/// <param name="Level">The level it goes at: its own, or that of the flight that brought it forward.</param>
/// <param name="Dependents">How many flights wait for it, directly or through others.</param>
/// <param name="ForCode">The flight that brought it forward, being the best placed one that waits for it; null when it goes on its own.</param>
/// <param name="ForNode">That flight's node; null with <paramref name="ForCode"/>.</param>
public sealed record QueueSpot(string Node, string Code, int Position, int Listed, IssuePriority? Level, int Dependents, string? ForCode, string? ForNode);

/// <summary>
/// The order of waiting flights. <see cref="Of"/> is the one admission, <c>flight-order</c> and every client's list use: it takes the whole list,
/// since a flight goes no later than the best placed flight that waits for it, which no compare of two flights can say. <see cref="Compare"/>
/// orders by the level and the person's place alone.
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

    /// <summary>
    /// A flight of <paramref name="node"/> as <see cref="Of"/> takes it. It waits for what <see cref="FlightRow.Connections"/>,
    /// <see cref="FlightRow.PeerConnections"/>, <see cref="FlightRow.PackageWaits"/> and <see cref="FlightRow.FoldedInto"/> say, as admission reads them.
    /// </summary>
    /// <param name="legs">The flight's own legs.</param>
    /// <param name="level">The level it ranks at (<see cref="QueuedFlight.LevelOf"/>).</param>
    public static QueueItem ItemOf(string node, FlightRow flight, IEnumerable<LegRow> legs, IssuePriority? level)
    {
        var waits = flight.Connections.Select(c => (node, c))
            .Concat(flight.PeerConnections.Select(c => (c.Node, c.Code)))
            .Concat(flight.PackageWaits.Select(w => (node, w.Producer)));
        if (flight.FoldedInto is { } into)
        {
            waits = waits.Append((node, into));
        }
        return new QueueItem(node, flight.Code, level, LiveRank(flight.QueuePlace, level), flight.QueuePlace?.Given == true,
            QueuedFlight.ReviewNext(flight, legs), flight.CreatedAt, [.. waits]);
    }

    /// <summary>
    /// The one order of the flights of <paramref name="items"/> (the not-landed flights, of one node or the fleet), first first. A flight's dependents
    /// are those that wait for it, directly or through others. In each level the flights with no given place are ordered by their dependents (most
    /// first), review-next, age and code. A given place goes right after the last such flight of its own node and level with a lower rank, or before
    /// them all when there is none; several at one gap go by rank, age and code. The levels are joined, most urgent first, and read from the front,
    /// each flight letting out first the flights it waits for that are not out yet. So only a given place is fixed, everything else follows the
    /// rules as they change, and no flight goes later than one that waits for it, across levels too. The order of the input does not matter.
    /// </summary>
    public static IReadOnlyList<QueueSpot> Of(IEnumerable<QueueItem> items)
    {
        var byKey = new Dictionary<string, QueueItem>(StringComparer.Ordinal);
        foreach (var item in items.OrderBy(x => x.Code, StringComparer.Ordinal).ThenBy(x => x.Node, StringComparer.Ordinal))
        {
            byKey.TryAdd(KeyOf(item.Node, item.Code), item);
        }
        var waits = byKey.ToDictionary(x => x.Key, x => x.Value.Waits.Select(w => KeyOf(w.Node, w.Code)).Where(byKey.ContainsKey).Distinct(StringComparer.Ordinal).ToArray(), StringComparer.Ordinal);
        var dependents = Dependents(waits);
        var listed = byKey.Values.GroupBy(x => IssuePriorities.Rank(x.Level)).OrderBy(g => g.Key).SelectMany(g => OfLevel(g, dependents)).ToArray();
        var listedAt = listed.Select((x, i) => (Key: KeyOf(x.Node, x.Code), i)).ToDictionary(x => x.Key, x => x.i, StringComparer.Ordinal);

        var spots = new List<QueueSpot>(listed.Length);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Let(string key, QueueItem first)
        {
            if (!seen.Add(key))
            {
                return;
            }
            foreach (var waited in waits[key].OrderBy(k => listedAt[k]))
            {
                Let(waited, first);
            }
            var item = byKey[key];
            var forced = !ReferenceEquals(item, first);
            spots.Add(new QueueSpot(item.Node, item.Code, spots.Count, listedAt[key], forced ? first.Level : item.Level, dependents[key],
                forced ? first.Code : null, forced ? first.Node : null));
        }
        foreach (var item in listed)
        {
            Let(KeyOf(item.Node, item.Code), item);
        }
        return spots;
    }

    /// <summary>Whether <paramref name="waiter"/> waits for <paramref name="waited"/>, directly or through other flights of <paramref name="items"/>.</summary>
    public static bool WaitsFor(IEnumerable<QueueItem> items, (string Node, string Code) waiter, (string Node, string Code) waited)
    {
        var waits = items.ToLookup(x => KeyOf(x.Node, x.Code), x => x.Waits, StringComparer.Ordinal);
        var target = KeyOf(waited.Node, waited.Code);
        var start = KeyOf(waiter.Node, waiter.Code);
        var seen = new HashSet<string>(StringComparer.Ordinal) { start };
        var queue = new Queue<string>([start]);
        while (queue.TryDequeue(out var at))
        {
            foreach (var next in waits[at].SelectMany(w => w).Select(w => KeyOf(w.Node, w.Code)))
            {
                if (next == target)
                {
                    return true;
                }
                if (seen.Add(next))
                {
                    queue.Enqueue(next);
                }
            }
        }
        return false;
    }

    private static string KeyOf(string node, string code) => node.ToUpperInvariant() + "/" + code.ToUpperInvariant();

    private static Dictionary<string, int> Dependents(Dictionary<string, string[]> waits)
    {
        var waiters = waits.SelectMany(x => x.Value.Select(waited => (Waited: waited, Waiter: x.Key))).ToLookup(x => x.Waited, x => x.Waiter, StringComparer.Ordinal);
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var key in waits.Keys)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal) { key };
            var queue = new Queue<string>([key]);
            while (queue.TryDequeue(out var at))
            {
                foreach (var next in waiters[at])
                {
                    if (seen.Add(next))
                    {
                        queue.Enqueue(next);
                    }
                }
            }
            counts[key] = seen.Count - 1;
        }
        return counts;
    }

    // One level's own order: the flights with no given place by the rules, each given one in the gap its rank names. The input is in code order,
    // and both sorts are stable, so equal values keep it.
    private static List<QueueItem> OfLevel(IEnumerable<QueueItem> level, Dictionary<string, int> dependents)
    {
        var all = level.ToArray();
        var free = all.Where(x => !(x.Given && x.Rank is not null))
            .OrderByDescending(x => dependents[KeyOf(x.Node, x.Code)]).ThenBy(x => x.ReviewNext ? 0 : 1).ThenBy(x => x.Since ?? DateTimeOffset.MaxValue).ToList();
        var given = all.Where(x => x.Given && x.Rank is not null)
            .Select(x => (Item: x, Gap: free.FindLastIndex(f => f.Node.Equals(x.Node, StringComparison.OrdinalIgnoreCase) && f.Rank < x.Rank) + 1))
            .OrderBy(x => x.Item.Rank).ThenBy(x => x.Item.Since ?? DateTimeOffset.MaxValue)
            .ToLookup(x => x.Gap, x => x.Item);
        var order = new List<QueueItem>(all.Length);
        for (var gap = 0; gap <= free.Count; gap++)
        {
            order.AddRange(given[gap]);
            if (gap < free.Count)
            {
                order.Add(free[gap]);
            }
        }
        return order;
    }
}
