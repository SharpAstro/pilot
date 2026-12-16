using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

public sealed class PathFolderTests
{
    [Fact]
    public void ReturnsTheFolderOfAFilePath() =>
        PathFolder.Of(Path.Combine(Path.GetTempPath(), "pilot", "file.json")).ShouldBe(Path.Combine(Path.GetTempPath(), "pilot").TrimEnd(Path.DirectorySeparatorChar));

    [Fact]
    public void ThrowsNamingAPathWithNoFolder()
    {
        var root = Path.GetPathRoot(Path.GetTempPath()) ?? throw new InvalidOperationException("the temp path has no root");
        Should.Throw<InvalidOperationException>(() => PathFolder.Of(root)).Message.ShouldContain(root);
        Should.Throw<InvalidOperationException>(() => PathFolder.Of("")).Message.ShouldContain("no folder");
    }
}
