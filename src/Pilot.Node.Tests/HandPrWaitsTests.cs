using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A passed hand PR that conflicts with its base, or that GitHub refuses for a reason that passes by itself (conflicts, behind, head moved, a
/// required check still expected), waits with a note and no card, stays in the sweep, and reaches the person once after six hours at one head (pilot #1776).
/// </summary>
public sealed class HandPrWaitsTests : PrReviewTestsBase
{
    private const string Widget = "acme/widget";

    private static RoleModels NodeModels() => new(new NodeSettings { MergeMethod = "squash" });

    private void Mergeable(string value) => _github.Prs["acme/widget#7"] = _github.Prs["acme/widget#7"] with { Mergeable = value };

    private CardRow[] Waits() => [.. _state.Cards().Where(c => c.Kind == PrReviews.WaitKind)];

    [Fact]
    public async Task AConflictingGreenPrIsNotSentToGitHubRaisesNoRefusedCardAndIsQueuedOnceItReadsMergeable()
    {
        _reviews.Models = NodeModels();
        _github.Queues = true;
        Mergeable("CONFLICTING");
        await ReviewedWidget("approve", login: "grace");

        _github.Merged.ShouldBeEmpty();
        _state.Cards().ShouldNotContain(c => c.Kind == PrReviews.QueueRefusedKind);
        var row = Row(Widget, 7);
        row.QueueNote.ShouldNotBeNull().ShouldContain("conflicts with");
        row.WaitingFor.ShouldNotBeNull();
        row.WaitingSince.ShouldNotBeNull();

        // Still conflicting at the next sweep: still nothing sent, still no card.
        await _reviews.SweepAsync(Ct);
        _github.Merged.ShouldBeEmpty();
        _state.Cards().ShouldNotContain(c => c.Kind == PrReviews.QueueRefusedKind);

        // A push took the base in: the PR reads MERGEABLE, the wait and its note are dropped, and it is queued.
        Mergeable("MERGEABLE");
        _clock.Advance(PrReviews.QueueLookEvery + TimeSpan.FromSeconds(1));
        await _reviews.SweepAsync(Ct);
        _github.Merged.ShouldBe([(7, _widgetHead, "squash")]);
        var queued = Row(Widget, 7);
        queued.QueuedAt.ShouldNotBeNull();
        queued.WaitingFor.ShouldBeNull();
        queued.WaitingSince.ShouldBeNull();
        queued.QueueNote.ShouldBeNull();
    }

    [Fact]
    public async Task AnUnknownMergeableGoesOnAsBefore()
    {
        _reviews.Models = NodeModels();
        _github.Queues = true;
        Mergeable("UNKNOWN");
        await ReviewedWidget("approve");

        _github.Merged.ShouldBe([(7, _widgetHead, "squash")]);
        Row(Widget, 7).WaitingFor.ShouldBeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnEnqueueRefusedForMergeConflictsRaisesNoCardAndWaits(bool queue)
    {
        _reviews.Models = NodeModels();
        _github.MergeScript.Enqueue("GraphQL: Pull request has merge conflicts");
        await ReviewedWidget("approve", queue: queue, login: "grace");

        _github.Merged.ShouldBeEmpty();
        _state.Cards().ShouldNotContain(c => c.Kind == PrReviews.QueueRefusedKind);
        var row = Row(Widget, 7);
        row.WaitingFor.ShouldNotBeNull().ShouldContain("main");
        row.QueueNote.ShouldNotBeNull().ShouldContain("merge conflicts");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARefusalOfAnExpectedCheckRaisesNoCardIsAskedAgainAtTheNextSweepAndQueuesWhenGitHubTakesIt(bool queue)
    {
        _reviews.Models = NodeModels();
        _github.MergeScript.Enqueue("GraphQL: Required status check gate is expected");
        await ReviewedWidget("approve", queue: queue);

        _github.Merged.ShouldBeEmpty();
        _state.Cards().ShouldNotContain(c => c.Kind == PrReviews.QueueRefusedKind);
        Row(Widget, 7).WaitingFor.ShouldNotBeNull();

        // The first look after the wait began is the next sweep.
        await _reviews.SweepAsync(Ct);
        _github.Merged.ShouldBe([(7, _widgetHead, "squash")]);
        var row = Row(Widget, 7);
        row.QueuedAt.ShouldNotBeNull();
        row.WaitingFor.ShouldBeNull();
        _state.Cards().ShouldNotContain(c => c.Kind == PrReviews.QueueRefusedKind);
    }

    [Fact]
    public async Task AWaitIsLookedAtAtMostOnceEveryQueueLookEveryAfterTheFirstLook()
    {
        _reviews.Models = NodeModels();
        _github.Queues = true;
        Mergeable("CONFLICTING");
        int Reads() => _github.PrReads.GetValueOrDefault("acme/widget#7");
        await ReviewedWidget("approve");

        await _reviews.SweepAsync(Ct);
        var before = Reads();
        await _reviews.SweepAsync(Ct);
        var held = Reads() - before;

        _clock.Advance(PrReviews.QueueLookEvery + TimeSpan.FromSeconds(1));
        before = Reads();
        await _reviews.SweepAsync(Ct);
        // The sweep that looks at the wait reads the PR once more than one that leaves it alone.
        (Reads() - before).ShouldBe(held + 1);
    }

    [Fact]
    public async Task AWaitOlderThanSixHoursRaisesOneCardAlsoAfterARestart()
    {
        _reviews.Models = NodeModels();
        _github.Queues = true;
        Mergeable("CONFLICTING");
        await ReviewedWidget("approve");

        _clock.Advance(PrReviews.WaitEscalateAfter - TimeSpan.FromMinutes(10));
        await _reviews.SweepAsync(Ct);
        Waits().ShouldBeEmpty();

        _clock.Advance(TimeSpan.FromMinutes(20));
        await _reviews.SweepAsync(Ct);
        var card = Waits().ShouldHaveSingleItem();
        card.Bin.ShouldBe(CardBin.ForYou);
        card.Title.ShouldContain("acme/widget#7");
        card.Detail.ShouldNotBeNull().ShouldContain("conflicts with");
        card.Detail.ShouldContain("Merge the base into the branch and push");
        _state.Cards().ShouldNotContain(c => c.Kind == PrReviews.QueueRefusedKind);

        _clock.Advance(PrReviews.QueueLookEvery + TimeSpan.FromSeconds(1));
        await _reviews.SweepAsync(Ct);
        Waits().Length.ShouldBe(1);

        // A node restarted on the same journal knows the wait and its card: no second one, however long it goes on.
        var state = new NodeState(_journal, _clock);
        var git = _git;
        var again = new PrReviews(state, _workers, _github, git, new Planes(git), new RepoCatalog(state, _options), _options, _clock)
        {
            SelfFinishGrace = TimeSpan.FromMilliseconds(1),
            PostsItself = false,
            Models = NodeModels(),
        };
        _clock.Advance(TimeSpan.FromHours(7));
        await again.SweepAsync(Ct);
        state.Cards().Count(c => c.Kind == PrReviews.WaitKind).ShouldBe(1);
    }

    [Fact]
    public async Task ADismissedWaitCardIsNotRaisedAgain()
    {
        _reviews.Models = NodeModels();
        _github.Queues = true;
        Mergeable("CONFLICTING");
        await ReviewedWidget("approve");
        _clock.Advance(PrReviews.WaitEscalateAfter + TimeSpan.FromMinutes(1));
        await _reviews.SweepAsync(Ct);
        var card = Waits().ShouldHaveSingleItem();

        _state.CloseCardsAbout(card.Subject, "dismissed", [PrReviews.WaitKind]);
        _clock.Advance(PrReviews.QueueLookEvery + TimeSpan.FromSeconds(1));
        await _reviews.SweepAsync(Ct);
        Waits().Count(c => c.State == CardState.Open).ShouldBe(0);
        Waits().Length.ShouldBe(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARefusalWithAnyOtherAnswerKeepsTodaysRefusedCard(bool queue)
    {
        _reviews.Models = NodeModels();
        var answer = $"GraphQL: Repository rule violations found {LandingAnswers.Marker}\n{LandingAnswers.SecondLine}";
        _github.MergeScript.Enqueue(answer);
        await ReviewedWidget("approve", queue: queue);

        _github.Merged.ShouldBeEmpty();
        LandingAnswers.OneCardHoldsTheWholeText(_state, answer).Kind.ShouldBe(PrReviews.QueueRefusedKind);
        Row(Widget, 7).WaitingFor.ShouldBeNull();
    }
}
