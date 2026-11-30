using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The held-fixer-work card of a folder git can read offers Keep as a patch (pilot #1513, tianwen#2593): the work goes to a patch file
/// in the node's data folder and the node's own fix worktree is removed, so the PR is no longer held. Real git: a diff and a worktree are git's.
/// </summary>
public sealed class FixerWorkPatchTests : PrFixTestsBase
{
    private string Other => Path.Combine(WidgetClone, ".claude", "worktrees", "other-seven");

    private string PatchesFolder => Path.Combine(_root, "data", "fix-patches", "acme");

    private void GreenAndQueueing(string head)
    {
        _github.Prs["acme/widget#7"] = _github.Prs["acme/widget#7"] with { Draft = false };
        _github.Queue = GhAnswers.MergeQueue("idle", head);
        _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Passing, 1, 1);
    }

    private void PassedWithNoFixerOnTheRow() =>
        _state.PutPrReview(Row with { Verdict = "approve", Findings = [], Fixer = null, FixerJob = null, FixWorktree = null, FixWorktreeBorrowed = null, FixDetached = null });

    private CardRow? HeldCard() => _state.Cards(openOnly: true).SingleOrDefault(c => c.Kind == PrReviews.FixerWorkHeldKind);

    /// <summary>A fixer left one changed tracked file and one untracked file in the folder; the PR passed with no fixer on its row; checks are green.</summary>
    private async Task HoldWithTwoFilesAsync(string folder)
    {
        File.AppendAllText(Path.Combine(folder, "README.md"), "changed by the fixer\n");
        File.WriteAllText(Path.Combine(folder, "half.txt"), "not committed\n");
        PassedWithNoFixerOnTheRow();
        GreenAndQueueing(Row.Head);
        await _reviews.SweepAsync(Ct);
        await _reviews.SweepAsync(Ct);
    }

    [Fact]
    [Trait("Category", "Slow")] // real git: a worktree with a changed and an untracked file, the diff and the removal
    public async Task TheHeldCardOffersKeepAsAPatchAndTheVerbWritesBothFilesRemovesTheFolderAndTheNextSweepsQueueThePr()
    {
        RealGit();
        await Review("acme/widget#7", "changes", "README.md:1 wrong");
        await HoldWithTwoFilesAsync(FixWorktree);

        var card = HeldCard().ShouldNotBeNull();
        card.Choices.Select(c => (c.Label, c.Verb)).ShouldBe([(PrReviews.KeepPatchLabel, Verbs.KeepFixPatch)]);
        card.Choices.ShouldNotContain(c => c.Label == PrReviews.ReviewAgainLabel);
        var baseCommit = PrOrigins.Git(FixWorktree, "rev-parse", "HEAD");

        var result = await Run(Verbs.KeepFixPatch, "acme/widget#7", "person");

        result.Error.ShouldBeNull();
        var patch = Directory.GetFiles(PatchesFolder, "*.patch").ShouldHaveSingleItem();
        Path.GetFileName(patch).ShouldStartWith($"widget-7-{CommitRefs.Short(baseCommit)}-");
        var text = File.ReadAllText(patch);
        text.ShouldContain("acme/widget#7");
        text.ShouldContain(baseCommit);
        text.ShouldContain("changed by the fixer");
        text.ShouldContain("half.txt");
        Directory.Exists(FixWorktree).ShouldBeFalse();
        var handled = _state.Cards().Where(c => c.Kind == PrReviews.FixerWorkPatchedKind).ShouldHaveSingleItem();
        handled.Detail.ShouldNotBeNull().ShouldContain(patch);
        HeldCard().ShouldBeNull();

        await _reviews.SweepAsync(Ct);
        await _reviews.SweepAsync(Ct);

        HeldCard().ShouldBeNull();
        _github.Merged.ShouldHaveSingleItem().Number.ShouldBe(7);
        Row.QueuedAt.ShouldNotBeNull();
    }

    [Fact]
    [Trait("Category", "Slow")] // real git: the folder is told to be left untouched
    public async Task TheVerbIsRefusedWithTheFolderUntouchedWhileAFixerIsLive()
    {
        RealGit();
        await Review("acme/widget#7", "changes", "README.md:1 wrong");
        File.WriteAllText(Path.Combine(FixWorktree, "half.txt"), "not committed\n");
        _state.PutSession(Session("du1-fix-widget-7", SessionState.Working, "feed1234") with { Role = SessionRole.Fixer, Pr = 7, Repo = "widget", Cwd = FixWorktree });

        var result = await Run(Verbs.KeepFixPatch, "acme/widget#7", "person");

        result.Error.ShouldNotBeNull().ShouldContain("still working");
        File.Exists(Path.Combine(FixWorktree, "half.txt")).ShouldBeTrue();
        Directory.Exists(PatchesFolder).ShouldBeFalse();
    }

    [Fact]
    public async Task TheVerbIsRefusedForAFolderGitCannotReadAndLeavesIt()
    {
        await Review("acme/widget#7", "changes", "README.md:1 wrong");
        PassedWithNoFixerOnTheRow();
        StatusFailsIn(FixWorktree);

        var result = await Run(Verbs.KeepFixPatch, "acme/widget#7", "person");

        result.Error.ShouldNotBeNull().ShouldContain("git could not read");
        Directory.Exists(FixWorktree).ShouldBeTrue();
        Directory.Exists(PatchesFolder).ShouldBeFalse();
    }

    [Fact]
    [Trait("Category", "Slow")] // real git: a borrowed worktree of the clone
    public async Task ABorrowedFolderGetsItsPatchIsLeftInPlaceAndForgotten()
    {
        RealGit();
        PrOrigins.Git(WidgetClone, "worktree", "add", "-q", "--track", "-b", "feature/seven", Other, "origin/feature/seven");
        await Review("acme/widget#7", "changes", "README.md:1 wrong");
        Row.FixWorktreeBorrowed.ShouldBe(true);
        File.WriteAllText(Path.Combine(Other, "half.txt"), "not committed\n");
        // The fixer ended and its work was kept: the row names the folder as left work.
        _state.PutPrReview(Row with { Verdict = "approve", Findings = [], Fixer = null, FixerJob = null, FixWorktree = null, FixWorktreeBorrowed = true, FixLeftWorktree = Other });

        var result = await Run(Verbs.KeepFixPatch, "acme/widget#7", "person");

        result.Error.ShouldBeNull();
        File.ReadAllText(Directory.GetFiles(PatchesFolder, "*.patch").ShouldHaveSingleItem()).ShouldContain("half.txt");
        Directory.Exists(Other).ShouldBeTrue();
        File.Exists(Path.Combine(Other, "half.txt")).ShouldBeTrue();
        Row.FixLeftWorktree.ShouldBeNull();
    }

    [Fact]
    [Trait("Category", "Slow")] // real git: the index before and after a save
    public async Task ASaveLeavesTheFoldersStagedFilesAsItFoundThemAndTheCardSaysHowLongThePatchStays()
    {
        RealGit();
        PrOrigins.Git(WidgetClone, "worktree", "add", "-q", "--track", "-b", "feature/seven", Other, "origin/feature/seven");
        await Review("acme/widget#7", "changes", "README.md:1 wrong");
        File.WriteAllText(Path.Combine(Other, "staged.txt"), "staged\n");
        PrOrigins.Git(Other, "add", "staged.txt");
        File.WriteAllText(Path.Combine(Other, "half.txt"), "not committed\n");
        var before = PrOrigins.Git(Other, "diff", "--cached", "--name-only");
        before.ShouldBe("staged.txt");
        _state.PutPrReview(Row with { Verdict = "approve", Findings = [], Fixer = null, FixerJob = null, FixWorktree = null, FixWorktreeBorrowed = true, FixLeftWorktree = Other });

        var result = await Run(Verbs.KeepFixPatch, "acme/widget#7", "person");

        result.Error.ShouldBeNull();
        PrOrigins.Git(Other, "diff", "--cached", "--name-only").ShouldBe(before);
        _state.Cards().Single(c => c.Kind == PrReviews.FixerWorkPatchedKind).Detail.ShouldNotBeNull().ShouldContain("30 days");
    }

    [Fact]
    [Trait("Category", "Slow")] // real git: a save prunes old patches
    public async Task AnOldUncarriedPatchGoesOnTheNextSaveAndACarriedOneStays()
    {
        RealGit();
        await Review("acme/widget#7", "changes", "README.md:1 wrong");
        Directory.CreateDirectory(PatchesFolder);
        var old = Path.Combine(PatchesFolder, "old.patch");
        var carried = Path.Combine(PatchesFolder, "carried.patch");
        File.WriteAllText(old, "x");
        File.WriteAllText(carried, "y");
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-60));
        File.SetLastWriteTimeUtc(carried, DateTime.UtcNow.AddDays(-60));
        File.WriteAllText(Path.Combine(FixWorktree, "half.txt"), "not committed\n");
        PassedWithNoFixerOnTheRow();
        _state.PutPrReview(Row with { FixCarriedPatch = carried, FixCarriedPatchBase = Row.Head });

        var result = await Run(Verbs.KeepFixPatch, "acme/widget#7", "person");

        result.Error.ShouldBeNull();
        File.Exists(old).ShouldBeFalse();
        File.Exists(carried).ShouldBeTrue();
    }
}
