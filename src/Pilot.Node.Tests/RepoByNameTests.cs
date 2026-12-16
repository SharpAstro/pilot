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
        RepoByName.Find(Repos, given).ShouldNotBeNull().Path.ShouldBe("/org/pilot");

    [Fact]
    public void TheNodeFindsARepoWithNoRemoteByItsFolderName() =>
        RepoByName.Find(Repos, "scratch").ShouldNotBeNull().Path.ShouldBe("/org/scratch");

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
    public void ABareNameTwoClonesShareIsRefusedListingEachOwnerSlashName()
    {
        RepoInfo[] twins =
        [
            new() { Name = "pilot", Path = "/a/pilot", GitHub = "SharpAstro/pilot", Flights = 5 },
            new() { Name = "pilot", Path = "/b/pilot", GitHub = "sebgod/pilot", Flights = 1 },
        ];

        var said = Should.Throw<FlightException>(() => RepoByName.Find(twins, "pilot")).Message;

        said.ShouldContain("SharpAstro/pilot");
        said.ShouldContain("sebgod/pilot");
        RepoByName.Find(twins, "sebgod/pilot").ShouldNotBeNull().Path.ShouldBe("/b/pilot");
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

    // A checkout's Claude Code project folder (PIL1862): every character that is not an ASCII letter or digit becomes '-'.
    [Theory]
    [InlineData(@"C:\Users\SebastianGodelet\source\repos\sharpastro\pilot", "C--Users-SebastianGodelet-source-repos-sharpastro-pilot")]
    [InlineData(@"C:\Users\SebastianGodelet\source\repos\sharpastro\pilot\.claude\worktrees\pil1862", "C--Users-SebastianGodelet-source-repos-sharpastro-pilot--claude-worktrees-pil1862")]
    [InlineData("/home/sebgod/src/pilot", "-home-sebgod-src-pilot")]
    [InlineData("/home/u/my repo_v2", "-home-u-my-repo-v2")]
    public void ACheckoutsProjectFolderIsItsPathWithEveryOtherCharacterADash(string checkout, string folder) =>
        ClaudeProjectFolders.NameOf(checkout).ShouldBe(folder);

    [Fact]
    public void TheMemoryFolderAndItsIndexSitUnderTheConfigDirsProjects()
    {
        var config = Path.Combine(Here, "cfg");
        const string Checkout = "/org/pilot";

        ClaudeProjectFolders.ProjectOf(Checkout, config).ShouldBe(Path.Combine(config, "projects", "-org-pilot"));
        ClaudeProjectFolders.MemoryOf(Checkout, config).ShouldBe(Path.Combine(config, "projects", "-org-pilot", "memory"));
        ClaudeProjectFolders.MemoryIndexOf(Checkout, config).ShouldBe(Path.Combine(config, "projects", "-org-pilot", "memory", "MEMORY.md"));
    }

    [Fact]
    public void AFileToolOnARepoMemoryFolderIsSafeAndOneOutsideOrClimbingOutIsNot()
    {
        var config = Path.Combine(Here, "cfg");
        var watchtower = Path.Combine(Here, "watchtower");
        var memory = ClaudeProjectFolders.MemoryOf("/org/pilot", config);

        Safe("Read", Path.Combine(memory, "MEMORY.md")).ShouldBeTrue();
        Safe("Write", Path.Combine(memory, "owner-rule.md")).ShouldBeTrue();
        Safe("Edit", Path.Combine(memory, "sub", "x.md")).ShouldBeTrue();
        // Outside: another folder of the project, another project's settings, a path climbing out with .., and a tool that is no file tool.
        Safe("Read", Path.Combine(config, "projects", "-org-pilot", "session.jsonl")).ShouldBeFalse();
        Safe("Write", Path.Combine(config, "settings.json")).ShouldBeFalse();
        Safe("Write", Path.Combine(memory, "..", "..", "..", "settings.json")).ShouldBeFalse();
        Safe("Write", Path.Combine(memory, "..", "other.md")).ShouldBeFalse();
        Safe("Write", memory).ShouldBeFalse();
        Safe("Bash", Path.Combine(memory, "MEMORY.md")).ShouldBeFalse();

        bool Safe(string tool, string path)
        {
            using var input = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(new { file_path = path }));
            return PermissionGate.SafeInMemory(watchtower, tool, input.RootElement, config);
        }
    }
}
