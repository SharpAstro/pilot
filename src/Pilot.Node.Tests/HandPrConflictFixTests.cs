using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The controller's own passed hand PR that conflicts with its base is fixed by the node and re-reviewed, not rung as refused to queue (pilot #1776):
/// the node merges the base in when git can, otherwise one conflict fixer resolves it, and a live session holding the branch is told to do it itself.
/// Runs on the in-memory git: main and the branch edit the same line for the real conflict.
/// </summary>
public sealed class HandPrConflictFixTests : PrFixTestsBase
{
    private const string Pr7 = "acme/widget#7";

    private static RoleModels NodeModels() => new(new NodeSettings { MergeMethod = "squash" });

    private string Origin => Path.Combine(_root, "github", "widget.git");

    private string Other => Path.Combine(WidgetClone, ".claude", "worktrees", "other-seven");

    private int Reviewers() => _workers.Started.Count(s => s.Name.Contains("-review-"));

    /// <summary>
    /// The PR's branch edits one file and main moved on; GitHub reads the PR CONFLICTING. With <paramref name="sameLine"/> both edit README.md's first
    /// line, a real conflict; without, they touch different files and git merges them cleanly. Returns the PR's head.
    /// </summary>
    private string OwnBranch(bool sameLine)
    {
        string[] who = ["-c", "user.email=t@example.com", "-c", "user.name=t"];
        var work = Path.Combine(_root, "work-own");
        PrOrigins.Git(_root, "clone", "-q", Origin, work);
        PrOrigins.Git(work, "checkout", "-q", "-b", "feature/seven");
        File.WriteAllText(Path.Combine(work, sameLine ? "README.md" : "seven.txt"), "seven\n");
        PrOrigins.Git(work, "add", ".");
        PrOrigins.Git(work, [.. who, "commit", "-q", "-m", "seven"]);
        var head = PrOrigins.Git(work, "rev-parse", "HEAD");
        PrOrigins.Git(work, "push", "-q", "-f", "origin", "HEAD:refs/heads/feature/seven", "HEAD:refs/pull/7/head");
        PrOrigins.Git(work, "checkout", "-q", "main");
        File.WriteAllText(Path.Combine(work, sameLine ? "README.md" : "main.txt"), "main moved\n");
        PrOrigins.Git(work, "add", ".");
        PrOrigins.Git(work, [.. who, "commit", "-q", "-m", "main moves"]);
        PrOrigins.Git(work, "push", "-q", "origin", "HEAD:main");
        _github.Prs[Pr7] = GhAnswers.PullRequestByNumber(number: 7, head: head, url: "https://github.com/acme/widget/pull/7", title: "PR 7", author: "ada", baseBranch: "main", headRef: "feature/seven") with { Mergeable = "CONFLICTING" };
        _github.Queue = GhAnswers.MergeQueue("idle", head);
        _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Passing, 1, 1);
        _reviews.Models = NodeModels();
        return head;
    }

    /// <summary>
    /// As <see cref="OwnBranch"/> without a conflict, but main and the branch both edit the PR's own file (shared.txt, in different places), so git
    /// merges cleanly and the merged file is still not what the review read (R1.4). Returns the PR's head.
    /// </summary>
    private string OwnBranchWhoseFileTheBaseAlsoEdits()
    {
        string[] who = ["-c", "user.email=t@example.com", "-c", "user.name=t"];
        var work = Path.Combine(_root, "work-own");
        PrOrigins.Git(_root, "clone", "-q", Origin, work);
        File.WriteAllText(Path.Combine(work, "shared.txt"), "one\ntwo\nthree\nfour\nfive\nsix\n");
        PrOrigins.Git(work, "add", ".");
        PrOrigins.Git(work, [.. who, "commit", "-q", "-m", "shared"]);
        PrOrigins.Git(work, "push", "-q", "origin", "HEAD:main");
        PrOrigins.Git(work, "checkout", "-q", "-b", "feature/seven");
        File.WriteAllText(Path.Combine(work, "shared.txt"), "ONE\ntwo\nthree\nfour\nfive\nsix\n");
        PrOrigins.Git(work, "add", ".");
        PrOrigins.Git(work, [.. who, "commit", "-q", "-m", "seven"]);
        var head = PrOrigins.Git(work, "rev-parse", "HEAD");
        PrOrigins.Git(work, "push", "-q", "-f", "origin", "HEAD:refs/heads/feature/seven", "HEAD:refs/pull/7/head");
        PrOrigins.Git(work, "checkout", "-q", "main");
        File.WriteAllText(Path.Combine(work, "shared.txt"), "one\ntwo\nthree\nfour\nfive\nSIX\n");
        PrOrigins.Git(work, "add", ".");
        PrOrigins.Git(work, [.. who, "commit", "-q", "-m", "main moves"]);
        PrOrigins.Git(work, "push", "-q", "origin", "HEAD:main");
        _github.Prs[Pr7] = GhAnswers.PullRequestByNumber(number: 7, head: head, url: "https://github.com/acme/widget/pull/7", title: "PR 7", author: "ada", baseBranch: "main", headRef: "feature/seven") with { Mergeable = "CONFLICTING" };
        _github.Queue = GhAnswers.MergeQueue("idle", head);
        _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Passing, 1, 1);
        _reviews.Models = NodeModels();
        return head;
    }

    /// <summary>The PR passed review, and the sweeps that follow have run.</summary>
    private async Task PassedAsync()
    {
        await Review(Pr7, "approve");
        await _reviews.SweepAsync(Ct);
    }

    /// <summary>GitHub's own part: the PR's head is whatever the branch on the origin now is.</summary>
    private string GitHubFollowsTheBranch()
    {
        var head = PrOrigins.Git(Origin, "rev-parse", "refs/heads/feature/seven");
        PrOrigins.Git(Origin, "update-ref", "refs/pull/7/head", head);
        _github.Prs[Pr7] = _github.Prs[Pr7] with { Head = head, Mergeable = "MERGEABLE" };
        return head;
    }

    [Fact]
    public async Task AConflictGitMergesCleanlyIsPushedByTheNodeAndThePassIsCarriedWithNoFixer()
    {
        var head = OwnBranch(sameLine: false);

        await PassedAsync();

        Fixers.ShouldBeEmpty();
        var pushed = PrOrigins.Git(Origin, "rev-parse", "refs/heads/feature/seven");
        pushed.ShouldNotBe(head);
        PrOrigins.Git(Origin, "merge-base", head, pushed).ShouldBe(head, "the node's merge sits on the branch, never a force push");
        Row.ConflictTriedHead.ShouldBe(head);
        _state.Cards().ShouldNotContain(c => c.Kind == PrReviews.QueueRefusedKind);

        var moved = GitHubFollowsTheBranch();
        _github.Queue = GhAnswers.MergeQueue("idle", moved);
        _clock.Freeze();
        _clock.Advance(PrReviews.QueueLookEvery + TimeSpan.FromSeconds(1));
        await _reviews.SweepAsync(Ct);

        Row.Head.ShouldBe(moved);
        Row.Verdict.ShouldBe("approve");
        Reviewers().ShouldBe(1, "the pass is carried, no review of the new head starts");
        Fixers.ShouldBeEmpty();
        _github.Merged.ShouldBe([(7, moved, "squash")]);
    }

    /// <summary>The account limit opens, so a fixer start is held for a free slot; the returned outage lifts it.</summary>
    private TurnOutage OpenLimit()
    {
        _clock.Freeze();
        var outage = new TurnOutage(_state);
        _reviews.Gate = new StartGate(_state, _clock) { Outage = outage };
        var now = _clock.GetUtcNow();
        outage.OpenLimit(now.AddHours(1), "usage limit reached", now);
        return outage;
    }

    [Fact]
    public async Task AConflictFixerHeldForASlotWaitsWithoutCarryingAMovedHeadAndStartsAsAConflictFixerOnceTheSlotFrees()
    {
        var head = OwnBranch(sameLine: true);
        // The limit opens between the review's start and its verdict, so the verdict's own sweep finds the conflict fixer held for a slot.
        (await Run(Verbs.ReviewPr, Pr7, "controller")).Error.ShouldBeNull();
        var reviewer = _reviews.Of(PrRef.Parse(Pr7).ShouldNotBeNull()).ShouldNotBeNull().Reviewer;
        var outage = OpenLimit();
        (await Run(Verbs.PrVerdict, Pr7, reviewer, ["approve", "Looks right."])).Error.ShouldBeNull();
        await _reviews.GraceDone.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        await _reviews.SweepAsync(Ct);
        Fixers.ShouldBeEmpty();

        // The head moves while the fixer waits (R1.2): the pass is neither carried nor a review of the new head started.
        var reviewers = Reviewers();
        var moved = PrOrigins.Push(Path.Combine(_root, "work-own"), 7, "more code");
        _github.Prs[Pr7] = _github.Prs[Pr7] with { Head = moved };
        await _reviews.SweepAsync(Ct);
        Row.Head.ShouldBe(head);
        _state.Cards().ShouldNotContain(c => c.Kind == PrReviews.HeadCarriedKind);
        Reviewers().ShouldBe(reviewers);
        Fixers.ShouldBeEmpty();

        // The slot frees: the held start is still the conflict fixer it was asked as (R1.1).
        _clock.Advance(TimeSpan.FromMinutes(1));
        outage.Lift(_clock.GetUtcNow(), "test", "the limit has passed").ShouldBeTrue();
        _github.Prs[Pr7] = _github.Prs[Pr7] with { Head = head };
        await _reviews.SweepAsync(Ct);
        Fixers.ShouldHaveSingleItem().Brief.ShouldContain("git merge origin/main");
    }

    [Fact]
    [Trait("Category", "Slow")] // real git: the in-memory git merges per file, so only git itself merges two edits of one file cleanly
    public async Task ACleanMergeThatTouchesAFileOfThePrItselfIsNotCarriedItsNewHeadIsReviewed()
    {
        RealGit();
        // The node's merge makes a merge commit, and a CI runner has no identity of its own to make it with.
        PrOrigins.Git(WidgetClone, "config", "user.email", "t@example.com");
        PrOrigins.Git(WidgetClone, "config", "user.name", "t");
        var head = OwnBranchWhoseFileTheBaseAlsoEdits();

        await PassedAsync();

        Fixers.ShouldBeEmpty();
        var pushed = PrOrigins.Git(Origin, "rev-parse", "refs/heads/feature/seven");
        pushed.ShouldNotBe(head, "git merged the base in cleanly");
        var moved = GitHubFollowsTheBranch();
        _github.Queue = GhAnswers.MergeQueue("idle", moved);
        _clock.Freeze();
        _clock.Advance(PrReviews.QueueLookEvery + TimeSpan.FromSeconds(1));
        await _reviews.SweepAsync(Ct);
        await _reviews.SweepAsync(Ct);

        _state.Cards().ShouldNotContain(c => c.Kind == PrReviews.HeadCarriedKind);
        Reviewers().ShouldBe(2, "the base touched the PR's own file, so the new head is reviewed and the pass is not carried");
        _github.Merged.ShouldBeEmpty();
    }

    [Fact]
    [Trait("Category", "Slow")] // real git: a merge git itself refuses
    public async Task AMergeGitRefusesWithNoUnmergedFileIsNotAConflictAndStartsNoFixer()
    {
        RealGit();
        PrOrigins.Git(WidgetClone, "config", "user.email", "t@example.com");
        PrOrigins.Git(WidgetClone, "config", "user.name", "t");
        // A hook that refuses the merge commit: git fails the merge though no file is unmerged.
        TestDirs.WriteHook(Path.Combine(WidgetClone, ".git", "hooks", "pre-merge-commit"), "#!/bin/sh\necho refused >&2\nexit 1\n");
        var head = OwnBranch(sameLine: false);

        await PassedAsync();

        Fixers.ShouldBeEmpty("a refused merge with no unmerged file is no conflict for a fixer");
        PrOrigins.Git(Origin, "rev-parse", "refs/heads/feature/seven").ShouldBe(head);
        // The wait of the "could not be merged in by the node" path (the note it carries is the reason), not a fixer.
        Row.WaitingFor.ShouldNotBeNull().ShouldStartWith("a push that takes ");
    }

    [Fact]
    public async Task ARealConflictStartsExactlyOneFixerWhoseBriefSaysToMergeTheBaseAndItsPushIsReviewedAfreshAndQueued()
    {
        var head = OwnBranch(sameLine: true);

        await PassedAsync();
        await _reviews.SweepAsync(Ct);

        var start = Fixers.ShouldHaveSingleItem();
        start.Brief.ShouldContain("git merge origin/main");
        start.Brief.ShouldContain("conflict");
        start.Brief.ShouldContain("passed");
        PrOrigins.Git(Origin, "rev-parse", "refs/heads/feature/seven").ShouldBe(head, "the node pushed nothing: the conflict is the fixer's");
        _state.Cards().ShouldNotContain(c => c.Kind == PrReviews.QueueRefusedKind);
        _state.Cards().ShouldNotContain(c => c.Kind == PrRecheck.ConflictKind);

        // The fixer resolves it keeping both sides (-X ours keeps the branch's text of the one line) and pushes plainly.
        string[] who = ["-c", "user.email=t@example.com", "-c", "user.name=t"];
        PrOrigins.Git(FixWorktree, "fetch", "-q", "origin");
        PrOrigins.Git(FixWorktree, [.. who, "merge", "-q", "--no-edit", "-X", "ours", "origin/main"]);
        PrOrigins.Git(FixWorktree, "push", "-q", "origin", "HEAD:refs/heads/feature/seven", "HEAD:refs/pull/7/head");
        var fixedHead = PrOrigins.Git(FixWorktree, "rev-parse", "HEAD");
        _github.Prs[Pr7] = _github.Prs[Pr7] with { Head = fixedHead, Mergeable = "MERGEABLE" };
        _github.Queue = GhAnswers.MergeQueue("idle", fixedHead);

        await Round(fixedHead, "approve");
        await _reviews.SweepAsync(Ct);

        Reviewers().ShouldBe(2, "the fixer's push is reviewed afresh");
        Fixers.Length.ShouldBe(1, "and no second fixer starts");
        _github.Merged.ShouldBe([(7, fixedHead, "squash")]);
        Row.QueuedAt.ShouldNotBeNull();
    }

    [Fact]
    public async Task ALiveSessionInTheWorktreeThatHoldsTheBranchIsToldOnceAndNothingIsPushedOrFixed()
    {
        var head = OwnBranch(sameLine: true);
        PrOrigins.Git(WidgetClone, "worktree", "add", "-q", "--track", "-b", "feature/seven", Other, "origin/feature/seven");
        var author = Session("someone", SessionState.Working) with { Cwd = Other };
        _state.PutSession(author);
        var told = new List<(string Id, string Text)>();
        _reviews.TellSession = (id, text, _) => { told.Add((id, text)); return Task.FromResult<string?>(null); };

        await PassedAsync();
        _clock.Freeze();
        _clock.Advance(PrReviews.QueueLookEvery + TimeSpan.FromSeconds(1));
        await _reviews.SweepAsync(Ct);

        Fixers.ShouldBeEmpty();
        PrOrigins.Git(Origin, "rev-parse", "refs/heads/feature/seven").ShouldBe(head);
        var (id, text) = told.ShouldHaveSingleItem();
        id.ShouldBe(author.Id);
        text.ShouldContain("passed");
        text.ShouldContain("git merge origin/main");
        Row.WaitingFor.ShouldNotBeNull().ShouldStartWith("a push that takes ");
        _github.Merged.ShouldBeEmpty();
    }

    [Fact]
    public async Task SomeoneElsesPrIsLeftToTheWaitWithNoPushAndNoFixer()
    {
        var head = OwnBranch(sameLine: true);
        _github.Login = "grace";

        await PassedAsync();

        Fixers.ShouldBeEmpty();
        PrOrigins.Git(Origin, "rev-parse", "refs/heads/feature/seven").ShouldBe(head);
        Row.ConflictTriedHead.ShouldBeNull();
        Row.WaitingFor.ShouldNotBeNull().ShouldStartWith("a push that takes ");
    }

    [Fact]
    public async Task AForkIsLeftToTheWaitWithNoPushAndNoFixer()
    {
        var head = OwnBranch(sameLine: true);
        // Its review was started before the node left forks to the person: none is any more.
        (await Run(Verbs.ReviewPr, Pr7, "controller")).Error.ShouldBeNull();
        _github.Prs[Pr7] = _github.Prs[Pr7] with { Fork = true };

        await GiveVerdict(Row, Pr7, "approve", []);
        await _reviews.SweepAsync(Ct);

        Fixers.ShouldBeEmpty();
        PrOrigins.Git(Origin, "rev-parse", "refs/heads/feature/seven").ShouldBe(head);
        Row.WaitingFor.ShouldNotBeNull().ShouldStartWith("a push that takes ");
    }

    [Fact]
    public async Task AConflictFixerThatEndsWithoutAPushRaisesTheWaitCardAtOnceAndNoSecondFixerStartsAlsoAfterARestart()
    {
        var head = OwnBranch(sameLine: true);
        var said = new List<string>();
        _reviews.ResumeFixer = (_, text, _) => { said.Add(text); return Task.FromResult<string?>(null); };
        await PassedAsync();
        Fixers.ShouldHaveSingleItem();
        _state.PutSession(FixerSession(SessionState.Ended));

        await _reviews.SweepAsync(Ct);
        said.ShouldHaveSingleItem();
        _state.Cards().ShouldNotContain(c => c.Kind == PrReviews.WaitKind);

        await _reviews.SweepAsync(Ct);

        var card = _state.Cards(openOnly: true).Where(c => c.Kind == PrReviews.WaitKind).ShouldHaveSingleItem();
        (card.Bin, card.Choices.ShouldHaveSingleItem().Verb).ShouldBe((CardBin.ForYou, Verbs.FixPr));
        card.Detail.ShouldNotBeNull().ShouldContain("ended without pushing");
        _state.Cards().ShouldNotContain(c => c.Kind == PrReviews.FixEndedKind);
        Row.Fixer.ShouldBeNull();
        Row.State.ShouldNotBe(PrReviewState.Reviewing, "the end without a push is not 'its push was reviewed and approved'");

        // A restart: the same journal, a new node. Nothing starts by itself at this head.
        var state = new NodeState(_journal, _clock);
        var restarted = new PrReviews(state, _workers, _github, _git, new Planes(_git), new RepoCatalog(state, _options), _options, _clock)
        {
            SelfFinishGrace = TimeSpan.FromMilliseconds(1),
            Models = NodeModels(),
        };
        _clock.Freeze();
        _clock.Advance(PrReviews.QueueLookEvery + TimeSpan.FromSeconds(1));
        await restarted.SweepAsync(Ct);

        Fixers.Length.ShouldBe(1, "no second fixer at the same head");
        restarted.Of(Seven).ShouldNotBeNull().ConflictTriedHead.ShouldBe(head);
    }

    [Fact]
    public async Task TheConflictWaitCardsChoiceStartsAnotherFixerOnceThePersonPressesIt()
    {
        OwnBranch(sameLine: true);
        _reviews.ResumeFixer = (_, _, _) => Task.FromResult<string?>(null);
        await PassedAsync();
        _state.PutSession(FixerSession(SessionState.Ended));
        await _reviews.SweepAsync(Ct);
        await _reviews.SweepAsync(Ct);
        Fixers.ShouldHaveSingleItem();

        (await Run(Verbs.FixPr, Pr7, "controller")).Error.ShouldBeNull();
        Fixers.Length.ShouldBe(2);
    }

    [Fact]
    public async Task AConflictFixerSpendsNoFixRoundAndStartsEvenWhenTheRoundsAreUsedUp()
    {
        OwnBranch(sameLine: true);
        (await Run(Verbs.ReviewPr, Pr7, "controller")).Error.ShouldBeNull();
        _state.PutPrReview(Row with { FixRound = 13, Rounds = RunawayHeld(), FixPushes = 13 });
        (await Run(Verbs.PrVerdict, Pr7, Row.Reviewer, "approve", "Fine.")).Error.ShouldBeNull();
        await _reviews.SweepAsync(Ct);

        Fixers.ShouldHaveSingleItem();
        (Row.FixRound, Row.FixPushes).ShouldBe((13, 13));
        _state.Cards().ShouldNotContain(c => c.Kind == PrReviews.FixCappedKind || c.Kind == PrReviews.NoFixerKind);
    }

    [Fact]
    public async Task AQueueDropForAMergeConflictTakesTheSamePathInsteadOfRingingAtOnce()
    {
        var head = OwnBranch(sameLine: false);
        _github.Prs[Pr7] = _github.Prs[Pr7] with { Mergeable = "MERGEABLE" };
        await PassedAsync();
        Row.QueuedAt.ShouldNotBeNull();
        PrOrigins.Git(Origin, "rev-parse", "refs/heads/feature/seven").ShouldBe(head);

        _github.Prs[Pr7] = _github.Prs[Pr7] with { Mergeable = "CONFLICTING" };
        _clock.Freeze();
        _github.Queue = GhAnswers.MergeQueue("dropped", head, removedAt: _clock.GetUtcNow().AddMinutes(1), removedReason: "MERGE_CONFLICT");
        _clock.Advance(PrReviews.QueueLookEvery + TimeSpan.FromMinutes(1));
        await _reviews.SweepAsync(Ct);

        _state.Cards().ShouldNotContain(c => c.Kind == PrReviews.QueueDroppedKind);
        Row.QueuedAt.ShouldBeNull();
        Row.ConflictTriedHead.ShouldBe(head);
        PrOrigins.Git(Origin, "rev-parse", "refs/heads/feature/seven").ShouldNotBe(head, "the node took the base in");
    }

    /// <summary>The own PR conflicts, its author claimed the head while it was reviewed, and the review passed: no conflict fixer yet.</summary>
    private async Task PassedUnderAClaimAsync()
    {
        _clock.Freeze();
        OwnBranch(sameLine: true);
        (await Run(Verbs.ReviewPr, Pr7, "controller")).Error.ShouldBeNull();
        (await Run(Verbs.ClaimPr, Pr7, "du1-author", "resolving it")).Error.ShouldBeNull();
        await GiveVerdict(Row, Pr7, "approve", []);
        await _reviews.SweepAsync(Ct);
        await _reviews.SweepAsync(Ct);
        Fixers.ShouldBeEmpty();
    }

    [Fact]
    public async Task AConflictFixerAClaimRefusedStartsOnceTheClaimIsGivenUp()
    {
        await PassedUnderAClaimAsync();

        (await Run(Verbs.UnclaimPr, Pr7, "du1-author")).Error.ShouldBeNull();
        _clock.Advance(PrReviews.QueueLookEvery + TimeSpan.FromSeconds(1));
        await _reviews.SweepAsync(Ct);
        await _reviews.SweepAsync(Ct);

        Fixers.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task AConflictFixerAClaimRefusedStartsOnceItsTimeIsPast()
    {
        await PassedUnderAClaimAsync();

        _clock.Advance(PrReviews.ClaimDefault);
        await _reviews.SweepAsync(Ct);
        await _reviews.SweepAsync(Ct);

        Fixers.ShouldHaveSingleItem();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFixerOfAConflictingPassWithPointsCountsThePointsItsBriefListedOnNoChangeNeeded(bool noChange)
    {
        OwnBranch(sameLine: true);
        (await Run(Verbs.ReviewPr, Pr7, "controller")).Error.ShouldBeNull();
        (await Run(Verbs.PrVerdict, Pr7, Row.Reviewer, "approve", "Fine.\n\n## Not blocking\n- the title could be shorter in README.md:2\n")).Error.ShouldBeNull();
        await _reviews.SweepAsync(Ct);
        var brief = Fixers.ShouldHaveSingleItem().Brief;
        brief.ShouldContain("the title could be shorter");
        brief.ShouldContain("reads this PR as conflicting with its base");
        // The points' fixer, started at the verdict, takes the base in; it is not the conflict fixer (pilot #2021).
        Row.FixingConflict.ShouldBeNull();

        (await Run(Verbs.EndFix, Pr7, Row.Fixer.ShouldNotBeNull(), noChange ? [Verbs.NoChangeFlag, "right as it is"] : ["right as it is"])).Error.ShouldBeNull();
        _state.PutSession(FixerSession(SessionState.Ended) with { LastResponseAt = _clock.GetUtcNow() });
        await _reviews.SweepAsync(Ct);

        (Row.FollowUpPoints ?? []).Length.ShouldBe(noChange ? 1 : 0);
        var detail = _state.Cards().Where(c => c.Kind == PrReviews.FixEndedOnPurposeKind).ShouldHaveSingleItem().Detail.ShouldNotBeNull();
        detail.Contains("points not made", StringComparison.Ordinal).ShouldBe(!noChange);
    }
}
