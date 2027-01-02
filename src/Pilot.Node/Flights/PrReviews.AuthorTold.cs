using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// A PR whose authoring session holds its branch gets no fixer: the session answers the review itself (tianwen#2490). It is told so, once per review,
/// beside the card (pilot #684: on tianwen#1975 the author had no way to know a review waited on it, and the controller relayed it by hand).
/// </summary>
public sealed partial class PrReviews
{
    /// <summary>
    /// Says a text to a session through the node's own say path: session id, text; null when delivered, else why not. Set where the node is built; null
    /// for one built without, which tells nobody.
    /// </summary>
    public Func<string, string, CancellationToken, Task<string?>>? TellSession { get; set; }

    /// <summary>
    /// The reason no fixer starts while <paramref name="author"/> holds <paramref name="branch"/> in <paramref name="holder"/>: its card raised once per review,
    /// and, with that first raise, the authoring session told what the review asks of it. A say that does not go through is said on stderr, never a refusal.
    /// </summary>
    private async Task<string> AuthorHoldsAsync(PrRef pr, PrReviewRow review, SessionRow author, string holder, string branch, CancellationToken cancellationToken, string? baseToMergeIn = null)
    {
        var why = AuthorHoldsReason(author, holder, branch);
        if (RaiseOnce(pr, review, CardBin.Handled, FixAuthorHoldsKind, Verbs.PrTarget(pr.Repo, pr.Number), $"{pr}: no fixer started, its authoring session holds the branch", $"pilot's review {VerdictSaid(review)}. No fixer started: {why}.") is null
            || TellSession is not { } tell)
        {
            return why;
        }
        string? refused;
        try
        {
            refused = await tell(author.Id, baseToMergeIn is { } mergeIn ? AuthorConflictText(pr, review, holder, branch, mergeIn) : AuthorText(pr, review, holder, branch), cancellationToken);
        }
        catch (FlightException ex)
        {
            refused = ex.Message;
        }
        if (refused is not null)
        {
            await Error.WriteLineAsync($"pr reviews: {pr}'s authoring session {author.Name} was not told of its review: {refused}");
        }
        return why;
    }

    /// <summary>What the authoring session is told: the review, where to read it, and that the branch is its to answer on.</summary>
    internal static string AuthorText(PrRef pr, PrReviewRow review, string holder, string branch)
    {
        var said = $"pilot's review of {pr} {VerdictSaid(review)}{(review.Url is { Length: > 0 } url ? $" ({url})" : "")}. ";
        var points = review.Verdict == "changes" ? [] : ReviewFollowUp.ToMake(review);
        return points.Count == 0
            ? said + $"No fixer was started for it, because you hold {branch} in {holder}: answer its findings yourself and push, and the node reviews the new head."
            : said + $"Nothing blocks it. No fixer was started, because you hold {branch} in {holder}: make these points yourself and push. The PR merges once they are made and the new head is reviewed."
                + string.Concat(points.Select(p => $"\n- {p.Key}: {p.Found.ReplaceLineEndings(" ")}"));
    }

    /// <summary>What the authoring session is told when the review passed and only the base needs merging in (pilot #1776): not that changes were asked for.</summary>
    internal static string AuthorConflictText(PrRef pr, PrReviewRow review, string holder, string branch, string baseName) =>
        $"pilot's review of {pr} passed at {CommitRefs.Short(review.Head)}{(review.Url is { Length: > 0 } url ? $" ({url})" : "")}, but {baseName} has moved and GitHub will not queue it until the base is merged in. "
        + $"No fixer was started, because you hold {branch} in {holder}: `git fetch origin` and `git merge origin/{baseName}` there, resolve any conflict so both sides stay, build, test and push plainly (never force); the node carries the pass to the new head and queues it.";
}
