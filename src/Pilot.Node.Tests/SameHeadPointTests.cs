using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// Two reviews of one head do not disagree on whether a point blocks (pilot #2072): a not-blocking point stays not blocking until the head moves or the
/// finding says it must block.
/// </summary>
public sealed class SameHeadPointTests : PrReviewTestsBase
{
    private const string Pr7 = "pr/acme/widget#7";

    private const string Table = "Checked.\n\n## Earlier points\n| Point | Answer | Where or reason |\n|---|---|---|\n| R1.1 | not addressed | |";

    /// <summary>A pass with one nit at the widget head, then a second review of the same head; its reviewer.</summary>
    private async Task<string> SecondReviewOfTheHead()
    {
        // Another author's PR: no fixer starts for the nit, so the second review has the PR to itself.
        _github.Login = "controller";
        (await Run(Verbs.ReviewPr, Pr7, "controller")).Error.ShouldBeNull();
        (await Run(Verbs.PrVerdict, Pr7, Row("acme/widget", 7).Reviewer, "approve", "Fine.", "README.md:1 the greeting could be shorter")).Error.ShouldBeNull();
        (await Run(Verbs.ReviewPr, Pr7, "controller")).Error.ShouldBeNull();
        return Row("acme/widget", 7).Reviewer;
    }

    [Fact]
    public async Task TheBriefSaysTheHeadHasNotMovedAndEachPointKeepsItsCall()
    {
        await SecondReviewOfTheHead();

        var brief = _workers.Started.Last().Brief;
        brief.ShouldContain("The head has not moved since an earlier round read it");
        brief.ShouldContain("keeps its blocking or not-blocking call");
        _workers.Started.First().Brief.ShouldNotContain("has not moved");
    }

    [Fact]
    public async Task ANotBlockingPointFiledAsBlockingAtTheSameHeadIsRefusedNamingIt()
    {
        var reviewer = await SecondReviewOfTheHead();

        var refused = (await Run(Verbs.PrVerdict, Pr7, reviewer, "changes", Table, "README.md:1 the greeting is wrong")).Error.ShouldNotBeNull();

        refused.ShouldContain("R1.1");
        refused.ShouldContain("README.md:1");
        refused.ShouldContain(ReviewPoints.MustBlockMarker);
        var row = Row("acme/widget", 7);
        row.State.ShouldBe(PrReviewState.Reviewing);
        row.Rounds.ShouldNotBeNull().Length.ShouldBe(1);

        (await Run(Verbs.PrVerdict, Pr7, reviewer, "changes", Table, "README.md:1 must-block: data loss, the greeting is wrong")).Error.ShouldBeNull();
        Row("acme/widget", 7).Verdict.ShouldBe("changes");
    }

    [Fact]
    public async Task ANotBlockingPointNotAddressedAtTheSameHeadForcesNoChangesAndStaysToBeMade()
    {
        var reviewer = await SecondReviewOfTheHead();

        (await Run(Verbs.PrVerdict, Pr7, reviewer, "approve", Table)).Error.ShouldBeNull();

        var row = Row("acme/widget", 7);
        row.Verdict.ShouldBe("approve");
        ReviewFollowUp.ToMake(row).Select(i => i.Key).ShouldBe(["R1.1"]);
        ReviewFollowUp.Read(row.Rounds).NotAddressed.ShouldBeEmpty("it must not hold the merge with no fixer");
        _github.Statuses.Last().Description.ShouldBe($"approved at {CommitRefs.Short(row.Head)}, with 1 not-blocking point to make (R1.1)");
    }

    [Fact]
    public void ANotBlockingPointNotAddressedAtAMovedHeadStillHolds()
    {
        var read = ReviewFollowUp.Read(
        [
            new ReviewRound { Round = 1, Head = "aaaa", Verdict = ReviewState.Passed, Findings = "Fine.\n\n## Not blocking\n- README.md:1 a nit\n" },
            new ReviewRound { Round = 2, Head = "bbbb", Verdict = ReviewState.Passed, Findings = "Fine.", Answers = [new ReviewPointAnswer("R1.1", "not addressed", "")] },
        ]);

        read.NotAddressed.ShouldBe(["R1.1"]);
        read.Items.ShouldBeEmpty();
    }
}
