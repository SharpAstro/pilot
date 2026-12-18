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
        wrap.Node.Tooltip.ShouldBe(Long);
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

    [Fact]
    public void NearAndNearIsTheBareCappedWrapAsBefore()
    {
        var node = WrappedProse.OneLine(Long, Size, new RGBAColor32(255, 255, 255, 255));
        var wrap = node.ShouldBeOfType<Layout.Node.Wrap>();
        wrap.MaxLines.ShouldBe(1);
        wrap.Tooltip.ShouldBe(Long);
    }
}
