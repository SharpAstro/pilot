using Pilot.Contracts;

namespace Pilot.Node.Flights;

public sealed partial class PrReviews
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _heldPointsLogged = new(StringComparer.Ordinal);

    /// <summary>
    /// What a PR no flight owns leaves behind, acted on before the node queues or merges it (pilot #1107, #1226), by the routes a flight's merge takes
    /// (<see cref="DeferredRoutes"/>): a node's-own point is made on the PR's body; a point deferred to another repo gets an issue there labelled
    /// <c>framework</c>; an owner's decision becomes a card. The rest (larger than the flight, every point with no reason, or answered left in a
    /// re-review, and the last passed round's not-blocking notes nobody made, pilot #1148) is made on the PR itself, never filed as a follow-up issue:
    /// a fixer is started on them while the PR is the owner's and its fix loop is not held, and the merge waits for its push to be reviewed afresh. Each
    /// point gets one fixer round: its key is recorded in <see cref="PrReviewRow.FollowUpPoints"/> when a fixer started on a passing review pushes (TendFixerAsync),
    /// so a point the fixer answered deferred does not start another; the points it deferred go on the PR as one comment before the merge. A fixer that ends without a push records nothing, and the points stay to be made. Past its fix rounds, or on another author's PR (which the node does not fix unasked), the points go on the PR
    /// as one comment and it goes on. This method files no issue for them.
    /// Returns the row as it stands, or null when the PR must not go on yet: an earlier point is still not addressed, a fixer was started or is making the
    /// points, none could start (a card says so), or the comment or a route failed (said in the log; a later sweep tries again).
    /// </summary>
    private async Task<PrReviewRow?> EnsureFollowUpAsync(PrReviewRow review, CancellationToken cancellationToken)
    {
        var standing = ReviewFollowUp.Read(review.Rounds);
        if (standing.NotAddressed.Count > 0)
        {
            await Error.WriteLineAsync($"pr reviews: {review.Repo}#{review.Number} has earlier review points still not addressed ({string.Join(", ", standing.NotAddressed)}), so it is not queued");
            return null;
        }
        var subject = $"{review.Repo}#{review.Number}";
        var ctx = new DeferredRoutes.Context(github, review.ClonePath, subject, review.Number, repos, planes);
        var keys = Array.Empty<string>();
        try
        {
            await DeferredRoutes.MakeNodesOwnAsync(ctx, ReviewFollowUp.NodesOwn(review.Rounds), call => call(), cancellationToken);
            var captured = review.FollowUpPoints ?? [];
            var fresh = ReviewFollowUp.Pending(review).ToList();
            var routed = fresh.Where(ReviewFollowUp.IsRouted).ToList();
            if (routed.Count > 0)
            {
                await DeferredRoutes.RouteAsync(ctx, routed, review.DeferredFilings, "No flight owns this PR.",
                    (title, detail) => state.RaiseCard(CardBin.ForYou, DeferredRoutes.OwnerDecisionKind, Verbs.PrTarget(review.Repo, review.Number), title, detail, link: review.Url),
                    lines =>
                    {
                        review = state.UpdatePrReview(review, row => row with { DeferredFilings = [.. (row.DeferredFilings ?? []), .. lines] }) ?? review;
                    }, call => call(), cancellationToken);
                fresh = [.. fresh.Except(routed)];
            }
            // A question goes to the author in its thread and starts no fixer (pilot #1971): it is no point to make.
            fresh = [.. fresh.Where(i => !ReviewPoints.IsQuestion(i.Found))];
            if (fresh.Count == 0)
            {
                // What a fixer had its round on and answered deferred is never made on this PR and never filed: it goes on the PR as one comment, once.
                var deferred = ReviewFollowUp.FixerDeferred(review);
                if (deferred.Count > 0)
                {
                    await github.CommentIssueAsync(review.ClonePath, review.Number, $"A fixer made the review's points it could and deferred these, not made before the merge:\n\n{ReviewFollowUp.Points(deferred)}", cancellationToken);
                    var deferredKeys = deferred.Select(i => i.Key).ToArray();
                    review = state.UpdatePrReview(review, row => row with { PointsOnPr = [.. (row.PointsOnPr ?? []), .. deferredKeys] }) ?? review;
                }
                return review;
            }
            keys =[.. fresh.Select(i => i.Key)];
            captured = review.FollowUpPoints ?? [];
            // The points are made on the PR before it merges, never filed as a follow-up issue nobody picks up (the owner, 2026-11-22, over
            // tianwen#2431: "didn't I say we fix all of the things"). A fixer is started on them while the PR has no fix loop hold and is the
            // owner's (the node does not fix another author's PR unasked); its push is reviewed afresh, and the merge waits for that.
            if (review.Fixer is { } on)
            {
                await Error.WriteLineAsync($"pr reviews: {subject} is not queued while {on} makes the points its review left");
                return null;
            }
            // A claimed head, or one its fixer ended on purpose, waits: a later sweep starts the fixer once that holds no more (pilot #2100).
            if (WhyNoFixerAtHead(Of(PrRef.Of(review.Repo, review.Number)) ?? review) is { } atHead)
            {
                // Said once per head and reason, not every sweep.
                var said = $"{review.Head}|{atHead}";
                if (!_heldPointsLogged.TryGetValue(subject, out var was) || was != said)
                {
                    _heldPointsLogged[subject] = said;
                    await Error.WriteLineAsync($"pr reviews: {subject} is not queued: its review left {string.Join(", ", keys)} and no fixer starts: {atHead}");
                }
                return null;
            }
            var rounds = review.FixRound ?? 0;
            if (await MakesPointsAsync(review, cancellationToken))
            {
                try
                {
                    var started = await StartFixerAsync(PrRef.Of(review.Repo, review.Number), review, cancellationToken);
                    await Error.WriteLineAsync($"pr reviews: {subject}'s review left {string.Join(", ", keys)}: {started}; it is queued once they are made and reviewed");
                }
                catch (AnnouncedFlightException ex)
                {
                    // The refusal raised its own card: logged, not rung twice.
                    await Error.WriteLineAsync($"pr reviews: {subject}'s review left {string.Join(", ", keys)} and no fixer started ({ex.Message})");
                }
                catch (FlightException ex)
                {
                    await Error.WriteLineAsync($"pr reviews: {subject}'s review left {string.Join(", ", keys)} and no fixer could start ({ex.Message}); a later sweep tries again");
                    // Never a silent hold: the same card the changes path rings for the same failure, once.
                    RaiseOnce(PrRef.Of(review.Repo, review.Number), review, CardBin.ForYou, FixFailedKind, Verbs.PrTarget(review.Repo, review.Number),
                        $"{subject}: the fixer could not start: {LegCommander.OneLine(ex.Message)}", $"It was to make the points the review left.\n{ex.Message}",
                        [new CardChoice { Label = "Start the fixer again", Verb = Verbs.FixPr, Target = Verbs.PrTarget(review.Repo, review.Number) }]);
                }
                return null;
            }
            // Past its fix rounds, or another author's PR: the points go on the PR itself as one comment, where its author reads them. No issue.
            var why = PrRef.Parse(subject) is { } own && TrackedClone(own) is null ? $"{review.Repo} is not a repo the node tracks, so it makes no changes there"
                : FixHold(review) is { } held ? $"its fix loop is held: {held.Detail}" : $"it is {review.Author ?? "someone else"}'s PR, which the node does not fix unasked";
            await github.CommentIssueAsync(review.ClonePath, review.Number, $"The review left these points, not made before the merge because {why}:\n\n{ReviewFollowUp.Points(fresh)}", cancellationToken);
            var madeKeys = keys;
            review = state.UpdatePrReview(review, row => row with { FollowUpPoints = [.. (row.FollowUpPoints ?? []), .. madeKeys], PointsOnPr = [.. (row.PointsOnPr ?? []), .. madeKeys] }) ?? review;
            if (rounds > 0)
            {
                // It read fixing while a fixer could still make them; nothing more is made on it now.
                await SetLabelAsync(review, cancellationToken);
            }
            return review;
        }
        catch (Exception ex) when (ex is FlightException or IOException or InvalidOperationException)
        {
            await Error.WriteLineAsync($"pr reviews: {subject}'s review left points to act on ({(keys.Length > 0 ? string.Join(", ", keys) : "see its rounds")}) and one could not be filed or made, so it is not queued: {ex.Message}");
            return null;
        }
    }
}
