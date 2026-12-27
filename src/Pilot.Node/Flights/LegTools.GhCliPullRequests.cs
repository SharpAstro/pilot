using System.Text.Json;
using Pilot.Contracts;
using Pilot.Node.Sessions;

namespace Pilot.Node.Flights;

public sealed partial class GhCli
{
    public async Task<PullRequest> CreateAsync(string repoPath, string branch, string baseBranch, string title, string body, CancellationToken cancellationToken)
    {
        var (exit, output, error) = await RunAsync(
            ["pr", "create", "--head", branch, "--base", baseBranch, "--title", title, "--body", body], repoPath, cancellationToken);
        if (exit != 0)
        {
            var said = (error.Trim().Length > 0 ? error : output).Trim();
            throw await FailedAsync($"gh could not open {branch}'s PR: {said}", said, cancellationToken);
        }
        return await PullRequestAsync(repoPath, branch, cancellationToken)
            ?? throw new FlightException($"gh opened {branch}'s PR but could not read it back: {output.Trim()}");
    }

    public async Task<int> OpenDraftAsync(string repoPath, string branch, string baseBranch, string title, string body, CancellationToken cancellationToken)
    {
        string[] args = ["pr", "create", "--draft", "--head", branch, "--base", baseBranch, "--title", title, "--body", body];
        var (exit, output, error) = await RunAsync(args, repoPath, cancellationToken);
        if (exit != 0 && error.Contains("draft", StringComparison.OrdinalIgnoreCase) && error.Contains("not supported", StringComparison.OrdinalIgnoreCase))
        {
            // A repo whose plan has no draft PRs (a private repo on GitHub Free): an ordinary PR runs the same checks.
            (exit, output, error) = await RunAsync([.. args.Where(a => a != "--draft")], repoPath, cancellationToken);
        }
        if (exit != 0)
        {
            var said = (error.Trim().Length > 0 ? error : output).Trim();
            throw await FailedAsync($"gh could not open {branch}'s draft PR: {said}", said, cancellationToken);
        }
        return (await PullRequestAsync(repoPath, branch, cancellationToken))?.Number
            ?? throw new FlightException($"gh opened {branch}'s draft PR but could not read it back: {output.Trim()}");
    }

    public async Task ClosePullRequestAsync(string repoPath, int number, string comment, CancellationToken cancellationToken)
    {
        var (exit, output, error) = await RunAsync(["pr", "close", number.ToString(System.Globalization.CultureInfo.InvariantCulture), "--comment", comment], repoPath, cancellationToken);
        var said = (error.Trim().Length > 0 ? error : output).Trim();
        // Closed already, or merged (a batch that landed fast-forwards the base to its PR's head), is the state wanted.
        if (exit != 0 && !said.Contains("already closed", StringComparison.OrdinalIgnoreCase) && !said.Contains("already merged", StringComparison.OrdinalIgnoreCase))
        {
            throw new FlightException($"gh could not close #{number}: {said}");
        }
    }

    public async Task<PullRequestSearch.Read> OpenPullRequestsInAsync(string[] repos, DateTimeOffset closedSince, CancellationToken cancellationToken)
    {
        var prs = new List<PullRequestRow>();
        var gone = new List<PullRequestSearch.GonePullRequest>();
        var closed = new List<ClosedPullRequest>();
        var cost = 0;
        var closedCost = 0;
        int? remaining = null;
        DateTimeOffset? resetAt = null;
        string? after = null, closedAfter = null;
        // The first call asks both searches; a later one only the search that still has pages, each by its own cursor.
        var openMore = true;
        var closedMore = true;
        for (var page = 0; page < MostPages; page++)
        {
            var askOpen = openMore;
            var askClosed = closedMore;
            List<string> args = ["api", "graphql", "-f", $"query={PullRequestSearch.Query}", "-f", $"q={PullRequestSearch.QueryFor(repos)}",
                "-f", $"c={PullRequestSearch.ClosedQueryFor(repos, closedSince)}", "-F", $"withOpen={(askOpen ? "true" : "false")}", "-F", $"withClosed={(askClosed ? "true" : "false")}"];
            if (askOpen && after is not null)
            {
                args.AddRange(["-f", $"after={after}"]);
            }
            if (askClosed && closedAfter is not null)
            {
                args.AddRange(["-f", $"closedAfter={closedAfter}"]);
            }
            // gh api needs no repo, so it runs where the node does.
            var counted = NodeTraffic.Shared.GhCalls.Now;
            var (exit, output, error) = Runner is { } run
                ? await run(args, AppContext.BaseDirectory, cancellationToken)
                : await RunAsync(args, AppContext.BaseDirectory, cancellationToken);
            if (exit != 0)
            {
                var said = (error.Trim().Length > 0 ? error : output).Trim();
                var message = $"gh could not search the PRs of {repos.Length} repos: {said}";
                throw await FailedAsync(message, said, cancellationToken);
            }
            PullRequestSearch.Page read;
            try
            {
                // The search already carries canBeRebased: only a PR that is mergeable yet not rebaseable makes the node ask what its base merges by.
                var rebasing = new HashSet<(string, string)>();
                foreach (var (repo, baseRef) in PullRequestSearch.NotRebaseable(output))
                {
                    if (await BaseOfRepoMergesByRebaseAsync(repo, baseRef, cancellationToken))
                    {
                        rebasing.Add((repo, baseRef));
                    }
                }
                read = PullRequestSearch.Parse(output, (repo, baseRef) => baseRef is not null && rebasing.Contains((repo, baseRef)));
            }
            catch (RateLimitedException ex)
            {
                throw new RateLimitedException(ex.Message, await ResetOfAsync(ex.Message, cancellationToken));
            }
            prs.AddRange(read.PullRequests);
            gone.AddRange(read.Gone);
            closed.AddRange(read.Closed);
            cost += read.Cost;
            if (!askOpen)
            {
                closedCost += read.Cost;
            }
            NodeTraffic.Shared.GhCalls.RecordCost("api graphql", "GhCli.OpenPullRequestsInAsync", read.Cost, counted);
            remaining = read.Remaining ?? remaining;
            resetAt = read.ResetAt ?? resetAt;
            if (read.Remaining is { } left)
            {
                // GitHub's own word on what is left, for every gh caller (#1403).
                NodeTraffic.Shared.GhBudget.Observe(left, null, read.ResetAt);
            }
            if (askOpen)
            {
                openMore = read.Next is not null;
                after = read.Next;
            }
            if (askClosed)
            {
                closedMore = read.ClosedNext is not null;
                closedAfter = read.ClosedNext;
            }
            if (!openMore && !closedMore)
            {
                break;
            }
        }
        return new PullRequestSearch.Read([.. prs], cost, remaining, resetAt, [.. gone]) { Closed = [.. closed], ClosedCost = closedCost };
    }

    /// <summary>
    /// The one reader of a failed gh call: GitHub's rate limit (primary or secondary) is a <see cref="RateLimitedException"/> carrying when
    /// it resets, anything else a plain <see cref="FlightException"/>; <paramref name="message"/> is kept whole either way, since callers
    /// and cards quote its words. A failure that only means GitHub cannot be reached (<see cref="GitHubReach.IsUnreachable"/>) is a
    /// <see cref="GitHubUnreachableException"/>. The PR reads go through GhAsync, so a gh timeout is one too ("gh timed out", passing on the
    /// merge path), where it used to surface as an OperationCanceledException.
    /// </summary>
    private async Task<FlightException> FailedAsync(string message, string said, CancellationToken cancellationToken) =>
        GhBudget.IsRefusal(said)
            ? new RateLimitedException(message, await ResetOfAsync(said, cancellationToken))
            : GitHubReach.IsUnreachable(said)
                ? new GitHubUnreachableException(message)
                : new FlightException(message);

    // A secondary limit is a short pause that has nothing to do with the hourly points, so its reset is unknown (the watch then waits
    // GhBudget.UnknownReset); only the primary limit comes back at the hourly reset.
    private async Task<DateTimeOffset?> ResetOfAsync(string said, CancellationToken cancellationToken, bool alsoCore = false) =>
        said.Contains("secondary", StringComparison.OrdinalIgnoreCase) ? null : await GraphQlResetAsync(said, cancellationToken, alsoCore);

    // When GraphQL's points come back, from the bucket GitHub enforces (#1305): the node's own held answer says its time in its text (no gh call);
    // otherwise the GraphQL probe's response headers, never /rate_limit's graphql figure, which is another bucket and was 14 minutes off.
    // With alsoCore (a read that tried REST after GraphQL refused), the earlier of that and /rate_limit's core reset, the right bucket for REST:
    // either route answers again then. Null when GitHub cannot say.
    private async Task<DateTimeOffset?> GraphQlResetAsync(string said, CancellationToken cancellationToken, bool alsoCore = false)
    {
        DateTimeOffset? graphQl = GhBudget.UntilIn(said);
        try
        {
            if (graphQl is null && FreshProbeReset() is { } known)
            {
                // RunAsync's refusal path just read the probe into the budget: its reset is the answer, so a refusal sends the probe once.
                graphQl = known;
            }
            if (graphQl is null)
            {
                // A refused probe exits non-zero but carries the headers on stdout, so read it whatever the exit code was.
                var (_, probed, _) = await GhAsync([.. GhBudget.ProbeArgs], AppContext.BaseDirectory, cancellationToken);
                graphQl = GhBudget.ParseProbe(probed)?.ResetAt;
            }
            if (!alsoCore)
            {
                return graphQl;
            }
            var (exit, output, _) = await GhAsync(["api", "rate_limit", "--jq", ".resources.core.reset"], AppContext.BaseDirectory, cancellationToken);
            DateTimeOffset? core = exit == 0 && long.TryParse(output.Trim(), out var epoch) ? DateTimeOffset.FromUnixTimeSeconds(epoch) : null;
            return graphQl is { } g && core is { } c ? (g < c ? g : c) : graphQl ?? core;
        }
        catch (Exception ex) when (ex is FlightException or IOException or System.ComponentModel.Win32Exception)
        {
            return graphQl;
        }
    }

    // The reset the probe wrote into the node's budget after the primary refusal now being read (within a minute of it), or null when none did
    // (a scripted Runner never writes the budget, so tests and any other path still probe).
    private static DateTimeOffset? FreshProbeReset()
    {
        var snapshot = NodeTraffic.Shared.GhBudget.Current;
        return snapshot is { PrimaryRefusedAt: { } refused, ReadAt: { } read, ResetAt: { } reset }
            && read >= refused && DateTimeOffset.UtcNow - refused < TimeSpan.FromMinutes(1) && reset > DateTimeOffset.UtcNow
            ? reset
            : null;
    }

    public async Task<MergedPullRequest[]?> MergedPullRequestsAsync(string repoPath, int limit, CancellationToken cancellationToken)
    {
        try
        {
            var (exit, output, _) = await RunAsync(["pr", "list", "--state", "merged", "--limit", limit.ToString(System.Globalization.CultureInfo.InvariantCulture), "--json", MergedPullRequestFields], repoPath, cancellationToken);
            if (exit != 0)
            {
                return null;
            }
            return ParseMergedPullRequests(output);
        }
        catch (Exception ex) when (ex is JsonException or IOException or System.ComponentModel.Win32Exception or FlightException)
        {
            return null;
        }
    }

    /// <summary>The <c>--json</c> list of <c>gh pr list --state merged</c> (<see cref="MergedPullRequestsAsync"/>).</summary>
    internal const string MergedPullRequestFields = "number,headRefName,headRefOid,isCrossRepository";

    /// <summary><see cref="MergedPullRequestFields"/>' answer; a PR with no head name or commit is left out, and so is a fork's, which came from no branch of the repo.</summary>
    internal static MergedPullRequest[] ParseMergedPullRequests(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return [.. doc.RootElement.EnumerateArray()
            .Where(p => !(p.TryGetProperty("isCrossRepository", out var cross) && cross.ValueKind == JsonValueKind.True))
            .Select(p => new MergedPullRequest(p.GetProperty("number").GetInt32(), p.GetProperty("headRefName").GetString() ?? "", p.GetProperty("headRefOid").GetString() ?? ""))
            .Where(p => p.HeadRef.Length > 0 && p.HeadOid.Length > 0)];
    }

    public async Task<PullRequestStatus[]> OpenPullRequestsAsync(string repoPath, CancellationToken cancellationToken)
    {
        var (exit, output, error) = await RunAsync(["pr", "list", "--state", "open", "--limit", "100", "--json", OpenPullRequestFields], repoPath, cancellationToken);
        if (exit != 0)
        {
            throw new FlightException($"gh could not list the PRs: {(error.Trim().Length > 0 ? error : output).Trim()}");
        }
        return ParseOpenPullRequests(output);
    }

    /// <summary>The <c>--json</c> list of <c>gh pr list --state open</c> (<see cref="OpenPullRequestsAsync"/>).</summary>
    internal const string OpenPullRequestFields = "number,title,isDraft,isCrossRepository,headRefName,url,statusCheckRollup,labels";

    /// <summary><see cref="OpenPullRequestFields"/>' answer, newest PR first.</summary>
    internal static PullRequestStatus[] ParseOpenPullRequests(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return [.. doc.RootElement.EnumerateArray()
            .Select(p => new PullRequestStatus
            {
                Number = p.GetProperty("number").GetInt32(),
                Title = p.GetProperty("title").GetString() ?? "",
                Head = p.GetProperty("headRefName").GetString() ?? "",
                Fork = p.TryGetProperty("isCrossRepository", out var cross) && cross.ValueKind == JsonValueKind.True ? true : null,
                Url = p.TryGetProperty("url", out var url) ? url.GetString() : null,
                Draft = p.TryGetProperty("isDraft", out var draft) && draft.ValueKind == JsonValueKind.True,
                Checks = p.TryGetProperty("statusCheckRollup", out var rollup) ? RollupStatus(rollup) : null,
                Labels = p.TryGetProperty("labels", out var labels) && labels.ValueKind == JsonValueKind.Array
                    ? [.. labels.EnumerateArray().Select(l => l.TryGetProperty("name", out var n) ? n.GetString() : null).OfType<string>()]
                    : [],
            })
            .OrderByDescending(p => p.Number)];
    }

    public async Task<string[]> PullRequestFilesAsync(string repoPath, int number, CancellationToken cancellationToken)
    {
        // The API, paginated: `gh pr view --json files` stops at the first 100 files, and a list cut short would read as no overlap.
        var (exit, output, error) = await RunAsync(["api", "--paginate", $"repos/{{owner}}/{{repo}}/pulls/{number}/files?per_page=100", "--jq", ".[].filename"], repoPath, cancellationToken);
        if (exit != 0)
        {
            throw new FlightException($"gh could not list the files of PR #{number}: {(error.Trim().Length > 0 ? error : output).Trim()}");
        }
        return [.. output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
    }

    /// <summary>
    /// Where a PR's <c>statusCheckRollup</c> stands, read as the PR row of the Pull requests page reads it (<see cref="HeldPullRequests"/>):
    /// only the latest run of each check counts (<see cref="RollupChecksOf"/>), in <see cref="CheckBucket"/>'s buckets, so a failed run
    /// that was re-run to success passes, and skipped and neutral runs count as passed, as GitHub's merge box and a flight's card have it.
    /// <see cref="ChoiceStatus.Failing"/> when any failed, <see cref="ChoiceStatus.Pending"/> while any runs, <see cref="ChoiceStatus.Passing"/>
    /// when there are checks and none failed or runs, null with none.
    /// </summary>
    public static string? RollupStatus(JsonElement rollup)
    {
        var buckets = RollupChecksOf(rollup);
        return buckets.Any(c => c.Bucket == "fail") ? ChoiceStatus.Failing
            : buckets.Any(c => c.Bucket == "pending") ? ChoiceStatus.Pending
            : buckets.Count > 0 ? ChoiceStatus.Passing
            : null;
    }

    public async Task<PullRequest> PullRequestOfAsync(string repo, int number, CancellationToken cancellationToken)
    {
        var (exit, output, error) = await GhAsync(
            ["pr", "view", number.ToString(System.Globalization.CultureInfo.InvariantCulture), "-R", repo, "--json", PullRequestByNumberFields],
            Path.GetTempPath(), cancellationToken);
        if (exit != 0)
        {
            var said = (error.Trim().Length > 0 ? error : output).Trim();
            // GraphQL refused: REST answers the same PR; a refusal there too fails as it does today.
            return GhBudget.IsRefusal(said)
                ? await RestPullRequestOfAsync(repo, number, said, cancellationToken)
                : throw await FailedAsync($"gh could not read {repo}#{number}: {said}", said, cancellationToken);
        }
        return ParsePullRequestByNumber(output);
    }

    public async Task<bool> MayPushAsync(string repo, CancellationToken cancellationToken)
    {
        var (exit, output, error) = await RunAsync(["api", $"repos/{repo}", "-q", ".permissions.push"], Path.GetTempPath(), cancellationToken);
        return exit == 0 ? output.Trim() == "true" : throw new FlightException($"gh could not say whether you may push to {repo}: {(error.Trim().Length > 0 ? error : output).Trim()}");
    }

    /// <summary>The <c>--json</c> list of <c>gh pr view &lt;number&gt; -R</c> (<see cref="PullRequestOfAsync"/>).</summary>
    internal const string PullRequestByNumberFields = "number,state,headRefOid,url,title,author,baseRefName,headRefName,isDraft,isCrossRepository,labels";

    /// <summary><see cref="PullRequestByNumberFields"/>' answer as a <see cref="PullRequest"/>; its list never asks for mergedAt.</summary>
    internal static PullRequest ParsePullRequestByNumber(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        return new PullRequest(root.GetProperty("number").GetInt32(), root.GetProperty("state").GetString() ?? "",
            root.GetProperty("headRefOid").GetString() ?? "", root.GetProperty("url").GetString() ?? "",
            Title: root.TryGetProperty("title", out var title) ? title.GetString() ?? "" : "",
            Author: root.TryGetProperty("author", out var author) && author.ValueKind == JsonValueKind.Object && author.TryGetProperty("login", out var login) ? login.GetString() ?? "" : "",
            Base: root.TryGetProperty("baseRefName", out var baseRef) ? baseRef.GetString() ?? "" : "",
            Labels: root.TryGetProperty("labels", out var labels) && labels.ValueKind == JsonValueKind.Array
                ? [.. labels.EnumerateArray().Select(l => TextOf(l, "name")).OfType<string>()]
                : null,
            Draft: root.TryGetProperty("isDraft", out var draft) && draft.ValueKind == JsonValueKind.True,
            HeadRef: root.TryGetProperty("headRefName", out var headRef) ? headRef.GetString() ?? "" : "",
            Fork: root.TryGetProperty("isCrossRepository", out var cross) && cross.ValueKind == JsonValueKind.True);
    }

    public async Task<PostedReview> PostReviewAsync(string repo, int number, string payload, CancellationToken cancellationToken)
    {
        // The one shape every profile's grant answers (Sam's shared/review-post.md): the path written out, the payload in a
        // file, nothing else in the call. The node runs it with no shell, so nothing here is quoted either.
        var (exit, output, error) = await RunAsync(
            ["api", "-X", "POST", $"repos/{repo}/pulls/{number.ToString(System.Globalization.CultureInfo.InvariantCulture)}/reviews", "--input", payload, "-q", ".id, .state, .html_url"],
            Path.GetTempPath(), cancellationToken);
        if (exit != 0)
        {
            throw new FlightException($"GitHub refused the review of {repo}#{number}: {(error.Trim().Length > 0 ? error : output).Trim()}");
        }
        // Not a FlightException: gh exited 0, so the review is on the PR, and a refusal would let it be posted again.
        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return lines is [var id, var state, var url, ..] && long.TryParse(id, System.Globalization.CultureInfo.InvariantCulture, out var review)
            ? new PostedReview(review, state, url)
            : throw new InvalidOperationException($"gh posted the review of {repo}#{number} but did not say which: {output.Trim()}");
    }

    public async Task<IReadOnlyList<ReviewOnPr>?> ReviewsOfAsync(string repo, int number, CancellationToken cancellationToken)
    {
        // The repo is written in the path, not the {owner}/{repo} placeholder, which gh fills from the folder it runs in.
        var (exit, output, error) = await RunAsync(
            ["api", $"repos/{repo}/pulls/{number.ToString(System.Globalization.CultureInfo.InvariantCulture)}/reviews", "--paginate", "--slurp"],
            Path.GetTempPath(), cancellationToken);
        if (exit != 0)
        {
            var said = (error.Trim().Length > 0 ? error : output).Trim();
            throw await FailedAsync($"gh could not list the reviews of {repo}#{number}: {said}", said, cancellationToken);
        }
        return ParseReviews(output);
    }

    public async Task<IReadOnlyDictionary<string, string>?> RepoPropertiesAsync(string repo, CancellationToken cancellationToken)
    {
        var (exit, output, error) = await RunAsync(["api", $"repos/{repo}/properties/values"], Path.GetTempPath(), cancellationToken);
        if (exit != 0)
        {
            var said = (error.Trim().Length > 0 ? error : output).Trim();
            // A rate limit is the one failure that is thrown; a 404, a repo outside an org or any other refusal is no answer.
            if (GhBudget.IsRefusal(said))
            {
                throw await FailedAsync($"gh could not read the properties of {repo}: {said}", said, cancellationToken);
            }
            return null;
        }
        return ParseProperties(output);
    }

    /// <summary>The <c>[{property_name, value}]</c> answer as name to value; a property with no string value (unset, null, a list) is left out.</summary>
    internal static IReadOnlyDictionary<string, string>? ParseProperties(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return null;
            }
            var found = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object
                    && item.TryGetProperty("property_name", out var name) && name.ValueKind == JsonValueKind.String && name.GetString() is { } key
                    && item.TryGetProperty("value", out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { } text)
                {
                    found[key] = text;
                }
            }
            return found;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The answer of <c>gh api repos/&lt;repo&gt;/pulls/&lt;n&gt;/reviews --paginate [--slurp]</c> as reviews: one array, or the array of pages
    /// <c>--slurp</c> makes. A review with no <c>submitted_at</c> (a pending one, not on the PR yet) is left out.
    /// </summary>
    internal static IReadOnlyList<ReviewOnPr> ParseReviews(string json)
    {
        var found = new List<ReviewOnPr>();
        using var doc = JsonDocument.Parse(json);
        Add(doc.RootElement);
        return found;

        void Add(JsonElement element)
        {
            if (element.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in element.EnumerateArray())
                {
                    Add(item);
                }
                return;
            }
            if (element.ValueKind != JsonValueKind.Object
                || !element.TryGetProperty("id", out var id) || !id.TryGetInt64(out var reviewId)
                || !element.TryGetProperty("submitted_at", out var submitted) || submitted.ValueKind != JsonValueKind.String
                || !DateTimeOffset.TryParse(submitted.GetString(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var at))
            {
                return;
            }
            string Text(string name) => element.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
            var login = element.TryGetProperty("user", out var user) && user.ValueKind == JsonValueKind.Object && user.TryGetProperty("login", out var l) && l.ValueKind == JsonValueKind.String ? l.GetString() ?? "" : "";
            found.Add(new ReviewOnPr(reviewId, Text("state"), Text("commit_id"), at, login, Text("html_url")));
        }
    }

    public async Task SetCommitStatusAsync(string repoPath, string sha, string state, string description, string? targetUrl, CancellationToken cancellationToken)
    {
        // gh fills {owner}/{repo} from the clone it runs in. GitHub keeps a description to 140 characters and refuses more.
        var args = new List<string>
        {
            "api", "-X", "POST", $"repos/{{owner}}/{{repo}}/statuses/{sha}",
            "-f", $"state={state}", "-f", $"context={PilotMarks.StatusContext}", "-f", $"description={Clip(description, 140)}",
        };
        if (targetUrl is { Length: > 0 })
        {
            args.AddRange(["-f", $"target_url={targetUrl}"]);
        }
        var (exit, output, error) = await RunAsync(args, repoPath, cancellationToken);
        if (exit != 0)
        {
            throw new FlightException($"GitHub refused the {PilotMarks.StatusContext} status on {CommitRefs.Short(sha)}: {(error.Trim().Length > 0 ? error : output).Trim()}");
        }
    }

    public Task<IReadOnlyList<PrComment>> PrCommentsAsync(string repoPath, int number, CancellationToken cancellationToken) => CommentsAsync("pr", repoPath, number, cancellationToken);

    internal const string ReviewThreadsQuery = "query($owner:String!,$name:String!,$number:Int!,$after:String){repository(owner:$owner,name:$name){pullRequest(number:$number){reviewThreads(first:100,after:$after){pageInfo{hasNextPage endCursor} nodes{id path line originalLine isResolved resolvedBy{login} comments(first:50){nodes{databaseId body createdAt author{login} authorAssociation pullRequestReview{databaseId}}}}}}}}";

    public async Task<IReadOnlyList<ReviewThread>?> ReviewThreadsAsync(string repoPath, int number, CancellationToken cancellationToken)
    {
        // Pages of 100 threads, followed to the end (at most 20 pages), so a PR with many threads is read whole.
        var all = new List<ReviewThread>();
        string? after = null;
        for (var page = 0; page < 20; page++)
        {
            List<string> args = ["api", "graphql", "-F", "owner={owner}", "-F", "name={repo}", "-F", $"number={number.ToString(System.Globalization.CultureInfo.InvariantCulture)}"];
            if (after is not null)
            {
                args.AddRange(["-f", $"after={after}"]);
            }
            args.AddRange(["-f", $"query={ReviewThreadsQuery}"]);
            var (exit, output, error) = await GhAsync([.. args], repoPath, cancellationToken);
            if (exit != 0)
            {
                var said = (error.Trim().Length > 0 ? error : output).Trim();
                throw await FailedAsync($"gh could not read the review threads of #{number}: {said}", said, cancellationToken);
            }
            all.AddRange(ParseReviewThreads(output) ?? throw new FlightException($"gh answered the review threads of #{number} with something unreadable"));
            after = NextThreadsCursor(output);
            if (after is null)
            {
                break;
            }
        }
        return all;
    }

    /// <summary>The cursor of the next page of <see cref="ReviewThreadsQuery"/>'s answer; null on the last page.</summary>
    internal static string? NextThreadsCursor(string json)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            return doc.RootElement.TryGetProperty("data", out var data) && data.TryGetProperty("repository", out var repo) && repo.TryGetProperty("pullRequest", out var pr)
                && pr.TryGetProperty("reviewThreads", out var threads) && threads.TryGetProperty("pageInfo", out var info)
                && info.TryGetProperty("hasNextPage", out var more) && more.ValueKind == System.Text.Json.JsonValueKind.True
                && info.TryGetProperty("endCursor", out var cursor) && cursor.ValueKind == System.Text.Json.JsonValueKind.String ? cursor.GetString() : null;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary><see cref="ReviewThreadsQuery"/>'s answer; null when it holds no pull request's threads.</summary>
    internal static IReadOnlyList<ReviewThread>? ParseReviewThreads(string json)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("data", out var data) || !data.TryGetProperty("repository", out var repo) || repo.ValueKind != System.Text.Json.JsonValueKind.Object
                || !repo.TryGetProperty("pullRequest", out var pr) || pr.ValueKind != System.Text.Json.JsonValueKind.Object
                || !pr.TryGetProperty("reviewThreads", out var threads) || !threads.TryGetProperty("nodes", out var nodes) || nodes.ValueKind != System.Text.Json.JsonValueKind.Array)
            {
                return null;
            }
            var found = new List<ReviewThread>();
            foreach (var t in nodes.EnumerateArray())
            {
                var comments = new List<ReviewThreadComment>();
                if (t.TryGetProperty("comments", out var cs) && cs.TryGetProperty("nodes", out var cn) && cn.ValueKind == System.Text.Json.JsonValueKind.Array)
                {
                    foreach (var c in cn.EnumerateArray())
                    {
                        var at = c.TryGetProperty("createdAt", out var ca) && DateTimeOffset.TryParse(ca.GetString(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var parsed) ? parsed : default;
                        comments.Add(new ReviewThreadComment(
                            LongOf(c, "databaseId") ?? 0,
                            c.TryGetProperty("author", out var a) && a.ValueKind == System.Text.Json.JsonValueKind.Object && a.TryGetProperty("login", out var l) ? l.GetString() ?? "" : "",
                            c.TryGetProperty("body", out var b) ? b.GetString() ?? "" : "",
                            at,
                            c.TryGetProperty("pullRequestReview", out var rv) && rv.ValueKind == System.Text.Json.JsonValueKind.Object ? LongOf(rv, "databaseId") : null,
                            TextOf(c, "authorAssociation")));
                    }
                }
                found.Add(new ReviewThread(
                    t.TryGetProperty("id", out var id) ? id.GetString() ?? "" : "",
                    t.TryGetProperty("path", out var p) ? p.GetString() ?? "" : "",
                    LongOf(t, "line") is { } ln ? (int)ln : null,
                    LongOf(t, "originalLine") is { } ol ? (int)ol : null,
                    t.TryGetProperty("isResolved", out var ir) && ir.ValueKind == System.Text.Json.JsonValueKind.True,
                    t.TryGetProperty("resolvedBy", out var rb) && rb.ValueKind == System.Text.Json.JsonValueKind.Object && rb.TryGetProperty("login", out var rl) ? rl.GetString() : null,
                    comments));
            }
            return found;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }

        static long? LongOf(System.Text.Json.JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.Number && v.TryGetInt64(out var n) ? n : null;
    }

    public Task<IReadOnlyList<PrComment>> IssueCommentsAsync(string repoPath, int number, CancellationToken cancellationToken) => CommentsAsync("issue", repoPath, number, cancellationToken);

    private async Task<IReadOnlyList<PrComment>> CommentsAsync(string noun, string repoPath, int number, CancellationToken cancellationToken)
    {
        var (exit, output, error) = await RunAsync([noun, "view", number.ToString(System.Globalization.CultureInfo.InvariantCulture), "--json", "comments"], repoPath, cancellationToken);
        if (exit != 0)
        {
            throw new FlightException($"gh could not read the comments of #{number}: {(error.Trim().Length > 0 ? error : output).Trim()}");
        }
        var found = new List<PrComment>();
        using var doc = System.Text.Json.JsonDocument.Parse(output);
        if (doc.RootElement.TryGetProperty("comments", out var comments) && comments.ValueKind == System.Text.Json.JsonValueKind.Array)
        {
            foreach (var c in comments.EnumerateArray())
            {
                var login = c.TryGetProperty("author", out var a) && a.ValueKind == System.Text.Json.JsonValueKind.Object && a.TryGetProperty("login", out var l) ? l.GetString() ?? "" : "";
                var body = c.TryGetProperty("body", out var b) ? b.GetString() ?? "" : "";
                if (c.TryGetProperty("createdAt", out var t) && DateTimeOffset.TryParse(t.GetString(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var at))
                {
                    found.Add(new PrComment(login, body, at, TextOf(c, "authorAssociation")));
                }
            }
        }
        return found;
    }
}
