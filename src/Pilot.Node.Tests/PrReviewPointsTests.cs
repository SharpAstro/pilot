using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A PR no flight owns gets the same list and table as a flight, but no follow-up issue (pilot #1107): its reviews keep their earlier rounds, a
/// re-review after a fixer's push answers each point, and what is left is made by a fixer before the node queues the PR (a comment when none can), never filed as an issue.
/// In-memory node, fake reviewer and fake GitHub.
/// </summary>
public sealed class PrReviewPointsTests : PrReviewTestsBase
{
    private const string Pr7 = "pr/acme/widget#7";

    /// <summary>The first review: changes, with two findings on a line, so R1.1 and R1.2 are its points; then a second review started.</summary>
    private async Task<string> ReReview()
    {
        _github.Login = "ada";
        (await Run(Verbs.ReviewPr, Pr7, "controller")).Error.ShouldBeNull();
        (await Run(Verbs.PrVerdict, Pr7, Row("acme/widget", 7).Reviewer, "changes", "Two defects.",
            "README.md:1 says hello to no one", "README.md:1 the greeting is never tested")).Error.ShouldBeNull();
        (await Run(Verbs.ReviewPr, Pr7, "controller")).Error.ShouldBeNull();
        return Row("acme/widget", 7).Reviewer;
    }

    private const string Table =
        "Checked.\n\n## Earlier points\n| Point | Answer | Where or reason |\n|---|---|---|\n";

    [Fact]
    public async Task AFreshReviewKeepsTheEarlierRoundsAndItsBriefListsEveryPointWithTheThreeAnswers()
    {
        await ReReview();

        var row = Row("acme/widget", 7);
        var round = row.Rounds.ShouldNotBeNull().ShouldHaveSingleItem();
        (round.Round, round.Verdict, round.Head).ShouldBe((1, ReviewState.Changes, _widgetHead));
        var brief = _workers.Started.Last().Brief;
        brief.ShouldContain("R1.1 (blocking): README.md:1 says hello to no one");
        brief.ShouldContain("R1.2 (blocking): README.md:1 the greeting is never tested");
        brief.ShouldContain("`addressed`");
        brief.ShouldContain("`deferred: owner decision`");
        brief.ShouldContain("`not work: <why>`");
        brief.ShouldContain("`node's own`");
        brief.ShouldContain("`not addressed`");
        brief.ShouldContain(ReviewPoints.MustBlockMarker);
        // A first review has no list to answer.
        _workers.Started.First().Brief.ShouldNotContain("Earlier points");
    }

    [Fact]
    public async Task AVerdictThatLeavesAPointUnmentionedOrStillOpenWithNoReasonIsRefusedNamingThePoints()
    {
        var reviewer = await ReReview();

        var missing = (await Run(Verbs.PrVerdict, Pr7, reviewer, "approve", Table + "| R1.1 | addressed | README.md:1 |")).Error.ShouldNotBeNull();
        missing.ShouldContain("R1.2 is not mentioned");
        missing.ShouldNotContain("R1.1");

        var open = (await Run(Verbs.PrVerdict, Pr7, reviewer, "approve", Table + "| R1.1 | addressed | README.md:1 |\n| R1.2 | still open | |")).Error.ShouldNotBeNull();
        open.ShouldContain("R1.2 is answered 'still open' with no reason");

        // Refused before anything was recorded: the review is still on, with one round.
        var row = Row("acme/widget", 7);
        row.State.ShouldBe(PrReviewState.Reviewing);
        row.Rounds.ShouldNotBeNull().Length.ShouldBe(1);
    }

    [Fact]
    public async Task ANotAddressedPointKeepsTheVerdictAtChanges()
    {
        var reviewer = await ReReview();
        var table = Table + "| R1.1 | addressed | README.md:1 |\n| R1.2 | not addressed | |";

        (await Run(Verbs.PrVerdict, Pr7, reviewer, "approve", table)).Error.ShouldNotBeNull().ShouldContain("keeps the review at changes");
        (await Run(Verbs.PrVerdict, Pr7, reviewer, "comment", table)).Error.ShouldNotBeNull().ShouldContain("keeps the review at changes");
        (await Run(Verbs.PrVerdict, Pr7, reviewer, "changes", table)).Error.ShouldBeNull();

        var row = Row("acme/widget", 7);
        row.Verdict.ShouldBe("changes");
        row.Rounds.ShouldNotBeNull().Length.ShouldBe(2);
        row.Rounds.ShouldNotBeNull()[1].Answers.ShouldNotBeNull().Select(a => (a.Id, a.Answer)).ShouldBe([("R1.1", "addressed"), ("R1.2", "not addressed")]);
    }

    [Fact]
    public async Task APointLeftOnTheOwnersPrAsksForAFixerHoldsTheMergeAndFilesNoIssue()
    {
        // The owner, 2026-11-22 (tianwen#2431): what a passing review left is made on the PR, never filed as a follow-up issue.
        var reviewer = await ReReview();
        _github.Queue = GhAnswers.MergeQueue("idle", _widgetHead);
        _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Passing, 1, 1);
        var table = Table + "| R1.1 | addressed | README.md:1 |\n| R1.2 | deferred: larger than the flight | a test of the greeting needs another harness |\n\n## Not blocking\n- the title could be shorter in README.md:2\n";
        var log = new StringWriter();
        _reviews.Error = log;

        (await Run(Verbs.PrVerdict, Pr7, reviewer, "approve", table)).Error.ShouldBeNull();
        await _reviews.SweepAsync(Ct);

        _github.IssuesCreated.ShouldBeEmpty();
        _github.Merged.ShouldBeEmpty("the merge waits for the points to be made and reviewed");
        // A fixer is asked for on what was left (this fixture has no PR branch to fix on, so the start is refused and tried again later;
        // PrFixTests2 starts one): the left point and the passing round's note, by their keys. The refusal rings a card, once.
        log.ToString().ShouldContain("review left R1.2, N2.1");
        log.ToString().ShouldContain("a later sweep tries again");
        _state.Cards(openOnly: true).Count(c => c.Kind == PrReviews.FixFailedKind).ShouldBe(1);

        // A later sweep neither files nor merges either.
        await _reviews.SweepAsync(Ct);
        _github.IssuesCreated.ShouldBeEmpty();
        _github.Merged.ShouldBeEmpty();
        _state.Cards(openOnly: true).Count(c => c.Kind == PrReviews.FixFailedKind).ShouldBe(1);
    }

    [Fact]
    public async Task ACommentWithOnlyQuestionsStartsNoFixerRingsNoFixFailedCardAndMerges()
    {
        _github.Login = "ada";
        (await Run(Verbs.ReviewPr, Pr7, "controller")).Error.ShouldBeNull();
        _github.Queue = GhAnswers.MergeQueue("idle", _widgetHead);
        _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Passing, 1, 1);
        var log = new StringWriter();
        _reviews.Error = log;

        (await Run(Verbs.PrVerdict, Pr7, Row("acme/widget", 7).Reviewer, "comment", "Fine.",
            "README.md:1 question: is the greeting meant to be empty?", "README.md:2 Question: why no test?")).Error.ShouldBeNull();
        await _reviews.SweepAsync(Ct);

        _state.Cards(openOnly: true).Count(c => c.Kind == PrReviews.FixFailedKind).ShouldBe(0);
        _github.IssuesCreated.ShouldBeEmpty();
        _github.IssueComments.Where(c => c.Number == 7 && c.Body.Contains("review left")).ShouldBeEmpty();
        (Row("acme/widget", 7).FollowUpPoints ?? []).ShouldBeEmpty();
        log.ToString().ShouldNotContain("review left");
        _github.Merged.ShouldHaveSingleItem();
        _github.Labels[7].Keys.Where(k => k.StartsWith(PilotMarks.LabelPrefix, StringComparison.Ordinal)).ShouldBe([PilotMarks.Passed]);
    }

    [Fact]
    public async Task AQuestionAndANitAskForAFixerOnTheNitsKeyOnly()
    {
        _github.Login = "ada";
        (await Run(Verbs.ReviewPr, Pr7, "controller")).Error.ShouldBeNull();
        _github.Queue = GhAnswers.MergeQueue("idle", _widgetHead);
        _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Passing, 1, 1);
        var log = new StringWriter();
        _reviews.Error = log;

        (await Run(Verbs.PrVerdict, Pr7, Row("acme/widget", 7).Reviewer, "comment", "Fine.",
            "README.md:1 question: is the greeting meant to be empty?", "README.md:2 the title could be shorter")).Error.ShouldBeNull();
        await _reviews.SweepAsync(Ct);

        var made = ReviewFollowUp.ToMake(Row("acme/widget", 7)).Select(i => i.Key).ToArray();
        made.Length.ShouldBe(1);
        log.ToString().ShouldContain($"review left {made[0]}");
        log.ToString().ShouldNotContain(", N1.");
        _github.Merged.ShouldBeEmpty("the merge waits for the nit to be made");
    }

    [Fact]
    public async Task PointsLeftPastThePrsFixRoundsGoOnThePrAsOneCommentAndItMerges()
    {
        var reviewer = await ReReview();
        _github.Queue = GhAnswers.MergeQueue("idle", _widgetHead);
        _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Passing, 1, 1);
        var table = Table + "| R1.1 | addressed | README.md:1 |\n| R1.2 | deferred: larger than the flight | out of this PR's scope |";
        (await Run(Verbs.PrVerdict, Pr7, reviewer, "approve", table)).Error.ShouldBeNull();
        var row = Row("acme/widget", 7);
        _state.PutPrReview(row with { FixRound = ReviewConvergence.RunawayRounds, Rounds = PrFixTestsBase.RunawayHeldOver(row.Rounds) });

        await _reviews.SweepAsync(Ct);

        _github.IssuesCreated.ShouldBeEmpty();
        var comment = _github.IssueComments.Single(c => c.Number == 7 && c.Body.Contains("R1.2"));
        comment.Body.ShouldContain("fix loop is held");
        comment.Body.ShouldContain("out of this PR's scope");
        Row("acme/widget", 7).FollowUpPoints.ShouldBe(["R1.2"]);
        _github.Merged.ShouldHaveSingleItem();

        // Once: a later sweep says nothing more.
        await _reviews.SweepAsync(Ct);
        _github.IssueComments.Count(c => c.Number == 7 && c.Body.Contains("R1.2")).ShouldBe(1);
    }

    [Fact]
    public async Task AllPointsAddressedFilesNoIssue()
    {
        var reviewer = await ReReview();
        _github.Queue = GhAnswers.MergeQueue("idle", _widgetHead);
        _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Passing, 1, 1);

        (await Run(Verbs.PrVerdict, Pr7, reviewer, "approve", Table + "| R1.1 | addressed | README.md:1 |\n| R1.2 | addressed | README.md:1 |")).Error.ShouldBeNull();
        await _reviews.SweepAsync(Ct);

        _github.IssuesCreated.ShouldBeEmpty();
        Row("acme/widget", 7).FollowUpIssue.ShouldBeNull();
        _github.Merged.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task PointsLeftOnAnotherAuthorsPrGoOnThePrAsACommentWithNoFixerAndNoIssue()
    {
        var reviewer = await ReReview();
        _github.Login = "controller";
        _github.Queue = GhAnswers.MergeQueue("idle", _widgetHead);
        _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Passing, 1, 1);
        var table = Table + "| R1.1 | deferred: larger than the flight | the greeting is meant that way | \n| R1.2 | addressed | README.md:1 |";
        (await Run(Verbs.PrVerdict, Pr7, reviewer, "approve", table)).Error.ShouldBeNull();
        var started = _workers.Started.Count;

        await _reviews.SweepAsync(Ct);

        _github.IssuesCreated.ShouldBeEmpty();
        Row("acme/widget", 7).Fixer.ShouldBeNull();
        _workers.Started.Count.ShouldBe(started);
        _github.IssueComments.Single(c => c.Number == 7 && c.Body.Contains("R1.1")).Body.ShouldContain("does not fix unasked");
        _github.Merged.ShouldHaveSingleItem();
    }
}
