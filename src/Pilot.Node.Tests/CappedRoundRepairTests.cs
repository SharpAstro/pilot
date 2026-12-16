using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A PR the old code capped by a head-moved stop gets its round back (pilot #1734, tianwen#2677): its fixer was stopped by someone else's push
/// and pushed nothing, yet the round stayed spent and the saved patch's fixer never started. The sweep repairs exactly that shape.
/// </summary>
public sealed class CappedRoundRepairTests : PrFixTestsBase
{
    private string PatchFile => Path.Combine(_root, "data", "fix-patches", "acme", "widget-7-test.patch");

    /// <summary>
    /// The row as the old code left it: a round 3 fixer stopped by a head move, its patch carried, the cap card ringing. The head-moved card is rung
    /// after the last start card unless <paramref name="headMoved"/> is false (a cap of rounds that ran out on their own).
    /// </summary>
    private async Task<string> OldCappedShapeAsync(bool headMoved = true, int? fixPushes = null)
    {
        _clock.Freeze();
        await Review("acme/widget#7", "changes", "README.md:1 wrong");
        Fixers.Length.ShouldBe(1);
        Directory.CreateDirectory(Path.GetDirectoryName(PatchFile).ShouldNotBeNull());
        File.WriteAllText(PatchFile, "diff --git a/x b/x\n");
        var subject = Verbs.PrTarget("acme/widget", 7);
        _state.CloseCardsAbout(subject, "the fixer was stopped", PrReviews.FixStartedKind);
        _clock.Advance(TimeSpan.FromMinutes(1));
        if (headMoved)
        {
            _state.RaiseCard(CardBin.ForYou, PrReviews.FixHeadMovedKind, subject, "the head moved under the fixer");
            _clock.Advance(TimeSpan.FromMinutes(1));
        }
        _state.RaiseCard(CardBin.Ring, PrReviews.FixCappedKind, subject, "changes still asked");
        _state.PutPrReview(Row with
        {
            Fixer = null,
            FixerJob = null,
            FixWorktree = null,
            FixRound = PrReviews.MaxFixRounds,
            FixPushes = fixPushes,
            FixCarriedPatch = PatchFile,
            FixCarriedPatchBase = Row.Head,
            Raised = [.. Row.Raised, PrReviews.FixCappedKind],
        });
        return subject;
    }

    private CardRow[] OpenCapped() => [.. _state.Cards(openOnly: true).Where(c => c.Kind == PrReviews.FixCappedKind)];

    [Fact]
    public async Task ARowCappedByAHeadMovedStopGetsItsRoundBackAndItsFixerStartsWithThePatch()
    {
        await OldCappedShapeAsync();
        var before = Fixers.Length;

        await _reviews.SweepAsync(Ct);

        OpenCapped().ShouldBeEmpty();
        var closed = _state.Cards().Where(c => c.Kind == PrReviews.FixCappedKind).ShouldHaveSingleItem();
        closed.Outcome.ShouldNotBeNull().ShouldContain("so the round is given back");
        closed.Outcome.ShouldContain("widget-7-test.patch");
        var start = Fixers.Skip(before).ShouldHaveSingleItem();
        start.Brief.ShouldContain(PatchFile);
        Row.FixRound.ShouldBe(PrReviews.MaxFixRounds);
        Row.FixCarriedPatch.ShouldBeNull();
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
    public async Task ACapOfRoundsThatRanOutOnTheirOwnIsLeftAsItIs()
    {
        await OldCappedShapeAsync(headMoved: false);
        var before = Fixers.Length;

        await _reviews.SweepAsync(Ct);

        Fixers.Length.ShouldBe(before);
        OpenCapped().ShouldHaveSingleItem();
        Row.FixRound.ShouldBe(PrReviews.MaxFixRounds);
        Row.FixCarriedPatch.ShouldBe(PatchFile);
    }

    [Fact]
    public async Task ARowThatCountsPushesIsLeftAsItIs()
    {
        await OldCappedShapeAsync(fixPushes: 2);
        var before = Fixers.Length;

        await _reviews.SweepAsync(Ct);

        Fixers.Length.ShouldBe(before);
        OpenCapped().ShouldHaveSingleItem();
        Row.FixRound.ShouldBe(PrReviews.MaxFixRounds);
    }
}
