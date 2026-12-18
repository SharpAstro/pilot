using System.Collections.Concurrent;
using Pilot.Node.Flights;

namespace Pilot.Node.Tests;

/// <summary>What <see cref="FakeGitHub"/> answers for a leg's check on CI (PIL987): a script for the runs of a commit, the dispatches made, and whether the repo is public.</summary>
internal sealed partial class FakeGitHub
{
    /// <summary>When set and it answers non-null, these are the runs of the commit asked for; a test scripts a run's life with it.</summary>
    public Func<string, WorkflowRun[]?>? RunsHook { get; set; }

    /// <summary>The branches a workflow was dispatched on, as <c>workflow@branch</c>.</summary>
    public ConcurrentQueue<string> Dispatched { get; } = new();

    /// <summary>Whether the repo is public; a private one never gets a check.</summary>
    public bool RepoIsPublic { get; set; } = true;

    public Task DispatchWorkflowAsync(string repoPath, string workflow, string branch, CancellationToken cancellationToken)
    {
        Dispatched.Enqueue($"{workflow}@{branch}");
        return Task.CompletedTask;
    }

    public Task<bool> RepoPublicAsync(string repoPath, CancellationToken cancellationToken) => Task.FromResult(RepoIsPublic);
}
