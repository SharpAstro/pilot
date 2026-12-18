using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A stuck leg waiting on an unblocker is left alone (#1721): the investigator's brief says to file its same-repo fix with --unblocks, an issue outcome naming such a
/// flight holds the leg for it, Begin starts no run on a flight held for an unblocker that has not landed, and the leg watch raises no worker card for it.
/// The node's own state, fake workers, fake git and a fake clock; no real process.
/// </summary>
public sealed class UnblockerQuietTests : LegHoldTestsBase
{
    private readonly NodeSettings _settings = NodeSettings.With(new NodeSettings(), NodeSettings.AutopilotKey, ["on"]).Settings.ShouldNotBeNull();
    private readonly Investigator _investigator;

    public UnblockerQuietTests()
    {
        _flights.HoldForUnblocker = _legs.HoldForUnblockerAsync;
        var models = new RoleModels(_settings);
        models.Apply(_settings);
        _investigator = new Investigator(_state, _workers, models, new StartGate(_state, _time), new FailureLedger(), _time)
        {
            Machine = "DU1",
            DefaultFolder = "C:/watchtower",
            Pilot = "pilot",
            HoldForUnblocker = _legs.HoldForUnblockerAsync,
        };
        _state.Investigations = _investigator;
    }

    private async Task<string> MakeFlight(params string[] extra) =>
        (await _flights.RunAsync(new CommandRequest { Verb = Verbs.CreateFlight, Target = Verbs.RepoTarget(Repo), Args = ["2", "Fix the thing", .. extra], Who = "tests" }, Ct))
            .Made.ShouldNotBeNull();

    private static readonly string[] Evidence = ["its worker idle"];

    private string PutWorker(SessionState state, string? reported = null)
    {
        var workerId = L("parser").WorkerJob.ShouldNotBeNull();
        _state.PutSession(new SessionRow
        {
            Id = workerId, SessionId = workerId + "-0000-4000-8000-000000000000", Name = "du1-tia1-parser", Kind = SessionKind.Background, Cwd = "/work/tia1", Role = SessionRole.Worker,
            Flight = "TIA1", Leg = "parser", ContextWindow = 200_000, ContextTokens = 0, SpendWeighted = 0, State = state,
            WaitingFor = state == SessionState.Waiting ? "which pin do you want?" : null,
            WaitingSince = state == SessionState.Waiting ? _time.GetUtcNow() - TimeSpan.FromMinutes(30) : null, LastResponseAt = Start, StartedAt = Start, Reported = reported,
        });
        return workerId;
    }

    private async Task PlanLegsOnly()
    {
        (await _flights.RunAsync(new CommandRequest { Verb = Verbs.CreateFlight, Target = Verbs.RepoTarget(Repo), Args = ["1", "Planets"], Who = "tests" }, Ct)).Ok.ShouldBeTrue();
        (await Leg(Verbs.PlanLeg, "flight/TIA1", "name=parser", "goal=Parse the ephemeris", "done-when=The parser tests pass", "item=Write the parser")).Ok.ShouldBeTrue();
        (await Leg(Verbs.PlanLeg, "flight/TIA1", "name=render", "goal=Draw the planets", "done-when=The capture shows them")).Ok.ShouldBeTrue();
    }

    [Fact]
    public void TheBriefTellsTheInvestigatorToPassUnblocksWhenTheSubjectIsAStuckLegWhoseFixIsInItsRepo()
    {
        var brief = Briefs.Investigator("du1-investigate-tia1", "TIA1", "flight/TIA1", [InvestigationTrigger.Ring], Evidence, "pilot");

        brief.ShouldContain($"{Verbs.UnblocksFlag}=<code>/<leg>");
        brief.ShouldContain("only when that leg cannot go on until the new flight lands");
        brief.ShouldContain("for a leg you started again during this run");
        brief.ShouldContain("A flight of another repo holds nothing without the flag");
    }

    [Fact]
    public async Task AnIssueOutcomeNamingAFlightMadeDuringTheRunHoldsTheFlyingLegForItAndSaysSo()
    {
        await FlyingParser();
        _time.Advance(TimeSpan.FromMinutes(1));
        _investigator.Begin(InvestigationTrigger.Stale, "TIA1", Verbs.FlightTarget("TIA1"), Evidence).ShouldBe(InvestigationStart.Started);
        _time.Advance(TimeSpan.FromMinutes(1));
        var code = await MakeFlight();
        PutWorker(SessionState.Waiting);
        var run = _investigator.Runs.ShouldHaveSingleItem();

        (await _investigator.OutcomeAsync(run.Name, "TIA1", Investigator.IssueOutcome, $"issue #2 and flight {code}: the parser needs a fix (j962)", Ct)).ShouldBeNull();

        var leg = L("parser");
        (leg.State, leg.WorkerJob).ShouldBe((LegState.Planned, null));
        leg.Report.ShouldNotBeNull().ShouldStartWith($"held for unblocker {code}");
        _state.Flights().Single(f => f.Code == "TIA1").Connections.ShouldBe([code]);
        _state.Cards().Single(c => c.Kind == Investigator.HandledKind).Detail.ShouldNotBeNull().ShouldContain($"Held TIA1/parser for {code}");
        _state.Flights().Single(f => f.Code == code).Unblocks.ShouldBe("TIA1/parser");
    }

    [Fact]
    public async Task AWaitingWorkerOfALegHeldForAnUnblockerOfAnotherRepoRaisesNoCardAndStartsNoInvestigator()
    {
        await FlyingParser();
        _state.PutFlight(_state.Flights().Single(f => f.Code == "TIA1") with { Repo = "Other.Repo" });
        _time.Advance(TimeSpan.FromMinutes(1));
        _investigator.Begin(InvestigationTrigger.Ring, "TIA1", Verbs.FlightTarget("TIA1"), Evidence).ShouldBe(InvestigationStart.Started);
        _time.Advance(TimeSpan.FromMinutes(1));
        var workerId = PutWorker(SessionState.Waiting);
        // A stop of the worker ends its session row, as the real launcher's stop does; the fake launcher only records it.
        _workers.OnStop = job => _state.PutSession(_state.Sessions().Single(x => x.Id == job) with { State = SessionState.Ended, WaitingFor = null, WaitingSince = null });
        var code = await MakeFlight($"{Verbs.UnblocksFlag}=TIA1/parser");
        var run = _investigator.Runs.ShouldHaveSingleItem();

        (await _investigator.OutcomeAsync(run.Name, "TIA1", Investigator.IssueOutcome, $"issue #2 and flight {code}: the fix is in tianwen (j962)", Ct)).ShouldBeNull();

        L("parser").Report.ShouldNotBeNull().ShouldStartWith($"held for unblocker {code}");
        _workers.Stopped.ShouldContain(workerId);
        _investigator.Runs.ShouldNotContain(r => r.Key == "TIA1");
        var startedForHeld = _workers.Started.Count(w => w.Name.StartsWith("du1-tia1-", StringComparison.Ordinal));
        var watch = new LegWatch(_state, (c, _) => Task.FromResult(_state.Complete(c, null)), _time) { Pilot = "pilot" };
        for (var i = 0; i < 4; i++)
        {
            _time.Advance(TimeSpan.FromMinutes(20));
            await watch.LookAsync(Ct);
        }

        _state.Cards(openOnly: true).Where(c => c.Kind.StartsWith("worker-", StringComparison.Ordinal)).ShouldBeEmpty();
        _investigator.Begin(InvestigationTrigger.Stale, "TIA1", Verbs.FlightTarget("TIA1"), Evidence).ShouldBe(InvestigationStart.Quiet);
        // The unblocker (no legs yet) may be investigated for its own planning; the held flight never is.
        _investigator.Runs.ShouldNotContain(r => r.Key == "TIA1");
        _workers.Started.Count(w => w.Name.StartsWith("du1-tia1-", StringComparison.Ordinal)).ShouldBe(startedForHeld);

        _state.PutFlight(_state.Flights().Single(f => f.Code == code) with { State = FlightState.Landed });
        _investigator.Begin(InvestigationTrigger.Stale, "TIA1", Verbs.FlightTarget("TIA1"), Evidence).ShouldBe(InvestigationStart.Started);
    }

    [Fact]
    public async Task ALegTheInvestigatorStartedAgainDuringTheRunKeepsItsWorkerAfterAnIssueOutcomeNamingASameRepoFlight()
    {
        await PlanLegsOnly();
        _investigator.Begin(InvestigationTrigger.Stale, "TIA1", Verbs.FlightTarget("TIA1"), Evidence).ShouldBe(InvestigationStart.Started);
        _time.Advance(TimeSpan.FromMinutes(1));
        (await Leg(Verbs.StartLeg, "flight/TIA1/parser")).Ok.ShouldBeTrue();
        var workerId = PutWorker(SessionState.Waiting);
        var code = await MakeFlight();
        var run = _investigator.Runs.ShouldHaveSingleItem();

        (await _investigator.OutcomeAsync(run.Name, "TIA1", Investigator.IssueOutcome, $"issue #2 and flight {code}: a fix (j962)", Ct)).ShouldBeNull();

        var leg = L("parser");
        (leg.State, leg.WorkerJob).ShouldBe((LegState.Flying, workerId));
        _state.Flights().Single(f => f.Code == "TIA1").Connections.ShouldBeEmpty();
        _state.Cards().Single(c => c.Kind == Investigator.HandledKind).Detail.ShouldNotBeNull().ShouldContain("it was started again during this run");
    }

    [Fact]
    public async Task ALegWithNoLiveWorkerSessionRowIsHeld()
    {
        await FlyingParser();
        _time.Advance(TimeSpan.FromMinutes(1));
        _investigator.Begin(InvestigationTrigger.Stale, "TIA1", Verbs.FlightTarget("TIA1"), Evidence).ShouldBe(InvestigationStart.Started);
        _time.Advance(TimeSpan.FromMinutes(1));
        var code = await MakeFlight();
        var run = _investigator.Runs.ShouldHaveSingleItem();

        (await _investigator.OutcomeAsync(run.Name, "TIA1", Investigator.IssueOutcome, $"issue #2 and flight {code}: a fix (j962)", Ct)).ShouldBeNull();

        L("parser").State.ShouldBe(LegState.Planned);
        _state.Flights().Single(f => f.Code == "TIA1").Connections.ShouldBe([code]);
    }

    [Fact]
    public async Task ALegWhoseWorkingWorkerReportedBlockedIsHeld()
    {
        await FlyingParser();
        _time.Advance(TimeSpan.FromMinutes(1));
        _investigator.Begin(InvestigationTrigger.Stale, "TIA1", Verbs.FlightTarget("TIA1"), Evidence).ShouldBe(InvestigationStart.Started);
        _time.Advance(TimeSpan.FromMinutes(1));
        var code = await MakeFlight();
        PutWorker(SessionState.Working, Pilot.Node.Sessions.ReportBook.Blocked);
        var run = _investigator.Runs.ShouldHaveSingleItem();

        (await _investigator.OutcomeAsync(run.Name, "TIA1", Investigator.IssueOutcome, $"issue #2 and flight {code}: a fix (j962)", Ct)).ShouldBeNull();

        L("parser").State.ShouldBe(LegState.Planned);
        _state.Flights().Single(f => f.Code == "TIA1").Connections.ShouldBe([code]);
    }

    [Fact]
    public async Task ALegWithNoRecordedStartIsNotHeldAndTheHandledLineSaysSo()
    {
        await FlyingParser();
        _state.PutLeg(L("parser") with { StartedAt = null });
        _time.Advance(TimeSpan.FromMinutes(1));
        _investigator.Begin(InvestigationTrigger.Stale, "TIA1", Verbs.FlightTarget("TIA1"), Evidence).ShouldBe(InvestigationStart.Started);
        _time.Advance(TimeSpan.FromMinutes(1));
        var code = await MakeFlight();
        var run = _investigator.Runs.ShouldHaveSingleItem();

        (await _investigator.OutcomeAsync(run.Name, "TIA1", Investigator.IssueOutcome, $"issue #2 and flight {code}: a fix (j962)", Ct)).ShouldBeNull();

        L("parser").State.ShouldBe(LegState.Flying);
        var detail = _state.Cards().Single(c => c.Kind == Investigator.HandledKind).Detail.ShouldNotBeNull();
        detail.ShouldContain("no recorded start");
        detail.ShouldNotContain("started again");
    }

    [Fact]
    public async Task ALegWhoseWorkerIsWorkingIsNotHeld()
    {
        await FlyingParser();
        _time.Advance(TimeSpan.FromMinutes(1));
        _investigator.Begin(InvestigationTrigger.Stale, "TIA1", Verbs.FlightTarget("TIA1"), Evidence).ShouldBe(InvestigationStart.Started);
        _time.Advance(TimeSpan.FromMinutes(1));
        var code = await MakeFlight();
        PutWorker(SessionState.Working);
        var run = _investigator.Runs.ShouldHaveSingleItem();

        (await _investigator.OutcomeAsync(run.Name, "TIA1", Investigator.IssueOutcome, $"issue #2 and flight {code}: a fix (j962)", Ct)).ShouldBeNull();

        L("parser").State.ShouldBe(LegState.Flying);
        _state.Flights().Single(f => f.Code == "TIA1").Connections.ShouldBeEmpty();
        _state.Cards().Single(c => c.Kind == Investigator.HandledKind).Detail.ShouldNotBeNull().ShouldContain("its worker is working");
    }

    [Fact]
    public async Task AStuckLegOfAnotherRepoIsNotHeldByTheWordsAloneAndTheHandledLineSaysOnlyUnblocksHoldsIt()
    {
        await FlyingParser();
        _state.PutFlight(_state.Flights().Single(f => f.Code == "TIA1") with { Repo = "Other.Repo" });
        _time.Advance(TimeSpan.FromMinutes(1));
        _investigator.Begin(InvestigationTrigger.Ring, "TIA1", Verbs.FlightTarget("TIA1"), Evidence).ShouldBe(InvestigationStart.Started);
        _time.Advance(TimeSpan.FromMinutes(1));
        var code = await MakeFlight();
        PutWorker(SessionState.Waiting);
        var run = _investigator.Runs.ShouldHaveSingleItem();

        (await _investigator.OutcomeAsync(run.Name, "TIA1", Investigator.IssueOutcome, $"issue #2 and flight {code}: the fix is in pilot (j962)", Ct)).ShouldBeNull();

        L("parser").State.ShouldBe(LegState.Flying);
        _state.Cards().Single(c => c.Kind == Investigator.HandledKind).Detail.ShouldNotBeNull().ShouldContain("only flight create --unblocks holds a leg for another repo");
    }

    [Fact]
    public async Task AnIssueOutcomeNamingAFlightThatAlreadyUnblocksOrWasMadeBeforeTheRunHoldsNothing()
    {
        await FlyingParser();
        var before = await MakeFlight();
        _time.Advance(TimeSpan.FromMinutes(1));
        _investigator.Begin(InvestigationTrigger.Stale, "TIA1", Verbs.FlightTarget("TIA1"), Evidence).ShouldBe(InvestigationStart.Started);
        var run = _investigator.Runs.ShouldHaveSingleItem();

        (await _investigator.OutcomeAsync(run.Name, "TIA1", Investigator.IssueOutcome, $"issue #2 and flight {before}: a fix (j962)", Ct)).ShouldBeNull();

        L("parser").State.ShouldBe(LegState.Flying);
        _state.Flights().Single(f => f.Code == "TIA1").Connections.ShouldBeEmpty();
    }

    [Fact]
    public async Task ARefusedHoldIsSaidInTheHandledLineAndNeverRefusesTheOutcome()
    {
        await FlyingParser();
        _time.Advance(TimeSpan.FromMinutes(1));
        _investigator.Begin(InvestigationTrigger.Stale, "TIA1", Verbs.FlightTarget("TIA1"), Evidence);
        _time.Advance(TimeSpan.FromMinutes(1));
        var code = await MakeFlight();
        _investigator.HoldForUnblocker = (_, _, _) => throw new FlightException("no hold today");
        var run = _investigator.Runs.ShouldHaveSingleItem();

        (await _investigator.OutcomeAsync(run.Name, "TIA1", Investigator.IssueOutcome, $"issue #2 and flight {code}: a fix (j962)", Ct)).ShouldBeNull();

        var detail = _state.Cards().Single(c => c.Kind == Investigator.HandledKind).Detail.ShouldNotBeNull();
        detail.ShouldContain("Did not hold TIA1/parser");
        detail.ShouldContain("no hold today");
    }

    [Theory]
    [InlineData(InvestigationTrigger.Repeat)]
    [InlineData(InvestigationTrigger.Stale)]
    [InlineData(InvestigationTrigger.Ring)]
    public async Task BeginStartsNoRunOnAFlightHeldForAnUnblockerThatHasNotLandedAndQuietsTheCardNamingIt(InvestigationTrigger trigger)
    {
        await FlyingParser();
        var code = await MakeFlight($"{Verbs.UnblocksFlag}=TIA1/parser");
        var started = _workers.Started.Count;
        if (trigger == InvestigationTrigger.Ring)
        {
            // The real path: a ring card about to ring is held by the investigator, which quiets it.
            var card = _state.RaiseCard(CardBin.Ring, "worker-idle", "flight/TIA1/parser", "TIA1 is stuck", "its worker idle",
                [new CardChoice { Label = "Nudge it", Verb = Verbs.Say, Target = "session/abc" }]);
            var now = _state.Cards().Single(c => c.Id == card.Id);
            now.Bin.ShouldBe(CardBin.Handled);
            now.Detail.ShouldNotBeNull().ShouldContain(code);
        }
        else
        {
            _investigator.Begin(trigger, "TIA1", Verbs.FlightTarget("TIA1"), Evidence).ShouldBe(InvestigationStart.Quiet);
        }

        _investigator.Runs.ShouldBeEmpty();
        _workers.Started.Count.ShouldBe(started);
    }

    [Fact]
    public async Task OnceTheUnblockerHasLandedTheFlightIsInvestigatedAgain()
    {
        await FlyingParser();
        var code = await MakeFlight($"{Verbs.UnblocksFlag}=TIA1/parser");
        _state.PutFlight(_state.Flights().Single(f => f.Code == code) with { State = FlightState.Landed });

        _investigator.Begin(InvestigationTrigger.Stale, "TIA1", Verbs.FlightTarget("TIA1"), Evidence).ShouldBe(InvestigationStart.Started);
    }

    [Fact]
    public async Task TheLegWatchRaisesNoWorkerCardForALegOfAFlightHeldForAnUnblocker()
    {
        await FlyingParser();
        await MakeFlight($"{Verbs.UnblocksFlag}=TIA1/parser");
        _state.PutLeg(L("render") with { State = LegState.Flying, Worker = "du1-tia1-render", WorkerJob = "w9", StartedAt = Start });
        _state.PutSession(new SessionRow
        {
            Id = "w9", SessionId = "w9-0000-4000-8000-000000000000", Name = "du1-tia1-render", Kind = SessionKind.Background, Cwd = "/work/tia1", Role = SessionRole.Worker,
            Flight = "TIA1", Leg = "render", ContextWindow = 200_000, ContextTokens = 0, SpendWeighted = 0, State = SessionState.Failed, LastResponseAt = Start, StartedAt = Start,
        });
        var watch = new LegWatch(_state, (c, _) => Task.FromResult(_state.Complete(c, null)), _time) { Pilot = "pilot" };

        await watch.LookAsync(Ct);

        _state.Cards(openOnly: true).Where(c => c.Kind.StartsWith("worker-", StringComparison.Ordinal)).ShouldBeEmpty();
    }
}
