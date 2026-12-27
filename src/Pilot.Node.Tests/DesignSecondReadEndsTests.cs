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
        _github.PrConversation.Enqueue((7, new PrComment("ada", text, DateTimeOffset.UtcNow + TimeSpan.FromMinutes(1), "MEMBER")));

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

    private const string Defect = "README.md:2 the greeting is misspelt";

    private void CommentSinceTheFirstReview(string text) =>
        _github.PrConversation.Enqueue((7, new PrComment("ada", text, Row.DesignAskedAt.GetValueOrDefault() + TimeSpan.FromMilliseconds(1), "MEMBER")));

    [Fact]
    public async Task ACommentWhileTheSecondReadWaitsForASlotIsKeptAndNoReviewStartsWhenTheSlotFrees()
    {
        await FirstRead(Pr7, "changes", DecidableDesign.NoneReaches);
        var before = Reviewers.Length;
        _reviews.Models = AdmissionHeld.CapOfOne();
        _state.PutSession(AdmissionHeld.Opus("du1-other-worker"));
        await _reviews.SweepAsync(Ct);
        Row.DesignReads.ShouldBe(1);
        Comment("Keep it a library.");

        await _reviews.SweepAsync(Ct);

        Row.DesignAnswer.ShouldBe("Keep it a library.");
        Row.DesignReads.ShouldBeNull();
        _state.Cards().ShouldNotContain(c => c.Kind == PrReviews.WaitingKind && c.State == CardState.Open && c.Title.Contains("review waits"));
        _reviews.Models = new RoleModels(new NodeSettings());
        await _reviews.SweepAsync(Ct);
        Reviewers.Length.ShouldBe(before);
        Fixers.ShouldHaveSingleItem().Brief.ShouldContain("Keep it a library.");
        Row.DesignAnswer.ShouldBe("Keep it a library.");
    }

    [Fact]
    public async Task AnAnswerWithATagTheReviewOffersNoOptionForIsRefusedAndTheDueReadStaysDue()
    {
        await FirstRead(Pr7, "changes", DecidableDesign.NoneReaches);

        (await Run(Verbs.FixPr, Pr7, "controller", "C")).Error.ShouldNotBeNull();

        Row.DesignReads.ShouldBe(1);
        Row.DesignAnswer.ShouldBeNull();
        Fixers.ShouldBeEmpty();
        await _reviews.SweepAsync(Ct);
        Row.DesignReads.ShouldBe(2);
        Row.State.ShouldBe(PrReviewState.Reviewing);
    }

    [Fact]
    public async Task AnAnswerWithATagTheReviewOffersNoOptionForIsRefusedAndTheRunningReaderIsNotStopped()
    {
        await FirstRead(Pr7, "changes", DecidableDesign.NoneReaches);
        await _reviews.SweepAsync(Ct);
        var reviewerJob = Row.ReviewerJob.ShouldNotBeNull();

        (await Run(Verbs.FixPr, Pr7, "controller", "C")).Error.ShouldNotBeNull();

        _workers.Stopped.ShouldNotContain(reviewerJob);
        Row.State.ShouldBe(PrReviewState.Reviewing);
        Row.DesignReads.ShouldBe(2);
        Row.DesignAnswer.ShouldBeNull();
        Fixers.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheWatchtowersAnswerOnAnotherAuthorsPrIsRefusedAndStoresNothingWhetherTheReadIsDueOrRunning(bool running)
    {
        _github.Prs[Pr7] = _github.Prs[Pr7] with { Author = "bob" };
        await FirstRead(Pr7, "changes", DecidableDesign.NoneReaches);
        if (running)
        {
            await _reviews.SweepAsync(Ct);
        }
        var reviewerJob = Row.ReviewerJob;

        var result = await _reviews.RunAsync(new CommandRequest { Verb = Verbs.FixPr, Target = $"pr/{Pr7}", Args = ["Keep a library"], Who = "watchtower", Autopilot = true }, Ct);

        result.Error.ShouldNotBeNull().ShouldContain("the person's to choose");
        Row.DesignAnswer.ShouldBeNull();
        Row.DesignReads.ShouldBe(running ? 2 : 1);
        if (running)
        {
            _workers.Stopped.ShouldNotContain(reviewerJob.ShouldNotBeNull());
            Row.State.ShouldBe(PrReviewState.Reviewing);
        }
        Fixers.ShouldBeEmpty();
    }

    [Fact]
    public async Task AnAnswerWhileTheSecondReadRunsGivesTheFixerTheFirstReviewsDefectsAndItsAskForChanges()
    {
        await FirstRead(Pr7, "changes", Defect, DecidableDesign.NoneReaches);
        await _reviews.SweepAsync(Ct);
        Row.Findings.ShouldBeEmpty();

        (await Run(Verbs.FixPr, Pr7, "controller", "Keep a library")).Error.ShouldBeNull();

        Row.Verdict.ShouldBe("changes");
        var brief = Fixers.ShouldHaveSingleItem().Brief;
        brief.ShouldContain("the greeting is misspelt");
        brief.ShouldContain("Keep a library");
        brief.ShouldNotContain("leaving points. Its report:\n\n");
    }

    [Fact]
    public async Task ACommentMadeWhileTheSecondReadRanWinsOverItsVerdictThatDecidesTheOtherWay()
    {
        await FirstRead(Pr7, "changes", DecidableDesign.NoneReaches);
        await _reviews.SweepAsync(Ct);
        CommentSinceTheFirstReview("Make it a service.");

        await GiveVerdict(Row, Pr7, "changes", [DecidableDesign.OneReaches]);

        Row.DesignAnswer.ShouldBe("Make it a service.");
        _state.Decisions(kind: DecisionKinds.Design).ShouldNotContain(d => d.ByKind == DecisionByKinds.Node);
        Fixers.ShouldHaveSingleItem().Brief.ShouldContain("Make it a service.");
        _state.Cards().ShouldNotContain(c => c.Kind == PrReviews.DesignKind && c.Bin == CardBin.Ring);
    }

    [Fact]
    public async Task ACommentMadeWhileTheNodeWasDownAnswersTheQuestionWhenTheSecondReadIsRestarted()
    {
        await FirstRead(Pr7, "changes", DecidableDesign.NoneReaches);
        await _reviews.SweepAsync(Ct);
        var before = Reviewers.Length;
        CommentSinceTheFirstReview("Make it a service.");

        await new PrReviews(_state, _workers, _github, _git, new Planes(_git), new RepoCatalog(_state, _options), _options, _clock) { SelfFinishGrace = TimeSpan.FromMilliseconds(1) }.SweepAsync(Ct);

        Row.DesignAnswer.ShouldBe("Make it a service.");
        Row.DesignReads.ShouldBeNull();
        Fixers.ShouldHaveSingleItem().Brief.ShouldContain("Make it a service.");
        Reviewers.Length.ShouldBe(before + 1);
    }

    [Fact]
    public async Task TheStatusSaysASecondReadIsDueAsSoonAsTheQuestionIsHeld()
    {
        await FirstRead(Pr7, "changes", DecidableDesign.NoneReaches);

        var last = _github.Statuses.Last();
        last.State.ShouldBe("pending");
        last.Description.ShouldContain("second read");
    }

    [Fact]
    public async Task ASecondReadThatFailsWithAnythingButAFlightExceptionRingsAndTheSweepGoesOn()
    {
        await FirstRead(Pr7, "changes", DecidableDesign.NoneReaches);
        _workers.Fail = new IOException("the disk is full");

        await _reviews.SweepAsync(Ct);

        _state.Cards().Where(c => c.Kind == PrReviews.DesignKind).ShouldHaveSingleItem().Detail.ShouldNotBeNull().ShouldContain("the disk is full");
        Row.DesignReads.ShouldBe(2);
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
