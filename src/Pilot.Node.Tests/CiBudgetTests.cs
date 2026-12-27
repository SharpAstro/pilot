using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// PIL795 part 2, PIL987: each flight counts its PR's CI from the Actions API; with no progress (<c>flight-ci-red-runs</c> runs in a row red with the
/// same failures), red for more than three hours, or a self-made trigger, the node stops pushing for it and rings the owner once, with the
/// reason and continue / land what is green / split. Runner-hours are counted and shown and stop nothing.
/// </summary>
public sealed class CiBudgetTests : ReviewTestsBase
{
    private static readonly DateTimeOffset Now = new(2026, 11, 6, 12, 0, 0, TimeSpan.Zero);

    private static CiRun CiOf(long id, double minutes, string? conclusion = "success", string name = "CI", DateTimeOffset? completed = null, string? path = null, string @event = "pull_request") =>
        GhAnswers.CiRun(id, minutes, conclusion, name, @event, started: Now.AddHours(-5), completedAt: conclusion is null ? null : completed ?? Now.AddHours(-1), path: path);

    private PrChecks Checks(TimeSpan? interval = null) => new(_state, _github, TimeProvider.System, _flights, _legs) { CiInterval = interval ?? TimeSpan.Zero };

    private CardRow[] CapCards() => [.. _state.Cards().Where(c => c.Kind == CiBudgets.CapKind)];

    // A flight with an open PR, its CI runs set on its branch as these hours of runner time (one run each hour).
    private async Task<FlightRow> Flying(string issue, params CiRun[] runs)
    {
        var (flight, _) = await Passed(issue);
        // The default is three red runs in a row (TheRedRunsSettingIsThreeUnlessSetAndTakesTwoToTwenty).
        _legs.Models = new RoleModels(new NodeSettings());
        _github.CiRuns[flight.Branch] = runs;
        return flight;
    }

    // Three red runs of one workflow, oldest id 1, each failing the same test: what the no-progress stop reads. Their logs are what the node reads for the failures.
    private void SameFailure(FlightRow flight, int runs = 3, string test = "Pilot.Node.Tests.ParserTests.Parses")
    {
        var set = new List<CiRun>();
        for (var i = 1; i <= runs; i++)
        {
            set.Add(CiOf(i, 5, "failure", completed: DateTimeOffset.UtcNow.AddMinutes(-60 + i)));
            _github.RunLogs[i] = Log(test);
        }
        _github.CiRuns[flight.Branch] = [.. set.OrderByDescending(r => r.Id)];
    }

    private static string Log(params string[] tests) => string.Join("\n", tests.Select(t => $"  Failed {t} [10 ms]\n  Error Message:\n   boom"));

    [Fact]
    public void CountingSumsRunnerMinutesRunsFailedAndCancelledRuns()
    {
        CiRun[] runs = [CiOf(1, 30, "success"), CiOf(2, 12.5, "failure"), CiOf(3, 4, "cancelled"), CiOf(4, 3, "timed_out"), CiOf(5, 6, null)];

        var ci = CiBudgets.Count(runs, null, Now);

        ci.RunnerMinutes.ShouldBe(55.5);
        (ci.Runs, ci.Failed, ci.Cancelled).ShouldBe((5, 2, 1));
        ci.CountedAt.ShouldBe(Now);
    }

    [Fact]
    public void ANoModelRunCountsAsSpendAndARunButNeitherAsFailedNorAsRed()
    {
        CiRun[] runs = [CiOf(1, 30, "success"), CiOf(2, 10, "failure", "review"), CiOf(3, 5, "failure", "review", Now.AddHours(-2))];
        IReadOnlySet<long> noModel = new HashSet<long> { 2, 3 };

        var ci = CiBudgets.Count(runs, null, Now, noModel);

        (ci.Runs, ci.Failed, ci.RunnerMinutes, ci.RedSince).ShouldBe((3, 0, 45, null));
        CiBudgets.Count(runs, null, Now).Failed.ShouldBe(2, "with no set every caller is as before");
    }

    [Fact]
    public void ARealFailureAfterANoModelOneIsRedFromTheRealOne()
    {
        var real = Now.AddHours(-1);
        CiRun[] runs = [CiOf(3, 1, "failure", "review", real), CiOf(2, 1, "failure", "review", Now.AddHours(-3)), CiOf(1, 1, "success", "review", Now.AddHours(-6))];

        CiBudgets.RedSince(runs, new HashSet<long> { 2 }).ShouldBe(real);
        CiBudgets.RedSince(runs, new HashSet<long> { 2, 3 }).ShouldBeNull();
    }

    [Fact]
    public void AWorkflowsRedStreakIsItsFailedRunsNewestFirstBackToItsLastGreenAndEmptyWhileGreen()
    {
        CiRun[] runs =
        [
            CiOf(6, 1, null, "review"),
            CiOf(5, 1, "failure", "review", Now.AddHours(-1)),
            CiOf(4, 1, "cancelled", "review", Now.AddHours(-2)),
            CiOf(3, 1, "timed_out", "review", Now.AddHours(-3)),
            CiOf(2, 1, "success", "review", Now.AddHours(-4)),
            CiOf(1, 1, "failure", "review", Now.AddHours(-5)),
        ];

        // A run still going and a cancelled one are neither red nor green; the red clock counts from the streak's oldest.
        CiBudgets.RedStreak(runs).Select(r => r.Id).ShouldBe([5L, 3L]);
        CiBudgets.RedSince(runs).ShouldBe(Now.AddHours(-3));
        CiBudgets.RedStreak([.. runs, CiOf(7, 1, "success", "review", Now)]).ShouldBeEmpty();
    }

    [Fact]
    public void CountingKeepsWhatTheNodeDecidedAndOnlyReplacesTheNumbers()
    {
        var before = new FlightCi { Extra = 2, CappedWhy = "past it", Answer = Verbs.CiSplit, RunnerMinutes = 1 };

        var ci = CiBudgets.Count([CiOf(1, 90)], before, Now);

        (ci.Extra, ci.CappedWhy, ci.Answer, ci.RunnerMinutes).ShouldBe((2, "past it", Verbs.CiSplit, 90));
    }

    [Fact]
    public void ACiThatIsRedIsRedSinceItsFirstFailureOfTheUnbrokenStreakAndGreenOrCancelledRunsClearOrSkipIt()
    {
        var first = Now.AddHours(-5);
        // Newest first as GitHub lists them; the cancelled run between two failures neither breaks nor extends the streak.
        CiBudgets.RedSince([CiOf(4, 1, "failure", completed: Now.AddHours(-1)), CiOf(3, 1, "cancelled", completed: Now.AddHours(-2)), CiOf(2, 1, "failure", completed: first), CiOf(1, 1, "success", completed: Now.AddHours(-9))])
            .ShouldBe(first);
        // Green since: not red.
        CiBudgets.RedSince([CiOf(2, 1, "success", completed: Now.AddHours(-1)), CiOf(1, 1, "failure", completed: first)]).ShouldBeNull();
        // Another workflow's green does not clear this one's red.
        CiBudgets.RedSince([CiOf(2, 1, "success", "Labeler", Now.AddHours(-1)), CiOf(1, 1, "failure", "CI", first)]).ShouldBe(first);
        // A run still going has no verdict yet.
        CiBudgets.RedSince([CiOf(2, 1, null), CiOf(1, 1, "success")]).ShouldBeNull();
    }

    [Fact]
    public void WhyIsNullWhileTheCiIsGreenHoweverHeavyAndNamesTheRedHoursPastTheBound()
    {
        // 40 runner-hours of green runs: the numbers say so and stop nothing.
        var heavy = CiBudgets.Count([CiOf(1, 40 * 60)], null, Now);
        CiBudgets.Why(heavy, Now).ShouldBeNull();
        CiBudgets.Numbers(heavy).ShouldContain("40.0 runner-hours");

        var red = CiBudgets.Count([CiOf(1, 10, "failure", completed: Now.AddHours(-3.5))], null, Now);
        CiBudgets.Why(red, Now).ShouldNotBeNull().ShouldContain("red for 3.5 hours");
        // A continue counts the red from then.
        CiBudgets.Why(red with { RedAcknowledgedAt = Now.AddHours(-1) }, Now).ShouldBeNull();
        CiBudgets.Why(CiBudgets.Count([CiOf(1, 10, "failure", completed: Now.AddHours(-2.9))], null, Now), Now).ShouldBeNull();
    }

    [Fact]
    public void JobMinutesSumsEveryJobOfEveryAttemptAndCountsARunningOneToNowAndASkippedOneNever()
    {
        const string jobs = """
            {"total_count":4,"jobs":[
              {"started_at":"2026-11-06T10:00:00Z","completed_at":"2026-11-06T10:20:00Z","conclusion":"failure"},
              {"started_at":"2026-11-06T10:30:00Z","completed_at":"2026-11-06T10:40:30Z","conclusion":"success"},
              {"started_at":"2026-11-06T11:50:00Z","completed_at":null,"conclusion":null},
              {"started_at":"2026-11-06T10:00:00Z","completed_at":"2026-11-06T10:00:00Z","conclusion":"skipped"}]}
            """;

        GhCli.JobMinutes(jobs, Now).ShouldBe(20 + 10.5 + 10);
        GhCli.JobMinutes("not json", Now).ShouldBe(0);
        GhCli.JobMinutes("{}", Now).ShouldBe(0);
    }

    [Fact]
    public void TheRedRunsSettingIsThreeUnlessSetAndTakesTwoToTwenty()
    {
        new RoleModels(new NodeSettings()).FlightCiRedRuns.ShouldBe(3);
        NodeSettings.DefaultFlightCiRedRuns.ShouldBe(3);

        var set = NodeSettings.With(new NodeSettings(), NodeSettings.FlightCiRedRunsKey, ["5"]).Settings.ShouldNotBeNull();
        set.FlightCiRedRuns.ShouldBe(5);
        new RoleModels(set).FlightCiRedRuns.ShouldBe(5);
        set.Get(NodeSettings.FlightCiRedRunsKey).ShouldBe(["5"]);

        NodeSettings.With(set, NodeSettings.FlightCiRedRunsKey, ["default"]).Settings.ShouldNotBeNull().FlightCiRedRuns.ShouldBeNull();
        foreach (var bad in new[] { "1", "21", "x", "2.5" })
        {
            NodeSettings.With(new NodeSettings(), NodeSettings.FlightCiRedRunsKey, [bad]).Error.ShouldBe("flight-ci-red-runs takes a number of runs, 2 to 20");
        }
        NodeSettings.With(new NodeSettings(), NodeSettings.FlightCiRedRunsKey, ["2"]).Error.ShouldBeNull();
        NodeSettings.With(new NodeSettings(), NodeSettings.FlightCiRedRunsKey, ["20"]).Error.ShouldBeNull();
    }

    [Fact]
    public void TheOldBudgetSettingIsRefusedNamingTheNewOneAndASavedFileHoldingItStillLoads()
    {
        var refused = NodeSettings.With(new NodeSettings(), NodeSettings.RetiredFlightCiBudgetKey, ["8"]);
        refused.Settings.ShouldBeNull();
        refused.Error.ShouldNotBeNull().ShouldContain("flight-ci-red-runs");
        NodeSettings.Keys.ShouldNotContain(NodeSettings.RetiredFlightCiBudgetKey);

        var file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, """{"flight-ci-budget": 8, "flight-ci-red-runs": 4}""");
            NodeSettings.Read(file).FlightCiRedRuns.ShouldBe(4);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ManyGreenButHeavyRunsNeitherStopTheFlightNorRaiseACardAndTheHoursAreShown()
    {
        var flight = await Flying("60", CiOf(1, 20 * 60), CiOf(2, 20 * 60), CiOf(3, 30, "failure"));

        await Checks().LookAtCiAsync(Ct);

        var ci = F(flight.Code).Ci.ShouldNotBeNull();
        (ci.RunnerMinutes, ci.Runs, ci.Failed).ShouldBe((2430, 3, 1));
        ci.RunnerHours.ShouldBeGreaterThan(40);
        ci.CappedWhy.ShouldBeNull();
        CapCards().ShouldBeEmpty();
        await _legs.PushAsync(F(flight.Code), Ct);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ThreeRedRunsWithTheSameFailingTestStopThePushWithTheFailuresAndOneForYouCardOffersTheThreeAnswersOnce()
    {
        var flight = await Flying("61");
        SameFailure(flight);
        var checks = Checks();

        await checks.LookAtCiAsync(Ct);
        await checks.LookAtCiAsync(Ct);
        await checks.LookAtCiAsync(Ct);

        var capped = F(flight.Code).Ci.ShouldNotBeNull();
        capped.CappedWhy.ShouldNotBeNull().ShouldContain("Pilot.Node.Tests.ParserTests.Parses");
        var card = CapCards().ShouldHaveSingleItem();
        card.Kind.ShouldBe(CiBudgets.CapKind);
        card.Bin.ShouldBe(CardBin.ForYou);
        card.Title.ShouldContain("3 runs, 3 failed");
        card.Detail.ShouldNotBeNull().ShouldContain("Pilot.Node.Tests.ParserTests.Parses");
        card.Detail.ShouldNotBeNull().ShouldContain("run 1, 2, 3");
        card.Detail.ShouldNotBeNull().ShouldContain("does not lift the stop");
        card.Detail.ShouldNotBeNull().ShouldNotContain("runner-hour");
        card.Detail.ShouldNotBeNull().ShouldContain($"mcp__pilot__flight_ci-budget {flight.Code} continue");
        card.Choices.Select(c => (c.Label, c.Verb, c.Args.Single())).ShouldBe(
        [
            ("Let it go on", Verbs.CiBudget, Verbs.CiContinue),
            ("Land the green legs", Verbs.CiBudget, Verbs.CiLandGreen),
            ("Break it up", Verbs.CiBudget, Verbs.CiSplit),
        ]);

        var ex = await Should.ThrowAsync<FlightException>(() => _legs.PushAsync(F(flight.Code), Ct));
        ex.Message.ShouldContain("is not pushed");
        ex.Message.ShouldContain("Pilot.Node.Tests.ParserTests.Parses");
        ex.Message.ShouldNotContain("runner-hour");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task RunsWhoseFailuresDifferBecauseAnEarlierOneWasFixedDoNotStopTheFlight()
    {
        var flight = await Flying("62");
        SameFailure(flight);
        // The newest run fixed A and still fails B: the oldest's failures (A, B) are not all in it.
        _github.RunLogs[1] = Log("Ns.T.A", "Ns.T.B");
        _github.RunLogs[2] = Log("Ns.T.A", "Ns.T.B");
        _github.RunLogs[3] = Log("Ns.T.B");

        await Checks().LookAtCiAsync(Ct);

        F(flight.Code).Ci.ShouldNotBeNull().CappedWhy.ShouldBeNull();
        CapCards().ShouldBeEmpty();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task TheFailuresOfARunAreReadOnceEvenWhenTheFlightIsCountedAgainAndNotAtAllWithFewerRedRunsThanTheSetting()
    {
        var flight = await Flying("72");
        SameFailure(flight, runs: 2);
        var checks = Checks();
        var reads = _github.RunLogReads;

        await checks.LookAtCiAsync(Ct);
        // Two red runs of three: the no-model check may read a log, the no-progress one reads none.
        var afterFew = _github.RunLogReads;

        SameFailure(flight, runs: 3);
        await checks.LookAtCiAsync(Ct);
        var afterThree = _github.RunLogReads;
        await checks.LookAtCiAsync(Ct);
        await checks.LookAtCiAsync(Ct);

        _github.RunLogReads.ShouldBe(afterThree, "each red run's failures are kept: a further count asks gh for no log");
        (afterThree - afterFew).ShouldBeLessThanOrEqualTo(6);
        afterFew.ShouldBeLessThanOrEqualTo(reads + 2);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ARunWhoseLogCouldNotBeReadHasNoKnownFailuresNeverCountsTowardTheNAndIsAskedAgainAtTheNextCount()
    {
        var flight = await Flying("73");
        SameFailure(flight);
        _github.RunLogs.TryRemove(2, out _);
        var checks = Checks();

        await checks.LookAtCiAsync(Ct);
        F(flight.Code).Ci.ShouldNotBeNull().CappedWhy.ShouldBeNull("two runs with known failures are fewer than three");

        _github.RunLogs[2] = Log("Pilot.Node.Tests.ParserTests.Parses");
        await checks.LookAtCiAsync(Ct);
        F(flight.Code).Ci.ShouldNotBeNull().CappedWhy.ShouldNotBeNull();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ContinueLiftsTheStopAndTheStreakCountsAfreshFromThenSoItStopsAgainOnlyAfterNMoreRedRuns()
    {
        var flight = await Flying("74");
        SameFailure(flight);
        var checks = Checks();
        await checks.LookAtCiAsync(Ct);
        CapCards().ShouldHaveSingleItem().State.ShouldBe(CardState.Open);

        var answered = await Run(Verbs.CiBudget, Verbs.FlightTarget(flight.Code), "controller", Verbs.CiContinue);

        answered.Error.ShouldBeNull();
        answered.Made.ShouldNotBeNull().ShouldContain("count afresh");
        var lifted = F(flight.Code).Ci.ShouldNotBeNull();
        (lifted.CappedWhy, lifted.Extra).ShouldBe((null, 1));
        CapCards().ShouldHaveSingleItem().State.ShouldBe(CardState.Closed);
        await checks.LookAtCiAsync(Ct);
        F(flight.Code).Ci.ShouldNotBeNull().CappedWhy.ShouldBeNull("the old runs finished before the continue and are not counted");
        await _legs.PushAsync(F(flight.Code), Ct);

        // Three more red runs after the continue, with the same failure: stopped again, with a card of its own.
        var later = DateTimeOffset.UtcNow.AddMinutes(1);
        _github.CiRuns[flight.Branch] =
        [
            CiOf(6, 5, "failure", completed: later.AddMinutes(3)), CiOf(5, 5, "failure", completed: later.AddMinutes(2)), CiOf(4, 5, "failure", completed: later.AddMinutes(1)),
            .. _github.CiRuns[flight.Branch],
        ];
        foreach (var id in new long[] { 4, 5, 6 })
        {
            _github.RunLogs[id] = Log("Pilot.Node.Tests.ParserTests.Parses");
        }
        await checks.LookAtCiAsync(Ct);
        F(flight.Code).Ci.ShouldNotBeNull().CappedWhy.ShouldNotBeNull();
        CapCards().Count(c => c.State == CardState.Open).ShouldBe(1);
        await Should.ThrowAsync<FlightException>(() => _legs.PushAsync(F(flight.Code), Ct));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task LandWhatIsGreenAndSplitAreRecordedForTheControllerAndTheStopStays()
    {
        var flight = await Flying("63");
        SameFailure(flight);
        await Checks().LookAtCiAsync(Ct);

        (await Run(Verbs.CiBudget, Verbs.FlightTarget(flight.Code), "controller", Verbs.CiLandGreen)).Error.ShouldBeNull();

        F(flight.Code).Ci.ShouldNotBeNull().Answer.ShouldBe(Verbs.CiLandGreen);
        F(flight.Code).Ci.ShouldNotBeNull().CappedWhy.ShouldNotBeNull();
        CapCards().ShouldHaveSingleItem().State.ShouldBe(CardState.Closed);
        _state.Cards().ShouldContain(c => c.Kind == CiBudgets.AnsweredKind && c.Title.Contains("land what is green"));
        await Should.ThrowAsync<FlightException>(() => _legs.PushAsync(F(flight.Code), Ct));
        // Looked at again, the same cap raises no second card.
        await Checks().LookAtCiAsync(Ct);
        CapCards().ShouldHaveSingleItem();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task OnlyThePersonAnswersAndOnlyAStoppedFlightWithARealAnswer()
    {
        var flight = await Flying("64", CiOf(1, 60));
        var target = Verbs.FlightTarget(flight.Code);

        (await Run(Verbs.CiBudget, target, "controller", Verbs.CiContinue)).Error.ShouldNotBeNull().ShouldContain("not capped");

        SameFailure(flight);
        await Checks().LookAtCiAsync(Ct);

        (await Run(Verbs.CiBudget, target, Reviewer(flight.Code), Verbs.CiContinue)).Error.ShouldNotBeNull().ShouldContain("only the person");
        (await Run(Verbs.CiBudget, target, "node", Verbs.CiContinue)).Error.ShouldNotBeNull().ShouldContain("only the person");
        (await Run(Verbs.CiBudget, target, "controller", "later")).Error.ShouldNotBeNull().ShouldContain("takes continue");
        F(flight.Code).Ci.ShouldNotBeNull().CappedWhy.ShouldNotBeNull();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ACiRedForMoreThanThreeHoursStillStopsTheFlightWithFewerRedRunsThanTheSetting()
    {
        // Opened but not reviewed: a passed review's ready card is a wait on the owner (PIL1023) and would hold the red clock.
        var flight = await NewFlight("65", "parser");
        await Fly(flight, "parser");
        await Run(Verbs.OpenPr, Verbs.FlightTarget(flight.Code), "controller");
        flight = F(flight.Code);
        _github.CiRuns[flight.Branch] = [CiOf(1, 20, "failure", completed: DateTimeOffset.UtcNow.AddHours(-3.5))];

        await Checks().LookAtCiAsync(Ct);

        var ci = F(flight.Code).Ci.ShouldNotBeNull();
        ci.RedSince.ShouldNotBeNull();
        ci.CappedWhy.ShouldNotBeNull().ShouldContain("red for 3.5 hours");
        CapCards().ShouldHaveSingleItem().Title.ShouldContain("red since");
        await Should.ThrowAsync<FlightException>(() => _legs.PushAsync(F(flight.Code), Ct));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AFlightAPreviousVersionStoppedForRunnerHoursAloneHasItsStopAndCardLiftedAtTheNextCount()
    {
        var flight = await Flying("66", CiOf(1, 30 * 60));
        var capped = new FlightCi { CappedWhy = "its PR's CI has used 30.0 runner-hours, past the budget of 8", CappedAt = DateTimeOffset.UtcNow.AddHours(-1), Extra = 1 };
        _state.UpdateFlight(flight.Code, f => f with { Ci = capped });
        _state.RaiseCard(CardBin.ForYou, CiBudgets.CapKind, Verbs.FlightTarget(flight.Code), "stopped", "old words");

        await Checks().LookAtCiAsync(Ct);

        F(flight.Code).Ci.ShouldNotBeNull().CappedWhy.ShouldBeNull();
        CapCards().ShouldHaveSingleItem().State.ShouldBe(CardState.Closed);
        await _legs.PushAsync(F(flight.Code), Ct);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task TheRunsAreReadOnceAnIntervalNotAtEveryLookAndAReadThatFailsLeavesTheFlightAsItWas()
    {
        var flight = await Flying("67", CiOf(1, 60));
        var checks = Checks(TimeSpan.FromMinutes(2));
        var reads = _github.CiReads;

        await checks.LookAtCiAsync(Ct);
        await checks.LookAtCiAsync(Ct);

        (_github.CiReads - reads).ShouldBe(1);

        _github.CiRunsFail = "gh: offline";
        var failing = Checks();
        await failing.LookAtCiAsync(Ct);
        F(flight.Code).Ci.ShouldNotBeNull().RunnerMinutes.ShouldBe(60);
    }

    [Fact]
    public void TheRedClockDoesNotRunWhileTheFlightWaitsOnAPersonAndRestartsWhenTheWaitEnds()
    {
        var red = CiBudgets.Count([CiOf(1, 10, "failure", completed: Now.AddHours(-30))], null, Now);
        CiBudgets.Why(red, Now).ShouldNotBeNull();

        // Waiting now: no red reason however long it has been red.
        CiBudgets.Why(red, Now, new CiBudgets.PersonWait(true, null)).ShouldBeNull();

        // The wait ended 2 hours ago: the clock counts from then.
        CiBudgets.Why(red, Now, new CiBudgets.PersonWait(false, Now.AddHours(-2))).ShouldBeNull();
        CiBudgets.Why(red, Now, new CiBudgets.PersonWait(false, Now.AddHours(-3.5))).ShouldNotBeNull().ShouldContain("red for 3.5 hours");

        // Runner-hours stop nothing, waiting or not.
        var spent = CiBudgets.Count([CiOf(1, 50 * 60)], null, Now);
        CiBudgets.Why(spent, Now, new CiBudgets.PersonWait(true, null)).ShouldBeNull();
    }

    private static CardRow Card(CardBin bin, string kind, string subject, CardState state = CardState.Open, DateTimeOffset? closed = null) =>
        new() { Id = "x", Bin = bin, Kind = kind, Subject = subject, Title = "t", At = Now, State = state, ClosedAt = closed };

    [Fact]
    public void AnOpenForYouOrRingCardOnTheFlightOrItsLegsIsAWaitButNeitherTheCapCardNorTheChecksCardNorAHandledOneNorAnotherFlights()
    {
        var flight = Verbs.FlightTarget("PIL9");
        CiBudgets.WaitOnPerson([Card(CardBin.ForYou, "review-loop", flight)], "PIL9", null).Waiting.ShouldBeTrue();
        CiBudgets.WaitOnPerson([Card(CardBin.Ring, "x", Verbs.LegTarget("PIL9", "a"))], "PIL9", null).Waiting.ShouldBeTrue();
        CiBudgets.WaitOnPerson(
            [Card(CardBin.ForYou, CiBudgets.CapKind, flight), Card(CardBin.ForYou, CiBudgets.AnsweredKind, flight), Card(CardBin.Ring, CiBudgets.ChecksFailedKind, flight),
             Card(CardBin.Handled, "x", flight), Card(CardBin.ForYou, "x", Verbs.FlightTarget("PIL90"))], "PIL9", null).Waiting.ShouldBeFalse();

        var ended = CiBudgets.WaitOnPerson([Card(CardBin.ForYou, "x", flight, CardState.Closed, Now.AddHours(-1)), Card(CardBin.ForYou, "y", flight, CardState.Closed, Now.AddHours(-5))], "PIL9", Now.AddHours(-3));
        (ended.Waiting, ended.LastEnded).ShouldBe((false, Now.AddHours(-1)));
    }

    private static FlightRow Queueing(string? queued, DateTimeOffset? admitted = null) => new()
    {
        Code = "PIL9", Repo = "pilot", RepoPath = "/r", Branch = "flight/PIL9", Title = "t", Issue = 9, Worktree = "/w", Base = "main",
        State = FlightState.Flying, CreatedAt = Now.AddDays(-2), Queued = queued, AdmittedAt = admitted,
    };

    [Fact]
    public void TheRedClockStopsWhileTheFlightIsQueuedAndCountsAgainFromItsAdmission()
    {
        // The issue's scenario: red at T, queued for the repo until T+4h, admitted at T+4h; the clock then counts again from the admission.
        var t = Now;
        var red = CiBudgets.Count([CiOf(1, 10, "failure", completed: t)], null, t);
        var queuedWhy = "waiting for the repo: held by PIL1";

        var during = CiBudgets.WaitInQueue(Queueing(queuedWhy), [], red.RedSince);
        during.Waiting.ShouldBeTrue();
        CiBudgets.Why(red, t.AddHours(3.5), during).ShouldBeNull();

        var admittedAt = t.AddHours(4);
        var after = CiBudgets.WaitInQueue(Queueing(null, admittedAt), [], red.RedSince);
        (after.Waiting, after.LastEnded).ShouldBe((false, admittedAt));
        CiBudgets.Why(red, admittedAt, after).ShouldBeNull("no cap at the moment it was admitted");
        CiBudgets.Why(red, admittedAt.AddHours(2.9), after).ShouldBeNull();
        CiBudgets.Why(red, t.AddHours(7.1), after).ShouldNotBeNull().ShouldContain("red for 3.1 hours");
    }

    [Fact]
    public void RunnerHoursStopNoQueuedFlightAndALegFlyingEndsTheQueueWait()
    {
        var spent = CiBudgets.Count([CiOf(1, 50 * 60)], null, Now);
        var wait = CiBudgets.WaitInQueue(Queueing("waiting for an Opus slot"), [], spent.RedSince);
        CiBudgets.Why(spent, Now, wait).ShouldBeNull();

        var flying = new LegRow { Flight = "PIL9", Name = "a", Order = 1, Goal = "g", DoneWhen = "d", State = LegState.Flying };
        CiBudgets.WaitInQueue(Queueing("waiting for an Opus slot"), [flying], null).Waiting.ShouldBeFalse();
    }

    [Fact]
    public void AnAdmissionBeforeTheRedStreakIsNotAnEndAndCombiningTakesTheLaterEnd()
    {
        CiBudgets.WaitInQueue(Queueing(null, Now.AddHours(-9)), [], Now.AddHours(-5)).LastEnded.ShouldBeNull();
        var combined = CiBudgets.Combine(new CiBudgets.PersonWait(false, Now.AddHours(-2)), new CiBudgets.PersonWait(true, Now.AddHours(-1)));
        (combined.Waiting, combined.LastEnded).ShouldBe((true, Now.AddHours(-1)));
        CiBudgets.Combine(default, default).ShouldBe(default);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AQueuedFlightIsNotCappedForRedAndIsOnlyOnceItHasBeenRedForTheBoundSinceAdmission()
    {
        var flight = await NewFlight("71", "parser");
        await Fly(flight, "parser");
        await Run(Verbs.OpenPr, Verbs.FlightTarget(flight.Code), "controller");
        flight = F(flight.Code);
        var clock = DateTimeOffset.UtcNow;
        _github.CiRuns[flight.Branch] = [CiOf(1, 20, "failure", completed: clock.AddHours(-30))];
        _state.UpdateFlight(flight.Code, f => f with { Queued = "waiting for the repo: held by PIL1" });

        await Checks().LookAtCiAsync(Ct);
        F(flight.Code).Ci.ShouldNotBeNull().CappedWhy.ShouldBeNull();

        _state.UpdateFlight(flight.Code, f => f with { Queued = null, AdmittedAt = clock.AddHours(-1) });
        await Checks().LookAtCiAsync(Ct);
        F(flight.Code).Ci.ShouldNotBeNull().CappedWhy.ShouldBeNull("admitted an hour ago: the clock counts from then");

        _state.UpdateFlight(flight.Code, f => f with { AdmittedAt = clock.AddHours(-4) });
        await Checks().LookAtCiAsync(Ct);
        F(flight.Code).Ci.ShouldNotBeNull().CappedWhy.ShouldNotBeNull();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ARedCiDoesNotCapAFlightWhileAReviewLoopCardIsOpenAndCountsFromItsCloseAfter()
    {
        var flight = await NewFlight("68", "parser");
        await Fly(flight, "parser");
        await Run(Verbs.OpenPr, Verbs.FlightTarget(flight.Code), "controller");
        flight = F(flight.Code);
        _github.CiRuns[flight.Branch] = [CiOf(1, 20, "failure", completed: DateTimeOffset.UtcNow.AddHours(-30))];
        var card = _state.RaiseCard(CardBin.ForYou, "review-loop", Verbs.FlightTarget(flight.Code), "review loop held", "waiting");

        await Checks().LookAtCiAsync(Ct);

        F(flight.Code).Ci.ShouldNotBeNull().CappedWhy.ShouldBeNull();
        CapCards().ShouldBeEmpty();

        _state.CloseCard(card.Id, "answered", "controller");
        await Checks().LookAtCiAsync(Ct);

        // Just closed: the clock restarted, so no cap yet.
        F(flight.Code).Ci.ShouldNotBeNull().CappedWhy.ShouldBeNull();
        CapCards().ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Slow")]
    public async Task ACapAlreadySetStaysWhenACardForThePersonOpensLater(bool dismissed)
    {
        var flight = await NewFlight(dismissed ? "69" : "70", "parser");
        await Fly(flight, "parser");
        await Run(Verbs.OpenPr, Verbs.FlightTarget(flight.Code), "controller");
        flight = F(flight.Code);
        _github.CiRuns[flight.Branch] = [CiOf(1, 20, "failure", completed: DateTimeOffset.UtcNow.AddHours(-30))];
        await Checks().LookAtCiAsync(Ct);
        F(flight.Code).Ci.ShouldNotBeNull().CappedWhy.ShouldNotBeNull();
        if (dismissed)
        {
            _state.CloseCard(CapCards().ShouldHaveSingleItem().Id, "dismissed", "controller");
        }

        _state.RaiseCard(CardBin.ForYou, "review-loop", Verbs.FlightTarget(flight.Code), "review loop held", "waiting");
        await Checks().LookAtCiAsync(Ct);

        F(flight.Code).Ci.ShouldNotBeNull().CappedWhy.ShouldNotBeNull();
        CapCards().Single().State.ShouldBe(dismissed ? CardState.Closed : CardState.Open);
    }

    // A git that holds files by "ref:path" and knows the refs named in Refs, as git show and rev-parse answer for them.
    private sealed class FilesGit(Dictionary<string, string> files, params string[] refs) : IGit
    {
        public Task<GitRun> RunAsync(IReadOnlyList<string> args, string cwd, CancellationToken cancellationToken) => Task.FromResult(args switch
        {
            ["show", var at] when files.TryGetValue(at, out var text) => new GitRun(0, text, ""),
            ["rev-parse", .., var reference] when refs.Any(r => reference.StartsWith(r + "^", StringComparison.Ordinal)) => new GitRun(0, "sha", ""),
            _ => new GitRun(128, "", "fatal: not found"),
        });
    }

    private const string Soak = ".github/workflows/soak.yml";

    private async Task<FlightRow> WithSoakRun(string issue, string? baseText)
    {
        var flight = await Flying(issue);
        _github.CiRuns[flight.Branch] = [CiOf(1, 5, "success", "Soak", path: Soak, @event: "pull_request")];
        var files = new Dictionary<string, string> { [$"{flight.Branch}:{Soak}"] = "on:\n  pull_request:\njobs:\n  a: {}\n" };
        if (baseText is not null)
        {
            files[$"origin/{flight.Base}:{Soak}"] = baseText;
        }
        _soakGit = new FilesGit(files, flight.Branch, $"origin/{flight.Base}", flight.Base);
        return flight;
    }

    private IGit? _soakGit;

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ARunFromAWorkflowTheFlightsOwnDiffMadeTriggerStopsItAndOneCardNamesTheFile()
    {
        var flight = await WithSoakRun("75", "on:\n  workflow_dispatch:\n");
        var checks = Checks();
        checks.Git = _soakGit;

        await checks.LookAtCiAsync(Ct);

        F(flight.Code).Ci.ShouldNotBeNull().CappedWhy.ShouldNotBeNull().ShouldContain(Soak);
        CapCards().ShouldHaveSingleItem().Detail.ShouldNotBeNull().ShouldContain(Soak);
        await Should.ThrowAsync<FlightException>(() => _legs.PushAsync(F(flight.Code), Ct));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ContinueOnASelfMadeTriggerAllowsItsFileSoTheNextPushesRunsDoNotStopItAgainButAnotherFileDoes()
    {
        var flight = await WithSoakRun("77", "on:\n  workflow_dispatch:\n");
        var checks = Checks();
        checks.Git = _soakGit;
        await checks.LookAtCiAsync(Ct);
        F(flight.Code).Ci.ShouldNotBeNull().TriggersStopped.ShouldBe([Soak]);

        (await Run(Verbs.CiBudget, Verbs.FlightTarget(flight.Code), "controller", Verbs.CiContinue)).Error.ShouldBeNull();
        var allowed = F(flight.Code).Ci.ShouldNotBeNull();
        (allowed.CappedWhy, allowed.TriggersStopped).ShouldBe((null, null));
        allowed.TriggersAllowed.ShouldBe([Soak]);
        await _legs.PushAsync(F(flight.Code), Ct);

        // The push started the workflow again, after the answer: its file is allowed, so the flight goes on.
        var later = DateTimeOffset.UtcNow.AddMinutes(5);
        _github.CiRuns[flight.Branch] = [CiOf(2, 5, "success", "Soak", completed: later, path: Soak, @event: "pull_request"), .. _github.CiRuns[flight.Branch]];
        await checks.LookAtCiAsync(Ct);
        F(flight.Code).Ci.ShouldNotBeNull().CappedWhy.ShouldBeNull("the owner allowed soak.yml's trigger");
        CapCards().Count(c => c.State == CardState.Open).ShouldBe(0);
        await _legs.PushAsync(F(flight.Code), Ct);

        // A second workflow the diff makes trigger on its own pushes was not allowed: it stops the flight.
        const string Nightly = ".github/workflows/nightly.yml";
        var files = new Dictionary<string, string>
        {
            [$"{flight.Branch}:{Soak}"] = "on:\n  pull_request:\njobs:\n  a: {}\n",
            [$"origin/{flight.Base}:{Soak}"] = "on:\n  workflow_dispatch:\n",
            [$"{flight.Branch}:{Nightly}"] = "on:\n  pull_request:\njobs:\n  a: {}\n",
        };
        checks.Git = new FilesGit(files, flight.Branch, $"origin/{flight.Base}", flight.Base);
        _github.CiRuns[flight.Branch] = [CiOf(3, 5, "success", "Nightly", completed: later.AddMinutes(1), path: Nightly, @event: "pull_request"), .. _github.CiRuns[flight.Branch]];
        await checks.LookAtCiAsync(Ct);
        var stopped = F(flight.Code).Ci.ShouldNotBeNull();
        stopped.CappedWhy.ShouldNotBeNull().ShouldContain(Nightly);
        stopped.TriggersStopped.ShouldBe([Nightly]);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task TheSameWorkflowTriggeringAtTheBaseTooDoesNotStopIt()
    {
        var flight = await WithSoakRun("76", "on:\n  pull_request:\n");
        var checks = Checks();
        checks.Git = _soakGit;

        await checks.LookAtCiAsync(Ct);

        F(flight.Code).Ci.ShouldNotBeNull().CappedWhy.ShouldBeNull();
        CapCards().ShouldBeEmpty();
    }

    // The first log read of the count runs this once: what another writer does while the node waits on GitHub (pilot #2215).
    private void WhileCounting(Func<Task> act) =>
        _github.OnRunFailedLog = async _ =>
        {
            _github.OnRunFailedLog = null;
            await act();
        };

    // A flight with an open PR and no review, and a review started for real while the count waits.
    private async Task<FlightRow> OpenNoReview(string issue)
    {
        var flight = await NewFlight(issue, "parser");
        await Fly(flight, "parser");
        (await Run(Verbs.OpenPr, Verbs.FlightTarget(flight.Code), "controller")).Error.ShouldBeNull();
        PrHeadAsPushed(flight);
        _state.UpdateFlight(flight.Code, f => f with { Review = null });
        _legs.Models = new RoleModels(new NodeSettings());
        return F(flight.Code);
    }

    private async Task StartReviewNow(string code)
    {
        (await Run(Verbs.StartReview, Verbs.FlightTarget(code), "controller")).Error.ShouldBeNull();
        await Started(_legs, code);
    }

    private async Task TheReviewStartedMeanwhileIsStillThereAndItsPassIsAccepted(string code)
    {
        var review = F(code).Review.ShouldNotBeNull();
        review.State.ShouldBe(ReviewState.Reviewing);
        review.ReviewerJob.ShouldNotBeNull();
        var pass = new CommandRequest { Verb = Verbs.Review, Target = Verbs.FlightTarget(code), Args = ["pass", "fine"], Who = review.Reviewer };
        Standing.Of(pass, _state, "du1-watchtower").Refusal(pass, _state).ShouldBeNull();
        (await Run(Verbs.Review, Verbs.FlightTarget(code), review.Reviewer, "pass", "fine")).Error.ShouldBeNull();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AReviewStartedWhileTheCiIsCountedIsNotWipedAndItsPassIsAccepted()
    {
        var flight = await OpenNoReview("80");
        _github.CiRuns[flight.Branch] = [CiOf(1, 5, "failure", completed: DateTimeOffset.UtcNow.AddMinutes(-5))];
        WhileCounting(() => StartReviewNow(flight.Code));

        await Checks().LookAtCiAsync(Ct);

        F(flight.Code).Ci.ShouldNotBeNull().Runs.ShouldBe(1);
        await TheReviewStartedMeanwhileIsStillThereAndItsPassIsAccepted(flight.Code);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AReviewStartedWhileTheCountSetsANewCapIsNotWipedAndTheCapAndItsOneCardAreSet()
    {
        var flight = await OpenNoReview("81");
        SameFailure(flight);
        WhileCounting(() => StartReviewNow(flight.Code));

        await Checks().LookAtCiAsync(Ct);

        var ci = F(flight.Code).Ci.ShouldNotBeNull();
        ci.Runs.ShouldBe(3);
        ci.CappedWhy.ShouldNotBeNull();
        CapCards().ShouldHaveSingleItem().State.ShouldBe(CardState.Open);
        await TheReviewStartedMeanwhileIsStillThereAndItsPassIsAccepted(flight.Code);
    }

    // A flight already capped, whose next count (by a fresh PrChecks, so it reads the logs again) sees one more run, a green one of another workflow.
    private async Task<FlightRow> CappedWithANewRun(string issue)
    {
        var flight = await Flying(issue);
        SameFailure(flight);
        await Checks().LookAtCiAsync(Ct);
        F(flight.Code).Ci.ShouldNotBeNull().CappedWhy.ShouldNotBeNull();
        _github.CiRuns[flight.Branch] = [CiOf(9, 5, "success", "Labeler", DateTimeOffset.UtcNow.AddMinutes(-1)), .. _github.CiRuns[flight.Branch]];
        return F(flight.Code);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AContinueGivenWhileTheCiIsCountedIsKeptAndTheCountMovesOnlyTheNumbers()
    {
        var flight = await CappedWithANewRun("82");
        WhileCounting(async () => (await Run(Verbs.CiBudget, Verbs.FlightTarget(flight.Code), "controller", Verbs.CiContinue)).Error.ShouldBeNull());

        await Checks().LookAtCiAsync(Ct);

        var ci = F(flight.Code).Ci.ShouldNotBeNull();
        (ci.CappedWhy, ci.Extra, ci.Runs).ShouldBe((null, 1, 4));
        ci.RedAcknowledgedAt.ShouldNotBeNull();
        CapCards().ShouldNotContain(c => c.State == CardState.Open);
    }

    [Theory]
    [InlineData(Verbs.CiLandGreen)]
    [InlineData(Verbs.CiSplit)]
    [Trait("Category", "Slow")]
    public async Task ALandGreenOrSplitGivenWhileTheCiIsCountedKeepsTheAnswerAndTheStop(string answer)
    {
        var flight = await CappedWithANewRun(answer == Verbs.CiSplit ? "83" : "84");
        WhileCounting(async () => (await Run(Verbs.CiBudget, Verbs.FlightTarget(flight.Code), "controller", answer)).Error.ShouldBeNull());

        await Checks().LookAtCiAsync(Ct);

        var ci = F(flight.Code).Ci.ShouldNotBeNull();
        (ci.Answer, ci.Runs).ShouldBe((answer, 4));
        ci.CappedWhy.ShouldNotBeNull();
        CapCards().ShouldHaveSingleItem().State.ShouldBe(CardState.Closed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Category", "Slow")]
    public async Task AFlightThatLandedOrLetItsPrGoWhileTheCiIsCountedIsLeftAsItIsAndGetsNoCapCard(bool landed)
    {
        var flight = await Flying(landed ? "85" : "86");
        SameFailure(flight);
        WhileCounting(() =>
        {
            _state.UpdateFlight(flight.Code, f => landed ? f with { State = FlightState.Landed } : f with { PullRequest = null });
            return Task.CompletedTask;
        });

        await Checks().LookAtCiAsync(Ct);

        var now = F(flight.Code);
        now.State.ShouldBe(landed ? FlightState.Landed : FlightState.Flying);
        now.PullRequest.ShouldBe(landed ? flight.PullRequest : null);
        now.Ci.ShouldBe(flight.Ci);
        CapCards().ShouldBeEmpty();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task APrLetGoWhileItsRunsAreListedGetsNoCountAndNoCapCard()
    {
        var flight = await Flying("87");
        SameFailure(flight);
        _github.OnCiRuns = () =>
        {
            _state.UpdateFlight(flight.Code, f => f with { PullRequest = null });
            return Task.CompletedTask;
        };

        await Checks().LookAtCiAsync(Ct);

        F(flight.Code).Ci.ShouldBe(flight.Ci);
        CapCards().ShouldBeEmpty();
    }
}
