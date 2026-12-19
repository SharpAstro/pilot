using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A hand PR's fix rounds are held by the rule of #1371 (ReviewConvergence over the PR's stored rounds), not by a flat count (pilot #1936):
/// FITS.Lib#18 went past three fix rounds because every round settled the earlier points. The Untouched reason is HandPrUntouchedTests'.
/// </summary>
public sealed class HandPrConvergenceTests : PrFixTestsBase
{
    private CardRow[] OpenCapped() => [.. _state.Cards(openOnly: true).Where(c => c.Kind == PrReviews.FixCappedKind)];

    /// <summary>A review at <paramref name="head"/> whose table calls the points in <paramref name="notAddressed"/> not addressed and every other earlier point addressed.</summary>
    private async Task RoundAsync(string head, string[] notAddressed, string finding)
    {
        await _reviews.SweepAsync(Ct);
        Row.Head.ShouldBe(head);
        var earlier = ReviewPoints.ToAnswer(Row.Rounds ?? [], Row.DesignReads == 2);
        var table = EarlierPoints + string.Join("\n", earlier.Select(p => $"| {p.Id} | {(notAddressed.Contains(p.Id) ? "not addressed" : "addressed")} | README.md:1 |")) + "\n\n";
        (await Run(Verbs.PrVerdict, "acme/widget#7", Row.Reviewer, "changes", table + "Round report.", finding)).Error.ShouldBeNull();
    }

    [Fact]
    [Trait("Category", "Slow")] // five fixers, each pushing and reviewed again: over 5 s on a loaded machine
    public async Task TheFitsLib18HistoryGoesPastThreeFixRoundsWithNoCard()
    {
        await Review("acme/widget#7", "changes", "README.md:1 first problem");
        // Each new point is answered addressed by the next round or the one after: the loop converges, so it is never held.
        await RoundAsync(FixerPushes("one"), [], "README.md:1 second problem");
        await RoundAsync(FixerPushes("two"), ["R2.1"], "README.md:1 third problem");
        await RoundAsync(FixerPushes("three"), ["R3.1"], "README.md:1 fourth problem");
        Fixers.Length.ShouldBe(4);
        await RoundAsync(FixerPushes("four"), [], "README.md:1 fifth problem");

        Fixers.Length.ShouldBe(5, "a fifth fixer starts");
        Row.FixRound.ShouldBe(5);
        _state.Cards().ShouldNotContain(c => c.Kind == PrReviews.FixCappedKind);
    }

    [Fact]
    [Trait("Category", "Slow")] // three fixers, each pushing and reviewed again
    public async Task ASettledPointThatComesBackRingsNamingIt()
    {
        var ring = await RegressedAsync();

        ring.Title.ShouldContain("fix loop held, point R2.1 came back");
        ring.Title.ShouldContain("after 4 rounds");
        Fixers.Length.ShouldBe(3);
    }

    [Fact]
    [Trait("Category", "Slow")] // two fixers, each pushing and reviewed again
    public async Task ABlockingPointStillOpenAfterTwoFixRoundsRingsNamingIt()
    {
        await Review("acme/widget#7", "changes", "README.md:1 first problem");
        await RoundAsync(FixerPushes("one"), ["R1.1"], "README.md:1 second problem");
        Fixers.Length.ShouldBe(2);
        _state.Cards().ShouldNotContain(c => c.Kind == PrReviews.FixCappedKind);

        await RoundAsync(FixerPushes("two"), ["R1.1"], "README.md:1 third problem");

        Fixers.Length.ShouldBe(2);
        OpenCapped().ShouldHaveSingleItem().Title.ShouldContain("point R1.1 is still open");
    }

    [Fact]
    [Trait("Category", "Slow")] // seven fixers, each pushing and reviewed again
    public async Task TheEightRoundGuardRingsNamingTheGuardWhateverTheAnswers()
    {
        await Review("acme/widget#7", "changes", "README.md:1 problem 1");
        for (var n = 2; n < ReviewConvergence.RunawayRounds; n++)
        {
            await RoundAsync(FixerPushes($"fix {n}"), [], $"README.md:1 problem {n}");
            OpenCapped().ShouldBeEmpty();
        }

        await RoundAsync(FixerPushes("last"), [], "README.md:1 problem 8");

        OpenCapped().ShouldHaveSingleItem().Title.ShouldContain("the 8-round guard");
        Fixers.Length.ShouldBe(ReviewConvergence.RunawayRounds - 1);
    }

    [Fact]
    [Trait("Category", "Slow")] // three fixers, each pushing and reviewed again
    public async Task AllowOneMoreFixRoundStartsExactlyOneFixerASecondPressIsRefusedAndTheSameReasonRingsAgain()
    {
        await RegressedAsync();

        (await Run(Verbs.AllowRound, "acme/widget#7", "controller", "the person allowed one more fix round")).Error.ShouldBeNull();

        Fixers.Length.ShouldBe(4);
        OpenCapped().ShouldBeEmpty();
        (await Run(Verbs.AllowRound, "acme/widget#7", "controller")).Error.ShouldNotBeNull().ShouldContain("nothing to allow");
        Fixers.Length.ShouldBe(4);

        var head = FixerPushes("four");
        await _reviews.SweepAsync(Ct);
        Row.Head.ShouldBe(head);
        await RegressAgainAsync("README.md:1 fifth problem");

        Fixers.Length.ShouldBe(4);
        var again = OpenCapped().ShouldHaveSingleItem();
        again.Title.ShouldContain("point R1.1 came back");
        again.Title.ShouldContain("after 5 rounds");
    }

    [Fact]
    [Trait("Category", "Slow")] // real git: the stopped fixer's worktree and the patch saved from it
    public async Task ARoundGivenBackBecauseSomeoneElsePushedCostsNothing()
    {
        RealGit();
        await RegressedAsync();
        (await Run(Verbs.AllowRound, "acme/widget#7", "controller", "the person allowed one more fix round")).Error.ShouldBeNull();
        Row.FixRound.ShouldBe(4);
        _state.PutSession(FixerSession(SessionState.Working));
        File.WriteAllText(Path.Combine(FixWorktree, "half.txt"), "not committed\n");
        var moved = SomeoneElsePushes("the author rebuilt the branch");

        await _reviews.SweepAsync(Ct);

        Row.Fixer.ShouldBeNull();
        Row.FixRound.ShouldBe(3, "the round is given back");
        PrReviews.FixHold(Row).ShouldBeNull("the allowance is unused again, so nothing is held");
        OpenCapped().ShouldBeEmpty();

        (await Run(Verbs.ReviewPr, "acme/widget#7", "controller")).Error.ShouldBeNull();
        Row.Head.ShouldBe(moved);
        var before = Fixers.Length;
        (await Run(Verbs.PrVerdict, "acme/widget#7", Row.Reviewer, ["changes", AnswersOf(Row) + "Still wrong.", "README.md:1 never right"])).Error.ShouldBeNull();

        Fixers.Skip(before).ShouldHaveSingleItem();
        OpenCapped().ShouldBeEmpty();
    }
}
