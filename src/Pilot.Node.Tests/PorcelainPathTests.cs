using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The path a <c>git status --porcelain</c> line names keeps its first letter whatever the line's status letters are (pilot #1567's
/// fixer card listed <c>rc/Pilot.Node/...</c>: each line was trimmed before its three status columns were cut, so a file changed only
/// in the worktree, <c> M src/...</c>, lost the <c>s</c>).
/// </summary>
public sealed class PorcelainPathTests
{
    [Theory]
    [InlineData(" M src/Pilot.Node/Sessions/SessionMessenger.cs", "src/Pilot.Node/Sessions/SessionMessenger.cs")]
    [InlineData("M  src/a.cs", "src/a.cs")]
    [InlineData("MM src/a.cs", "src/a.cs")]
    [InlineData(" D README.md", "README.md")]
    [InlineData("?? half.txt", "half.txt")]
    [InlineData("?? scratch/", "scratch")]
    [InlineData("R  old/a.cs -> new/b.cs", "new/b.cs")]
    [InlineData("?? \"with space.txt\"", "with space.txt")]
    public void ThePathIsReadAfterTheTwoStatusLettersAndTheSpace(string line, string path) =>
        Planes.PorcelainPath(line).ShouldBe(path);

    [Fact]
    public void AStoppedWorkersSummaryNamesAFileChangedOnlyInTheWorktreeWhole() =>
        StopGate.Summary("COD54", [" M README.md"]).ShouldContain("commit, revert or delete README.md and stopped again");
}
