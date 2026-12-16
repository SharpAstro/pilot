using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// Pilot #1664: <c>flight note-end</c> gives one review note its end with evidence, without the owner's word: the refusals, an end by the
/// investigator and by the watchtower that releases the hold, and a note left unmade that keeps it. Each runs on the in-memory node.
/// </summary>
public sealed class NoteEndTests : ReviewTestsBase
{
    private const string Tower = "du1-watchtower";
    private const string Investigator = "du1-investigator-range";
    private const string OneNote = "Checked.\n\n## Not blocking\n- rename `x` to `count`";
    private const string TwoNotes = "Checked.\n\n## Not blocking\n- rename `x` to `count`\n- add a comment on `y`";

    private async Task<FlightRow> Reviewed(string issue, string report)
    {
        var flight = await NewFlight(issue, "parser");
        await Fly(flight, "parser");
        (await Run(Verbs.OpenPr, Verbs.FlightTarget(flight.Code), "controller")).Error.ShouldBeNull();
        (await Run(Verbs.Review, Verbs.FlightTarget(flight.Code), Reviewer(flight.Code), "pass", report)).Error.ShouldBeNull();
        return flight;
    }

    private Task<CommandResult> End(FlightRow flight, string who, params string[] args) => Run(Verbs.NoteEnd, Verbs.FlightTarget(flight.Code), who, args);

    [Fact]
    public async Task AnUnknownIdIsRefused()
    {
        var flight = await Reviewed("1", OneNote);

        (await End(flight, Investigator, "R1.9", "not work", "the name is fine")).Error.ShouldNotBeNull().ShouldContain("no point R1.9");
        F(flight.Code).Holding.ShouldNotBeNull();
    }

    [Fact]
    public async Task AnswerOtherThanNotWorkOrAddressedIsRefused()
    {
        var flight = await Reviewed("2", OneNote);

        (await End(flight, Investigator, "R1.1", "deferred", "later")).Error.ShouldNotBeNull().ShouldContain("'not work' or 'addressed'");
        F(flight.Code).Holding.ShouldNotBeNull();
    }

    [Fact]
    public async Task AddressedWithNoWhereIsRefused()
    {
        var flight = await Reviewed("3", OneNote);

        (await End(flight, Investigator, "R1.1", "addressed", "it was done somewhere")).Error.ShouldNotBeNull().ShouldContain("no where");
        F(flight.Code).Holding.ShouldNotBeNull();
    }

    [Fact]
    public async Task EmptyEvidenceIsRefused()
    {
        var flight = await Reviewed("4", OneNote);

        (await End(flight, Investigator, "R1.1", "not work")).Error.ShouldNotBeNull().ShouldContain("evidence");
        F(flight.Code).Holding.ShouldNotBeNull();
    }

    [Fact]
    public async Task ABlockingPointIsRefused()
    {
        var flight = await NewFlight("5", "parser");
        await Fly(flight, "parser");
        (await Run(Verbs.OpenPr, Verbs.FlightTarget(flight.Code), "controller")).Error.ShouldBeNull();
        (await Run(Verbs.Review, Verbs.FlightTarget(flight.Code), Reviewer(flight.Code), "changes", "- the parser drops the last row")).Error.ShouldBeNull();

        (await End(flight, Investigator, "R1.1", "not work", "it is fine")).Error.ShouldNotBeNull();
    }

    [Fact]
    public async Task TheInvestigatorEndsTheLastNoteAndTheHoldIsReleasedWithNoOwnersWord()
    {
        var flight = await Reviewed("6", OneNote);

        (await End(flight, Investigator, "R1.1", "not work", "the name is a taste, nothing to change")).Error.ShouldBeNull();

        F(flight.Code).Holding.ShouldBeNull();
        var answer = F(flight.Code).ReviewRounds.ShouldNotBeNull().Last().Answers.ShouldNotBeNull().Single();
        answer.Id.ShouldBe("R1.1");
        answer.Answer.ShouldBe("not work");
        answer.Detail.ShouldContain("the name is a taste");
        answer.Detail.ShouldContain(Investigator);
        _state.Cards(openOnly: true).ShouldNotContain(c => c.Kind == LegCommander.NotesUnmadeKind);
        _state.Cards(openOnly: false).ShouldContain(c => c.Kind == LegCommander.HoldingClearedKind);
    }

    [Fact]
    public async Task TheWatchtowerEndsANoteAddressedWithACommitAndTheHoldIsReleased()
    {
        var flight = await Reviewed("7", OneNote);

        (await End(flight, Tower, "R1.1", "addressed", "renamed in commit abcdef1")).Error.ShouldBeNull();

        F(flight.Code).Holding.ShouldBeNull();
        F(flight.Code).ReviewRounds.ShouldNotBeNull().Last().Answers.ShouldNotBeNull().Single().Answer.ShouldBe("addressed");
    }

    [Fact]
    public async Task WhileAFreshReviewIsDueTheAnswerIsRecordedAndTheHoldStays()
    {
        var flight = await Reviewed("9", OneNote);
        // The plane's HEAD is past the head the review read: the fresh review answers the notes and ends the hold.
        _state.PutFlight(F(flight.Code) with { Review = F(flight.Code).Review.ShouldNotBeNull() with { ReviewedHead = "0000000000000000000000000000000000000000" } });

        (await End(flight, Investigator, "R1.1", "not work", "the name is a taste")).Error.ShouldBeNull();

        F(flight.Code).ReviewRounds.ShouldNotBeNull().Last().Answers.ShouldNotBeNull().Single().Id.ShouldBe("R1.1");
        F(flight.Code).Holding.ShouldNotBeNull();
    }

    [Fact]
    public async Task ANoteLeftUnmadeKeepsTheHold()
    {
        var flight = await Reviewed("8", TwoNotes);

        (await End(flight, Investigator, "R1.1", "not work", "the name is a taste")).Error.ShouldBeNull();

        F(flight.Code).Holding.ShouldNotBeNull();
        F(flight.Code).ReviewRounds.ShouldNotBeNull().Last().Answers.ShouldNotBeNull().Single().Id.ShouldBe("R1.1");

        (await End(flight, Investigator, "R1.2", "not work", "a comment adds nothing")).Error.ShouldBeNull();
        F(flight.Code).Holding.ShouldBeNull();
    }
}
