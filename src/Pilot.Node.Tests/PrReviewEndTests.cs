using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// pilot #1711: a PR review whose PR merged or closed ends (row Closed, its cards closed) whether or not it had a card or a post,
/// so a hand PR the node merged with no card and no post (Console.Lib#120) no longer stays reviewed for ever.
/// </summary>
public sealed class PrReviewEndTests : PrReviewTestsBase
{
    private PrReviewRow Widget() => Row("acme/widget", 7);

    private int Reads() => _github.PrReads.GetValueOrDefault("acme/widget#7");

    /// <summary>A reviewed approve with pending checks, so nothing is landed; then shaped as the leftover Console.Lib#120 row.</summary>
    private async Task LeftoverRow()
    {
        await ReviewedWidget("approve", checks: ChoiceStatus.Pending, queue: false);
        if (Widget().Card is { } card)
        {
            _state.CloseCard(card, "dismissed", "controller");
        }
        var at = _clock.GetUtcNow();
        _state.UpdatePrReview(Widget(), row => row with { Card = null, PostingAt = at, PostedId = null, QueuedAt = at.AddSeconds(84) }).ShouldNotBeNull();
        Widget().State.ShouldBe(PrReviewState.Reviewed);
    }

    private void PrIs(string state) => _github.Prs["acme/widget#7"] = _github.Prs["acme/widget#7"] with { State = state };

    [Fact]
    public async Task AHandPrTheNodeMergedWithNoCardAndNoPostEndsOnThatSweep()
    {
        _reviews.Models = new RoleModels(new NodeSettings { MergeMethod = "squash" });
        await ReviewedWidget("approve", queue: false);

        _github.Merged.ShouldBe([(7, _widgetHead, "squash")]);
        Widget().PostedId.ShouldBeNull();
        Widget().State.ShouldBe(PrReviewState.Closed);
        _state.Cards(openOnly: true).ShouldNotContain(c => c.Subject == "pr/acme/widget#7" && c.Kind != PrReviews.QueuedKind);
    }

    [Fact]
    public async Task TheLeftoverRowReadMergedIsEndedByOneSweepWithItsWorktreeRemovalAsked()
    {
        await LeftoverRow();
        var reviewer = Widget().ReviewerJob;
        PrIs("MERGED");

        await _reviews.SweepAsync(Ct);

        Widget().State.ShouldBe(PrReviewState.Closed);
        Widget().ClosedAt.ShouldNotBeNull();
        Reads().ShouldBeGreaterThan(0);
        if (reviewer is not null)
        {
            _workers.Stopped.ShouldContain(reviewer);
        }
        _git.Worktrees.ShouldNotContain(w => w.Contains("widget", StringComparison.OrdinalIgnoreCase) && w.Contains("pr-", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task AClosedPrEndsItToo()
    {
        await LeftoverRow();
        PrIs("CLOSED");

        await _reviews.SweepAsync(Ct);

        Widget().State.ShouldBe(PrReviewState.Closed);
    }

    [Fact]
    public async Task AQueuedButUnmergedPrEndsNothing()
    {
        await LeftoverRow();

        await _reviews.SweepAsync(Ct);

        Widget().State.ShouldBe(PrReviewState.Reviewed);
        Widget().QueuedAt.ShouldNotBeNull();
    }

    [Fact]
    public async Task AnOpenPrsNoCardReviewIsReadAtMostOncePerMergeReadEveryAndNotEnded()
    {
        await LeftoverRow();
        var before = Reads();

        await _reviews.SweepAsync(Ct);
        var first = Reads();
        first.ShouldBeGreaterThan(before);
        await _reviews.SweepAsync(Ct);
        await _reviews.SweepAsync(Ct);
        Reads().ShouldBe(first);
        Widget().State.ShouldBe(PrReviewState.Reviewed);

        _clock.Advance(_reviews.MergeReadEvery + TimeSpan.FromSeconds(1));
        await _reviews.SweepAsync(Ct);
        Reads().ShouldBe(first + 1);
        Widget().State.ShouldBe(PrReviewState.Reviewed);
    }

    [Fact]
    public async Task AReadThatKeepsFailingIsAskedAtMostOncePerMergeReadEvery()
    {
        await LeftoverRow();
        _github.OnPullRequestRead = _ => throw new FlightException("gh could not read acme/widget#7: HTTP 500");
        var before = Reads();

        await _reviews.SweepAsync(Ct);
        var first = Reads();
        first.ShouldBeGreaterThan(before);
        await _reviews.SweepAsync(Ct);
        await _reviews.SweepAsync(Ct);
        Reads().ShouldBe(first);

        _clock.Advance(_reviews.MergeReadEvery + TimeSpan.FromSeconds(1));
        await _reviews.SweepAsync(Ct);
        Reads().ShouldBe(first + 1);
        Widget().State.ShouldBe(PrReviewState.Reviewed);
    }
}
