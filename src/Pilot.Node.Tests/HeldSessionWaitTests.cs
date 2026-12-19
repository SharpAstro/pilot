using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// PIL1927: a background session's wait that rings is carded once while an investigator holds it and after the investigator settles it. The
/// look neither closes the held card nor raises another for the same wait; a new wait of the same session is a new card. In-memory node,
/// fake workers and a manual clock: no real process, no wall-clock wait.
/// </summary>
public sealed class HeldSessionWaitTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset Start = new(2026, 12, 19, 9, 0, 0, TimeSpan.Zero);

    private readonly ManualTime _time = new(Start);
    private readonly NodeState _state;
    private readonly FakeWorkers _workers = new();
    private readonly Investigator _investigator;
    private readonly LegWatch _watch;

    public HeldSessionWaitTests()
    {
        _state = new NodeState(new InMemoryJournal(), _time);
        var settings = NodeSettings.With(new NodeSettings(), NodeSettings.AutopilotKey, ["on"]).Settings.ShouldNotBeNull();
        var models = new RoleModels(settings);
        models.Apply(settings);
        _investigator = new Investigator(_state, _workers, models, new StartGate(_state, _time), new FailureLedger(), _time)
        {
            Machine = "DE1", DefaultFolder = "C:/watchtower", Pilot = "pilot",
        };
        _state.Investigations = _investigator;
        _watch = new LegWatch(_state, (command, _) => Task.FromResult(_state.Complete(command, null)), _time);
    }

    private void Put(SessionState state, DateTimeOffset? since) =>
        _state.PutSession(new SessionRow
        {
            Id = "a1b2c3d4", SessionId = "a1b2c3d4-0000-4000-8000-000000000000", Name = "pilot-tianwen-2", Kind = SessionKind.Background, Cwd = "/r/tianwen",
            Role = SessionRole.AdHoc, ContextTokens = 0, ContextWindow = 200_000, State = state,
            WaitingFor = state == SessionState.Waiting ? "a permission prompt" : null, WaitingSince = state == SessionState.Waiting ? since : null,
            Asking = state == SessionState.Waiting ? "Bash: git push origin main" : null, SpendWeighted = 0, LastResponseAt = Start, StartedAt = Start,
        });

    private async Task LookAfter(TimeSpan span)
    {
        _time.Advance(span);
        await _watch.LookAsync(Ct);
    }

    private List<CardRow> WaitCards() => [.. _state.Cards().Where(c => c.Kind == CardKinds.SessionWaiting)];

    private int StartLines() => _state.Cards().Count(c => c.Kind == Investigator.StartKind);

    /// <summary>A session waiting 16 m, looked at once: one card, held by one investigator.</summary>
    private async Task<(CardRow Card, InvestigationRun Run)> Waiting()
    {
        Put(SessionState.Waiting, _time.GetUtcNow() - TimeSpan.FromMinutes(16));
        await _watch.LookAsync(Ct);
        var card = WaitCards().ShouldHaveSingleItem();
        return (card, _investigator.Runs.ShouldHaveSingleItem());
    }

    [Fact]
    public async Task AWaitOverTheRingTimeIsOneHeldCardAndOneInvestigatorOverManyLooks()
    {
        var (card, _) = await Waiting();

        for (var i = 0; i < 5; i++)
        {
            await LookAfter(TimeSpan.FromMinutes(1));
        }

        var held = WaitCards().ShouldHaveSingleItem();
        held.Id.ShouldBe(card.Id);
        (held.State, held.Bin).ShouldBe((CardState.Open, CardBin.Handled));
        Investigator.IsHeld(held.Detail).ShouldBeTrue();
        StartLines().ShouldBe(1);
        _workers.Started.Count.ShouldBe(1);
    }

    [Theory]
    [InlineData(Investigator.IssueOutcome, "issue #1927 and flight PIL1927, card {0}: the cause")]
    [InlineData(Investigator.ActionOutcome, "answered it, job j962, card {0}: the pin is in the issue")]
    [InlineData(Investigator.RingOutcome, "Tried: read its question, job j962. Needed: tell it which pin to use.")]
    public async Task AnOutcomeLeavesTheOneCardAndMoreLooksRaiseNoNewOne(string outcome, string why)
    {
        var (card, run) = await Waiting();

        _investigator.Outcome(run.Name, run.Key, outcome, string.Format(why, card.Id)).ShouldBeNull();
        for (var i = 0; i < 5; i++)
        {
            await LookAfter(TimeSpan.FromMinutes(20));
        }

        var only = WaitCards().ShouldHaveSingleItem();
        only.Id.ShouldBe(card.Id);
        if (outcome == Investigator.RingOutcome)
        {
            (only.State, only.Bin).ShouldBe((CardState.Open, CardBin.Ring));
        }
        else
        {
            _state.Cards(openOnly: true).ShouldNotContain(c => c.Kind == CardKinds.SessionWaiting);
        }
        StartLines().ShouldBe(1);
        _workers.Started.Count.ShouldBe(1);
    }

    [Fact]
    public async Task AnotherCardRaisedToRingOnTheSameSessionJoinsTheLiveRun()
    {
        var (card, run) = await Waiting();

        var other = _state.RaiseCard(CardBin.Ring, "other-kind", Verbs.SessionTarget("a1b2c3d4"), "another thing on the session", "it needs a look");
        await _investigator.SettledAsync();

        _investigator.Runs.ShouldHaveSingleItem().ShouldBeSameAs(run);
        run.Held.ShouldBe([card.Id, other.Id], ignoreOrder: true);
        StartLines().ShouldBe(1);
        _workers.Started.Count.ShouldBe(1);
    }

    [Fact]
    public async Task TheSessionWorkingAndThenWaitingAgainIsANewWaitAndANewHeldCard()
    {
        var (card, run) = await Waiting();
        _investigator.Outcome(run.Name, run.Key, Investigator.ActionOutcome, $"answered it, job j962, card {card.Id}: the pin").ShouldBeNull();

        Put(SessionState.Working, null);
        await LookAfter(TimeSpan.FromMinutes(5));
        // A later wait begins now and is looked at once it has passed the ring time.
        Put(SessionState.Waiting, _time.GetUtcNow());
        await LookAfter(TimeSpan.FromMinutes(16));

        var cards = WaitCards();
        cards.Count.ShouldBe(2);
        var fresh = cards.Single(c => c.Id != card.Id);
        (fresh.State, fresh.Bin).ShouldBe((CardState.Open, CardBin.Handled));
        Investigator.IsHeld(fresh.Detail).ShouldBeTrue();
        fresh.Cause.ShouldNotBe(card.Cause);
    }
}
