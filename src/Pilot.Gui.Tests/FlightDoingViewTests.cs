using System.Diagnostics;
using DIR.Lib;
using Pilot.Contracts;
using Pilot.Ui;
using Shouldly;
using Xunit;
using Layout = DIR.Lib.Layout;

namespace Pilot.Gui.Tests;

/// <summary>The sample the doing-line tests and captures share: flights with a short line, a 160 character line and none (pilot #1854).</summary>
internal static class FlightDoingWorld
{
    internal const string ShortHead = "Writing the ";
    internal const string Short = "Writing the tests for the doing line";

    /// <summary>160 characters, one line, longer than any column of the list or card holds.</summary>
    internal static readonly string Long = ("Rebasing the node follower onto the merged settings, then rerunning the Release build and the Gui tests of the list, the grid card and the Repos page, " + new string('x', 160))[..160];
    internal const string LongHead = "Rebasing the ";

    internal static FlightDoing Said(string text) => new() { Text = text, At = Live.At.AddHours(2), Model = "haiku", Tokens = 120, Fingerprint = "f" };

    internal static FlightRow Flight(string code, string? doing, FlightState state = FlightState.Flying, string? title = null) => new()
    {
        Code = code, Repo = "orbit", RepoPath = "/home/ada/src/example-org/orbit", Issue = 204, Title = title ?? $"Flight {code} with a title",
        Branch = "flight/" + code.ToLowerInvariant(), Worktree = "/home/ada/src/example-org/orbit/.claude/worktrees/" + code.ToLowerInvariant(), Base = "origin/main",
        State = state, Connections = [], CreatedAt = Live.At, Doing = doing is null ? null : Said(doing),
    };

    internal static readonly DateTimeOffset Now = Live.At.AddHours(2);

    internal static FlightLine Line(FlightRow row) => FlightLine.Build([row], [], Now).Single();

    internal static FlightLine[] Three() =>
        [Line(Flight("DNG001", Short)), Line(Flight("DNG002", Long)), Line(Flight("DNG003", null))];

    internal static string Written => Now.ToLocalTime().ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);
}

/// <summary>
/// Every page that lists a flight or its plane shows its doing line (pilot #1854), whole or ending in an ellipsis with the whole text on hover, with no row
/// or card changing height as a line comes or goes and no text over another. CPU-rendered; the captures are <see cref="FlightDoingCaptureTests"/>.
/// </summary>
public sealed class FlightDoingViewTests
{
    private static FlightsView<RgbaImage> View(RgbaImageRenderer renderer, FlightsViewMode mode, bool night = false) =>
        new(renderer) { FontPath = SessionsCapture.FontPath, Mode = mode, Night = new NightSwitch { On = night } };

    private static (object? Unused, List<(float Y, string Text)> Placed, List<string?> Tips, IReadOnlyList<TextFault> Faults) Look(
        FlightsView<RgbaImage> view, RgbaImageRenderer renderer, FlightLine[] lines, int width, string? open = null)
    {
        var screen = new FlightsScreen(lines, "test", FlightDoingWorld.Now);
        var rect = new RectF32(0, 0, width, 900);
        view.Render(screen, rect);
        if (open is not null)
        {
            view.OpenDetail(open);
            view.Render(screen, rect);
        }
        var arranged = Layout.Engine.Arrange(view.Tree(screen), new Rect<float>(0, 0, width, 900), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f));
        var placed = arranged.Where(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text }).Select(a => (a.Bounds.Y, ((Layout.Content.Text)((Layout.Node.Leaf)a.Node).Content).Value)).ToList();
        var regions = new List<ClickableRegion>();
        view.CollectPaintedRegions(regions);
        return (null, placed, [.. regions.Select(r => r.Tooltip)], TextOverlap.Faults(arranged));
    }

    [Fact]
    public void TheLineIsOneSourceAndIsNullWhereNothingWorksOnTheFlight()
    {
        var flying = FlightDoingWorld.Line(FlightDoingWorld.Flight("A", FlightDoingWorld.Short));
        flying.Doing.ShouldBe(FlightDoingWorld.Short);
        flying.DoingTip.ShouldBe($"{FlightDoingWorld.Short}\nwritten {FlightDoingWorld.Written}");
        flying.ToDumpLine().ShouldContain($"doing: {FlightDoingWorld.Short}");

        FlightDoingWorld.Line(FlightDoingWorld.Flight("B", null)).Doing.ShouldBeNull();
        FlightDoingWorld.Line(FlightDoingWorld.Flight("C", "  ")).Doing.ShouldBeNull();
        FlightDoingWorld.Line(FlightDoingWorld.Flight("D", "Was working", FlightState.Landed) with { LandedAt = Live.At }).Doing.ShouldBeNull();
        FlightDoingWorld.Line(FlightDoingWorld.Flight("E", "Was working") with { FoldedInto = "A" }).Doing.ShouldBeNull();
        FlightDoingWorld.Line(FlightDoingWorld.Flight("F", "Was working") with { MovedTo = new FlightMovedTo { To = "DE1", At = Live.At } }).Doing.ShouldBeNull();
        FlightDoingWorld.Line(FlightDoingWorld.Flight("G", "Was working") with { OnHold = new FlightOnHold { Reason = "wait", Since = Live.At, By = "seb" } }).Doing.ShouldBeNull();
        (flying with { Stale = "DE1" }).Doing.ShouldBeNull();
        (flying with { Stale = "DE1" }).DoingTip.ShouldBeNull();
        // A line of more than one row of text is one line.
        FlightDoingWorld.Line(FlightDoingWorld.Flight("H", "one\ntwo")).Doing.ShouldBe("one two");
    }

    [Theory]
    [InlineData(600, false)]
    [InlineData(1280, false)]
    [InlineData(600, true)]
    [InlineData(1280, true)]
    public void TheListShowsTheLineUnderTheTitleWithItsWholeTextOnHoverAndNoRowChangesHeight(int width, bool night)
    {
        using var renderer = new RgbaImageRenderer((uint)width, 900);
        var lines = FlightDoingWorld.Three();
        var (_, placed, tips, faults) = Look(View(renderer, FlightsViewMode.List, night), renderer, lines, width);
        faults.ShouldBeEmpty();
        if (width >= 1000)
        {
            placed.ShouldContain(p => p.Text.StartsWith(FlightDoingWorld.ShortHead, StringComparison.Ordinal));
            placed.ShouldContain(p => p.Text.StartsWith(FlightDoingWorld.LongHead, StringComparison.Ordinal));
            // The whole text, then when it was written, is the line's own tooltip: the innermost, so it wins over the row's brief.
            tips.ShouldContain(lines[0].DoingTip);
            tips.ShouldContain(lines[1].DoingTip);
        }
        else
        {
            // A page this narrow drops the What column (as it dropped the title before the line): the row's brief, its tooltip, carries the line whole.
            tips.ShouldContain(t => t != null && t.Contains(FlightDoingWorld.Short, StringComparison.Ordinal));
            tips.ShouldContain(t => t != null && t.Contains(FlightDoingWorld.Long, StringComparison.Ordinal));
        }

        // A row's height does not depend on its line: the third flight, which has none, sits where it does with a line on every flight.
        using var again = new RgbaImageRenderer((uint)width, 900);
        var withAll = FlightDoingWorld.Three().Select((l, i) => i == 2 ? FlightDoingWorld.Line(FlightDoingWorld.Flight("DNG003", FlightDoingWorld.Short)) : l).ToArray();
        var (_, placedAll, _, facesAll) = Look(View(again, FlightsViewMode.List, night), again, withAll, width);
        facesAll.ShouldBeEmpty();
        placedAll.Single(p => p.Text == "DNG003").Y.ShouldBe(placed.Single(p => p.Text == "DNG003").Y, 0.5f);
    }

    [Theory]
    [InlineData(600, false)]
    [InlineData(1280, true)]
    public void TheListKeepsTheLineAfterAStaleSummaryOnTheSecondLine(int width, bool night)
    {
        using var renderer = new RgbaImageRenderer((uint)width, 900);
        var flight = FlightDoingWorld.Flight("DNG004", FlightDoingWorld.Short) with { StaleSummary = "no progress for 10 h" };
        var (_, placed, tips, faults) = Look(View(renderer, FlightsViewMode.List, night), renderer, [FlightDoingWorld.Line(flight)], width);
        faults.ShouldBeEmpty();
        if (width >= 1000)
        {
            placed.ShouldContain(p => p.Text.StartsWith("no progress", StringComparison.Ordinal));
            placed.ShouldContain(p => p.Text.StartsWith(FlightDoingWorld.ShortHead, StringComparison.Ordinal));
            tips.ShouldContain(FlightDoingWorld.Line(flight).DoingTip);
        }
        else
        {
            tips.ShouldContain(t => t != null && t.Contains(FlightDoingWorld.Short, StringComparison.Ordinal));
        }
    }

    [Theory]
    [InlineData(600, false)]
    [InlineData(1280, true)]
    public void TheGridCardHasALineOfItsOwnWhoseRoomIsKeptWhenThereIsNone(int width, bool night)
    {
        using var renderer = new RgbaImageRenderer((uint)width, 900);
        var lines = FlightDoingWorld.Three();
        var (_, placed, tips, faults) = Look(View(renderer, FlightsViewMode.Grid, night), renderer, lines, width);
        faults.ShouldBeEmpty();
        placed.ShouldContain(p => p.Text.StartsWith(FlightDoingWorld.ShortHead, StringComparison.Ordinal));
        placed.ShouldContain(p => p.Text.StartsWith(FlightDoingWorld.LongHead, StringComparison.Ordinal));
        tips.ShouldContain(lines[0].DoingTip);
        tips.ShouldContain(lines[1].DoingTip);
        // The title and the line each have a line of their own, the line right under the title; a card with none still has the room.
        placed.First(p => p.Text.StartsWith(FlightDoingWorld.ShortHead, StringComparison.Ordinal)).Y.ShouldBeGreaterThan(placed.Single(p => p.Text == "Flight DNG001 with a title").Y);
        FlightCanvas.GridCardHeight.ShouldBe(130f + 18f);
    }

    [Theory]
    [InlineData(600, false)]
    [InlineData(1280, true)]
    public void TheFlightPageSaysTheLineWholeUnderTheHeadWithWhenItWasWritten(int width, bool night)
    {
        using var renderer = new RgbaImageRenderer((uint)width, 900);
        var line = FlightDoingWorld.Line(FlightDoingWorld.Flight("DNG002", FlightDoingWorld.Long));
        var (_, placed, _, faults) = Look(View(renderer, FlightsViewMode.List, night), renderer, [line], width, open: "DNG002");
        faults.ShouldBeEmpty();
        // Wrapped in full: the words are in the page's leaves whatever the width, the time after them.
        var said = string.Concat(placed.Select(p => p.Text));
        said.ShouldContain("written " + FlightDoingWorld.Written);
        said.Replace(" ", "").ShouldContain(FlightDoingWorld.Long.Replace(" ", ""));

        using var bare = new RgbaImageRenderer((uint)width, 900);
        var (_, none, _, noneFaults) = Look(View(bare, FlightsViewMode.List, night), bare, [FlightDoingWorld.Line(FlightDoingWorld.Flight("DNG003", null))], width, open: "DNG003");
        noneFaults.ShouldBeEmpty();
        string.Concat(none.Select(p => p.Text)).ShouldNotContain("written ");
    }

    [Fact]
    public void TheBriefOfTheMapsPlaneAndHomesChipsHasTheLineAfterTheTitleAndKeepsEveryFact()
    {
        var with = ChipBrief.Flight(FlightDoingWorld.Line(FlightDoingWorld.Flight("DNG001", FlightDoingWorld.Short)));
        with[0].ShouldBe("Flight DNG001 with a title");
        with[1].ShouldBe(FlightDoingWorld.Short);
        with.ShouldNotContain(FlightPlaces.Tooltip(FlightPlace.Flying));
        with.Count.ShouldBeLessThanOrEqualTo(ChipBrief.MaxLines);

        var without = ChipBrief.Flight(FlightDoingWorld.Line(FlightDoingWorld.Flight("DNG003", null)));
        without.ShouldNotContain(FlightDoingWorld.Short);
        without[1].ShouldStartWith("DNG003");

        // The line is one more, never in a fact's place: with it and without it the brief says the same of the PR, its review and a failed move.
        const string failure = "DE1 refused DNG002. Turn accept-fleet-flights on at DE1, then Retry move.";
        var busy = FlightDoingWorld.Flight("DNG002", FlightDoingWorld.Long) with
        {
            PullRequest = 7, MoveFailure = failure, Review = new ReviewRow { State = ReviewState.Passed, Reviewer = "se1-dng002-review", StartedAt = Live.At },
        };
        var said = ChipBrief.Flight(FlightDoingWorld.Line(busy));
        said[1].ShouldBe(FlightDoingWorld.Long);
        said.ShouldContain("PR #7 · review passed");
        said.ShouldContain(failure);
        said.Where(l => l != FlightDoingWorld.Long).ShouldBe(ChipBrief.Flight(FlightDoingWorld.Line(busy with { Doing = null })));
    }

    [Theory]
    [InlineData(1280, false)]
    [InlineData(600, true)]
    public void TheWorktreeRowOfAFlightsPlaneShowsTheLineAndAWorktreeOfNoFlightNothing(int width, bool night)
    {
        using var renderer = new RgbaImageRenderer((uint)width, 1200);
        var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
        if (night)
        {
            chrome.Night.On = true;
        }
        var repos = chrome.Repos;
        repos.Tracker = new BackgroundTaskTracker();
        var screen = new ReposScreen(RepoLine.Build(SessionsCapture.LoadRepos(SessionsCapture.ReposSamplePath),
            [FlightDoingWorld.Flight("ORB204", FlightDoingWorld.Long), FlightDoingWorld.Flight("ORB190", null)], [], [], [], FlightDoingWorld.Now), "live", FlightDoingWorld.Now);
        repos.ExpandAll(screen);
        var worktrees = screen.Lines.SelectMany(l => l.Worktrees).ToList();
        var doing = worktrees.Single(w => w.FlightCode == "ORB204");
        doing.Doing.ShouldBe(FlightDoingWorld.Long);
        worktrees.Where(w => w.FlightCode != "ORB204").ShouldAllBe(w => w.Doing == null && w.DoingTip == null);

        Palette.Use(chrome.Night);
        var arranged = Layout.Engine.Arrange(repos.Tree(screen), new Rect<float>(0, 0, width, 1200), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f));
        TextOverlap.Faults(arranged).ShouldBeEmpty();
        if (width >= 1000)
        {
            arranged.Select(a => a.Node).OfType<Layout.Node.Leaf>().Select(l => l.Content).OfType<Layout.Content.Text>().ShouldContain(t => t.Value.StartsWith(FlightDoingWorld.LongHead, StringComparison.Ordinal));
        }
        // The whole line and its time are on hover at every width: on the line itself where its column shows, and on the row where a narrow page drops that column.
        var tip = $"{FlightDoingWorld.Long}\nwritten {FlightDoingWorld.Written}";
        doing.DoingTip.ShouldBe(tip);
        var carriers = arranged.Where(a => a.Node.Tooltip == tip).ToList();
        carriers.Count.ShouldBe(width >= 1000 ? 2 : 1);
        var branch = arranged.Single(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text t } && t.Value == $"↳ {doing.Branch}").Bounds;
        var row = carriers.MaxBy(a => a.Bounds.Width).Bounds;
        (row.X <= branch.X && row.Y <= branch.Y && row.X + row.Width >= branch.X + branch.Width && row.Y + row.Height >= branch.Y + branch.Height).ShouldBeTrue("the row's tooltip covers its branch cell");

        // No row moves as a line comes or goes: every worktree sits where it does when no flight has a line.
        var bare = new ReposScreen(RepoLine.Build(SessionsCapture.LoadRepos(SessionsCapture.ReposSamplePath),
            [FlightDoingWorld.Flight("ORB204", null), FlightDoingWorld.Flight("ORB190", null)], [], [], [], FlightDoingWorld.Now), "live", FlightDoingWorld.Now);
        var without = Layout.Engine.Arrange(repos.Tree(bare), new Rect<float>(0, 0, width, 1200), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f));
        Rows(arranged).Count.ShouldBeGreaterThan(1);
        Rows(arranged).ShouldBe(Rows(without));

        static List<(string, float, float)> Rows(IEnumerable<Layout.ArrangedNode<float>> page) =>
            [.. page.Select(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text t } && t.Value.StartsWith("↳ ", StringComparison.Ordinal) ? (t.Value, a.Bounds.Y, a.Bounds.Height) : default).Where(r => r.Item1 is not null)];
    }

    [Fact]
    public void ALineOfAnEarlierDaySaysTheDayOnEveryPage()
    {
        var next = FlightDoingWorld.Now.AddDays(1);
        var dated = $"{FlightDoingWorld.Short}\nwritten {LocalWhen.Of(FlightDoingWorld.Now, next)}";
        dated.ShouldNotBe($"{FlightDoingWorld.Short}\nwritten {FlightDoingWorld.Written}");
        var row = FlightDoingWorld.Flight("ORB204", FlightDoingWorld.Short);
        FlightLine.Build([row], [], next).Single().DoingTip.ShouldBe(dated);
        RepoLine.Build(SessionsCapture.LoadRepos(SessionsCapture.ReposSamplePath), [row], [], [], [], next).SelectMany(l => l.Worktrees).Single(w => w.FlightCode == "ORB204").DoingTip.ShouldBe(dated);
    }

    [Fact]
    public void TheLinesColourHoldsFourAndAHalfToOneOnEveryGroundItIsDrawnOn()
    {
        // Body, never Dim (4.1:1 on a failed move's red), on the plain, alternate, hover, selected, selected-hover and failed grounds of the standard palette.
        var p = Palette.Standard;
        foreach (var (name, ground) in new[]
        {
            ("panel", p.PanelBg), ("alternate", p.RowAltBg), ("hover", p.RowHoverBg), ("selected", p.RowFocusBg), ("selected hover", p.RowFocusHoverBg),
            ("failed", p.FailedBg), ("failed selected", p.FailedFocusBg), ("failed selected hover", p.FailedFocusHoverBg), ("worktree", p.PanelBg),
        })
        {
            Contrast.Ratio(p.Body, ground).ShouldBeGreaterThanOrEqualTo(Contrast.AA, $"the doing line on the {name} ground");
        }
        // Night is red on black and no text of it reaches 4.5:1 on its land: the line is held to what its other body words are, 3:1 and better than Dim.
        var n = Palette.Night;
        foreach (var ground in new[] { n.PanelBg, n.RowAltBg, n.RowHoverBg, n.RowFocusBg })
        {
            Contrast.Ratio(n.Body, ground).ShouldBeGreaterThan(Contrast.Ratio(n.Dim, ground));
        }
    }

    [Fact]
    public void ALongListWithALineOnEveryFlightBuildsNoRowAgainOnARepeatFrame()
    {
        const int count = 200;
        var lines = Enumerable.Range(0, count).Select(i => FlightDoingWorld.Line(FlightDoingWorld.Flight($"DNG{i:000}", i % 3 == 0 ? FlightDoingWorld.Long : FlightDoingWorld.Short))).ToArray();
        var bare = Enumerable.Range(0, count).Select(i => FlightDoingWorld.Line(FlightDoingWorld.Flight($"DNG{i:000}", null))).ToArray();
        var report = new List<string>();
        foreach (var (name, set) in new[] { ("without lines", bare), ("with lines", lines) })
        {
            using var renderer = new RgbaImageRenderer(1280, 900);
            var view = View(renderer, FlightsViewMode.List);
            var screen = new FlightsScreen(set, "test", FlightDoingWorld.Now);
            var rect = new RectF32(0, 0, 1280, 900);
            var first = Stopwatch.StartNew();
            view.Render(screen, rect);
            first.Stop();
            var builds = view.RowBuilds;
            var repeat = Stopwatch.StartNew();
            view.Render(screen, rect);
            repeat.Stop();
            view.RowBuilds.ShouldBe(builds, "a repeat frame builds no row");
            report.Add($"{count} flights {name}: first frame {first.Elapsed.TotalMilliseconds:0.0} ms ({builds} rows built), repeat frame {repeat.Elapsed.TotalMilliseconds:0.0} ms");
        }
        TestContext.Current.SendDiagnosticMessage(string.Join("; ", report));
        // The numbers go in the report: with a capture folder named they are also written there, since a console run does not show diagnostics.
        if (Environment.GetEnvironmentVariable("PILOT_DOING_CAPTURES") is { Length: > 0 } folder)
        {
            Directory.CreateDirectory(folder);
            File.WriteAllLines(Path.Combine(folder, "frame-times.txt"), report);
        }
    }
}
