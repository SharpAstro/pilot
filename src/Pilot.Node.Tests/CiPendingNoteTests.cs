using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// pilot #1699 cause 1: a review note whose only content is that CI had not finished (DIR306 R6.1, TIA1644c62) is a status, never a note.
/// The node drops it before it can hold the flight, plan a review-notes leg or ring, and keeps the reviewer's words in the stored report.
/// </summary>
public sealed class CiPendingNoteTests : ReviewTestsBase
{
    private async Task<FlightRow> OpenFlight(string number)
    {
        _legs.Models = new RoleModels(new NodeSettings());
        var flight = await NewFlight(number, "parser");
        await Fly(flight, "parser");
        (await Run(Verbs.OpenPr, Verbs.FlightTarget(flight.Code), "controller")).Error.ShouldBeNull();
        return flight;
    }

    private void ShouldBeCleanPass(FlightRow flight)
    {
        var row = _state.Flights().Single(f => f.Code == flight.Code);
        row.Holding.ShouldBeNull();
        _state.Legs(flight.Code).ShouldNotContain(l => l.Name.StartsWith(LegCommander.ReviewNotesLeg, StringComparison.Ordinal));
        Open().ShouldNotContain(c => c.Kind == LegCommander.ReviewNotesKind || c.Kind == LegCommander.ReviewNotesCapKind);
    }

    [Theory]
    [InlineData("- CI had not finished when I read it")]
    [InlineData("- CI for the full suite was still running when I looked")]
    public async Task APassWhoseOnlyNoteIsCiStatusIsACleanPass(string note)
    {
        var flight = await OpenFlight("20");

        (await Run(Verbs.Review, Verbs.FlightTarget(flight.Code), Reviewer(flight.Code), "pass", $"Checked the Done-when.\n\n## Not blocking\n{note}")).Error.ShouldBeNull();

        ShouldBeCleanPass(flight);
        _state.Flights().Single(f => f.Code == flight.Code).ReviewRounds.ShouldNotBeNull().Last().Findings.ShouldContain(note.TrimStart('-', ' '), Case.Sensitive);
    }

    [Fact]
    public async Task ACiStatusNoteBesideARealNitKeepsOnlyTheNit()
    {
        var flight = await OpenFlight("21");

        (await Run(Verbs.Review, Verbs.FlightTarget(flight.Code), Reviewer(flight.Code), "pass", "Checked.\n\n## Not blocking\n- CI had not finished when I read it\n- a comment is stale")).Error.ShouldBeNull();

        var notes = ReviewFindings.Read(_state.Flights().Single(f => f.Code == flight.Code).ReviewRounds.ShouldNotBeNull().Last().Findings).NotBlocking;
        notes.ShouldBe(["- a comment is stale"]);
        _state.Legs(flight.Code).ShouldContain(l => l.Name.StartsWith(LegCommander.ReviewNotesLeg, StringComparison.Ordinal));
    }

    [Fact]
    public void ACiFailureNoteIsKept()
    {
        ReviewFindings.Read("## Not blocking\n- CI failed on Windows\n").NotBlocking.ShouldBe(["- CI failed on Windows"]);
    }
}
