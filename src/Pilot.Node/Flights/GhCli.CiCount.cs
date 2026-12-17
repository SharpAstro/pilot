using System.Globalization;
using System.Text.Json;

namespace Pilot.Node.Flights;

/// <summary>A repo of the owner as the Actions count needs it: its name, its default branch and when it was last pushed to.</summary>
public sealed record CiRepo(string Name, string DefaultBranch, DateTimeOffset PushedAt);

/// <summary>A workflow run as the Actions count needs it; <see cref="Live"/> is every status but completed.</summary>
public sealed record CiCountRun(long Id, long WorkflowId, string Event, string Branch, string Head, string Status)
{
    public bool Live => Status != "completed";
}

/// <summary>A job of a run: whether it is live (queued, waiting, pending, in progress), skipped, or on a self-hosted runner.</summary>
public sealed record CiCountJob(string Status, string? Conclusion, bool SelfHosted)
{
    public bool Live => Status != "completed";

    public bool Skipped => Conclusion == "skipped";
}

/// <summary>
/// The REST reads behind the CI capacity count (PIL987): the owner's recently pushed repos, a repo's newest runs and a run's jobs. Each parser is
/// callable on a string, so a recorded answer of GitHub is its test.
/// </summary>
public sealed partial class GhCli
{
    /// <summary>The endpoint of the owner's repos, most recently pushed first (an organization; <see cref="CiUserReposEndpoint"/> is the answer for a user).</summary>
    internal static string CiOrgReposEndpoint(string owner) => $"orgs/{Uri.EscapeDataString(owner)}/repos?type=all&sort=pushed&direction=desc&per_page=100";

    /// <summary>The endpoint of a user's repos, most recently pushed first.</summary>
    internal static string CiUserReposEndpoint(string owner) => $"users/{Uri.EscapeDataString(owner)}/repos?type=owner&sort=pushed&direction=desc&per_page=100";

    /// <summary>A repo's newest workflow runs, any status: the live ones and the past ones the count measures them by, in one call.</summary>
    internal static string CiRepoRunsEndpoint(string repo) => $"repos/{repo}/actions/runs?per_page=50";

    /// <summary>A run's jobs in its latest attempt, which carry the labels that say a runner is self-hosted.</summary>
    internal static string CiRunJobsEndpoint(string repo, long run) => $"repos/{repo}/actions/runs/{run.ToString(CultureInfo.InvariantCulture)}/jobs?per_page=100";

    /// <summary>The repos of an owner's <see cref="CiOrgReposEndpoint"/> answer that are not archived or disabled; null when it is no JSON array.</summary>
    internal static CiRepo[]? ParseCiRepos(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return null;
            }
            return [.. doc.RootElement.EnumerateArray()
                .Where(r => r.ValueKind == JsonValueKind.Object && TextOf(r, "full_name") is { Length: > 0 } && !Flag(r, "archived") && !Flag(r, "disabled"))
                .Select(r => new CiRepo(TextOf(r, "full_name") ?? "", TextOf(r, "default_branch") ?? "main", StampOf(r, "pushed_at") ?? DateTimeOffset.MinValue))];
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The runs of <see cref="CiRepoRunsEndpoint"/>'s answer; null when it is no JSON with <c>workflow_runs</c>.</summary>
    internal static CiCountRun[]? ParseCiCountRuns(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("workflow_runs", out var runs) || runs.ValueKind != JsonValueKind.Array)
            {
                return null;
            }
            return [.. runs.EnumerateArray()
                .Where(r => r.ValueKind == JsonValueKind.Object && r.TryGetProperty("id", out var id) && id.TryGetInt64(out _))
                .Select(r => new CiCountRun(r.GetProperty("id").GetInt64(),
                    r.TryGetProperty("workflow_id", out var w) && w.TryGetInt64(out var wid) ? wid : 0,
                    TextOf(r, "event") ?? "", TextOf(r, "head_branch") ?? "", TextOf(r, "head_sha") ?? "", TextOf(r, "status") ?? ""))];
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The jobs of <see cref="CiRunJobsEndpoint"/>'s answer; null when it is no JSON with <c>jobs</c>. A job with the <c>self-hosted</c> label is on the person's own runner.</summary>
    internal static CiCountJob[]? ParseCiCountJobs(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("jobs", out var jobs) || jobs.ValueKind != JsonValueKind.Array)
            {
                return null;
            }
            return [.. jobs.EnumerateArray().Where(j => j.ValueKind == JsonValueKind.Object).Select(j => new CiCountJob(
                TextOf(j, "status") ?? "", TextOf(j, "conclusion"),
                j.TryGetProperty("labels", out var labels) && labels.ValueKind == JsonValueKind.Array
                    && labels.EnumerateArray().Any(l => l.ValueKind == JsonValueKind.String && string.Equals(l.GetString(), "self-hosted", StringComparison.OrdinalIgnoreCase))))];
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool Flag(JsonElement element, string name) => element.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    public async Task<CiRepo[]?> OwnerReposAsync(string owner, CancellationToken cancellationToken)
    {
        var (exit, output, _) = await RunAsync(["api", CiOrgReposEndpoint(owner)], AppContext.BaseDirectory, cancellationToken);
        if (exit != 0)
        {
            // Not an organization: a user's repos answer the same question.
            (exit, output, _) = await RunAsync(["api", CiUserReposEndpoint(owner)], AppContext.BaseDirectory, cancellationToken);
        }
        return exit == 0 ? ParseCiRepos(output) : null;
    }

    public async Task<CiCountRun[]?> RepoRunsAsync(string repo, CancellationToken cancellationToken)
    {
        var (exit, output, _) = await RunAsync(["api", CiRepoRunsEndpoint(repo)], AppContext.BaseDirectory, cancellationToken);
        return exit == 0 ? ParseCiCountRuns(output) : null;
    }

    public async Task<CiCountJob[]?> CiRunJobsAsync(string repo, long run, CancellationToken cancellationToken)
    {
        var (exit, output, _) = await RunAsync(["api", CiRunJobsEndpoint(repo, run)], AppContext.BaseDirectory, cancellationToken);
        return exit == 0 ? ParseCiCountJobs(output) : null;
    }
}
