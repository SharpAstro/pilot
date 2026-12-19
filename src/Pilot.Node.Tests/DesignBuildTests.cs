using System.Globalization;
using Pilot.Contracts;
using Pilot.Node.Designs;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary><c>design-build</c> (PIL1153): one issue and one flight from a published design version, on fakes (the in-memory node, FakeRepoGit and FakeGitHub).</summary>
public sealed class DesignBuildTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "p2db-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly NodeState _state = new(new InMemoryJournal(), TimeProvider.System);
    private readonly SeededRepos _repos;
    private readonly FakeGitHub _github = new();
    private readonly DesignStore _store;
    private readonly IdeaCommander _ideas;
    private readonly DesignBuilds _builds;
    private readonly DesignBuilds _minting;
    private readonly StringWriter _log = new();

    public DesignBuildTests()
    {
        _repos = new SeededRepos(_root);
        _repos.Seed("pilot");
        _repos.Seed("tianwen", remoteUrl: "https://github.com/SharpAstro/tianwen.git", withOrigin: true);
        var planes = _repos.Planes();
        var flights = new FlightCommander(_state, planes, TimeProvider.System, github: _github);
        var catalog = new RepoCatalog(_state, new NodeOptions("/tmp/n.sock", "/tmp/data", RepoRootsGiven: [_root]));
        _store = new DesignStore(Path.Combine(_root, "data"));
        _ideas = new IdeaCommander(_state, planes, catalog, _github, new FakeIdeaMerger(), new FakeIdeaTidier(), new FakeIdeaRepoChooser(), flights, TimeProvider.System) { Designs = _store };
        _builds = new DesignBuilds(_state, _store, catalog, planes, _github, flights, _ideas, TimeProvider.System);
        // The node's wiring: the build mints the design's repo-relative id from GitHub before it files the issue (#1502).
        _minting = new DesignBuilds(_state, _store, catalog, planes, _github, flights, _ideas, TimeProvider.System)
        {
            Mint = new DesignSync(_store, catalog, _github, TimeProvider.System, "SE1") { IssuesOff = new(TimeProvider.System) },
            Error = _log,
        };
    }

    private string Repo => Path.Combine(_root, "pilot");

    public void Dispose() => _repos.Dispose();

    /// <summary>A design with one published version (written as publish leaves it): brief, notes, two renders and a prototype.</summary>
    private DesignRow Design(string? repo, string? fromIdea = null)
    {
        var row = _store.New(repo, "Night list", "A list of tonight's targets", fromIdea: fromIdea);
        var version = Path.Combine(_store.FolderOf(row.Id), DesignStore.VersionsFolderName, "v1");
        Directory.CreateDirectory(Path.Combine(version, DesignChecker.RendersFolderName));
        File.WriteAllText(Path.Combine(version, DesignStore.PrototypeFile), "{\"width\":1280}");
        File.WriteAllText(Path.Combine(version, DesignStore.NotesFile), "Targets sorted by altitude.");
        File.WriteAllBytes(Path.Combine(version, DesignChecker.RendersFolderName, "list.png"), [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(version, DesignChecker.RendersFolderName, "detail.png"), [4, 5, 6]);
        return _store.Update(row.Id, r => r with { Current = 1, Versions = 1, PrototypeSha256 = DesignStore.Sha256Of(Path.Combine(version, DesignStore.PrototypeFile)) });
    }

    private Task<CommandResult> Build(string id, params string[] args) =>
        _builds.RunAsync(new CommandRequest { Verb = Verbs.DesignBuild, Target = Verbs.DesignTarget(id), Args = args, Who = "tests" }, Ct);

    [Fact]
    public async Task OneBuildFilesOneIssueWithTheFourPartsAndMakesOneFlightThatRemembersTheDesign()
    {
        var design = Design("pilot");

        var built = await Build(design.Id);

        built.Ok.ShouldBeTrue(built.Error);
        var issue = _github.IssuesCreated.ShouldHaveSingleItem();
        issue.Title.ShouldContain(design.Id);
        var text = issue.Body.ShouldNotBeNull();
        text.ShouldContain("A list of tonight's targets");
        text.ShouldContain("Targets sorted by altitude.");
        var folder = Path.Combine(_store.FolderOf(design.Id), "versions", "v1");
        text.ShouldContain(Path.Combine(folder, "renders", "list.png"));
        text.ShouldContain(Path.Combine(folder, "renders", "detail.png"));
        text.ShouldContain(Path.Combine(folder, "prototype.json"));
        text.ShouldContain(design.PrototypeSha256.ShouldNotBeNull());
        var flight = _state.Flights().ShouldHaveSingleItem();
        flight.Code.ShouldBe(built.Made);
        var recorded = flight.Designs.ShouldHaveSingleItem();
        (recorded.Id, recorded.Version, recorded.Sha256).ShouldBe((design.Id, 1, design.PrototypeSha256));
        var build = _store.Find(design.Id).ShouldNotBeNull().Builds.ShouldHaveSingleItem();
        (build.Version, build.Flight, build.Repo).ShouldBe((1, flight.Code, "pilot"));
    }

    [Fact]
    public async Task TheIssueListsEachScreenFileOfTheVersionAsItIs()
    {
        var design = Design("pilot");
        var folder = Path.Combine(_store.FolderOf(design.Id), "versions", "v1");
        Directory.CreateDirectory(Path.Combine(folder, "screens"));
        File.WriteAllText(Path.Combine(folder, "screens", "home.html"), "<p>x</p>");
        File.WriteAllText(Path.Combine(folder, "screens", "other.json"), "{}");
        File.WriteAllText(Path.Combine(folder, "screens", "style.css"), "p {}");

        (await Build(design.Id)).Ok.ShouldBeTrue();

        var text = _github.IssuesCreated.ShouldHaveSingleItem().Body.ShouldNotBeNull();
        text.ShouldContain("## Screens");
        text.ShouldContain("- screens/home.html: `" + Path.Combine(folder, "screens", "home.html") + "`");
        text.ShouldContain("- screens/other.json: `" + Path.Combine(folder, "screens", "other.json") + "`");
        text.ShouldContain("- screens/style.css: `" + Path.Combine(folder, "screens", "style.css") + "`");
        text.ShouldContain("## Prototype");
    }

    [Fact]
    public async Task AVersionWhoseFlightIsStillFlyingIsRefusedNamingTheFlightAndAllowedAgainOnceItLanded()
    {
        var design = Design("pilot");
        var first = await Build(design.Id);
        first.Ok.ShouldBeTrue(first.Error);

        var again = await Build(design.Id);

        again.Ok.ShouldBeFalse();
        again.Error.ShouldNotBeNull().ShouldContain(first.Made.ShouldNotBeNull());
        _github.IssuesCreated.Count.ShouldBe(1);

        _state.PutFlight(_state.Flights().Single() with { State = FlightState.Landed });
        var third = await Build(design.Id);

        third.Ok.ShouldBeTrue(third.Error);
        _github.IssuesCreated.Count.ShouldBe(2);
        _store.Find(design.Id).ShouldNotBeNull().Builds.Length.ShouldBe(2);
    }

    [Fact]
    public async Task ADesignWithNoRepoAndNoneGivenIsRefusedAskingForOneAndFilesNothing()
    {
        var design = Design(null);

        var refused = await Build(design.Id);

        refused.Ok.ShouldBeFalse();
        refused.Error.ShouldNotBeNull().ShouldContain("--repo");
        _github.IssuesCreated.ShouldBeEmpty();
        _state.Flights().ShouldBeEmpty();

        var given = await Build(design.Id, "", "pilot");
        given.Ok.ShouldBeTrue(given.Error);
    }

    [Fact]
    public async Task ADesignWithNoVersionOrAVersionThatDoesNotExistIsRefused()
    {
        var none = _store.New("pilot", "Empty", "nothing yet");
        (await Build(none.Id)).Error.ShouldNotBeNull().ShouldContain("no published version");

        var design = Design("pilot");
        (await Build(design.Id, "3")).Error.ShouldNotBeNull().ShouldContain("no version 3");
        _github.IssuesCreated.ShouldBeEmpty();
    }

    [Fact]
    public async Task ADesignFromAnIdeaPlansThatIdeaAndFilesNoIssue()
    {
        _github.AddMilestone(Repo, "v1");
        (await _ideas.RunAsync(new CommandRequest { Verb = Verbs.NoteIdea, Target = Verbs.RepoTarget(IdeaIds.DefaultRepo), Args = ["Night list"], Who = "tests" }, Ct)).Ok.ShouldBeTrue();
        var issuesBefore = _github.IssuesCreated.Count;
        var design = Design("pilot", fromIdea: "pilot I1");

        var noMilestone = await Build(design.Id);
        noMilestone.Ok.ShouldBeFalse();
        noMilestone.Error.ShouldNotBeNull().ShouldContain("v1");

        var built = await Build(design.Id, "", "", "v1");

        built.Ok.ShouldBeTrue(built.Error);
        _github.IssuesCreated.Count.ShouldBe(issuesBefore);
        _github.Moves.ShouldBe([(1, "v1")]);
        var flight = _state.Flights().ShouldHaveSingleItem();
        var recorded = flight.Designs.ShouldHaveSingleItem();
        (flight.FromIdea, recorded.Id, recorded.Version, recorded.Sha256).ShouldBe(("I1", design.Id, 1, design.PrototypeSha256));
        // One comment on the idea's issue, the build's whole text: plan-idea's own "Designs:" line is left out for a build (#1180 R1.4).
        _github.IssueComments.Where(c => c.Number == 1).ShouldHaveSingleItem().Body.ShouldContain(design.PrototypeSha256.ShouldNotBeNull());
        _store.Find(design.Id).ShouldNotBeNull().Builds.ShouldHaveSingleItem().Issue.ShouldBe(1);
    }

    [Fact]
    public async Task ASecondVersionOfAnIdeaBornDesignAfterTheFirstLandedFilesAFreshIssueInTheIdeasRepo()
    {
        _github.AddMilestone(Repo, "v1");
        (await _ideas.RunAsync(new CommandRequest { Verb = Verbs.NoteIdea, Target = Verbs.RepoTarget(IdeaIds.DefaultRepo), Args = ["Night list"], Who = "tests" }, Ct)).Ok.ShouldBeTrue();
        var design = Design(null, fromIdea: "pilot I1");
        var first = await Build(design.Id, "", "", "v1");
        first.Ok.ShouldBeTrue(first.Error);
        var landed = _state.Flights().Single();
        _state.PutFlight(landed with { State = FlightState.Landed });

        var v2 = Path.Combine(_store.FolderOf(design.Id), DesignStore.VersionsFolderName, "v2");
        Directory.CreateDirectory(v2);
        File.WriteAllText(Path.Combine(v2, DesignStore.PrototypeFile), "{\"width\":1280,\"v\":2}");
        _store.Update(design.Id, r => r with { Current = 2, Versions = 2 });
        var issuesBefore = _github.IssuesCreated.Count;

        var second = await Build(design.Id, "2");

        second.Ok.ShouldBeTrue(second.Error);
        _github.IssuesCreated.Count.ShouldBe(issuesBefore + 1);
        second.Made.ShouldNotBe(first.Made);
        var flight = _state.Flights().Single(f => f.Code == second.Made);
        var recorded = flight.Designs.ShouldHaveSingleItem();
        (recorded.Id, recorded.Version).ShouldBe((design.Id, 2));
        flight.Repo.ShouldBe("pilot");
        flight.FromIdea.ShouldBeNull();
        var latest = _store.Find(design.Id).ShouldNotBeNull().Builds.Last();
        (latest.Repo, latest.Version, latest.Flight).ShouldBe(("pilot", 2, second.Made));
        latest.Issue.ShouldNotBe(1);
        _store.Find(design.Id).ShouldNotBeNull().Builds.Length.ShouldBe(2);
    }

    [Fact]
    public async Task AFlightBuiltFromTheVersionStillRefusesItWhenTheDesignsBuildListLostTheEntry()
    {
        var design = Design("pilot");
        var first = await Build(design.Id);
        first.Ok.ShouldBeTrue(first.Error);
        _store.Update(design.Id, r => r with { Builds = [] });
        var issuesBefore = _github.IssuesCreated.Count;

        var again = await Build(design.Id);

        again.Ok.ShouldBeFalse();
        again.Error.ShouldNotBeNull().ShouldContain("is being built already");
        again.Error.ShouldContain(first.Made.ShouldNotBeNull());
        _github.IssuesCreated.Count.ShouldBe(issuesBefore);

        _state.PutFlight(_state.Flights().Single() with { State = FlightState.Landed });
        (await Build(design.Id)).Ok.ShouldBeTrue();
    }

    private string Tianwen => Path.Combine(_root, "tianwen");

    private void Claimed(string repoId, int n)
    {
        var made = _github.AddIssue(Tianwen, $"Design {repoId}: x", null, true, DesignIssueDocument.ClaimBlock($"DSN-{n}", repoId, "ZZ9", "x"));
        _github.SetIssueLabels(made.Number, DesignSyncText.Label);
    }

    [Fact]
    public async Task ATianwenDesignMintedTia3BuildsToAnIssueAndARecordThatNameTia3AndNeverItsLocalKey()
    {
        Claimed("TIA-DSN1", 1);
        Claimed("TIA-DSN2", 2);
        var design = Design("tianwen");

        var built = await _minting.RunAsync(new CommandRequest { Verb = Verbs.DesignBuild, Target = Verbs.DesignTarget(design.Id), Args = [], Who = "tests" }, Ct);

        built.Ok.ShouldBeTrue(built.Error);
        _store.Find(design.Id).ShouldNotBeNull().RepoId.ShouldBe("TIA-DSN3");
        var issue = _github.IssuesCreated.Last(i => i.Title.StartsWith("Build ", StringComparison.Ordinal));
        issue.Title.ShouldBe("Build Night list (TIA-DSN3 v1)");
        var text = issue.Body.ShouldNotBeNull();
        text.ShouldContain("Build design TIA-DSN3 version 1");
        text.ShouldContain("pilot design show TIA-DSN3");
        text.ShouldNotContain($"design {design.Id}");
        text.ShouldNotContain("show " + design.Id);
        var recorded = _state.Flights().Single(f => f.Code == built.Made).Designs.ShouldHaveSingleItem();
        recorded.Id.ShouldBe("TIA-DSN3");
        _store.Find("TIA-DSN3").ShouldNotBeNull().Builds.ShouldHaveSingleItem().Flight.ShouldBe(built.Made);
    }

    [Fact]
    public async Task ADesignBuiltTwiceByItsRepoIdAndByItsLocalKeyIsTheSameDesignSoTheSecondIsRefused()
    {
        var design = Design("tianwen");
        var first = await _minting.RunAsync(new CommandRequest { Verb = Verbs.DesignBuild, Target = Verbs.DesignTarget(design.Id), Args = [], Who = "tests" }, Ct);
        first.Ok.ShouldBeTrue(first.Error);
        var repoId = _store.Find(design.Id).ShouldNotBeNull().RepoId.ShouldNotBeNull();

        var again = await _minting.RunAsync(new CommandRequest { Verb = Verbs.DesignBuild, Target = Verbs.DesignTarget(repoId), Args = [], Who = "tests" }, Ct);

        again.Ok.ShouldBeFalse();
        again.Error.ShouldNotBeNull().ShouldContain("is being built already");
    }

    [Fact]
    public async Task AFlightRecordNamingTheOldLocalKeyStillCountsAsBuildingTheDesign()
    {
        var design = Design("tianwen");
        var first = await _minting.RunAsync(new CommandRequest { Verb = Verbs.DesignBuild, Target = Verbs.DesignTarget(design.Id), Args = [], Who = "tests" }, Ct);
        first.Ok.ShouldBeTrue(first.Error);
        var flight = _state.Flights().Single(f => f.Code == first.Made);
        _state.PutFlight(flight with { Designs = [flight.Designs[0] with { Id = design.Id }] });
        _store.Update(design.Id, r => r with { Builds = [] });

        var again = await _minting.RunAsync(new CommandRequest { Verb = Verbs.DesignBuild, Target = Verbs.DesignTarget(design.Id), Args = [], Who = "tests" }, Ct);

        again.Error.ShouldNotBeNull().ShouldContain("is being built already");
    }

    [Fact]
    public async Task ADesignWithNoRepoStillBuildsAsItsLocalKey()
    {
        var design = Design(null);

        var built = await _minting.RunAsync(new CommandRequest { Verb = Verbs.DesignBuild, Target = Verbs.DesignTarget(design.Id), Args = ["", "pilot"], Who = "tests" }, Ct);

        built.Ok.ShouldBeTrue(built.Error);
        _github.IssuesCreated.Last().Title.ShouldBe($"Build Night list ({design.Id} v1)");
        _state.Flights().Single().Designs.ShouldHaveSingleItem().Id.ShouldBe(design.Id);
        _store.Find(design.Id).ShouldNotBeNull().RepoId.ShouldBeNull();
    }

    [Fact]
    public async Task WhenGitHubCannotMintTheBuildFilesUnderTheLocalKeyAndTheLogSaysGitHubFailed()
    {
        var design = Design("tianwen");
        _github.OnDesignCall = _ => throw new FlightException("GitHub is down");

        var built = await _minting.RunAsync(new CommandRequest { Verb = Verbs.DesignBuild, Target = Verbs.DesignTarget(design.Id), Args = [], Who = "tests" }, Ct);

        built.Ok.ShouldBeTrue(built.Error);
        _store.Find(design.Id).ShouldNotBeNull().RepoId.ShouldBeNull();
        _github.IssuesCreated.Last().Title.ShouldBe($"Build Night list ({design.Id} v1)");
        _state.Flights().Single(f => f.Code == built.Made).Designs.ShouldHaveSingleItem().Id.ShouldBe(design.Id);
        var log = _log.ToString();
        log.ShouldContain($"{design.Id} is built under its local key");
        log.ShouldContain("GitHub failed");
        log.ShouldContain("GitHub is down");
    }

    [Fact]
    public async Task ADesignWhoseIssueIsHeldBuildsUnderTheLocalKeyAndTheLogSaysTheIssueIsHeld()
    {
        var design = Design("tianwen");
        var own = _github.AddIssue(Tianwen, "Design: Night list", null, true, "the brief");
        _github.SetIssueLabels(own.Number, DesignSyncText.Label, PilotMarks.Hold);
        _store.Update(design.Id, r => r with { IssueRepo = "SharpAstro/tianwen", IssueNumber = own.Number });

        var built = await _minting.RunAsync(new CommandRequest { Verb = Verbs.DesignBuild, Target = Verbs.DesignTarget(design.Id), Args = [], Who = "tests" }, Ct);

        built.Ok.ShouldBeTrue(built.Error);
        _store.Find(design.Id).ShouldNotBeNull().RepoId.ShouldBeNull();
        _state.Flights().Single(f => f.Code == built.Made).Designs.ShouldHaveSingleItem().Id.ShouldBe(design.Id);
        _log.ToString().ShouldContain("is held");
    }

    [Fact]
    public async Task TheBuildBriefListsTheVersionsArtUnderItsOwnHeadingAndSaysNoneWhenThereIsNone()
    {
        var none = Design("pilot");
        (await Build(none.Id)).Ok.ShouldBeTrue();
        _github.IssuesCreated.Single().Body.ShouldNotBeNull().ShouldContain("## Art");
        _github.IssuesCreated.Single().Body.ShouldNotBeNull().ShouldContain("(none: the version holds no pictures)");

        var drawn = Design("pilot");
        var art = Path.Combine(_store.FolderOf(drawn.Id), DesignStore.VersionsFolderName, "v1", "art", "sub");
        Directory.CreateDirectory(art);
        File.WriteAllBytes(Path.Combine(art, "dog.png"), [1]);
        (await Build(drawn.Id)).Ok.ShouldBeTrue();
        _github.IssuesCreated.Last().Body.ShouldNotBeNull().ShouldContain("- art/sub/dog.png: `" + Path.Combine(art, "dog.png") + "`");
    }
}
