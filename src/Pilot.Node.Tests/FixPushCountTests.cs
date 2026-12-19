using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The held-loop card's words count pushes, not starts (pilot #1734): FixRound counts fixers started, FixPushes the rounds whose fixer's work reached the PR,
/// and a fixer that ended without a push still spends its round, so the card says both numbers.
/// </summary>
public sealed class FixPushCountTests : PrFixTestsBase
{
    private CardRow Capped() => _state.Cards(openOnly: true).Where(c => c.Kind == PrReviews.FixCappedKind).ShouldHaveSingleItem();

    private string Origin => Path.Combine(_root, "github", "widget.git");

    /// <summary>
    /// A fixer ends with a commit in its kept worktree and the PR's head unmoved, so its ended card offers Push its commits; GitHub reads the branch's
    /// head as the origin has it from then on. Returns the commit.
    /// </summary>
    private async Task<string> EndedWithACommitAsync()
    {
        RealGit();
        await Review("acme/widget#7", "changes", "README.md:1 wrong");
        PrOrigins.Git(FixWorktree, "-c", "user.name=fixer", "-c", "user.email=fixer@example.com", "commit", "-q", "--allow-empty", "-m", "the fix");
        _state.PutSession(FixerSession(SessionState.Ended));
        await _reviews.SweepAsync(Ct);
        _state.Cards(openOnly: true).Where(c => c.Kind == PrReviews.FixEndedKind).ShouldHaveSingleItem()
            .Choices.ShouldContain(c => c.Verb == Verbs.PushFix);
        _github.OnPullRequestRead = key =>
        {
            if (key == "acme/widget#7")
            {
                _github.Prs[key] = _github.Prs[key] with { Head = PrOrigins.Git(Origin, "rev-parse", "refs/heads/feature/seven") };
            }
        };
        return PrOrigins.Git(FixWorktree, "rev-parse", "HEAD");
    }

    [Fact]
    [Trait("Category", "Slow")] // real git: the ended fixer's commit is pushed to a bare origin by Push its commits
    public async Task PushingAnEndedFixersCommitsCountsExactlyOnePush()
    {
        var commit = await EndedWithACommitAsync();
        var pushes = Row.FixPushes.ShouldNotBeNull();

        (await Run(Verbs.PushFix, "acme/widget#7", "person")).Error.ShouldBeNull();

        PrOrigins.Git(Origin, "rev-parse", "refs/heads/feature/seven").ShouldBe(commit);
        Row.Head.ShouldBe(commit, "the review of the pushed head started, carrying the count");
        Row.FixPushes.ShouldBe(pushes + 1);
    }

    [Fact]
    [Trait("Category", "Slow")] // real git: the ended fixer's commit is pushed to a bare origin by Push its commits
    public async Task PushingAnEndedFixersCommitsOnARowStoredBeforeFixPushesLeavesItUncounted()
    {
        var commit = await EndedWithACommitAsync();
        _state.PutPrReview(Row with { FixPushes = null });

        (await Run(Verbs.PushFix, "acme/widget#7", "person")).Error.ShouldBeNull();

        PrOrigins.Git(Origin, "rev-parse", "refs/heads/feature/seven").ShouldBe(commit);
        Row.Head.ShouldBe(commit);
        Row.FixPushes.ShouldBeNull("a row the old code wrote does not know how many rounds pushed before, so it claims no count");
    }

    [Fact]
    [Trait("Category", "Slow")] // real git: each fixer's worktree is moved to the head it pushed
    public async Task ThreeFixersThatEachPushReachTheCapAndTheCardSaysThreeOfThreePushed()
    {
        RealGit();
        await Review("acme/widget#7", "changes", "README.md:1 wrong");
        await Round(FixerPushes("one"), "changes", "README.md:1 wrong again");
        await Round(FixerPushes("two"), "changes", "README.md:1 wrong a third time");
        Row.FixPushes.ShouldBe(2);

        await RegressedRoundAsync(FixerPushes("three"), "README.md:1 never right");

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
        await RegressedRoundAsync(FixerPushes("three"), "README.md:1 never right");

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

        await RegressedRoundAsync(FixerPushes("three"), "README.md:1 never right");

        Row.FixPushes.ShouldBeNull();
        var ring = Capped();
        ring.Detail.ShouldNotBeNull().ShouldContain("3 fix rounds so far and the review still asks for changes");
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
