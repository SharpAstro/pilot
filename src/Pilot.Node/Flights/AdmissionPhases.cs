using Pilot.Contracts;
using Pilot.Node.Sessions;

namespace Pilot.Node.Flights;

/// <summary>
/// The one rule that says where a flight is for admission (#1521), used for this node's flights (<see cref="AdmissionGate"/>) and a peer's
/// (<see cref="FleetAdmission"/>) alike, so the two cannot drift. A flight holds its repo only while a step of it runs: a leg that flies
/// (its worker Idle included), its planner before the plan is said, its reviewer while the review is Reviewing, a fixer, or a start of it
/// still out. A live session whose step is over (a done leg's worker before the node ends it, a validator of the next planned leg, a
/// planner whose plan is said, a reviewer past its verdict, a worker whose leg waits on a file or a time) holds nothing, so the flight's next start is ranked against the flights queued
/// for the repo in <see cref="Admission"/>'s order, not passed ahead of them as the repo's holder (DE1, 2026-12-01: PIL1514's idle planner,
/// its done worker and a validator each made it the older holder, and PIL1518's queued review waited behind all of them).
/// </summary>
public static class AdmissionPhases
{
    /// <summary>
    /// Whether the flight's PR waits only for its review to start (<see cref="QueuedFlight.ReviewNext"/>), for this node's flights and a peer's
    /// alike: <see cref="FleetFlight.ReviewNext"/>. A peer's load with no Legs (<paramref name="legs"/> null) gives false.
    /// </summary>
    public static bool ReviewNext(FlightRow flight, IReadOnlyList<LegRow>? legs) => legs is not null && QueuedFlight.ReviewNext(flight, legs);

    /// <summary>
    /// The phase of <paramref name="flight"/>.
    /// </summary>
    /// <param name="flight">The flight's row.</param>
    /// <param name="sessions">Its live session rows (Working, Waiting or Idle; Worker, Planner, Reviewer or a fixer); null where the node's sessions were not read (a peer of an older build), and the flight row alone decides.</param>
    /// <param name="legs">Its legs; null where they were not read (a peer's load without Legs), and then any live session holds, as it did before #1521.</param>
    /// <param name="startsOut">The sessions of it being started, or recorded as started (a flying leg's worker, a review's reviewer) whose row may not be listed yet: each holds until its start ends.</param>
    /// <param name="asking">The flight is the one asking to start: it wants the repo.</param>
    public static AdmissionPhase Of(FlightRow flight, IEnumerable<SessionRow>? sessions, IReadOnlyList<LegRow>? legs, IEnumerable<AdmissionRole> startsOut, bool asking)
    {
        if (flight.State == FlightState.Landed)
        {
            return AdmissionPhase.Landed;
        }
        if (flight.State == FlightState.Held || flight.FoldedInto is not null)
        {
            return AdmissionPhase.Held;
        }
        var wants = asking || flight.Queued is not null || legs?.Any(l => l.Queued is not null) == true;
        var asksPerson = flight.PlannerAsks is { Answer: null };
        if (sessions is null)
        {
            if (asksPerson)
            {
                return wants ? AdmissionPhase.Ready : AdmissionPhase.Held;
            }
            return flight.Review is { State: ReviewState.Reviewing } ? AdmissionPhase.InReview
                : wants ? AdmissionPhase.Ready
                : flight.State == FlightState.Flying ? AdmissionPhase.Flying
                : AdmissionPhase.Held;
        }
        var rows = sessions as IReadOnlyCollection<SessionRow> ?? [.. sessions];
        var starts = startsOut as IReadOnlyCollection<AdmissionRole> ?? [.. startsOut];
        // A session's own Leg text does not name a leg row (a validator's is '<leg>-validator', a ticker's '<leg>-ticker'), so the step a
        // session belongs to is read off the flight: its legs, its plan and its review.
        // A flying leg whose worker waits (LegRow.Wait) holds nothing while it waits (#1211: PIL1192's leg waited until the next morning for a
        // release and held pilot from PIL1205 and PIL1208 for 21 hours). Its wake takes its turn as a start does (LegWatch.WakeWaits).
        var anyFlying = legs is null || legs.Any(l => l.State == LegState.Flying && l.Wait is null);
        // A planner is still planning until its plan is said: no plan yet, or one said before this planner started (a design replan, an overlap
        // answer and plan-flight on a flight with legs start a planner while PlannedLegs is still set from the first plan).
        bool Planning(SessionRow planner) => legs is null || flight.PlannedLegs is null || flight.PlanSaidAt is { } said && planner.StartedAt > said;
        var reviewing = legs is null || flight.Review is { State: ReviewState.Reviewing };
        // A start out holds whatever the rows say: the window between the session being listed and its callback recording the step
        // (LegCommander.Launching keeps the start out until the step is recorded, under the same lock).
        if (starts.Contains(AdmissionRole.Reviewer) || rows.Any(s => s.Role == SessionRole.Reviewer) && reviewing)
        {
            return AdmissionPhase.InReview;
        }
        var holds = starts.Count > 0 || rows.Any(s => s.Role switch
        {
            SessionRole.Reviewer => false,
            SessionRole.Worker => anyFlying,
            SessionRole.Planner => !asksPerson && !string.Equals(s.Reported, ReportBook.Blocked, StringComparison.OrdinalIgnoreCase) && Planning(s),
            _ => true, // a fixer works on the PR
        });
        return holds ? AdmissionPhase.Flying : wants ? AdmissionPhase.Ready : AdmissionPhase.Held;
    }
}
