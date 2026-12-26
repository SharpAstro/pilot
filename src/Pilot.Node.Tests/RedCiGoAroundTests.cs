using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// PIL270: a flying flight whose legs are all done and whose PR's checks fail on its head goes around by itself with the failing
/// lines, whatever its review state (none yet, changes, passed), once a head; a review still reading the head is left to its reviewer.
/// PIL282 (#297) sat red with both legs done until it was sent round by hand.
/// </summary>
public sealed class RedCiGoAroundTests : ReviewTestsBase
{
    private const string Test = "Pilot.Node.Tests.FleetTests.ARedTest";
    private const string CompilerError = "src/Pilot.Node.Tests/FleetTests.cs(331,24): error CS8604: Possible null reference argument";

    private const string Log = $"""
          Failed {Test} [12 ms]
          Error Message:
           Shouldly.ShouldAssertException : nope
        /_/{CompilerError} [/_/src/Pilot.Node.Tests/Pilot.Node.Tests.csproj]
        """;

    private async Task<FlightRow> DoneWithAPr(string issue, bool advances = true)
    {
        if (advances)
        {
            NodeAdvances();
        }
        var flight = await NewFlight(issue, "parser");
        await Fly(flight, "parser");
        (await Run(Verbs.OpenPr, Verbs.FlightTarget(flight.Code), "controller")).Error.ShouldBeNull();
        PrHeadAsPushed(flight);
        return flight;
    }

    private void Red()
    {
        _github.Checks = ChoiceStatus.Failing;
        _github.FailedRuns[(_github.Pr.ShouldNotBeNull().Number, false)] = new FailedRun(44, "https://github.com/x/pilot/actions/runs/44", ["build"], Log);
    }

    // No review yet: the row is gone and the reviewer the open PR started has ended.
    private void NoReview(FlightRow flight)
    {
        foreach (var session in _state.Sessions().Where(s => s.Name == Reviewer(flight.Code)))
        {
            _state.PutSession(session with { State = SessionState.Ended });
        }
        _state.UpdateFlight(flight.Code, f => f with { Review = null });
    }

    private PrChecks Checks() => new(_state, _github, TimeProvider.System, _flights, _legs);

    private LegRow Parser(string code) => _state.Legs(code).Single(l => l.Name == "parser");

    private void RoundSentWithTheFailingLines(string code)
    {
        Parser(code).GoArounds.ShouldBe(1, string.Join(" | ", _state.Cards().Select(c => $"{c.Kind}:{c.Title}:{c.Detail}")));
        var round = Parser(code).GoAroundReasons.ShouldHaveSingleItem();
        round.By.ShouldBe(LegWatch.Who);
        round.Why.ShouldContain(Test);
        round.Why.ShouldContain(CompilerError);
        _state.Cards().Count(c => c.Kind == LegCommander.NodeFixRoundKind).ShouldBe(1);
        Open().ShouldNotContain(c => c.Kind == LegCommander.ReviewChanges);
        Open().ShouldNotContain(c => c.Kind == "pr-checks-failed");
    }

    [Fact]
    public async Task WithNoReviewYetTheNodeSendsTheLastLegRoundOnceAHead()
    {
        var flight = await DoneWithAPr("1");
        NoReview(flight);
        Red();
        var checks = Checks();

        await checks.LookAsync(Ct);
        await Started(_legs, flight.Code);
        await checks.LookAsync(Ct);

        RoundSentWithTheFailingLines(flight.Code);
    }

    [Fact]
    public async Task WithAChangesReviewWhoseFindingsRoundWasNotSentTheNodeSendsTheRound()
    {
        var flight = await DoneWithAPr("2");
        _state.UpdateFlight(flight.Code, f => f with { Review = f.Review.ShouldNotBeNull() with { State = ReviewState.Changes, Report = "## Blocking\n- x" } });
        Red();

        await Checks().LookAsync(Ct);
        await Started(_legs, flight.Code);

        RoundSentWithTheFailingLines(flight.Code);
        Parser(flight.Code).GoAroundReasons.Single().Why.ShouldContain("- x");
    }

    [Fact]
    public async Task WithAPassedReviewTheNodeSendsTheRoundAndRingsNothing()
    {
        var flight = await DoneWithAPr("3");
        (await Run(Verbs.Review, Verbs.FlightTarget(flight.Code), Reviewer(flight.Code), "pass", "Checked.")).Error.ShouldBeNull();
        Red();
        var checks = Checks();

        await checks.LookAsync(Ct);
        await Started(_legs, flight.Code);
        await checks.LookAsync(Ct);

        RoundSentWithTheFailingLines(flight.Code);
    }

    [Fact]
    public async Task AReviewStillReadingTheHeadIsLeftToItsReviewer()
    {
        var flight = await DoneWithAPr("4");
        F(flight.Code).Review.ShouldNotBeNull().State.ShouldBe(ReviewState.Reviewing);
        Red();

        await Checks().LookAsync(Ct);

        Parser(flight.Code).GoArounds.ShouldBe(0);
        _state.Cards().ShouldNotContain(c => c.Kind == LegCommander.NodeFixRoundKind);
        Open().ShouldNotContain(c => c.Kind == LegCommander.ReviewChanges);
    }

    [Fact]
    public async Task AtTheReviewGoAroundCapTheReviewChangesRingIsRaisedAndNoRoundSent()
    {
        var flight = await DoneWithAPr("5");
        NoReview(flight);
        _state.PutLeg(Parser(flight.Code) with { ReviewGoArounds = LegCommander.MaxReviewGoArounds });
        Red();

        await Checks().LookAsync(Ct);

        Open().ShouldContain(c => c.Kind == LegCommander.ReviewChanges && c.Bin == CardBin.Ring);
        Parser(flight.Code).GoArounds.ShouldBe(0);
        _state.Cards().ShouldNotContain(c => c.Kind == LegCommander.NodeFixRoundKind);
    }

    [Fact]
    public async Task ChecksPendingOrALegNotDoneSendNothing()
    {
        var flight = await DoneWithAPr("6");
        NoReview(flight);
        Red();
        _github.Checks = ChoiceStatus.Pending;
        var checks = Checks();

        await checks.LookAsync(Ct);
        Parser(flight.Code).GoArounds.ShouldBe(0);

        _github.Checks = ChoiceStatus.Failing;
        _state.PutLeg(Parser(flight.Code) with { State = LegState.Flying });
        await checks.LookAsync(Ct);
        Parser(flight.Code).GoArounds.ShouldBe(0);
        _state.Cards().ShouldNotContain(c => c.Kind == LegCommander.NodeFixRoundKind);
    }

    [Fact]
    public async Task ARerunComesBeforeTheRound()
    {
        var flight = await DoneWithAPr("7");
        NoReview(flight);
        Red();
        var checks = Checks();
        checks.RerunFirst = true;

        await checks.LookAsync(Ct);

        _github.Reruns.Count.ShouldBe(1);
        Parser(flight.Code).GoArounds.ShouldBe(0);
    }

    [Fact]
    public async Task AFindingsRoundWaitingForAdmissionTakesTheFailingLinesInsteadOfASecondRound()
    {
        var settings = NodeSettings.With(new NodeSettings(), "opus-cap", ["0"]).Settings.ShouldNotBeNull();
        _legs.Models = new RoleModels(NodeSettings.With(settings, "one-flight-per-repo", ["on"]).Settings.ShouldNotBeNull());
        var flight = await DoneWithAPr("1", advances: false);
        await NewFlight("2", "other");
        _state.PutLeg(_state.Legs("TIA2").Single(l => l.Name == "other") with { State = LegState.Flying, Worker = "du1-tia2-other", StartedAt = DateTimeOffset.UtcNow });
        (await Run(Verbs.Review, Verbs.FlightTarget(flight.Code), Reviewer(flight.Code), "changes", "## Blocking\n- the parser drops a token")).Error.ShouldBeNull();
        _state.Cards().ShouldContain(c => c.Kind == LegCommander.NodeFixRoundWaitingKind);
        Red();

        (await _legs.ChecksFailedAsync(flight.Code, _github.Pr.ShouldNotBeNull().Head, Ct)).ShouldBeNull();
        _state.PutLeg(_state.Legs("TIA2").Single(l => l.Name == "other") with { State = LegState.Planned, Worker = null, StartedAt = null });
        await _legs.AdvanceAllAsync(Ct);
        await Started(_legs, flight.Code);

        Parser(flight.Code).GoArounds.ShouldBe(1);
        var why = Parser(flight.Code).GoAroundReasons.ShouldHaveSingleItem().Why;
        why.ShouldContain("the parser drops a token");
        why.ShouldContain(Test);
        why.ShouldContain(CompilerError);
    }

    // The TIA2778 race (pilot #1897): a look finds real red CI while a round or a review of the flight is being started.
    [Fact]
    public async Task ARedLookWhileAChangesRoundIsBeingStartedSendsNothingBesideItAndAsksAgainAfter()
    {
        NodeAdvances();
        var flight = await DoneWithAPr("9");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _workers.Hold = release.Task;
        (await Run(Verbs.Review, Verbs.FlightTarget(flight.Code), Reviewer(flight.Code), "changes", "## Blocking\n- the parser drops a token")).Error.ShouldBeNull();
        _legs.Starting(flight.Code).ShouldBeTrue();
        var roundsBefore = Parser(flight.Code).GoArounds;
        var cardsBefore = _state.Cards().Length;
        Red();
        var checks = Checks();

        await checks.LookAsync(Ct);
        (await _legs.ChecksFailedAsync(flight.Code, _github.Pr.ShouldNotBeNull().Head, Ct)).ShouldBe(LegCommander.ChecksNotSent);

        _state.Cards().Length.ShouldBe(cardsBefore);
        Open().ShouldNotContain(c => c.Kind == "pr-checks-failed" || c.Kind == LegCommander.ReviewChanges);
        Parser(flight.Code).GoArounds.ShouldBe(roundsBefore);

        release.SetResult();
        await Started(_legs, flight.Code);
        Parser(flight.Code).GoArounds.ShouldBe(1);

        // The same head, red after the round is done: sent round now, as it was not kept as tried.
        _state.PutLeg(Parser(flight.Code) with { State = LegState.Done, FinishedAt = DateTimeOffset.UtcNow.AddMinutes(1) });
        await checks.LookAsync(Ct);
        await Started(_legs, flight.Code);
        Parser(flight.Code).GoArounds.ShouldBe(2);
    }

    [Fact]
    public async Task ARedLookWhileAFreshReviewIsBeingStartedSendsNothing()
    {
        var flight = await DoneWithAPr("10");
        NoReview(flight);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _workers.Hold = release.Task;
        (await Run(Verbs.StartReview, Verbs.FlightTarget(flight.Code), "node")).Error.ShouldBeNull();
        _legs.Starting(flight.Code).ShouldBeTrue();
        Red();

        await Checks().LookAsync(Ct);

        NothingSent(flight);
        release.SetResult();
        await Started(_legs, flight.Code);
    }

    [Fact]
    public async Task ALegFinishedAfterTheChangesVerdictIsSentRoundWithTheFailingLinesAndNoUnsentFindings()
    {
        var flight = await DoneWithAPr("11");
        var verdict = DateTimeOffset.UtcNow;
        _state.UpdateFlight(flight.Code, f => f with { Review = f.Review.ShouldNotBeNull() with { State = ReviewState.Changes, Report = "## Blocking\n- already fixed", FinishedAt = verdict } });
        _state.PutLeg(Parser(flight.Code) with { State = LegState.Done, FinishedAt = verdict.AddMinutes(1) });
        Red();

        await Checks().LookAsync(Ct);
        await Started(_legs, flight.Code);

        RoundSentWithTheFailingLines(flight.Code);
        var why = Parser(flight.Code).GoAroundReasons.Single().Why;
        why.ShouldNotContain("not yet fixed");
        why.ShouldNotContain("already fixed");
    }

    private void NothingSent(FlightRow flight)
    {
        Parser(flight.Code).GoArounds.ShouldBe(0);
        _state.Cards().ShouldNotContain(c => c.Kind == LegCommander.NodeFixRoundKind);
        Open().ShouldNotContain(c => c.Kind == LegCommander.ReviewChanges);
        Open().ShouldNotContain(c => c.Kind == "pr-checks-failed");
    }

    [Fact]
    public async Task AFlightOnHoldIsLeftAloneByTheSweepNoRoundAndNoRing()
    {
        // A hold means no node acts for the flight (as every other sweep): neither the round nor a ring.
        var flight = await DoneWithAPr("8");
        NoReview(flight);
        _state.UpdateFlight(flight.Code, f => f with { OnHold = new FlightOnHold { By = "the owner", Reason = "wait", Since = DateTimeOffset.UtcNow } });
        Red();

        await Checks().LookAsync(Ct);

        NothingSent(flight);
    }

    [Fact]
    public async Task ChecksThatCannotBeReadSendNothing()
    {
        var flight = await DoneWithAPr("9");
        NoReview(flight);
        Red();
        _github.Checks = null;

        await Checks().LookAsync(Ct);

        NothingSent(flight);
    }

    [Fact]
    public async Task OnlyAnOutsideReviewThatNeverReachedAModelIsRedSoNoRoundIsSent()
    {
        _clock.AdvanceToNext(12);
        var now = _clock.GetUtcNow();
        now = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerSecond));
        _github.DefaultRunEnd = now;
        var flight = await DoneWithAPr("10");
        NoReview(flight);
        Red();
        const long run = 45029777689;
        _github.FailedChecks[_github.Pr.ShouldNotBeNull().Number] = [new FailedCheck("review", $"https://github.com/x/pilot/actions/runs/{run}/job/9", run, 9)];
        _github.RunStates[run] = new RunState(1, true, now);
        _github.RunLogs[run] = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "gh", "failed-run-log-no-model.log"))
            .Replace("2026-11-22T", $"{now:yyyy-MM-dd}T", StringComparison.Ordinal);

        await Checks().LookAsync(Ct);

        NothingSent(flight);
    }

    [Fact]
    public async Task AHeldInvestigationOfTheFailureSendsNoRound()
    {
        var flight = await DoneWithAPr("11");
        NoReview(flight);
        Red();
        var file = Path.Combine(_root, "data", "failure-alerts.json");
        Directory.CreateDirectory(Path.GetDirectoryName(file).ShouldNotBeNull());
        var at = DateTimeOffset.UtcNow.ToString("o", System.Globalization.CultureInfo.InvariantCulture);
        File.WriteAllText(file, $$"""
            {"alerts":[{"repo":"x/pilot","signature":"test:{{Test}}","test":"{{Test}}","message":"nope","investigation":"TIA901","issue":901,"at":"{{at}}","card":"",
              "holds":[{"flight":"{{flight.Code}}","pr":{{_github.Pr.ShouldNotBeNull().Number}},"where":"ci","head":"{{_github.Pr.Head}}","reason":"held for TIA901","at":"{{at}}"}]}]}
            """);
        var alerts = new FailureAlerts(_state, _github, new FailureInvestigations(_state, _github, new FailureLedger(), _clock), _clock, file);
        alerts.HoldOf(flight.Code).ShouldNotBeNull();
        var checks = Checks();
        checks.Alerts = alerts;

        await checks.LookAsync(Ct);

        NothingSent(flight);
    }

    [Fact]
    public async Task OnlyThePilotReviewStatusRedSendsNoRoundNoRerunAndNoCard()
    {
        // pilot #1897: a changes review answered without a commit leaves pilot/review failed on the same head, and that is no red CI.
        var flight = await DoneWithAPr("12");
        _state.UpdateFlight(flight.Code, f => f with { Review = f.Review.ShouldNotBeNull() with { State = ReviewState.Changes, Report = "## Blocking\n- x" } });
        _github.Summary = GhAnswers.ChecksWithStatus(("fail", PilotMarks.StatusContext), ("pass", "build"), ("pass", "gate"));
        _github.Summary.ShouldNotBeNull().Status.ShouldBe(ChoiceStatus.Failing);
        _github.Summary.Ci.ShouldBe(ChoiceStatus.Passing);
        var checks = Checks();
        checks.RerunFirst = true;

        await checks.LookAsync(Ct);
        await checks.LookAsync(Ct);

        NothingSent(flight);
        _github.Reruns.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACiCheckBesideThePilotReviewStatusSendsTheRoundAndIsTheOneNamed(bool statusFirst)
    {
        var flight = await DoneWithAPr(statusFirst ? "13" : "14");
        NoReview(flight);
        (string, string)[] list = [("fail", PilotMarks.StatusContext), ("fail", "build (linux)")];
        _github.Summary = GhAnswers.ChecksWithStatus(statusFirst ? list : [.. list.Reverse()]);
        _github.FailedRuns[(_github.Pr.ShouldNotBeNull().Number, false)] = new FailedRun(44, "https://github.com/x/pilot/actions/runs/44", ["build"], Log);

        _github.Summary.ShouldNotBeNull().FailedName.ShouldBe("build (linux)");
        await Checks().LookAsync(Ct);
        await Started(_legs, flight.Code);

        RoundSentWithTheFailingLines(flight.Code);
    }
}
