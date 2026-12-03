using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// Pilot #1699: a hold given to an investigator is a status on the flight, not a card. The flight says "held: an investigator is looking at
/// <why>" while the investigator works; a card appears, once, only when the investigator fails (ends without settling, rings, errors, is stopped,
/// times out, or none can start); a settled hold clears the status and raises nothing. In-memory node, fake launcher, manual clock.
/// </summary>
public sealed class InvestigatorHoldStatusTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 24, 9, 0, 0, TimeSpan.Zero);

    private readonly ManualTime _time = new(Start);
    private readonly NodeState _state;
    private readonly FakeWorkers _workers = new();
    private readonly RoleModels _models;
    private readonly Investigator _investigator;

    public InvestigatorHoldStatusTests()
    {
        _state = new NodeState(new InMemoryJournal(), _time);
        var settings = NodeSettings.With(new NodeSettings(), NodeSettings.AutopilotKey, ["on"]).Settings.ShouldNotBeNull();
        _models = new RoleModels(settings);
        _investigator = new Investigator(_state, _workers, _models, new StartGate(_state, _time), new FailureLedger(), _time)
        {
            Machine = "DE1", DefaultFolder = "C:/watchtower", Pilot = "pilot", RepoOf = code => code == "PIL1" ? "C:/r/pilot" : null,
        };
        _state.Investigations = _investigator;
        _state.PutFlight(new FlightRow
        {
            Code = "PIL1", Repo = "pilot", RepoPath = "C:/r/pilot", Issue = 1, Branch = "flight/pil1", Worktree = "C:/r/pilot/.claude/worktrees/PIL1",
            Base = "origin/main", State = FlightState.Flying, CreatedAt = Start,
        });
    }

    private const string Title = "PIL1's worker is idle";

    private CardRow Raise() =>
        _state.RaiseCard(CardBin.Ring, "worker-idle", "flight/PIL1/node", Title, "its session sat idle 40 m (job j962)",
            [new CardChoice { Label = "Nudge it", Verb = Verbs.Say, Target = "session/abc" }]);

    private FlightRow Flight() => _state.Flights().Single(f => f.Code == "PIL1");

    private string? Status() => FlightWaiting.HoldingText(Flight());

    private void RangOnce(CardRow card)
    {
        _state.Cards().Single(c => c.Id == card.Id).Bin.ShouldBe(CardBin.Ring);
        _state.Cards(openOnly: true).Count(c => c.Bin == CardBin.Ring).ShouldBe(1);
        Flight().InvestigatorHold.ShouldBeNull();
        Status().ShouldBeNull();
    }

    [Fact]
    public async Task WhileAnInvestigatorWorksTheFlightSaysSoAndNoCardIsOpenForThePerson()
    {
        var card = Raise();
        await _investigator.SettledAsync();

        Status().ShouldBe($"held: an investigator is looking at {Title}");
        _state.Cards(openOnly: true).ShouldNotContain(c => c.Bin == CardBin.ForYou || c.Bin == CardBin.Ring);
        _state.Cards().Single(c => c.Id == card.Id).Bin.ShouldBe(CardBin.Handled);
    }

    [Fact]
    public async Task ASettledHoldClearsTheStatusAndRaisesNoCard()
    {
        Raise();
        await _investigator.SettledAsync();

        _investigator.Outcome("de1-investigate-pil1", "PIL1", Investigator.ActionOutcome, "nudged the worker: job j962 shows it moving").ShouldBeNull();
        await _investigator.SettledAsync();

        Flight().InvestigatorHold.ShouldBeNull();
        Status().ShouldBeNull();
        _state.Cards(openOnly: true).ShouldNotContain(c => c.Bin == CardBin.ForYou || c.Bin == CardBin.Ring);
        _state.Cards().ShouldNotContain(c => c.Bin == CardBin.Ring);
    }

    [Fact]
    public async Task TheRingOutcomeClearsTheStatusAndRingsOnce()
    {
        var card = Raise();
        await _investigator.SettledAsync();

        _investigator.Outcome("de1-investigate-pil1", "PIL1", Investigator.RingOutcome, "Tried: a nudge. Needed: your word.").ShouldBeNull();

        RangOnce(card);
    }

    [Fact]
    public async Task ARefusedOutcomeLeavesTheHoldAndATimeoutRingsIt()
    {
        var card = Raise();
        await _investigator.SettledAsync();

        _investigator.Outcome("de1-investigate-pil1", "PIL1", Investigator.ActionOutcome, "").ShouldNotBeNull();
        Status().ShouldNotBeNull();

        _time.Advance(_investigator.RunFor);
        _investigator.Look();
        await _investigator.SettledAsync();

        RangOnce(card);
    }

    [Fact]
    public async Task AnInvestigatorStoppedOrEndedWithoutAnOutcomeRingsOnce()
    {
        var card = Raise();
        await _investigator.SettledAsync();
        var job = _investigator.Runs.Single().Job.ShouldNotBeNull();
        _state.PutSession(new SessionRow
        {
            Id = job, SessionId = job + "-0000-4000-8000-000000000000", Name = "de1-investigate-pil1", Kind = SessionKind.Background, Cwd = "C:/x", Role = SessionRole.Investigator,
            ContextTokens = 1, ContextWindow = 200_000, State = SessionState.Ended, SpendWeighted = 0, StartedAt = Start,
        });

        _investigator.Look();

        RangOnce(card);
    }

    [Fact]
    public async Task AnInvestigatorThatErrorsOnStartRingsOnce()
    {
        _workers.Fail = new InvalidOperationException("claude refused");

        var card = Raise();
        await _investigator.SettledAsync();

        RangOnce(card);
    }

    [Fact]
    public void NoInvestigatorAbleToStartRingsOnceWhateverTheReason()
    {
        // The start gate (5-hour window) holds the start.
        _state.PutUsage(new UsageRow { ReadAt = Start, FiveHour = new UsageWindow { UsedPercent = 97, ResetsAt = Start.AddHours(2) } });

        RangOnce(Raise());
    }

    [Fact]
    public void TheSwitchOffRingsAsBeforeAndShowsNoHold()
    {
        var off = NodeSettings.With(new NodeSettings(), NodeSettings.AutopilotKey, ["off"]).Settings.ShouldNotBeNull();
        _models.Apply(off);

        RangOnce(Raise());
    }

    [Fact]
    public async Task TheSwitchTurnedOffMidRunRingsOnce()
    {
        var card = Raise();
        await _investigator.SettledAsync();
        Status().ShouldNotBeNull();

        _models.Apply(NodeSettings.With(new NodeSettings(), NodeSettings.AutopilotKey, ["off"]).Settings.ShouldNotBeNull());
        _investigator.Look();

        RangOnce(card);
    }

    [Fact]
    public async Task AHoldOnlyARestartRemembersIsRungAtTheFirstLookAndTheStatusGoes()
    {
        var card = Raise();
        await _investigator.SettledAsync();
        var next = new Investigator(_state, new FakeWorkers(), _models, new StartGate(_state, _time), new FailureLedger(), _time) { Machine = "DE1", DefaultFolder = "C:/watchtower", Pilot = "pilot" };
        _state.Investigations = next;

        next.Look();

        RangOnce(card);
    }

    [Fact]
    public async Task PastThePerDayBoundTheHoldIsNeverTakenAndRingsOnceWithNoStatus()
    {
        var on = NodeSettings.With(new NodeSettings(), NodeSettings.AutopilotKey, ["on"]).Settings.ShouldNotBeNull();
        _models.Apply(NodeSettings.With(on, NodeSettings.AutopilotInvestigationsKey, ["1"]).Settings.ShouldNotBeNull());
        Raise();
        await _investigator.SettledAsync();
        _investigator.Outcome("de1-investigate-pil1", "PIL1", Investigator.ActionOutcome, "nudged the worker: job j962 shows it moving").ShouldBeNull();
        await _investigator.SettledAsync();
        Status().ShouldBeNull();

        var second = _state.RaiseCard(CardBin.Ring, "pr-red", "flight/PIL1/node", "PIL1's PR is red", "its checks failed",
            [new CardChoice { Label = "Look", Verb = Verbs.Say, Target = "session/abc" }]);

        // The held card rings as it would have; the bound itself is said once, on its own ring card.
        _state.Cards().Single(c => c.Id == second.Id).Bin.ShouldBe(CardBin.Ring);
        _state.Cards(openOnly: true).Count(c => c.Kind == Investigator.BoundKind).ShouldBe(1);
        Flight().InvestigatorHold.ShouldBeNull();
        Status().ShouldBeNull();
    }

    [Fact]
    public async Task WithTheMostInvestigatorsAlreadyRunningTheNextHoldRingsOnceWithNoStatusAndTheRunningOneKeepsIts()
    {
        var one = new Investigator(_state, _workers, _models, new StartGate(_state, _time), new FailureLedger(), _time)
        {
            Machine = "DE1", DefaultFolder = "C:/watchtower", Pilot = "pilot", MostAtOnce = 1, RepoOf = _ => "C:/r/pilot",
        };
        _state.Investigations = one;
        Raise();
        await one.SettledAsync();
        _state.PutFlight(Flight() with { Code = "PIL2", Issue = 2, Branch = "flight/pil2", Worktree = "C:/r/pilot/.claude/worktrees/PIL2" });

        var busy = _state.RaiseCard(CardBin.Ring, "worker-idle", "flight/PIL2/node", "PIL2's worker is idle", "its session sat idle 40 m (job j963)",
            [new CardChoice { Label = "Nudge it", Verb = Verbs.Say, Target = "session/def" }]);

        _state.Cards().Single(c => c.Id == busy.Id).Bin.ShouldBe(CardBin.Ring);
        _state.Flights().Single(f => f.Code == "PIL2").InvestigatorHold.ShouldBeNull();
        Status().ShouldNotBeNull("the first investigator is still working on its hold");
    }
}
