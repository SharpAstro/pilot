using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A hand-made PR pilot reviewed and passed, with green checks, is landed by the node like a flight's PR through
/// <see cref="LegCommander.LandPrAsync"/> (PIL716): queued in a repo with a merge queue, merged by the repo's method where
/// there is none. A review that
/// asked for changes, pending or failing checks, a head that moved since the review and a draft are not landed, and a refusal ends
/// in one card holding GitHub's whole text.
/// </summary>
[Trait("Category", "Slow")]
public sealed class HandPrLandingTests : PrReviewTestsBase
{
    private static RoleModels NodeModels(string method = "squash") =>
        new(new NodeSettings { MergeMethod = method });

    [Fact]
    public async Task AReviewedGreenPrInARepoWithAQueueIsQueuedByTheNodeWithAHandledLine()
    {
        _reviews.Models = NodeModels();
        _github.Queues = true;
        await ReviewedWidget("approve");

        _github.Merged.ShouldBe([(7, _widgetHead, "squash")]);
        Row("acme/widget", 7).QueuedAt.ShouldNotBeNull();
        _state.Cards().ShouldContain(c => c.Kind == PrReviews.QueuedKind && c.Bin == CardBin.Handled && c.Title.Contains("Queued acme/widget#7"));

        await _reviews.SweepAsync(Ct);
        _github.Merged.Count.ShouldBe(1);
    }

    [Fact]
    public async Task AReviewedGreenPrInARepoWithNoQueueIsMergedByTheReposMethodWithAHandledLine()
    {
        _reviews.Models = NodeModels("rebase");
        await ReviewedWidget("comment", queue: false);

        _github.Merged.ShouldBe([(7, _widgetHead, "rebase")]);
        Row("acme/widget", 7).QueuedAt.ShouldNotBeNull();
        _state.Cards().ShouldContain(c => c.Kind == PrReviews.QueuedKind && c.Bin == CardBin.Handled && c.Title.Contains("Merged acme/widget#7 by rebase"));
        _state.Cards().ShouldNotContain(c => c.Kind == PrReviews.MergeKind);

        await _reviews.SweepAsync(Ct);
        _github.Merged.Count.ShouldBe(1);
    }

    // Not part of PIL716's landing: a repo with a merge queue has always had a reviewed, green hand PR queued by the node
    // (#279) since the queue is what gates the merge. This pins that, so a change to it is a choice, not an accident.
    [Fact]
    public async Task AReviewedGreenPrInARepoWithAQueueIsQueuedOnANodeWithNoSettingsAsBefore()
    {
        _github.Queues = true;
        await ReviewedWidget("approve");

        _github.Merged.ShouldBe([(7, _widgetHead, "squash")]);
        Row("acme/widget", 7).QueuedAt.ShouldNotBeNull();
        _state.Cards().ShouldNotContain(c => c.Kind == PrReviews.MergeKind);
    }

    [Fact]
    public async Task AReviewThatAskedForChangesIsNotLanded()
    {
        _reviews.Models = NodeModels();
        await ReviewedWidget("changes", queue: false);

        _github.Merged.ShouldBeEmpty();
        Row("acme/widget", 7).QueuedAt.ShouldBeNull();
    }

    [Fact]
    public async Task PendingChecksAreNotLandedUntilTheyAreGreen()
    {
        _reviews.Models = NodeModels();
        await ReviewedWidget("approve", checks: ChoiceStatus.Pending, queue: false);
        _github.Merged.ShouldBeEmpty();

        _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Passing, 1, 1);
        await _reviews.SweepAsync(Ct);
        _github.Merged.ShouldBe([(7, _widgetHead, "squash")]);
    }

    [Fact]
    public async Task FailingChecksAreNotLanded()
    {
        _reviews.Models = NodeModels();
        await ReviewedWidget("approve", checks: ChoiceStatus.Failing, queue: false);

        _github.Merged.ShouldBeEmpty();
        Row("acme/widget", 7).QueueNote.ShouldNotBeNull().ShouldContain("checks fail");
    }

    [Fact]
    public async Task AHeadThatMovedSinceTheReviewIsNotLanded()
    {
        _reviews.Models = NodeModels();
        await ReviewedWidget("approve", checks: ChoiceStatus.Pending, queue: false);
        _github.Prs["acme/widget#7"] = _github.Prs["acme/widget#7"] with { Head = new string('a', 40) };
        _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Passing, 1, 1);
        await _reviews.SweepAsync(Ct);

        // Not comparable with the review: the node starts the review of the new head, and nothing is queued at the unreviewed one.
        _github.Merged.ShouldBeEmpty();
    }

    [Fact]
    public async Task ADraftIsNotLanded()
    {
        _reviews.Models = NodeModels();
        _github.Login = "ada";
        _github.Queue = null;
        _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Passing, 1, 1);
        (await Run(Verbs.ReviewPr, "pr/acme/widget#7", "controller")).Error.ShouldBeNull();
        // A review's start marks a draft ready (PIL483); a PR made a draft again meanwhile is still not landed.
        _github.Prs["acme/widget#7"] = _github.Prs["acme/widget#7"] with { Draft = true };
        (await Run(Verbs.PrVerdict, "pr/acme/widget#7", Row("acme/widget", 7).Reviewer, "approve", "Fine.")).Error.ShouldBeNull();
        await _reviews.SweepAsync(Ct);

        _github.Merged.ShouldBeEmpty();
        Row("acme/widget", 7).QueuedAt.ShouldBeNull();
    }

    [Fact]
    public async Task AGitHubRefusalIsOneCardHoldingTheWholeTextAndIsNotAskedAgain()
    {
        _reviews.Models = NodeModels();
        var answer = $"GraphQL: Repository rule violations found {LandingAnswers.Marker}\n{LandingAnswers.SecondLine}";
        _github.MergeScript.Enqueue(answer);
        await ReviewedWidget("approve", queue: false);

        _github.Merged.ShouldBeEmpty();
        Row("acme/widget", 7).QueuedAt.ShouldBeNull();
        var card = LandingAnswers.OneCardHoldsTheWholeText(_state, answer);
        card.Kind.ShouldBe(PrReviews.QueueRefusedKind);
        card.Choices.ShouldHaveSingleItem().Verb.ShouldBe(Verbs.Merge);

        await _reviews.SweepAsync(Ct);
        _github.Merged.ShouldBeEmpty();
        _state.Cards().Count(c => c.Kind == PrReviews.QueueRefusedKind).ShouldBe(1);
    }

    private const string Limit = "GraphQL: API rate limit already exceeded for user ID 1.";

    private static string Z(DateTimeOffset at) => $"{at.UtcDateTime:HH:mm}Z";

    private CardRow[] Said() => [.. _state.Cards().Where(c => c.Kind == PrReviews.QueuedKind && c.Bin == CardBin.Handled)];

    private async Task StartReview()
    {
        _github.Login = "ada";
        (await Run(Verbs.ReviewPr, "pr/acme/widget#7", "controller")).Error.ShouldBeNull();
    }

    private async Task Verdict(string verdict = "approve") =>
        (await Run(Verbs.PrVerdict, "pr/acme/widget#7", Row("acme/widget", 7).Reviewer, verdict, "Fine.")).Error.ShouldBeNull();

    [Fact]
    public async Task AMergeThatMeetsTheRateLimitIsSaidWithItsResetNotRefusedAndMergesAtTheFirstSweepAfterIt()
    {
        _reviews.Models = NodeModels();
        var reset = _clock.GetUtcNow() + TimeSpan.FromMinutes(30);
        var asked = 0;
        var limited = true;
        _github.OnCall = call =>
        {
            if (call == nameof(FakeGitHub.MergeAsync) && limited)
            {
                Interlocked.Increment(ref asked);
                throw new RateLimitedException($"gh could not merge #7: {Limit}", reset);
            }
            return Task.CompletedTask;
        };
        await ReviewedWidget("approve", queue: false);

        var row = Row("acme/widget", 7);
        row.QueueNote.ShouldNotBeNull().ShouldContain(Z(reset));
        row.QueuedAt.ShouldBeNull();
        var line = Said().ShouldHaveSingleItem();
        line.Title.ShouldContain(Z(reset));
        line.Title.ShouldContain("merges after");
        _state.Cards().ShouldNotContain(c => c.Kind == PrReviews.QueueRefusedKind);
        _github.Merged.ShouldBeEmpty();
        var first = asked;

        // Before the reset a sweep asks GitHub nothing, and says nothing again.
        await _reviews.SweepAsync(Ct);
        asked.ShouldBe(first);
        Said().Length.ShouldBe(1);

        _clock.Advance(TimeSpan.FromMinutes(31));
        limited = false;
        await _reviews.SweepAsync(Ct);
        _github.Merged.ShouldBe([(7, _widgetHead, "squash")]);
        Row("acme/widget", 7).QueuedAt.ShouldNotBeNull();
        _state.Cards().ShouldNotContain(c => c.Kind == PrReviews.QueueRefusedKind);
    }

    [Fact]
    public async Task APrReadThatMeetsTheRateLimitIsSaidWithItsResetAsAReadNotAsGreenAndMergesAfterIt()
    {
        _reviews.Models = NodeModels();
        var reset = _clock.GetUtcNow() + TimeSpan.FromMinutes(30);
        _github.Queue = null;
        _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Passing, 1, 1);
        await StartReview();
        var limited = true;
        _github.OnPullRequestRead = _ => { if (limited) { throw new RateLimitedException($"gh could not read acme/widget#7: {Limit}", reset); } };
        await Verdict();
        await _reviews.SweepAsync(Ct);

        Row("acme/widget", 7).QueueNote.ShouldNotBeNull().ShouldContain(Z(reset));
        var line = Said().ShouldHaveSingleItem();
        line.Title.ShouldContain(Z(reset));
        // The read said nothing of the PR: the line never calls it green or says it merges.
        line.Title.ShouldNotContain("merges");
        $"{line.Title} {line.Detail}".ShouldNotContain("green");
        _state.Cards().ShouldNotContain(c => c.Kind == PrReviews.QueueRefusedKind);
        _github.Merged.ShouldBeEmpty();

        _clock.Advance(TimeSpan.FromMinutes(31));
        limited = false;
        await _reviews.SweepAsync(Ct);
        _github.Merged.ShouldBe([(7, _widgetHead, "squash")]);
        Row("acme/widget", 7).QueuedAt.ShouldNotBeNull();
    }

    [Fact]
    public async Task ARedPrWhoseReadMeetsTheLimitIsNeverCalledGreenAndItsNoteIsReplacedWhenTheSweepAsksAgain()
    {
        _reviews.Models = NodeModels();
        var reset = _clock.GetUtcNow() + TimeSpan.FromMinutes(30);
        _github.Queue = null;
        _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Failing, 1, 1);
        await StartReview();
        var limited = true;
        _github.OnPullRequestRead = _ => { if (limited) { throw new RateLimitedException($"gh could not read acme/widget#7: {Limit}", reset); } };
        await Verdict();
        await _reviews.SweepAsync(Ct);

        var line = Said().ShouldHaveSingleItem();
        $"{line.Title} {line.Detail}".ShouldNotContain("green");
        line.Title.ShouldNotContain("merges");

        _clock.Advance(TimeSpan.FromMinutes(31));
        limited = false;
        await _reviews.SweepAsync(Ct);
        var note = Row("acme/widget", 7).QueueNote.ShouldNotBeNull();
        note.ShouldContain("checks fail");
        note.ShouldNotContain("rate limit");
        _github.Merged.ShouldBeEmpty();
    }

    [Fact]
    public async Task AFlightsReviewWhoseMergeQueueReadMeetsTheLimitWaitsForItNotSaysThereIsNoQueue()
    {
        _reviews.Models = NodeModels();
        var reset = _clock.GetUtcNow() + TimeSpan.FromMinutes(30);
        _github.Queue = GhAnswers.MergeQueue("idle", _widgetHead);
        _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Passing, 1, 1);
        await StartReview();
        _state.PutFlight(new FlightRow
        {
            Code = "WID1", Repo = "widget", RepoPath = WidgetClone, Issue = 1, Branch = "feature/seven", Worktree = Path.Combine(_root, "plane-WID1"),
            Base = "main", State = FlightState.Flying, CreatedAt = DateTimeOffset.UtcNow, PullRequest = 7, PullRequestUrl = "https://github.com/acme/widget/pull/7",
        });
        var limited = true;
        _github.OnCall = call =>
            call == nameof(FakeGitHub.MergeQueueAsync) && limited
                ? throw new RateLimitedException($"gh could not read the queue: {Limit}", reset)
                : Task.CompletedTask;
        await Verdict();
        await _reviews.SweepAsync(Ct);

        // The wait is told by its reset; whatever the note's wording, it never says the base has no queue (PrReviews.Queue's "has no merge queue").
        var waiting = Row("acme/widget", 7).QueueNote.ShouldNotBeNull();
        waiting.ShouldContain(Z(reset));
        waiting.ShouldNotContain("no merge queue");
        // A flight-owned review is looked at again, never told "the node merges it" (R2.3).
        waiting.ShouldContain("reads it again");
        waiting.ShouldNotContain("merges");
        var line = Said().ShouldHaveSingleItem();
        line.Title.ShouldContain(Z(reset));
        line.Title.ShouldContain("is read again after");
        line.Title.ShouldNotContain("merges after");
        _state.Cards().ShouldNotContain(c => c.Kind == PrReviews.MergeKind);
        _state.Cards().ShouldNotContain(c => c.Kind == PrReviews.QueueRefusedKind);

        _clock.Advance(TimeSpan.FromMinutes(31));
        limited = false;
        await _reviews.SweepAsync(Ct);
        _github.Merged.ShouldBe([(7, _widgetHead, "squash")]);
    }
}
