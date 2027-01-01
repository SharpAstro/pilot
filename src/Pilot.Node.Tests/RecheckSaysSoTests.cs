using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// 'pilot: recheck' reviews a head the last verdict did not read, and a recheck that does nothing says so on the PR (pilot #2022, tianwen#2859).
/// </summary>
public sealed class RecheckSaysSoTests : PrRecheckTestsBase
{
    /// <summary>A later push, carried: the row's head is the new one while the last verdict read the old one.</summary>
    private string Carried()
    {
        var moved = PrOrigins.Push(Path.Combine(_root, "work-widget"), 7, "a merge of the base");
        _github.Prs["acme/widget#7"] = Pr("OPEN") with { Head = moved };
        _state.UpdatePrReview(Review().ShouldNotBeNull(), r => r with { Head = moved });
        return moved;
    }

    [Fact]
    public async Task ARecheckAtACarriedHeadStartsAReviewOfIt()
    {
        await ReviewedAsync();
        var moved = Carried();

        await LookAsync();

        var now = Review().ShouldNotBeNull();
        (now.State, now.Head).ShouldBe((PrReviewState.Reviewing, moved));
        _workers.Started.Count.ShouldBe(2);
        Handled().ShouldBe([$"recheck of widget#7: head {Short(moved)} was not the one reviewed ({Short(_head)}), review restarted"]);
        _github.IssueComments.ShouldBeEmpty();
    }

    [Fact]
    public async Task ARecheckJudgesTheHeadByItsOwnReadAndNotByTheWatchsRow()
    {
        await ReviewedAsync();
        var moved = PrOrigins.Push(Path.Combine(_root, "work-widget"), 7, "a later push");
        _github.Prs["acme/widget#7"] = Pr("OPEN") with { Head = moved };

        _recheck.Looked(["acme/widget"], [.. WatchRead().Select(p => p with { HeadSha = _head })]);
        await _recheck.WhenIdleAsync();

        Review().ShouldNotBeNull().Head.ShouldBe(moved);
        _workers.Started.Count.ShouldBe(2);
    }

    [Fact]
    public async Task AnUnreadHeadWithAFixerOnThePrIsLeftToItAndThePrIsTold()
    {
        await ReviewedAsync("changes");
        _state.UpdatePrReview(Review().ShouldNotBeNull(), r => r with { Fixer = "du1-fix-widget-7", FixerJob = "job-fix" });
        var moved = Carried();
        var started = _workers.Started.Count;

        await LookAsync();

        _workers.Started.Count.ShouldBe(started);
        var comment = _github.IssueComments.ShouldHaveSingleItem().Body;
        comment.ShouldContain(Short(moved));
        comment.ShouldContain("du1-fix-widget-7");
        Handled().ShouldHaveSingleItem().ShouldContain("du1-fix-widget-7");
    }

    [Fact]
    public async Task ARecheckThatDoesNothingLeavesOneCommentNamingTheHeadAndTheReason()
    {
        _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Pending, 0, 1);
        await ReviewedAsync();

        await LookAsync();

        var comment = _github.IssueComments.ShouldHaveSingleItem();
        comment.Number.ShouldBe(7);
        comment.Body.ShouldContain(Short(_head));
        comment.Body.ShouldContain("its checks are still running");
        comment.Body.ShouldContain("queued once they pass");
        Handled().ShouldHaveSingleItem().ShouldContain("its checks are still running");
        _state.Cards().ShouldNotContain(c => c.Kind == PrRecheck.UnsaidKind);
    }

    [Fact]
    public async Task TheRechecksOwnCommentIsNoAnswerToAnOpenDesignQuestion()
    {
        _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Pending, 0, 1);
        await ReviewedAsync();
        await LookAsync();
        _github.IssueComments.ShouldHaveSingleItem().Body.ShouldStartWith(PrRecheck.CommentMark);
        _state.UpdatePrReview(Review().ShouldNotBeNull(), r => r with
        {
            Findings = [new PrFinding { Path = "README.md", Line = 1, Body = "design: should this be a service?" }],
            DesignReads = 1, DesignAskedAt = DateTimeOffset.UtcNow.AddHours(-1),
        });

        await _reviews.SweepAsync(Ct);

        Review().ShouldNotBeNull().DesignAnswer.ShouldBeNull();
    }

    [Fact]
    public async Task ARefusedCommentIsAForYouCardNamingTheHeadAndTheReason()
    {
        _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Pending, 0, 1);
        await ReviewedAsync();
        _github.CommentFails = "HTTP 403: locked conversation";

        await LookAsync();

        var card = _state.Cards(openOnly: true).Where(c => c.Kind == PrRecheck.UnsaidKind).ShouldHaveSingleItem();
        card.Bin.ShouldBe(CardBin.ForYou);
        var detail = card.Detail.ShouldNotBeNull();
        detail.ShouldContain(Short(_head));
        detail.ShouldContain("its checks are still running");
        detail.ShouldContain("locked conversation");
        Handled().ShouldHaveSingleItem().ShouldContain("its checks are still running");
    }
}
