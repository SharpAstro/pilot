using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>#1410: <c>NotePoints</c> gives each note at most one point id, and the review-notes leg's example row shows an id of the last round.</summary>
public sealed class NotePointsTests
{
    private static FlightRow Flight(params ReviewRound[] rounds) => new()
    {
        Code = "PIL1", Repo = "pilot", RepoPath = "/w/pilot", Issue = 1, Branch = "flight/PIL1", Worktree = "/w/PIL1", Base = "origin/main",
        State = FlightState.Flying, CreatedAt = DateTimeOffset.UnixEpoch, ReviewRounds = rounds,
    };

    private static ReviewRound Passed(int round, string notes) =>
        new() { Round = round, Verdict = ReviewState.Passed, Findings = $"Checked.\n\n## Not blocking\n{notes}" };

    [Fact]
    public void ANoteMatchingAPointExactlyTakesItsId()
    {
        var points = LegCommander.NotePoints(Flight(Passed(1, "- rename `x`\n- add a test")), ["add a test", "rename `x`"]);

        points.Select(p => p.Id).ShouldBe(["R1.2", "R1.1"]);
    }

    [Fact]
    public void AnExactMatchWinsThePointOverAContainingNote()
    {
        var points = LegCommander.NotePoints(Flight(Passed(1, "- rename x")), ["please rename x everywhere", "rename x"]);

        points.Select(p => p.Id).ShouldBe(["", "R1.1"]);
    }

    [Fact]
    public void AContainedPointIsTakenOnceAndTheNextNoteHasNoId()
    {
        var points = LegCommander.NotePoints(Flight(Passed(1, "- rename x")), ["rename x in A", "rename x in B"]);

        points.Select(p => p.Id).ShouldBe(["R1.1", ""]);
    }

    [Fact]
    public void ANoteWithNoPointKeepsItsTextAndNoId()
    {
        var points = LegCommander.NotePoints(Flight(Passed(1, "- rename x")), ["something else"]);

        var point = points.ShouldHaveSingleItem();
        point.Id.ShouldBe("");
        point.Text.ShouldBe("something else");
    }

    [Fact]
    public void TheExampleRowIdOfALaterRoundIsNotR1()
    {
        var flight = Flight(Passed(1, "- old note"), Passed(2, "- new note"));

        LegCommander.ExampleRowId(flight, [new ReviewPoints.Point("", 0, 0, false, "unmatched")]).ShouldBe("R2.1");
        LegCommander.ExampleRowId(flight, LegCommander.NotePoints(flight, ["new note"])).ShouldBe("R2.1");
    }

    [Fact]
    public void TheExampleRowIdTakesTheFirstNotBlockingPointOfTheLastRoundWhenNoNoteMatched()
    {
        // Round 2 has a blocking point first, so its first not-blocking point is R2.2: the last resort would say R2.1.
        var round2 = new ReviewRound { Round = 2, Verdict = ReviewState.Changes, Findings = "## Blocking\n- fix it\n\n## Not blocking\n- tidy it" };
        var flight = Flight(Passed(1, "- old note"), round2);

        LegCommander.ExampleRowId(flight, [new ReviewPoints.Point("", 0, 0, false, "unmatched")]).ShouldBe("R2.2");
    }

    [Fact]
    public void TheExampleRowIdFallsBackToR1WithNoRounds()
    {
        LegCommander.ExampleRowId(Flight(), [new ReviewPoints.Point("", 0, 0, false, "x")]).ShouldBe("R1.1");
    }
}
