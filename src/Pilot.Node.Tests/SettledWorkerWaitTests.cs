using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// PIL1768 (PDF333c27, c30, c33): an investigator's action or issue outcome on a worker-waiting card keeps that same wait from being carded, and so
/// investigated, again until the wait changes, the worker works again, or <see cref="NodeState.DismissalHolds"/> passes, as PIL1709 does for a busy
/// process. A ring outcome is no settling. The node's own state, fake workers, fake git and a manual clock: no real process, no wall-clock wait.
/// </summary>
public sealed class SettledWorkerWaitTests : LegHoldTestsBase
{
    private const string Question = "which pin do you want?";
    private static readonly string[] Evidence = ["its worker waits"];

    private readonly NodeSettings _settings = NodeSettings.With(new NodeSettings(), NodeSettings.AutopilotKey, ["on"]).Settings.ShouldNotBeNull();
    private readonly Investigator _investigator;
    private readonly LegWatch _legWatch;
    private string _workerId = "";

    public SettledWorkerWaitTests()
    {
        var models = new RoleModels(_settings);
        models.Apply(_settings);
        _investigator = new Investigator(_state, _workers, models, new StartGate(_state, _time), new FailureLedger(), _time)
        {
            Machine = "DU1",
            DefaultFolder = "C:/watchtower",
            Pilot = "pilot",
        };
        _state.Investigations = _investigator;
        _legWatch = new LegWatch(_state, (c, _) => Task.FromResult(_state.Complete(c, null)), _time) { Pilot = "pilot" };
    }

    private void PutWorker(SessionState state, string? waitingFor, DateTimeOffset? since) =>
        _state.PutSession(new SessionRow
        {
            Id = _workerId, SessionId = _workerId + "-0000-4000-8000-000000000000", Name = "du1-tia1-parser", Kind = SessionKind.Background, Cwd = "/work/tia1", Role = SessionRole.Worker,
            Flight = "TIA1", Leg = "parser", ContextWindow = 200_000, ContextTokens = 0, SpendWeighted = 0, State = state, WaitingFor = waitingFor, WaitingSince = since,
            LastResponseAt = Start, StartedAt = Start,
        });

    private async Task LookAfter(TimeSpan span)
    {
        _time.Advance(span);
        await _legWatch.LookAsync(Ct);
    }

    private List<CardRow> WaitCards() => [.. _state.Cards().Where(c => c.Kind == LegWatch.Waiting)];

    /// <summary>A flying leg whose worker waits on a question: the first look raises one card, held by one investigator.</summary>
    private async Task<(CardRow Card, InvestigationRun Run)> Waiting()
    {
        await FlyingParser();
        _workerId = L("parser").WorkerJob.ShouldNotBeNull();
        PutWorker(SessionState.Waiting, Question, _time.GetUtcNow() - TimeSpan.FromMinutes(30));
        await _legWatch.LookAsync(Ct);
        var card = WaitCards().ShouldHaveSingleItem();
        return (card, _investigator.Runs.ShouldHaveSingleItem());
    }

    [Theory]
    [InlineData(Investigator.ActionOutcome, "answered it, job j962, card {0}: the pin is in the issue")]
    [InlineData(Investigator.IssueOutcome, "issue #1768 and flight PIL1768, card {0}: the cause")]
    public async Task ASettledWaitIsNotCardedOrInvestigatedAgain(string outcome, string why)
    {
        var (card, run) = await Waiting();

        _investigator.Outcome(run.Name, run.Key, outcome, string.Format(why, card.Id)).ShouldBeNull();
        _state.Cards().Single(c => c.Id == card.Id).Outcome.ShouldBe(Investigator.QuietOutcome);
        var started = _workers.Started.Count;

        for (var i = 0; i < 4; i++)
        {
            await LookAfter(TimeSpan.FromMinutes(20));
        }

        WaitCards().ShouldHaveSingleItem().Id.ShouldBe(card.Id);
        _state.Cards(openOnly: true).ShouldNotContain(c => c.Kind == LegWatch.Waiting);
        _workers.Started.Count.ShouldBe(started);
    }

    [Fact]
    public async Task AChangedWaitingForIsANewWaitAndRaisesANewCard()
    {
        var (card, run) = await Waiting();
        _investigator.Outcome(run.Name, run.Key, Investigator.ActionOutcome, $"answered it, job j962, card {card.Id}: the pin").ShouldBeNull();
        var started = _workers.Started.Count;

        PutWorker(SessionState.Waiting, "and which feed do you want?", _time.GetUtcNow() - TimeSpan.FromMinutes(30));
        await LookAfter(TimeSpan.FromMinutes(5));

        WaitCards().Count.ShouldBe(2);
        _workers.Started.Count.ShouldBe(started + 1);
    }

    [Fact]
    public async Task WorkingAndThenWaitingAgainIsANewWaitAndRaisesANewCard()
    {
        var (card, run) = await Waiting();
        _investigator.Outcome(run.Name, run.Key, Investigator.ActionOutcome, $"answered it, job j962, card {card.Id}: the pin").ShouldBeNull();
        var started = _workers.Started.Count;

        PutWorker(SessionState.Working, null, null);
        await LookAfter(TimeSpan.FromMinutes(5));
        PutWorker(SessionState.Waiting, Question, _time.GetUtcNow());
        await LookAfter(TimeSpan.FromMinutes(5));

        WaitCards().Count.ShouldBe(2);
        _workers.Started.Count.ShouldBe(started + 1);
    }

    [Fact]
    public async Task PastTheDismissalHoldTheSameWaitIsCardedAgain()
    {
        var (card, run) = await Waiting();
        _investigator.Outcome(run.Name, run.Key, Investigator.ActionOutcome, $"answered it, job j962, card {card.Id}: the pin").ShouldBeNull();
        var started = _workers.Started.Count;

        await LookAfter(_state.DismissalHolds + TimeSpan.FromMinutes(1));

        WaitCards().Count.ShouldBe(2);
        _workers.Started.Count.ShouldBe(started + 1);
    }

    [Fact]
    public async Task ARingOutcomeRingsTheCardAndIsNoSettling()
    {
        var (card, run) = await Waiting();

        _investigator.Outcome(run.Name, run.Key, Investigator.RingOutcome, "Tried: read its question, job j962. Needed: tell it which pin to use.").ShouldBeNull();

        _state.Cards().Single(c => c.Id == card.Id).Outcome.ShouldNotBe(Investigator.QuietOutcome);
        NodeState.IsInvestigatorsSettling(_state.Cards().Single(c => c.Id == card.Id)).ShouldBeFalse();
    }

    [Fact]
    public async Task APersonsDismissalHoldsOnlyThatWaitAndAChangedWaitingForRaisesANewCard()
    {
        var (card, _) = await Waiting();

        _state.CloseCard(card.Id, "dismissed: not now", "gui").ShouldBeTrue();
        var started = _workers.Started.Count;
        for (var i = 0; i < 3; i++)
        {
            await LookAfter(TimeSpan.FromMinutes(20));
        }

        WaitCards().ShouldHaveSingleItem().Id.ShouldBe(card.Id);
        _workers.Started.Count.ShouldBe(started);

        PutWorker(SessionState.Waiting, "and which feed do you want?", _time.GetUtcNow() - TimeSpan.FromMinutes(30));
        await LookAfter(TimeSpan.FromMinutes(5));

        WaitCards().Count.ShouldBe(2);
    }

    [Fact]
    public async Task ASettledBlockedWaitReadBackAfterARestartIsNeitherNudgedNorRungNorInvestigatedAgain()
    {
        await FlyingParser();
        _workerId = L("parser").WorkerJob.ShouldNotBeNull();
        var since = _time.GetUtcNow() - TimeSpan.FromMinutes(30);
        PutWorker(SessionState.Waiting, Question, since);
        await _legWatch.LookAsync(Ct);
        var card = WaitCards().ShouldHaveSingleItem();
        var run = _investigator.Runs.ShouldHaveSingleItem();
        _investigator.Outcome(run.Name, run.Key, Investigator.ActionOutcome, $"answered it, job j962, card {card.Id}: the pin").ShouldBeNull();
        var started = _workers.Started.Count;
        var cards = _state.Cards().Count();

        // A restart: a fresh LegWatch over the same state, the worker row as the restored blocked report builds it (same WaitingSince and WaitingFor).
        var restarted = new LegWatch(_state, (c, _) => Task.FromResult(_state.Complete(c, null)), _time) { Pilot = "pilot" };
        PutWorker(SessionState.Waiting, Question, since);
        for (var i = 0; i < 3; i++)
        {
            _time.Advance(restarted.IdleGrace + TimeSpan.FromMinutes(20));
            await restarted.LookAsync(Ct);
        }

        _workers.Started.Count.ShouldBe(started);
        _state.Cards().Count().ShouldBe(cards);
        _state.Cards(openOnly: true).ShouldNotContain(c => c.Kind == LegWatch.Waiting || c.Kind == "worker-nudged" || c.Kind == "worker-idle");
        _investigator.Runs.ShouldBeEmpty();
    }
}
