using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Sessions;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>Flight codes: the repo's prefix and the issue, a suffix for a further flight on it, unique for good.</summary>
public sealed class FlightCodeTests
{
    private static FlightRow Flight(string code, string repo) => new()
    {
        Code = code,
        Repo = repo,
        RepoPath = "/r/" + repo,
        Issue = 1,
        Branch = "flight/" + code.ToLowerInvariant(),
        Worktree = "/w/" + code,
        Base = "origin/main",
        State = FlightState.Flying,
        CreatedAt = DateTimeOffset.UnixEpoch,
    };

    [Fact]
    public void APrefixIsTheRepoFirstThreeLettersOrTheOneItsFlightsHave()
    {
        FlightCodes.PrefixFor("tianwen", []).ShouldBe("TIA");
        FlightCodes.PrefixFor("DIR.Lib", []).ShouldBe("DIR");
        FlightCodes.PrefixFor("pilot", [Flight("PIL5", "pilot")]).ShouldBe("PIL");
        // Another repo has DIR: the next letter is added.
        FlightCodes.PrefixFor("dirsync", [Flight("DIR117", "DIR.Lib")]).ShouldBe("DIRS");
        FlightCodes.PrefixFor("x", []).ShouldBe("FLX");
    }

    private static ArchivedFlightRow Archived(string code, string repo, int issue, DateTimeOffset? landedAt, DateTimeOffset archivedAt) => new()
    {
        Code = code,
        Repo = repo,
        Issue = issue,
        LandedAt = landedAt,
        ArchivedAt = archivedAt,
    };

    [Fact]
    public void ADottedRepoNameTriesItsLaterSegmentsBeforeLengthening()
    {
        var tia = Flight("TIA1", "tianwen");
        FlightCodes.PrefixFor("TianWen.DAL", [tia]).ShouldBe("DAL");
        FlightCodes.PrefixFor("DIR.Lib", [Flight("DIR1", "other")]).ShouldBe("LIB");
        // A later segment under three letters is skipped, so the name is lengthened.
        FlightCodes.PrefixFor("TianWen.DB", [tia]).ShouldBe("TIAN");
        // The whole segment when its first three letters are taken and it is longer.
        FlightCodes.PrefixFor("TianWen.Daly", [tia, Flight("DAL1", "x")]).ShouldBe("DALY");
        FlightCodes.PrefixFor("QHYCCD.SDK", []).ShouldBe("QHY");
        FlightCodes.PrefixFor("ZWOptical.SDK", []).ShouldBe("ZWO");
        FlightCodes.PrefixFor("SVBony.SDK", []).ShouldBe("SVB");
        FlightCodes.PrefixFor("PlayerOne.SDK", []).ShouldBe("PLA");
        FlightCodes.PrefixFor("ToupTek.SDK", []).ShouldBe("TOU");
    }

    [Fact]
    public void TheNewestFlightsPrefixWinsOverAnOlderCodedOne()
    {
        var t0 = DateTimeOffset.UnixEpoch;
        var landedBefore = new[]
        {
            Archived("TIAN1", "TianWen.DAL", 1, t0.AddDays(1), t0.AddDays(9)),
            Archived("DAL15", "TianWen.DAL", 15, t0.AddDays(2), t0.AddDays(3)),
        };
        var prefix = FlightCodes.PrefixFor("TianWen.DAL", [Flight("TIA1", "tianwen")], landedBefore);
        prefix.ShouldBe("DAL");
        FlightCodes.Next(prefix, 16, [Flight("TIA1", "tianwen")], landedBefore).ShouldBe("DAL16");

        // Landed time wins over archived time; a missing LandedAt falls back to ArchivedAt.
        FlightCodes.PrefixFor("TianWen.DAL", [], [Archived("TIAN1", "TianWen.DAL", 1, null, t0.AddDays(5)), Archived("DAL15", "TianWen.DAL", 15, t0.AddDays(2), t0.AddDays(9))]).ShouldBe("TIAN");

        // A live DAL16 is newer than an archived TIAN1.
        var live = Flight("DAL16", "TianWen.DAL") with { CreatedAt = t0.AddDays(10) };
        var archivedOld = new[] { Archived("TIAN1", "TianWen.DAL", 1, t0.AddDays(1), t0.AddDays(2)) };
        FlightCodes.PrefixFor("TianWen.DAL", [live], archivedOld).ShouldBe("DAL");
        FlightCodes.Next("DAL", 16, [live], [.. archivedOld]).ShouldBe("DAL16a");

        // Among live flights the newest CreatedAt decides, any state.
        var older = Flight("TIAN2", "TianWen.DAL") with { CreatedAt = t0.AddDays(1), State = FlightState.Landed };
        FlightCodes.PrefixFor("TianWen.DAL", [older, live]).ShouldBe("DAL");
    }

    [Fact]
    public void AFurtherFlightOnAnIssueTakesTheNextSuffixUntilTheyRunOut()
    {
        FlightCodes.Next("TIA", 1611, []).ShouldBe("TIA1611");
        List<FlightRow> flights = [Flight("TIA1611", "tianwen")];
        foreach (var suffix in FlightCodes.Suffixes)
        {
            var code = FlightCodes.Next("TIA", 1611, flights);
            code.ShouldBe($"TIA1611{suffix}");
            flights.Add(Flight(code.ShouldNotBeNull(), "tianwen") with { State = FlightState.Landed });
        }
        FlightCodes.Next("TIA", 1611, flights).ShouldBeNull();
    }

    [Theory]
    [InlineData("du1-tia1611-parser", "TIA1611", "parser")]
    [InlineData("du1-tia1611a-release notes", "TIA1611a", "release notes")]
    [InlineData("PIL5 say", "PIL5", "say")]
    public void AWorkersNameSaysItsFlightAndLeg(string name, string flight, string leg) =>
        SessionRoles.Resolve(name).ShouldBe(new SessionRoleInfo(SessionRole.Worker, flight, leg, null));

    [Theory]
    [InlineData("du1", "DU1")]
    [InlineData("SL12", "SL12")]
    [InlineData("d1", null)]
    [InlineData("DUX", null)]
    public void AMachinePrefixIsTwoLettersAndANumber(string value, string? normal)
    {
        MachinePrefixes.Normalise(value).ShouldBe(normal);
        MachinePrefixes.FromName("SEB-SURFACE").ShouldBe("SE1");
        MachinePrefixes.FromName("7").ShouldBe("PC1");
    }
}

/// <summary>Planes and the flight verbs over a real git repo of the test's own.</summary>
[Trait("Category", "Slow")]
public sealed class FlightCommanderTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "p2f-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly NodeState _state = new(new InMemoryJournal(), TimeProvider.System);
    private readonly FlightCommander _commander;

    public FlightCommanderTests()
    {
        Directory.CreateDirectory(Repo);
        Git(Repo, "init", "-q", "-b", "main");
        File.WriteAllText(Path.Combine(Repo, "README.md"), "hello\n");
        File.WriteAllText(Path.Combine(Repo, "PILOT.md"), "# tianwen\n");
        Git(Repo, "add", ".");
        Git(Repo, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "first");
        _commander = new FlightCommander(_state, new Planes(new GitCli()), TimeProvider.System);
    }

    private string Repo => Path.Combine(_root, "tianwen");

    public void Dispose()
    {
        try
        {
            Git(Repo, "worktree", "prune");
        }
        catch (InvalidOperationException)
        {
        }
        TestDirs.DeleteTree(_root);
    }

    private static string Git(string cwd, params string[] args)
    {
        return HelperGit.Run(cwd, args);
    }

    private Task<CommandResult> Run(string verb, string target, params string[] args) =>
        _commander.RunAsync(new CommandRequest { Verb = verb, Target = target, Args = args, Who = "tests" }, Ct);

    private Task<CommandResult> RunWhy(string why, string verb, string target, params string[] args) =>
        _commander.RunAsync(new CommandRequest { Verb = verb, Target = target, Args = args, Who = "tests", Why = why }, Ct);

    private FlightRow Flight(string code) => _state.Flights().Single(f => f.Code == code);

    [Fact]
    public async Task CreatingAFlightMakesItsPlaneAWorktreeAndABranch()
    {
        var result = await Run(Verbs.CreateFlight, Verbs.RepoTarget(Repo), "1611", "Planets", "on", "the", "GPU");

        result.Ok.ShouldBeTrue(result.Error);
        var flight = Flight("TIA1611");
        flight.Repo.ShouldBe("tianwen");
        flight.Issue.ShouldBe(1611);
        flight.Title.ShouldBe("Planets on the GPU");
        flight.Branch.ShouldBe("flight/tia1611");
        flight.State.ShouldBe(FlightState.Flying);
        Directory.Exists(flight.Worktree).ShouldBeTrue();
        Path.GetFullPath(flight.Worktree).ShouldBe(Path.GetFullPath(Path.Combine(Repo, ".claude", "worktrees", "tia1611")));
        Git(flight.Worktree, "rev-parse", "--abbrev-ref", "HEAD").ShouldBe("flight/tia1611");
    }

    private (FakeGitHub GitHub, FakeShortcut Shortcut) Trackered()
    {
        var github = new FakeGitHub();
        var shortcut = new FakeShortcut();
        _commander.Machine = "DE1";
        _commander.Trackers = new Trackers([new GitHubTracker(github), shortcut]);
        return (github, shortcut);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ACreateLabelsTheIssueAndTheStoryWithThisNodesCode()
    {
        var (github, shortcut) = Trackered();

        (await Run(Verbs.CreateFlight, Verbs.RepoTarget(Repo), "11", "an", "issue")).Ok.ShouldBeTrue();
        (await Run(Verbs.CreateFlight, Verbs.RepoTarget(Repo), "sc-12", "a", "story")).Ok.ShouldBeTrue();
        await _commander.WhenAdvancedAsync();

        github.IssueLabels[11].Keys.ShouldBe(["pilot node: DE1"]);
        github.LabelsCreated.Keys.ShouldBe(["pilot node: DE1"]);
        shortcut.Labels[12].ShouldBe(["pilot node: DE1"]);
        PilotMarks.NodeLabelPrefix.StartsWith(PilotMarks.LabelPrefix, StringComparison.Ordinal).ShouldBeFalse();
    }

    [Fact]
    public async Task ACreateEnsuresTheLabelsTheNodeReadsOncePerRepo()
    {
        var (github, shortcut) = Trackered();
        github.FieldCreateFails = null;

        (await Run(Verbs.CreateFlight, Verbs.RepoTarget(Repo), "51", "one")).Ok.ShouldBeTrue();
        (await Run(Verbs.CreateFlight, Verbs.RepoTarget(Repo), "52", "two")).Ok.ShouldBeTrue();
        (await Run(Verbs.CreateFlight, Verbs.RepoTarget(Repo), "sc-53", "story")).Ok.ShouldBeTrue();
        await _commander.WhenAdvancedAsync();

        // The fake's org gets the Priority field at setup, so only the labels a person puts on are made (recheck, hold, human verification, sibling source, skip-review); 'pilot: priority' is made only without the field.
        github.FieldsCreated.ShouldBe(1);
        github.LabelsEnsured.Select(e => e.Label).ShouldBe([PilotMarks.Recheck, PilotMarks.Hold, PilotMarks.HumanVerification, PilotMarks.SiblingSource, PilotMarks.SkipReview]);
        github.LabelsEnsured.Select(e => e.Repo).Distinct().Count().ShouldBe(1);
        PilotMarks.LabelStyle(PilotMarks.Priority).Description.ShouldContain("Opus cap");
        PilotMarks.LabelStyle(PilotMarks.Priority).Color.ShouldNotBe(PilotMarks.LabelStyle("pilot: other").Color);
    }

    [Fact]
    public async Task ARefusedReadLabelRaisesNoRingAndLosesNoFlight()
    {
        var (github, _) = Trackered();
        github.EnsureFails = "label refused";

        (await Run(Verbs.CreateFlight, Verbs.RepoTarget(Repo), "61", "kept")).Ok.ShouldBeTrue();
        await _commander.WhenAdvancedAsync();

        Flight("TIA61").State.ShouldBe(FlightState.Flying);
        github.IssueLabels[61].Keys.ShouldBe(["pilot node: DE1"]);
        // The fake org cannot make the field either, so that refusal is a card of its own beside the label's.
        var card = _state.Cards(openOnly: false).Single(c => c.Kind == "node-label-refused" && c.Title.StartsWith("The label", StringComparison.Ordinal));
        card.Bin.ShouldBe(CardBin.Handled);
    }

    [Fact]
    public async Task AnItemWithAnotherNodesLabelIsRefusedNamingThatNodeAndMakesNoPlane()
    {
        var (github, shortcut) = Trackered();
        github.SetIssueLabels(21, "pilot node: SE1");
        shortcut.Labels[22] = ["pilot node: SE1"];

        var issue = await Run(Verbs.CreateFlight, Verbs.RepoTarget(Repo), "21");
        var story = await Run(Verbs.CreateFlight, Verbs.RepoTarget(Repo), "sc-22", "title");

        issue.Error.ShouldNotBeNull().ShouldContain("SE1");
        story.Error.ShouldNotBeNull().ShouldContain("SE1");
        _state.Flights().ShouldBeEmpty();
        Directory.Exists(Path.Combine(Repo, ".claude", "worktrees", "tia21")).ShouldBeFalse();
        github.IssueLabels[21].Keys.ShouldBe(["pilot node: SE1"]);
    }

    [Fact]
    public async Task ThisNodesOwnLabelIsNoRefusal()
    {
        var (github, _) = Trackered();
        github.SetIssueLabels(31, "pilot node: DE1", "bug");

        (await Run(Verbs.CreateFlight, Verbs.RepoTarget(Repo), "31")).Ok.ShouldBeTrue();

        Flight("TIA31").State.ShouldBe(FlightState.Flying);
        github.IssueComments.ShouldBeEmpty();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AnywayCreatesOverAnotherNodesLabelAndCommentsOnTheIssue()
    {
        var (github, shortcut) = Trackered();
        github.SetIssueLabels(41, "pilot node: SE1");
        shortcut.Labels[42] = ["pilot node: SE1"];

        (await Run(Verbs.CreateFlight, Verbs.RepoTarget(Repo), "41", "--anyway", "Over", "there")).Ok.ShouldBeTrue();
        (await Run(Verbs.CreateFlight, Verbs.RepoTarget(Repo), "sc-42", "T", "--anyway")).Ok.ShouldBeTrue();
        await _commander.WhenAdvancedAsync();

        Flight("TIA41").Title.ShouldBe("Over there");
        github.IssueLabels[41].Keys.ShouldBe(["pilot node: DE1"]);
        var comment = github.IssueComments.ShouldHaveSingleItem();
        comment.Number.ShouldBe(41);
        comment.Body.ShouldContain("anyway");
        comment.Body.ShouldContain("pilot node: SE1");
        shortcut.Comments.ShouldHaveSingleItem().Id.ShouldBe(42);
        shortcut.Labels[42].ShouldBe(["pilot node: DE1"]);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task LandingAFlightTakesThisNodesLabelOffItsIssueOrStoryAndLeavesOthers()
    {
        var (github, shortcut) = Trackered();
        github.SetIssueLabels(51, "bug");
        await Run(Verbs.CreateFlight, Verbs.RepoTarget(Repo), "51");
        await Run(Verbs.CreateFlight, Verbs.RepoTarget(Repo), "sc-52", "A", "story");
        await _commander.WhenAdvancedAsync();
        github.IssueLabels[51].Keys.Order().ShouldBe(["bug", "pilot node: DE1"]);

        (await Run(Verbs.Land, Verbs.FlightTarget("TIA51"))).Ok.ShouldBeTrue();
        (await Run(Verbs.Land, Verbs.FlightTarget("TIA52"))).Ok.ShouldBeTrue();

        github.IssueLabels[51].Keys.ShouldBe(["bug"]);
        shortcut.Labels[52].ShouldBeEmpty();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task LandingAFlightByHandEndsItsFlyingLegAndLeavesAPlannedOneAsItIs()
    {
        await Run(Verbs.CreateFlight, Verbs.RepoTarget(Repo), "61");
        _state.PutLeg(new LegRow { Flight = "TIA61", Name = "first", Order = 1, Goal = "g", DoneWhen = "d", State = LegState.Flying, Report = "half way" });
        _state.PutLeg(new LegRow { Flight = "TIA61", Name = "second", Order = 2, Goal = "g", DoneWhen = "d", State = LegState.Planned });

        (await Run(Verbs.Land, Verbs.FlightTarget("TIA61"))).Ok.ShouldBeTrue();

        var legs = _state.Legs("TIA61");
        legs[0].State.ShouldBe(LegState.Done);
        legs[0].FinishedAt.ShouldBe(Flight("TIA61").LandedAt);
        legs[0].Report.ShouldBe("ended with its flight, which landed while this leg was flying: no worker finished it\nhalf way");
        legs[1].State.ShouldBe(LegState.Planned);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ALegAnEarlierNodeLeftFlyingOnALandedFlightIsEndedAndOneOfAFlyingFlightIsNot()
    {
        await Run(Verbs.CreateFlight, Verbs.RepoTarget(Repo), "62");
        await Run(Verbs.CreateFlight, Verbs.RepoTarget(Repo), "63");
        (await Run(Verbs.Land, Verbs.FlightTarget("TIA62"))).Ok.ShouldBeTrue();
        _state.PutLeg(new LegRow { Flight = "TIA62", Name = "left", Order = 1, Goal = "g", DoneWhen = "d", State = LegState.Flying });
        _state.PutLeg(new LegRow { Flight = "TIA63", Name = "live", Order = 1, Goal = "g", DoneWhen = "d", State = LegState.Flying });

        _state.EndFlyingLegsOfLanded().Select(l => l.Name).ShouldBe(["left"]);

        _state.Legs("TIA62").Single().State.ShouldBe(LegState.Done);
        _state.Legs("TIA63").Single().State.ShouldBe(LegState.Flying);
        _state.EndFlyingLegsOfLanded().ShouldBeEmpty();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task TheLabelStaysWhileASecondFlightOfThisNodeIsStillOnTheItem()
    {
        var (github, _) = Trackered();
        await Run(Verbs.CreateFlight, Verbs.RepoTarget(Repo), "81");
        await RunWhy("a second flight on the item, to test the label", Verbs.CreateFlight, Verbs.RepoTarget(Repo), "81", Verbs.AnywayFlag);
        await _commander.WhenAdvancedAsync();
        Flight("TIA81a").State.ShouldNotBe(FlightState.Landed);

        (await Run(Verbs.Land, Verbs.FlightTarget("TIA81"))).Ok.ShouldBeTrue();
        github.IssueLabels[81].Keys.ShouldBe(["pilot node: DE1"]);

        (await Run(Verbs.Land, Verbs.FlightTarget("TIA81a"))).Ok.ShouldBeTrue();
        github.IssueLabels[81].Keys.ShouldBeEmpty();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task LandingAfterAMergeAndRetiringAFoldedFlightTakeTheLabelOffToo()
    {
        var (github, _) = Trackered();
        await Run(Verbs.CreateFlight, Verbs.RepoTarget(Repo), "61");
        await Run(Verbs.CreateFlight, Verbs.RepoTarget(Repo), "62");
        await _commander.WhenAdvancedAsync();

        await _commander.LandAfterMergeAsync("TIA61", Git(Flight("TIA61").Worktree, "rev-parse", "HEAD"), Ct);
        await _commander.RetireFoldedAsync(Flight("TIA62"), "TIA61", Ct);

        Flight("TIA61").State.ShouldBe(FlightState.Landed);
        Flight("TIA62").State.ShouldBe(FlightState.Landed);
        github.IssueLabels[61].Keys.ShouldBeEmpty();
        github.IssueLabels[62].Keys.ShouldBeEmpty();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ALabelGitHubWillNotTakeOffIsSaidOnTheLandedCardAndTheFlightLandsAnyway()
    {
        var (github, _) = Trackered();
        await Run(Verbs.CreateFlight, Verbs.RepoTarget(Repo), "71");
        github.IssueLabelFails = "no permission";

        (await Run(Verbs.Land, Verbs.FlightTarget("TIA71"))).Ok.ShouldBeTrue();

        Flight("TIA71").State.ShouldBe(FlightState.Landed);
        _state.Cards(openOnly: false).Single(c => c.Kind == "landed").Detail.ShouldNotBeNull().ShouldContain("no permission");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ASecondFlightOnTheIssueGetsASuffixAndItsOwnPlaneFromAWorktreeToo()
    {
        await Run(Verbs.CreateFlight, Verbs.RepoTarget(Repo), "1611");

        // Named from inside the first plane: the flight is still the repo's, made from its main checkout.
        var result = await RunWhy("a second flight on the issue, to test the suffix", Verbs.CreateFlight, Verbs.RepoTarget(Flight("TIA1611").Worktree), "#1611", Verbs.AnywayFlag);

        result.Ok.ShouldBeTrue(result.Error);
        var second = Flight("TIA1611a");
        Path.GetFullPath(second.RepoPath).ShouldBe(Path.GetFullPath(Repo));
        Git(second.Worktree, "rev-parse", "--abbrev-ref", "HEAD").ShouldBe("flight/tia1611a");
    }

    [Fact]
    public async Task ABadTargetOrIssueIsRefusedWithWhy()
    {
        (await Run(Verbs.CreateFlight, Verbs.RepoTarget(Path.Combine(_root, "nowhere")), "1")).Error.ShouldNotBeNull().ShouldContain("no git checkout");
        (await Run(Verbs.CreateFlight, Verbs.RepoTarget(Repo), "abc")).Error.ShouldNotBeNull().ShouldContain("not a work item");
        (await Run(Verbs.CreateFlight, "node", "1")).Error.ShouldNotBeNull().ShouldContain("repo target");
        (await Run(Verbs.Land, Verbs.FlightTarget("TIA9"))).Error.ShouldBe("There is no flight TIA9");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AConnectedFlightHoldsUntilTheOneItWaitsForLandsAndACycleIsRefused()
    {
        await Run(Verbs.CreateFlight, Verbs.RepoTarget(Repo), "1");
        await Run(Verbs.CreateFlight, Verbs.RepoTarget(Repo), "2");

        (await Run(Verbs.Connect, Verbs.FlightTarget("TIA2"), "TIA1")).Ok.ShouldBeTrue();
        Flight("TIA2").State.ShouldBe(FlightState.Held);
        Flight("TIA2").Connections.ShouldBe(["TIA1"]);
        (await Run(Verbs.Connect, Verbs.FlightTarget("TIA1"), "TIA2")).Error.ShouldNotBeNull().ShouldContain("neither would leave");

        (await Run(Verbs.Land, Verbs.FlightTarget("TIA1"))).Ok.ShouldBeTrue();

        Flight("TIA1").State.ShouldBe(FlightState.Landed);
        Flight("TIA2").State.ShouldBe(FlightState.Flying);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task LandingRemovesACleanWorktreeKeepsTheBranchAndRefusesOneWithChanges()
    {
        await Run(Verbs.CreateFlight, Verbs.RepoTarget(Repo), "7");
        var flight = Flight("TIA7");
        File.WriteAllText(Path.Combine(flight.Worktree, "work.txt"), "not committed\n");

        var refused = await Run(Verbs.Land, Verbs.FlightTarget("TIA7"));

        refused.Error.ShouldNotBeNull().ShouldContain("holds changes not committed");
        Flight("TIA7").State.ShouldBe(FlightState.Flying);
        Directory.Exists(flight.Worktree).ShouldBeTrue();

        File.Delete(Path.Combine(flight.Worktree, "work.txt"));
        (await Run(Verbs.Land, Verbs.FlightTarget("tia7"))).Ok.ShouldBeTrue();

        Flight("TIA7").State.ShouldBe(FlightState.Landed);
        Flight("TIA7").LandedAt.ShouldNotBeNull();
        // Claude Code's -w locks a worktree it enters; a clean, locked one still lands (TIA8 below).
        Directory.Exists(flight.Worktree).ShouldBeFalse();
        Git(Repo, "branch", "--list", "flight/tia7").ShouldContain("flight/tia7");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ALockedCleanWorktreeIsUnlockedAndLands()
    {
        await Run(Verbs.CreateFlight, Verbs.RepoTarget(Repo), "8");
        var flight = Flight("TIA8");
        Git(Repo, "worktree", "lock", flight.Worktree);

        (await Run(Verbs.Land, Verbs.FlightTarget("TIA8"))).Ok.ShouldBeTrue();

        Directory.Exists(flight.Worktree).ShouldBeFalse();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ALandedCodeIsNeverGivenAgain()
    {
        await Run(Verbs.CreateFlight, Verbs.RepoTarget(Repo), "3");
        await Run(Verbs.Land, Verbs.FlightTarget("TIA3"));

        await Run(Verbs.CreateFlight, Verbs.RepoTarget(Repo), "3");

        _state.Flights().Select(f => f.Code).ShouldBe(["TIA3", "TIA3a"]);
    }

    [Fact]
    public async Task ASessionWorkingInAPlaneBelongsToItsFlight()
    {
        await Run(Verbs.CreateFlight, Verbs.RepoTarget(Repo), "1611");
        var worktree = Path.Combine(Flight("TIA1611").Worktree, "src").Replace("\\", "\\\\", StringComparison.Ordinal);
        var agents = new FakeClaudeAgents
        {
            Json = AgentRows.List(
                AgentRows.Interactive(AgentRows.SessionA, 4242, "fixing the parser", cwd: worktree),
                AgentRows.Interactive(AgentRows.SessionC, 4444, "elsewhere")),
        };
        using var profile = new TempProfile();
        var tracker = new SessionTracker(_state, agents, profile.Options(), () => false, TimeProvider.System, NullLogger<SessionTracker>.Instance);

        await tracker.PollAsync(Ct);

        var rows = _state.Sessions().ToDictionary(s => s.Name);
        (rows["fixing the parser"].Role, rows["fixing the parser"].Flight).ShouldBe((SessionRole.Worker, "TIA1611"));
        (rows["elsewhere"].Role, rows["elsewhere"].Flight).ShouldBe((SessionRole.AdHoc, (string?)null));
    }
}

/// <summary>Flights are in the store, and on the stream.</summary>
public sealed class FlightStoreTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "p2fs-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            TestDirs.DeleteTree(_folder);
        }
    }

    [Fact]
    public void AFlightSurvivesARestartAndItsChangesToo()
    {
        var flight = new FlightRow
        {
            Code = "TIA1611",
            Repo = "tianwen",
            RepoPath = "/r/tianwen",
            Issue = 1611,
            Branch = "flight/tia1611",
            Worktree = "/r/tianwen/.claude/worktrees/tia1611",
            Base = "origin/main",
            State = FlightState.Flying,
            CreatedAt = DateTimeOffset.UnixEpoch,
        };
        using (var journal = new FileJournal(_folder, maxDeltas: 3))
        {
            var state = new NodeState(journal, TimeProvider.System);
            state.PutFlight(flight);
            state.PutFlight(flight with { Connections = ["PIL5"], State = FlightState.Held });
            // An unchanged row, connections compared by value: no delta.
            var seq = state.Seq;
            state.PutFlight(flight with { Connections = ["PIL5"], State = FlightState.Held });
            state.Seq.ShouldBe(seq);
            for (var i = 0; i < 5; i++)
            {
                state.Execute(new CommandRequest { Verb = Verbs.Note, Target = Verbs.NodeTarget, Args = [$"n{i}"], Who = "tests" });
            }
        }

        using var again = new FileJournal(_folder, maxDeltas: 3);
        var restored = new NodeState(again, TimeProvider.System).Flights().ShouldHaveSingleItem();
        restored.State.ShouldBe(FlightState.Held);
        restored.Connections.ShouldBe(["PIL5"]);
    }

    [Fact]
    public void AMirrorFollowsFlightsFromTheSnapshotAndItsDeltas()
    {
        var state = new NodeState(new InMemoryJournal(), TimeProvider.System);
        var mirror = new NodeMirror();
        mirror.Apply(state.Snapshot());
        var flight = new FlightRow
        {
            Code = "PIL63",
            Repo = "pilot",
            RepoPath = "/r/pilot",
            Issue = 63,
            Branch = "flight/pil63",
            Worktree = "/r/pilot/.claude/worktrees/pil63",
            Base = "origin/main",
            State = FlightState.Flying,
            CreatedAt = DateTimeOffset.UnixEpoch,
        };
        var sink = new CollectingSink();
        using var _ = state.Subscribe(state.Seq, state.Stream, sink);

        state.PutFlight(flight);
        state.PutFlight(flight with { State = FlightState.Landed });
        foreach (var e in sink.Events)
        {
            mirror.Apply(e);
        }

        mirror.Flights["PIL63"].State.ShouldBe(FlightState.Landed);
    }
}

/// <summary>A plane's own Claude Code settings: the repo's MCP servers disabled, so no session there waits on their approval.</summary>
public sealed class PlaneSettingsTests : IDisposable
{
    private readonly string _plane = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "p2p-" + Guid.NewGuid().ToString("N")[..8])).FullName;

    public void Dispose() => TestDirs.DeleteTree(_plane);

    [Fact]
    public void ThePlanesLocalSettingsDisableTheRepoMcpServersAndKeepTheRest()
    {
        PlaneSettings.DisableRepoMcpServers(_plane).ShouldBeEmpty();
        File.Exists(Path.Combine(_plane, ".claude", PlaneSettings.FileName)).ShouldBeFalse();

        File.WriteAllText(Path.Combine(_plane, ".mcp.json"), """{ "mcpServers": { "sdl-ui-inspector": { "type": "stdio" }, "console-inspector": { "type": "stdio" } } }""");
        Directory.CreateDirectory(Path.Combine(_plane, ".claude"));
        var file = Path.Combine(_plane, ".claude", PlaneSettings.FileName);
        File.WriteAllText(file, """{ "permissions": { "allow": ["Bash(ls:*)"] }, "disabledMcpjsonServers": ["console-inspector"] }""");

        PlaneSettings.DisableRepoMcpServers(_plane).ShouldBe(["sdl-ui-inspector", "console-inspector"]);
        PlaneSettings.DisableRepoMcpServers(_plane);

        var written = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file)).ShouldNotBeNull().AsObject();
        written["disabledMcpjsonServers"].ShouldNotBeNull().AsArray().Select(n => n.ShouldNotBeNull().GetValue<string>()).ShouldBe(["console-inspector", "sdl-ui-inspector"]);
        written["permissions"].ShouldNotBeNull()["allow"].ShouldNotBeNull()[0].ShouldNotBeNull().GetValue<string>().ShouldBe("Bash(ls:*)");
    }
}

/// <summary>A Shortcut tracker by dictionary: story labels by id, and its comments.</summary>
internal sealed class FakeShortcut : ITracker
{
    public TrackerKind Kind => TrackerKind.Shortcut;

    public Dictionary<int, List<string>> Labels { get; } = [];

    public List<(int Id, string Body)> Comments { get; } = [];

    public Task<string?> TitleAsync(string repoPath, int id, CancellationToken cancellationToken) => Task.FromResult<string?>("a story");

    public string? MissingTitle(WorkItem item) => null;

    public Task<string[]> LabelsAsync(string repoPath, int id, CancellationToken cancellationToken) =>
        Task.FromResult(Labels.TryGetValue(id, out var labels) ? labels.ToArray() : []);

    public Task AddLabelAsync(string repoPath, int id, string label, CancellationToken cancellationToken)
    {
        (Labels.TryGetValue(id, out var labels) ? labels : Labels[id] = []).Add(label);
        return Task.CompletedTask;
    }

    public Task RemoveLabelAsync(string repoPath, int id, string label, CancellationToken cancellationToken)
    {
        if (Labels.TryGetValue(id, out var labels))
        {
            labels.Remove(label);
        }
        return Task.CompletedTask;
    }

    public Task CommentAsync(string repoPath, int id, string body, CancellationToken cancellationToken)
    {
        Comments.Add((id, body));
        return Task.CompletedTask;
    }

    /// <summary>The tasks of each story, by id.</summary>
    public Dictionary<int, List<SubTaskItem>> Tasks { get; } = [];

    public Task<SubTask> AddSubTaskAsync(string repoPath, int id, string title, CancellationToken cancellationToken)
    {
        var list = Tasks.TryGetValue(id, out var have) ? have : Tasks[id] = [];
        var task = (list.Count == 0 ? 1 : list.Max(t => int.Parse(t.Id)) + 1).ToString();
        list.Add(new SubTaskItem(task, title, false, ""));
        return Task.FromResult(new SubTask { Id = task });
    }

    public Task CompleteSubTaskAsync(string repoPath, int id, SubTask subTask, CancellationToken cancellationToken)
    {
        if (Tasks.TryGetValue(id, out var list) && list.FindIndex(t => t.Id == subTask.Id) is var at and >= 0)
        {
            list[at] = list[at] with { Done = true };
        }
        return Task.CompletedTask;
    }

    public Task RemoveSubTaskAsync(string repoPath, int id, SubTask subTask, CancellationToken cancellationToken)
    {
        Tasks.GetValueOrDefault(id)?.RemoveAll(t => t.Id == subTask.Id);
        return Task.CompletedTask;
    }

    public Task<SubTaskItem[]> SubTasksAsync(string repoPath, int id, CancellationToken cancellationToken) =>
        Task.FromResult(Tasks.TryGetValue(id, out var list) ? list.ToArray() : []);
}
