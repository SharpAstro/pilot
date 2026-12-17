using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// A PR reviewer or fixer saved for a reboot (#916) is put back as it ends: the review is queued again, a fixer starts again in the worktree it
/// left with its round not spent. The sweep starts each from the queue once the request is done (it skips the queue while one stands).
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
            foreach (var review in state.PrReviews().Where(r => r.State != PrReviewState.Closed).ToArray())
            {
                var pr = PrRef.Of(review.Repo, review.Number);
                var target = Verbs.PrTarget(review.Repo, review.Number);
                if (review.Fixer is { } fixer && (string.Equals(fixer, session.Name, StringComparison.OrdinalIgnoreCase) || review.FixerJob == session.Id))
                {
                    var conflict = review.FixingConflict == true;
                    // Not spent: the next fixer start counts the round again, so the one this fixer was making is given back. The worktree it left is
                    // the next fixer's (its work is read from there), unless the fixer only borrowed it.
                    state.PutPrReview(review with
                    {
                        Fixer = null, FixerJob = null, FixerResumedJob = null, FixingConflict = null,
                        FixRound = conflict ? review.FixRound : Math.Max(0, (review.FixRound ?? 1) - 1),
                        FixLeftWorktree = review.FixWorktreeBorrowed == true ? null : review.FixWorktree ?? review.FixLeftWorktree,
                        FixWorktree = null, FixWorktreeBorrowed = null, FixDetached = null, FixResumedWork = null,
                    });
                    _queued[target] = (pr, true, conflict);
                }
                else if (review.State == PrReviewState.Reviewing && (string.Equals(review.Reviewer, session.Name, StringComparison.OrdinalIgnoreCase) || review.ReviewerJob == session.Id))
                {
                    _queued[target] = (pr, false, false);
                }
            }
        }
        finally
        {
            _one.Release();
        }
    }
}
