using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// Work a fixer said is superseded (<c>review end-fix --superseded</c>, pilot #2100) reaches neither the PR nor a follow-up PR by any path of the
/// node: it is saved as a patch, or its folder is kept and nothing is pushed from it. Every test is on real git, since the patch, the local branch
/// that still holds the commits and origin's branch are git's.
/// </summary>
public sealed class SupersededFixerWorkTests : PrFixTestsBase
{
    private const string Reason = "superseded by another PR";

    private const string Superseded = "a fix nobody needs";

    private string Origin => Path.Combine(_root, "github", "widget.git");

    private string Other => Path.Combine(WidgetClone, ".claude", "worktrees", "other-seven");

    private string OriginBranch => PrOrigins.Git(Origin, "rev-parse", "refs/heads/feature/seven");

    private void GreenAndQueueing(string head)
    {
        _github.Prs["acme/widget#7"] = _github.Prs["acme/widget#7"] with { Draft = false };
        _github.Queue = GhAnswers.MergeQueue("idle", head);
        _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Passing, 1, 1);
    }

    /// <summary>A fixer on PR 7 that commits one file in <paramref name="folder"/> and leaves another uncommitted, then ends as superseded.</summary>
    private async Task<string> EndSupersededAsync(string? folder = null)
    {
        folder ??= FixWorktree;
        File.WriteAllText(Path.Combine(folder, "fixed.txt"), "fixed\n");
        PrOrigins.Git(folder, "add", ".");
        PrOrigins.Git(folder, "-c", "user.name=fixer", "-c", "user.email=fixer@example.com", "commit", "-q", "-m", Superseded);
        var commit = PrOrigins.Git(folder, "rev-parse", "HEAD");
        File.WriteAllText(Path.Combine(folder, "half.txt"), "not committed\n");
        (await Run(Verbs.EndFix, "acme/widget#7", Row.Fixer.ShouldNotBeNull(), Verbs.SupersededFlag, Reason)).Error.ShouldBeNull();
        _state.PutSession(FixerSession(SessionState.Ended) with { LastResponseAt = _clock.GetUtcNow() });
        await _reviews.SweepAsync(Ct);
        return commit;
    }

    private async Task<string> StartAndEndAsync()
    {
        RealGit();
        _github.Login = "ada";
        await Review("acme/widget#7", "changes", "README.md:1 wrong");
        return await EndSupersededAsync();
    }

    private string Patch() => Directory.GetFiles(Path.Combine(_root, "data", "fix-patches", "acme"), "*.patch").ShouldHaveSingleItem();

    private CardRow Handled() => _state.Cards().Where(c => c.Kind == PrReviews.FixEndedOnPurposeKind).ShouldHaveSingleItem();

    private void NothingPublished(string branch)
    {
        OriginBranch.ShouldBe(branch);
        _github.Created.ShouldBeEmpty();
    }

    private async Task PassedReviewOfANewHeadThenMergeAsync()
    {
        SomeoneElsePushes("two");
        var branch = OriginBranch;
        await Review("acme/widget#7", "approve");
        GreenAndQueueing(Row.Head);
        await _reviews.SweepAsync(Ct);
        await _reviews.SweepAsync(Ct);
        NothingPublished(branch);

        _github.Prs["acme/widget#7"] = _github.Prs["acme/widget#7"] with { State = "MERGED" };
        await _reviews.SweepAsync(Ct);
        NothingPublished(branch);
    }

    [Fact]
    [Trait("Category", "Slow")] // real git: the patch, the removal of the worktree and origin's branch
    public async Task TheWorkIsSavedAsAPatchTheFolderGoesAndNoPathPublishesIt()
    {
        var before = OriginBranchBeforeAnyWork();
        await StartAndEndAsync();

        Row.Fixer.ShouldBeNull();
        Directory.Exists(FixWorktree).ShouldBeFalse();
        var patch = Patch();
        var text = File.ReadAllText(patch);
        text.ShouldContain("fixed.txt");
        text.ShouldContain("half.txt");
        Handled().Detail.ShouldNotBeNull().ShouldContain(patch);
        _state.Cards().ShouldNotContain(c => c.Choices.Any(x => x.Verb == Verbs.PushFix));
        await _reviews.SweepAsync(Ct);
        NothingPublished(before);

        await PassedReviewOfANewHeadThenMergeAsync();
        _state.Cards(openOnly: true).ShouldNotContain(c => c.Kind == PrReviews.FixerWorkHeldKind);
    }

    private string OriginBranchBeforeAnyWork()
    {
        RealGit();
        return OriginBranch;
    }

    [Fact]
    [Trait("Category", "Slow")] // real git: the passed head is queued once nothing holds it
    public async Task APassingReviewAfterwardsIsNotHeldForThatWork()
    {
        await StartAndEndAsync();

        await Review("acme/widget#7", "approve");
        GreenAndQueueing(Row.Head);
        await _reviews.SweepAsync(Ct);

        _github.Merged.ShouldHaveSingleItem().Number.ShouldBe(7);
    }

    [Fact]
    [Trait("Category", "Slow")] // real git: a borrowed folder's commits are saved and the folder is left
    public async Task ABorrowedFolderIsLeftInPlaceAndForgotten()
    {
        RealGit();
        _github.Login = "ada";
        var branch = OriginBranch;
        PrOrigins.Git(WidgetClone, "worktree", "add", "-q", "--track", "-b", "feature/seven", Other, "origin/feature/seven");
        await Review("acme/widget#7", "changes", "README.md:1 wrong");
        Row.FixWorktree.ShouldBe(Other);
        var commit = await EndSupersededAsync(Other);

        Directory.Exists(Other).ShouldBeTrue();
        PrOrigins.Git(Other, "rev-parse", "HEAD").ShouldBe(commit);
        Row.FixLeftWorktree.ShouldBeNull();
        File.ReadAllText(Patch()).ShouldContain("fixed.txt");
        await _reviews.SweepAsync(Ct);
        NothingPublished(branch);

        await PassedReviewOfANewHeadThenMergeAsync();
    }

    [Theory]
    [InlineData("add")]
    [InlineData("remove")]
    [Trait("Category", "Slow")] // real git: the folder that could not be cleared keeps its commits, and nothing is pushed from it
    public async Task AFolderThatCannotBeClearedIsKeptAndNothingIsPushedFromIt(string failing)
    {
        RealGit();
        _github.Login = "ada";
        var branch = OriginBranch;
        await Review("acme/widget#7", "changes", "README.md:1 wrong");
        _testGit.Intercept = (args, _) => args is ["add", "-A"] && failing == "add" || args is ["worktree", "remove", ..] && failing == "remove"
            ? new GitRun(128, "", "fatal: the disk said no")
            : null;

        var commit = await EndSupersededAsync();

        Directory.Exists(FixWorktree).ShouldBeTrue();
        PrOrigins.Git(FixWorktree, "rev-parse", "HEAD").ShouldBe(commit);
        Row.Fixer.ShouldBeNull();
        Row.FixLeftWorktree.ShouldBe(FixWorktree);
        Handled().Detail.ShouldNotBeNull().ShouldContain("nothing is pushed from it");
        var refused = await Run(Verbs.PushFix, "acme/widget#7", "person");
        refused.Error.ShouldNotBeNull().ShouldContain("nothing is pushed from");
        refused.Error.ShouldContain(Reason);

        await Review("acme/widget#7", "approve");
        GreenAndQueueing(Row.Head);
        await _reviews.SweepAsync(Ct);
        await _reviews.SweepAsync(Ct);

        NothingPublished(branch);
        _github.Merged.ShouldBeEmpty();
        var card = _state.Cards(openOnly: true).Where(c => c.Kind == PrReviews.FixerWorkHeldKind).ShouldHaveSingleItem();
        card.Detail.ShouldNotBeNull().ShouldContain("superseded");
        card.Detail.ShouldContain(Reason);
        card.Choices.ShouldHaveSingleItem().Verb.ShouldBe(Verbs.KeepFixPatch);

        _github.Prs["acme/widget#7"] = _github.Prs["acme/widget#7"] with { State = "MERGED" };
        await _reviews.SweepAsync(Ct);
        NothingPublished(branch);
    }

    [Fact]
    [Trait("Category", "Slow")] // real git: a start on a folder that still cannot be cleared
    public async Task NoFixerStartsInAFolderThatStillCannotBeCleared()
    {
        RealGit();
        await Review("acme/widget#7", "changes", "README.md:1 wrong");
        _testGit.Intercept = (args, _) => args is ["add", "-A"] ? new GitRun(128, "", "fatal: the disk said no") : null;
        await EndSupersededAsync();
        var fixers = Fixers.Length;

        (await Run(Verbs.FixPr, "acme/widget#7", "person")).Error.ShouldNotBeNull().ShouldContain("no fixer started");

        Fixers.Length.ShouldBe(fixers);
        Directory.Exists(FixWorktree).ShouldBeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Slow")] // real git: the next fixer's worktree is made at origin's branch, not the local branch with the commits
    public async Task AFixerAPersonStartsWorksFromOriginWithoutThoseCommitsAndIsToldSo(bool newHead)
    {
        var commit = await StartAndEndAsync();
        var patch = Patch();
        if (newHead)
        {
            SomeoneElsePushes("two");
            await Review("acme/widget#7", "changes", "README.md:1 wrong still");
        }
        else
        {
            (await Run(Verbs.FixPr, "acme/widget#7", "person")).Error.ShouldBeNull();
        }

        Fixers.Length.ShouldBe(2);
        PrOrigins.Git(FixWorktree, "rev-parse", "HEAD").ShouldBe(OriginBranch);
        PrOrigins.Git(FixWorktree, "log", "--format=%s").ShouldNotContain(Superseded);
        // The local branch is left as it was.
        PrOrigins.Git(WidgetClone, "rev-parse", "refs/heads/feature/seven").ShouldBe(commit);
        var brief = Fixers[^1].Brief.ShouldNotBeNull();
        brief.ShouldContain(Reason);
        brief.ShouldContain(patch);
        brief.ShouldContain("Do not push them and do not apply the patch");
        brief.ShouldNotContain("another worktree");
        Row.FixResumedWork.ShouldBeNull();
    }

    /// <summary>A fixer with a commit of its own says it is superseded and is still on: something else than the sweep ends it next.</summary>
    private async Task<string> SaySupersededAsync()
    {
        RealGit();
        _github.Login = "ada";
        await Review("acme/widget#7", "changes", "README.md:1 wrong");
        File.WriteAllText(Path.Combine(FixWorktree, "fixed.txt"), "fixed\n");
        PrOrigins.Git(FixWorktree, "add", ".");
        PrOrigins.Git(FixWorktree, "-c", "user.name=fixer", "-c", "user.email=fixer@example.com", "commit", "-q", "-m", Superseded);
        (await Run(Verbs.EndFix, "acme/widget#7", Row.Fixer.ShouldNotBeNull(), Verbs.SupersededFlag, Reason)).Error.ShouldBeNull();
        return PrOrigins.Git(FixWorktree, "rev-parse", "HEAD");
    }

    private async Task APersonsFixIsWarnedOffTheWorkAsync()
    {
        (await Run(Verbs.FixPr, "acme/widget#7", "person")).Error.ShouldBeNull();

        Fixers.Length.ShouldBe(2);
        PrOrigins.Git(FixWorktree, "log", "--format=%s").ShouldNotContain(Superseded);
        var brief = Fixers[^1].Brief.ShouldNotBeNull();
        brief.ShouldContain("said its work is superseded");
        brief.ShouldContain(Reason);
        brief.ShouldContain("Do not push them");
        brief.ShouldNotContain("git apply --3way");
        Row.FixCarriedPatch.ShouldBeNull();
    }

    [Fact]
    [Trait("Category", "Slow")] // real git: the patch and the next fixer's worktree
    public async Task AClaimThatEndsTheFixerDoesNotHandSupersededWorkOn()
    {
        await SaySupersededAsync();

        (await Run(Verbs.ClaimPr, "acme/widget#7", "du1-author", "mine now")).Error.ShouldBeNull();

        Row.Fixer.ShouldBeNull();
        File.ReadAllText(Patch()).ShouldContain("fixed.txt");
        await APersonsFixIsWarnedOffTheWorkAsync();
    }

    [Fact]
    [Trait("Category", "Slow")] // real git: the folder the reboot left and the next fixer's worktree
    public async Task ARebootSaveBeforeTheSweepKeepsTheWorkSuperseded()
    {
        var commit = await SaySupersededAsync();

        await _reviews.RebootSavedAsync(FixerSession(SessionState.Working), "fixer.md", Ct);
        await _reviews.SweepAsync(Ct);
        await APersonsFixIsWarnedOffTheWorkAsync();

        PrOrigins.Git(WidgetClone, "rev-parse", "refs/heads/feature/seven").ShouldBe(commit);
    }

    /// <summary>What a fixer pushed before it said it ends on purpose.</summary>
    public enum PushedBefore
    {
        /// <summary>Part of the round, in the same session.</summary>
        InThisSession,

        /// <summary>Part of the round, then a reboot saved it and it was started again on that push.</summary>
        BeforeAReboot,

        /// <summary>Part of the round before a reboot, and more of it after.</summary>
        BeforeAndAfterAReboot,
    }

    private string PushesToItsBranch(string what)
    {
        var pushed = FixerPushes(what);
        PrOrigins.Git(FixWorktree, "push", "-q", "origin", "HEAD:refs/heads/feature/seven");
        return pushed;
    }

    /// <summary>A fixer that pushed commits once more and ends on purpose with these arguments. Returns the pushed head.</summary>
    private async Task<string> PushesThenSaysEndAsync(PushedBefore before, params string[] args)
    {
        RealGit();
        _github.Login = "ada";
        await Review("acme/widget#7", "changes", "README.md:1 wrong");
        var pushed = PushesToItsBranch("half of the fix");
        if (before != PushedBefore.InThisSession)
        {
            await _reviews.RebootSavedAsync(FixerSession(SessionState.Working), "fixer.md", Ct);
            await _reviews.SweepAsync(Ct);
            Fixers.Length.ShouldBe(2);
            Row.FixResumedHead.ShouldBe(pushed);
        }
        if (before == PushedBefore.BeforeAndAfterAReboot)
        {
            pushed = PushesToItsBranch("more of the fix");
        }
        File.WriteAllText(Path.Combine(FixWorktree, "fixed.txt"), "fixed\n");
        PrOrigins.Git(FixWorktree, "add", ".");
        PrOrigins.Git(FixWorktree, "-c", "user.name=fixer", "-c", "user.email=fixer@example.com", "commit", "-q", "-m", Superseded);
        (await Run(Verbs.EndFix, "acme/widget#7", Row.Fixer.ShouldNotBeNull(), args)).Error.ShouldBeNull();
        return pushed;
    }

    private async Task PassedAndGreenAsync()
    {
        await GiveVerdict(Row, "acme/widget#7", "approve", []);
        GreenAndQueueing(Row.Head);
        await _reviews.SweepAsync(Ct);
        await _reviews.SweepAsync(Ct);
    }

    [Theory]
    [InlineData(PushedBefore.InThisSession, true)]
    [InlineData(PushedBefore.InThisSession, false)]
    [InlineData(PushedBefore.BeforeAReboot, true)]
    [InlineData(PushedBefore.BeforeAReboot, false)]
    [InlineData(PushedBefore.BeforeAndAfterAReboot, true)]
    [Trait("Category", "Slow")] // real git: the patch, the kept folder and origin's branch
    public async Task AFixerThatPushedBeforeItSaysItEndsHasNothingMorePushed(PushedBefore before, bool superseded)
    {
        var pushed = await PushesThenSaysEndAsync(before, superseded ? [Verbs.SupersededFlag, Reason] : [Reason]);
        var fixers = Fixers.Length;

        // Still in its turn: the push of before it said so does not void what it said.
        _state.PutSession(FixerSession(SessionState.Working));
        await _reviews.SweepAsync(Ct);
        Row.Fixer.ShouldNotBeNull();
        Row.FixStatedEnd.ShouldNotBeNull().Head.ShouldBe(pushed);

        _state.PutSession(FixerSession(SessionState.Ended) with { LastResponseAt = _clock.GetUtcNow() });
        await _reviews.SweepAsync(Ct);

        Handled().Detail.ShouldNotBeNull().ShouldContain(Reason);
        (Row.Fixer, Row.State, Row.Head).ShouldBe((null, PrReviewState.Reviewing, pushed), "what it pushed before it said so is reviewed");
        Row.FixPushes.ShouldBe(1, "its push counts, once");
        Directory.Exists(FixWorktree).ShouldBe(!superseded);
        if (superseded)
        {
            var patch = File.ReadAllText(Patch());
            patch.ShouldContain("fixed.txt");
            patch.ShouldNotContain("README.md", customMessage: "what is on the PR already is not in the patch");
        }

        await PassedAndGreenAsync();

        NothingPublished(pushed);
        Fixers.Length.ShouldBe(fixers);
        _github.Merged.Count.ShouldBe(superseded ? 1 : 0);
        _state.Cards(openOnly: true).Count(c => c.Kind == PrReviews.FixerWorkHeldKind).ShouldBe(superseded ? 0 : 1);
    }

    [Fact]
    [Trait("Category", "Slow")] // real git: the folder a second reboot left and origin's branch
    public async Task ASecondRebootAfterTheStatementReviewsThePushAndStartsNoFixer()
    {
        var pushed = await PushesThenSaysEndAsync(PushedBefore.BeforeAReboot, Verbs.SupersededFlag, Reason);

        await _reviews.RebootSavedAsync(FixerSession(SessionState.Working), "fixer.md", Ct);
        await _reviews.SweepAsync(Ct);

        (Row.Fixer, Row.State, Row.Head).ShouldBe((null, PrReviewState.Reviewing, pushed));
        await PassedAndGreenAsync();
        NothingPublished(pushed);
        Fixers.Length.ShouldBe(2);
    }
}
