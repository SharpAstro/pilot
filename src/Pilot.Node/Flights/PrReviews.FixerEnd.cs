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

    /// <summary>end-fix: the PR's current fixer records that it ends its round on purpose, at the head the review read.</summary>
    private string EndFix(PrRef pr, CommandRequest command)
    {
        var review = Of(pr) ?? throw new FlightException($"{pr} has no review on this node, so it has no fixer to end");
        if (review.Fixer is not { } fixer || !string.Equals(command.Who, fixer, StringComparison.Ordinal))
        {
            throw new FlightException($"end-fix is for {pr}'s current fixer only: {(review.Fixer is { } on ? $"that is {on}, and {command.Who} is not it" : "it has none")}");
        }
        var args = command.Args ?? [];
        var superseded = args.Contains(Verbs.SupersededFlag, StringComparer.Ordinal);
        var reason = string.Join(' ', args.Where(a => a != Verbs.SupersededFlag)).Trim();
        if (reason.Length == 0)
        {
            throw new FlightException($"end-fix needs the reason nothing is pushed: {EndFixCommand(review)}");
        }
        if (review.DesignAnswer is { } answer && AsksForNoCode(answer))
        {
            throw new FlightException($"{pr}'s design answer asks for no change, so the PR is its owner's to close: say so in your PR comment and end your turn, and the node raises the card");
        }
        state.PutPrReview(review with
        {
            FixStatedEnd = new FixerStatedEnd { Job = review.FixerJob ?? fixer, Head = review.Head, Reason = reason, Superseded = superseded, At = time.GetUtcNow() },
        });
        return $"recorded: {fixer} ends its round on {pr} on purpose; end your turn now, and the node ends this session";
    }

    /// <summary>Why no fixer starts by itself at this review's head: its fixer ended on purpose there. Null when none did, or for another head.</summary>
    internal static string? WhyStatedEnd(PrReviewRow review) =>
        review.FixStatedEnd is { } stated && string.Equals(stated.Head, review.Head, StringComparison.OrdinalIgnoreCase)
            ? $"its fixer ended its round on purpose at {CommitRefs.Short(review.Head)}: {LegCommander.OneLine(stated.Reason ?? "no reason kept")}"
            : null;

    /// <summary>A person's own press passes a stated end: the row forgets it, so the start goes.</summary>
    private PrReviewRow ClearStatedEnd(PrRef pr, PrReviewRow review)
    {
        if ((Of(pr) ?? review) is not { FixStatedEnd: not null } current)
        {
            return review;
        }
        var cleared = current with { FixStatedEnd = null };
        state.PutPrReview(cleared);
        return cleared;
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
        var moved = read.Head.Length > 0 && !string.Equals(read.Head, review.Head, StringComparison.OrdinalIgnoreCase);
        if (moved)
        {
            var theirs = review.FixWorktree is { } tree && Planes.IsCheckout(tree)
                && !(await git.RunAsync(["merge-base", "--is-ancestor", read.Head, "HEAD"], tree, cancellationToken)).Ok;
            if (!theirs)
            {
                // Its own push: it did push something, so the statement says nothing and the push is reviewed.
                return (false, ClearStatedEnd(pr, review));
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
        var head = read.Head.Length > 0 ? read.Head : review.Head;
        var tree = review.FixWorktree;
        var own = review.FixWorktreeBorrowed != true;
        var (work, unread) = tree is null ? (null, null) : await ReadWorkPastAsync(tree, moved ? head : review.Head, cancellationToken);

        // Superseded work of the node's own folder is saved as a patch before the folder goes: nothing is lost, and nothing is left to push.
        string? patch = null;
        string? notSaved = null;
        if (superseded && own && unread is null && work is not null && tree is not null)
        {
            try
            {
                (patch, _) = await SaveWorkPatchAsync(pr, tree, review.Head, work, true, cancellationToken);
            }
            catch (FlightException ex)
            {
                // The folder is kept instead: nothing is lost, and the hold rings about it and never pushes it.
                await Error.WriteLineAsync($"pr reviews: {pr}'s superseded work could not be saved as a patch: {ex.Message}");
                notSaved = LegCommander.OneLine(ex.Message);
            }
        }

        // A passing review's points are acted on, as a push records them, or the follow-up would hold the PR for good.
        var tried = string.Equals(review.Verdict, "changes", StringComparison.OrdinalIgnoreCase) ? []
            : ReviewFollowUp.ToMake(review).Select(i => i.Key).ToArray();
        if (tried.Length > 0 && Of(pr) is { } row)
        {
            state.PutPrReview(row with { FollowUpPoints = [.. row.FollowUpPoints ?? [], .. tried] });
        }

        // With the head given, a folder holding work past it is kept; superseded work is not, save one git could not read.
        var keepPast = !superseded || unread is not null || notSaved is not null ? head : null;
        if (!await EndFixerAsync(review, cancellationToken, keepPast))
        {
            return;
        }
        await RelabelAfterFixerAsync(pr, cancellationToken);

        if (review.FixingConflict == true && Of(pr) is { } waiting)
        {
            // The wait carries the reason; its card rings only after the usual hours.
            BeginWait(waiting, PushTakingIn(read.Base), $"its conflict fixer {fixer} ended on purpose ({LegCommander.OneLine(stated.Reason ?? "")}), so it conflicts with {read.Base}");
        }

        var kept = Of(pr)?.FixLeftWorktree is { } left ? left : null;
        var rest = kept is not null
            ? $"Its worktree {kept} is kept: {work?.Line ?? $"git could not read it ({unread})"}."
                + (notSaved is null ? "" : $" No patch of the superseded work could be saved ({notSaved}).")
                + (!superseded && work is { Commits: > 0 } && !moved && !read.Fork
                    ? $" `pilot review push-fix {review.Repo}#{review.Number}` pushes its commits and reviews the new head." : "")
            : patch is not null ? $"Its superseded work ({work?.Line}) is saved as the patch {patch}, and the worktree is removed."
            : !own && work is not null ? $"Its worktree {tree} is borrowed and left as it is: {work.Line}."
            : "It left nothing uncommitted or unpushed.";
        var movedWords = moved ? $" The head moved to {CommitRefs.Short(head)} under it, so it was ended at once; the new head is reviewed as usual." : "";
        state.RaiseCard(CardBin.Handled, FixEndedOnPurposeKind, subject, $"{pr}: {fixer} ended its round on purpose",
            $"Reason: {stated.Reason}{(superseded ? " (superseded)" : "")}\nNo fixer starts by itself at {CommitRefs.Short(review.Head)}.{movedWords}\n{rest}", link: review.Url);
    }
}
