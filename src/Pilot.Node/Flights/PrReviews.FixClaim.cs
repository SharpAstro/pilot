using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// An author's claim on a PR head (pilot #2100): the session fixing the findings itself says so with <c>review claim</c>, or a reviewer says it for
/// them with <c>--author-fixing</c>, and no fixer starts at that head until the head moves, the claim is given up, or its time is past. It is stated,
/// never worked out from worktrees, and holds fixers only: reviews, checks and the merge queue go on. What it holds is asked through
/// <see cref="WhyNoFixerAtHead"/>, as a fixer's stated end is, so every place that asks one holds for both.
/// </summary>
public sealed partial class PrReviews
{
    /// <summary>The Handled line a claim leaves when it is made and when it ends.</summary>
    public const string FixClaimedKind = "pr-fix-claimed";

    /// <summary>How long a claim holds when none is said.</summary>
    public static readonly TimeSpan ClaimDefault = TimeSpan.FromHours(2);

    /// <summary>The longest a claim holds.</summary>
    public static readonly TimeSpan ClaimMost = TimeSpan.FromHours(12);

    /// <summary>Why no fixer starts by itself at this review's head: its fixer ended on purpose there, or its author claimed it. Null when neither.</summary>
    internal string? WhyNoFixerAtHead(PrReviewRow review) => WhyStatedEnd(review) ?? WhyClaimed(review);

    private string? WhyClaimed(PrReviewRow review) =>
        review.FixClaim is { By: { } by, Until: { } until } claim && string.Equals(claim.Head, review.Head, StringComparison.OrdinalIgnoreCase) && until > time.GetUtcNow()
            ? $"{by} claimed {CommitRefs.Short(review.Head)} until {until:u}{(claim.Why is { Length: > 0 } why ? $": {LegCommander.OneLine(why)}" : "")}"
            : null;

    /// <summary>claim-pr: the sender says it is fixing the findings itself at the head the review read.</summary>
    private async Task<string> ClaimAsync(PrRef pr, CommandRequest command, CancellationToken cancellationToken)
    {
        var review = Of(pr) ?? throw new FlightException($"{pr} has no review on this node, so there are no findings to claim: review it first (pilot review pr)");
        if (FlightOwns(pr))
        {
            throw new FlightException($"a flight owns {pr}: its own legs fix it, so there is nothing to claim");
        }
        if (string.Equals(command.Who, review.Reviewer, StringComparison.Ordinal))
        {
            throw new FlightException($"{pr}'s reviewer says the author is fixing it with its verdict: pilot review changes ... {Verbs.AuthorFixingFlag} \"<why>\"");
        }
        if (review.Fixer is { } on && string.Equals(command.Who, on, StringComparison.Ordinal))
        {
            throw new FlightException($"{on} is {pr}'s fixer: to push nothing, run {EndFixCommand(review)}");
        }
        var (length, why) = ClaimArgs(command.Args ?? []);
        var read = await github.PullRequestOfAsync(pr.Repo, pr.Number, cancellationToken);
        if (!string.Equals(read.State, "OPEN", StringComparison.OrdinalIgnoreCase))
        {
            throw new FlightException($"{pr} is {read.State.ToLowerInvariant()}, not open");
        }
        if (read.Head.Length == 0 || !string.Equals(read.Head, review.Head, StringComparison.OrdinalIgnoreCase))
        {
            var pushed = review.Fixer is { } fixer ? $" (pushed while {fixer} is on it, so its push is reviewed)" : "";
            throw new FlightException($"{pr}'s head is {CommitRefs.Short(read.Head)} now and its review read {CommitRefs.Short(review.Head)}{pushed}: the review of {CommitRefs.Short(read.Head)} comes next (pilot review pr {review.Repo}#{review.Number} starts it, or the node does once it sees the push); claim again once it is up");
        }
        var until = await ClaimHeadAsync(pr, review, command.Who, why, length, cancellationToken);
        return $"claimed {pr} at {CommitRefs.Short(review.Head)} until {until:u}: no fixer starts at this head by itself";
    }

    private static (TimeSpan For, string Why) ClaimArgs(string[] args)
    {
        var length = ClaimDefault;
        var words = new List<string>(args);
        if (words.IndexOf(Verbs.ForFlag) is var at and >= 0)
        {
            var text = at + 1 < words.Count ? words[at + 1] : "";
            length = NodeSettings.ParseDuration(text) is { } said && said > TimeSpan.Zero && said <= ClaimMost
                ? said
                : throw new FlightException($"{Verbs.ForFlag} takes how long, such as 90m or 4h, more than nothing and {ClaimMost.TotalHours:0} hours at most; not '{text}'");
            words.RemoveRange(at, Math.Min(2, words.Count - at));
        }
        return (length, string.Join(' ', words).Trim());
    }

    /// <summary>Records the claim on the review's head, takes a fixer on it off, and leaves the one Handled line; says until when.</summary>
    private async Task<DateTimeOffset> ClaimHeadAsync(PrRef pr, PrReviewRow review, string by, string why, TimeSpan length, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var until = now + length;
        var target = Verbs.PrTarget(pr.Repo, pr.Number);
        var current = Of(pr) ?? review;
        // A conflict fixer this claim stops, or holds, had its one try at the head recorded already: the claim's end gives it back.
        var conflict = current.FixingConflict == true || current.FixerDueConflict == true
            || (_queued.TryGetValue(target, out var waiting) && waiting is { Fix: true, Conflict: true })
            || (current.FixClaim is { RefusedConflict: true } before && string.Equals(before.Head, review.Head, StringComparison.OrdinalIgnoreCase));
        var claim = new FixClaim { Head = review.Head, By = by, Why = why.Length > 0 ? why : null, At = now, Until = until, RefusedConflict = conflict ? true : null };
        // A points fixer the claim takes off had its one start at the head given back, as the conflict fixer has.
        var claimed = current with { FixClaim = claim, FixerDue = null, FixerDueConflict = null, PointsFixerHead = null };
        state.PutPrReview(claimed);
        if (_queued.TryGetValue(target, out var queued) && queued.Fix)
        {
            _queued.TryRemove(target, out _);
            if (_queuedSaid.TryRemove(target, out _))
            {
                state.CloseCardsAbout(target, "its head was claimed", WaitingKind);
            }
        }
        var ended = claimed.Fixer is { } fixer ? $"\n{await EndFixerForClaimAsync(pr, claimed, fixer, claim, cancellationToken)}" : "";
        state.RaiseCard(CardBin.Handled, FixClaimedKind, target, $"{pr}: {by} is fixing it, until {until:u}",
            $"{by} claimed {CommitRefs.Short(review.Head)} until {until:u}{(claim.Why is { } said ? $": {said}" : "")}\nNo fixer starts by itself at this head; a new head is reviewed as usual. pilot review unclaim {review.Repo}#{review.Number} gives it up.{ended}",
            link: review.Url);
        return until;
    }

    /// <summary>
    /// A fixer on at a head that is claimed is stopped and its work kept as a patch, which the next fixer is told of: unlike a stated end that
    /// said superseded, the patch is carried, since once the claim ends a fixer may start again. Nothing is pushed.
    /// </summary>
    private async Task<string> EndFixerForClaimAsync(PrRef pr, PrReviewRow review, string fixer, FixClaim claim, CancellationToken cancellationToken)
    {
        foreach (var live in LiveFixersOf(review))
        {
            await StopQuietly(live.Id, cancellationToken);
        }
        var tree = review.FixWorktree;
        var own = review.FixWorktreeBorrowed != true;
        string? patch = null;
        string? baseCommit = null;
        string? notCleared = null;
        // Work its fixer said is superseded stays that: it is kept as a patch the next fixer is warned off, never one it is told to apply.
        var superseded = WhySuperseded(review) is not null;
        if (tree is not null)
        {
            (patch, baseCommit, notCleared) = superseded
                ? await ClearSupersededAsync(pr, review, tree, own, review.FixSuperseded?.Reason, cancellationToken)
                : await ClearSupersededAsync(pr, review, tree, own, claim.Why, cancellationToken, claim.By);
        }
        var ending = notCleared is null && own ? review with { FixWorktree = null } : review;
        if (!await EndFixerAsync(ending, cancellationToken))
        {
            return $"{fixer} was stopped; its worktree {tree} could not be removed yet.";
        }
        // After the end, which clears the fields of the fixer before.
        if (patch is not null && baseCommit is not null && !superseded)
        {
            RecordCarriedPatch(pr, patch, baseCommit);
        }
        await RelabelAfterFixerAsync(pr, cancellationToken);
        return notCleared is not null ? $"{fixer} was stopped; its worktree {tree} could not be cleared ({notCleared}), so it is kept and nothing is pushed from it.{(patch is null ? "" : $" A patch is at {patch}.")}"
            : patch is not null && superseded ? $"{fixer} was stopped; its superseded work is saved as the patch {patch}; nothing of it was pushed."
            : patch is not null ? $"{fixer} was stopped and its work is saved as the patch {patch}, which the next fixer is told of; nothing of it was pushed."
            : $"{fixer} was stopped; it had nothing that was not on the PR.";
    }

    /// <summary>unclaim-pr: the claim is given up, and a fixer starts at the unchanged head when its review asked for changes.</summary>
    private async Task<string> UnclaimAsync(PrRef pr, CommandRequest command, CancellationToken cancellationToken)
    {
        var review = Of(pr) ?? throw new FlightException($"{pr} has no review on this node, so nothing is claimed");
        if (review.FixClaim is not { } claim || !string.Equals(claim.Head, review.Head, StringComparison.OrdinalIgnoreCase))
        {
            throw new FlightException($"{pr} is not claimed at {CommitRefs.Short(review.Head)}");
        }
        var read = await github.PullRequestOfAsync(pr.Repo, pr.Number, cancellationToken);
        await EndClaimAsync(pr, review, claim, read, $"{command.Who} gave it up", cancellationToken);
        return $"{claim.By}'s claim on {pr} is given up";
    }

    /// <summary>The sweep's end of each claim whose time is past. GitHub not answering leaves it for the next sweep; it holds nothing meanwhile.</summary>
    private async Task EndDueClaimsAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        foreach (var review in state.PrReviews().Where(r => r.FixClaim is { Until: { } until } && until <= now).ToArray())
        {
            var pr = PrRef.Of(review.Repo, review.Number);
            if (review.FixClaim is not { } claim)
            {
                continue;
            }
            try
            {
                var read = await github.PullRequestOfAsync(pr.Repo, pr.Number, cancellationToken);
                await EndClaimAsync(pr, review, claim, read, "its time is past", cancellationToken);
            }
            catch (FlightException ex)
            {
                await Error.WriteLineAsync($"pr reviews: {pr}'s claim by {claim.By} could not be ended yet: {ex.Message}");
            }
        }
    }

    private async Task EndClaimAsync(PrRef pr, PrReviewRow review, FixClaim claim, PullRequest read, string how, CancellationToken cancellationToken)
    {
        var cleared = review with { FixClaim = null };
        if (claim.RefusedConflict == true && string.Equals(cleared.ConflictTriedHead, claim.Head, StringComparison.OrdinalIgnoreCase))
        {
            // The claim is what kept the conflict fixer off this head, so the next look may try it (pilot #2100).
            cleared = cleared with { ConflictTriedHead = null };
        }
        state.PutPrReview(cleared);
        // A head that moved needs nothing: the claim no longer matched it, and the new head gets its own review.
        if (!string.Equals(read.State, "OPEN", StringComparison.OrdinalIgnoreCase) || !string.Equals(read.Head, review.Head, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(claim.Head, review.Head, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        state.RaiseCard(CardBin.Handled, FixClaimedKind, Verbs.PrTarget(pr.Repo, pr.Number), $"{pr}: {claim.By}'s claim ended",
            $"{claim.By}'s claim on {CommitRefs.Short(review.Head)} ended: {how}. The head is unchanged.", link: review.Url);
        if (review is { Verdict: "changes", Fixer: null } && review.State != PrReviewState.Reviewing)
        {
            await FixAfterPostAsync(pr, cancellationToken);
        }
    }
}
