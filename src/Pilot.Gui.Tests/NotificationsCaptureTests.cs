using System.Text;
using Console.Lib;
using DIR.Lib;
using DIR.Lib.Notifications;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using Pilot.Ui;
using SharpAstro.Png;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// The For you bar's states (PIL1205, #1421) on the Ideas page, drawn on the CPU from sample data: collapsed with nothing new (neutral strip),
/// collapsed with something new (accent), collapsed with a ringing card (amber), open over the page, opened over it by hover, and docked.
/// pilot-gui at 700x900 and 1920x1080 in the day and night palettes and 2880x1814 (DPI 1.5) in day, pilot-tui at 160x44. In each: no bell on the layer,
/// the strip's column reserved at the right edge unless docked, the strip's edge as the state says, and the text overlap check. The PNGs and the terminal's text go to PILOT_JOB_ARTIFACTS when a pilot run job gives one.
/// </summary>
public sealed class NotificationsCaptureTests
{
    public enum Shot { Neutral, New, Ringing, Over, Hover, Docked }

    private static CardRow Card(string id, CardBin bin, string title) => new()
    {
        Id = id, Bin = bin, Kind = "pr-ready", Subject = "flight/ORB" + id, Title = title, Summary = "A short line on what happened.", At = Live.At, State = CardState.Open,
        Choices = [new CardChoice { Label = "Start web-header", Verb = Verbs.StartLeg, Target = "flight/TIA1818/web-header" }],
    };

    private static CardsScreen CardsOf(Shot shot) => shot switch
    {
        Shot.Neutral or Shot.New => CardsScreen.Empty,
        Shot.Ringing => CardsScreen.From([Card("c1", CardBin.Ring, "TIA1818's PR #63 is ready to merge"), Card("c2", CardBin.ForYou, "PIL795: 5 legs planned")]),
        _ => CardsScreen.From([Card("c1", CardBin.ForYou, "TIA1818's PR #63 is ready to merge"), Card("c2", CardBin.ForYou, "PIL795: 5 legs planned")]),
    };

    private static BarStates StateOf(Shot shot) => shot switch { Shot.Over => BarStates.Over, Shot.Docked => BarStates.Docked, _ => BarStates.Collapsed };

    private static void Prepare(PilotChrome<RgbaImage> chrome, Shot shot)
    {
        chrome.Notifications.State = StateOf(shot);
        chrome.Notifications.Sync(CardsOf(shot).Open, _ => null, Live.At);
        if (shot == Shot.Hover)
        {
            // Unpinned and collapsed, the pointer rests on the strip: the bar opens over the page once the open delay is up (leg bar-states' host API).
            chrome.Notifications.PointerOver(true, Live.At);
            chrome.Notifications.Advance(Live.At + NotificationsHost.HoverOpenDelay);
        }
        if (shot == Shot.New)
        {
            chrome.Notifications.PostEvent(new PilotEvent(PilotEventKind.FlightLanded, "PIL1", "Landed", "PIL1 landed", NotificationSeverity.Info, null), null, Live.At);
        }
    }

    private static string ArtifactDir()
    {
        var dir = Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS") is { Length: > 0 } given ? given : Path.Combine(AppContext.BaseDirectory, "captures");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string Tag => Environment.GetEnvironmentVariable("PILOT_CAPTURE_TAG") ?? "after";

    public static IEnumerable<TheoryDataRow<Shot, bool, int, int, float>> GuiCases() =>
        from shot in Enum.GetValues<Shot>()
        from night in new[] { false, true }
        from size in new[] { (700, 900, 1f), (1920, 1080, 1f), (2880, 1814, 1.5f) }
        where !night || size.Item3 == 1f
        select new TheoryDataRow<Shot, bool, int, int, float>(shot, night, size.Item1, size.Item2, size.Item3);

    [Theory]
    [MemberData(nameof(GuiCases))]
    public void TheIdeasPageInEachBarStateInTheWindow(Shot shot, bool night, int width, int height, float dpi)
    {
        PageTime.Zone = TimeZoneInfo.Utc;
        var was = Palette.Current;
        try
        {
            TheIdeasPageIn(shot, night, width, height, dpi);
        }
        finally
        {
            Palette.Current = was;
        }
    }

    private static void TheIdeasPageIn(Shot shot, bool night, int width, int height, float dpi)
    {
        using var renderer = new RgbaImageRenderer((uint)width, (uint)height);
        var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath, DpiScale = dpi };
        chrome.Night.On = night;
        var data = PageData.For("sample");
        var ideas = PageTextOverlapTests.IdeasFor("sample");
        chrome.Show(PilotPage.Ideas);
        Prepare(chrome, shot);
        void Frame() => chrome.Render(data.Sessions, data.Flights, CardsOf(shot), data.Jobs, data.Fleet, data.Repos, new RectF32(0, 0, width, height), data.Machines, ideas);
        Frame();
        Frame();

        var regions = new List<ClickableRegion>();
        chrome.NotificationsLayer.CollectPaintedRegions(regions);
        regions.Any(r => r.Result is NotificationHit { Part: NotificationPart.Bell }).ShouldBeFalse("no bell on the layer: the rail's entry is the one bell");
        Enumerable.Range(0, height).Select(y => chrome.NotificationsLayer.HitTest(width - 1f, y)).Any(h => h is NotificationHit { Part: NotificationPart.Bell }).ShouldBeFalse();

        var page = chrome.PageBounds.ShouldNotBeNull().Value;
        var docked = shot == Shot.Docked && chrome.Notifications.DockedNow;
        (page.X + page.Width).ShouldBe(width - (docked ? NotificationsHost.Style.BarWidth : NotificationsHost.StripWidth) * dpi, 1.5f, "the strip's column is reserved at the right edge, or the docked bar's own (a window too narrow for it draws it over the page)");
        chrome.Notifications.HoverOpened.ShouldBe(shot == Shot.Hover);
        chrome.ShowsCards.ShouldBe(shot is Shot.Over or Shot.Hover or Shot.Docked);

        if (shot is Shot.Neutral or Shot.New or Shot.Ringing)
        {
            var handle = regions.Single(r => r.Result is HitResult.ButtonHit b && b.Action == NotificationsHost.HandleAction);
            (handle.X + handle.Width).ShouldBe(width, 1.5f, "the strip is on the window's right edge");
            handle.Width.ShouldBe(NotificationsHost.StripWidth * dpi, 1.5f);
            handle.Height.ShouldBe(page.Height, 1.5f, "the strip is the page area's full height");
            var tint = shot switch { Shot.New => HandleTints.New, Shot.Ringing => HandleTints.NeedsYou, _ => HandleTints.Neutral };
            chrome.Notifications.HandleTint.ShouldBe(tint);
            var fill = NotificationsHost.HandleColors(Palette.Current, tint).Edge;
            var x = (int)(handle.X + NotificationsHost.StripEdge * dpi / 2f);
            var y = (int)(handle.Y + handle.Height * 0.5f);
            var i = (y * width + x) * 4;
            var px = renderer.Surface.Pixels;
            Math.Abs(px[i] - fill.Red).ShouldBeLessThanOrEqualTo(6, $"the strip edge's red on {shot}");
            Math.Abs(px[i + 1] - fill.Green).ShouldBeLessThanOrEqualTo(6, $"the strip edge's green on {shot}");
            Math.Abs(px[i + 2] - fill.Blue).ShouldBeLessThanOrEqualTo(6, $"the strip edge's blue on {shot}");
        }

        var arranged = Layout.Engine.Arrange(chrome.Ideas.Tree(ideas), new Rect<float>(page.X, page.Y, page.Width, page.Height), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, dpi));
        TextOverlap.Faults(arranged).Select(f => f.Line).ShouldBeEmpty($"{shot} at {width}");

        File.WriteAllBytes(Path.Combine(ArtifactDir(), $"{Tag}-for-you-{shot.ToString().ToLowerInvariant()}-{(night ? "night" : "day")}-{width}x{height}.png"), PngWriter.Encode(renderer.Surface.Pixels, width, height));
    }

    /// <summary>
    /// #1421: unpinned, the page is the window's width less the strip whether the bar is collapsed, opened by hover or held open, so a hover-opened
    /// bar moves nothing under the pointer.
    /// </summary>
    [Theory]
    [InlineData(700, 900)]
    [InlineData(1920, 1080)]
    public void TheHoverShotsPageIsTheNeutralShotsPage(int width, int height)
    {
        PageTime.Zone = TimeZoneInfo.Utc;
        RectF32 PageOf(Shot shot)
        {
            using var renderer = new RgbaImageRenderer((uint)width, (uint)height);
            var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
            var data = PageData.For("sample");
            var ideas = PageTextOverlapTests.IdeasFor("sample");
            chrome.Show(PilotPage.Ideas);
            Prepare(chrome, shot);
            chrome.Render(data.Sessions, data.Flights, CardsOf(shot), data.Jobs, data.Fleet, data.Repos, new RectF32(0, 0, width, height), data.Machines, ideas);
            chrome.Render(data.Sessions, data.Flights, CardsOf(shot), data.Jobs, data.Fleet, data.Repos, new RectF32(0, 0, width, height), data.Machines, ideas);
            return chrome.PageBounds.ShouldNotBeNull().Value;
        }
        var neutral = PageOf(Shot.Neutral);
        PageOf(Shot.Hover).ShouldBe(neutral, "the hover-opened bar leaves the page where it was");
        PageOf(Shot.Over).ShouldBe(neutral, "so does the bar held open");
        (neutral.X + neutral.Width).ShouldBe(width - NotificationsHost.StripWidth, 0.5f);
    }

    /// <summary>
    /// PIL1232: the open and docked bar's header (pin toggle, open-in-page action) at a narrow window and in the night palette, written as
    /// <c>pil1232-bar-{PILOT_CAPTURE_PHASE}-{shot}-{palette}-{width}.png</c> only when PILOT_JOB_ARTIFACTS or PILOT_TEST_CAPTURE names a folder.
    /// </summary>
    [Theory]
    [InlineData(Shot.Over, false, 700, 900)]
    [InlineData(Shot.Docked, false, 700, 900)]
    [InlineData(Shot.Over, true, 700, 900)]
    [InlineData(Shot.Docked, true, 700, 900)]
    [InlineData(Shot.Over, true, 1920, 1080)]
    [InlineData(Shot.Docked, true, 1920, 1080)]
    public void TheBarHeaderAtANarrowWindowAndInTheNightPalette(Shot shot, bool night, int width, int height)
    {
        PageTime.Zone = TimeZoneInfo.Utc;
        var dir = Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS") is { Length: > 0 } a ? a
            : Environment.GetEnvironmentVariable("PILOT_TEST_CAPTURE") is { Length: > 0 } c ? Path.GetDirectoryName(c) : null;
        var phase = Environment.GetEnvironmentVariable("PILOT_CAPTURE_PHASE") is { Length: > 0 } p ? p : "after";
        var was = Palette.Current;
        try
        {
            using var renderer = new RgbaImageRenderer((uint)width, (uint)height);
            var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
            // The chrome sets the palette from its own Night switch at each render, so the switch is what picks the palette.
            chrome.Night.On = night;
            var data = PageData.For("sample");
            var ideas = PageTextOverlapTests.IdeasFor("sample");
            chrome.Show(PilotPage.Ideas);
            Prepare(chrome, shot);
            void Frame() => chrome.Render(data.Sessions, data.Flights, CardsOf(shot), data.Jobs, data.Fleet, data.Repos, new RectF32(0, 0, width, height), data.Machines, ideas);
            Frame();
            Frame();
            var regions = new List<ClickableRegion>();
            chrome.NotificationsLayer.CollectPaintedRegions(regions);
            regions.Select(r => r.Result).OfType<HitResult.ButtonHit>().Select(h => h.Action).ShouldContain("notifications:pin");
            regions.Select(r => r.Result).OfType<HitResult.ButtonHit>().Select(h => h.Action).ShouldContain("notifications:all");
            if (dir is not null)
            {
                Directory.CreateDirectory(dir);
                File.WriteAllBytes(Path.Combine(dir, $"pil1232-bar-{phase}-{shot.ToString().ToLowerInvariant()}-{(night ? "night" : "standard")}-{width}.png"),
                    PngWriter.Encode(renderer.Surface.Pixels, width, height));
            }
        }
        finally
        {
            Palette.Current = was;
        }
    }

    private sealed class BufferedViewport(CellBuffer buffer, int width, int height) : ITerminalViewport
    {
        public (int Column, int Row) Offset => (0, 0);
        public (int Width, int Height) Size => (width, height);
        public TermCell CellSize => new(10, 20);
        public ColorMode ColorMode => ColorMode.TrueColor;
        public void SetCaret(int column, int row, CaretStyle style) { }
        public void SetCursorPosition(int left, int top) => buffer.MoveTo(left, top);
        public void Write(string text) => buffer.Write(text);
        public void WriteLine(string? text = null) { }
        public void Flush() { }
        public Stream OutputStream => Stream.Null;
    }

    [Theory]
    [InlineData(Shot.Neutral)]
    [InlineData(Shot.New)]
    [InlineData(Shot.Ringing)]
    [InlineData(Shot.Over)]
    [InlineData(Shot.Hover)]
    [InlineData(Shot.Docked)]
    public void TheIdeasPageInEachBarStateInTheTerminal(Shot shot)
    {
        const int columns = 160, rows = 44;
        using var vessel = new RgbaImageRenderer(1, 1);
        var chrome = new PilotChrome<RgbaImage>(vessel, new SessionsView<RgbaImage>(vessel));
        chrome.Show(PilotPage.Ideas);
        Prepare(chrome, shot);
        var cards = CardsOf(shot);
        var open = chrome.Notifications.Open;
        var page = chrome.Ideas.Tree(PageTextOverlapTests.IdeasFor("sample"));
        var rail = TerminalRail.Tree(PilotPage.Ideas, GlyphMode.Emoji, null, null, Live.At, _ => { }, null, columns, null, chrome.Notifications.Bell);
        var arranged = TerminalFrame.Build(rail, page, open ? chrome.Cards.Tree(cards) : null, columns, rows, CellMeasureContext.PixelAuthored, null, (chrome.Notifications, PilotPage.Ideas));
        var buffer = new CellBuffer { ColorMode = ColorMode.TrueColor };
        buffer.Resize(columns, rows);
        CellLayout.Paint(new BufferedViewport(buffer, columns, rows), arranged);

        Enumerable.Range(0, rows).Select(r => CellLayout.HitTest(arranged, columns - 1, r)).Any(h => h is NotificationHit { Part: NotificationPart.Bell }).ShouldBeFalse("no bell at the right edge");
        if (!open)
        {
            Enumerable.Range(0, rows).Count(r => CellLayout.HitTest(arranged, columns - 1, r) is HitResult.ButtonHit { Action: NotificationsHost.HandleAction }).ShouldBeGreaterThan(0, "the strip (16 units wide, two cells in the terminal) is on the right edge");
        }
        var pageRect = arranged.First(a => a.Node == page).Bounds;
        var barColumns = (int)Math.Ceiling(CardsView<RgbaImage>.Width / 8f);
        (pageRect.X + pageRect.Width).ShouldBe(shot == Shot.Docked ? columns - barColumns : columns - TerminalFrame.StripColumns, "the page ends where the strip's column begins, or at the docked bar's");
        (pageRect.X + pageRect.Width).ShouldBe(TerminalFrame.PageColumnsWithBar(columns, shot == Shot.Docked) + pageRect.X, "the page is the columns less the strip's or the bar's");

        var frame = TerminalWireframeSweepTests.Record(arranged, columns, rows);
        TerminalWireframeSweepTests.Findings(TerminalWireframeSweepTests.Check(frame)).Where(f => f.Rule.Contains("Overlap", StringComparison.OrdinalIgnoreCase)).ShouldBeEmpty();

        var text = new StringBuilder();
        for (var y = 0; y < rows; y++)
        {
            text.AppendLine(string.Concat(Enumerable.Range(0, columns).Select(x => buffer.BackAt(x, y).Glyph)).TrimEnd());
        }
        File.WriteAllText(Path.Combine(ArtifactDir(), $"{Tag}-for-you-{shot.ToString().ToLowerInvariant()}-tui-{columns}x{rows}.txt"), text.ToString());
    }
}
