using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>A verb that starts a session answers "held until &lt;time&gt;: &lt;why&gt;" while the start gate holds the start, not a bare ok (#1123, point 5).</summary>
public sealed class HeldStartAnswerTests : ReviewTestsBase
{
    // A fixed clock: the gate and the limit read the same instant, so no test waits on or depends on real time.
    private static readonly DateTimeOffset Now = new(2026, 11, 17, 10, 0, 0, TimeSpan.Zero);
    private readonly TurnOutage _outage;

    public HeldStartAnswerTests()
    {
        _outage = new TurnOutage(_state);
        _legs.Gate = new StartGate(_state, new ManualTime(Now)) { Outage = _outage };
        _legs.Models = new RoleModels(null);
    }

    private DateTimeOffset OpenLimit()
    {
        var until = Now.AddHours(2);
        _outage.OpenLimit(until, "the account's usage limit", Now);
        return until;
    }

    private static void SaysHeld(CommandResult result, DateTimeOffset until)
    {
        result.Ok.ShouldBeTrue();
        var made = result.Made.ShouldNotBeNull();
        made.ShouldStartWith("held until ");
        made.ShouldContain(until.ToLocalTime().ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task StartReviewAnswersHeldUntilTheResetAndStartsNoReviewer()
    {
        var flight = await NewFlight("1", "parser");
        await Fly(flight, "parser");
        var started = _workers.Started.Count;
        var until = OpenLimit();

        var result = await Run(Verbs.StartReview, Verbs.FlightTarget(flight.Code), "controller");

        SaysHeld(result, until);
        _workers.Started.Count.ShouldBe(started);
    }

    [Fact]
    public async Task PlanFlightAnswersHeldUntilTheResetAndStartsNoPlanner()
    {
        var flight = await NewFlight("2", "parser");
        var until = OpenLimit();

        var result = await Run(Verbs.PlanFlight, Verbs.FlightTarget(flight.Code), "controller");

        SaysHeld(result, until);
        _workers.Started.ShouldBeEmpty();
    }

    [Fact]
    public async Task AValidatorsGoAnswersHeldUntilTheResetAndStartsNoWorker()
    {
        var flight = await NewFlight("3", "parser");
        (await Run(Verbs.PlanLeg, Verbs.FlightTarget(flight.Code), "controller", "name=render", "goal=Draw it", "done-when=It shows", "item=The step")).Ok.ShouldBeTrue();
        await Fly(flight, "parser");
        // The parser's finish started render's validator by itself (the leg has an earlier one); wait for its launch.
        await Started(_legs, flight.Code);
        var validator = _state.Legs(flight.Code).Single(l => l.Name == "render").Validator.ShouldNotBeNull();
        var started = _workers.Started.Count;
        var until = OpenLimit();

        var result = await Run(Verbs.ValidateLeg, Verbs.LegTarget(flight.Code, "render"), validator, "go");

        SaysHeld(result, until);
        _workers.Started.Count.ShouldBe(started);
        _state.Legs(flight.Code).Single(l => l.Name == "render").State.ShouldBe(LegState.Planned);
    }

    [Fact]
    public async Task AGateHeldPlanFlightIsRecordedForTheStallWatchAndTheReleaseClearsItAndStampsAdmittedAt()
    {
        // PIL1190: the watch reads the hold so a held planner is a wait, not a stall; the release starts the no-planner clock.
        var flight = await NewFlight("5", "parser");
        OpenLimit();

        (await Run(Verbs.PlanFlight, Verbs.FlightTarget(flight.Code), "controller")).Ok.ShouldBeTrue();

        var held = _legs.PlannerGateHeld(flight.Code).ShouldNotBeNull();
        held.Why.ShouldBe($"{flight.Code} waits to start its planner: the start gate holds it");
        _workers.Started.ShouldBeEmpty();
        _state.Flights().Single(f => f.Code == flight.Code).AdmittedAt.ShouldBeNull();

        _outage.Lift(Now, "tests", "the window reset").ShouldBeTrue();
        var before = _clock.GetUtcNow();
        (await Run(Verbs.PlanFlight, Verbs.FlightTarget(flight.Code), "controller")).Ok.ShouldBeTrue();
        var after = _clock.GetUtcNow();

        _legs.PlannerGateHeld(flight.Code).ShouldBeNull();
        var admitted = _state.Flights().Single(f => f.Code == flight.Code).AdmittedAt.ShouldNotBeNull();
        admitted.ShouldBeInRange(before, after);
        _workers.Started.ShouldContain(w => w.Name.EndsWith("-plan", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WithNothingHeldAPlanFlightAnswersAsBefore()
    {
        var flight = await NewFlight("4", "parser");

        var result = await Run(Verbs.PlanFlight, Verbs.FlightTarget(flight.Code), "controller");

        result.Ok.ShouldBeTrue();
        (result.Made ?? "").ShouldNotContain("held until");
    }
}
