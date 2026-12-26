using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// A repo's open PRs from the node's held read (<see cref="PullRequestWatch"/>'s <see cref="PullRequestsRow"/>), in the shape
/// <see cref="GhCli.OpenPullRequestsAsync"/> gives, so RepoWatch and the flight overlap check list a repo with gh only when no read
/// of it is fresh enough (#1810).
/// </summary>
public static class HeldPullRequests
{
    /// <summary>
    /// The row as a <see cref="PullRequestStatus"/>. Checks: Failing when a check failed, Pending while some are not done, Passing with
    /// checks all done, null with none; the row's counts are made of each check's latest run in <see cref="GhCli.CheckBucket"/>'s
    /// buckets, which is how <see cref="GhCli.RollupStatus"/> reads them too. Labels: the row keeps GitHub's first 20 (the search asks
    /// <c>labels(first:20)</c>); every reader of <see cref="PullRequestStatus.Labels"/> looks for a few <c>pilot</c> marks (the node
    /// label sweep, the recheck, the Repos page's chips), which a PR carries among its first labels, so no reader needs more.
    /// </summary>
    public static PullRequestStatus Status(PullRequestRow row) => new()
    {
        Number = row.Number,
        Title = row.Title,
        Head = row.Head ?? "",
        Fork = row.Fork == true ? true : null,
        Url = row.Url,
        Draft = row.Draft,
        Labels = row.Labels,
        Checks = row.FailedCheck is not null ? ChoiceStatus.Failing
            : row.ChecksDone < row.ChecksTotal ? ChoiceStatus.Pending
            : row.ChecksTotal > 0 ? ChoiceStatus.Passing
            : null,
    };

    /// <summary>
    /// The open PRs of <paramref name="gitHub"/> (<c>owner/name</c>, any case) as the latest read of it says, newest number first; null when
    /// the row holds no read of the repo or it is older than <paramref name="freshFor"/>. A repo read with no open PR is an empty array.
    /// Any node's read counts: a peer's taken read is stamped with its name.
    /// </summary>
    public static PullRequestStatus[]? Of(PullRequestsRow? row, string? gitHub, DateTimeOffset now, TimeSpan freshFor)
    {
        if (row is null || gitHub is null || ReadAt(row, gitHub) is not { } at || now - at > freshFor)
        {
            return null;
        }
        return [.. row.PullRequests.Where(p => string.Equals(p.Repo, gitHub, StringComparison.OrdinalIgnoreCase))
            .Select(Status).OrderByDescending(p => p.Number)];
    }

    /// <summary>When the row's newest read of <paramref name="gitHub"/> was, by any node; null when it holds none.</summary>
    public static DateTimeOffset? ReadAt(PullRequestsRow? row, string gitHub) =>
        row?.RepoReads.Where(r => string.Equals(r.Repo, gitHub, StringComparison.OrdinalIgnoreCase)).Select(r => (DateTimeOffset?)r.ReadAt).Max();

    /// <summary>
    /// How old a read of a repo may be for RepoWatch and the overlap check to take it. A repo a flight is flying in (<see cref="PullRequestWatch.FlyingRepos"/>)
    /// is read by RepoWatch every <paramref name="interval"/>, and by the watch every <see cref="PullRequestWatch.DefaultLiveInterval"/>: the two
    /// paces together. Any other repo is kept by RepoWatch as long as a kept read may be (<paramref name="interval"/> times
    /// <paramref name="quietPasses"/> times <see cref="RepoWatch.KeptLongest"/>, 18 minutes by default, above pr-watch-idle's 15).
    /// </summary>
    public static TimeSpan Bound(bool flying, TimeSpan interval, int quietPasses = 1) =>
        flying ? interval + PullRequestWatch.DefaultLiveInterval : interval * Math.Max(1, quietPasses) * RepoWatch.KeptLongest;
}
