using Console.Lib;
using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using Pilot.Ui;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>The Flights page's grid and night views, and the four-way switch.</summary>
public sealed class FlightsViewsTests
{
    private static FlightRow Flight(string code, FlightState state = FlightState.Flying, int minutes = 0, params string[] waitsFor) => new()
    {
        Code = code,
        Repo = "tianwen",
        RepoPath = "/r/tianwen",
        Issue = 1,
        Title = code,
        Branch = "flight/" + code.ToLowerInvariant(),
        Worktree = "/r/tianwen/.claude/worktrees/" + code.ToLowerInvariant(),
        Base = "origin/main",
        State = state,
        Connections = waitsFor,
        CreatedAt = Live.At.AddMinutes(-minutes),
    };

    private static FlightRow[] Six() =>
    [
        Flight("A", minutes: 1), Flight("B", minutes: 2), Flight("C", minutes: 3),
        Flight("D", minutes: 4), Flight("E", minutes: 5), Flight("F", FlightState.Held, 6, "A"),
    ];

    private static (RgbaImageRenderer Renderer, FlightsView<RgbaImage> View) Page(FlightsViewMode mode, int width, params FlightRow[] flights) =>
        Page(mode, width, null, flights);

    private static (RgbaImageRenderer Renderer, FlightsView<RgbaImage> View) Page(FlightsViewMode mode, int width, Action<FlightsView<RgbaImage>>? configure, params FlightRow[] flights)
    {
        var renderer = new RgbaImageRenderer((uint)width, 800);
        var view = new FlightsView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath, Mode = mode };
        configure?.Invoke(view);
        view.Render(new FlightsScreen(FlightLine.Build(flights, [], Live.At), "test", Live.At), new RectF32(0, 0, width, 800));
        return (renderer, view);
    }

    private static List<(int Index, float X, float Y)> Cards(FlightsView<RgbaImage> view)
    {
        var regions = new List<ClickableRegion>();
        view.CollectPaintedRegions(regions);
        return [.. regions.Where(r => r.Result is HitResult.ListItemHit h && h.ListId == FlightsView<RgbaImage>.ListId)
            .Select(r => (((HitResult.ListItemHit)r.Result).Index, r.X, r.Y))];
    }

    private static int PerRow(FlightsView<RgbaImage> view)
    {
        var cards = Cards(view);
        var top = cards.Min(c => c.Y);
        return cards.Count(c => c.Y == top);
    }

    [Fact]
    public void FlightsSaysThisNodeIsInMaintenanceOnlyWhenItIs()
    {
        using var renderer = new RgbaImageRenderer(100, 100);
        var view = new FlightsView<RgbaImage>(renderer);
        var screen = new FlightsScreen(FlightLine.Build([Flight("A")], [], Live.At), "test", Live.At);
        string Described() => CellLayout.Describe(Layout.Engine.Arrange(view.Build(screen), new Rect<int>(0, 0, 200, 40), CellMeasureContext.PixelAuthored));

        Described().ShouldNotContain("maintenance");

        view.Maintenance = true;
        Described().ShouldContain("🔧 This node is in maintenance: it takes no new flights");
    }

    [Fact]
    public void TheGridWrapsTheSameCardsByTheWindowsWidth()
    {
        var (wide, wideView) = Page(FlightsViewMode.Grid, 1400, Six());
        var (narrow, narrowView) = Page(FlightsViewMode.Grid, 700, Six());
        using (wide)
        using (narrow)
        {
            Cards(wideView).Count.ShouldBe(6);
            Cards(narrowView).Count.ShouldBe(6);
            var wideRow = PerRow(wideView);
            var narrowRow = PerRow(narrowView);
            wideRow.ShouldBeGreaterThan(narrowRow);
            narrowRow.ShouldBeGreaterThan(0);
            wideView.Map.Connections.ShouldBeEmpty();
        }
    }

    [Fact]
    public void TheGridKeepsTheListsOrderReadingAcrossThenDown()
    {
        var flights = Six();
        var (renderer, view) = Page(FlightsViewMode.Grid, 700, flights);
        using var _ = renderer;

        var expected = FlightLine.Order(FlightLine.Build(flights, [], Live.At)).Select(l => l.Code).ToArray();
        var ordered = Cards(view).OrderBy(c => c.Y).ThenBy(c => c.X).Select(c => c.Index).ToArray();

        ordered.ShouldBe(Enumerable.Range(0, 6));
        FlightLine.Build(flights, [], Live.At).Select(l => l.Code).ShouldBe(expected);
    }

    [Fact]
    public void AHeldFlightsCardSaysWhatItWaitsFor()
    {
        var (renderer, view) = Page(FlightsViewMode.Grid, 1400, Six());
        using var _ = renderer;

        var line = FlightLine.Build(Six(), [], Live.At).Single(l => l.Code == "F");
        line.StateDetail.ShouldBe("its plan is next, waiting for A to land");
        var arranged = Layout.Engine.Arrange(view.Tree(new FlightsScreen([line], "test", Live.At)), new Rect<float>(0, 0, 1400, 800),
            new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f));
        arranged.Select(a => a.Node).OfType<Layout.Node.Leaf>().Select(l => l.Content).OfType<Layout.Content.Text>()
            .Select(t => t.Value).ShouldContain("its plan is next, waiting for A to land");
        FlightCanvas.GridCardHeight.ShouldBeGreaterThan(FlightCanvas.CardHeight);
    }

    [Fact]
    public void TheHeadersButtonsShareAHeightAndTheViewSwitchIsDrawnFull()
    {
        using var renderer = new RgbaImageRenderer(2000, 800);
        var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
        chrome.Play.ShowEverything();
        var flights = chrome.Flights;
        flights.CanCommand = true;
        flights.Wizard.LoadRepos = _ => Task.FromResult<RepoInfo[]>([]);
        var screen = new FlightsScreen(FlightLine.Build(Six(), [], Live.At), "test", Live.At);

        var arranged = Layout.Engine.Arrange(flights.Tree(screen), new Rect<float>(0, 0, 2000, 800), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f));
        Rect<float> Of(string action) => arranged.First(a => a.Node.Hit is HitResult.ButtonHit b && b.Action == action).Bounds;

        // + and ? are the same square.
        var help = Of("about:toggle");
        var add = Of("flights:new");
        (add.Width, add.Height).ShouldBe((help.Width, help.Height));
        help.Width.ShouldBe(help.Height);
        // Every segment of the view switch as tall as they are, its Grid and List marks drawn with a size: under a row sized
        // by its content the segments got no height, the words drew at the top and the marks not at all (SE1, 2026-10-25).
        foreach (var mode in new[] { "canvas", "grid", "list" })
        {
            Of($"flights:view:{mode}").Height.ShouldBe(help.Height, mode);
        }
        arranged.Where(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Icon }).Where(a => a.Bounds.Y < help.Y + help.Height)
            .ShouldAllBe(a => a.Bounds.Height > 0f && a.Bounds.Width > 0f);
    }

    [Fact]
    public void AFlightInTheMergeQueueSaysWhereItWaits()
    {
        var queued = Flight("Q", minutes: 1) with { MergeQueue = "in the merge queue, position 2" };

        var line = FlightLine.Build([queued], [], Live.At).Single();

        (line.State, line.StateDetail).ShouldBe(("At the gate", "its plan is next, in the merge queue, position 2"));
        // Landed, it says when, whatever the queue said last.
        FlightLine.Build([queued with { State = FlightState.Landed, LandedAt = Live.At.AddMinutes(-3) }], [], Live.At).Single()
            .StateDetail.ShouldNotBe("in the merge queue, position 2");
    }

    [Fact]
    public void TheModeIsKeptAndTheSwitchOffersThreeViews()
    {
        var (renderer, view) = Page(FlightsViewMode.Canvas, 1280, Six());
        using var _ = renderer;

        view.Mode.ShouldBe(FlightsViewMode.Canvas);
        view.CanvasShown.ShouldBeTrue();
        view.GridShown.ShouldBeFalse();
        var regions = new List<ClickableRegion>();
        view.CollectPaintedRegions(regions);
        regions.Select(r => r.Result).OfType<HitResult.ButtonHit>().Select(b => b.Action).Where(a => a.StartsWith("flights:view:"))
            .ShouldBe(["flights:view:canvas", "flights:view:grid", "flights:view:list"]);
    }

    [Fact]
    public void NightPaintsNothingButRedOnBlack()
    {
        // As the window draws it: the About button and card, two nodes' pills and a selected flight's strip.
        var (renderer, view) = Page(FlightsViewMode.Canvas, 1280,
            v =>
            {
                v.Night = new NightSwitch { On = true };
                var about = new AboutCard { Facts = () => [("node", "test")] };
                about.Toggle();
                v.About = about;
                v.CanCommand = true;
                v.Nodes = new NodeFilter { Choices = [new NodeMark("a", "a", "SE1", true), new NodeMark("b", "b", "LE1", false)] };
            },
            Flight("A"), Flight("B", FlightState.Held, 1, "A", "GONE1"), Flight("C", FlightState.Landed, 2));
        using var _ = renderer;
        view.Selected.ShouldBeGreaterThanOrEqualTo(0);

        var image = renderer.Surface;
        var painted = 0;
        for (var i = 0; i < image.Width * image.Height; i++)
        {
            byte r = image.Pixels[i * 4], g = image.Pixels[i * 4 + 1], b = image.Pixels[i * 4 + 2];
            if (r == 0 && g == 0 && b == 0)
            {
                continue;
            }
            painted++;
            (r >= g && r >= b && g == 0 && b == 0).ShouldBeTrue($"pixel {i} is {r:x2}{g:x2}{b:x2}");
        }
        painted.ShouldBeGreaterThan(1000);
        // The held connection and the gate are in the held red, over the map's other reds.
        var heldRed = 0;
        for (var i = 0; i < image.Width * image.Height; i++)
        {
            if (image.Pixels[i * 4] == 0xe0 && image.Pixels[i * 4 + 1] == 0 && image.Pixels[i * 4 + 2] == 0)
            {
                heldRed++;
            }
        }
        heldRed.ShouldBeGreaterThan(60);
        view.Map.Connections.Count.ShouldBe(1);
    }

    [Fact]
    public void TheFlightsListSaysWhichFileAFlyingLegWaitsFor()
    {
        var leg = new LegRow
        {
            Flight = "A", Name = "render", Order = 1, Goal = "g", DoneWhen = "d", State = LegState.Flying,
            Wait = new LegWait { Path = @"C:\x\done.txt", Since = Live.At, Until = Live.At.AddHours(2) },
        };

        // Every file wait is bounded (#1414), so the line names the wake as a dated time, in local time as the GUI shows it.
        var wake = Live.At.AddHours(2).ToLocalTime().ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        FlightLine.Build([Flight("A")], [], Live.At, [leg]).Single().Legs.ShouldBe($@"1 leg · 0 done · render waiting for C:\x\done.txt, or until {wake}");
    }

    private static void ClickTitle(FlightsView<RgbaImage> view, FlightsScreen screen, string title, int width = 1400)
    {
        var bounds = new RectF32(0, 0, width, 800);
        view.Render(screen, bounds);
        var regions = new List<ClickableRegion>();
        view.CollectPaintedRegions(regions);
        regions.Single(r => r.Result is HitResult.ButtonHit b && b.Action == "flights:table:" + title).OnClick.ShouldNotBeNull().Invoke(InputModifier.None);
        view.Render(screen, bounds);
    }

    private static FlightsScreen SortScreen() => new(FlightLine.Build(
        [Flight("C", minutes: 1), Flight("A", minutes: 2), Flight("B", FlightState.Held, 3, "A")],
        [],
        Live.At,
        [
            new LegRow { Flight = "C", Name = "x", Order = 0, State = LegState.Done, Goal = "g", DoneWhen = "d" },
            new LegRow { Flight = "C", Name = "y", Order = 1, State = LegState.Done, Goal = "g", DoneWhen = "d" },
            new LegRow { Flight = "A", Name = "x", Order = 0, State = LegState.Done, Goal = "g", DoneWhen = "d" },
            new LegRow { Flight = "A", Name = "y", Order = 1, State = LegState.Planned, Goal = "g", DoneWhen = "d" },
            new LegRow { Flight = "B", Name = "x", Order = 0, State = LegState.Planned, Goal = "g", DoneWhen = "d" },
        ]), "test", Live.At);

    [Fact]
    public void AClickOnATitleSortsTheFlightListByItsValueAndASecondFlipsIt()
    {
        using var renderer = new RgbaImageRenderer(1400, 800);
        var view = new FlightsView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath, Mode = FlightsViewMode.List };
        var screen = SortScreen();

        ClickTitle(view, screen, "Flight");
        view.Shown.Select(l => l.Code).ShouldBe(["A", "B", "C"]);
        ClickTitle(view, screen, "Flight");
        view.Shown.Select(l => l.Code).ShouldBe(["C", "B", "A"]);

        // Legs by how many are done, most first at the first click.
        ClickTitle(view, screen, "Legs");
        view.Shown.Select(l => l.Code).ShouldBe(["C", "A", "B"]);
        ClickTitle(view, screen, "Legs");
        view.Shown.Select(l => l.Code).ShouldBe(["B", "A", "C"]);
        view.Table.Sort.ShouldBe(new ListTable.SortState("Legs", Descending: false));
    }

    // The order is the place's (#1891): flying first, then at the gate, then on hold, newest first within a place.
    [Fact]
    public void TheFlightsOrderByTheirPlaceInTheDefaultOrderAndInTheStateSort()
    {
        LegRow Flying(string code) => new() { Flight = code, Name = "leg", Order = 1, Goal = "g", DoneWhen = "d", State = LegState.Flying };
        var built = FlightLine.Build([Flight("G1", minutes: 5), Flight("Q1", minutes: 1), Flight("O1", minutes: 2) with { OnHold = new FlightOnHold { Reason = "wait", Since = Live.At, By = "seb" } }, Flight("G2", minutes: 3), Flight("H", FlightState.Held, 2, "G1")], [], Live.At, [Flying("G1"), Flying("G2")]);
        FlightLine Of(string code)
        {
            var line = built.Single(l => l.Code == code);
            return code == "Q1" ? line with { Queued = "waiting for the repo" } : line;
        }
        string[] expected = ["G2", "G1", "Q1", "H", "O1"];

        FlightLine.Order(new[] { "O1", "Q1", "G1", "H", "G2" }.Select(Of)).Select(l => l.Code).ShouldBe(expected, "newest first within a place: flying, then at the gate, then on hold");

        using var renderer = new RgbaImageRenderer(1400, 800);
        var view = new FlightsView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath, Mode = FlightsViewMode.List };
        var screen = new FlightsScreen(new[] { "O1", "Q1", "G2", "H", "G1" }.Select(Of).ToList(), "test", Live.At);
        ClickTitle(view, screen, "State");
        view.Table.Sort.ShouldBe(new ListTable.SortState("State", Descending: false));
        // The sort is (rank, state text), then the input order: Q1 and H are both at the gate, so they keep the order the screen hands them in.
        view.Shown.Select(l => l.Code).ShouldBe(expected);
    }

    [Fact]
    public void TheSelectedFlightStaysSelectedThroughASort()
    {
        using var renderer = new RgbaImageRenderer(1400, 800);
        var view = new FlightsView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath, Mode = FlightsViewMode.List };
        var screen = SortScreen();
        view.Render(screen, new RectF32(0, 0, 1400, 800));
        var regions = new List<ClickableRegion>();
        view.CollectPaintedRegions(regions);
        regions.First(r => r.Result is HitResult.ListItemHit { Index: 0 }).OnClick.ShouldNotBeNull().Invoke(InputModifier.None);
        view.Render(screen, new RectF32(0, 0, 1400, 800));
        var code = view.Shown[view.Selected].Code;
        // The default order is by place now, so the first row is whichever flight ranks first; the selection keeps that flight through the sort.
        ClickTitle(view, screen, "Flight");

        view.Shown[view.Selected].Code.ShouldBe(code);
        view.Selected.ShouldBe(Array.IndexOf(new[] { "A", "B", "C" }, code), "A, B, C puts the selected flight at its letter's place, and the selection went with it");
    }
}
