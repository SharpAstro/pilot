using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// What a session saved for a reboot held, put back at the moment the node ends it (#916): the leg to Planned for a fresh worker that flies from what
/// the plane holds, a validation to be asked again, a flight whose plan is next, a flight review cleared so the sweep starts it. Nothing is spent:
/// the leg keeps its ticks, artifacts and go-around count, and a review round is not counted. The node's own sweeps start each one again once
/// the request is done, under the ordinary gates.
/// </summary>
public sealed partial class LegCommander
{
    /// <summary>The lead of the report a leg put back for a reboot carries; <c>StartWorker</c> reads a report starting <c>resumed:</c> as a leg flown again.</summary>
    public const string RebootedLead = "resumed: the machine was made ready to reboot";

    /// <summary>Puts back what <paramref name="session"/> held, as it is ended for a reboot whose state it wrote to <paramref name="file"/>.</summary>
    public async Task RebootSavedAsync(SessionRow session, string file, CancellationToken cancellationToken)
    {
        if (session.Flight is not { Length: > 0 } code)
        {
            return;
        }
        await _one.WaitAsync(cancellationToken);
        try
        {
            if (state.Flights().FirstOrDefault(f => f.Code == code) is not { State: not FlightState.Landed } flight)
            {
                return;
            }
            var name = session.Name;
            foreach (var leg in state.Legs(code))
            {
                if (leg.State == LegState.Flying && string.Equals(leg.Worker, name, StringComparison.OrdinalIgnoreCase))
                {
                    if (leg.Recheck is { Outcome: null } || leg.HeldFinish is not null)
                    {
                        // Its worker finished and the node holds the finish (its check reruns, or waits for GitHub): the leg stays flying, so the finish
                        // ends it once the request is done, by this node or by the next one (LegWatch resumes it). A fresh worker would undo that.
                        continue;
                    }
                    // Planned with its worker named and a "resumed:" report: the next start flies from what the plane holds. Ticks, artifacts and
                    // the go-around count stay as they are.
                    state.PutLeg(leg with { State = LegState.Planned, WorkerJob = null, TickerJob = null, Wait = null, Recheck = null, Report = $"{RebootedLead}; {name} saved its state in {file}" });
                }
                else if (leg.Validation == LegValidation.Pending && string.Equals(leg.Validator, name, StringComparison.OrdinalIgnoreCase))
                {
                    state.PutLeg(leg with { Validation = LegValidation.None, Validator = null, ValidatorJob = null, ValidationReport = null });
                }
            }
            if (state.Flights().FirstOrDefault(f => f.Code == code) is { Review: { State: ReviewState.Reviewing } review } current
                && string.Equals(review.Reviewer, name, StringComparison.OrdinalIgnoreCase))
            {
                // No reviewer left: the sweep starts one. The rounds stay as they were, so this one is not counted.
                state.PutFlight(current with { Review = null });
            }
            if (string.Equals(PlannerName(flight), name, StringComparison.OrdinalIgnoreCase))
            {
                // The plan is next: the planner is ended, and its start guards forget it so the ladder plans the flight afresh.
                _plannersStarted.TryRemove(code, out _);
                _plannerJobs.TryRemove(code, out _);
                _plannersEnded[session.Id] = true;
            }
        }
        finally
        {
            _one.Release();
        }
    }
}
