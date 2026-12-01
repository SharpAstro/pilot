using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// #892: a plane is cut from the remote's default branch fresh from a fetch, and RemoteBaseAsync dropped the fetch's result, so a plane could be cut from
/// a stale ref with nothing said. A failed fetch is said in the node's log, naming the repo and git's words; a fetch that goes through says nothing.
/// </summary>
public sealed class PlaneBaseFetchTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // A repo with an origin whose fetch answers as told, and whose origin/HEAD names origin/main.
    private sealed class OriginGit(bool fetchOk) : IGit
    {
        public Task<GitRun> RunAsync(IReadOnlyList<string> args, string cwd, CancellationToken cancellationToken) => Task.FromResult(args switch
        {
            ["remote", "get-url", "origin"] => new GitRun(0, "https://github.com/acme/widget.git", ""),
            ["fetch", ..] => fetchOk ? new GitRun(0, "", "") : new GitRun(128, "", "fatal: unable to access 'https://github.com/acme/widget.git/': Could not resolve host: github.com"),
            ["symbolic-ref", "--short", "refs/remotes/origin/HEAD"] => new GitRun(0, "origin/main", ""),
            _ => new GitRun(1, "", "not modelled"),
        });
    }

    [Fact]
    public async Task AFailedFetchIsSaidAndTheBaseIsStillRead()
    {
        var said = new StringWriter();
        var planes = new Planes(new OriginGit(fetchOk: false)) { Error = said };

        (await planes.RemoteBaseAsync("/r/widget", Ct)).ShouldBe("origin/main");

        said.ToString().ShouldContain("git fetch origin failed in /r/widget (fatal: unable to access");
        said.ToString().ShouldContain("which may be behind");
    }

    [Fact]
    public async Task AFetchThatGoesThroughSaysNothing()
    {
        var said = new StringWriter();
        var planes = new Planes(new OriginGit(fetchOk: true)) { Error = said };

        (await planes.RemoteBaseAsync("/r/widget", Ct)).ShouldBe("origin/main");

        said.ToString().ShouldBeEmpty();
    }
}
