using System.Collections.Concurrent;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

public sealed partial class PrReviews
{
    /// <summary>The card of a reviewed hand PR the node queued that GitHub's merge queue let go unmerged (pilot #1565).</summary>
    public const string QueueDroppedKind = "pr-review-queue-dropped";

    /// <summary>How long after the node queued a reviewed PR its queue is watched for a drop: a queue run is minutes, a long one an hour or two.</summary>
    public static readonly TimeSpan QueueWatchedFor = TimeSpan.FromHours(24);

    /// <summary>How often one queued PR's queue state is read: GraphQL each time, and the sweep runs more often than a queue moves.</summary>
    public static readonly TimeSpan QueueLookEvery = TimeSpan.FromMinutes(3);

    // When each queued PR's queue state was last read, by its target.
    private readonly ConcurrentDictionary<string, DateTimeOffset> _queueLooks = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// A hand PR the node queued for a review's verdict, then let go by GitHub's merge queue unmerged, is seen (pilot #1565: #1562 sat open, green
    /// and unqueued after its merge group failed on a test it does not touch, and nothing on the node noticed). A flight's PR is PrChecks'.
    /// On failed checks the failure is looked into as a flight's queue drop is: a first failure in a test the PR does not touch queues it again
    /// once at that head. A conflict, the same failure after that, or one that cannot be told raises one For-you card naming the reason, with
    /// Merge and Dismiss. Read only while the PR watch lists the PR open, at most every <see cref="QueueLookEvery"/>, and never again for a drop
    /// already acted on until the PR is queued again.
    /// </summary>
    private async Task WatchQueuedHandPrsAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var open = state.PullRequests() is { } listed ? listed.PullRequests.Select(p => $"{p.Repo}#{p.Number}").ToHashSet(StringComparer.OrdinalIgnoreCase) : null;
        foreach (var review in state.PrReviews().Where(r => r is { Verdict: "approve" or "comment", QueuedAt: { } at } && now - at < QueueWatchedFor).ToArray())
        {
            if (FlightOwns(review))
            {
                continue;
            }
            var target = Verbs.PrTarget(review.Repo, review.Number);
            // Merged or closed by the PR watch's read: nothing to watch. A watch that has not read yet leaves it to the queue's own read.
            if (open is not null && !open.Contains($"{review.Repo}#{review.Number}"))
            {
                continue;
            }
            // A drop acted on (a card, or a requeue that moved QueuedAt past it) is not read again until the PR is queued again.
            if (state.Cards().Any(c => c.Kind == QueueDroppedKind && c.Subject == target && c.At >= review.QueuedAt))
            {
                continue;
            }
            if (_queueLooks.TryGetValue(target, out var looked) && now - looked < QueueLookEvery)
            {
                continue;
            }
            _queueLooks[target] = now;
            MergeQueueState? queue;
            try
            {
                queue = await github.MergeQueueOrLimitAsync(review.ClonePath, review.Number, cancellationToken);
            }
            catch (RateLimitedException)
            {
                return;
            }
            catch (FlightException)
            {
                continue;
            }
            // Still queued, merged, closed, a removal from before this queueing, or one at an older head: nothing to do.
            if (queue is not { State: "OPEN", Queued: false, RemovedAt: { } removedAt } || removedAt < review.QueuedAt
                || string.Equals(queue.RemovedReason, "merged", StringComparison.OrdinalIgnoreCase)
                || !string.Equals(queue.Head, review.Head, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            await OnQueueDropAsync(review, queue, removedAt, cancellationToken);
        }
    }

    private async Task OnQueueDropAsync(PrReviewRow review, MergeQueueState queue, DateTimeOffset removedAt, CancellationToken cancellationToken)
    {
        var target = Verbs.PrTarget(review.Repo, review.Number);
        var name = $"{review.Repo}#{review.Number}";
        // GitHub's reason is an enum (FAILED_CHECKS, MERGE_CONFLICT): said in words.
        var why = queue.RemovedReason is { Length: > 0 } reason ? reason.Replace('_', ' ').ToLowerInvariant() : "no reason given";
        var conflict = why.Contains("conflict", StringComparison.OrdinalIgnoreCase);
        if (!conflict && Alerts is { } alerts)
        {
            var site = new FailureSite(review.Repo, review.ClonePath, review.Number, null, review.Head, FailureWhere.Queue, review.Url);
            var decision = await alerts.LookAtRunAsync(site, mergeGroup: true, cancellationToken, removedAt);
            // A retry's result not read yet: looked at again on a later sweep.
            if (decision.Answer == FailureAnswer.Retrying)
            {
                _queueLooks.TryRemove(target, out _);
                return;
            }
            if (decision is { Answer: FailureAnswer.Retry, Finding: { } finding })
            {
                var outcome = await alerts.RequeueAsync(review.ClonePath, review.Number, review.Head, cancellationToken);
                if (outcome.Kind == LandKind.RetryLater)
                {
                    _queueLooks.TryRemove(target, out _);
                    return;
                }
                alerts.MarkRetried(site, finding);
                if (outcome.Done)
                {
                    var queuedAt = time.GetUtcNow();
                    state.UpdatePrReview(review, row => row with { QueuedAt = queuedAt, QueueNote = null });
                    alerts.SayRetried(site, finding, outcome.Kind == LandKind.Merged ? $"merged at {CommitRefs.Short(review.Head)}" : $"queued again at {CommitRefs.Short(review.Head)}");
                    return;
                }
            }
        }
        if (conflict)
        {
            // A conflict is a conflict wait of leg 1, fixed the same way (pilot #1776): out of the queue, in the wait, and the node takes the base in
            // for the controller's own PR. No card rings at once; one rings after 6 h if nothing resolved it.
            var waiting = state.UpdatePrReview(review, row => row with { QueuedAt = null }) ?? review with { QueuedAt = null };
            BeginWait(waiting, PushTakingIn(review.Base), $"GitHub's merge queue let it go: {why}");
            try
            {
                var read = await github.PullRequestOfAsync(review.Repo, review.Number, cancellationToken);
                await TakeBaseInAsync(Of(PrRef.Of(review.Repo, review.Number)) ?? waiting, read, cancellationToken);
            }
            catch (FlightException ex)
            {
                await Error.WriteLineAsync($"pr reviews: {name} left the merge queue on a conflict and could not be read: {ex.Message}");
            }
            return;
        }
        state.UpdatePrReview(review, row => row with { QueueNote = $"GitHub's merge queue let it go: {why}" });
        state.CloseHeldCards(target, QueueDroppedKind);
        state.RaiseCard(CardBin.ForYou, QueueDroppedKind, target, $"{name} left the merge queue unmerged: {LegCommander.OneLine(why)}",
            $"The node queued {name} at {CommitRefs.Short(review.Head)} for its review's verdict ({review.Verdict}), and GitHub took it out of the queue ({why})."
            + " The PR page says which check failed in the merge group.",
            [
                new CardChoice { Label = $"Queue {name} again", Note = $"at {CommitRefs.Short(review.Head)}", Verb = Verbs.Merge, Target = target, Args = [review.Head] },
                new CardChoice { Label = "Leave it unqueued", Verb = Verbs.Dismiss, Target = "" },
            ],
            link: review.Url,
            summary: $"GitHub took it out of the merge queue: {LegCommander.OneLine(why)}. Once that is dealt with, queue it again.",
            cause: $"{QueueDroppedKind}:{name}:{removedAt:O}");
    }
}
