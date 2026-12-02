using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// #1656: a second <c>planned</c> that repeats a plan already said, with the same legs and its planned card still open, is refused
/// naming that card, so it no longer closes and re-raises the card (which tripped the repeat detector on PIL1654).
/// </summary>
public sealed class PlannedRepeatTests : LegCommanderTestsBase
{
    private IEnumerable<CardRow> PlannedCards() => _state.Cards(openOnly: true).Where(c => c.Kind == LegCommander.PlannedKind);

    private async Task SaidOnce()
    {
        await FlightWithTwoLegs();
        (await Leg(Verbs.Planned, "flight/TIA1", "two legs")).Ok.ShouldBeTrue();
    }

    [Fact]
    public async Task ASecondPlannedWithNothingChangedIsRefusedNamingTheOpenCard()
    {
        await SaidOnce();
        var card = PlannedCards().Single();
        var said = _state.Flights().Single().PlanSaidAt;

        var result = await Leg(Verbs.Planned, "flight/TIA1", "two legs");

        result.Ok.ShouldBeFalse();
        result.Error.ShouldNotBeNull().ShouldContain(card.Id);
        PlannedCards().Single().Id.ShouldBe(card.Id);
        _state.Flights().Single().PlanSaidAt.ShouldBe(said);
        _state.Cards().Count(c => c.Kind == LegCommander.PlannedKind).ShouldBe(1);
        new RepeatDetector(_state, new FailureLedger(), TimeProvider.System).Look().ShouldBeEmpty();
        _state.Cards().ShouldNotContain(c => c.Kind == CardKinds.RepeatTask);
    }

    [Fact]
    public async Task APlannedAfterALegWasPlannedIsAcceptedAndRaisesTheCardAgain()
    {
        await SaidOnce();
        var first = PlannedCards().Single();
        await _legs.PlanAs(LegPlanning.PlannerOf("TIA1"), "TIA1", "extra");

        (await Leg(Verbs.Planned, "flight/TIA1", "three legs")).Ok.ShouldBeTrue();

        PlannedCards().Single().Id.ShouldNotBe(first.Id);
        _state.Cards(openOnly: false).Single(c => c.Id == first.Id).Outcome.ShouldNotBeNull().ShouldStartWith(LegCommander.SupersededOutcome);
        new RepeatDetector(_state, new FailureLedger(), TimeProvider.System).Look().ShouldBeEmpty();
    }

    [Fact]
    public async Task APlannedAfterALegWasRemovedIsAccepted()
    {
        await SaidOnce();
        (await Leg(Verbs.RemoveLeg, "flight/TIA1/render", "not", "needed")).Ok.ShouldBeTrue();
        // Removing a leg closes the planned card itself, so a planned would pass with no card to refuse on. Put an open card back, so the
        // planned is accepted only because the legs changed (the signature differs), which is what the name says.
        var first = _state.RaiseCard(CardBin.ForYou, LegCommander.PlannedKind, Verbs.FlightTarget("TIA1"), "TIA1: planned");
        PlannedCards().Single().Id.ShouldBe(first.Id);

        (await Leg(Verbs.Planned, "flight/TIA1", "one leg")).Ok.ShouldBeTrue();

        PlannedCards().Single().Id.ShouldNotBe(first.Id);
        _state.Cards(openOnly: false).Single(c => c.Id == first.Id).Outcome.ShouldNotBeNull().ShouldStartWith(LegCommander.SupersededOutcome);
    }

    [Fact]
    public async Task APlannedWithNoOpenPlannedCardIsAccepted()
    {
        await SaidOnce();
        _state.CloseCardsAbout(Verbs.FlightTarget("TIA1"), "started", LegCommander.PlannedKind);
        PlannedCards().ShouldBeEmpty();

        (await Leg(Verbs.Planned, "flight/TIA1", "two legs")).Ok.ShouldBeTrue();

        PlannedCards().Count().ShouldBe(1);
    }

    [Fact]
    public async Task AFoldWhosePlanWasClearedStillSaysPlanned()
    {
        await SaidOnce();
        _state.PutFlight(_state.Flights().Single() with { PlannedLegs = null });

        (await Leg(Verbs.Planned, "flight/TIA1", "two legs")).Ok.ShouldBeTrue();
    }
}
