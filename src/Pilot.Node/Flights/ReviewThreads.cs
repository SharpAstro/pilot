using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>A reply on a finding's review thread, with the stable key the node records once it has told a fixer of it (<c>comment:&lt;databaseId&gt;</c>).</summary>
public sealed record ThreadReply(string Key, string Author, string Body, DateTimeOffset At);

/// <summary>
/// The review thread of one inline finding: the replies after the finding's own comment, and whether the thread is resolved and by whom.
/// <see cref="ResolvedKey"/> (<c>resolved:&lt;thread id&gt;</c>) is null for an open thread.
/// </summary>
public sealed record FindingThread(PrFinding Finding, IReadOnlyList<ThreadReply> Replies, bool Resolved, string? ResolvedBy, string? ResolvedKey)
{
    /// <summary>True when there is anything to tell a fixer: a reply, or a resolution.</summary>
    public bool HasNews => Replies.Count > 0 || Resolved;
}

/// <summary>Matches the review threads GitHub holds to the inline findings a review posted (pilot #1970).</summary>
public static class ReviewThreads
{
    /// <summary>
    /// For each inline finding of <paramref name="review"/>, the thread whose first comment is the finding's own: it belongs to the posted review
    /// (<see cref="PrReviewRow.PostedId"/>; when that is null, path, line and body alone decide), on the same path, the same line (or original line)
    /// and with the finding's body (whitespace runs counted as one space). A finding with no such thread is left out. A reply counts when its
    /// writer has a say in the repo (<see cref="RepoVoices"/>) or is the one the review was posted as; anybody else's is left out.
    /// </summary>
    public static IReadOnlyList<FindingThread> Match(PrReviewRow review, IReadOnlyList<ReviewThread>? threads)
    {
        if (threads is not { Count: > 0 })
        {
            return [];
        }
        var matched = new List<FindingThread>();
        foreach (var finding in review.Findings.Where(f => f.Inline))
        {
            foreach (var thread in threads)
            {
                if (thread.Comments.Count == 0 || thread.Comments[0] is not { } first || !Is(review, finding, thread, first))
                {
                    continue;
                }
                var replies = thread.Comments.Skip(1).Where(c => RepoVoices.HaveASay(c.Association) || string.Equals(c.Author, first.Author, StringComparison.OrdinalIgnoreCase)).Select(c => new ThreadReply($"comment:{c.DatabaseId}", c.Author, c.Body, c.CreatedAt)).ToArray();
                matched.Add(new FindingThread(finding, replies, thread.IsResolved, thread.IsResolved ? thread.ResolvedBy ?? "" : null, thread.IsResolved ? $"resolved:{thread.Id}" : null));
                break;
            }
        }
        return matched;
    }

    private static bool Is(PrReviewRow review, PrFinding finding, ReviewThread thread, ReviewThreadComment first) =>
        (review.PostedId is not { } posted || first.ReviewId == posted)
        && string.Equals(thread.Path, finding.Path, StringComparison.Ordinal)
        && (thread.Line == finding.Line || thread.OriginalLine == finding.Line)
        && string.Equals(Plain(first.Body), Plain(finding.Body), StringComparison.Ordinal);

    /// <summary>A body with its whitespace runs (line endings included) as single spaces, so GitHub's own re-wrapping of a comment does not hide its thread.</summary>
    private static string Plain(string body) => string.Join(' ', body.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}
