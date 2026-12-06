using System.Collections.Immutable;
using System.Globalization;
using DIR.Lib;
using Pilot.Contracts;
using Shouldly;
using Xunit;
using Layout = DIR.Lib.Layout;

namespace Pilot.Gui.Tests;

/// <summary>
/// The fleet chat's node picker (PIL1728): the header's one joined accent bar (NodeFilter.Bar, DIR.Lib Segmented in SegmentedLook.Accent)
/// with a single node chosen, a button tall on the middle of the chat header's buttons, each segment keeping its <c>chat:node:&lt;key&gt;</c> hit.
/// CPU-rendered from fakes; nothing waits on a clock.
/// </summary>
public sealed class ChatNodeBarTests
{
    private const float Width = 1280f;

    private static readonly NodeMark Own = new("here", "/sock", "DE1", Here: true);
    private static readonly NodeMark Other = new("se1", "http://se1", "SE1", Here: false);
    private static readonly NodeMark Third = new("le1", "http://le1", "LE1", Here: false);
    private static readonly DateTimeOffset WentQuiet = new(2026, 12, 6, 9, 41, 0, TimeSpan.Zero);

    private static ChatView<RgbaImage> Chat(RgbaImageRenderer renderer, NodeFilter nodes, bool night = false)
    {
        var chat = new ChatView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath };
        chat.Load = (_, _) => Task.FromResult(new ChatPage { Entries = [], Total = 0 });
        chat.OnSend = _ => Task.FromResult<string?>(null);
        chat.OnRestart = () => Task.FromResult<string?>(null);
        chat.LoadOn = (_, _, _) => Task.FromResult(new ChatPage { Entries = [], Total = 0 });
        chat.Night = new NightSwitch { On = night };
        chat.Nodes = nodes;
        return chat;
    }

    private static ImmutableArray<Layout.ArrangedNode<float>> Arrange(RgbaImageRenderer renderer, ChatView<RgbaImage> chat) =>
        Layout.Engine.Arrange(chat.Tree(), new Rect<float>(0, 0, Width, 300), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f));

    private static Rect<float> Segment(ImmutableArray<Layout.ArrangedNode<float>> arranged, string key)
    {
        var found = arranged.Where(a => HeaderBar.Is(a.Node, $"chat:node:{key}")).ToList();
        found.Count.ShouldBe(1, key);
        return found[0].Bounds;
    }

    private static bool Has(ImmutableArray<Layout.ArrangedNode<float>> arranged, string text) =>
        arranged.Any(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text t } && t.Value == text);

    private static Rect<float> BarOf(ImmutableArray<Layout.ArrangedNode<float>> arranged, IEnumerable<Rect<float>> segments)
    {
        var list = segments.ToList();
        return arranged.Where(a => a.Node is not Layout.Node.Leaf && list.All(s => a.Bounds.X <= s.X + 0.5f && a.Bounds.X + a.Bounds.Width >= s.X + s.Width - 0.5f
                && a.Bounds.Y <= s.Y + 0.5f && a.Bounds.Y + a.Bounds.Height >= s.Y + s.Height - 0.5f && a.Bounds.Height < 60f && a.Bounds.Width < 900f))
            .OrderBy(a => a.Bounds.Width * a.Bounds.Height).First().Bounds;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheChatBarIsTheSharedAccentSegmentedBarWithTheCurrentNodeChosen(bool night)
    {
        using var renderer = new RgbaImageRenderer((uint)Width, 300u);
        var nodes = new NodeFilter { Choices = [Own, Other, Third] };
        var chat = Chat(renderer, nodes, night);
        var palette = night ? Palette.Night : Palette.Standard;
        var style = UiThemes.For(palette).Controls.SegmentedAccentOrDerived;

        var arranged = Arrange(renderer, chat);
        var segments = new[] { "here", "se1", "le1" }.Select(k => Segment(arranged, k)).ToList();
        for (var i = 1; i < segments.Count; i++)
        {
            (segments[i].X - (segments[i - 1].X + segments[i - 1].Width)).ShouldBeLessThanOrEqualTo(6f, "joined, not separate pills");
        }

        // What is drawn: the chosen segment (this node's) paints the accent fill, an unchosen one its tint.
        Palette.Use(chat.Night);
        renderer.Surface.Clear(palette.HeaderBg);
        chat.Render(new RectF32(0, 0, Width, 300));
        bool Seen(Rect<float> r, RGBAColor32 color)
        {
            var pixels = renderer.Surface.Pixels;
            for (var y = (int)r.Y; y < (int)(r.Y + r.Height); y++)
            {
                for (var x = (int)r.X; x < (int)(r.X + r.Width); x++)
                {
                    var i = (y * (int)Width + x) * 4;
                    if (pixels[i] == color.Red && pixels[i + 1] == color.Green && pixels[i + 2] == color.Blue)
                    {
                        return true;
                    }
                }
            }
            return false;
        }
        Seen(segments[0], style.ChosenFill).ShouldBeTrue("the chosen fill is drawn");
        Seen(segments[0], style.ChosenInk).ShouldBeTrue("and its ink");
        Seen(segments[1], style.TintFill).ShouldBeTrue("an unchosen segment's tint is drawn");
        Seen(segments[1], style.TintInk).ShouldBeTrue("and its ink");
        Seen(segments[1], style.ChosenFill).ShouldBeFalse("only one segment is chosen");
        Contrast.Ratio(style.ChosenInk, style.ChosenFill).ShouldBeGreaterThanOrEqualTo(4.5);
        Contrast.Ratio(style.TintInk, style.TintFill).ShouldBeGreaterThanOrEqualTo(4.5);
    }

    [Fact]
    public void EachSegmentKeepsItsHitAndAClickSwitchesTheChat()
    {
        using var renderer = new RgbaImageRenderer((uint)Width, 300u);
        var nodes = new NodeFilter { Choices = [Own, Other] };
        var chat = Chat(renderer, nodes);
        chat.Node.ShouldBeNull();

        Arrange(renderer, chat).First(a => HeaderBar.Is(a.Node, "chat:node:se1")).Node.OnClick!.Invoke(InputModifier.None);
        chat.Node.ShouldBe(Other);

        Arrange(renderer, chat).First(a => HeaderBar.Is(a.Node, "chat:node:here")).Node.OnClick!.Invoke(InputModifier.None);
        chat.Node.ShouldBeNull();
        chat.Close();
    }

    [Fact]
    public void ADownNodeSaysWhenItWasLastHeardAndAnUnreadableOneSaysSo()
    {
        using var renderer = new RgbaImageRenderer((uint)Width, 300u);
        var nodes = new NodeFilter
        {
            Choices = [Own, Other, Third],
            Down = new Dictionary<string, DateTimeOffset?> { ["se1"] = WentQuiet, ["le1"] = null },
        };
        var chat = Chat(renderer, nodes);
        chat.CanRead = node => node.Key != "le1";

        var arranged = Arrange(renderer, chat);
        var stamp = WentQuiet.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture);
        Has(arranged, $"SE1 · last heard {stamp}").ShouldBeTrue();
        Has(arranged, "LE1 · last heard earlier · chat not readable").ShouldBeTrue();
        Has(arranged, "DE1 (this)").ShouldBeTrue();

        chat.CanRead = node => node.Key == "se1";
        Has(Arrange(renderer, chat), "SE1 · last heard " + stamp).ShouldBeTrue();
        nodes.Down = new Dictionary<string, DateTimeOffset?>();
        chat.CanRead = node => node.Key != "se1";
        Has(Arrange(renderer, chat), "SE1 · chat not readable").ShouldBeTrue();
    }

    [Fact]
    public void ASegmentKeepsItsWidthWhicheverNodeIsChosen()
    {
        using var renderer = new RgbaImageRenderer((uint)Width, 300u);
        var nodes = new NodeFilter { Choices = [Own, Other, Third] };
        var chat = Chat(renderer, nodes);
        var before = new[] { "here", "se1", "le1" }.Select(k => Segment(Arrange(renderer, chat), k).Width).ToList();

        chat.SwitchTo(Other);
        var middle = new[] { "here", "se1", "le1" }.Select(k => Segment(Arrange(renderer, chat), k).Width).ToList();
        chat.SwitchTo(Third);
        var last = new[] { "here", "se1", "le1" }.Select(k => Segment(Arrange(renderer, chat), k).Width).ToList();
        chat.Close();

        for (var i = 0; i < before.Count; i++)
        {
            middle[i].ShouldBe(before[i], 0.6f);
            last[i].ShouldBe(before[i], 0.6f);
        }
    }

    [Fact]
    public void TheBarIsAButtonTallOnTheMiddleOfNewWatchtowerBesideIt()
    {
        using var renderer = new RgbaImageRenderer((uint)Width, 300u);
        var nodes = new NodeFilter { Choices = [Own, Other] };
        var chat = Chat(renderer, nodes);

        var arranged = Arrange(renderer, chat);
        var bar = BarOf(arranged, [Segment(arranged, "here"), Segment(arranged, "se1")]);
        var button = arranged.Single(a => HeaderBar.Is(a.Node, "chat:restart")).Bounds;
        bar.Height.ShouldBe(AboutCard.HeaderButton, 0.6f);
        button.Height.ShouldBe(AboutCard.HeaderButton, 0.6f);
        (bar.Y + bar.Height / 2f).ShouldBe(button.Y + button.Height / 2f, 1f, "one vertical middle");
    }

    [Fact]
    public void UpAndDownStillReachThePagesListAndNoArrowSwitchesTheNode()
    {
        var nodes = new NodeFilter { Choices = [Own, Other, Third] };
        using var renderer = new RgbaImageRenderer(900u, 240u);
        var chat = Chat(renderer, nodes);
        const string listId = "page";
        var cursor = new ListCursor();
        var rows = Enumerable.Range(0, 3)
            .Select(i => Layout.Builder.Text($"row {i}", 12f).Pad(4f, 4f).Clickable(new HitResult.ListItemHit(listId, i), _ => cursor.MoveTo(i)))
            .ToArray();
        var widget = new BarWidget(renderer) { FontPath = SessionsCapture.FontPath };
        var router = new InputRouter(widget.Ui, new BackgroundTaskTracker(), static () => { }) { Widgets = () => [widget] };
        widget.Tree = Layout.Builder.VStack([.. chat.NodeBar(), Layout.Builder.VStack(rows).ListOf(cursor, listId)]).Pad(8f, 8f);

        void Paint()
        {
            widget.Paint(900f, 240f);
            router.AfterPaint();
        }

        Paint();
        var first = cursor.Index;
        router.Handle(new InputEvent.KeyDown(InputKey.Down)).ShouldBeTrue();
        Paint();
        router.Handle(new InputEvent.KeyDown(InputKey.Down)).ShouldBeTrue();
        Paint();
        cursor.Index.ShouldBe(first + 2);
        router.Handle(new InputEvent.KeyDown(InputKey.Up)).ShouldBeTrue();
        Paint();
        cursor.Index.ShouldBe(first + 1);
        chat.Node.ShouldBeNull("no arrow switches the chat");
    }

    [Fact]
    public void WithOneNodeThereIsNoBar()
    {
        using var renderer = new RgbaImageRenderer((uint)Width, 300u);
        var chat = Chat(renderer, new NodeFilter { Choices = [Own] });

        Arrange(renderer, chat).Any(a => a.Node.Hit is HitResult.ButtonHit b && b.Action.StartsWith("chat:node:", StringComparison.Ordinal)).ShouldBeFalse();
        chat.NodeBar().ShouldBeEmpty();
    }

    private sealed class BarWidget(Renderer<RgbaImage> renderer) : PixelWidgetBase<RgbaImage>(renderer)
    {
        public Layout.Node Tree { get; set; } = Layout.Builder.Box(0, 0);

        public void Paint(float width, float height)
        {
            BeginFrame();
            RenderLayout(Tree, new RectF32(0, 0, width, height), FontPath, DesignScale.One);
        }
    }
}
