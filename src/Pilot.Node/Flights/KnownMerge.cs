using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// What the node already knows of a flight's merge, from its own records, with no GitHub call: a leg start that admission would make wait
/// is asked first only when nothing here says the merge stands (#1934). It is no read of a peer's pull requests and acts on none: a row that
/// is missing or stale only means the start takes the merge back first, as it always did.
/// </summary>
internal static class KnownMerge
{
    /// <summary>Whether anything the node knows says the flight's merge stands: armed on the node, in its merge queue, or armed or queued on the pull requests page.</summary>
    public static bool MayStand(NodeState state, FlightRow flight) =>
        flight.MergeWhenGreen is not null
        || state.Merges().Any(m => string.Equals(m.Flight, flight.Code, StringComparison.OrdinalIgnoreCase))
        || state.PullRequests()?.PullRequests.Any(r => string.Equals(r.Flight, flight.Code, StringComparison.OrdinalIgnoreCase)
            && (r.AutoMerge || r.Kind is PullRequestKind.Armed or PullRequestKind.InMergeQueue)) == true;
}
