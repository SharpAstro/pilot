using Pilot.Commands;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// <c>pilot follow-up</c> (PIL1340): a flight records a follow-up in another repo through the node. The issue is opened there with a body naming the flight, its
/// issue and PR, kept on the flight's row, listed in status and in the PR body; the flight's own repo is refused, and a repeat of one files nothing. All in
/// memory: <see cref="FakeRepoGit"/> and a fake <see cref="IGitHub"/>, no process.
/// </summary>
public sealed class FollowUpCommandTests : ReviewTestsBase
{
    public FollowUpCommandTests() => FlyingSiblings("pilot", "DIR.Lib");

    private async Task<FlightRow> Flight(string issue = "41")
    {
        (await Run(Verbs.CreateFlight, Verbs.RepoTarget(Repo), "controller", issue, "Flight " + issue)).Ok.ShouldBeTrue();
        return _state.Flights().Single();
    }

    private Task<CommandResult> FollowUp(FlightRow flight, string repo, string title = "Expose the thing", string body = "The renderer needs it.", bool package = false) =>
        _flights.RunAsync(new CommandRequest
        {
            Verb = Verbs.FlightFollowUp, Target = Verbs.FlightTarget(flight.Code), Who = "worker",
            Args = package ? [repo, title, body, Verbs.PackageFlag] : [repo, title, body],
        }, Ct);

    private FlightRow Row(FlightRow flight) => _state.Flights().Single(f => f.Code == flight.Code);

    [Fact]
    public async Task AFollowUpInAnotherRepoOpensItsIssueThereNamingTheFlightAndItsIssue()
    {
        var flight = await Flight();
        _state.PutFlight(flight with { PullRequest = 77 });

        var result = await FollowUp(flight, "SharpAstro/pilot");

        result.Error.ShouldBeNull();
        var (number, title) = _github.Issues.ShouldHaveSingleItem();
        title.ShouldBe("Expose the thing");
        Path.GetFileName(_github.IssueRepos[number]).ShouldBe("pilot");
        _github.IssueRepos[number].ShouldNotBe(Repo);
        var body = _github.IssueBodies[number];
        body.ShouldContain(flight.Code);
        body.ShouldContain("#41");
        body.ShouldContain("#77");
        body.ShouldContain("The renderer needs it.");
    }

    [Fact]
    public async Task ItIsStoredOnTheFlightRowAndSurvivesAReloadOfTheState()
    {
        var flight = await Flight();

        (await FollowUp(flight, "SharpAstro/pilot", package: true)).Ok.ShouldBeTrue();

        var stored = Row(flight).RepoFollowUps.ShouldHaveSingleItem();
        stored.Repo.ShouldBe("SharpAstro/pilot");
        stored.Issue.ShouldBe(_github.Issues.Keys.Single());
        stored.Title.ShouldBe("Expose the thing");
        stored.Package.ShouldBeTrue();
        stored.At.ShouldNotBe(default);
    }

    [Fact]
    public async Task StatusListsEachFollowUpWithItsIssueAndItsFlightOrSaysNoFlightYet()
    {
        var flight = await Flight();
        (await FollowUp(flight, "SharpAstro/pilot")).Ok.ShouldBeTrue();
        (await FollowUp(flight, "SharpAstro/DIR.Lib", "Another one")).Ok.ShouldBeTrue();
        var made = Row(flight);
        _state.PutFlight(made with { RepoFollowUps = [made.RepoFollowUps[0] with { Flight = "PIL1400", Node = "DE1" }, made.RepoFollowUps[1]] });

        var markdown = StatusMarkdown.Build(_state.Snapshot(), code: flight.Code);

        markdown.ShouldContain("Follow-ups in other repos");
        markdown.ShouldContain("SharpAstro/pilot#");
        markdown.ShouldContain("flight PIL1400 on DE1");
        markdown.ShouldContain("no flight yet");
    }

    [Fact]
    public async Task ThePrBodyListsEachFollowUpUnderItsOwnHeading()
    {
        var flight = await Flight();
        (await FollowUp(flight, "SharpAstro/pilot")).Ok.ShouldBeTrue();

        var body = LegCommander.PrBody(Row(flight), []);

        body.ShouldContain("### Follow-ups in other repos");
        body.ShouldContain($"- SharpAstro/pilot#{_github.Issues.Keys.Single()}: Expose the thing (no flight yet");
    }

    [Fact]
    public async Task ARecordMadeAfterThePrOpenedIsAddedToItsBodyKeepingAPersonsLines()
    {
        var flight = await Flight();
        _state.PutFlight(flight with { PullRequest = 77 });
        _github.PrBodies[77] = LegCommander.PrBody(Row(flight), []) + "\nA person's own line.\n";

        (await FollowUp(flight, "SharpAstro/pilot")).Ok.ShouldBeTrue();
        (await FollowUp(flight, "SharpAstro/DIR.Lib", "Another one")).Ok.ShouldBeTrue();

        var body = _github.PrBodies[77];
        body.ShouldContain("A person's own line.");
        body.ShouldContain("SharpAstro/pilot#");
        body.ShouldContain("SharpAstro/DIR.Lib#");
        body.Split("### Follow-ups in other repos").Length.ShouldBe(2, "the section is one, its list grown");
    }

    [Fact]
    public async Task APrBodyGitHubWillNotTakeIsSaidOnStderrAndTheRecordStands()
    {
        var flight = await Flight();
        _state.PutFlight(flight with { PullRequest = 77 });
        _github.PrBodyFails = "gh refused the body";

        var result = await FollowUp(flight, "SharpAstro/pilot");

        result.Error.ShouldBeNull();
        Row(flight).RepoFollowUps.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task TheFlightsOwnRepoByItsFolderIsRefusedSayingASameRepoFindingIsDoneInTheFlight()
    {
        var flight = await Flight();

        var result = await FollowUp(flight, "SharpAstro/tianwen");

        result.Error.ShouldNotBeNull().ShouldContain("own repo");
        result.Error.ShouldContain("done in the flight itself");
        _github.Issues.ShouldBeEmpty();
        Row(flight).RepoFollowUps.ShouldBeEmpty();
    }

    [Fact]
    public async Task TheFlightsOwnRepoByItsGitHubNameIsRefusedEvenWhenItsFolderIsNamedOtherwise()
    {
        var flight = await Flight();
        Git(Repo, "remote", "set-url", "origin", "https://github.com/Other/renamed-clone.git");

        var result = await FollowUp(flight, "Other/renamed-clone");

        result.Error.ShouldNotBeNull().ShouldContain("own repo");
        _github.Issues.ShouldBeEmpty();
    }

    [Fact]
    public async Task ARepeatWithTheSameRepoAndTitleAnswersWithTheIssueAlreadyRecordedAndFilesNothing()
    {
        var flight = await Flight();
        (await FollowUp(flight, "SharpAstro/pilot")).Ok.ShouldBeTrue();
        var first = _github.Issues.Keys.Single();

        var again = await FollowUp(flight, "sharpastro/PILOT", body: "Said differently.");

        again.Ok.ShouldBeTrue(again.Error);
        again.Made.ShouldNotBeNull().ShouldContain($"#{first}");
        again.Made.ShouldContain("nothing filed");
        _github.Issues.Count.ShouldBe(1);
        Row(flight).RepoFollowUps.Length.ShouldBe(1);
    }

    [Fact]
    public async Task APackageRepeatOfARecordWithoutItSaysPackageWasNotTakenAndPointsToTheEarlierIssueNotAnotherRecord()
    {
        var flight = await Flight();
        (await FollowUp(flight, "SharpAstro/pilot")).Ok.ShouldBeTrue();
        var first = _github.Issues.Keys.Single();

        var again = await FollowUp(flight, "SharpAstro/pilot", package: true);

        again.Ok.ShouldBeTrue(again.Error);
        var said = again.Made.ShouldNotBeNull();
        said.ShouldContain($"{Verbs.PackageFlag} was not taken");
        said.ShouldContain($"name SharpAstro/pilot#{first} in your report");
        said.ShouldNotContain("record it again");
        _github.Issues.Count.ShouldBe(1);
        Row(flight).RepoFollowUps.ShouldHaveSingleItem().Package.ShouldBeFalse();
    }

    [Fact]
    public async Task AnotherTitleInTheSameRepoIsAnotherFollowUp()
    {
        var flight = await Flight();
        (await FollowUp(flight, "SharpAstro/pilot")).Ok.ShouldBeTrue();

        (await FollowUp(flight, "SharpAstro/pilot", "A second thing")).Ok.ShouldBeTrue();

        _github.Issues.Count.ShouldBe(2);
        Row(flight).RepoFollowUps.Length.ShouldBe(2);
    }

    [Fact]
    public async Task ALandedFlightIsRefused()
    {
        var flight = await Flight();
        _state.PutFlight(flight with { State = FlightState.Landed });

        var result = await FollowUp(flight, "SharpAstro/pilot");

        result.Error.ShouldNotBeNull().ShouldContain("has landed");
        _github.Issues.ShouldBeEmpty();
    }

    [Fact]
    public async Task ARepoClonedNowhereIsRefusedNamingTheRepoAndWhereItLooked()
    {
        var flight = await Flight();
        _github.UnclonedRepos.Add("pilot");

        var result = await FollowUp(flight, "SharpAstro/pilot");

        result.Error.ShouldNotBeNull().ShouldContain("SharpAstro/pilot");
        result.Error.ShouldContain("not cloned on this machine");
        result.Error.ShouldContain(_root);
        _github.Issues.ShouldBeEmpty();
        Row(flight).RepoFollowUps.ShouldBeEmpty();
    }

    [Fact]
    public async Task ARepoClonedOnlyUnderAnotherRootOpensItsIssueAtThatClone()
    {
        var flight = await Flight();
        _github.UnclonedRepos.Add("DIR.Lib");
        var clone = CloneUnderOtherRoot("DIR.Lib", "git@github.com:SharpAstro/DIR.Lib.git");

        var result = await FollowUp(flight, "SharpAstro/DIR.Lib");

        result.Error.ShouldBeNull();
        var (number, _) = _github.Issues.ShouldHaveSingleItem();
        _github.IssueRepos[number].ShouldBe(clone);
    }

    [Fact]
    public async Task AFolderBesideTheFlightsRepoStillWins()
    {
        var flight = await Flight();
        CloneUnderOtherRoot("pilot", "https://github.com/SharpAstro/pilot.git");

        (await FollowUp(flight, "SharpAstro/pilot")).Error.ShouldBeNull();

        var (number, _) = _github.Issues.ShouldHaveSingleItem();
        _github.IssueRepos[number].ShouldBe(Path.Combine(_root, "pilot"));
    }
    private Task<CommandResult> Tie(FlightRow flight, string repo, int issue, string title = "", string? point = null) =>
        _flights.RunAsync(new CommandRequest
        {
            Verb = Verbs.FlightFollowUp, Target = Verbs.FlightTarget(flight.Code), Who = "worker",
            Args = [repo, title, "", .. point is null ? Array.Empty<string>() : [Verbs.PointFlag, point], Verbs.IssueFlag, issue.ToString(System.Globalization.CultureInfo.InvariantCulture)],
        }, Ct);

    [Fact]
    public async Task IssueRecordsTheRowWithItsPointAndCreatesNoIssue()
    {
        var flight = await Flight();

        var result = await Tie(flight, "SharpAstro/pilot", 408, "Tooltips skip popovers", "R1.2");

        result.Error.ShouldBeNull();
        _github.IssuesCreated.ShouldBeEmpty();
        var row = Row(flight).RepoFollowUps.ShouldHaveSingleItem();
        row.Repo.ShouldBe("SharpAstro/pilot");
        row.Issue.ShouldBe(408);
        row.Point.ShouldBe("R1.2");
        row.Title.ShouldBe("Tooltips skip popovers");
    }

    [Fact]
    public async Task IssueTakesItsTitleFromTheIssueAtTheLocatedCloneUnlessTitleIsGiven()
    {
        var flight = await Flight();
        _github.Issues[408] = "Title read from GitHub";

        (await Tie(flight, "SharpAstro/pilot", 408, point: "R1.2")).Error.ShouldBeNull();
        Row(flight).RepoFollowUps.ShouldHaveSingleItem().Title.ShouldBe("Title read from GitHub");

        (await Tie(flight, "SharpAstro/pilot", 409, "Mine wins")).Error.ShouldBeNull();
        Row(flight).RepoFollowUps.Single(f => f.Issue == 409).Title.ShouldBe("Mine wins");
    }

    [Fact]
    public async Task IssueIsRefusedInWordsWhenGhRefusesTheReadOrTheRepoIsClonedNowhereWithNoTitle()
    {
        var flight = await Flight();
        _github.IssueTitleFails = "HTTP 404";
        var refused = await Tie(flight, "SharpAstro/pilot", 408);
        refused.Error.ShouldNotBeNull().ShouldContain("HTTP 404");
        Row(flight).RepoFollowUps.ShouldBeEmpty();

        _github.IssueTitleFails = null;
        _github.UnclonedRepos.Add("pilot");
        var nowhere = await Tie(flight, "SharpAstro/pilot", 408);
        nowhere.Error.ShouldNotBeNull().ShouldContain("not cloned on this machine");
        nowhere.Error.ShouldContain("--title");
        Row(flight).RepoFollowUps.ShouldBeEmpty();
        _github.IssuesCreated.ShouldBeEmpty();
    }

    [Fact]
    public async Task IssueNamingTheFlightsOwnRepoOrALandedFlightIsRefused()
    {
        var flight = await Flight();
        (await Tie(flight, "SharpAstro/tianwen", 5, "x")).Error.ShouldNotBeNull().ShouldContain("own repo");
        Row(flight).RepoFollowUps.ShouldBeEmpty();
        _state.PutFlight(Row(flight) with { State = FlightState.Landed });
        (await Tie(flight, "SharpAstro/pilot", 5, "x")).Error.ShouldNotBeNull().ShouldContain("landed");
    }

    [Fact]
    public async Task ARepeatForTheSamePointByIssueOrByANewFilingAnswersWithTheRecordAndFilesNothing()
    {
        var flight = await Flight();
        (await Tie(flight, "SharpAstro/pilot", 408, "T", "R1.2")).Error.ShouldBeNull();

        var again = await Tie(flight, "SharpAstro/pilot", 409, "T", "R1.2");
        again.Error.ShouldBeNull();
        again.Made.ShouldNotBeNull().ShouldContain("already recorded");
        var filed = await _flights.RunAsync(new CommandRequest { Verb = Verbs.FlightFollowUp, Target = Verbs.FlightTarget(flight.Code), Who = "worker", Args = ["SharpAstro/pilot", "Other title", "b", Verbs.PointFlag, "R1.2"] }, Ct);
        filed.Made.ShouldNotBeNull().ShouldContain("already recorded");

        _github.IssuesCreated.ShouldBeEmpty();
        Row(flight).RepoFollowUps.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task ATieOnAnIssueRecordedWithNoPointGivesItThePointAndOpensNothing()
    {
        var flight = await Flight();
        (await FollowUp(flight, "SharpAstro/pilot", "T")).Error.ShouldBeNull();
        var created = _github.IssuesCreated.Count;
        var number = Row(flight).RepoFollowUps.ShouldHaveSingleItem().Issue;
        Row(flight).RepoFollowUps[0].Point.ShouldBeNull();

        var tied = await Tie(flight, "SharpAstro/pilot", number, point: "R1.6");

        tied.Error.ShouldBeNull();
        tied.Made.ShouldNotBeNull().ShouldContain("R1.6");
        tied.Made.ShouldContain($"#{number}");
        Row(flight).RepoFollowUps.ShouldHaveSingleItem().Point.ShouldBe("R1.6");
        _github.IssuesCreated.Count.ShouldBe(created);

        // The same issue for another point while it holds R1.6: nothing changes, and the answer says which point holds it.
        var other = await Tie(flight, "SharpAstro/pilot", number, point: "R1.7");
        other.Error.ShouldBeNull();
        other.Made.ShouldNotBeNull().ShouldContain("R1.6");
        other.Made.ShouldContain($"#{number}");
        Row(flight).RepoFollowUps.ShouldHaveSingleItem().Point.ShouldBe("R1.6");
    }

    [Fact]
    public async Task ATitleRepeatWithAPointOnARowWithNoPointTakesThePoint()
    {
        var flight = await Flight();
        (await FollowUp(flight, "SharpAstro/pilot", "T")).Error.ShouldBeNull();
        var created = _github.IssuesCreated.Count;

        var again = await _flights.RunAsync(new CommandRequest { Verb = Verbs.FlightFollowUp, Target = Verbs.FlightTarget(flight.Code), Who = "worker", Args = ["SharpAstro/pilot", "T", "b", Verbs.PointFlag, "R1.6"] }, Ct);

        again.Error.ShouldBeNull();
        Row(flight).RepoFollowUps.ShouldHaveSingleItem().Point.ShouldBe("R1.6");
        _github.IssuesCreated.Count.ShouldBe(created);
    }

    [Fact]
    public void TheCliRefusesIssueToAnOlderNodeAndPassesTheNewWire()
    {
        static NodeInfo Node(int wire) => new() { WireVersion = wire, Version = "1.0", MachineName = "m", ProcessId = 1, StartedAt = DateTimeOffset.UnixEpoch, DataFolder = "/d", SocketPath = "/s", Stream = "x" };
        FollowUpIssueWire.WireProblem(Node(FollowUpIssueWire.MinWire - 1)).ShouldNotBeNull().ShouldContain("update the node");
        FollowUpIssueWire.WireProblem(Node(NodeWire.Version)).ShouldBeNull();
        NodeWire.Version.ShouldBeGreaterThanOrEqualTo(FollowUpIssueWire.MinWire);
    }

    [Fact]
    public async Task ATitleIsRequired()
    {
        var flight = await Flight();

        (await FollowUp(flight, "SharpAstro/pilot", title: " ")).Error.ShouldNotBeNull().ShouldContain("title");
    }

    [Fact]
    public void TheVerbIsHandledByTheFlightCommander() => FlightCommander.Handles(Verbs.FlightFollowUp).ShouldBeTrue();
}
