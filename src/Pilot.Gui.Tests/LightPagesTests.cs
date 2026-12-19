using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Ui;
using SharpAstro.Png;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// The window's chrome and its plain pages in the light Standard (PIL1745): no pixel of the page is one of the dark palette's surfaces or DIR.Lib's
/// dark defaults, and every text leaf reads 4.5:1 against the fill painted under it. Each case writes its capture as a PNG under the test output
/// (<c>light-pages</c>), narrow and wide, for the PR.
/// </summary>
public sealed class LightPagesTests
{
    /// <summary>The pages swept: PageTextOverlapTests' own names, the one list the next leg extends.</summary>
    internal static readonly string[] Pages =
    [
        "home", "sessions", "jobs", "fleet", "settings", "repos", "spend", "cards panel", PageTextOverlapTests.CardDetailPage,
        PageTextOverlapTests.NotificationsPage, "wizard repos", "wizard issues",
        "flights table", "flights canvas", "flight page", "pull requests", "chat", "transcript", PageTextOverlapTests.IdeasPage, "designs", "design page",
        PageTextOverlapTests.DesignPageNoVersion,
    ];

    private static readonly string[] States = ["sample", "long"];
    private static readonly (int Width, float Dpi)[] Sizes = [(500, 1.5f), (1400, 1f)];

    /// <summary>The built-in blue (no accent) and the desktop accent of the issue, #0063b1.</summary>
    private static readonly (string Name, RGBAColor32? Accent)[] Accents = [("built-in", null), ("0063b1", new RGBAColor32(0x00, 0x63, 0xb1, 0xff))];

    private const int Height = 900;

    public static IEnumerable<TheoryDataRow<string, string, int, float, string>> Cases() =>
        from page in Pages
        from state in States
        from size in Sizes
        from accent in Accents
        select new TheoryDataRow<string, string, int, float, string>(page, state, size.Width, size.Dpi, accent.Name)
        { TestDisplayName = $"{page} | {state} | {size.Width} wide | DPI {size.Dpi.ToString(System.Globalization.CultureInfo.InvariantCulture)} | accent {accent.Name}" };

    /// <summary>The dark palette's surfaces and DIR.Lib's dark defaults: colours no light page paints.</summary>
    private static IEnumerable<(string Name, RGBAColor32 Colour)> Dark()
    {
        var d = Palette.BuiltIn;
        return
        [
            (nameof(Palette.Ground), d.Ground), (nameof(Palette.HeaderBg), d.HeaderBg), (nameof(Palette.PanelBg), d.PanelBg), (nameof(Palette.MenuBg), d.MenuBg),
            (nameof(Palette.RowAltBg), d.RowAltBg), (nameof(Palette.GhostBg), d.GhostBg), (nameof(Palette.Well), d.Well), (nameof(Palette.LogBg), d.LogBg),
            (nameof(Palette.OutputShade), d.OutputShade),
            ("TextInputColors.Background #282832", new RGBAColor32(0x28, 0x28, 0x32, 0xff)),
            ("TextInputColors.Focused #323241", new RGBAColor32(0x32, 0x32, 0x41, 0xff)),
            ("MarkdownStyle.CodeBackground #1c1e26", new RGBAColor32(0x1c, 0x1e, 0x26, 0xff)),
        ];
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task ThePageReadsInTheLightStandard(string page, string state, int width, float dpi, string accentName)
    {
        var accent = Accents.Single(a => a.Name == accentName).Accent;
        var key = $"{page} {state} {width} dpi{dpi.ToString(System.Globalization.CultureInfo.InvariantCulture)} {accentName}";
        using var scope = Palette.StandardForCapture(accent, dark: false);
        var light = Palette.Standard;
        light.IsDark.ShouldBeFalse("the capture scope builds the light Standard");

        using var prepared = await PageTextOverlapTests.Prepare(page, state, width, dpi, null, Height);
        var data = prepared.Data;
        prepared.Chrome.Render(data.Sessions, data.Flights, PageTextOverlapTests.CardsOf(data, page), data.Jobs, data.Fleet, data.Repos, data.PullRequests,
            new RectF32(0, 0, width, Height), data.Machines, null, data.Spend, PageTextOverlapTests.DesignsOf(data, page));
        byte[] pixels = [.. prepared.Renderer.Surface.Pixels];

        var folder = Path.Combine(AppContext.BaseDirectory, "light-pages");
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, string.Concat(key.Select(c => char.IsLetterOrDigit(c) || c is '.' or '-' ? c : '_')) + ".png"), PngWriter.Encode(pixels, width, Height));

        var failures = new List<string>();

        // (a) No pixel is a dark surface.
        var dark = Dark().ToArray();
        var hits = new Dictionary<string, (int Count, int X, int Y, RGBAColor32 Colour)>();
        for (var i = 0; i < width * Height; i++)
        {
            byte r = pixels[i * 4], g = pixels[i * 4 + 1], b = pixels[i * 4 + 2];
            foreach (var (name, c) in dark)
            {
                if (c.Red == r && c.Green == g && c.Blue == b)
                {
                    hits[name] = hits.TryGetValue(name, out var h) ? h with { Count = h.Count + 1 } : (1, i % width, i / width, c);
                    break;
                }
            }
        }
        failures.AddRange(hits.Select(h => $"pixel ({h.Value.X},{h.Value.Y}) is {Hex(h.Value.Colour)}, the dark {h.Key} ({h.Value.Count} pixels)"));

        // (b) Every text leaf reads 4.5:1 on the fill under it.
        var ctx = new PixelMeasureContext<RgbaImage>(prepared.Renderer, SessionsCapture.FontPath, dpi);
        var arranged = Layout.Engine.Arrange(prepared.Tree, prepared.Rect, ctx);
        var offs = new List<(int Depth, bool Off)>();
        var scrolls = new Stack<(int Depth, Rect<float> Viewport)>();
        for (var i = 0; i < arranged.Length; i++)
        {
            var (node, depth) = (arranged[i].Node, arranged[i].Depth);
            offs.RemoveAll(o => o.Depth >= depth);
            var off = (offs.Count > 0 && offs[^1].Off) || node.DisabledReason is not null;
            offs.Add((depth, off));
            // A row scrolled out of its scroll's viewport is not drawn: only text that shows is held to the contrast.
            while (scrolls.Count > 0 && scrolls.Peek().Depth >= depth)
            {
                scrolls.Pop();
            }
            if (node.Scroll is not null)
            {
                scrolls.Push((depth, arranged[i].Bounds));
            }
            var outOfView = node is Layout.Node.Leaf && scrolls.Count > 0 && (arranged[i].Bounds is var lb) &&
                (lb.Y + lb.Height <= scrolls.Peek().Viewport.Y || lb.Y >= scrolls.Peek().Viewport.Y + scrolls.Peek().Viewport.Height ||
                 lb.X + lb.Width <= scrolls.Peek().Viewport.X || lb.X >= scrolls.Peek().Viewport.X + scrolls.Peek().Viewport.Width);
            if (off || outOfView || node is not Layout.Node.Leaf { Content: Layout.Content.Text { Value.Length: > 0 } text } || text.Value.Trim().Length == 0)
            {
                continue;
            }
            var bounds = arranged[i].Bounds;
            // The fill the arranged tree names; where a control paints its own fill (a segmented bar's chosen pill) that node is only the track under it, so
            // the colour that fills most of the leaf's rect in the capture (the ink is the few pixels) is the fill actually under the words.
            var named = FillUnder(arranged, i, bounds, light.Ground);
            var painted = PaintedFill(pixels, width, Height, bounds);
            // The words must read on a fill that is really there, and two are candidates. The sample is the colour filling most of the leaf's rect, which is the pill under
            // a segmented bar's chosen label but the page for a control whose fill is not most of its rect (a filled button's rim, a ghost row); the tree's name is the track
            // or the control's own fill. Neither alone is right for every control (tried: painted alone fails 72 cases on filled buttons that read 4.5:1+ on their own fill, named alone fails
            // the chosen pill), so the better of the two is the rule, and a failure names both so a wrong one is seen.
            var fill = painted ?? named;
            var ratio = Math.Max(Contrast.Ratio(text.Color, fill), Contrast.Ratio(text.Color, named));
            if (ratio < Contrast.AA)
            {
                failures.Add($"'{text.Value.ReplaceLineEndings(" ")}' ({bounds.X:0},{bounds.Y:0} {bounds.Width:0}x{bounds.Height:0}) is {Hex(text.Color)} on {Hex(fill)} (tree names {Hex(named)}): {ratio:0.00}:1");
            }
        }

        failures.Count.ShouldBe(0, $"{key}:{Environment.NewLine}{string.Join(Environment.NewLine, failures.Take(40))}");
    }

    public static IEnumerable<TheoryDataRow<string, bool>> SwitchCases() =>
        from page in Pages
        from toLight in new[] { true, false }
        select new TheoryDataRow<string, bool>(page, toLight) { TestDisplayName = $"{page} | {(toLight ? "dark then light" : "light then dark")}" };

    /// <summary>
    /// The live mode change (DesktopFollow swaps the Standard under the same chrome): a frame drawn with one Standard, then the next with the other, holds
    /// nothing of the first. The Markdown caches (Ideas, Designs, transcript, a flight's reports) key on the palette in front, so they rebuild.
    /// </summary>
    [Theory]
    [MemberData(nameof(SwitchCases))]
    public async Task ALiveModeChangeRebuildsWhatIsKept(string page, bool toLight)
    {
        const int width = 1400;
        const float dpi = 1f;
        IDisposable? first = toLight ? null : Palette.StandardForCapture(null, dark: false);
        using var prepared = await PageTextOverlapTests.Prepare(page, "long", width, dpi, null, Height);
        var data = prepared.Data;
        void Frame() => prepared.Chrome.Render(data.Sessions, data.Flights, PageTextOverlapTests.CardsOf(data, page), data.Jobs, data.Fleet, data.Repos, data.PullRequests,
            new RectF32(0, 0, width, Height), data.Machines, null, data.Spend, PageTextOverlapTests.DesignsOf(data, page));
        Frame();
        first?.Dispose();
        using var second = toLight ? Palette.StandardForCapture(null, dark: false) : null;
        Frame();
        byte[] pixels = [.. prepared.Renderer.Surface.Pixels];

        var l = Palette.BuiltInLight;
        (string Name, RGBAColor32 Colour)[] foreign = toLight
            ? [.. Dark()]
            : [(nameof(Palette.Ground), l.Ground), (nameof(Palette.HeaderBg), l.HeaderBg), (nameof(Palette.RowAltBg), l.RowAltBg), (nameof(Palette.Well), l.Well), (nameof(Palette.GhostBg), l.GhostBg)];
        var found = new List<string>();
        for (var i = 0; i < width * Height; i++)
        {
            foreach (var (name, c) in foreign)
            {
                if (c.Red == pixels[i * 4] && c.Green == pixels[i * 4 + 1] && c.Blue == pixels[i * 4 + 2])
                {
                    found.Add($"({i % width},{i / width}) is the {(toLight ? "dark" : "light")} {name}");
                    break;
                }
            }
            if (found.Count >= 10)
            {
                break;
            }
        }
        found.Count.ShouldBe(0, $"{page}, {(toLight ? "dark then light" : "light then dark")}:{Environment.NewLine}{string.Join(Environment.NewLine, found)}");
    }

    /// <summary>The fill painted under a leaf: the last arranged node up to and including it (a leaf carries its own pill) whose Background is set and whose rect holds the leaf's; the page ground where none does.</summary>
    private static RGBAColor32 FillUnder(System.Collections.Immutable.ImmutableArray<Layout.ArrangedNode<float>> arranged, int index, Rect<float> leaf, RGBAColor32 ground)
    {
        for (var j = index; j >= 0; j--)
        {
            if (arranged[j].Node.Background is not { } bg)
            {
                continue;
            }
            var r = arranged[j].Bounds;
            if (leaf.X >= r.X - 0.5f && leaf.Y >= r.Y - 0.5f && leaf.X + leaf.Width <= r.X + r.Width + 0.5f && leaf.Y + leaf.Height <= r.Y + r.Height + 0.5f)
            {
                return bg.Alpha == 255 ? bg : Over(bg, FillUnder(arranged, j - 1, leaf, ground));
            }
        }
        return ground;
    }

    /// <summary>The colour most pixels of <paramref name="r"/> have in the capture, or null where the rect lies outside it.</summary>
    private static RGBAColor32? PaintedFill(byte[] pixels, int width, int height, Rect<float> r)
    {
        int x0 = Math.Max(0, (int)MathF.Floor(r.X)), y0 = Math.Max(0, (int)MathF.Floor(r.Y));
        int x1 = Math.Min(width, (int)MathF.Ceiling(r.X + r.Width)), y1 = Math.Min(height, (int)MathF.Ceiling(r.Y + r.Height));
        if (x1 <= x0 || y1 <= y0)
        {
            return null;
        }
        var counts = new Dictionary<int, int>();
        for (var y = y0; y < y1; y++)
        {
            for (var x = x0; x < x1; x++)
            {
                var o = (y * width + x) * 4;
                var key = pixels[o] << 16 | pixels[o + 1] << 8 | pixels[o + 2];
                counts[key] = counts.GetValueOrDefault(key) + 1;
            }
        }
        var top = counts.MaxBy(c => c.Value).Key;
        return new RGBAColor32((byte)(top >> 16), (byte)(top >> 8), (byte)top, 0xff);
    }

    private static RGBAColor32 Over(RGBAColor32 top, RGBAColor32 under)
    {
        int a = top.Alpha;
        byte Mix(byte t, byte u) => (byte)((t * a + u * (255 - a)) / 255);
        return new RGBAColor32(Mix(top.Red, under.Red), Mix(top.Green, under.Green), Mix(top.Blue, under.Blue), 0xff);
    }

    private static string Hex(RGBAColor32 c) => $"#{c.Red:x2}{c.Green:x2}{c.Blue:x2}";
}
