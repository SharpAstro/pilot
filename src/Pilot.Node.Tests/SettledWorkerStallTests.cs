using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// PIL1988: a worker's stall (worker-idle after its nudges) an investigator settled holds while that stall stands, as PIL1768 does for a wait:
/// the next look raises no card, starts no investigator and reads no plane; the worker taking a turn makes a new cause. Fake clock, fake
/// workers, fake git: no real process, no wall-clock wait.
/// </summary>
public sealed class SettledWorkerStallTests : LegHoldTestsBase
{
    private const int MaxLooks = 6;

    private readonly NodeSettings _settings = NodeSettings.With(new NodeSettings(), NodeSettings.AutopilotKey, ["on"]).Settings.ShouldNotBeNull();
    private readonly Investigator _investigator;
    private readonly LegWatch _stallWatch;
    private string _workerId = "";

    public SettledWorkerStallTests()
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
        _stallWatch = new LegWatch(_state, (c, _) => Task.FromResult(_state.Complete(c, _refuse)), _time) { Pilot = "pilot", Reports = new ReportBook() };
    }

    private string? _refuse;

    [Fact]
    public async Task ASettledStallOfANudgeTheNodeCannotDeliverIsNotCardedAgain()
    {
        _refuse = "the folder is gone";
        var (card, run) = await Stalled();
        card.Title.ShouldContain("cannot be nudged");
        _investigator.Outcome(run.Name, run.Key, Investigator.ActionOutcome, $"answered it, job j962, card {card.Id}: told it").ShouldBeNull();
        var started = _workers.Started.Count;

        for (var i = 0; i < 2; i++)
        {
            await Look(_stallWatch.IdleGrace + TimeSpan.FromMinutes(1));
        }

        IdleCards().ShouldHaveSingleItem().Id.ShouldBe(card.Id);
        _investigator.Runs.ShouldBeEmpty();
        _workers.Started.Count.ShouldBe(started);
    }

    private void PutWorker(DateTimeOffset lastResponse) =>
        _state.PutSession(new SessionRow
        {
            Id = _workerId, SessionId = _workerId + "-0000-4000-8000-000000000000", Name = "du1-tia1-parser", Kind = SessionKind.Background, Cwd = "/work/tia1", Role = SessionRole.Worker,
            Flight = "TIA1", Leg = "parser", ContextWindow = 200_000, ContextTokens = 0, SpendWeighted = 0, State = SessionState.Idle,
            LastResponseAt = lastResponse, StartedAt = Start,
        });

    private SessionRow Worker => _state.Sessions().Single(s => s.Id == _workerId);

    private async Task Look(TimeSpan span)
    {
        _time.Advance(span);
        await _stallWatch.LookAsync(Ct);
    }

    private List<CardRow> IdleCards() => [.. _state.Cards().Where(c => c.Kind == LegWatch.Idle)];

    /// <summary>Looks past the grace until the worker is nudged out and rings (bounded).</summary>
    private async Task LookUntilRung(int count)
    {
        for (var i = 0; i < MaxLooks && IdleCards().Count < count; i++)
        {
            await Look(_stallWatch.IdleGrace + TimeSpan.FromMinutes(1));
        }
    }

    private async Task<(CardRow Card, InvestigationRun Run)> Stalled(string? report = null)
    {
        await FlyingParser();
        _workerId = L("parser").WorkerJob.ShouldNotBeNull();
        if (report is not null)
        {
            _state.PutLeg(L("parser") with { Report = report });
        }
        PutWorker(Start);
        await LookUntilRung(1);
        return (IdleCards().ShouldHaveSingleItem(), _investigator.Runs.ShouldHaveSingleItem());
    }

    [Fact]
    public async Task ANudgedOutWorkerRingsWithOneStallCauseHeldByOneInvestigator()
    {
        var (card, _) = await Stalled();

        card.Cause.ShouldBe(LegWatch.StallCause(Worker));
        LegWatch.IsStallCause(card.Cause.ShouldNotBeNull()).ShouldBeTrue();
    }

    [Theory]
    [InlineData(Investigator.ActionOutcome, "answered it, job j962, card {0}: told it")]
    [InlineData(Investigator.IssueOutcome, "issue #1988 and flight PIL1988, card {0}: the cause")]
    public async Task ASettledStallIsNotCardedInvestigatedOrReadAgain(string outcome, string why)
    {
        var (card, run) = await Stalled();
        _investigator.Outcome(run.Name, run.Key, outcome, string.Format(why, card.Id)).ShouldBeNull();
        var started = _workers.Started.Count;

        for (var i = 0; i < 4; i++)
        {
            await Look(_stallWatch.IdleGrace + TimeSpan.FromMinutes(1));
        }

        IdleCards().ShouldHaveSingleItem().Id.ShouldBe(card.Id);
        _state.Cards(openOnly: true).ShouldNotContain(c => c.Kind == LegWatch.Idle);
        _investigator.Runs.ShouldBeEmpty();
        _workers.Started.Count.ShouldBe(started);
    }

    [Fact]
    public async Task ANewTurnByTheWorkerMakesANewCauseAndALaterStallRingsAgain()
    {
        var (card, run) = await Stalled();
        _investigator.Outcome(run.Name, run.Key, Investigator.ActionOutcome, $"answered it, job j962, card {card.Id}: told it").ShouldBeNull();

        var started = _workers.Started.Count;
        PutWorker(_time.GetUtcNow());
        await LookUntilRung(2);

        var cards = IdleCards();
        cards.Count.ShouldBe(2);
        var fresh = cards.Single(c => c.Id != card.Id);
        fresh.Cause.ShouldBe(LegWatch.StallCause(Worker));
        fresh.Cause.ShouldNotBe(card.Cause);
        _workers.Started.Count.ShouldBe(started + 1);
    }

    [Fact]
    public async Task PastTheDismissalHoldTheSameStallIsCardedAgain()
    {
        var (card, run) = await Stalled();
        _investigator.Outcome(run.Name, run.Key, Investigator.ActionOutcome, $"answered it, job j962, card {card.Id}: told it").ShouldBeNull();

        await Look(_state.DismissalHolds + TimeSpan.FromMinutes(1));

        IdleCards().Count.ShouldBe(2);
    }

    [Fact]
    public async Task ARingOutcomeIsNoSettling()
    {
        var (card, run) = await Stalled();

        _investigator.Outcome(run.Name, run.Key, Investigator.RingOutcome, "Tried: read its transcript, job j962. Needed: tell it what to do.").ShouldBeNull();

        NodeState.IsInvestigatorsSettling(_state.Cards().Single(c => c.Id == card.Id)).ShouldBeFalse();
    }

    [Fact]
    public async Task AQuietlySettledWorkerIdleCardWithNoStallCauseIsNotASettling()
    {
        var (card, _) = await Stalled();
        var plain = card with { Cause = null, State = CardState.Closed, Outcome = Investigator.QuietOutcome, ClosedBy = "node" };

        NodeState.IsInvestigatorsSettling(plain).ShouldBeFalse();
        NodeState.IsInvestigatorsSettling(plain with { Cause = LegWatch.StallCause(Worker) }).ShouldBeTrue();
    }

    [Theory]
    [InlineData("held for unblocker PIL9: waits for its package", false)]
    [InlineData("parser written, tests still red", true)]
    public async Task OnlyAWorkersOwnReportIsQuotedInTheStallRing(string report, bool quoted)
    {
        var (card, _) = await Stalled(report);

        (card.Detail ?? "").Contains("leg's report:", StringComparison.Ordinal).ShouldBe(quoted);
    }
}
