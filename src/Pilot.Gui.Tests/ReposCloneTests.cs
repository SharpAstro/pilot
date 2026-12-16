using Console.Lib;
using DIR.Lib;
using Layout = DIR.Lib.Layout;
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
        pilot.Clones.Select(c => c.Node.ShouldNotBeNull().Name).ShouldBe(["DE1", "SE1"]);
        pilot.Nodes.Select(n => n.Name).ShouldBe(["DE1", "SE1"]);
        pilot.Clones.Select(c => c.Main).ShouldBe(["main · clean · 11 behind", "main · clean · 1 behind"]);
        pilot.Clones.Select(c => c.Worktrees.Count).ShouldBe([2, 20]);
        pilot.Clones.ShouldAllBe(c => c.Clones.Count == 0);
        pilot.Key.ShouldBe("gh:SharpAstro/pilot");
        pilot.ClonesText.ShouldBe("2 clones · DE1 is 11 behind");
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
        notes.Select(l => l.Node.ShouldNotBeNull().Name).Order().ShouldBe(["DE1", "SE1"]);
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
    public void TwoClonesOnOneNodeShowThatNodeOnceAndSumItsFlights()
    {
        var (se, de) = TwoNodeRepos.Statuses();
        var s = se.Single(r => r.Name == "pilot");
        var d = de.Single(r => r.Name == "pilot");
        var line = RepoLine.Fleet([
            ((NodeMark?)TwoNodeRepos.Se1, RepoLine.Build([s, s with { Path = s.Path + "-2", Flights = 4 }], [], [], [], [], Live.At)),
            ((NodeMark?)TwoNodeRepos.De1, RepoLine.Build([d], [], [], [], [], Live.At))]).Single(l => l.Joined);

        line.Nodes.Select(n => n.Name).ShouldBe(["DE1", "SE1"]);
        line.FlightSplit.ShouldBe($"DE1 {d.Flights} · SE1 {s.Flights + 4}");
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
        Join(s with { Dirty = true }, d).Single().ClonesText.ShouldBe("2 clones · SE1 is dirty");
        Join(s with { Dirty = true, Errors = ["git refused"] }, d).Single().ClonesText.ShouldBe("2 clones · SE1 has a read error");
        Join(s with { Behind = 5 }, d with { Behind = 5 }).Single().ClonesText.ShouldBe("2 clones · DE1, SE1 are 5 behind");
        Join(s with { Behind = 9 }, d with { Behind = 2 }).Single().ClonesText.ShouldBe("2 clones · SE1 is 9 behind");
        Join(s, d).Single().ToDumpLine().ShouldContain("2 clones · DE1 is 11 behind | DE1 386 · SE1 213");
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

    // ---- The rows of the page: a joined repo is one row with its clones under it, in terminal cells and on pixels. ----

    private static (ReposView<RgbaImage> Repos, ReposScreen Screen) Page(RgbaImageRenderer renderer, bool many = false)
    {
        var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
        chrome.Repos.Tracker = new BackgroundTaskTracker();
        return (chrome.Repos, new ReposScreen(Merge(many), "sample", Live.At) { ReadAt = Live.At });
    }

    private static System.Collections.Immutable.ImmutableArray<Layout.ArrangedNode<int>> Arrange(ReposView<RgbaImage> repos, ReposScreen screen, int columns = 220) =>
        Layout.Engine.Arrange(repos.Tree(screen), new Rect<int>(0, 0, columns, 2000), CellMeasureContext.PixelAuthored);

    private static int Count(string text, string part) => text.Split(part).Length - 1;

    [Fact]
    public void AJoinedRepoIsOneRowNamingItsNodesItsWorstCloneAndTheSumOfItsFlightsWithTheSplitAsATooltip()
    {
        using var renderer = new RgbaImageRenderer(1, 1);
        var (repos, screen) = Page(renderer);
        var arranged = Arrange(repos, screen);
        var text = CellLayout.Describe(arranged);

        Count(text, "SharpAstro/pilot").ShouldBe(1);
        text.ShouldContain("DE1, SE1");
        text.ShouldContain("2 clones · DE1 is 11 behind");
        text.ShouldContain("599 flights");
        arranged.Select(a => a.Node.Tooltip).OfType<string>().ShouldContain("DE1 386 · SE1 213");
        // The PR is drawn once, with its checks as the clone read last gave them.
        Count(text, "#184 Repos page: one row per repo").ShouldBe(1);
        text.ShouldContain("passing");
        // Closed, no clone is listed.
        text.ShouldNotContain("↳");
    }

    [Fact]
    public void OpenedAJoinedRepoListsEachCloneWithItsOwnFactsThisNodesFirstAndItsWorktreesUnderIt()
    {
        using var renderer = new RgbaImageRenderer(1, 1);
        var (repos, screen) = Page(renderer);
        repos.ExpandAll(screen);
        var text = CellLayout.Describe(Arrange(repos, screen));

        var pilotLine = Of(Merge(), "SharpAstro/pilot");
        var se1 = text.IndexOf("↳ " + pilotLine.Clones.Single(c => c.Node.ShouldNotBeNull().Name == "SE1").Status.Path, StringComparison.Ordinal);
        var de1 = text.IndexOf("↳ " + pilotLine.Clones.Single(c => c.Node.ShouldNotBeNull().Name == "DE1").Status.Path, StringComparison.Ordinal);
        se1.ShouldBeGreaterThan(text.IndexOf("SharpAstro/pilot", StringComparison.Ordinal));
        de1.ShouldBeGreaterThan(se1);
        text.ShouldContain("main · clean · 1 behind");
        text.ShouldContain("main · clean · 11 behind");
        text.ShouldContain("20 worktrees");
        text.ShouldContain("213 flights");
        text.ShouldContain("386 flights");
        // SE1's 20 planes sit between its sub-row and DE1's; DE1's two follow DE1's.
        var lastSe = text.LastIndexOf("flight/pil20", StringComparison.Ordinal);
        lastSe.ShouldBeGreaterThan(se1);
        lastSe.ShouldBeLessThan(de1);
        text.IndexOf("flight/pil2", de1, StringComparison.Ordinal).ShouldBeGreaterThan(de1);
    }

    [Fact]
    public void NewFlightIsOfferedOnlyWhereThisNodeHasACloneAndOpensTheWizardOnThatClone()
    {
        using var renderer = new RgbaImageRenderer(1, 1);
        var (repos, screen) = Page(renderer);
        repos.ExpandAll(screen);
        var opened = new List<RepoLine>();
        repos.OnNewFlight = opened.Add;
        var pilot = screen.Lines.Single(l => l.Joined);
        var here = pilot.Clones.Single(c => c.Node.ShouldNotBeNull().Here);
        var there = pilot.Clones.Single(c => !c.Node.ShouldNotBeNull().Here);

        var hits = Arrange(repos, screen).Select(a => a.Node.Hit).OfType<HitResult.ButtonHit>().Select(b => b.Action).ToList();
        hits.ShouldContain($"repo:{pilot.Key}:new-flight");
        hits.ShouldContain($"repo:{here.Key}:new-flight");
        hits.ShouldNotContain($"repo:{there.Key}:new-flight");
        hits.Count(h => h.EndsWith(":new-flight", StringComparison.Ordinal)).ShouldBe(hits.Distinct().Count(h => h.EndsWith(":new-flight", StringComparison.Ordinal)));

        foreach (var action in new[] { $"repo:{pilot.Key}:new-flight", $"repo:{here.Key}:new-flight" })
        {
            var arranged = Arrange(repos, screen);
            var node = arranged.First(a => a.Node.Hit is HitResult.ButtonHit b && b.Action == action);
            CellLayout.HitTest(arranged, node.Bounds.X, node.Bounds.Y);
        }
        opened.Count.ShouldBe(2);
        opened.Select(l => (Line: l, Here: l.Node.ShouldNotBeNull().Here)).ShouldAllBe(x => x.Here && x.Line.Status.Path == here.Status.Path);
    }

    [Fact]
    public void ARepoWithNoCloneHereOffersNoNewFlight()
    {
        using var renderer = new RgbaImageRenderer(1, 1);
        var (repos, _) = Page(renderer);
        var onlyThere = RepoLine.Fleet(TwoNodeRepos.Screens().Select(s => ((NodeMark?)(s.Mark.Here ? new NodeMark("le1", "le1", "LE1", false) : s.Mark), s.Screen.Lines)));
        var screen = new ReposScreen(onlyThere, "sample", Live.At) { ReadAt = Live.At };
        repos.OnNewFlight = _ => { };
        repos.ExpandAll(screen);

        Arrange(repos, screen).Select(a => a.Node.Hit).OfType<HitResult.ButtonHit>().ShouldNotContain(b => b.Action.EndsWith(":new-flight", StringComparison.Ordinal));
    }

    [Fact]
    public void ARepoWithOneCloneKeepsItsRowAndTheTwoOrbitReposStayTwoRows()
    {
        using var renderer = new RgbaImageRenderer(1, 1);
        var (repos, screen) = Page(renderer);
        repos.ShowAll = true;
        repos.ExpandAll(screen);
        var text = CellLayout.Describe(Arrange(repos, screen));

        // Only the pilot repo joins: one "2 clones", and the orbits and tianwen read as one-node rows.
        Count(text, " clones").ShouldBe(1);
        Count(text, "example-org/orbit").ShouldBe(1);
        Count(text, "other-org/orbit").ShouldBe(1);
        text.ShouldContain("feature/focus · dirty");
        // A one-clone repo without worktrees has no caret, so no hit of its own.
        var tianwen = screen.Lines.Single(l => l.Name == "tianwen");
        Arrange(repos, screen).Select(a => a.Node.Hit).OfType<HitResult.ButtonHit>().ShouldNotContain(b => b.Action == $"repo:{tianwen.Key}:worktrees");
        // A one-clone repo with worktrees keeps today's caret id.
        var orbit = screen.Lines.Single(l => l.Status.GitHub == "example-org/orbit");
        Arrange(repos, screen).Select(a => a.Node.Hit).OfType<HitResult.ButtonHit>().ShouldContain(b => b.Action == $"repo:{orbit.Key}:worktrees");
    }

    [Fact]
    public void RightOpensAJoinedRepoAndLeftClosesIt()
    {
        using var renderer = new RgbaImageRenderer(1400, 800);
        var (repos, screen) = Page(renderer);
        repos.Render(screen, new RectF32(0f, 0f, 1400f, 800f));
        repos.Lines.Select(l => l.Name).ShouldContain("pilot");
        for (var i = 0; i < repos.Lines.Count && !repos.Lines[repos.Selected].Joined; i++)
        {
            repos.HandleInput(new InputEvent.KeyDown(InputKey.Down, InputModifier.None)).ShouldBeTrue();
        }
        repos.Lines[repos.Selected].Joined.ShouldBeTrue();

        repos.HandleInput(new InputEvent.KeyDown(InputKey.Right, InputModifier.None)).ShouldBeTrue();
        repos.IsOpen(repos.Lines[repos.Selected]).ShouldBeTrue();
        CellLayout.Describe(Arrange(repos, screen)).ShouldContain("↳ " + repos.Lines[repos.Selected].Clones.Single(c => c.Node.ShouldNotBeNull().Name == "DE1").Status.Path);
        repos.HandleInput(new InputEvent.KeyDown(InputKey.Left, InputModifier.None)).ShouldBeTrue();
        CellLayout.Describe(Arrange(repos, screen)).ShouldNotContain("↳ " + repos.Lines[repos.Selected].Clones.Single(c => c.Node.ShouldNotBeNull().Name == "DE1").Status.Path);
    }

    private static void ClickTitle(ReposView<RgbaImage> repos, ReposScreen screen, string title)
    {
        var bounds = new RectF32(0f, 0f, 1600f, 1200f);
        repos.Render(screen, bounds);
        var regions = new List<ClickableRegion>();
        repos.CollectPaintedRegions(regions);
        regions.Single(r => r.Result is HitResult.ButtonHit b && b.Action == "repos:table:" + title).OnClick.ShouldNotBeNull().Invoke(InputModifier.None);
        repos.Render(screen, bounds);
    }

    [Theory]
    [InlineData("Repo · worktree")]
    [InlineData("Node")]
    [InlineData("Checkout · diff")]
    [InlineData("Open PRs · session")]
    [InlineData("Worktrees · action")]
    [InlineData("Flight · PR")]
    public void ASortByEachTitleKeepsTheClonesAndWorktreesUnderTheirRepoAndTheSelectionOnIt(string title)
    {
        using var renderer = new RgbaImageRenderer(1600, 1200);
        var (repos, screen) = Page(renderer, many: true);
        repos.ShowAll = true;
        repos.ExpandAll(screen);
        repos.Render(screen, new RectF32(0f, 0f, 1600f, 1200f));
        for (var i = 0; i < repos.Lines.Count && !repos.Lines[repos.Selected].Name.EndsWith("-3", StringComparison.Ordinal); i++)
        {
            repos.HandleInput(new InputEvent.KeyDown(InputKey.Down, InputModifier.None)).ShouldBeTrue();
        }
        repos.Lines[repos.Selected].Name.ShouldEndWith("-3");
        var kept = repos.Lines[repos.Selected].Key;

        foreach (var _ in new[] { 0, 1 })
        {
            ClickTitle(repos, screen, title);

            repos.Lines[repos.Selected].Key.ShouldBe(kept);
            var text = CellLayout.Describe(Arrange(repos, screen, columns: 260));
            // Every joined repo still has both of its clones under it: the clone rows are as many as the joined lines' clones.
            var joined = repos.Lines.Where(l => l.Joined).ToList();
            joined.Count.ShouldBeGreaterThan(1);
            foreach (var node in new[] { "DE1", "SE1" })
            {
                joined.Select(l => l.Clones.Single(c => c.Node.ShouldNotBeNull().Name == node).Status.Path).ShouldAllBe(path => text.Contains("↳ " + path, StringComparison.Ordinal));
            }
        }
    }

    [Fact]
    public void SortsOverJoinedLinesUseTheNodeListTheWorstCloneTheSumsAndTheCounts()
    {
        using var renderer = new RgbaImageRenderer(1600, 1200);
        var (repos, screen) = Page(renderer, many: true);

        ClickTitle(repos, screen, "Flight · PR");
        repos.Lines.Select(l => l.Status.Flights).ShouldBe([.. repos.Lines.Select(l => l.Status.Flights).OrderByDescending(n => n)]);
        repos.Lines[0].Status.Flights.ShouldBe(599);

        ClickTitle(repos, screen, "Worktrees · action");
        repos.Lines.Select(l => l.Worktrees.Count).ShouldBe([.. repos.Lines.Select(l => l.Worktrees.Count).OrderByDescending(n => n)]);
        repos.Lines[0].Name.ShouldBe("pilot");

        ClickTitle(repos, screen, "Node");
        var nodes = repos.Lines.Select(l => l.Joined ? string.Join(", ", l.Nodes.Select(n => n.Name)) : l.Node?.Name ?? "").ToList();
        nodes.ShouldBe([.. nodes.Order(StringComparer.Ordinal)]);
    }

    [Fact]
    public void ANarrowTerminalDropsTheOptionalColumnsAndKeepsTheRepoAndItsCheckout()
    {
        using var renderer = new RgbaImageRenderer(1, 1);
        var (repos, screen) = Page(renderer);
        repos.ExpandAll(screen);
        var text = CellLayout.Describe(Arrange(repos, screen, columns: 60));

        text.ShouldContain("pilot");
        text.ShouldContain("2 clones");
        text.ShouldNotContain("Open PRs");
    }

    [Fact]
    public void OnPixelsAJoinedRepoDrawsItsRowAndItsCloneRowsAtNarrowAndWideSizes()
    {
        foreach (var width in new[] { 760, 1600 })
        {
            using var renderer = new RgbaImageRenderer((uint)width, 1400);
            var (repos, screen) = Page(renderer);
            repos.ExpandAll(screen);

            repos.Render(screen, new RectF32(0f, 0f, width, 1400f));

            var regions = new List<ClickableRegion>();
            repos.CollectPaintedRegions(regions);
            var actions = regions.Select(r => r.Result).OfType<HitResult.ButtonHit>().Select(b => b.Action).ToList();
            actions.ShouldContain("repo:gh:SharpAstro/pilot:worktrees");
            // A clone sub-row has no toggle of its own: the repo row owns the one caret.
            actions.Count(a => a.StartsWith("repo:gh:", StringComparison.Ordinal) && a.EndsWith(":worktrees", StringComparison.Ordinal)).ShouldBe(1);
            actions.ShouldAllBe(a => actions.Count(b => b == a) == 1 || !a.StartsWith("repo:", StringComparison.Ordinal));
        }
    }
}
