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
/// A planner that waits on an open overlap card (a pending <see cref="OverlapRow"/> with no <see cref="OverlapRow.AfterLeg"/>) holds nothing
/// either, and its flight wants nothing until the answer (#2083: the planner waited on the person, and the flight it overlapped waited for
/// that planner). A row raised at a leg's end changes nothing: no planner waits on it.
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
    public static AdmissionPhase Of(FlightRow flight, IEnumerable<SessionRow>? sessions, IReadOnlyList<LegRow>? legs, IEnumerable<AdmissionRole> startsOut, bool asking) =>
        Read(flight, sessions, legs, startsOut, asking).Phase;

    /// <summary>
    /// <see cref="Of"/>'s phase, whether only its planner holds the repo (<see cref="FleetFlight.ByPlannerOnly"/>: a planner session or a
    /// planner start that is out, with no flying leg, reviewer or fixer), and whether its review's fix is due (<see cref="FleetFlight.FixDue"/>:
    /// <see cref="QueuedFlight.FixDue"/>, once nothing of it runs and its planner asks the person nothing). Read together so that this node's
    /// flights and a peer's cannot drift.
    /// </summary>
    public static (AdmissionPhase Phase, bool ByPlannerOnly, bool FixDue) Read(FlightRow flight, IEnumerable<SessionRow>? sessions, IReadOnlyList<LegRow>? legs, IEnumerable<AdmissionRole> startsOut, bool asking)
    {
        var (phase, byPlannerOnly) = ReadRunning(flight, sessions, legs, startsOut, asking);
        var fixDue = phase is AdmissionPhase.Ready or AdmissionPhase.Held && flight.PlannerAsks is not { Answer: null } && QueuedFlight.FixDue(flight)
            // A leg held for a package is started by nothing until the package is up.
            && legs?.Any(l => l.Hold is not null) != true;
        return (phase, byPlannerOnly, fixDue);
    }

    private static (AdmissionPhase Phase, bool ByPlannerOnly) ReadRunning(FlightRow flight, IEnumerable<SessionRow>? sessions, IReadOnlyList<LegRow>? legs, IEnumerable<AdmissionRole> startsOut, bool asking)
    {
        if (flight.State == FlightState.Landed)
        {
            return (AdmissionPhase.Landed, false);
        }
        if (flight.State == FlightState.Held || flight.FoldedInto is not null)
        {
            return (AdmissionPhase.Held, false);
        }
        // The planner asked about an overlapping flight and waits for the person (#2083); a row raised at a leg's end has no planner waiting.
        var overlapAsked = flight.Overlaps.Any(o => o is { Answer: OverlapAnswer.Pending, AfterLeg: null });
        var asksPerson = flight.PlannerAsks is { Answer: null };
        if (sessions is null)
        {
            // With no sessions read the row alone decides, so the overlap counts only when nothing else on the flight can be running.
            var overlapAlone = overlapAsked && flight.Review is not { State: ReviewState.Reviewing }
                && (legs is null ? flight.PlannedLegs is null : !legs.Any(l => l.State == LegState.Flying));
            var queued = flight.Queued is not null || legs?.Any(l => l.Queued is not null) == true;
            var wanting = asking || !overlapAlone && queued;
            if (asksPerson || overlapAlone)
            {
                return (wanting ? AdmissionPhase.Ready : AdmissionPhase.Held, false);
            }
            return (flight.Review is { State: ReviewState.Reviewing } ? AdmissionPhase.InReview
                : wanting ? AdmissionPhase.Ready
                : flight.State == FlightState.Flying ? AdmissionPhase.Flying
                : AdmissionPhase.Held, false);
        }
        // While the overlap card is open the node starts nothing for the flight (LegCommander.Due), so a queued leg does not make it want
        // the repo: as Ready it could rank first and every other flight would wait for its turn.
        var wants = asking || !overlapAsked && (flight.Queued is not null || legs?.Any(l => l.Queued is not null) == true);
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
            return (AdmissionPhase.InReview, false);
        }
        bool Holds(SessionRow s) => s.Role switch
        {
            SessionRole.Reviewer => false,
            SessionRole.Worker => anyFlying,
            SessionRole.Planner => !asksPerson && !string.Equals(s.Reported, ReportBook.Blocked, StringComparison.OrdinalIgnoreCase)
                && !(overlapAsked && s.State is SessionState.Idle or SessionState.Waiting) && Planning(s),
            _ => true, // a fixer works on the PR
        };
        var holding = rows.Where(Holds).ToArray();
        if (starts.Count == 0 && holding.Length == 0)
        {
            return (wants ? AdmissionPhase.Ready : AdmissionPhase.Held, false);
        }
        var byPlannerOnly = starts.All(r => r == AdmissionRole.Planner) && holding.All(s => s.Role == SessionRole.Planner)
            && legs?.Any(l => l.State == LegState.Flying && l.Wait is null) != true;
        return (AdmissionPhase.Flying, byPlannerOnly);
    }
}
