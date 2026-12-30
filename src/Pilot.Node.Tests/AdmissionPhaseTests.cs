using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The one rule that says whether a flight holds its repo (#1521): it holds it only while a step of it runs. Pure: rows in memory, no node,
/// no process, no git. Each case is a shape of DE1's node.log of 2026-12-01 (PIL1514's idle planner, its done worker, a validator).
/// </summary>
public sealed class AdmissionPhaseTests
{
    private static readonly AdmissionRole[] NoStarts = [];

    private static FlightRow Flight(FlightState state = FlightState.Flying, int? plannedLegs = null, ReviewState? review = null, string? queued = null, string code = "PIL1")
    {
        return new FlightRow
        {
            Code = code, Repo = "pilot", RepoPath = "/work/pilot", Issue = 1, Branch = $"flight/{code}", Worktree = $"/work/{code}", Base = "origin/main",
            State = state, CreatedAt = DateTimeOffset.UtcNow, PlannedLegs = plannedLegs, Queued = queued,
            Review = review is { } r ? new ReviewRow { State = r, Reviewer = $"de1-{code}-review", StartedAt = DateTimeOffset.UtcNow } : null,
        };
    }

    private static SessionRow Session(SessionRole role, string name, string? leg = null, string code = "PIL1") => new()
    {
        Id = name[^4..], SessionId = name, Name = name, Kind = SessionKind.Background, Cwd = "/elsewhere", Role = role, Flight = code, Leg = leg, State = SessionState.Idle,
        ContextTokens = 5_000, ContextWindow = 200_000, SpendWeighted = 0, StartedAt = DateTimeOffset.UtcNow,
    };

    private static LegRow Leg(LegState state, string name = "one", string? worker = null, string? queued = null, string code = "PIL1") =>
        new() { Flight = code, Name = name, Order = 1, Goal = "g", DoneWhen = "d", State = state, Worker = worker, Queued = queued };

    [Fact]
    public void AFlyingLegWhoseWorkerIsIdleHoldsTheRepo() =>
        AdmissionPhases.Of(Flight(plannedLegs: 1), [Session(SessionRole.Worker, "de1-pil1-one", "one")], [Leg(LegState.Flying)], NoStarts, asking: false).ShouldBe(AdmissionPhase.Flying);

    [Fact]
    public void AFlyingLegWhoseWorkerWaitsHoldsNothing()
    {
        // #1211: PIL1192's leg waited until the next morning and held pilot from PIL1205 and PIL1208 for 21 hours.
        var waiting = Leg(LegState.Flying, worker: "de1-pil1-one") with { Wait = new LegWait { Until = DateTimeOffset.UtcNow.AddHours(10), Since = DateTimeOffset.UtcNow, Why = "the library's release" } };

        AdmissionPhases.Of(Flight(plannedLegs: 1), [Session(SessionRole.Worker, "de1-pil1-one", "one")], [waiting], NoStarts, asking: false).ShouldBe(AdmissionPhase.Held);
        // Its wake asks, as a start does: the flight is then ready, ranked against the others queued for the repo.
        AdmissionPhases.Of(Flight(plannedLegs: 1), [Session(SessionRole.Worker, "de1-pil1-one", "one")], [waiting with { Queued = "waiting for the repo pilot" }], NoStarts, asking: false).ShouldBe(AdmissionPhase.Ready);
        // A leg beside it that flies still holds.
        AdmissionPhases.Of(Flight(plannedLegs: 2), [Session(SessionRole.Worker, "de1-pil1-one", "one")], [waiting, Leg(LegState.Flying, "two")], NoStarts, asking: false).ShouldBe(AdmissionPhase.Flying);
    }

    [Fact]
    public void ADoneLegsWorkerStillListedHoldsNothing() =>
        // node.log 07:26:09: PIL1514's done worker ace10a50 was listed until 07:27:31 and made it the holder.
        AdmissionPhases.Of(Flight(plannedLegs: 2, queued: "waiting"), [Session(SessionRole.Worker, "de1-pil1-one", "one")], [Leg(LegState.Done), Leg(LegState.Planned, "two")], NoStarts, asking: false)
            .ShouldBe(AdmissionPhase.Ready);

    [Fact]
    public void ADoneLegsWorkerStillListedOfAFlightWithNothingQueuedIsHeld() =>
        AdmissionPhases.Of(Flight(plannedLegs: 1), [Session(SessionRole.Worker, "de1-pil1-one", "one")], [Leg(LegState.Done)], NoStarts, asking: false).ShouldBe(AdmissionPhase.Held);

    [Fact]
    public void AnAskingFlightWithOnlyAStaleWorkerIsReady() =>
        AdmissionPhases.Of(Flight(plannedLegs: 2), [Session(SessionRole.Worker, "de1-pil1-one", "one")], [Leg(LegState.Done), Leg(LegState.Planned, "two")], NoStarts, asking: true)
            .ShouldBe(AdmissionPhase.Ready);

    [Fact]
    public void AValidatorOfAPlannedLegHoldsNothing() =>
        // A validator's Leg is '<leg>-validator': it names no leg row, so the flight's own legs decide, and none of them flies.
        AdmissionPhases.Of(Flight(plannedLegs: 2, queued: "waiting"), [Session(SessionRole.Worker, "de1-pil1-two-validator", "two-validator")], [Leg(LegState.Done), Leg(LegState.Planned, "two")], NoStarts, asking: false)
            .ShouldBe(AdmissionPhase.Ready);

    [Fact]
    public void AValidatorBesideAFlyingLegDoesNotMakeItMoreThanFlying() =>
        AdmissionPhases.Of(Flight(plannedLegs: 2), [Session(SessionRole.Worker, "de1-pil1-two-validator", "two-validator")], [Leg(LegState.Flying), Leg(LegState.Planned, "two")], NoStarts, asking: false)
            .ShouldBe(AdmissionPhase.Flying);

    [Fact]
    public void APlannerWhosePlanIsSaidHoldsNothing() =>
        // node.log 07:18:48: PIL1514's idle planner (plan said, ended only at 07:19:21) made it the older holder.
        AdmissionPhases.Of(Flight(plannedLegs: 3), [Session(SessionRole.Planner, "de1-pil1-plan")], [Leg(LegState.Planned)], NoStarts, asking: true).ShouldBe(AdmissionPhase.Ready);

    [Fact]
    public void APlannerStillPlanningHoldsTheRepo() =>
        AdmissionPhases.Of(Flight(plannedLegs: null), [Session(SessionRole.Planner, "de1-pil1-plan")], [], NoStarts, asking: false).ShouldBe(AdmissionPhase.Flying);

    [Fact]
    public void AFreshPlannerOfAFlightThatAlreadyHasAPlanStillHoldsTheRepo()
    {
        // A design replan, an overlap answer or plan-flight on a flight with legs starts a planner while PlannedLegs is still set from the first plan.
        var said = DateTimeOffset.UtcNow.AddHours(-1);
        var flight = Flight(plannedLegs: 2) with { PlanSaidAt = said };
        var fresh = Session(SessionRole.Planner, "de1-pil1-plan") with { StartedAt = said.AddMinutes(30) };
        AdmissionPhases.Of(flight, [fresh], [Leg(LegState.Done), Leg(LegState.Planned, "two")], NoStarts, asking: false).ShouldBe(AdmissionPhase.Flying);
    }

    [Fact]
    public void ThePlannerThatSaidThePlanHoldsNothingOnceTheTimeIsRecorded()
    {
        var said = DateTimeOffset.UtcNow.AddMinutes(-5);
        var flight = Flight(plannedLegs: 2) with { PlanSaidAt = said };
        var old = Session(SessionRole.Planner, "de1-pil1-plan") with { StartedAt = said.AddMinutes(-20) };
        AdmissionPhases.Of(flight, [old], [Leg(LegState.Done), Leg(LegState.Planned, "two")], NoStarts, asking: true).ShouldBe(AdmissionPhase.Ready);
    }

    [Fact]
    public void AFlightWhoseFreshPlannerRunsHoldsTheRepoEvenWithItsLegsDoneAndItsPrOpen()
    {
        // All legs done and a PR open reads ReviewNext; a planner running on it still holds, so the flight is a holder and not only a waiting review.
        var said = DateTimeOffset.UtcNow.AddHours(-1);
        var flight = Flight(plannedLegs: 1) with { PlanSaidAt = said, PullRequest = 7 };
        var fresh = Session(SessionRole.Planner, "de1-pil1-plan") with { StartedAt = said.AddMinutes(30) };
        AdmissionPhases.Of(flight, [fresh], [Leg(LegState.Done)], NoStarts, asking: false).ShouldBe(AdmissionPhase.Flying);
    }

    [Fact]
    public void AReviewerReviewingHoldsTheRepo() =>
        AdmissionPhases.Of(Flight(plannedLegs: 1, review: ReviewState.Reviewing), [Session(SessionRole.Reviewer, "de1-pil1-review")], [Leg(LegState.Done)], NoStarts, asking: false)
            .ShouldBe(AdmissionPhase.InReview);

    [Theory]
    [InlineData(ReviewState.Passed)]
    [InlineData(ReviewState.Changes)]
    public void AReviewerPastItsVerdictHoldsNothing(ReviewState verdict) =>
        AdmissionPhases.Of(Flight(plannedLegs: 1, review: verdict), [Session(SessionRole.Reviewer, "de1-pil1-review")], [Leg(LegState.Done)], NoStarts, asking: false)
            .ShouldBe(AdmissionPhase.Held);

    [Fact]
    public void AFixerHoldsTheRepo() =>
        AdmissionPhases.Of(Flight(plannedLegs: 1), [Session(SessionRole.AdHoc, "de1-pil1-fix")], [Leg(LegState.Done)], NoStarts, asking: false).ShouldBe(AdmissionPhase.Flying);

    [Theory]
    [InlineData(AdmissionRole.Worker, AdmissionPhase.Flying)]
    [InlineData(AdmissionRole.Planner, AdmissionPhase.Flying)]
    [InlineData(AdmissionRole.Fixer, AdmissionPhase.Flying)]
    [InlineData(AdmissionRole.Reviewer, AdmissionPhase.InReview)]
    public void AStartOutHoldsWhateverTheRowsSay(AdmissionRole role, AdmissionPhase expected) =>
        // The window between a session being listed and its callback recording the step: the start is still out.
        AdmissionPhases.Of(Flight(plannedLegs: 1), [Session(SessionRole.Worker, "de1-pil1-one", "one")], [Leg(LegState.Planned)], [role], asking: false).ShouldBe(expected);

    [Fact]
    public void AStartOutWithNoRowAtAllHolds() =>
        AdmissionPhases.Of(Flight(plannedLegs: 1), [], [Leg(LegState.Planned)], [AdmissionRole.Worker], asking: true).ShouldBe(AdmissionPhase.Flying);

    [Fact]
    public void AHeldFlightWithItsPlaneUpAndALandedFlightKeepTheirPhase()
    {
        AdmissionPhases.Of(Flight(FlightState.Held), [Session(SessionRole.Worker, "de1-pil1-one", "one")], [Leg(LegState.Flying)], NoStarts, asking: true).ShouldBe(AdmissionPhase.Held);
        AdmissionPhases.Of(Flight(FlightState.Landed), [], [], NoStarts, asking: true).ShouldBe(AdmissionPhase.Landed);
    }

    [Fact]
    public void AQueuedLegMakesAFlightWithNothingRunningReady() =>
        AdmissionPhases.Of(Flight(plannedLegs: 1), [], [Leg(LegState.Planned, queued: "TIA2 holds it")], NoStarts, asking: false).ShouldBe(AdmissionPhase.Ready);

    // A peer's flights, read from its load -------------------------------------------------------------------------------------

    private static FleetFlight Peer(FlightRow flight, SessionRow[]? sessions, LegRow[]? legs)
    {
        var load = new FleetLoad(null, [flight], null, sessions, legs);
        var view = new FleetAdmission.View(DateTimeOffset.UtcNow, [new FleetAdmission.Reached(new LoadOnlyPeer(load), "SE1", LoadOnlyPeer.Info, load)], [], 1);
        return FleetAdmission.FlightsOf(view).Single();
    }

    [Fact]
    public void APeerWithLegsReadsADoneWorkersFlightAsReady() =>
        Peer(Flight(plannedLegs: 2, queued: "waiting"), [Session(SessionRole.Worker, "se1-pil1-one", "one")], [Leg(LegState.Done), Leg(LegState.Planned, "two")]).Phase.ShouldBe(AdmissionPhase.Ready);

    [Fact]
    public void APeerWithLegsReadsAFlyingLegAsFlyingAndAPlannerPastItsPlanAsNot()
    {
        Peer(Flight(plannedLegs: 1), [Session(SessionRole.Worker, "se1-pil1-one", "one")], [Leg(LegState.Flying)]).HoldsRepo.ShouldBeTrue();
        Peer(Flight(plannedLegs: 1), [Session(SessionRole.Planner, "se1-pil1-plan")], [Leg(LegState.Planned)]).HoldsRepo.ShouldBeFalse();
    }

    [Fact]
    public void APeerWithLegsReadsAReviewerPastItsVerdictAsNotHolding() =>
        Peer(Flight(plannedLegs: 1, review: ReviewState.Passed), [Session(SessionRole.Reviewer, "se1-pil1-review")], [Leg(LegState.Done)]).HoldsRepo.ShouldBeFalse();

    [Fact]
    public void APeerWithoutLegsKeepsTheSessionOnlyRule()
    {
        // No Legs in the load: a worker's row holds, as it did before #1521, and so does a reviewer's, and a planner's.
        Peer(Flight(plannedLegs: 2, queued: "waiting"), [Session(SessionRole.Worker, "se1-pil1-one", "one")], null).Phase.ShouldBe(AdmissionPhase.Flying);
        Peer(Flight(plannedLegs: 1, review: ReviewState.Passed), [Session(SessionRole.Reviewer, "se1-pil1-review")], null).Phase.ShouldBe(AdmissionPhase.InReview);
        Peer(Flight(plannedLegs: 1), [Session(SessionRole.Planner, "se1-pil1-plan")], null).Phase.ShouldBe(AdmissionPhase.Flying);
        Peer(Flight(queued: "waiting"), [], null).Phase.ShouldBe(AdmissionPhase.Ready);
        Peer(Flight(), [], null).Phase.ShouldBe(AdmissionPhase.Held);
    }

    // The review-next predicate (#1521) ----------------------------------------------------------------------------------------

    private static FlightRow WithPr(FlightRow flight) => flight with { PullRequest = 7, PullRequestUrl = "https://github.com/SharpAstro/pilot/pull/7" };

    [Fact]
    public void AFlightWithAllLegsDoneAnOpenPrAndNoReviewIsReviewNext()
    {
        // How StartReviewAsync records a queued review: Queued on the flight, Review null.
        AdmissionPhases.ReviewNext(WithPr(Flight(plannedLegs: 2, queued: "TIA1 holds it")), [Leg(LegState.Done), Leg(LegState.Done, "two")]).ShouldBeTrue();
        AdmissionPhases.ReviewNext(WithPr(Flight(plannedLegs: 1)), [Leg(LegState.Done)]).ShouldBeTrue();
    }

    [Fact]
    public void ALegLeftOrNoLegOrNoPrOrAReviewKeptOrRunningIsNotReviewNext()
    {
        AdmissionPhases.ReviewNext(WithPr(Flight(plannedLegs: 2)), [Leg(LegState.Done), Leg(LegState.Planned, "two")]).ShouldBeFalse();
        AdmissionPhases.ReviewNext(WithPr(Flight(plannedLegs: 2)), [Leg(LegState.Done), Leg(LegState.Failed, "two")]).ShouldBeFalse();
        AdmissionPhases.ReviewNext(WithPr(Flight()), []).ShouldBeFalse();
        AdmissionPhases.ReviewNext(Flight(plannedLegs: 1), [Leg(LegState.Done)]).ShouldBeFalse();
        AdmissionPhases.ReviewNext(WithPr(Flight(plannedLegs: 1, review: ReviewState.Reviewing)), [Leg(LegState.Done)]).ShouldBeFalse();
        AdmissionPhases.ReviewNext(WithPr(Flight(plannedLegs: 1, review: ReviewState.Passed)), [Leg(LegState.Done)]).ShouldBeFalse();
        AdmissionPhases.ReviewNext(WithPr(Flight(FlightState.Landed, plannedLegs: 1)), [Leg(LegState.Done)]).ShouldBeFalse();
        AdmissionPhases.ReviewNext(WithPr(Flight(FlightState.Held, plannedLegs: 1)), [Leg(LegState.Done)]).ShouldBeFalse();
    }

    [Fact]
    public void APeerWithLegsReadsReviewNextAndAPeerWithoutLegsDoesNot()
    {
        Peer(WithPr(Flight(plannedLegs: 1, queued: "TIA1 holds it")), [], [Leg(LegState.Done)]).ReviewNext.ShouldBeTrue();
        Peer(WithPr(Flight(plannedLegs: 1, queued: "TIA1 holds it")), [], null).ReviewNext.ShouldBeFalse();
    }

    [Fact]
    public void APeerWithNoSessionsAtAllReadsTheFlightRow()
    {
        Peer(Flight(), null, null).Phase.ShouldBe(AdmissionPhase.Flying);
        Peer(Flight(review: ReviewState.Reviewing), null, null).Phase.ShouldBe(AdmissionPhase.InReview);
    }

    /// <summary>A peer that is only the owner of a load already read: a test that hands <see cref="FleetAdmission.Reached"/> its load never calls it.</summary>
    private sealed class LoadOnlyPeer(FleetLoad load) : IFleetPeer
    {
        internal static readonly NodeInfo Info = new()
        {
            WireVersion = NodeWire.Version, Version = "0", MachineName = "SE1", MachinePrefix = "SE1", ProcessId = 1, StartedAt = DateTimeOffset.UnixEpoch,
            DataFolder = "/data", SocketPath = "/sock", Stream = "s", Maintenance = false, AcceptsFleetFlights = true,
        };

        public string Name => "SE1";

        public string Endpoint => "se1.local:47731";

        public bool HasGrant => true;

        public Task<NodeInfo> NodeAsync(CancellationToken cancellationToken) => Task.FromResult(Info);

        public Task<RepoInfo[]?> ReposAsync(CancellationToken cancellationToken) => Task.FromResult<RepoInfo[]?>([]);

        public Task<FleetLoad> LoadAsync(CancellationToken cancellationToken) => Task.FromResult(load);

        public Task<CommandResult> SendAsync(CommandRequest command, CancellationToken cancellationToken) =>
            throw new NotSupportedException("the test reads a load and sends no command");
    }

    private static FlightRow Asking(string? answer = null) => Flight(queued: null) with
    {
        PlannerAsks = new PlannerQuestion { Session = "plan", Question = "Bump the wire?", At = DateTimeOffset.UtcNow, Answer = answer },
    };

    [Fact]
    public void APlannerWaitingOnThePersonHoldsNothingForItsOwnRowsAndAPeersFlightRow()
    {
        // #1929: its flight's question stands with no answer.
        var planner = Session(SessionRole.Planner, "de1-pil1-plan");
        AdmissionPhases.Of(Asking(), [planner], [], NoStarts, asking: false).ShouldBe(AdmissionPhase.Held);
        AdmissionPhases.Of(Asking(), [planner], [], NoStarts, asking: true).ShouldBe(AdmissionPhase.Ready);
        // A peer's flight row with no sessions read decides alone.
        AdmissionPhases.Of(Asking(), null, null, NoStarts, asking: false).ShouldBe(AdmissionPhase.Held);
        AdmissionPhases.Of(Asking() with { Queued = "waiting for the repo pilot" }, null, null, NoStarts, asking: false).ShouldBe(AdmissionPhase.Ready);
        // Answered: the planner is planning again and holds.
        AdmissionPhases.Of(Asking("Bump it"), [planner], [], NoStarts, asking: false).ShouldBe(AdmissionPhase.Flying);
    }

    [Fact]
    public void APlannerRowThatReportedBlockedHoldsNothingAndAnyOtherPlannerStillHolds()
    {
        var blocked = Session(SessionRole.Planner, "de1-pil1-plan") with { Reported = "blocked", ReportedAt = DateTimeOffset.UtcNow };
        AdmissionPhases.Of(Flight(), [blocked], [], NoStarts, asking: false).ShouldBe(AdmissionPhase.Held);
        AdmissionPhases.Of(Flight(), [Session(SessionRole.Planner, "de1-pil1-plan")], [], NoStarts, asking: false).ShouldBe(AdmissionPhase.Flying);
    }

    // A planner waiting on an open overlap card (#2083) ------------------------------------------------------------------------

    private static FlightRow Overlapping(FlightRow flight, OverlapAnswer answer = OverlapAnswer.Pending, string? afterLeg = null) => flight with
    {
        Overlaps = [new OverlapRow { Other = "PIL2", Pick = Verbs.OverlapPickConnect, Why = "the same parser", Answer = answer, AfterLeg = afterLeg, At = DateTimeOffset.UtcNow }],
    };

    private static SessionRow Planner(SessionState state = SessionState.Idle) => Session(SessionRole.Planner, "de1-pil1-plan") with { State = state };

    [Theory]
    [InlineData(SessionState.Idle)]
    [InlineData(SessionState.Waiting)]
    public void APlannerThatWaitsOnAnOverlapCardHoldsNothing(SessionState state)
    {
        AdmissionPhases.Of(Overlapping(Flight()), [Planner(state)], [], NoStarts, asking: false).ShouldBe(AdmissionPhase.Held);
        AdmissionPhases.Of(Overlapping(Flight()), [Planner(state)], [], NoStarts, asking: true).ShouldBe(AdmissionPhase.Ready);
    }

    [Fact]
    public void AWorkingPlannerWithAPendingOverlapRowStillHolds() =>
        AdmissionPhases.Of(Overlapping(Flight()), [Planner(SessionState.Working)], [], NoStarts, asking: false).ShouldBe(AdmissionPhase.Flying);

    [Fact]
    public void AQueuedLegBesideAPendingOverlapDoesNotMakeItReady() =>
        AdmissionPhases.Of(Overlapping(Flight(plannedLegs: 1, queued: "waiting")), [Planner()], [Leg(LegState.Planned, queued: "waiting")], NoStarts, asking: false)
            .ShouldBe(AdmissionPhase.Held);

    [Theory]
    [InlineData(OverlapAnswer.Pending, "one")]
    [InlineData(OverlapAnswer.Separate, null)]
    public void ALegEndRowOrAnAnsweredRowChangesNoPhase(OverlapAnswer answer, string? afterLeg)
    {
        AdmissionPhases.Of(Overlapping(Flight(), answer, afterLeg), [Planner()], [], NoStarts, asking: false).ShouldBe(AdmissionPhase.Flying);
        AdmissionPhases.Of(Overlapping(Flight(plannedLegs: 1), answer, afterLeg), [], [Leg(LegState.Planned, queued: "waiting")], NoStarts, asking: false).ShouldBe(AdmissionPhase.Ready);
        AdmissionPhases.Of(Overlapping(Flight(), answer, afterLeg), null, null, NoStarts, asking: false).ShouldBe(AdmissionPhase.Flying);
    }

    [Fact]
    public void AFlyingLegBesideAPendingOverlapHolds() =>
        AdmissionPhases.Of(Overlapping(Flight(plannedLegs: 1)), [Planner(), Session(SessionRole.Worker, "de1-pil1-one", "one")], [Leg(LegState.Flying)], NoStarts, asking: false).ShouldBe(AdmissionPhase.Flying);

    [Fact]
    public void WithNoSessionsReadThePendingRowDecidesOnlyWhenNothingElseCanRun()
    {
        AdmissionPhases.Of(Overlapping(Flight()), null, null, NoStarts, asking: false).ShouldBe(AdmissionPhase.Held);
        AdmissionPhases.Of(Overlapping(Flight()), null, null, NoStarts, asking: true).ShouldBe(AdmissionPhase.Ready);
        AdmissionPhases.Of(Overlapping(Flight(plannedLegs: 1)), null, null, NoStarts, asking: false).ShouldBe(AdmissionPhase.Flying);
        AdmissionPhases.Of(Overlapping(Flight(plannedLegs: 1)), null, [Leg(LegState.Planned)], NoStarts, asking: false).ShouldBe(AdmissionPhase.Held);
        AdmissionPhases.Of(Overlapping(Flight(plannedLegs: 1)), null, [Leg(LegState.Flying)], NoStarts, asking: false).ShouldBe(AdmissionPhase.Flying);
        AdmissionPhases.Of(Overlapping(Flight(review: ReviewState.Reviewing)), null, null, NoStarts, asking: false).ShouldBe(AdmissionPhase.InReview);
    }

    [Fact]
    public void APeersIdlePlannerWaitingOnAnOverlapCardHoldsNothingThroughFlightsOf()
    {
        Peer(Overlapping(Flight()), [Planner()], []).HoldsRepo.ShouldBeFalse();
        Peer(Overlapping(Flight()), [Planner()], null).HoldsRepo.ShouldBeFalse();
    }

    [Fact]
    public void OnlyAPlannerHoldingIsSaidAsSuch()
    {
        static bool ByPlanner(SessionRow[] sessions, LegRow[] legs, params AdmissionRole[] starts) => AdmissionPhases.Read(Flight(), sessions, legs, starts, asking: false).ByPlannerOnly;

        ByPlanner([Planner()], []).ShouldBeTrue();
        ByPlanner([], [], AdmissionRole.Planner).ShouldBeTrue();
        ByPlanner([Planner()], [Leg(LegState.Flying)]).ShouldBeFalse();
        ByPlanner([Planner()], [], AdmissionRole.Worker).ShouldBeFalse();
        ByPlanner([Planner(), Session(SessionRole.AdHoc, "de1-pil1-fix")], []).ShouldBeFalse();
        Peer(Flight(), [Planner()], []).ByPlannerOnly.ShouldBeTrue();
    }

    // A review whose fix the node owes (#2134), with the holding pattern of a pass with notes.
    private static FlightRow Owed(ReviewState review, bool held = false)
    {
        var flight = Flight(plannedLegs: 1, review: review);
        return flight with
        {
            Review = flight.Review is { } row ? row with { FixDue = true } : null,
            Holding = held ? new FlightHolding { Reason = "notes", Since = DateTimeOffset.UtcNow, By = "node" } : null,
        };
    }

    [Fact]
    public void AReviewsFixIsDueOnceNothingRunsForTheFlightOnThisNodeAndAPeer()
    {
        SessionRow[] reviewer = [Session(SessionRole.Reviewer, "de1-PIL1-review")];
        bool Due(FlightRow f, LegRow[] legs, params SessionRow[] sessions) => AdmissionPhases.Read(f, sessions, legs, NoStarts, asking: false).FixDue;

        Due(Owed(ReviewState.Changes), [Leg(LegState.Done)], reviewer).ShouldBeTrue();
        Due(Owed(ReviewState.Passed, held: true), [Leg(LegState.Done), Leg(LegState.Planned, "review-notes")]).ShouldBeTrue();
        Peer(Owed(ReviewState.Changes), reviewer, [Leg(LegState.Done)]).FixDue.ShouldBeTrue();

        // A leg that runs has its say first.
        Due(Owed(ReviewState.Changes), [Leg(LegState.Flying)], Session(SessionRole.Worker, "de1-pil1-one", "one")).ShouldBeFalse();
        // Nothing owed: a pass with no hold, the owner's hold, a planner's question, an open overlap card, a leg held for a package.
        Due(Owed(ReviewState.Passed), [Leg(LegState.Done)]).ShouldBeFalse();
        Due(Owed(ReviewState.Changes) with { OnHold = new FlightOnHold { Reason = "wait", Since = DateTimeOffset.UtcNow, By = "du1" } }, [Leg(LegState.Done)]).ShouldBeFalse();
        Due(Overlapping(Owed(ReviewState.Passed, held: true)), [Leg(LegState.Done)]).ShouldBeFalse();
        Due(Owed(ReviewState.Passed, held: true), [Leg(LegState.Planned) with { Hold = new PackageWait { Id = "SharpAstro.DIR", Line = "1.0", Producer = "DIR1", Since = DateTimeOffset.UtcNow } }]).ShouldBeFalse();
        // A review with no fix due holds nothing, as before.
        Due(Flight(plannedLegs: 1, review: ReviewState.Changes), [Leg(LegState.Done)], reviewer).ShouldBeFalse();
    }

    [Fact]
    public void APeersPlacedFlightReachesAdmissionWithItsPlaceThroughFlightsOf()
    {
        var placed = Flight() with { HasPriorityField = true, IssuePriority = IssuePriority.High, QueuePlace = new QueuePlace(IssuePriority.High, 2) };
        var peer = Peer(placed, [], null);
        peer.Level.ShouldBe(IssuePriority.High);
        peer.Place.ShouldBe(2);
        // A place made at another level than the flight's now does not count.
        Peer(placed with { IssuePriority = IssuePriority.Low }, [], null).Place.ShouldBeNull();
        Peer(Flight() with { HasPriorityField = true, IssuePriority = IssuePriority.High }, [], null).Place.ShouldBeNull();
    }
}
