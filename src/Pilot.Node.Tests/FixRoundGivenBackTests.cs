using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A fixer the node stops because someone else moved the PR's head gives its fix round back unless its own commits reached the new head
/// (pilot #1734, tianwen#2677): the cap counts rounds that pushed, so the saved patch's next fixer starts.
/// </summary>
public sealed class FixRoundGivenBackTests : PrFixTestsBase
{
    private string PatchesFolder => Path.Combine(_root, "data", "fix-patches", "acme");

    [Fact]
    [Trait("Category", "Slow")] // real git: the fixer's worktree, the patch saved from it and the next fixer's fresh worktree
    public async Task AFixerStoppedByAMovedHeadThatPushedNothingGivesItsRoundBackAndTheNextFixerStartsWithThePatch()
    {
        RealGit();
        await Review("acme/widget#7", "changes", "README.md:1 wrong");
        await Round(FixerPushes("one"), "changes", "README.md:1 wrong again");
        await Round(FixerPushes("two"), "changes", "README.md:1 wrong a third time");
        Fixers.Length.ShouldBe(3);
        Row.FixRound.ShouldBe(3);
        _state.PutSession(FixerSession(SessionState.Working));
        File.WriteAllText(Path.Combine(FixWorktree, "half.txt"), "not committed\n");
        var moved = SomeoneElsePushes("the author rebuilt the branch");

        await _reviews.SweepAsync(Ct);

        Row.Fixer.ShouldBeNull();
        Row.FixRound.ShouldBe(2);
        var patch = Directory.GetFiles(PatchesFolder, "*.patch").ShouldHaveSingleItem();
        Row.FixCarriedPatch.ShouldBe(patch);
        var card = _state.Cards(openOnly: true).Where(c => c.Kind == PrReviews.FixHeadMovedKind).ShouldHaveSingleItem();
        card.Detail.ShouldNotBeNull().ShouldContain("Its round 3 is given back, so its next fixer is round 3 again");

        (await Run(Verbs.ReviewPr, "acme/widget#7", "controller")).Error.ShouldBeNull();
        Row.Head.ShouldBe(moved);
        Row.FixRound.ShouldBe(2, "the review of the new head carries the lowered count");
        var before = Fixers.Length;
        (await Run(Verbs.PrVerdict, "acme/widget#7", Row.Reviewer, ["changes", AnswersOf(Row) + "Still wrong.", "README.md:1 never right"])).Error.ShouldBeNull();

        var start = Fixers.Skip(before).ShouldHaveSingleItem();
        start.Brief.ShouldContain(patch);
        Row.FixRound.ShouldBe(3);
        _state.Cards().ShouldNotContain(c => c.Kind == PrReviews.FixCappedKind);
    }

    [Fact]
    [Trait("Category", "Slow")] // real git: the fixer's own commit is pushed to a bare origin and someone else's lands on top of it
    public async Task AFixerWhoseOwnCommitReachedTheNewHeadKeepsItsRound()
    {
        RealGit();
        await Review("acme/widget#7", "changes", "README.md:1 wrong");
        var round = Row.FixRound;
        _state.PutSession(FixerSession(SessionState.Working));
        File.WriteAllText(Path.Combine(FixWorktree, "committed.txt"), "the fixer's commit\n");
        PrOrigins.Git(FixWorktree, "add", "committed.txt");
        PrOrigins.Git(FixWorktree, "-c", "user.name=fixer", "-c", "user.email=fixer@example.com", "commit", "-q", "-m", "the fixer's own commit");
        var own = PrOrigins.Git(FixWorktree, "rev-parse", "HEAD");
        PrOrigins.Git(FixWorktree, "push", "-q", "origin", "HEAD:refs/heads/feature/seven", "HEAD:refs/pull/7/head");

        // Someone else builds on the fixer's commit and pushes both the branch and the PR ref.
        var work = Path.Combine(_root, "work-widget");
        PrOrigins.Git(work, "fetch", "-q", "origin", "refs/pull/7/head");
        PrOrigins.Git(work, "reset", "-q", "--hard", own);
        var moved = SomeoneElsePushes("someone else on top of the fixer");
        PrOrigins.Git(work, "push", "-q", "-f", "origin", "HEAD:refs/heads/feature/seven");

        await _reviews.SweepAsync(Ct);

        Row.FixRound.ShouldBe(round);
        var card = _state.Cards(openOnly: true).Where(c => c.Kind == PrReviews.FixHeadMovedKind).ShouldHaveSingleItem();
        card.Detail.ShouldNotBeNull().ShouldContain($"Its round {round} counts: its commits reached the new head");
        card.Detail.ShouldNotContain("given back");
        moved.ShouldNotBe(own);
    }
}
