using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>What two commits hold differently, read from their trees (<see cref="TreeDiff"/>): the parser of git's raw answer.</summary>
public sealed class TreeDiffTests
{
    private const string A = "1111111111111111111111111111111111111111";
    private const string B = "2222222222222222222222222222222222222222";
    private const string None = "0000000000000000000000000000000000000000";

    [Fact]
    public void EachPathComesWithItsModesAndObjectsWhateverIsInItsName()
    {
        var changes = TreeDiff.Parse($":100644 100755 {A} {B} M\0src/\u00dcber zug.cs\0:000000 120000 {None} {B} A\0a \"quoted\"\tname\0:160000 160000 {A} {B} M\0lib\0").ShouldNotBeNull();

        changes.ShouldBe([
            new TreeChange("src/\u00dcber zug.cs", "100644", "100755", A, B),
            new TreeChange("a \"quoted\"\tname", "000000", "120000", None, B),
            new TreeChange("lib", "160000", "160000", A, B),
        ]);
    }

    [Fact]
    public void NoAnswerIsNoDifferenceAndAnythingElseIsNoAnswer()
    {
        TreeDiff.Parse("").ShouldNotBeNull().ShouldBeEmpty();

        TreeDiff.Parse("src/a.cs\0").ShouldBeNull();
        TreeDiff.Parse($":100644 100644 {A} {B} M\0src/a.cs").ShouldBeNull();
        TreeDiff.Parse($":100644 100644 {A} {B} M\0\0").ShouldBeNull();
        TreeDiff.Parse($":100644 {A} {B} M\0src/a.cs\0").ShouldBeNull();
        TreeDiff.Parse("fatal: bad object").ShouldBeNull();
    }

    [Theory]
    [InlineData("100644", "100644", true)]
    [InlineData("100644", "100755", true)]
    [InlineData("000000", "100644", true)]
    [InlineData("100644", "000000", true)]
    [InlineData("100644", "120000", false)]
    [InlineData("000000", "120000", false)]
    [InlineData("160000", "160000", false)]
    public void ALinkAndASubmoduleAreNoPlainFiles(string before, string after, bool plainFile) =>
        new TreeChange("x", before, after, A, B).PlainFile.ShouldBe(plainFile);
}
