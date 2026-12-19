using Pilot.Contracts;

namespace Pilot.Node.Flights;

public sealed partial class PrReviews
{
    /// <summary>
    /// Ends quietly a fixer that left nothing behind when a review is already running at the PR's head, and says whether it did. One asked
    /// while the fixer worked (tianwen#2607, 2026-12-01: the fixer pushed ad3eec145 at 06:28 and a review-pr at 06:29 began a round there)
    /// moves the row's head to the push, so the head read unmoved and 'ended without a push' was carded, its Fix it a second fixer on
    /// findings already made (the node presses that one itself while the fix loop is not held by the rule of #1371). The running review answers for the fixer's work,
    /// and its verdict decides what comes next.
    /// </summary>
    private async Task<bool> EndedUnderARunningReviewAsync(PrRef pr, PrReviewRow review, string subject, CancellationToken cancellationToken)
    {
        // Only a push explains the running review: the head the last completed round read must differ from the head now running. A fixer that
        // stopped with nothing pushed, under a review asked at the unchanged head, answers for no work of its own, so it keeps its resume and card.
        if (review.State != PrReviewState.Reviewing
            || review.Rounds is not [.., { Head: { } lastRead }]
            || string.Equals(lastRead, review.Head, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (await EndFixerAsync(review, cancellationToken))
        {
            state.RaiseCard(CardBin.Handled, FixerFinishedKind, subject, $"{pr}: {review.Fixer} was ended under a running review",
                $"A review of {pr} at {CommitRefs.Short(review.Head)} is running, so it answers for the fixer's work; nothing was left uncommitted or unpushed.");
        }
        return true;
    }
}
