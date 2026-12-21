using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// PIL678: a review that passes with not blocking notes puts the flight in a holding pattern: the node's own merge and the card's Merge
/// are held until the review-notes leg makes the notes or the owner's word clears the hold. A pass with no notes merges at once.
/// </summary>
public sealed class HoldingPatternTests : ReviewTestsBase
{
    private const string Tower = "du1-watchtower";
    // A later round answers the earlier point first (pilot #1107).
    private const string EarlierAnswered = "## Earlier points\n| Point | Answer | Where or why |\n|---|---|---|\n| R1.1 | addressed | fix.txt:1 |\n\n";

    private const string NotesAnswered = "## Earlier points\n| Point | Answer | Where or why |\n|---|---|---|\n| R1.1 | addressed | fix.txt:1 |\n";
    private const string Notes ="Checked.\n\n## Not blocking\n- rename `x` to `count`";

    private async Task<FlightRow> Reviewed(string issue, string report)
    {
        var flight = await NewFlight(issue, "parser");
        await Fly(flight, "parser");
        (await Run(Verbs.OpenPr, Verbs.FlightTarget(flight.Code), "controller")).Error.ShouldBeNull();
        (await Run(Verbs.Review, Verbs.FlightTarget(flight.Code), Reviewer(flight.Code), "pass", report)).Error.ShouldBeNull();
        // The fixture's PR sits at the head the review passed, as a real one does until a push (the restore after a leg wait reads it).
        if (F(flight.Code).Holding is not null)
        {
            _github.Pr = _github.PrOrThrow with { Head = F(flight.Code).Review.ShouldNotBeNull().ReviewedHead.ShouldNotBeNull() };
        }
        return flight;
    }

    /// <summary>The node plans a review-notes leg at a pass with notes; a test of the hold's own mechanics takes it out, as a watchtower that clears or fixes by itself would.</summary>
    private async Task WithoutTheFixerLeg(string code)
    {
        // Pilot #1226: while a note has no end only the owner's word takes the leg out, so it is the person's.
        foreach (var leg in _state.Legs(code).Where(l => l.Name.StartsWith("review-notes")))
        {
            (await Run(Verbs.RemoveLeg, Verbs.LegTarget(code, leg.Name), "me", "the hold's own mechanics are under test")).Error.ShouldBeNull();
        }
    }

    /// <summary>Ends every review-notes leg as done, as the leg's own finish would, so the flight's legs are all done.</summary>
    private void LegsDone(string code)
    {
        foreach (var leg in _state.Legs(code).Where(l => l.Name.StartsWith(LegCommander.ReviewNotesLeg, StringComparison.Ordinal) && l.State != LegState.Done))
        {
            _state.PutLeg(leg with { State = LegState.Done, FinishedAt = DateTimeOffset.UtcNow });
        }
    }

    /// <summary>Gives every unmade note of the last passed round an end (addressed, with its where), as a re-review's table or a done leg's report would.</summary>
    private void NotesMade(string code)
    {
        var rounds = F(code).ReviewRounds.ShouldNotBeNull();
        var ends = ReviewFollowUp.UnmadeNotes(rounds).Select(p => new ReviewPointAnswer(p.Id, "addressed", "fix.txt:1")).ToArray();
        ends.ShouldNotBeEmpty();
        var last = rounds.OrderBy(r => r.Round).Last();
        _state.UpdateFlight(code, f => f with { ReviewRounds = [.. rounds.Where(r => r.Round != last.Round), last with { Answers = [.. last.Answers ?? [], .. ends] }] });
        ReviewFollowUp.UnmadeNotes(F(code).ReviewRounds).ShouldBeEmpty();
    }

    private PrChecks Checks() => new(_state, _github, TimeProvider.System, _flights, _legs);

    [Fact]
    [Trait("Category", "Slow")]
    public async Task APassWithNotesHoldsTheNodesMergeAndTheCardsMerge()
    {
        NodeAdvances();
        _github.Checks = ChoiceStatus.Passing;
        var flight = await Reviewed("1", Notes);

        F(flight.Code).Holding.ShouldNotBeNull();
        // A holding flight has no PR-ready card (#1400): the node merges from the one the release raises.
        _state.Cards(openOnly: false).ShouldNotContain(c => c.Kind == LegCommander.PrReady);
        await Checks().LookAsync(Ct);
        _github.Merged.ShouldBeEmpty();
        var refused = await Run(Verbs.Merge, Verbs.FlightTarget(flight.Code), "controller", _github.PrOrThrow.Head[..8]);
        refused.Error.ShouldNotBeNull();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ClearByTheWatchtowerLetsTheNodeMergeIt()
    {
        NodeAdvances();
        _github.Checks = ChoiceStatus.Passing;
        var flight = await Reviewed("2", Notes);
        await Checks().LookAsync(Ct);
        _github.Merged.ShouldBeEmpty();

        // Notes with no end: only the owner's word clears the hold.
        (await Run(Verbs.Clear, Verbs.FlightTarget(flight.Code), "me", "small fixes made")).Error.ShouldBeNull();

        F(flight.Code).Holding.ShouldBeNull();
        Open().ShouldNotContain(c => c.Kind == LegCommander.ReviewNotesKind);
        _state.Cards(openOnly: false).ShouldContain(c => c.Kind == LegCommander.HoldingClearedKind);
        // The planned review-notes leg is not done and its notes have no end, and the node merges neither: the leg's finish gives both.
        LegsDone(flight.Code);
        NotesMade(flight.Code);
        await Checks().LookAsync(Ct);
        _github.Merged.ShouldHaveSingleItem();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ClearFromAWorkerIsRefusedAndClearingAFlightNotHoldingToo()
    {
        var flight = await Reviewed("3", Notes);
        var worker = _state.Legs(flight.Code).Single().Worker.ShouldNotBeNull();

        (await Run(Verbs.Clear, Verbs.FlightTarget(flight.Code), worker)).Error.ShouldNotBeNull().ShouldContain("only the watchtower");
        (await Run(Verbs.Clear, Verbs.FlightTarget(flight.Code), Reviewer(flight.Code))).Error.ShouldNotBeNull();
        F(flight.Code).Holding.ShouldNotBeNull();

        (await Run(Verbs.Clear, Verbs.FlightTarget(flight.Code), "me", "the owner's call")).Error.ShouldBeNull();
        (await Run(Verbs.Clear, Verbs.FlightTarget(flight.Code), Tower)).Error.ShouldNotBeNull().ShouldContain("nothing to clear");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task APushViaFlightPrEndsTheHoldAndAPassingReviewThenMerges()
    {
        NodeAdvances();
        _github.Checks = ChoiceStatus.Passing;
        var flight = await Reviewed("4", Notes);
        F(flight.Code).Holding.ShouldNotBeNull();
        await WithoutTheFixerLeg(flight.Code);

        File.WriteAllText(Path.Combine(flight.Worktree, "fix.txt"), "fixed\n");
        Git(flight.Worktree, "add", ".");
        Git(flight.Worktree, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "small fix");
        _github.Pr = _github.PrOrThrow with { Head = "beef0000beef0000" };
        (await Run(Verbs.OpenPr, Verbs.FlightTarget(flight.Code), Tower)).Error.ShouldBeNull();

        F(flight.Code).Holding.ShouldBeNull();
        (await Run(Verbs.Review, Verbs.FlightTarget(flight.Code), Reviewer(flight.Code), "pass", EarlierAnswered + "fine")).Error.ShouldBeNull();
        F(flight.Code).Holding.ShouldBeNull();
        await Checks().LookAsync(Ct);
        _github.Merged.ShouldHaveSingleItem();
    }

    private PrChecks TimedChecks(ManualTime clock, bool live) => new(_state, _github, clock, _flights, _legs) { WatchtowerLive = () => live };

    private void CommitInPlane(FlightRow flight)
    {
        File.WriteAllText(Path.Combine(flight.Worktree, "note-fix.txt"), "fixed\n");
        Git(flight.Worktree, "add", ".");
        Git(flight.Worktree, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "small fix for the notes");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task PastTheBoundTheTimeoutCardRingsAndMergeAsItIsMerges()
    {
        _github.Checks = ChoiceStatus.Passing;
        NodeAdvances();
        var flight = await Reviewed("6", Notes);
        var clock = new ManualTime(F(flight.Code).Holding.ShouldNotBeNull().Since);
        var checks = TimedChecks(clock, live: true);

        // Within the bound with a live watchtower nothing rings.
        clock.Advance(TimeSpan.FromMinutes(29));
        await checks.LookAsync(Ct);
        Open().ShouldNotContain(c => c.Kind == LegCommander.HoldingTimeoutKind);

        clock.Advance(TimeSpan.FromMinutes(2));
        await checks.LookAsync(Ct);
        await checks.LookAsync(Ct);
        var card = Open().Single(c => c.Kind == LegCommander.HoldingTimeoutKind);
        card.Bin.ShouldBe(CardBin.Ring);
        card.Choices.Select(c => c.Label).ShouldBe(["Clear the hold and merge", "Keep waiting"]);
        // The golden card (#797): on hold, not "circled in a holding pattern"; the first line says what to do and why.
        card.Title.ShouldEndWith("is still on hold");
        card.Summary.ShouldNotBeNull().ShouldContain("has been on hold for 30 minutes with nothing moving it, because ");
        card.Summary.ShouldContain("merge it now with its notes, or hold off and be asked again");
        _github.Merged.ShouldBeEmpty();

        LegsDone(flight.Code);
        var merge = card.Choices[0];
        (await Run(merge.Verb, merge.Target, "me", [.. merge.Args])).Error.ShouldBeNull();

        F(flight.Code).Holding.ShouldBeNull();
        _github.Merged.ShouldHaveSingleItem();
        Open().ShouldNotContain(c => c.Kind == LegCommander.HoldingTimeoutKind);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ALiveWatchtowerThatLeavesAHoldPastTheBoundRingsAndWaitSilencesItForAnotherBound()
    {
        NodeAdvances();
        var flight = await Reviewed("7", Notes);
        var clock = new ManualTime(F(flight.Code).Holding.ShouldNotBeNull().Since);
        var checks = TimedChecks(clock, live: true);

        clock.Advance(TimeSpan.FromMinutes(31));
        await checks.LookAsync(Ct);
        var card = Open().Single(c => c.Kind == LegCommander.HoldingTimeoutKind);

        var wait = card.Choices.Single(c => c.Label == "Keep waiting");
        // Dismiss is the node's own verb (NodeCommands), not the leg commander's: close the card as it does.
        wait.Verb.ShouldBe(Verbs.Dismiss);
        wait.Target.ShouldBe(Verbs.CardTarget(card.Id));
        _state.CloseCard(card.Id, "waiting for the watchtower", "me");
        clock.Advance(TimeSpan.FromMinutes(10));
        await checks.LookAsync(Ct);
        Open().ShouldNotContain(c => c.Kind == LegCommander.HoldingTimeoutKind);
        F(flight.Code).Holding.ShouldNotBeNull();

        clock.Advance(TimeSpan.FromMinutes(21));
        await checks.LookAsync(Ct);
        Open().ShouldContain(c => c.Kind == LegCommander.HoldingTimeoutKind);

        (await Run(Verbs.Clear, Verbs.FlightTarget(flight.Code), "me", "the owner's call")).Error.ShouldBeNull();
        await checks.LookAsync(Ct);
        Open().ShouldNotContain(c => c.Kind == LegCommander.HoldingTimeoutKind);
    }

    // The store's times are real (_state runs on TimeProvider.System), so the hold's Since goes back past the bound and the checks' clock starts at the real now.
    // The quiet-since time is the latest of the hold's start and the reviews' and legs' ends, which the setup stamped at the real now, so those go back too.
    private void BackdateHold(string code, int minutes = 31)
    {
        var back = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(minutes);
        _state.UpdateFlight(code, f => f with
        {
            Holding = f.Holding.ShouldNotBeNull() with { Since = back },
            AdmittedAt = f.AdmittedAt is null ? null : back,
            Review = f.Review is { FinishedAt: not null } r ? r with { FinishedAt = back } : f.Review,
        });
        foreach (var leg in _state.Legs(code).Where(l => l.FinishedAt is not null))
        {
            _state.PutLeg(leg with { FinishedAt = back });
        }
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AKeepWaitingIsReadBackFromTheStoreSoARestartRingsNothingInsideTheBoundOfTheAnswer()
    {
        NodeAdvances();
        var flight = await Reviewed("40", Notes);
        BackdateHold(flight.Code);
        var clock = new ManualTime(DateTimeOffset.UtcNow);
        var first = TimedChecks(clock, live: true);
        clock.Advance(first.RestartGrace);
        await first.LookAsync(Ct);
        var card = Open().Single(c => c.Kind == LegCommander.HoldingTimeoutKind);
        _state.CloseCard(card.Id, "waiting for the watchtower", "de1-watchtower");

        // A restart: a fresh PrChecks has no _holdingRung, so the card alone says when the answer was.
        var restarted = TimedChecks(clock, live: true);
        clock.Advance(TimeSpan.FromMinutes(10));
        await restarted.LookAsync(Ct);
        Open().ShouldNotContain(c => c.Kind == LegCommander.HoldingTimeoutKind);

        clock.Advance(TimeSpan.FromMinutes(21));
        await restarted.LookAsync(Ct);
        Open().ShouldContain(c => c.Kind == LegCommander.HoldingTimeoutKind);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AKeepWaitingGivenLateWaitsAWholeBoundFromTheAnswer()
    {
        NodeAdvances();
        var flight = await Reviewed("41", Notes);
        BackdateHold(flight.Code, 61);
        // The ring is 20 minutes before the answer: the clock starts that far behind the real now, where the close lands.
        var clock = new ManualTime(DateTimeOffset.UtcNow - TimeSpan.FromMinutes(20));
        var checks = TimedChecks(clock, live: true);
        clock.Advance(checks.RestartGrace);
        await checks.LookAsync(Ct);
        var card = Open().Single(c => c.Kind == LegCommander.HoldingTimeoutKind);

        clock.Advance(TimeSpan.FromMinutes(20));
        _state.CloseCard(card.Id, "waiting for the watchtower", "de1-watchtower");
        // Thirty minutes from the ring is only ten from the answer.
        clock.Advance(TimeSpan.FromMinutes(11));
        await checks.LookAsync(Ct);
        Open().ShouldNotContain(c => c.Kind == LegCommander.HoldingTimeoutKind);

        clock.Advance(TimeSpan.FromMinutes(20));
        await checks.LookAsync(Ct);
        Open().ShouldContain(c => c.Kind == LegCommander.HoldingTimeoutKind);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ALaterRoundsNewNotesAreRecordedAndHoldNothingNorAreFiled()
    {
        // #918: PIL909's #910 went round three times for notes that held nothing. Pilot #1699: a re-review's new not-blocking point is
        // recorded on the round and holds nothing: no second review-notes leg, no hold, no issue filed.
        NodeAdvances();
        var flight = await Reviewed("11", "Checked.\n\n## Not blocking\n- rename `x` to `count`");
        var first = _state.Legs(flight.Code).Single(l => l.Name == LegCommander.ReviewNotesLeg);
        _state.PutLeg(first with { State = LegState.Done, FinishedAt = DateTimeOffset.UtcNow });
        _state.UpdateFlight(flight.Code, f => f with { Review = f.Review.ShouldNotBeNull() with { State = ReviewState.Reviewing }, Holding = null });

        (await Run(Verbs.Review, Verbs.FlightTarget(flight.Code), Reviewer(flight.Code), "pass", EarlierAnswered + "Round 2.\n\n## Not blocking\n- a log line could name the job")).Error.ShouldBeNull();

        _state.Legs(flight.Code).ShouldNotContain(l => l.Name == $"{LegCommander.ReviewNotesLeg}-2");
        _github.IssuesCreated.ShouldBeEmpty();
        F(flight.Code).Holding.ShouldBeNull("a note raised in a re-review holds nothing");
        F(flight.Code).ReviewRounds.ShouldNotBeNull().Last().NotHeldPoints.ShouldNotBeNull().ShouldHaveSingleItem().ShouldContain("a log line could name the job");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task APassWithNotesPlansAReviewNotesLegCarryingTheNotesAndTheLastChecksCheck()
    {
        NodeAdvances();
        var err = new StringWriter();
        _legs.Error = err;
        var flight = await Reviewed("10", "Checked.\n\n## Not blocking\n- rename `x` to `count`\n- a comment is stale");

        err.ToString().ShouldBe("");
        var leg = _state.Legs(flight.Code).Single(l => l.Name == LegCommander.ReviewNotesLeg);
        var before = _state.Legs(flight.Code).Single(l => l.Name == "parser");
        leg.Goal.ShouldBe("make every one of the review's not-blocking notes in this flight");
        leg.DoneWhen.ShouldContain("size is no reason", Case.Sensitive, "a note is made, not deferred as larger than the flight");
        // A note that waits says so in the report, as the hold reads it (#1254 N1.4).
        leg.DoneWhen.ShouldContain("Answer every note in the leg's report under a ## Earlier points heading", Case.Sensitive);
        leg.Checklist.Select(i => i.Text).ShouldContain(t => t.Contains("rename `x` to `count`"));
        leg.Checklist.Select(i => i.Text).ShouldContain(t => t.Contains("a comment is stale"));
        leg.Checklist.Last().Text.ShouldContain("Commit");
        leg.DoneWhen.ShouldContain("a comment is stale");
        leg.Check.ShouldBe(before.Check);
        leg.State.ShouldBeOneOf(LegState.Planned, LegState.Flying);
        // The planned leg makes the notes, so nothing is the person's: a Handled line, never a card asking for anything.
        Open().ShouldNotContain(c => c.Kind == LegCommander.ReviewNotesKind && c.Bin != CardBin.Handled);
        var card = _state.Cards().Single(c => c.Kind == LegCommander.ReviewNotesKind);
        (card.Bin, card.Title).ShouldBe((CardBin.Handled, $"{flight.Code}'s review notes go to its review-notes leg"));
        card.Summary.ShouldNotBeNull().ShouldContain("fixer leg review-notes");
        card.Detail.ShouldNotBeNull().ShouldContain($"{flight.Code}/review-notes");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ASecondPassWithNotesWhileAReviewNotesLegIsOnItsWayPlansNoSecondLeg()
    {
        NodeAdvances();
        var flight = await Reviewed("12", Notes);
        _state.Legs(flight.Code).Count(l => l.Name.StartsWith("review-notes")).ShouldBe(1);

        // Another pass with notes (the controller's ready anyway turns Changes to Passed; here the reviewer is given a new verdict).
        _state.PutFlight(F(flight.Code) with { Review = F(flight.Code).Review.ShouldNotBeNull() with { State = ReviewState.Reviewing } });
        (await Run(Verbs.Review, Verbs.FlightTarget(flight.Code), Reviewer(flight.Code), "pass", EarlierAnswered + Notes)).Error.ShouldBeNull();

        _state.Legs(flight.Code).Count(l => l.Name.StartsWith("review-notes")).ShouldBe(1);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task APassWithNotesPlansTheReviewNotesLegOnARunningNodesDefaultSettings()
    {
        // The switch's old setting is gone (pilot #1271): a running node's models plan the leg at a pass with notes.
        NodeAdvances();
        var flight = await Reviewed("15", Notes);

        var leg = _state.Legs(flight.Code).Single(l => l.Name == LegCommander.ReviewNotesLeg);
        leg.State.ShouldBeOneOf(LegState.Planned, LegState.Flying);
        F(flight.Code).Holding.ShouldNotBeNull().By.ShouldBe(leg.Name);
        Open().ShouldNotContain(c => c.Kind == LegCommander.ReviewNotesKind && c.Bin != CardBin.Handled);
        Open().ShouldNotContain(c => c.Kind == LegCommander.NotesUnmadeKind);
    }

    [Fact]
    public async Task FlightHoldIsRefusedBecauseTheNodePlansTheReviewNotesLegItself()
    {
        var flight = await Reviewed("14", Notes);
        (await Run(Verbs.Hold, Verbs.FlightTarget(flight.Code), Tower)).Error.ShouldNotBeNull().ShouldContain("review-notes leg");
        F(flight.Code).Holding.ShouldNotBeNull().TakenAt.ShouldBeNull();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task APassWithNoNotesMergesAtOnce()
    {
        NodeAdvances();
        _github.Checks = ChoiceStatus.Passing;
        var flight = await Reviewed("5", "fine");

        F(flight.Code).Holding.ShouldBeNull();
        await Checks().LookAsync(Ct);
        _github.Merged.ShouldHaveSingleItem();
    }

    /// <summary>The review-notes leg of a holding flight (planned by hand, on a commander that does not advance), started: returns its worker.</summary>
    private async Task<string> StartedNotesLeg(FlightRow flight)
    {
        (await Run(Verbs.PlanLeg, Verbs.FlightTarget(flight.Code), "controller", $"name={LegCommander.ReviewNotesLeg}", "goal=make the notes", "done-when=Notes made", "item=The step")).Error.ShouldBeNull();
        (await Run(Verbs.StartLeg, Verbs.LegTarget(flight.Code, LegCommander.ReviewNotesLeg), "controller", "anyway")).Error.ShouldBeNull();
        return _state.Legs(flight.Code).Single(l => l.Name == LegCommander.ReviewNotesLeg).Worker.ShouldNotBeNull();
    }

    private void CommitFix(FlightRow flight)
    {
        File.WriteAllText(Path.Combine(flight.Worktree, $"fix-{Guid.NewGuid():N}.txt"), "fixed\n");
        Git(flight.Worktree, "add", ".");
        Git(flight.Worktree, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "make the notes");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AReviewNotesLegStartedOnAHoldingFlightIsWhatTheHoldWaitsOn()
    {
        var flight = await Reviewed("20", Notes);
        F(flight.Code).Holding.ShouldNotBeNull().Reason.ShouldBe(LegCommander.HoldingReason);

        await StartedNotesLeg(flight);

        var hold = F(flight.Code).Holding.ShouldNotBeNull();
        hold.Reason.ShouldBe($"the {LegCommander.ReviewNotesLeg} leg is making the review's fixes");
        hold.Reason.ShouldNotContain("watchtower");
        hold.By.ShouldBe(LegCommander.ReviewNotesLeg);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AReviewNotesLegThatPushesItsFixesEndsTheHoldAndStartsTheReReview()
    {
        var flight = await Reviewed("21", Notes);
        var worker = await StartedNotesLeg(flight);
        var reviewed = F(flight.Code).Review.ShouldNotBeNull().ReviewedHead.ShouldNotBeNull();
        CommitFix(flight);
        (await Run(Verbs.Check, Verbs.LegTarget(flight.Code, LegCommander.ReviewNotesLeg), worker, "1")).Ok.ShouldBeTrue();
        var stale = RaiseTimeoutCard(flight.Code);

        (await Run(Verbs.FinishLeg, Verbs.LegTarget(flight.Code, LegCommander.ReviewNotesLeg), worker, "done", NotesAnswered)).Error.ShouldBeNull();
        await Started(_legs, flight.Code);

        // The push ends the hold and closes the hold's timeout card with it (#1468).
        _state.Cards(openOnly: false).Single(c => c.Id == stale.Id).Outcome.ShouldNotBeNull().ShouldContain("the fixes were pushed");
        var head = Git(flight.Worktree, "rev-parse", "HEAD");
        head.ShouldNotBe(reviewed);
        Git(flight.Worktree, "ls-remote", "origin", $"flight/{flight.Code.ToLowerInvariant()}").ShouldStartWith(head);
        var now = F(flight.Code);
        now.Review.ShouldNotBeNull().State.ShouldBe(ReviewState.Reviewing);
        now.Review.ReviewedHead.ShouldBe(head);
        now.Holding.ShouldBeNull();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AHoldEndsAtTheFreshReviewWhenTheWindowHeldTheReviewerStartAndLetTheReviewGo()
    {
        var flight = await Reviewed("24", Notes);
        var worker = await StartedNotesLeg(flight);
        CommitFix(flight);
        (await Run(Verbs.Check, Verbs.LegTarget(flight.Code, LegCommander.ReviewNotesLeg), worker, "1")).Ok.ShouldBeTrue();
        Window(95, TimeSpan.FromHours(1));

        (await Run(Verbs.FinishLeg, Verbs.LegTarget(flight.Code, LegCommander.ReviewNotesLeg), worker, "done", NotesAnswered)).Error.ShouldBeNull();

        // The start is held by the window: the review is let go, and the hold still names the leg.
        var held = F(flight.Code);
        held.Review.ShouldBeNull();
        held.Holding.ShouldNotBeNull().By.ShouldBe(LegCommander.ReviewNotesLeg);
        var since = held.Holding.Since;

        Window(4, TimeSpan.FromHours(6));
        NodeAdvances();
        await _legs.AdvanceAllAsync(Ct);
        await Started(_legs, flight.Code);

        var head = Git(flight.Worktree, "rev-parse", "HEAD");
        var now = F(flight.Code);
        now.Review.ShouldNotBeNull().State.ShouldBe(ReviewState.Reviewing);
        now.Review.ReviewedHead.ShouldBe(head);
        now.Holding.ShouldBeNull();
        // The hold ended at the fresh review's start, not by the clock: a later look with the hold's bound long past rings nothing and
        // leaves the hold gone and the review running.
        var clock = new ManualTime(since);
        clock.Advance(TimeSpan.FromMinutes(31));
        await TimedChecks(clock, live: true).LookAsync(Ct);
        Open().ShouldNotContain(c => c.Kind == LegCommander.HoldingTimeoutKind);
        var after = F(flight.Code);
        after.Holding.ShouldBeNull();
        after.Review.ShouldNotBeNull().State.ShouldBe(ReviewState.Reviewing);
        after.Review.ReviewedHead.ShouldBe(head);
    }

    private CardRow RaiseTimeoutCard(string code) =>
        _state.RaiseCard(CardBin.Ring, LegCommander.HoldingTimeoutKind, Verbs.FlightTarget(code), "still on hold", "asks");

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AHoldWhoseFreshReviewWaitsForTheWindowRingsNothingAndClosesAnOpenTimeoutCard()
    {
        var flight = await Reviewed("30", Notes);
        LegsDone(flight.Code);
        _state.UpdateFlight(flight.Code, f => f with { Review = null });
        var clock = new ManualTime(F(flight.Code).Holding.ShouldNotBeNull().Since);
        var checks = TimedChecks(clock, live: true);
        var card = RaiseTimeoutCard(flight.Code);
        clock.Advance(TimeSpan.FromMinutes(45));

        await checks.LookAsync(Ct);

        Open().ShouldNotContain(c => c.Kind == LegCommander.HoldingTimeoutKind);
        _state.Cards(openOnly: false).Single(c => c.Id == card.Id).Outcome.ShouldNotBeNull().ShouldContain("waits to start");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ACiStopRingsNoTimeoutCardAndClosesAnOpenOne()
    {
        var flight = await Reviewed("31", Notes);
        LegsDone(flight.Code);
        _state.UpdateFlight(flight.Code, f => f with { Ci = new FlightCi { CappedWhy = "8 runs used the budget" } });
        var clock = new ManualTime(F(flight.Code).Holding.ShouldNotBeNull().Since);
        var checks = TimedChecks(clock, live: true);
        var card = RaiseTimeoutCard(flight.Code);
        clock.Advance(TimeSpan.FromMinutes(45));

        await checks.LookAsync(Ct);

        Open().ShouldNotContain(c => c.Kind == LegCommander.HoldingTimeoutKind);
        _state.Cards(openOnly: false).Single(c => c.Id == card.Id).Outcome.ShouldNotBeNull().ShouldContain("CI stop");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AnOpenReviewNotesCapCardRingsNoTimeoutCardAndClosesAnOpenOne()
    {
        var flight = await Reviewed("32", Notes);
        LegsDone(flight.Code);
        _state.RaiseCard(CardBin.Ring, LegCommander.ReviewNotesCapKind, Verbs.FlightTarget(flight.Code), "cap", "cap");
        var clock = new ManualTime(F(flight.Code).Holding.ShouldNotBeNull().Since);
        var checks = TimedChecks(clock, live: true);
        var card = RaiseTimeoutCard(flight.Code);
        clock.Advance(TimeSpan.FromMinutes(45));

        await checks.LookAsync(Ct);

        Open().ShouldNotContain(c => c.Kind == LegCommander.HoldingTimeoutKind);
        _state.Cards(openOnly: false).Single(c => c.Id == card.Id).Outcome.ShouldNotBeNull().ShouldContain("review-notes cap");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ATimeoutCardOfAnEarlierHoldClosesWhenAFreshHoldReplacesItAndTheFreshHoldRingsItsOwn()
    {
        NodeAdvances();
        var flight = await Reviewed("33", Notes);
        var clock = new ManualTime(F(flight.Code).Holding.ShouldNotBeNull().Since);
        var checks = TimedChecks(clock, live: true);
        clock.Advance(TimeSpan.FromMinutes(31));
        await checks.LookAsync(Ct);
        var old = Open().Single(c => c.Kind == LegCommander.HoldingTimeoutKind);

        var fresh = old.At + TimeSpan.FromMinutes(1);
        _state.UpdateFlight(flight.Code, f => f with { Holding = f.Holding.ShouldNotBeNull() with { Since = fresh } });
        await checks.LookAsync(Ct);
        Open().ShouldNotContain(c => c.Id == old.Id);

        clock.Advance(TimeSpan.FromHours(2));
        await checks.LookAsync(Ct);
        Open().Single(c => c.Kind == LegCommander.HoldingTimeoutKind).Id.ShouldNotBe(old.Id);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AHoldEndsAtTheFreshReviewWhenAdmissionHeldTheReviewerStartAndTheFlightStaysQueuedMeanwhile()
    {
        var flight = await Reviewed("25", Notes);
        var worker = await StartedNotesLeg(flight);
        CommitFix(flight);
        (await Run(Verbs.Check, Verbs.LegTarget(flight.Code, LegCommander.ReviewNotesLeg), worker, "1")).Ok.ShouldBeTrue();
        _legs.Models = AdmissionHeld.CapOfOne();
        _state.PutSession(AdmissionHeld.Opus("du1-other-worker"));

        (await Run(Verbs.FinishLeg, Verbs.LegTarget(flight.Code, LegCommander.ReviewNotesLeg), worker, "done", NotesAnswered)).Error.ShouldBeNull();

        var waiting = F(flight.Code);
        waiting.Review.ShouldBeNull();
        waiting.Queued.ShouldNotBeNull().ShouldStartWith("waiting for an Opus slot");
        waiting.Holding.ShouldNotBeNull();

        _state.PutSession(AdmissionHeld.Opus("du1-other-worker", SessionState.Ended));
        await _legs.AdvanceAllAsync(Ct);
        await Started(_legs, flight.Code);

        var now = F(flight.Code);
        now.Review.ShouldNotBeNull().State.ShouldBe(ReviewState.Reviewing);
        now.Review.ReviewedHead.ShouldBe(Git(flight.Worktree, "rev-parse", "HEAD"));
        now.Holding.ShouldBeNull();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AReviewNotesLegThatEndsWithNoNewCommitButAnswersItsNotesStartsNoReviewerAndEndsTheHold()
    {
        var flight = await Reviewed("22", Notes);
        var worker = await StartedNotesLeg(flight);
        var reviewer = F(flight.Code).Review.ShouldNotBeNull().ReviewerJob;
        (await Run(Verbs.Check, Verbs.LegTarget(flight.Code, LegCommander.ReviewNotesLeg), worker, "1")).Ok.ShouldBeTrue();

        (await Run(Verbs.FinishLeg, Verbs.LegTarget(flight.Code, LegCommander.ReviewNotesLeg), worker, "done", NotesAnswered)).Error.ShouldBeNull();

        var now = F(flight.Code);
        now.Review.ShouldNotBeNull().State.ShouldBe(ReviewState.Passed);
        now.Review.ReviewerJob.ShouldBe(reviewer);
        // Its report answers every note, so the hold ends without a review (the notes have an end).
        now.Holding.ShouldBeNull();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task TheSweepStartsTheReviewOfAPassedHoldingFlightWhosePlaneMovedPastTheReviewedHead()
    {
        var flight = await Reviewed("23", Notes);
        NodeAdvances();
        var reviewed = F(flight.Code).Review.ShouldNotBeNull().ReviewedHead.ShouldNotBeNull();
        CommitFix(flight);
        Git(flight.Worktree, "push", "-q", "origin", $"flight/{flight.Code.ToLowerInvariant()}");

        await _legs.AdvanceFlightAsync(flight.Code, Ct);
        await Started(_legs, flight.Code);

        var head = Git(flight.Worktree, "rev-parse", "HEAD");
        var now = F(flight.Code);
        now.Review.ShouldNotBeNull().State.ShouldBe(ReviewState.Reviewing);
        now.Review.ReviewedHead.ShouldBe(head);
        head.ShouldNotBe(reviewed);
        now.Holding.ShouldBeNull();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AMergeOnAHeadThatMovedPastTheReviewedOneDropsItsRowStartsTheReviewAndOffersTheMergeAgainOnceItPasses()
    {
        _github.Checks = ChoiceStatus.Passing;
        var flight = await Reviewed("25", "Checked, nothing to add.");
        var reviewed = F(flight.Code).Review.ShouldNotBeNull().ReviewedHead.ShouldNotBeNull();
        CommitFix(flight);
        Git(flight.Worktree, "push", "-q", "origin", $"flight/{flight.Code.ToLowerInvariant()}");
        var moved = Git(flight.Worktree, "rev-parse", "HEAD").Trim();
        _github.Pr = _github.PrOrThrow with { Head = moved };

        var refused = await Run(Verbs.Merge, Verbs.FlightTarget(flight.Code), "me", reviewed[..8]);
        await Started(_legs, flight.Code);

        refused.Error.ShouldNotBeNull().ShouldContain("newer than the");
        var row = _state.Merges().Single(m => m.Flight == flight.Code);
        row.State.ShouldBe(MergeEntryState.Dropped);
        row.Why.ShouldNotBeNull().ShouldContain($"the head moved to {CommitRefs.Short(moved)} past the reviewed {CommitRefs.Short(reviewed)}");
        row.Why.ShouldContain("a review of it starts, and the merge is offered again once it passes");
        var now = F(flight.Code);
        now.Review.ShouldNotBeNull().State.ShouldBe(ReviewState.Reviewing);
        now.Review.ReviewedHead.ShouldBe(moved);

        (await Run(Verbs.Review, Verbs.FlightTarget(flight.Code), Reviewer(flight.Code), "pass", "fine")).Error.ShouldBeNull();
        var ready = Open().Single(c => c.Kind == LegCommander.PrReady);
        ready.Choices.Single(c => c.Verb == Verbs.Merge).Args.ShouldContain(a => moved.StartsWith(a, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task TheTimeoutCardsMergeOnAHoldingFlightWhoseHeadMovedStartsTheReviewOfTheNewHead()
    {
        _github.Checks = ChoiceStatus.Passing;
        NodeAdvances();
        var flight = await Reviewed("26", Notes);
        var clock = new ManualTime(F(flight.Code).Holding.ShouldNotBeNull().Since);
        var checks = TimedChecks(clock, live: true);
        clock.Advance(TimeSpan.FromMinutes(31));
        await checks.LookAsync(Ct);
        var card = Open().Single(c => c.Kind == LegCommander.HoldingTimeoutKind);
        var reviewed = F(flight.Code).Review.ShouldNotBeNull().ReviewedHead.ShouldNotBeNull();
        CommitFix(flight);
        Git(flight.Worktree, "push", "-q", "origin", $"flight/{flight.Code.ToLowerInvariant()}");
        var moved = Git(flight.Worktree, "rev-parse", "HEAD").Trim();
        _github.Pr = _github.PrOrThrow with { Head = moved };

        LegsDone(flight.Code);
        var merge = card.Choices[0];
        var refused = await Run(merge.Verb, merge.Target, "me", [.. merge.Args]);
        await Started(_legs, flight.Code);

        refused.Error.ShouldNotBeNull().ShouldContain("newer than the");
        _github.Merged.ShouldBeEmpty();
        _state.Merges().Single(m => m.Flight == flight.Code).Why.ShouldNotBeNull().ShouldContain("a review of it starts");
        var now = F(flight.Code);
        now.Review.ShouldNotBeNull().State.ShouldBe(ReviewState.Reviewing);
        now.Review.ReviewedHead.ShouldBe(moved);
        moved.ShouldNotBe(reviewed);
    }

    /// <summary>PrChecks as the node builds it, its watchtower question answered by the real <see cref="Watchtower.IsLive"/> over a row that reads ended (by design, after a reply).</summary>
    private PrChecks ChecksWithEndedWatchtower(ManualTime clock)
    {
        var options = new NodeOptions(Path.Combine(_root, "node.sock"), Path.Combine(_root, "wt-data"), MachinePrefix: "DU1");
        var tower = new Watchtower(_state, new FakeWorkers(), (command, _) => Task.FromResult(_state.Complete(command, null)), options, TimeProvider.System) { Pilot = "pilot", Version = "2.0.1" };
        _state.PutSession(new SessionRow
        {
            Id = "job00001", SessionId = "job00001-0000-4000-8000-000000000000", Name = "du1-watchtower", Kind = SessionKind.Background,
            Cwd = options.WatchtowerFolder, Role = SessionRole.Watchtower, ContextTokens = 10_000, ContextWindow = 200_000,
            State = SessionState.Ended, SpendWeighted = 0, LastResponseAt = DateTimeOffset.UtcNow, StartedAt = DateTimeOffset.UtcNow,
        });
        tower.IsLive().ShouldBeFalse();
        return new PrChecks(_state, _github, clock, _flights, _legs) { WatchtowerLive = tower.IsLive };
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AHoldIsLeftToALiveWatchtowerAndToAReviewNotesLegStillOnItsWay()
    {
        NodeAdvances();
        _github.Checks = ChoiceStatus.Passing;
        var flight = await Reviewed("34", Notes);
        var clock = new ManualTime(F(flight.Code).Holding.ShouldNotBeNull().Since);
        clock.Advance(TimeSpan.FromMinutes(10));

        // A live watchtower is given the whole bound: nothing is done for it.
        await TimedChecks(clock, live: true).LookAsync(Ct);
        F(flight.Code).Holding.ShouldNotBeNull();

        // The leg planned and not started yet is what the hold waits on, whether or not a watchtower runs.
        await ChecksWithEndedWatchtower(clock).LookAsync(Ct);
        F(flight.Code).Holding.ShouldNotBeNull().By.ShouldBe(LegCommander.ReviewNotesLeg);
        _github.IssueComments.ShouldBeEmpty();
        _github.Merged.ShouldBeEmpty();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AReviewNotesLegPlannedAndNeverStartedStillRingsPastTheHoldingBound()
    {
        NodeAdvances();
        _github.Checks = ChoiceStatus.Passing;
        var flight = await Reviewed("36", Notes);
        // The leg is Planned and nothing starts it (the sweep is not run): the hold names it.
        F(flight.Code).Holding.ShouldNotBeNull().By.ShouldBe(LegCommander.ReviewNotesLeg);
        _state.Legs(flight.Code).Single(l => l.Name == LegCommander.ReviewNotesLeg).State.ShouldBe(LegState.Planned);
        var clock = new ManualTime(F(flight.Code).Holding.ShouldNotBeNull().Since);
        var checks = TimedChecks(clock, live: true);

        // Inside the bound the leg is given the time to be started: no ring.
        clock.Advance(TimeSpan.FromMinutes(29));
        await checks.LookAsync(Ct);
        Open().ShouldNotContain(c => c.Kind == LegCommander.HoldingTimeoutKind);

        // Past it the hold rings, saying the leg was never started, though the leg still reads Planned.
        clock.Advance(TimeSpan.FromMinutes(2));
        await checks.LookAsync(Ct);
        await checks.LookAsync(Ct);
        var ring = Open().Single(c => c.Kind == LegCommander.HoldingTimeoutKind);
        ring.Summary.ShouldNotBeNull().ShouldContain($"{LegCommander.ReviewNotesLeg} leg was planned and never started");
        _github.Merged.ShouldBeEmpty();
    }

    // The gate runs on the commander's real clock, so its usage is put in real time (#2075).
    private void GateWindow(double used, double? earlier = null, bool authoritative = false)
    {
        var resets = DateTimeOffset.UtcNow.AddHours(3);
        if (earlier is { } before)
        {
            _state.PutUsage(new UsageRow { FiveHour = new UsageWindow { UsedPercent = before, ResetsAt = resets }, ReadAt = DateTimeOffset.UtcNow - StartGate.RateNeedsSpan - TimeSpan.FromMinutes(5) });
        }
        _state.PutUsage(new UsageRow { FiveHour = new UsageWindow { UsedPercent = used, ResetsAt = resets }, ReadAt = DateTimeOffset.UtcNow }, authoritative);
    }

    private async Task<(FlightRow Flight, ManualTime Clock, PrChecks Checks)> GateHeldHold(string issue)
    {
        NodeAdvances();
        _github.Checks = ChoiceStatus.Passing;
        var flight = await Reviewed(issue, Notes);
        _state.Legs(flight.Code).Single(l => l.Name == LegCommander.ReviewNotesLeg).State.ShouldBe(LegState.Planned);
        var clock = new ManualTime(F(flight.Code).Holding.ShouldNotBeNull().Since);
        return (flight, clock, TimedChecks(clock, live: true));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AReviewNotesLegTheStartGateHoldsRingsNothingAndClosesAnOpenTimeoutCardNamingTheGate()
    {
        var (flight, clock, checks) = await GateHeldHold("71");
        GateWindow(99);
        var card = RaiseTimeoutCard(flight.Code);
        clock.Advance(LegCommander.DefaultHoldingBound + TimeSpan.FromMinutes(15));

        await checks.LookAsync(Ct);
        await checks.LookAsync(Ct);

        Open().ShouldNotContain(c => c.Kind == LegCommander.HoldingTimeoutKind);
        _state.Cards(openOnly: false).Single(c => c.Id == card.Id).Outcome.ShouldNotBeNull().ShouldContain("start gate");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task TheBoundCountsFromWhenTheStartGateLetsGoOfTheLeg()
    {
        var (flight, clock, checks) = await GateHeldHold("72");
        GateWindow(99);
        clock.Advance(LegCommander.DefaultHoldingBound + TimeSpan.FromMinutes(15));
        await checks.LookAsync(Ct);
        Open().ShouldNotContain(c => c.Kind == LegCommander.HoldingTimeoutKind);

        // The gate lets go and the leg stays unstarted: the bound counts from this look.
        GateWindow(10, authoritative: true);
        _legs.StartGateHolds(F(flight.Code), _state.Legs(flight.Code).Single(l => l.Name == LegCommander.ReviewNotesLeg)).ShouldBeNull();
        await checks.LookAsync(Ct);
        clock.Advance(TimeSpan.FromMinutes(29));
        await checks.LookAsync(Ct);
        Open().ShouldNotContain(c => c.Kind == LegCommander.HoldingTimeoutKind);

        clock.Advance(TimeSpan.FromMinutes(2));
        await checks.LookAsync(Ct);
        await checks.LookAsync(Ct);
        Open().Single(c => c.Kind == LegCommander.HoldingTimeoutKind).Summary.ShouldNotBeNull().ShouldContain($"{LegCommander.ReviewNotesLeg} leg was planned and never started");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AGateThatLetGoWhileTheNodeWasDownLeavesTheSweepTheRestartGrace()
    {
        var (flight, _, _) = await GateHeldHold("74");
        // A restart long past the bound, with the gate open and the leg not yet started by the sweep.
        var clock = new ManualTime(F(flight.Code).Holding.ShouldNotBeNull().Since + LegCommander.DefaultHoldingBound + TimeSpan.FromHours(1));
        var restarted = TimedChecks(clock, live: true);

        await restarted.LookAsync(Ct);
        Open().ShouldNotContain(c => c.Kind == LegCommander.HoldingTimeoutKind);

        // A leg still unstarted past the grace is neglect.
        clock.Advance(restarted.RestartGrace);
        await restarted.LookAsync(Ct);
        await restarted.LookAsync(Ct);
        Open().ShouldContain(c => c.Kind == LegCommander.HoldingTimeoutKind);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ATimeoutCardTheNodeClosedItselfIsNoKeepWaiting()
    {
        NodeAdvances();
        var flight = await Reviewed("42", Notes);
        BackdateHold(flight.Code);
        var card = RaiseTimeoutCard(flight.Code);
        _state.CloseCard(card.Id, "the hold is moving", "node");

        var clock = new ManualTime(DateTimeOffset.UtcNow);
        var checks = TimedChecks(clock, live: true);
        clock.Advance(checks.RestartGrace);
        await checks.LookAsync(Ct);
        await checks.LookAsync(Ct);

        Open().ShouldContain(c => c.Kind == LegCommander.HoldingTimeoutKind);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AProjectedPaceHoldOnTheStartGateAlsoRingsNothing()
    {
        var (flight, clock, checks) = await GateHeldHold("73");
        _legs.Gate = new StartGate(_state, TimeProvider.System) { Pace = () => true };
        GateWindow(46, earlier: 40);
        _legs.StartGateHolds(F(flight.Code), _state.Legs(flight.Code).Single(l => l.Name == LegCommander.ReviewNotesLeg)).ShouldNotBeNull().Projected.ShouldBeTrue();
        clock.Advance(LegCommander.DefaultHoldingBound + TimeSpan.FromMinutes(15));

        await checks.LookAsync(Ct);
        await checks.LookAsync(Ct);

        Open().ShouldNotContain(c => c.Kind == LegCommander.HoldingTimeoutKind);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ABoundCountsFromTheReleaseOfAFlightHeldForAnotherFlight()
    {
        NodeAdvances();
        _github.Checks = ChoiceStatus.Passing;
        var flight = await Reviewed("53", Notes);
        var clock = new ManualTime(F(flight.Code).Holding.ShouldNotBeNull().Since);
        var checks = TimedChecks(clock, live: true);

        // Held for another flight: skipped however long it waits.
        _state.UpdateFlight(flight.Code, f => f with { State = FlightState.Held });
        clock.Advance(TimeSpan.FromMinutes(120));
        await checks.LookAsync(Ct);
        Open().ShouldNotContain(c => c.Kind == LegCommander.HoldingTimeoutKind);

        // Released as Settle does (#1940): the bound counts from the release, so 30 s later nothing rings.
        _state.UpdateFlight(flight.Code, f => f with { State = FlightState.Flying, ReleasedAt = clock.GetUtcNow() });
        clock.Advance(TimeSpan.FromSeconds(30));
        await checks.LookAsync(Ct);
        await checks.LookAsync(Ct);
        Open().ShouldNotContain(c => c.Kind == LegCommander.HoldingTimeoutKind);

        clock.Advance(TimeSpan.FromMinutes(29));
        await checks.LookAsync(Ct);
        Open().ShouldNotContain(c => c.Kind == LegCommander.HoldingTimeoutKind);

        // A whole bound after the release, the leg still Planned and not queued: the card rings.
        clock.Advance(TimeSpan.FromMinutes(2));
        await checks.LookAsync(Ct);
        var ring = Open().Single(c => c.Kind == LegCommander.HoldingTimeoutKind);
        ring.Summary.ShouldNotBeNull().ShouldContain($"{LegCommander.ReviewNotesLeg} leg was planned and never started");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ABoundCountsFromTheEndOfTheOwnersHold()
    {
        NodeAdvances();
        _github.Checks = ChoiceStatus.Passing;
        var flight = await Reviewed("54", Notes);
        var clock = new ManualTime(F(flight.Code).Holding.ShouldNotBeNull().Since);
        var checks = TimedChecks(clock, live: true);

        // On the owner's hold for longer than the bound: skipped however long it lasts.
        _state.UpdateFlight(flight.Code, f => f with { OnHold = new FlightOnHold { Reason = "later", Since = clock.GetUtcNow(), By = "the owner" } });
        clock.Advance(TimeSpan.FromMinutes(120));
        await checks.LookAsync(Ct);
        Open().ShouldNotContain(c => c.Kind == LegCommander.HoldingTimeoutKind);

        // The hold ends as RepoWatch ends a labelled one (#1940), the leg left Planned and not queued: 30 s later nothing rings.
        _state.UpdateFlight(flight.Code, f => f with { OnHold = null, OffHoldAt = clock.GetUtcNow() });
        clock.Advance(TimeSpan.FromSeconds(30));
        await checks.LookAsync(Ct);
        await checks.LookAsync(Ct);
        Open().ShouldNotContain(c => c.Kind == LegCommander.HoldingTimeoutKind);

        clock.Advance(TimeSpan.FromMinutes(29));
        await checks.LookAsync(Ct);
        Open().ShouldNotContain(c => c.Kind == LegCommander.HoldingTimeoutKind);

        // A whole bound after the end, the leg still Planned and not queued: the card rings.
        clock.Advance(TimeSpan.FromMinutes(2));
        await checks.LookAsync(Ct);
        var ring = Open().Single(c => c.Kind == LegCommander.HoldingTimeoutKind);
        ring.Summary.ShouldNotBeNull().ShouldContain($"{LegCommander.ReviewNotesLeg} leg was planned and never started");
    }

    private const string InLine = "waiting for the repo pilot: PIL9 holds it (a leg is flying)";

    private void QueueNotesLeg(string code, string? queued) =>
        _state.PutLeg(_state.Legs(code).Single(l => l.Name == LegCommander.ReviewNotesLeg) with { Queued = queued });

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AReviewNotesLegQueuedByAdmissionRingsNoTimeoutCardHoweverLongItWaits()
    {
        NodeAdvances();
        _github.Checks = ChoiceStatus.Passing;
        var flight = await Reviewed("51", Notes);
        QueueNotesLeg(flight.Code, InLine);
        var clock = new ManualTime(F(flight.Code).Holding.ShouldNotBeNull().Since);
        var checks = TimedChecks(clock, live: true);

        foreach (var minutes in new[] { 30, 30, 60 })
        {
            clock.Advance(TimeSpan.FromMinutes(minutes));
            await checks.LookAsync(Ct);
            await checks.LookAsync(Ct);
            Open().ShouldNotContain(c => c.Kind == LegCommander.HoldingTimeoutKind);
        }
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ABoundCountsFromAdmissionOnceAQueuedReviewNotesLegIsLetGo()
    {
        NodeAdvances();
        _github.Checks = ChoiceStatus.Passing;
        var flight = await Reviewed("52", Notes);
        QueueNotesLeg(flight.Code, InLine);
        var clock = new ManualTime(F(flight.Code).Holding.ShouldNotBeNull().Since);
        var checks = TimedChecks(clock, live: true);
        clock.Advance(TimeSpan.FromMinutes(120));
        await checks.LookAsync(Ct);

        // Admission lets the leg go now: it is given the whole bound from here, not from the review.
        QueueNotesLeg(flight.Code, null);
        _state.UpdateFlight(flight.Code, f => f with { AdmittedAt = clock.GetUtcNow() });
        clock.Advance(TimeSpan.FromMinutes(29));
        await checks.LookAsync(Ct);
        Open().ShouldNotContain(c => c.Kind == LegCommander.HoldingTimeoutKind);

        clock.Advance(TimeSpan.FromMinutes(2));
        await checks.LookAsync(Ct);
        await checks.LookAsync(Ct);
        var ring = Open().Single(c => c.Kind == LegCommander.HoldingTimeoutKind);
        ring.Summary.ShouldNotBeNull().ShouldContain($"{LegCommander.ReviewNotesLeg} leg was planned and never started");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ATimeoutCardOpenWhenTheLegIsFoundQueuedIsClosedByTheNodeNamingTheQueue()
    {
        NodeAdvances();
        _github.Checks = ChoiceStatus.Passing;
        var flight = await Reviewed("53", Notes);
        var clock = new ManualTime(F(flight.Code).Holding.ShouldNotBeNull().Since);
        var checks = TimedChecks(clock, live: true);
        clock.Advance(TimeSpan.FromMinutes(31));
        await checks.LookAsync(Ct);
        var card = Open().Single(c => c.Kind == LegCommander.HoldingTimeoutKind);

        QueueNotesLeg(flight.Code, InLine);
        await checks.LookAsync(Ct);

        Open().ShouldNotContain(c => c.Kind == LegCommander.HoldingTimeoutKind);
        var closed = _state.Cards(openOnly: false).Single(c => c.Id == card.Id);
        closed.ClosedBy.ShouldBe("node");
        closed.Outcome.ShouldNotBeNull().ShouldContain("leg is next");
        // The outcome names the queue in the place line's words (#1891): what is next and what it waits for.
        closed.Outcome.ShouldContain("waiting for PIL9");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AHoldWhoseLegFailedWithNothingQueuedStillRingsNobodyHasClearedIt()
    {
        NodeAdvances();
        _github.Checks = ChoiceStatus.Passing;
        var flight = await Reviewed("54", Notes);
        _state.PutLeg(_state.Legs(flight.Code).Single(l => l.Name == LegCommander.ReviewNotesLeg) with { State = LegState.Failed });
        var clock = new ManualTime(F(flight.Code).Holding.ShouldNotBeNull().Since);
        var checks = TimedChecks(clock, live: true);

        clock.Advance(TimeSpan.FromMinutes(31));
        await checks.LookAsync(Ct);
        await checks.LookAsync(Ct);

        Open().Single(c => c.Kind == LegCommander.HoldingTimeoutKind).Summary.ShouldNotBeNull().ShouldContain("nobody has cleared it");
    }

    /// <summary>The hold's leg done and its push past the reviewed head, the review of that head running, as the leg's finish leaves them (#1437).</summary>
    private void LegPushedAndReviewRuns(FlightRow flight, DateTimeOffset finished)
    {
        var leg = _state.Legs(flight.Code).Single(l => l.Name == LegCommander.ReviewNotesLeg);
        _state.PutLeg(leg with { State = LegState.Done, FinishedAt = finished });
        CommitFix(flight);
        var head = Git(flight.Worktree, "rev-parse", "HEAD").Trim();
        _state.UpdateFlight(flight.Code, f => f with { Review = f.Review.ShouldNotBeNull() with { State = ReviewState.Reviewing, ReviewedHead = head, FinishedAt = null } });
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AHoldWhoseLegPushedAndWhoseReviewIsRunningRingsNoTimeoutCardHoweverLongItRuns()
    {
        NodeAdvances();
        _github.Checks = ChoiceStatus.Passing;
        var flight = await Reviewed("55", Notes);
        var clock = new ManualTime(F(flight.Code).Holding.ShouldNotBeNull().Since);
        var checks = TimedChecks(clock, live: true);
        clock.Advance(TimeSpan.FromMinutes(120));
        LegPushedAndReviewRuns(flight, clock.GetUtcNow());

        foreach (var minutes in new[] { 31, 60 })
        {
            clock.Advance(TimeSpan.FromMinutes(minutes));
            await checks.LookAsync(Ct);
            await checks.LookAsync(Ct);
            Open().ShouldNotContain(c => c.Kind == LegCommander.HoldingTimeoutKind);
        }
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AHoldWhoseLegPushedAndWhoseReviewerIsQueuedByAdmissionRingsNoTimeoutCard()
    {
        NodeAdvances();
        _github.Checks = ChoiceStatus.Passing;
        var flight = await Reviewed("56", Notes);
        var reviewedAt = F(flight.Code).Review.ShouldNotBeNull().FinishedAt;
        var clock = new ManualTime(F(flight.Code).Holding.ShouldNotBeNull().Since);
        var checks = TimedChecks(clock, live: true);
        clock.Advance(TimeSpan.FromMinutes(120));
        LegPushedAndReviewRuns(flight, clock.GetUtcNow());
        // The reviewer is not up: the review row is still the earlier verdict (Passed, with the time it ended), the flight waits in admission.
        _state.UpdateFlight(flight.Code, f => f with { Queued = InLine, Review = f.Review.ShouldNotBeNull() with { State = ReviewState.Passed, FinishedAt = reviewedAt } });

        foreach (var minutes in new[] { 31, 60 })
        {
            clock.Advance(TimeSpan.FromMinutes(minutes));
            await checks.LookAsync(Ct);
            await checks.LookAsync(Ct);
            Open().ShouldNotContain(c => c.Kind == LegCommander.HoldingTimeoutKind);
        }
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task OnceTheReviewEndedAndNothingMovesTheHoldTheBoundCountsFromTheLatestEnd()
    {
        NodeAdvances();
        _github.Checks = ChoiceStatus.Passing;
        var flight = await Reviewed("57", Notes);
        var clock = new ManualTime(F(flight.Code).Holding.ShouldNotBeNull().Since);
        var checks = TimedChecks(clock, live: true);
        clock.Advance(TimeSpan.FromMinutes(120));
        LegPushedAndReviewRuns(flight, clock.GetUtcNow());
        await checks.LookAsync(Ct);
        clock.Advance(TimeSpan.FromMinutes(40));
        var reviewEnded = clock.GetUtcNow();
        _state.UpdateFlight(flight.Code, f => f with { Review = f.Review.ShouldNotBeNull() with { State = ReviewState.Passed, FinishedAt = reviewEnded } });

        // The hold is long past the bound from Holding.Since and from the leg's end; only the review's end counts.
        clock.Advance(TimeSpan.FromMinutes(29));
        await checks.LookAsync(Ct);
        Open().ShouldNotContain(c => c.Kind == LegCommander.HoldingTimeoutKind);

        clock.Advance(TimeSpan.FromMinutes(2));
        await checks.LookAsync(Ct);
        await checks.LookAsync(Ct);
        Open().Single(c => c.Kind == LegCommander.HoldingTimeoutKind).Summary.ShouldNotBeNull().ShouldContain("nobody has cleared it");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AMovingHoldTheNodeHoldsIsStillSettledWhenEveryNoteHasAnEnd()
    {
        NodeAdvances();
        _github.Checks = ChoiceStatus.Passing;
        var flight = await Reviewed("59", Notes);
        // The hold begun by the pass is the review-notes leg's; here the node holds it (the case under test), as after that leg ended.
        _state.UpdateFlight(flight.Code, f => f with { Holding = f.Holding.ShouldNotBeNull() with { By = "node" } });
        // Something moves the hold (a review is running), and every note has an end: moving spares the ring, never the node's own settling.
        _state.UpdateFlight(flight.Code, f => f with { Review = f.Review.ShouldNotBeNull() with { State = ReviewState.Reviewing } });
        LegsDone(flight.Code);
        NotesMade(flight.Code);
        var clock = new ManualTime(F(flight.Code).Holding.ShouldNotBeNull().Since);
        var checks = TimedChecks(clock, live: true);

        await checks.LookAsync(Ct);

        F(flight.Code).Holding.ShouldBeNull();
        Open().ShouldNotContain(c => c.Kind == LegCommander.HoldingTimeoutKind);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task OnceTheLegEndedAndNothingMovesTheHoldTheBoundCountsFromTheLegsEndAlone()
    {
        NodeAdvances();
        _github.Checks = ChoiceStatus.Passing;
        var flight = await Reviewed("58", Notes);
        // The node plans no follow-up leg for the ended one (a node that does not advance), so only the bound is under test.
        _legs.Models = RoleModels.Unset;
        var clock = new ManualTime(F(flight.Code).Holding.ShouldNotBeNull().Since);
        var checks = TimedChecks(clock, live: true);
        clock.Advance(TimeSpan.FromMinutes(120));
        // The leg ended now; the review's own end (set when the hold began) and Holding.Since are both long past, and nothing runs.
        var leg = _state.Legs(flight.Code).Single(l => l.Name == LegCommander.ReviewNotesLeg);
        _state.PutLeg(leg with { State = LegState.Done, FinishedAt = clock.GetUtcNow() });
        _state.UpdateFlight(flight.Code, f => f with { Holding = f.Holding.ShouldNotBeNull() with { By = leg.Name } });

        clock.Advance(TimeSpan.FromMinutes(29));
        await checks.LookAsync(Ct);
        Open().ShouldNotContain(c => c.Kind == LegCommander.HoldingTimeoutKind);

        clock.Advance(TimeSpan.FromMinutes(2));
        await checks.LookAsync(Ct);
        await checks.LookAsync(Ct);
        Open().Single(c => c.Kind == LegCommander.HoldingTimeoutKind).Summary.ShouldNotBeNull().ShouldContain("nobody has cleared it");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task APrReadyCardAPersonDismissedRingsNoTimeoutCardPastTheBound()
    {
        NodeAdvances();
        var flight = await Reviewed("41", Notes);
        // The review-notes leg stays planned and never starts, so past the bound the hold reaches the head lookup (as in the never-started test).
        // A holding flight is raised no card (#1400); this one is a card raised for the hold's head, as the release or a hand would.
        _state.Cards(openOnly: false).ShouldNotContain(c => c.Kind == LegCommander.PrReady);
        var ready = _state.RaiseCard(CardBin.ForYou,LegCommander.PrReady, Verbs.FlightTarget(flight.Code), "ready", "ready",
            [new CardChoice { Label = "Merge", Verb = Verbs.Merge, Target = Verbs.FlightTarget(flight.Code), Args = [F(flight.Code).Review.ShouldNotBeNull().ReviewedHead.ShouldNotBeNull()] }]);
        // A person's own dismissal (not the node's leg-wait close) leaves HoldingHead nothing to merge: the hold stays quiet.
        _state.CloseCard(ready.Id, "read it, leaving it", "me");
        var clock = new ManualTime(F(flight.Code).Holding.ShouldNotBeNull().Since);
        var checks = TimedChecks(clock, live: true);

        clock.Advance(TimeSpan.FromMinutes(31));
        await checks.LookAsync(Ct);
        await checks.LookAsync(Ct);

        Open().ShouldNotContain(c => c.Kind == LegCommander.HoldingTimeoutKind);
        F(flight.Code).Holding.ShouldNotBeNull();
        _github.Merged.ShouldBeEmpty();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ThePrReadyAndTimeoutCardsSayWhatTheHoldWaitsOn()
    {
        var flight = await Reviewed("24", Notes);
        await StartedNotesLeg(flight);
        var clock = new ManualTime(F(flight.Code).Holding.ShouldNotBeNull().Since);

        // The leg flying covers the wait: no timeout rings however long it flies.
        clock.Advance(TimeSpan.FromMinutes(45));
        await TimedChecks(clock, live: true).LookAsync(Ct);
        Open().ShouldNotContain(c => c.Kind == LegCommander.HoldingTimeoutKind);

        // The leg stopped with the hold still its: the card carries the hold's own reason, not the constant.
        _state.PutLeg(_state.Legs(flight.Code).Single(l => l.Name == LegCommander.ReviewNotesLeg) with { State = LegState.Failed });
        await TimedChecks(clock, live: true).LookAsync(Ct);
        Open().Single(c => c.Kind == LegCommander.HoldingTimeoutKind).Detail.ShouldNotBeNull().ShouldContain($"the {LegCommander.ReviewNotesLeg} leg is making the review's fixes");
    }
}
