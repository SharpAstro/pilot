using System.Text.RegularExpressions;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

public sealed partial class PrReviews
{
    /// <summary>The For-you card of an open PR whose every linked issue is closed already (PIL1341, tianwen#2434 left open and conflicting after #2431 closed).</summary>
    public const string ClosedIssueKind = "pr-closed-issue";

    /// <summary>How long a PR's linked issues are left unread after a look: a review row is held long after its PR, and each look is GitHub calls.</summary>
    internal TimeSpan ClosedIssueReadEvery { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>How long a PR found not open (merged or closed) is left unlooked at: one look tells, and a reopened PR is rare.</summary>
    private static readonly TimeSpan NotOpenRecheck = TimeSpan.FromDays(1);

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> _notOpen = new(StringComparer.Ordinal);

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> _closedIssueRead = new(StringComparer.Ordinal);

    [GeneratedRegex(@"\b(?:close[sd]?|fix(?:e[sd])?|resolve[sd]?)\s*:?\s+(?:(?<repo>[\w.-]+/[\w.-]+))?#(?<n>\d+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ClosingKeyword();

    /// <summary>
    /// The issues <paramref name="review"/>'s PR closes: GitHub's closingIssuesReferences with the PR's state from the same read, else the closing
    /// keywords of its body (same repo only) with no state. Empty when none.
    /// </summary>
    private async Task<(int[] Issues, PrClosingIssues? Read)> ClosingIssuesOfAsync(PrReviewRow review, CancellationToken cancellationToken)
    {
        if (await github.ClosingIssuesAsync(review.ClonePath, review.Number, cancellationToken) is { } read)
        {
            return (read.Issues, read);
        }
        var body = await github.PullRequestBodyAsync(review.ClonePath, review.Number, cancellationToken) ?? "";
        return ([.. ClosingKeyword().Matches(body)
            .Where(m => !m.Groups["repo"].Success || string.Equals(m.Groups["repo"].Value, review.Repo, StringComparison.OrdinalIgnoreCase))
            .Select(m => int.Parse(m.Groups["n"].Value, System.Globalization.CultureInfo.InvariantCulture)).Distinct().Order()], null);
    }

    /// <summary>
    /// The issues PR <paramref name="review"/> closes when it is open and every one is closed already, else null (no linked issue, one still open
    /// or unread, one in another repo, the PR not open, or GitHub not answering: none of those is a reason to act). A PR found not open is
    /// remembered whatever its issues are, so the sweep does not read it again.
    /// </summary>
    private async Task<int[]?> AllClosedIssuesAsync(PrReviewRow review, CancellationToken cancellationToken)
    {
        var subject = Verbs.PrTarget(review.Repo, review.Number);
        try
        {
            var (issues, read) = await ClosingIssuesOfAsync(review, cancellationToken);
            if (read is not null)
            {
                // The state came with the issues: a merged or closed PR is done with here, before any issue is read.
                if (!read.Open)
                {
                    _notOpen[subject] = time.GetUtcNow();
                    return null;
                }
                _notOpen.TryRemove(subject, out _);
                if (read.Foreign is not null)
                {
                    return null;
                }
            }
            if (issues.Length == 0)
            {
                return null;
            }
            foreach (var issue in issues)
            {
                if (await github.IssueClosedAsync(review.ClonePath, issue, cancellationToken) != true)
                {
                    return null;
                }
            }
            if (read is not null)
            {
                return issues;
            }
            // Read from the body, so the state is not known yet: the PR read is the dearer call, made only for a PR whose issues are all closed.
            if (string.Equals((await github.PullRequestOfAsync(review.Repo, review.Number, cancellationToken)).State, "OPEN", StringComparison.OrdinalIgnoreCase))
            {
                _notOpen.TryRemove(subject, out _);
                return issues;
            }
            _notOpen[subject] = time.GetUtcNow();
            return null;
        }
        catch (FlightException)
        {
            return null;
        }
    }

    /// <summary>
    /// Whether the PR watch's own read already says <paramref name="review"/>'s PR is not open: its repo was read after the review started
    /// and the PR was not among the open ones. That read is made every minute anyway, so a merged or closed PR costs no call of its own,
    /// and nothing is kept: a PR reopened shows in the next read and is looked at again. <see cref="_notOpen"/> lives in memory only, so
    /// before this every node start read each review row it holds once more (DE1, 2026-11-30: 233 rows, ClosingIssuesAsync x238 in the
    /// quarter after the 23:32 restart, 662 GraphQL points, the account's hour down to 825 by 23:48).
    /// </summary>
    private bool NotOpenByPrWatch(PrReviewRow review)
    {
        if (state.PullRequests() is not { } read)
        {
            return false;
        }
        var readAt = read.RepoReads.Where(r => string.Equals(r.Repo, review.Repo, StringComparison.OrdinalIgnoreCase)).Select(r => (DateTimeOffset?)r.ReadAt).Max();
        return readAt is { } at && at > review.StartedAt
            && !read.PullRequests.Any(p => p.Number == review.Number && string.Equals(p.Repo, review.Repo, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The closed issues of an open PR whose closed issues are not all kept open already, else null: what no fixer starts on.</summary>
    private async Task<int[]?> UnkeptClosedIssuesAsync(PrReviewRow review, CancellationToken cancellationToken) =>
        await AllClosedIssuesAsync(review, cancellationToken) is { } issues && !AllKept(review, issues) ? issues : null;

    private static bool AllKept(PrReviewRow review, int[] issues) => issues.All(i => review.KeptClosedIssues?.Contains(i) == true);

    private static string IssueList(int[] issues) => string.Join(", ", issues.Select(i => $"#{i}"));

    /// <summary>
    /// Flags each open PR the node holds a review of, no flight owns, and whose every linked issue is closed, on one For-you card: Close the PR, or
    /// Keep it open. A kept PR is not flagged again for the same issues. Each PR is looked at every <see cref="ClosedIssueReadEvery"/> at most.
    /// </summary>
    private async Task FlagClosedIssuePullRequestsAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        foreach (var review in state.PrReviews().Where(r => r.State != PrReviewState.Reviewing).ToArray())
        {
            var subject = Verbs.PrTarget(review.Repo, review.Number);
            if (FlightOwns(review) || _notOpen.TryGetValue(subject, out var gone) && now - gone < NotOpenRecheck
                || _closedIssueRead.TryGetValue(subject, out var last) && now - last < ClosedIssueReadEvery
                || NotOpenByPrWatch(review))
            {
                continue;
            }
            _closedIssueRead[subject] = now;
            if (await AllClosedIssuesAsync(review, cancellationToken) is not { } issues)
            {
                continue;
            }
            var current = Of(PrRef.Of(review.Repo, review.Number)) ?? review;
            var key = $"{ClosedIssueKind}:{IssueList(issues)}";
            if (AllKept(current, issues) || current.Raised.Contains(key))
            {
                continue;
            }
            var named = IssueList(issues);
            var are = issues.Length > 1 ? "are" : "is";
            state.RaiseCard(CardBin.ForYou, ClosedIssueKind, subject, $"{review.Repo}#{review.Number}: every issue it closes ({named}) is closed already",
                $"{review.Title ?? $"{review.Repo}#{review.Number}"} is open, and {named} {are} closed. Close the PR, or keep it open if it is still wanted.",
                [new CardChoice { Label = "Close the PR", Verb = Verbs.ClosePr, Target = subject }, new CardChoice { Label = "Keep it open", Verb = Verbs.KeepPr, Target = subject }],
                link: review.Url, summary: $"{review.Repo}#{review.Number} is still open, though {named} {are} done already: nothing is left for it to fix.");
            state.PutPrReview(current with { Raised = [.. current.Raised, key] });
        }
    }

    /// <summary>Closes the PR with a comment naming the closed issue(s); refused when an issue is open again.</summary>
    private async Task<string> ClosePrAsync(PrRef pr, CancellationToken cancellationToken)
    {
        var review = Of(pr) ?? throw new FlightException($"the node holds no review of {pr}");
        if (FlightOwns(review))
        {
            throw new FlightException($"a flight owns {pr}: its own legs and landing close it");
        }
        var issues = await AllClosedIssuesAsync(review, cancellationToken) ?? throw new FlightException($"{pr} is not open with every issue it closes closed, so it is left as it is");
        var named = IssueList(issues);
        var are = issues.Length > 1 ? "are" : "is";
        await github.ClosePullRequestAsync(review.ClonePath, review.Number, $"Closed by pilot: {named} {are} closed already, so nothing is left for this PR to close.", cancellationToken);
        state.CloseCardsAbout(Verbs.PrTarget(pr.Repo, pr.Number), "the PR was closed", [ClosedIssueKind]);
        return $"closed {pr}: {named} {are} closed";
    }

    /// <summary>Remembers the closed issues the PR is kept open for, so it is not flagged again for them.</summary>
    private async Task<string> KeepPrAsync(PrRef pr, CancellationToken cancellationToken)
    {
        var review = Of(pr) ?? throw new FlightException($"the node holds no review of {pr}");
        var issues = await AllClosedIssuesAsync(review, cancellationToken) ?? [];
        state.PutPrReview(review with { KeptClosedIssues = [.. (review.KeptClosedIssues ?? []).Union(issues).Order()] });
        state.CloseCardsAbout(Verbs.PrTarget(pr.Repo, pr.Number), "the PR is kept open", [ClosedIssueKind]);
        return $"kept {pr} open{(issues.Length > 0 ? $" for {IssueList(issues)}" : "")}";
    }
}
