using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A review asked for at a new head is the one that runs, never dropped behind a wait pinned to the older head (pilot #2072, #2298): a fixer the node
/// starts by itself at a moved head starts the review of that head instead, and a waiting review is never replaced by a fixer.
/// </summary>
public sealed class WaitingFixerMovedHeadTests : PrFixTestsBase
{
    private const string Pr7 = "acme/widget#7";

    private int Reviewers => _workers.Started.Count(s => s.Name.Contains("-review-"));

    private void Busy(SessionState state = SessionState.Working) => _state.PutSession(AdmissionHeld.Opus("du1-other-worker", state));

    /// <summary>A changes verdict whose fixer waits for the one Opus slot, and the head pushed past it.</summary>
    private async Task<string> FixerWaitsAndTheHeadMoves()
    {
        _reviews.Models = AdmissionHeld.CapOfOne();
        (await Run(Verbs.ReviewPr, Pr7, "controller")).Error.ShouldBeNull();
        Busy();
        (await Run(Verbs.PrVerdict, Pr7, Row.Reviewer, "changes", "A defect.", "README.md:1 wrong")).Error.ShouldBeNull();
        Fixers.ShouldBeEmpty();
        _state.Cards().ShouldContain(c => c.Kind == PrReviews.WaitingKind && c.Title.Contains("the fixer waits"));
        return SomeoneElsePushes("more");
    }

    private void ShouldHaveReviewedOnce(string head)
    {
        Reviewers.ShouldBe(2);
        (Row.Head, Row.State).ShouldBe((head, PrReviewState.Reviewing));
        Fixers.ShouldBeEmpty();
        _state.Cards().ShouldNotContain(c => c.Kind == PrReviews.FixFailedKind);
        _state.Cards().ShouldNotContain(c => c.Kind == PrReviews.WaitingKind && c.Title.Contains("did not start"));
    }

    [Fact]
    public async Task AFreedSlotStartsTheReviewOfTheNewHeadInPlaceOfTheWaitingFixer()
    {
        var head = await FixerWaitsAndTheHeadMoves();

        Busy(SessionState.Ended);
        await _reviews.SweepAsync(Ct);
        await _reviews.SweepAsync(Ct);

        ShouldHaveReviewedOnce(head);
    }

    [Fact]
    public async Task AReviewAskedForWhileTheFixerWaitsTakesItsPlaceAndSaysSo()
    {
        var head = await FixerWaitsAndTheHeadMoves();

        var asked = await Run(Verbs.ReviewPr, Pr7, "controller");
        asked.Error.ShouldBeNull();
        _state.Cards().ShouldContain(c => c.Kind == PrReviews.WaitingKind && c.Title.Contains("the review waits"));
        Busy(SessionState.Ended);
        await _reviews.SweepAsync(Ct);

        ShouldHaveReviewedOnce(head);
    }

    [Fact]
    public async Task AFixerAskedForLaterDoesNotReplaceTheWaitingReview()
    {
        var head = await FixerWaitsAndTheHeadMoves();
        (await Run(Verbs.ReviewPr, Pr7, "controller")).Error.ShouldBeNull();

        (await Run(Verbs.FixPr, Pr7, "controller")).Error.ShouldBeNull();
        Busy(SessionState.Ended);
        await _reviews.SweepAsync(Ct);

        ShouldHaveReviewedOnce(head);
    }

    [Fact]
    public async Task APushWhileTheReviewReadsEndsInOneReviewOfTheNewHeadAndNoCard()
    {
        (await Run(Verbs.ReviewPr, Pr7, "controller")).Error.ShouldBeNull();
        var head = SomeoneElsePushes("while it reads");

        (await Run(Verbs.PrVerdict, Pr7, Row.Reviewer, "changes", "A defect.", "README.md:1 wrong")).Error.ShouldBeNull();
        await _reviews.SweepAsync(Ct);

        ShouldHaveReviewedOnce(head);
    }

    [Fact]
    public async Task AReviewOfTheNewHeadThatCannotStartIsTriedAgainByALaterSweep()
    {
        (await Run(Verbs.ReviewPr, Pr7, "controller")).Error.ShouldBeNull();
        var head = SomeoneElsePushes("while it reads");
        var reviewer = Row.Reviewer;
        _workers.Fail = new FlightException("claude refused to start");
        (await Run(Verbs.PrVerdict, Pr7, reviewer, "changes", "A defect.", "README.md:1 wrong")).Error.ShouldBeNull();
        _workers.Fail = null;
        var before = Reviewers;

        await _reviews.SweepAsync(Ct);

        Reviewers.ShouldBe(before + 1);
        (Row.Head, Row.State).ShouldBe((head, PrReviewState.Reviewing));
        _state.Cards().ShouldNotContain(c => c.Kind == PrReviews.FixFailedKind);
    }

    [Fact]
    public async Task ACardAboutAWaitingFixerThatDidNotStartNamesTheFixer()
    {
        await FixerWaitsAndTheHeadMoves();
        _github.Prs[Pr7] = _github.Prs[Pr7] with { Fork = true };

        Busy(SessionState.Ended);
        await _reviews.SweepAsync(Ct);

        var card = _state.Cards(openOnly: true).Single(c => c.Kind == PrReviews.WaitingKind && c.Bin == CardBin.ForYou);
        card.Title.ShouldContain("the fixer that waited did not start");
        card.Choices.ShouldHaveSingleItem().Verb.ShouldBe(Verbs.FixPr);
    }
}
