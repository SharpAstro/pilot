using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// Pilot #1664: a Done leg of any name whose report answers the last passed review's notes ticks them (not only a review-notes leg),
/// a leg that finished before that review ticks nothing of it, and a note whose only ask is the head's CI is no note.
/// </summary>
public sealed class HandPlannedNoteLegTests : ReviewTestsBase
{
    private const string Notes = "Checked.\n\n## Not blocking\n- rename `x` to `count`";
    private const string Made = "## Earlier points\n| Point | Answer | Where or why |\n|---|---|---|\n| R1.1 | addressed | fix.txt:1 |\n";

    private async Task<(FlightRow Flight, string Worker)> HoldingWithLeg(string issue, string leg, string notes = Notes)
    {
        NodeAdvances();
        _github.Checks = ChoiceStatus.Passing;
        var flight = await NewFlight(issue, "parser");
        await Fly(flight, "parser");
        (await Run(Verbs.OpenPr, Verbs.FlightTarget(flight.Code), "controller")).Error.ShouldBeNull();
        (await Run(Verbs.Review, Verbs.FlightTarget(flight.Code), Reviewer(flight.Code), "pass", notes)).Error.ShouldBeNull();
        _github.Pr = _github.PrOrThrow with { Head = F(flight.Code).Review.ShouldNotBeNull().ReviewedHead.ShouldNotBeNull() };
        foreach (var l in _state.Legs(flight.Code).Where(l => l.Name.StartsWith(LegCommander.ReviewNotesLeg, StringComparison.Ordinal)))
        {
            (await Run(Verbs.RemoveLeg, Verbs.LegTarget(flight.Code, l.Name), "me", "another leg makes the notes")).Error.ShouldBeNull();
        }
        (await Run(Verbs.PlanLeg, Verbs.FlightTarget(flight.Code), "controller", $"name={leg}", "goal=make the notes", "done-when=Notes made", "item=The step")).Error.ShouldBeNull();
        (await Run(Verbs.StartLeg, Verbs.LegTarget(flight.Code, leg), "controller", "anyway")).Error.ShouldBeNull();
        var worker = _state.Legs(flight.Code).Single(l => l.Name == leg).Worker.ShouldNotBeNull();
        (await Run(Verbs.Check, Verbs.LegTarget(flight.Code, leg), worker, "1")).Ok.ShouldBeTrue();
        return (flight, worker);
    }

    [Fact]
    public async Task AHandPlannedLegDoneWithNoCommitAndARowTicksTheNoteAndReleasesTheHold()
    {
        var (flight, worker) = await HoldingWithLeg("1", "retake-captures");
        var head = Git(flight.Worktree, "rev-parse", "HEAD").Trim();
        _state.PutFlight(F(flight.Code) with { Review = F(flight.Code).Review.ShouldNotBeNull() with { ReviewedHead = head } });
        _github.Pr = _github.PrOrThrow with { Head = head };
        _legs.UnmadeNotesOf(F(flight.Code)).ShouldNotBeEmpty();

        (await Run(Verbs.FinishLeg, Verbs.LegTarget(flight.Code, "retake-captures"), worker, "done", Made)).Error.ShouldBeNull();

        _legs.UnmadeNotesOf(F(flight.Code)).ShouldBeEmpty();
        F(flight.Code).Holding.ShouldBeNull();
        _state.Cards(openOnly: true).ShouldNotContain(c => c.Kind == LegCommander.NotesUnmadeKind);
    }

    [Fact]
    public async Task TheNodesHoldIsSettledByAHandPlannedLegsReport()
    {
        var (flight, worker) = await HoldingWithLeg("2", "retake-captures");
        var hold = F(flight.Code).Holding.ShouldNotBeNull();
        // The hold is the node's own, not the leg's: the settle must still see the leg's report.
        _state.PutFlight(F(flight.Code) with { Holding = hold with { By = "node" } });
        (await Run(Verbs.FinishLeg, Verbs.LegTarget(flight.Code, "retake-captures"), worker, "done", Made)).Error.ShouldBeNull();

        _legs.UnmadeNotesOf(F(flight.Code)).ShouldBeEmpty();
        var still = F(flight.Code).Holding.ShouldNotBeNull();
        (await _legs.SettleNodeHoldAsync(flight.Code, still.Since, Ct)).ShouldBeTrue();
        F(flight.Code).Holding.ShouldBeNull();
        _state.Cards(openOnly: true).ShouldNotContain(c => c.Kind == LegCommander.NotesUnmadeKind);
    }

    [Fact]
    public async Task TheNodesHoldSettlesWithNoNotesUnmadeCardForAWaitForCiNote()
    {
        var (flight, _) = await HoldingWithLeg("5", "retake-captures", "Checked.\n\n## Not blocking\n- wait for CI on the head");
        var hold = F(flight.Code).Holding.ShouldNotBeNull();
        _state.PutFlight(F(flight.Code) with { Holding = hold with { By = "node" } });
        _legs.UnmadeNotesOf(F(flight.Code)).ShouldBeEmpty();

        (await _legs.SettleNodeHoldAsync(flight.Code, hold.Since, Ct)).ShouldBeTrue();

        F(flight.Code).Holding.ShouldBeNull();
        _state.Cards(openOnly: false).ShouldNotContain(c => c.Kind == LegCommander.NotesUnmadeKind);
    }

    [Fact]
    public async Task ADoneLegThatFinishedBeforeTheRoundTicksNothingOfIt()
    {
        var (flight, worker) = await HoldingWithLeg("3", "retake-captures");
        // The node's own hold: a hold the leg holds would write the report into the round's answers, and the report alone is what is tested.
        _state.PutFlight(F(flight.Code) with { Holding = F(flight.Code).Holding.ShouldNotBeNull() with { By = "node" } });
        (await Run(Verbs.FinishLeg, Verbs.LegTarget(flight.Code, "retake-captures"), worker, "done", Made)).Error.ShouldBeNull();
        var verdict = F(flight.Code).Review.ShouldNotBeNull().FinishedAt.ShouldNotBeNull();
        var leg = _state.Legs(flight.Code).Single(l => l.Name == "retake-captures");
        _state.PutLeg(leg with { FinishedAt = verdict - TimeSpan.FromHours(1) });

        _legs.UnmadeNotesOf(F(flight.Code)).ShouldHaveSingleItem().Id.ShouldBe("R1.1");
    }

    [Fact]
    public void ACiStillRunningNoteIsNoNoteWhileACodeNoteBesideItStaysOne()
    {
        var round = new ReviewRound { Round = 1, Verdict = ReviewState.Passed, Findings = "ok\n\n## Not blocking\n- CI still running on the head\n- rename `x` to `count`" };

        ReviewFollowUp.UnmadeNotes([round]).ShouldHaveSingleItem().Text.ShouldContain("rename");
        ReviewFollowUp.IsSettledText("Wait for CI before merging").ShouldBeTrue();
        ReviewFollowUp.IsSettledText("the check lint is failing, fix it").ShouldBeFalse();
        // Whole words only: a checksum is not the checks.
        ReviewFollowUp.IsSettledText("wait for the checksum to be written before reading it").ShouldBeFalse();
        ReviewFollowUp.IsSettledText("wait for the checks, then merge").ShouldBeTrue();
    }
}
