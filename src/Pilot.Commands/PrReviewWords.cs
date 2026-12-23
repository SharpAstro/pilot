using Pilot.Contracts;

namespace Pilot.Commands;

/// <summary>
/// How <c>pilot status</c> and its Markdown say a PR review and the fix round on it, in one place so the two stay in step (#1007).
/// A closed review is the review's end, never the PR's: GitHub may still have the PR open.
/// </summary>
internal static class PrReviewWords
{
    /// <summary>The review's own state: <c>reviewing, name</c>, <c>changes, review closed</c>, or the verdict and its card (or what it has instead).</summary>
    internal static string Review(PrReviewRow review) => review.State switch
    {
        PrReviewState.Reviewing => $"reviewing, {review.Reviewer}{(review.DesignReads == 2 ? ", the second read of its design question" : "")}",
        // The first review left a design question open (pilot #1855): a second read starts before the owner is rung.
        PrReviewState.Closed when review is { DesignReads: 1, DesignAnswer: null } => $"{review.Verdict}, review closed, a second read of its design question is due",
        PrReviewState.Closed => $"{review.Verdict}, review closed",
        _ when review.Card is { Length: > 0 } card => $"{review.Verdict}, on card {card}",
        // A review the node posted or merged itself has no card (#1711): say what it has, never 'on card ' and nothing.
        _ when review.PostedId is { } posted => $"{review.Verdict}, posted as review {posted}",
        _ when review.PostingAt is not null => $"{review.Verdict}, post sent and never answered",
        _ when review.QueuedAt is not null => $"{review.Verdict}, queued or merged by the node",
        _ => $"{review.Verdict}, no card",
    };

    /// <summary>The end a fixer stated at the head the review reads (pilot #2100), or null: said under a listed review.</summary>
    internal static string? StatedEnd(PrReviewRow review) =>
        review.FixStatedEnd is { Reason: { } reason } said && string.Equals(said.Head, review.FixResumedHead ?? review.Head, StringComparison.OrdinalIgnoreCase)
            ? $"fix ended on purpose{(said.Superseded == true ? ", superseded" : "")}: {reason}"
            : null;

    /// <summary>The author's claim on the head the review reads (pilot #2100), or null: said under a listed review.</summary>
    internal static string? Claimed(PrReviewRow review, DateTimeOffset now) =>
        review.FixClaim is { By: { } by, Until: { } until } claim && until > now && string.Equals(claim.Head, review.Head, StringComparison.OrdinalIgnoreCase)
            ? $"claimed by {by} until {until:u}{(claim.Why is { Length: > 0 } why ? $": {why}" : "")}"
            : null;

    /// <summary>The fixer's line, read from the fixer's session: <c>fixing, name, round N, working</c> while it is live, <c>fix ended, ...</c> once it is not.</summary>
    internal static string Fix(PrReviewRow review, IReadOnlyList<SessionRow> sessions)
    {
        var fixer = review.Fixer ?? throw new InvalidOperationException("a review with no fixer has no fixer line");
        var round = review.FixRound ?? 1;
        var session = SessionPick.ByName(sessions, fixer);
        if (session is null)
        {
            return $"fix ended, {fixer}, round {round}, session gone";
        }
        var state = session.State.ToString().ToLowerInvariant();
        return SessionPick.IsLive(session)
            ? $"fixing, {fixer}, round {round}, {state}"
            : $"fix ended, {fixer}, round {round}, {state}";
    }
}
