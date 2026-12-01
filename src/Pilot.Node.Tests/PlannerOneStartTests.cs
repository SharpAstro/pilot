using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// #1616 (PIL1484): a flight released from its wait got two planners in one second, the queued-planner pickup's and the plan-stall ladder's
/// plan-flight, because an older ended planner row of the same name switched the one-planner guard's started-here clause off.
/// </summary>
public sealed class PlannerOneStartTests : LegCommanderTestsBase
{
    private Task<CommandResult> Flights(string verb, string target, params string[] args) =>
        _flights.RunAsync(new CommandRequest { Verb = verb, Target = target, Args = args, Who = "tests" }, Ct);

    private Task<CommandResult> PlanFlight(string code) =>
        _legs.RunAsync(new CommandRequest { Verb = Verbs.PlanFlight, Target = Verbs.FlightTarget(code), Who = "tests" }, Ct);

    private async Task CreateAsync(int issue)
    {
        (await Flights(Verbs.CreateFlight, Verbs.RepoTarget(Repo), issue.ToString(), "Work")).Ok.ShouldBeTrue();
        await _flights.WhenAdvancedAsync();
    }

    private void EndedOldPlanner(string flight, string name) => _state.PutSession(new SessionRow
    {
        Id = "58680462", SessionId = "58680462-0000-4000-8000-000000000000", Name = name, Kind = SessionKind.Background, Cwd = "/r",
        Role = SessionRole.Planner, Flight = flight, ContextTokens = 0, ContextWindow = 200_000, State = SessionState.Ended, SpendWeighted = 0,
        StartedAt = _clock.GetUtcNow().AddHours(-5),
    });

    // A held flight (TIA2 waits for TIA1) that has an ended planner row of its name, released by TIA1 landing.
    private async Task ReleasedWithAnEndedOldPlannerAsync()
    {
        await CreateAsync(1);
        _flights.Plan = null;
        await CreateAsync(2);
        (await Flights(Verbs.Connect, "flight/TIA2", "TIA1")).Ok.ShouldBeTrue();
        (await PlanFlight("TIA2")).Ok.ShouldBeTrue();
        EndedOldPlanner("TIA2", "du1-tia2-plan");
        _workers.Started.Clear();
        (await Flights(Verbs.Land, "flight/TIA1")).Ok.ShouldBeTrue();
        await _legs.AdvanceAllAsync(Ct);
    }

    private int Planners() => _workers.Started.Count(w => w.Name == "du1-tia2-plan");

    [Fact]
    public async Task APlanFlightRightAfterThePickupIsRefusedWhileAnEndedOldRowOfTheSameNameExists()
    {
        await ReleasedWithAnEndedOldPlannerAsync();
        Planners().ShouldBe(1);

        // The ladder's plan-flight, sent before the tracker lists the new row.
        var second = await PlanFlight("TIA2");

        second.Ok.ShouldBeFalse();
        second.Error.ShouldNotBeNull().ShouldContain("is planning TIA2 already");
        Planners().ShouldBe(1);
    }

    [Fact]
    public async Task APlanFlightAfterTheListingWindowWithOnlyTheEndedRowStartsAPlanner()
    {
        await ReleasedWithAnEndedOldPlannerAsync();
        Planners().ShouldBe(1);

        _clock.Advance(TimeSpan.FromMinutes(2) + TimeSpan.FromSeconds(1));
        var again = await PlanFlight("TIA2");

        again.Ok.ShouldBeTrue(again.Error);
        Planners().ShouldBe(2);
    }

    private LegWatch LadderWith(Func<string, (string Job, DateTimeOffset At)?> started, Func<string, bool> starting, List<CommandRequest> ran)
    {
        var now = _clock.GetUtcNow();
        _state.PutFlight(new FlightRow
        {
            Code = "PIL9", Repo = "pilot", RepoPath = "/r", Issue = 9, Branch = "flight/pil9", Worktree = "/r/pil9", Base = "origin/main",
            State = FlightState.Flying, CreatedAt = now.AddHours(-3), AdmittedAt = now.AddHours(-3),
        });
        EndedOldPlanner("PIL9", "du1-pil9-plan");
        return new LegWatch(_state, (command, _) =>
        {
            ran.Add(command);
            return Task.FromResult(_state.Complete(command, null));
        }, _clock)
        {
            Pilot = "pilot --node-socket \"/tmp/n.sock\"",
            StartedPlanner = started,
            PlannerStarting = starting,
            StopPlanner = (_, _) => Task.CompletedTask,
            RestartPlanner = (_, _) => Task.CompletedTask,
        };
    }

    [Fact]
    public async Task TheLadderAsksForNoPlannerWhileAStartedOneNewerThanTheEndedRowIsNotListedYet()
    {
        var ran = new List<CommandRequest>();
        var watch = LadderWith(_ => ("e5f6a7b8", _clock.GetUtcNow().AddSeconds(-1)), _ => false, ran);

        await watch.LookAsync(Ct);

        ran.Where(c => c.Verb == Verbs.PlanFlight).ShouldBeEmpty();
        _state.Cards().Where(c => c.Kind == LegWatch.PlanStalled).ShouldBeEmpty();
    }

    [Fact]
    public async Task TheLadderAsksForNoPlannerWhileAPlanStartIsOut()
    {
        var ran = new List<CommandRequest>();
        var watch = LadderWith(_ => null, code => code == "PIL9", ran);

        await watch.LookAsync(Ct);

        ran.Where(c => c.Verb == Verbs.PlanFlight).ShouldBeEmpty();
        _state.Cards().Where(c => c.Kind == LegWatch.PlanStalled).ShouldBeEmpty();
    }
}
