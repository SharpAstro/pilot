using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A PR review's design question that no single option reaches the criteria for gets one fresh second read before it rings (pilot #1855): the
/// first review holds it, the sweep starts a reviewer briefed to settle it once the first has ended, and the question rings only if it is still
/// open after that read. The second read is not a fix round.
/// </summary>
/// <remarks>Slow: a decided question starts a fixer in a real clone and worktree.</remarks>
[Trait("Category", "Slow")]
public sealed class DesignSecondReadTests : PrFixTestsBase
{
    private const string Pr7 = "acme/widget#7";

    private const string Defect = "README.md:2 the greeting is misspelt";

    private CardRow? OpenDesign() => _state.Cards(openOnly: true).FirstOrDefault(c => c.Kind == PrReviews.DesignKind);

    private WorkerStart[] Reviewers => [.. _workers.Started.Where(s => !s.Name.Contains("-fix-"))];

    [Fact]
    public async Task AFirstReviewWhoseQuestionNoOptionReachesRingsNothingAndStartsNoFixer()
    {
        var row = await FirstRead(Pr7, "changes", DecidableDesign.NoneReaches);

        row.DesignReads.ShouldBe(1);
        OpenDesign().ShouldBeNull();
        _state.Cards().ShouldNotContain(c => c.Kind == PrReviews.DesignKind || c.Kind == PrReviews.NoFixerKind);
        Fixers.ShouldBeEmpty();
        _state.Decisions(kind: DecisionKinds.Design).ShouldBeEmpty();
        _github.IssueComments.ShouldBeEmpty();
    }

    [Fact]
    public async Task TheSweepStartsASecondReviewerOnceTheFirstHasEndedWithABriefNamingTheQuestionItsOptionsAndWhatEachMisses()
    {
        await FirstRead(Pr7, "changes", DecidableDesign.NoneReaches);
        var before = Reviewers.Length;

        await _reviews.SweepAsync(Ct);

        Row.DesignReads.ShouldBe(2);
        Row.State.ShouldBe(PrReviewState.Reviewing);
        Reviewers.Length.ShouldBe(before + 1);
        var brief = Reviewers[^1].Brief;
        brief.ShouldContain("second read");
        brief.ShouldContain("should this be a service at all?");
        brief.ShouldContain("Make it a service");
        brief.ShouldContain("Keep a library");
        brief.ShouldContain("the AC that no new process is added");
        brief.ShouldContain("the sentence of the README that says it runs as a service");
        // The sweep that follows starts no third read.
        await _reviews.SweepAsync(Ct);
        Reviewers.Length.ShouldBe(before + 1);
    }

    [Fact]
    public async Task ASecondReadWithOneReachingOptionDecidesItAsTheNodeWithNoRing()
    {
        await FirstRead(Pr7, "changes", DecidableDesign.NoneReaches);

        await SecondRead(Pr7, "changes", DecidableDesign.OneReaches);

        _state.Cards().ShouldNotContain(c => c.Kind == PrReviews.DesignKind);
        Row.DesignAnswer.ShouldBe(DecidableDesign.Answer);
        Fixers.ShouldHaveSingleItem().Brief.ShouldContain(DecidableDesign.Answer);
        var decision = _state.Decisions(kind: DecisionKinds.Design).ShouldHaveSingleItem();
        decision.ByKind.ShouldBe(DecisionByKinds.Node);
        decision.Choice.ShouldBe(DecidableDesign.Answer);
        _github.IssueComments.ShouldHaveSingleItem().Body.ShouldContain("Design decision recorded by the pilot node");
    }

    [Fact]
    public async Task ASecondReadThatNoLongerAsksTheQuestionRingsNothingAndItsVerdictGoesOnAsAnyOther()
    {
        await FirstRead(Pr7, "changes", DecidableDesign.NoneReaches);

        await SecondRead(Pr7, "changes", Defect);

        OpenDesign().ShouldBeNull();
        _state.Cards().ShouldNotContain(c => c.Kind == PrReviews.DesignKind);
        _state.Decisions(kind: DecisionKinds.Design).ShouldBeEmpty();
        Fixers.ShouldHaveSingleItem().Brief.ShouldContain("the greeting is misspelt");
    }

    [Fact]
    public async Task ASecondReadThatLeavesTheQuestionOpenRingsOneDesignCardAndStartsNoFixer()
    {
        await FirstRead(Pr7, "changes", DecidableDesign.NoneReaches);

        await SecondRead(Pr7, "changes", DecidableDesign.NoneReaches);

        var card = _state.Cards().Where(c => c.Kind == PrReviews.DesignKind).ShouldHaveSingleItem();
        card.Bin.ShouldBe(CardBin.Ring);
        card.Detail.ShouldNotBeNull().ShouldContain("It rings because no option reaches the criteria.");
        Fixers.ShouldBeEmpty();
        _state.Decisions(kind: DecisionKinds.Design).ShouldBeEmpty();
        // A sweep after the ring starts no further read and rings no second card.
        await _reviews.SweepAsync(Ct);
        _state.Cards().Count(c => c.Kind == PrReviews.DesignKind).ShouldBe(1);
        Row.DesignReads.ShouldBe(2);
    }

    [Fact]
    public async Task AQuestionTheFirstReviewSettlesByItselfGetsNoSecondRead()
    {
        var row = await FirstRead(Pr7, "changes", DecidableDesign.OneReaches);
        var before = Reviewers.Length;

        await _reviews.SweepAsync(Ct);

        row.DesignReads.ShouldBeNull();
        Row.DesignReads.ShouldBeNull();
        Reviewers.Length.ShouldBe(before);
        Row.DesignAnswer.ShouldBe(DecidableDesign.Answer);
        Fixers.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task AnUntrackedRepoRingsAsBeforeWithNoSecondRead()
    {
        var row = await FirstRead("acme/gadget#9", "changes", DecidableDesign.NoneReaches);
        var before = Reviewers.Length;

        await _reviews.SweepAsync(Ct);

        row.DesignReads.ShouldBeNull();
        Reviewers.Length.ShouldBe(before);
        Fixers.ShouldBeEmpty();
        _state.Cards(openOnly: true).ShouldContain(c => c.Kind == PrReviews.NoFixerKind);
    }

    [Fact]
    public async Task ASecondReadIsNotAFixRoundSoFixRoundAndRoundsAllowedAreUnchangedByIt()
    {
        var first = await FirstRead(Pr7, "changes", DecidableDesign.NoneReaches);
        var rounds = (first.FixRound, first.FixRoundsAllowed);

        await _reviews.SweepAsync(Ct);
        (Row.FixRound, Row.FixRoundsAllowed).ShouldBe(rounds);

        await SecondRead(Pr7, "changes", DecidableDesign.NoneReaches);
        (Row.FixRound, Row.FixRoundsAllowed).ShouldBe(rounds);
    }

    [Fact]
    public async Task TheSecondReadsAnswerTableLeavesOutTheFirstReadsDesignQuestionButKeepsItsDefect()
    {
        await FirstRead(Pr7, "changes", Defect, DecidableDesign.NoneReaches);
        await _reviews.SweepAsync(Ct);

        var brief = Reviewers[^1].Brief;
        brief.ShouldContain("R1.1");
        brief.ShouldNotContain("R1.2");

        // The verdict answers only the defect: the question it settles is not an unanswered point.
        var row = Row;
        AnswersOf(row).ShouldContain("R1.1");
        AnswersOf(row).ShouldNotContain("R1.2");
        await GiveVerdict(row, Pr7, "changes", [DecidableDesign.OneReaches]);
        Row.DesignAnswer.ShouldBe(DecidableDesign.Answer);
    }

    [Fact]
    public async Task TheFixerIsToldAnEarlierPointTheSecondReadAnsweredNotAddressedWithItsText()
    {
        await FirstRead(Pr7, "changes", Defect, DecidableDesign.NoneReaches);
        await _reviews.SweepAsync(Ct);
        var row = Row;
        var table = "## Earlier points\n| Point | Answer | Where or reason |\n|---|---|---|\n| R1.1 | not addressed | the typo is still in README.md |\n\n";

        await GiveVerdict(row, Pr7, "changes", [DecidableDesign.OneReaches], table);

        var brief = Fixers.ShouldHaveSingleItem().Brief;
        brief.ShouldContain("the greeting is misspelt");
        brief.ShouldContain("the typo is still in README.md");
        brief.ShouldContain(DecidableDesign.Answer);
    }

    [Fact]
    public async Task ReviewingAgainWhileTheSecondReadRunsKeepsItASecondRead()
    {
        await FirstRead(Pr7, "changes", DecidableDesign.NoneReaches);
        await _reviews.SweepAsync(Ct);
        Row.DesignReads.ShouldBe(2);

        // Whether the node refuses a second start or restarts the read, it is still the second read and not a first.
        await Run(Verbs.ReviewPr, Pr7, "controller");

        Row.DesignReads.ShouldBe(2);
        OpenDesign().ShouldBeNull();
    }
}
