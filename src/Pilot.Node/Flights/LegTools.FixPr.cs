using System.Text.Json;

namespace Pilot.Node.Flights;

/// <summary>A PR read by number together with the SHAs of its commits (#2167).</summary>
public sealed record PullRequestCommits(PullRequest Pull, IReadOnlyList<string> Commits)
{
    /// <summary>The most commits GitHub lists for a PR: a list this long may be cut short, so a commit not in it is not known, never not in the PR.</summary>
    public const int ListedAtMost = 250;

    /// <summary>Whether <see cref="Commits"/> is all the PR's commits.</summary>
    public bool Complete => Commits.Count < ListedAtMost;
}

public partial interface IGitHub
{
    /// <summary>PR <paramref name="number"/> of the repo at <paramref name="repoPath"/> with its commits' SHAs.</summary>
    /// <exception cref="FlightException">GitHub would not say: no such PR, or gh failed.</exception>
    Task<PullRequestCommits> PullRequestWithCommitsAsync(string repoPath, int number, CancellationToken cancellationToken);
}

public sealed partial class GhCli
{
    public async Task<PullRequestCommits> PullRequestWithCommitsAsync(string repoPath, int number, CancellationToken cancellationToken)
    {
        var endpoint = RestPullRequestEndpoint(number);
        var (exit, output, error) = await GhAsync(["api", endpoint], repoPath, cancellationToken);
        if (exit != 0)
        {
            throw new FlightException($"gh could not read PR #{number}: {(error.Trim().Length > 0 ? error : output).Trim()}");
        }
        PullRequest pull;
        try
        {
            pull = ParseRestPullRequest(output);
        }
        catch (Exception unreadable) when (unreadable is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new FlightException($"gh could not read PR #{number}: its answer is no pull request");
        }
        var (listExit, shas, listError) = await GhAsync(["api", "--paginate", $"{endpoint}/commits?per_page=100", "--jq", ".[].sha"], repoPath, cancellationToken);
        return listExit == 0
            ? new PullRequestCommits(pull, shas.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            : throw new FlightException($"gh could not list the commits of PR #{number}: {(listError.Trim().Length > 0 ? listError : shas).Trim()}");
    }
}
