using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A fixer that borrowed the worktree the PR's branch was checked out in (clean at the PR's head) and committed there is read as one that worked in
/// its own folder: the left-work check, the idle nudge, Push fix and Fix it all see its commits, and the borrowed folder is never removed or
/// re-made (pilot #1439, fault 3). Every test is on real git, since the borrow, the commits past the head and the push are git's.
/// </summary>
public sealed class BorrowedFixerWorkTests : PrFixTestsBase
{
    private string Other => Path.Combine(WidgetClone, ".claude", "worktrees", "other-seven");

    private string Origin => Path.Combine(_root, "github", "widget.git");

    /// <summary>The fixer borrows the clean holder of the branch; <paramref name="leave"/> is what it leaves there before its session ends.</summary>
    private async Task BorrowAsync(Action? leave)
    {
        RealGit();
        PrOrigins.Git(WidgetClone, "worktree", "add", "-q", "--track", "-b", "feature/seven", Other, "origin/feature/seven");
        await Review("acme/widget#7", "changes", "README.md:1 wrong");
        Row.FixWorktree.ShouldBe(Other);
        Row.FixWorktreeBorrowed.ShouldBe(true);
        leave?.Invoke();
    }

    private async Task<CardRow?> EndAsync()
    {
        _state.PutSession(FixerSession(SessionState.Ended));
        await _reviews.SweepAsync(Ct);
        return _state.Cards(openOnly: true).FirstOrDefault(c => c.Kind == PrReviews.FixEndedKind);
    }

    private void CommitInOther(string message) =>
        PrOrigins.Git(Other, "-c", "user.name=fixer", "-c", "user.email=fixer@example.com", "commit", "-q", "--allow-empty", "-m", message);

    [Fact]
    [Trait("Category", "Slow")] // real git: the borrowed holder's commits past the PR head
    public async Task AnEndedFixerThatCommittedInABorrowedFolderGetsTheLeftWorkWordingFixItAndPushFix()
    {
        await BorrowAsync(() => CommitInOther("the borrowed fix"));

        var card = (await EndAsync()).ShouldNotBeNull();

        card.Detail.ShouldNotBeNull().ShouldContain($"{PrReviews.FixLeftWorkMark} {Other}");
        card.Detail.ShouldContain("the borrowed fix");
        card.Choices.Select(c => (c.Label, c.Verb)).ShouldBe([(PrReviews.FixLabel, Verbs.FixPr), (PrReviews.PushFixLabel, Verbs.PushFix)]);
        // The folder is kept as it was, and the row remembers it for Push fix and Fix it.
        Row.Fixer.ShouldBeNull();
        Row.FixLeftWorktree.ShouldBe(Other);
        Directory.Exists(Other).ShouldBeTrue();
        PrOrigins.Git(Other, "log", "-1", "--format=%s").ShouldBe("the borrowed fix");
    }

    [Fact]
    [Trait("Category", "Slow")] // real git: the fork flag only changes the choices
    public async Task ABorrowedFolderOfAForkPrOffersFixItButNoPushFix()
    {
        await BorrowAsync(() =>
        {
            CommitInOther("the borrowed fix");
            _github.Prs["acme/widget#7"] = _github.Prs["acme/widget#7"] with { Fork = true };
        });

        var card = (await EndAsync()).ShouldNotBeNull();

        card.Choices.ShouldHaveSingleItem().Verb.ShouldBe(Verbs.FixPr);
        card.Detail.ShouldNotBeNull().ShouldContain(PrReviews.FixLeftWorkMark);
    }

    [Fact]
    [Trait("Category", "Slow")] // real git: a borrowed holder with nothing past the head
    public async Task ABorrowedFolderWithNothingPastTheHeadStillReadsAsNoWorkLeftAndIsKept()
    {
        await BorrowAsync(null);

        var card = (await EndAsync()).ShouldNotBeNull();

        card.Detail.ShouldNotBeNull().ShouldNotContain(PrReviews.FixLeftWorkMark);
        card.Choices.ShouldHaveSingleItem().Verb.ShouldBe(Verbs.FixPr);
        Row.FixLeftWorktree.ShouldBeNull();
        Directory.Exists(Other).ShouldBeTrue();
    }

    [Fact]
    [Trait("Category", "Slow")] // real git: the borrowed holder's commits past the PR head
    public async Task AnIdleFixerThatCommittedInABorrowedFolderIsNudgedWithThatWork()
    {
        var told = new List<string>();
        _reviews.ResumeFixer = (id, text, _) => { told.Add(text); return Task.FromResult<string?>(null); };
        await BorrowAsync(() => CommitInOther("the borrowed fix"));
        _state.PutSession(FixerSession(SessionState.Idle) with { LastResponseAt = DateTimeOffset.UtcNow.AddMinutes(-10) });
        // The PR's head moved on GitHub is not the case here: the review is Closed with the fixer on the row, as after a post.
        _github.Prs["acme/widget#7"] = _github.Prs["acme/widget#7"] with { Head = Row.Head };

        await _reviews.SweepAsync(Ct);

        told.ShouldHaveSingleItem().ShouldContain("the borrowed fix");
        Directory.Exists(Other).ShouldBeTrue();
    }

    [Fact]
    [Trait("Category", "Slow")] // real git: a push to a bare remote from the borrowed folder
    public async Task PushFixPushesFromTheBorrowedFolderAndLeavesItInPlace()
    {
        await BorrowAsync(() => CommitInOther("the borrowed fix"));
        (await EndAsync()).ShouldNotBeNull();
        var commit = PrOrigins.Git(Other, "rev-parse", "HEAD");
        var reviewsBefore = _workers.Started.Count(s => s.Name.Contains("-review-"));
        _github.OnPullRequestRead = key =>
        {
            if (key == "acme/widget#7")
            {
                _github.Prs[key] = _github.Prs[key] with { Head = PrOrigins.Git(Origin, "rev-parse", "refs/heads/feature/seven") };
            }
        };

        (await Run(Verbs.PushFix, "acme/widget#7", "person")).Error.ShouldBeNull();

        PrOrigins.Git(Origin, "rev-parse", "refs/heads/feature/seven").ShouldBe(commit);
        _workers.Started.Count(s => s.Name.Contains("-review-")).ShouldBe(reviewsBefore + 1);
        Directory.Exists(Other).ShouldBeTrue();
        Directory.Exists(FixWorktree).ShouldBeFalse();
        // Pushed: the row stops naming the folder, so a later commit of its real owner is not read as the fixer's.
        Row.FixLeftWorktree.ShouldBeNull();
    }

    [Fact]
    [Trait("Category", "Slow")] // real git: the kept folder's commits reach the PR's branch by another way
    public async Task AHoldSweepOverAKeptBorrowedFolderWhoseCommitsAreOnThePrHeadForgetsIt()
    {
        await BorrowAsync(() => CommitInOther("the borrowed fix"));
        (await EndAsync()).ShouldNotBeNull();
        Row.FixLeftWorktree.ShouldBe(Other);
        // Someone pushed the folder's work by hand: the PR's head now has every commit the folder holds.
        PrOrigins.Git(Other, "push", "-q", "origin", "HEAD:refs/heads/feature/seven");
        var read = _github.Prs["acme/widget#7"] = _github.Prs["acme/widget#7"] with { Head = PrOrigins.Git(Other, "rev-parse", "HEAD") };

        (await _reviews.FixerHoldAsync(Row, read, Ct)).ShouldBeNull();

        Row.FixLeftWorktree.ShouldBeNull();
        Directory.Exists(Other).ShouldBeTrue();
        PrOrigins.Git(Other, "log", "-1", "--format=%s").ShouldBe("the borrowed fix");
    }

    [Fact]
    [Trait("Category", "Slow")] // real git: the kept borrowed folder and its commits past the head
    public async Task FixItIntoAKeptBorrowedFolderALiveNonFixerSessionWorksInIsRefusedWithAHandledLine()
    {
        await BorrowAsync(() => CommitInOther("the borrowed fix"));
        (await EndAsync()).ShouldNotBeNull();
        var before = Fixers.Length;
        // The folder's owner is back at work in it: a worker session, not a fixer.
        _state.PutSession(Session("se1-other-seven", SessionState.Working, "job00077") with { Cwd = Other });

        (await Run(Verbs.FixPr, "acme/widget#7", "person")).Error.ShouldNotBeNull().ShouldContain("se1-other-seven");

        Fixers.Length.ShouldBe(before);
        var line = _state.Cards(openOnly: true).Where(c => c.Kind == PrReviews.FixAuthorHoldsKind).ShouldHaveSingleItem();
        line.Bin.ShouldBe(CardBin.Handled);
        line.Detail.ShouldNotBeNull().ShouldContain("se1-other-seven");
        Row.FixLeftWorktree.ShouldBe(Other);
        Directory.Exists(Other).ShouldBeTrue();
        PrOrigins.Git(Other, "log", "-1", "--format=%s").ShouldBe("the borrowed fix");
    }

    [Fact]
    [Trait("Category", "Slow")] // real git: a kept borrowed folder when the PR merges with no fixer on the row
    public async Task AMergedPrWithNoFixerOnTheRowFollowsUpTheCommitsButNeverRemovesAKeptBorrowedFolder()
    {
        await BorrowAsync(() => CommitInOther("the borrowed fix"));
        (await EndAsync()).ShouldNotBeNull();
        Row.FixLeftWorktree.ShouldBe(Other);
        Row.Fixer.ShouldBeNull();
        _github.Prs["acme/widget#7"] = _github.Prs["acme/widget#7"] with { State = "MERGED" };

        await _reviews.SweepAsync(Ct);

        Directory.Exists(Other).ShouldBeTrue();
        PrOrigins.Git(Other, "log", "-1", "--format=%s").ShouldBe("the borrowed fix");
    }

    [Fact]
    [Trait("Category", "Slow")] // real git: the kept borrowed folder is continued in
    public async Task FixItContinuesInTheBorrowedFolderWithoutMakingAnotherOrRemovingIt()
    {
        await BorrowAsync(() => CommitInOther("the borrowed fix"));
        var before = Fixers.Length;
        (await EndAsync()).ShouldNotBeNull();

        (await Run(Verbs.FixPr, "acme/widget#7", "person")).Error.ShouldBeNull();

        Fixers.Length.ShouldBe(before + 1);
        Fixers[^1].Plane.ShouldBe("other-seven");
        Row.FixWorktree.ShouldBe(Other);
        Row.FixWorktreeBorrowed.ShouldBe(true);
        Row.FixResumedWork.ShouldNotBeNull().ShouldContain("the borrowed fix");
        Row.FixLeftWorktree.ShouldBeNull();
        Directory.Exists(Other).ShouldBeTrue();
        Directory.Exists(FixWorktree).ShouldBeFalse();
        PrOrigins.Git(Other, "log", "-1", "--format=%s").ShouldBe("the borrowed fix");
    }
}
