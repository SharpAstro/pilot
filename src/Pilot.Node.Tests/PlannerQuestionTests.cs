using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// #1929: a planner of a flight with no legs that reported blocked is asking the person. The question is kept on the flight, carried by one card once the
/// asking session has ended, and the planner ladder does nothing to the flight while it stands; the person's answer, or Plan again, starts the next planner.
/// </summary>
public sealed class PlannerQuestionTests : LegCommanderTestsBase
{
    private const string Ask = "Should the flight keep the old wire version or bump it?";

    private readonly List<CommandRequest> _ran = [];

    private LegWatch Watch() => new(_state, (command, _) =>
    {
        _ran.Add(command);
        return Task.FromResult(_state.Complete(command, null));
    }, _clock)
    {
        Pilot = "pilot --node-socket \"/tmp/n.sock\"",
        StartedPlanner = _ => null,
        StopPlanner = (_, _) => Task.CompletedTask,
        RestartPlanner = (_, _) => Task.CompletedTask,
    };

    private void Flight() => _state.PutFlight(new FlightRow
    {
        Code = "PIL9", Repo = "pilot", RepoPath = "/r", Issue = 9, Branch = "flight/pil9", Worktree = "/r/pil9", Base = "origin/main",
        State = FlightState.Flying, CreatedAt = _clock.GetUtcNow().AddHours(-3), AdmittedAt = _clock.GetUtcNow().AddHours(-3),
    });

    private void Planner(SessionState state, bool reportsBlocked, DateTimeOffset? reportedAt = null, string id = "e5f6a7b8") => _state.PutSession(new SessionRow
    {
        Id = id, SessionId = id + "-0000-4000-8000-000000000000", Name = "du1-pil9-plan", Kind = SessionKind.Background, Cwd = "/r/pil9",
        Role = SessionRole.Planner, Flight = "PIL9", ContextTokens = 1000, ContextWindow = 200_000, State = state, SpendWeighted = 0,
        StartedAt = _clock.GetUtcNow().AddHours(-3), LastResponseAt = _clock.GetUtcNow().AddHours(-2),
        WaitingFor = state == SessionState.Waiting ? Ask : null, WaitingSince = state == SessionState.Waiting ? reportedAt : null,
        Reported = reportsBlocked ? "blocked" : null, ReportedAt = reportsBlocked ? reportedAt : null,
    });

    private CardRow[] OnFlight() => [.. _state.Cards(openOnly: true).Where(c => c.Subject == "flight/PIL9")];

    private async Task LookManyTimesAsync(LegWatch watch)
    {
        for (var i = 0; i < 6; i++)
        {
            await watch.LookAsync(Ct);
            _clock.Advance(watch.PlanGrace + watch.IdleGrace);
        }
    }

    [Fact]
    public async Task AQuestionedFlightHasOneCardAndTheLadderDoesNothing()
    {
        Flight();
        var watch = Watch();
        var reported = _clock.GetUtcNow().AddMinutes(-1);
        Planner(SessionState.Waiting, true, reported);
        await watch.LookAsync(Ct);

        var asks = _state.Flights().Single().PlannerAsks.ShouldNotBeNull();
        (asks.Session, asks.Question, asks.At, asks.Answer).ShouldBe(("e5f6a7b8", Ask, reported, null));
        // Its session lives: its own session-waiting card carries the question, so none beside it on the flight.
        OnFlight().ShouldBeEmpty();

        // The session ends; the question stands, looked at many times past the plan and idle graces.
        Planner(SessionState.Ended, false);
        await LookManyTimesAsync(watch);

        _ran.ShouldBeEmpty();
        _state.Cards().Where(c => c.Kind == LegWatch.PlanStalled).ShouldBeEmpty();
        var card = OnFlight().ShouldHaveSingleItem();
        card.Kind.ShouldBe(LegWatch.PlannerAsksKind);
        card.Bin.ShouldBe(CardBin.Ring);
        card.Title.ShouldContain(Ask);
        var answer = card.Choices.Single(c => c.AsksFor is not null);
        (answer.Verb, answer.AsksFor).ShouldBe((Verbs.PlanFlight, "Your answer"));
        card.Choices.Single(c => c.AsksFor is null).Label.ShouldBe("Plan PIL9 again");
    }

    [Fact]
    public async Task ThePersonsWordsAreKeptThroughAnAdmissionQueueAndReachTheLaunchedPlannersBrief()
    {
        _flights.Plan = null;
        (await _flights.RunAsync(new CommandRequest { Verb = Verbs.CreateFlight, Target = Verbs.RepoTarget(Repo), Args = ["1", "Work"], Who = "tests" }, Ct)).Ok.ShouldBeTrue();
        await _flights.WhenAdvancedAsync();
        var code = _state.Flights().Single().Code;
        var subject = Verbs.FlightTarget(code);
        var settings = NodeSettings.With(new NodeSettings(), "opus-cap", ["1"]).Settings.ShouldNotBeNull();
        _legs.Models = new RoleModels(NodeSettings.With(settings, RoleModels.RangeKey("planner"), ["opus"]).Settings.ShouldNotBeNull());
        _state.PutSession(AdmissionHeld.Opus("du1-other-worker"));
        _state.UpdateFlight(code, f => f with { PlannerAsks = new PlannerQuestion { Session = "e5f6a7b8", Question = Ask, At = _clock.GetUtcNow() } });
        _state.RaiseCard(CardBin.Ring, LegWatch.PlannerAsksKind, subject, "asks", "q");
        var started = _workers.Started.Count;

        var answered = await _legs.RunAsync(new CommandRequest { Verb = Verbs.PlanFlight, Target = subject, Args = ["Bump", "it", "to", "2"], Who = "tests" }, Ct);

        answered.Ok.ShouldBeTrue(answered.Error);
        _workers.Started.Count.ShouldBe(started);
        var queued = _state.Flights().Single();
        queued.Queued.ShouldNotBeNull().ShouldStartWith("waiting for an Opus slot");
        queued.PlannerAsks.ShouldNotBeNull().Answer.ShouldBe("Bump it to 2");
        _state.Cards(openOnly: true).Where(c => c.Kind == LegWatch.PlannerAsksKind).ShouldHaveSingleItem();

        // The slot frees; the sweep starts the planner, whose brief carries both, and only then is the question cleared and its card closed.
        _state.PutSession(AdmissionHeld.Opus("du1-other-worker", SessionState.Ended));
        await _legs.AdvanceAllAsync(Ct);
        await _legs.WhenNotStartingAsync(code, TimeSpan.FromMinutes(5), Ct);

        var brief = _workers.Started.Last().Brief;
        brief.ShouldContain(Ask);
        brief.ShouldContain("Bump it to 2");
        brief.ShouldContain("do not ask the same question again");
        _state.Flights().Single().PlannerAsks.ShouldBeNull();
        _state.Cards(openOnly: true).Where(c => c.Kind == LegWatch.PlannerAsksKind).ShouldBeEmpty();
    }

    [Fact]
    public void ABriefWithAQuestionAndNoAnswerSaysTheNextPlannerDecidesItself()
    {
        var flight = new FlightRow { Code = "PIL9", Repo = "pilot", RepoPath = "/r", Issue = 9, Branch = "flight/pil9", Worktree = "/r/pil9", Base = "origin/main", State = FlightState.Flying, CreatedAt = DateTimeOffset.UnixEpoch };
        var asked = new PlannerQuestion { Session = "e5f6a7b8", Question = Ask, At = DateTimeOffset.UnixEpoch };

        Briefs.Plan(flight, [], "pilot", asked: asked).ShouldContain("decide it yourself");
        Briefs.Plan(flight, [], "pilot", asked: asked with { Answer = "Bump it" }).ShouldContain("The person answered: Bump it");
        Briefs.Plan(flight, [], "pilot").ShouldNotContain(Ask);
    }

    [Fact]
    public async Task AWorkingPlannerAfterItsReportClearsTheQuestionAndClosesItsCard()
    {
        Flight();
        var watch = Watch();
        Planner(SessionState.Waiting, true, _clock.GetUtcNow().AddMinutes(-1));
        await watch.LookAsync(Ct);
        Planner(SessionState.Ended, false);
        await watch.LookAsync(Ct);
        OnFlight().ShouldHaveSingleItem();

        // A person's prompt reaches the session (resumed), which takes up work again.
        Planner(SessionState.Working, false);
        await watch.LookAsync(Ct);

        _state.Flights().Single().PlannerAsks.ShouldBeNull();
        OnFlight().ShouldBeEmpty();
        _ran.ShouldBeEmpty();
    }

    [Fact]
    public async Task AFlightThatGotLegsAsksNoMoreAndItsCardCloses()
    {
        Flight();
        var watch = Watch();
        Planner(SessionState.Waiting, true, _clock.GetUtcNow().AddMinutes(-1));
        await watch.LookAsync(Ct);
        Planner(SessionState.Ended, false);
        await watch.LookAsync(Ct);
        OnFlight().ShouldHaveSingleItem();

        _state.UpdateFlight("PIL9", f => f with { State = FlightState.Landed });
        await watch.LookAsync(Ct);

        _state.Flights().Single().PlannerAsks.ShouldBeNull();
        OnFlight().ShouldBeEmpty();
    }

    [Fact]
    public async Task ACardThePersonDismissedIsNotRaisedAgainForTheSameQuestion()
    {
        Flight();
        var watch = Watch();
        Planner(SessionState.Waiting, true, _clock.GetUtcNow().AddMinutes(-1));
        await watch.LookAsync(Ct);
        Planner(SessionState.Ended, false);
        await watch.LookAsync(Ct);
        var card = OnFlight().ShouldHaveSingleItem();

        _state.CloseCard(card.Id, "dismissed", "person");
        await LookManyTimesAsync(watch);

        OnFlight().ShouldBeEmpty();
        _state.Cards().Count(c => c.Kind == LegWatch.PlannerAsksKind).ShouldBe(1);
        _ran.ShouldBeEmpty();
        var flight = _state.Flights().Single();
        flight.PlannerAsks.ShouldNotBeNull();
        // R1.5: with the card dismissed the flight's own line still names the question it waits on.
        FlightPlaces.StateWords(flight, _state.Legs(), _state.Sessions(), _state.Cards(), TimeZoneInfo.Utc, _clock.GetUtcNow())
            .ShouldContain($"its planner asks you: {Ask}");
    }

    [Fact]
    public void ANothingToPlanReportIsSaidOnTheFlightsLineAndAnAnsweredQuestionIsNot()
    {
        Flight();
        var at = _clock.GetUtcNow();
        _state.UpdateFlight("PIL9", f => f with { PlannerAsks = new PlannerQuestion { Session = "e5f6a7b8", Question = "done in #12", At = at, NothingToPlan = true } });
        FlightWaiting.PlannerAsksText(_state.Flights().Single()).ShouldBe("its planner found nothing to plan: done in #12; withdraw it or plan it again");

        _state.UpdateFlight("PIL9", f => f with { PlannerAsks = new PlannerQuestion { Session = "e5f6a7b8", Question = Ask, At = at, Answer = "bump it" } });
        FlightWaiting.PlannerAsksText(_state.Flights().Single()).ShouldBeNull();
    }
}
