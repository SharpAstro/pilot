using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// #1929: a planner that finds its flight has nothing to plan says so with its evidence (<c>nothing-to-plan</c>). One Ring card of the flight offers Withdraw,
/// Withdraw and close the issue, and Plan again; the node ends the planner's session with a reason of its own; and the planner ladder starts no fresh planner
/// while the card stands. All on fakes: no process, no wall-clock wait.
/// </summary>
public sealed class NothingToPlanTests : LegCommanderTestsBase
{
    private const string Evidence = "PR #812 already added the verb and its tests on main (commit 1a2b3c4)";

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

    private FlightRow Flight(Func<FlightRow, FlightRow>? shape = null)
    {
        var flight = new FlightRow
        {
            Code = "PIL9", Repo = "pilot", RepoPath = "/r", Issue = 9, Branch = "flight/pil9", Worktree = "/r/pil9", Base = "origin/main",
            State = FlightState.Flying, CreatedAt = _clock.GetUtcNow().AddHours(-3), AdmittedAt = _clock.GetUtcNow().AddHours(-3),
        };
        flight = shape?.Invoke(flight) ?? flight;
        _state.PutFlight(flight);
        return flight;
    }

    private void Planner(SessionState state) => _state.PutSession(new SessionRow
    {
        Id = "e5f6a7b8", SessionId = "e5f6a7b8-0000-4000-8000-000000000000", Name = "du1-pil9-plan", Kind = SessionKind.Background, Cwd = "/r/pil9",
        Role = SessionRole.Planner, Flight = "PIL9", ContextTokens = 1000, ContextWindow = 200_000, State = state, SpendWeighted = 0,
        StartedAt = _clock.GetUtcNow().AddHours(-3), LastResponseAt = _clock.GetUtcNow().AddMinutes(-1),
    });

    private Task<CommandResult> Say(params string[] evidence) =>
        _legs.RunAsync(new CommandRequest { Verb = Verbs.NothingToPlan, Target = "flight/PIL9", Args = evidence, Who = "planner" }, Ct);

    private CardRow[] OnFlight() => [.. _state.Cards(openOnly: true).Where(c => c.Subject == "flight/PIL9")];

    [Fact]
    public async Task NothingToPlanRaisesOneRingCardWithTheEvidenceAndTheThreeChoicesAndEndsThePlanner()
    {
        Flight();
        Planner(SessionState.Working);

        var said = await Say(Evidence);

        said.Ok.ShouldBeTrue(said.Error);
        var card = OnFlight().ShouldHaveSingleItem();
        (card.Kind, card.Bin).ShouldBe((LegCommander.NothingToPlanKind, CardBin.Ring));
        card.Title.ShouldContain("PIL9 has nothing to plan");
        card.Detail.ShouldNotBeNull().ShouldContain(Evidence);
        said.Made.ShouldNotBeNull().ShouldContain(card.Id);
        card.Choices.Select(c => (c.Label, c.Verb, c.Args is null ? "" : string.Join('|', c.Args))).ShouldBe(
        [
            ("Withdraw PIL9", Verbs.WithdrawFlight, Evidence),
            ("Withdraw PIL9 and close #9", Verbs.WithdrawFlight, $"{Verbs.CloseIssueArg}|{Evidence}"),
            ("Plan PIL9 again", Verbs.PlanFlight, ""),
        ]);
        // The session ended by the node, with a reason of its own, after the card was raised.
        _workers.StopReasons.ShouldContain(r => r.Reason == SessionEndReasons.NothingToPlan && r.By == "node");
        _state.Flights().Single().PlannerAsks.ShouldNotBeNull().NothingToPlan.ShouldBe(true);
    }

    [Fact]
    public async Task ASecondCallWhileTheCardIsOpenNamesItAndRaisesNone()
    {
        Flight();
        Planner(SessionState.Working);
        await Say(Evidence);
        var card = OnFlight().Single();

        var again = await Say(Evidence, "again");

        again.Ok.ShouldBeTrue(again.Error);
        again.Made.ShouldNotBeNull().ShouldContain(card.Id);
        OnFlight().ShouldHaveSingleItem().Id.ShouldBe(card.Id);
    }

    [Fact]
    public async Task ItIsRefusedWithNoEvidence()
    {
        Flight();
        var said = await Say();
        said.Ok.ShouldBeFalse();
        said.Error.ShouldNotBeNull().ShouldContain("evidence");
        OnFlight().ShouldBeEmpty();
        _state.Flights().Single().PlannerAsks.ShouldBeNull();
    }

    [Fact]
    public async Task ItIsRefusedOnALandedFlightAHeldOneOneWithAPrAndOneWithLegs()
    {
        Flight(f => f with { State = FlightState.Landed });
        (await Say(Evidence)).Error.ShouldNotBeNull().ShouldContain("landed");

        Flight(f => f with { State = FlightState.Held, Connections = ["PIL1"] });
        (await Say(Evidence)).Ok.ShouldBeFalse();

        Flight(f => f with { PullRequest = 77 });
        (await Say(Evidence)).Error.ShouldNotBeNull().ShouldContain("PR #77");

        Flight();
        _state.PutLeg(new LegRow { Flight = "PIL9", Name = "first", Order = 1, Goal = "g", DoneWhen = "d", State = LegState.Planned });
        (await Say(Evidence)).Error.ShouldNotBeNull().ShouldContain("has legs");

        OnFlight().ShouldBeEmpty();
        _workers.StopReasons.ShouldBeEmpty();
    }

    [Fact]
    public async Task TheLadderStartsNoPlannerWhileTheCardStandsHoweverManyTimesItLooks()
    {
        Flight();
        Planner(SessionState.Working);
        await Say(Evidence);
        Planner(SessionState.Ended);
        var watch = Watch();

        for (var i = 0; i < 8; i++)
        {
            await watch.LookAsync(Ct);
            _clock.Advance(watch.PlanGrace + watch.IdleGrace);
        }

        _ran.ShouldNotContain(c => c.Verb == Verbs.PlanFlight);
        _ran.ShouldBeEmpty();
        _state.Cards().Where(c => c.Kind == LegWatch.PlanStalled || c.Kind == LegWatch.PlannerAsksKind).ShouldBeEmpty();
        OnFlight().ShouldHaveSingleItem().Kind.ShouldBe(LegCommander.NothingToPlanKind);
    }

    [Fact]
    public async Task APlannerRowStillReadingWorkingWhileTheNodeStopsItClearsNothing()
    {
        Flight();
        Planner(SessionState.Working);
        await Say(Evidence);
        var watch = Watch();

        for (var i = 0; i < 8; i++)
        {
            await watch.LookAsync(Ct);
            _clock.Advance(watch.PlanGrace + watch.IdleGrace);
        }

        _ran.ShouldNotContain(c => c.Verb == Verbs.PlanFlight);
        _state.Flights().Single().PlannerAsks.ShouldNotBeNull().NothingToPlan.ShouldBe(true);
        OnFlight().ShouldHaveSingleItem().Kind.ShouldBe(LegCommander.NothingToPlanKind);
    }

    [Fact]
    public void ThePlannerBriefNamesTheCommand()
    {
        var brief = Briefs.Plan(Flight(), [], "pilot");

        brief.ShouldContain("pilot flight nothing-to-plan PIL9");
        brief.ShouldContain("do not report blocked");
    }
}
