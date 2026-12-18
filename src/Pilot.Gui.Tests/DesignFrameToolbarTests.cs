using Console.Lib;
using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>PIL1171: each design frame has its own toolbar under it, inside its well; its size is the frame's own and Point at this ties the chat to that screen.</summary>
public sealed class DesignFrameToolbarTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 16, 9, 0, 0, TimeSpan.Zero);
    private static readonly string[] Labels = ["Desktop", "Laptop", "Tablet", "Phone", "Rotate", "Terminal", "Point at this"];

    private sealed class Rig : IDisposable
    {
        private readonly RgbaImageRenderer _renderer = new(1920, 1080);

        public Rig()
        {
            PageTime.Zone = TimeZoneInfo.Utc;
            Screen = PageData.DesignsFor("sample", Now);
            Chrome = new PilotChrome<RgbaImage>(_renderer, new SessionsView<RgbaImage>(_renderer)) { FontPath = SessionsCapture.FontPath };
            Chrome.Autopilot.OnToggle = _ => Task.FromResult<string?>(null);
            Chrome.Show(PilotPage.Designs);
            Router = new InputRouter(Chrome.Designs.Ui, new BackgroundTaskTracker(), () => { }) { Widgets = () => Chrome.Widgets };
            View.Open("DSN-1");
            Paint();
        }

        public InputRouter Router { get; }
        public DesignsScreen Screen { get; }
        public PilotChrome<RgbaImage> Chrome { get; }
        public DesignsView<RgbaImage> View => Chrome.Designs;

        public void Paint(float width = 1920f)
        {
            var data = PageData.For("sample");
            Chrome.Render(data.Sessions, data.Flights, data.Cards, data.Jobs, data.Fleet, data.Repos, data.PullRequests, new RectF32(0, 0, width, 1080), data.Machines, null, data.Spend, Screen);
        }

        public List<Layout.ArrangedNode<float>> Arranged(float width = 1920f) =>
            Layout.Engine.Arrange(View.Tree(Screen), new Rect<float>(0, 0, width, 1080), new PixelMeasureContext<RgbaImage>(_renderer, SessionsCapture.FontPath, 1f)).ToList();

        public ClickableRegion Region(string action)
        {
            var regions = new List<ClickableRegion>();
            View.CollectPaintedRegions(regions);
            return regions.First(x => x.Result is HitResult.ButtonHit b && b.Action == action || x.Result is HitResult.ListItemHit l && $"{l.ListId}:{l.Index}" == action);
        }

        public void Press(string action)
        {
            var r = Region(action);
            var (x, y) = (r.X + r.Width / 2f, r.Y + r.Height / 2f);
            Router.Handle(new InputEvent.MouseDown(x, y, MouseButton.Left, InputModifier.None, 1));
            Router.Handle(new InputEvent.MouseUp(x, y, MouseButton.Left));
            Paint();
        }

        // The segment's own fill, sampled just inside its top-left corner where no word is drawn.
        public RGBAColor32 FillOf(string action)
        {
            var r = Region(action);
            var px = _renderer.Surface.Pixels;
            var i = ((int)(r.Y + 2) * 1920 + (int)(r.X + 2)) * 4;
            return new RGBAColor32(px[i], px[i + 1], px[i + 2], 255);
        }

        public void Dispose() => _renderer.Dispose();
    }

    // The library's IconToggle and the segmented control carry their hit on more than one node (the whole control and its track); a control counts once, as its outermost node.
    private static List<Layout.ArrangedNode<float>> OneNodeEach(IEnumerable<Layout.ArrangedNode<float>> nodes) => nodes
        .GroupBy(a => a.Node.Hit is HitResult.ButtonHit { Action: { } act } ? act : $"{a.Bounds}")
        .Select(g => g.OrderByDescending(a => a.Bounds.Width * a.Bounds.Height).First())
        .ToList();

    [Fact]
    public void EveryFrameHasSevenButtonsInOneRowOfOneHeight()
    {
        using var rig = new Rig();
        var all = rig.Arranged();
        var own = new System.Text.RegularExpressions.Regex(@"^designs:frame-(size|rotate|terminal|point):0:0(:|$)");
        var buttons = OneNodeEach(all.Where(a => a.Node.Hit is HitResult.ButtonHit { Action: { } act } && own.IsMatch(act) || a.Node.Hit is HitResult.ListItemHit { ListId: "designs:frame-sizes:0:0" }));
        buttons.Count.ShouldBe(7);
        // One vertical middle (the segments are inset inside their control, so their tops differ from the buttons').
        buttons.Select(b => (int)Math.Round(b.Bounds.Y + b.Bounds.Height / 2f)).Distinct().Count().ShouldBe(1, "one row");
        // Rotate, Point at this and the size control's track share one height (28): the segments are inset inside the track, so the track is the smallest node holding all five.
        var rotate = buttons.Single(b => b.Node.Hit is HitResult.ButtonHit { Action: "designs:frame-rotate:0:0" });
        var point = buttons.Single(b => b.Node.Hit is HitResult.ButtonHit { Action: "designs:frame-point:0:0" });
        var segments = buttons.Where(b => b.Node.Hit is HitResult.ListItemHit).ToList();
        segments.Count.ShouldBe(5);
        var (left, right) = (segments.Min(b => b.Bounds.X), segments.Max(b => b.Bounds.X + b.Bounds.Width));
        var track = all.Where(a => a.Bounds.X <= left + 0.5f && a.Bounds.X + a.Bounds.Width >= right - 0.5f && a.Bounds.Height >= segments.Max(b => b.Bounds.Height) && a.Bounds.Width < right - left + 40f
                && a.Bounds.Y <= segments.Min(b => b.Bounds.Y) + 0.5f)
            .OrderBy(a => a.Bounds.Width * a.Bounds.Height).First();
        Math.Round(rotate.Bounds.Height).ShouldBe(28.0);
        Math.Round(point.Bounds.Height).ShouldBe(28.0);
        Math.Round(track.Bounds.Height).ShouldBe(28.0);
        var texts = SentenceRuns.Texts(all.Select(a => a.Node));
        foreach (var label in Labels)
        {
            texts.ShouldContain(label);
        }
    }

    [Fact]
    public void APressOnASizeSegmentChangesThatFramesSizeAndTheChosenSegmentFollowsTheState()
    {
        using var rig = new Rig();
        rig.Press("designs:frame-sizes:0:0:3");
        rig.View.FrameSizeName(0, 0).ShouldBe("Phone");
        rig.Press("designs:frame-sizes:0:0:4");
        rig.View.FrameSizeName(0, 0).ShouldBe("Terminal");

        // Set without a press: the chosen segment is the state's, drawn in a fill the others do not have.
        rig.View.PickFrameTarget(0, 0, "Tablet").ShouldBeTrue();
        rig.Paint();
        rig.FillOf("designs:frame-sizes:0:0:2").ShouldNotBe(rig.FillOf("designs:frame-sizes:0:0:3"));
        rig.FillOf("designs:frame-sizes:0:0:3").ShouldBe(rig.FillOf("designs:frame-sizes:0:0:1"));
    }

    [Fact]
    public void RightAndLeftStepTheSizeChoiceOnceTheControlHasBeenPressed()
    {
        using var rig = new Rig();
        rig.View.PickFrameTarget(0, 0, "Laptop").ShouldBeTrue();
        rig.Paint();
        // A press on the chosen segment changes nothing and puts the keyboard in the control.
        rig.Press("designs:frame-sizes:0:0:1");
        rig.View.FrameSizeName(0, 0).ShouldBe("Laptop");
        rig.Router.Handle(new InputEvent.KeyDown(InputKey.Right, InputModifier.None)).ShouldBeTrue();
        rig.View.FrameSizeName(0, 0).ShouldBe("Tablet");
        // The window repaints between key presses, which rebuilds the control from the new state.
        rig.Paint();
        rig.Router.Handle(new InputEvent.KeyDown(InputKey.Left, InputModifier.None)).ShouldBeTrue();
        rig.View.FrameSizeName(0, 0).ShouldBe("Laptop");
    }

    [Theory]
    [InlineData(InputKey.D1, "Desktop")]
    [InlineData(InputKey.D3, "Tablet")]
    [InlineData(InputKey.D2, "Laptop")]
    public void AltAndTheSegmentsDigitPicksTheFramesSize(InputKey key, string size)
    {
        using var rig = new Rig();
        rig.Router.Handle(new InputEvent.KeyDown(key, InputModifier.Alt)).ShouldBeTrue();
        rig.View.FrameSizeName(0, 0).ShouldBe(size);
    }

    [Fact]
    public void AtANarrowWellTheMarksStandAloneAndTheWordsAreTooltipsAndNothingIsCut()
    {
        // The view learns its width from a render, so it is painted at the width first: the toolbar breaks its rows for the width it last painted.
        foreach (var width in new[] { 700f, 360f })
        {
            using var rig = new Rig();
            rig.Paint(width);
            var all = rig.Arranged(width);
            var texts = SentenceRuns.Texts(all.Select(a => a.Node));
            // At 700 the well still holds the full form; at 360 it does not, and the marks stand alone: each size's mark is drawn and its word is the tooltip.
            if (width < 500f)
            {
                var sizeMarks = new[] { Layout.IconKind.Desktop, Layout.IconKind.Laptop, Layout.IconKind.Tablet, Layout.IconKind.Phone, Layout.IconKind.Terminal };
                var marks = all.Select(a => a.Node).OfType<Layout.Node.Leaf>().Select(l => l.Content).OfType<Layout.Content.Icon>().Select(i => i.Kind).ToHashSet();
                var tooltips = all.Select(a => a.Node.Tooltip).OfType<string>().ToList();
                foreach (var (label, kind) in new[] { "Desktop", "Laptop", "Tablet", "Phone", "Terminal" }.Zip(sizeMarks))
                {
                    marks.ShouldContain(kind, $"the {label} mark is drawn at {width}");
                    tooltips.ShouldContain(t => t.StartsWith(label, StringComparison.Ordinal), $"{label} is a tooltip at {width}");
                    texts.ShouldNotContain(label, $"{label} is a tooltip, not a word, at {width}");
                }
            }
            var own = new System.Text.RegularExpressions.Regex(@"^designs:frame-(rotate|point):0:0$");
            var controls = OneNodeEach(all.Where(a => a.Node.Hit is HitResult.ButtonHit { Action: { } act } && own.IsMatch(act) || a.Node.Hit is HitResult.ListItemHit { ListId: "designs:frame-sizes:0:0" }));
            controls.Count.ShouldBe(7);
            controls.ShouldAllBe(b => b.Bounds.X >= 0f && b.Bounds.X + b.Bounds.Width <= width + 0.5f, $"inside the window at {width}");
            // One height for the two buttons and one vertical middle per row (a segment is inset inside its control, so it is a little less tall than a button).
            var buttons = controls.Where(b => b.Node.Hit is HitResult.ButtonHit).ToList();
            buttons.Select(b => (int)Math.Round(b.Bounds.Height)).Distinct().Count().ShouldBe(1, $"one button height at {width}");
            // Rows: a control joins the row whose first control's middle is within half a button of its own, so controls of one row with different tops still meet.
            List<List<Layout.ArrangedNode<float>>> rows = [];
            foreach (var c in controls.OrderBy(b => b.Bounds.Y + b.Bounds.Height / 2f))
            {
                var middle = c.Bounds.Y + c.Bounds.Height / 2f;
                var row = rows.FirstOrDefault(r => Math.Abs(r[0].Bounds.Y + r[0].Bounds.Height / 2f - middle) < 14f);
                if (row is null) rows.Add(row = []);
                row.Add(c);
            }
            foreach (var row in rows)
            {
                var middles = row.Select(b => b.Bounds.Y + b.Bounds.Height / 2f).ToList();
                (middles.Max() - middles.Min()).ShouldBeLessThanOrEqualTo(1f, $"one middle per row at {width}");
            }
        }
    }

    [Fact]
    public void EachControlCarriesItsMarkAtFullWidth()
    {
        using var rig = new Rig();
        var all = rig.Arranged();
        static HashSet<Layout.IconKind> MarksIn(List<Layout.ArrangedNode<float>> nodes, Layout.ArrangedNode<float> control) => nodes
            .Where(a => a.Bounds.X >= control.Bounds.X - 0.5f && a.Bounds.Y >= control.Bounds.Y - 0.5f && a.Bounds.X + a.Bounds.Width <= control.Bounds.X + control.Bounds.Width + 0.5f
                && a.Bounds.Y + a.Bounds.Height <= control.Bounds.Y + control.Bounds.Height + 0.5f)
            .Select(a => a.Node).OfType<Layout.Node.Leaf>().Select(l => l.Content).OfType<Layout.Content.Icon>().Select(i => i.Kind).ToHashSet();
        Layout.IconKind[] sizeKinds = [Layout.IconKind.Desktop, Layout.IconKind.Laptop, Layout.IconKind.Tablet, Layout.IconKind.Phone, Layout.IconKind.Terminal];
        for (var i = 0; i < sizeKinds.Length; i++)
        {
            var segment = all.Where(a => a.Node.Hit is HitResult.ListItemHit { ListId: "designs:frame-sizes:0:0" } h && h.Index == i).OrderBy(a => a.Bounds.Width * a.Bounds.Height).First();
            MarksIn(all, segment).ShouldContain(sizeKinds[i], $"segment {i} carries its own mark");
        }
        var rotate = all.Where(a => a.Node.Hit is HitResult.ButtonHit { Action: "designs:frame-rotate:0:0" }).OrderByDescending(a => a.Bounds.Width * a.Bounds.Height).First();
        MarksIn(all, rotate).ShouldContain(Layout.IconKind.Rotate);
        var point = all.Where(a => a.Node.Hit is HitResult.ButtonHit { Action: "designs:frame-point:0:0" }).OrderByDescending(a => a.Bounds.Width * a.Bounds.Height).First();
        MarksIn(all, point).ShouldContain(Layout.IconKind.Pointer);
    }

    // SharpAstro/DIR.Lib#428 (released in 12.6): a segment's mark and word sit on the middle of its height, not 4 to 5 px above it.
    [Fact]
    public void EachControlsMarkAndWordSitOnTheMiddleOfItsHeight()
    {
        using var rig = new Rig();
        var all = rig.Arranged();
        static float Middle(Layout.ArrangedNode<float> a) => a.Bounds.Y + a.Bounds.Height / 2f;
        static IEnumerable<Layout.ArrangedNode<float>> Inside(List<Layout.ArrangedNode<float>> nodes, Layout.ArrangedNode<float> control) => nodes
            .Where(a => a.Bounds.X >= control.Bounds.X - 0.5f && a.Bounds.Y >= control.Bounds.Y - 0.5f && a.Bounds.X + a.Bounds.Width <= control.Bounds.X + control.Bounds.Width + 0.5f
                && a.Bounds.Y + a.Bounds.Height <= control.Bounds.Y + control.Bounds.Height + 0.5f);
        var controls = new List<(string Name, Layout.ArrangedNode<float> Node)>();
        for (var i = 0; i < 5; i++)
        {
            controls.Add(($"size {i}", all.Where(a => a.Node.Hit is HitResult.ListItemHit { ListId: "designs:frame-sizes:0:0" } h && h.Index == i).OrderBy(a => a.Bounds.Width * a.Bounds.Height).First()));
        }
        controls.Add(("rotate", all.Where(a => a.Node.Hit is HitResult.ButtonHit { Action: "designs:frame-rotate:0:0" }).OrderByDescending(a => a.Bounds.Width * a.Bounds.Height).First()));
        controls.Add(("point", all.Where(a => a.Node.Hit is HitResult.ButtonHit { Action: "designs:frame-point:0:0" }).OrderByDescending(a => a.Bounds.Width * a.Bounds.Height).First()));
        foreach (var (name, control) in controls)
        {
            var leaves = Inside(all, control).Where(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Icon or Layout.Content.Text }).ToList();
            leaves.Count.ShouldBeGreaterThanOrEqualTo(2, $"{name} draws a mark and a word");
            foreach (var leaf in leaves)
            {
                Math.Abs(Middle(leaf) - Middle(control)).ShouldBeLessThanOrEqualTo(1.5f, $"{name}: {leaf.Node} sits on the control's middle");
            }
        }
    }

    // A terminal page of one cell with the given frames, arranged at columns x rows in the cell context.
    private static (PilotChrome<RgbaImage> Chrome, List<Layout.ArrangedNode<int>> Arranged, IDisposable Vessel) TerminalPage(int columns, int rows, int frames)
    {
        PageTime.Zone = TimeZoneInfo.Utc;
        var sample = PageData.DesignsFor("sample", Now);
        var cell = new DesignCell("Home", "Shows the home screen as a terminal.", [.. Enumerable.Range(0, frames).Select(i => new DesignFrame("home", "60x14"))], "");
        var screen = sample with { Open = sample.Open.ShouldNotBeNull() with { Doc = sample.Open.Doc.ShouldNotBeNull() with { Cells = [cell] } } };
        var vessel = new RgbaImageRenderer(1, 1);
        var chrome = new PilotChrome<RgbaImage>(vessel, new SessionsView<RgbaImage>(vessel)) { FontPath = SessionsCapture.FontPath };
        chrome.WithoutScrollBars();
        chrome.Show(PilotPage.Designs);
        chrome.Designs.Terminal = (columns, rows);
        chrome.Designs.Open("DSN-1");
        var rail = TerminalRail.Tree(PilotPage.Designs, GlyphMode.Emoji, null, null, Now, _ => { }, null, columns);
        return (chrome, TerminalFrame.Build(rail, chrome.Designs.Tree(screen), null, columns, rows, CellMeasureContext.PixelAuthored).ToList(), vessel);
    }

    // Each frame's controls as one rectangle per control: the size segments' union, Rotate and Point at this.
    private static List<(string Name, Rect<int> Bounds)> TerminalControls(List<Layout.ArrangedNode<int>> arranged, int frames)
    {
        List<(string, Rect<int>)> found = [];
        for (var f = 0; f < frames; f++)
        {
            var segments = arranged.Where(a => a.Node.Hit is HitResult.ListItemHit { ListId: { } id } && id == $"designs:frame-sizes:0:{f}").Select(a => a.Bounds).ToList();
            segments.Count.ShouldBeGreaterThanOrEqualTo(5, $"frame {f} has its five segments");
            var (x0, y0) = (segments.Min(b => b.X), segments.Min(b => b.Y));
            found.Add(($"sizes {f}", new Rect<int>(x0, y0, segments.Max(b => b.X + b.Width) - x0, segments.Max(b => b.Y + b.Height) - y0)));
            foreach (var kind in new[] { "rotate", "point" })
            {
                var control = arranged.Where(a => a.Node.Hit is HitResult.ButtonHit { Action: { } act } && act == $"designs:frame-{kind}:0:{f}").OrderByDescending(a => a.Bounds.Width * a.Bounds.Height).First();
                found.Add(($"{kind} {f}", control.Bounds));
            }
        }
        return found;
    }

    [Fact]
    public void InPilotTuiTheToolbarIsTheLibrarysCellFormOnWholeRowsAndAPressChangesThatFramesSize()
    {
        const int columns = 160, rows = 44;
        var (chrome, arranged, vessel) = TerminalPage(columns, rows, 1);
        using var _ = vessel;
        var texts = SentenceRuns.Texts(arranged.Select(a => a.Node));
        foreach (var label in new[] { "Desktop", "Laptop", "Tablet", "Phone", "Terminal", "Rotate", "Point at this" })
        {
            texts.ShouldContain(label);
        }
        var sizes = arranged.Where(a => a.Node.Hit is HitResult.ListItemHit { ListId: "designs:frame-sizes:0:0" }).ToList();
        sizes.Count.ShouldBeGreaterThanOrEqualTo(5);
        sizes.ShouldAllBe(a => a.Bounds.X >= 0 && a.Bounds.X + a.Bounds.Width <= columns && a.Bounds.Height >= 1, "whole rows inside the terminal");
        // A press on Phone (the fourth segment) runs the segment's own click and changes that frame's size.
        var phone = sizes.Where(a => a.Node.Hit is HitResult.ListItemHit { Index: 3 }).OrderByDescending(a => a.Node.OnClick is not null).First();
        phone.Node.OnClick.ShouldNotBeNull().Invoke(InputModifier.None);
        chrome.Designs.FrameSizeName(0, 0).ShouldBe("Phone");
    }

    [Theory]
    [InlineData(160, 2)]
    [InlineData(160, 3)]
    [InlineData(80, 1)]
    public void InPilotTuiNoControlOverlapsAnotherOrLeavesTheWindow(int columns, int frames)
    {
        var (_, arranged, vessel) = TerminalPage(columns, 44, frames);
        using var _ = vessel;
        var controls = TerminalControls(arranged, frames);
        foreach (var (name, b) in controls)
        {
            b.X.ShouldBeGreaterThanOrEqualTo(0, name);
            (b.X + b.Width).ShouldBeLessThanOrEqualTo(columns, $"{name} ends inside the window");
            b.Height.ShouldBeGreaterThanOrEqualTo(1, name);
        }
        for (var i = 0; i < controls.Count; i++)
        {
            for (var j = i + 1; j < controls.Count; j++)
            {
                var (a, b) = (controls[i].Bounds, controls[j].Bounds);
                var overlap = a.X < b.X + b.Width && b.X < a.X + a.Width && a.Y < b.Y + b.Height && b.Y < a.Y + a.Height;
                overlap.ShouldBeFalse($"{controls[i].Name} {a} overlaps {controls[j].Name} {b} at {columns} columns, {frames} frames");
            }
        }
    }

    [Fact]
    public void PhoneChangesOnlyThatFrameAndRotateSwapsItsSides()
    {
        using var rig = new Rig();
        var others = Enumerable.Range(0, 3).Select(f => (Name: rig.View.FrameSizeName(1, f), Surface: rig.View.FrameSurfaceOf(1, f))).ToList();
        rig.View.PickFrameTarget(0, 0, "Tablet").ShouldBeTrue();
        rig.View.FrameSizeName(0, 0).ShouldBe("Tablet");
        // Only that frame changed: the frames of the other cells keep their size.
        Enumerable.Range(0, 3).Select(f => (Name: rig.View.FrameSizeName(1, f), Surface: rig.View.FrameSurfaceOf(1, f))).ToList().ShouldBe(others);
        var portrait = rig.View.FrameSurfaceOf(0, 0).ShouldNotBeNull();
        rig.View.RotateFrame(0, 0).ShouldBeTrue();
        var landscape = rig.View.FrameSurfaceOf(0, 0).ShouldNotBeNull();
        landscape.Width.ShouldBe(portrait.Height);
        landscape.Height.ShouldBe(portrait.Width);
    }

    [Fact]
    public void TerminalShowsACellGridAndPointAtThisTiesTheChatToTheScreen()
    {
        using var rig = new Rig();
        rig.View.PickFrameTerminal(0, 0).ShouldBeTrue();
        var cells = rig.View.FrameCellsOf(0, 0);
        cells.ShouldNotBeNull();
        cells.Value.Columns.ShouldBeGreaterThan(0);

        rig.View.Chat.ScreenTitle.ShouldBeNull();
        rig.View.Point(true, 0, 0);
        rig.View.Pointing.ShouldBeTrue();
        rig.View.Chat.ScreenTitle.ShouldNotBeNull();
        rig.View.Point(true, 0, 0);
        rig.View.Point(false, 0, 0);
        rig.View.Chat.ScreenTitle.ShouldBeNull();
    }

    [Fact]
    public void FrameSizeSurvivesAReopenThroughTheSettings()
    {
        using var rig = new Rig();
        rig.View.PickFrameTarget(0, 0, "Tablet").ShouldBeTrue();
        rig.View.RotateFrame(0, 0).ShouldBeTrue();
        var saved = rig.View.SnapshotFrameSizes();
        saved.ShouldContainKey("DSN-1");

        using var again = new Rig();
        again.View.RestoreFrameSizes(saved);
        again.View.Open("DSN-1");
        again.Paint();
        again.View.FrameSizeName(0, 0).ShouldBe("Tablet");
        again.View.FrameSurfaceOf(0, 0).ShouldNotBeNull().Width.ShouldBe(rig.View.FrameSurfaceOf(0, 0).ShouldNotBeNull().Width);
    }

    [Fact]
    public void AMessageAboutAScreenKeepsItsAboutChipInTheHistory()
    {
        var sent = ChatView<RgbaImage>.AboutScreen("Disk alert", "make it red");
        sent.ShouldBe("About \"Disk alert\": make it red");
        ChatView<RgbaImage>.TryParseScreen(sent, out var title, out var words).ShouldBeTrue();
        title.ShouldBe("Disk alert");
        words.ShouldBe("make it red");
        ChatView<RgbaImage>.TryParseScreen("plain", out _, out _).ShouldBeFalse();
    }
}
