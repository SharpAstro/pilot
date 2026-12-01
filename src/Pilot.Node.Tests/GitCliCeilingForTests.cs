using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>GitCli.CeilingFor names the worktrees folder a cwd is under, and tolerates an empty cwd (pilot #1564).</summary>
public sealed class GitCliCeilingForTests
{
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void AnEmptyCwdHasNoCeilingAndDoesNotThrow(string cwd) => GitCli.CeilingFor(cwd).ShouldBeNull();

    [Fact]
    public void AFolderUnderTheWorktreesFolderHasThatFolderAsCeiling()
    {
        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "repo"));
        var worktrees = Path.Combine(root, ".claude", "worktrees");

        GitCli.CeilingFor(Path.Combine(worktrees, "x")).ShouldBe(worktrees);
        GitCli.CeilingFor(worktrees).ShouldBeNull();
        GitCli.CeilingFor(root).ShouldBeNull();
    }
}
