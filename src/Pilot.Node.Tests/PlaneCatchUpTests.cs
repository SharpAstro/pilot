using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// #892: a plane was branched from the base once, when its flight was made, so a flight held for days planned and worked on an old main
/// (TIA1993's first leg ran 167 commits behind). Before a planner, a validator or a worker starts, the node fetches and fast-forwards a plane
/// that holds no commits of its own and nothing uncommitted; one with its own work is left to its worker's merge.
/// </summary>
public sealed class PlaneCatchUpTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // A plane whose git answers as told: how many commits it has of its own, how far behind origin/main it is, and whether it is clean.
    private sealed class PlaneGit(int own, int behind, bool clean = true, bool fetchOk = true) : IGit
    {
        public List<string> Ran { get; } = [];

        public Task<GitRun> RunAsync(IReadOnlyList<string> args, string cwd, CancellationToken cancellationToken)
        {
            Ran.Add(string.Join(' ', args));
            return Task.FromResult(args switch
            {
                ["remote", "get-url", "origin"] => new GitRun(0, "https://github.com/acme/widget.git", ""),
                ["fetch", ..] => fetchOk ? new GitRun(0, "", "") : new GitRun(128, "", "fatal: unable to access: Could not resolve host: github.com"),
                ["status", "--porcelain"] => new GitRun(0, clean ? "" : " M src/A.cs\n", ""),
                ["rev-list", "--count", "origin/main..HEAD"] => new GitRun(0, own + "\n", ""),
                ["rev-list", "--count", "HEAD..origin/main"] => new GitRun(0, behind + "\n", ""),
                ["merge", "--ff-only", ..] => new GitRun(0, "", ""),
                _ => new GitRun(1, "", "not modelled"),
            });
        }
    }

    private static (Planes Planes, StringWriter Said) Of(PlaneGit git)
    {
        var said = new StringWriter();
        return (new Planes(git) { Error = said }, said);
    }

    [Fact]
    public async Task APlaneWithNoCommitsOfItsOwnIsFastForwardedToTheBase()
    {
        var git = new PlaneGit(own: 0, behind: 167);
        var (planes, said) = Of(git);

        (await planes.CatchUpAsync("/r/widget/.claude/worktrees/TIA1993", "origin/main", Ct)).ShouldNotBeNull().ShouldContain("fast-forwarded 167 commit(s) to origin/main");

        git.Ran.ShouldContain("merge --ff-only --quiet origin/main");
        said.ToString().ShouldContain("fast-forwarded 167");
    }

    [Theory]
    [InlineData(2, 5, true)]
    [InlineData(0, 5, false)]
    [InlineData(0, 0, true)]
    public async Task APlaneWithItsOwnWorkOrUncommittedFilesOrUpToDateIsLeftAsItIs(int own, int behind, bool clean)
    {
        var git = new PlaneGit(own, behind, clean);
        var (planes, _) = Of(git);

        (await planes.CatchUpAsync("/r/p", "main", Ct)).ShouldBeNull();

        git.Ran.ShouldNotContain(r => r.StartsWith("merge", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AFailedFetchIsSaidAndThePlaneIsLeft()
    {
        var git = new PlaneGit(own: 0, behind: 3, fetchOk: false);
        var (planes, said) = Of(git);

        (await planes.CatchUpAsync("/r/p", "origin/main", Ct)).ShouldBeNull();

        said.ToString().ShouldContain("git fetch origin failed in /r/p");
        git.Ran.ShouldNotContain(r => r.StartsWith("merge", StringComparison.Ordinal));
    }

    /// <summary>The issue's own test, on real git: a flight's plane is made, origin/main moves on, and the catch-up finds the new commit in the plane.</summary>
    [Fact]
    [Trait("Category", "Slow")]
    public async Task OnRealGitThePlaneHoldsTheCommitOriginGainedAfterItWasMade()
    {
        var root = Directory.CreateTempSubdirectory("p2cu-").FullName;
        var repo = SeedRepo.Make(root);
        var git = new GitCli();
        var planes = new Planes(git);
        var plane = await planes.MakeAsync(repo, "TIA1993", Ct);

        // Another clone moves origin/main on, as TIA1991's landing did.
        var other = Path.Combine(root, "other");
        HelperGit.Run(root, ["clone", "-q", Path.Combine(root, "origin.git"), other]);
        File.WriteAllText(Path.Combine(other, "landed.txt"), "TIA1991's work\n");
        HelperGit.Run(other, ["add", "landed.txt"]);
        HelperGit.Run(other, ["-c", "user.name=t", "-c", "user.email=t@example.com", "commit", "-q", "-m", "TIA1991 landed"]);
        HelperGit.Run(other, ["push", "-q", "origin", "HEAD:main"]);
        var landed = HelperGit.Run(other, ["rev-parse", "HEAD"]);

        (await planes.CatchUpAsync(plane.Worktree, plane.Base, Ct)).ShouldNotBeNull();

        HelperGit.Run(plane.Worktree, ["rev-parse", "HEAD"]).ShouldBe(landed);
        File.Exists(Path.Combine(plane.Worktree, "landed.txt")).ShouldBeTrue();
    }
}
