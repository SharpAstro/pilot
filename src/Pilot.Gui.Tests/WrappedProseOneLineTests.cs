using DIR.Lib;
using Pilot.Ui;
using Layout = DIR.Lib.Layout;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// PIL1696: <c>WrappedProse.OneLine</c>'s words form (a line over 80 characters, or <c>cut: true</c>) places its one line as vAlign and hAlign say, as
/// the text leaf of a short line does; Near and Near stays the bare capped wrap.
/// </summary>
public sealed class WrappedProseOneLineTests
{
    private const string Long = "A long line of words that is well over eighty characters, so that it takes the words form and not a text leaf";
    private const string Short = "A short line";
    private const float Size = 13f;
    private const float CellHeight = 26f;

    private static List<Layout.ArrangedNode<float>> Arrange(Layout.Node cell, float width, float height)
    {
        using var renderer = new RgbaImageRenderer((uint)width, (uint)height);
        return [.. Layout.Engine.Arrange(Layout.Builder.HStack(cell).WStar().HFixed(height), new Rect<float>(0, 0, width, height), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f))];
    }

    public static IEnumerable<TheoryDataRow<string, bool, TextAlign>> Cases() =>
        from line in new[] { (Long, false), (Short, true) }
        from v in new[] { TextAlign.Near, TextAlign.Center, TextAlign.Far }
        select new TheoryDataRow<string, bool, TextAlign>(line.Item1, line.Item2, v);

    [Theory]
    [MemberData(nameof(Cases))]
    public void TheWordsFormSitsAtTheTopMiddleOrBottomOfItsCellAsVAlignSays(string text, bool cut, TextAlign v)
    {
        var arranged = Arrange(WrappedProse.OneLine(text, Size, new RGBAColor32(255, 255, 255, 255), vAlign: v, cut: cut).HFixed(CellHeight), 600f, CellHeight);
        var wrap = arranged.Single(a => a.Node is Layout.Node.Wrap).Bounds;
        switch (v)
        {
            case TextAlign.Near:
                // Near and Near is the bare capped wrap, which fills its cell from the top.
                wrap.Y.ShouldBe(0f, 1f);
                break;
            case TextAlign.Center:
                wrap.Height.ShouldBeLessThan(CellHeight, "the line is shorter than its cell, so there is slack to place it in");
                (wrap.Y + wrap.Height / 2f).ShouldBe(CellHeight / 2f, 1f);
                break;
            default:
                wrap.Height.ShouldBeLessThan(CellHeight, "the line is shorter than its cell, so there is slack to place it in");
                (wrap.Y + wrap.Height).ShouldBe(CellHeight, 1f);
                break;
        }
    }

    [Theory]
    [InlineData(TextAlign.Near)]
    [InlineData(TextAlign.Center)]
    [InlineData(TextAlign.Far)]
    public void TheWordsFormSitsAtTheLeftMiddleOrRightOfItsCellAsHAlignSays(TextAlign h)
    {
        var arranged = Arrange(WrappedProse.OneLine(Short, Size, new RGBAColor32(255, 255, 255, 255), hAlign: h, vAlign: TextAlign.Center, cut: true).HFixed(CellHeight), 600f, CellHeight);
        var wrap = arranged.Single(a => a.Node is Layout.Node.Wrap).Bounds;
        switch (h)
        {
            case TextAlign.Near:
                wrap.X.ShouldBe(0f, 1f);
                break;
            case TextAlign.Center:
                wrap.Width.ShouldBeLessThan(600f);
                (wrap.X + wrap.Width / 2f).ShouldBe(300f, 1f);
                break;
            default:
                wrap.Width.ShouldBeLessThan(600f);
                (wrap.X + wrap.Width).ShouldBe(600f, 1f);
                break;
        }
    }

    [Theory]
    [InlineData(TextAlign.Near)]
    [InlineData(TextAlign.Center)]
    [InlineData(TextAlign.Far)]
    public void InACellNarrowerThanTheLineItStillEndsInAnEllipsisWithTheWholeTextOnHover(TextAlign h)
    {
        var arranged = Arrange(WrappedProse.OneLine(Long, Size, new RGBAColor32(255, 255, 255, 255), hAlign: h, vAlign: TextAlign.Center).HFixed(CellHeight), 200f, CellHeight);
        var wrap = arranged.Single(a => a.Node is Layout.Node.Wrap);
        wrap.Bounds.Width.ShouldBeLessThanOrEqualTo(200.5f, "the line is held to its cell");
        OneLineWords.TipAt(arranged, wrap.Bounds.X + wrap.Bounds.Width / 2f, wrap.Bounds.Y + wrap.Bounds.Height / 2f).ShouldBe(Long, "the whole line is on hover over the words");
        var node = (Layout.Node.Wrap)wrap.Node;
        node.MaxLines.ShouldBe(1);
        node.Ellipsis.ShouldBeTrue();
        arranged.ShouldContain(a => a.Truncated, "words are cut, so the wrap ends in an ellipsis");
    }

    [Fact]
    public void ACellTheCallerSizesWAutoKeepsTheLinesContentWidthWithFillOff()
    {
        var arranged = Arrange(WrappedProse.OneLine(Long, Size, new RGBAColor32(255, 255, 255, 255), vAlign: TextAlign.Center, fill: false).WAuto().HFixed(CellHeight), 2000f, CellHeight);
        arranged.Single(a => a.Node is Layout.Node.Wrap).Bounds.Width.ShouldBeGreaterThan(300f, "a chip's words are not squeezed to nothing");
    }

    /// <summary>
    /// The cell carries the whole line on hover and the wrap inside it none (review R1.1): the innermost tooltip wins, so one on the wrap would hide
    /// a caller's own (a chip's open line, a picker's 'Link it to') that it puts on the cell, as it did on the bare wrap.
    /// </summary>
    [Theory]
    [InlineData(TextAlign.Near, TextAlign.Center)]
    [InlineData(TextAlign.Center, TextAlign.Center)]
    [InlineData(TextAlign.Far, TextAlign.Far)]
    public void TheCellCarriesTheTooltipAndACallersOwnReplacesIt(TextAlign h, TextAlign v)
    {
        var cell = WrappedProse.OneLine(Long, Size, new RGBAColor32(255, 255, 255, 255), h, v);
        cell.Tooltip.ShouldBe(Long);
        cell.ShouldNotBeOfType<Layout.Node.Wrap>();

        var own = $"{Long}\nOpen it";
        var arranged = Arrange(cell.WithTooltip(own).HFixed(CellHeight), 2000f, CellHeight);
        var wrap = arranged.Single(a => a.Node is Layout.Node.Wrap);
        wrap.Node.Tooltip.ShouldBeNull("the wrap inside the cell carries no tooltip of its own");
        OneLineWords.TipAt(arranged, wrap.Bounds.X + wrap.Bounds.Width / 2f, wrap.Bounds.Y + wrap.Bounds.Height / 2f).ShouldBe(own, "the caller's hover text is what the words show");
    }

    /// <summary>LinkedThing.Chip, a caller whose hover is not the bare line: over its words the pointer reads the chip's text and its open line.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AChipsWordsShowItsTextAndItsOpenLineOnHover(bool wide)
    {
        var title = "Wrapped prose ignores its vertical alignment on a line over eighty characters, so an org's long count sits above the name's middle";
        var white = new RGBAColor32(255, 255, 255, 255);
        var chip = LinkedThing.Chip("design-link", "DSN-12", title, "planned", white, white, white, "Open the design", _ => { }, wide: wide);
        var arranged = Arrange(chip, 2000f, CellHeight);
        var wrap = arranged.Single(a => a.Node is Layout.Node.Wrap);
        OneLineWords.TipAt(arranged, wrap.Bounds.X + wrap.Bounds.Width / 2f, wrap.Bounds.Y + wrap.Bounds.Height / 2f)
            .ShouldBe($"{LinkedThing.Text("DSN-12", title, "planned")}\nOpen the design");
    }

    [Fact]
    public void NearAndNearIsTheBareCappedWrapAsBefore()
    {
        var node = WrappedProse.OneLine(Long, Size, new RGBAColor32(255, 255, 255, 255));
        var wrap = node.ShouldBeOfType<Layout.Node.Wrap>();
        wrap.MaxLines.ShouldBe(1);
        wrap.Tooltip.ShouldBe(Long);
    }
}
