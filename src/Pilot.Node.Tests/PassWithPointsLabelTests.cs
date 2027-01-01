using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The label of a PR no flight owns whose review passed and left a point (tianwen#2788): it reads <c>pilot: fixing</c> from the verdict on while the node
/// is going to have the point made, so nobody takes it for ready and queues it by hand; and <c>pilot: passed</c> once nothing more is made on it.
/// In-memory git and the fake GitHub: no process starts.
/// </summary>
public sealed class PassWithPointsLabelTests : PrFixTestsBase
{
    private const string NotBlocking = "Fine.\n\n## Not blocking\n- the title could be shorter in README.md:2\n";

    private string[] Labels => [.. _github.Labels[7].Keys.Where(l => l.StartsWith(PilotMarks.LabelPrefix, StringComparison.Ordinal))];

    private async Task ApproveAsync(string report, string checks)
    {
        _github.Summary = GhAnswers.ChecksOf(checks, checks == ChoiceStatus.Pending ? 0 : 1, 1);
        _github.Queue = GhAnswers.MergeQueue("idle", _github.Prs["acme/widget#7"].Head);
        (await Run(Verbs.ReviewPr, "acme/widget#7", "controller")).Error.ShouldBeNull();
        (await Run(Verbs.PrVerdict, "acme/widget#7", Row.Reviewer, "approve", report)).Error.ShouldBeNull();
    }

    [Fact]
    public async Task APassThatLeavesAPointReadsFixingWhileItsChecksStillRunAndOnceItsFixerIsOn()
    {
        await ApproveAsync(NotBlocking, ChoiceStatus.Pending);

        Fixers.ShouldHaveSingleItem("the fixer starts at the verdict, whatever the checks say");
        Labels.ShouldBe([PilotMarks.Fixing]);
        _github.Statuses.Last().State.ShouldBe("success", "the status keeps the verdict");

        _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Passing, 1, 1);
        await _reviews.SweepAsync(Ct);

        Fixers.ShouldHaveSingleItem();
        Labels.ShouldBe([PilotMarks.Fixing]);
        _github.Merged.ShouldBeEmpty("its points are not made yet");
    }

    [Fact]
    public async Task APassThatLeavesNothingReadsPassed()
    {
        await ApproveAsync("Fine.", ChoiceStatus.Pending);

        Labels.ShouldBe([PilotMarks.Passed]);
    }

    [Fact]
    public async Task APassThatLeavesAPointOnAnotherAuthorsPrReadsPassedUntilAPersonHasItFixed()
    {
        _github.Login = "controller";
        await ApproveAsync(NotBlocking, ChoiceStatus.Pending);
        Labels.ShouldBe([PilotMarks.Passed], "the node fixes no other author's PR unasked");

        (await Run(Verbs.FixPr, "acme/widget#7", "controller")).Error.ShouldBeNull();

        Fixers.ShouldHaveSingleItem();
        Labels.ShouldBe([PilotMarks.Fixing]);
    }

    [Fact]
    public async Task OnceItsFixRoundsAreSpentThePointsGoOnThePrAndItReadsPassed()
    {
        _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Pending, 0, 1);
        _github.Queue = GhAnswers.MergeQueue("idle", _github.Prs["acme/widget#7"].Head);
        (await Run(Verbs.ReviewPr, "acme/widget#7", "controller")).Error.ShouldBeNull();
        _state.PutPrReview(Row with { FixRound = ReviewConvergence.RunawayRounds, Rounds = RunawayHeldOver(Row.Rounds) });
        (await Run(Verbs.PrVerdict, "acme/widget#7", Row.Reviewer, "approve", NotBlocking)).Error.ShouldBeNull();
        _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Passing, 1, 1);

        await _reviews.SweepAsync(Ct);

        Fixers.ShouldBeEmpty();
        _github.IssueComments.ShouldHaveSingleItem().Body.ShouldContain("fix loop is held");
        Labels.ShouldBe([PilotMarks.Passed]);
        _github.Merged.ShouldHaveSingleItem().Number.ShouldBe(7);
    }

    /// <summary>
    /// Fails without the <c>RelabelAfterFixerAsync</c> call of the end it names (PrReviews.FixerRounds.cs): the label stays <c>pilot: fixing</c> on a PR with
    /// no fixer and none to come. The checks run again at the last sweep, which stops it short of the follow-up comment: that writes the label too.
    /// </summary>
    [Theory]
    [InlineData(SessionState.Ended)]
    [InlineData(SessionState.Idle)]
    public async Task AFixerThatIsDoneWithoutAPushOnItsLastRoundLeavesThePrReadingPassed(SessionState done)
    {
        await ApproveAsync(NotBlocking, ChoiceStatus.Passing);
        await _reviews.SweepAsync(Ct);
        Fixers.ShouldHaveSingleItem();
        Labels.ShouldBe([PilotMarks.Fixing]);
        _state.PutPrReview(Row with { FixRound = ReviewConvergence.RunawayRounds, Rounds = RunawayHeld() });
        _state.PutSession(FixerSession(done) with { LastResponseAt = DateTimeOffset.UtcNow.AddMinutes(-10) });
        _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Pending, 0, 1);

        await _reviews.SweepAsync(Ct);

        Row.Fixer.ShouldBeNull("the fixer that is done was dealt with");
        Fixers.ShouldHaveSingleItem("no second fixer starts, its rounds are spent");
        _github.IssueComments.ShouldBeEmpty("the sweep stopped at the running checks, so nothing but the fixer's end wrote the label");
        Labels.ShouldBe([PilotMarks.Passed], "no fixer is on it and none comes, so it no longer reads fixing");
    }

    /// <summary>Fails without the <c>TrackedClone</c> term of MakesPointsAsync (PrReviews.Status.cs) and without the untracked-repo branch of the comment's reason (PrReviews.FollowUp.cs).</summary>
    [Fact]
    public async Task APassThatLeavesAPointInARepoTheNodeDoesNotTrackReadsPassedAndTheCommentNamesTheRepo()
    {
        _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Passing, 1, 1);
        _github.Queue = GhAnswers.MergeQueue("idle", _github.Prs["acme/gadget#9"].Head);
        (await Run(Verbs.ReviewPr, "acme/gadget#9", "controller")).Error.ShouldBeNull();
        var reviewer = _reviews.Of(PrRef.Parse("acme/gadget#9").ShouldNotBeNull()).ShouldNotBeNull().Reviewer;
        (await Run(Verbs.PrVerdict, "acme/gadget#9", reviewer, "approve", NotBlocking)).Error.ShouldBeNull();
        await _reviews.SweepAsync(Ct);

        Fixers.ShouldBeEmpty("no clone, so no fixer starts");
        _github.Labels[9].Keys.Where(l => l.StartsWith(PilotMarks.LabelPrefix, StringComparison.Ordinal)).ShouldBe([PilotMarks.Passed]);
        _github.IssueComments.ShouldHaveSingleItem().Body.ShouldContain("acme/gadget is not a repo the node tracks");
    }
}
