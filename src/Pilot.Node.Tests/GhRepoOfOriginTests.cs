using System.Diagnostics;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>gh is asked about origin's repo (PIL2247), on git folders written as files: no process is started.</summary>
public sealed class GhRepoOfOriginTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pilot-ghorigin-" + Guid.NewGuid().ToString("N"));

    public void Dispose() => TestDirs.DeleteTree(_root);

    private string Write(string relative, string text)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path) ?? throw new InvalidOperationException("no folder for " + path));
        File.WriteAllText(path, text);
        return path;
    }

    private string Clone(string origin)
    {
        Write("clone/.git/HEAD", "ref: refs/heads/main\n");
        Write("clone/.git/config",
            $"[remote \"upstream\"]\n\turl = https://github.com/acme/widget.git\n[remote \"origin\"]\n\turl = {origin}\n");
        return Path.Combine(_root, "clone");
    }

    private static string? GhRepo(string folder)
    {
        var start = new ProcessStartInfo("gh") { WorkingDirectory = folder };
        GhCli.AskForRepoOfOrigin(start);
        return start.Environment.TryGetValue("GH_REPO", out var repo) ? repo : null;
    }

    [Theory]
    [InlineData("https://github.com/fork/widget.git")]
    [InlineData("git@github.com:fork/widget.git")]
    public void ACloneWithAnUpstreamRemoteAsksForOriginsRepo(string origin) => GhRepo(Clone(origin)).ShouldBe("fork/widget");

    [Fact]
    public void AWorktreeOfTheCloneAsksForOriginsRepo()
    {
        Clone("https://github.com/fork/widget.git");
        Write("clone/.git/worktrees/plane/HEAD", "ref: refs/heads/flight/x\n");
        Write("clone/.git/worktrees/plane/commondir", "../..\n");
        Write("plane/.git", $"gitdir: {Path.Combine(_root, "clone", ".git", "worktrees", "plane")}\n");

        GhRepo(Path.Combine(_root, "plane")).ShouldBe("fork/widget");
    }

    // The tests above call AskForRepoOfOrigin themselves; these two go through GhCli's two runners, so one fails if its runner starts
    // gh without it. Both make a REST read, which a GraphQL budget hold never refuses before the start.
    [Fact]
    public Task GhCliStartsGhAskingForOriginsRepo() =>
        AssertStartsGhForOrigin((clone, ct) => new GhCli().RepoPublicAsync(clone, ct));

    // The runner with bytes in and out, which writes a design's commit and branch: called itself, as every public way to it asks
    // gh through the other runner first.
    [Fact]
    public Task GhCliStartsGhWithBytesAskingForOriginsRepo() =>
        AssertStartsGhForOrigin((clone, ct) => GhCli.RunBytesAsync(["api", "repos/{owner}/{repo}/contents/x"], clone, null, ct));

    private async Task AssertStartsGhForOrigin(Func<string, CancellationToken, Task> call)
    {
        var clone = Clone("https://github.com/fork/widget.git");
        var started = new List<ProcessStartInfo>();
        using var catching = TestEnvironment.CatchingStarts(started.Add);

        await Should.ThrowAsync<ProcessStartCaughtException>(() => call(clone, TestContext.Current.CancellationToken));

        var start = started.ShouldHaveSingleItem();
        start.FileName.ShouldBe("gh");
        start.WorkingDirectory.ShouldBe(clone);
        start.Environment["GH_REPO"].ShouldBe("fork/widget");
    }

    [Fact]
    public void WithNoGitHubOriginTheEnvironmentIsLeftAsInherited()
    {
        var inherited = Environment.GetEnvironmentVariable("GH_REPO");
        var plain = Path.Combine(_root, "plain");
        Directory.CreateDirectory(plain);

        GhRepo(plain).ShouldBe(inherited);
        GhRepo(Clone("https://dev.azure.com/acme/_git/widget")).ShouldBe(inherited);
    }
}
