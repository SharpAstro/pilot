using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A planner that waits on an open overlap card holds no repo (#2083): the flight it overlaps flies meanwhile, and after the answer the fresh
/// planner takes its turn. One flight per repo, on the in-memory git. TIA1 is the asking flight and the older one; its idle planner's row
/// stays listed after the node stopped it, as the tracker lists it for a poll or two.
/// </summary>
public sealed class OverlapHoldTests : LegCommanderTestsBase
{
    private const string PlannerOfOne = "du1-tia1-plan";

    private readonly List<CommandRequest> _ran = [];
    private readonly List<string> _restarted = [];

    private LegWatch Watch() => new(_state, (command, _) =>
    {
        _ran.Add(command);
        return Task.FromResult(_state.Complete(command, null));
    }, _clock)
    {
        Pilot = "pilot --node-socket \"/tmp/n.sock\"",
        StartedPlanner = _ => null,
        StopPlanner = (_, _) => Task.CompletedTask,
        RestartPlanner = (code, _) =>
        {
            _restarted.Add(code);
            return Task.CompletedTask;
        },
    };

    private CardRow OverlapCard() => _state.Cards().Single(c => c.Kind == LegCommander.OverlapKind && c.Subject == "flight/TIA1");

    private void Dismiss(string by = "tests") => _state.CloseCard(OverlapCard().Id, "dismissed", by).ShouldBeTrue();

    private async Task LookManyTimes(LegWatch watch)
    {
        for (var i = 0; i < 4; i++)
        {
            await watch.LookAsync(Ct);
            _clock.Advance(watch.PlanGrace + watch.IdleGrace);
        }
    }

    private FlightRow F(string code) => _state.Flights().Single(f => f.Code == code);

    private LegRow TwosLeg(string name) => _state.Legs("TIA2").Single(l => l.Name == name);

    private async Task Started(string code) => await _legs.WhenNotStartingAsync(code, TimeSpan.FromMinutes(5), Ct);

    private async Task Sweep()
    {
        await _legs.AdvanceAllAsync(Ct);
        await Started("TIA1");
        await Started("TIA2");
    }

    /// <summary>TIA1, whose planner is idle and has asked about TIA2, which has two planned legs.</summary>
    private async Task AskedAboutTheSecond()
    {
        var settings = NodeSettings.With(new NodeSettings(), "opus-cap", ["0"]).Settings.ShouldNotBeNull();
        _legs.Models = new RoleModels(NodeSettings.With(settings, "one-flight-per-repo", ["on"]).Settings.ShouldNotBeNull());
        foreach (var issue in new[] { "1", "2" })
        {
            (await _flights.RunAsync(new CommandRequest { Verb = Verbs.CreateFlight, Target = Verbs.RepoTarget(Repo), Args = [issue, "Work"], Who = "tests" }, Ct)).Ok.ShouldBeTrue();
        }
        foreach (var name in new[] { "one", "two" })
        {
            (await Leg(Verbs.PlanLeg, "flight/TIA2", $"name={name}", "goal=Do it", "done-when=It is done")).Error.ShouldBeNull();
        }
        _state.PutSession(new SessionRow
        {
            Id = "plan0001", SessionId = "plan0001-0000-4000-8000-000000000000", Name = PlannerOfOne, Kind = SessionKind.Background, Cwd = "/elsewhere",
            Role = SessionRole.Planner, Flight = "TIA1", ContextTokens = 1000, ContextWindow = 200_000, State = SessionState.Idle, SpendWeighted = 0,
            StartedAt = DateTimeOffset.UtcNow.AddHours(-3), LastResponseAt = DateTimeOffset.UtcNow.AddHours(-2),
        });
        (await Leg(Verbs.Overlap, "flight/TIA1", "TIA2", "it edits the same parser")).Error.ShouldBeNull();
        F("TIA1").Overlaps.ShouldHaveSingleItem().Answer.ShouldBe(OverlapAnswer.Pending);
    }

    [Fact]
    public async Task TheOverlappedFlightsPlannedLegStartsOnTheSweepWhileTheAskingPlannerWaitsOnTheCard()
    {
        await AskedAboutTheSecond();

        await Sweep();

        TwosLeg("one").State.ShouldBe(LegState.Flying, $"queued: {TwosLeg("one").Queued}");
        _workers.Started.Select(w => w.Name).ShouldNotContain(PlannerOfOne);
    }

    [Fact]
    public async Task AfterPlanInParallelTheFreshPlannerWaitsBehindTheFlyingLegAndStartsOnceItIsDone()
    {
        await AskedAboutTheSecond();
        await Sweep();
        TwosLeg("one").State.ShouldBe(LegState.Flying, $"queued: {TwosLeg("one").Queued}");

        (await Leg(Verbs.Separate, "flight/TIA1", "TIA2")).Error.ShouldBeNull();

        // The stopped planner's row is still listed: it must not make TIA1 the repo's older holder.
        _state.Sessions().ShouldContain(s => s.Name == PlannerOfOne && s.State == SessionState.Idle);
        F("TIA1").Queued.ShouldNotBeNull().ShouldContain("TIA2 holds it (a leg is flying)");
        // The sweep asks again with the row still there, as a plain plan-flight: still behind the leg.
        await Sweep();
        _workers.Started.Select(w => w.Name).ShouldNotContain(PlannerOfOne);
        F("TIA1").Queued.ShouldNotBeNull().ShouldContain("TIA2 holds it");

        _state.PutLeg(TwosLeg("one") with { State = LegState.Done, FinishedAt = DateTimeOffset.UtcNow });
        await Sweep();

        _workers.Started.Select(w => w.Name).ShouldContain(PlannerOfOne);
        F("TIA1").Queued.ShouldBeNull();
    }

    [Fact]
    public async Task ADismissedCardIsPlanInParallelAndTheFreshPlannerTakesItsTurnBehindTheFlyingLeg()
    {
        await AskedAboutTheSecond();
        await Sweep();
        Dismiss();

        await Sweep();

        var row = F("TIA1").Overlaps.ShouldHaveSingleItem();
        (row.Answer, row.AnsweredByNode).ShouldBe((OverlapAnswer.Separate, OverlapRow.AnsweredByNodeDismissed));
        _workers.Stopped.ShouldContain("plan0001");
        _workers.Started.Select(w => w.Name).ShouldNotContain(PlannerOfOne);
        F("TIA1").Queued.ShouldNotBeNull().ShouldContain("TIA2 holds it (a leg is flying)");

        _state.PutLeg(TwosLeg("one") with { State = LegState.Done, FinishedAt = DateTimeOffset.UtcNow });
        await Sweep();

        var fresh = _workers.Started.Single(w => w.Name == PlannerOfOne);
        fresh.Brief.ShouldContain("the controller dismissed the card without choosing, so TIA1 is planned in parallel with it");
    }

    [Fact]
    public async Task TheLadderSaysNothingToTheIdlePlannerBetweenTheDismissalAndTheSweep()
    {
        await AskedAboutTheSecond();
        Dismiss();

        await LookManyTimes(Watch());

        _ran.ShouldNotContain(c => c.Target.Contains("TIA1") || c.Target.Contains("plan0001"));
        _restarted.ShouldNotContain("TIA1");
        _state.Cards().ShouldNotContain(c => c.Kind == LegWatch.PlanStalled && c.Subject == "flight/TIA1");
    }

    [Fact]
    public async Task ARowWhoseCardWentForAnotherReasonStaysPendingAndKeepsTheLadder()
    {
        await AskedAboutTheSecond();
        // A connect carrying an answer out closes the card while the row is still pending: not a dismissal.
        _state.CloseCard(OverlapCard().Id, "connect TIA1 to TIA2", "tests").ShouldBeTrue();

        await Sweep();
        F("TIA1").Overlaps.ShouldHaveSingleItem().Answer.ShouldBe(OverlapAnswer.Pending);
        LegCommander.DismissedAsk(F("TIA1"), _state.Cards()).ShouldBeNull();
        await LookManyTimes(Watch());

        (_ran.Count + _restarted.Count + _state.Cards().Count(c => c.Kind == LegWatch.PlanStalled && c.Subject == "flight/TIA1")).ShouldBeGreaterThan(0);
    }

    [Fact]
    public async Task ADismissedLegEndCardLeavesItsRowPendingAndTheNextLegHeld()
    {
        await AskedAboutTheSecond();
        // The same pair as raised at a leg's end: TIA1 has a finished leg and a planned one.
        foreach (var name in new[] { "three", "four" })
        {
            _state.PutLeg(TwosLeg("one") with { Flight = "TIA1", Name = name, State = name == "three" ? LegState.Done : LegState.Planned, Order = name == "three" ? 1 : 2 });
        }
        _state.PutFlight(F("TIA1") with { Overlaps = [F("TIA1").Overlaps.Single() with { AfterLeg = "three" }] });
        Dismiss();

        await Sweep();

        F("TIA1").Overlaps.ShouldHaveSingleItem().Answer.ShouldBe(OverlapAnswer.Pending);
        _state.Legs("TIA1").Single(l => l.Name == "four").State.ShouldBe(LegState.Planned);
    }

    [Fact]
    public async Task APlanInParallelAnswerOnAHeldFlightStopsThePlannerAndStartsTheFreshOneOnlyAfterTheRelease()
    {
        await AskedAboutTheSecond();
        await Sweep();
        (await Leg(Verbs.Ground, "flight/TIA1", "waiting")).Error.ShouldBeNull();

        // A person's separate is refused while the flight is held, so the answer here is the node's own, from a dismissed card.
        Dismiss();
        _workers.Stopped.ShouldNotContain("plan0001");
        await Sweep();

        F("TIA1").Overlaps.ShouldHaveSingleItem().Answer.ShouldBe(OverlapAnswer.Separate);
        _workers.Stopped.ShouldContain("plan0001");
        _workers.Started.Select(w => w.Name).ShouldNotContain(PlannerOfOne);

        (await Leg(Verbs.Unground, "flight/TIA1")).Error.ShouldBeNull();
        await Sweep();
        _workers.Started.Select(w => w.Name).ShouldNotContain(PlannerOfOne);
        F("TIA1").Queued.ShouldNotBeNull().ShouldContain("TIA2 holds it");

        _state.PutLeg(TwosLeg("one") with { State = LegState.Done, FinishedAt = DateTimeOffset.UtcNow });
        await Sweep();
        _workers.Started.Select(w => w.Name).ShouldContain(PlannerOfOne);
    }
}
