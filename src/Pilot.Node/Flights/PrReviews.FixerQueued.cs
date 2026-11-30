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

    /// <summary>
    /// One fresh read of the PR just before a pr-fix-ended card for a fixer that left commits. When it now reads MERGED the merged path runs (the follow-up
    /// once per worktree, the cards of a push or a second fixer closed, the fixer ended) and this returns true; a failed read is no merge (pilot #1488).
    /// </summary>
    private async Task<bool> TakeMergedPathAsync(PrRef pr, PrReviewRow review, CancellationToken cancellationToken)
    {
        PullRequest again;
        try
        {
            again = await github.PullRequestOfAsync(review.Repo, review.Number, cancellationToken);
        }
        catch (FlightException)
        {
            return false;
        }
        if (!string.Equals(again.State, "MERGED", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (review.FixWorktree is not null && _followedUp.TryAdd($"{review.Repo}#{review.Number}:{review.FixWorktree}", 0))
        {
            await FollowUpAsync(pr, review, again, cancellationToken);
        }
        state.CloseCardsAbout(Verbs.PrTarget(review.Repo, review.Number), $"{review.Repo}#{review.Number} is merged", FixEndedKind, FixerWorkHeldKind);
        await EndFixerAsync(review, cancellationToken);
        return true;
    }

    /// <summary>The words of a push or a start refused because the PR is in the merge queue.</summary>
    private static string QueuedWhy(PrRef pr) =>
        $"{pr} is in the merge queue and GitHub takes no push to it until it lands or leaves the queue";

    /// <summary>
    /// True when git's refusal of a push is GitHub's protected-branch refusal (GH006), which a PR in the merge queue gets. A ruleset or protection on the
    /// head branch gives the same text, so a caller confirms the queue with <see cref="IsQueuedAsync"/> before it calls the refusal the queue's.
    /// </summary>
    private static bool IsQueueRefusal(string why) =>
        why.Contains("GH006", StringComparison.Ordinal) || why.Contains("Protected branch update failed", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// An ended or idle fixer of a queued PR: ended with its worktree kept (as the left-work path does), and one Handled line, once per PR and fixer job,
    /// naming the commits it left and where they go. No resume, no pr-fix-ended card, no Push its commits.
    /// </summary>
    private async Task EndQueuedFixerAsync(PrRef pr, PrReviewRow review, PullRequest read, string subject, string? left, bool committedOnly, bool withCommits, CancellationToken cancellationToken)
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
        // Uncommitted files (or a folder git could not read) are no commit a follow-up PR can carry, and the worktree is removed once the PR lands: the
        // person is rung, naming the files and the folder, and no follow-up PR is promised for them. Commits beside the files do go to the follow-up.
        if (!committedOnly)
        {
            var carried = withCommits
                ? "Its commits go to a follow-up PR once the PR lands, but the files that are not committed do not"
                : "No follow-up PR carries it, since nothing of it is committed";
            RaiseOnce(pr, review, CardBin.ForYou, FixerWorkHeldKind, subject, $"{pr} is in the merge queue: {review.Fixer} left work that is not committed",
                $"{QueuedWhy(pr)}, and {review.Fixer} ended leaving work that is not all committed: {left}. {carried}. The folder {review.FixWorktree} is removed when {pr} lands, so commit that work from there first, or remove the folder once its work is safe.",
                [], summary: $"Commit or remove the uncommitted work in {review.FixWorktree} before {pr} lands: {left}.");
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
