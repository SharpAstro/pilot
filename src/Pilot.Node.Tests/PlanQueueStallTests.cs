using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Sessions;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>PIL1190: a flight's planning-stall clock starts with its planner, never while its plan waits in admission.</summary>
public sealed class PlanQueueStallTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset Start = new(2026, 11, 20, 9, 0, 0, TimeSpan.Zero);

    private readonly ManualTime _time = new(Start);
    private readonly NodeState _state;
    private LegWatch _watch;
    private readonly List<CommandRequest> _ran = [];
    private string? _refuse;
    private bool _busy;

    // What a plan-flight does besides answering: a gate's hold the node records, or the waiting words of a command kept behind a lock.
    private Action? _onPlan;
    private string? _waiting;

    public PlanQueueStallTests()
    {
        _state = new NodeState(new InMemoryJournal(), _time);
        _watch = NewWatch();
    }

    // A watch with nothing remembered, as the node has after a restart.
    private LegWatch NewWatch() => new(_state, Run, _time)
    {
        Pilot = "pilot --node-socket \"/tmp/n.sock\"",
        StartedPlanner = _ => null,
        StopPlanner = (_, _) => Task.CompletedTask,
        RestartPlanner = (_, _) => Task.CompletedTask,
    };

    private Task<CommandResult> Run(CommandRequest command, CancellationToken cancellationToken)
    {
        _ran.Add(command);
        if (command.Verb == Verbs.PlanFlight)
        {
            _onPlan?.Invoke();
        }
        return Task.FromResult(_state.Complete(command, _busy ? "PIL9 is being folded" : _refuse, way: _busy ? RefusalWays.Busy : null, waiting: _waiting));
    }

    private void Flight(string? queued = null, DateTimeOffset? admitted = null) => _state.PutFlight(new FlightRow
    {
        Code = "PIL9", Repo = "pilot", RepoPath = "/r", Issue = 9, Branch = "flight/pil9", Worktree = "/r/pil9", Base = "origin/main",
        State = FlightState.Flying, CreatedAt = Start, Queued = queued, AdmittedAt = admitted,
    });

    private void Admit() => _state.UpdateFlight("PIL9", f => f with { Queued = null, AdmittedAt = _time.GetUtcNow() });

    private void Planner(SessionState state, DateTimeOffset? lastResponse, DateTimeOffset? startedAt = null) => _state.PutSession(new SessionRow
    {
        Id = "e5f6a7b8", SessionId = "e5f6a7b8-0000-4000-8000-000000000000", Name = "du1-pil9-plan", Kind = SessionKind.Background,
        Cwd = "/r/pil9", Role = SessionRole.Planner, Flight = "PIL9", ContextTokens = 0, ContextWindow = 200_000,
        State = state, SpendWeighted = 0, LastResponseAt = lastResponse, StartedAt = startedAt ?? Start,
    });

    private CardRow[] Open() => _state.Cards(openOnly: true);

    private CardRow[] Handled() => [.. _state.Cards().Where(c => c.Bin == CardBin.Handled)];

    private CardRow[] AnyPlanStall() => [.. _state.Cards().Where(c => c.Kind == LegWatch.PlanStalled)];

    private async Task NothingAtLooks()
    {
        await _watch.LookAsync(Ct);
        _time.Advance(TimeSpan.FromSeconds(7));
        await _watch.LookAsync(Ct);
        _time.Advance(TimeSpan.FromMinutes(5));
        await _watch.LookAsync(Ct);
        AnyPlanStall().ShouldBeEmpty();
        _ran.Where(c => c.Verb == Verbs.PlanFlight).ShouldBeEmpty();
    }

    [Fact]
    public async Task AFlightAdmittedAfterThreeHoursBehindAnotherPlannerIsNotCardedBeforeItsPlannerIsListed()
    {
        Flight("waiting for an Opus slot: 1 of 1 flying: du1-pil8-plan");
        await _watch.LookAsync(Ct);
        _time.Advance(TimeSpan.FromHours(3));
        await _watch.LookAsync(Ct);
        Admit();
        await NothingAtLooks();
    }

    [Fact]
    public async Task AFlightAdmittedBehindAnotherFlightOnItsRepoIsNotCardedBeforeItsPlannerIsListed()
    {
        Flight("waiting for the repo tianwen: TIA2507 holds it");
        _time.Advance(TimeSpan.FromHours(2));
        await _watch.LookAsync(Ct);
        Admit();
        await NothingAtLooks();
    }

    [Fact]
    public async Task TheNoPlannerClockStartsAtAdmissionAndTheFreshPlannerIsStartedAfterThePlanGrace()
    {
        Flight("waiting for an Opus slot: 1 of 1 flying: du1-pil8-plan");
        _time.Advance(TimeSpan.FromHours(3));
        Admit();
        _time.Advance(_watch.PlanGrace - TimeSpan.FromSeconds(1));
        await _watch.LookAsync(Ct);
        AnyPlanStall().ShouldBeEmpty();
        _ran.ShouldBeEmpty();

        _time.Advance(TimeSpan.FromSeconds(2));
        await _watch.LookAsync(Ct);
        _ran.Single().Verb.ShouldBe(Verbs.PlanFlight);
        var handled = Handled().ShouldHaveSingleItem();
        (handled.Kind, handled.Title).ShouldBe((LegWatch.PlanStalled, "PIL9's planner started afresh"));
    }

    [Fact]
    public async Task AnIdlePlannerWithNoLegsIsStillToldThenRung()
    {
        Flight();
        Planner(SessionState.Idle, Start);
        _time.Advance(TimeSpan.FromMinutes(4));
        await _watch.LookAsync(Ct);
        Handled().ShouldHaveSingleItem().Title.ShouldBe("PIL9's planner was told to hand in its legs");

        _time.Advance(TimeSpan.FromMinutes(4));
        await _watch.LookAsync(Ct);
        var ring = Open().Where(c => c.Bin == CardBin.Ring).ShouldHaveSingleItem();
        ring.Detail.ShouldNotBeNull().ShouldContain("told the idle planner");
    }

    [Fact]
    public async Task AListedIdlePlannerWhoseStartTheNodeStampedLaterIsStillToldThenRung()
    {
        Flight();
        Planner(SessionState.Idle, Start);
        _watch.StartedPlanner = _ => ("e5f6a7b8", Start + TimeSpan.FromSeconds(2));
        _time.Advance(TimeSpan.FromMinutes(4));
        await _watch.LookAsync(Ct);
        Handled().ShouldHaveSingleItem().Title.ShouldBe("PIL9's planner was told to hand in its legs");

        _time.Advance(TimeSpan.FromMinutes(4));
        await _watch.LookAsync(Ct);
        Open().Where(c => c.Bin == CardBin.Ring).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task AListedWorkingPlannerThatTookATurnIsNeverRestartedOrStopped()
    {
        Flight();
        Planner(SessionState.Working, Start);
        var restarted = 0;
        var stopped = 0;
        _watch.RestartPlanner = (_, _) => { restarted++; return Task.CompletedTask; };
        _watch.StopPlanner = (_, _) => { stopped++; return Task.CompletedTask; };
        _watch.StartedPlanner = _ => ("e5f6a7b8", Start + TimeSpan.FromSeconds(2));
        _time.Advance(TimeSpan.FromMinutes(4));
        await _watch.LookAsync(Ct);
        (restarted, stopped).ShouldBe((0, 0));
        AnyPlanStall().ShouldBeEmpty();
    }

    [Fact]
    public async Task AnOlderEndedRowAndANotYetListedStartOfAnotherJobRaiseNothing()
    {
        Flight();
        Planner(SessionState.Ended, Start);
        _watch.StartedPlanner = _ => ("0a0a0a0a", Start);
        // Within the first-turn grace a start the listing does not show yet is the planner, not a stall (past it, the ladder restarts it).
        await _watch.LookAsync(Ct);
        _time.Advance(TimeSpan.FromSeconds(7));
        await _watch.LookAsync(Ct);
        _time.Advance(_watch.FirstTurnGrace - TimeSpan.FromSeconds(30));
        await _watch.LookAsync(Ct);
        AnyPlanStall().ShouldBeEmpty();
        _ran.Where(c => c.Verb == Verbs.PlanFlight).ShouldBeEmpty();
    }

    [Fact]
    public async Task AnOpenPlanStalledRingIsClosedOnTheNextLookOnceThePlannerIsWorking()
    {
        Flight();
        _refuse = "PIL9 is planning already";
        _time.Advance(TimeSpan.FromMinutes(11));
        await _watch.LookAsync(Ct);
        Open().Where(c => c.Kind == LegWatch.PlanStalled && c.Bin == CardBin.Ring).ShouldHaveSingleItem();

        Planner(SessionState.Working, Start);
        await _watch.LookAsync(Ct);
        Open().Where(c => c.Kind == LegWatch.PlanStalled).ShouldBeEmpty();
    }

    [Fact]
    public async Task AnIdlePlannerWhoseToldFailsIsRungWithASentenceSayingTheNodeDidNothing()
    {
        Flight();
        Planner(SessionState.Idle, Start);
        _refuse = "the session is not answering";
        _time.Advance(TimeSpan.FromMinutes(4));
        await _watch.LookAsync(Ct);

        var ring = Open().Where(c => c.Bin == CardBin.Ring).ShouldHaveSingleItem();
        ring.Detail.ShouldBe("the node did nothing to its planner, and the flight still has no legs");
    }

    [Fact]
    public async Task ARefusedFreshPlannerNamesTheRefusalAndNeverClaimsTheNodeToldOrReplacedOne()
    {
        Flight();
        _refuse = "PIL9 is planning already";
        _time.Advance(TimeSpan.FromMinutes(11));
        await _watch.LookAsync(Ct);

        var ring = Open().Where(c => c.Bin == CardBin.Ring).ShouldHaveSingleItem();
        ring.Detail.ShouldNotBeNull().ShouldContain("asked for a fresh planner and was refused: PIL9 is planning already");
        AnyPlanStall().ShouldAllBe(c => !(c.Detail ?? "").Contains("told or replaced"));
    }

    // PIL1558 (CON114): the flight folded or landed between the sweep's snapshot and its plan-flight, which was refused for that.
    private async Task LandedInsideThePlanFlightRaisesNothing(Func<FlightRow, FlightRow> landing, string closedAs)
    {
        Flight();
        Planner(SessionState.Ended, Start);
        _refuse = "PIL9 has landed";
        _onPlan = () => _state.UpdateFlight("PIL9", landing);
        // A PlanStalled card is open before the plan-flight, so the close has something to close and its words are asserted.
        _state.RaiseCard(CardBin.Ring, LegWatch.PlanStalled, Verbs.FlightTarget("PIL9"), "PIL9 has no legs and its planning stalled", "earlier ring");
        Open().Where(c => c.Kind == LegWatch.PlanStalled).ShouldHaveSingleItem();
        _time.Advance(TimeSpan.FromMinutes(11));
        await _watch.LookAsync(Ct);

        Open().Where(c => c.Bin == CardBin.Ring).ShouldBeEmpty();
        Open().Where(c => c.Kind == LegWatch.PlanStalled).ShouldBeEmpty();
        _ran.Count(c => c.Verb == Verbs.PlanFlight).ShouldBe(1);
        var closed = AnyPlanStall().ShouldHaveSingleItem();
        closed.State.ShouldBe(CardState.Closed);
        closed.Outcome.ShouldBe(closedAs);

        _time.Advance(_watch.IdleGrace + TimeSpan.FromMinutes(1));
        await _watch.LookAsync(Ct);
        Open().Where(c => c.Bin == CardBin.Ring).ShouldBeEmpty();
        Open().Where(c => c.Kind == LegWatch.PlanStalled).ShouldBeEmpty();
        _ran.Count(c => c.Verb == Verbs.PlanFlight).ShouldBe(1);
    }

    [Fact]
    public Task AFlightFoldedInsideThePlanFlightRaisesNoPlanStalledRing() =>
        LandedInsideThePlanFlightRaisesNothing(f => f with { State = FlightState.Landed, FoldedInto = "PIL8" }, "PIL9 folded into PIL8");

    [Fact]
    public Task AFlightLandedWithoutAFoldInsideThePlanFlightRaisesNoPlanStalledRing() =>
        LandedInsideThePlanFlightRaisesNothing(f => f with { State = FlightState.Landed }, "PIL9 has landed");

    // R3.2: a flight put on hold between the snapshot and the plan-flight is cleared too, and its card is closed as held, not as landed.
    [Fact]
    public Task AFlightHeldInsideThePlanFlightRaisesNoPlanStalledRing() =>
        LandedInsideThePlanFlightRaisesNothing(f => f with { State = FlightState.Held }, "PIL9 is held");

    [Fact]
    public async Task AFlightWithALiveCallOutIsLeftAloneByTheLadderUntilTheCallEnds()
    {
        Flight();
        Planner(SessionState.Ended, Start);
        var calling = true;
        _watch.CallingAnything = _ => calling;

        // A fold's own planner stop: no plan-flight, no say, no restart and no card over several sweeps past the grace.
        for (var i = 0; i < 4; i++)
        {
            _time.Advance(_watch.PlanGrace + TimeSpan.FromMinutes(1));
            await _watch.LookAsync(Ct);
        }
        _ran.ShouldBeEmpty();
        AnyPlanStall().ShouldBeEmpty();

        // The call ends with the flight still Flying and no legs: the ladder goes on as before.
        calling = false;
        for (var i = 0; i < 4 && !_ran.Any(c => c.Verb == Verbs.PlanFlight); i++)
        {
            _time.Advance(_watch.PlanGrace + TimeSpan.FromMinutes(1));
            await _watch.LookAsync(Ct);
        }
        _ran.ShouldContain(c => c.Verb == Verbs.PlanFlight);
    }

    [Fact]
    public async Task ABusyRefusalOfThePlanFlightRaisesNoRingAndTheLadderAsksAgainOnceTheFlightIsFree()
    {
        Flight();
        Planner(SessionState.Ended, Start);
        _busy = true;
        for (var i = 0; i < 3; i++)
        {
            _time.Advance(_watch.PlanGrace + _watch.IdleGrace + TimeSpan.FromMinutes(1));
            await _watch.LookAsync(Ct);
        }
        _state.Cards().Where(c => c.Bin == CardBin.Ring).ShouldBeEmpty();
        _ran.Count(c => c.Verb == Verbs.PlanFlight).ShouldBeGreaterThan(0);

        _busy = false;
        var asked = _ran.Count(c => c.Verb == Verbs.PlanFlight);
        _time.Advance(_watch.IdleGrace + TimeSpan.FromMinutes(1));
        await _watch.LookAsync(Ct);
        _ran.Count(c => c.Verb == Verbs.PlanFlight).ShouldBe(asked + 1);
    }

    [Fact]
    public async Task AGateHeldPlannerStartRaisesNoCardNoPlanFlightAndNoFreshStartWhileHeldThenTheClockStartsAtTheRelease()
    {
        Flight();
        (DateTimeOffset, string)? held = (Start, "PIL9 waits to start its planner: the start gate holds it");
        _watch.PlannerGateHeld = _ => held;
        _time.Advance(TimeSpan.FromHours(3));
        await NothingAtLooks();

        // The gate lets the start go: the node stamps the release, and the clock runs from there.
        held = null;
        Admit();
        _time.Advance(_watch.PlanGrace - TimeSpan.FromSeconds(1));
        await _watch.LookAsync(Ct);
        AnyPlanStall().ShouldBeEmpty();
        _ran.ShouldBeEmpty();

        _time.Advance(TimeSpan.FromSeconds(2));
        await _watch.LookAsync(Ct);
        _ran.Single().Verb.ShouldBe(Verbs.PlanFlight);
    }

    [Fact]
    public async Task AnOpenPlanStalledCardIsClosedWhenTheGateHoldsThePlanner()
    {
        Flight();
        _refuse = "PIL9 is planning already";
        _time.Advance(TimeSpan.FromMinutes(11));
        await _watch.LookAsync(Ct);
        Open().Where(c => c.Kind == LegWatch.PlanStalled).ShouldHaveSingleItem();

        _watch.PlannerGateHeld = _ => (_time.GetUtcNow(), "held");
        await _watch.LookAsync(Ct);
        Open().Where(c => c.Kind == LegWatch.PlanStalled).ShouldBeEmpty();
    }

    // The ring raised once a fresh planner was refused, then answered (closed) by the person.
    private async Task AnsweredRing()
    {
        Flight();
        _refuse = "PIL9 is planning already";
        _time.Advance(TimeSpan.FromMinutes(11));
        await _watch.LookAsync(Ct);
        Open().Where(c => c.Kind == LegWatch.PlanStalled && c.Bin == CardBin.Ring).ShouldHaveSingleItem();
        _state.CloseCardsAbout(Verbs.FlightTarget("PIL9"), "answered", LegWatch.PlanStalled);
        _refuse = null;
    }

    private async Task NoRingOverLooks()
    {
        for (var look = 0; look < 4; look++)
        {
            _time.Advance(TimeSpan.FromMinutes(5));
            await _watch.LookAsync(Ct);
            Open().Where(c => c.Kind == LegWatch.PlanStalled).ShouldBeEmpty();
        }
    }

    [Fact]
    public async Task AnAnsweredRingIsNotRaisedAgainForTheSamePlannerSituationOnTheNextSweeps()
    {
        // Nothing holds or queues anything here: the ring is paced from the ring itself, not from the ladder's last act.
        await AnsweredRing();
        await NoRingOverLooks();
        _state.Cards().Count(c => c.Kind == LegWatch.PlanStalled && c.Bin == CardBin.Ring).ShouldBe(1);
    }

    [Fact]
    public async Task AnAnsweredRingWhoseReplanTheGateHoldsIsNotRaisedAgainOnTheNextSweeps()
    {
        await AnsweredRing();
        // The person's "Plan PIL9 again" asked for a planner, and the 5-hour gate holds its start.
        (DateTimeOffset, string)? held = (_time.GetUtcNow(), "PIL9 waits to start its planner: the start gate holds it");
        _watch.PlannerGateHeld = _ => held;
        var ran = _ran.Count;
        await NoRingOverLooks();

        // Restarted, the watch has no ring to pace from: the hold alone keeps it from asking again or ringing.
        _watch = NewWatch();
        _watch.PlannerGateHeld = _ => held;
        await NoRingOverLooks();
        _state.Cards().Count(c => c.Kind == LegWatch.PlanStalled && c.Bin == CardBin.Ring).ShouldBe(1);
        _ran.Count.ShouldBe(ran);
    }

    [Fact]
    public async Task AnAnsweredRingWhoseReplanAdmissionQueuedIsNotRaisedAgainOnTheNextSweeps()
    {
        await AnsweredRing();
        // The person's "Plan PIL9 again" is queued behind the Opus cap.
        _state.UpdateFlight("PIL9", f => f with { Queued = "waiting for an Opus slot: 1 of 1 flying: du1-pil8-plan" });
        var ran = _ran.Count;
        await NoRingOverLooks();

        // Restarted, the watch has no ring to pace from: the queued wait alone keeps it from asking again or ringing.
        _watch = NewWatch();
        await NoRingOverLooks();
        _state.Cards().Count(c => c.Kind == LegWatch.PlanStalled && c.Bin == CardBin.Ring).ShouldBe(1);
        _ran.Count.ShouldBe(ran);
    }

    [Fact]
    public async Task AFreshPlannerTheGateHeldIsToldToFinishOnceReleasedAndTheRingNoLongerSaysItIsHeld()
    {
        Flight();
        (DateTimeOffset, string)? held = null;
        _watch.PlannerGateHeld = _ => held;
        _onPlan = () => held = (_time.GetUtcNow(), "PIL9 waits to start its planner: the start gate holds it");
        _time.Advance(TimeSpan.FromMinutes(11));
        await _watch.LookAsync(Ct);
        _ran.Single().Verb.ShouldBe(Verbs.PlanFlight);
        _time.Advance(TimeSpan.FromHours(2));
        await _watch.LookAsync(Ct);

        // The gate lets it go: the sweep starts the planner, which answers once and goes idle with no legs.
        held = null;
        Admit();
        var released = _time.GetUtcNow();
        Planner(SessionState.Idle, released + TimeSpan.FromMinutes(1), startedAt: released);
        _watch.StartedPlanner = _ => ("e5f6a7b8", released);
        _time.Advance(TimeSpan.FromMinutes(1) + _watch.IdleGrace + TimeSpan.FromSeconds(1));
        await _watch.LookAsync(Ct);

        // The held start was not the ladder's fresh-planner step: the planner it started is told to finish first.
        Handled().ShouldHaveSingleItem().Title.ShouldBe("PIL9's planner was told to hand in its legs");
        Open().Where(c => c.Bin == CardBin.Ring).ShouldBeEmpty();

        _time.Advance(_watch.IdleGrace + TimeSpan.FromSeconds(1));
        await _watch.LookAsync(Ct);
        var ring = Open().Where(c => c.Bin == CardBin.Ring).ShouldHaveSingleItem();
        ring.Detail.ShouldBe("the node told the idle planner to finish, and the flight still has no legs");
        _ran.Count(c => c.Verb == Verbs.PlanFlight).ShouldBe(1);
    }

    [Fact]
    public async Task AFreshPlannerTheGateHoldsAfterANodeRestartIsNotCalledStartedAfresh()
    {
        // After a restart the node has forgotten the gate's hold: the watch's plan-flight is held, and answers Ok with the held words.
        Flight();
        (DateTimeOffset, string)? held = null;
        _watch.PlannerGateHeld = _ => held;
        _onPlan = () => held = (_time.GetUtcNow(), "PIL9 waits to start its planner: the start gate holds it");
        _time.Advance(TimeSpan.FromMinutes(11));
        await _watch.LookAsync(Ct);

        _ran.Single().Verb.ShouldBe(Verbs.PlanFlight);
        AnyPlanStall().ShouldBeEmpty();
        await NoRingOverLooks();
        _ran.Count.ShouldBe(1);
        AnyPlanStall().ShouldAllBe(c => c.Title != "PIL9's planner started afresh");
    }

    [Fact]
    public async Task AFreshPlannerWhoseCommandWaitsForALockIsNotCalledStartedAfresh()
    {
        Flight();
        _waiting = "waiting for merge flight/PIL8 (since 09:10:00)";
        _time.Advance(TimeSpan.FromMinutes(11));
        await _watch.LookAsync(Ct);

        _ran.Single().Verb.ShouldBe(Verbs.PlanFlight);
        Handled().ShouldBeEmpty();
        AnyPlanStall().ShouldAllBe(c => c.Title != "PIL9's planner started afresh");

        // The command starts its planner by itself once the lock is free: it keeps the fresh-planner step, so the next sweep does not ask again.
        _time.Advance(_watch.IdleGrace + TimeSpan.FromSeconds(1));
        await _watch.LookAsync(Ct);
        _ran.Count(c => c.Verb == Verbs.PlanFlight).ShouldBe(1);
    }

    private void SecondPlanner(SessionState state, DateTimeOffset startedAt) => _state.PutSession(new SessionRow
    {
        Id = "a1b2c3d4", SessionId = "a1b2c3d4-0000-4000-8000-000000000000", Name = "du1-pil9-plan", Kind = SessionKind.Background,
        Cwd = "/r/pil9", Role = SessionRole.Planner, Flight = "PIL9", ContextTokens = 1000, ContextWindow = 200_000,
        State = state, SpendWeighted = 0, LastResponseAt = startedAt + TimeSpan.FromMinutes(1), StartedAt = startedAt,
    });

    // #1929: the ladder's plan-flight was held or queued, the sweep started the planner later, and it ended: that was the one fresh planner.
    private async Task TheLaterStartedFreshPlannerEndsWithNoThirdPlanFlight(Action hold, Action release)
    {
        Flight();
        Planner(SessionState.Ended, Start);
        _onPlan = hold;
        _time.Advance(TimeSpan.FromMinutes(11));
        await _watch.LookAsync(Ct);
        _ran.Count(c => c.Verb == Verbs.PlanFlight).ShouldBe(1);

        _time.Advance(TimeSpan.FromHours(2));
        release();
        var released = _time.GetUtcNow();
        SecondPlanner(SessionState.Working, released);
        _watch.StartedPlanner = _ => ("a1b2c3d4", released);
        _time.Advance(TimeSpan.FromMinutes(2));
        await _watch.LookAsync(Ct);
        AnyPlanStall().Where(c => c.Bin == CardBin.Ring).ShouldBeEmpty();

        SecondPlanner(SessionState.Ended, released);
        _time.Advance(_watch.IdleGrace + TimeSpan.FromSeconds(1));
        await _watch.LookAsync(Ct);
        _time.Advance(_watch.IdleGrace + TimeSpan.FromSeconds(1));
        await _watch.LookAsync(Ct);

        var ring = Open().Where(c => c.Kind == LegWatch.PlanStalled && c.Bin == CardBin.Ring).ShouldHaveSingleItem();
        ring.Choices.ShouldContain(c => c.Verb == Verbs.PlanFlight);
        _ran.Count(c => c.Verb == Verbs.PlanFlight).ShouldBe(1);
    }

    [Fact]
    public async Task AFreshPlannerAdmissionQueuedThatStartedAndEndedRingsWithNoThirdPlanFlight()
    {
        await TheLaterStartedFreshPlannerEndsWithNoThirdPlanFlight(
            () => _state.UpdateFlight("PIL9", f => f with { Queued = "waiting for the repo pilot: PIL8 holds it" }),
            Admit);
    }

    [Fact]
    public async Task AFreshPlannerTheGateHeldThatStartedAndEndedRingsWithNoThirdPlanFlight()
    {
        (DateTimeOffset, string)? held = null;
        _watch.PlannerGateHeld = _ => held;
        await TheLaterStartedFreshPlannerEndsWithNoThirdPlanFlight(
            () => held = (_time.GetUtcNow(), "PIL9 waits to start its planner: the start gate holds it"),
            () => { held = null; Admit(); });
    }
}
