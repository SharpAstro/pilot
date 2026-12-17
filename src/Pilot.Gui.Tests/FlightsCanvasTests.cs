using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using Pilot.Ui;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>The Flights page's canvas as a map: that it reaches the pixels in both palettes, fits narrow and wide, and its signs click.</summary>
public sealed class FlightsCanvasTests
{
    private static FlightRow Flight(string code, FlightState state = FlightState.Flying, params string[] waitsFor) => new()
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
        CreatedAt = Live.At,
    };

    private static LegRow Leg(string flight, string name, int order, LegState state) =>
        new() { Flight = flight, Name = name, Order = order, Goal = "g", DoneWhen = "d", State = state };

    private static FlightLine[] Lines(params FlightRow[] flights) => [.. FlightLine.Build(flights, [], Live.At, flights.SelectMany(f => new[]
    {
        Leg(f.Code, "parser", 1, LegState.Done), Leg(f.Code, "drawing", 2, LegState.Flying), Leg(f.Code, "polish", 3, LegState.Planned),
    }))];

    private static (RgbaImageRenderer Renderer, FlightsView<RgbaImage> View) Page(bool canvas, params FlightRow[] flights) =>
        Show(canvas ? FlightsViewMode.Canvas : FlightsViewMode.List, 1280, Lines(flights));

    private static (RgbaImageRenderer Renderer, FlightsView<RgbaImage> View) Show(FlightsViewMode mode, int width, FlightLine[] lines, Action<FlightsView<RgbaImage>>? setup = null)
    {
        var renderer = new RgbaImageRenderer((uint)width, 800);
        var view = new FlightsView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath, Mode = mode };
        setup?.Invoke(view);
        view.Render(new FlightsScreen(lines, "test", Live.At), new RectF32(0, 0, width, 800));
        return (renderer, view);
    }

    // How many pixels are exactly the held colour: a card's stripe is a fixed few, text is anti-aliased, a dashed arrow adds a long trail.
    private static int HeldPixels(RgbaImage image)
    {
        var count = 0;
        for (var y = 0; y < image.Height; y++)
        {
            for (var x = 0; x < image.Width; x++)
            {
                if (IsHeld(image, x, y))
                {
                    count++;
                }
            }
        }
        return count;
    }

    [Fact]
    public void TheCanvasPaintsItsMapAndTheListDoesNot()
    {
        var flights = new[] { Flight("A"), Flight("B", FlightState.Held, "A") };

        var (withCanvas, _) = Page(true, flights);
        var (withList, _) = Page(false, flights);
        using (withCanvas)
        using (withList)
        {
            HeldPixels(withCanvas.Surface).ShouldBeGreaterThan(HeldPixels(withList.Surface) + 60);
        }
    }

    [Fact]
    public void TheViewIsTheCanvasUntilTheHostCannotDrawIt()
    {
        var (renderer, view) = Page(true, Flight("A"));
        using var _ = renderer;

        view.CanvasShown.ShouldBeTrue();
        view.CanvasAvailable = false;
        view.CanvasShown.ShouldBeFalse();
    }

    private static bool IsHeld(RgbaImage image, int x, int y)
    {
        var i = (y * image.Width + x) * 4;
        return image.Pixels[i] == 0xf0 && image.Pixels[i + 1] == 0xb4 && image.Pixels[i + 2] == 0x3c;
    }

    [Theory]
    [InlineData(0f, 6f, 10f)]
    [InlineData(0.3f, 3f, 7f)]
    [InlineData(0.8f, 0f, 2f)]
    public void ARunOpensWithTheRestOfADashOrOfAGap(float phase, float firstDash, float start)
    {
        var opening = ArrowDashes.Opening(phase, 6f, 4f);

        opening.FirstDash.ShouldBe(firstDash, 0.001f);
        opening.Start.ShouldBe(start, 0.001f);
    }

    private static int Count(RgbaImage image, RGBAColor32 c)
    {
        var n = 0;
        for (var i = 0; i < image.Width * image.Height; i++)
        {
            if (image.Pixels[i * 4] == c.Red && image.Pixels[i * 4 + 1] == c.Green && image.Pixels[i * 4 + 2] == c.Blue)
            {
                n++;
            }
        }
        return n;
    }

    private static FlightRow WithPr(FlightRow f) => f with { PullRequest = 7, PullRequestUrl = "https://github.com/x/y/pull/7" };

    [Theory]
    [InlineData(900, false)]
    [InlineData(1800, false)]
    [InlineData(900, true)]
    [InlineData(1800, true)]
    public void TheMapShowsAContinentARouteAPlaneAndADestinationInBothPalettes(int width, bool night)
    {
        var (renderer, view) = Show(FlightsViewMode.Canvas, width, Lines(WithPr(Flight("A")) with { State = FlightState.Flying }), v => v.Night = new NightSwitch { On = night });
        using var _ = renderer;
        var p = night ? Palette.Night : Palette.Standard;
        var image = renderer.Surface;

        view.Map.Continents.Count.ShouldBe(1);
        Count(image, p.LandHere).ShouldBeGreaterThan(500);
        // The passed run into the done leg and its airport.
        Count(image, p.RoutePassed).ShouldBeGreaterThan(20);
        // The plane's ring and the flying airport.
        Count(image, p.Flying).ShouldBeGreaterThan(20);
        // The destination's square for an open PR.
        Count(image, p.Held).ShouldBeGreaterThan(20);
        if (night)
        {
            Count(image, Palette.Standard.LandHere).ShouldBe(0);
        }
    }

    // The map's stop targets (planes, airports, gates, destinations), each a small square with a tooltip.
    private static List<ClickableRegion> Targets(FlightsView<RgbaImage> view)
    {
        var regions = new List<ClickableRegion>();
        view.CollectPaintedRegions(regions);
        return [.. regions.Where(r => r.Tooltip is not null && r.Result is HitResult.ListItemHit or HitResult.ButtonHit && r.Width < 40f)];
    }

    [Theory]
    [InlineData(900, 9)]
    [InlineData(1800, 14)]
    public void AMapWiderThanTheWindowIsDrawnSmallerAndEveryTargetStaysInIt(int width, int legs)
    {
        // Two continents of `legs` stops a route: wider than the window, and no wider than twice it, so the map is drawn smaller.
        var rows = Enumerable.Range(0, 3).Select(i => Flight("F" + i)).ToArray();
        var lines = rows.Select((f, i) => FlightLine.Build([f], [], Live.At, Enumerable.Range(1, legs).Select(n => Leg(f.Code, "leg" + n, n, LegState.Planned)))[0] with { Node = new NodeMark("n" + i % 2, "n", "N" + i % 2, i % 2 == 0) }).ToArray();
        var (renderer, view) = Show(FlightsViewMode.Canvas, width, lines);
        using var _ = renderer;
        view.Map.Width.ShouldBeGreaterThan(width);
        view.Map.Continents.Count.ShouldBe(2);
        view.MapShown.ShouldBeTrue();
        var targets = Targets(view);
        targets.ShouldNotBeEmpty();
        targets.ShouldAllBe(r => r.X >= 0 && r.X + r.Width <= width);
        // Each stop is drawn at the fit's scale, never under half: the first airport's square against its design size.
        var first = targets.Single(r => r.Result is HitResult.ButtonHit { Action: "map:F0:leg:leg1" } && r.Tooltip.ShouldNotBeNull() is var tip && tip.StartsWith("leg1: g\n", StringComparison.Ordinal) && tip.Split('\n')[2].StartsWith("F0 ", StringComparison.Ordinal));
        var scale = first.Width / (2f * FlightMap.AirportRadius);
        scale.ShouldBe(view.Viewport.Scale, 0.03f);
        scale.ShouldBeGreaterThanOrEqualTo(MapViewport.MinScale - 0.01f);
        scale.ShouldBeLessThan(1f);
    }

    [Theory]
    [InlineData(900)]
    [InlineData(1280)]
    public void AMapWiderThanTwiceThePageStaysAMapShownAtTheFloorWithEveryFlightInReach(int width)
    {
        // Two continents of 24 legs a route: the map is wider than twice the page, so at half size its far side would be cut off.
        var rows = Enumerable.Range(0, 4).Select(i => Flight("F" + i)).ToArray();
        var lines = rows.Select((f, i) => FlightLine.Build([f], [], Live.At, Enumerable.Range(1, 24).Select(n => Leg(f.Code, "leg" + n, n, LegState.Planned)))[0] with { Node = new NodeMark("n" + i % 2, "n", "N" + i % 2, i % 2 == 0) }).ToArray();
        var (renderer, view) = Show(FlightsViewMode.Canvas, width, lines);
        using var _ = renderer;

        view.Map.Width.ShouldBeGreaterThan(2f * width);
        view.CanvasShown.ShouldBeTrue();
        // With pan, the far side is in reach: no grid, and the map is drawn at the floor scale.
        view.MapShown.ShouldBeTrue();
        view.Viewport.Scale.ShouldBe(MapViewport.MinScale);
        var regions = new List<ClickableRegion>();
        view.CollectPaintedRegions(regions);
        regions.Any(r => r.Result is HitResult.ListItemHit { ListId: FlightsView<RgbaImage>.ListId }).ShouldBeFalse();
        regions.Any(r => r.Result is HitResult.ButtonHit { Action: var a } && a.StartsWith("map:", StringComparison.Ordinal)).ShouldBeTrue();
    }

    // Flights A and B on the local node, C and D on another: two continents, each of two rows.
    private static FlightLine[] TwoNodeLines() =>
    [.. Lines(Flight("A"), Flight("B"), Flight("C"), Flight("D")).Select((l, i) => l with { Node = new NodeMark(i < 2 ? "de1" : "se1", "n", i < 2 ? "DE1" : "SE1", i < 2) })];

    // What a click at a map point lands on: the last painted region holding it that takes a click, as the router would pick it.
    private static ClickableRegion? TopAtDesign(FlightsView<RgbaImage> view, float designX, float designY)
    {
        var body = view.MapBody.ShouldNotBeNull();
        var (x, y) = (body.X + view.Viewport.ViewX(designX), body.Y + view.Viewport.ViewY(designY));
        var regions = new List<ClickableRegion>();
        view.CollectPaintedRegions(regions);
        return regions.LastOrDefault(r => r.OnClick is not null && x >= r.X && x < r.X + r.Width && y >= r.Y && y < r.Y + r.Height);
    }

    private static string CodeOf(FlightsView<RgbaImage> view) => view.Shown[view.Selected].Code;

    private static void Press(FlightsView<RgbaImage> view, InputKey key) => view.HandleInput(new InputEvent.KeyDown(key)).ShouldBeTrue();

    [Fact]
    public void ARowBandIsTheContinentsInnerWidthAndOneRowHighCentredOnTheRoute()
    {
        var (renderer, view) = Show(FlightsViewMode.Canvas, 1280, TwoNodeLines());
        using var _ = renderer;

        foreach (var route in view.Map.Routes)
        {
            var c = view.Map.Continents.Single(c => c.Key == route.Node);
            var (x, y, w, h) = view.Map.RowBand(route);
            h.ShouldBe(FlightMap.RowHeight);
            w.ShouldBe(c.Width - 2f * FlightMap.BandInset);
            (y + h / 2f).ShouldBe(route.Destination.Y, 0.001f);
            x.ShouldBeGreaterThanOrEqualTo(c.X);
            (x + w).ShouldBeLessThanOrEqualTo(c.X + c.Width);
        }
    }

    [Fact]
    public void AClickAnywhereInARowsBandSelectsItsFlight()
    {
        var (renderer, view) = Show(FlightsViewMode.Canvas, 1280, TwoNodeLines());
        using var _ = renderer;
        var route = view.Map.Route("C", "se1").ShouldNotBeNull();
        var c = view.Map.Continents.Single(c => c.Key == "se1");
        var first = route.Airports[0];
        var points = new (float X, float Y, string Hit)[]
        {
            (first.X - 20f, route.Destination.Y + FlightMap.CodeTop + 6f, "map:C:row"),
            // The words under a stop are the leg's own target (its tip, #954), and a click on them selects the flight as the band does.
            (first.X, first.Y + FlightMap.LabelBandTop + 5f, $"map:C:leg-name:{first.Leg}"),
            (c.X + c.Width - 10f, route.Destination.Y, "map:C:row"),
        };

        foreach (var (x, y, target) in points)
        {
            Press(view, InputKey.Home);
            CodeOf(view).ShouldBe("A");
            var hit = TopAtDesign(view, x, y).ShouldNotBeNull();
            hit.Result.ShouldBe(new HitResult.ButtonHit(target));
            hit.OnClick.ShouldNotBeNull().Invoke(InputModifier.None);
            CodeOf(view).ShouldBe("C");
        }
    }

    [Fact]
    public void ADoubleClickOnALegCircleStillOpensTheLeg()
    {
        var (renderer, view) = Show(FlightsViewMode.Canvas, 1280, TwoNodeLines());
        using var _ = renderer;
        var airport = view.Map.Route("B", "de1").ShouldNotBeNull().Airports[0];

        var hit = TopAtDesign(view, airport.X, airport.Y).ShouldNotBeNull();
        hit.Result.ShouldBe(new HitResult.ButtonHit("map:B:leg:parser"));
        hit.OnDoubleClick.ShouldNotBeNull().Invoke(InputModifier.None);

        view.IsDetailOpen.ShouldBeTrue();
        CodeOf(view).ShouldBe("B");
    }

    [Fact]
    public void UpDownHomeAndEndMoveTheSelectionThroughTheRowsAsDrawn()
    {
        var (renderer, view) = Show(FlightsViewMode.Canvas, 1280, TwoNodeLines());
        using var _ = renderer;

        // None picked yet: Up takes the last, Down the first.
        view.ListCursor.Open(FlightsView<RgbaImage>.ListId, -1, 4);
        Press(view, InputKey.Up);
        CodeOf(view).ShouldBe("D");
        view.ListCursor.Open(FlightsView<RgbaImage>.ListId, -1, 4);
        Press(view, InputKey.Down);
        CodeOf(view).ShouldBe("A");

        Press(view, InputKey.End);
        CodeOf(view).ShouldBe("D");
        Press(view, InputKey.Down);
        CodeOf(view).ShouldBe("D");
        Press(view, InputKey.Home);
        CodeOf(view).ShouldBe("A");
        Press(view, InputKey.Up);
        CodeOf(view).ShouldBe("A");

        // Up from the first row of the second node box lands on the last row of the box above it.
        TopAtDesign(view, view.Map.Route("C", "se1").ShouldNotBeNull().Destination.X, view.Map.Route("C", "se1").ShouldNotBeNull().Destination.Y).ShouldNotBeNull().OnClick.ShouldNotBeNull().Invoke(InputModifier.None);
        CodeOf(view).ShouldBe("C");
        Press(view, InputKey.Up);
        CodeOf(view).ShouldBe("B");
        Press(view, InputKey.Down);
        Press(view, InputKey.Down);
        CodeOf(view).ShouldBe("D");
    }

    [Fact]
    public void AMoveToARowOutsideTheViewPansItIn()
    {
        var rows = Enumerable.Range(0, 14).Select(i => Flight("R" + i.ToString("00"))).ToArray();
        var (renderer, view) = Show(FlightsViewMode.Canvas, 1280, Lines(rows));
        using var _ = renderer;
        Press(view, InputKey.Home);
        view.HandleInput(new InputEvent.KeyDown(InputKey.D1, InputModifier.Ctrl)).ShouldBeTrue();
        var vp = view.Viewport;
        var last = view.Map.Route("R13").ShouldNotBeNull();
        var (_, by, _, bh) = view.Map.RowBand(last);
        // At full size the last row sits below the view.
        vp.ViewY(by + bh).ShouldBeGreaterThan(vp.ViewHeight);

        Press(view, InputKey.End);

        CodeOf(view).ShouldBe("R13");
        vp.ViewY(by + bh).ShouldBeLessThanOrEqualTo(vp.ViewHeight);
        vp.ViewY(by).ShouldBeGreaterThanOrEqualTo(0f);
        Press(view, InputKey.Home);
        vp.ViewY(view.Map.RowBand(view.Map.Route("R00").ShouldNotBeNull()).Y).ShouldBeGreaterThanOrEqualTo(0f);
    }

    private static ClickableRegion Region(FlightsView<RgbaImage> view, Func<string, bool> tooltip, string? hit = null)
    {
        var regions = new List<ClickableRegion>();
        view.CollectPaintedRegions(regions);
        return regions.Single(r => r.Tooltip is { } t && tooltip(t) && r.Width < 40f && (hit is null || r.Result is HitResult.ButtonHit { Action: var a } && a == hit));
    }

    private static PointerPress Right(ClickableRegion r) => new(r.X + 2f, r.Y + 2f, MouseButton.Right, InputModifier.None, 1);

    [Fact]
    public void ClickingAPlaneSelectsItsFlightAndItsMenuOffersOpenFlight()
    {
        var (renderer, view) = Show(FlightsViewMode.Canvas, 1280, Lines(Flight("A"), Flight("B")), v => v.CanCommand = true);
        using var _ = renderer;
        var b = FlightLine.Build([Flight("B")], [], Live.At)[0];
        var plane = Region(view, t => t == Lines(Flight("B"))[0].TipOf("drawing").ShouldNotBeNull().Text + "\n" + ChipBrief.Text(ChipBrief.Flight(Lines(Flight("B"))[0])), "map:B:plane");

        plane.OnClick.ShouldNotBeNull().Invoke(InputModifier.None);
        view.Selected.ShouldBe(1);
        plane.OnContextMenu.ShouldNotBeNull().Invoke(Right(plane));

        view.MenuItems.Select(i => i.Label).ShouldContain("Open flight");
        plane.OnDoubleClick.ShouldNotBeNull().Invoke(InputModifier.None);
        view.IsDetailOpen.ShouldBeTrue();
    }

    [Fact]
    public void AnAirportsMenuOffersTheLegActionsAFlightHasToday()
    {
        var (renderer, view) = Show(FlightsViewMode.Canvas, 1280, Lines(Flight("A")), v => v.CanCommand = true);
        using var _ = renderer;
        var airport = Region(view, t => t.StartsWith("drawing: g\nflying", StringComparison.Ordinal) && t.Split('\n')[2].StartsWith("A ", StringComparison.Ordinal), "map:A:leg:drawing");

        airport.OnContextMenu.ShouldNotBeNull().Invoke(Right(airport));

        var labels = view.MenuItems.Select(i => i.Label).ToList();
        labels.ShouldContain("Redo leg drawing…");
        labels.ShouldContain("Plan a leg…");
        labels.ShouldContain("Open flight");
    }

    [Fact]
    public void ADestinationOpensItsPrAndOffersItInItsMenu()
    {
        var opened = new List<string>();
        var (renderer, view) = Show(FlightsViewMode.Canvas, 1280, Lines(WithPr(Flight("A"))), v =>
        {
            v.CanCommand = true;
            v.OnOpen = opened.Add;
        });
        using var _ = renderer;
        var destination = Region(view, t => t.StartsWith("tianwen PR #7: open\n", StringComparison.Ordinal));

        destination.OnClick.ShouldNotBeNull().Invoke(InputModifier.None);
        opened.ShouldBe(["https://github.com/x/y/pull/7"]);
        destination.OnContextMenu.ShouldNotBeNull().Invoke(Right(destination));
        view.MenuItems.Select(i => i.Label).ShouldContain("Open PR #7");
    }

    // The region a click at (x, y) reaches: the last painted that holds the point, as ClickableRegionTracker.HitTest answers.
    private static ClickableRegion? TopAt(FlightsView<RgbaImage> view, float x, float y)
    {
        var regions = new List<ClickableRegion>();
        view.CollectPaintedRegions(regions);
        for (var i = regions.Count - 1; i >= 0; i--)
        {
            var r = regions[i];
            if (x >= r.X && x < r.X + r.Width && y >= r.Y && y < r.Y + r.Height)
            {
                return r;
            }
        }
        return null;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AClickOnADestinationWithNoPlaneOnItOpensThePr(bool listed)
    {
        // Every leg done and the PR open: no plane waits on the destination (pilot #1298), the usual state of a flight with an open PR.
        var row = WithPr(Flight("A"));
        var line = FlightLine.Build([row], [], Live.At, [Leg("A", "parser", 1, LegState.Done), Leg("A", "drawing", 2, LegState.Done)])[0];
        var opened = new List<string>();
        var shown = new List<(string Repo, int Number)>();
        var (renderer, view) = Show(FlightsViewMode.Canvas, 1280, [line], v =>
        {
            v.CanCommand = true;
            v.OnOpen = opened.Add;
            if (listed)
            {
                v.OnPullRequest = (repo, number) => shown.Add((repo, number));
                v.PullRequests = new PullRequestsRow
                {
                    Orgs = ["x"],
                    ReadAt = Live.At,
                    PullRequests = [new PullRequestRow { Repo = "x/y", Number = 7, Title = "A", Url = "https://github.com/x/y/pull/7", Kind = PullRequestKind.Ready, Label = "Ready", Flight = "A" }],
                };
            }
        });
        using var _ = renderer;
        var route = view.Map.Route("A").ShouldNotBeNull();
        route.Plane.ShouldBeNull();
        var map = view.Map.At(route.Destination.X, route.Destination.Y).ShouldNotBeNull();
        (map.Kind, map.PullRequest).ShouldBe((MapHitKind.Destination, 7));

        // The sign's centre: no target of a plane's is over the sign's.
        var sign = Region(view, t => t.StartsWith("tianwen PR #7: open\n", StringComparison.Ordinal));
        var top = TopAt(view, sign.X + sign.Width / 2f, sign.Y + sign.Height / 2f).ShouldNotBeNull();
        top.Result.ShouldBe(new HitResult.ButtonHit(listed ? "flight:A:pr-chip" : "flight:A:pr"));
        top.OnClick.ShouldNotBeNull().Invoke(InputModifier.None);

        if (listed)
        {
            shown.ShouldBe([("x/y", 7)]);
            opened.ShouldBeEmpty();
        }
        else
        {
            opened.ShouldBe(["https://github.com/x/y/pull/7"]);
        }
        view.Selected.ShouldBe(0);
        // Its hover says the flight under the PR.
        top.Tooltip.ShouldNotBeNull().ShouldContain("A · ");
    }

    [Fact]
    public void ASignSaysItsRepoAndNumberAndAConnectionsDropPassesClearOfIt()
    {
        // Each flight waits for the one before it, so a connection drops out right of every sign but the last.
        FlightRow Pr(string code, string repo, int? number, params string[] waits) =>
            Flight(code, FlightState.Flying, waits) with { Repo = repo, PullRequest = number, PullRequestUrl = number is { } n ? $"https://github.com/SharpAstro/{repo}/pull/{n}" : null };
        var rows = new[]
        {
            Pr("A", "tianwen", 7), Pr("B", "tianwen", 1896, "A"), Pr("C", "SdlVulkan.Renderer", 12, "B"), Pr("D", "pilot", 447, "C"), Pr("E", "orbit", null, "D"), Pr("F", "x", 3, "E"),
        };
        var lines = rows.Select(r => FlightLine.Build([r], [], Live.At, [Leg(r.Code, "one", 1, LegState.Flying)])[0]).ToArray();
        var (renderer, view) = Show(FlightsViewMode.Canvas, 1280, lines);
        using var _ = renderer;

        // The repo and number where both fit a leg label's ten characters, the repo cut for the number where not.
        var signs = new[] { "tianwen #7", "tia… #1896", "SdlVu… #12", "pilot #447", "orbit", "x #3" };
        var words = view.MapWords.Select(w => w.Text).ToList();
        foreach (var sign in signs)
        {
            words.ShouldContain(sign);
        }
        view.Map.Domestic.Count().ShouldBe(rows.Length - 1);
        // The ink of each sign is narrower than the drop: half its width stays left of where a connection drops out of it.
        var measure = new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f);
        foreach (var text in signs.Append("SdlVulkan…"))
        {
            (measure.MeasureText(text, 9f).Width / 2f).ShouldBeLessThan(FlightMap.DropOffset, text);
        }
    }

    private static ClickableRegion Hit(FlightsView<RgbaImage> view, string action)
    {
        var regions = new List<ClickableRegion>();
        view.CollectPaintedRegions(regions);
        return regions.Single(r => Equals(r.Result, new HitResult.ButtonHit(action)));
    }

    // The pixels exactly the palette's Bright inside a target's square. Inside a stop's ring only a plane's glyph (fuselage, wing,
    // tail) is: the stop's disc or sign is in its state's colour, and the code over it and the words under it stay outside.
    private static int BrightIn(RgbaImage image, ClickableRegion r, RGBAColor32 bright)
    {
        var n = 0;
        for (var y = (int)r.Y; y < (int)(r.Y + r.Height); y++)
        {
            for (var x = (int)r.X; x < (int)(r.X + r.Width); x++)
            {
                var i = (y * image.Width + x) * 4;
                if (image.Pixels[i] == bright.Red && image.Pixels[i + 1] == bright.Green && image.Pixels[i + 2] == bright.Blue)
                {
                    n++;
                }
            }
        }
        return n;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void APlaneIsDrawnInItsRingAndNotOnceItsFlightHasLanded(bool night)
    {
        // On its flying leg; then the same flight landed, which has no plane and keeps its stops where they were.
        LegRow[] legs = [Leg("A", "parser", 1, LegState.Done), Leg("A", "drawing", 2, LegState.Flying), Leg("A", "polish", 3, LegState.Planned)];
        FlightLine[] Line(FlightState state) => [FlightLine.Build([WithPr(Flight("A", state))], [], Live.At, legs)[0]];
        var (flying, view) = Show(FlightsViewMode.Canvas, 1280, Line(FlightState.Flying), v => v.Night = new NightSwitch { On = night });
        using var _ = flying;
        var (landed, landedView) = Show(FlightsViewMode.Canvas, 1280, Line(FlightState.Landed), v => v.Night = new NightSwitch { On = night });
        using var __ = landed;
        var bright = (night ? Palette.Night : Palette.Standard).Bright;

        view.Map.Route("A").ShouldNotBeNull().Plane.ShouldNotBeNull();
        landedView.Map.Route("A").ShouldNotBeNull().Plane.ShouldBeNull();
        // The plane's own target, as wide as the ring.
        var ring = Hit(view, "map:A:plane");
        ring.Width.ShouldBe(2f * FlightMap.PlaneRadius * view.Viewport.Scale, 0.5f);
        BrightIn(flying.Surface, ring, bright).ShouldBeGreaterThan(10);
        // The landed flight's stop under it is centred where the plane was, and nothing in the ring's square is Bright.
        var stop = Hit(landedView, "map:A:leg:drawing");
        (stop.X + stop.Width / 2f).ShouldBe(ring.X + ring.Width / 2f, 0.5f);
        (stop.Y + stop.Height / 2f).ShouldBe(ring.Y + ring.Height / 2f, 0.5f);
        BrightIn(landed.Surface, ring, bright).ShouldBe(0);
    }

    [Fact]
    public void AMapOfThousandsOfTargetsIsAShallowTree()
    {
        // A thousand flights of five legs over two nodes, each with its PR: seven targets a flight (five airports, the destination
        // and the plane). Nested one an Overlay, the tree was as deep as that, and the engine's recursion overflowed at about 2,400.
        var de1 = new NodeMark("de1", "DE1", "DE1", Here: true);
        var se1 = new NodeMark("se1", "SE1", "SE1", Here: false);
        var rows = Enumerable.Range(0, 1000).Select(i => WithPr(Flight("F" + i))).ToArray();
        var legs = rows.SelectMany(f => new[]
        {
            Leg(f.Code, "a", 1, LegState.Done), Leg(f.Code, "b", 2, LegState.Done), Leg(f.Code, "c", 3, LegState.Flying), Leg(f.Code, "d", 4, LegState.Planned), Leg(f.Code, "e", 5, LegState.Planned),
        });
        var lines = FlightLine.Build(rows, [], Live.At, legs).Select(l => l with { Node = int.Parse(l.Code[1..]) % 2 == 0 ? de1 : se1 }).ToArray();
        using var renderer = new RgbaImageRenderer(1800, 1000);
        var view = new FlightsView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath, Mode = FlightsViewMode.Canvas, PageWidth = 1800f };

        // Arranged on a thread with room to recurse, so a tree as deep as its targets fails the depth below rather than killing the
        // test host with a stack overflow.
        IReadOnlyList<Layout.ArrangedNode<float>> arranged = [];
        Exception? failed = null;
        var thread = new Thread(() =>
        {
            try
            {
                arranged = Layout.Engine.Arrange(view.Tree(new FlightsScreen(lines, "test", Live.At)), new Rect<float>(0, 0, 1800, 1000), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f));
            }
            catch (Exception e)
            {
                failed = e;
            }
        }, 64 * 1024 * 1024);
        thread.Start();
        thread.Join();

        failed.ShouldBeNull(failed?.ToString());
        view.MapShown.ShouldBeTrue();
        view.Map.Continents.Count.ShouldBe(2);
        view.Map.Routes.Count.ShouldBe(1000);
        arranged.Count(a => a.Node.Hit is HitResult.ButtonHit { Action: var action } && action.StartsWith("map:", StringComparison.Ordinal)).ShouldBeGreaterThan(6000);
        arranged.Max(a => a.Depth).ShouldBeLessThan(64);
    }
}
