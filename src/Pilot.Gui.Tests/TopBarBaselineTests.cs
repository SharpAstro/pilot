using System.Collections.Immutable;
using DIR.Lib;
using Pilot.Contracts;
using Shouldly;
using Xunit;
using Layout = DIR.Lib.Layout;

namespace Pilot.Gui.Tests;

/// <summary>
/// The bar's text stands on one baseline, read from the pixels: the title (20), the counts (15) and the controls' words (12). The flow stands its
/// items at the top of their row, so the counts ended 5 units above the title.
/// </summary>
public sealed class TopBarBaselineTests
{
    private const int Width = 1700, Height = 80;

    private static readonly NodeMark[] Nodes = [new("a", "a", "SE1", true), new("b", "b", "DE1", false)];

    [Theory]
    [InlineData(false, 1f)]
    [InlineData(true, 1f)]
    [InlineData(false, 1.5f)]
    public void TheTitleTheCountsAndTheControlsWordsShareOneBaseline(bool icons, float scale)
    {
        using var renderer = new RgbaImageRenderer((uint)(Width * scale), (uint)(Height * scale));
        Palette.Use(null);
        CountMark[] marks = [new(44, "flies"), new(2, "flying", CountIcon.Flying), new(149, "landed hidden", CountIcon.Landed)];
        var bar = TopBar.Build(new PageHeader("Fleet")
        {
            Planned = new PlannedSegment(), Counts = "44 flies · 2 held", CountMarks = icons ? marks[..2] : null, Hidden = "149 landed hidden", HiddenMark = icons ? marks[2] : null, HiddenAction = "flights:play-all",
            Buttons = [ViewSwitch.Build<int>([new(0, "view:canvas", "Canvas", AsWord: true), new(1, "view:list", "List", AsWord: true)], 0, _ => { }, Palette.Standard)],
        }, new TopBarParts(new NodeFilter { Choices = Nodes }, new PlayFilter(), new AutopilotSwitch(), new AboutCard(), new NightSwitch()));
        var widget = new BarWidget(renderer) { FontPath = SessionsCapture.FontPath, EmojiFontPath = FontResolver.ResolveEmojiFont(), FontFallback = WindowFonts.For(SessionsCapture.FontPath) };
        widget.Paint(bar, Width * scale, Height * scale, scale);
        var arranged = Layout.Engine.Arrange(bar, new Rect<float>(0, 0, Width * scale, Height * scale), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, scale));

        // The first letter of each word: none of these has a descender, so its lowest pixel is the baseline.
        string[] words = icons
            ? ["Fleet", "All nodes", "SE1", "DE1", "In play", "Everything", "44 flies", "2", "149", "Canvas", "List", "Night", "Autopilot", "?"]
            : ["Fleet", "All nodes", "SE1", "DE1", "In play", "Everything", "44", "149 landed hidden", "Canvas", "List", "Night", "Autopilot", "?"];
        var found = words.Select(w => (Word: w, Base: BaselineOf(renderer, Leaf(arranged, w), scale))).ToList();

        var title = found[0].Base;
        found.ShouldAllBe(f => Math.Abs(f.Base - title) <= scale, string.Join(", ", found.Select(f => $"{f.Word}: {f.Base}")));
    }

    private static Layout.ArrangedNode<float> Leaf(ImmutableArray<Layout.ArrangedNode<float>> arranged, string word) =>
        arranged.First(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text { Value: var said } } && said.Trim() is var text && (text == word || text.StartsWith(word + " ", StringComparison.Ordinal) && word != "2"
            || word == "SE1" && text.StartsWith("SE1", StringComparison.Ordinal)));

    // The lowest row of the leaf's first letter: the first run of columns that differ from the leaf's commonest colour.
    private static int BaselineOf(RgbaImageRenderer renderer, Layout.ArrangedNode<float> leaf, float scale)
    {
        var box = leaf.Bounds;
        var size = ((Layout.Content.Text)((Layout.Node.Leaf)leaf.Node).Content).FontSize;
        var pixels = renderer.Surface.Pixels;
        var stride = (int)(Width * scale);
        var (x0, x1, y0, y1) = ((int)box.X, (int)(box.X + box.Width), (int)box.Y, (int)(box.Y + box.Height) + 1);
        (int, int, int) At(int x, int y) => (pixels[(y * stride + x) * 4], pixels[(y * stride + x) * 4 + 1], pixels[(y * stride + x) * 4 + 2]);
        var fill = Enumerable.Range(x0, x1 - x0).SelectMany(x => Enumerable.Range(y0, y1 - y0).Select(y => At(x, y))).GroupBy(c => c).MaxBy(g => g.Count()).ShouldNotBeNull().Key;
        bool Ink(int x, int y) => At(x, y) is var (r, g, b) && Math.Abs(r - fill.Item1) + Math.Abs(g - fill.Item2) + Math.Abs(b - fill.Item3) > 150;
        bool Column(int x) => Enumerable.Range(y0, y1 - y0).Any(y => Ink(x, y));
        // Only the line of text in the middle of the leaf: a pill's leaf holds its ring too. The whole letter, to the first empty column: a 4 and a 2
        // reach the baseline only past their left edge.
        var middle = (y0 + y1) / 2f;
        (y0, y1) = (Math.Max(y0, (int)(middle - 0.62f * size * scale)), Math.Min(y1, (int)(middle + 0.62f * size * scale)));
        var first = Enumerable.Range(x0 + 1, x1 - x0 - 2).First(Column);
        var letter = Enumerable.Range(first, x1 - first).TakeWhile(x => x < first + (int)(14 * scale) && Column(x)).ToList();
        return Enumerable.Range(y0, y1 - y0).Last(y => letter.Any(x => Ink(x, y)));
    }

    private sealed class BarWidget(Renderer<RgbaImage> renderer) : PixelWidgetBase<RgbaImage>(renderer)
    {
        public void Paint(Layout.Node tree, float width, float height, float scale)
        {
            BeginFrame();
            RenderLayout(tree, new RectF32(0, 0, width, height), FontPath, new DesignScale(scale));
        }
    }
}
