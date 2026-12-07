using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The cap card's words count pushes, not starts (pilot #1734): FixRound counts fixers started, FixPushes the rounds whose fixer's work reached the PR,
/// and a fixer that ended without a push still spends its round, so the card says both numbers.
/// </summary>
public sealed class FixPushCountTests : PrFixTestsBase
{
    private CardRow Capped() => _state.Cards(openOnly: true).Where(c => c.Kind == PrReviews.FixCappedKind).ShouldHaveSingleItem();

    [Fact]
    [Trait("Category", "Slow")] // real git: each fixer's worktree is moved to the head it pushed
    public async Task ThreeFixersThatEachPushReachTheCapAndTheCardSaysThreeOfThreePushed()
    {
        RealGit();
        await Review("acme/widget#7", "changes", "README.md:1 wrong");
        await Round(FixerPushes("one"), "changes", "README.md:1 wrong again");
        await Round(FixerPushes("two"), "changes", "README.md:1 wrong a third time");
        Row.FixPushes.ShouldBe(2);

        await Round(FixerPushes("three"), "changes", "README.md:1 never right");

        Row.FixRound.ShouldBe(3);
        Row.FixPushes.ShouldBe(3);
        var ring = Capped();
        ring.Detail.ShouldNotBeNull().ShouldContain("3 of its 3 fix rounds pushed");
        ring.Summary.ShouldNotBeNull().ShouldContain("3 of its 3 fix rounds pushed");
    }

    [Fact]
    [Trait("Category", "Slow")] // real git: the fixer worktrees, and the second fixer ends with nothing pushed
    public async Task AFixerThatEndedWithoutAPushStillSpendsItsRoundAndTheCardNamesTheRealPushes()
    {
        RealGit();
        await Review("acme/widget#7", "changes", "README.md:1 wrong");
        await Round(FixerPushes("one"), "changes", "README.md:1 wrong again");
        Row.FixRound.ShouldBe(2);
        _state.PutSession(FixerSession(SessionState.Ended));
        await _reviews.SweepAsync(Ct);
        _state.Cards(openOnly: true).ShouldContain(c => c.Kind == PrReviews.FixEndedKind);
        Row.Fixer.ShouldBeNull();
        Row.FixPushes.ShouldBe(1);

        (await Run(Verbs.FixPr, "acme/widget#7", "controller")).Error.ShouldBeNull();
        Row.FixRound.ShouldBe(3);
        await Round(FixerPushes("three"), "changes", "README.md:1 never right");

        Row.FixPushes.ShouldBe(2);
        Capped().Detail.ShouldNotBeNull().ShouldContain("2 of its 3 fix rounds pushed");
    }

    [Fact]
    [Trait("Category", "Slow")] // real git: the fixer worktrees
    public async Task ARowStoredBeforeFixPushesExistedRingsWithWordsThatClaimNoPushCount()
    {
        RealGit();
        await Review("acme/widget#7", "changes", "README.md:1 wrong");
        await Round(FixerPushes("one"), "changes", "README.md:1 wrong again");
        await Round(FixerPushes("two"), "changes", "README.md:1 wrong a third time");
        _state.PutPrReview(Row with { FixPushes = null });
        Row.FixRound.ShouldBe(3);

        await Round(FixerPushes("three"), "changes", "README.md:1 never right");

        Row.FixPushes.ShouldBeNull();
        var ring = Capped();
        ring.Detail.ShouldNotBeNull().ShouldContain("3 fix rounds are used and the review still asks for changes");
        ring.Detail.ShouldNotContain("pushed");
        ring.Summary.ShouldNotBeNull().ShouldNotContain("pushed");
    }

    [Fact]
    [Trait("Category", "Slow")] // real git: the stopped fixer's worktree and the patch saved from it
    public async Task AFixerStoppedByAMovedHeadAddsNoPush()
    {
        RealGit();
        await Review("acme/widget#7", "changes", "README.md:1 wrong");
        await Round(FixerPushes("one"), "changes", "README.md:1 wrong again");
        Row.FixPushes.ShouldBe(1);
        _state.PutSession(FixerSession(SessionState.Working));
        File.WriteAllText(Path.Combine(FixWorktree, "half.txt"), "not committed\n");
        SomeoneElsePushes("the author rebuilt the branch");

        await _reviews.SweepAsync(Ct);

        Row.Fixer.ShouldBeNull();
        Row.FixRound.ShouldBe(1, "its round is given back");
        Row.FixPushes.ShouldBe(1);
    }
}
