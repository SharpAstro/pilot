using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// #1837: the node's own moves of a plane's HEAD leave a submodule at its old pin, so the plane reads dirty. <see cref="PlaneSubmodules.SyncAsync"/>
/// runs <c>git submodule update --init --recursive</c> where the plane holds a .gitmodules, and only there.
/// </summary>
public sealed class PlaneSubmodulesTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _plane = Path.Combine(Path.GetTempPath(), "p2s-" + Guid.NewGuid().ToString("N")[..8]);

    public PlaneSubmodulesTests() => Directory.CreateDirectory(_plane);

    public void Dispose() => Directory.Delete(_plane, recursive: true);

    private sealed class ScriptedGit(GitRun answer) : IGit
    {
        public List<(string Args, string Cwd)> Ran { get; } = [];

        public Task<GitRun> RunAsync(IReadOnlyList<string> args, string cwd, CancellationToken cancellationToken)
        {
            Ran.Add((string.Join(' ', args), cwd));
            return Task.FromResult(answer);
        }
    }

    [Fact]
    public async Task ARepoWithNoGitmodulesMakesNoGitRun()
    {
        var git = new ScriptedGit(new GitRun(0, "", ""));

        await PlaneSubmodules.SyncAsync(git, _plane, Ct);

        git.Ran.ShouldBeEmpty();
        PlaneSubmodules.UsesSubmodules(_plane).ShouldBeFalse();
    }

    [Fact]
    public async Task ARepoWithGitmodulesUpdatesItsSubmodulesInThePlane()
    {
        File.WriteAllText(Path.Combine(_plane, ".gitmodules"), "[submodule \"lib\"]\n\tpath = lib\n\turl = https://example.com/lib.git\n");
        var git = new ScriptedGit(new GitRun(0, "", ""));

        await PlaneSubmodules.SyncAsync(git, _plane, Ct);

        git.Ran.ShouldBe([("submodule update --init --recursive", _plane)]);
    }

    [Fact]
    public async Task AFailedUpdateIsSaidAndNotThrown()
    {
        File.WriteAllText(Path.Combine(_plane, ".gitmodules"), "[submodule \"lib\"]\n\tpath = lib\n");
        var git = new ScriptedGit(new GitRun(1, "", "fatal: could not fetch lib"));
        var was = System.Console.Error;
        var said = new StringWriter();
        System.Console.SetError(said);
        try
        {
            await PlaneSubmodules.SyncAsync(git, _plane, Ct);
        }
        finally
        {
            System.Console.SetError(was);
        }

        said.ToString().ShouldContain("fatal: could not fetch lib");
    }
}
