using Pilot.Contracts;

namespace Pilot.Node.Flights;

public sealed partial class PrReviews
{
    /// <summary>
    /// True when the OPEN PR sits in the merge queue, which takes no push to its branch (GH006). Null or a failed read counts as not queued, so a repo
    /// with no queue behaves as before. Asked only on the fixer paths, after the PR was read OPEN.
    /// </summary>
    private async Task<bool> IsQueuedAsync(PrReviewRow review, CancellationToken cancellationToken)
    {
        try
        {
            return await github.MergeQueueAsync(TrackedClone(PrRef.Parse($"{review.Repo}#{review.Number}")!) ?? review.ClonePath, review.Number, cancellationToken) is { State: "OPEN", Queued: true };
        }
        catch (FlightException)
        {
            return false;
        }
    }

    /// <summary>The words of a push or a start refused because the PR is in the merge queue.</summary>
    private static string QueuedWhy(PrRef pr) =>
        $"{pr} is in the merge queue and GitHub takes no push to it until it lands or leaves the queue";

    /// <summary>True when git's refusal of a push is GitHub's protected-branch refusal (GH006), which a PR in the merge queue gets.</summary>
    private static bool IsQueueRefusal(string why) =>
        why.Contains("GH006", StringComparison.Ordinal) || why.Contains("Protected branch update failed", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// An ended or idle fixer of a queued PR: ended with its worktree kept (as the left-work path does), and one Handled line, once per PR and fixer job,
    /// naming the commits it left and where they go. No resume, no pr-fix-ended card, no Push its commits.
    /// </summary>
    private async Task EndQueuedFixerAsync(PrRef pr, PrReviewRow review, PullRequest read, string subject, string? left, CancellationToken cancellationToken)
    {
        if (!await EndFixerAsync(review, cancellationToken, read.Head))
        {
            return;
        }
        // Nothing left: nothing waits, so there is nothing to say.
        if (left is null)
        {
            return;
        }
        var job = review.FixerJob ?? review.Fixer ?? "fixer";
        var what = $"it left {left}";
        var mark = $"{FixQueuedKind}:{job}";
        if (Of(pr) is { } latest && !latest.Raised.Contains(mark))
        {
            state.PutPrReview(latest with { Raised = [.. latest.Raised, mark] });
            state.RaiseCard(CardBin.Handled, FixQueuedKind, subject, $"{pr} is in the merge queue: {review.Fixer} ended and its work waits",
                $"{QueuedWhy(pr)}, so nothing was pushed and the fixer was not resumed: {what}. Those commits stay in {review.FixWorktree}, and go to a follow-up PR once {pr} lands; if it leaves the queue first, the usual path (resume, Push its commits) applies again.",
                link: review.Url, summary: $"Nothing to do: {pr} is queued, and its fixer's work ({what}) goes to a follow-up PR once it lands.");
        }
    }
}
