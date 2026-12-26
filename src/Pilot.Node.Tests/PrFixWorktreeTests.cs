using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A fixer on a PR whose branch is already checked out in another worktree of the clone (pilot #682): it borrows a clean,
/// current, unoccupied worktree under .claude/worktrees, and otherwise works in fix-&lt;repo&gt;-&lt;n&gt; detached at the branch head.
/// </summary>
public sealed class PrFixWorktreeTests : PrFixTestsBase
{
    private string Other => Path.Combine(WidgetClone, ".claude", "worktrees", "other-seven");

    private void CheckOutBranchElsewhere() =>
        PrOrigins.Git(WidgetClone, "worktree", "add", "-q", "--track", "-b", "feature/seven", Other, "origin/feature/seven");

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ACleanWorktreeOnTheBranchAtItsRemoteHeadIsBorrowed()
    {
        CheckOutBranchElsewhere();
        var row = await Review("acme/widget#7", "changes", "README.md:1 wrong");

        var start = Fixers.ShouldHaveSingleItem();
        start.Plane.ShouldBe("other-seven");
        row.FixWorktree.ShouldBe(Other);
        row.FixWorktreeBorrowed.ShouldBe(true);
        row.FixDetached.ShouldBeNull();
        Directory.Exists(FixWorktree).ShouldBeFalse();
        start.Brief.ShouldContain("belongs to someone else");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ADirtyWorktreeOnTheBranchGetsADetachedFixPlane()
    {
        CheckOutBranchElsewhere();
        File.WriteAllText(Path.Combine(Other, "scratch.txt"), "mine");
        var row = await Review("acme/widget#7", "changes", "README.md:1 wrong");

        await AssertDetachedAsync(row);
        Directory.Exists(Other).ShouldBeTrue();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AWorktreeHeldByALiveNonFixerSessionStartsNoFixerAndRaisesOneCardNamingIt()
    {
        CheckOutBranchElsewhere();
        _state.PutSession(Session("someone", SessionState.Working) with { Cwd = Other });
        await Review("acme/widget#7", "comment", Question);

        var refused = await Run(Verbs.FixPr, "acme/widget#7", "controller", "Keep", "it", "a", "library");

        refused.Error.ShouldNotBeNull().ShouldContain("someone");
        Fixers.ShouldBeEmpty();
        _state.Cards().Where(c => c.Kind == PrReviews.FixAuthorHoldsKind).ShouldHaveSingleItem().Detail.ShouldNotBeNull().ShouldContain("someone");
        // The same reason answers a recheck, so it starts none either.
        (await _reviews.WhyNoFixerAsync(Seven, _reviews.Of(Seven).ShouldNotBeNull(), Ct)).ShouldNotBeNull().ShouldContain("someone");
    }

    [Fact]
    [Trait("Category", "Slow")] // real git: the authoring session's worktree is a checkout of the branch
    public async Task APostedReviewOnABranchTheAuthoringSessionHoldsRaisesOnlyTheAuthorHoldsCard()
    {
        CheckOutBranchElsewhere();
        _state.PutSession(Session("someone", SessionState.Working) with { Cwd = Other });

        // The post path: the review asks for changes, the fixer is refused, and the refusal's own card is the only one.
        await Review("acme/widget#7", "changes", "README.md:1 wrong");

        Fixers.ShouldBeEmpty();
        var cards = _state.Cards().Where(c => c.Subject == Verbs.PrTarget("acme/widget", 7)
            && c.Kind is PrReviews.FixAuthorHoldsKind or PrReviews.FixFailedKind or PrReviews.FixOfferKind).ToArray();
        cards.Select(c => c.Kind).ShouldBe([PrReviews.FixAuthorHoldsKind]);
    }

    [Fact]
    [Trait("Category", "Slow")] // real git: the authoring session's worktree is a checkout of the branch
    public async Task TheAuthoringSessionThatHoldsTheBranchIsToldOnceWhatTheReviewAsksOfIt()
    {
        // pilot #684: on tianwen#1975 the author had no way to know a review waited on it.
        CheckOutBranchElsewhere();
        var author = Session("someone", SessionState.Working) with { Cwd = Other };
        _state.PutSession(author);
        var told = new List<(string Id, string Text)>();
        _reviews.TellSession = (id, text, _) => { told.Add((id, text)); return Task.FromResult<string?>(null); };

        await Review("acme/widget#7", "changes", "README.md:1 wrong");
        await _reviews.SweepAsync(Ct);

        Fixers.ShouldBeEmpty();
        var (id, text) = told.ShouldHaveSingleItem();
        id.ShouldBe(author.Id);
        text.ShouldContain("pilot's review of acme/widget#7 asks for changes");
        text.ShouldContain("No fixer was started for it, because you hold");
    }

    [Fact]
    [Trait("Category", "Slow")] // real git: the authoring session's worktree is a checkout of the branch
    public async Task ACommentThatAnswersADesignQuestionOnABranchTheAuthoringSessionHoldsRaisesOnlyTheAuthorHoldsCard()
    {
        CheckOutBranchElsewhere();
        _state.PutSession(Session("someone", SessionState.Working) with { Cwd = Other });
        await Review("acme/widget#7", "comment", Question);

        // The comment-answer path (ActOnCommentAnswerAsync): the answer starts the fixer, the start is refused, and the
        // refusal's own card is the only one: a second FixFailed card would ring twice.
        _github.PrConversation.Enqueue((7, new PrComment("ada", "Keep it a library, no service.", DateTimeOffset.UtcNow + TimeSpan.FromMinutes(1), "MEMBER")));
        await _reviews.SweepAsync(Ct);

        Fixers.ShouldBeEmpty();
        var cards = _state.Cards().Where(c => c.Subject == Verbs.PrTarget("acme/widget", 7)
            && c.Kind is PrReviews.FixAuthorHoldsKind or PrReviews.FixFailedKind or PrReviews.FixOfferKind).ToArray();
        cards.Select(c => c.Kind).ShouldBe([PrReviews.FixAuthorHoldsKind]);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task EndingTheFixerLeavesABorrowedFolderInPlace()
    {
        CheckOutBranchElsewhere();
        await Review("acme/widget#7", "changes", "README.md:1 wrong");
        Row.FixWorktreeBorrowed.ShouldBe(true);

        _github.Prs["acme/widget#7"] = _github.Prs["acme/widget#7"] with { State = "MERGED" };
        await _reviews.SweepAsync(Ct);

        Row.Fixer.ShouldBeNull();
        Row.FixWorktree.ShouldBeNull();
        Row.FixWorktreeBorrowed.ShouldBeNull();
        Directory.Exists(Other).ShouldBeTrue();
        PrOrigins.Git(Other, "symbolic-ref", "--short", "HEAD").ShouldBe("feature/seven");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ARefusedStartNamesTheWorktreeThatHoldsTheBranchAndWhyItWasNotUsed()
    {
        // The holder lies outside .claude/worktrees, and .claude/worktrees is a file, so the detached add fails as well.
        // Real git: the test is about the error text git gives for a worktree add into a path under a file.
        RealGit();
        await Review("acme/widget#7", "comment", Question);
        var elsewhere = Path.Combine(_root, "elsewhere-seven");
        PrOrigins.Git(WidgetClone, "worktree", "add", "-q", "--track", "-b", "feature/seven", elsewhere, "origin/feature/seven");
        var worktrees = Path.Combine(WidgetClone, ".claude", "worktrees");
        if (Directory.Exists(worktrees))
        {
            Directory.Delete(worktrees, recursive: true);
        }
        Directory.CreateDirectory(Path.Combine(WidgetClone, ".claude"));
        File.WriteAllText(worktrees, "not a folder");

        var refused = await Run(Verbs.FixPr, "acme/widget#7", "controller", "Keep", "it", "a", "library");

        refused.Error.ShouldNotBeNull().ShouldContain(elsewhere);
        Fixers.ShouldBeEmpty();
        var card = _state.Cards(openOnly: true).Where(c => c.Kind == PrReviews.FixFailedKind).ShouldHaveSingleItem();
        card.Detail.ShouldNotBeNull().ShouldContain(elsewhere);
        card.Detail.ShouldNotBeNull().ShouldContain("outside");
    }

    private const string Question = "README.md:1 design: should this be a service at all?";

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ADesignAnswerWhoseStartIsRefusedKeepsTheAnswerAndItsFailedCardStartsTheFixerWithIt()
    {
        await Review("acme/widget#7", "comment", Question);
        _workers.Fail = new FlightException("claude refused to start");

        (await Run(Verbs.FixPr, "acme/widget#7", "controller", "Keep", "it", "a", "library")).Error.ShouldNotBeNull();

        Row.DesignAnswer.ShouldBe("Keep it a library");
        Fixers.ShouldBeEmpty();
        var failed = _state.Cards(openOnly: true).Where(c => c.Kind == PrReviews.FixFailedKind).ShouldHaveSingleItem();
        var choice = failed.Choices.ShouldHaveSingleItem();
        choice.Verb.ShouldBe(Verbs.FixPr);
        _state.Decisions(kind: DecisionKinds.Design).ShouldBeEmpty();

        _workers.Fail = null;
        (await Run(choice.Verb, "acme/widget#7", "controller")).Error.ShouldBeNull();

        Fixers.ShouldHaveSingleItem().Brief.ShouldContain("Keep it a library");
        _state.Decisions(kind: DecisionKinds.Design).ShouldHaveSingleItem();
        _state.Cards(openOnly: true).ShouldNotContain(c => c.Kind == PrReviews.FixFailedKind);
    }

    private Task AssertDetachedAsync(PrReviewRow row)
    {
        var start = Fixers.ShouldHaveSingleItem();
        start.Plane.ShouldBe("fix-widget-7");
        row.FixWorktree.ShouldBe(FixWorktree);
        row.FixDetached.ShouldBe(true);
        row.FixWorktreeBorrowed.ShouldBeNull();
        PrOrigins.Git(WidgetClone, "rev-parse", "refs/remotes/origin/feature/seven").ShouldBe(PrOrigins.Git(FixWorktree, "rev-parse", "HEAD"));
        start.Brief.ShouldContain("git push origin HEAD:refs/heads/feature/seven");
        return Task.CompletedTask;
    }
}
