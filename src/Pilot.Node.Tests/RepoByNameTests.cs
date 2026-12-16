using Pilot.Commands;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A repo by its name (PIL1862): the watchtower runs outside every repo, so its --repo SharpAstro/pilot was once resolved as a path
/// against its own folder and refused. The CLI sends a name as given; the node finds it among its own repos. All in memory.
/// </summary>
public sealed class RepoByNameTests
{
    private static readonly RepoInfo[] Repos =
    [
        new() { Name = "pilot", Path = "/org/pilot", GitHub = "SharpAstro/pilot", Flights = 5 },
        new() { Name = "tianwen", Path = "/org/tianwen", GitHub = "SharpAstro/tianwen", Flights = 2 },
        new() { Name = "scratch", Path = "/org/scratch", GitHub = null, Flights = 0 },
    ];

    private static readonly string Here = Path.GetTempPath();

    [Fact]
    public void ANameNoFolderHasIsSentAsGiven()
    {
        using var local = new NodeClient(Path.Combine(Here, "x.sock"));

        PilotCommand.RepoPath(local, "SharpAstro/pilot", Here, _ => false).ShouldBe("SharpAstro/pilot");
        PilotCommand.RepoPath(local, " pilot ", Here, _ => false).ShouldBe("pilot");
    }

    [Fact]
    public void AFolderThatExistsIsAPathAsBefore()
    {
        using var local = new NodeClient(Path.Combine(Here, "x.sock"));

        PilotCommand.RepoPath(local, "pilot", Here, _ => true).ShouldBe(Path.GetFullPath("pilot", Here));
    }

    [Fact]
    public void ARootedPathAndNoValueStayAsBefore()
    {
        using var local = new NodeClient(Path.Combine(Here, "x.sock"));
        var rooted = Path.GetFullPath(Path.Combine(Here, "somewhere"));

        PilotCommand.RepoPath(local, rooted, Here, _ => false).ShouldBe(rooted);
        PilotCommand.RepoPath(local, null, Here, _ => false).ShouldBe(Path.GetFullPath(Here));
    }

    [Fact]
    public void OverTheLanANameIsSentAsGivenToo()
    {
        using var remote = NodeClient.Remote("172.27.11.241:47731");

        PilotCommand.RepoPath(remote, "SharpAstro/pilot", Here).ShouldBe("SharpAstro/pilot");
        Should.Throw<PilotCommand.UsageException>(() => PilotCommand.RepoPath(remote, null, Here)).Message.ShouldContain("name");
    }

    [Fact]
    public void TheDescriptionOffersTheNameAndThePath() =>
        PilotCommand.RepoOptionDescription.ShouldContain("owner/name");

    [Theory]
    [InlineData("pilot")]
    [InlineData("PILOT")]
    [InlineData("SharpAstro/pilot")]
    [InlineData("sharpastro/PILOT")]
    public void TheNodeFindsARepoByNameOrOwnerSlashName(string given) =>
        RepoByName.Find(Repos, given)?.Path.ShouldBe("/org/pilot");

    [Fact]
    public void TheNodeFindsARepoWithNoRemoteByItsFolderName() =>
        RepoByName.Find(Repos, "scratch")?.Path.ShouldBe("/org/scratch");

    [Fact]
    public void AnUnknownNameIsRefusedNamingTheKnownRepos()
    {
        RepoByName.Find(Repos, "nope").ShouldBeNull();

        var said = RepoByName.Unknown("nope", Repos);

        said.ShouldContain("nope");
        said.ShouldContain("pilot, tianwen, scratch");
        RepoByName.Unknown("nope", []).ShouldContain("none");
    }

    [Fact]
    public void ARootedPathStaysAPathForTheNodeToResolve()
    {
        var rooted = Path.GetFullPath(Path.Combine(Here, "clone"));

        RepoByName.PathOf(rooted, null).ShouldBe(rooted);
    }

    [Fact]
    public void ANameWithNoCatalogIsRefused() =>
        Should.Throw<FlightException>(() => RepoByName.PathOf("SharpAstro/pilot", null)).Message.ShouldContain("none");
}
