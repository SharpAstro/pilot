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
    private readonly ReportBook _reports = new();
    private readonly LegWatch _idleWatch;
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
        _idleWatch = new LegWatch(_state, (c, _) => Task.FromResult(_state.Complete(c, null)), _time) { Pilot = "pilot", Reports = _reports };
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

    private string SessionIdOfWorker => _workerId + "-0000-4000-8000-000000000000";

    private static readonly string[] IdleKinds = ["worker-nudged", "worker-idle"];

    /// <summary>A settled wait, then the worker read as Idle (its blocked report lost); returns the settled card and the starts so far.</summary>
    private async Task<(CardRow Card, int Started)> SettledThenIdle()
    {
        var (card, run) = await Waiting();
        _investigator.Outcome(run.Name, run.Key, Investigator.ActionOutcome, $"answered it, job j962, card {card.Id}: the pin").ShouldBeNull();
        var settled = _state.Cards().Single(c => c.Id == card.Id);
        PutWorker(SessionState.Idle, null, null);
        return (settled, _workers.Started.Count);
    }

    private async Task LookIdleAfter(TimeSpan span)
    {
        _time.Advance(span);
        await _idleWatch.LookAsync(Ct);
    }

    private List<CardRow> IdleCards() => [.. _state.Cards().Where(c => IdleKinds.Contains(c.Kind) || c.Kind == LegWatch.Waiting && c.State == CardState.Open)];

    [Fact]
    public async Task ASettledWaitReadIdleIsNotNudgedRungOrInvestigatedAndSaysSoOnce()
    {
        var (card, started) = await SettledThenIdle();
        var cards = _state.Cards().Length;

        for (var i = 0; i < 8; i++)
        {
            await LookIdleAfter(_idleWatch.IdleGrace + TimeSpan.FromMinutes(5));
        }

        IdleCards().ShouldBeEmpty();
        _workers.Started.Count.ShouldBe(started);
        var said = _state.Cards().Where(c => c.Kind == LegWatch.SettledWaitHeld && c.Title.Contains(card.Id, StringComparison.Ordinal)).ToList();
        said.ShouldHaveSingleItem();
        _state.Cards().Length.ShouldBe(cards + 1);
    }

    [Fact]
    public async Task APersonsPromptAfterTheCardEndsTheHoldAndTheWorkerIsNudged()
    {
        var (card, _) = await SettledThenIdle();
        _state.PutSession(_state.Sessions().Single(s => s.Id == _workerId) with { PersonPromptAt = card.At + TimeSpan.FromMinutes(1) });

        await LookIdleAfter(_idleWatch.IdleGrace + TimeSpan.FromMinutes(5));

        _state.Cards().ShouldNotContain(c => c.Kind == LegWatch.SettledWaitHeld && c.Title.Contains(card.Id, StringComparison.Ordinal));
        _state.Cards().ShouldContain(c => c.Kind == "worker-nudged");
    }

    [Fact]
    public async Task TheEndOfTheWaitInTheBookEndsTheHoldAndTheWorkerIsNudged()
    {
        var (card, _) = await SettledThenIdle();
        _reports.Accept(SessionIdOfWorker, ReportBook.Blocked, Question, null, card.At);
        _time.Advance(TimeSpan.FromMinutes(1));
        _reports.Worked(SessionIdOfWorker, _time.GetUtcNow());

        await LookIdleAfter(_idleWatch.IdleGrace + TimeSpan.FromMinutes(5));

        _state.Cards().ShouldContain(c => c.Kind == "worker-nudged");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task APersonsAnswerThroughTheNodeOrWorkEndsTheHoldWithNoBlockedReportSeeded(bool answered)
    {
        var (card, _) = await SettledThenIdle();
        _time.Advance(TimeSpan.FromMinutes(1));
        if (answered)
        {
            _reports.Answered(SessionIdOfWorker, _time.GetUtcNow());
        }
        else
        {
            _reports.Worked(SessionIdOfWorker, _time.GetUtcNow());
        }

        await LookIdleAfter(_idleWatch.IdleGrace + TimeSpan.FromMinutes(5));

        _state.Cards().ShouldNotContain(c => c.Kind == LegWatch.SettledWaitHeld && c.Title.Contains(card.Id, StringComparison.Ordinal));
        _state.Cards().ShouldContain(c => c.Kind == "worker-nudged");
    }

    [Theory]
    [InlineData(SessionState.Ended, false)]
    [InlineData(SessionState.Idle, true)]
    public async Task AnEndedOrGoneWorkerIsNotHeldByTheSettledWait(SessionState state, bool gone)
    {
        var (card, _) = await SettledThenIdle();
        _state.PutSession(_state.Sessions().Single(s => s.Id == _workerId) with { State = gone ? SessionState.Idle : state, Gone = gone });

        await LookIdleAfter(_idleWatch.IdleGrace + TimeSpan.FromMinutes(5));

        _state.Cards().ShouldNotContain(c => c.Kind == LegWatch.SettledWaitHeld && c.Title.Contains(card.Id, StringComparison.Ordinal));
    }

    [Fact]
    public async Task PastTheDismissalHoldTheIdleWorkerIsNudged()
    {
        var (card, _) = await SettledThenIdle();

        await LookIdleAfter(_state.DismissalHolds + TimeSpan.FromMinutes(1));

        _state.Cards().ShouldNotContain(c => c.Kind == LegWatch.SettledWaitHeld && c.Title.Contains(card.Id, StringComparison.Ordinal));
        _state.Cards().ShouldContain(c => c.Kind == "worker-nudged");
    }

    [Fact]
    public async Task AFreshWorkerOfTheLegIsNudgedAsBefore()
    {
        var (card, _) = await SettledThenIdle();
        _workerId = "c999";
        _state.PutLeg(L("parser") with { WorkerJob = _workerId });
        PutWorker(SessionState.Idle, null, null);

        await LookIdleAfter(_idleWatch.IdleGrace + TimeSpan.FromMinutes(5));

        _state.Cards().ShouldNotContain(c => c.Kind == LegWatch.SettledWaitHeld && c.Title.Contains(card.Id, StringComparison.Ordinal));
        _state.Cards().ShouldContain(c => c.Kind == "worker-nudged");
    }

    [Fact]
    public async Task ALegWatchWithNoReportBookKeepsTheLadder()
    {
        var (card, _) = await SettledThenIdle();

        await LookAfter(_legWatch.IdleGrace + TimeSpan.FromMinutes(5));

        _state.Cards().ShouldNotContain(c => c.Kind == LegWatch.SettledWaitHeld && c.Title.Contains(card.Id, StringComparison.Ordinal));
        _state.Cards().ShouldContain(c => c.Kind == "worker-nudged");
    }

    [Theory]
    [InlineData(SessionState.Waiting)]
    [InlineData(SessionState.Idle)]
    public async Task ASettledWaitKeptInTheFileHoldsAFreshLegWatchAfterARestart(SessionState readAs)
    {
        var data = Path.Combine(Path.GetTempPath(), "pilot-settled-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var file = ReportBook.FileIn(data);
            await FlyingParser();
            _workerId = L("parser").WorkerJob.ShouldNotBeNull();
            var since = _time.GetUtcNow() - TimeSpan.FromMinutes(30);
            new ReportBook(file).Accept(SessionIdOfWorker, ReportBook.Blocked, Question, null, since).ShouldBeTrue();
            PutWorker(SessionState.Waiting, Question, since);
            await _legWatch.LookAsync(Ct);
            var card = WaitCards().ShouldHaveSingleItem();
            var run = _investigator.Runs.ShouldHaveSingleItem();
            _investigator.Outcome(run.Name, run.Key, Investigator.ActionOutcome, $"answered it, job j962, card {card.Id}: the pin").ShouldBeNull();
            var started = _workers.Started.Count;

            // A restart: a new book over the same file and a fresh LegWatch over the same state. The worker reads as the restored report builds
            // it (Waiting, same WaitingSince) or, its report lost all the same, Idle.
            var restored = new ReportBook(file);
            restored.Of(SessionIdOfWorker).ShouldNotBeNull().State.ShouldBe(ReportBook.Blocked);
            var restarted = new LegWatch(_state, (c, _) => Task.FromResult(_state.Complete(c, null)), _time) { Pilot = "pilot", Reports = restored };
            PutWorker(readAs, readAs == SessionState.Waiting ? Question : null, readAs == SessionState.Waiting ? since : null);
            for (var i = 0; i < 6; i++)
            {
                _time.Advance(restarted.IdleGrace + TimeSpan.FromMinutes(5));
                await restarted.LookAsync(Ct);
            }

            _workers.Started.Count.ShouldBe(started);
            _state.Cards().ShouldNotContain(c => IdleKinds.Contains(c.Kind));
            _state.Cards(openOnly: true).ShouldNotContain(c => c.Kind == LegWatch.Waiting);
            _investigator.Runs.ShouldBeEmpty();
        }
        finally
        {
            if (Directory.Exists(data))
            {
                TestDirs.DeleteTree(data);
            }
        }
    }
}
