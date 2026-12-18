using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>The planner, worker and fixer briefs say how the Invariant category works, so a guard is tagged and a check runs it.</summary>
public sealed class InvariantBriefTests
{
    private static readonly FlightRow Flight = new()
    {
        Code = "PIL1", Repo = "pilot", RepoPath = "/r/pilot", Issue = 1, Branch = "flight/pil1", Worktree = "/r/pilot/.claude/worktrees/pil1",
        Base = "origin/main", State = FlightState.Flying, CreatedAt = DateTimeOffset.UnixEpoch,
    };

    [Fact]
    public void ThePlannerIsToldTheNodeWidensAFilteredTestAndABuildOnlyCheckRunsNone()
    {
        var brief = Briefs.Plan(Flight, [], "pilot");

        brief.ShouldContain("|Category=Invariant");
        brief.ShouldContain("runs none");
        brief.ShouldContain("test classes that read the types the flight changed");
        brief.ShouldContain("Slow classes that call the verbs");
    }

    [Fact]
    public void TheWorkerIsToldANewRepoWideGuardCarriesTheInvariantTrait()
    {
        var leg = new LegRow { Flight = "PIL1", Name = "g", Order = 1, Goal = "g", DoneWhen = "d", State = LegState.Planned };

        Briefs.For(Flight, leg, [leg]).ShouldContain("[Trait(\"Category\", \"Invariant\")]");
    }

    [Fact]
    public void TheWorkerOfAFollowUpIssueIsToldToReportEachPointAsKeyAddressedFileLine()
    {
        var leg = new LegRow { Flight = "PIL1", Name = "g", Order = 1, Goal = "g", DoneWhen = "d", State = LegState.Planned };

        Briefs.For(Flight with { Title = "Follow-up of PIL0: points left" }, leg, [leg]).ShouldContain("| addressed | file:line |");
        Briefs.For(Flight, leg, [leg]).ShouldNotContain("| addressed | file:line |");
    }

    [Fact]
    public void TheFixerIsToldANewRepoWideGuardCarriesTheInvariantTrait()
    {
        var review = new PrReviewRow { Repo = "SharpAstro/pilot", Number = 1, Head = "abcdef012345", Base = "main", FixWorktree = "/r/fix",
            Url = "https://github.com/SharpAstro/pilot/pull/1", ClonePath = "/r", Worktree = "/r/.claude/worktrees/review-pilot-1", Reviewer = "r",
            State = PrReviewState.Closed, StartedAt = DateTimeOffset.UnixEpoch,
        };

        Briefs.FixPr(review, "feature", null).ShouldContain("[Trait(\"Category\", \"Invariant\")]");
    }

    [Fact]
    public void TheFixerIsToldNeverToPushACommitItHasNotBuiltAndWhatToDoWhenItCannotBuild()
    {
        // pilot #1351: tianwen #2508's fixer pushed a commit whose own subject said "(not built)", and it broke every build leg.
        var review = new PrReviewRow { Repo = "SharpAstro/pilot", Number = 1, Head = "abcdef012345", Base = "main", FixWorktree = "/r/fix",
            Url = "https://github.com/SharpAstro/pilot/pull/1", ClonePath = "/r", Worktree = "/r/.claude/worktrees/review-pilot-1", Reviewer = "r",
            State = PrReviewState.Closed, StartedAt = DateTimeOffset.UnixEpoch,
        };

        var brief = Briefs.FixPr(review, "feature", null);

        brief.ShouldContain("Never push a commit you have not built and tested");
        brief.ShouldContain("commit it, push nothing, say in your PR comment what stopped you");
    }

    [Fact]
    public void TheFixerIsToldTheFourEndsTheThreeDeferralReasonsAndThatABareLeftIsRefused()
    {
        var review = new PrReviewRow { Repo = "SharpAstro/pilot", Number = 1, Head = "abcdef012345", Base = "main", FixWorktree = "/r/fix",
            Url = "https://github.com/SharpAstro/pilot/pull/1", ClonePath = "/r", Worktree = "/r/.claude/worktrees/review-pilot-1", Reviewer = "r",
            State = PrReviewState.Closed, StartedAt = DateTimeOffset.UnixEpoch,
        };

        var brief = Briefs.FixPr(review, "feature", null);

        brief.ShouldContain("not work");
        brief.ShouldContain("the node's own");
        brief.ShouldContain("another repo");
        brief.ShouldContain("the owner's decision");
        brief.ShouldContain("larger than the PR");
        brief.ShouldContain("Left");
        brief.ShouldContain("the reviewer refuses it");
        // The newer text (#1254 N1.4): every point is made where it can be, the not-blocking ones too, and size is no reason to defer.
        brief.ShouldContain("Make every point you can, the not-blocking ones too");
        brief.ShouldContain("the owner wants");
        brief.ShouldContain("fixed, not filed");
        brief.ShouldContain("is made here, however many there are");
    }
}
