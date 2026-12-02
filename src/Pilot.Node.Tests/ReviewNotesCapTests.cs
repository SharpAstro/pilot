using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A flight's review-notes legs have a cap (#1243 R1.7): with the later rounds' notes no longer filed, each re-review that raised new notes planned another
/// review-notes leg, the chain #918 stopped. Past <see cref="LegCommander.MaxReviewNotesLegs"/> a pass with notes rings the owner and plans no leg.
/// </summary>
public sealed class ReviewNotesCapTests : ReviewTestsBase
{
    private const string WithNotes = "Checked the Done-when.\n\n## Not blocking\n- a comment is stale";

    [Fact]
    public async Task APassWithNotesPastTheCapRingsTheOwnerAndPlansNoLeg()
    {
        _legs.Models = new RoleModels(new NodeSettings());
        var flight = await NewFlight("9", "parser");
        await Fly(flight, "parser");
        (await Run(Verbs.OpenPr, Verbs.FlightTarget(flight.Code), "controller")).Error.ShouldBeNull();
        // Three review-notes legs taken already, each landed.
        for (var i = 1; i <= LegCommander.MaxReviewNotesLegs; i++)
        {
            var name = i == 1 ? LegCommander.ReviewNotesLeg : $"{LegCommander.ReviewNotesLeg}-{i}";
            _state.PutLeg(new LegRow { Flight = flight.Code, Name = name, Goal = "make the notes", DoneWhen = "made", Order = 10 + i, State = LegState.Done });
        }
        var legsBefore = _state.Legs(flight.Code).Length;

        (await Run(Verbs.Review, Verbs.FlightTarget(flight.Code), Reviewer(flight.Code), "pass", WithNotes)).Error.ShouldBeNull();

        _state.Legs(flight.Code).Length.ShouldBe(legsBefore, "no fourth review-notes leg is planned");
        var card = Open().Single(c => c.Kind == LegCommander.ReviewNotesCapKind);
        card.Bin.ShouldBe(CardBin.Ring);
        card.Title.ShouldBe($"{flight.Code}: notes again after {LegCommander.MaxReviewNotesLegs} review-notes legs in a row");
        card.Detail.ShouldNotBeNull().ShouldContain("a comment is stale");
        // The watchtower copies the shape it reads: a press is its MCP tool or the card's button, never a shell command (#1691).
        WatchtowerBriefTests.ShellPressesIn(card.Detail).ShouldBeEmpty();
        card.Detail.ShouldContain($"mcp__pilot__leg_plan {flight.Code}");
        card.Choices.Select(c => c.Verb).ShouldBe([Verbs.Clear, Verbs.Dismiss]);
        Open().ShouldNotContain(c => c.Kind == LegCommander.ReviewNotesKind, "the cap's ring stands in place of the delegating card");

        // The owner leaves it; the hold's own path (its grace, a release) then finds the notes unmade. It plans no leg past the cap
        // either (PIL1252 reached review-notes-12 by this path), and asks nothing more: the cap's card was the owner's one question.
        // Dismiss is the node's own verb (NodeCommands), not the leg commander's: close the card as it does.
        _state.CloseCard(card.Id, "the owner plans the next leg by hand", "me");
        await _legs.PlanOrRingForNotesAsync(_state.Flights().Single(f => f.Code == flight.Code), [new ReviewPoints.Point($"{flight.Code}:R1.1", 1, 1, false, "a comment is stale")], "the grace ended", Ct);
        await _legs.PlanOrRingForNotesAsync(_state.Flights().Single(f => f.Code == flight.Code), [new ReviewPoints.Point($"{flight.Code}:R1.1", 1, 1, false, "a comment is stale")], "the grace ended", Ct);

        _state.Legs(flight.Code).Length.ShouldBe(legsBefore, "no leg past the cap from the hold's path");
        // The cap's card was answered and no leg is on the way: one notes-unmade card, so the hold is never silent (#1338).
        Open().Count(c => c.Kind == LegCommander.NotesUnmadeKind).ShouldBe(1);
        Open().ShouldNotContain(c => c.Kind == LegCommander.ReviewNotesCapKind);
    }

    [Fact]
    public async Task TheHoldsPathPastTheCapRingsTheCapCardOnceAndPlansNoLeg()
    {
        _legs.Models = new RoleModels(new NodeSettings());
        var flight = await NewFlight("10", "parser");
        await Fly(flight, "parser");
        for (var i = 1; i <= LegCommander.MaxReviewNotesLegs; i++)
        {
            var name = i == 1 ? LegCommander.ReviewNotesLeg : $"{LegCommander.ReviewNotesLeg}-{i}";
            _state.PutLeg(new LegRow { Flight = flight.Code, Name = name, Goal = "make the notes", DoneWhen = "made", Order = 10 + i, State = LegState.Done });
        }
        var legsBefore = _state.Legs(flight.Code).Length;
        ReviewPoints.Point[] unmade = [new($"{flight.Code}:R4.1", 4, 1, false, "no test pins the prune alone")];

        await _legs.PlanOrRingForNotesAsync(_state.Flights().Single(f => f.Code == flight.Code), unmade, "the grace ended", Ct);
        await _legs.PlanOrRingForNotesAsync(_state.Flights().Single(f => f.Code == flight.Code), unmade, "the grace ended", Ct);

        _state.Legs(flight.Code).Length.ShouldBe(legsBefore);
        Open().Single(c => c.Kind == LegCommander.ReviewNotesCapKind).Detail.ShouldNotBeNull().ShouldContain("no test pins the prune alone");
        Open().ShouldNotContain(c => c.Kind == LegCommander.NotesUnmadeKind);
    }

    // A fresh review on the flight, as a new round starts one; the earlier rounds are dropped so the re-review owes no answers to their points.
    private void PutFreshReview(string code)
    {
        var flight = _state.Flights().Single(f => f.Code == code);
        _state.PutFlight(flight with
        {
            Review = new ReviewRow { State = ReviewState.Reviewing, Reviewer = Reviewer(code), StartedAt = DateTimeOffset.UtcNow },
            ReviewRounds = null,
        });
    }

    private void PutDoneNotesLegs(string code, int count)
    {
        for (var i = 1; i <= count; i++)
        {
            var name = i == 1 ? LegCommander.ReviewNotesLeg : $"{LegCommander.ReviewNotesLeg}-{i}";
            _state.PutLeg(new LegRow { Flight = code, Name = name, Goal = "make the notes", DoneWhen = "made", Order = 10 + i, State = LegState.Done });
        }
    }

    [Fact]
    public async Task TheHoldsPathAfterACleanPassPlansTheNextNotesLegUnderItsLifetimeNameNotTheCapCard()
    {
        _legs.Models = new RoleModels(new NodeSettings());
        var flight = await NewFlight("14", "parser");
        await Fly(flight, "parser");
        (await Run(Verbs.OpenPr, Verbs.FlightTarget(flight.Code), "controller")).Error.ShouldBeNull();
        PutDoneNotesLegs(flight.Code, 4);
        (await Run(Verbs.Review, Verbs.FlightTarget(flight.Code), Reviewer(flight.Code), "pass", "Checked the Done-when; nothing to add.")).Error.ShouldBeNull();
        PutFreshReview(flight.Code);
        (await Run(Verbs.Review, Verbs.FlightTarget(flight.Code), Reviewer(flight.Code), "pass", WithNotes)).Error.ShouldBeNull();
        // The verdict planned review-notes-5; it is made and landed, so none is on the way when the hold looks again.
        var five = _state.Legs(flight.Code).Single(l => l.Name == $"{LegCommander.ReviewNotesLeg}-5");
        _state.PutLeg(five with { State = LegState.Done });
        var legsBefore = _state.Legs(flight.Code).Length;

        var held = _state.Flights().Single(f => f.Code == flight.Code).Holding.ShouldNotBeNull();
        await _legs.SettleNodeHoldAsync(flight.Code, held.Since, Ct);

        _state.Legs(flight.Code).Length.ShouldBe(legsBefore + 1);
        _state.Legs(flight.Code).ShouldContain(l => l.Name == $"{LegCommander.ReviewNotesLeg}-6", "one in a row after the clean pass, and the name keeps the lifetime count");
        Open().ShouldNotContain(c => c.Kind == LegCommander.ReviewNotesCapKind);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task APersonsPassAnywayOfAReviewThatAskedForChangesDoesNotResetTheCount()
    {
        _legs.Models = new RoleModels(new NodeSettings());
        var flight = await NewFlight("15", "parser");
        await Fly(flight, "parser");
        (await Run(Verbs.OpenPr, Verbs.FlightTarget(flight.Code), "controller")).Error.ShouldBeNull();
        PutDoneNotesLegs(flight.Code, 3);
        var leg = _state.Legs(flight.Code).First();
        _state.PutLeg(leg with { GoArounds = LegCommander.MaxReviewGoArounds, ReviewGoArounds = LegCommander.MaxReviewGoArounds });
        (await Run(Verbs.Review, Verbs.FlightTarget(flight.Code), Reviewer(flight.Code), "changes", "the PR's body closes the round's issue")).Ok.ShouldBeTrue();

        (await Run(Verbs.Review, Verbs.FlightTarget(flight.Code), "controller", "pass", "ready anyway")).Error.ShouldBeNull();

        _state.Flights().Single(f => f.Code == flight.Code).ReviewNotesLegsAtCleanPass.ShouldBeNull("a person's pass is no clean review by the reviewer");
    }

    [Fact]
    public async Task APassWithNoNotesResetsTheCountSoTheNextNotesLegIsPlannedUnderItsLifetimeName()
    {
        _legs.Models = new RoleModels(new NodeSettings());
        var flight = await NewFlight("12", "parser");
        await Fly(flight, "parser");
        (await Run(Verbs.OpenPr, Verbs.FlightTarget(flight.Code), "controller")).Error.ShouldBeNull();
        // Three review-notes legs and a fourth planned by hand, then the review passes with no notes at all.
        PutDoneNotesLegs(flight.Code, 4);
        (await Run(Verbs.Review, Verbs.FlightTarget(flight.Code), Reviewer(flight.Code), "pass", "Checked the Done-when; nothing to add.")).Error.ShouldBeNull();
        _state.Flights().Single(f => f.Code == flight.Code).ReviewNotesLegsAtCleanPass.ShouldBe(4);

        PutFreshReview(flight.Code);
        (await Run(Verbs.Review, Verbs.FlightTarget(flight.Code), Reviewer(flight.Code), "pass", WithNotes)).Error.ShouldBeNull();

        _state.Legs(flight.Code).ShouldContain(l => l.Name == $"{LegCommander.ReviewNotesLeg}-5", "the name keeps the lifetime count");
        Open().ShouldNotContain(c => c.Kind == LegCommander.ReviewNotesCapKind);
    }

    [Fact]
    public async Task WithNoCleanPassBetweenAFourthInARowRingsTheCapCardAgain()
    {
        _legs.Models = new RoleModels(new NodeSettings());
        var flight = await NewFlight("13", "parser");
        await Fly(flight, "parser");
        (await Run(Verbs.OpenPr, Verbs.FlightTarget(flight.Code), "controller")).Error.ShouldBeNull();
        PutDoneNotesLegs(flight.Code, 3);
        (await Run(Verbs.Review, Verbs.FlightTarget(flight.Code), Reviewer(flight.Code), "pass", WithNotes)).Error.ShouldBeNull();
        var first = Open().Single(c => c.Kind == LegCommander.ReviewNotesCapKind);
        _state.CloseCard(first.Id, "the owner plans the next leg by hand", "me");

        // The by-hand review-notes-4 is made, and its re-review raises notes again with no pass without notes between.
        (await Run(Verbs.PlanLeg, Verbs.FlightTarget(flight.Code), "controller", $"name={LegCommander.ReviewNotesLeg}-4", "goal=make the notes", "done-when=Notes made", "item=The step")).Error.ShouldBeNull();
        var four = _state.Legs(flight.Code).Single(l => l.Name == $"{LegCommander.ReviewNotesLeg}-4");
        _state.PutLeg(four with { State = LegState.Done });
        var legsBefore = _state.Legs(flight.Code).Length;
        PutFreshReview(flight.Code);
        (await Run(Verbs.Review, Verbs.FlightTarget(flight.Code), Reviewer(flight.Code), "pass", WithNotes)).Error.ShouldBeNull();

        _state.Legs(flight.Code).Length.ShouldBe(legsBefore, "no fifth leg is planned by the node");
        Open().Single(c => c.Kind == LegCommander.ReviewNotesCapKind).Title.ShouldEndWith("after 4 review-notes legs in a row");
    }
}
