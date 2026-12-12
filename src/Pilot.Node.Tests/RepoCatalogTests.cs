using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>The new-flight wizard's repos: the clones under the roots, their GitHub names, the busiest first.</summary>
public sealed class RepoCatalogTests : IDisposable
{
    private readonly string _root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "p2r-" + Guid.NewGuid().ToString("N")[..8])).FullName;

    public void Dispose() => TestDirs.DeleteTree(_root);

    // A folder that looks like a clone: a .git folder, with an origin when given.
    private string Clone(string name, string? origin = null)
    {
        var folder = Path.Combine(_root, name);
        var git = Directory.CreateDirectory(Path.Combine(folder, ".git")).FullName;
        File.WriteAllText(Path.Combine(git, "config"), origin is null
            ? "[core]\n\tbare = false\n"
            : $"[core]\n\tbare = false\n[remote \"origin\"]\n\turl = {origin}\n\tfetch = +refs/heads/*:refs/remotes/origin/*\n");
        return folder;
    }

    [Fact]
    public void TheClonesUnderARootAreOfferedWithTheirGitHubNamesTheBusiestFirst()
    {
        Clone("Zeta.Lib", "https://github.com/SharpAstro/Zeta.Lib.git");
        var tianwen = Clone("tianwen", "git@github.com:SharpAstro/tianwen.git");
        Clone("local-only");
        // A worktree or submodule's .git is a file: no repo of its own.
        var worktree = Directory.CreateDirectory(Path.Combine(_root, "a-worktree")).FullName;
        File.WriteAllText(Path.Combine(worktree, ".git"), "gitdir: elsewhere\n");
        var state = new NodeState(new InMemoryJournal(), TimeProvider.System);
        state.PutFlight(new FlightRow
        {
            Code = "TIA1", Repo = "tianwen", RepoPath = tianwen, Issue = 1, Branch = "flight/tia1", Worktree = "/w", Base = "main",
            State = FlightState.Landed, CreatedAt = DateTimeOffset.UnixEpoch,
        });

        // The flight's repo's folder is a root by itself: no root given.
        var repos = new RepoCatalog(state, new NodeOptions("/tmp/n.sock", "/tmp/data")).Repos();

        repos.Select(r => (r.Name, r.GitHub, r.Flights)).ShouldBe([
            ("tianwen", "SharpAstro/tianwen", 1),
            ("local-only", null, 0),
            ("Zeta.Lib", "SharpAstro/Zeta.Lib", 0),
        ]);
    }

    [Fact]
    public void ACloneIsFoundByItsOriginOverTwoRootsIgnoringCaseInBothUrlForms()
    {
        var second = Path.Combine(_root, "second");
        Clone("a-lib", "https://github.com/SharpAstro/DIR.Lib.git");
        var git = Directory.CreateDirectory(Path.Combine(second, "elsewhere", ".git")).FullName;
        File.WriteAllText(Path.Combine(git, "config"), "[remote \"origin\"]\n\turl = git@github.com:SharpAstro/Console.Lib.git\n");
        Clone("no-origin");
        var catalog = new RepoCatalog(new NodeState(new InMemoryJournal(), TimeProvider.System), new NodeOptions(Path.Combine(_root, "n.sock"), Path.Combine(_root, "data"), RepoRootsGiven: [_root, second]));

        catalog.CloneOf("sharpastro/dir.lib").ShouldBe(Path.Combine(_root, "a-lib"));
        catalog.CloneOf("SharpAstro/Console.Lib").ShouldBe(Path.Combine(second, "elsewhere"));
        catalog.CloneOf("SharpAstro/no-origin").ShouldBeNull();
        catalog.CloneOf("SharpAstro/Missing").ShouldBeNull();
    }

    [Fact]
    public void ABesideFolderWhoseOriginNamesAnotherRepoIsSkippedForTheCloneWithTheRightOrigin()
    {
        var flightRepo = Clone("tianwen", "https://github.com/SharpAstro/tianwen.git");
        Clone("DIR.Lib", "https://github.com/DrawboardLtd/DIR.Lib.git");
        var second = Path.Combine(_root, "second");
        var git = Directory.CreateDirectory(Path.Combine(second, "DIR.Lib", ".git")).FullName;
        File.WriteAllText(Path.Combine(git, "config"), "[remote \"origin\"]\n\turl = https://github.com/SharpAstro/DIR.Lib.git\n");
        var catalog = new RepoCatalog(new NodeState(new InMemoryJournal(), TimeProvider.System), new NodeOptions(Path.Combine(_root, "n.sock"), Path.Combine(_root, "data"), RepoRootsGiven: [_root, second]));

        RepoCatalog.Locate(new FakeGitHub(), catalog, flightRepo, "SharpAstro/DIR.Lib").ShouldBe(Path.Combine(second, "DIR.Lib"));
        RepoCatalog.Locate(new FakeGitHub(), catalog, flightRepo, "DrawboardLtd/DIR.Lib").ShouldBe(Path.Combine(_root, "DIR.Lib"));
    }

    // A link at <paramref name="link"/> to the folder <paramref name="target"/>: a junction on Windows, as the sebgod root's are
    // (one needs no privilege, where a symbolic link needs developer mode), a symbolic link elsewhere.
    private static void Link(string link, string target)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(link, target);
            return;
        }
        var start = new System.Diagnostics.ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in new[] { "/c", "mklink", "/J", link, target })
        {
            start.ArgumentList.Add(arg);
        }
        using var mklink = System.Diagnostics.Process.Start(start) ?? throw new InvalidOperationException("cmd.exe did not start");
        var said = mklink.StandardOutput.ReadToEnd() + mklink.StandardError.ReadToEnd();
        mklink.WaitForExit();
        mklink.ExitCode.ShouldBe(0, said);
    }

    [Fact]
    public void AJunctionToACloneUnderAnotherRootIsThatCloneListedOnce()
    {
        // sebgod's DIR.Lib is a junction to the sharpastro clone: with both folders roots, the clone is one repo, at its real folder.
        var sharpastro = Directory.CreateDirectory(Path.Combine(_root, "sharpastro")).FullName;
        var sebgod = Directory.CreateDirectory(Path.Combine(_root, "sebgod")).FullName;
        var dirLib = Path.Combine(sharpastro, "DIR.Lib");
        Directory.CreateDirectory(Path.Combine(dirLib, ".git"));
        File.WriteAllText(Path.Combine(dirLib, ".git", "config"), "[remote \"origin\"]\n\turl = https://github.com/SharpAstro/DIR.Lib.git\n");
        Directory.CreateDirectory(Path.Combine(sebgod, "dotcc", ".git"));
        Link(Path.Combine(sebgod, "DIR.Lib"), dirLib);
        var state = new NodeState(new InMemoryJournal(), TimeProvider.System);

        // sebgod first, so the link is met before the clone it points to.
        var repos = new RepoCatalog(state, new NodeOptions("/tmp/n.sock", "/tmp/data", RepoRootsGiven: [sebgod, sharpastro])).Repos();

        repos.Select(r => (r.Name, r.Path, r.GitHub)).ShouldBe([
            ("DIR.Lib", RepoCatalog.RealFolder(dirLib), "SharpAstro/DIR.Lib"),
            ("dotcc", Path.Combine(sebgod, "dotcc"), (string?)null),
        ]);
    }

    [Fact]
    public void APlannersNameIsAPlannerOfItsFlight()
    {
        var role = SessionRoles.Resolve("se1-pil99-plan");

        (role.Role, role.Flight, role.Leg).ShouldBe((SessionRole.Planner, "PIL99", (string?)null));
    }

    private NodeState ArchivedStateOf(string repoPath, int count, out string archiveFolder)
    {
        archiveFolder = Path.Combine(_root, "archive");
        var state = new NodeState(new InMemoryJournal(), TimeProvider.System) { Archive = new FlightArchive(archiveFolder) };
        for (var i = 1; i <= count; i++)
        {
            var code = "TIA" + i;
            state.PutFlight(new FlightRow
            {
                Code = code, Repo = "tianwen", RepoPath = repoPath, Issue = i, Branch = "flight/" + code.ToLowerInvariant(), Worktree = "/w", Base = "main",
                State = FlightState.Landed, CreatedAt = DateTimeOffset.UnixEpoch, LandedAt = DateTimeOffset.UnixEpoch,
            });
            state.ArchiveFlight(code);
        }
        return state;
    }

    [Fact]
    public void ARepoWhoseOnlyFlightsAreArchivedIsListedWithTheirCountTheBusiestFirstFoundWithNoRootAndTracked()
    {
        // PIL1774: tianwen, with 42 archived flights, read "0 flights  untracked". Its parent folder is a root, no PILOT.md needed.
        Directory.CreateDirectory(Path.Combine(_root, "clones"));
        var tianwen = Path.Combine(_root, "clones", "tianwen");
        var git = Directory.CreateDirectory(Path.Combine(tianwen, ".git")).FullName;
        File.WriteAllText(Path.Combine(git, "config"), "[remote \"origin\"]\n\turl = https://github.com/SharpAstro/tianwen.git\n");
        var other = Path.Combine(_root, "clones", "aaa");
        Directory.CreateDirectory(Path.Combine(other, ".git"));
        var state = ArchivedStateOf(tianwen, 3, out _);
        var catalog = new RepoCatalog(state, new NodeOptions("/tmp/n.sock", "/tmp/data"));

        catalog.Repos().Select(r => (r.Name, r.Flights)).ShouldBe([("tianwen", 3), ("aaa", 0)]);
        catalog.Tracked().Select(r => r.Name).ShouldBe(["tianwen"]);
    }

    [Fact]
    public void AFlightArchivedThenRestoredCountsOnce()
    {
        Directory.CreateDirectory(Path.Combine(_root, "clones"));
        var tianwen = Path.Combine(_root, "clones", "tianwen");
        Directory.CreateDirectory(Path.Combine(tianwen, ".git"));
        var state = ArchivedStateOf(tianwen, 2, out _);
        var catalog = new RepoCatalog(state, new NodeOptions("/tmp/n.sock", "/tmp/data"));

        state.RestoreFlight("TIA1");

        catalog.Repos().Single().Flights.ShouldBe(2);
    }
}
