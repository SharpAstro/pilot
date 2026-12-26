using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A failure that comes again when its investigation is over gets a live one (pilot #2151): after a withdrawal, on its open issue or a new
/// one naming it; after a landing, only for a run made since. One flown elsewhere is joined. Run against the fake GitHub and the real
/// create-flight and withdraw-flight commands.
/// </summary>
public sealed class InvestigationAgainTests : LegCommanderTestsBase
{
    private const string Test = "Pilot.Node.Tests.NodePlanetaryTests.ARefusedStartSaysWhyAndHoldsNothing";

    private static readonly DateTimeOffset Landing = DateTimeOffset.Parse("2026-12-20T12:00:00Z", CultureInfo.InvariantCulture);

    // Two hours before the landing, so what is seen first is seen before it.
    private readonly ManualTime _time = new(Landing.AddHours(-2));
    private readonly FailureLedger _ledger = new();
    private readonly FailureInvestigations _failures;

    public InvestigationAgainTests()
    {
        _failures = new FailureInvestigations(_state, _github, _ledger, _time) { CreateFlight = (command, token) => _flights.RunAsync(command, token) };
        _flights.Withdrawn = (repo, code, issue) => _ledger.End(repo, code, issue, _time.GetUtcNow());
    }

    private static string Log => $"""
        [xUnit.net 00:00:41.52]     {Test} [FAIL]
          Failed {Test} [10 s]
          Error Message:
           Shouldly.ShouldAssertException : 503 should be 409
          Stack Trace:
             at {Test}() in /_/src/Pilot.Node.Tests/NodePlanetaryTests.cs:line 88
        """;

    private FailureSite Site(int pr, string where = FailureWhere.Ci) => new("tianwen", Repo, pr, null, new string('a', 40), where);

    private async Task<FailureFinding> Look(int pr, DateTimeOffset? runMade = null)
    {
        _github.PrFiles[pr] = ["README.md"];
        _github.FailedRuns[(pr, false)] = new FailedRun(5000 + pr, $"https://github.com/x/tianwen/actions/runs/{5000 + pr}", ["build"], Log) { CreatedAt = runMade };
        _github.BaseAnswer = new BaseRun(9000, false, Log);
        return (await _failures.LookAtRunAsync(Site(pr), mergeGroup: false, Ct)).Untouched.ShouldHaveSingleItem();
    }

    // The first occurrence: issue 1, flown as TIA1.
    private async Task<FailureFinding> First()
    {
        var finding = await Look(71);
        (finding.Issue, finding.Investigation).ShouldBe((1, "TIA1"));
        return finding;
    }

    private async Task Withdraw(string code)
    {
        var result = await _flights.RunAsync(new CommandRequest { Verb = Verbs.WithdrawFlight, Target = Verbs.FlightTarget(code), Args = ["mistake"], Who = "owner" }, Ct);
        result.Ok.ShouldBeTrue(result.Error);
    }

    private void CloseIssue(int issue, params int[] prs)
    {
        // The fake numbers a new issue past the highest one listed, so an unrelated open one keeps a closed number from being handed out again.
        _github.Issues[10] = "unrelated";
        _github.Issues.TryRemove(issue, out _);
        _github.IssueClosures[issue] = new IssueClosure(true, "COMPLETED", [.. prs.Select(n => new IssueCloser("SharpAstro", "tianwen", n))], Landing);
    }

    private void Land(string code) => _state.PutFlight(_state.Flights().Single(f => f.Code == code) with { State = FlightState.Landed, LandedAt = Landing });

    private void JoinedAsBefore(FailureFinding again)
    {
        (again.Issue, again.Investigation).ShouldBe((1, "TIA1"));
        _github.IssuesCreated.ShouldHaveSingleItem();
        _github.IssueComments.ShouldHaveSingleItem().Number.ShouldBe(1);
    }

    private void FiledAnew(FailureFinding again, string how)
    {
        (again.Issue, again.Investigation, again.Over, again.Others).ShouldBe((11, "TIA11", false, false));
        _github.IssuesCreated.Count.ShouldBe(2);
        _github.IssuesCreated.Last().Body.ShouldNotBeNull().ShouldContain($"It came again after tianwen#1 (TIA1), whose investigation {how}.");
        _state.Flights().ShouldContain(f => f.Code == "TIA11" && f.Issue == 11);
        _state.Cards().Single(c => c.Kind == FailureInvestigations.CardKind && c.Subject == "flight/TIA11").Detail.ShouldNotBeNull().ShouldContain("came again after tianwen#1");
    }

    [Fact]
    public async Task ARepeatAfterAWithdrawalWithTheIssueClosedFilesANewIssueNamingTheOldOneWithAFlight()
    {
        await First();
        await Withdraw("TIA1");
        CloseIssue(1);

        FiledAnew(await Look(72), "was withdrawn");
    }

    [Fact]
    public async Task ARepeatAfterAWithdrawalWithTheIssueOpenMakesAFlightOnThatIssueAndNoSecondIssue()
    {
        await First();
        await Withdraw("TIA1");

        var again = await Look(72);

        (again.Issue, again.Investigation, again.Over, again.Others).ShouldBe((1, "TIA1", false, false));
        _github.IssuesCreated.ShouldHaveSingleItem();
        _state.Flights().ShouldHaveSingleItem().Issue.ShouldBe(1);
        _github.IssueComments.ShouldHaveSingleItem().Body.ShouldContain("It came again after tianwen#1");
    }

    [Fact]
    public async Task TheSameHeadAndPlaceFailingAgainAfterAWithdrawalFilesAnew()
    {
        await First();
        await Withdraw("TIA1");
        CloseIssue(1);

        FiledAnew(await Look(71), "was withdrawn");
    }

    [Fact]
    public async Task AWithdrawalNotOnRecordIsReadFromItsClosedIssue()
    {
        _flights.Withdrawn = null;
        await First();
        await Withdraw("TIA1");
        CloseIssue(1);

        FiledAnew(await Look(72), "was withdrawn");
    }

    [Fact]
    public async Task ARepeatAfterALandingFilesAnewForARunMadeAfterIt()
    {
        await First();
        Land("TIA1");
        CloseIssue(1, 80);

        FiledAnew(await Look(72, Landing.AddMinutes(1)), "landed");
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(null)]
    public async Task ARepeatAfterALandingFromARunThatMayLackTheFixJoinsWithNoNewFlightAndSaysItIsOver(int? minutes)
    {
        await First();
        Land("TIA1");
        CloseIssue(1, 80);

        var again = await Look(72, minutes is { } m ? Landing.AddMinutes(m) : null);

        again.Over.ShouldBeTrue();
        JoinedAsBefore(again);
        _state.Flights().ShouldHaveSingleItem();
    }

    [Fact]
    public async Task ALandingOnAnotherNodeIsReadFromTheClosedIssue()
    {
        await First();
        _flights.Withdrawn = null;
        await Withdraw("TIA1");
        CloseIssue(1, 80);

        FiledAnew(await Look(72, Landing.AddMinutes(1)), "landed");
    }

    [Theory]
    [InlineData(FailureWhere.LegCheck, false)]
    [InlineData(FailureWhere.PassedLegCheck, true)]
    public async Task AfterALandingALegCheckJoinsButOneTheFinishPassedFilesAnew(string where, bool anew)
    {
        await First();
        Land("TIA1");
        CloseIssue(1, 80);

        var again = (await _failures.InvestigateTestAsync(Site(72, where), Test, Log, null, Ct)).ShouldNotBeNull();

        (again.Issue, again.Over).ShouldBe(anew ? (11, false) : (1, true));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnInvestigationFlownElsewhereWithItsIssueOpenIsJoined(bool moved)
    {
        await First();
        if (moved)
        {
            _state.PutFlight(_state.Flights().Single() with { State = FlightState.Landed, LandedAt = Landing, MovedTo = new FlightMovedTo { To = "DE1", At = Landing } });
        }
        else
        {
            _flights.Withdrawn = null;
            await Withdraw("TIA1");
        }
        _github.IssueClosures[1] = new IssueClosure(false, null, []);

        var again = await Look(72, Landing.AddMinutes(1));

        again.Over.ShouldBeFalse();
        JoinedAsBefore(again);
    }

    [Fact]
    public async Task AnInvestigationGitHubWouldNotSayOfIsJoined()
    {
        await First();
        _flights.Withdrawn = null;
        await Withdraw("TIA1");

        JoinedAsBefore(await Look(72));
    }

    [Fact]
    public async Task AFlightFoldedIntoAFlyingOneStillInvestigates()
    {
        await First();
        var row = _state.Flights().Single();
        _state.PutFlight(row with { Code = "TIA9", Issue = 9, Branch = "flight/tia9" });
        _state.PutFlight(row with { State = FlightState.Landed, LandedAt = Landing, FoldedInto = "TIA9" });

        (await _failures.StandingOfAsync(Repo, "TIA1", 1, Ct)).Standing.ShouldBe(InvestigationStanding.Flying);
        _github.IssueClosureReads.ShouldBe(0);
    }

    [Fact]
    public async Task APrThatBreaksAFixedTestAfterTheLandingIsItsOwnToFix()
    {
        await First();
        Land("TIA1");
        CloseIssue(1, 80);

        await IsItsOwn(72);
        await IsItsOwn(72);

        _github.IssuesCreated.ShouldHaveSingleItem();
        _github.IssueComments.ShouldBeEmpty();
        _state.Flights().ShouldHaveSingleItem();
    }

    [Fact]
    public async Task APrThatBreaksTheTestAfterAWithdrawalARefileAndALandingIsItsOwnToFix()
    {
        await First();
        await Withdraw("TIA1");
        CloseIssue(1);
        FiledAnew(await Look(72), "was withdrawn");
        Land("TIA11");
        CloseIssue(11, 80);
        _time.Advance(TimeSpan.FromHours(3));

        await IsItsOwn(90);
        await IsItsOwn(90);

        _github.IssuesCreated.Count.ShouldBe(2);
        _state.Flights().Where(f => f.State != FlightState.Landed).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(-1, true)]
    [InlineData(1, false)]
    public async Task AWithdrawnInvestigationOfALaterLookCountsOnlyWhenItsRunHadTheFix(int minutes, bool own)
    {
        await First();
        Land("TIA1");
        CloseIssue(1, 80);
        _time.Advance(TimeSpan.FromHours(3));
        await IsItsOwn(90);
        // Seen after the landing, from a run made before or after it; its investigation is then withdrawn.
        (await Look(72, Landing.AddMinutes(minutes))).Investigation.ShouldBe("TIA11");
        await Withdraw("TIA11");
        CloseIssue(11);

        if (own)
        {
            await IsItsOwn(91);
        }
        else
        {
            (await LookWithAPassingBase(91)).Untouched.ShouldHaveSingleItem();
            _github.IssuesCreated.Count.ShouldBe(3);
        }
    }

    // A PR's failed run made after the landing, while the base passes.
    private Task<FailureLook> LookWithAPassingBase(int pr)
    {
        _github.PrFiles[pr] = ["README.md"];
        _github.FailedRuns[(pr, false)] = new FailedRun(5000 + pr, $"https://github.com/x/tianwen/actions/runs/{5000 + pr}", ["build"], Log) { CreatedAt = Landing.AddMinutes(30) };
        _github.BaseAnswer = new BaseRun(9001, true, "");
        return _failures.LookAtRunAsync(Site(pr), mergeGroup: false, Ct);
    }

    private async Task IsItsOwn(int pr)
    {
        var look = await LookWithAPassingBase(pr);

        look.Read.ShouldBeTrue();
        look.Untouched.ShouldBeEmpty();
        look.Own.ShouldHaveSingleItem().ShouldBe(Test);
    }

    [Fact]
    public async Task AnOldIssueStillOpenButNotAmongTheListedOnesIsAdopted()
    {
        await First();
        await Withdraw("TIA1");
        _github.Issues[10] = "unrelated";
        _github.Issues.TryRemove(1, out _);
        _github.IssueClosures[1] = new IssueClosure(false, null, []);

        var again = await Look(72);

        again.Issue.ShouldBe(1);
        _github.IssuesCreated.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task ALookThatCannotTellWhetherTheOldIssueIsOpenFilesNothingAndSaysItReadNothing()
    {
        await First();
        await Withdraw("TIA1");
        _github.Issues[10] = "unrelated";
        _github.Issues.TryRemove(1, out _);
        _github.PrFiles[72] = ["README.md"];
        _github.FailedRuns[(72, false)] = new FailedRun(5072, "https://github.com/x/tianwen/actions/runs/5072", ["build"], Log);

        var look = await _failures.LookAtRunAsync(Site(72), mergeGroup: false, Ct);

        (look.Read, look.Unfiled).ShouldBe((false, true));
        _github.IssuesCreated.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task WithdrawingTheFlightAnInvestigationWasFoldedIntoEndsItAndARepeatGetsALiveFlight()
    {
        await First();
        var row = _state.Flights().Single();
        // Folded twice over: TIA1 into TIA8, and TIA8 into TIA9, which is the one withdrawn.
        _state.PutFlight(row with { Code = "TIA9", Issue = 9, Branch = "flight/tia9", Worktree = Path.Combine(_root, "tia9") });
        _state.PutFlight(row with { Code = "TIA8", Issue = 8, Branch = "flight/tia8", State = FlightState.Landed, LandedAt = Landing, FoldedInto = "TIA9" });
        _state.PutFlight(row with { State = FlightState.Landed, LandedAt = Landing, FoldedInto = "TIA8" });

        await Withdraw("TIA9");

        _ledger.IsOver("tianwen", "TIA1", 1).ShouldBeTrue();
        var again = await Look(72);
        again.Issue.ShouldBe(1);
        _state.Flights().ShouldContain(f => f.Code == again.Investigation && f.State == FlightState.Flying);
    }

    [Fact]
    public void TheEndedMarkSurvivesAReloadAndAFileWithoutItStillLoads()
    {
        Directory.CreateDirectory(_root);
        var file = Path.Combine(_root, "failures.json");
        File.WriteAllText(file, """
            [{"repo":"tianwen","pr":71,"head":"aaa","where":"CI","run":1,"test":"T.A","message":"m","signature":"s","investigation":"TIA1","issue":1,"at":"2026-12-19T10:00:00+00:00"}]
            """);
        var ledger = new FailureLedger(file);
        ledger.InvestigationOf("tianwen", "s").ShouldNotBeNull().Ended.ShouldBeNull();

        ledger.End("tianwen", "TIA1", 1, Landing);
        ledger.Add(new FailureRecord("tianwen", 72, null, "bbb", FailureWhere.Ci, 2, "T.A", "m", "other", "TIA2", 2, Landing, Made: Landing.AddHours(-1)));

        var reloaded = new FailureLedger(file);
        reloaded.InvestigationOf("tianwen", "s").ShouldBeNull();
        var ended = reloaded.LastEndedOf("tianwen", "s").ShouldNotBeNull();
        (ended.Ended, ended.Fixed, ended.Made).ShouldBe((Landing, null, null));
        reloaded.InvestigationOf("tianwen", "other").ShouldNotBeNull().Made.ShouldBe(Landing.AddHours(-1));
    }

    [Fact]
    public async Task TheNodeTellsItsLedgerOfAWithdrawal()
    {
        await using var node = await NodeHarness.StartOnModelAsync(Ct);

        var ledger = node.App.Services.GetRequiredService<FailureLedger>();
        ledger.Add(new FailureRecord("tianwen", 71, null, "aaa", FailureWhere.Ci, 1, "T.A", "m", "s", "TIA1", 1, Landing));

        node.App.Services.GetRequiredService<FlightCommander>().Withdrawn.ShouldNotBeNull()("tianwen", "TIA1", 1);

        ledger.IsOver("tianwen", "TIA1", 1).ShouldBeTrue();
    }
}
