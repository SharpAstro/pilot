using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// Pilot #1410: while the fresh review of a review-notes leg's head is due (its reviewer is being started, or the plane's HEAD is past
/// the head the passed review read) the node plans no second review-notes leg, rings no notes-unmade card, releases nothing and restores
/// no PR-ready card for the old head: the fresh review answers the notes.
/// </summary>
public sealed class NotesLegFinishingTests : ReviewTestsBase
{
    private const string Notes = "Checked.\n\n## Not blocking\n- rename `x` to `count`";
    private const string Made = "## Earlier points\n| Point | Answer | Where or why |\n|---|---|---|\n| R1.1 | addressed | fix.txt:1 |\n";

    private PrChecks Checks(TimeProvider? clock = null) => new(_state, _github, clock ?? TimeProvider.System, _flights, _legs) { WatchtowerLive = () => true };

    private async Task<FlightRow> PassedWithNote(string issue)
    {
        NodeAdvances();
        _github.Checks = ChoiceStatus.Passing;
        var flight = await NewFlight(issue, "parser");
        await Fly(flight, "parser");
        (await Run(Verbs.OpenPr, Verbs.FlightTarget(flight.Code), "controller")).Error.ShouldBeNull();
        (await Run(Verbs.Review, Verbs.FlightTarget(flight.Code), Reviewer(flight.Code), "pass", Notes)).Error.ShouldBeNull();
        F(flight.Code).Holding.ShouldNotBeNull();
        _github.Pr = _github.Pr.ShouldNotBeNull() with { Head = F(flight.Code).Review.ShouldNotBeNull().ReviewedHead.ShouldNotBeNull() };
        return flight;
    }

    private void CommitNote(FlightRow flight)
    {
        File.WriteAllText(Path.Combine(flight.Worktree, "note-fix.txt"), "fixed\n");
        Git(flight.Worktree, "add", ".");
        Git(flight.Worktree, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "make the note");
    }

    private int NotesLegs(string code) => _state.Legs(code).Count(l => l.Name.StartsWith(LegCommander.ReviewNotesLeg, StringComparison.Ordinal));

    private void NothingForTheOldHead(string code, int legs)
    {
        NotesLegs(code).ShouldBe(legs);
        _state.Cards(openOnly: false).ShouldNotContain(c => c.Subject == Verbs.FlightTarget(code) && c.Kind == LegCommander.NotesUnmadeKind);
        _state.Cards(openOnly: false).ShouldNotContain(c => c.Subject == Verbs.FlightTarget(code) && c.Kind == LegCommander.PrReady);
        _state.Cards(openOnly: false).ShouldNotContain(c => c.Subject == Verbs.FlightTarget(code) && c.Kind == LegCommander.HoldingClearedKind);
    }

    [Fact]
    public async Task ALegThatFinishesDoneWhileItsReviewerStartIsHeldGetsNoSecondLegAndNoCardAndTheFreshReviewEndsTheHold()
    {
        var flight = await PassedWithNote("1");
        var reviewed = F(flight.Code).Review.ShouldNotBeNull().ReviewedHead.ShouldNotBeNull();
        var notesLeg = _state.Legs(flight.Code).Single(l => l.Name == LegCommander.ReviewNotesLeg);
        (await Run(Verbs.StartLeg, Verbs.LegTarget(flight.Code, notesLeg.Name), "controller", "anyway")).Error.ShouldBeNull();
        await Started(_legs, flight.Code);
        var worker = _state.Legs(flight.Code).Single(l => l.Name == notesLeg.Name).Worker.ShouldNotBeNull();
        CommitNote(flight);
        // Every step the node planned for the leg is ticked, as a worker does before it finishes.
        for (var step = 1; step <= _state.Legs(flight.Code).Single(l => l.Name == notesLeg.Name).Checklist.Length; step++)
        {
            (await Run(Verbs.Check, Verbs.LegTarget(flight.Code, notesLeg.Name), worker, step.ToString())).Ok.ShouldBeTrue();
        }
        var legs = NotesLegs(flight.Code);

        // The reviewer's start is out and held: the leg is recorded done before the review of its head is up.
        var gate = new TaskCompletionSource();
        _workers.Hold = gate.Task;
        (await Run(Verbs.FinishLeg, Verbs.LegTarget(flight.Code, notesLeg.Name), worker, "done", Made)).Error.ShouldBeNull();
        _legs.Starting(flight.Code).ShouldBeTrue();
        F(flight.Code).Review.ShouldNotBeNull().ReviewedHead.ShouldBe(reviewed);

        // The PR still reports the reviewed head: the look and the settling plan, ring and raise nothing for it.
        await Checks().LookAsync(Ct);
        (await _legs.SettleNodeHoldAsync(flight.Code, F(flight.Code).Holding.ShouldNotBeNull().Since, Ct)).ShouldBeFalse();
        (await _legs.RestorePrReadyAsync(flight.Code, reviewed, Ct)).ShouldBeFalse();
        NothingForTheOldHead(flight.Code, legs);
        _state.Legs(flight.Code).ShouldNotContain(l => l.Name == $"{LegCommander.ReviewNotesLeg}-2");

        // The start is let go: the review reads the plane's HEAD and the hold has ended.
        gate.SetResult();
        await Started(_legs, flight.Code);
        var head = Git(flight.Worktree, "rev-parse", "HEAD").Trim();
        var now = F(flight.Code);
        now.Review.ShouldNotBeNull().ReviewedHead.ShouldBe(head);
        now.Holding.ShouldBeNull();
        NotesLegs(flight.Code).ShouldBe(legs);
    }

    [Fact]
    public async Task APlaneHeadPastTheReviewedHeadWithNoReviewerStartOutPlansRingsAndReleasesNothingPastTheHoldBound()
    {
        var flight = await PassedWithNote("2");
        var reviewed = F(flight.Code).Review.ShouldNotBeNull().ReviewedHead.ShouldNotBeNull();
        // The review-notes leg is taken out by the node, so none is on the way and the hold records no owner's remove (#1408):
        // were the fresh review not due, the sweep would plan one again for the old head's notes.
        foreach (var leg in _state.Legs(flight.Code).Where(l => l.Name.StartsWith(LegCommander.ReviewNotesLeg, StringComparison.Ordinal)))
        {
            (await Run(Verbs.RemoveLeg, Verbs.LegTarget(flight.Code, leg.Name), "node", "the sweep is under test")).Error.ShouldBeNull();
        }
        F(flight.Code).Holding.ShouldNotBeNull().RemovedNotes.ShouldBeNull();
        // The push done and the review row not yet written: the plane is past the reviewed head, no reviewer is being started.
        CommitNote(flight);
        Git(flight.Worktree, "rev-parse", "HEAD").Trim().ShouldNotBe(reviewed);
        _legs.Starting(flight.Code).ShouldBeFalse();
        var since = F(flight.Code).Holding.ShouldNotBeNull().Since;
        var clock = new ManualTime(since);
        var checks = Checks(clock);

        clock.Advance(TimeSpan.FromMinutes(31));
        await checks.LookAsync(Ct);
        await checks.LookAsync(Ct);
        (await _legs.SettleNodeHoldAsync(flight.Code, since, Ct)).ShouldBeFalse();

        NothingForTheOldHead(flight.Code, 0);
        F(flight.Code).Holding.ShouldNotBeNull();
        Open().ShouldNotContain(c => c.Subject == Verbs.FlightTarget(flight.Code) && c.Kind == LegCommander.HoldingTimeoutKind);
    }
}
