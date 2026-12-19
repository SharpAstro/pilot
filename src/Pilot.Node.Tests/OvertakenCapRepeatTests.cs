using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// Pilot #1761: a PR's fix-cap card that a newer review overtakes, unanswered, closes as superseded, so the next cap on the PR is one
/// decision and starts no second investigator; a cap closed by an allowed round ("a fixer started") followed by another cap is a repeat.
/// </summary>
public sealed class OvertakenCapRepeatTests : PrFixTestsBase
{
    private RepeatDetector Detector => new(_state, new FailureLedger(), _clock);

    /// <summary>Drives the PR to its first held-loop ring by answers, as RingCountTests does.</summary>
    private async Task<CardRow> CappedAsync()
    {
        _clock.Freeze();
        var ring = await RegressedAsync();
        _clock.Advance(TimeSpan.FromMinutes(1));
        return ring;
    }

    private CardRow[] Caps() => [.. _state.Cards(openOnly: false).Where(c => c.Kind == PrReviews.FixCappedKind).OrderBy(c => c.At)];

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ACapOvertakenByANewerReviewAndTheNextCapRaiseNoTask()
    {
        var first = await CappedAsync();

        var head = SomeoneElsePushes("someone else");
        (await Run(Verbs.ReviewPr, "acme/widget#7", "controller")).Error.ShouldBeNull();
        Row.Head.ShouldBe(head);
        await RegressAgainAsync("README.md:1 fifth problem");

        Caps().Length.ShouldBe(2);
        _state.Cards(openOnly: false).Single(c => c.Id == first.Id).Outcome.ShouldNotBeNull().ShouldStartWith(LegCommander.SupersededOutcome);
        Detector.Look().ShouldBeEmpty();
        _state.Cards().ShouldNotContain(c => c.Kind == CardKinds.RepeatTask);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ACapClosedByAnAllowedRoundAndTheNextCapRaiseOneTask()
    {
        var first = await CappedAsync();

        (await Run(Verbs.AllowRound, "acme/widget#7", "controller", "the person allowed one more fix round")).Error.ShouldBeNull();
        var head = FixerPushes("four");
        await _reviews.SweepAsync(Ct);
        Row.Head.ShouldBe(head);
        await RegressAgainAsync("README.md:1 fifth problem");

        var caps = Caps();
        caps.Length.ShouldBe(2);
        _state.Cards(openOnly: false).Single(c => c.Id == first.Id).Outcome.ShouldNotBeNull().ShouldNotStartWith(LegCommander.SupersededOutcome);
        var found = Detector.Look().ShouldHaveSingleItem();
        found.Task.Detail.ShouldNotBeNull().ShouldContain(caps[0].Id);
        found.Task.Detail.ShouldContain(caps[1].Id);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ANewerReviewClosesTheOtherKindsWithTheirOwnOutcomeText()
    {
        var first = await CappedAsync();
        var other = _state.RaiseCard(CardBin.ForYou, PrReviews.PushedUnreviewedKind, Verbs.PrTarget("acme/widget", 7), "pushed, not reviewed");

        SomeoneElsePushes("someone else");
        (await Run(Verbs.ReviewPr, "acme/widget#7", "controller")).Error.ShouldBeNull();

        var closed = _state.Cards(openOnly: false).Single(c => c.Id == other.Id).Outcome.ShouldNotBeNull();
        closed.ShouldNotStartWith(LegCommander.SupersededOutcome);
        closed.ShouldContain("a newer review started");
        _state.Cards(openOnly: false).Single(c => c.Id == first.Id).Outcome.ShouldNotBeNull().ShouldStartWith(LegCommander.SupersededOutcome);
    }
}
