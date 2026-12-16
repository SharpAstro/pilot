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

        Fixers.ShouldBeEmpty("the fixer waits for green checks");
        Labels.ShouldBe([PilotMarks.Fixing]);
        _github.Statuses.Last().State.ShouldBe("success", "the status keeps the verdict");

        _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Passing, 1, 1);
        await _reviews.SweepAsync(Ct);

        Fixers.ShouldHaveSingleItem();
        Labels.ShouldBe([PilotMarks.Fixing]);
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
        await ApproveAsync(NotBlocking, ChoiceStatus.Pending);
        Labels.ShouldBe([PilotMarks.Fixing]);
        _state.PutPrReview(Row with { FixRound = PrReviews.MaxFixRounds });
        _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Passing, 1, 1);

        await _reviews.SweepAsync(Ct);

        Fixers.ShouldBeEmpty();
        _github.IssueComments.ShouldHaveSingleItem().Body.ShouldContain("fix rounds are spent");
        Labels.ShouldBe([PilotMarks.Passed]);
        _github.Merged.ShouldHaveSingleItem().Number.ShouldBe(7);
    }
}
