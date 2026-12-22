using System.Text;
using Pilot.Contracts;

namespace Pilot.Commands;

/// <summary>
/// <c>pilot repos</c> as Markdown, for <c>--output-format markdown</c> and <c>rich</c>: the same repos as
/// <see cref="PilotCommand.Repos"/>, each a heading with its branch, state and flights, its worktrees and open PRs as
/// tables and what could not be read as a list.
/// </summary>
internal static class ReposMarkdown
{
    internal static string Build(IReadOnlyList<RepoStatus> rows, bool all, IReadOnlyList<FlightRow>? flights = null, TimeZoneInfo? zone = null, DateTimeOffset? now = null, ReposRow? read = null)
    {
        var failing = PilotCommand.FailingLine(read, now ?? DateTimeOffset.UtcNow) is { } said ? Markdown.Text(said) + "\n\n" : "";
        var shown = rows.Where(r => all || r.Tracked).ToList();
        // A read that failed with no row to show says nothing about which repos are tracked.
        if (rows.Count == 0 && read?.Failing is not null)
        {
            return failing;
        }
        if (shown.Count == 0)
        {
            return failing + (all ? "No repos.\n" : "No tracked repos; --all lists every repo.\n");
        }
        var text = new StringBuilder();
        text.Append(failing);
        text.AppendLine("# pilot repos").AppendLine();
        foreach (var repo in shown)
        {
            var sync = repo.Ahead is { } ahead && repo.Behind is { } behind
                ? $", ahead {ahead}, behind {behind} of {Markdown.Text(repo.DefaultBranch ?? "")}"
                : "";
            var untracked = repo.Tracked ? "" : ", untracked";
            text.AppendLine($"## {Markdown.Text(repo.Name)}").AppendLine();
            var state = repo.Unread ? "not read yet" : $"{Markdown.Text(repo.Branch ?? "(detached)")}, {(repo.Dirty ? "dirty" : "clean")}{sync}";
            text.AppendLine($"{state}, {repo.Flights} {(repo.Flights == 1 ? "flight" : "flights")}{untracked}").AppendLine();

            if (repo.Worktrees.Length > 0)
            {
                // The doing column only where a worktree's flight has a line, so a repo with none keeps its table as it was.
                var doingColumn = repo.Worktrees.Any(t => PilotCommand.DoingOf(flights, t.Flight) is not null);
                text.AppendLine(doingColumn ? "| Worktree | Flight | Doing | State | Files | Diff | Path |" : "| Worktree | Flight | State | Files | Diff | Path |");
                text.AppendLine(doingColumn ? "| --- | --- | --- | --- | --- | --- | --- |" : "| --- | --- | --- | --- | --- | --- |");
                foreach (var tree in repo.Worktrees)
                {
                    text.AppendLine($"| {Markdown.Text(tree.Branch ?? "(detached)")} | {Markdown.Text(tree.Flight ?? "")} | {(doingColumn ? Markdown.Text(PilotCommand.DoingOf(flights, tree.Flight) is { } doing ? DoingText.Said(doing, zone, now) : "") + " | " : "")}{(tree.Dirty ? "dirty" : "clean")} | {tree.Files} | +{tree.Added} -{tree.Removed} | {Markdown.Text(tree.Path)} |");
                }
                text.AppendLine();
            }

            if (repo.PullRequests.Length > 0)
            {
                text.AppendLine("| PR | Branch | Flight | State | Checks | Labels |");
                text.AppendLine("| --- | --- | --- | --- | --- | --- |");
                foreach (var pr in repo.PullRequests)
                {
                    var label = Markdown.Text($"#{pr.Number} {pr.Title}");
                    var link = string.IsNullOrEmpty(pr.Url) ? label : $"[{label}]({(pr.Url.Contains(' ') ? $"<{pr.Url}>" : pr.Url)})";
                    text.AppendLine($"| {link} | {Markdown.Text(pr.Head)} | {Markdown.Text(pr.Flight ?? "")} | {(pr.Draft ? "draft" : "ready")} | {Markdown.Text(pr.Checks ?? "")} | {Markdown.Text(string.Join(", ", pr.Labels))} |");
                }
                text.AppendLine();
            }

            if (repo.Errors.Length > 0)
            {
                foreach (var problem in repo.Errors)
                {
                    text.AppendLine($"- {Markdown.Text(problem.ReplaceLineEndings(" "))}");
                }
                text.AppendLine();
            }
        }
        return text.ToString();
    }
}
