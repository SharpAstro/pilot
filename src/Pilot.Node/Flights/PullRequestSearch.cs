using System.Globalization;
using System.Text.Json;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// The GraphQL search that reads the open PRs of the repos pilot works in (<c>search(query:"is:pr is:open repo:a/b repo:c/d",
/// type:ISSUE)</c>, paged), the repos batched into as few queries as GitHub's query length limit allows, and what the node makes of
/// its answer: a <see cref="PullRequestRow"/> each, its merge state read by <see cref="GhCli.ReadMergeState"/>, the reader a
/// flight's card uses; and what the read cost, as GitHub's <c>rateLimit</c> says it. Never an <c>org:</c> search: that reads every
/// repo of an org, pilot's or not.
/// </summary>
public static class PullRequestSearch
{
    /// <summary>How many PRs a page holds: each carries up to 100 checks, and GitHub caps the nodes one query may ask for.</summary>
    public const int PageSize = 30;

    /// <summary>
    /// The longest search query GitHub takes: "Queries longer than 256 characters are not supported" (docs: troubleshooting search
    /// queries). Counted over the whole query, qualifiers too, to be safe: the docs leave qualifiers out of it, but nothing says
    /// how a longer one is cut.
    /// </summary>
    public const int MaxQueryLength = 256;

    private const string QueryHead = "is:pr is:open";

    /// <summary>The search query for <paramref name="repos"/> (<c>owner/name</c>): <c>is:pr is:open repo:a/b repo:c/d</c>.</summary>
    public static string QueryFor(IEnumerable<string> repos) => string.Concat(repos.Select(r => $" repo:{r}").Prepend(QueryHead));

    /// <summary>The closed search's query for <paramref name="repos"/>: <c>is:pr closed:&gt;=2026-12-06 repo:a/b</c>, the UTC date of <paramref name="since"/>.</summary>
    public static string ClosedQueryFor(IEnumerable<string> repos, DateTimeOffset since) =>
        string.Concat(repos.Select(r => $" repo:{r}").Prepend(ClosedHead(since)));

    private static string ClosedHead(DateTimeOffset since) => $"is:pr closed:>={since.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}";

    /// <summary>
    /// <paramref name="repos"/> in batches, in order, each of which makes a query (<see cref="QueryFor"/>) of at most
    /// <see cref="MaxQueryLength"/> characters; the closed query's head is longer, so it is the one counted. A repo is in one batch; one whose own query is longer than the limit is a batch alone
    /// (GitHub will say what it makes of that), never dropped.
    /// </summary>
    public static string[][] Batches(IEnumerable<string> repos)
    {
        // The closed query's head is "is:pr closed:>=yyyy-MM-dd": the longer of the two, so one bound serves both texts.
        var head = Math.Max(QueryHead.Length, ClosedHead(DateTimeOffset.UnixEpoch).Length);
        var batches = new List<List<string>>();
        var length = 0;
        foreach (var repo in repos.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var added = " repo:".Length + repo.Length;
            if (batches.Count == 0 || length + added > MaxQueryLength)
            {
                batches.Add([]);
                length = head;
            }
            batches[^1].Add(repo);
            length += added;
        }
        return [.. batches.Select(b => b.ToArray())];
    }

    // labels(first:20) is a small connection inside a PR node that already carries commits(last:1) and contexts(first:100): GitHub
    // prices a query by its connections' requests divided by 100, so the 30 PRs of a page add 30 requests to the many thousands the
    // checks make and the cost stays at its rounded point per page (a page's cost is read back from rateLimit, never assumed).
    //
    // The closed search (aliased closed, #1820) asks the few fields a recent PR needs and no checks or labels. A call asks the open search
    // while $withOpen, the closed while $withClosed: the first call both, a later one only the search that still has pages.
    public const string Query = "query($q:String!,$after:String,$c:String!,$closedAfter:String,$withOpen:Boolean!,$withClosed:Boolean!){rateLimit{cost remaining resetAt} "
        + "closed:search(query:$c,type:ISSUE,first:100,after:$closedAfter)@include(if:$withClosed){pageInfo{hasNextPage endCursor} nodes{... on PullRequest{number state url isCrossRepository headRefName closedAt mergedAt repository{nameWithOwner}}}} "
        + "search(query:$q,type:ISSUE,first:30,after:$after)@include(if:$withOpen){issueCount pageInfo{hasNextPage endCursor} "
        + "nodes{... on PullRequest{number state title url repository{nameWithOwner} author{login} isDraft isCrossRepository createdAt updatedAt headRefName baseRefName labels(first:20){nodes{name}} "
        + "mergeable canBeRebased mergeStateStatus reviewDecision isInMergeQueue mergeQueueEntry{position} autoMergeRequest{enabledAt} "
        + "commits(last:1){nodes{commit{oid statusCheckRollup{state contexts(first:100){nodes{__typename "
        + "... on CheckRun{name status conclusion detailsUrl startedAt completedAt checkSuite{workflowRun{workflow{name}}}} ... on StatusContext{context state targetUrl createdAt}}}}}}}}}}}";

    /// <summary>
    /// A page of the answer: its PRs, the cursor of the next page when there is one, and GitHub's <c>rateLimit</c> for it: what the
    /// page cost, how many points are left of the hour's and when they come back (null for an answer with no <c>rateLimit</c>).
    /// </summary>
    public sealed record Page(PullRequestRow[] PullRequests, string? Next, int Cost = 0, int? Remaining = null, DateTimeOffset? ResetAt = null, GonePullRequest[]? Gone = null)
    {
        /// <summary>The PRs the search listed whose own state is not OPEN (the index lags a merge): never rows, named here so the watch drops them too.</summary>
        public GonePullRequest[] Gone { get; init; } = Gone ?? [];

        /// <summary>The PRs the closed search listed on this page, merged or closed.</summary>
        public ClosedPullRequest[] Closed { get; init => field = value ?? []; } = [];

        /// <summary>The cursor of the closed search's next page; null when it has none (or was not asked).</summary>
        public string? ClosedNext { get; init; }
    }

    /// <summary>A PR the search index still lists as open while GitHub's own state for it is <paramref name="State"/> (MERGED or CLOSED).</summary>
    public sealed record GonePullRequest(string Repo, int Number, string State);

    /// <summary>What one batch's search read, over all its pages: the PRs, what it cost in GraphQL points, and the rate limit as its last page left it.</summary>
    public sealed record Read(PullRequestRow[] PullRequests, int Cost, int? Remaining, DateTimeOffset? ResetAt, GonePullRequest[]? Gone = null)
    {
        /// <summary>The PRs the search listed that are no longer open, over all its pages.</summary>
        public GonePullRequest[] Gone { get; init; } = Gone ?? [];

        /// <summary>The PRs merged or closed since the bound, over all its pages.</summary>
        public ClosedPullRequest[] Closed { get; init => field = value ?? []; } = [];

        /// <summary>The points of the calls that asked only for closed PRs: what the closed PRs added (the first call costs what it did alone).</summary>
        public int ClosedCost { get; init; }
    }

    /// <summary>Reads one page of the search's answer.</summary>
    /// <exception cref="RateLimitedException">GitHub's error is its rate limit.</exception>
    /// <exception cref="FlightException">The answer is no search result: GitHub's errors, or not JSON.</exception>
    public static Page Parse(string json, Func<string, string?, bool>? baseRebases = null)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var hasSearch = false;
            JsonElement data = default, search = default, closedSearch = default;
            if (root.TryGetProperty("data", out data) && data.ValueKind == JsonValueKind.Object)
            {
                hasSearch = data.TryGetProperty("search", out search) && search.ValueKind == JsonValueKind.Object;
                // A page that asked only the open search, or whose answer has no closed search, reads no closed PRs.
                _ = data.TryGetProperty("closed", out closedSearch);
            }
            if (!hasSearch && closedSearch.ValueKind != JsonValueKind.Object)
            {
                var list = root.TryGetProperty("errors", out var found) && found.ValueKind == JsonValueKind.Array ? found.EnumerateArray().ToArray() : null;
                var errors = list is not null ? string.Join("; ", list.Select(e => Text(e, "message")).OfType<string>()) : "no search in the answer";
                var message = $"GitHub's search said: {errors}";
                throw list?.Any(e => Text(e, "type") == "RATE_LIMITED") == true ? new RateLimitedException(message, null) : new FlightException(message);
            }
            var prs = new List<PullRequestRow>();
            var gone = new List<GonePullRequest>();
            if (hasSearch && search.TryGetProperty("nodes", out var nodes) && nodes.ValueKind == JsonValueKind.Array)
            {
                // A node that is no PR (an issue, or one GitHub would not show) is an empty object. A PR node whose own state is not OPEN
                // (read live, while the search index lags a merge) is no row: it is named in Gone.
                foreach (var node in nodes.EnumerateArray())
                {
                    if (Text(node, "state") is { } nodeState && nodeState != "OPEN"
                        && node.TryGetProperty("repository", out var goneRepo) && Text(goneRepo, "nameWithOwner") is { } repoName
                        && node.TryGetProperty("number", out var goneNumber) && goneNumber.TryGetInt32(out var number))
                    {
                        gone.Add(new GonePullRequest(repoName, number, nodeState));
                    }
                    else if (Row(node, baseRebases) is { } row)
                    {
                        prs.Add(row);
                    }
                }
            }
            JsonElement info = default;
            var more = hasSearch && search.TryGetProperty("pageInfo", out info) && info.ValueKind == JsonValueKind.Object
                && info.TryGetProperty("hasNextPage", out var has) && has.ValueKind == JsonValueKind.True;
            var closed = new List<ClosedPullRequest>();
            string? closedNext = null;
            if (closedSearch.ValueKind == JsonValueKind.Object)
            {
                if (closedSearch.TryGetProperty("nodes", out var closedNodes) && closedNodes.ValueKind == JsonValueKind.Array)
                {
                    closed.AddRange(closedNodes.EnumerateArray().Select(ClosedRow).OfType<ClosedPullRequest>());
                }
                closedNext = closedSearch.TryGetProperty("pageInfo", out var closedInfo) && closedInfo.ValueKind == JsonValueKind.Object
                    && closedInfo.TryGetProperty("hasNextPage", out var closedHas) && closedHas.ValueKind == JsonValueKind.True
                    ? Text(closedInfo, "endCursor") : null;
            }
            var cost = 0;
            int? remaining = null;
            DateTimeOffset? resetAt = null;
            if (data.TryGetProperty("rateLimit", out var limit) && limit.ValueKind == JsonValueKind.Object)
            {
                cost = limit.TryGetProperty("cost", out var c) && c.TryGetInt32(out var points) ? points : 0;
                remaining = limit.TryGetProperty("remaining", out var r) && r.TryGetInt32(out var left) ? left : null;
                resetAt = Time(limit, "resetAt");
            }
            return new Page([.. prs], more ? Text(info, "endCursor") : null, cost, remaining, resetAt, [.. gone]) { Closed = [.. closed], ClosedNext = closedNext };
        }
        catch (JsonException ex)
        {
            throw new FlightException($"GitHub's search answered no JSON: {ex.Message}");
        }
    }

    /// <summary>
    /// The (repo, base branch) of each PR of a page that GitHub calls mergeable yet not rebaseable (<c>canBeRebased</c> false): the only
    /// ones whose base the reader must know the method of, so a repo whose PRs all rebase is never asked.
    /// </summary>
    public static (string Repo, string Base)[] NotRebaseable(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!(doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object
                && data.TryGetProperty("search", out var search) && search.ValueKind == JsonValueKind.Object
                && search.TryGetProperty("nodes", out var nodes) && nodes.ValueKind == JsonValueKind.Array))
            {
                return [];
            }
            return [.. nodes.EnumerateArray()
                .Where(n => Text(n, "state") == "OPEN" && Text(n, "mergeable") == "MERGEABLE" && n.TryGetProperty("canBeRebased", out var can) && can.ValueKind == JsonValueKind.False)
                .Select(n => (Repo: n.TryGetProperty("repository", out var r) ? Text(r, "nameWithOwner") : null, Base: Text(n, "baseRefName")))
                .SelectMany(n => n.Repo is { } repo && n.Base is { } baseRef ? new[] { (repo, baseRef) } : [])
                .Distinct()];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    // A closed-search node: a reopened PR (state OPEN) and anything that is no PR are skipped.
    private static bool? ForkOf(JsonElement pr) => pr.TryGetProperty("isCrossRepository", out var cross) && cross.ValueKind is JsonValueKind.True or JsonValueKind.False ? cross.GetBoolean() : null;

    private static ClosedPullRequest? ClosedRow(JsonElement pr)
    {
        var state = Text(pr, "state") switch { "MERGED" => ClosedPullRequest.Merged, "CLOSED" => ClosedPullRequest.Closed, _ => null };
        if (state is null || !pr.TryGetProperty("number", out var number) || !number.TryGetInt32(out var n) || Text(pr, "url") is not { } url
            || !pr.TryGetProperty("repository", out var r) || Text(r, "nameWithOwner") is not { } repo)
        {
            return null;
        }
        return new ClosedPullRequest(repo, n, url, Text(pr, "headRefName"), state, (state == ClosedPullRequest.Merged ? Time(pr, "mergedAt") : null) ?? Time(pr, "closedAt")) { Fork = ForkOf(pr) };
    }

    private static PullRequestRow? Row(JsonElement pr, Func<string, string?, bool>? baseRebases)
    {
        if (pr.ValueKind != JsonValueKind.Object || !pr.TryGetProperty("number", out var number) || !number.TryGetInt32(out var n)
            || Text(pr, "url") is not { } url)
        {
            return null;
        }
        var repo = pr.TryGetProperty("repository", out var r) ? Text(r, "nameWithOwner") : null;
        if (repo is null)
        {
            return null;
        }

        var (checks, review, reviewUrl) = Checks(pr);
        var queued = pr.TryGetProperty("isInMergeQueue", out var inQueue) && inQueue.ValueKind == JsonValueKind.True;
        int? position = pr.TryGetProperty("mergeQueueEntry", out var entry) && entry.ValueKind == JsonValueKind.Object
            && entry.TryGetProperty("position", out var at) && at.TryGetInt32(out var p) ? p : null;
        var draft = pr.TryGetProperty("isDraft", out var d) && d.ValueKind == JsonValueKind.True;
        var armed = pr.TryGetProperty("autoMergeRequest", out var auto) && auto.ValueKind == JsonValueKind.Object;
        bool? rebaseable = pr.TryGetProperty("canBeRebased", out var can) && can.ValueKind is JsonValueKind.True or JsonValueKind.False ? can.GetBoolean() : null;
        var rebases = rebaseable == false && baseRebases is not null && baseRebases(repo, Text(pr, "baseRefName"));
        var merge = GhCli.ReadMergeState(
            new MergeFacts("OPEN", draft, Text(pr, "mergeStateStatus"), Text(pr, "mergeable"), Text(pr, "reviewDecision"), armed, checks, rebaseable, rebases),
            queued ? new MergeQueueState("QUEUED", "", true, position) : null);
        var state = Say(merge, draft);
        var failed = checks.FirstOrDefault(c => c.Bucket == "fail");
        return new PullRequestRow
        {
            Repo = repo,
            Number = n,
            Title = Text(pr, "title") ?? "",
            Url = url,
            Author = pr.TryGetProperty("author", out var author) ? Text(author, "login") : null,
            Draft = draft,
            CreatedAt = Time(pr, "createdAt"),
            UpdatedAt = Time(pr, "updatedAt"),
            Head = Text(pr, "headRefName"),
            HeadSha = HeadOid(pr),
            Fork = ForkOf(pr),
            Base = Text(pr, "baseRefName"),
            Kind = state.Kind,
            Label = state.Label,
            NeedsMe = state.NeedsMe,
            AutoMerge = armed,
            ChecksDone = checks.Count(c => c.Bucket != "pending"),
            ChecksTotal = checks.Count,
            FailedCheck = failed.Name,
            FailedUrl = failed.Link,
            Review = review,
            ReviewUrl = reviewUrl,
            Labels = pr.TryGetProperty("labels", out var labels) && labels.ValueKind == JsonValueKind.Object
                && labels.TryGetProperty("nodes", out var names) && names.ValueKind == JsonValueKind.Array
                    ? [.. names.EnumerateArray().Select(l => Text(l, "name")).OfType<string>()]
                    : [],
        };
    }

    /// <summary>
    /// What <paramref name="merge"/> (the card's reading of the PR) is on the page: the same state in the page's kinds, the chip's
    /// words, and whether it waits on the person (ready, changes requested, conflicts). A draft is a draft before all else. Null is
    /// GitHub not having worked the merge state out yet.
    /// </summary>
    internal static PullRequestMergeState Say(MergeState? merge, bool draft)
    {
        if (draft)
        {
            return new(PullRequestKind.Draft, "Draft", false);
        }
        if (merge is null)
        {
            return new(PullRequestKind.Unknown, "Checking merge state", false);
        }
        return merge.Kind switch
        {
            MergeKinds.Queued => new(PullRequestKind.InMergeQueue, merge.Position is { } position ? $"In merge queue #{position}" : "In merge queue", false),
            MergeKinds.Conflicts => new(PullRequestKind.Conflicts, "Conflicts", true),
            MergeKinds.Behind => new(PullRequestKind.Behind, "Behind", false),
            MergeKinds.RebaseOnly => new(PullRequestKind.RebaseOnly, PullRequestStates.RebaseOnlyChip, false),
            MergeKinds.ChangesRequested => new(PullRequestKind.ChangesRequested, "Changes requested", true),
            MergeKinds.Blocked when merge.FailedName is { } failed => new(PullRequestKind.ChecksFailed, $"Checks failed: {failed}", false),
            MergeKinds.Blocked => new(PullRequestKind.ReviewRequired, "Review required", false),
            MergeKinds.Armed => new(PullRequestKind.Armed, "Auto-merge armed", false),
            MergeKinds.Pending when merge.AwaitsCheck => new(PullRequestKind.AwaitingCheck, "Waiting for a required check", false),
            MergeKinds.Pending => new(PullRequestKind.ChecksRunning, $"Checks running {merge.Done}/{merge.Total}", false),
            MergeKinds.Ready => new(PullRequestKind.Ready, "Ready", true),
            _ => new(PullRequestKind.Unknown, "Checking merge state", false),
        };
    }

    // The last commit's checks, as the reader takes them (bucketed as gh does), and its pilot/review status, whose word is also
    // the row's Review. The review status is a check like any other to the reader: a card counts it too.
    internal static (List<(string Bucket, string? Name, string? Link)> Checks, string? Review, string? ReviewUrl) Checks(JsonElement pr)
    {
        var checks = new List<(string Bucket, string? Name, string? Link)>();
        if (!(pr.TryGetProperty("commits", out var commits) && commits.TryGetProperty("nodes", out var commitNodes) && commitNodes.ValueKind == JsonValueKind.Array
            && commitNodes.GetArrayLength() > 0 && commitNodes[commitNodes.GetArrayLength() - 1].TryGetProperty("commit", out var commit)
            && commit.TryGetProperty("statusCheckRollup", out var rollup) && rollup.ValueKind == JsonValueKind.Object
            && rollup.TryGetProperty("contexts", out var contexts) && contexts.TryGetProperty("nodes", out var contextNodes) && contextNodes.ValueKind == JsonValueKind.Array))
        {
            return (checks, null, null);
        }
        string? review = null, reviewUrl = null;
        // The rollup keeps superseded runs (a re-run is a new entry of the same name): only the latest of each counts, as in
        // GhCli.RollupChecks, so a card and this page read the same checks. The latest is the one that started last, else the one
        // listed last.
        var started = new List<DateTimeOffset?>();
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var context in contextNodes.EnumerateArray())
        {
            (string Bucket, string? Name, string? Link) entry;
            string? key;
            DateTimeOffset? when;
            if (Text(context, "__typename") == "StatusContext")
            {
                var name = Text(context, "context") ?? "";
                var status = Text(context, "state");
                if (name == PilotMarks.StatusContext)
                {
                    review = status switch
                    {
                        "SUCCESS" => PullRequestReview.Passed,
                        "FAILURE" or "ERROR" => PullRequestReview.Changes,
                        "PENDING" or "EXPECTED" => PullRequestReview.Reviewing,
                        _ => null,
                    };
                    reviewUrl = Text(context, "targetUrl");
                }
                entry = (GhCli.CheckBucket(status, null), name, Text(context, "targetUrl"));
                key = $" {name}";
                when = Time(context, "createdAt");
            }
            else if (Text(context, "__typename") == "CheckRun")
            {
                var name = Text(context, "name") ?? "check";
                entry = (GhCli.CheckBucket(Text(context, "conclusion"), Text(context, "status")), name, Text(context, "detailsUrl"));
                key = $"{WorkflowName(context)} {name}";
                when = Time(context, "startedAt") ?? Time(context, "completedAt");
            }
            else
            {
                continue;
            }
            if (index.TryGetValue(key, out var at))
            {
                // Older than what is listed already stays out; equal or unstamped, the later listed wins.
                if (!(when is { } stamp && started[at] is { } listed && stamp < listed))
                {
                    checks[at] = entry;
                    started[at] = when;
                }
                continue;
            }
            index[key] = checks.Count;
            checks.Add(entry);
            started.Add(when);
        }
        return (checks, review, reviewUrl);
    }

    // The oid of the last commit the search read (commits(last:1)); null when the node has none.
    private static string? HeadOid(JsonElement pr) =>
        pr.TryGetProperty("commits", out var commits) && commits.ValueKind == JsonValueKind.Object
            && commits.TryGetProperty("nodes", out var nodes) && nodes.ValueKind == JsonValueKind.Array && nodes.GetArrayLength() > 0
            && nodes[nodes.GetArrayLength() - 1].TryGetProperty("commit", out var commit) ? Text(commit, "oid") : null;

    private static string? WorkflowName(JsonElement checkRun) =>
        checkRun.TryGetProperty("checkSuite", out var suite) && suite.ValueKind == JsonValueKind.Object
            && suite.TryGetProperty("workflowRun", out var run) && run.ValueKind == JsonValueKind.Object
            && run.TryGetProperty("workflow", out var workflow) ? Text(workflow, "name") : null;

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static DateTimeOffset? Time(JsonElement element, string name) =>
        Text(element, name) is { } text && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var when) ? when : null;
}
