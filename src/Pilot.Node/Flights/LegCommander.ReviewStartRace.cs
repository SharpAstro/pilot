using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>What a review start does when the flight moved while it was out (pilot #1410, #1408), and a reviewer that could not start.</summary>
public sealed partial class LegCommander
{
    /// <summary>The Handled line a review start leaves when it was dropped because the flight changed meanwhile (retried), or answered legs planned meanwhile.</summary>
    public const string ReviewStartRetriedKind = "review-start-retried";

    /// <summary>
    /// Open legs that are only review-notes legs still Planned: planned while the start was out, off the old head's notes (StartReview
    /// refuses a flight with legs not done), so the fresh review answers them and they do not fail the start.
    /// </summary>
    private bool OnlyPlannedNotesLegs(string code, List<string> open) =>
        open.All(name => name.StartsWith(ReviewNotesLeg, StringComparison.Ordinal) && state.Legs(code).FirstOrDefault(l => l.Name == name) is { State: LegState.Planned });

    /// <summary>
    /// A race, not a launcher failure: the earlier review row stays, what the replaced reviewer held is let go, and the next look
    /// (ReviewUnreadHeadAsync, or Due) starts the reviewer again once the change has settled. Returns the start's refusal.
    /// </summary>
    private string RaceDropped(FlightRow flight, string reviewer, string subject, ReviewerReplacement? replacement, string? before)
    {
        NoReplacementComes(replacement);
        // A row still Reviewing for the reviewer the start stopped has no reviewer left: clearing it lets the next look start one.
        // A landed flight's row is left as it was.
        if (state.Flights().FirstOrDefault(f => f.Code == flight.Code) is { State: not FlightState.Landed, Review: { State: ReviewState.Reviewing } row } cur && row.ReviewerJob == before)
        {
            state.PutFlight(cur with { Review = null });
        }
        state.RaiseCard(CardBin.Handled, ReviewStartRetriedKind, subject, $"{flight.Code}'s review start is retried",
            $"{flight.Code} changed while {reviewer} was being started, so that start was dropped; the earlier review stays as it was and the reviewer is started again once the change settles");
        return $"{flight.Code} changed while {reviewer} was being started";
    }

    /// <summary>The notes legs planned off the old head go as the node (after the hold's end), the fresh review answering their notes.</summary>
    private void RemoveNotesLegsAnswered(FlightRow flight, string reviewer, string subject, List<string> open, string? reviewedHead)
    {
        if (open.Count == 0)
        {
            return;
        }
        var head = CommitRefs.Short(reviewedHead ?? "the plane's head");
        foreach (var notesLeg in open)
        {
            Remove(new CommandRequest { Verb = Verbs.RemoveLeg, Target = Verbs.LegTarget(flight.Code, notesLeg), Who = "node", Args = [$"the fresh review of {head} answers its notes"] });
        }
        state.RaiseCard(CardBin.Handled, ReviewStartRetriedKind, subject, $"{flight.Code}'s review answers the notes of {string.Join(", ", open)}",
            $"{reviewer} reads {head}, which holds the fixes of those notes, so the leg planned meanwhile was removed");
    }

    /// <summary>A reviewer that could not start costs the flight its review, not its merge: the card says so and the controller decides.</summary>
    private void ReviewNotStarted(string code, string why)
    {
        var row = FlightOf(Verbs.FlightTarget(code));
        state.PutFlight(row with { Review = new ReviewRow { State = ReviewState.Changes, Reviewer = ReviewerName(row), Report = why, StartedAt = time.GetUtcNow(), FinishedAt = time.GetUtcNow() } });
        RaiseReviewChanges(FlightOf(Verbs.FlightTarget(code)), why, SendBackReason.ReviewNotStarted);
    }
}
