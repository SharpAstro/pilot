using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// A fixer that ends on purpose (pilot #2100): it says so with <c>review end-fix</c>, the node ends it once its turn is over, raises no
/// pr-fix-ended card and starts no fixer by itself at that head. A fixer that ends without saying so keeps the one resume and the card.
/// </summary>
public sealed partial class PrReviews
{
    /// <summary>The Handled line a fixer's stated end leaves, with its reason.</summary>
    public const string FixEndedOnPurposeKind = "pr-fix-ended-on-purpose";

    /// <summary>
    /// end-fix: the PR's current fixer records that it ends its round on purpose, at the head the PR has as it says so when that is its own push, else at
    /// the head it is on. So what it pushed before it said so does not void the statement; only a later push does.
    /// </summary>
    private async Task<string> EndFixAsync(PrRef pr, CommandRequest command, CancellationToken cancellationToken)
    {
        var review = Of(pr) ?? throw new FlightException($"{pr} has no review on this node, so it has no fixer to end");
        if (review.Fixer is not { } fixer || !string.Equals(command.Who, fixer, StringComparison.Ordinal))
        {
            throw new FlightException($"end-fix is for {pr}'s current fixer only: {(review.Fixer is { } on ? $"that is {on}, and {command.Who} is not it" : "it has none")}");
        }
        var args = command.Args ?? [];
        var noChange = args.Contains(Verbs.NoChangeFlag, StringComparer.Ordinal);
        var reason = string.Join(' ', args.Where(a => a is not (Verbs.SupersededFlag or Verbs.NoChangeFlag))).Trim();
        // Once said, superseded stays said for this fixer, whatever it says next.
        var superseded = args.Contains(Verbs.SupersededFlag, StringComparer.Ordinal) || WhySuperseded(review) is not null;
        if (reason.Length == 0)
        {
            throw new FlightException($"end-fix needs the reason nothing is pushed: {EndFixCommand(review)}");
        }
        if (review.DesignAnswer is { } answer && AsksForNoCode(answer))
        {
            throw new FlightException($"{pr}'s design answer asks for no change, so the PR is its owner's to close: say so in your PR comment and end your turn, and the node raises the card");
        }
        var head = await HeadAsSaidAsync(pr, review, cancellationToken);
        var stated = new FixerStatedEnd { Job = review.FixerJob ?? fixer, Head = head, Reason = reason, Superseded = superseded, NoChange = noChange, At = time.GetUtcNow() };
        // The superseded record is kept from this moment: something else may end the fixer, or forget the statement, before the sweep looks.
        var row = Of(pr) ?? review;
        state.PutPrReview(row with
        {
            FixStatedEnd = stated, FixSuperseded = superseded ? stated : row.FixSuperseded,
            FixResumedHead = string.Equals(head, FixerHead(row), StringComparison.OrdinalIgnoreCase) ? row.FixResumedHead : head,
        });
        return $"recorded: {fixer} ends its round on {pr} on purpose; end your turn now, and the node ends this session";
    }

    /// <summary>
    /// The head a statement made now is about: the PR's head on GitHub when the fixer pushed it, else the head the fixer is on (nothing was pushed, or
    /// someone else moved the head, which the sweep sees). Refused while GitHub does not answer, or still shows the head from before the fixer's push:
    /// recorded at that older head, the push would read as made after the statement and void it.
    /// </summary>
    private async Task<string> HeadAsSaidAsync(PrRef pr, PrReviewRow review, CancellationToken cancellationToken)
    {
        var at = FixerHead(review);
        if (review.FixWorktree is not { } tree || !Planes.IsCheckout(tree))
        {
            return at;
        }
        PullRequest read;
        try
        {
            read = await github.PullRequestOfAsync(pr.Repo, pr.Number, cancellationToken);
        }
        catch (FlightException ex)
        {
            throw new FlightException($"not recorded: GitHub did not say which head {pr} has, and the end is judged against it. Run the same command again in a moment ({LegCommander.OneLine(ex.Message)})");
        }
        var shown = read.Head.Length > 0 ? read.Head : at;
        if (!read.Fork && read.HeadRef is { Length: > 0 } branch)
        {
            // A push from this folder moves the clone's remote ref at once. One ahead of what GitHub shows is asked of origin before it is believed, as a
            // branch someone set back leaves it stale.
            var remote = $"refs/remotes/origin/{branch}";
            if (await AheadOfShownAsync(remote) is not null
                && (await git.RunAsync(["fetch", "--quiet", "origin", $"+refs/heads/{branch}:{remote}"], tree, cancellationToken)).Ok
                && await AheadOfShownAsync(remote) is { } pushed)
            {
                throw new FlightException($"not recorded: you pushed {CommitRefs.Short(pushed)}, and GitHub still shows {pr} at {CommitRefs.Short(shown)}. Run the same command again in a few seconds");
            }
        }
        return await IsOwnPushAsync(tree, at, shown, cancellationToken) ? shown : at;

        async Task<string?> AheadOfShownAsync(string remote)
        {
            var run = await git.RunAsync(["rev-parse", "--verify", "--quiet", remote], tree, cancellationToken);
            return run.Ok && run.Output.Trim() is { Length: > 0 } tip && await IsOwnPushAsync(tree, shown, tip, cancellationToken) ? tip : null;
        }
    }

    /// <summary>
    /// Whether <paramref name="head"/> is what the fixer working in <paramref name="tree"/> pushed past <paramref name="from"/>: a push of its own moves
    /// the head forward to a commit its folder has. A head the folder lacks is someone else's push, and so is a branch reset backwards.
    /// </summary>
    private async Task<bool> IsOwnPushAsync(string tree, string from, string head, CancellationToken cancellationToken) =>
        !string.Equals(from, head, StringComparison.OrdinalIgnoreCase)
        && (await git.RunAsync(["merge-base", "--is-ancestor", head, "HEAD"], tree, cancellationToken)).Ok
        && (await git.RunAsync(["merge-base", "--is-ancestor", from, head], tree, cancellationToken)).Ok;

    /// <summary>The head the row's fixer is on: the reviewed one, or the later one it, or the fixer it goes on from after a reboot, had pushed.</summary>
    private static string FixerHead(PrReviewRow review) => review.FixResumedHead ?? review.Head;

    /// <summary>Why no fixer starts by itself at this review's head: its fixer ended on purpose there. Null when none did, or for another head.</summary>
    internal static string? WhyStatedEnd(PrReviewRow review) =>
        review.FixStatedEnd is { } stated && string.Equals(stated.Head, FixerHead(review), StringComparison.OrdinalIgnoreCase)
            ? $"its fixer ended its round on purpose at {CommitRefs.Short(FixerHead(review))}: {LegCommander.OneLine(stated.Reason ?? "no reason kept")}"
            : null;

    /// <summary>
    /// Why nothing of the fixer's folder is to be pushed: it could not be cleared (<see cref="PrReviewRow.FixLeftSuperseded"/>), or the fixer still on
    /// the row said its work is superseded. Read from <see cref="PrReviewRow.FixSuperseded"/>, which a person's press or a claim does not drop. Null
    /// otherwise.
    /// </summary>
    private static string? WhySuperseded(PrReviewRow review) =>
        review.FixLeftSuperseded
        ?? (review.Fixer is not null && review.FixSuperseded is { } said && said.Job == (review.FixerJob ?? review.Fixer)
            ? $"its fixer said this work is superseded ({LegCommander.OneLine(said.Reason ?? "no reason kept")})"
            : null);

    /// <summary>
    /// Saves a folder's superseded work as a patch and removes the node's own folder (a borrowed one is left in place). <c>Why</c> is null once that
    /// is done; else the folder stays as it is and the row is marked, so no path pushes from it. <paramref name="claimedBy"/> is the author whose
    /// claim dropped the work: its patch is then carried to the next fixer by the caller, not kept off it as superseded.
    /// </summary>
    private async Task<(string? Patch, string? Base, string? Why)> ClearSupersededAsync(PrRef pr, PrReviewRow review, string tree, bool own, string? reason, CancellationToken cancellationToken, string? claimedBy = null)
    {
        if (!Planes.IsCheckout(tree))
        {
            return (null, null, null);
        }
        string? patch = null;
        string? baseCommit = null;
        string? why = null;
        var (work, unread) = await ReadWorkPastAsync(tree, FixerHead(review), cancellationToken);
        try
        {
            if (unread is not null)
            {
                why = $"git could not read it: {unread}";
            }
            else
            {
                if (work is { } held)
                {
                    (patch, baseCommit) = await SaveWorkPatchAsync(pr, tree, FixerHead(review), held, own, cancellationToken);
                }
                if (own)
                {
                    await RemoveOwnFixWorktreeAsync(review, tree, cancellationToken);
                }
            }
        }
        catch (FlightException ex)
        {
            why = LegCommander.OneLine(ex.Message);
        }
        if (why is not null)
        {
            await Error.WriteLineAsync($"pr reviews: {pr}'s superseded work in {tree} could not be cleared: {why}");
        }
        if (Of(pr) is { } row)
        {
            state.PutPrReview(row with
            {
                FixLeftSuperseded = why is null ? null : $"{(claimedBy is null ? "its fixer said this work is superseded" : $"{claimedBy} is fixing this head")} ({LegCommander.OneLine(reason ?? "no reason kept")}), and the folder could not be cleared: {why}",
                FixSuperseded = patch is not null && claimedBy is null && row.FixSuperseded is { } record ? record with { Patch = patch } : row.FixSuperseded,
            });
        }
        return (patch, baseCommit, why);
    }

    /// <summary>
    /// What superseded work changes about the next fixer's start. A folder marked as holding it is never resumed in: it is cleared first, or no fixer
    /// starts. <c>AvoidBranch</c>: the local branch may still hold those commits, which a fixer working on it would push, so it works detached at
    /// origin's branch and the branch is left as it is.
    /// </summary>
    private async Task<(PrReviewRow Review, bool AvoidBranch)> AfterSupersededAsync(
        PrRef pr, PrReviewRow review, string clone, string branch, string worktree, string head, CancellationToken cancellationToken)
    {
        if ((Of(pr) ?? review) is { FixLeftSuperseded: not null } marked)
        {
            var folder = marked.FixLeftWorktree ?? worktree;
            var (_, _, notCleared) = await ClearSupersededAsync(pr, review, folder, SamePath(folder, worktree), marked.FixSuperseded?.Reason, cancellationToken);
            if (notCleared is not null)
            {
                throw new FlightException($"no fixer started: {folder} holds superseded work and could not be cleared: {notCleared}");
            }
            review = review with { FixLeftWorktree = null, FixLeftSuperseded = null };
        }
        // So may it the commits a carried patch holds (a claimed head's fixer, pilot #2100): the patch is how the next one gets them.
        var row = Of(pr) ?? review;
        var avoidBranch = row.FixSuperseded is { } dropped && string.Equals(dropped.Head, head, StringComparison.OrdinalIgnoreCase)
            || (row.FixSuperseded is not null || row.FixCarriedPatch is not null)
                && !(await git.RunAsync(["merge-base", "--is-ancestor", $"refs/heads/{branch}", $"refs/remotes/origin/{branch}"], clone, cancellationToken)).Ok;
        return (review, avoidBranch);
    }

    /// <summary>
    /// A person's own press passes a stated end and a claim: the row forgets them for <paramref name="start"/>, so it goes, then and once a slot frees.
    /// A start that is refused (no new fixer on the row) gets them back.
    /// </summary>
    private async Task<T> PassingNoFixerAsync<T>(PrRef pr, PrReviewRow review, Func<PrReviewRow, Task<T>> start)
    {
        var before = Of(pr) ?? review;
        if (before is { FixStatedEnd: null, FixClaim: null })
        {
            return await start(review);
        }
        var cleared = before with { FixStatedEnd = null, FixClaim = null };
        state.PutPrReview(cleared);
        var done = false;
        try
        {
            var result = await start(cleared);
            done = true;
            return result;
        }
        finally
        {
            if (!done && Of(pr) is { } now && now.Fixer == before.Fixer && now.FixerJob == before.FixerJob)
            {
                state.PutPrReview(now with { FixStatedEnd = before.FixStatedEnd, FixClaim = before.FixClaim });
            }
        }
    }

    /// <summary>
    /// Acts on the answer to a review's design question, whether the card's Answer gave it or the PR's conversation did: the answer
    /// is stored as DesignAnswer, then a flight's last leg goes round with it, or the fixer starts on a PR no flight owns. The words
    /// the person gave (<paramref name="postWords"/>) are posted on the PR once the act was not refused; an answer that is already a
    /// comment there posts nothing. An answer the node took itself (<paramref name="decision"/>, the option that reaches the criteria) is
    /// recorded as the node's decision and posted by <see cref="DesignDecisionMirror"/>, once the act was not refused, as a person's is.
    /// </summary>
    private Task<string> ActOnAnswerAsync(PrRef pr, PrReviewRow review, string given, string? who, string? personsWord, bool autopilot, string? postWords, CancellationToken cancellationToken, CommandRequest? command = null, DesignDecided? decision = null)
    {
        Task<string> Act(PrReviewRow row) => ActOnAnswerCoreAsync(pr, row, given, who, personsWord, autopilot, postWords, cancellationToken, command, decision);
        // The person's own answer passes a stated end and a claim; the node's decision does not (pilot #2100).
        return !autopilot && decision is null ? PassingNoFixerAsync(pr, review, Act) : Act(review);
    }

    /// <summary>
    /// The sweep's look at a fixer that stated its end. Done: nothing else of the round is looked at this time (it waits for the fixer's turn to end,
    /// or it was ended). Else the round goes on as ever, from the row returned: there is no statement, or the fixer pushed after it, which voids it.
    /// A head moved by someone else ends it quietly, with no head-moved card.
    /// </summary>
    private async Task<(bool Done, PrReviewRow Review)> TendStatedEndAsync(PrRef pr, PrReviewRow review, PullRequest read, CancellationToken cancellationToken)
    {
        if (review.FixStatedEnd is not { } stated || stated.Job != (review.FixerJob ?? review.Fixer) || WhyStatedEnd(review) is null)
        {
            return (false, review);
        }
        // Judged against the head this fixer was on when it said so: what it, or the fixer before a reboot, pushed earlier is no push after the statement.
        var at = FixerHead(review);
        var moved = read.Head.Length > 0 && !string.Equals(read.Head, at, StringComparison.OrdinalIgnoreCase);
        if (moved)
        {
            var theirs = review.FixWorktree is { } tree && Planes.IsCheckout(tree) && !await IsOwnPushAsync(tree, at, read.Head, cancellationToken);
            if (!theirs)
            {
                // Its own push after it said so: it did push something, so the statement says nothing and the push is reviewed.
                // A superseded record of this fixer goes with it; one of a detached fixer stays (no longer this fixer's), as the local branch may hold
                // an earlier fixer's commits.
                var row = Of(pr) ?? review;
                var record = row.FixSuperseded is { } said && said.Job == stated.Job ? (row.FixDetached == true ? said with { Job = null } : null) : row.FixSuperseded;
                var voided = row with { FixStatedEnd = null, FixSuperseded = record };
                state.PutPrReview(voided);
                return (false, voided);
            }
        }
        else
        {
            var sessions = state.Sessions().Where(s => review.FixerJob is { } job ? string.Equals(s.Id, job, StringComparison.Ordinal) : string.Equals(s.Name, review.Fixer, StringComparison.Ordinal)).ToList();
            if (sessions.Count == 0 || !sessions.All(FixerFinished) || !LiveFixersOf(review).All(FixerFinished))
            {
                return (true, review);
            }
        }
        await EndStatedFixerAsync(pr, review, stated, read, moved, cancellationToken);
        return (true, review);
    }

    private async Task EndStatedFixerAsync(PrRef pr, PrReviewRow review, FixerStatedEnd stated, PullRequest read, bool moved, CancellationToken cancellationToken)
    {
        var subject = Verbs.PrTarget(review.Repo, review.Number);
        var fixer = review.Fixer ?? stated.Job ?? "the fixer";
        var superseded = stated.Superseded == true;
        var at = FixerHead(review);
        var head = read.Head.Length > 0 ? read.Head : at;
        // On a head no review has read (its own push before it said so, or one from before a reboot): it is reviewed once this fixer is ended, as after
        // any round that pushed.
        var unreviewed = !moved && !string.Equals(at, review.Head, StringComparison.OrdinalIgnoreCase);
        var tree = review.FixWorktree;
        var own = review.FixWorktreeBorrowed != true;
        var (work, unread) = tree is null ? (null, null) : await ReadWorkPastAsync(tree, head, cancellationToken);

        // Kept for the next fixer's brief; a superseded one also keeps the next fixer off the local branch that holds those commits.
        if (Of(pr) is { } said)
        {
            state.PutPrReview(said with { FixEndedBefore = stated, FixSuperseded = superseded ? stated : said.FixSuperseded });
        }
        // Superseded work is saved as a patch and the node's own folder goes: nothing is lost, and nothing is left to push.
        string? patch = null;
        string? notCleared = null;
        if (superseded && tree is not null)
        {
            (patch, _, notCleared) = await ClearSupersededAsync(pr, review, tree, own, stated.Reason, cancellationToken);
        }

        // A passing review's points are acted on only when the fixer says no change is needed for them: otherwise they keep holding the merge, which is
        // the owner's to settle. A conflict fixer's brief lists them too.
        var points = string.Equals(review.Verdict, "changes", StringComparison.OrdinalIgnoreCase) ? []
            : ReviewFollowUp.ToMake(review).Select(i => i.Key).ToArray();
        var tried = stated.NoChange == true ? points : [];
        if (tried.Length > 0 && Of(pr) is { } row)
        {
            state.PutPrReview(row with { FollowUpPoints = [.. row.FollowUpPoints ?? [], .. tried] });
        }

        // Read before the worktree goes, as for a round that ends with its push.
        var untouched = unreviewed ? await FixPushUntouchedAsync(review, tree, head, cancellationToken) : null;
        // With the head given, a folder holding work past it is kept; superseded work was cleared above, or is kept by the row's mark.
        var ending = superseded && notCleared is null && own ? review with { FixWorktree = null } : review;
        if (!await EndFixerAsync(ending, cancellationToken, superseded ? null : head))
        {
            return;
        }
        if (!unreviewed)
        {
            await RelabelAfterFixerAsync(pr, cancellationToken);
        }

        if (review.FixingConflict == true && !unreviewed && Of(pr) is { } waiting)
        {
            // The wait carries the reason; its card rings only after the usual hours.
            BeginWait(waiting, PushTakingIn(read.Base), $"its conflict fixer {fixer} ended on purpose ({LegCommander.OneLine(stated.Reason ?? "")}), so it conflicts with {read.Base}");
        }

        var kept = Of(pr)?.FixLeftWorktree is { } left ? left : null;
        var rest = kept is not null
            ? $"Its worktree {kept} is kept: {work?.Line ?? $"git could not read it ({unread})"}."
                + (notCleared is null ? "" : $" The superseded work could not be cleared ({notCleared}); nothing is pushed from it.{(patch is null ? "" : $" A patch is at {patch}.")}")
                + (!superseded && work is { Commits: > 0 } && !moved && !read.Fork
                    ? $" `pilot review push-fix {review.Repo}#{review.Number}` pushes its commits and reviews the new head." : "")
            : patch is not null ? $"Its superseded work ({work?.Line}) is saved as the patch {patch}, and {(own ? "the worktree is removed" : $"the borrowed worktree {tree} is left in place")}."
            : !own && work is not null ? $"Its worktree {tree} is borrowed and left as it is: {work.Line}."
            : "It left nothing uncommitted or unpushed.";
        var heldPoints = tried.Length == 0 && points.Length > 0 && !moved && !unreviewed
            ? $"\nThe review left points not made ({string.Join(", ", points)}), so the node does not merge the PR: {review.Repo}#{review.Number} waits for its author to push, or `pilot review fix {review.Repo}#{review.Number}` has them made."
            : "";
        var movedWords = moved ? $" The head moved to {CommitRefs.Short(head)} under it, so it was ended at once; the new head is reviewed as usual."
            : unreviewed ? $" {CommitRefs.Short(at)} was pushed before it said so and is reviewed now." : "";
        state.RaiseCard(CardBin.Handled, FixEndedOnPurposeKind, subject, $"{pr}: {fixer} ended its round on purpose",
            $"Reason: {stated.Reason}{(superseded ? " (superseded)" : "")}\nNo fixer starts by itself at {CommitRefs.Short(at)}.{movedWords}\n{rest}{heldPoints}", link: review.Url);
        if (unreviewed)
        {
            await ReviewFixersPushAsync(pr, review, untouched, head, cancellationToken);
        }
    }
}
