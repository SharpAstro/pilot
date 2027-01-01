using System.Globalization;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// What the node does with each end of a review point at merge (pilot #1226), shared by a flight's merge (<see cref="LegCommander"/>) and a PR no
/// flight owns (<see cref="PrReviews"/>), so nothing deferred is parked: a node's-own point is made on the PR; a point deferred to another repo gets an
/// issue in that repo labelled <see cref="FrameworkLabel"/>, linked from the PR; an owner's decision becomes a card asking the question, never an issue.
/// (Larger than the flight is filed by the caller, which owns that one issue and its flight.) A failure throws <see cref="FlightException"/> with the
/// points left unfiled, so the caller holds the merge and the point is never dropped.
/// </summary>
internal static class DeferredRoutes
{
    /// <summary>The label of an issue filed in another repo for a point deferred to it.</summary>
    public const string FrameworkLabel = "framework";

    /// <summary>The label of the issue of points larger than the flight; a flight is created on it.</summary>
    public const string FollowUpLabel = "pilot: follow-up";

    /// <summary>The kind of the card that asks the owner a deferred point's question.</summary>
    public const string OwnerDecisionKind = "owner-decision";

    private const string OwnReason = "other repo";
    private const string DecisionReason = "owner decision";

    /// <summary>The marker a node's-own point leaves in the PR body, so it is made once.</summary>
    private static string Marker(string key) => $"<!-- pilot-node-own:{key} -->";

    /// <summary>What a flight or PR route needs: where gh runs, who the points are of, and the PR they are on.</summary>
    public sealed record Context(IGitHub Github, string RepoPath, string Subject, int? PullRequest, RepoCatalog? Catalog = null, Planes? Planes = null);

    /// <summary>One line of a record of where a point went: <c>reason|repo|issue|key</c>.</summary>
    public static string Line(string reason, string? repo, int issue, string key) => string.Join('|', reason, repo ?? "", issue.ToString(CultureInfo.InvariantCulture), key);

    /// <summary>The keys of the points the lines record as routed.</summary>
    public static IEnumerable<string> Keys(string[]? lines) => (lines ?? []).Select(l => l.Split('|', 4)).Where(p => p.Length == 4).Select(p => p[3]);

    private static (string Reason, string Repo, int Issue)? Filed(string[]? lines, string reason, string repo) =>
        (lines ?? []).Select(l => l.Split('|', 4)).Where(p => p.Length == 4 && p[0] == reason && string.Equals(p[1], repo, StringComparison.OrdinalIgnoreCase)
            && int.TryParse(p[2], CultureInfo.InvariantCulture, out var n) && n > 0).Select(p => ((string, string, int)?)(p[0], p[1], int.Parse(p[2], CultureInfo.InvariantCulture))).FirstOrDefault();

    /// <summary>
    /// Makes the points answered node's own: each is added to the PR's body once (its marker says so), with what the answer asked for. Nothing is filed.
    /// A PR the flight has not opened has no body to edit, so nothing is made yet.
    /// </summary>
    public static async Task MakeNodesOwnAsync(Context c, IReadOnlyList<ReviewFollowUp.NodesOwnPoint> points, Func<Func<Task>, Task> off, CancellationToken cancellationToken)
    {
        if (points.Count == 0 || c.PullRequest is not { } pr)
        {
            return;
        }
        string body = "";
        await off(async () => body = await c.Github.PullRequestBodyAsync(c.RepoPath, pr, cancellationToken) ?? "");
        var todo = points.Where(p => !body.Contains(Marker(p.Key), StringComparison.Ordinal)).ToList();
        if (todo.Count == 0)
        {
            return;
        }
        var text = new System.Text.StringBuilder(body.TrimEnd());
        const string heading = "### Review points the node made";
        if (!body.Contains(heading, StringComparison.Ordinal))
        {
            text.Append($"\n\n{heading}\n");
        }
        else
        {
            text.Append('\n');
        }
        foreach (var p in todo)
        {
            var did = string.IsNullOrWhiteSpace(p.Detail) ? "recorded here by the node" : p.Detail.ReplaceLineEndings(" ").Trim();
            text.Append($"- {p.Key}: {Short(p.Text)} ({did}) {Marker(p.Key)}\n");
        }
        await off(() => c.Github.EditPullRequestBodyAsync(c.RepoPath, pr, text.ToString(), cancellationToken));
    }

    /// <summary>
    /// The issue the flight filed in repo <paramref name="name"/> for <paramref name="item"/>: a recorded follow-up there for its point, else one its answer names
    /// (<c>Node.Lib#6</c>); <see cref="Resolve"/> tries the tie by point first, across repos. Null when there is none.
    /// </summary>
    internal static int? FiledAs(IReadOnlyList<CrossRepoFollowUp>? recorded, string name, ReviewFollowUp.Item item)
    {
        static string NameOf(string repo) => repo[(repo.LastIndexOf('/') + 1)..];
        var there = (recorded ?? []).Where(r => string.Equals(NameOf(r.Repo), name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (there.FirstOrDefault(r => string.Equals(r.Point, item.Key, StringComparison.OrdinalIgnoreCase)) is { } byPoint)
        {
            return byPoint.Issue;
        }
        var said = $"{item.Found} {item.Why} {item.Settle}";
        return there.FirstOrDefault(r => System.Text.RegularExpressions.Regex.IsMatch(said,
            // <c>name#n</c>, or the <c>--issue n</c> of a quoted <c>pilot follow-up</c> command line (a row recorded with no point, pilot #1963).
            $@"(?:(?<![\w.-]){System.Text.RegularExpressions.Regex.Escape(name)}#|--issue\s+){r.Issue.ToString(CultureInfo.InvariantCulture)}\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase))?.Issue;
    }

    /// <summary>
    /// Where one point deferred to another repo goes (pilot #1976): the repo it names (null when it names none), the issue already recorded there for it,
    /// and the clone the issue is filed through. <see cref="Refusal"/> says why it cannot be routed; null when it can. One answer for the merge
    /// (<see cref="RouteAsync"/>) and for a leg's finish, so a worker corrects a row when it writes it and not at the merge.
    /// </summary>
    internal sealed record Resolution(ReviewFollowUp.Item Item, string? Repo, int? Filed, string? Path, string? Refusal);

    /// <summary>The words for a repo the node cannot locate; <paramref name="keys"/> are the points deferred to it.</summary>
    internal static string NotCloned(Context c, IEnumerable<string> keys, string repo) =>
        $"{string.Join(", ", keys)} is deferred to {repo}, which is not cloned on this machine (looked {RepoCatalog.LookedIn(c.RepoPath, c.Catalog)}): clone it under a repo root, or name another repo in the answer, so the issue is filed there";

    /// <summary>The words for a point that names no repo.</summary>
    internal static string NamesNone(string key) =>
        $"{key} is deferred to another repo but names none: name the repo (owner/name) in its answer, so the issue is filed there";

    /// <summary>Resolves one deferred-to-another-repo point: the follow-up the flight tied to its key (repo and issue, nothing read), else its repo from the text, a follow-up the flight recorded for it, else the clone, else why not.</summary>
    internal static Resolution Resolve(Context c, ReviewFollowUp.Item item, IReadOnlyList<CrossRepoFollowUp>? recorded)
    {
        // First the follow-up the flight tied to this very point (pilot #1963): its repo and issue, with no text read and no clone needed.
        if ((recorded ?? []).FirstOrDefault(r => string.Equals(r.Point, item.Key, StringComparison.OrdinalIgnoreCase)) is { } tied)
        {
            return new Resolution(item, tied.Repo, tied.Issue, null, null);
        }
        var org = System.IO.Path.GetDirectoryName(System.IO.Path.TrimEndingDirectorySeparator(c.RepoPath)) ?? "";
        if (ReviewFollowUp.TargetRepo(item, name => name.Length > 0 && Directory.Exists(System.IO.Path.Combine(org, name))) is not { } repo)
        {
            return new Resolution(item, null, null, null, NamesNone(item.Key));
        }
        var name = repo[(repo.LastIndexOf('/') + 1)..];
        if (FiledAs(recorded, name, item) is { } filed)
        {
            return new Resolution(item, repo, filed, null, null);
        }
        return RepoCatalog.Locate(c.Github, c.Catalog, c.RepoPath, repo) is { } path
            ? new Resolution(item, repo, null, path, null)
            : new Resolution(item, repo, null, null, NotCloned(c, [item.Key], repo));
    }

    /// <summary>
    /// The refusal for the first of <paramref name="items"/> (those deferred to another repo) that cannot be routed, naming the point and the repo and
    /// what to do about it; null when every one can. A leg's finish asks this of its report's rows (pilot #1976, PDF662 named a repo that does not exist).
    /// </summary>
    internal static string? Unroutable(Context c, IEnumerable<ReviewFollowUp.Item> items, IReadOnlyList<CrossRepoFollowUp>? recorded)
    {
        foreach (var item in items.Where(i => i.Kind == ReviewPoints.DeferReason.OtherRepo))
        {
            if (Resolve(c, item, recorded).Refusal is { } why)
            {
                return $"{why}; or tie the point to an issue already open there with `pilot follow-up <owner/name> --point {item.Key} --issue <n>`";
            }
        }
        return null;
    }

    private static string Short(string text)
    {
        var one = text.ReplaceLineEndings(" ").Trim();
        return one.Length <= 120 ? one : one[..117].TrimEnd() + "...";
    }

    /// <summary>
    /// Routes the points deferred to another repo or to the owner. <paramref name="record"/> is told each line as soon as it is filed (the issue
    /// exists, the card is up), so a failure after it never files it twice. Returns the lines of what this call filed.
    /// </summary>
    /// <remarks>
    /// An issue for a repo without a PILOT.md (pilot #2089) is filed with no label, and <paramref name="followUp"/> is told why no flight will make it.
    /// </remarks>
    /// <exception cref="FlightException">A point names no repo, a repo's PILOT.md could not be read, or gh refused: the points not yet recorded are filed by the next call.</exception>
    public static async Task<IReadOnlyList<string>> RouteAsync(Context c, IReadOnlyList<ReviewFollowUp.Item> items, string[]? filings, string noFlightNote,
        Action<string, string> raiseCard, Action<IReadOnlyList<string>> record, Func<Func<Task>, Task> off, CancellationToken cancellationToken, Action<string, IssueInfo, string, string?>? followUp = null,
        IReadOnlyList<CrossRepoFollowUp>? recorded = null)
    {
        var all = new List<string>(filings ?? []);
        var made = new List<string>();
        void Add(IReadOnlyList<string> lines)
        {
            all.AddRange(lines);
            made.AddRange(lines);
            record(lines);
        }

        var resolved = items.Where(i => i.Kind == ReviewPoints.DeferReason.OtherRepo).Select(i => Resolve(c, i, recorded)).ToList();
        // Every point must name a repo before any is filed; a repo not cloned is said once for all the points deferred to it.
        if (resolved.FirstOrDefault(r => r.Repo is null) is { } none)
        {
            throw new FlightException(none.Refusal ?? NamesNone(none.Item.Key));
        }
        var byRepo = new Dictionary<string, List<Resolution>>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in resolved)
        {
            if (!byRepo.TryGetValue(r.Repo ?? "", out var group))
            {
                byRepo[r.Repo ?? ""] = group = [];
            }
            group.Add(r);
        }
        foreach (var (repo, deferred) in byRepo)
        {
            // A point the flight already filed there with `pilot follow-up` is that issue, not filed again (pilot #1507: TIA2580's R1.6 was filed by its
            // sessions as Node.Lib#6 and #7, and its merge filed it a third time as #8).
            var linked = deferred.Where(r => r.Filed is not null).ToList();
            if (linked.Count > 0)
            {
                Add([.. linked.Select(x => Line(OwnReason, repo, x.Filed ?? 0, x.Item.Key))]);
            }
            var list = deferred.Where(r => r.Filed is null).Select(r => r.Item).ToList();
            if (list.Count == 0)
            {
                continue;
            }
            var path = deferred.Select(r => r.Path).FirstOrDefault(p => p is not null)
                ?? throw new FlightException(NotCloned(c, list.Select(i => i.Key), repo));
            var keys = list.Select(i => i.Key).ToArray();
            var existing = Filed(all.ToArray(), OwnReason, repo);
            int number;
            if (existing is { } there)
            {
                number = there.Issue;
                await off(() => c.Github.CommentIssueAsync(path, number, $"More points {c.Subject}'s review deferred to this repo:\n\n{ReviewFollowUp.Points(list, ReviewFollowUp.KeyOf(c.Subject))}", cancellationToken));
                Add([.. keys.Select(k => Line(OwnReason, repo, number, k))]);
                continue;
            }
            string? never = null;
            if (c.Planes is { } planes)
            {
                await off(async () => never = await PilotMd.WhyNotAsync(planes, path, cancellationToken));
            }
            var title = $"{c.Subject}: {(list.Count == 1 ? "a point its review" : "points its review")} deferred to {repo}";
            var body = $"{c.Subject} merges with {(list.Count == 1 ? "this point" : "these points")} deferred to this repo, because the change belongs here (pilot #1226).\n\n{ReviewFollowUp.Points(list, ReviewFollowUp.KeyOf(c.Subject))}";
            IssueInfo? createdIssue = null;
            await off(async () => createdIssue = never is null
                ? await c.Github.CreateIssueWithLabelsAsync(path, title, body, [FrameworkLabel], cancellationToken)
                : await c.Github.CreateIssueAsync(path, title, body, cancellationToken));
            var issue = createdIssue ?? throw new InvalidOperationException($"the guard returned without the issue it was asked to create in {repo}");
            number = issue.Number;
            // A flight records the issue as one of its follow-ups, so it flies when the flight lands; a PR no flight owns passes none (PIL1340).
            followUp?.Invoke(repo, issue, title, never);
            Add([.. keys.Select(k => Line(OwnReason, repo, number, k))]);
            if (c.PullRequest is { } pr)
            {
                try
                {
                    await off(() => c.Github.CommentIssueAsync(c.RepoPath, pr, $"Points the review deferred to another repo are in {repo}#{number}.", cancellationToken));
                }
                catch (FlightException ex)
                {
                    await System.Console.Error.WriteLineAsync($"review: {c.Subject}'s PR was not given the link to {repo}#{number}: {ex.Message}");
                }
            }
        }

        var asks = items.Where(i => i.Kind == ReviewPoints.DeferReason.OwnerDecision).ToList();
        if (asks.Count > 0)
        {
            // A card asks the question; no issue is made, which nobody would pick up. One card for the points of a flight.
            var ask = asks.Count == 1 ? $"{c.Subject} needs your decision: {Short(asks[0].Found)}" : $"{c.Subject} needs your decision on {asks.Count} review points";
            raiseCard(ask, $"{c.Subject}'s review deferred {(asks.Count == 1 ? "this point" : "these points")} to you, because only you can decide. {noFlightNote}\n\n{ReviewFollowUp.Points(asks)}");
            Add([.. asks.Select(i => Line(DecisionReason, null, 0, i.Key))]);
        }
        return made;
    }
}
