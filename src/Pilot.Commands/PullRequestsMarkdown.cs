using System.Text;
using Pilot.Contracts;

namespace Pilot.Commands;

/// <summary>
/// <c>pilot prs</c>: every open PR of the repos pilot works in, grouped by org, then by repo, in <see cref="PullRequestsRow.OrgGroups"/>' order, each with
/// the label the node's merge-state reader gave it. As plain text for the terminal and as Markdown (tables) for
/// <c>--output-format markdown</c> and <c>rich</c>, the two carrying the same facts.
/// </summary>
internal static class PullRequestsMarkdown
{
    /// <summary>What the list says when there is nothing to list: no read yet, no PR at all, or none that needs the person.</summary>
    internal static string Empty(PullRequestsRow? row, bool needsMe)
    {
        if (row is null)
        {
            return "The node has not read the pull requests yet; pilot prs --refresh asks it to.\n";
        }
        var orgs = row.Orgs.Length > 0 ? string.Join(", ", row.Orgs) : "any repo pilot works in";
        return needsMe ? $"No pull requests need you in {orgs}.\n" : $"No open pull requests in {orgs}.\n";
    }

    /// <summary>The counts above the list: <c>7 open · 3 ready · 2 checks running · 1 conflicts</c>, a state with none left out.</summary>
    internal static string Summary(PullRequestsRow row) => row.Summary();

    /// <summary>How long ago, in the unit that reads shortest: <c>just now</c>, <c>5m ago</c>, <c>3h ago</c>, <c>2d ago</c>.</summary>
    internal static string Age(DateTimeOffset? then, DateTimeOffset now) => PullRequestsRow.Age(then, now);

    /// <summary>
    /// What a row whose review asks for changes offers: a flight's PR, its open review-changes card's Fix the review's findings (the row
    /// does not know the card's id, so it names the flight); any other PR, <c>pilot review fix</c>. Null for a row whose review passed or is not there.
    /// </summary>
    internal static string? Hint(PullRequestRow pr) =>
        PullRequestShown.Of(pr).Review != PullRequestReview.Changes ? null
        : pr.Flight is { } code ? $"review asks for changes: answer {code}'s review-changes card with Fix the review's findings (pilot cards lists it)"
        : $"review asks for changes: pilot review fix {pr.Repo}#{pr.Number}";

    private static string Peers(PullRequestsRow row, string? thisNode) => row.PeerCount(thisNode) is { Length: > 0 } peers ? $" · {peers}" : "";

    private static string Stamp(PullRequestsRow row, string repo, string? thisNode, DateTimeOffset now, string lead) =>
        row.ReadStamp(repo, thisNode, now) is { } words ? lead + words : "";

    private static string Review(PullRequestRow pr) => PullRequestShown.Of(pr).Review is { } review ? $"review {PullRequestReview.Word(review)}" : "";

    // The row's note (the read is rate-limited), then a line for each org that could not be read.
    private static string Errors(PullRequestsRow row, Func<string, string> text) =>
        (row.Note is { } note ? $"! {text(note)}\n" : "")
        + string.Concat(row.Errors.Select(e => $"! {text($"{e.Org}: {e.Message.ReplaceLineEndings(" ")}")}\n"));

    private static string Bullets(PullRequestsRow row) =>
        (row.Note is { } note ? $"- {Markdown.Text(note)}\n" : "")
        + string.Concat(row.Errors.Select(e => $"- {Markdown.Text($"{e.Org}: {e.Message.ReplaceLineEndings(" ")}")}\n"));

    // The row's note alone: the org's own errors are printed under the org.
    private static string NoteLine(PullRequestsRow row, Func<string, string> text, string bullet) => row.Note is { } note ? $"{bullet}{text(note)}\n" : "";

    /// <summary>
    /// The plain list: a line an org (its name and counts, its read error under it), a line a repo of it (its name and count)
    /// indented, and each repo's PRs indented under that with the label, flight, author, review and age.
    /// </summary>
    internal static string Plain(PullRequestsRow? row, bool needsMe, DateTimeOffset now, string? thisNode = null)
    {
        var orgs = row?.OrgGroups(needsMe) ?? [];
        if (row is null || orgs.All(o => o.Repos.Length == 0))
        {
            return Empty(row, needsMe) + (row is null ? "" : Errors(row, s => s));
        }
        var text = new StringBuilder();
        text.AppendLine($"{Summary(row)} · read {Age(row.ReadAt, now)}{Peers(row, thisNode)}");
        foreach (var org in orgs)
        {
            text.AppendLine($"{org.Org}  {org.Counts}");
            if (org.Error is { } error)
            {
                text.AppendLine($"  ! {error}");
            }
            foreach (var group in org.Repos)
            {
                text.AppendLine($"  {group.Repo}  {group.PullRequests.Length}{Stamp(row, group.Repo, thisNode, now, "  ")}");
                foreach (var pr in group.PullRequests)
                {
                    var more = new[] { pr.Flight, pr.Author, Review(pr), $"updated {Age(pr.UpdatedAt, now)}" }.Where(s => !string.IsNullOrEmpty(s));
                    text.AppendLine($"      #{pr.Number} {pr.Title}  {PullRequestShown.Of(pr).State}  {string.Join("  ", more)}");
                    if (Hint(pr) is { } hint)
                    {
                        text.AppendLine($"          -> {hint}");
                    }
                }
            }
        }
        text.Append(NoteLine(row, s => s, "! "));
        return text.ToString();
    }

    /// <summary>The Markdown list: a heading an org with its counts (its error under it), a sub-heading a repo, linked, and a table of its PRs, the PR's title the link.</summary>
    internal static string Build(PullRequestsRow? row, bool needsMe, DateTimeOffset now, string? thisNode = null)
    {
        var orgs = row?.OrgGroups(needsMe) ?? [];
        if (row is null || orgs.All(o => o.Repos.Length == 0))
        {
            return Empty(row, needsMe) + (row is null ? "" : Bullets(row));
        }
        var text = new StringBuilder();
        text.AppendLine("# pilot prs").AppendLine();
        text.AppendLine($"{Summary(row)} · read {Age(row.ReadAt, now)}{Peers(row, thisNode)}").AppendLine();
        foreach (var org in orgs)
        {
            text.AppendLine($"## [{Markdown.Text(org.Org)}](https://github.com/{org.Org}) · {org.Counts}").AppendLine();
            if (org.Error is { } error)
            {
                text.AppendLine($"- {Markdown.Text(error)}").AppendLine();
            }
            foreach (var group in org.Repos)
            {
                text.AppendLine($"### [{Markdown.Text(group.Repo)}](https://github.com/{group.Repo}) ({group.PullRequests.Length}){Markdown.Text(Stamp(row, group.Repo, thisNode, now, " · "))}").AppendLine();
                text.AppendLine("| State | PR | Flight | Author | Review | Updated |");
                text.AppendLine("| --- | --- | --- | --- | --- | --- |");
                foreach (var pr in group.PullRequests)
                {
                    var label = Markdown.Text($"#{pr.Number} {pr.Title}");
                    var link = $"[{label}]({(pr.Url.Contains(' ') ? $"<{pr.Url}>" : pr.Url)})";
                    var shown = PullRequestShown.Of(pr);
                    var review = shown.Review is null ? "" : pr.ReviewUrl is { } url ? $"[{PullRequestReview.Word(shown.Review)}]({url})" : PullRequestReview.Word(shown.Review);
                    text.AppendLine($"| {Markdown.Text(shown.State)} | {link} | {Markdown.Text(pr.Flight ?? "")} | {Markdown.Text(pr.Author ?? "")} | {review} | {Age(pr.UpdatedAt, now)} |");
                }
                text.AppendLine();
                // Under the table, a bullet a PR: a line between rows would end it.
                var hinted = false;
                foreach (var pr in group.PullRequests)
                {
                    if (Hint(pr) is { } hint)
                    {
                        text.AppendLine($"- #{pr.Number}: {Markdown.Text(hint)}");
                        hinted = true;
                    }
                }
                if (hinted)
                {
                    text.AppendLine();
                }
            }
        }
        text.Append(NoteLine(row, Markdown.Text, "- "));
        return text.ToString();
    }
}
