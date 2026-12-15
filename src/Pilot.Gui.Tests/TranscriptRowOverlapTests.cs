using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// A transcript's rows held apart with a long numbered list in a reply (pilot #307: a Markdown list drawn over the next row, on the GPU only),
/// measured as the window measures. DIR.Lib 11.39 (SharpAstro/DIR.Lib#169, pilot PR #412) stopped a row of label, text and time being measured
/// one line short; the CPU tests could miss it because <see cref="RgbaImageRenderer"/> rounds the font size to whole pixels (14 at DPI 1.25 is
/// 17.5, measured as 18) while the window's VkRenderer scales 64 px advances to the exact size, so at a fractional DPI the two wrap at different widths.
/// </summary>
public sealed class TranscriptRowOverlapTests
{
    /// <summary>
    /// Measures as the window's VkRenderer does: the text at <see cref="SdfFontAtlas.SdfRasterSize"/> (64 px), its size scaled by
    /// fontSize / 64. The CPU renderer's own measure rounds the size to whole pixels, so at 17.5 px it answers for 18 and wraps at another width.
    /// </summary>
    internal sealed class WindowMeasureRenderer(uint width, uint height) : RgbaImageRenderer(width, height)
    {
        public override (float Width, float Height) MeasureText(ReadOnlySpan<char> text, string fontPath, float fontSize)
        {
            var (w, h) = base.MeasureText(text, fontPath, SdfFontAtlas.SdfRasterSize);
            var scale = fontSize / SdfFontAtlas.SdfRasterSize;
            return (w * scale, h * scale);
        }
    }

    private static readonly DateTimeOffset At = new(2026, 12, 15, 9, 0, 0, TimeSpan.Zero);

    private const string List =
        "Here is what the flight did, in order:\n\n" +
        "1. **Rebased** the branch onto `origin/main` and resolved the conflict in `src/Pilot.Ui/TranscriptEntryView.cs` by keeping both sides, so the numbered list of a reply keeps its place beside the label and the time.\n" +
        "2. Ran the `Pilot.Gui.Tests` classes the leg touches and read every failure message before changing a line: the long item wraps at the text column, not at the row's whole width, and a word such as `PageTextOverlapTests.NoTextIsDrawnOverOtherTextOrPastItsClip` breaks at a separator.\n" +
        "3. **Pushed** nothing, since the controller lands the flight; the draft PR waits for its review, and the third item here is long enough that it takes three or four lines at the narrow widths of the sweep.";

    private static TranscriptEntry[] Feed() =>
    [
        new() { Index = 0, Kind = TranscriptKind.Assistant, Text = "Starting with a paragraph that is long enough to wrap at the narrow widths, so the list under it starts below a first row of more than one line.", At = At },
        new() { Index = 1, Kind = TranscriptKind.Assistant, Text = List, At = At.AddSeconds(5) },
        new() { Index = 2, Kind = TranscriptKind.ToolUse, Tool = "Bash", Text = "pilot status", Description = "Check the flight", ToolUseId = "t1", At = At.AddSeconds(8) },
        new() { Index = 3, Kind = TranscriptKind.ToolResult, Text = "ok", ToolUseId = "t1" },
        new() { Index = 4, Kind = TranscriptKind.Assistant, Text = "Done: the list above is the whole report, and nothing is left to do.", At = At.AddSeconds(12) },
    ];

    private static readonly float[] Dpis = [1f, 1.25f, 1.5f, 1.75f, 2f];

    private static IEnumerable<int> Widths() => Enumerable.Range(0, 37).Select(i => 600 + 50 * i);

    private const int Tall = 6000;

    private static async Task<TranscriptPane> OpenPane()
    {
        var entries = Feed();
        var screen = SessionsCapture.ScreenFor(SessionsCapture.LoadSnapshot(SessionsCapture.SamplePath), "sample");
        var pane = new TranscriptPane
        {
            Load = (_, _, after, _) => Task.FromResult(after < 0
                ? new TranscriptPage { Total = entries.Length, Entries = entries }
                : new TranscriptPage { Total = entries.Length, Entries = [] }),
        };
        pane.Open(screen.Lines[0]);
        for (var i = 0; i < 100 && pane.Entries.Count < entries.Length; i++)
        {
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
        pane.Entries.Count.ShouldBe(entries.Length);
        pane.Close();
        return pane;
    }

    // These layouts are only measured, never drawn: the picture is one row tall, as measuring reads no pixel (Tall is the layout's room, not the picture's).
    private static RgbaImageRenderer Renderer(bool window, int width) =>
        window ? new WindowMeasureRenderer((uint)width, 1) : new RgbaImageRenderer((uint)width, 1);

    private static System.Collections.Immutable.ImmutableArray<Layout.ArrangedNode<float>> Arranged(TranscriptPane pane, RgbaImageRenderer renderer, int width, float dpi) =>
        Layout.Engine.Arrange(pane.Tree(live: false), new Rect<float>(0, 0, width, Tall), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, dpi));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NoRowOfAListEntryIsDrawnOverTheNextAtAnyWidthOrDpi(bool window)
    {
        var pane = await OpenPane();
        foreach (var dpi in Dpis)
        {
            foreach (var width in Widths())
            {
                using var renderer = Renderer(window, width);
                TextOverlap.Faults(Arranged(pane, renderer, width, dpi)).Select(f => f.Line)
                    .ShouldBeEmpty($"{(window ? "window" : "CPU")} measure, {width} wide, DPI {dpi}");
            }
        }
    }

    [Fact]
    public void TheWindowsMeasureDiffersAtAFractionalSizeAndAgreesAtAWholeOne()
    {
        using var cpu = new RgbaImageRenderer(100, 100);
        using var window = new WindowMeasureRenderer(100, 100);
        const string text = "A numbered list of three long items, bold and code among them";
        var (fractionalCpu, _) = cpu.MeasureText(text, SessionsCapture.FontPath, 17.5f);
        var (fractionalWindow, _) = window.MeasureText(text, SessionsCapture.FontPath, 17.5f);
        Math.Abs(fractionalCpu - fractionalWindow).ShouldBeGreaterThan(1f, "17.5 px is measured as 18 by the CPU renderer");
        var (wholeCpu, _) = cpu.MeasureText(text, SessionsCapture.FontPath, 18f);
        var (wholeWindow, _) = window.MeasureText(text, SessionsCapture.FontPath, 18f);
        // Within rounding of the glyph advances: a hair per character at most.
        Math.Abs(wholeCpu - wholeWindow).ShouldBeLessThan(text.Length * 0.5f);
    }

    /// <summary>The list entry's text column (the smallest stack that holds the "Rebased" item's text) and its height there, against the same words arranged at the row's whole width (the page width less 32 px scaled).</summary>
    private static (float Column, float Whole, float RowWidth)? ListHeights(TranscriptPane pane, RgbaImageRenderer renderer, int width, float dpi)
    {
        var arranged = Arranged(pane, renderer, width, dpi);
        var ctx = new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, dpi);
        // The list entry's words: the smallest stack whose extent holds the leaf with "Rebased" in it.
        var body = arranged
            .Where(a => a.Node is Layout.Node.Stack s && s.Children.Length > 0)
            .Where(a => arranged.Any(l => l.Node is Layout.Node.Leaf { Content: Layout.Content.Text t } && t.Value.Contains("Rebased", StringComparison.Ordinal)
                && l.Bounds.Y >= a.Bounds.Y && l.Bounds.Y <= a.Bounds.Y + a.Bounds.Height && l.Bounds.X >= a.Bounds.X))
            .OrderBy(a => a.Bounds.Width * a.Bounds.Height)
            .FirstOrDefault();
        if (body.Node is null)
        {
            return null;
        }
        // The stack stretches to the room it is given, so the heights compared are the text's own extent: the first leaf's top to the last one's foot.
        static float Extent(IEnumerable<Layout.ArrangedNode<float>> nodes)
        {
            var leaves = nodes.Where(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text }).ToList();
            return leaves.Count == 0 ? 0f : leaves.Max(a => a.Bounds.Y + a.Bounds.Height) - leaves.Min(a => a.Bounds.Y);
        }
        var column = Extent(arranged.Where(a => a.Bounds.X >= body.Bounds.X && a.Bounds.Y >= body.Bounds.Y && a.Bounds.Y < body.Bounds.Y + body.Bounds.Height));
        var whole = Extent(Layout.Engine.Arrange(body.Node, new Rect<float>(0, 0, width - 32f * dpi, Tall), ctx));
        return (column, whole, width - 32f * dpi);
    }

    [Fact]
    public async Task TheSweepCanCatchIt()
    {
        var pane = await OpenPane();
        var narrower = 0;
        var differs = 0;
        var nulls = 0;
        var sample = "";
        foreach (var dpi in Dpis)
        {
            foreach (var width in Widths())
            {
                using var cpu = Renderer(false, width);
                using var window = Renderer(true, width);
                var probe = ListHeights(pane, window, width, dpi);
                if (probe is null)
                {
                    nulls++;
                }
                else if (width == 600 && dpi == 1.5f)
                {
                    sample = $"column {probe.Value.Column}, whole {probe.Value.Whole}";
                }
                if (probe is { } w && w.Column > w.Whole + 0.5f)
                {
                    narrower++;
                }
                if (dpi % 1f != 0f && ListHeights(pane, cpu, width, dpi) is { } c && ListHeights(pane, window, width, dpi) is { } v && Math.Abs(c.Column - v.Column) > 0.5f)
                {
                    differs++;
                }
            }
        }
        narrower.ShouldBeGreaterThan(0, $"the list is never taller in its text column than at the row's whole width ({nulls} not found; at 600, DPI 1.5: {sample})");
        differs.ShouldBeGreaterThan(0, "the two measures never give the list a different height at a fractional DPI");
    }

    public static IEnumerable<TheoryDataRow<string, int, float>> PageCases() =>
        from page in new[] { "transcript", "chat", "flight page", "home" }
        from dpi in new[] { 1.25f, 1.5f }
        from width in new[] { 500, 700, 900, 1300, 1900 }
        select new TheoryDataRow<string, int, float>(page, width, dpi) { TestDisplayName = $"{page} | long | {width} wide | DPI {dpi.ToString(System.Globalization.CultureInfo.InvariantCulture)} | window measure" };

    [Theory]
    [MemberData(nameof(PageCases))]
    public async Task ThePagesLongStateHasNoOverlapUnderTheWindowsMeasure(string page, int width, float dpi)
    {
        using var prepared = await PageTextOverlapTests.Prepare(page, "long", width, dpi, renderers: (w, h) => new WindowMeasureRenderer(w, h));
        var ctx = new PixelMeasureContext<RgbaImage>(prepared.Renderer, SessionsCapture.FontPath, dpi);
        var faults = TextOverlap.Faults(Layout.Engine.Arrange(prepared.Tree, prepared.Rect, ctx));
        var key = PageTextOverlapTests.Key(page, "long", width, dpi);
        PageTextOverlapTests.Failures(key, faults, TextOverlapAllowList.Covers).Select(f => f.Line).ShouldBeEmpty(key);
    }

    [Fact]
    public async Task ACaptureOfTheSampleAtDpi1Point5()
    {
        // A GUI-lane job has no way to set PILOT_TEST_CAPTURE, so its artifacts folder stands in: the capture is outside the plane either way.
        if ((Environment.GetEnvironmentVariable("PILOT_TEST_CAPTURE") is { Length: > 0 } set ? set : Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS")) is not { Length: > 0 } capture)
        {
            return;
        }
        const int width = 900, height = 900;
        var entries = Feed();
        using var renderer = new WindowMeasureRenderer(width, height);
        var view = new SessionsView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath, DpiScale = 1.5f };
        var screen = SessionsCapture.ScreenFor(SessionsCapture.LoadSnapshot(SessionsCapture.SamplePath), "sample");
        view.Transcript.Load = (_, _, after, _) => Task.FromResult(after < 0
            ? new TranscriptPage { Total = entries.Length, Entries = entries }
            : new TranscriptPage { Total = entries.Length, Entries = [] });
        view.Transcript.Open(screen.Lines[0]);
        for (var i = 0; i < 100 && view.Transcript.Entries.Count < entries.Length; i++)
        {
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
        view.Render(screen, new RectF32(0, 0, width, height));
        Directory.CreateDirectory(capture);
        File.WriteAllBytes(Path.Combine(capture, "transcript-list-1.5.png"), SharpAstro.Png.PngWriter.Encode(renderer.Surface.Pixels, width, height));
    }
}
