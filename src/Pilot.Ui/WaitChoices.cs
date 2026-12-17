using System.Collections.Immutable;
using Pilot.Contracts;

namespace Pilot.Ui;

/// <summary>
/// The flights a flight may be made to wait for (the page's Wait for... picker), worked out from the page's flight lines alone: the node's
/// answer stays the authority for what these cannot see (a flight it forgot, a repo it cannot reach), so a refusal still shows in words.
/// </summary>
internal static class WaitChoices
{
    /// <summary>How many choices the picker lists; a line says how many more match.</summary>
    public const int Shown = 8;

    /// <summary>
    /// Whether the picker is offered for <paramref name="line"/>: only a flight that has not taken off (at the gate) or is between legs
    /// (on layover), on a node that answers. A flying, reviewing, circling, held-by-the-owner, landed or moved flight takes no new wait.
    /// </summary>
    public static bool Offered(FlightLine line) =>
        line.Stale is null && line.Row.OnHold is null && line.Place is FlightPlace.AtTheGate or FlightPlace.Layover;

    private static bool SameNode(FlightLine a, FlightLine b) => string.Equals(a.Node?.Key ?? "", b.Node?.Key ?? "", StringComparison.Ordinal);

    /// <summary>
    /// The flights <paramref name="line"/> may wait for: those of its own node and, for another node, those of the same repo (a peer connect
    /// finds only those); never itself, a landed or moved flight, one it waits for already, or one that waits for it, directly or through
    /// others (a wait there would make a ring). The same repo first, then the newest.
    /// </summary>
    public static IReadOnlyList<FlightLine> Of(FlightLine line, IReadOnlyList<FlightLine> all)
    {
        var self = IndexOf(all, line);
        var edges = Edges(all);
        var already = self >= 0 ? edges[self] : [];
        var dependents = self >= 0 ? Dependents(edges, self) : [];
        var choices = new List<FlightLine>();
        for (var i = 0; i < all.Count; i++)
        {
            var other = all[i];
            var sameRepo = string.Equals(other.Row.Repo, line.Row.Repo, StringComparison.OrdinalIgnoreCase);
            if (i == self || (string.Equals(other.Code, line.Code, StringComparison.Ordinal) && SameNode(other, line))
                || other.Row is { State: FlightState.Landed } or { MovedTo: not null } or { FoldedInto: not null } || other.Place is FlightPlace.Landed or FlightPlace.Moved
                || already.Contains(i) || dependents.Contains(i) || (!SameNode(other, line) && !sameRepo))
            {
                continue;
            }
            choices.Add(other);
        }
        return [.. choices
            .OrderByDescending(c => string.Equals(c.Row.Repo, line.Row.Repo, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(c => c.Row.CreatedAt)
            .ThenBy(c => c.Code, StringComparer.Ordinal)];
    }

    private static int IndexOf(IReadOnlyList<FlightLine> all, FlightLine line)
    {
        for (var i = 0; i < all.Count; i++)
        {
            if (string.Equals(all[i].Code, line.Code, StringComparison.Ordinal) && SameNode(all[i], line))
            {
                return i;
            }
        }
        return -1;
    }

    // Each line's waits as indices into the list: its own node's connections by code, a peer's by code and the node's name.
    private static HashSet<int>[] Edges(IReadOnlyList<FlightLine> all)
    {
        var edges = new HashSet<int>[all.Count];
        for (var i = 0; i < all.Count; i++)
        {
            var from = all[i];
            edges[i] = [];
            foreach (var code in from.Row.Connections)
            {
                for (var j = 0; j < all.Count; j++)
                {
                    if (string.Equals(all[j].Code, code, StringComparison.OrdinalIgnoreCase) && SameNode(all[j], from))
                    {
                        edges[i].Add(j);
                    }
                }
            }
            foreach (var peer in from.Row.PeerConnections)
            {
                for (var j = 0; j < all.Count; j++)
                {
                    if (string.Equals(all[j].Code, peer.Code, StringComparison.OrdinalIgnoreCase) && string.Equals(all[j].Node?.Name, peer.Node, StringComparison.OrdinalIgnoreCase))
                    {
                        edges[i].Add(j);
                    }
                }
            }
        }
        return edges;
    }

    // Every flight that waits for <paramref name="self"/>, directly or through others.
    private static HashSet<int> Dependents(HashSet<int>[] edges, int self)
    {
        var found = new HashSet<int>();
        var queue = new Queue<int>();
        queue.Enqueue(self);
        while (queue.Count > 0)
        {
            var target = queue.Dequeue();
            for (var i = 0; i < edges.Length; i++)
            {
                if (edges[i].Contains(target) && found.Add(i))
                {
                    queue.Enqueue(i);
                }
            }
        }
        return found;
    }

    /// <summary>The choices whose code or title has every word of <paramref name="text"/>, in their order.</summary>
    public static ImmutableArray<FlightLine> Match(IReadOnlyList<FlightLine> choices, string text)
    {
        var words = text.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return [.. choices.Where(c => words.All(w => c.Code.Contains(w, StringComparison.OrdinalIgnoreCase) || c.Title.Contains(w, StringComparison.OrdinalIgnoreCase)))];
    }

    /// <summary>The place a choice is shown with: its word, and its node's name where the page merges nodes.</summary>
    public static string PlaceOf(FlightLine choice) => choice.Node is { } node ? $"{choice.State} · {node.Name}" : choice.State;
}
