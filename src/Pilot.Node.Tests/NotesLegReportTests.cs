using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// Pilot #1408 (its second point): a review-notes leg names each note by its point id, its report answers each with a row, a finish done
/// without the rows is refused, and a done leg whose report answers its notes makes the hold plan no further review-notes leg.
/// </summary>
public sealed class NotesLegReportTests : ReviewTestsBase
{
    private const string Notes = "Checked.\n\n## Not blocking\n- rename `x` to `count`";
    private const string Rows = "## Earlier points\n| Point | Answer | Where or why |\n|---|---|---|\n| R1.1 | addressed | fix.txt:1 |\n";

    private async Task<(FlightRow Flight, LegRow Leg, string Worker)> NotesLegFlying(string issue)
    {
        NodeAdvances();
        _github.Checks = ChoiceStatus.Passing;
        var flight = await NewFlight(issue, "parser");
        await Fly(flight, "parser");
        (await Run(Verbs.OpenPr, Verbs.FlightTarget(flight.Code), "controller")).Error.ShouldBeNull();
        (await Run(Verbs.Review, Verbs.FlightTarget(flight.Code), Reviewer(flight.Code), "pass", Notes)).Error.ShouldBeNull();
        _github.Pr = _github.Pr.ShouldNotBeNull() with { Head = F(flight.Code).Review.ShouldNotBeNull().ReviewedHead.ShouldNotBeNull() };
        var leg = _state.Legs(flight.Code).Single(l => l.Name == LegCommander.ReviewNotesLeg);
        (await Run(Verbs.StartLeg, Verbs.LegTarget(flight.Code, leg.Name), "controller", "anyway")).Error.ShouldBeNull();
        await Started(_legs, flight.Code);
        var worker = _state.Legs(flight.Code).Single(l => l.Name == leg.Name).Worker.ShouldNotBeNull();
        File.WriteAllText(Path.Combine(flight.Worktree, "note-fix.txt"), "fixed\n");
        Git(flight.Worktree, "add", ".");
        Git(flight.Worktree, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "make the note");
        for (var step = 1; step <= _state.Legs(flight.Code).Single(l => l.Name == leg.Name).Checklist.Length; step++)
        {
            (await Run(Verbs.Check, Verbs.LegTarget(flight.Code, leg.Name), worker, step.ToString())).Ok.ShouldBeTrue();
        }
        return (flight, _state.Legs(flight.Code).Single(l => l.Name == leg.Name), worker);
    }

    [Fact]
    public async Task TheLegsItemsAndDoneWhenNameEachNoteByItsPointId()
    {
        var (_, leg, _) = await NotesLegFlying("1");

        leg.Checklist.ShouldContain(i => i.Text.StartsWith("R1.1: rename `x` to `count`", StringComparison.Ordinal));
        leg.DoneWhen.ShouldContain("R1.1: rename `x` to `count`");
        leg.DoneWhen.ShouldContain("## Earlier points");
        leg.DoneWhen.ShouldContain("| R1.1 | addressed | file:line |");
        leg.DoneWhen.ShouldContain("deferred");
    }

    [Fact]
    public async Task AFinishDoneWithoutTheRowsIsRefusedNamingTheNoteAndOneWithThemIsDone()
    {
        var (flight, leg, worker) = await NotesLegFlying("2");

        var refused = await Run(Verbs.FinishLeg, Verbs.LegTarget(flight.Code, leg.Name), worker, "done", "made the note");
        refused.Error.ShouldNotBeNull().ShouldContain("R1.1");
        refused.Error.ShouldContain("## Earlier points");
        _state.Legs(flight.Code).Single(l => l.Name == leg.Name).State.ShouldBe(LegState.Flying);

        (await Run(Verbs.FinishLeg, Verbs.LegTarget(flight.Code, leg.Name), worker, "done", Rows)).Error.ShouldBeNull();
        _state.Legs(flight.Code).Single(l => l.Name == leg.Name).State.ShouldBe(LegState.Done);
    }

    [Fact]
    public async Task ADoneLegWhoseReportAnswersItsNotesPlansNoSecondLegPastTheHoldBound()
    {
        var (flight, leg, worker) = await NotesLegFlying("3");
        var gate = new TaskCompletionSource();
        _workers.Hold = gate.Task;
        (await Run(Verbs.FinishLeg, Verbs.LegTarget(flight.Code, leg.Name), worker, "done", Rows)).Error.ShouldBeNull();

        var since = F(flight.Code).Holding?.Since ?? DateTimeOffset.UtcNow;
        var clock = new ManualTime(since);
        var checks = new PrChecks(_state, _github, clock, _flights, _legs) { WatchtowerLive = () => true };
        clock.Advance(TimeSpan.FromMinutes(31));
        await checks.LookAsync(Ct);
        await _legs.SettleNodeHoldAsync(flight.Code, since, Ct);

        _state.Legs(flight.Code).ShouldNotContain(l => l.Name == $"{LegCommander.ReviewNotesLeg}-2");
        gate.SetResult();
    }

    private static string RowsOf(string row) => "## Earlier points\n| Point | Answer | Where or why |\n|---|---|---|\n" + row + "\n";

    [Theory]
    [InlineData("4", "| R1.1 | deferred: another repo | SharpAstro/DIR.Lib: the change belongs there |")]
    [InlineData("5", "| R1.1 | deferred: owner decision | only the owner can pick the name |")]
    public async Task AFinishDoneWhoseOnlyRowIsADeferralIsDoneAndPlansNoSecondLeg(string issue, string row)
    {
        var (flight, leg, worker) = await NotesLegFlying(issue);
        var gate = new TaskCompletionSource();
        _workers.Hold = gate.Task;

        (await Run(Verbs.FinishLeg, Verbs.LegTarget(flight.Code, leg.Name), worker, "done", RowsOf(row))).Error.ShouldBeNull();
        _state.Legs(flight.Code).Single(l => l.Name == leg.Name).State.ShouldBe(LegState.Done);

        var since = F(flight.Code).Holding?.Since ?? DateTimeOffset.UtcNow;
        await _legs.SettleNodeHoldAsync(flight.Code, since, Ct);
        _state.Legs(flight.Code).ShouldNotContain(l => l.Name == $"{LegCommander.ReviewNotesLeg}-2");
        gate.SetResult();
    }

    [Fact]
    public async Task ANoteTheLegDeferredToAnotherRepoAndALaterRoundPassedAddressedMergesWithNoIssueAndNoRefusal()
    {
        var (flight, leg, worker) = await NotesLegFlying("7");
        (await Run(Verbs.FinishLeg, Verbs.LegTarget(flight.Code, leg.Name), worker, "done",
            RowsOf("| R1.1 | deferred: another repo | SharpAstro/Jpeg2000: the predicate is not public |"))).Error.ShouldBeNull();

        // A second round passes answering the note addressed: the later word ends the leg's deferral.
        (await Run(Verbs.Review, Verbs.FlightTarget(flight.Code), Reviewer(flight.Code), "pass", Rows)).Error.ShouldBeNull();
        _github.Pr = _github.Pr.ShouldNotBeNull() with { Head = F(flight.Code).Review.ShouldNotBeNull().ReviewedHead.ShouldNotBeNull() };
        var merged = await Run(Verbs.Merge, Verbs.FlightTarget(flight.Code), "controller", _github.PrOrThrow.Head);

        merged.Error.ShouldBeNull();
        _github.IssuesCreated.ShouldBeEmpty();
        _github.Merged.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task AFinishDoneDeferringToARepoNotClonedIsRefusedNamingItAndOneNamingAClonedRepoIsDone()
    {
        var (flight, leg, worker) = await NotesLegFlying("8");
        _github.UnclonedRepos.Add("Jpeg2000");

        var refused = await Run(Verbs.FinishLeg, Verbs.LegTarget(flight.Code, leg.Name), worker, "done",
            RowsOf("| R1.1 | deferred: another repo | SharpAstro/Jpeg2000: the predicate is not public |"));
        refused.Error.ShouldNotBeNull().ShouldContain("R1.1");
        refused.Error.ShouldContain("SharpAstro/Jpeg2000");
        refused.Error.ShouldContain("not cloned");
        refused.Error.ShouldContain("pilot follow-up <owner/name> --point R1.1 --issue <n>");
        _state.Legs(flight.Code).Single(l => l.Name == leg.Name).State.ShouldBe(LegState.Flying);

        (await Run(Verbs.FinishLeg, Verbs.LegTarget(flight.Code, leg.Name), worker, "done",
            RowsOf("| R1.1 | deferred: another repo | SharpAstro/Codecs: the predicate is not public |"))).Error.ShouldBeNull();
        _state.Legs(flight.Code).Single(l => l.Name == leg.Name).State.ShouldBe(LegState.Done);
    }

    [Fact]
    public async Task AFinishDoneDeferringToNoRepoIsRefusedAsNamingNone()
    {
        var (flight, leg, worker) = await NotesLegFlying("9");

        var refused = await Run(Verbs.FinishLeg, Verbs.LegTarget(flight.Code, leg.Name), worker, "done", RowsOf("| R1.1 | deferred: another repo | it belongs elsewhere |"));

        refused.Error.ShouldNotBeNull().ShouldContain("R1.1 is deferred to another repo but names none");
        _state.Legs(flight.Code).Single(l => l.Name == leg.Name).State.ShouldBe(LegState.Flying);
    }

    [Fact]
    public async Task AFinishDoneDeferringToANotClonedRepoTheFlightRecordedForThePointIsDone()
    {
        var (flight, leg, worker) = await NotesLegFlying("10");
        _github.UnclonedRepos.Add("Jpeg2000");
        _state.PutFlight(F(flight.Code) with { RepoFollowUps = [new CrossRepoFollowUp { Repo = "SharpAstro/Jpeg2000", Issue = 12, Title = "t", Point = "R1.1" }] });

        (await Run(Verbs.FinishLeg, Verbs.LegTarget(flight.Code, leg.Name), worker, "done",
            RowsOf("| R1.1 | deferred: another repo | SharpAstro/Jpeg2000: the predicate is not public |"))).Error.ShouldBeNull();
        _state.Legs(flight.Code).Single(l => l.Name == leg.Name).State.ShouldBe(LegState.Done);
    }

    [Fact]
    public async Task TheDeferredRowsTheNodeWritesAreEndsTheParserReads()
    {
        var (flight, leg, worker) = await NotesLegFlying("6");
        var refused = await Run(Verbs.FinishLeg, Verbs.LegTarget(flight.Code, leg.Name), worker, "done", "made the note");
        var round = new ReviewRound { Round = 1, Verdict = ReviewState.Passed, Findings = Notes };

        foreach (var text in new[] { leg.DoneWhen, refused.Error.ShouldNotBeNull() })
        {
            var rows = System.Text.RegularExpressions.Regex.Matches(text, @"`(\| R1\.1 \| deferred[^`]*)`").Select(m => m.Groups[1].Value).ToList();
            rows.Count.ShouldBe(2, text);
            foreach (var row in rows)
            {
                // The placeholders ("why", "owner/name: why") are filled as a worker would.
                var filled = row.Replace("owner/name: why", "SharpAstro/DIR.Lib: why it waits").Replace("| why |", "| why it waits |");
                ReviewPoints.ParseAnswers(RowsOf(filled)).Single().Reason.ShouldNotBeNull(row);
                ReviewFollowUp.UnmadeNotes([round], [RowsOf(filled)]).ShouldBeEmpty(row);
            }
        }
    }
}
