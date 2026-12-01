using DIR.Lib;
using Pilot.Ui;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// The selection's highlight is one band per visual line (pilot#1553), over regions given in PAINT order, which is not reading
/// order: a chat row's stamp paints last at the row's top, a table paints column by column. These drive the one component
/// directly on a recording renderer, so a rect is counted and a pixel is read, with no page to lay out.
/// </summary>
public sealed class TextSelectionBandTests
{
    private const int W = 800, H = 200;
    private static readonly RGBAColor32 Bg = new(0x20, 0x60, 0xd0, 0xff);
    private static readonly RGBAColor32 Fg = new(0xff, 0xff, 0xff, 0xff);

    private static SelectableTextRegion Region(float x, float y, float width, string text, float height = 17f) =>
        new(x, y, width, height, text, SessionsCapture.FontPath, 14f, default, TextAlign.Near, TextAlign.Center);

    private static (Pilot.Ui.TextSelection<RgbaImage> Selection, RecordingRgbaRenderer Renderer) Select(SelectableTextRegion[] regions, (float X, float Y) from, (float X, float Y) to, RectF32 viewport = default)
    {
        var renderer = new RecordingRgbaRenderer(W, H);
        var selection = new Pilot.Ui.TextSelection<RgbaImage>(renderer);
        selection.Frame(regions, viewport);
        selection.HandleInput(new InputEvent.MouseDown(from.X, from.Y), (_, _) => true).ShouldBeTrue();
        selection.HandleInput(new InputEvent.MouseMove(to.X, to.Y, MouseButton.Left), (_, _) => true);
        selection.HandleInput(new InputEvent.MouseUp(to.X, to.Y), (_, _) => true);
        selection.HasSelection.ShouldBeTrue();
        return (selection, renderer);
    }

    private static void Paint(Pilot.Ui.TextSelection<RgbaImage> selection, RecordingRgbaRenderer renderer)
    {
        renderer.Fills.Clear();
        selection.Paint((_, _, _, _, _, _, _) => { }, Bg, Fg);
    }

    private static bool IsBar(RecordingRgbaRenderer renderer, float x, float y)
    {
        var pixels = renderer.Surface.Pixels;
        var i = ((int)y * W + (int)x) * 4;
        return pixels[i] == Bg.Red && pixels[i + 1] == Bg.Green && pixels[i + 2] == Bg.Blue;
    }

    // A chat row: the name label, a two-line body, and the stamp painted LAST at the row's top (paint order, not reading order).
    private static SelectableTextRegion[] ChatRow() =>
    [
        Region(10f, 40f, 80f, "Alice"),
        Region(100f, 40f, 400f, "first line of the body"),
        Region(100f, 61f, 400f, "second line of it"),
        Region(600f, 40f, 60f, "12:01"),
    ];

    [Fact]
    public void ALabelATwoLineBodyAndAStampPaintedLastAreOneBandPerVisualLine()
    {
        var row = ChatRow();
        var (selection, renderer) = Select(row, (10.5f, 48f), (659f, 48f));
        Paint(selection, renderer);

        // Two visual lines: the stamp joins the first line, it does not open a third.
        renderer.Fills.Count.ShouldBe(2);
        foreach (var fill in renderer.Fills)
        {
            (fill.LowerRight.Y - fill.UpperLeft.Y).ShouldBeGreaterThan(0);
            (fill.LowerRight.X - fill.UpperLeft.X).ShouldBeGreaterThan(0);
        }
        var (first, second) = renderer.Fills[0].UpperLeft.Y <= renderer.Fills[1].UpperLeft.Y ? (renderer.Fills[0], renderer.Fills[1]) : (renderer.Fills[1], renderer.Fills[0]);
        // They meet, and the first line's band runs from the label to the stamp's end, over the gaps between them.
        second.UpperLeft.Y.ShouldBeLessThanOrEqualTo(first.LowerRight.Y);
        first.UpperLeft.X.ShouldBeLessThanOrEqualTo(11);
        first.LowerRight.X.ShouldBeGreaterThan(640);
        IsBar(renderer, 550f, 48f).ShouldBeTrue("between the body and the stamp, on the first line's band");
        IsBar(renderer, 620f, 48f).ShouldBeTrue("on the stamp");
        // The seam between the lines is painted, and the second line stops at its last glyph.
        IsBar(renderer, 110f, 59f).ShouldBeTrue("seam between the lines");
        IsBar(renderer, 450f, 70f).ShouldBeFalse("past the second line's last glyph");
        selection.Contains(450f, 70f).ShouldBeFalse();
        selection.Contains(110f, 70f).ShouldBeTrue();
    }

    [Fact]
    public void ATwoColumnTableRowPaintedColumnByColumnIsOneBandPerRow()
    {
        SelectableTextRegion[] table =
        [
            Region(10f, 40f, 100f, "Name"),
            Region(10f, 61f, 100f, "Other"),
            Region(300f, 40f, 100f, "Value"),
            Region(300f, 61f, 100f, "More"),
        ];
        var (selection, renderer) = Select(table, (10.5f, 48f), (399f, 69f));
        Paint(selection, renderer);

        renderer.Fills.Count.ShouldBe(2);
        foreach (var fill in renderer.Fills)
        {
            (fill.LowerRight.Y - fill.UpperLeft.Y).ShouldBeGreaterThan(0);
        }
    }

    [Fact]
    public void ACollapsedRegionInTheRangeAddsNothingToItsLinesBand()
    {
        // A stamp column collapsed to no width still sits in paint order, between the label and the body.
        SelectableTextRegion[] row =
        [
            Region(10f, 40f, 80f, "Alice"),
            Region(700f, 40f, 0f, "12:01"),
            Region(100f, 40f, 400f, "hello there"),
        ];
        var (selection, renderer) = Select(row, (10.5f, 48f), (499f, 48f));
        Paint(selection, renderer);

        renderer.Fills.Count.ShouldBe(1);
        // The band stops at the last visible glyph, not at the collapsed stamp's x.
        renderer.Fills[0].LowerRight.X.ShouldBeLessThan(400);
        selection.Contains(650f, 48f).ShouldBeFalse();
        IsBar(renderer, 650f, 48f).ShouldBeFalse();
    }

    [Theory]
    [InlineData(40f, false)]
    [InlineData(21f, true)]
    public void TheSeamFillsTheLeadingBetweenLinesOnlyWhenItIsUnderALineHeight(float pitch, bool seamFilled)
    {
        // Bars are 17 px tall: a 21 px pitch leaves a 4 px leading (filled, the bands meet), a 40 px pitch leaves 23 px (a break, left open).
        SelectableTextRegion[] lines = [Region(10f, 40f, 300f, "first line"), Region(10f, 40f + pitch, 300f, "second line")];
        var (selection, renderer) = Select(lines, (10.5f, 48f), (200f, 48f + pitch));
        Paint(selection, renderer);

        renderer.Fills.Count.ShouldBe(2);
        var (first, second) = renderer.Fills[0].UpperLeft.Y <= renderer.Fills[1].UpperLeft.Y ? (renderer.Fills[0], renderer.Fills[1]) : (renderer.Fills[1], renderer.Fills[0]);
        if (seamFilled)
        {
            second.UpperLeft.Y.ShouldBeLessThanOrEqualTo(first.LowerRight.Y);
        }
        else
        {
            second.UpperLeft.Y.ShouldBeGreaterThan(first.LowerRight.Y);
        }
    }

    [Fact]
    public void AFullyCoveredFirstAndMiddleLineStopAtTheirLastGlyphToo()
    {
        SelectableTextRegion[] lines =
        [
            Region(10f, 40f, 500f, "short one"),
            Region(10f, 61f, 500f, "a second short"),
            Region(10f, 82f, 500f, "third line"),
        ];
        var (selection, renderer) = Select(lines, (10.5f, 48f), (200f, 90f));
        Paint(selection, renderer);

        renderer.Fills.Count.ShouldBe(3);
        foreach (var y in new[] { 48f, 69f })
        {
            IsBar(renderer, 400f, y).ShouldBeFalse($"past the end of the line at y={y}");
            selection.Contains(400f, y).ShouldBeFalse();
        }
        IsBar(renderer, 20f, 48f).ShouldBeTrue();
    }

    [Fact]
    public void ARegionCutByTheViewportPaintsNoBandOutsideItAndIsNotContainedThere()
    {
        // A line straddling the scrolled part's top edge: the part above the viewport shows nothing.
        var straddler = Region(10f, 32f, 300f, "half hidden line");
        var viewport = new RectF32(0f, 40f, W, 100f);
        var (selection, renderer) = Select([straddler], (10.5f, 45f), (200f, 45f), viewport);
        Paint(selection, renderer);

        renderer.Fills.Count.ShouldBe(1);
        IsBar(renderer, 20f, 35f).ShouldBeFalse("above the viewport");
        IsBar(renderer, 20f, 45f).ShouldBeTrue("inside the viewport");
        selection.Contains(20f, 35f).ShouldBeFalse();
        selection.Contains(20f, 45f).ShouldBeTrue();
    }
}
