using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// A head of a hand PR that no review has read is reviewed, whoever pushed it and whenever (pilot #2022): a fixer session resumed after its round was
/// ended is put back on the row, so its push is tended, and a push after a changes verdict with no fixer on starts its own review.
/// </summary>
public sealed partial class PrReviews
{
    /// <summary>
    /// The head the last verdict read: the last of the rounds, else the row's head for an old row with none. Not <see cref="PrReviewRow.Head"/>, which a
    /// carried pass moves to a commit nobody read.
    /// </summary>
    internal static string LastReadHead(PrReviewRow review) =>
        review.Rounds?.OrderBy(r => r.Round).LastOrDefault()?.Head is { Length: > 0 } read ? read : review.Head;

    /// <summary>The fixer session of the PR that is still running, for a recheck to leave the PR to; null when none is.</summary>
    internal string? LiveFixerName(PrReviewRow review) => review.Fixer ?? LiveFixerOf(review)?.Name;

    /// <summary>
    /// Puts a live fixer session the row does not name back on it (tianwen#2859: the node ended the fixer's round, a message resumed the session, and the
    /// hold read it from the session store for good while nothing tended it). No round or push is counted, and no claim or stated end is dropped.
    /// GitHub is asked only about rows that have such a session.
    /// </summary>
    private async Task AdoptResumedFixersAsync(CancellationToken cancellationToken)
    {
        foreach (var review in state.PrReviews().Where(r => r is { Fixer: null, FixerJob: null } && r.FixerDue != true).ToArray())
        {
            var lives = LiveFixersOf(review);
            if (lives.Count == 0 || _queued.ContainsKey(Verbs.PrTarget(review.Repo, review.Number)))
            {
                continue;
            }
            var pr = PrRef.Of(review.Repo, review.Number);
            if (FlightOwns(pr))
            {
                continue;
            }
            PullRequest read;
            try
            {
                read = await github.PullRequestOfAsync(review.Repo, review.Number, cancellationToken);
            }
            catch (FlightException)
            {
                continue;
            }
            if (!string.Equals(read.State, "OPEN", StringComparison.OrdinalIgnoreCase) || Of(pr) is not { Fixer: null } latest)
            {
                continue;
            }
            var live = lives.FirstOrDefault(l => !FixerFinished(l)) ?? lives[0];
            var tree = FixWorktreeOf(latest, live);
            var adopted = latest with
            {
                Fixer = live.Name, FixerJob = live.Id, FixerAdopted = true, FixWorktree = tree,
                FixWorktreeBorrowed = tree is null || SamePath(tree, OwnFixWorktreeOf(latest)) ? null : true,
            };
            state.PutPrReview(adopted);
            state.CloseCardsThatWentThrough(Verbs.PrTarget(review.Repo, review.Number), $"{live.Name} was resumed and is on the PR again", FixEndedKind);
            await Error.WriteLineAsync($"pr reviews: {pr}'s fixer {live.Name} runs again after its round ended, so it is back on the PR");
            await SetLabelAsync(adopted, cancellationToken);
        }
    }

    /// <summary>Ends a fixer that owes nothing: its worktree removed, the label written again, one line to read and no card.</summary>
    private async Task EndQuietlyAsync(PrRef pr, PrReviewRow review, string subject, CancellationToken cancellationToken)
    {
        if (!await EndFixerAsync(review, cancellationToken))
        {
            return;
        }
        await RelabelAfterFixerAsync(pr, cancellationToken);
        state.RaiseCard(CardBin.Handled, FixerFinishedKind, subject, $"{pr}: {review.Fixer} finished and was ended",
            $"It was resumed after its round had ended, and left nothing uncommitted or unpushed, so it was ended.");
    }

    /// <summary>
    /// A push to a hand PR whose review asks for changes, with no fixer on, due or waiting, is reviewed once the PR watch lists the new head and GitHub's
    /// own read confirms it. One review runs at a time, and the next sweep takes the newest head, so an author who keeps pushing does not outrun every
    /// review. A fork, a flight's PR, an untracked repo and a PR labelled <see cref="PilotMarks.SkipReview"/> get none.
    /// </summary>
    private async Task ReviewPushedAfterChangesAsync(PullRequestsRow listed, CancellationToken cancellationToken)
    {
        foreach (var review in state.PrReviews().Where(r => r is { Verdict: "changes", State: not PrReviewState.Reviewing, Fixer: null } && r.FixerDue != true && !IsSecondReadOpen(r)).ToArray())
        {
            var target = Verbs.PrTarget(review.Repo, review.Number);
            var seen = listed.PullRequests.FirstOrDefault(p => p.Number == review.Number && string.Equals(p.Repo, review.Repo, StringComparison.OrdinalIgnoreCase));
            if (seen?.HeadSha is not { Length: > 0 } head
                || string.Equals(head, review.Head, StringComparison.OrdinalIgnoreCase)
                || seen.Labels.Contains(PilotMarks.SkipReview, StringComparer.OrdinalIgnoreCase)
                || _queued.ContainsKey(target)
                || PrRef.Parse(target) is not { } pr || TrackedClone(pr) is null || FlightOwns(review)
                || _reopenAsked.TryGetValue(target, out var asked) && string.Equals(asked, head, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            _reopenAsked[target] = head;
            try
            {
                var read = await github.PullRequestOfAsync(review.Repo, review.Number, cancellationToken);
                if (!string.Equals(read.State, "OPEN", StringComparison.OrdinalIgnoreCase) || read.Fork
                    || string.Equals(read.Head, review.Head, StringComparison.OrdinalIgnoreCase)
                    || (read.Labels ?? []).Contains(PilotMarks.SkipReview, StringComparer.OrdinalIgnoreCase)
                    // Read again: the open-PR reviews may have started one of this head meanwhile.
                    || Of(pr) is not { State: not PrReviewState.Reviewing, Fixer: null } latest || string.Equals(latest.Head, read.Head, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                await StartAsync(pr, cancellationToken);
            }
            catch (FlightException ex) when (ex is RateLimitedException || GhBudget.IsRefusal(ex.Message) || GitHubReach.IsUnreachable(ex.Message))
            {
                _reopenAsked.TryRemove(target, out _);
            }
            catch (FlightException ex)
            {
                state.RaiseCard(CardBin.ForYou, PushedUnreviewedKind, target, $"{pr}: the push after its review has no review: {LegCommander.OneLine(ex.Message)}", ex.Message,
                    [new CardChoice { Label = ReviewAgainLabel, Verb = Verbs.ReviewPr, Target = target }], link: review.Url);
            }
        }
    }
}
