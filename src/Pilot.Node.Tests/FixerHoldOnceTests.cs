using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A hold says itself once (pilot #1513, tianwen#2593): the same fixer work at the same PR head, found again after a press that changed nothing or a
/// fresh review, reopens its earlier pr-fixer-work-held card instead of raising a second identical one (c35522 after c35507), and the 'is not queued or
/// merged' line is written once per PR, cause and head rather than every sweep.
/// </summary>
public sealed class FixerHoldOnceTests : PrFixTestsBase
{
    private void GreenAndQueueing(string head)
    {
        _github.Prs["acme/widget#7"] = _github.Prs["acme/widget#7"] with { Draft = false };
        _github.Queue = GhAnswers.MergeQueue("idle", head);
        _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Passing, 1, 1);
    }

    /// <summary>The row of a fixer that has gone from it: a passing review of the same head, the fix worktree left on disk.</summary>
    private void PassedWithNoFixerOnTheRow()
    {
        _state.PutPrReview(Row with { Verdict = "approve", Findings = [], Fixer = null, FixerJob = null, FixWorktree = null, FixWorktreeBorrowed = null, FixDetached = null });
    }

    private async Task<CardRow> HeldAsync(bool unreadable)
    {
        await Review("acme/widget#7", "changes", "README.md:1 wrong");
        if (!unreadable)
        {
            File.WriteAllText(Path.Combine(FixWorktree, "half.txt"), "not committed\n");
        }
        PassedWithNoFixerOnTheRow();
        GreenAndQueueing(Row.Head);
        if (unreadable)
        {
            StatusFailsIn(FixWorktree);
        }
        await _reviews.SweepAsync(Ct);
        await _reviews.SweepAsync(Ct);
        return HeldCards().ShouldHaveSingleItem();
    }

    private List<CardRow> HeldCards() => [.. _state.Cards().Where(c => c.Kind == PrReviews.FixerWorkHeldKind)];

    /// <summary>The press: the person's choice closes the card, and the verb it names starts a fresh review, which passes the same head.</summary>
    private async Task PressedReviewThatPassesAsync(CardRow card)
    {
        _state.CloseCard(card.Id, PrReviews.ReviewAgainLabel, "controller");
        (await Run(Verbs.ReviewPr, "acme/widget#7", "controller")).Error.ShouldBeNull();
        (await Run(Verbs.PrVerdict, "acme/widget#7", Row.Reviewer, ["approve", AnswersOf(Row) + "Fine."])).Error.ShouldBeNull();
        GreenAndQueueing(Row.Head);
        await _reviews.SweepAsync(Ct);
        await _reviews.SweepAsync(Ct);
    }

    private void SameHoldOnceOnTheFirstCard(CardRow first)
    {
        var cards = HeldCards().ShouldHaveSingleItem();
        cards.Id.ShouldBe(first.Id);
        cards.State.ShouldBe(CardState.Open);
        cards.Detail.ShouldNotBeNull().ShouldContain("the same hold");
        cards.Detail.ShouldContain(first.Id);
        cards.Detail.ShouldContain("did not change the folder");
        new RepeatDetector(_state, new FailureLedger(), _clock).Look().ShouldBeEmpty();
        _state.Cards().ShouldNotContain(c => c.Kind == CardKinds.RepeatTask);
    }

    [Fact]
    public async Task TheUnreadableFolderCardPressedToReviewAgainReopensItselfWhenTheReviewPassesTheSameHead()
    {
        var first = await HeldAsync(unreadable: true);

        await PressedReviewThatPassesAsync(first);

        SameHoldOnceOnTheFirstCard(first);
        _github.Merged.ShouldBeEmpty();
    }

    [Fact]
    [Trait("Category", "Slow")] // real git: an uncommitted file in a real worktree
    public async Task AFreshReviewOfTheSameHeadAndTheSameFilesReopensTheOneCardInsteadOfRaisingASecond()
    {
        RealGit();
        var first = await HeldAsync(unreadable: false);

        await PressedReviewThatPassesAsync(first);

        SameHoldOnceOnTheFirstCard(first);
        File.Exists(Path.Combine(FixWorktree, "half.txt")).ShouldBeTrue();
    }

    [Fact]
    [Trait("Category", "Slow")] // real git: an uncommitted file in a real worktree
    public async Task AnotherSweepOfAnOpenHoldRaisesNothingAndLeavesItsWordsAlone()
    {
        RealGit();
        var first = await HeldAsync(unreadable: false);
        var detail = first.Detail;

        await _reviews.SweepAsync(Ct);
        await _reviews.SweepAsync(Ct);

        HeldCards().ShouldHaveSingleItem().Detail.ShouldBe(detail);
    }

    [Fact]
    public async Task APersonsDismissalIsNotUndoneByTheSameHoldFoundAgain()
    {
        var first = await HeldAsync(unreadable: true);
        _state.CloseCard(first.Id, "dismissed", "controller");

        (await Run(Verbs.ReviewPr, "acme/widget#7", "controller")).Error.ShouldBeNull();
        (await Run(Verbs.PrVerdict, "acme/widget#7", Row.Reviewer, ["approve", AnswersOf(Row) + "Fine."])).Error.ShouldBeNull();
        GreenAndQueueing(Row.Head);
        await _reviews.SweepAsync(Ct);
        await _reviews.SweepAsync(Ct);

        var cards = HeldCards().ShouldHaveSingleItem();
        cards.Id.ShouldBe(first.Id);
        cards.State.ShouldBe(CardState.Closed);
        _github.Merged.ShouldBeEmpty();
    }

    [Fact]
    [Trait("Category", "Slow")] // real git: a second file in a real worktree
    public async Task OtherFilesInTheFolderRaiseANewCard()
    {
        RealGit();
        var first = await HeldAsync(unreadable: false);
        _state.CloseCard(first.Id, PrReviews.ReviewAgainLabel, "controller");
        File.WriteAllText(Path.Combine(FixWorktree, "more.txt"), "also not committed\n");

        await _reviews.SweepAsync(Ct);

        var cards = HeldCards();
        cards.Count.ShouldBe(2);
        var second = cards.Single(c => c.Id != first.Id);
        second.State.ShouldBe(CardState.Open);
        second.Detail.ShouldNotBeNull().ShouldContain("more.txt");
        second.Detail.ShouldNotContain("the same hold");
    }

    private string NodeLogText()
    {
        var logs = Path.Combine(_options.DataFolder, "logs");
        return Directory.Exists(logs)
            ? string.Concat(Directory.EnumerateFiles(logs, "node*").Select(f =>
            {
                using var stream = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                return reader.ReadToEnd();
            }))
            : "";
    }

    private int HeldLines() => NodeLogText().Split('\n').Count(l => l.Contains("pr-review: acme/widget#7 is not queued or merged:", StringComparison.Ordinal));

    [Fact]
    public async Task ThreeSweepsOfOneHeldPrWriteTheNotQueuedLineOnceAndAChangedCauseWritesItOnceMore()
    {
        await HeldAsync(unreadable: true);
        await _reviews.SweepAsync(Ct);
        HeldLines().ShouldBe(1);

        // Another cause: a fixer of the PR is live again.
        _state.PutSession(Session("du1-fix-widget-7", SessionState.Working, "feed1234") with { Role = SessionRole.Fixer, Pr = 7, Repo = "widget", Cwd = FixWorktree });
        await _reviews.SweepAsync(Ct);
        await _reviews.SweepAsync(Ct);

        HeldLines().ShouldBe(2);
    }
}
