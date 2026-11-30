using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A fixer stopped because someone else moved the PR's head leaves a patch, a clean worktree and no held PR, and the patch is carried to the PR's
/// next fixer (pilot #1513, tianwen#2593). Real git: the worktree, the diff and its base are git's.
/// </summary>
public sealed class FixerPatchCarryTests : PrFixTestsBase
{
    private string PatchesFolder => Path.Combine(_root, "data", "fix-patches", "acme");

    private CardRow? HeldCard() => _state.Cards(openOnly: true).SingleOrDefault(c => c.Kind == PrReviews.FixerWorkHeldKind);

    private void FixerLeavesACommitAndAFile(bool commit = true)
    {
        if (commit)
        {
            File.WriteAllText(Path.Combine(FixWorktree, "committed.txt"), "the fixer's commit\n");
            PrOrigins.Git(FixWorktree, "add", "committed.txt");
            PrOrigins.Git(FixWorktree, "-c", "user.name=fixer", "-c", "user.email=fixer@example.com", "commit", "-q", "-m", "the fixer's own commit");
        }
        File.WriteAllText(Path.Combine(FixWorktree, "half.txt"), "not committed\n");
    }

    private void GreenAndQueueing(string head)
    {
        _github.Prs["acme/widget#7"] = _github.Prs["acme/widget#7"] with { Draft = false };
        _github.Queue = GhAnswers.MergeQueue("idle", head);
        _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Passing, 1, 1);
    }

    /// <summary>The fixer works, leaves a commit and a file, and someone else moves the head; the sweep stops it. Returns the reviewed head and the new one.</summary>
    private async Task<(string Reviewed, string Moved)> HeadMovesUnderTheFixerAsync(bool commit = true)
    {
        await Review("acme/widget#7", "changes", "README.md:1 wrong");
        var reviewed = Row.Head;
        _state.PutSession(FixerSession(SessionState.Working));
        FixerLeavesACommitAndAFile(commit);
        var moved = SomeoneElsePushes("the author rebuilt the branch");
        await _reviews.SweepAsync(Ct);
        return (reviewed, moved);
    }

    [Fact]
    [Trait("Category", "Slow")] // real git: a worktree with a commit and an untracked file, the diff against the reviewed head and the removal
    public async Task AHeadMovedUnderTheFixerLeavesAPatchOnTheReviewedHeadNoWorktreeAndNoHeldPr()
    {
        RealGit();
        var (reviewed, moved) = await HeadMovesUnderTheFixerAsync();

        Row.Fixer.ShouldBeNull();
        Directory.Exists(FixWorktree).ShouldBeFalse();
        var patch = Directory.GetFiles(PatchesFolder, "*.patch").ShouldHaveSingleItem();
        Path.GetFileName(patch).ShouldStartWith($"widget-7-{CommitRefs.Short(reviewed)}-");
        var text = File.ReadAllText(patch);
        text.ShouldContain(reviewed);
        text.ShouldContain("committed.txt");
        text.ShouldContain("half.txt");
        var card = _state.Cards(openOnly: true).Where(c => c.Kind == PrReviews.FixHeadMovedKind).ShouldHaveSingleItem();
        card.Detail.ShouldNotBeNull().ShouldContain(patch);
        card.Detail.ShouldContain("not held");
        Row.FixLeftWorktree.ShouldBeNull();
        Row.FixCarriedPatch.ShouldBe(patch);

        // A passing review of the new head with green checks: two sweeps queue the PR and no held card rings.
        (await Run(Verbs.ReviewPr, "acme/widget#7", "controller")).Error.ShouldBeNull();
        Row.Head.ShouldBe(moved);
        (await Run(Verbs.PrVerdict, "acme/widget#7", Row.Reviewer, ["approve", AnswersOf(Row) + "Fine."])).Error.ShouldBeNull();
        GreenAndQueueing(moved);
        await _reviews.SweepAsync(Ct);
        await _reviews.SweepAsync(Ct);

        HeldCard().ShouldBeNull();
        _state.Cards().ShouldNotContain(c => c.Kind == PrReviews.FixerWorkHeldKind);
        _github.Merged.ShouldHaveSingleItem().Number.ShouldBe(7);
    }

    [Fact]
    [Trait("Category", "Slow")] // real git: the worktree is kept when the patch cannot be written
    public async Task WhenThePatchCannotBeWrittenTheWorktreeIsKeptAndOneHeldCardRings()
    {
        RealGit();
        // The patch folder's parent is a file, so no folder can be made under it.
        Directory.CreateDirectory(Path.Combine(_root, "data"));
        File.WriteAllText(Path.Combine(_root, "data", "fix-patches"), "in the way");
        // Only an uncommitted file is left, so the hold has nothing to push and rings.
        var (_, moved) = await HeadMovesUnderTheFixerAsync(commit: false);

        Directory.Exists(FixWorktree).ShouldBeTrue();
        File.Exists(Path.Combine(FixWorktree, "half.txt")).ShouldBeTrue();
        Row.FixCarriedPatch.ShouldBeNull();
        var movedCard = _state.Cards(openOnly: true).Where(c => c.Kind == PrReviews.FixHeadMovedKind).ShouldHaveSingleItem();
        movedCard.Detail.ShouldNotBeNull().ShouldContain("no patch could be saved");

        (await Run(Verbs.ReviewPr, "acme/widget#7", "controller")).Error.ShouldBeNull();
        Row.Head.ShouldBe(moved);
        (await Run(Verbs.PrVerdict, "acme/widget#7", Row.Reviewer, ["approve", AnswersOf(Row) + "Fine."])).Error.ShouldBeNull();
        GreenAndQueueing(moved);
        await _reviews.SweepAsync(Ct);
        await _reviews.SweepAsync(Ct);

        HeldCard().ShouldNotBeNull($"cards: {string.Join(" | ", _state.Cards().Select(c => $"{c.Kind} {c.Detail}"))}; row: left={Row.FixLeftWorktree} wt={Row.FixWorktree} fixer={Row.Fixer} head={Row.Head} note={Row.QueueNote}");
        _state.Cards(openOnly: true).Count(c => c.Kind == PrReviews.FixerWorkHeldKind).ShouldBe(1);
    }

    [Fact]
    [Trait("Category", "Slow")] // real git: the patch is written from a real worktree that git is then told not to remove
    public async Task WhenThePatchIsSavedButTheFolderCannotBeRemovedThePatchIsCarriedAndTheHoldRingsOnce()
    {
        RealGit();
        // git refuses the removal (not as a held file, so no retry wait): the patch is already written by then.
        _testGit.Intercept = (args, _) => args is ["worktree", "remove", ..] ? new GitRun(1, "", "fatal: refusing to remove for the test") : null;
        // Only an uncommitted file is left, so the hold has nothing to push and rings.
        var (reviewed, moved) = await HeadMovesUnderTheFixerAsync(commit: false);

        Directory.Exists(FixWorktree).ShouldBeTrue();
        var patch = Directory.GetFiles(PatchesFolder, "*.patch").ShouldHaveSingleItem();
        File.ReadAllText(patch).ShouldContain("half.txt");
        Row.FixCarriedPatch.ShouldBe(patch);
        Row.FixCarriedPatchBase.ShouldBe(reviewed);
        var movedCard = _state.Cards(openOnly: true).Where(c => c.Kind == PrReviews.FixHeadMovedKind).ShouldHaveSingleItem();
        movedCard.Detail.ShouldNotBeNull().ShouldContain(patch);
        movedCard.Detail.ShouldContain("could not be removed");
        movedCard.Summary.ShouldNotBeNull().ShouldContain("could not be removed");

        // The work is still in the folder, so the hold rings about it, once, across further sweeps. git removes folders again from here
        // (the review of the new head takes down its own worktree).
        _testGit.Intercept = null;
        (await Run(Verbs.ReviewPr, "acme/widget#7", "controller")).Error.ShouldBeNull();
        Row.Head.ShouldBe(moved);
        (await Run(Verbs.PrVerdict, "acme/widget#7", Row.Reviewer, ["approve", AnswersOf(Row) + "Fine."])).Error.ShouldBeNull();
        GreenAndQueueing(moved);
        await _reviews.SweepAsync(Ct);
        await _reviews.SweepAsync(Ct);
        HeldCard().ShouldNotBeNull();
        _state.Cards(openOnly: true).Count(c => c.Kind == PrReviews.FixerWorkHeldKind).ShouldBe(1);
    }

    [Fact]
    [Trait("Category", "Slow")] // real git: the next fixer's worktree is a fresh one at the new head
    public async Task TheNextFixersBriefNamesThePatchAndHowToApplyIt()
    {
        RealGit();
        var (reviewed, moved) = await HeadMovesUnderTheFixerAsync();
        var patch = Row.FixCarriedPatch.ShouldNotBeNull();
        (await Run(Verbs.ReviewPr, "acme/widget#7", "controller")).Error.ShouldBeNull();
        Row.Head.ShouldBe(moved);
        var before = Fixers.Length;
        // The changes verdict starts the next fixer itself.
        (await Run(Verbs.PrVerdict, "acme/widget#7", Row.Reviewer, ["changes", AnswersOf(Row) + "Still wrong.", "README.md:1 wrong"])).Error.ShouldBeNull();

        var start = Fixers.Skip(before).ShouldHaveSingleItem();
        start.Brief.ShouldContain(patch);
        start.Brief.ShouldContain(CommitRefs.Short(reviewed));
        start.Brief.ShouldContain("git apply --3way");
        start.Brief.ShouldContain("leave the patch file where it is");
        Row.FixCarriedPatch.ShouldBeNull();
        File.Exists(patch).ShouldBeTrue();
    }

    [Fact]
    [Trait("Category", "Slow")] // real git: the hold, the patch, the removal and the new worktree
    public async Task HandItToANewFixerSavesThePatchRemovesTheFolderAndStartsAFixerWhoseBriefNamesIt()
    {
        RealGit();
        await Review("acme/widget#7", "changes", "README.md:1 wrong");
        _state.PutPrReview(Row with { Fixer = null, FixerJob = null });
        File.WriteAllText(Path.Combine(FixWorktree, "half.txt"), "not committed\n");
        var before = Fixers.Length;

        var result = await Run(Verbs.KeepFixPatch, "acme/widget#7", "person", PrReviews.HandOnArg);

        result.Error.ShouldBeNull();
        var patch = Directory.GetFiles(PatchesFolder, "*.patch").ShouldHaveSingleItem();
        File.ReadAllText(patch).ShouldContain("half.txt");
        var start = Fixers.Skip(before).ShouldHaveSingleItem();
        start.Brief.ShouldContain(patch);
        Directory.Exists(FixWorktree).ShouldBeTrue("the new fixer works in a fresh worktree of the same plane");
        File.Exists(Path.Combine(FixWorktree, "half.txt")).ShouldBeFalse("the fresh worktree is at the PR's head, without the leftover");
        Row.Fixer.ShouldNotBeNull();
        Row.FixCarriedPatch.ShouldBeNull();
    }

    [Fact]
    [Trait("Category", "Slow")] // real git: the hold on a worktree with a file
    public async Task HandItToANewFixerIsNotOfferedWhenTheReviewLeftNothingToFix()
    {
        RealGit();
        await Review("acme/widget#7", "changes", "README.md:1 wrong");
        _state.PutPrReview(Row with { Verdict = "approve", Findings = [], Fixer = null, FixerJob = null, FixWorktree = null, FixWorktreeBorrowed = null, FixDetached = null });
        File.WriteAllText(Path.Combine(FixWorktree, "half.txt"), "not committed\n");
        GreenAndQueueing(Row.Head);
        await _reviews.SweepAsync(Ct);
        await _reviews.SweepAsync(Ct);

        HeldCard().ShouldNotBeNull().Choices.Select(c => c.Label).ShouldBe([PrReviews.KeepPatchLabel]);

        var refused = await Run(Verbs.KeepFixPatch, "acme/widget#7", "person", PrReviews.HandOnArg);

        refused.Error.ShouldNotBeNull().ShouldContain("no fixer starts");
        File.Exists(Path.Combine(FixWorktree, "half.txt")).ShouldBeTrue();
    }
}
