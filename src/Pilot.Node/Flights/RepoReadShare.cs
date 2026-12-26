using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// The one choice of which node reads a repo from GitHub, for the PR read (the PR watch's, #834) and the repo watch's issue, milestone
/// and idea read (<see cref="RepoReadShare"/>, #1503): among this node and the peers that track the repo, the one flying a flight in it first,
/// else the lowest machine name. Pure.
/// </summary>
public static class ReadShare
{
    /// <param name="self">This node's machine name.</param>
    /// <param name="selfFlies">Whether this node flies a flight in the repo.</param>
    /// <param name="trackers">The peers that track the repo (name, and whether each flies in it); none: this node is the reader.</param>
    /// <returns>The reader's name: <paramref name="self"/> or one of the trackers.</returns>
    public static string Reader(string self, bool selfFlies, IEnumerable<(string Name, bool Flies)> trackers)
    {
        var candidates = trackers.Prepend((Name: self, Flies: selfFlies)).ToList();
        var pool = candidates.Any(c => c.Flies) ? candidates.Where(c => c.Flies) : candidates;
        return pool.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase).First().Name;
    }
}

/// <summary>What this node does for one repo's GitHub issue half (#1503).</summary>
public abstract record RepoReadPlan(string Repo)
{
    /// <summary>Read it from GitHub on this node: it is the reader, or no peer can be asked.</summary>
    public sealed record ReadHere(string Repo) : RepoReadPlan(Repo);

    /// <summary>Ask <paramref name="Peer"/>, the chosen reader, for its last whole read; this node reads it itself when the answer cannot be used.</summary>
    public sealed record Ask(string Repo, string Peer) : RepoReadPlan(Repo);
}

/// <summary>
/// Which node reads each repo's issues, milestones and Ideas from GitHub (#1503): one reader per repo, chosen as the PR read's is (<see cref="ReadShare"/>),
/// among this node and the machines of the fleet (<see cref="IFleetPeer.InFleet"/>) whose PR rows say they track the repo; every other node asks the reader and uses its read. A peer with no row
/// (away, its stream down, not yet followed) is no candidate, so a repo only it tracks is read here. A taken read is a list as the PR read is: whatever takes a hold off or puts one on because of it reads that
/// one issue from GitHub first. Pure.
/// </summary>
public static class RepoReadShare
{
    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether the peer's PR row says it tracks <paramref name="repo"/>: it stamped a read of it, holds PRs of it, or flies in it.</summary>
    internal static bool Tracks(PrReadPeer peer, string repo) =>
        (peer.Row?.RepoReads.Any(s => Same(s.Repo, repo)) ?? false) || peer.Flying.Any(r => Same(r, repo)) || (peer.Row?.PullRequests.Any(x => Same(x.Repo, repo)) ?? false);

    /// <param name="repos">The repos to plan, by GitHub name (<c>owner/name</c>).</param>
    /// <param name="flying">The repos this node flies a flight in.</param>
    /// <param name="peers">The peers whose PR row this node holds.</param>
    public static RepoReadPlan[] Plan(string self, IEnumerable<string> repos, IReadOnlyCollection<string> flying, IReadOnlyCollection<PrReadPeer> peers) =>
        [.. repos.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).Select(repo =>
        {
            var trackers = peers.Where(p => Tracks(p, repo)).Select(p => (p.Name, Flies: p.Flying.Any(r => Same(r, repo)))).ToList();
            var reader = ReadShare.Reader(self, flying.Any(r => Same(r, repo)), trackers);
            return Same(reader, self) ? (RepoReadPlan)new RepoReadPlan.ReadHere(repo) : new RepoReadPlan.Ask(repo, reader);
        })];

    /// <summary>
    /// Whether a peer's read can stand in for this node's own at <paramref name="now"/>: it is of the repo asked, whole (priorities read, unless the repo has
    /// issues off), younger than <paramref name="bound"/>, newer than this node's own last whole read (<paramref name="ownReadAt"/>, null for none) and its
    /// priorities were read no earlier than the last priority set on this node (<paramref name="prioritySetAt"/>, null for none).
    /// </summary>
    public static bool Usable(RepoGitHubRead read, string repo, DateTimeOffset now, TimeSpan bound, DateTimeOffset? ownReadAt, DateTimeOffset? prioritySetAt) =>
        Same(read.Repo, repo)
        && now - read.ReadAt < bound
        && (ownReadAt is not { } own || read.ReadAt > own)
        && (read.IssuesOff || (read.PrioritiesReadAt is { } priorities && (prioritySetAt is not { } set || priorities >= set)));
}
