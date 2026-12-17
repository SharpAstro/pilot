using System.Collections.Immutable;
using Console.Lib;
using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// The header's In play | Everything and All nodes | node bars (PIL1713): each is one joined accent bar drawn by DIR.Lib's
/// Segmented / SegmentedMany, a button tall, on the bar row's middle, readable chosen or not, and pressed as the separate pills were.
/// </summary>
public sealed class HeaderBarTests
{
    private const float Width = 1280f;

    private static readonly NodeMark Se1 = new("a", "a", "SE1", true);
    private static readonly NodeMark De1 = new("b", "b", "DE1", false);
    private static readonly NodeMark Le1 = new("c", "c", "LE1", false);
    private static readonly DateTimeOffset WentQuiet = new(2026, 12, 6, 9, 41, 0, TimeSpan.Zero);

    private sealed class BarWidget(Renderer<RgbaImage> renderer) : PixelWidgetBase<RgbaImage>(renderer)
    {
        public RgbaImage Surface => ((RgbaImageRenderer)Renderer).Surface;
        public Layout.Node Tree { get; set; } = Layout.Builder.Box(0, 0);

        public void Paint(float width, float height)
        {
            BeginFrame();
            RenderLayout(Tree, new RectF32(0, 0, width, height), FontPath, DesignScale.One);
        }
    }

    private static NodeFilter Nodes(params NodeMark[] marks) => new() { Choices = marks };

    private static TopBarParts Parts(NodeFilter nodes, PlayFilter play, NightSwitch? night = null) => new(nodes, play, null, null, night);

    private static ImmutableArray<Layout.ArrangedNode<float>> Arrange(RgbaImageRenderer renderer, Layout.Node tree) =>
        Layout.Engine.Arrange(tree, new Rect<float>(0, 0, Width, 800), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f));

    private static Rect<float> Segment(ImmutableArray<Layout.ArrangedNode<float>> arranged, string action)
    {
        var found = arranged.Where(a => HeaderBar.Is(a.Node, action)).ToList();
        found.Count.ShouldBe(1, action);
        return found[0].Bounds;
    }

    private static ImmutableArray<Layout.ArrangedNode<float>> Header(RgbaImageRenderer renderer, NodeFilter nodes, PlayFilter play, NightSwitch? night = null) =>
        Arrange(renderer, TopBar.Build(new PageHeader("Flights") { Planned = new PlannedSegment() }, Parts(nodes, play, night)));

    private static (float Y, float Mid) Row(Rect<float> r) => (r.Y, r.Y + r.Height / 2f);

    [Fact]
    public void EachRowIsOneBarOfSegmentsOnOneLineAndAButtonTallSharingTheTitlesMiddle()
    {
        using var renderer = new RgbaImageRenderer((int)Width, 200);
        var nodes = Nodes(Se1, De1, Le1);
        var play = new PlayFilter();
        var arranged = Header(renderer, nodes, play);

        var title = arranged.Single(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text { Value: "Flights" } }).Bounds;
        foreach (var actions in new[] { new[] { "nodes:all", "nodes:a", "nodes:b", "nodes:c" }, new[] { "play:in-play", "play:planned", "play:everything" } })
        {
            var segments = actions.Select(a => Segment(arranged, a)).ToList();
            segments.Select(s => (s.Y, s.Height)).Distinct().Count().ShouldBe(1, "the segments of one bar share one line and height");
            for (var i = 1; i < segments.Count; i++)
            {
                (segments[i].X - (segments[i - 1].X + segments[i - 1].Width)).ShouldBeLessThanOrEqualTo(6f, "joined, not separate pills");
            }
            // One bar: the segments stand inside a container ButtonHeight tall.
            var bar = arranged.Where(a => a.Node is not Layout.Node.Leaf && segments.All(s => a.Bounds.X <= s.X + 0.5f && a.Bounds.X + a.Bounds.Width >= s.X + s.Width - 0.5f
                && a.Bounds.Y <= s.Y + 0.5f && a.Bounds.Y + a.Bounds.Height >= s.Y + s.Height - 0.5f && a.Bounds.Height < 60f && a.Bounds.Width < 900f))
                .OrderBy(a => a.Bounds.Width * a.Bounds.Height).First().Bounds;
            bar.Height.ShouldBe(AboutCard.HeaderButton, 0.6f, "ButtonHeight tall");
            Row(bar).Mid.ShouldBe(Row(title).Mid, 6f, "on the bar row's middle with the title");
        }
    }

    [Fact]
    public void ASegmentKeepsItsWidthWhetherChosenOrNot()
    {
        using var renderer = new RgbaImageRenderer((int)Width, 200);
        var nodes = Nodes(Se1, De1);
        var play = new PlayFilter();
        var before = Header(renderer, nodes, play);
        var allBefore = Segment(before, "nodes:all").Width;
        var deBefore = Segment(before, "nodes:b").Width;
        var inPlayBefore = Segment(before, "play:in-play").Width;
        var everythingBefore = Segment(before, "play:everything").Width;
        var plannedBefore = Segment(before, "play:planned").Width;

        nodes.Pick("b", InputModifier.None);
        play.ShowEverything();
        var after = Header(renderer, nodes, play);
        Segment(after, "nodes:all").Width.ShouldBe(allBefore, 0.6f);
        Segment(after, "nodes:b").Width.ShouldBe(deBefore, 0.6f);
        Segment(after, "play:in-play").Width.ShouldBe(inPlayBefore, 0.6f);
        Segment(after, "play:everything").Width.ShouldBe(everythingBefore, 0.6f);
        Segment(after, "play:planned").Width.ShouldBe(plannedBefore, 0.6f);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheChosenSegmentsInkReadsOnItsFillAtFourAndAHalfToOne(bool night)
    {
        var palette = night ? Palette.Night : Palette.Standard;
        var theme = UiThemes.For(palette);
        var style = theme.Controls.SegmentedAccentOrDerived;
        Contrast.Ratio(style.ChosenInk, style.ChosenFill).ShouldBeGreaterThanOrEqualTo(4.5);
        Contrast.Ratio(style.TintInk, style.TintFill).ShouldBeGreaterThanOrEqualTo(4.5);

        // And what is drawn: the chosen segment really paints that fill with a pixel of that ink in it, the unchosen one its tint and ink.
        using var renderer = new RgbaImageRenderer(900u, 80u);
        var widget = new BarWidget(renderer) { FontPath = SessionsCapture.FontPath };
        var bar = Nodes(Se1, De1).Pills(night ? Palette.Night : null).Single();
        widget.Tree = bar.Pad(8f, 8f);
        widget.Surface.Clear(palette.HeaderBg);
        widget.Paint(900f, 80f);
        var arranged = Layout.Engine.Arrange(widget.Tree, new Rect<float>(0, 0, 900, 80), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f));
        bool Seen(string action, RGBAColor32 color)
        {
            var r = arranged.Single(a => HeaderBar.Is(a.Node, action)).Bounds;
            var pixels = renderer.Surface.Pixels;
            for (var y = (int)r.Y; y < (int)(r.Y + r.Height); y++)
            {
                for (var x = (int)r.X; x < (int)(r.X + r.Width); x++)
                {
                    var i = (y * 900 + x) * 4;
                    if (pixels[i] == color.Red && pixels[i + 1] == color.Green && pixels[i + 2] == color.Blue)
                    {
                        return true;
                    }
                }
            }
            return false;
        }
        Seen("nodes:all", style.ChosenFill).ShouldBeTrue("the chosen fill is drawn");
        Seen("nodes:all", style.ChosenInk).ShouldBeTrue("and its ink");
        Seen("nodes:a", style.TintFill).ShouldBeTrue("an unchosen segment's tint is drawn");
        Seen("nodes:a", style.TintInk).ShouldBeTrue("and its ink");
    }

    [Fact]
    public void ClickShiftClickAndAllNodesPickAsTheSeparatePillsDid()
    {
        using var renderer = new RgbaImageRenderer((int)Width, 200);
        var nodes = Nodes(Se1, De1, Le1);
        var play = new PlayFilter();

        void Press(string action, InputModifier modifiers = InputModifier.None)
        {
            // The press the bar was built with, as the router calls it on a click (the bar's layout is the same on either surface).
            var arranged = Header(renderer, nodes, play);
            arranged.First(a => HeaderBar.Is(a.Node, action)).Node.OnClick?.Invoke(modifiers);
        }

        nodes.All.ShouldBeTrue();
        Press("nodes:b");
        nodes.Line().ShouldBe("All nodes SE1 [DE1] LE1");
        Press("nodes:c", InputModifier.Shift);
        nodes.Line().ShouldBe("All nodes SE1 [DE1] [LE1]");
        Press("nodes:b", InputModifier.Shift);
        nodes.Line().ShouldBe("All nodes SE1 DE1 [LE1]");
        Press("nodes:all");
        nodes.Line().ShouldBe("[All nodes] SE1 DE1 LE1");

        Press("play:everything");
        play.InPlay.ShouldBeFalse();
        Press("play:in-play");
        play.InPlay.ShouldBeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheBarsSegmentsStayOffTheArrowWalkSoAPagesListKeepsItsKeys(bool withBars)
    {
        // A segment with a hit of its own is not a list item, so no row belongs to the bar's list. A declared list on the bar would
        // still count: with two lists on the frame and nothing focused or pressed, DeclaredList.Active picks none, and the page's
        // rows stop taking Up/Down. DIR.Lib 11.128's Segmented declared that list, and the case with the bars was red; 11.129
        // (DIR.Lib#389) declares none when every segment has its own hit. The case without the bars shows the page's list alone
        // takes the keys, so the rig is sound.
        var nodes = Nodes(Se1, De1, Le1);
        var play = new PlayFilter();
        const string listId = "page";
        var cursor = new ListCursor();
        var rows = Enumerable.Range(0, 3)
            .Select(i => Layout.Builder.Text($"row {i}", 12f).Pad(4f, 4f).Clickable(new HitResult.ListItemHit(listId, i), _ => cursor.MoveTo(i)))
            .ToArray();
        Layout.Node[] items = withBars ? [.. nodes.Pills(), .. play.Pills(null, new PlannedSegment()), Layout.Builder.VStack(rows).ListOf(cursor, listId)] : [Layout.Builder.VStack(rows).ListOf(cursor, listId)];
        using var renderer = new RgbaImageRenderer(900u, 240u);
        var widget = new BarWidget(renderer) { FontPath = SessionsCapture.FontPath };
        var router = new InputRouter(widget.Ui, new BackgroundTaskTracker(), static () => { }) { Widgets = () => [widget] };
        widget.Tree = Layout.Builder.VStack(items).Pad(8f, 8f);

        void Paint()
        {
            widget.Paint(900f, 240f);
            router.AfterPaint();
        }

        Paint();
        var first = cursor.Index;
        router.Handle(new InputEvent.KeyDown(InputKey.Down)).ShouldBeTrue($"the page's list takes Down (bars: {withBars})");
        Paint();
        router.Handle(new InputEvent.KeyDown(InputKey.Down)).ShouldBeTrue($"the page's list takes a second Down (bars: {withBars})");
        Paint();
        cursor.Index.ShouldBe(first + 2, $"Down, Down (bars: {withBars})");
        router.Handle(new InputEvent.KeyDown(InputKey.Up)).ShouldBeTrue($"the page's list takes Up (bars: {withBars})");
        Paint();
        cursor.Index.ShouldBe(first + 1, $"Up (bars: {withBars})");
        nodes.Picked.Count.ShouldBe(0, "no arrow picks a node");
        play.InPlay.ShouldBeTrue("no arrow switches In play");
    }

    [Fact]
    public void TheActionsStillNameTheSegmentsAndADownNodeKeepsItsLastHeardWording()
    {
        var nodes = Nodes(Se1, De1);
        nodes.Down = new Dictionary<string, DateTimeOffset?> { ["b"] = WentQuiet };
        using var renderer = new RgbaImageRenderer((int)Width, 200);
        var arranged = Header(renderer, nodes, new PlayFilter());
        foreach (var action in new[] { "nodes:all", "nodes:a", "nodes:b", "play:in-play", "play:planned", "play:everything" })
        {
            Segment(arranged, action);
        }
        var stamp = WentQuiet.ToLocalTime().ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        arranged.Any(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text t } && t.Value == $"DE1 · last heard {stamp}").ShouldBeTrue();
        arranged.Any(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text t } && t.Value == "SE1 (this)").ShouldBeTrue();
    }

    [Theory]
    [InlineData(360f, true)]
    [InlineData(500f, true)]
    [InlineData(900f, false)]
    public void ANodeBarWiderThanThePageWrapsOntoRowsOfJoinedSegmentsInsideIt(float width, bool wraps)
    {
        // Thirteen segments are wider than a 360 or 500 unit page: before the bar wrapped (DIR.Lib#389), LE4 to LE11 ran past the
        // page (PageTextOverlapTests' many-nodes sweep). Wrapped, every segment keeps its word and its own hit, stands inside the
        // page, and the segments on one row stay joined. A 900 unit page holds the whole bar, so it stays one row there.
        var marks = new[] { Se1, De1, Le1 }.Concat(Enumerable.Range(2, 10).Select(i => new NodeMark($"le{i}", $"le{i}", $"LE{i}", false))).ToArray();
        var nodes = Nodes(marks);
        using var renderer = new RgbaImageRenderer((uint)width, 400u);
        var arranged = Layout.Engine.Arrange(TopBar.Build(new PageHeader("Flights") { Planned = new PlannedSegment() }, Parts(nodes, new PlayFilter())),
            new Rect<float>(0, 0, width, 400), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f));

        var segments = arranged.Where(a => HeaderBar.IsNodeSegment(a.Node)).Select(a => (Action: ((HitResult.ButtonHit)a.Node.Hit.ShouldNotBeNull()).Action, a.Bounds)).ToList();
        segments.Select(s => s.Action).ShouldBe(["nodes:all", .. marks.Select(m => $"nodes:{m.Key}")], "every segment once, with its own hit");
        foreach (var (action, bounds) in segments)
        {
            bounds.X.ShouldBeGreaterThanOrEqualTo(-0.5f, action);
            (bounds.X + bounds.Width).ShouldBeLessThanOrEqualTo(width + 0.5f, $"{action} stands inside the {width} unit page");
        }
        var rows = segments.GroupBy(s => MathF.Round(s.Bounds.Y)).ToList();
        if (wraps)
        {
            rows.Count.ShouldBeGreaterThan(1, $"the bar is wider than the {width} unit page, so it wraps onto rows");
        }
        else
        {
            rows.Count.ShouldBe(1, $"the whole bar fits the {width} unit page, so it stays one row");
        }
        foreach (var row in rows)
        {
            var line = row.OrderBy(s => s.Bounds.X).ToList();
            for (var i = 1; i < line.Count; i++)
            {
                (line[i].Bounds.X - (line[i - 1].Bounds.X + line[i - 1].Bounds.Width)).ShouldBeLessThanOrEqualTo(6f, "joined on its row, not separate pills");
            }
        }
        foreach (var label in new[] { "All nodes", "SE1 (this)", "DE1", "LE11" })
        {
            var word = arranged.Single(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text t } && t.Value == label).Bounds;
            segments.Any(s => word.X >= s.Bounds.X - 0.5f && word.X + word.Width <= s.Bounds.X + s.Bounds.Width + 0.5f
                && word.Y >= s.Bounds.Y - 0.5f && word.Y + word.Height <= s.Bounds.Y + s.Bounds.Height + 0.5f).ShouldBeTrue($"'{label}' is drawn inside its segment");
        }
    }

    [Fact]
    public void OneNodeShowsNoNodeBar()
    {
        Nodes(Se1).Pills().ShouldBeEmpty();
    }
}
