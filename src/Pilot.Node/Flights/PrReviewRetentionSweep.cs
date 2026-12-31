using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// Takes closed PR reviews out of the live state (#2280), on the same <see cref="NodeSettings.ForgetEndedAfterKey"/> setting as jobs and cards: each review closed longer ago
/// than the setting leaves through one journaled <see cref="PrReviewsRemovedEvent"/> per batch (<see cref="RetentionSweep"/>), its row with all its rounds on disk before the
/// event (<see cref="PrReviewRecords"/>). A closed review is not a closed PR: <see cref="NodeState.DroppablePrReviews"/> says which ones something may still act on, and one
/// whose review or fix folder is still there stays as well, since the node still has that folder to see to.
/// </summary>
public sealed class PrReviewRetentionSweep(NodeState state, TimeProvider time) : RetentionSweep(time, "PR review", TimeSpan.FromSeconds(105))
{
    protected override async Task<int> SweepAsync(DateTimeOffset now, TimeSpan after, CancellationToken cancellationToken)
    {
        var cutoff = now - after;
        var due = state.DroppablePrReviews(cutoff).Where(r => !HasFolder(r)).ToList();
        return await RemoveInBatchesAsync(due, reviews => state.RemovePrReviews(reviews, cutoff), cancellationToken);
    }

    private static bool HasFolder(PrReviewRow review) =>
        Directory.Exists(review.Worktree) || Directory.Exists(review.FixWorktree) || Directory.Exists(PrReviews.OwnFixWorktreeOf(review));
}
