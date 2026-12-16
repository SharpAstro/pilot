using Microsoft.Extensions.Logging.Abstractions;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Sessions;
using Pilot.Node.Tests.Sessions;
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
    private Task Plan(string name) => PlanAs(LegPlanning.PlannerOf("TIA1"), name);

    private Task PlanAs(string who, string name) => _legs.PlanAs(who, "TIA1", name);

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

    private const string Investigator = "du1-investigate-tia1";

    // PIL1539: the flight has planned review-notes, -2 and -3 (the cap), so a further one is planned by hand.
    private async Task PastTheReviewNotesCap()
    {
        await PastThePlan();
        await Plan("review-notes");
        await Plan("review-notes-2");
        await Plan("review-notes-3");
    }

    private CardRow Raise(string kind) => _state.RaiseCard(CardBin.Ring, kind, "flight/TIA1", "asks", "asks");

    private CardRow LegCapLine() => _state.Cards(openOnly: false).Where(c => c.Kind == LegCommander.LegCapKind).OrderByDescending(c => c.At).First();

    [Theory]
    [InlineData(LegCommander.ReviewNotesCapKind, "review-notes-4")]
    [InlineData(LegCommander.NotesUnmadeKind, "review-notes-5")]
    public async Task AByHandReviewNotesLegAnInvestigatorPlansPastTheCapAnswersTheCardAndRaisesNoCard(string kind, string leg)
    {
        await PastTheReviewNotesCap();
        var asked = Raise(kind);

        await PlanAs(Investigator, leg);

        CapCards().ShouldBeEmpty();
        var line = LegCapLine();
        line.Bin.ShouldBe(CardBin.Handled);
        line.Title.ShouldBe($"TIA1: {leg} answers the {kind} card {asked.Id}");
        line.Detail.ShouldNotBeNull().ShouldContain("by hand");
    }

    [Fact]
    public async Task AnotherLegTheSameInvestigatorPlansPastThePlanStillRaisesTheForYouCard()
    {
        await PastTheReviewNotesCap();
        Raise(LegCommander.ReviewNotesCapKind);
        Raise(LegCommander.NotesUnmadeKind);

        await PlanAs(Investigator, "another");

        CapCards().ShouldHaveSingleItem().Bin.ShouldBe(CardBin.ForYou);
    }

    [Fact]
    public async Task AReviewNotesLegPastTheCapWithNoCapOrNotesUnmadeCardStillRaisesTheForYouCard()
    {
        await PastTheReviewNotesCap();

        await PlanAs(Investigator, "review-notes-4");

        CapCards().ShouldHaveSingleItem().Bin.ShouldBe(CardBin.ForYou);
    }

    [Theory]
    [InlineData(-1, true)]
    [InlineData(1, false)]
    public async Task ACapCardClosedDuringTheCurrentHoldCountsAndOneClosedBeforeItDoesNot(int holdStartsHoursAfterClose, bool counts)
    {
        await PastTheReviewNotesCap();
        var asked = Raise(LegCommander.ReviewNotesCapKind);
        _state.CloseCard(asked.Id, "Leave it for now", "owner");
        var closedAt = _state.Cards(openOnly: false).Single(c => c.Id == asked.Id).ClosedAt.ShouldNotBeNull();
        _state.UpdateFlight("TIA1", f => f with { Holding = new FlightHolding { Reason = "notes", Since = closedAt.AddHours(holdStartsHoursAfterClose), By = "node" } });

        await PlanAs(Investigator, "review-notes-4");

        if (counts)
        {
            CapCards().ShouldBeEmpty();
            LegCapLine().Bin.ShouldBe(CardBin.Handled);
        }
        else
        {
            CapCards().ShouldHaveSingleItem().Bin.ShouldBe(CardBin.ForYou);
        }
    }

    [Fact]
    public async Task TheTwoByHandLegsRaiseNoRepeatTaskForTheLegCapKind()
    {
        await PastTheReviewNotesCap();
        Raise(LegCommander.ReviewNotesCapKind);
        await PlanAs(Investigator, "review-notes-4");
        // The owner answers whatever leg-cap card the first leg raised (none with the fix), so the second leg's card
        // would not be a superseding one: without the fix the two are a repeat, and the detector would raise its task.
        foreach (var open in CapCards().ToList())
        {
            _state.CloseCard(open.Id, "Leave it", "owner");
        }
        Raise(LegCommander.NotesUnmadeKind);
        await PlanAs(Investigator, "review-notes-5");

        new RepeatDetector(_state, new FailureLedger(), TimeProvider.System).Look();

        _state.Cards().ShouldNotContain(c => c.Kind == CardKinds.RepeatTask && c.Subject == "flight/TIA1");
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

    // A session the node started is known by the name it gave it, so one the tracker has not listed yet (it polls every 2 s) still
    // rings: no session row is put here.
    [Theory]
    [InlineData("du1-investigate-tia1")]
    [InlineData("du1-fix-tianwen-12")]
    [InlineData("du1-review-tianwen-12")]
    [InlineData("du1-dsn3-designer")]
    [InlineData("du1-tia2-parser")]
    [InlineData("du1-tia2-plan")]
    public async Task ALegASessionTheNodeStartedPlansStillRaisesTheForYouCardBeforeItIsListed(string name)
    {
        await PastThePlan();
        _state.Sessions().ShouldBeEmpty();

        await PlanAs(name, "another");

        CapCards().ShouldHaveSingleItem().Bin.ShouldBe(CardBin.ForYou);
    }

    [Fact]
    public async Task ALegThePersonsOwnSessionInThePlanePlansRaisesOnlyAHandledLine()
    {
        await PastThePlan();
        // The person's controller session opened in the flight's plane: the tracker lists it as the flight's worker (its JoinFlight).
        var plane = _state.Flights().Single().Worktree.Replace("\\", "\\\\", StringComparison.Ordinal);
        var agents = new FakeClaudeAgents { Json = AgentRows.List(AgentRows.Interactive(AgentRows.SessionA, 4242, "my-controller", cwd: plane)) };
        using var profile = new TempProfile();
        await new SessionTracker(_state, agents, profile.Options(), () => false, TimeProvider.System, NullLogger<SessionTracker>.Instance).PollAsync(Ct);
        _state.Sessions().ShouldHaveSingleItem().Role.ShouldBe(SessionRole.Worker);

        await PlanAs("my-controller", "another");

        CapCards().ShouldBeEmpty();
        var line = _state.Cards(openOnly: false).Single(c => c.Kind == LegCommander.LegCapKind);
        (line.Bin, line.Title).ShouldBe((CardBin.Handled, "TIA1: my-controller planned another past the plan"));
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
