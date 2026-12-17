using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// What ends a due or running second read of a design question early (pilot #1855): an answer given first wins, so a fixer and a reviewer never work on
/// one question at once, and the PR is not queued or merged while the read is due or running.
/// </summary>
/// <remarks>Slow: an answered question starts a fixer in a clone and worktree.</remarks>
[Trait("Category", "Slow")]
public sealed class DesignSecondReadEndsTests : PrFixTestsBase
{
    private const string Pr7 = "acme/widget#7";

    private WorkerStart[] Reviewers => [.. _workers.Started.Where(s => !s.Name.Contains("-fix-"))];

    private void Comment(string text) =>
        _github.PrConversation.Enqueue((7, new PrComment("ada", text, DateTimeOffset.UtcNow + TimeSpan.FromMinutes(1))));

    [Fact]
    public async Task ReviewFixWithAnAnswerWhileTheSecondReadIsDueActsOnTheAnswerAndStartsNoSecondRead()
    {
        await FirstRead(Pr7, "changes", DecidableDesign.NoneReaches);
        Row.DesignReads.ShouldBe(1);
        var before = Reviewers.Length;

        (await Run(Verbs.FixPr, Pr7, "controller", "Keep", "a", "library")).Error.ShouldBeNull();
        await _reviews.SweepAsync(Ct);

        Row.DesignAnswer.ShouldNotBeNull().ShouldContain("Keep a library");
        Row.DesignReads.ShouldBeNull();
        Fixers.ShouldHaveSingleItem();
        Reviewers.Length.ShouldBe(before);
        _state.Cards().ShouldNotContain(c => c.Kind == PrReviews.DesignKind);
    }

    [Fact]
    public async Task ReviewFixWithAnAnswerWhileTheSecondReadRunsEndsTheReviewerBeforeTheFixerStarts()
    {
        await FirstRead(Pr7, "changes", DecidableDesign.NoneReaches);
        await _reviews.SweepAsync(Ct);
        var reviewerJob = Row.ReviewerJob.ShouldNotBeNull();
        Row.DesignReads.ShouldBe(2);
        Row.State.ShouldBe(PrReviewState.Reviewing);
        var before = Reviewers.Length;

        (await Run(Verbs.FixPr, Pr7, "controller", "Keep a library")).Error.ShouldBeNull();

        _workers.Stopped.ShouldContain(reviewerJob);
        Row.State.ShouldNotBe(PrReviewState.Reviewing);
        Row.DesignAnswer.ShouldBe("Keep a library");
        Row.DesignReads.ShouldBeNull();
        Fixers.ShouldHaveSingleItem();
        await _reviews.SweepAsync(Ct);
        Reviewers.Length.ShouldBe(before);
        _state.Cards().ShouldNotContain(c => c.Kind == PrReviews.DesignKind);
    }

    [Fact]
    public async Task ACommentOnThePrWhileTheSecondReadIsDueIsTheAnswerAndNoSecondReadFollows()
    {
        await FirstRead(Pr7, "changes", DecidableDesign.NoneReaches);
        var before = Reviewers.Length;
        Comment("Keep it a library.");

        await _reviews.SweepAsync(Ct);

        Row.DesignAnswer.ShouldBe("Keep it a library.");
        Fixers.ShouldHaveSingleItem().Brief.ShouldContain("Keep it a library.");
        Reviewers.Length.ShouldBe(before);
        _state.Cards().ShouldNotContain(c => c.Kind == PrReviews.DesignKind && c.Bin == CardBin.Ring);
    }

    [Fact]
    public async Task ACommentOnThePrWhileTheSecondReadRunsEndsTheReaderAndStartsTheFixer()
    {
        await FirstRead(Pr7, "changes", DecidableDesign.NoneReaches);
        await _reviews.SweepAsync(Ct);
        var reviewerJob = Row.ReviewerJob.ShouldNotBeNull();
        var before = Reviewers.Length;
        Comment("Keep it a library.");

        await _reviews.SweepAsync(Ct);

        _workers.Stopped.ShouldContain(reviewerJob);
        Row.DesignAnswer.ShouldBe("Keep it a library.");
        Fixers.ShouldHaveSingleItem();
        Reviewers.Length.ShouldBe(before);
    }

    [Fact]
    public async Task ThePrIsNotQueuedOrMergedWhileASecondReadIsDueOrRunningEvenWithACommentVerdictAndGreenChecks()
    {
        _github.Checks = "SUCCESS";
        await FirstRead(Pr7, "comment", DecidableDesign.NoneReaches);
        Row.DesignReads.ShouldBe(1);

        await _reviews.QueueWhenGreenAsync(Row, Ct, mayStart: true);
        _github.Merged.ShouldBeEmpty();
        Row.QueuedAt.ShouldBeNull();

        await _reviews.SweepAsync(Ct);
        Row.State.ShouldBe(PrReviewState.Reviewing);
        await _reviews.QueueWhenGreenAsync(Row, Ct, mayStart: true);
        _github.Merged.ShouldBeEmpty();
        Row.QueuedAt.ShouldBeNull();
    }
}
