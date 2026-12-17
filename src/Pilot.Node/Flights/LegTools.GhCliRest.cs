using System.Globalization;
using System.Text.Json;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// The PR and checks reads over REST (#1464). GraphQL and REST are separate buckets: while GitHub refuses GraphQL (its rate limit, primary or
/// secondary, or the node's own hold of #1403) core's REST budget still answers, so the merge path reads a PR, its mergeability and its CI
/// from here instead of reading nothing. Every parser is callable on a string, with the keys it reads in one constant.
/// </summary>
public sealed partial class GhCli
{
    /// <summary>The keys of <c>GET pulls/{n}</c> that <see cref="ParseRestPullRequest"/> reads; the PR list's entries carry <see cref="RestPullRequestListKeys"/>.</summary>
    internal const string RestPullRequestKeys = "number,state,merged_at,html_url,head,base,title,user,labels,draft,merge_commit_sha,mergeable,mergeable_state";

    /// <summary>The keys of each entry of <c>pulls?head=...&amp;state=all</c> that <see cref="ParseRestPullRequestList"/> reads (the list has no mergeability).</summary>
    internal const string RestPullRequestListKeys = "number,state,merged_at,html_url,head,base,title,user,labels,draft,merge_commit_sha";

    /// <summary>The endpoint of <c>GET pulls/{n}</c> of the repo gh runs in.</summary>
    internal static string RestPullRequestEndpoint(int number) => $"repos/{{owner}}/{{repo}}/pulls/{number.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>The endpoint of <c>GET pulls/{n}</c> of the repo <paramref name="repo"/> (<c>owner/name</c>).</summary>
    internal static string RestPullRequestEndpoint(string repo, int number) => $"repos/{repo}/pulls/{number.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>The endpoint listing the PRs (any state) whose head is <paramref name="branch"/> in the repo gh runs in, the branch escaped as <see cref="CiRunsEndpoint"/> escapes it.</summary>
    internal static string RestPullRequestListEndpoint(string branch) => $"repos/{{owner}}/{{repo}}/pulls?head={{owner}}:{Uri.EscapeDataString(branch)}&state=all&per_page=100";

    /// <summary>
    /// A PR as REST says it, as a <see cref="PullRequest"/> filled as both GraphQL reads fill it. Differences GraphQL has none of: a PR with
    /// <c>merged_at</c> is MERGED (REST says <c>closed</c>); <c>merge_commit_sha</c> of an open PR is its test merge, so it counts only once merged;
    /// <c>mergeable</c> true, false or null is MERGEABLE, CONFLICTING or UNKNOWN (and a <c>dirty</c> <c>mergeable_state</c> is CONFLICTING); a head
    /// repo that is gone or another repo's is a fork. <see cref="PullRequest.Rebaseable"/> stays null: <c>canBeRebased</c> is GraphQL's alone.
    /// </summary>
    internal static PullRequest ParseRestPullRequest(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return RestPullRequestOf(doc.RootElement);
    }

    /// <summary>The PR of a branch in <c>pulls?head=...&amp;state=all</c>'s answer: an open one first, else the newest (the highest number); null with none.</summary>
    internal static PullRequest? ParseRestPullRequestList(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
        {
            return null;
        }
        var all = doc.RootElement.EnumerateArray().Where(p => p.ValueKind == JsonValueKind.Object && p.TryGetProperty("number", out _)).ToList();
        var chosen = all.Where(p => TextOf(p, "state") == "open").OrderByDescending(p => p.GetProperty("number").GetInt32()).Cast<JsonElement?>().FirstOrDefault()
            ?? all.OrderByDescending(p => p.GetProperty("number").GetInt32()).Cast<JsonElement?>().FirstOrDefault();
        return chosen is { } pr ? RestPullRequestOf(pr) : null;
    }

    private static PullRequest RestPullRequestOf(JsonElement root)
    {
        var mergedAt = StampOf(root, "merged_at");
        var merged = mergedAt is not null;
        var state = merged ? "MERGED" : (TextOf(root, "state") ?? "").ToUpperInvariant();
        var mergeable = root.TryGetProperty("mergeable", out var m) && m.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? m.GetBoolean() ? "MERGEABLE" : "CONFLICTING"
            : "UNKNOWN";
        if (TextOf(root, "mergeable_state") == "dirty")
        {
            mergeable = "CONFLICTING";
        }
        root.TryGetProperty("head", out var head);
        root.TryGetProperty("base", out var baseRef);
        var headRepo = head.ValueKind == JsonValueKind.Object && head.TryGetProperty("repo", out var hr) ? hr : default;
        var baseRepo = baseRef.ValueKind == JsonValueKind.Object && baseRef.TryGetProperty("repo", out var br) ? br : default;
        return new PullRequest(root.GetProperty("number").GetInt32(), state,
            TextOf(head, "sha") ?? "", TextOf(root, "html_url") ?? "", mergeable,
            Title: TextOf(root, "title") ?? "",
            Author: root.TryGetProperty("user", out var user) ? TextOf(user, "login") ?? "" : "",
            Base: TextOf(baseRef, "ref") ?? "",
            Labels: root.TryGetProperty("labels", out var labels) && labels.ValueKind == JsonValueKind.Array
                ? [.. labels.EnumerateArray().Select(l => TextOf(l, "name")).OfType<string>()]
                : null,
            MergeCommit: merged ? TextOf(root, "merge_commit_sha") ?? "" : "",
            MergedAt: mergedAt,
            Draft: root.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.True,
            HeadRef: TextOf(head, "ref") ?? "",
            Fork: headRepo.ValueKind != JsonValueKind.Object || TextOf(headRepo, "full_name") != (baseRepo.ValueKind == JsonValueKind.Object ? TextOf(baseRepo, "full_name") : null));
    }

    /// <summary>The endpoint of a commit's check runs (the latest of each name, GitHub's default filter).</summary>
    internal static string RestCheckRunsEndpoint(string sha) => $"repos/{{owner}}/{{repo}}/commits/{sha}/check-runs?per_page=100";

    /// <summary>The endpoint of a commit's combined status (its latest status of each context).</summary>
    internal static string RestCommitStatusEndpoint(string sha) => $"repos/{{owner}}/{{repo}}/commits/{sha}/status?per_page=100";

    /// <summary>The keys of each entry of <c>check_runs</c> that <see cref="ParseRestChecks"/> reads.</summary>
    internal const string RestCheckRunKeys = "id,name,status,conclusion,html_url";

    /// <summary>The keys of each entry of <c>statuses</c> that <see cref="ParseRestChecks"/> reads.</summary>
    internal const string RestCommitStatusKeys = "context,state,target_url";

    /// <summary>
    /// The checks of a commit as <c>gh pr checks --json bucket,name,link</c> would list them (so <see cref="ParseChecks"/>,
    /// <see cref="ParseFailedChecks"/> and <see cref="FailedRuns"/> read both routes alike): each check run by its bucket, its name and its
    /// page (<c>.../actions/runs/&lt;run&gt;/job/&lt;job&gt;</c>), then each commit status by its state and target. Only the latest run of a
    /// name counts (the highest id), and a skipped one never hides a run that ran: a later run that skipped the job (DIR.Lib's build on a
    /// label event) would read a failed build as skipped (#885), so a name is skipping only when every run of it skipped. Empty (<c>[]</c>) with no checks; empty text when an answer is no JSON, or when either list is cut short (its
    /// <c>total_count</c> above the entries returned, more than a page), which reads as no answer: a check on a later page could be red.
    /// </summary>
    internal static string ParseRestChecks(string checkRunsJson, string statusJson)
    {
        try
        {
            var checks = new List<(string Bucket, string Name, string? Link)>();
            using (var runs = JsonDocument.Parse(checkRunsJson))
            {
                var latest = new Dictionary<string, (long Id, string Bucket, string? Link)>(StringComparer.Ordinal);
                var ran = new HashSet<string>(StringComparer.Ordinal);
                var order = new List<string>();
                if (runs.RootElement.TryGetProperty("check_runs", out var listed) && listed.ValueKind == JsonValueKind.Array)
                {
                    if (CutShort(runs.RootElement, listed))
                    {
                        return "";
                    }
                    foreach (var run in listed.EnumerateArray())
                    {
                        var name = TextOf(run, "name") ?? "";
                        var id = run.TryGetProperty("id", out var idElement) && idElement.TryGetInt64(out var value) ? value : 0;
                        var bucket = RunBucket(TextOf(run, "status"), TextOf(run, "conclusion"));
                        var skipped = bucket == "skipping";
                        var known = latest.TryGetValue(name, out var seen);
                        // A run that ran beats any skipped one, whatever their order; among runs alike, the latest counts.
                        if (known && (skipped && ran.Contains(name) || skipped == (seen.Bucket == "skipping") && seen.Id > id))
                        {
                            continue;
                        }
                        if (!known)
                        {
                            order.Add(name);
                        }
                        if (!skipped)
                        {
                            ran.Add(name);
                        }
                        latest[name] = (id, bucket, TextOf(run, "html_url"));
                    }
                }
                checks.AddRange(order.Select(n => (latest[n].Bucket, n, latest[n].Link)));
            }
            using (var combined = JsonDocument.Parse(statusJson))
            {
                if (combined.RootElement.TryGetProperty("statuses", out var statuses) && statuses.ValueKind == JsonValueKind.Array)
                {
                    if (CutShort(combined.RootElement, statuses))
                    {
                        return "";
                    }
                    checks.AddRange(statuses.EnumerateArray().Select(s => (StatusBucket(TextOf(s, "state")), TextOf(s, "context") ?? "", TextOf(s, "target_url"))));
                }
            }
            // Written by hand: reflection serialization is not AOT-safe.
            using var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartArray();
                foreach (var (bucket, name, link) in checks)
                {
                    writer.WriteStartObject();
                    writer.WriteString("bucket", bucket);
                    writer.WriteString("name", name);
                    writer.WriteString("link", link);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
            }
            return System.Text.Encoding.UTF8.GetString(buffer.ToArray());
        }
        catch (JsonException)
        {
            return "";
        }
    }

    // Whether a list's total_count says it has more entries than the page returned.
    private static bool CutShort(JsonElement root, JsonElement listed) =>
        root.TryGetProperty("total_count", out var total) && total.TryGetInt32(out var count) && count > listed.GetArrayLength();

    // A completed run by its conclusion, any run not completed pending: gh pr checks' buckets.
    private static string RunBucket(string? status, string? conclusion) =>
        status != "completed" ? "pending"
        : conclusion switch
        {
            "success" => "pass",
            "failure" or "timed_out" or "action_required" or "startup_failure" => "fail",
            "cancelled" => "cancel",
            "skipped" or "neutral" => "skipping",
            _ => "pending",
        };

    private static string StatusBucket(string? state) => state switch
    {
        "success" => "pass",
        "failure" or "error" => "fail",
        _ => "pending",
    };

    /// <summary>
    /// The PR of <paramref name="branch"/> over REST, after GraphQL refused (<paramref name="refused"/> is what it said); null with none. REST
    /// refused too is the GraphQL failure, as the reader fails today, its reset the earlier of GraphQL's and core's.
    /// </summary>
    private async Task<PullRequest?> RestPullRequestAsync(string repoPath, string branch, string refused, CancellationToken cancellationToken)
    {
        var (exit, output, error) = await GhAsync(["api", RestPullRequestListEndpoint(branch)], repoPath, cancellationToken);
        var message = $"gh could not read {branch}'s PR: {refused.Trim()}";
        if (exit != 0)
        {
            throw await FailedOverRestAsync(message, refused, $"gh could not read {branch}'s PR over REST: {(error.Trim().Length > 0 ? error : output).Trim()}", error, cancellationToken);
        }
        if (ParseRestPullRequestList(output) is not { } listed)
        {
            return null;
        }
        // The list has no mergeability: the PR itself has.
        return await RestPullRequestByNumberAsync(RestPullRequestEndpoint(listed.Number), repoPath, message, refused, cancellationToken);
    }

    private async Task<PullRequest> RestPullRequestByNumberAsync(string endpoint, string cwd, string message, string refused, CancellationToken cancellationToken)
    {
        var (exit, output, error) = await GhAsync(["api", endpoint], cwd, cancellationToken);
        if (exit != 0)
        {
            throw await FailedOverRestAsync(message, refused, $"{message} (REST: {(error.Trim().Length > 0 ? error : output).Trim()})", error, cancellationToken);
        }
        return ParseRestPullRequest(output);
    }

    /// <summary>PR <paramref name="number"/> of <paramref name="repo"/> over REST, after GraphQL refused.</summary>
    private Task<PullRequest> RestPullRequestOfAsync(string repo, int number, string refused, CancellationToken cancellationToken) =>
        RestPullRequestByNumberAsync(RestPullRequestEndpoint(repo, number), Path.GetTempPath(), $"gh could not read {repo}#{number}: {refused.Trim()}", refused, cancellationToken);

    // REST refused too (any rate limit) fails as the GraphQL refusal did, the reset being the earlier route's; REST failing otherwise says what it said.
    private async Task<FlightException> FailedOverRestAsync(string graphQlMessage, string refused, string restMessage, string restSaid, CancellationToken cancellationToken) =>
        GhBudget.IsRefusal(restSaid)
            ? new RateLimitedException(graphQlMessage, await ResetOfAsync(refused, cancellationToken, alsoCore: true))
            : GitHubReach.IsUnreachable(restSaid)
                ? new GitHubUnreachableException(restMessage)
                : new FlightException(restMessage);

    /// <summary>
    /// <c>gh pr checks --json &lt;fields&gt;</c>'s answer; while GraphQL is refused, the same answer rebuilt from REST (the PR's head, then its check
    /// runs and commit statuses, <see cref="ParseRestChecks"/>). When REST fails too the GraphQL answer is returned as it was, so each reader fails as it does today.
    /// </summary>
    private async Task<(string Output, string Error)> ChecksJsonAsync(string repoPath, int number, string fields, CancellationToken cancellationToken)
    {
        var (exit, output, error) = await GhAsync(["pr", "checks", number.ToString(CultureInfo.InvariantCulture), "--json", fields], repoPath, cancellationToken);
        if (exit != 0 && GhBudget.IsRefusal(error) && await RestChecksJsonAsync(repoPath, number, cancellationToken) is { } rest)
        {
            return (rest, "");
        }
        return (output, error);
    }

    private async Task<string?> RestChecksJsonAsync(string repoPath, int number, CancellationToken cancellationToken)
    {
        var (prExit, pr, _) = await GhAsync(["api", RestPullRequestEndpoint(number)], repoPath, cancellationToken);
        if (prExit != 0)
        {
            return null;
        }
        string sha;
        try
        {
            sha = ParseRestPullRequest(pr).Head;
        }
        catch (JsonException)
        {
            return null;
        }
        if (sha.Length == 0)
        {
            return null;
        }
        var (runsExit, runs) = await ReadRestPagesAsync(RestCheckRunsEndpoint(sha), "check_runs", repoPath, cancellationToken);
        var (statusExit, status) = await ReadRestPagesAsync(RestCommitStatusEndpoint(sha), "statuses", repoPath, cancellationToken);
        // Half an answer would read a red check as green: both or none.
        return runsExit == 0 && statusExit == 0 && ParseRestChecks(runs, status) is { Length: > 0 } json ? json : null;
    }

    /// <summary>The most pages of 100 a check list is read over (1000 entries); a head with more stays cut short, which reads as no answer.</summary>
    internal const int RestMaxPages = 10;

    /// <summary>
    /// A REST list answered as <c>{"total_count":N,"&lt;key&gt;":[...]}</c> read page by page (<c>&amp;page=2</c> and on) until its entries reach
    /// <c>total_count</c>, an empty page ends it, or <see cref="RestMaxPages"/> is read, and returned as one such object, so a head with more
    /// than 100 check runs (or commit statuses) reads whole. A page that fails or is no JSON fails the read; a list still short at the cap
    /// keeps its <c>total_count</c> above its entries, which <see cref="ParseRestChecks"/> reads as no answer.
    /// </summary>
    private async Task<(int Exit, string Output)> ReadRestPagesAsync(string endpoint, string key, string repoPath, CancellationToken cancellationToken)
    {
        var (exit, first, _) = await GhAsync(["api", endpoint], repoPath, cancellationToken);
        if (exit != 0)
        {
            return (exit, first);
        }
        var entries = new List<string>();
        var total = 0;
        var page = first;
        try
        {
            for (var number = 1; ; number++)
            {
                using (var doc = JsonDocument.Parse(page))
                {
                    var root = doc.RootElement;
                    total = root.TryGetProperty("total_count", out var count) && count.TryGetInt32(out var n) ? n : 0;
                    var before = entries.Count;
                    if (root.TryGetProperty(key, out var listed) && listed.ValueKind == JsonValueKind.Array)
                    {
                        entries.AddRange(listed.EnumerateArray().Select(e => e.GetRawText()));
                    }
                    if (number == 1 && total <= entries.Count)
                    {
                        // The whole list fits its page: as GitHub said it.
                        return (0, first);
                    }
                    if (entries.Count == before || entries.Count >= total || number >= RestMaxPages)
                    {
                        break;
                    }
                }
                var (nextExit, next, _) = await GhAsync(["api", $"{endpoint}&page={(number + 1).ToString(CultureInfo.InvariantCulture)}"], repoPath, cancellationToken);
                if (nextExit != 0)
                {
                    return (nextExit, next);
                }
                page = next;
            }
        }
        catch (JsonException)
        {
            return (0, first);
        }
        return (0, $"{{\"total_count\":{total.ToString(CultureInfo.InvariantCulture)},\"{key}\":[{string.Join(',', entries)}]}}");
    }
}
