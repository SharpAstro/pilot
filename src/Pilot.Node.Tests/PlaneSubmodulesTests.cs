using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// #1837: the node's own moves of a plane's HEAD leave a submodule at its old pin, so the plane reads dirty. <see cref="PlaneSubmodules.SyncAsync"/>
/// inits the uninitialized submodules and heals the stale ones where the plane holds a .gitmodules, and only there; a checkout ahead of its pin is left.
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
    public async Task ARepoWithGitmodulesInitsOnlyItsUninitializedSubmodulesInThePlane()
    {
        File.WriteAllText(Path.Combine(_plane, ".gitmodules"), "[submodule \"lib\"]\n\tpath = lib\n\turl = https://example.com/lib.git\n");
        var git = new ScriptedGit(new GitRun(0, $"-{Old} lib\n {Pin} done (heads/main)\n+{Pin} ahead (heads/main)\n", ""));

        await PlaneSubmodules.SyncAsync(git, _plane, Ct);

        git.Ran.Where(r => r.Args.StartsWith("submodule", StringComparison.Ordinal)).ShouldBe([
            ("submodule status", _plane),
            ("submodule update --init --recursive -- lib", _plane),
        ]);
    }

    [Fact]
    public async Task TheSyncHealsAStaleCheckoutAndLeavesOneAheadOfItsPin()
    {
        Modules();
        var stale = new HealGit(Gitlink(".M", "SC..") + "\n", ancestor: 0, submoduleStatus: $"+{Old} lib/sub (heads/main)\n");
        var ahead = new HealGit(Gitlink(".M", "SC..") + "\n", ancestor: 1, submoduleStatus: $"+{Old} lib/sub (heads/main)\n");

        await PlaneSubmodules.SyncAsync(stale, _plane, Ct);
        await PlaneSubmodules.SyncAsync(ahead, _plane, Ct);

        stale.Ran.ShouldContain(("submodule update --init --recursive -- lib/sub", _plane));
        ahead.Ran.ShouldNotContain(r => r.Args.StartsWith("submodule update", StringComparison.Ordinal));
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

    private const string Pin = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string Old = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    private static string Gitlink(string flags, string status, string path = "lib/sub") => $"1 {flags} {status} 160000 160000 160000 {Old} {Pin} {path}";

    /// <summary>A git that answers from a script: status reads, the submodule's commit and its ancestry (the exit of merge-base).</summary>
    private sealed class HealGit(string v2, int ancestor, bool pinKnown = true, bool pinFetchedLater = false, string submoduleStatus = "") : IGit
    {
        public List<(string Args, string Cwd)> Ran { get; } = [];

        private bool _fetched;

        public Task<GitRun> RunAsync(IReadOnlyList<string> args, string cwd, CancellationToken cancellationToken)
        {
            var line = string.Join(' ', args);
            Ran.Add((line, cwd));
            var answer = line switch
            {
                "status --porcelain" => new GitRun(0, " M lib/sub\n", ""),
                "status --porcelain=v2" => new GitRun(0, v2, ""),
                "submodule status" => new GitRun(0, submoduleStatus, ""),
                "rev-parse HEAD" => new GitRun(0, Old + "\n", ""),
                _ when line.StartsWith("cat-file -e", StringComparison.Ordinal) => pinKnown || (pinFetchedLater && _fetched) ? new GitRun(0, "", "") : new GitRun(1, "", "fatal: not a commit"),
                "fetch --quiet origin" => Fetched(),
                _ when line.StartsWith("merge-base --is-ancestor", StringComparison.Ordinal) => new GitRun(ancestor, "", ""),
                _ => new GitRun(0, "", ""),
            };
            return Task.FromResult(answer);
        }

        private GitRun Fetched()
        {
            _fetched = true;
            return new GitRun(0, "", "");
        }

        public bool Updated => Ran.Any(r => r.Args.StartsWith("submodule update --init --recursive -- ", StringComparison.Ordinal));
    }

    private void Modules() => File.WriteAllText(Path.Combine(_plane, ".gitmodules"), "[submodule \"lib/sub\"]\n\tpath = lib/sub\n\turl = https://example.com/lib.git\n");

    [Fact]
    public async Task AStaleAncestorCheckoutIsUpdatedToItsPinInThePlane()
    {
        Modules();
        var git = new HealGit(Gitlink(".M", "SC..") + "\n", ancestor: 0);

        await PlaneSubmodules.HealStaleAsync(git, _plane, Ct);

        git.Ran.ShouldContain(("submodule update --init --recursive -- lib/sub", _plane));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(128)]
    public async Task AnAheadOrDivergedCheckoutIsLeft(int ancestorExit)
    {
        Modules();
        var git = new HealGit(Gitlink(".M", "SC..") + "\n", ancestor: ancestorExit);

        await PlaneSubmodules.HealStaleAsync(git, _plane, Ct);

        git.Updated.ShouldBeFalse();
    }

    [Fact]
    public async Task APinTheSubmoduleLacksIsFetchedThenChecked()
    {
        Modules();
        var git = new HealGit(Gitlink(".M", "SC..") + "\n", ancestor: 0, pinKnown: false, pinFetchedLater: true);

        await PlaneSubmodules.HealStaleAsync(git, _plane, Ct);

        var sub = Path.Combine(_plane, "lib/sub");
        git.Ran.ShouldContain(("fetch --quiet origin", sub));
        git.Updated.ShouldBeTrue();
    }

    [Fact]
    public async Task APinStillMissingAfterTheFetchIsLeft()
    {
        Modules();
        var git = new HealGit(Gitlink(".M", "SC..") + "\n", ancestor: 0, pinKnown: false);

        await PlaneSubmodules.HealStaleAsync(git, _plane, Ct);

        git.Updated.ShouldBeFalse();
    }

    [Theory]
    [InlineData(".M", "S.M.")]
    [InlineData(".M", "S..U")]
    [InlineData("M.", "SC..")]
    public async Task ADirtyInsideOrStagedGitlinkIsLeft(string flags, string status)
    {
        Modules();
        var git = new HealGit(Gitlink(flags, status) + "\n", ancestor: 0);

        await PlaneSubmodules.HealStaleAsync(git, _plane, Ct);

        git.Updated.ShouldBeFalse();
    }

    [Fact]
    public async Task AFileChangeBesideAStaleGitlinkLeavesTheFileAndHealsTheGitlink()
    {
        Modules();
        var git = new HealGit("1 .M N... 100644 100644 100644 " + Old + " " + Old + " src/a.cs\n" + Gitlink(".M", "SC..") + "\n", ancestor: 0);

        await PlaneSubmodules.HealStaleAsync(git, _plane, Ct);

        git.Ran.Count(r => r.Args.StartsWith("submodule update", StringComparison.Ordinal)).ShouldBe(1);
        git.Ran.ShouldNotContain(r => r.Args.Contains("src/a.cs", StringComparison.Ordinal) && r.Args.StartsWith("submodule", StringComparison.Ordinal));
    }

    [Fact]
    public async Task NoGitmodulesMakesNoGitRunInTheHeal()
    {
        var git = new HealGit(Gitlink(".M", "SC..") + "\n", ancestor: 0);

        await PlaneSubmodules.HealStaleAsync(git, _plane, Ct);

        git.Ran.ShouldBeEmpty();
    }
}
