using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// pilot #1699 cause 2 (DIR306c21): a re-review judges each earlier point and the round's own diff, so a new not-blocking point never holds
/// the flight, plans a review-notes leg or counts toward the cap, and a converging flight lands instead of ringing at the third round.
/// </summary>
public sealed class ReviewNotesConvergeTests : ReviewTestsBase
{
    private const string FirstReport = "## Blocking\n- the parser drops the last token (src/Parser.cs:10)\n- the cache is never cleared (src/Cache.cs:5)\n";

    private const string Table = "## Earlier points\n| Point | Answer | Where or reason |\n| R1.1 | addressed | src/Parser.cs:12 |\n| R1.2 | addressed | src/Cache.cs:7 |\n\n";

    private async Task<FlightRow> AfterRoundOneChanges(string number)
    {
        _legs.Models = new RoleModels(new NodeSettings());
        var flight = await NewFlight(number, "parser");
        await Fly(flight, "parser");
        (await Run(Verbs.OpenPr, Verbs.FlightTarget(flight.Code), "controller")).Error.ShouldBeNull();
        (await Run(Verbs.Review, Verbs.FlightTarget(flight.Code), Reviewer(flight.Code), "changes", FirstReport)).Error.ShouldBeNull();
        return flight;
    }

    // A fresh reviewer on the flight for the next round; the earlier rounds stay, so it owes the answers to their points.
    private void NextRoundStarts(string code)
    {
        var flight = _state.Flights().Single(f => f.Code == code);
        _state.PutFlight(flight with { Review = new ReviewRow { State = ReviewState.Reviewing, Reviewer = Reviewer(code), StartedAt = DateTimeOffset.UtcNow } });
    }

    private FlightRow Row(string code) => _state.Flights().Single(f => f.Code == code);

    private void NothingHolds(string code)
    {
        Row(code).Holding.ShouldBeNull();
        _state.Legs(code).ShouldNotContain(l => l.Name.StartsWith(LegCommander.ReviewNotesLeg, StringComparison.Ordinal));
        Open().ShouldNotContain(c => c.Kind == LegCommander.ReviewNotesKind || c.Kind == LegCommander.NotesUnmadeKind || c.Kind == LegCommander.ReviewNotesCapKind);
        _legs.UnmadeNotesOf(Row(code)).ShouldBeEmpty();
    }

    [Fact]
    public async Task ADir306SequenceIsPrReadyAfterRoundTwoWithNoNotesLegAndNoCard()
    {
        var flight = await AfterRoundOneChanges("30");
        NextRoundStarts(flight.Code);

        (await Run(Verbs.Review, Verbs.FlightTarget(flight.Code), Reviewer(flight.Code), "pass",
            Table + "The fixes are right.\n\n## Not blocking\n- the new test wraps its lines at 140 columns (tests/ParserTests.cs:20)\n")).Error.ShouldBeNull();

        Row(flight.Code).Review.ShouldNotBeNull().State.ShouldBe(ReviewState.Passed);
        NothingHolds(flight.Code);
        var round = Row(flight.Code).ReviewRounds.ShouldNotBeNull().Last();
        round.NotHeldPoints.ShouldNotBeNull().ShouldHaveSingleItem().ShouldContain("wraps its lines");
        ReviewFindings.Read(round.Findings).NotBlocking.ShouldBeEmpty();
        round.Findings.ShouldContain("wraps its lines", Case.Sensitive, "the reviewer's words stay in the stored report");
        Open().ShouldContain(c => c.Kind == LegCommander.PrReady);

        // A later round whose only note is CI pending is no note either.
        NextRoundStarts(flight.Code);
        (await Run(Verbs.Review, Verbs.FlightTarget(flight.Code), Reviewer(flight.Code), "pass",
            "## Earlier points\n| Point | Answer | Where or reason |\n| R1.1 | addressed | src/Parser.cs:12 |\n| R1.2 | addressed | src/Cache.cs:7 |\n\nFine.\n\n## Not blocking\n- CI had not finished when I read it\n")).Error.ShouldBeNull();
        NothingHolds(flight.Code);
    }

    [Fact]
    public async Task AReReviewWithAnEarlierPointNotAddressedStillBlocks()
    {
        var flight = await AfterRoundOneChanges("31");
        NextRoundStarts(flight.Code);
        var table = "## Earlier points\n| Point | Answer | Where or reason |\n| R1.1 | addressed | src/Parser.cs:12 |\n| R1.2 | not addressed | |\n\n";

        var passed = await Run(Verbs.Review, Verbs.FlightTarget(flight.Code), Reviewer(flight.Code), "pass", table + "Fine.");
        passed.Error.ShouldNotBeNull().ShouldContain("cannot leave an earlier point not addressed");

        (await Run(Verbs.Review, Verbs.FlightTarget(flight.Code), Reviewer(flight.Code), "changes", table + "## Blocking\n- R1.2 is still open (src/Cache.cs:5)\n")).Error.ShouldBeNull();
        Row(flight.Code).Review.ShouldNotBeNull().State.ShouldBe(ReviewState.Changes);
    }

    [Fact]
    public async Task AReReviewWithANewBlockingFaultInItsOwnDiffStillAsksForChanges()
    {
        var flight = await AfterRoundOneChanges("32");
        // The fix round's own diff: src/Parser.cs changes after round 1's head.
        var tree = Row(flight.Code).Worktree;
        Directory.CreateDirectory(Path.Combine(tree, "src"));
        File.WriteAllText(Path.Combine(tree, "src", "Parser.cs"), "fixed\n");
        Git(tree, "add", ".");
        Git(tree, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "fix the parser");
        NextRoundStarts(flight.Code);

        (await Run(Verbs.Review, Verbs.FlightTarget(flight.Code), Reviewer(flight.Code), "changes",
            Table + "## Blocking\n- the fix throws on an empty input (src/Parser.cs:12)\n\n## Not blocking\n- a stale comment (src/Parser.cs:3)\n")).Error.ShouldBeNull();

        Row(flight.Code).Review.ShouldNotBeNull().State.ShouldBe(ReviewState.Changes);
        var round = Row(flight.Code).ReviewRounds.ShouldNotBeNull().Last();
        ReviewFindings.Read(round.Findings).Blocking.ShouldHaveSingleItem().ShouldContain("throws on an empty input");
        round.NotHeldPoints.ShouldNotBeNull().ShouldHaveSingleItem().ShouldContain("stale comment");
        ReviewPoints.Number(Row(flight.Code).ReviewRounds.ShouldNotBeNull()).ShouldNotContain(p => p.Round == 2 && !p.Blocking, "a point raised but not held is no point of the next re-review");
    }

    [Fact]
    public async Task AFirstReviewsNotesStillPlanOneReviewNotesLeg()
    {
        _legs.Models = new RoleModels(new NodeSettings());
        var flight = await NewFlight("33", "parser");
        await Fly(flight, "parser");
        (await Run(Verbs.OpenPr, Verbs.FlightTarget(flight.Code), "controller")).Error.ShouldBeNull();

        (await Run(Verbs.Review, Verbs.FlightTarget(flight.Code), Reviewer(flight.Code), "pass", "Checked.\n\n## Not blocking\n- a comment is stale\n")).Error.ShouldBeNull();

        _state.Legs(flight.Code).Count(l => l.Name.StartsWith(LegCommander.ReviewNotesLeg, StringComparison.Ordinal)).ShouldBe(1);
        Row(flight.Code).ReviewRounds.ShouldNotBeNull().Last().NotHeldPoints.ShouldBeNull();
    }

    [Fact]
    public void MoveNotHeldTakesTheNotBlockingSectionOutOfTheNotesAndKeepsTheWords()
    {
        var moved = ReviewPoints.MoveNotHeld("## Blocking\n- a\n\n## Not blocking\n- b\n  detail of b\n- c\n\n## Human verification\n- d\n");

        var read = ReviewFindings.Read(moved);
        read.NotBlocking.ShouldBeEmpty();
        read.Blocking.ShouldBe(["- a"]);
        moved.ShouldContain("## Raised, not held");
        moved.ShouldContain("detail of b");
        moved.ShouldContain("- d");
    }

    // The node's Read accepts these spellings as the not-blocking heading, so MoveNotHeld must move each, or the note still holds the flight.
    [Theory]
    [InlineData("## Not blocking")]
    [InlineData("## Non-blocking")]
    [InlineData("## Non blocking")]
    [InlineData("**Not blocking**")]
    [InlineData("**Non-blocking:**")]
    [InlineData("Not blocking:")]
    public void MoveNotHeldMovesEverySpellingOfTheHeadingThatReadTakesAsNotes(string heading)
    {
        var report = $"## Blocking\n- a\n\n{heading}\n- b\n";
        ReviewFindings.Read(report).NotBlocking.ShouldHaveSingleItem();

        var moved = ReviewPoints.MoveNotHeld(report);

        ReviewFindings.Read(moved).NotBlocking.ShouldBeEmpty();
        ReviewFindings.Read(moved).Blocking.ShouldBe(["- a"]);
        moved.ShouldContain("- b");
    }

    [Fact]
    public async Task ARoundTwoNoteAfterACleanRoundOneHoldsNothing()
    {
        // Round 1 passed clean (no numbered points), so a re-review has no earlier point; its note still holds nothing.
        _legs.Models = new RoleModels(new NodeSettings());
        var flight = await NewFlight("34", "parser");
        await Fly(flight, "parser");
        (await Run(Verbs.OpenPr, Verbs.FlightTarget(flight.Code), "controller")).Error.ShouldBeNull();
        (await Run(Verbs.Review, Verbs.FlightTarget(flight.Code), Reviewer(flight.Code), "pass", "Checked, nothing to raise.\n")).Error.ShouldBeNull();
        Row(flight.Code).ReviewRounds.ShouldNotBeNull().Last().NotHeldPoints.ShouldBeNull();
        NextRoundStarts(flight.Code);

        (await Run(Verbs.Review, Verbs.FlightTarget(flight.Code), Reviewer(flight.Code), "pass", "Round 2.\n\n## Non-blocking\n- a comment is stale\n")).Error.ShouldBeNull();

        NothingHolds(flight.Code);
        Row(flight.Code).ReviewRounds.ShouldNotBeNull().Last().NotHeldPoints.ShouldNotBeNull().ShouldHaveSingleItem().ShouldContain("stale");
    }
}
