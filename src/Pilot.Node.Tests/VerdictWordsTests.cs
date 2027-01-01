using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The author is told the verdict as it was (pilot #2072): the status, the authoring session and its card read one function, so a pass with a nit is
/// never relayed as changes. The relay tests run on real git: the authoring session's worktree is a checkout of the branch.
/// </summary>
public sealed class VerdictWordsTests : PrFixTestsBase
{
    private const string Pr7 = "acme/widget#7";

    private string Other => Path.Combine(WidgetClone, ".claude", "worktrees", "author-seven");

    /// <summary>A session in a checkout of the PR's branch; what the node tells it is collected.</summary>
    private List<string> AuthorHoldsTheBranch()
    {
        RealGit();
        PrOrigins.Git(WidgetClone, "worktree", "add", "-q", "--track", "-b", "feature/seven", Other, "origin/feature/seven");
        _state.PutSession(Session("someone", SessionState.Working) with { Cwd = Other });
        var told = new List<string>();
        _reviews.TellSession = (_, text, _) =>
        {
            told.Add(text);
            return Task.FromResult<string?>(null);
        };
        return told;
    }

    [Fact]
    [Trait("Category", "Slow")] // real git: the authoring session's worktree is a checkout of the branch
    public async Task APassWithANitIsRelayedAsApprovedWithThePointAndTheStatusSaysTheSame()
    {
        var told = AuthorHoldsTheBranch();

        var row = await Review(Pr7, "approve", "README.md:1 the greeting could be shorter");
        await _reviews.SweepAsync(Ct);

        var said = $"approved at {CommitRefs.Short(row.Head)}, with 1 not-blocking point to make (N1.1)";
        var text = told.ShouldHaveSingleItem();
        text.ShouldContain($"pilot's review of {Pr7} {said}");
        text.ShouldContain("Nothing blocks it");
        text.ShouldContain("- N1.1: README.md:1 the greeting could be shorter");
        text.ShouldContain("The PR merges once they are made and the new head is reviewed");
        text.ShouldNotContain("asks for changes");
        _github.Statuses.Last().ShouldBe((row.Head, "success", said, _github.Statuses.Last().Url));
        var card = _state.Cards().Single(c => c.Kind == PrReviews.FixAuthorHoldsKind);
        card.Detail.ShouldNotBeNull().ShouldContain(said);
        card.Detail.ShouldNotBeNull().ShouldNotContain("asks for changes");
    }

    [Fact]
    [Trait("Category", "Slow")] // real git: the authoring session's worktree is a checkout of the branch
    public async Task AChangesVerdictStillSaysItAsksForChanges()
    {
        var told = AuthorHoldsTheBranch();

        var row = await Review(Pr7, "changes", "README.md:1 wrong");
        await _reviews.SweepAsync(Ct);

        var text = told.ShouldHaveSingleItem();
        text.ShouldContain($"pilot's review of {Pr7} asks for changes at {CommitRefs.Short(row.Head)}");
        text.ShouldContain("answer its findings yourself and push");
        _github.Statuses.Last().Description.ShouldStartWith($"asks for changes at {CommitRefs.Short(row.Head)}: ");
    }

    [Fact]
    public async Task ACommentWithNothingToMakeSaysCommentedAlone()
    {
        var row = await Review(Pr7, "comment");

        PrReviews.VerdictSaid(row).ShouldBe($"commented at {CommitRefs.Short(row.Head)}");
        _github.Statuses.Last().Description.ShouldBe($"commented at {CommitRefs.Short(row.Head)}");
    }
}
