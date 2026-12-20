using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>What a flight needs of the node that flies it, read back from its placement (#255).</summary>
public static class FlightNeeds
{
    /// <summary>The needs recorded on <paramref name="flight"/>'s placement; none for a flight with no placement or whose recorded need no longer parses.</summary>
    public static IReadOnlyList<NodeLabels.Need> Of(FlightRow flight) =>
        flight.Placement is { } placed
            ? [.. placed.Needs.Select(n => NodeLabels.TryParseNeed(n, out var need, out _) ? (NodeLabels.Need?)need : null).OfType<NodeLabels.Need>()]
            : [];
}
