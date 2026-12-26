using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using Pilot.Ui;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// PIL261: a flight's page and its row's panel show its plane as the same <c>PlaneLink</c> the Repos page uses. The capture theory writes the flight's page
/// at 760 and 1600 wide in both palettes, as <c>pil261-flight-{phase}-{palette}-{width}.png</c>, only when PILOT_JOB_ARTIFACTS or PILOT_TEST_CAPTURE
/// names a folder; PILOT_CAPTURE_PHASE (before or after, after by default) names the files.
/// </summary>
public sealed class FlightPlaneLinkTests
{
    private static readonly DateTimeOffset Now = Live.At.AddHours(2);

    private const string LongName = "tia1611-a-plane-whose-folder-name-is-long-enough-to-be-cut-at-a-narrow-window-and-needs-its-whole-path-on-hover";

    private static FlightRow Flight(string name = LongName, FlightState state = FlightState.Flying) => new()
    {
        Code = "TIA1611",
        Repo = "tianwen",
        RepoPath = "/r/tianwen",
        Issue = 1611,
        Title = "Planets on the GPU",
        Branch = "flight/tia1611",
        Worktree = $"/r/tianwen/.claude/worktrees/{name}",
        Base = "origin/main",
        State = state,
        CreatedAt = Live.At,
    };

    private static LegRow[] Legs() =>
    [
        new()
        {
            Flight = "TIA1611", Name = "render", Order = 1, Goal = "Draw the planets from the GPU buffer.", DoneWhen = "The capture shows all eight.",
            State = LegState.Flying, Checklist = [new CheckItem { Text = "buffer", Done = true }, new CheckItem { Text = "shader" }],
        },
    ];

    private static FlightsScreen Screen(FlightRow flight, NodeMark? node = null)
    {
        var line = FlightLine.Build([flight], [], Now, Legs()).Single();
        return new FlightsScreen([node is null ? line : line with { Node = node }], "test", Now);
    }

    private static string? CaptureDir() =>
        Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS") is { Length: > 0 } a ? a
        : Environment.GetEnvironmentVariable("PILOT_TEST_CAPTURE") is { Length: > 0 } c ? Path.GetDirectoryName(c) : null;

    [Fact]
    public void CapturesOfAFlightsPageWithALongPlaneNameNarrowAndWideInBothPalettes()
    {
        var phase = Environment.GetEnvironmentVariable("PILOT_CAPTURE_PHASE") is { Length: > 0 } p ? p : "after";
        var dir = CaptureDir();
        var was = Palette.Current;
        try
        {
            foreach (var (name, night) in new[] { ("standard", false), ("night", true) })
            {
                foreach (var width in new[] { 760, 1600 })
                {
                    using var renderer = new RgbaImageRenderer((uint)width, 700);
                    var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
                    chrome.Night.On = night;
                    chrome.Flights.OnOpenPath = _ => { };
                    chrome.Flights.CopyText = _ => { };
                    var screen = Screen(Flight());
                    chrome.Show(PilotPage.Flights);
                    chrome.Flights.OpenDetail("TIA1611");
                    var bounds = new RectF32(0, 0, width, 700);
                    chrome.Render(new SessionsScreen([], "test", Now), screen, bounds);
                    chrome.Render(new SessionsScreen([], "test", Now), screen, bounds);
                    if (dir is not null)
                    {
                        Directory.CreateDirectory(dir);
                        File.WriteAllBytes(Path.Combine(dir, $"pil261-flight-{phase}-{name}-{width}.png"), SharpAstro.Png.PngWriter.Encode(renderer.Surface.Pixels, width, 700));
                    }
                }
            }
        }
        finally
        {
            Palette.Current = was;
        }
    }

    private const string Short = "tia1611";
    private const string ShortPath = "/r/tianwen/.claude/worktrees/tia1611";

    private sealed record Page(PilotChrome<RgbaImage> Chrome, RgbaImageRenderer Renderer, FlightsScreen Screen, List<string> Opened, float Width) : IDisposable
    {
        public void Dispose() => Renderer.Dispose();

        public List<ClickableRegion> Regions()
        {
            var regions = new List<ClickableRegion>();
            Chrome.Flights.CollectPaintedRegions(regions);
            return regions;
        }

        public ClickableRegion? Hit(string action) => Regions().Where(r => r.Result is HitResult.ButtonHit b && b.Action == action).Select(r => (ClickableRegion?)r).SingleOrDefault();

        public void Draw() => Chrome.Render(new SessionsScreen([], "test", Now), Screen, new RectF32(0, 0, Width, 800));

        public System.Collections.Immutable.ImmutableArray<Layout.ArrangedNode<float>> Arranged() =>
            Layout.Engine.Arrange(Chrome.Flights.Tree(Screen), new Rect<float>(0, 0, Width, 800), new PixelMeasureContext<RgbaImage>(Renderer, SessionsCapture.FontPath, 1f));
    }

    private static Page Open(FlightRow flight, NodeMark? node = null, bool detail = true, float width = 1600f)
    {
        var renderer = new RgbaImageRenderer((uint)width, 800);
        var opened = new List<string>();
        var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
        chrome.Flights.OnOpenPath = path => opened.Add(path.Path);
        chrome.Flights.CopyText = _ => { };
        // A landed flight is outside In play, so the list shows everything for the panel of one.
        var play = new PlayFilter();
        play.ShowEverything();
        chrome.Flights.Play = play;
        var page = new Page(chrome, renderer, Screen(flight, node), opened, width);
        chrome.Show(PilotPage.Flights);
        page.Draw();
        if (detail)
        {
            chrome.Flights.OpenDetail("TIA1611");
        }
        page.Draw();
        page.Draw();
        return page;
    }

    private static readonly NodeMark Other = new("de1", "de1", "DE1", Here: false);

    [Fact]
    public void AFlyingFlightsPageHasAPlaneLinkBesideItsPlaceAndAClickOpensItsWorktree()
    {
        using var page = Open(Flight(Short));

        page.Hit("flight:TIA1611:plane").ShouldNotBeNull().OnClick.ShouldNotBeNull().Invoke(InputModifier.None);

        page.Opened.ShouldBe([ShortPath]);
        var said = page.Arranged().Select(a => a.Node).OfType<Layout.Node.Leaf>().Select(l => l.Content).OfType<Layout.Content.Text>().Select(t => t.Value).ToList();
        said.ShouldContain(t => t.StartsWith("plane " + Short, StringComparison.Ordinal));
        said.ShouldContain(t => t.Contains("flight/tia1611", StringComparison.Ordinal));
    }

    [Fact]
    public void ARowsPanelHasThePlaneLinkFirstInItsArtifactsColumnAndAClickOpensItsWorktree()
    {
        using var page = Open(Flight(Short), detail: false);

        page.Hit("flight:TIA1611:panel-plane").ShouldNotBeNull().OnClick.ShouldNotBeNull().Invoke(InputModifier.None);

        page.Opened.ShouldBe([ShortPath]);
    }

    [Fact]
    public void ALandedFlightShowsNoPlaneAndItsPanelStillSaysThereIsNothingToLookAt()
    {
        using var page = Open(Flight(Short, FlightState.Landed), detail: false);

        page.Hit("flight:TIA1611:panel-plane").ShouldBeNull();
        page.Hit("flight:TIA1611:plane").ShouldBeNull();
        page.Arranged().Select(a => a.Node).OfType<Layout.Node.Leaf>().Select(l => l.Content).OfType<Layout.Content.Text>()
            .Select(t => t.Value).ShouldContain("nothing to look at yet");
    }

    [Fact]
    public void AFlightOfAnotherNodeShowsItsPlaneUnclickableWithThatNodeInTheTooltip()
    {
        using var page = Open(Flight(Short), Other);

        page.Hit("flight:TIA1611:plane").ShouldBeNull();
        page.Arranged().Select(a => a.Node.Tooltip).OfType<string>()
            .ShouldContain(t => t.Contains(ShortPath, StringComparison.Ordinal) && t.Contains("DE1's machine", StringComparison.Ordinal));
        page.Opened.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("Open its plane's folder", ShortPath)]
    [InlineData("Open its repo's folder", "/r/tianwen")]
    public void TheMenusFolderEntriesAreOfferedHereAndDisabledWithTheirWhyForAnotherNode(string label, string path)
    {
        using var here = Open(Flight(Short));
        var line = here.Screen.Lines.Single();
        here.Chrome.Flights.OpenMenu(line, 0, new PointerPress(40f, 40f, MouseButton.Right, InputModifier.None, 1));
        var entry = here.Chrome.Flights.MenuItems.Single(i => i.Label == label);
        entry.IsEnabled.ShouldBeTrue();
        entry.OnChoose.ShouldNotBeNull()();
        here.Opened.ShouldBe([path]);

        using var away = Open(Flight(Short), Other);
        away.Chrome.Flights.OpenMenu(away.Screen.Lines.Single(), 0, new PointerPress(40f, 40f, MouseButton.Right, InputModifier.None, 1));
        var dead = away.Chrome.Flights.MenuItems.Single(i => i.Label == label);
        dead.IsEnabled.ShouldBeFalse();
        dead.Tooltip.ShouldNotBeNull().ShouldContain("DE1's machine");
    }

    [Fact]
    public void HoveringThePlaneLinkLeavesEveryOtherTextAndClickableRegionWhereItWas()
    {
        using var page = Open(Flight(Short));
        var before = page.Arranged().Select(a => (a.Node.GetType(), a.Bounds)).ToList();
        var regions = page.Regions().Select(r => (r.X, r.Y, r.Width, r.Height)).ToList();
        var at = page.Hit("flight:TIA1611:plane").ShouldNotBeNull();

        page.Chrome.Flights.Pointer = (at.X + at.Width / 2f, at.Y + at.Height / 2f);
        page.Draw();

        page.Arranged().Select(a => (a.Node.GetType(), a.Bounds)).ToList().ShouldBe(before);
        page.Regions().Select(r => (r.X, r.Y, r.Width, r.Height)).ToList().ShouldBe(regions);
    }

    [Fact]
    public void ALongPlaneNameAtNarrowWidthKeepsItsWholePathOnHoverAndOverlapsNoText()
    {
        foreach (var detail in new[] { true, false })
        {
            using var page = Open(Flight(), detail: detail, width: 760f);

            var arranged = page.Arranged();
            arranged.Select(a => a.Node.Tooltip).OfType<string>().ShouldContain($"Open /r/tianwen/.claude/worktrees/{LongName} in the file manager");
            TextOverlap.Faults(arranged).Select(f => f.Line).ShouldBeEmpty();
            CutWithItsMarkShowing(arranged, new PixelMeasureContext<RgbaImage>(page.Renderer, SessionsCapture.FontPath, 1f), LongName, 760f);
        }
    }

    /// <summary>
    /// Each text naming <paramref name="name"/> is arranged narrower than it measures, so the renderer ends it in an ellipsis, and the link's ↗ stands
    /// in its own cell right after it, whole and inside the page: the cut takes the name, never the mark.
    /// </summary>
    internal static void CutWithItsMarkShowing(System.Collections.Immutable.ImmutableArray<Layout.ArrangedNode<float>> arranged, Layout.IMeasureContext<float> measure, string name, float width)
    {
        var texts = arranged.Select(a => (a.Bounds, Text: a.Node is Layout.Node.Leaf { Content: Layout.Content.Text t } ? t : null))
            .Where(x => x.Text is not null).Select(x => (x.Bounds, Text: x.Text ?? throw new InvalidOperationException("a text leaf with no text"))).ToList();
        var cut = texts.Where(t => t.Text.Value.Contains(name, StringComparison.Ordinal)).ToList();
        cut.ShouldNotBeEmpty();
        foreach (var (bounds, text) in cut)
        {
            measure.MeasureText(text.Value.AsSpan(), text.FontSize).Width.ShouldBeGreaterThan(bounds.Width, "a name too long for its room is cut, the renderer's ellipsis ending it");
            texts.ShouldContain(t => t.Text.Value == "↗" && t.Bounds.X >= bounds.X + bounds.Width - 0.5f && t.Bounds.X <= bounds.X + bounds.Width + 6f
                && t.Bounds.Width > 0f && t.Bounds.X + t.Bounds.Width <= width + 0.5f && Math.Abs(t.Bounds.Y - bounds.Y) < 1f, "the ↗ shows after the cut name");
        }
    }
}
