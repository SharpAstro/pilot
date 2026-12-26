using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// The question "does a node of the LAN hold a flight on this PR, or a review of it?", shared by the recheck of a labelled PR
/// (<see cref="PrRecheck"/>) and the review of every open PR (<see cref="OpenPrReviews"/>): one reader, so both leave a PR to the peer that holds it.
/// </summary>
public static class PeerHolds
{
    /// <summary>Whether <paramref name="flight"/> is a live flight whose PR is <paramref name="repo"/>#<paramref name="number"/>.</summary>
    public static bool IsFlightOf(FlightRow flight, string repo, int number) =>
        flight.PullRequest == number && string.Equals(PrMarks.RepoOf(flight.PullRequestUrl), repo, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The name of the first machine of the fleet (<see cref="IFleetPeer.InFleet"/>) that holds a live flight on, or a review of, the PR; null when none does. One that
    /// is only commanded from here holds up nothing by its word. A peer that does not
    /// answer holds nothing for this: its name is added to <paramref name="silent"/> and a line says so on <paramref name="error"/>.
    /// </summary>
    public static async Task<string?> HolderAsync(IFleet? fleet, string repo, int number, List<string> silent, TextWriter error, string who, CancellationToken cancellationToken)
    {
        foreach (var peer in fleet?.Peers() ?? [])
        {
            if (!peer.HasGrant || !peer.InFleet)
            {
                continue;
            }
            try
            {
                var load = await peer.LoadAsync(cancellationToken);
                if (load.Flights.Any(f => f.State != FlightState.Landed && IsFlightOf(f, repo, number))
                    || (load.PrReviews ?? []).Any(r => r.Number == number && string.Equals(r.Repo, repo, StringComparison.OrdinalIgnoreCase)))
                {
                    return peer.Name;
                }
            }
            catch (Exception ex) when ((FleetAdmission.Unreachable(ex) || ex is InvalidOperationException) && !cancellationToken.IsCancellationRequested)
            {
                silent.Add(peer.Name);
                await error.WriteLineAsync($"{who}: {peer.Name} did not say what it holds: {ex.Message}");
            }
        }
        return null;
    }
}
