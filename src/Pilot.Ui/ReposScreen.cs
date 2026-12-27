using Pilot.Contracts;

namespace Pilot.Ui;

/// <summary>An open PR of a repo, in the words the Repos page draws it in.</summary>
internal sealed record PullLine
{
    public required PullRequestStatus Pr { get; init; }

    /// <summary><c>#154 A repos tab</c>.</summary>
    public string Text => $"#{Pr.Number} {Pr.Title}";

    /// <summary><c>draft</c> or <c>ready</c>.</summary>
    public string Readiness => Pr.Draft ? "draft" : "ready";

    /// <summary>The checks: <c>passing</c>, <c>pending</c>, <c>failing</c>, or <c>no checks</c>.</summary>
    public string Checks => Pr.Checks ?? "no checks";

    /// <summary>Its labels in a line (<c>pilot node: SE1, bug</c>); empty with none.</summary>
    public string Labels => string.Join(", ", Pr.Labels);

    public string ToDumpLine() => $"#{Pr.Number} | {Pr.Title} | {Readiness} | {Checks}" + (Pr.Labels.Length > 0 ? $" | {Labels}" : "");

    public static PullLine From(PullRequestStatus pr) => new() { Pr = pr };
}

/// <summary>
/// One worktree of a repo as the Repos page shows it: its branch and diff stat from the node's <see cref="RepoStatus"/>, joined
/// with what the feed already knows (its flight, the session working in it, the cards and legs of that flight), so none of
/// the last three is a call of its own.
/// </summary>
internal sealed record WorktreeLine
{
    public required WorktreeStatus Status { get; init; }

    /// <summary>Its branch, or <c>detached</c>.</summary>
    public required string Branch { get; init; }

    /// <summary><c>3 files +120 -8</c> against the default branch, or <c>no changes</c>.</summary>
    public required string DiffStat { get; init; }

    /// <summary>The flight whose plane it is, when the feed has it; null for any other worktree.</summary>
    public FlightRow? Flight { get; init; }

    /// <summary>The code of its flight, also when the feed does not hold the flight row itself.</summary>
    public string? FlightCode => Flight?.Code ?? Status.Flight;

    /// <summary>What its flight is doing now, Haiku's one line (#1854), from the flight's row; null for a worktree of no flight, and for a flight nothing works on.</summary>
    public string? Doing => Flight is { } flight ? FlightLine.DoingOf(flight) : null;

    /// <summary>The whole line and when it was written, as its tooltip; made with the line, so the row changes with it only when the day does.</summary>
    public string? DoingTip { get; init; }

    /// <summary>The live session working in it (its folder, or its flight's), the busiest first; null with none.</summary>
    public SessionLine? Session { get; init; }

    /// <summary><c>working</c>, <c>waiting</c> (on you), <c>idle</c>, or <c>none</c>.</summary>
    public required string Activity { get; init; }

    /// <summary>What its session last said, in a line: what it waits on, its API error, or when it last responded; empty with no session.</summary>
    public string LastMessage { get; init; } = "";

    /// <summary><c>card waiting: ...</c>, <c>leg parser flying</c>, or <c>nothing</c>.</summary>
    public required string Action { get; init; }

    /// <summary>The leg <see cref="Action"/> says is flying (<c>leg parser flying</c>); null when it says anything else.</summary>
    public string? ActionLeg { get; init; }

    /// <summary>Whether a card waits on the controller for this flight.</summary>
    public bool CardWaiting { get; init; }

    /// <summary>Its open PR (the one from its branch), when it has one.</summary>
    public PullLine? Pull { get; init; }

    public NodeMark? Node { get; init; }

    /// <summary>Its folder's name.</summary>
    public string Name => System.IO.Path.GetFileName(Status.Path.TrimEnd('/', '\\'));

    public string ToDumpLine() => string.Join(" | ", "  " + Branch, DiffStat, FlightCode ?? "no flight", Session is null ? Activity : $"{Activity} ({Session.Name}: {LastMessage})", Action,
        Pull is { } pull ? $"PR #{pull.Pr.Number}" : "no PR");
}

/// <summary>One tracked (or, with All repos, any) repo as the Repos page shows it, its worktrees under it.</summary>
internal sealed record RepoLine
{
    public required RepoStatus Status { get; init; }

    /// <summary>The main checkout in words: <c>main · clean</c>, <c>feature · dirty · 2 ahead · 1 behind</c>.</summary>
    public required string Main { get; init; }

    public IReadOnlyList<PullLine> Pulls { get; init; } = [];

    public IReadOnlyList<WorktreeLine> Worktrees { get; init; } = [];

    /// <summary>The node it is on, when the page merges several; null on a page of one node, this window's.</summary>
    public NodeMark? Node { get; init; }

    /// <summary>
    /// The per-node lines this one joins (PIL1849), each marked with its node and keeping its own status, main checkout, worktrees and flights;
    /// empty for a repo with one clone, whose line stays what it was.
    /// </summary>
    public IReadOnlyList<RepoLine> Clones { get; init; } = [];

    /// <summary>The nodes holding a clone of it, by name; empty for a line of one node (its <see cref="Node"/>, or none).</summary>
    public IReadOnlyList<NodeMark> Nodes { get; init; } = [];

    /// <summary>The flights split by node in words (<c>DE1 386 · SE1 213</c>); empty for a line that joins nothing.</summary>
    public string FlightSplit { get; init; } = "";

    /// <summary>The key of a joined line, which stays put across reads; null for a one-clone line.</summary>
    public string? JoinKey { get; init; }

    public string Name => Status.Name;

    /// <summary>What the selection and the expansion follow: its path, prefixed with its node's key for any node but this window's; <c>gh:owner/name</c> for a joined line.</summary>
    public string Key => JoinKey ?? (Node is null or { Here: true } ? Status.Path : $"{Node.Key}/{Status.Path}");

    /// <summary>Whether it joins the clones of one GitHub repo on several nodes.</summary>
    public bool Joined => Clones.Count > 0;

    /// <summary>
    /// <c>2 clones · DE1 is 11 behind</c>: how many clones there are and the clone that is worst, by name (a read error, then dirty, then
    /// behind; clones sharing the worst state are all named), or <c>all clean</c>; empty for a line that joins nothing.
    /// </summary>
    public string ClonesText
    {
        get
        {
            if (!Joined)
            {
                return "";
            }
            var head = $"{Clones.Count} clones";
            var errors = Clones.Where(c => c.Status.Errors.Length > 0).ToList();
            if (errors.Count > 0)
            {
                return $"{head} · {Names(errors)} {(errors.Count == 1 ? "has a read error" : "have read errors")}";
            }
            var dirty = Clones.Where(c => c.Status.Dirty).ToList();
            if (dirty.Count > 0)
            {
                return $"{head} · {Names(dirty)} {(dirty.Count == 1 ? "is" : "are")} dirty";
            }
            var most = Clones.Max(c => c.Status.Behind ?? 0);
            if (most > 0)
            {
                var worst = Clones.Where(c => c.Status.Behind == most).ToList();
                return $"{head} · {Names(worst)} {(worst.Count == 1 ? "is" : "are")} {most} behind";
            }
            return $"{head} · all clean";
        }
    }

    private static string Names(List<RepoLine> clones) => string.Join(", ", clones.Select(c => c.Node?.Name ?? "this node").Distinct());

    /// <summary><c>3 worktrees · 1 working</c>, or <c>no worktrees</c>.</summary>
    public string WorktreesText
    {
        get
        {
            if (Worktrees.Count == 0)
            {
                return "no worktrees";
            }
            var working = Worktrees.Count(w => w.Activity == "working");
            var text = $"{Worktrees.Count} {(Worktrees.Count == 1 ? "worktree" : "worktrees")}";
            return working > 0 ? $"{text} · {working} working" : text;
        }
    }

    public string ToDumpLine()
    {
        var line = string.Join(" | ", Name + (Status.Tracked ? "" : " (untracked)"), Main, Pulls.Count == 0 ? "no open PRs" : string.Join("; ", Pulls.Select(p => p.ToDumpLine())), WorktreesText);
        if (Joined)
        {
            line += $" | {ClonesText} | {FlightSplit}";
            return $"{string.Join("+", Nodes.Select(n => n.Name))} | {line}";
        }
        return Node is { } node ? $"{node.Name} | {line}" : line;
    }

    /// <summary>This line and its worktrees (and their sessions) marked with <paramref name="node"/>, for a page of several nodes.</summary>
    public RepoLine Marked(NodeMark? node) => node is null ? this : this with
    {
        Node = node,
        Worktrees = [.. Worktrees.Select(w => w with { Node = node, Session = w.Session is { } s ? s with { Node = node } : null })],
    };

    /// <summary>
    /// The lines for what the node read of its repos, joined with the feed's flights, sessions, legs and cards. Tracked repos
    /// first, then by name.
    /// </summary>
    public static IReadOnlyList<RepoLine> Build(IEnumerable<RepoStatus> repos, IEnumerable<FlightRow> flights, IEnumerable<SessionRow> sessions,
        IEnumerable<CardRow> cards, IEnumerable<LegRow> legs, DateTimeOffset now)
    {
        var flightList = flights.ToList();
        var live = sessions.Where(s => s.State is SessionState.Working or SessionState.Waiting or SessionState.Idle).ToList();
        var open = cards.Where(c => c.State == CardState.Open && c.Bin != CardBin.Handled).ToList();
        var flying = legs.Where(l => l.State == LegState.Flying).ToList();
        return Order(repos.Select(repo =>
        {
            var pulls = repo.PullRequests.Select(PullLine.From).ToList();
            return new RepoLine
            {
                Status = repo,
                Main = MainText(repo),
                Pulls = pulls,
                Worktrees = [.. repo.Worktrees.Select(w => Worktree(w, flightList, live, open, flying, pulls, now))],
            };
        }));
    }

    /// <summary>
    /// A fleet's lines (PIL1849): each node's lines marked with that node, the clones of one GitHub repo (owner/name, ignoring case) on several
    /// nodes joined into one line, then in drawing order. A repo with one clone, one with no GitHub, and two clones on one node stay as they are.
    /// </summary>
    public static IReadOnlyList<RepoLine> Fleet(IEnumerable<(NodeMark? Mark, IReadOnlyList<RepoLine> Lines)> nodes)
    {
        var marked = nodes.Select((n, i) => (Index: i, Lines: n.Lines.Select(l => l.Marked(n.Mark)).ToList())).ToList();
        var groups = marked.SelectMany(n => n.Lines.Select(l => (n.Index, Line: l)))
            .Where(x => x.Line.Status.GitHub is { Length: > 0 })
            .GroupBy(x => x.Line.Status.GitHub ?? "", StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Select(x => x.Index).Distinct().Count() > 1)
            .ToList();
        var joined = new HashSet<RepoLine>(groups.SelectMany(g => g.Select(x => x.Line)), ReferenceEqualityComparer.Instance);
        var lines = marked.SelectMany(n => n.Lines).Where(l => !joined.Contains(l)).ToList();
        lines.AddRange(groups.Select(g => Join([.. g.Select(x => x.Line)])));
        return Order(lines);
    }

    private static RepoLine Join(List<RepoLine> clones)
    {
        var ordered = clones.OrderBy(c => c.Node?.Name, StringComparer.Ordinal).ToList();
        var last = ordered.OrderByDescending(c => c.Status.UpdatedAt).First();
        var home = ordered.FirstOrDefault(c => c.Node is { Here: true }) ?? last;
        var pulls = new List<PullLine>(last.Pulls);
        foreach (var other in ordered.OrderByDescending(c => c.Status.UpdatedAt).Where(c => !ReferenceEquals(c, last)))
        {
            pulls.AddRange(other.Pulls.Where(p => pulls.All(q => q.Pr.Number != p.Pr.Number)));
        }
        pulls.Sort((a, b) => b.Pr.Number.CompareTo(a.Pr.Number));
        var perNode = ordered.Where(c => c.Status.Flights > 0).GroupBy(c => c.Node?.Name).Select(g => $"{g.Key} {g.Sum(c => c.Status.Flights)}");
        return home with
        {
            Status = home.Status with
            {
                Tracked = ordered.Any(c => c.Status.Tracked),
                Unread = ordered.All(c => c.Status.Unread),
                Flights = ordered.Sum(c => c.Status.Flights),
                Dirty = ordered.Any(c => c.Status.Dirty),
                Errors = ordered.SelectMany(c => c.Status.Errors).ToArray(),
                UpdatedAt = last.Status.UpdatedAt,
                GitHub = ordered[0].Status.GitHub,
            },
            Pulls = pulls,
            Worktrees = [.. ordered.SelectMany(c => c.Worktrees)],
            Clones = ordered,
            Nodes = [.. ordered.Select(c => c.Node).OfType<NodeMark>().DistinctBy(n => n.Name)],
            FlightSplit = string.Join(" · ", perNode),
            JoinKey = "gh:" + ordered[0].Status.GitHub,
        };
    }

    /// <summary>Lines in drawing order: tracked repos first, then by name.</summary>
    public static IReadOnlyList<RepoLine> Order(IEnumerable<RepoLine> lines) =>
        lines.OrderByDescending(l => l.Status.Tracked).ThenBy(l => l.Name, StringComparer.OrdinalIgnoreCase).ThenBy(l => l.Node?.Name, StringComparer.Ordinal).ToList();

    private static string MainText(RepoStatus repo)
    {
        // An unread repo has no branch and no status yet: it is not clean.
        if (repo.Unread)
        {
            return "not read";
        }
        var parts = new List<string> { repo.Branch ?? "detached", repo.Dirty ? "dirty" : "clean" };
        if (repo.Ahead is > 0)
        {
            parts.Add($"{repo.Ahead} ahead");
        }
        if (repo.Behind is > 0)
        {
            parts.Add($"{repo.Behind} behind");
        }
        return string.Join(" · ", parts);
    }

    private static WorktreeLine Worktree(WorktreeStatus status, List<FlightRow> flights, List<SessionRow> live, List<CardRow> open, List<LegRow> flying,
        List<PullLine> pulls, DateTimeOffset now)
    {
        var flight = status.Flight is { } code ? flights.FirstOrDefault(f => f.Code == code) : null;
        var folder = Normal(status.Path);
        var session = live
            .Where(s => (status.Flight is not null && s.Flight == status.Flight && s.Role != SessionRole.Watchtower) || Within(Normal(s.Cwd), folder))
            .OrderBy(s => s.State switch { SessionState.Working => 0, SessionState.Waiting => 1, _ => 2 })
            .ThenByDescending(s => s.LastResponseAt)
            .FirstOrDefault();
        var line = session is null ? null : SessionLine.From(session, now);
        var target = status.Flight is null ? null : Verbs.FlightTarget(status.Flight);
        var card = target is null ? null : open.FirstOrDefault(c => c.Subject == target || c.Subject.StartsWith(target + "/", StringComparison.Ordinal));
        var leg = status.Flight is null ? null : flying.FirstOrDefault(l => l.Flight == status.Flight);
        return new WorktreeLine
        {
            Status = status,
            Branch = status.Branch ?? "detached",
            DiffStat = status is { Files: 0, Added: 0, Removed: 0 } ? "no changes" : $"{status.Files} {(status.Files == 1 ? "file" : "files")} +{status.Added} -{status.Removed}",
            Flight = flight,
            DoingTip = flight is not null && FlightLine.DoingOf(flight) is { } doing ? FlightLine.TipOf(doing, flight, now) : null,
            Session = line,
            Activity = session?.State switch { SessionState.Working => "working", SessionState.Waiting => "waiting", SessionState.Idle => "idle", _ => "none" },
            LastMessage = session is null || line is null ? "" : session.WaitingFor ?? session.ApiError ?? (line.LastResponse == "none yet" ? "no response yet" : $"last response {line.LastResponse}"),
            Action = card is not null ? $"card waiting: {card.Title}" : leg is not null ? $"leg {leg.Name} flying" : "nothing",
            ActionLeg = card is null ? leg?.Name : null,
            CardWaiting = card is not null,
            Pull = status.Branch is { } branch ? pulls.FirstOrDefault(p => p.Pr.Head == branch && p.Pr.Fork != true) : null,
        };
    }

    private static string Normal(string path) => path.Replace('\\', '/').TrimEnd('/');

    private static bool Within(string path, string folder) =>
        string.Equals(path, folder, StringComparison.OrdinalIgnoreCase) || path.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase);
}

/// <summary>What the Repos page shows: the repos (every one under the roots; the view shows the tracked unless asked), and where they come from.</summary>
internal sealed record ReposScreen(IReadOnlyList<RepoLine> Lines, string Source, DateTimeOffset AsOf)
{
    /// <summary>When the node read the repos; null while it has not.</summary>
    public DateTimeOffset? ReadAt { get; init; }

    /// <summary>Since when the node has waited for its first read; null once read.</summary>
    public DateTimeOffset? Since { get; init; }

    /// <summary>Whether the node has not read the repos yet: the lines are the ones it knows, and nothing more.</summary>
    public bool Unread { get; init; }

    public string Summary
    {
        get
        {
            var tracked = Lines.Where(l => l.Status.Tracked).ToList();
            var worktrees = tracked.Sum(l => l.Worktrees.Count);
            var pulls = tracked.Sum(l => l.Pulls.Count);
            return $"{tracked.Count} {(tracked.Count == 1 ? "repo" : "repos")} · {worktrees} {(worktrees == 1 ? "worktree" : "worktrees")} · {pulls} open {(pulls == 1 ? "PR" : "PRs")}";
        }
    }
}
