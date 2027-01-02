using System.Collections.Concurrent;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

public sealed partial class PrReviews
{
    /// <summary>The Handled line a passed hand PR leaves when its head moved by its base (or documentation) only and its pass was carried to the new head (pilot #1776).</summary>
    public const string HeadCarriedKind = "pr-review-head-carried";

    // The head each decided review was last reopened for, by its target: a listed head is asked about once, so a PR the watch lists at a head
    // GitHub's own read then denies costs one call, not one a sweep. In memory: after a restart each head is asked about once more.
    private readonly ConcurrentDictionary<string, string> _reopenAsked = new(StringComparer.OrdinalIgnoreCase);

    private const string MovedHeadWait = "the review of its new head";

    /// <summary>
    /// A passed hand PR whose head is not the reviewed one, or that goes into another base than it was reviewed against (GitHub's read confirmed
    /// it). A move by the base only (update branch, a merge of the base, documentation) carries a pass with no points left to make to the new head, as a flight's does, and
    /// so does a base where the PR brings the very files that were read; any other move starts the review of the new head, in a repo the node tracks. Never while a fixer is on the PR or waits for a slot (<see cref="TendFixerAsync"/> reviews its push), and
    /// a review with a question of design is never carried: its new head is reviewed afresh. A repo the node does not track keeps the note and
    /// starts nothing, and so does a PR from a fork, whose pass is carried nowhere: what its author pushes is the person's to read. Returns what
    /// <see cref="DecideQueueAsync"/> returns; <paramref name="mayStart"/> is false outside the sweep's lock.
    /// </summary>
    private async Task<QueueHold?> MovedHeadAsync(PrReviewRow review, PullRequest read, bool mayStart, CancellationToken cancellationToken)
    {
        var pr = PrRef.Of(review.Repo, review.Number);
        var target = Verbs.PrTarget(review.Repo, review.Number);
        var notNewer = SameBase(review, read) ? $"its head is newer than the review ({CommitRefs.Short(read.Head)} · reviewed {CommitRefs.Short(review.Head)})" : $"it {OtherBaseWords(review, read)}";
        if (FlightOwns(review))
        {
            // A flight's PR has its own review and its own re-pin (LegCommander).
            state.UpdatePrReview(review, row => row with { QueueNote = notNewer });
            return null;
        }
        if (read.Fork)
        {
            state.UpdatePrReview(review, row => row with { QueueNote = notNewer });
            return null;
        }
        // The fixer's push is reviewed by TendFixerAsync: no carry and no start here, and no note, so a later sweep looks again.
        // So is the push of one saved for a reboot and due again (StartSavedFixersAsync).
        if (review.Fixer is not null || review.FixerDue == true || _queued.ContainsKey(target))
        {
            return null;
        }
        // A pass with points a fixer is still to make goes to no other head: that head is read instead, and its review says what is left (pilot #2022).
        if (!review.Findings.Any(IsDesign) && !await PointsToMakeAsync(review, cancellationToken) && await DescribeMovedAsync(review, read, cancellationToken) is { Repinnable: true } words && words.Relation != HeadRelation.Unknown)
        {
            return await DecideQueueAsync(await CarryPassAsync(review, read, words, cancellationToken), mayStart, cancellationToken);
        }
        if (TrackedClone(pr) is null)
        {
            // The person asked for one review of a PR on a repo the node does not track: it posts nothing more there unasked.
            state.UpdatePrReview(review, row => row with { QueueNote = notNewer });
            return null;
        }
        if (!mayStart)
        {
            // Outside the sweep (a recheck): the sweep after it starts the review.
            return null;
        }
        try
        {
            await StartAsync(pr, cancellationToken);
        }
        catch (FlightException ex)
        {
            // Tried again by the sweep while it waits, and told to the person once after WaitEscalateAfter (leg 1's wait).
            BeginWait(review, MovedHeadWait, $"its new head {CommitRefs.Short(read.Head)} has no review: it did not start ({LegCommander.OneLine(ex.Message)})");
        }
        return null;
    }

    /// <summary>Whether the PR goes into the base its review read it against; true where either is not known.</summary>
    private static bool SameBase(PrReviewRow review, PullRequest read) =>
        read.Base.Length == 0 || review.Base.Length == 0 || string.Equals(read.Base, review.Base, StringComparison.Ordinal);

    private static string OtherBaseWords(PrReviewRow review, PullRequest read) => $"goes into {read.Base} now, and its review read it against {review.Base}";

    /// <summary>The new head in words against the reviewed one, from the PR's clone with both fetched; null when the clone, or GitHub of the base, cannot say.</summary>
    private async Task<HeadWords?> DescribeMovedAsync(PrReviewRow review, PullRequest read, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(review.ClonePath))
        {
            return null;
        }
        await git.RunAsync(["fetch", "--quiet", "origin", $"pull/{review.Number}/head"], review.ClonePath, cancellationToken);
        await git.RunAsync(["fetch", "--quiet", "origin", read.Base], review.ClonePath, cancellationToken);
        if (await BaseTip.AskAsync(git, github, review.ClonePath, read.Base, cancellationToken) is not { } tip)
        {
            return null;
        }
        if (!SameBase(review, read))
        {
            // Into another base the PR brings what lies between the two as well. Only where it brings the very files that were read is it the same;
            // that is so when the old base went into the new one and the PR's branch was brought up to date with it. The old base may be gone: its last fetch stands.
            await git.RunAsync(["fetch", "--quiet", "origin", review.Base], review.ClonePath, cancellationToken);
            return await TreeDiff.OwnAsync(git, review.ClonePath, $"origin/{review.Base}", review.Head, cancellationToken) is { } was
                && await TreeDiff.OwnAsync(git, review.ClonePath, tip, read.Head, cancellationToken) is { } now && was.SequenceEqual(now)
                ? new HeadWords(HeadRelation.UpToDateWithBase, $"goes into {read.Base} now and brings the same files there", $"{CommitRefs.Short(read.Head)} · reviewed {CommitRefs.Short(review.Head)}", true)
                : null;
        }
        return await HeadWords.DescribeAsync(git, review.ClonePath, read.Base, tip, review.Head, read.Head, cancellationToken);
    }

    /// <summary>
    /// The pass of <paramref name="review"/> moves to the PR's new head: the row's head, its note and wait cleared, the 6 h card allowed to ring for the
    /// new head, the status set there saying it was carried and from which commit, the old head's cards closed (their choices name it), one Handled line.
    /// </summary>
    private async Task<PrReviewRow> CarryPassAsync(PrReviewRow review, PullRequest read, HeadWords words, CancellationToken cancellationToken)
    {
        var subject = Verbs.PrTarget(review.Repo, review.Number);
        var was = CommitRefs.Short(review.Head);
        var now = CommitRefs.Short(read.Head);
        var carried = state.UpdatePrReview(review, row => row with
        {
            Head = read.Head,
            Base = read.Base.Length > 0 ? read.Base : row.Base,
            QueueNote = null,
            WaitingFor = null,
            WaitingSince = null,
            Raised = [.. row.Raised.Where(k => k != WaitKind)],
        }) ?? review with { Head = read.Head, Base = read.Base.Length > 0 ? read.Base : review.Base, QueueNote = null, WaitingFor = null, WaitingSince = null };
        _waitLooks.TryRemove(subject, out _);
        state.CloseCardsThatWentThrough(subject, $"the head moved to {now}; the pass of {was} was carried to it", MergeKind, QueueRefusedKind, WaitKind);
        var (status, _) = StatusOf(carried);
        var kind = carried.Verdict == "approve" ? "approved" : "commented";
        await SetStatusAsync(carried, status, Clip($"{kind} at {was}, carried to {now} ({words.Words})"), carried.Url, cancellationToken);
        state.RaiseCard(CardBin.Handled, HeadCarriedKind, subject, $"{review.Repo}#{review.Number}: the pass of {was} was carried to {now}",
            $"The head moved: {words.Text}. The review's pass stands at the new head, so no new review started.", link: review.Url);
        return carried;
    }

    /// <summary>
    /// A review whose note is final at its head (its checks fail, a refusal, the old 'newer than the review' note) is looked at again once the PR watch lists
    /// the PR open at another head, in a repo the node tracks. The watch may be behind the review, so <see cref="QueueWhenGreenAsync"/> reads GitHub itself and
    /// acts only when it confirms the move; each listed head is asked about once. No GitHub call while nothing moved.
    /// </summary>
    private async Task ReopenMovedAsync(CancellationToken cancellationToken)
    {
        if (state.PullRequests() is not { } listed)
        {
            return;
        }
        await ReviewPushedAfterChangesAsync(listed, cancellationToken);
        foreach (var review in state.PrReviews().Where(r => r is { Verdict: "approve" or "comment", QueuedAt: null, State: not PrReviewState.Reviewing, QueueNote: not null, WaitingFor: null }).ToArray())
        {
            var target = Verbs.PrTarget(review.Repo, review.Number);
            var seen = listed.PullRequests.FirstOrDefault(p => p.Number == review.Number && string.Equals(p.Repo, review.Repo, StringComparison.OrdinalIgnoreCase));
            if (seen?.HeadSha is not { Length: > 0 } head
                || string.Equals(head, review.Head, StringComparison.OrdinalIgnoreCase)
                || PausedReady(review)
                || PrRef.Parse(target) is not { } pr || TrackedClone(pr) is null || FlightOwns(review)
                || _reopenAsked.TryGetValue(target, out var asked) && string.Equals(asked, head, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            _reopenAsked[target] = head;
            // The watch may be behind the review: GitHub's own read decides whether the head moved, and until it says so the note stands.
            try
            {
                if (string.Equals((await github.PullRequestOfAsync(review.Repo, review.Number, cancellationToken)).Head, review.Head, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
            }
            catch (FlightException)
            {
                continue;
            }
            var again = state.UpdatePrReview(review, row => row with { QueueNote = null }) ?? review with { QueueNote = null };
            await QueueWhenGreenAsync(again, cancellationToken, mayStart: true);
        }
    }
}
