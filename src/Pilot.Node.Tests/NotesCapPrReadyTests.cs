using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// Pilot #1400, the variants after the pass: a flight at the review-notes cap rings the cap card and no PR-ready card; the repeat detector
/// sees one PR-ready card per flight across rounds; a PR-ready card still open on a holding flight is closed by the node, never retitled
/// "ready to merge", and the release raises the one ready card.
/// </summary>
public sealed class NotesCapPrReadyTests : ReviewTestsBase
{
    private const string Notes = "Checked.\n\n## Not blocking\n- rename `x` to `count`";
    private const string Made = "## Earlier points\n| Point | Answer | Where or why |\n|---|---|---|\n| R1.1 | addressed | fix.txt:1 |\n";

    private PrChecks Checks() => new(_state, _github, TimeProvider.System, _flights, _legs);

    private List<CardRow> PrReadyCards(string code) =>
        [.. _state.Cards(openOnly: false).Where(c => c.Kind == LegCommander.PrReady && c.Subject == Verbs.FlightTarget(code))];

    private async Task<FlightRow> OpenedPr(string issue)
    {
        NodeAdvances();
        _github.Checks = ChoiceStatus.Passing;
        var flight = await NewFlight(issue, "parser");
        await Fly(flight, "parser");
        (await Run(Verbs.OpenPr, Verbs.FlightTarget(flight.Code), "controller")).Error.ShouldBeNull();
        return flight;
    }

    /// <summary>
    /// A review-notes leg's finish done is refused while a note has no row (#1408), so a leg that ends with a note unmade cannot come
    /// from the verb any more: assert the refusal, then end the leg as it stood, with the report it gave.
    /// </summary>
    private async Task FinishLeavingTheNoteUnmade(FlightRow flight, string leg, string worker)
    {
        (await Run(Verbs.FinishLeg, Verbs.LegTarget(flight.Code, leg), worker, "done", "looked, nothing changed")).Error.ShouldNotBeNull().ShouldContain("without an end");
        _state.PutLeg(_state.Legs(flight.Code).Single(l => l.Name == leg) with { State = LegState.Done, FinishedAt = DateTimeOffset.UtcNow, Report = "looked, nothing changed" });
    }

    private async Task<string> StartedNotesLeg(FlightRow flight, string leg)
    {
        (await Run(Verbs.StartLeg, Verbs.LegTarget(flight.Code, leg), "controller", "anyway")).Error.ShouldBeNull();
        var worker = _state.Legs(flight.Code).Single(l => l.Name == leg).Worker.ShouldNotBeNull();
        foreach (var step in new[] { "1", "2" })
        {
            (await Run(Verbs.Check, Verbs.LegTarget(flight.Code, leg), worker, step)).Ok.ShouldBeTrue();
        }
        return worker;
    }

    [Fact]
    public async Task AFlightAtTheCapRingsTheCapCardAndRaisesNoPrReadyCardEvenWhenGitHubShowsTheMergeable()
    {
        var flight = await OpenedPr("1");
        for (var i = 1; i <= LegCommander.MaxReviewNotesLegs; i++)
        {
            var name = i == 1 ? LegCommander.ReviewNotesLeg : $"{LegCommander.ReviewNotesLeg}-{i}";
            _state.PutLeg(new LegRow { Flight = flight.Code, Name = name, Goal = "make the notes", DoneWhen = "made", Order = 10 + i, State = LegState.Done });
        }

        (await Run(Verbs.Review, Verbs.FlightTarget(flight.Code), Reviewer(flight.Code), "pass", Notes)).Error.ShouldBeNull();
        _github.Pr = _github.Pr.ShouldNotBeNull() with { Head = F(flight.Code).Review.ShouldNotBeNull().ReviewedHead.ShouldNotBeNull() };
        _github.Merge = GhAnswers.MergeState(MergeKinds.Ready);
        await Checks().LookAsync(Ct);

        PrReadyCards(flight.Code).ShouldBeEmpty();
        var subject = Verbs.FlightTarget(flight.Code);
        Open().Where(c => c.Subject == subject && c.Bin is CardBin.ForYou or CardBin.Ring).ShouldHaveSingleItem().Kind.ShouldBe(LegCommander.ReviewNotesCapKind);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task APassWithNotesAnUnmadeLegAndEveryNoteThenMadeRaisesOnePrReadyCardTheDetectorSeesNoRepeat()
    {
        var flight = await OpenedPr("2");
        (await Run(Verbs.Review, Verbs.FlightTarget(flight.Code), Reviewer(flight.Code), "pass", Notes)).Error.ShouldBeNull();
        _github.Pr = _github.Pr.ShouldNotBeNull() with { Head = F(flight.Code).Review.ShouldNotBeNull().ReviewedHead.ShouldNotBeNull() };
        var worker = await StartedNotesLeg(flight, LegCommander.ReviewNotesLeg);
        await FinishLeavingTheNoteUnmade(flight, LegCommander.ReviewNotesLeg, worker);
        await Checks().LookAsync(Ct);
        var second = $"{LegCommander.ReviewNotesLeg}-2";
        _state.Legs(flight.Code).ShouldContain(l => l.Name == second);
        PrReadyCards(flight.Code).ShouldBeEmpty();

        var worker2 = await StartedNotesLeg(flight, second);
        var head = Git(flight.Worktree, "rev-parse", "HEAD").Trim();
        _state.PutFlight(F(flight.Code) with { Review = F(flight.Code).Review.ShouldNotBeNull() with { ReviewedHead = head } });
        _github.Pr = _github.Pr.ShouldNotBeNull() with { Head = head };
        (await Run(Verbs.FinishLeg, Verbs.LegTarget(flight.Code, second), worker2, "done", Made)).Error.ShouldBeNull();
        await Checks().LookAsync(Ct);

        F(flight.Code).Holding.ShouldBeNull();
        // The detector cannot prove this on its own: RepeatDetector.RecurringKinds holds the whole pr-ready kind (#1386, #1411), so it answers empty
        // whatever the count. What it would pair if the exemption went is the cards of a kind and subject raised in the window, so that
        // count is asserted here: the one card of the whole run, counting the closed ones.
        PrReadyCards(flight.Code).ShouldHaveSingleItem().Title.ShouldContain("ready to merge");
        new RepeatDetector(_state, new FailureLedger(), TimeProvider.System).Look().ShouldBeEmpty();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AHoldingPrReadyCardLeftOpenIsClosedByTheNodeNeverRetitledAndTheReleaseRaisesOneReadyCard()
    {
        var flight = await OpenedPr("3");
        (await Run(Verbs.Review, Verbs.FlightTarget(flight.Code), Reviewer(flight.Code), "pass", Notes)).Error.ShouldBeNull();
        var reviewed = F(flight.Code).Review.ShouldNotBeNull().ReviewedHead.ShouldNotBeNull();
        _github.Pr = _github.Pr.ShouldNotBeNull() with { Head = reviewed };
        var subject = Verbs.FlightTarget(flight.Code);
        // A card an earlier release raised, still in the store after the update.
        _state.RaiseCard(CardBin.ForYou, LegCommander.PrReady, subject, $"{flight.Code} is holding for its review notes", "Holding.",
            [new CardChoice { Label = "Merge", Verb = Verbs.Merge, Target = subject, Args = [reviewed, "squash"] }]);
        _github.Merge = GhAnswers.MergeState(MergeKinds.Ready);

        await Checks().LookAsync(Ct);

        PrReadyCards(flight.Code).ShouldAllBe(c => c.ClosedAt != null && c.Outcome != null && !c.Title.Contains("ready to merge"));
        Open().ShouldNotContain(c => c.Subject == subject && c.Kind == LegCommander.PrReady);

        var worker = await StartedNotesLeg(flight, LegCommander.ReviewNotesLeg);
        var head = Git(flight.Worktree, "rev-parse", "HEAD").Trim();
        _state.PutFlight(F(flight.Code) with { Review = F(flight.Code).Review.ShouldNotBeNull() with { ReviewedHead = head } });
        _github.Pr = _github.Pr.ShouldNotBeNull() with { Head = head };
        (await Run(Verbs.FinishLeg, Verbs.LegTarget(flight.Code, LegCommander.ReviewNotesLeg), worker, "done", Made)).Error.ShouldBeNull();
        await Checks().LookAsync(Ct);

        F(flight.Code).Holding.ShouldBeNull();
        PrReadyCards(flight.Code).Where(c => c.Title.Contains("ready to merge")).ShouldHaveSingleItem();
        _github.Merged.ShouldHaveSingleItem().Head.ShouldBe(head);
    }
}
