using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// Pilot #1699 cause 3: with autopilot on, a card held for an investigator is silent until the investigator rings it. It is filed in Handled,
/// which no client counts, shows in For you or notifies; the investigator's action or quiet outcome leaves nothing in For you or Ring, its
/// ring outcome makes a Ring card, and a restart's first Look still finds and rings an orphaned held card. In-memory node, fake launcher
/// and a manual clock: no real process.
/// </summary>
public sealed class HeldCardSilentTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 24, 9, 0, 0, TimeSpan.Zero);

    private readonly ManualTime _time = new(Start);
    private readonly NodeState _state;
    private readonly FakeWorkers _workers = new();
    private readonly RoleModels _models;
    private readonly FailureLedger _failures = new();
    private Investigator _investigator;

    public HeldCardSilentTests()
    {
        _state = new NodeState(new InMemoryJournal(), _time);
        var settings = NodeSettings.With(new NodeSettings(), NodeSettings.AutopilotKey, ["on"]).Settings.ShouldNotBeNull();
        _models = new RoleModels(settings);
        _investigator = Make(_workers);
    }

    private Investigator Make(FakeWorkers workers)
    {
        var investigator = new Investigator(_state, workers, _models, new StartGate(_state, _time), _failures, _time)
        {
            Machine = "DE1", DefaultFolder = "C:/watchtower", Pilot = "pilot", RepoOf = code => code == "PIL1" ? "C:/r/pilot" : null,
        };
        _state.Investigations = investigator;
        return investigator;
    }

    private CardRow Card(string id) => _state.Cards().Single(c => c.Id == id);

    private CardRow CapCard() =>
        _state.RaiseCard(CardBin.Ring, LegCommander.ReviewNotesCapKind, "flight/PIL1", "PIL1: review-notes legs hit the cap", "each re-review raised new notes",
            [new CardChoice { Label = "Allow one more", Verb = Verbs.Say, Target = "session/abc" }]);

    private void NoOpenCardForYouOrRing() =>
        _state.Cards(openOnly: true).ShouldNotContain(c => c.Bin == CardBin.ForYou || c.Bin == CardBin.Ring);

    [Fact]
    public async Task AReviewNotesCapCardRaisedWithAutopilotOnIsHeldInHandledAndNotInForYou()
    {
        var card = CapCard();
        await _investigator.SettledAsync();

        var held = Card(card.Id);
        held.Bin.ShouldBe(CardBin.Handled);
        held.State.ShouldBe(CardState.Open);
        held.Detail.ShouldNotBeNull().ShouldStartWith(Investigator.HeldLead);
        NoOpenCardForYouOrRing();
    }

    [Fact]
    public async Task ASecondRaiseOfTheSameCardIsTheHeldCardAndDoesNotRing()
    {
        var card = CapCard();
        await _investigator.SettledAsync();

        var again = CapCard();

        again.Id.ShouldBe(card.Id);
        _state.Cards().Count(c => c.Kind == LegCommander.ReviewNotesCapKind).ShouldBe(1);
        NoOpenCardForYouOrRing();
    }

    [Fact]
    public async Task TheInvestigatorsActionOutcomeLeavesNothingInForYouOrRing()
    {
        var card = CapCard();
        await _investigator.SettledAsync();

        _investigator.Outcome("de1-investigate-pil1", "PIL1", Investigator.ActionOutcome, "planned the review-notes leg by hand: job j962 shows the notes are done").ShouldBeNull();
        await _investigator.SettledAsync();

        var settled = Card(card.Id);
        settled.Bin.ShouldBe(CardBin.Handled);
        settled.Detail.ShouldNotBeNull().ShouldStartWith(Investigator.QuietPrefix);
        NoOpenCardForYouOrRing();
    }

    [Fact]
    public async Task TheRingOutcomeMakesTheHeldCardARingCard()
    {
        var card = CapCard();
        await _investigator.SettledAsync();

        _investigator.Outcome("de1-investigate-pil1", "PIL1", Investigator.RingOutcome, "Tried: a go-around. Needed: your word on the notes.").ShouldBeNull();

        var rung = Card(card.Id);
        rung.Bin.ShouldBe(CardBin.Ring);
        rung.State.ShouldBe(CardState.Open);
        rung.Detail.ShouldNotBeNull().ShouldNotContain(Investigator.HeldLead);
    }

    [Fact]
    public async Task AfterARestartLookStillFindsAndRingsAnOrphanedHeldCard()
    {
        var card = CapCard();
        await _investigator.SettledAsync();
        Card(card.Id).Bin.ShouldBe(CardBin.Handled);

        _investigator = Make(new FakeWorkers());
        _investigator.Look();

        var rung = Card(card.Id);
        rung.Bin.ShouldBe(CardBin.Ring);
        rung.Detail.ShouldNotBeNull().ShouldContain("the node restarted before an investigator decided it");
    }

    [Fact]
    public void WithAutopilotOffTheCardRingsAsBefore()
    {
        var off = NodeSettings.With(new NodeSettings(), NodeSettings.AutopilotKey, ["off"]).Settings.ShouldNotBeNull();
        _models.Apply(off);

        var card = CapCard();

        card.Bin.ShouldBe(CardBin.Ring);
    }

    [Fact]
    public async Task AHeldFlagIsOpenButShownNowhere()
    {
        _investigator.Begin(InvestigationTrigger.Stale, "PIL1", "flight/PIL1", ["it sat"]).ShouldBe(InvestigationStart.Started);
        await _investigator.SettledAsync();
        var run = _investigator.Runs.ShouldHaveSingleItem();
        var card = _state.RaiseCard(CardBin.ForYou, Watchtower.RaisedKind, "flight/PIL1", "PIL1 needs a flight", "job j962",
            raisedBy: new CardAuthor { Name = run.Name }, heldBack: new CardHeld { Bin = CardBin.ForYou, By = CardHeld.Investigator, Why = "not ended yet" });
        _investigator.Flag(run, card.Id);

        Card(card.Id).State.ShouldBe(CardState.Open);
        Card(card.Id).Bin.ShouldBe(CardBin.Handled);
        NoOpenCardForYouOrRing();
    }
}
