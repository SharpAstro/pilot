using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// #2167: a nothing-to-plan report that stands, waits for no PR and has no card open would leave its flight parked with nothing that wakes it
/// (an older node's investigator closed the card). The watch raises it again in For you, once per report and node run. A card a person closed
/// stays closed; the status line names the report (#1929).
/// </summary>
public sealed partial class LegWatch
{
    /// <summary>The least age of a report before the watch misses its card: the report is on the flight an instant before its card is raised.</summary>
    public static readonly TimeSpan NothingToPlanCardGrace = TimeSpan.FromMinutes(1);

    /// <summary>Raises the card of a flight's standing report again; the node sets it, a watch without it raises none.</summary>
    internal Func<string, CancellationToken, Task>? RaiseNothingToPlanAgain { get; set; }

    private readonly HashSet<(string Code, DateTimeOffset At)> _nothingToPlanRaised = [];

    private async Task LookAtNothingToPlanCardAsync(FlightRow flight, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (RaiseNothingToPlanAgain is not { } raise || flight.PlannerAsks is not { NothingToPlan: true, Answer: null } asks
            || FlightWaiting.WaitsForFixPr(flight) || now - asks.At < NothingToPlanCardGrace)
        {
            return;
        }
        var cards = state.CardsOf(LegCommander.NothingToPlanKind, Verbs.FlightTarget(flight.Code));
        if (cards.Any(c => c.State == CardState.Open) || cards.MaxBy(c => c.At) is { ClosedBy: not StaleCards.ClosedBy }
            || !_nothingToPlanRaised.Add((flight.Code, asks.At)))
        {
            return;
        }
        await raise(flight.Code, cancellationToken);
    }
}
