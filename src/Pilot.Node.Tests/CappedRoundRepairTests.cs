using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// An open pr-fix-capped card the old flat cap of 3 raised on a PR the rule of #1371 does not hold is released by the sweep (pilot #1936): the
/// card closes with the reason and the fixer goes on. A PR the rule holds keeps its card.
/// </summary>
public sealed class CappedRoundRepairTests : PrFixTestsBase
{
    /// <summary>The row as the old code left it: three fix rounds, its fixer stopped, the flat cap's card ringing.</summary>
    private async Task<string> OldCappedShapeAsync()
    {
        _clock.Freeze();
        await Review("acme/widget#7", "changes", "README.md:1 wrong");
        Fixers.Length.ShouldBe(1);
        var subject = Verbs.PrTarget("acme/widget", 7);
        _state.CloseCardsAbout(subject, "the fixer was stopped", PrReviews.FixStartedKind);
        _clock.Advance(TimeSpan.FromMinutes(1));
        _state.RaiseCard(CardBin.Ring, PrReviews.FixCappedKind, subject, "changes still asked");
        _state.PutPrReview(Row with
        {
            Fixer = null,
            FixerJob = null,
            FixWorktree = null,
            FixRound = 3,
            Raised = [.. Row.Raised, PrReviews.FixCappedKind],
        });
        return subject;
    }

    private CardRow[] OpenCapped() => [.. _state.Cards(openOnly: true).Where(c => c.Kind == PrReviews.FixCappedKind)];

    [Fact]
    public async Task ACardTheOldCapRaisedOnAPrTheRuleDoesNotHoldIsReleasedAndItsFixerStarts()
    {
        await OldCappedShapeAsync();
        var before = Fixers.Length;

        await _reviews.SweepAsync(Ct);

        OpenCapped().ShouldBeEmpty();
        var closed = _state.Cards().Where(c => c.Kind == PrReviews.FixCappedKind).ShouldHaveSingleItem();
        closed.Outcome.ShouldNotBeNull().ShouldContain("#1371");
        closed.Outcome.ShouldContain("still converge");
        Fixers.Skip(before).ShouldHaveSingleItem();
        Row.Raised.ShouldNotContain(PrReviews.FixCappedKind);
    }

    [Fact]
    public async Task ASecondSweepStartsNoOtherFixer()
    {
        await OldCappedShapeAsync();
        await _reviews.SweepAsync(Ct);
        var after = Fixers.Length;

        await _reviews.SweepAsync(Ct);

        Fixers.Length.ShouldBe(after);
    }

    [Fact]
    public async Task ACardOnAPrTheRuleHoldsIsKept()
    {
        await OldCappedShapeAsync();
        _state.PutPrReview(Row with { FixRound = ReviewConvergence.RunawayRounds, Rounds = RunawayHeld() });
        var before = Fixers.Length;

        await _reviews.SweepAsync(Ct);

        Fixers.Length.ShouldBe(before);
        OpenCapped().ShouldHaveSingleItem();
    }
}
