using Microsoft.Extensions.DependencyInjection;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The harness's start (#1950): the repo watch's first pass runs on a pool thread and reads every repo under the roots, so one still
/// running when StartAsync returned landed its git runs after the test's own setup; the start waits for it, as for the PR loop's first look.
/// </summary>
public sealed class NodeHarnessFirstPassTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "p2h-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly SeededRepos _repos;

    public NodeHarnessFirstPassTests() => _repos = new SeededRepos(_root);

    public void Dispose() => _repos.Dispose();

    [Fact]
    public async Task TheRepoWatchsFirstPassIsOverBeforeStartReturnsSoItNeverReadsARepoAfterTheTestPutsOne()
    {
        _repos.Seed("tianwen");

        await using var node = await NodeHarness.StartAsync(Ct, git: _repos.Git, repoRoots: [_root]);

        node.App.Services.GetRequiredService<RepoWatch>().FirstPass.IsCompletedSuccessfully.ShouldBeTrue();
    }
}
