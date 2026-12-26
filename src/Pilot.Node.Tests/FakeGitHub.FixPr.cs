using Pilot.Node.Flights;

namespace Pilot.Node.Tests;

internal sealed partial class FakeGitHub
{
    /// <summary>The PRs a read by number answers, with their commits; a number not listed is one GitHub cannot read.</summary>
    public Dictionary<int, PullRequestCommits> PrCommits { get; } = [];

    public Task<PullRequestCommits> PullRequestWithCommitsAsync(string repoPath, int number, CancellationToken cancellationToken) =>
        PrCommits.TryGetValue(number, out var read)
            ? Task.FromResult(read)
            : Task.FromException<PullRequestCommits>(new FlightException($"gh could not read PR #{number}: offline"));
}
