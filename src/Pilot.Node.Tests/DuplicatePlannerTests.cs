using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// #1616 (PIL1484 kept a0a7a863 and d3712584 both idle): when a second live planner of one flight slips past the one-planner guard, the
/// sweep ends the extra one and says so on a Handled card. In memory, on fakes; no real process and no wall-clock wait.
/// </summary>
public sealed class DuplicatePlannerTests : LegCommanderTestsBase
{
    private sealed class Recording(FakeWorkers inner) : IWorkerLauncher
    {
        public List<(string Job, string Reason, string By)> Stops { get; } = [];

        public Task<string> StartAsync(WorkerStart start, CancellationToken cancellationToken) => inner.StartAsync(start, cancellationToken);

        public Task StopAsync(string job, CancellationToken cancellationToken) => inner.StopAsync(job, cancellationToken);

        public Task StopAsync(string job, string reason, string by, CancellationToken cancellationToken)
        {
            Stops.Add((job, reason, by));
            return inner.StopAsync(job, cancellationToken);
        }
    }

    private readonly Recording _recording;
    private readonly LegCommander _mine;

    public DuplicatePlannerTests()
    {
        _recording = new Recording(_workers);
        var git = _git;
        var options = new NodeOptions(Path.Combine(_root, "node2.sock"), Path.Combine(_root, "data2"), MachinePrefix: "DU1");
        _mine = new LegCommander(_state, _recording, _checks, _github, git, new Planes(git), _flights, options, _clock);
        var settings = NodeSettings.With(new NodeSettings(), "one-flight-per-repo", ["off"]).Settings.ShouldNotBeNull();
        _mine.Models = new RoleModels(settings);
    }

    private Task<CommandResult> Say(string verb, string target, params string[] args) =>
        _mine.RunAsync(new CommandRequest { Verb = verb, Target = target, Args = args, Who = "tests" }, Ct);

    /// <summary>TIA1 with its planner started by the node: the recorded planner job is the fake's first, job00001.</summary>
    private async Task PlannedFlightAsync()
    {
        (await _flights.RunAsync(new CommandRequest { Verb = Verbs.CreateFlight, Target = Verbs.RepoTarget(Repo), Args = ["1", "Work"], Who = "tests" }, Ct)).Ok.ShouldBeTrue();
        (await Say(Verbs.PlanFlight, "flight/TIA1")).Ok.ShouldBeTrue();
        _workers.Started.ShouldHaveSingleItem().Name.ShouldBe("du1-tia1-plan");
    }

    private void Row(string id, SessionState sessionState, int minutesAgo, bool gone = false) =>
        _state.PutSession(new SessionRow
        {
            Id = id, SessionId = $"{id}-0000-4000-8000-000000000000", Name = "du1-tia1-plan", Kind = SessionKind.Background, Cwd = "/elsewhere",
            Role = SessionRole.Planner, Model = "opus", Flight = "TIA1", ContextTokens = 0, ContextWindow = 200_000, State = sessionState,
            SpendWeighted = 0, StartedAt = _clock.GetUtcNow().AddMinutes(-minutesAgo), Gone = gone,
        });

    [Fact]
    public async Task TwoIdlePlannersOfOneFlightEndTheOneThatIsNotTheRecordedJobWithOneHandledCard()
    {
        await PlannedFlightAsync();
        // The recorded job is the older one: the newest is the extra.
        Row("job00001", SessionState.Idle, 10);
        Row("extra001", SessionState.Idle, 1);

        await _mine.AdvanceAllAsync(Ct);

        var stop = _recording.Stops.ShouldHaveSingleItem();
        stop.Job.ShouldBe("extra001");
        stop.Reason.ShouldBe(SessionEndReasons.DuplicatePlanner);
        var card = _state.Cards().Where(c => c.Kind == LegCommander.DuplicatePlannerEnded).ShouldHaveSingleItem();
        card.Bin.ShouldBe(CardBin.Handled);
        card.Detail.ShouldNotBeNull().ShouldContain("job00001");
        card.Detail.ShouldNotBeNull().ShouldContain("extra001");

        // The next sweep finds one planner and stops nothing more.
        await _mine.AdvanceAllAsync(Ct);
        _recording.Stops.Count.ShouldBe(1);
        _state.Cards().Count(c => c.Kind == LegCommander.DuplicatePlannerEnded).ShouldBe(1);
    }

    [Fact]
    public async Task WithNoRecordedJobTheOlderPlannerIsTheOneEnded()
    {
        await PlannedFlightAsync();
        Row("older001", SessionState.Idle, 10);
        Row("newer001", SessionState.Waiting, 1);

        await _mine.AdvanceAllAsync(Ct);

        _recording.Stops.ShouldHaveSingleItem().Job.ShouldBe("older001");
        _state.Cards().Where(c => c.Kind == LegCommander.DuplicatePlannerEnded).ShouldHaveSingleItem().Detail.ShouldNotBeNull().ShouldContain("newer001");
    }

    [Fact]
    public async Task ASinglePlannerIsNeverStopped()
    {
        await PlannedFlightAsync();
        Row("job00001", SessionState.Idle, 10);
        // A gone row and an ended one are not live planners.
        Row("ended001", SessionState.Ended, 20);
        Row("gone0001", SessionState.Idle, 15, gone: true);

        await _mine.AdvanceAllAsync(Ct);

        _recording.Stops.ShouldBeEmpty();
        _state.Cards().Where(c => c.Kind == LegCommander.DuplicatePlannerEnded).ShouldBeEmpty();
    }

    [Fact]
    public async Task AWorkingDuplicateIsEndedOnlyWhenTheKeptPlannerIsTheRecordedJob()
    {
        await PlannedFlightAsync();
        Row("job00001", SessionState.Idle, 1);
        Row("work0001", SessionState.Working, 10);

        await _mine.AdvanceAllAsync(Ct);

        _recording.Stops.ShouldHaveSingleItem().Job.ShouldBe("work0001");
    }

    [Fact]
    public async Task AWorkingDuplicateIsLeftAloneWhenNoPlannerIsRecorded()
    {
        await PlannedFlightAsync();
        Row("work0001", SessionState.Working, 10);
        Row("newer001", SessionState.Idle, 1);

        await _mine.AdvanceAllAsync(Ct);

        _recording.Stops.ShouldBeEmpty();
        _state.Cards().Where(c => c.Kind == LegCommander.DuplicatePlannerEnded).ShouldBeEmpty();
    }

    [Fact]
    public async Task APlannerStoppedByStopPlannerIsEndedSoItIsNotTakenForADuplicateOfItsReplacement()
    {
        await PlannedFlightAsync();
        Row("job00001", SessionState.Idle, 10);

        await _mine.StopPlannerAsync("TIA1", Ct);
        var stopsAfterStop = _recording.Stops.Count;

        // The stopped planner's row still reads Idle (the session ledger lags); its replacement starts beside it.
        Row("repl0001", SessionState.Idle, 1);
        await _mine.AdvanceAllAsync(Ct);

        _recording.Stops.Count.ShouldBe(stopsAfterStop);
        _state.Cards().Where(c => c.Kind == LegCommander.DuplicatePlannerEnded).ShouldBeEmpty();
    }
}
