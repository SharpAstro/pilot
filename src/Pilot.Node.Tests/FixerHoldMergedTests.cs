using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// Once a PR landed, nothing about its fixer offers a push or a second fixer (pilot #1488; pilot#1487, where a fixer ended three seconds before the
/// merge and rang 'ended without a push' for a commit that could never be pushed). The follow-up's one Handled line is the only word left.
/// </summary>
public sealed class FixerHoldMergedTests : PrFixTestsBase
{
    private string Origin => Path.Combine(_root, "github", "widget.git");

    private string FixerCommits()
    {
        File.WriteAllText(Path.Combine(FixWorktree, "fixed.txt"), "fixed\n");
        PrOrigins.Git(FixWorktree, "add", ".");
        PrOrigins.Git(FixWorktree, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "the fix");
        return PrOrigins.Git(FixWorktree, "rev-parse", "HEAD");
    }

    /// <summary>The fake gh creates the follow-up PR 71 as GitHub would, once CreateAsync is called.</summary>
    private void CreatingMakesPr71(string tip, Action<string>? also = null)
    {
        _github.OnCall = call =>
        {
            if (call == nameof(IGitHub.CreateAsync))
            {
                PrOrigins.Git(Origin, "update-ref", "refs/pull/71/head", tip);
                _github.Prs["acme/widget#71"] = Pr("acme/widget", 71, tip, "ada") with { HeadRef = "feature/seven-followup-7" };
            }
            also?.Invoke(call);
            return Task.CompletedTask;
        };
    }

    private IEnumerable<CardRow> Cards(string kind) => _state.Cards().Where(c => c.Kind == kind);

    [Fact]
    [Trait("Category", "Slow")] // real git: the fixer's worktree commits past the PR head, which the follow-up PR pushes
    public async Task ASweepThatReadsThePrMergedClosesItsFixEndedAndHeldCardsAndLeavesOnlyTheFollowUpLine()
    {
        await Review("acme/widget#7", "changes", "README.md:1 wrong");
        var tip = FixerCommits();
        CreatingMakesPr71(tip);
        var subject = Verbs.PrTarget("acme/widget", 7);
        _state.RaiseCard(CardBin.ForYou, PrReviews.FixEndedKind, subject, "acme/widget#7: the fixer ended without a push", "left a commit",
            [new CardChoice { Label = "Push its commits", Verb = Verbs.PushFix, Target = subject }]);
        _state.RaiseCard(CardBin.ForYou, PrReviews.FixerWorkHeldKind, subject, "acme/widget#7 is held: its fixer left work not pushed", "held");
        _github.Prs["acme/widget#7"] = _github.Prs["acme/widget#7"] with { State = "MERGED" };
        var before = _state.Cards().Select(c => c.Id).ToHashSet();

        await _reviews.SweepAsync(Ct);

        Cards(PrReviews.FixEndedKind).ShouldAllBe(c => c.State == CardState.Closed);
        Cards(PrReviews.FixerWorkHeldKind).ShouldAllBe(c => c.State == CardState.Closed);
        Cards(PrReviews.FixFollowUpKind).ShouldHaveSingleItem().Bin.ShouldBe(CardBin.Handled);
        // The only new card about the merged PR is the follow-up's one line (the follow-up PR's own review-started line is about #71, not #7).
        _state.Cards().Where(c => !before.Contains(c.Id) && c.Subject == subject).ShouldHaveSingleItem().Kind.ShouldBe(PrReviews.FixFollowUpKind);
    }

    private static readonly string[] PrActingKinds =
        [PrReviews.MergeKind, PrReviews.QueueRefusedKind, PrReviews.FixEndedKind, PrReviews.FixerWorkHeldKind, PrReviews.FixHeadMovedKind, PrReviews.PushedUnreviewedKind];

    private void RaisePrActingCardsOfSeven()
    {
        var subject = Verbs.PrTarget("acme/widget", 7);
        foreach (var kind in PrActingKinds)
        {
            _state.RaiseCard(CardBin.ForYou, kind, subject, $"{kind} on acme/widget#7", "detail");
        }
    }

    [Fact]
    public async Task AnOpenPrWhoseRowNamesAFixerKeepsEveryPrActingCardOpen()
    {
        await Review("acme/widget#7", "changes", "README.md:1 wrong");
        RaisePrActingCardsOfSeven();

        await _reviews.SweepAsync(Ct);

        _reviews.Of(PrRef.Parse("acme/widget#7").ShouldNotBeNull()).ShouldNotBeNull().Fixer.ShouldNotBeNull();
        foreach (var kind in PrActingKinds)
        {
            Cards(kind).ShouldHaveSingleItem().State.ShouldBe(CardState.Open);
        }
    }

    [Fact]
    public async Task AMergedPrWhoseFixerWorktreeWillNotGoStillHasEveryPrActingCardClosedNamingMerged()
    {
        await Review("acme/widget#7", "changes", "README.md:1 wrong");
        RaisePrActingCardsOfSeven();
        _github.Prs["acme/widget#7"] = _github.Prs["acme/widget#7"] with { State = "MERGED" };
        // The worktree removal is refused, so EndFixerAsync keeps the Fixer on the row and the sweep's Fixer: null filter would skip the PR.
        _testGit.Intercept = (args, _) => args is ["worktree", "remove", ..] ? new GitRun(128, "", "fatal: cannot remove: in use") : null;

        await _reviews.SweepAsync(Ct);

        _reviews.Of(PrRef.Parse("acme/widget#7").ShouldNotBeNull()).ShouldNotBeNull().Fixer.ShouldNotBeNull();
        foreach (var kind in PrActingKinds)
        {
            var card = Cards(kind).ShouldHaveSingleItem();
            card.State.ShouldBe(CardState.Closed);
            card.Outcome.ShouldNotBeNull().ShouldContain("is merged");
        }
    }

    [Fact]
    [Trait("Category", "Slow")] // real git: the fixer's commit in its worktree, pushed to the fake origin as the follow-up PR
    public async Task AFixerThatEndsWithACommitWhileTheFirstReadSaysOpenAndTheReReadSaysMergedRingsNoFixEndedCardAndFollowsUp()
    {
        await Review("acme/widget#7", "changes", "README.md:1 wrong");
        var tip = FixerCommits();
        _state.PutSession(FixerSession(SessionState.Ended));
        // GitHub says OPEN on the sweep's first read of the PR and MERGED on every read after it.
        var reads = 0;
        CreatingMakesPr71(tip);
        // The fake's PullRequestOfAsync reports through OnPullRequestRead, not OnCall; the hook runs before the lookup, so the second read answers MERGED.
        _github.OnPullRequestRead = key =>
        {
            if (key == "acme/widget#7" && Interlocked.Increment(ref reads) > 1)
            {
                _github.Prs["acme/widget#7"] = _github.Prs["acme/widget#7"] with { State = "MERGED" };
            }
        };

        await _reviews.SweepAsync(Ct);

        Cards(PrReviews.FixEndedKind).ShouldBeEmpty();
        Cards(PrReviews.FixFollowUpKind).ShouldHaveSingleItem().Bin.ShouldBe(CardBin.Handled);
        _github.Created.ShouldHaveSingleItem();
    }
}
