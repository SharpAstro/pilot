using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// PIL1988 cause 3: a worker read as Idle (its blocked report lost) whose own worker-waiting ring is still open is nudged as before, but past
/// its nudges neither stall ring is raised and no investigator starts, until that ring closes. The node's own state, fake workers, fake git and
/// a manual clock: no real process, no wall-clock wait.
/// </summary>
public sealed class RungWaitHoldsIdleTests : LegHoldTestsBase
{
    private const string Question = "which pin do you want?";

    private readonly NodeSettings _settings = NodeSettings.With(new NodeSettings(), NodeSettings.AutopilotKey, ["on"]).Settings.ShouldNotBeNull();
    private readonly LegWatch _idleWatch;
    private readonly ReportBook _reports = new();
    private string _workerId = "";

    private string? _refuse;
    private int _planeHeads;

    public RungWaitHoldsIdleTests() =>
        _idleWatch = new LegWatch(_state, (c, _) => Task.FromResult(_state.Complete(c, _refuse)), _time)
        {
            Pilot = "pilot",
            Reports = _reports,
            PlaneHead = (_, _) =>
            {
                _planeHeads++;
                return Task.FromResult<string?>("a-head-other-than-the-start");
            },
        };

    private void PutWorker(string id, SessionState state, string? waitingFor, DateTimeOffset? since) =>
        _state.PutSession(new SessionRow
        {
            Id = id, SessionId = id + "-0000-4000-8000-000000000000", Name = "du1-tia1-parser", Kind = SessionKind.Background, Cwd = "/work/tia1", Role = SessionRole.Worker,
            Flight = "TIA1", Leg = "parser", ContextWindow = 200_000, ContextTokens = 0, SpendWeighted = 0, State = state, WaitingFor = waitingFor, WaitingSince = since,
            LastResponseAt = Start, StartedAt = Start,
        });

    private async Task LookAfter(TimeSpan span)
    {
        _time.Advance(span);
        await _idleWatch.LookAsync(Ct);
    }

    private List<CardRow> Of(string kind) => [.. _state.Cards().Where(c => c.Kind == kind)];

    private async Task<CardRow> RungWaiting()
    {
        await FlyingParser();
        _workerId = L("parser").WorkerJob.ShouldNotBeNull();
        PutWorker(_workerId, SessionState.Waiting, Question, _time.GetUtcNow() - TimeSpan.FromMinutes(30));
        await _idleWatch.LookAsync(Ct);
        return Of(LegWatch.Waiting).ShouldHaveSingleItem();
    }

    private async Task LookPastTheNudges()
    {
        for (var i = 0; i < _idleWatch.MaxNudges + 6; i++)
        {
            await LookAfter(_idleWatch.IdleGrace + TimeSpan.FromMinutes(5));
        }
    }

    [Fact]
    public async Task AnOpenWaitingRingHoldsTheStallRingPastTheNudgesAndSaysSoOnce()
    {
        var card = await RungWaiting();
        PutWorker(_workerId, SessionState.Idle, null, null);
        var started = _workers.Started.Count;

        await LookPastTheNudges();

        Of("worker-nudged").Count.ShouldBe(_idleWatch.MaxNudges);
        Of(LegWatch.Idle).ShouldBeEmpty();
        _workers.Started.Count.ShouldBe(started);
        Of(LegWatch.WaitRungHeld).ShouldHaveSingleItem().Title.ShouldContain(card.Id);
    }

    [Fact]
    public async Task AHeldStallCostsNoGitRunThroughTheTickingPass()
    {
        await RungWaiting();
        L("parser").StartHead.ShouldNotBeNull();
        PutWorker(_workerId, SessionState.Idle, null, null);
        _planeHeads = 0;

        await LookPastTheNudges();

        _planeHeads.ShouldBe(0);
        Of(LegWatch.Idle).ShouldBeEmpty();
    }

    [Fact]
    public async Task ANudgeTheNodeCannotDeliverIsHeldWhileTheWaitingRingIsOpen()
    {
        var card = await RungWaiting();
        PutWorker(_workerId, SessionState.Idle, null, null);
        _refuse = "the folder is gone";

        await LookPastTheNudges();

        Of(LegWatch.Idle).ShouldBeEmpty();
        Of(LegWatch.WaitRungHeld).ShouldHaveSingleItem().Title.ShouldContain(card.Id);
    }

    [Fact]
    public async Task ANudgeTheNodeCannotDeliverRingsWithTheStallCauseWithNoWaitingRing()
    {
        await FlyingParser();
        _workerId = L("parser").WorkerJob.ShouldNotBeNull();
        PutWorker(_workerId, SessionState.Idle, null, null);
        _refuse = "the folder is gone";

        await LookPastTheNudges();

        var ring = Of(LegWatch.Idle).ShouldHaveSingleItem();
        ring.Title.ShouldContain("cannot be nudged");
        ring.Cause.ShouldBe(LegWatch.StallCause(_state.Sessions().Single(s => s.Id == _workerId)));
    }

    [Fact]
    public async Task AWaitingRingWhoseAnswerIsUnderwayNoLongerHoldsTheStallRing()
    {
        var card = await RungWaiting();
        _state.BeginAnswering(card.Id, "Tell it", "cli", null, TimeSpan.FromHours(1)).Taken.ShouldNotBeNull();
        PutWorker(_workerId, SessionState.Idle, null, null);

        await LookPastTheNudges();

        Of(LegWatch.Idle).ShouldNotBeEmpty();
        Of(LegWatch.WaitRungHeld).ShouldBeEmpty();
    }

    [Fact]
    public async Task AWaitingRingThePersonAnsweredInTheWorkersSessionNoLongerHoldsTheStallRing()
    {
        var card = await RungWaiting();
        PutWorker(_workerId, SessionState.Idle, null, null);
        _state.PutSession(_state.Sessions().Single(s => s.Id == _workerId) with { PersonPromptAt = card.At + TimeSpan.FromMinutes(1) });

        await LookPastTheNudges();

        var rings = Of(LegWatch.Idle);
        rings.ShouldNotBeEmpty();
        var cause = LegWatch.StallCause(_state.Sessions().Single(s => s.Id == _workerId));
        rings.ShouldAllBe(c => c.Cause == cause);
        Of(LegWatch.WaitRungHeld).ShouldBeEmpty();
    }

    [Fact]
    public async Task AWaitingRingWhoseWaitTheBookSawEndNoLongerHoldsTheStallRing()
    {
        var card = await RungWaiting();
        PutWorker(_workerId, SessionState.Idle, null, null);
        _reports.Worked(_state.Sessions().Single(s => s.Id == _workerId).SessionId, card.At + TimeSpan.FromMinutes(1));

        await LookPastTheNudges();

        Of(LegWatch.Idle).ShouldNotBeEmpty();
        Of(LegWatch.WaitRungHeld).ShouldBeEmpty();
    }

    [Fact]
    public async Task AWorkerThatWorkedAndStallsLaterRingsAsBefore()
    {
        await RungWaiting();
        PutWorker(_workerId, SessionState.Working, null, null);
        await LookAfter(TimeSpan.FromMinutes(5));
        Of(LegWatch.Waiting).ShouldAllBe(c => c.ClosedAt != null);
        PutWorker(_workerId, SessionState.Idle, null, null);

        await LookPastTheNudges();

        Of(LegWatch.Idle).ShouldNotBeEmpty();
        Of(LegWatch.WaitRungHeld).ShouldBeEmpty();
    }

    [Fact]
    public async Task AnOpenWaitingRingOfAnEarlierWorkerRowHoldsNothing()
    {
        await RungWaiting();
        _workerId = "c999";
        _state.PutLeg(L("parser") with { WorkerJob = _workerId });
        PutWorker(_workerId, SessionState.Idle, null, null);

        await LookPastTheNudges();

        Of(LegWatch.Idle).ShouldNotBeEmpty();
        Of(LegWatch.WaitRungHeld).ShouldBeEmpty();
    }

    [Fact]
    public async Task AWaitingCardHeldOpenByItsInvestigatorAlsoHoldsTheStallRing()
    {
        var models = new RoleModels(_settings);
        models.Apply(_settings);
        var investigator = new Investigator(_state, _workers, models, new StartGate(_state, _time), new FailureLedger(), _time)
        {
            Machine = "DU1",
            DefaultFolder = "C:/watchtower",
            Pilot = "pilot",
        };
        _state.Investigations = investigator;
        var card = await RungWaiting();
        investigator.Runs.ShouldHaveSingleItem();
        PutWorker(_workerId, SessionState.Idle, null, null);
        var started = _workers.Started.Count;

        await LookPastTheNudges();

        Of(LegWatch.Idle).ShouldBeEmpty();
        investigator.Runs.ShouldHaveSingleItem();
        _workers.Started.Count.ShouldBe(started);
        Of(LegWatch.WaitRungHeld).ShouldHaveSingleItem().Title.ShouldContain(card.Id);
    }
}
