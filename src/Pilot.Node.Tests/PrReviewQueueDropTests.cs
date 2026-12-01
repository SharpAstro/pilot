using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// pilot #1565: a hand PR the node queued for a <c>pilot review pr</c> verdict that GitHub's merge queue let go unmerged is seen on a later
/// sweep. A first merge-group failure in a test the PR does not touch is queued again once at that head; the same failure after that, and a
/// conflict at once, raise one For-you card naming the reason. A PR still queued, or merged, raises nothing.
/// </summary>
public sealed class PrReviewQueueDropTests : PrReviewTestsBase
{
    private const string Test = "Pilot.Node.Tests.FileJournalTests.EachCompactionKeepsTheJournalAndSnapshotAsBackupsAndOnlyTheLastFew";

    private static string Log() => $"""
        [xUnit.net 00:00:41.52]     {Test} [FAIL]
          Failed {Test} [16 s]
          Error Message:
           Pilot.Node.Tests.SlowTestException : took 16.8 s, over the 15 s limit
          Stack Trace:
             at {Test}() in /_/src/Pilot.Node.Tests/FileJournalTests.cs:line 120
        """;

    private readonly List<CommandRequest> _flights = [];

    private void WireAlerts()
    {
        var failures = new FailureInvestigations(_state, _github, new FailureLedger(), _clock)
        {
            CreateFlight = (command, _) =>
            {
                _flights.Add(command);
                return Task.FromResult(new CommandResult { Seq = 0, Verb = command.Verb, Target = command.Target, Who = command.Who, Ok = true, Made = $"TIA{900 + _flights.Count}" });
            },
        };
        _reviews.Investigations = failures;
        _reviews.Alerts = new FailureAlerts(_state, _github, failures, _clock);
        // The PR touches README.md only; the merge group failed a test the base's latest run failed too.
        _github.PrFiles[7] = ["README.md"];
        _github.FailedRuns[(7, true)] = new FailedRun(6101, "https://github.com/acme/widget/actions/runs/6101", ["slow (windows-latest)"], Log());
        _github.BaseAnswer = new BaseRun(1, false, Log());
    }

    /// <summary>The merge queue lets the widget PR go at its reviewed head, a minute after now, for <paramref name="reason"/>; the next look is due.</summary>
    private void Dropped(string reason)
    {
        _github.Queue = GhAnswers.MergeQueue("dropped", _widgetHead, removedAt: _clock.GetUtcNow().AddMinutes(1), removedReason: reason);
        _clock.Advance(PrReviews.QueueLookEvery + TimeSpan.FromMinutes(1));
    }

    private CardRow[] Drops() => [.. _state.Cards(openOnly: false).Where(c => c.Kind == PrReviews.QueueDroppedKind)];

    [Fact]
    public async Task ADropForAConflictRaisesOneCardAtOnceNamingTheReasonWithMergeAndLeave()
    {
        await ReviewedWidget("approve");
        Row("acme/widget", 7).QueuedAt.ShouldNotBeNull();
        Dropped("MERGE_CONFLICT");

        await _reviews.SweepAsync(Ct);

        var card = Drops().ShouldHaveSingleItem();
        (card.Kind, card.Bin, card.Subject, card.Title).ShouldBe((PrReviews.QueueDroppedKind, CardBin.ForYou, "pr/acme/widget#7", "acme/widget#7 left the merge queue unmerged: merge conflict"));
        card.Detail.ShouldNotBeNull().ShouldContain("bring it up to date first");
        card.Choices.Select(c => (c.Verb, c.Target)).ShouldBe([(Verbs.Merge, "pr/acme/widget#7"), (Verbs.Dismiss, "")]);
        card.Choices[0].Args.ShouldBe([_widgetHead]);
        Row("acme/widget", 7).QueueNote.ShouldNotBeNull().ShouldContain("merge conflict");
        _github.Merged.Count.ShouldBe(1, "only the first queueing: a conflict is never queued again by the node");

        // Acted on: later sweeps raise nothing more for this drop.
        _clock.Advance(PrReviews.QueueLookEvery + TimeSpan.FromMinutes(1));
        await _reviews.SweepAsync(Ct);
        Drops().ShouldHaveSingleItem();
    }

    [Fact]
    public async Task AFirstFailedChecksDropOnATestThePrDoesNotTouchIsQueuedAgainOnceAndASecondAtTheHeadRaisesOneCard()
    {
        WireAlerts();
        await ReviewedWidget("approve");
        var first = Row("acme/widget", 7).QueuedAt.ShouldNotBeNull();
        Dropped("FAILED_CHECKS");

        await _reviews.SweepAsync(Ct);

        _github.Merged.Count.ShouldBe(2, "queued again once at the same head");
        Row("acme/widget", 7).QueuedAt.ShouldNotBeNull().ShouldBeGreaterThan(first);
        Drops().ShouldBeEmpty();
        _state.Cards().ShouldContain(c => c.Kind == FailureAlerts.RetriedKind && c.Subject == "pr/acme/widget#7");

        // The same failure at the same head after the retry: one card, and no third queueing.
        Dropped("FAILED_CHECKS");
        await _reviews.SweepAsync(Ct);

        var card = Drops().ShouldHaveSingleItem();
        card.Title.ShouldBe("acme/widget#7 left the merge queue unmerged: failed checks");
        _github.Merged.Count.ShouldBe(2);
    }

    [Fact]
    public async Task APrStillQueuedOrMergedRaisesNothing()
    {
        WireAlerts();
        await ReviewedWidget("approve");

        _github.Queue = GhAnswers.MergeQueue("queued", _widgetHead);
        _clock.Advance(PrReviews.QueueLookEvery + TimeSpan.FromMinutes(1));
        await _reviews.SweepAsync(Ct);

        _github.Queue = GhAnswers.MergeQueue("dropped", _widgetHead, prState: "MERGED", removedAt: _clock.GetUtcNow(), removedReason: "FAILED_CHECKS");
        _clock.Advance(PrReviews.QueueLookEvery + TimeSpan.FromMinutes(1));
        await _reviews.SweepAsync(Ct);

        Drops().ShouldBeEmpty();
        _github.Merged.Count.ShouldBe(1);
    }
}
