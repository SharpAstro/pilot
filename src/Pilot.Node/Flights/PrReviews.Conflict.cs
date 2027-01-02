using Pilot.Contracts;

namespace Pilot.Node.Flights;

public sealed partial class PrReviews
{
    // The wait leg 1 keeps a conflicting (or behind) passed hand PR in: PushTakingIn(base) starts with this.
    private const string PushTakingInPrefix = "a push that takes ";

    /// <summary>True for a review in the wait for a push that takes its base in (a conflict, or a base that moved), the one a conflict fixer ends (pilot #1776).</summary>
    private static bool InConflictWait(PrReviewRow review) =>
        review.WaitingFor is { } waiting && waiting.StartsWith(PushTakingInPrefix, StringComparison.Ordinal);

    /// <summary>
    /// The node takes the base into a passed hand PR that conflicts with it, or is behind it (pilot #1776), with nobody asked. It acts only for the controller's
    /// own PR in a repo the node tracks, not from a fork, with no fixer on it or waiting for a slot, no flight and no unkept closed issue; else leg 1's wait
    /// stands alone. Tried once per head (<see cref="PrReviewRow.ConflictTriedHead"/>, kept on the row, so a restart does not try again).
    /// A live session in the worktree that holds the branch merges it itself and is told once; nothing is pushed beside it. Otherwise the base is merged in
    /// and pushed plainly: the pass is carried at the next look (<see cref="MovedHeadAsync"/>). A merge that conflicts starts the conflict fixer through
    /// <see cref="StartFixerAsync"/>, so its guards hold (a caller that merged already and met the conflict says so in <paramref name="conflictKnown"/>, and the merge is not tried again); any other failure is the wait's note and the log. Returns what the node did, in words, or null when it did nothing.
    /// </summary>
    internal async Task<string?> TakeBaseInAsync(PrReviewRow review, PullRequest read, CancellationToken cancellationToken, string? conflictKnown = null)
    {
        var pr = PrRef.Of(review.Repo, review.Number);
        var target = Verbs.PrTarget(review.Repo, review.Number);
        var current = Of(pr) ?? review;
        if (current.Verdict is not ("approve" or "comment") || current.State == PrReviewState.Reviewing || current.QueuedAt is not null
            || current.Fixer is not null || current.FixerDue == true || _queued.ContainsKey(target) || LiveFixersOf(current).Count > 0 || FlightOwns(current)
            || read.Fork || read.HeadRef.Length == 0 || read.Base.Length == 0
            || !string.Equals(read.Head, current.Head, StringComparison.OrdinalIgnoreCase)
            || string.Equals(current.ConflictTriedHead, read.Head, StringComparison.OrdinalIgnoreCase)
            || TrackedClone(pr) is not { } clone)
        {
            return null;
        }
        try
        {
            if (!Own(current, await github.LoginAsync(cancellationToken)) || await UnkeptClosedIssuesAsync(current, cancellationToken) is not null)
            {
                return null;
            }
        }
        catch (FlightException)
        {
            // GitHub not answering is no reason to act or not: the next look asks again, and nothing was recorded.
            return null;
        }
        // Recorded before it acts: a restart, or a sweep that comes round while the fixer starts, does not try this head again.
        current = state.UpdatePrReview(current, row => row with { ConflictTriedHead = read.Head }) ?? current with { ConflictTriedHead = read.Head };
        var wait = PushTakingIn(read.Base);
        var fixPlane = Path.Combine(clone, ".claude", "worktrees", $"fix-{Slug(pr.Name)}-{pr.Number}");
        try
        {
            if (await HolderOfBranchAsync(clone, fixPlane, read.HeadRef, cancellationToken) is { } holder && AuthoringSessionIn(holder) is { } author)
            {
                var why = await AuthorHoldsAsync(pr, current, author, holder, read.HeadRef, cancellationToken, baseToMergeIn: read.Base);
                BeginWait(current, wait, $"{read.Base} needs merging in, and its authoring session {author.Name} holds the branch");
                return why;
            }
            (bool Conflicts, string Why)? merged = conflictKnown is { } known ? (true, known) : await MergeBaseIntoOwnBranchAsync(pr, read, cancellationToken);
            switch (merged)
            {
                case null:
                    return $"{read.Base} merged into {read.HeadRef} and pushed; the pass is carried to the new head at the next look";
                case { Conflicts: true, Why: var conflictWhy }:
                    try
                    {
                        var started = await StartFixerAsync(pr, current, cancellationToken, conflict: true);
                        return $"{conflictWhy}; a conflict fixer is on it ({started})";
                    }
                    catch (AnnouncedFlightException ex)
                    {
                        // The refusal raised its own card or says why in the log (a queued PR, a session holding the branch).
                        await Error.WriteLineAsync($"pr reviews: no conflict fixer on {pr}: {ex.Message}");
                        // Held by a claim or a stated end, nothing else says the PR conflicts: the wait does, and rings after its usual hours (pilot #2100).
                        if (WhyNoFixerAtHead(Of(pr) ?? current) is { } held)
                        {
                            BeginWait(current, wait, $"it conflicts with {read.Base}, and no fixer starts: {held}");
                            if (Of(pr) is { FixClaim: { } claim } row)
                            {
                                state.PutPrReview(row with { FixClaim = claim with { RefusedConflict = true } });
                            }
                        }
                        return null;
                    }
                    catch (ReviewedHeadMovedException)
                    {
                        ReviewMovedHeadLater(pr);
                        return null;
                    }
                    catch (FlightException ex)
                    {
                        await Error.WriteLineAsync($"pr reviews: the conflict fixer of {pr} could not start: {ex.Message}");
                        BeginWait(current, wait, $"it conflicts with {read.Base}, and the fixer could not start ({LegCommander.OneLine(ex.Message)})");
                        return null;
                    }
                case { Why: var why }:
                    await Error.WriteLineAsync($"pr reviews: {read.Base} was not merged into {pr}'s branch: {why}");
                    BeginWait(current, wait, $"{read.Base} could not be merged in by the node ({LegCommander.OneLine(why)})");
                    return null;
            }
        }
        catch (FlightException ex)
        {
            await Error.WriteLineAsync($"pr reviews: taking {read.Base} into {pr}'s branch failed: {ex.Message}");
            BeginWait(current, wait, $"{read.Base} could not be merged in by the node ({LegCommander.OneLine(ex.Message)})");
            return null;
        }
    }

    /// <summary>
    /// A conflict fixer that ended without a push, after its one resume: leg 1's wait card rings at once, saying so, with a choice that starts another fixer.
    /// No fixer starts by itself at this head again (<see cref="PrReviewRow.ConflictTriedHead"/>).
    /// </summary>
    private void RaiseConflictFixerEnded(PrRef pr, PrReviewRow review, PullRequest read, string subject)
    {
        var current = Of(pr) ?? review;
        var name = $"{review.Repo}#{review.Number}";
        BeginWait(current, PushTakingIn(read.Base), $"its conflict fixer {review.Fixer} ended without a push, so it conflicts with {read.Base}");
        RaiseOnce(pr, current, CardBin.ForYou, WaitKind, subject, $"{name}: its fixer could not resolve the conflict with {read.Base}",
            $"The review passed at {CommitRefs.Short(review.Head)}, but {read.Base} and the branch conflict and {review.Fixer} ended without pushing a resolution (see its PR comment). "
            + "Fix it starts another fixer on the conflict; or merge the base into the branch yourself and push, and the node queues it once it is clean and green.",
            [new CardChoice { Label = FixLabel, Verb = Verbs.FixPr, Target = subject }],
            $"{name} passed review but conflicts with {read.Base}; the conflict fixer ended without a push. Start another fixer, or merge the base in yourself.");
    }
}
