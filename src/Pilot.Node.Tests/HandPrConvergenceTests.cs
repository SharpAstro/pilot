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
    private async Task RoundAsync(string head, string[] notAddressed, params string[] findings)
    {
        await _reviews.SweepAsync(Ct);
        Row.Head.ShouldBe(head);
        var earlier = ReviewPoints.ToAnswer(Row.Rounds ?? [], Row.DesignReads == 2);
        var table = EarlierPoints + string.Join("\n", earlier.Select(p => $"| {p.Id} | {(notAddressed.Contains(p.Id) ? "not addressed" : "addressed")} | README.md:1 |")) + "\n\n";
        (await Run(Verbs.PrVerdict, "acme/widget#7", Row.Reviewer, ["changes", table + "Round report.", .. findings])).Error.ShouldBeNull();
    }

    [Fact]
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
    public async Task TheTianwen2900HistoryWithANotBlockingNoteThatComesBackRaisesNoCardAndStartsTheNextFixer()
    {
        await Review("acme/widget#7", "changes", "README.md:1 first problem");
        await RoundAsync(FixerPushes("one"), [], "README.md:1 second problem");
        await RoundAsync(FixerPushes("two"), [], ["README.md:1 must-block: data loss here", "README.md:1 Not blocking. a nit"]);
        Row.Rounds.ShouldNotBeNull().Last().Findings.ShouldContain("## Not blocking\n- README.md:1 Not blocking. a nit");
        await RoundAsync(FixerPushes("three"), [], "README.md:1 fourth problem");
        await RoundAsync(FixerPushes("four"), ["R3.2"], "README.md:1 fifth problem");

        _state.Cards().ShouldNotContain(c => c.Kind == PrReviews.FixCappedKind);
        Fixers.Length.ShouldBe(5);
    }

    [Fact]
    public async Task ANotBlockingFindingGivenBeforeABlockingOneIsNumberedAfterItAndMustStillBeAnswered()
    {
        await Review("acme/widget#7", "changes", "README.md:1 Not blocking. a nit", "README.md:2 a real problem");
        await _reviews.SweepAsync(Ct);
        FixerPushes("one");
        await _reviews.SweepAsync(Ct);

        var brief = _workers.Started.Last(s => !s.Name.Contains("-fix-")).Brief;
        brief.ShouldContain("- R1.1 (blocking): README.md:2 a real problem");
        brief.ShouldContain("- R1.2 (not blocking): README.md:1 Not blocking. a nit");
        var leftOut = EarlierPoints + "| R1.1 | addressed | README.md:1 |\n\n";
        (await Run(Verbs.PrVerdict, "acme/widget#7", Row.Reviewer, "changes", leftOut + "Round report.", "README.md:1 more")).Error.ShouldNotBeNull().ShouldContain("R1.2 is not mentioned");
    }

    [Fact]
    public async Task ASettledPointThatComesBackRingsNamingIt()
    {
        var ring = await RegressedAsync();

        ring.Title.ShouldContain("fix loop held, point R2.1 came back");
        ring.Title.ShouldContain("after 4 rounds");
        Fixers.Length.ShouldBe(3);
    }

    [Fact]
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
    public async Task AReviewWithNoFixerBeforeItSpendsNoFixRoundAgainstAnOpenPoint()
    {
        // vulkan-pdf-viewer#895 (pilot #2297): changes, one fixer round, changes at a head already pushed past (so no fixer may start), then a review
        // asked for again at the newer head.
        await Review("acme/widget#7", "changes", "README.md:1 first problem");
        FixerPushes("one");
        await _reviews.SweepAsync(Ct);
        var pushed = SomeoneElsePushes("by hand");
        var fixers = Fixers.Length;
        await VerdictAsync("README.md:1 second problem");
        Fixers.Length.ShouldBe(fixers, "the head moved, so no fixer starts on the second review");

        (await Run(Verbs.ReviewPr, "acme/widget#7", "controller")).Error.ShouldBeNull();
        Row.Head.ShouldBe(pushed);
        await VerdictAsync("README.md:1 third problem");

        Row.Rounds.ShouldNotBeNull().Select(r => r.AfterFix).ShouldBe([null, true, false]);
        OpenCapped().ShouldBeEmpty();
        Fixers.Length.ShouldBe(fixers + 1);
    }

    /// <summary>The running review's changes verdict: R1.1 not addressed, every other earlier point addressed.</summary>
    private async Task VerdictAsync(string finding)
    {
        var earlier = ReviewPoints.ToAnswer(Row.Rounds ?? [], Row.DesignReads == 2);
        var table = EarlierPoints + string.Join("\n", earlier.Select(p => $"| {p.Id} | {(p.Id == "R1.1" ? "not addressed" : "addressed")} | README.md:1 |")) + "\n\n";
        (await Run(Verbs.PrVerdict, "acme/widget#7", Row.Reviewer, ["changes", table + "Round report.", finding])).Error.ShouldBeNull();
    }

    [Fact]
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
        // The point the first round settled comes back: the rule holds this review without the allowance, so the fixer below starts only because of it.
        var answers = EarlierPoints + string.Join("\n", ReviewPoints.ToAnswer(Row.Rounds ?? [], Row.DesignReads == 2).Select(p => $"| {p.Id} | {(p.Id == "R1.1" ? "not addressed" : "addressed")} | README.md:1 |")) + "\n\n";
        (await Run(Verbs.PrVerdict, "acme/widget#7", Row.Reviewer, ["changes", answers + "Still wrong.", "README.md:1 never right"])).Error.ShouldBeNull();

        Fixers.Skip(before).ShouldHaveSingleItem();
        OpenCapped().ShouldBeEmpty();
    }
}
