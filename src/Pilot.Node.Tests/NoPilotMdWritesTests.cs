using Pilot.Contracts;
using Pilot.Node.Designs;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// Nothing writes a flight's marks to a repo with no PILOT.md (#2089): a flight already in the air there still merges with its review's points in a plain
/// issue, the follow-up sweep rings nobody, a design build and a planned idea are refused before an issue or a milestone is made, and a failure
/// investigation files with no Priority and asks for no flight. Each case reads the fakes' record of writes. That <c>pilot repo setup</c> still writes
/// there is held by <see cref="RepoSetupCommandTests"/>. All in memory: <c>pilot</c> is a sibling clone without the file, beside the flight's repo.
/// </summary>
public sealed class NoPilotMdWritesTests : ReviewTestsBase
{
    private const string Why = "the repo has no PILOT.md on main, so it does not fly; run pilot repo setup there and commit the file through a PR";

    private const string NoFlightLine = "No flight is made on this issue";

    private const string First = "## Blocking\n- A is wrong in Parser.cs:10\n- B is missing a guard in Parser.cs:15\n\n## Not blocking\n- C is a nit in Lexer.cs:3\n- D renames Parser.cs:20, a wider change\n";

    private const string Second = "## Earlier points\n| Point | Answer | Where or why |\n|---|---|---|\n| R1.1 | addressed | fix.txt:1 |\n| R1.2 | addressed | fix.txt:1 |\n"
        + "| R1.3 | addressed | fix.txt:1 |\n| R1.4 | deferred: larger than the flight | a rename of Parser.cs touches every caller, out of this flight's scope |\n";

    private static readonly DateTimeOffset Start = new(2026, 11, 24, 12, 0, 0, TimeSpan.Zero);

    private readonly string _plain;

    public NoPilotMdWritesTests()
    {
        _plain = Path.Combine(_root, "pilot");
        Directory.CreateDirectory(_plain);
        Git(_plain, "init", "-q", "-b", "main");
        File.WriteAllText(Path.Combine(_plain, "README.md"), "hello\n");
        Git(_plain, "add", ".");
        Git(_plain, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "first");
    }

    [Fact]
    public async Task AFlightInTheAirMergesWithItsPointsInAnIssueThatHasNoLabelAndNoFlight()
    {
        var flight = await Reviewed();
        LoseTheFile();
        await Pass(flight);

        (await Merge(flight)).Error.ShouldBeNull();

        var (_, _, body) = _github.IssuesCreated.ShouldHaveSingleItem();
        body.ShouldNotBeNull().ShouldContain(NoFlightLine);
        var number = F(flight.Code).FollowUpIssue.ShouldNotBeNull();
        NoLabel(number);
        F(flight.Code).FollowUpFlight.ShouldBeNull();
        _state.Flights().ShouldHaveSingleItem();
        _github.Merged.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task AnIssueFiledBeforeTheFileWentIsToldOnceThatNoFlightIsMadeAndTheMergeGoesOn()
    {
        var flight = await Reviewed();
        var older = _github.AddIssue(Repo, "Follow-up of " + flight.Code, null, body: "- [ ] R0.1 an older point").Number;
        _state.UpdateFlight(flight.Code, f => f with { FollowUpIssue = older });
        LoseTheFile();
        await Pass(flight);

        (await Merge(flight)).Error.ShouldBeNull();

        var body = (await _github.IssueNowAsync(Repo, older, Ct)).ShouldNotBeNull().Body;
        body.ShouldContain("R0.1 an older point");
        body.Split(NoFlightLine).Length.ShouldBe(2);
        _github.IssuesCreated.ShouldBeEmpty();
        NoLabel(older);
        _state.Flights().ShouldHaveSingleItem();
        _github.Merged.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task AFileThatCannotBeReadHoldsTheMergeAndTheNextTryFilesTheIssue()
    {
        var flight = await Reviewed();
        FailTheRead();
        await Pass(flight);

        var held = await Merge(flight);

        held.Error.ShouldNotBeNull().ShouldContain("PILOT.md could not be read");
        _github.IssuesCreated.ShouldBeEmpty();
        _github.Merged.ShouldBeEmpty();

        LoseTheFile();
        (await Merge(flight)).Error.ShouldBeNull();
        _github.IssuesCreated.ShouldHaveSingleItem();
        _github.Merged.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task TheSweepRingsNobodyClosesAnOpenRingAndLeavesItWhenTheFileCannotBeRead()
    {
        _state.PutFlight(new FlightRow
        {
            Code = "PIL9", Repo = "SharpAstro/pilot", RepoPath = _plain, Issue = 900, Branch = "flight/pil9", Worktree = Path.Combine(_root, "PIL9"), Base = "main",
            State = FlightState.Flying, CreatedAt = Start,
        });
        _github.IdeaClock = Start - TimeSpan.FromDays(2);
        var issue = _github.AddIssue(_plain, "Follow-up of PIL1: points left", null).Number;
        _github.IssueLabels.GetOrAdd(issue, _ => [])[DeferredRoutes.FollowUpLabel] = 0;
        var time = new FakeTime(Start);
        var asking = new FollowUpSweep(_state, _github, time) { IssuesOff = new(time), Planes = new Planes(_git) };

        await asking.SweepAsync(Ct);
        Rings().ShouldBeEmpty();

        // A ring raised before the rule: kept while the file cannot be read, closed once it reads as missing.
        await new FollowUpSweep(_state, _github, time) { IssuesOff = new(time) }.SweepAsync(Ct);
        Rings().ShouldHaveSingleItem();
        FailTheRead();
        await asking.SweepAsync(Ct);
        Rings().ShouldHaveSingleItem();

        _testGit.Intercept = null;
        await asking.SweepAsync(Ct);
        Rings().ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADesignBuildIsRefusedBeforeAnyIssueOrMilestoneIsMade(bool bornOfAnIdea)
    {
        var ideas = Ideas();
        if (bornOfAnIdea)
        {
            await NoteIdea(ideas);
        }
        var store = new DesignStore(Path.Combine(_root, "data"));
        var catalog = Catalog();
        var builds = new DesignBuilds(_state, store, catalog, new Planes(_git), _github, _flights, ideas, TimeProvider.System)
        {
            // The node's wiring: the mint writes an issue of its own, so the check comes before it.
            Mint = new DesignSync(store, catalog, _github, TimeProvider.System, "SE1") { IssuesOff = new(TimeProvider.System) },
        };
        var design = Published(store, bornOfAnIdea);
        var issues = _github.IssuesCreated.Count;
        var milestones = _github.MilestonesMade.Count;

        var built = await builds.RunAsync(new CommandRequest
        {
            Verb = Verbs.DesignBuild, Target = Verbs.DesignTarget(design.Id), Args = bornOfAnIdea ? ["", "", "v1"] : [], Who = "tests",
        }, Ct);

        built.Ok.ShouldBeFalse();
        built.Error.ShouldBe(Why);
        _github.IssuesCreated.Count.ShouldBe(issues);
        _github.MilestonesMade.Count.ShouldBe(milestones);
        _github.Moves.ShouldBeEmpty();
        _state.Flights().ShouldBeEmpty();
    }

    [Fact]
    public async Task APlannedIdeaIsRefusedStaysInIdeasAndMakesNoMilestone()
    {
        var ideas = Ideas();
        await NoteIdea(ideas);
        var milestones = _github.MilestonesMade.Count;

        var planned = await ideas.RunAsync(new CommandRequest
        {
            Verb = Verbs.PlanIdea, Target = IdeaIds.Target(IdeaIds.DefaultRepo, 1), Args = [Verbs.NewMilestoneArg, "Rings"], Who = "tests",
        }, Ct);

        planned.Ok.ShouldBeFalse();
        planned.Error.ShouldBe(Why);
        _github.MilestonesMade.Count.ShouldBe(milestones);
        _github.Moves.ShouldBeEmpty();
        _state.Flights().ShouldBeEmpty();
    }

    [Fact]
    public async Task AFailureInvestigationFilesItsIssueWithNoPriorityAndAsksForNoFlight()
    {
        var (failures, asked) = Failures();

        await Fail(failures);

        _github.IssuesCreated.ShouldHaveSingleItem();
        _github.PrioritySets.ShouldBeEmpty();
        asked.ShouldBeEmpty();
        var card = _state.Cards().Where(c => c.Kind == FailureInvestigations.CardKind).ShouldHaveSingleItem();
        card.Detail.ShouldNotBeNull().ShouldContain("no flight was made, as " + Why);
        card.Detail.ShouldNotContain("priority high");
    }

    [Fact]
    public async Task AFailureInvestigationFilesNothingWhileTheFileCannotBeRead()
    {
        var (failures, asked) = Failures();
        FailTheRead();

        await Fail(failures);

        _github.IssuesCreated.ShouldBeEmpty();
        _github.PrioritySets.ShouldBeEmpty();
        asked.ShouldBeEmpty();
    }

    // A flight made while the file was there, its review asking for changes and the fix round flown.
    private async Task<FlightRow> Reviewed()
    {
        var flight = await NewFlight("40", "parser");
        await Fly(flight, "parser");
        (await Run(Verbs.OpenPr, Verbs.FlightTarget(flight.Code), "controller")).Error.ShouldBeNull();
        (await Run(Verbs.Review, Verbs.FlightTarget(flight.Code), Reviewer(flight.Code), "changes", First)).Error.ShouldBeNull();
        await FixRound(flight.Code, "fix.txt", "Parser.cs");
        return flight;
    }

    private async Task Pass(FlightRow flight) =>
        (await Run(Verbs.Review, Verbs.FlightTarget(flight.Code), Reviewer(flight.Code), "pass", Second)).Error.ShouldBeNull();

    private Task<CommandResult> Merge(FlightRow flight) => Run(Verbs.Merge, Verbs.FlightTarget(flight.Code), "controller", _github.PrOrThrow.Head);

    // The base holds no PILOT.md from here on, as for a flight made before the rule.
    private void LoseTheFile() => _testGit.Intercept = (args, _) => args is ["ls-tree", ..] && args[^1] == PilotMd.FileName ? new GitRun(0, "", "") : null;

    private void FailTheRead() =>
        _testGit.Intercept = (args, _) => args is ["ls-tree", ..] && args[^1] == PilotMd.FileName ? new GitRun(128, "", "fatal: unable to read tree") : null;

    private void NoLabel(int issue)
    {
        _github.IssueLabels.TryGetValue(issue, out var labels);
        (labels?.Keys ?? []).ShouldBeEmpty();
    }

    private CardRow[] Rings() => [.. Open().Where(c => c.Kind == FollowUpSweep.RingKind)];

    private RepoCatalog Catalog() => new(_state, new NodeOptions("/tmp/n.sock", "/tmp/data", RepoRootsGiven: [_root]));

    private IdeaCommander Ideas() =>
        new(_state, new Planes(_git), Catalog(), _github, new FakeIdeaMerger(), new FakeIdeaTidier(), new FakeIdeaRepoChooser(), _flights, TimeProvider.System);

    // Issue 1 of the repo, in Ideas, with a milestone v1 to plan it into.
    private async Task NoteIdea(IdeaCommander ideas)
    {
        _github.AddMilestone(_plain, "v1");
        (await ideas.RunAsync(new CommandRequest { Verb = Verbs.NoteIdea, Target = Verbs.RepoTarget(IdeaIds.DefaultRepo), Args = ["Night list"], Who = "tests" }, Ct))
            .Error.ShouldBeNull();
    }

    private static DesignRow Published(DesignStore store, bool bornOfAnIdea)
    {
        var row = store.New("pilot", "Night list", "A list of tonight's targets", fromIdea: bornOfAnIdea ? "pilot I1" : null);
        var version = Path.Combine(store.FolderOf(row.Id), DesignStore.VersionsFolderName, "v1");
        Directory.CreateDirectory(version);
        File.WriteAllText(Path.Combine(version, DesignStore.PrototypeFile), "{\"width\":1280}");
        return store.Update(row.Id, r => r with { Current = 1, Versions = 1, PrototypeSha256 = DesignStore.Sha256Of(Path.Combine(version, DesignStore.PrototypeFile)) });
    }

    private (FailureInvestigations Failures, List<CommandRequest> Asked) Failures()
    {
        var asked = new List<CommandRequest>();
        var failures = new FailureInvestigations(_state, _github, new FailureLedger(), TimeProvider.System)
        {
            Planes = new Planes(_git),
            CreateFlight = (command, _) =>
            {
                asked.Add(command);
                return Task.FromResult(new CommandResult { Seq = 0, Verb = command.Verb, Target = command.Target, Who = command.Who, Ok = true, Made = "PIL900" });
            },
        };
        return (failures, asked);
    }

    private Task Fail(FailureInvestigations failures)
    {
        const string Test = "Pilot.Node.Tests.NodePlanetaryTests.ARefusedStartSaysWhyAndHoldsNothing";
        var log = $"""
            [xUnit.net 00:00:41.52]     {Test} [FAIL]
              Failed {Test} [10 s]
              Error Message:
               Shouldly.ShouldAssertException : (503, No answer within 10s) should be (409, "a refused start says why")
              Stack Trace:
                 at {Test}() in /_/src/Pilot.Node.Tests/NodePlanetaryTests.cs:line 88
            """;
        var site = new FailureSite("pilot", _plain, null, "PIL73", new string('c', 40), FailureWhere.LegCheck);
        return failures.LookAtCheckAsync(site, log, () => Task.FromResult<string[]>(["src/Pilot.Node/Flights/PrChecks.cs"]), Ct);
    }

    private sealed class FakeTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
