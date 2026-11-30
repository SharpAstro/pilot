using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// PIL795: a flight's legs grow by at most one past what was laid when it was planned without a card to the owner. The leg count is
/// kept when the planner says <c>planned</c>; the first extra leg is silent and the second raises a For-you card naming the flight and
/// the counts, and still plans the leg.
/// </summary>
public sealed class PlannedLegCapTests : LegCommanderTestsBase
{
    // The flight's own planner session: the tests' default sender ("tests") is a person to IsPerson, who owes no card (PIL1493).
    private Task Plan(string name) => PlanAs("du1-tia1-plan", name);

    private async Task PlanAs(string who, string name) =>
        (await _legs.RunAsync(new CommandRequest
        {
            Verb = Verbs.PlanLeg, Target = "flight/TIA1", Who = who,
            Args = [$"name={name}", $"goal=Do the {name} part", "done-when=Its tests pass"],
        }, Ct)).Ok.ShouldBeTrue();

    private async Task PastThePlan()
    {
        await FlightWithTwoLegs();
        (await Leg(Verbs.Planned, "flight/TIA1", "two legs")).Ok.ShouldBeTrue();
        await Plan("extra");
    }

    private IEnumerable<CardRow> CapCards() => _state.Cards(openOnly: true).Where(c => c.Kind == LegCommander.LegCapKind);

    [Fact]
    public async Task PlannedKeepsTheLegCountOnTheFlight()
    {
        await FlightWithTwoLegs();
        _state.Flights().Single().PlannedLegs.ShouldBeNull();

        (await Leg(Verbs.Planned, "flight/TIA1", "parser first, then render")).Ok.ShouldBeTrue();

        _state.Flights().Single().PlannedLegs.ShouldBe(2);
    }

    [Fact]
    public async Task LegsPlannedBeforeThePlanIsSaidRaiseNoCard()
    {
        await FlightWithTwoLegs();
        await Plan("third");
        await Plan("fourth");

        CapCards().ShouldBeEmpty();
    }

    [Fact]
    public async Task TheFirstExtraLegIsSilent()
    {
        await FlightWithTwoLegs();
        (await Leg(Verbs.Planned, "flight/TIA1", "two legs")).Ok.ShouldBeTrue();

        await Plan("extra");

        _state.Legs("TIA1").Length.ShouldBe(3);
        CapCards().ShouldBeEmpty();
    }

    [Fact]
    public async Task AReviewNotesLegWithinTheCapIsAHandledLineNotACard()
    {
        await FlightWithTwoLegs();
        (await Leg(Verbs.Planned, "flight/TIA1", "two legs")).Ok.ShouldBeTrue();
        await Plan("extra");

        await Plan("review-notes");

        CapCards().ShouldBeEmpty();
        var line = _state.Cards(openOnly: false).Single(c => c.Kind == LegCommander.LegCapKind);
        (line.Bin, line.Title).ShouldBe((CardBin.Handled, "TIA1: review-notes is within the review-notes cap"));

        // An extra leg that is not a review-notes leg still raises the card.
        await Plan("another");
        CapCards().ShouldHaveSingleItem().Bin.ShouldBe(CardBin.ForYou);
    }

    [Fact]
    public async Task TheSecondExtraLegRaisesAForYouCardNamingTheFlightAndTheCounts()
    {
        await FlightWithTwoLegs();
        (await Leg(Verbs.Planned, "flight/TIA1", "two legs")).Ok.ShouldBeTrue();
        await Plan("extra");

        await Plan("another");

        // The leg is planned all the same.
        _state.Legs("TIA1").Select(l => l.Name).ShouldBe(["parser", "render", "extra", "another"]);
        var card = CapCards().ShouldHaveSingleItem();
        card.Kind.ShouldBe(LegCommander.LegCapKind);
        (card.Bin, card.Subject).ShouldBe((CardBin.ForYou, "flight/TIA1"));
        card.Title.ShouldBe("TIA1: 4 legs, 2 planned (2 extra)");
        var remove = card.Choices.ShouldHaveSingleItem();
        (remove.Label, remove.Verb, remove.Target).ShouldBe(("Remove another", Verbs.RemoveLeg, Verbs.LegTarget("TIA1", "another")));

        // A third extra leg replaces the card with one at the new count; planning a leg again does not count as growth.
        await Plan("yet-another");
        CapCards().ShouldHaveSingleItem().Title.ShouldBe("TIA1: 5 legs, 2 planned (3 extra)");
        await Plan("another");
        CapCards().ShouldHaveSingleItem().Title.ShouldBe("TIA1: 5 legs, 2 planned (3 extra)");
    }

    [Theory]
    [InlineData("cli")]
    [InlineData("tests")]
    public async Task ALegThePersonPlansPastThePlanRaisesOnlyAHandledLine(string who)
    {
        await PastThePlan();

        await PlanAs(who, "another");

        _state.Legs("TIA1").Select(l => l.Name).ShouldBe(["parser", "render", "extra", "another"]);
        CapCards().ShouldBeEmpty();
        var line = _state.Cards(openOnly: false).Single(c => c.Kind == LegCommander.LegCapKind);
        (line.Bin, line.Title).ShouldBe((CardBin.Handled, $"TIA1: {who} planned another past the plan"));
    }

    [Theory]
    [InlineData("du1-tia1-parser")]
    [InlineData("du1-tia1-review")]
    [InlineData("du1-tia1-plan")]
    [InlineData("du1-tia1-parser-validator")]
    [InlineData("du1-tia1-parser-ticker")]
    [InlineData("du1-tia1-some-later-kind")]
    [InlineData("du1-watchtower")]
    [InlineData("node")]
    public async Task ALegAWorkerReviewerPlannerOrTheNodePlansStillRaisesTheForYouCard(string who)
    {
        await PastThePlan();

        await PlanAs(who, "another");

        CapCards().ShouldHaveSingleItem().Bin.ShouldBe(CardBin.ForYou);
    }

    // A session row the node keeps, as its listing shows one.
    private void Session(string name, SessionRole role) => _state.PutSession(new SessionRow
    {
        Id = "1a000000", SessionId = "1a000000-0000-4000-8000-000000000000", Name = name, Kind = SessionKind.Background, Cwd = "C:/x", Role = role,
        ContextTokens = 1, ContextWindow = 200_000, State = SessionState.Working, SpendWeighted = 0, StartedAt = DateTimeOffset.UtcNow,
    });

    [Theory]
    [InlineData("du1-investigate-tia1", SessionRole.Investigator)]
    [InlineData("du1-fix-tianwen-12", SessionRole.Fixer)]
    [InlineData("du1-tia2-parser", SessionRole.Worker)]
    public async Task ALegASessionTheNodeStartedPlansStillRaisesTheForYouCard(string name, SessionRole role)
    {
        await PastThePlan();
        Session(name, role);

        await PlanAs(name, "another");

        CapCards().ShouldHaveSingleItem().Bin.ShouldBe(CardBin.ForYou);
    }

    [Fact]
    public async Task ALegThePersonsOwnSessionPlansRaisesOnlyAHandledLine()
    {
        await PastThePlan();
        Session("my-controller", SessionRole.AdHoc);

        await PlanAs("my-controller", "another");

        CapCards().ShouldBeEmpty();
    }

    [Fact]
    public async Task ALegThePersonPlansIsPartOfThePlanSoTheFlightKeepsItsOneFreeExtra()
    {
        await FlightWithTwoLegs();
        (await Leg(Verbs.Planned, "flight/TIA1", "two legs")).Ok.ShouldBeTrue();

        await PlanAs("cli", "mine");
        _state.Flights().Single().PlannedLegs.ShouldBe(3);

        // The flight's own first extra leg is still free: the person's leg used none of it.
        await Plan("extra");
        CapCards().ShouldBeEmpty();

        // Its second extra leg rings, counted against the plan with the person's leg in it.
        await Plan("another");
        CapCards().ShouldHaveSingleItem().Title.ShouldBe("TIA1: 5 legs, 3 planned (2 extra)");
    }

    [Fact]
    public async Task RemovingTheLegACapCardNamesClosesTheCardAsSuperseded()
    {
        await PastThePlan();
        await Plan("another");
        var card = CapCards().ShouldHaveSingleItem();

        (await Leg(Verbs.RemoveLeg, Verbs.LegTarget("TIA1", "another"))).Ok.ShouldBeTrue();

        CapCards().ShouldBeEmpty();
        var closed = _state.Cards(openOnly: false).Single(c => c.Id == card.Id);
        closed.Outcome.ShouldNotBeNull().ShouldStartWith(LegCommander.SupersededOutcome);
    }

    [Fact]
    public async Task RemovingALegTheCapCardDoesNotNameLeavesTheCardOpen()
    {
        await PastThePlan();
        await Plan("another");
        var card = CapCards().ShouldHaveSingleItem();

        (await Leg(Verbs.RemoveLeg, Verbs.LegTarget("TIA1", "extra"))).Ok.ShouldBeTrue();

        CapCards().ShouldHaveSingleItem().Id.ShouldBe(card.Id);
    }

    [Fact]
    public async Task AFurtherLegsCardClosesTheEarlierOneAsSuperseded()
    {
        await PastThePlan();
        await Plan("another");
        var first = CapCards().ShouldHaveSingleItem();

        await Plan("yet-another");

        _state.Cards(openOnly: false).Single(c => c.Id == first.Id).Outcome.ShouldNotBeNull().ShouldStartWith(LegCommander.SupersededOutcome);
    }
}
