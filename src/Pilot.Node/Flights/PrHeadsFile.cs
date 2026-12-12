using System.Text.Json;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// The open PRs' head branches, kept as <c>pr-heads.json</c> in the node's data folder for the Claude Code status line (pilot #1809), which
/// reads the file on render instead of calling gh. Written whole and atomically after every read of <see cref="PullRequestWatch"/>; a
/// render never waits on the node. Open PRs only: a merged PR leaves the file. The shape is in <c>src/README.md</c>.
/// </summary>
public sealed class PrHeadsFile(string file)
{
    /// <summary>The file's version: raised when a reader of the old shape would misread the new one.</summary>
    public const int Version = 1;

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
    /// Writes <paramref name="row"/>'s repos and their open PRs by head branch. Null when written; else why it could not be, for the caller to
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
            var byRepo = row.PullRequests.Where(p => p.Head is { Length: > 0 }).GroupBy(p => p.Repo, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.OrdinalIgnoreCase);
            var repos = stamps.Keys.Concat(row.PullRequests.Select(p => p.Repo)).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();

            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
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
                    if (byRepo.TryGetValue(repo, out var prs))
                    {
                        // Two open PRs from one head name (forks): the most recently updated keeps it.
                        foreach (var group in prs.GroupBy(p => p.Head!, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal))
                        {
                            var pr = group.OrderByDescending(p => p.UpdatedAt ?? DateTimeOffset.MinValue).ThenByDescending(p => p.Number).First();
                            json.WriteStartObject(group.Key);
                            json.WriteNumber("number", pr.Number);
                            json.WriteString("url", pr.Url);
                            json.WriteString("checks", ChecksOf(pr));
                            json.WriteString("label", pr.Label);
                            json.WriteEndObject();
                        }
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
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ex.Message;
        }
    }
}
