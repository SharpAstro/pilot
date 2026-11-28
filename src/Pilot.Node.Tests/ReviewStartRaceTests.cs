using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// Pilot #1410 (fix 2) and #1408 (its first point): a reviewer started on a moved head is not dropped for a review-notes leg planned off the
/// old head, and a start dropped because the flight changed meanwhile leaves the earlier review as it was, to be started again by the next look.
/// </summary>
public sealed class ReviewStartRaceTests : ReviewTestsBase
{
    private const string Notes = "Checked.\n\n## Not blocking\n- rename `x` to `count`";
    private const string Made = "## Earlier points\n| Point | Answer | Where or why |\n|---|---|---|\n| R1.1 | addressed | fix.txt:1 |\n";

    private async Task<(FlightRow Flight, string Worker, string Reviewed)> NotesLegDoneButNotFinished(string issue)
    {
        NodeAdvances();
        _github.Checks = ChoiceStatus.Passing;
        var flight = await NewFlight(issue, "parser");
        await Fly(flight, "parser");
        (await Run(Verbs.OpenPr, Verbs.FlightTarget(flight.Code), "controller")).Error.ShouldBeNull();
        (await Run(Verbs.Review, Verbs.FlightTarget(flight.Code), Reviewer(flight.Code), "pass", Notes)).Error.ShouldBeNull();
        _github.Pr = _github.Pr! with { Head = F(flight.Code).Review!.ReviewedHead! };
        var reviewed = F(flight.Code).Review!.ReviewedHead!;
        var notesLeg = _state.Legs(flight.Code).Single(l => l.Name == LegCommander.ReviewNotesLeg);
        (await Run(Verbs.StartLeg, Verbs.LegTarget(flight.Code, notesLeg.Name), "controller", "anyway")).Error.ShouldBeNull();
        await Started(_legs, flight.Code);
        var worker = _state.Legs(flight.Code).Single(l => l.Name == notesLeg.Name).Worker!;
        File.WriteAllText(Path.Combine(flight.Worktree, "note-fix.txt"), "fixed\n");
        Git(flight.Worktree, "add", ".");
        Git(flight.Worktree, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "make the note");
        for (var step = 1; step <= _state.Legs(flight.Code).Single(l => l.Name == notesLeg.Name).Checklist.Length; step++)
        {
            (await Run(Verbs.Check, Verbs.LegTarget(flight.Code, notesLeg.Name), worker, step.ToString())).Ok.ShouldBeTrue();
        }
        return (flight, worker, reviewed);
    }

    private async Task Plan(string code, string name) =>
        (await Run(Verbs.PlanLeg, Verbs.FlightTarget(code), "controller", $"name={name}", "goal=Do it", "done-when=It is done", "item=The step")).Error.ShouldBeNull();

    private async Task FinishNotesLeg(FlightRow flight, string worker) =>
        (await Run(Verbs.FinishLeg, Verbs.LegTarget(flight.Code, LegCommander.ReviewNotesLeg), worker, "done", Made)).Error.ShouldBeNull();

    [Fact]
    public async Task AReviewNotesLegPlannedWhileTheReviewerStartIsHeldIsRemovedAndTheReviewIsRecordedOnTheMovedHead()
    {
        var (flight, worker, reviewed) = await NotesLegDoneButNotFinished("1");
        var gate = new TaskCompletionSource();
        _workers.Hold = gate.Task;
        await FinishNotesLeg(flight, worker);
        _legs.Starting(flight.Code).ShouldBeTrue();

        await Plan(flight.Code, $"{LegCommander.ReviewNotesLeg}-2");
        _state.OpenLegs(flight.Code).ShouldHaveSingleItem().ShouldBe($"{LegCommander.ReviewNotesLeg}-2");

        gate.SetResult();
        await Started(_legs, flight.Code);

        var head = Git(flight.Worktree, "rev-parse", "HEAD").Trim();
        head.ShouldNotBe(reviewed);
        var now = F(flight.Code);
        (now.Review!.State, now.Review.ReviewedHead).ShouldBe((ReviewState.Reviewing, head));
        now.Holding.ShouldBeNull();
        _state.Legs(flight.Code).ShouldNotContain(l => l.Name == $"{LegCommander.ReviewNotesLeg}-2");
        _state.Cards(openOnly: false).ShouldContain(c => c.Subject == Verbs.FlightTarget(flight.Code) && c.Kind == LegCommander.LegRemovedKind && c.Title.Contains("removed by node"));
        _state.Cards(openOnly: false).ShouldContain(c => c.Subject == Verbs.FlightTarget(flight.Code) && c.Kind == LegCommander.ReviewStartRetriedKind);
    }

    [Fact]
    public async Task ALegOfAnotherNamePlannedWhileTheStartIsHeldKeepsTheEarlierReviewRaisesNoCardAndTheNextSweepStartsAReviewerOnTheHead()
    {
        var (flight, worker, reviewed) = await NotesLegDoneButNotFinished("2");
        var gate = new TaskCompletionSource();
        _workers.Hold = gate.Task;
        await FinishNotesLeg(flight, worker);
        await Plan(flight.Code, "extra");

        gate.SetResult();
        await Started(_legs, flight.Code);
        var startedBefore = _workers.Started.Count;

        // The start was dropped, the earlier pass stands with the head it read, and nothing says the review failed.
        var kept = F(flight.Code).Review.ShouldNotBeNull();
        (kept.State, kept.ReviewedHead).ShouldBe((ReviewState.Passed, reviewed));
        _state.Cards(openOnly: false).ShouldNotContain(c => c.Subject == Verbs.FlightTarget(flight.Code) && c.Kind == LegCommander.ReviewChanges);
        _state.Cards(openOnly: false).ShouldContain(c => c.Subject == Verbs.FlightTarget(flight.Code) && c.Kind == LegCommander.ReviewStartRetriedKind);

        // The change settles (the other leg goes), and the next look starts the reviewer on the plane's head.
        (await Run(Verbs.RemoveLeg, Verbs.LegTarget(flight.Code, "extra"), "me", "not needed")).Error.ShouldBeNull();
        await _legs.AdvanceAllAsync(Ct);
        await Started(_legs, flight.Code);

        var head = Git(flight.Worktree, "rev-parse", "HEAD").Trim();
        _workers.Started.Count.ShouldBeGreaterThan(startedBefore);
        var now = F(flight.Code).Review.ShouldNotBeNull();
        (now.State, now.ReviewedHead).ShouldBe((ReviewState.Reviewing, head));
    }

    [Fact]
    public async Task AStartDroppedOverAReviewingRowClearsItAndTheNextSweepStartsAReviewerOnTheHead()
    {
        var (flight, worker, _) = await NotesLegDoneButNotFinished("4");
        await FinishNotesLeg(flight, worker);
        await Started(_legs, flight.Code);
        var reviewing = F(flight.Code).Review.ShouldNotBeNull();
        reviewing.State.ShouldBe(ReviewState.Reviewing);

        // The reviewer is started again over the one still reviewing, and a leg of another name is planned while that start is held.
        var gate = new TaskCompletionSource();
        _workers.Hold = gate.Task;
        (await Run(Verbs.StartReview, Verbs.FlightTarget(flight.Code), "controller")).Error.ShouldBeNull();
        _legs.Starting(flight.Code).ShouldBeTrue();
        await Plan(flight.Code, "extra");
        gate.SetResult();
        await Started(_legs, flight.Code);

        // The start is dropped and the Reviewing row of the reviewer it stopped is cleared: no reviewer is left on it.
        F(flight.Code).Review.ShouldBeNull();
        _state.Cards(openOnly: false).ShouldContain(c => c.Subject == Verbs.FlightTarget(flight.Code) && c.Kind == LegCommander.ReviewStartRetriedKind);

        // The change settles, and the next sweep starts a reviewer on the plane's HEAD.
        (await Run(Verbs.RemoveLeg, Verbs.LegTarget(flight.Code, "extra"), "me", "not needed")).Error.ShouldBeNull();
        var startedBefore = _workers.Started.Count;
        await _legs.AdvanceAllAsync(Ct);
        await Started(_legs, flight.Code);
        var after1 = _workers.Started.Count;
        string Field(string name) => typeof(LegCommander).GetField(name, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)?.GetValue(_legs) switch
        {
            System.Collections.IEnumerable e => string.Join(";", e.Cast<object>()),
            var o => o?.ToString() ?? "null",
        };
        var due = typeof(LegCommander).GetMethod("Due", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)?.Invoke(_legs, [F(flight.Code)]);
        var probe = $"due={due?.ToString() ?? "null"} rung={Field("_rung")} held={Field("_stepHeldUntil")} legEnd={Field("_legEndChecking")} missed={Field("_missedOnce")} onHold={F(flight.Code).OnHold} ";
        await _legs.AdvanceAllAsync(Ct);
        await Started(_legs, flight.Code);
        var after2 = _workers.Started.Count;
        var err = (await Run(Verbs.StartReview, Verbs.FlightTarget(flight.Code), "node")).Error;
        await Started(_legs, flight.Code);
        var why = probe + $"before={startedBefore} sweep1={after1} sweep2={after2} run={_workers.Started.Count} err={err} review={F(flight.Code).Review?.State} legs="
            + string.Join(",", _state.Legs(flight.Code).Select(l => $"{l.Name}:{l.State}")) + " cards=" + string.Join(" / ", _state.Cards(openOnly: false).Select(c => c.Kind + ":" + c.Title));
        after1.ShouldBeGreaterThan(startedBefore, why);
        var now = F(flight.Code).Review.ShouldNotBeNull();
        (now.State, now.ReviewedHead).ShouldBe((ReviewState.Reviewing, Git(flight.Worktree, "rev-parse", "HEAD").Trim()));
    }

    [Fact]
    public async Task ALauncherThatThrowsStillTurnsTheReviewToChangesWithItsCard()
    {
        var (flight, worker, _) = await NotesLegDoneButNotFinished("3");
        _workers.Fail = new InvalidOperationException("the launcher broke");
        await FinishNotesLeg(flight, worker);
        await Started(_legs, flight.Code);

        var review = F(flight.Code).Review.ShouldNotBeNull();
        (review.State, review.ReviewedHead).ShouldBe((ReviewState.Changes, null));
        _state.Cards(openOnly: false).ShouldContain(c => c.Subject == Verbs.FlightTarget(flight.Code) && c.Kind == LegCommander.ReviewChanges);
    }
}
