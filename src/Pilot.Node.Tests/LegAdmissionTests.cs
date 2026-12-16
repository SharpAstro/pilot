using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// Admission wired into the starts the node makes: the Opus cap, the one-flight-per-repo mode and the priority label, each showing
/// as a queued reason on the row (never a ring or a stall) and starting by itself on the sweep once a slot frees.
/// </summary>
/// <remarks>Slow: every test starts legs of real flights in worktrees (2 to 9 s each run alone, up to 21.8 s under load).</remarks>
[Trait("Category", "Slow")]
public sealed class LegAdmissionTests : LegCommanderTestsBase
{
    private void Settings(int cap, bool oneFlightPerRepo = false)
    {
        var settings = NodeSettings.With(new NodeSettings(), "opus-cap", [cap.ToString()]).Settings.ShouldNotBeNull();
        settings = NodeSettings.With(settings, "worker-range", ["opus"]).Settings.ShouldNotBeNull();
        settings = NodeSettings.With(settings, "one-flight-per-repo", [oneFlightPerRepo ? "on" : "off"]).Settings.ShouldNotBeNull();
        _legs.Models = new RoleModels(settings);
    }

    private void OtherOpus(string name, SessionState state = SessionState.Working, string? model = null) =>
        _state.PutSession(new SessionRow
        {
            Id = name[^8..], SessionId = name[^8..] + "-0000-4000-8000-000000000000", Name = name, Kind = SessionKind.Background, Cwd = "/elsewhere",
            Role = SessionRole.Worker, Model = model, ContextTokens = 0, ContextWindow = 200_000, State = state, SpendWeighted = 0, StartedAt = DateTimeOffset.UtcNow,
        });

    private async Task<FlightRow> Flight(int issue, string leg)
    {
        (await _flights.RunAsync(new CommandRequest { Verb = Verbs.CreateFlight, Target = Verbs.RepoTarget(Repo), Args = [issue.ToString(), "Work"], Who = "tests" }, Ct)).Ok.ShouldBeTrue();
        var code = $"TIA{issue}";
        (await Leg(Verbs.PlanLeg, $"flight/{code}", $"name={leg}", "goal=Do it", "done-when=It is done")).Ok.ShouldBeTrue();
        return _state.Flights().Single(f => f.Code == code);
    }

    private LegRow Leg1(string code, string name) => _state.Legs(code).Single(l => l.Name == name);

    private void NoRings() => _state.Cards(openOnly: true).Where(c => c.Bin == CardBin.Ring).ShouldBeEmpty();

    [Fact]
    public async Task AtTheOpusCapALegStartWaitsWithItsWhyOnTheLegAndStartsByItselfOnTheSweepOnceTheSlotFrees()
    {
        Settings(cap: 1);
        await Flight(1, "one");
        OtherOpus("du1-other-worker");

        (await Leg(Verbs.StartLeg, Verbs.LegTarget("TIA1", "one"))).Ok.ShouldBeTrue();

        _workers.Started.ShouldBeEmpty();
        var queued = Leg1("TIA1", "one");
        queued.State.ShouldBe(LegState.Planned);
        queued.Queued.ShouldNotBeNull().ShouldStartWith("waiting for an Opus slot: 1 of 1 flying: du1-other-worker");
        FlightWaiting.LegState(queued).ShouldStartWith("queued: waiting for an Opus slot");
        NoRings();

        // Still full: the sweep asks again and changes nothing.
        await _legs.AdvanceAllAsync(Ct);
        _workers.Started.ShouldBeEmpty();
        NoRings();

        // The other session ends: the sweep starts the leg, with no one asking again.
        OtherOpus("du1-other-worker", SessionState.Ended);
        await _legs.AdvanceAllAsync(Ct);

        _workers.Started.ShouldHaveSingleItem().Name.ShouldBe("du1-tia1-one");
        var flying = Leg1("TIA1", "one");
        flying.State.ShouldBe(LegState.Flying);
        flying.Queued.ShouldBeNull();
        // PIL1321: the end of the wait is stamped on the flight, for the CI red clock.
        _state.Flights().Single().AdmittedAt.ShouldNotBeNull();
    }

    [Fact]
    public async Task ALegThatNeverWaitedLeavesNoAdmissionStamp()
    {
        Settings(cap: 0);
        await Flight(1, "one");

        (await Leg(Verbs.StartLeg, Verbs.LegTarget("TIA1", "one"))).Ok.ShouldBeTrue();

        _state.Flights().Single().AdmittedAt.ShouldBeNull();
    }

    [Fact]
    public async Task ASessionCountsAsOpusByTheModelItIsStartedWithSoALegOnSonnetStartsAtTheCap()
    {
        Settings(cap: 1);
        await Flight(1, "one");
        OtherOpus("du1-other-worker");
        _state.PutLeg(Leg1("TIA1", "one") with { Model = "sonnet" });

        (await Leg(Verbs.StartLeg, Verbs.LegTarget("TIA1", "one"))).Ok.ShouldBeTrue();

        _workers.Started.ShouldHaveSingleItem().Model.ShouldBe("sonnet");
        Leg1("TIA1", "one").Queued.ShouldBeNull();
    }

    [Fact]
    public async Task APlannerAtTheOpusCapIsQueuedOnItsFlightAndStartsOnTheSweepAndIsNotAStall()
    {
        Settings(cap: 1);
        (await _flights.RunAsync(new CommandRequest { Verb = Verbs.CreateFlight, Target = Verbs.RepoTarget(Repo), Args = ["1", "Work"], Who = "tests" }, Ct)).Ok.ShouldBeTrue();
        OtherOpus("du1-other-worker");

        (await Leg(Verbs.PlanFlight, "flight/TIA1")).Ok.ShouldBeTrue();

        _workers.Started.ShouldBeEmpty();
        _state.Flights().Single().Queued.ShouldNotBeNull().ShouldStartWith("waiting for an Opus slot");
        var queued = _state.Flights().Single();
        queued.QueuedBehind.ShouldBe("du1-other-worker");
        var since = queued.QueuedSince.ShouldNotBeNull();
        NoRings();

        // A sweep that still waits keeps the start of the wait.
        await _legs.AdvanceAllAsync(Ct);
        _state.Flights().Single().QueuedSince.ShouldBe(since);

        OtherOpus("du1-other-worker", SessionState.Ended);
        await _legs.AdvanceAllAsync(Ct);

        _workers.Started.ShouldHaveSingleItem().Name.ShouldBe("du1-tia1-plan");
        _state.Flights().Single().Queued.ShouldBeNull();
        _state.Flights().Single().QueuedSince.ShouldBeNull();
        _state.Flights().Single().QueuedBehind.ShouldBeNull();
        _state.Flights().Single().AdmittedAt.ShouldNotBeNull();
    }

    [Fact]
    public async Task APlannerQueuedBehindTheHolderOfItsRepoKeepsWhoAndSinceUntilAdmitted()
    {
        Settings(cap: 0, oneFlightPerRepo: true);
        await Flight(1, "one");
        await Flight(2, "two");
        (await Leg(Verbs.StartLeg, Verbs.LegTarget("TIA1", "one"))).Ok.ShouldBeTrue();

        (await Leg(Verbs.PlanFlight, "flight/TIA2")).Ok.ShouldBeTrue();

        var queued = _state.Flights().Single(f => f.Code == "TIA2");
        queued.Queued.ShouldNotBeNull().ShouldContain("TIA1 holds it");
        queued.QueuedBehind.ShouldBe("TIA1");
        var since = queued.QueuedSince.ShouldNotBeNull();
        await _legs.AdvanceAllAsync(Ct);
        _state.Flights().Single(f => f.Code == "TIA2").QueuedSince.ShouldBe(since);

        _state.PutLeg(Leg1("TIA1", "one") with { State = LegState.Done, FinishedAt = DateTimeOffset.UtcNow });
        await _legs.AdvanceAllAsync(Ct);

        var admitted = _state.Flights().Single(f => f.Code == "TIA2");
        admitted.Queued.ShouldBeNull();
        admitted.QueuedSince.ShouldBeNull();
        admitted.QueuedBehind.ShouldBeNull();
        admitted.AdmittedAt.ShouldNotBeNull();
    }

    [Fact]
    public async Task WithOneFlightPerRepoASecondFlightOfTheSameRepoWaitsUntilTheFirstsLegEndsAndOnlyOneStartsAtATime()
    {
        Settings(cap: 0, oneFlightPerRepo: true);
        await Flight(1, "one");
        await Flight(2, "two");

        (await Leg(Verbs.StartLeg, Verbs.LegTarget("TIA1", "one"))).Ok.ShouldBeTrue();
        (await Leg(Verbs.StartLeg, Verbs.LegTarget("TIA2", "two"))).Ok.ShouldBeTrue();

        _workers.Started.ShouldHaveSingleItem().Name.ShouldBe("du1-tia1-one");
        Leg1("TIA2", "two").Queued.ShouldNotBeNull().ShouldContain("waiting for the repo tianwen: TIA1 holds it");
        NoRings();

        // The first leg ends (its worker is gone and the leg done): the sweep starts the second flight's leg.
        _state.PutLeg(Leg1("TIA1", "one") with { State = LegState.Done, FinishedAt = DateTimeOffset.UtcNow });
        await _legs.AdvanceAllAsync(Ct);

        _workers.Started.Select(w => w.Name).ShouldContain("du1-tia2-two");
        Leg1("TIA2", "two").Queued.ShouldBeNull();
    }

    [Fact]
    public async Task APriorityFlightStartsAtTheCapAndTheRepoHoldAndTakingTheLabelOffPutsItBackUnderTheRules()
    {
        Settings(cap: 1, oneFlightPerRepo: true);
        await Flight(1, "one");
        OtherOpus("du1-other-worker");
        _state.UpdateFlight("TIA1", f => f with { GitHubLabel = PilotMarks.Priority });

        (await Leg(Verbs.StartLeg, Verbs.LegTarget("TIA1", "one"))).Ok.ShouldBeTrue();

        _workers.Started.ShouldHaveSingleItem().Name.ShouldBe("du1-tia1-one");
        Leg1("TIA1", "one").Queued.ShouldBeNull();

        // Another flight with no label waits, for the cap and for the repo the priority flight holds.
        await Flight(2, "two");
        (await Leg(Verbs.StartLeg, Verbs.LegTarget("TIA2", "two"))).Ok.ShouldBeTrue();
        _workers.Started.Count.ShouldBe(1);
        Leg1("TIA2", "two").Queued.ShouldNotBeNull();

        // Marked priority on its issue (read at the start): it goes at once.
        var git = _git;
        var flights = new FlightCommander(_state, new Planes(git), TimeProvider.System, _workers, _github);
        var legs = new LegCommander(_state, _workers, _checks, _github, git, new Planes(git), flights,
            new NodeOptions(Path.Combine(_root, "node2.sock"), Path.Combine(_root, "data2"), MachinePrefix: "DU1"), TimeProvider.System) { Models = _legs.Models };
        _github.SetIssueLabels(2, PilotMarks.Priority);
        (await legs.RunAsync(new CommandRequest { Verb = Verbs.StartLeg, Target = Verbs.LegTarget("TIA2", "two"), Who = "tests" }, Ct)).Ok.ShouldBeTrue();
        _workers.Started.Select(w => w.Name).ShouldContain("du1-tia2-two");
        Leg1("TIA2", "two").Queued.ShouldBeNull();
    }

    [Fact]
    public async Task AFlightAdmittedToBreakACycleRaisesOneCardNamingBothFlights()
    {
        Settings(cap: 0, oneFlightPerRepo: true);
        await Flight(1, "one");
        await Flight(2, "two");
        // TIA1 flies and waits for TIA2 to land; TIA2 waits for the repo TIA1 holds: neither can go until TIA2 gives way.
        _state.PutSession(new SessionRow
        {
            Id = "aaaa0001", SessionId = "aaaa0001-0000-4000-8000-000000000000", Name = "du1-tia1-one", Kind = SessionKind.Background, Cwd = "/r", Role = SessionRole.Worker,
            Flight = "TIA1", ContextTokens = 0, ContextWindow = 200_000, State = SessionState.Working, SpendWeighted = 0, StartedAt = DateTimeOffset.UtcNow,
        });
        // A flight holds its repo only while a step of it runs (#1521): TIA1's leg flies, so its worker's row is a step that runs.
        _state.PutLeg(Leg1("TIA1", "one") with { State = LegState.Flying, Worker = "du1-tia1-one", StartedAt = DateTimeOffset.UtcNow });
        _state.UpdateFlight("TIA1", f => f with { Connections = ["TIA2"] });

        (await Leg(Verbs.StartLeg, Verbs.LegTarget("TIA2", "two"))).Ok.ShouldBeTrue();

        _workers.Started.ShouldHaveSingleItem().Name.ShouldBe("du1-tia2-two");
        var card = _state.Cards().Where(c => c.Kind == AdmissionGate.CycleKind).ShouldHaveSingleItem();
        card.Bin.ShouldBe(CardBin.Handled);
        card.Title.ShouldContain("TIA1 waits for TIA2 to land");
        card.Title.ShouldContain("TIA2 for the repo");
        card.Title.ShouldContain("TIA2 starts to break the wait");
    }

    // A worker row of a flight, still listed (Idle) though the step it belonged to may be over: the tracker lists a session until the node ends it.
    private void ListIdle(string name, string flight, SessionRole role, string? leg = null) =>
        _state.PutSession(new SessionRow
        {
            Id = name[^8..], SessionId = name[^8..] + "-0000-4000-8000-000000000000", Name = name, Kind = SessionKind.Background, Cwd = "/elsewhere", Role = role,
            Flight = flight, Leg = leg, ContextTokens = 5_000, LastResponseAt = DateTimeOffset.UtcNow, ContextWindow = 200_000, State = SessionState.Idle, SpendWeighted = 0, StartedAt = DateTimeOffset.UtcNow,
        });

    [Fact]
    public async Task APlannerWhosePlanIsSaidIsNoHolderSoAnotherFlightsFlyingLegKeepsTheRepoAndItsStartWaits()
    {
        // DE1 node.log 07:18:48: PIL1514's first leg was admitted while PIL1518's review-notes leg flew, because PIL1514's idle planner
        // (plan said, ended only at 07:19:21) made it a holder and the older holder goes first.
        Settings(cap: 0, oneFlightPerRepo: true);
        await Flight(1, "one");
        await Flight(2, "two");
        (await Leg(Verbs.StartLeg, Verbs.LegTarget("TIA2", "two"))).Ok.ShouldBeTrue();
        _workers.Started.ShouldHaveSingleItem().Name.ShouldBe("du1-tia2-two");
        _state.UpdateFlight("TIA1", f => f with { PlannedLegs = 1 });
        ListIdle("du1-tia1-plan", "TIA1", SessionRole.Planner);

        (await Leg(Verbs.StartLeg, Verbs.LegTarget("TIA1", "one"))).Ok.ShouldBeTrue();

        _workers.Started.ShouldHaveSingleItem().Name.ShouldBe("du1-tia2-two");
        Leg1("TIA1", "one").Queued.ShouldNotBeNull().ShouldContain("TIA2 holds it");
        NoRings();
    }

    [Fact]
    public async Task ADoneLegsWorkerStillListedDoesNotLetItsFlightsNextLegPassAnOlderFlightQueuedForTheRepo()
    {
        // DE1 node.log 07:26:09: PIL1514's next leg was admitted while its done worker ace10a50 was still listed (removed 07:27:31),
        // the older PIL1518's queued review waiting behind it.
        Settings(cap: 0, oneFlightPerRepo: true);
        await Flight(1, "one");
        await Flight(2, "two");
        (await Leg(Verbs.StartLeg, Verbs.LegTarget("TIA2", "two"))).Ok.ShouldBeTrue();
        (await Leg(Verbs.StartLeg, Verbs.LegTarget("TIA1", "one"))).Ok.ShouldBeTrue();
        Leg1("TIA1", "one").Queued.ShouldNotBeNull().ShouldContain("TIA2 holds it");
        (await Leg(Verbs.PlanLeg, "flight/TIA2", "name=three", "goal=Then this", "done-when=It is done")).Ok.ShouldBeTrue();

        // TIA2's leg is done, its worker's row stays listed Idle: its next start is ranked against TIA1's, which is older.
        _state.PutLeg(Leg1("TIA2", "two") with { State = LegState.Done, FinishedAt = DateTimeOffset.UtcNow });
        ListIdle("du1-tia2-two", "TIA2", SessionRole.Worker, "two");
        // 'anyway' skips the validator a leg with an earlier leg starts first (it is no worker start, and asks no admission): this is the worker's start.
        (await Leg(Verbs.StartLeg, Verbs.LegTarget("TIA2", "three"), "anyway")).Ok.ShouldBeTrue();

        _workers.Started.Select(w => w.Name).ShouldNotContain("du1-tia2-three");
        Leg1("TIA2", "three").Queued.ShouldNotBeNull().ShouldContain("TIA1");

        await _legs.AdvanceAllAsync(Ct);

        _workers.Started.Select(w => w.Name).ShouldContain("du1-tia1-one");
        Leg1("TIA1", "one").Queued.ShouldBeNull();
        _workers.Started.Select(w => w.Name).ShouldNotContain("du1-tia2-three");
        NoRings();
    }

    [Fact]
    public async Task AGoAroundOfAFailedLegWaitsBehindAnOlderFlightQueuedForTheRepoWhileItsOldWorkerIsStillListed()
    {
        // DE1 node.log 07:39:23: PIL1514's go-around of its failed leg was admitted the same way, with the failed leg's worker still listed.
        Settings(cap: 0, oneFlightPerRepo: true);
        await Flight(1, "one");
        await Flight(2, "two");
        (await Leg(Verbs.StartLeg, Verbs.LegTarget("TIA2", "two"))).Ok.ShouldBeTrue();
        (await Leg(Verbs.StartLeg, Verbs.LegTarget("TIA1", "one"))).Ok.ShouldBeTrue();
        Leg1("TIA1", "one").Queued.ShouldNotBeNull().ShouldContain("TIA2 holds it");

        _state.PutLeg(Leg1("TIA2", "two") with { State = LegState.Failed, FinishedAt = DateTimeOffset.UtcNow });
        ListIdle("du1-tia2-two", "TIA2", SessionRole.Worker, "two");
        var answer = await Leg(Verbs.GoAround, Verbs.LegTarget("TIA2", "two"), "the check failed");
        answer.Ok.ShouldBeTrue();
        // The answer says the round waits and for what, not that it started.
        answer.Made.ShouldNotBeNull().ShouldContain("TIA2/two goes around once admission lets it");
        answer.Made.ShouldContain("TIA1");

        // Nothing was done to the leg: no worker started, the count not taken, the wait on the flight.
        _workers.Started.ShouldHaveSingleItem().Name.ShouldBe("du1-tia2-two");
        Leg1("TIA2", "two").State.ShouldBe(LegState.Failed);
        Leg1("TIA2", "two").GoArounds.ShouldBe(0);
        _state.Flights().Single(f => f.Code == "TIA2").Queued.ShouldNotBeNull().ShouldContain("TIA1");

        await _legs.AdvanceAllAsync(Ct);

        _workers.Started.Select(w => w.Name).ShouldContain("du1-tia1-one");
        Leg1("TIA2", "two").State.ShouldBe(LegState.Failed);
        NoRings();

        // TIA1's leg done: the go-around goes by itself on the next sweep.
        _state.PutLeg(Leg1("TIA1", "one") with { State = LegState.Done, FinishedAt = DateTimeOffset.UtcNow });
        await _legs.AdvanceAllAsync(Ct);

        Leg1("TIA2", "two").State.ShouldBe(LegState.Flying);
        Leg1("TIA2", "two").GoArounds.ShouldBe(1);
        _state.Flights().Single(f => f.Code == "TIA2").Queued.ShouldBeNull();
    }

    [Fact]
    public async Task AFlightsOlderWaitGivesWayToItsQueuedLegsOwnReasonOnTheSweep()
    {
        // pilot #1500: SE1's PIL1396 read "PIL1459 on DE1 holds it" (landed) on its flight line while its queued leg named PIL1464.
        Settings(cap: 0, oneFlightPerRepo: true);
        await Flight(1, "one");
        await Flight(2, "two");
        (await Leg(Verbs.StartLeg, Verbs.LegTarget("TIA1", "one"))).Ok.ShouldBeTrue();
        (await Leg(Verbs.StartLeg, Verbs.LegTarget("TIA2", "two"))).Ok.ShouldBeTrue();
        Leg1("TIA2", "two").Queued.ShouldNotBeNull().ShouldContain("TIA1 holds it");
        // A wait left on the flight by an earlier start that nobody asks any more, naming a holder that has landed since.
        _state.UpdateFlight("TIA2", f => f with { Queued = "waiting for the repo tianwen: TIA9 holds it (a leg is flying)", QueuedSince = DateTimeOffset.UtcNow.AddHours(-1) });
        FlightPhases.QueuedWhy(_state.Flights().Single(f => f.Code == "TIA2"), _state.Legs("TIA2")).ShouldNotBeNull().ShouldContain("TIA9");

        await _legs.AdvanceAllAsync(Ct);

        var flight = _state.Flights().Single(f => f.Code == "TIA2");
        (flight.Queued, flight.QueuedSince, flight.QueuedBehind).ShouldBe((null, null, null));
        // The leg still waits for TIA1, whose leg flies, and that is what the flight's line says now.
        Leg1("TIA2", "two").Queued.ShouldNotBeNull().ShouldContain("TIA1 holds it");
        FlightPhases.QueuedWhy(flight, _state.Legs("TIA2")).ShouldNotBeNull().ShouldContain("TIA1 holds it");
        _workers.Started.Select(w => w.Name).ShouldNotContain("du1-tia2-two");
        NoRings();
    }

    [Fact]
    public async Task AFlightWhoseOnlyStepLeftIsItsReviewGoesBeforeAnOlderFlightsGoAround()
    {
        // TIA1 is older and its failed leg goes around; TIA2 is younger with its legs done, its PR open and its review queued.
        Settings(cap: 0, oneFlightPerRepo: true);
        await Flight(1, "one");
        await Flight(2, "two");
        _state.PutLeg(Leg1("TIA1", "one") with { State = LegState.Failed, FinishedAt = DateTimeOffset.UtcNow });
        _state.PutLeg(Leg1("TIA2", "two") with { State = LegState.Done, FinishedAt = DateTimeOffset.UtcNow });
        _state.UpdateFlight("TIA2", f => f with { PullRequest = 7, Queued = "waiting for the repo tianwen", QueuedSince = DateTimeOffset.UtcNow });

        (await Leg(Verbs.GoAround, Verbs.LegTarget("TIA1", "one"), "the check failed")).Ok.ShouldBeTrue();

        _workers.Started.ShouldBeEmpty();
        _state.Flights().Single(f => f.Code == "TIA1").Queued.ShouldNotBeNull().ShouldContain("TIA2 goes first (only its review is left)");
        Leg1("TIA1", "one").GoArounds.ShouldBe(0);
        NoRings();
    }

    [Fact]
    public async Task SayingPlannedRecordsWhenSoALaterPlannerIsToldFromThePlanThatWasSaid()
    {
        Settings(cap: 0, oneFlightPerRepo: true);
        await Flight(1, "one");
        _state.Flights().Single().PlanSaidAt.ShouldBeNull();

        (await Leg(Verbs.Planned, "flight/TIA1", "one leg")).Ok.ShouldBeTrue();

        _state.Flights().Single().PlanSaidAt.ShouldNotBeNull();
    }

}
