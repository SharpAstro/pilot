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

/// <summary>What <see cref="QueueOrder.Place"/> says a <c>flight-order</c> call would do.</summary>
/// <param name="Codes">The not-landed flights of the flight's node at the level as they would be numbered, the flight among them: rank 0 first.</param>
/// <param name="Spots">The one order as it would be then, of what the flight's node holds (<see cref="QueueOrder.HeldBy"/>).</param>
/// <param name="Refused">Why the order could not hold the place asked for; null when the call is taken.</param>
public sealed record QueuePlacement(IReadOnlyList<string> Codes, IReadOnlyList<QueueSpot> Spots, string? Refused);

/// <summary>
/// The order of waiting flights. <see cref="Of"/> is the one admission, <c>flight-order</c> and every client's list use: it takes the whole list,
/// since a flight goes no later than the best placed flight that waits for it, which no compare of two flights can say. <see cref="Place"/> is what
/// <c>flight-order</c> and the Planned list's moves both ask before anything is written.
/// </summary>
public static class QueueOrder
{
    /// <summary>The rank of the person's place while it counts (the flight's level equals the level it was made at); null when there is none or it no longer counts.</summary>
    public static int? LiveRank(QueuePlace? place, IssuePriority? level) => place is { } p && p.Level == level ? p.Rank : null;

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
    /// first), review-next, age and code. A given place goes in the gap that leaves the most such flights of its own node and level on the side they
    /// were numbered on (a lower rank in front of it, a higher one behind). Of equally good gaps it is the last one right behind a
    /// flight numbered ahead of it that still has one numbered behind it behind the gap, else the first, so one flight that moves does not take it
    /// along, and one numbered behind or never numbered gets ahead of it only by sorting before one numbered ahead that it stays behind. Several at
    /// one gap go by rank, age and code. The levels are joined, most urgent first, and read from the front,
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

    /// <summary>
    /// What <c>flight-order &lt;code&gt; &lt;level&gt; [before|after &lt;neighbour&gt;]</c> would do with the flight <paramref name="flight"/> of
    /// <paramref name="items"/> (all of them, as <see cref="Of"/> takes them): the numbering of its node's flights of the level, the order then, and why
    /// not. Refused: behind a flight that waits for it or ahead of one it waits for (with no neighbour, one that would go at the level ahead of it), before
    /// a neighbour that another flight's wait would still bring ahead of it, and for a flight not among <paramref name="items"/> (a landed one) or a
    /// neighbour not among its node's others at the level. Only what the flight's node holds is looked at (<see cref="HeldBy"/>), so a window that asks
    /// over the flights of every node it shows gets the answer the node gives over its own.
    /// </summary>
    public static QueuePlacement Place(IReadOnlyList<QueueItem> items, (string Node, string Code) flight, IssuePriority? level, string? neighbour, bool before)
    {
        var self = KeyOf(flight.Node, flight.Code);
        bool Own(string node) => node.Equals(flight.Node, StringComparison.OrdinalIgnoreCase);
        // The flight's old place counts for nothing: it is being given a new one.
        QueueItem[] moved = [.. HeldBy(items, flight.Node).Select(i => KeyOf(i.Node, i.Code) == self ? i with { Level = level, Rank = null, Given = false } : i)];
        var ofLevel = moved.Where(i => Own(i.Node) && i.Level == level && KeyOf(i.Node, i.Code) != self)
            .Select(i => KeyOf(i.Node, i.Code)).ToHashSet(StringComparer.Ordinal);
        // The level as it is numbered: its own order, before the flights others wait for are brought forward (QueueSpot.Listed). Numbered by the
        // brought-forward positions, a given flight could find the one numbered ahead of it further down the level and follow it there.
        var now = Of(moved);
        var group = now.Where(s => ofLevel.Contains(KeyOf(s.Node, s.Code))).OrderBy(s => s.Listed).Select(s => s.Code).ToList();
        if (!moved.Any(i => KeyOf(i.Node, i.Code) == self))
        {
            return new QueuePlacement(group, now, $"{flight.Code} is not waiting, so it takes no place");
        }
        if (neighbour is not null && !ofLevel.Contains(KeyOf(flight.Node, neighbour)))
        {
            return new QueuePlacement(group, now, $"{neighbour} is no other flight waiting at that level, so {flight.Code} cannot go {(before ? "before" : "after")} it");
        }
        var at = neighbour is null ? 0 : group.FindIndex(c => c.Equals(neighbour, StringComparison.OrdinalIgnoreCase)) + (before ? 0 : 1);
        group.Insert(at, flight.Code);
        var ranks = group.Select((code, rank) => (Key: KeyOf(flight.Node, code), rank)).ToDictionary(x => x.Key, x => x.rank, StringComparer.Ordinal);
        var spots = Of(moved.Select(i => ranks.TryGetValue(KeyOf(i.Node, i.Code), out var rank)
            ? i with { Rank = rank, Given = KeyOf(i.Node, i.Code) == self || i.Given && i.Rank is not null }
            : i));
        return new QueuePlacement(group, spots, Refusal(moved, spots, flight, level, neighbour, before));
    }

    private static string? Refusal(QueueItem[] items, IReadOnlyList<QueueSpot> spots, (string Node, string Code) flight, IssuePriority? level, string? neighbour, bool before)
    {
        if (neighbour is null)
        {
            // One that goes at a more urgent level is ahead of the whole level, so the flight is still first in its own.
            var self = KeyOf(flight.Node, flight.Code);
            var waited = spots.TakeWhile(s => KeyOf(s.Node, s.Code) != self).FirstOrDefault(s => s.Level == level && WaitsFor(items, flight, (s.Node, s.Code)));
            return waited is null ? null : $"{flight.Code} waits for {waited.Code}, directly or through others, so {flight.Code} cannot go first";
        }
        var cannot = $"{flight.Code} cannot go {(before ? "before" : "after")} {neighbour}";
        var (waiter, held) = before ? (flight.Code, neighbour) : (neighbour, flight.Code);
        if (WaitsFor(items, (flight.Node, waiter), (flight.Node, held)))
        {
            return $"{waiter} waits for {held}, directly or through others, so {cannot}";
        }
        if (!before)
        {
            return null;
        }
        QueueSpot Spot(string code) => spots.First(s => s.Node.Equals(flight.Node, StringComparison.OrdinalIgnoreCase) && s.Code.Equals(code, StringComparison.OrdinalIgnoreCase));
        var theirs = Spot(neighbour);
        return Spot(flight.Code).Position < theirs.Position ? null
            : theirs.ForCode is { } by ? $"{neighbour} goes earlier than its place, as {by} waits for it, so {cannot}"
            : cannot;
    }

    /// <summary>
    /// What <paramref name="node"/> holds of <paramref name="items"/>, in their order: its own flights, and the other nodes' that wait for one of them,
    /// directly or through others (what <see cref="AdmissionRow.PeerWaiters"/> lists). Another node's flight that one of its own only waits for is not
    /// among them.
    /// </summary>
    public static IReadOnlyList<QueueItem> HeldBy(IReadOnlyList<QueueItem> items, string node)
    {
        var waiters = items.SelectMany(i => i.Waits.Select(w => (Waited: KeyOf(w.Node, w.Code), Waiter: KeyOf(i.Node, i.Code))))
            .ToLookup(x => x.Waited, x => x.Waiter, StringComparer.Ordinal);
        var held = items.Where(i => i.Node.Equals(node, StringComparison.OrdinalIgnoreCase)).Select(i => KeyOf(i.Node, i.Code)).ToHashSet(StringComparer.Ordinal);
        var queue = new Queue<string>(held);
        while (queue.TryDequeue(out var at))
        {
            foreach (var waiter in waiters[at].Where(held.Add))
            {
                queue.Enqueue(waiter);
            }
        }
        return [.. items.Where(i => held.Contains(KeyOf(i.Node, i.Code)))];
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
            .Select(x => (Item: x, Gap: GapOf(free, x)))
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

    // The gap before free[g] (g from 0 to the count) with the fewest flights of the given one's node on the wrong side of it: numbered ahead yet
    // behind the gap, or numbered behind yet in front of it. Of equally good gaps, the last right behind a flight numbered ahead that still has one
    // numbered behind it behind the gap, else the first. So a flight that lost its turn and went to the end does not take the given one with it, and
    // neither does one pulled to the front. The gap is always the first or right behind a flight numbered ahead, so one on no side (never
    // numbered, or another node's) gets ahead of the given one only by sorting before such a flight.
    private static int GapOf(List<QueueItem> free, QueueItem given)
    {
        bool Ahead(QueueItem f) => f.Node.Equals(given.Node, StringComparison.OrdinalIgnoreCase) && f.Rank < given.Rank;
        bool Behind(QueueItem f) => f.Node.Equals(given.Node, StringComparison.OrdinalIgnoreCase) && f.Rank > given.Rank;
        var lastBehind = free.FindLastIndex(Behind);
        var wrong = free.Count(Ahead);
        var (best, gap) = (wrong, 0);
        for (var g = 1; g <= free.Count; g++)
        {
            wrong += Behind(free[g - 1]) ? 1 : Ahead(free[g - 1]) ? -1 : 0;
            if (wrong < best || wrong == best && g <= lastBehind && Ahead(free[g - 1]))
            {
                (best, gap) = (wrong, g);
            }
        }
        return gap;
    }
}
