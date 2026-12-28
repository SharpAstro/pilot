using Pilot.Contracts;

namespace Pilot.Node.Flights;

public sealed partial class PrReviews
{
    /// <summary>
    /// A hand-made PR that was reviewed and passed and whose checks are green is landed like a flight's PR
    /// through <see cref="LegCommander.LandPrAsync"/>, by the repo's merge method (PIL716, tianwen #1988 sat approved and green
    /// with nobody to merge it). Called by <see cref="QueueWhenGreenAsync"/> once it has found the PR open, not a draft, at the head
    /// the review read, with green checks, in a repo the node may merge: the gates that decide whether to land are its, so a head that
    /// moved, changes asked, failing or pending checks and a draft never get here. A flight's PR is the flight's own path and is
    /// left to it. Returns false when it did nothing (a flight's PR): the caller raises its Merge card as before.
    /// Shows the outcome by the landing table: merged, queued or armed is a Handled line, a retry nothing (the next sweep asks again),
    /// a refusal one For-you card holding GitHub's whole text, and the review's note so it is not tried again at this head.
    /// </summary>
    private async Task<bool> LandPassedHandPrAsync(PrReviewRow review, PullRequest read, CancellationToken cancellationToken)
    {
        if (FlightOwns(review))
        {
            return false;
        }
        var subject = Verbs.PrTarget(review.Repo, review.Number);
        var at = CommitRefs.Short(review.Head);
        var outcome = await LegCommander.LandPrAsync(github, review.ClonePath, review.Number, review.Head, Models.MergeMethod, cancellationToken);
        switch (outcome.Kind)
        {
            case LandKind.RetryLater:
                // GitHub did not answer: no note and no card, so the next sweep asks again.
                return true;
            case LandKind.Merged or LandKind.Queued or LandKind.Armed:
                var queuedAt = time.GetUtcNow();
                state.UpdatePrReview(review, row => row with { QueuedAt = queuedAt });
                if (outcome.Kind == LandKind.Merged)
                {
                    state.ForgetPullRequest(review.Repo, review.Number);
                }
                var title = outcome.Kind switch
                {
                    LandKind.Queued => $"Queued {review.Repo}#{review.Number} in {read.Base}'s merge queue at {at}",
                    LandKind.Armed => $"Armed the merge of {review.Repo}#{review.Number} at {at}",
                    _ => $"Merged {review.Repo}#{review.Number} by {outcome.Method} at {at}",
                };
                state.RaiseCard(CardBin.Handled, QueuedKind, subject, title, $"Reviewed {review.Verdict}, checks green.", link: review.Url);
                if (outcome.Kind == LandKind.Merged)
                {
                    // Merged by the node itself: the review is over, card or no card (pilot #1711).
                    await EndGonePrAsync(review, "merged", cancellationToken);
                }
                return true;
            case LandKind.Refused when outcome.Answer == MergeAnswerKind.RateLimited:
                SayPaused(review, outcome.ResetAt, merging: true);
                return true;
            default:
                if (WaitOnRefusal(review, read.Base, outcome))
                {
                    return true;
                }
                var said = outcome.Said ?? "GitHub refused";
                state.UpdatePrReview(review, row => row with { QueueNote = $"GitHub refused to merge it: {said}" });
                state.CloseHeldCards(subject, QueueRefusedKind);
                state.RaiseCard(CardBin.ForYou, QueueRefusedKind, subject, $"GitHub refused to merge {review.Repo}#{review.Number} by the node: {LegCommander.OneLine(said)}", said,
                    [new CardChoice { Label = $"Merge {review.Repo}#{review.Number} once more", Note = $"at {at}", Verb = Verbs.Merge, Target = subject, Args = [review.Head] }], link: review.Url);
                return true;
        }
    }

    // Pilot #1464: a merge or a read that waits for GitHub's rate limit is said with its reset, never as a refusal. The review's note and one
    // Handled line per PR and reset say it; the next sweep after the reset asks again (the note is not a stop: nothing reads it as a decision).
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> _pausedUntil = new(StringComparer.Ordinal);

    private const string PausedNotePrefix = "it waits for GitHub's rate limit";

    /// <summary>True for a review with no note, or one whose note says it waits for GitHub's limit and whose reset has passed (or is not known, after a restart).</summary>
    private bool PausedReady(PrReviewRow review) =>
        review.QueueNote is null
        || review.QueueNote.StartsWith(PausedNotePrefix, StringComparison.Ordinal)
        && (!_pausedUntil.TryGetValue(Verbs.PrTarget(review.Repo, review.Number), out var until) || until <= time.GetUtcNow())
        || WaitLookDue(review);

    /// <summary>
    /// Says a wait for GitHub's limit. <paramref name="merging"/> is true only from the merge path, where the checks were read and passed, and the line
    /// then says "reviewed and green"; from the PR read nothing is known of the PR, so it says only that the read waited and is asked again.
    /// </summary>
    private void SayPaused(PrReviewRow review, DateTimeOffset? resetAt, bool merging)
    {
        var now = time.GetUtcNow();
        var until = resetAt is { } r && r > now ? r : NodeTraffic.Shared.GhBudget.HeldUntil() is { } held && held > now ? held : (DateTimeOffset?)null;
        var when = until is { } u ? $"at {u.UtcDateTime.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture)}Z" : "in a few minutes";
        var note = merging ? $"{PausedNotePrefix}, and the node merges it after the reset {when}" : $"{PausedNotePrefix}, and the node reads it again after the reset {when}";
        state.UpdatePrReview(review, row => row with { QueueNote = note });
        _pausedUntil[Verbs.PrTarget(review.Repo, review.Number)] = until ?? now + GhBudget.UnknownReset;
        var subject = Verbs.PrTarget(review.Repo, review.Number);
        state.RaiseCard(CardBin.Handled, QueuedKind, subject, merging ? $"{review.Repo}#{review.Number} merges after GitHub's limit resets {when}" : $"{review.Repo}#{review.Number} is read again after GitHub's limit resets {when}",
            merging ? "Reviewed and green; GitHub refuses the node's calls until then, so nothing was refused of the PR itself."
                : "GitHub refuses the node's reads until then, so the PR's state is not known yet; the node looks again after the reset.",
            link: review.Url, cause: $"rate-limit {review.Head} {when} {merging}");
    }
}
