using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A sibling clone whose main checkout holds only untracked files (SE1's untracked .claude/ folder with a stray patch) is
/// fast-forwarded when a leg starts; a fast-forward git itself refuses over an untracked path is said on the card with git's reason.
/// </summary>
public sealed class SiblingPullTests : LegCommanderTestsBase
{
    private string Sibling => Path.Combine(_root, "DIR.Lib");

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ALegStartPullsASiblingHoldingOnlyUntrackedFilesAndKeepsThem()
    {
        // Real git: the status gate and the fast-forward are git's own.
        RealGit();
        SiblingDirLib(behind: 2);
        var stray = Path.Combine(Sibling, ".claude", "stray.patch");
        var inPlane = Path.Combine(Sibling, ".claude", "worktrees", "x", "notes.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(stray) ?? throw new InvalidOperationException("the stray patch has no folder"));
        Directory.CreateDirectory(Path.GetDirectoryName(inPlane) ?? throw new InvalidOperationException("the plane file has no folder"));
        File.WriteAllText(stray, "patch");
        File.WriteAllText(inPlane, "notes");
        WithSiblingSync();
        await FlightWithTwoLegs();

        (await Leg(Verbs.StartLeg, "flight/TIA1/parser")).Ok.ShouldBeTrue();

        _workers.Started.ShouldHaveSingleItem();
        _state.Cards().Where(c => c.Kind == LegCommander.SiblingBehindKind).ShouldBeEmpty();
        _state.Cards().Single(c => c.Kind == LegCommander.SiblingPulledKind).Detail.ShouldBe("main took 2 commits from origin/main");
        Git(Sibling, "rev-list", "--count", "HEAD..@{upstream}").Trim().ShouldBe("0");
        File.ReadAllText(stray).ShouldBe("patch");
        File.ReadAllText(inPlane).ShouldBe("notes");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AFastForwardGitRefusesOverAnUntrackedPathLeavesTheCloneAndSaysGitsReasonOnTheCard()
    {
        RealGit();
        SiblingDirLib(behind: 0);
        // The origin gains a real file at a path the clone holds untracked (the helper's commits are empty).
        var origin = Path.Combine(_root, "dir-lib-origin");
        Directory.CreateDirectory(Path.Combine(origin, "docs"));
        File.WriteAllText(Path.Combine(origin, "docs", "x.md"), "from origin");
        Git(origin, "add", ".");
        Commit(origin, "adds docs/x.md");
        Directory.CreateDirectory(Path.Combine(Sibling, "docs"));
        var mine = Path.Combine(Sibling, "docs", "x.md");
        File.WriteAllText(mine, "mine");
        Git(Sibling, "fetch", "-q");
        var head = Git(Sibling, "rev-parse", "HEAD").Trim();
        WithSiblingSync();
        await FlightWithTwoLegs();

        (await Leg(Verbs.StartLeg, "flight/TIA1/parser")).Ok.ShouldBeTrue();

        _workers.Started.ShouldHaveSingleItem();
        var card = _state.Cards(openOnly: true).Single(c => c.Kind == LegCommander.SiblingBehindKind);
        var detail = card.Detail ?? throw new InvalidOperationException("the sibling-behind card has no detail");
        detail.ShouldContain("git merge --ff-only origin/main failed");
        detail.ShouldContain("docs/x.md");
        Git(Sibling, "rev-parse", "HEAD").Trim().ShouldBe(head);
        File.ReadAllText(mine).ShouldBe("mine");
    }
}
