using System.Collections.Concurrent;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

public sealed partial class PrReviews
{
    /// <summary>The card said once when a passed hand PR has waited <see cref="WaitEscalateAfter"/> at the same head for something GitHub has not given (pilot #1776).</summary>
    public const string WaitKind = "pr-review-wait";

    /// <summary>How long a passed hand PR waits at one head (a conflict, a check that does not report, a base that moved) before the person is told.</summary>
    public static readonly TimeSpan WaitEscalateAfter = TimeSpan.FromHours(6);

    // When each waiting PR was last looked at by the sweep, by its target. In memory: after a restart the first sweep looks at once.
    private readonly ConcurrentDictionary<string, DateTimeOffset> _waitLooks = new(StringComparer.OrdinalIgnoreCase);

    private const string WaitsForWords = ": waits for ";

    private static string PushTakingIn(string baseName) => $"a push that takes {baseName} in";

    /// <summary>
    /// The wait an answer of GitHub's comes to, or null for one that is no wait (it keeps today's note and card). Sorted by the answer's kind, never by GitHub's text.
    /// </summary>
    private static string? WaitFor(MergeAnswerKind? answer, string baseName) => answer switch
    {
        MergeAnswerKind.Conflicts or MergeAnswerKind.Behind => PushTakingIn(baseName),
        MergeAnswerKind.HeadMoved => "the review of its new head",
        MergeAnswerKind.CheckExpected => "its required check to report",
        _ => null,
    };

    /// <summary>Why a passed hand PR is held for its fixer or for the points its review left, and what moves it on: what a recheck says on the PR.</summary>
    internal sealed record QueueHold(string Why, string Next);

    /// <summary>
    /// A passed hand PR the sweep looks at: <see cref="DecideQueueAsync"/> decides, then the wait it leaves (if any) is kept in order, and
    /// the card of a wait gone six hours is raised once. A wait whose note another decision replaced, or whose PR was queued, ends.
    /// </summary>
    internal async Task<QueueHold?> QueueWhenGreenAsync(PrReviewRow review, CancellationToken cancellationToken, bool mayStart = false)
    {
        var held = await DecideQueueAsync(review, mayStart, cancellationToken);
        var pr = PrRef.Of(review.Repo, review.Number);
        if (Of(pr) is not { WaitingFor: { } waitingFor } after)
        {
            return held;
        }
        var subject = Verbs.PrTarget(review.Repo, review.Number);
        if (after.QueuedAt is not null)
        {
            state.UpdatePrReview(after, row => row with { WaitingFor = null, WaitingSince = null });
            state.CloseCardsAbout(subject, $"{review.Repo}#{review.Number} was queued", [WaitKind]);
            return held;
        }
        if (after.QueueNote is not { } note || !note.EndsWith(WaitsForWords + waitingFor, StringComparison.Ordinal))
        {
            // Another decision replaced the note: the wait is over.
            state.UpdatePrReview(after, row => row with { WaitingFor = null, WaitingSince = null });
            return held;
        }
        if (after.WaitingSince is { } since && time.GetUtcNow() - since >= WaitEscalateAfter)
        {
            var hours = (int)(time.GetUtcNow() - since).TotalHours;
            RaiseOnce(pr, after, CardBin.ForYou, WaitKind, subject, $"{review.Repo}#{review.Number} has waited {hours} h: {waitingFor}",
                $"Passed review at {CommitRefs.Short(review.Head)}, but it has waited since {since.UtcDateTime:yyyy-MM-dd HH:mm}Z: {note}.\n"
                + (waitingFor.StartsWith("a push that takes", StringComparison.Ordinal) ? "Merge the base into the branch and push; the node queues it once it is clean and green." : "Look at the PR on GitHub; the node queues it once GitHub takes it."),
                [new CardChoice { Label = $"Try queueing {review.Repo}#{review.Number} now", Note = $"at {CommitRefs.Short(review.Head)}", Verb = Verbs.Merge, Target = subject, Args = [review.Head] }]);
        }
        return held;
    }

    /// <summary>
    /// A PR GitHub reads as CONFLICTING waits for a push that takes its base in: a note and the wait, no call to merge and no card. True when it
    /// waits. A PR read MERGEABLE again drops a conflict wait and its note; UNKNOWN goes on as before.
    /// </summary>
    private bool NoteConflict(PrReviewRow review, PullRequest read)
    {
        if (string.Equals(read.Mergeable, "CONFLICTING", StringComparison.OrdinalIgnoreCase))
        {
            BeginWait(review, PushTakingIn(read.Base), $"it conflicts with {read.Base}");
            return true;
        }
        if (string.Equals(read.Mergeable, "MERGEABLE", StringComparison.OrdinalIgnoreCase) && review.WaitingFor is not null && review.QueueNote is { } note && note.StartsWith("it conflicts with ", StringComparison.Ordinal))
        {
            state.UpdatePrReview(review, row => row with { QueueNote = null, WaitingFor = null, WaitingSince = null });
        }
        return false;
    }

    /// <summary>
    /// The one place both refusal sites send GitHub's answer: Conflicts, Behind, HeadMoved and CheckExpected become a wait with its own note and no
    /// card (True); every other answer is left to the caller's note and card.
    /// </summary>
    private bool WaitOnRefusal(PrReviewRow review, string baseName, LandOutcome outcome)
    {
        if (WaitFor(outcome.Answer, baseName) is not { } what)
        {
            return false;
        }
        var said = outcome.Said is { Length: > 0 } words ? LegCommander.OneLine(words) : null;
        BeginWait(review, what, said is null ? "GitHub refused it" : $"GitHub refused it ({said})");
        return true;
    }

    // Sets the wait and its note. The wait's start is kept while it is the same wait; a new one starts now.
    private void BeginWait(PrReviewRow review, string what, string reason)
    {
        var current = Of(PrRef.Of(review.Repo, review.Number)) ?? review;
        var note = reason + WaitsForWords + what;
        var target = Verbs.PrTarget(review.Repo, review.Number);
        var since = current.WaitingFor == what && current.WaitingSince is { } kept ? kept : time.GetUtcNow();
        if (current.WaitingFor != what || current.WaitingSince is null)
        {
            _waitLooks.TryRemove(target, out _);
        }
        if (current.QueueNote != note || current.WaitingFor != what || current.WaitingSince != since)
        {
            state.UpdatePrReview(current, row => row with { QueueNote = note, WaitingFor = what, WaitingSince = since });
        }
    }

    /// <summary>True for a waiting review the sweep may look at again: its first look after the wait began, or after a restart, or one <see cref="QueueLookEvery"/> after the last.</summary>
    private bool WaitLookDue(PrReviewRow review) =>
        review.WaitingFor is not null
        && (!_waitLooks.TryGetValue(Verbs.PrTarget(review.Repo, review.Number), out var last) || time.GetUtcNow() - last >= QueueLookEvery);

    // The sweep looked at a review that was waiting already: the next look is QueueLookEvery away. A wait begun by this look is not stamped, so the next sweep looks.
    private void StampWaitLook(PrReviewRow review)
    {
        if (review.WaitingFor is not null)
        {
            _waitLooks[Verbs.PrTarget(review.Repo, review.Number)] = time.GetUtcNow();
        }
    }
}
