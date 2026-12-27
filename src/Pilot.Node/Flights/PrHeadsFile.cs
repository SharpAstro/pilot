using System.Text.Json;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// The PRs' head branches (open, else merged or closed in the last 7 days), kept as <c>pr-heads.json</c> in the node's data folder for the Claude Code status line (pilot #1809), which
/// reads the file on render instead of calling gh. Written whole and atomically after every read of <see cref="PullRequestWatch"/>; a
/// render never waits on the node. Per head the open PR, else the most recently closed one of the last <see cref="ClosedWindow"/>, each with its <c>state</c>. The shape is in <c>src/README.md</c>.
/// </summary>
public sealed class PrHeadsFile(string file)
{
    /// <summary>The file's version: raised when a reader of the old shape would misread the new one.</summary>
    public const int Version = 2;

    /// <summary>How long a merged or closed PR stays in the file, counted from the write's time.</summary>
    public static readonly TimeSpan ClosedWindow = TimeSpan.FromDays(7);

    /// <summary>This node's machine name: the file's <c>node</c>, and the <c>readBy</c> of a repo with no stamp.</summary>
    public string Machine { get; init; } = "";

    /// <summary>The file, in <paramref name="dataFolder"/>.</summary>
    public static string FileIn(string dataFolder) => Path.Combine(dataFolder, "pr-heads.json");

    /// <summary>
    /// The word for a PR's checks: <c>failing</c> when one failed, <c>pending</c> while some run or a required one is still to report,
    /// <c>none</c> when it has no checks, else <c>passing</c>.
    /// </summary>
    public static string ChecksOf(PullRequestRow pr) =>
        pr.FailedCheck is not null || pr.Kind == PullRequestKind.ChecksFailed ? "failing"
        : pr.Kind is PullRequestKind.ChecksRunning or PullRequestKind.AwaitingCheck || pr.ChecksDone < pr.ChecksTotal ? "pending"
        : pr.ChecksTotal == 0 ? "none"
        : "passing";

    /// <summary>
    /// Writes <paramref name="row"/>'s repos and their PRs by head branch. Null when written; else why it could not be, for the caller to
    /// say, since a failed write never fails the read.
    /// </summary>
    public string? Save(PullRequestsRow row, DateTimeOffset now)
    {
        try
        {
            var stamps = new Dictionary<string, PullRequestRepoRead>(StringComparer.OrdinalIgnoreCase);
            foreach (var read in row.RepoReads)
            {
                stamps[read.Repo] = read;
            }
            // By a branch of the repo: a fork's may have the same name, and its PR is not that branch's.
            var byRepo = row.PullRequests.Where(p => p.Head is { Length: > 0 } && p.Fork != true).GroupBy(p => p.Repo, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.OrdinalIgnoreCase);
            var closedBy = row.Closed.Where(c => c.Head is { Length: > 0 } && c.Fork != true && c.ClosedAt is { } at && now - at <= ClosedWindow)
                .GroupBy(c => c.Repo, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.OrdinalIgnoreCase);
            var repos = stamps.Keys.Concat(row.PullRequests.Select(p => p.Repo)).Concat(closedBy.Keys).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();

            Directory.CreateDirectory(PathFolder.Of(Path.GetFullPath(file)));
            var temp = file + ".tmp";
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var json = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
            {
                json.WriteStartObject();
                json.WriteNumber("version", Version);
                json.WriteString("writtenAt", now);
                json.WriteString("node", Machine);
                json.WriteStartObject("repos");
                foreach (var repo in repos)
                {
                    var stamp = stamps.TryGetValue(repo, out var s) ? s : null;
                    json.WriteStartObject(repo);
                    json.WriteString("readAt", stamp?.ReadAt ?? row.ReadAt);
                    json.WriteString("readBy", stamp?.By ?? Machine);
                    json.WriteStartObject("heads");
                    var open = byRepo.TryGetValue(repo, out var prs) ? prs.GroupBy(p => p.Head ?? "", StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.Ordinal) : [];
                    var closed = closedBy.TryGetValue(repo, out var cs) ? cs.GroupBy(c => c.Head ?? "", StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.Ordinal) : [];
                    foreach (var head in open.Keys.Concat(closed.Keys).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
                    {
                        json.WriteStartObject(head);
                        if (open.TryGetValue(head, out var group))
                        {
                            // An open PR wins over a closed one; two open PRs from one branch (into two bases): the most recently updated keeps it.
                            var pr = group.OrderByDescending(p => p.UpdatedAt ?? DateTimeOffset.MinValue).ThenByDescending(p => p.Number).First();
                            json.WriteNumber("number", pr.Number);
                            json.WriteString("url", pr.Url);
                            json.WriteString("state", "open");
                            // A draft is still "open"; the flag lets the status line draw it apart from a ready PR (additive, so the version stays 2).
                            json.WriteBoolean("draft", pr.Draft);
                            json.WriteString("checks", ChecksOf(pr));
                            json.WriteString("label", pr.Label);
                        }
                        else
                        {
                            var pr = closed[head].OrderByDescending(c => c.ClosedAt).ThenByDescending(c => c.Number).First();
                            json.WriteNumber("number", pr.Number);
                            json.WriteString("url", pr.Url);
                            json.WriteString("state", pr.State);
                            if (pr.ClosedAt is { } closedAt)
                            {
                                json.WriteString("closedAt", closedAt);
                            }
                        }
                        json.WriteEndObject();
                    }
                    json.WriteEndObject();
                    json.WriteEndObject();
                }
                json.WriteEndObject();
                json.WriteEndObject();
            }
            AtomicFile.Replace(temp, file);
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }
}
