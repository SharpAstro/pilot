using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>The fleet merge of the Repos page (PIL1849): one line per GitHub owner/name with each node's clone under it, over the two-node sample, in memory.</summary>
public sealed class ReposCloneTests
{
    private static IReadOnlyList<RepoLine> Merge(bool many = false) =>
        RepoLine.Fleet(TwoNodeRepos.Screens(many).Select(s => ((NodeMark?)s.Mark, s.Screen.Lines)));

    private static RepoLine Of(IReadOnlyList<RepoLine> lines, string gitHub) => lines.Single(l => string.Equals(l.Status.GitHub, gitHub, StringComparison.OrdinalIgnoreCase));

    [Fact]
    public void ARepoClonedOnBothNodesIsOneLineWithItsClonesUnderIt()
    {
        var pilot = Of(Merge(), "SharpAstro/pilot");

        Merge().Count(l => l.Status.GitHub == "SharpAstro/pilot").ShouldBe(1);
        pilot.Joined.ShouldBeTrue();
        pilot.Clones.Select(c => c.Node!.Name).ShouldBe(["DE1", "SE1"]);
        pilot.Nodes.Select(n => n.Name).ShouldBe(["DE1", "SE1"]);
        pilot.Clones.Select(c => c.Main).ShouldBe(["main · clean · 11 behind", "main · clean · 1 behind"]);
        pilot.Clones.Select(c => c.Worktrees.Count).ShouldBe([2, 20]);
        pilot.Clones.ShouldAllBe(c => c.Clones.Count == 0);
        pilot.Key.ShouldBe("gh:SharpAstro/pilot");
        pilot.ClonesText.ShouldBe("2 clones · 2 are 11 behind");
        pilot.Worktrees.Count.ShouldBe(22);
        pilot.Status.Tracked.ShouldBeTrue();
    }

    [Fact]
    public void EachOpenPullRequestIsListedOnceFromTheCloneReadLast()
    {
        var pilot = Of(Merge(), "SharpAstro/pilot");

        var pull = pilot.Pulls.ShouldHaveSingleItem();
        pull.Pr.Number.ShouldBe(184);
        // DE1 read it last, with its checks passing; SE1 had them pending.
        pull.Checks.ShouldBe("passing");
    }

    [Fact]
    public void FlightsAreTheSumWithThePerNodeSplitInWords()
    {
        var pilot = Of(Merge(), "SharpAstro/pilot");

        pilot.Status.Flights.ShouldBe(599);
        pilot.FlightSplit.ShouldBe("DE1 386 · SE1 213");
    }

    [Fact]
    public void ARepoWithOneCloneIsTodaysLine()
    {
        var merged = Merge();
        var tianwen = Of(merged, "SharpAstro/tianwen");
        var alone = TwoNodeRepos.Screens()[0].Screen.Lines.Single(l => l.Name == "tianwen");

        tianwen.Joined.ShouldBeFalse();
        tianwen.Key.ShouldBe(alone.Key);
        tianwen.Main.ShouldBe(alone.Main);
        tianwen.Pulls.ShouldBe(alone.Pulls);
        tianwen.Worktrees.ShouldBe(alone.Worktrees);
        tianwen.Node.ShouldBeSameAs(TwoNodeRepos.Se1);
        tianwen.Nodes.ShouldBeEmpty();
        Of(merged, "SharpAstro/FITS.Lib").Node.ShouldBeSameAs(TwoNodeRepos.De1);
    }

    [Fact]
    public void TwoReposThatOnlyShareAShortNameStayTwoLines()
    {
        var orbits = Merge().Where(l => l.Name == "orbit").ToList();

        orbits.Select(l => l.Status.GitHub).Order().ShouldBe(["example-org/orbit", "other-org/orbit"]);
        orbits.ShouldAllBe(l => !l.Joined);
    }

    [Fact]
    public void ARepoWithNoGitHubIsOneLinePerNode()
    {
        var notes = Merge().Where(l => l.Status.GitHub is null).ToList();

        notes.Count.ShouldBe(2);
        notes.Select(l => l.Node!.Name).Order().ShouldBe(["DE1", "SE1"]);
        notes.ShouldAllBe(l => !l.Joined);
    }

    [Fact]
    public void TheGitHubNamesAreComparedIgnoringCaseAndTheJoinedKeyStaysPutAcrossReads()
    {
        var first = Merge(many: true);
        var line = Of(first, "example-org/a-repository-with-a-rather-long-name-number-3");

        line.Joined.ShouldBeTrue();
        line.Clones.Count.ShouldBe(2);

        // A later read of the same clones (other branch, other behind count) keeps the line's key.
        var (se, de) = TwoNodeRepos.Statuses(many: true);
        var later = RepoLine.Fleet([
            ((NodeMark?)TwoNodeRepos.Se1, RepoLine.Build([.. se.Select(r => r with { Behind = 9, UpdatedAt = r.UpdatedAt.AddHours(1) })], [], [], [], [], Live.At)),
            ((NodeMark?)TwoNodeRepos.De1, RepoLine.Build(de, [], [], [], [], Live.At)),
        ]);
        Of(later, "example-org/a-repository-with-a-rather-long-name-number-3").Key.ShouldBe(line.Key);
    }

    [Fact]
    public void ARepoIsTrackedWhenAnyCloneIsAndUnreadOnlyWhenEveryCloneIs()
    {
        var (se, de) = TwoNodeRepos.Statuses();
        RepoStatus Pilot(RepoStatus[] repos) => repos.Single(r => r.Name == "pilot");
        IReadOnlyList<RepoLine> Join(RepoStatus s, RepoStatus d) => RepoLine.Fleet([
            ((NodeMark?)TwoNodeRepos.Se1, RepoLine.Build([s], [], [], [], [], Live.At)), ((NodeMark?)TwoNodeRepos.De1, RepoLine.Build([d], [], [], [], [], Live.At))]);

        var one = Join(Pilot(se) with { Tracked = false, Unread = true }, Pilot(de)).Single();
        one.Status.Tracked.ShouldBeTrue();
        one.Status.Unread.ShouldBeFalse();
        var both = Join(Pilot(se) with { Tracked = false, Unread = true }, Pilot(de) with { Tracked = false, Unread = true }).Single();
        both.Status.Tracked.ShouldBeFalse();
        both.Status.Unread.ShouldBeTrue();
    }

    [Fact]
    public void TheWorstCloneIsNamedInWordsDirtyAndReadErrorsToo()
    {
        var (se, de) = TwoNodeRepos.Statuses();
        IReadOnlyList<RepoLine> Join(RepoStatus s, RepoStatus d) => RepoLine.Fleet([
            ((NodeMark?)TwoNodeRepos.Se1, RepoLine.Build([s], [], [], [], [], Live.At)), ((NodeMark?)TwoNodeRepos.De1, RepoLine.Build([d], [], [], [], [], Live.At))]);
        var s = se.Single(r => r.Name == "pilot");
        var d = de.Single(r => r.Name == "pilot");

        Join(s with { Behind = 0 }, d with { Behind = 0 }).Single().ClonesText.ShouldBe("2 clones · all clean");
        Join(s with { Dirty = true }, d).Single().ClonesText.ShouldBe("2 clones · 1 is dirty");
        Join(s with { Dirty = true, Errors = ["git refused"] }, d).Single().ClonesText.ShouldBe("2 clones · 1 has a read error");
        Join(s, d).Single().ToDumpLine().ShouldContain("2 clones · 2 are 11 behind | DE1 386 · SE1 213");
    }

    [Fact]
    public void TheSummaryCountsAJoinedRepoOnceItsPullRequestsOnceAndItsWorktreesOverTheClones()
    {
        var screen = new ReposScreen(Merge(), "sample", Live.At);

        // pilot, tianwen, orbit x2 (example-org, other-org), FITS.Lib, notes x2.
        screen.Summary.ShouldBe("7 repos · 23 worktrees · 1 open PR");
    }

    [Fact]
    public void WithOneNodeShownTheLinesAreTodays()
    {
        foreach (var (mark, screen) in TwoNodeRepos.Screens())
        {
            var shown = RepoLine.Fleet([((NodeMark?)mark, screen.Lines)]);

            shown.Select(l => l.Key).Order().ShouldBe(screen.Lines.Select(l => l.Marked(mark).Key).Order());
            shown.ShouldAllBe(l => !l.Joined);
            shown.Single(l => l.Name == "notes").Node.ShouldBeSameAs(mark);
        }
    }
}
