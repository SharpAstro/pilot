using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// A PR reviewer or fixer saved for a reboot (#916) is put back as it ends: the review is queued again, a fixer starts again in the worktree it
/// left with its round not spent. The sweep starts each once the request is done, also on the node that came up after the reboot.
/// </summary>
public sealed partial class PrReviews
{
    // The reboot file of the PR's reviewer or fixer (#916): the one with its role in the name when both lived, else the plain one.
    private (string File, string Text)? RebootFileOfPr(PrReviewRow review, string role)
    {
        var folder = RebootPrep.FolderIn(options.DataFolder);
        var repo = review.Repo[(review.Repo.IndexOf('/') + 1)..];
        return RebootPrep.FileForKey(folder, RebootPrep.PrKey(repo, review.Number, role)) ?? RebootPrep.FileForKey(folder, RebootPrep.PrKey(repo, review.Number));
    }

    private static string ReadOnStart((string File, string Text)? reboot, string started)
    {
        if (reboot is { } r)
        {
            RebootPrep.MarkRead(r.File);
        }
        return started;
    }

    /// <summary>Puts back what <paramref name="session"/> held, as it is ended for a reboot.</summary>
    public async Task RebootSavedAsync(SessionRow session, string file, CancellationToken cancellationToken)
    {
        await _one.WaitAsync(cancellationToken);
        try
        {
            // Closed reviews too: a posted review ends at once, and its fixer works on past it.
            foreach (var review in state.PrReviews().ToArray())
            {
                if (review.Fixer is { } fixer && (string.Equals(fixer, session.Name, StringComparison.OrdinalIgnoreCase) || review.FixerJob == session.Id))
                {
                    // Due again, on the row, so the node that comes up after the reboot starts it too. The worktree it left is the next fixer's (its work is
                    // read from there); a borrowed one is found again by its branch.
                    state.PutPrReview(review with
                    {
                        Fixer = null, FixerJob = null, FixerResumedJob = null, FixerClaimsLookedJob = null, FixThreadsSaid = null, FixingConflict = null,
                        FixerDue = true, FixerDueConflict = review.FixingConflict,
                        FixLeftWorktree = review.FixWorktreeBorrowed == true && WhySuperseded(review) is null ? null : review.FixWorktree ?? review.FixLeftWorktree,
                        FixLeftSuperseded = WhySuperseded(review),
                        FixWorktree = null, FixWorktreeBorrowed = null, FixDetached = null, FixResumedWork = null,
                    });
                }
                else if (review.State == PrReviewState.Reviewing && (string.Equals(review.Reviewer, session.Name, StringComparison.OrdinalIgnoreCase) || review.ReviewerJob == session.Id))
                {
                    // In this node's queue; after a restart RecoverLostReviewsAsync finds the row still reviewing with no reviewer.
                    _queued[Verbs.PrTarget(review.Repo, review.Number)] = (PrRef.Of(review.Repo, review.Number), false, false);
                }
            }
        }
        finally
        {
            _one.Release();
        }
    }

    /// <summary>
    /// Starts each fixer a reboot's save left due (<see cref="PrReviewRow.FixerDue"/>) once no request stands: on the head it was working on, or on the head
    /// it pushed itself when it was told to save. A head someone else pushed is reviewed first, with no card; a PR merged or closed needs none. GitHub
    /// not answering leaves it due for the next sweep, and so does admission.
    /// </summary>
    private async Task StartSavedFixersAsync(CancellationToken cancellationToken)
    {
        if (Gate.Reboot?.Stands == true)
        {
            return;
        }
        foreach (var review in state.PrReviews().Where(r => r is { FixerDue: true, Fixer: null } && r.State != PrReviewState.Reviewing).ToArray())
        {
            var pr = PrRef.Of(review.Repo, review.Number);
            PullRequest read;
            try
            {
                read = await github.PullRequestOfAsync(pr.Repo, pr.Number, cancellationToken);
            }
            catch (FlightException)
            {
                continue;
            }
            if (!string.Equals(read.State, "OPEN", StringComparison.OrdinalIgnoreCase))
            {
                NoFixerDue(pr);
                continue;
            }
            var moved = read.Head.Length > 0 && !string.Equals(read.Head, review.Head, StringComparison.OrdinalIgnoreCase);
            // One that ended on purpose before it was saved does not start again, so a head it, or the fixer before it, pushed is reviewed (pilot #2100).
            var reviewFirst = moved && (WhyStatedEnd(review) is not null || TrackedClone(pr) is not { } clone || !await IsSavedFixersPushAsync(pr, review, read, clone, cancellationToken));
            try
            {
                if (reviewFirst)
                {
                    NoFixerDue(pr);
                    await StartAsync(pr, cancellationToken);
                }
                else
                {
                    await StartFixerAsync(pr, review, cancellationToken, conflict: review.FixerDueConflict == true);
                }
            }
            catch (AnnouncedFlightException ex)
            {
                if (ex is NoFixerNeededException none)
                {
                    await SayNoFixerNeededAsync(none);
                }
                // The refusal raised its own card: the wait ends with it.
                NoFixerDue(pr);
            }
            catch (FlightException ex)
            {
                NoFixerDue(pr);
                var target = Verbs.PrTarget(pr.Repo, pr.Number);
                if (reviewFirst)
                {
                    state.RaiseCard(CardBin.ForYou, WaitingKind, target, $"{pr}: its review did not start after the reboot: {LegCommander.OneLine(ex.Message)}", ex.Message,
                        [new CardChoice { Label = "Start the review again", Verb = Verbs.ReviewPr, Target = target }],
                        summary: $"The fixer of {pr} was saved for a reboot, and the PR changed meanwhile. The new change needs a review first, and that did not start.");
                }
                else
                {
                    state.RaiseCard(CardBin.ForYou, FixFailedKind, target, $"{pr}: its fixer did not start after the reboot: {LegCommander.OneLine(ex.Message)}", ex.Message,
                        [new CardChoice { Label = "Start the fixer again", Verb = Verbs.FixPr, Target = target }],
                        summary: $"The fixer of {pr} was saved for a reboot and did not start again. What it did so far is kept.");
                }
            }
        }
    }

    private void NoFixerDue(PrRef pr)
    {
        var target = Verbs.PrTarget(pr.Repo, pr.Number);
        if (Of(pr) is { FixerDue: true } row)
        {
            state.PutPrReview(row with { FixerDue = null, FixerDueConflict = null });
        }
        _queued.TryRemove(target, out _);
        if (_queuedSaid.TryRemove(target, out _))
        {
            state.CloseCardsAbout(target, "its start is no longer due", WaitingKind);
        }
    }

    // Whether the PR's head is what the saved fixer pushed itself: the worktree it worked in has that head in its history. One nobody has a worktree
    // for, or whose worktree lacks the head, is someone else's push.
    private async Task<bool> IsSavedFixersPushAsync(PrRef pr, PrReviewRow review, PullRequest read, string clone, CancellationToken cancellationToken)
    {
        var own = review.FixLeftWorktree ?? Path.Combine(clone, ".claude", "worktrees", $"fix-{Slug(pr.Name)}-{pr.Number}");
        var tree = Planes.IsCheckout(own) ? own : read.HeadRef.Length > 0 ? await HolderOfBranchAsync(clone, own, read.HeadRef, cancellationToken) : null;
        return tree is not null && (await git.RunAsync(["merge-base", "--is-ancestor", read.Head, "HEAD"], tree, cancellationToken)).Ok;
    }
}
