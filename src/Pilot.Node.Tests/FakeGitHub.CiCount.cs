using System.Collections.Concurrent;
using Pilot.Node.Flights;

namespace Pilot.Node.Tests;

/// <summary>The Actions reads of <see cref="FakeGitHub"/> for the CI capacity count (PIL987): what it answers, and how many calls it was asked.</summary>
internal sealed partial class FakeGitHub
{
    /// <summary>The owner's repos; null is a read GitHub refused.</summary>
    public CiRepo[]? CiRepos { get; set; }

    /// <summary>A repo's runs by <c>owner/name</c>; a repo with none listed answers a refusal (null).</summary>
    public ConcurrentDictionary<string, CiCountRun[]> CiRunsByRepo { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A run's jobs by run id; a run with none listed answers a refusal (null).</summary>
    public ConcurrentDictionary<long, CiCountJob[]> CiJobsByRun { get; } = new();

    /// <summary>Calls made to the three reads.</summary>
    public int CiCalls => _ciCalls;

    private int _ciCalls;

    public Task<CiRepo[]?> OwnerReposAsync(string owner, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _ciCalls);
        return Task.FromResult(CiRepos);
    }

    public Task<CiCountRun[]?> RepoRunsAsync(string repo, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _ciCalls);
        return Task.FromResult(CiRunsByRepo.TryGetValue(repo, out var runs) ? runs : null);
    }

    public Task<CiCountJob[]?> CiRunJobsAsync(string repo, long run, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _ciCalls);
        return Task.FromResult(CiJobsByRun.TryGetValue(run, out var jobs) ? jobs : null);
    }
}
