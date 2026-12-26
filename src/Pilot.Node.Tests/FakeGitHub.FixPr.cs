using System.Collections.Concurrent;
using Pilot.Node.Flights;

namespace Pilot.Node.Tests;

internal sealed partial class FakeGitHub
{
    /// <summary>The PRs a read by number answers, with their commits; a number not listed is one GitHub cannot read.</summary>
    public ConcurrentDictionary<int, PullRequestCommits> PrCommits { get; } = new();

    private int _prReads;

    /// <summary>How many reads of a PR with its commits were made.</summary>
    public int PrCommitReads => Volatile.Read(ref _prReads);

    public Task<PullRequestCommits> PullRequestWithCommitsAsync(string repoPath, int number, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _prReads);
        return PrCommits.TryGetValue(number, out var read)
            ? Task.FromResult(read)
            : Task.FromException<PullRequestCommits>(new FlightException($"gh could not read PR #{number}: offline"));
    }
}
