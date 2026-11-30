using Microsoft.Extensions.DependencyInjection;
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
        made.ShouldContain(LocalMoment.Of(until, Now));
    }

    private const string Fable = "claude-fable-5-2";

    // PIL1510: Fable on its own weekly cap (the week reads 84 %), the account itself not limited.
    private DateTimeOffset OpenFableCap()
    {
        var week = Now.AddDays(6).AddHours(3);
        _state.PutUsage(new UsageRow
        {
            Account = new AccountRow { Email = "b@example.org" },
            FiveHour = new UsageWindow { UsedPercent = 30, ResetsAt = Now.AddHours(3) },
            SevenDay = new UsageWindow { UsedPercent = 84, ResetsAt = week },
            ReadAt = Now.AddMinutes(-1),
        });
        _state.PutSession(new SessionRow
        {
            Id = "c3000000", SessionId = "c3000000-0000-4000-8000-000000000000", Name = "de1-c3000000", Kind = SessionKind.Background, Cwd = "/work/tw",
            Role = SessionRole.Worker, Flight = "TIA9", ContextTokens = 1_000, ContextWindow = 200_000, State = SessionState.Idle, SpendWeighted = 0,
            StartedAt = Now.AddHours(-1), Model = Fable, Account = "b@example.org", Gone = true,
            ApiError = "usage_limit_reached", ApiErrorResetsAt = week,
        });
        _outage.JudgeLimit(_state.Sessions(), Now);
        _outage.Look(_state.Sessions(), Now, _state.Usage());
        _outage.CapOf("Fable", Now).ShouldNotBeNull();
        return week;
    }

    [Fact]
    public async Task ALegPlannedOnFableIsHeldByTheSweepWhileFableIsCappedAndRingsNoCouldNotStartCard()
    {
        var flight = await NewFlight("1", "parser");
        _state.PutLeg(_state.Legs(flight.Code).Single() with { Model = Fable });
        OpenFableCap();
        var started = _workers.Started.Count;

        // Two sweeps: a miss that the gate did not hold would be swallowed once and ring on the second.
        await _legs.AdvanceAllAsync(Ct);
        await _legs.AdvanceAllAsync(Ct);

        _workers.Started.Count.ShouldBe(started);
        _state.Legs(flight.Code).Single().State.ShouldBe(LegState.Planned);
        _state.Cards().ShouldNotContain(c => c.Kind == LegCommander.NextStepKind && c.Bin == CardBin.Ring);
    }

    [Fact]
    public async Task AReReviewAfterAFableLegIsHeldWhileFableIsCapped()
    {
        var flight = await NewFlight("1", "parser");
        await Fly(flight, "parser");
        var round = new ReviewRound { Round = 1, Verdict = ReviewState.Changes, Findings = "fix it" };
        _state.PutFlight(F(flight.Code) with { ReviewRounds = [round] });
        _state.PutLeg(_state.Legs(flight.Code).Single() with { Model = Fable });
        var until = OpenFableCap();
        var started = _workers.Started.Count;

        var held = await Run(Verbs.StartReview, Verbs.FlightTarget(flight.Code), "controller");

        SaysHeld(held, until);
        _workers.Started.Count.ShouldBe(started);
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
    private Task<CommandResult> StartBy(FlightRow flight, string who, string? personsWord = null, params string[] args) =>
        _legs.RunAsync(new CommandRequest { Verb = Verbs.StartLeg, Target = Verbs.LegTarget(flight.Code, "parser"), Args = args, Who = who, PersonsWord = personsWord }, Ct);

    private void AssertRefusedAndHeld(CommandResult result, FlightRow flight, int started)
    {
        result.Ok.ShouldBeFalse();
        result.Error.ShouldNotBeNull().ShouldContain("held until");
        _workers.Started.Count.ShouldBe(started);
        _state.Legs(flight.Code).Single(l => l.Name == "parser").State.ShouldBe(LegState.Planned);
        var card = _state.Cards().Where(c => c.Kind == LegCommander.NextStepKind).ShouldHaveSingleItem();
        card.Bin.ShouldBe(CardBin.Handled);
    }

    [Theory]
    [InlineData("du1-watchtower", false)]
    [InlineData("node", false)]
    [InlineData("du1-investigate-start-gate", false)]
    [InlineData("du1-investigate-start-gate", true)]
    [InlineData("planner", false)]
    [InlineData("worker", false)]
    [InlineData("validator", false)]
    [InlineData("reviewer", false)]
    [InlineData("ticker", false)]
    [InlineData("du1-fix-pilot-515", false)]
    [InlineData("du1-dsn1-designer", false)]
    public async Task AStartFromTheNodeOrASessionItStartedIsHeldWhileThePersonsIsNot(string who, bool anyway)
    {
        var flight = await NewFlight("6", "parser");
        var leg = _state.Legs(flight.Code).Single(l => l.Name == "parser");
        var started = _workers.Started.Count;
        OpenLimit();
        var who2 = who switch
        {
            "planner" => _legs.PlannerName(flight),
            "worker" => _legs.WorkerName(flight, leg),
            "validator" => _legs.ValidatorName(flight, leg),
            "reviewer" => _legs.ReviewerName(flight),
            "ticker" => _legs.TickerName(flight, leg),
            _ => who,
        };

        var result = await StartBy(flight, who2, null, anyway ? ["anyway"] : []);

        AssertRefusedAndHeld(result, flight, started);
        result.Error.ShouldNotBeNull().ShouldContain("by itself");
        // Asked again by the watchtower with anyway: held too, and the card is not said twice.
        AssertRefusedAndHeld(await StartBy(flight, "du1-watchtower", null, "anyway"), flight, started);
    }

    [Fact]
    public async Task ASessionRowOfANodeRoleIsHeldAndAHandStartedAdHocRowIsNot()
    {
        var flight = await NewFlight("7", "parser");
        var started = _workers.Started.Count;
        OpenLimit();
        SessionRow Row(string id, string name, SessionRole role) => new()
        {
            Id = id, SessionId = id + "-0000-4000-8000-000000000000", Name = name, Kind = SessionKind.Background, Cwd = "/work/x",
            Role = role, ContextTokens = 1, ContextWindow = 200_000, State = SessionState.Idle, SpendWeighted = 0, StartedAt = Now,
        };
        _state.PutSession(Row("aa000001", "some-helper", SessionRole.Investigator));
        _state.PutSession(Row("aa000002", "my-own-chat", SessionRole.AdHoc));

        AssertRefusedAndHeld(await StartBy(flight, "some-helper"), flight, started);

        var person = await StartBy(flight, "my-own-chat");
        person.Error.ShouldBeNull();
        _state.Legs(flight.Code).Single(l => l.Name == "parser").State.ShouldNotBe(LegState.Planned);
    }

    [Theory]
    [InlineData("controller")]
    [InlineData("cli")]
    public async Task ThePersonsOwnStartGoesAheadOverTheSpentWindow(string who)
    {
        var flight = await NewFlight("8", "parser");
        OpenLimit();

        var result = await StartBy(flight, who);

        result.Error.ShouldBeNull();
        _state.Legs(flight.Code).Single(l => l.Name == "parser").State.ShouldNotBe(LegState.Planned);
    }

    [Fact]
    public async Task TheWatchtowerCarryingThePersonsWordStartsOverTheSpentWindow()
    {
        var flight = await NewFlight("9", "parser");
        OpenLimit();

        var result = await StartBy(flight, "du1-watchtower", "the person said start it");

        result.Error.ShouldBeNull();
        _state.Legs(flight.Code).Single(l => l.Name == "parser").State.ShouldNotBe(LegState.Planned);
    }

    private async Task<CommandResult> AnswerPlannedCard(FlightRow flight, string who)
    {
        var card = _state.RaiseCard(CardBin.ForYou, LegCommander.PlannedKind, Verbs.FlightTarget(flight.Code), $"{flight.Code} is planned",
            choices: [new CardChoice { Label = "Start parser", Verb = Verbs.StartLeg, Target = Verbs.LegTarget(flight.Code, "parser") }]);
        var options = new NodeOptions(Path.Combine(Path.GetTempPath(), "held-start-unused.sock"), Path.Combine(Path.GetTempPath(), "held-start-unused"), MachinePrefix: "DU1");
        var services = new ServiceCollection();
        services.AddSingleton(_legs);
        services.AddSingleton(new Watchtower(_state, _workers, (_, _) => throw new InvalidOperationException("the watchtower runs nothing here"), options, TimeProvider.System));
        services.AddSingleton(new RoleModels(null));
        var commands = new NodeCommands(services.BuildServiceProvider(), _state);

        return await commands.RunAsync(new CommandRequest { Verb = Verbs.Answer, Target = Verbs.CardTarget(card.Id), Args = ["Start parser"], Who = who }, Ct);
    }

    [Fact]
    public async Task TheWatchtowersAnswerOfAPlannedCardsStartIsRefusedWhileTheGateHoldsAndTheCardIsOpenAgain()
    {
        var flight = await NewFlight("12", "parser");
        var started = _workers.Started.Count;
        OpenLimit();

        var answer = await AnswerPlannedCard(flight, "du1-watchtower");

        answer.Ok.ShouldBeFalse();
        answer.Error.ShouldNotBeNull().ShouldContain("held until");
        _state.Cards().Single(c => c.Kind == LegCommander.PlannedKind).State.ShouldBe(CardState.Open);
        _workers.Started.Count.ShouldBe(started);
        _state.Legs(flight.Code).Single(l => l.Name == "parser").State.ShouldBe(LegState.Planned);
    }

    [Fact]
    public async Task ThePersonsAnswerOfTheSamePlannedCardStartsTheLegOverTheSameWindow()
    {
        var flight = await NewFlight("13", "parser");
        OpenLimit();

        var answer = await AnswerPlannedCard(flight, "controller");

        answer.Error.ShouldBeNull();
        _state.Legs(flight.Code).Single(l => l.Name == "parser").State.ShouldNotBe(LegState.Planned);
    }

    [Fact]
    public async Task WithNothingHeldTheWatchtowersStartGoesAhead()
    {
        var flight = await NewFlight("10", "parser");

        var result = await StartBy(flight, "du1-watchtower");

        result.Error.ShouldBeNull();
        _state.Legs(flight.Code).Single(l => l.Name == "parser").State.ShouldNotBe(LegState.Planned);
    }
}
