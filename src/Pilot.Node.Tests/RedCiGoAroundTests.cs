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
        var settings = NodeSettings.With(new NodeSettings(), "opus-cap", ["0"]).Settings!;
        _legs.Models = new RoleModels(NodeSettings.With(settings, "one-flight-per-repo", ["on"]).Settings!);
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
}
