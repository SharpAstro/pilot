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

        // The first git run of the pass is held at a gate that only a later task opens (after a hop off the pass's thread), so a start that
        // did not wait for FirstPass returns with the gate still shut and the pass unfinished.
        var gated = new GatedGit(_repos.Git);

        await using var node = await NodeHarness.StartAsync(Ct, git: gated, repoRoots: [_root]);

        gated.Opened.ShouldBeTrue("the start returned while the repo watch's first pass was still held");
        node.App.Services.GetRequiredService<RepoWatch>().FirstPass.IsCompletedSuccessfully.ShouldBeTrue();
    }

    /// <summary>Holds the first run until a separate task opens the gate; every later run goes straight through.</summary>
    private sealed class GatedGit(IGit inner) : IGit
    {
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _first;

        public bool Opened { get; private set; }

        public async Task<GitRun> RunAsync(IReadOnlyList<string> args, string cwd, CancellationToken cancellationToken)
        {
            if (Interlocked.Exchange(ref _first, 1) == 0)
            {
                _ = Task.Run(() =>
                {
                    Opened = true;
                    _gate.SetResult();
                }, cancellationToken);
                await _gate.Task.WaitAsync(cancellationToken);
            }
            return await inner.RunAsync(args, cwd, cancellationToken);
        }
    }
}
