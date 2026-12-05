using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// pilot #1711: a write of a PR review row made after an await takes the row as it stands now (NodeState.UpdatePrReview), never an earlier
/// copy that drops what another writer set meanwhile, and a fresh review that replaced the row meanwhile is not overwritten by the old one.
/// </summary>
public sealed class PrReviewRowWritesTests : PrReviewTestsBase
{
    private static readonly PrRef Widget = new("acme", "widget", 7);

    private PrReviewRow Current() => _reviews.Of(Widget).ShouldNotBeNull();

    /// <summary>What a fresh review of the PR looks like to the node: the same row, started again.</summary>
    private void ReplaceByFreshReview() =>
        _state.PutPrReview(Current() with { StartedAt = Current().StartedAt.AddMinutes(5), State = PrReviewState.Reviewing, Verdict = null, QueuedAt = null, QueueNote = null, PostedId = null, PostingAt = null, Card = null });

    [Fact]
    public async Task AMergeAnotherWriterRacedKeepsQueuedAtAndTheOtherWritersFields()
    {
        var raced = false;
        _github.OnCall = call =>
        {
            if (call == nameof(FakeGitHub.MergeAsync) && !raced)
            {
                raced = true;
                _state.UpdatePrReview(Current(), row => row with { PostedId = 4242, Card = "c-raced" }).ShouldNotBeNull();
            }
            return Task.CompletedTask;
        };

        await ReviewedWidget("approve", queue: false);

        raced.ShouldBeTrue();
        var row = Current();
        row.QueuedAt.ShouldNotBeNull();
        row.PostedId.ShouldBe(4242);
        row.Card.ShouldBe("c-raced");
    }

    [Fact]
    public async Task AFreshReviewThatReplacedTheRowDuringTheMergeIsNotOverwrittenByTheOldCopy()
    {
        var replaced = false;
        _github.OnCall = call =>
        {
            if (call == nameof(FakeGitHub.MergeAsync) && !replaced)
            {
                replaced = true;
                ReplaceByFreshReview();
            }
            return Task.CompletedTask;
        };

        await ReviewedWidget("approve", queue: false);

        replaced.ShouldBeTrue();
        var row = Current();
        row.State.ShouldBe(PrReviewState.Reviewing);
        row.QueuedAt.ShouldBeNull();
    }

    [Fact]
    public async Task AQueueDropRequeueWriteKeepsAFieldSetMeanwhile()
    {
        var failures = new FailureInvestigations(_state, _github, new FailureLedger(), _clock);
        _reviews.Investigations = failures;
        _reviews.Alerts = new FailureAlerts(_state, _github, failures, _clock);
        const string test = "Pilot.Node.Tests.FileJournalTests.EachCompactionKeepsTheJournalAndSnapshotAsBackupsAndOnlyTheLastFew";
        var log = $"[xUnit.net 00:00:41.52]     {test} [FAIL]\n  Failed {test} [16 s]\n  Error Message:\n   Pilot.Node.Tests.SlowTestException : took 16.8 s, over the 15 s limit\n  Stack Trace:\n     at {test}() in /_/src/Pilot.Node.Tests/FileJournalTests.cs:line 120\n";
        _github.PrFiles[7] = ["README.md"];
        _github.FailedRuns[(7, true)] = new FailedRun(6101, "https://github.com/acme/widget/actions/runs/6101", ["slow (windows-latest)"], log);
        _github.BaseAnswer = new BaseRun(1, false, log);
        await ReviewedWidget("approve");
        var first = Current().QueuedAt.ShouldNotBeNull();

        _github.Queue = GhAnswers.MergeQueue("dropped", _widgetHead, removedAt: _clock.GetUtcNow().AddMinutes(1), removedReason: "FAILED_CHECKS");
        _clock.Advance(PrReviews.QueueLookEvery + TimeSpan.FromMinutes(1));
        var calls = 0;
        _github.OnCall = call =>
        {
            if (call == nameof(FakeGitHub.MergeAsync) && ++calls == 1)
            {
                _state.UpdatePrReview(Current(), row => row with { PostedId = 99 }).ShouldNotBeNull();
            }
            return Task.CompletedTask;
        };
        await _reviews.SweepAsync(Ct);

        calls.ShouldBe(1);
        Current().PostedId.ShouldBe(99);
        Current().QueuedAt.ShouldNotBeNull().ShouldBeGreaterThan(first);
    }

    [Fact]
    public async Task AQueueDropRequeueDoesNotWriteOverAFreshReview()
    {
        var failures = new FailureInvestigations(_state, _github, new FailureLedger(), _clock);
        _reviews.Investigations = failures;
        _reviews.Alerts = new FailureAlerts(_state, _github, failures, _clock);
        const string test = "Pilot.Node.Tests.FileJournalTests.EachCompactionKeepsTheJournalAndSnapshotAsBackupsAndOnlyTheLastFew";
        var log = $"[xUnit.net 00:00:41.52]     {test} [FAIL]\n  Failed {test} [16 s]\n  Error Message:\n   Pilot.Node.Tests.SlowTestException : took 16.8 s, over the 15 s limit\n  Stack Trace:\n     at {test}() in /_/src/Pilot.Node.Tests/FileJournalTests.cs:line 120\n";
        _github.PrFiles[7] = ["README.md"];
        _github.FailedRuns[(7, true)] = new FailedRun(6101, "https://github.com/acme/widget/actions/runs/6101", ["slow (windows-latest)"], log);
        _github.BaseAnswer = new BaseRun(1, false, log);
        await ReviewedWidget("approve");

        _github.Queue = GhAnswers.MergeQueue("dropped", _widgetHead, removedAt: _clock.GetUtcNow().AddMinutes(1), removedReason: "FAILED_CHECKS");
        _clock.Advance(PrReviews.QueueLookEvery + TimeSpan.FromMinutes(1));
        var calls = 0;
        _github.OnCall = call =>
        {
            if (call == nameof(FakeGitHub.MergeAsync) && ++calls == 1)
            {
                ReplaceByFreshReview();
            }
            return Task.CompletedTask;
        };
        await _reviews.SweepAsync(Ct);

        calls.ShouldBe(1);
        Current().State.ShouldBe(PrReviewState.Reviewing);
        Current().QueuedAt.ShouldBeNull();
    }

    [Fact]
    public async Task AFollowUpWriteKeepsAFieldSetMeanwhile()
    {
        _github.Login = "ada";
        (await Run(Verbs.ReviewPr, "pr/acme/widget#7", "controller")).Error.ShouldBeNull();
        _github.Queue = GhAnswers.MergeQueue("idle", _widgetHead);
        _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Passing, 1, 1);
        // Another author's PR: the points go on it as one comment, after an await.
        _state.UpdatePrReview(Current(), row => row with { Author = "zed" }).ShouldNotBeNull();
        var commented = false;
        _github.OnCall = call =>
        {
            if (call == nameof(FakeGitHub.CommentIssueAsync) && !commented)
            {
                commented = true;
                _state.UpdatePrReview(Current(), row => row with { PostedId = 7 }).ShouldNotBeNull();
            }
            return Task.CompletedTask;
        };
        (await Run(Verbs.PrVerdict, "pr/acme/widget#7", Current().Reviewer, "approve", "Fine.", "README.md:1 a nit")).Error.ShouldBeNull();
        await _reviews.SweepAsync(Ct);

        commented.ShouldBeTrue();
        var row = Current();
        row.PostedId.ShouldBe(7);
        row.PointsOnPr.ShouldNotBeNull().ShouldNotBeEmpty();
    }

    [Fact]
    public async Task TheHelperDoesNothingForAGoneRowOrAReplacedOne()
    {
        await ReviewedWidget("approve", queue: false);
        var old = Current();
        _state.UpdatePrReview(old with { Number = 999 }, row => row with { QueueNote = "x" }).ShouldBeNull();
        ReplaceByFreshReview();
        _state.UpdatePrReview(old, row => row with { QueueNote = "old" }).ShouldBeNull();
        Current().QueueNote.ShouldBeNull();
    }
}
