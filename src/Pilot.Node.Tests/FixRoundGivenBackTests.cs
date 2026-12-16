using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A fixer the node stops because someone else moved the PR's head gives its fix round back unless its own commits reached the new head
/// (pilot #1734, tianwen#2677): a round whose fixer pushed nothing of its own is given back, so the saved patch's next fixer starts.
/// </summary>
public sealed class FixRoundGivenBackTests : PrFixTestsBase
{
    private string PatchesFolder => Path.Combine(_root, "data", "fix-patches", "acme");

    private string Work => Path.Combine(_root, "work-widget");

    /// <summary>The fixer commits a new file in its worktree and does not push it; returns the commit.</summary>
    private string FixerCommits(string message)
    {
        File.WriteAllText(Path.Combine(FixWorktree, $"{Guid.NewGuid():N}.txt"), message + "\n");
        PrOrigins.Git(FixWorktree, "add", "-A");
        PrOrigins.Git(FixWorktree, "-c", "user.name=fixer", "-c", "user.email=fixer@example.com", "commit", "-q", "-m", message);
        return PrOrigins.Git(FixWorktree, "rev-parse", "HEAD");
    }

    /// <summary>The fixer commits and pushes the PR's branch and its pull ref, as GitHub moves both; returns the commit.</summary>
    private string FixerCommitsAndPushes(string message)
    {
        var commit = FixerCommits(message);
        PrOrigins.Git(FixWorktree, "push", "-q", "origin", "HEAD:refs/heads/feature/seven", "HEAD:refs/pull/7/head");
        return commit;
    }

    /// <summary>Someone else builds a commit on <paramref name="onto"/> and pushes the branch and the pull ref; returns the new head.</summary>
    private string SomeoneElseBuildsOn(string onto, string what)
    {
        PrOrigins.Git(Work, "fetch", "-q", "origin", "refs/pull/7/head");
        PrOrigins.Git(Work, "reset", "-q", "--hard", onto);
        var moved = SomeoneElsePushes(what);
        PrOrigins.Git(Work, "push", "-q", "-f", "origin", "HEAD:refs/heads/feature/seven");
        return moved;
    }

    /// <summary>
    /// The clone's remote-tracking branch is put at the PR's head the fixer works on, as a fetch of the branch leaves it on GitHub, where the branch
    /// moves with the head (the fixture moves only refs/pull/7/head). A fixer folder at that head then holds nothing past a remote branch.
    /// </summary>
    private void TrackTheBranchAtThePrHead() =>
        PrOrigins.Git(WidgetClone, "fetch", "-q", "origin", "+refs/pull/7/head:refs/remotes/origin/feature/seven");

    /// <summary>Git refuses every <c>worktree remove</c> until the test lifts the intercept: the fixer's folder will not go.</summary>
    private void HoldTheWorktree() =>
        _testGit.Intercept = (args, _) => args is ["worktree", "remove", ..] ? new GitRun(1, "", "fatal: refusing to remove for the test") : null;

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
        var own = FixerCommitsAndPushes("the fixer's own commit");
        var moved = SomeoneElseBuildsOn(own, "someone else on top of the fixer");

        await _reviews.SweepAsync(Ct);

        Row.FixRound.ShouldBe(round);
        Row.FixPushes.ShouldBe(1, "the round whose own commit reached the head counts as pushed");
        var card = _state.Cards(openOnly: true).Where(c => c.Kind == PrReviews.FixHeadMovedKind).ShouldHaveSingleItem();
        card.Detail.ShouldNotBeNull().ShouldContain($"Its round {round} counts: its commits reached the new head");
        card.Detail.ShouldNotContain("given back");
        moved.ShouldNotBe(own);
    }

    [Fact]
    [Trait("Category", "Slow")] // real git: a pushed commit, a later one not pushed, and someone else's push on the first
    public async Task AFixerThatPushedAndThenCommittedAgainKeepsItsRound()
    {
        RealGit();
        await Review("acme/widget#7", "changes", "README.md:1 wrong");
        var round = Row.FixRound;
        var pushes = Row.FixPushes.ShouldNotBeNull();
        _state.PutSession(FixerSession(SessionState.Working));
        var pushed = FixerCommitsAndPushes("the fixer's pushed commit");
        FixerCommits("the fixer's next commit, not pushed yet");
        SomeoneElseBuildsOn(pushed, "someone else on top of the fixer's push");

        await _reviews.SweepAsync(Ct);

        Row.Fixer.ShouldBeNull();
        Row.FixRound.ShouldBe(round, "the commit it pushed is on its own line below its HEAD, and it reached the new head");
        Row.FixPushes.ShouldBe(pushes + 1);
        _state.Cards(openOnly: true).Where(c => c.Kind == PrReviews.FixHeadMovedKind).ShouldHaveSingleItem()
            .Detail.ShouldNotBeNull().ShouldContain($"Its round {round} counts: its commits reached the new head");
    }

    [Fact]
    [Trait("Category", "Slow")] // real git: a merge of someone else's commit into the fixer's worktree, and a head built on that commit alone
    public async Task AFixerThatMergedInSomeoneElsesCommitButPushedNothingGivesItsRoundBack()
    {
        RealGit();
        await Review("acme/widget#7", "changes", "README.md:1 wrong");
        var round = Row.FixRound.ShouldNotBeNull();
        var pushes = Row.FixPushes;
        _state.PutSession(FixerSession(SessionState.Working));
        FixerCommits("the fixer's own commit, never pushed");
        var theirs = SomeoneElsePushes("someone else's commit");
        PrOrigins.Git(FixWorktree, "fetch", "-q", "origin", "refs/pull/7/head");
        PrOrigins.Git(FixWorktree, "-c", "user.name=fixer", "-c", "user.email=fixer@example.com", "merge", "-q", "--no-ff", "--no-edit", theirs);
        var moved = SomeoneElsePushes("someone else again, on their own commit");
        PrOrigins.Git(Work, "push", "-q", "-f", "origin", "HEAD:refs/heads/feature/seven");
        PrOrigins.Git(FixWorktree, "fetch", "-q", "origin", "refs/pull/7/head");
        // Their commit is past the reviewed head and in both histories: a reading by merge base alone took this for the fixer's push.
        PrOrigins.Git(FixWorktree, "merge-base", "HEAD", moved).ShouldBe(theirs);

        await _reviews.SweepAsync(Ct);

        Row.Fixer.ShouldBeNull();
        Row.FixRound.ShouldBe(round - 1, "their commit is only the second parent of the fixer's merge, so nothing of the fixer's own line reached the head");
        Row.FixPushes.ShouldBe(pushes);
        _state.Cards(openOnly: true).Where(c => c.Kind == PrReviews.FixHeadMovedKind).ShouldHaveSingleItem()
            .Detail.ShouldNotBeNull().ShouldContain($"Its round {round} is given back");
    }

    [Fact]
    [Trait("Category", "Slow")] // real git: a clean fixer worktree that git is told not to remove for two sweeps, then lets go
    public async Task AFolderThatCannotBeRemovedIsNotCountedTwiceAcrossSweeps()
    {
        RealGit();
        await Review("acme/widget#7", "changes", "README.md:1 wrong");
        await Round(FixerPushes("one"), "changes", "README.md:1 wrong again");
        Row.FixRound.ShouldBe(2);
        var pushes = Row.FixPushes;
        _state.PutSession(FixerSession(SessionState.Working));
        TrackTheBranchAtThePrHead();
        SomeoneElsePushes("the author rebuilt the branch");
        HoldTheWorktree();

        await _reviews.SweepAsync(Ct);
        await _reviews.SweepAsync(Ct);

        // The folder holds nothing past a remote branch, so the node tried to remove it, was refused and said so on a Handled line (born closed);
        // the fixer stays on the row.
        _state.Cards().ShouldContain(c => c.Kind == PrReviews.FixLeftKind);
        _state.Cards(openOnly: true).ShouldContain(c => c.Kind == PrReviews.FixHeadMovedKind && c.Detail.ShouldNotBeNull().Contains("Its round 2 is counted once its worktree is gone"));
        Row.Fixer.ShouldNotBeNull();
        Row.FixRound.ShouldBe(2);
        Row.FixPushes.ShouldBe(pushes);

        _testGit.Intercept = null;
        await _reviews.SweepAsync(Ct);

        Row.Fixer.ShouldBeNull();
        Row.FixRound.ShouldBe(1, "given back once");
        Row.FixPushes.ShouldBe(pushes);
    }

    [Fact]
    [Trait("Category", "Slow")] // real git: the fixer's pushed commit under someone else's, and a worktree git is told not to remove for two sweeps
    public async Task AFolderThatCannotBeRemovedCountsItsPushOnceAcrossSweeps()
    {
        RealGit();
        await Review("acme/widget#7", "changes", "README.md:1 wrong");
        var round = Row.FixRound;
        var pushes = Row.FixPushes.ShouldNotBeNull();
        _state.PutSession(FixerSession(SessionState.Working));
        SomeoneElseBuildsOn(FixerCommitsAndPushes("the fixer's own commit"), "someone else on top of the fixer");
        HoldTheWorktree();

        await _reviews.SweepAsync(Ct);
        await _reviews.SweepAsync(Ct);

        _state.Cards().ShouldContain(c => c.Kind == PrReviews.FixLeftKind);
        Row.Fixer.ShouldNotBeNull();
        Row.FixRound.ShouldBe(round);
        Row.FixPushes.ShouldBe(pushes, "not counted while the fixer is still on the row");

        _testGit.Intercept = null;
        await _reviews.SweepAsync(Ct);
        await _reviews.SweepAsync(Ct);

        Row.Fixer.ShouldBeNull();
        Row.FixRound.ShouldBe(round);
        Row.FixPushes.ShouldBe(pushes + 1, "counted exactly once, by the sweep that ended it");
    }

    [Fact]
    [Trait("Category", "Slow")] // real git: the fixer's worktree and the PR ref moved under it
    public async Task RoundOneOnSomeoneElsesPrStaysSpentSoTheNextChangesVerdictStartsAFixerWithoutANewPress()
    {
        RealGit();
        _github.Login = "controller";
        await Review("acme/widget#7", "changes", "README.md:1 wrong");
        (await Run(Verbs.FixPr, "acme/widget#7", "controller")).Error.ShouldBeNull();
        Row.FixRound.ShouldBe(1);
        _state.PutSession(FixerSession(SessionState.Working));
        var moved = SomeoneElsePushes("the author pushed while the fixer worked");

        await _reviews.SweepAsync(Ct);

        Row.Fixer.ShouldBeNull();
        Row.FixRound.ShouldBe(1, "a round above 0 is how the node remembers Fix it was chosen on someone else's PR");
        _state.Cards(openOnly: true).Where(c => c.Kind == PrReviews.FixHeadMovedKind).ShouldHaveSingleItem()
            .Detail.ShouldNotBeNull().ShouldContain("stays spent");

        (await Run(Verbs.ReviewPr, "acme/widget#7", "controller")).Error.ShouldBeNull();
        Row.Head.ShouldBe(moved);
        var before = Fixers.Length;
        (await Run(Verbs.PrVerdict, "acme/widget#7", Row.Reviewer, ["changes", AnswersOf(Row) + "Still wrong.", "README.md:1 never right"])).Error.ShouldBeNull();

        Fixers.Length.ShouldBe(before + 1);
        _state.Cards(openOnly: true).ShouldNotContain(c => c.Kind == PrReviews.FixOfferKind);
    }
}
