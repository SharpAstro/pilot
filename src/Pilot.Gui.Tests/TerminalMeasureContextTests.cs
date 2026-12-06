using Console.Lib;
using DIR.Lib;
using Pilot.Ui;
using Shouldly;
using Xunit;
using Layout = DIR.Lib.Layout;

namespace Pilot.Gui.Tests;

/// <summary>
/// pilot #1715 (SharpAstro/DIR.Lib#386): pilot-tui's cell context answers <c>IsCellGrid</c> true through the interface, so DIR.Lib's
/// Segmented takes its one-row cell form. A Console.Lib built before the member existed answers false and the bar arranges 0 rows high.
/// </summary>
public class TerminalMeasureContextTests
{
    private enum M { A, B }

    public static TheoryData<string> Contexts() => ["PixelAuthored", "CellAuthored"];

    private static Layout.IMeasureContext<int> Context(string name)
        => name == "PixelAuthored" ? CellMeasureContext.PixelAuthored : CellMeasureContext.CellAuthored;

    [Theory]
    [MemberData(nameof(Contexts))]
    public void The_cell_context_is_a_cell_grid_through_the_interface(string name)
        => Context(name).IsCellGrid.ShouldBeTrue();

    [Fact]
    public void An_accent_Segmented_arranges_one_row_high_under_PixelAuthored()
    {
        Layout.ButtonGroupOption<M>[] options = [new(M.A, "In play"), new(M.B, "Everything")];
        var tree = Layout.Builder.Segmented<M>(options, M.A, _ => { }, UiThemes.Current, new Layout.ListCursor(), "m", Layout.SegmentedLook.Accent, null, false, 12f);
        var arranged = Layout.Engine.Arrange(Layout.Builder.HStack(tree), new Rect<int>(0, 0, 100, 5), CellMeasureContext.PixelAuthored).ToList();

        arranged.First(n => ReferenceEquals(n.Node, tree.CellForm ?? tree)).Bounds.Height.ShouldBe(1);
        var texts = arranged.Where(n => n.Node is Layout.Node.Leaf { Content: Layout.Content.Text }).ToList();
        texts.Count.ShouldBe(2);
        texts.ShouldAllBe(n => n.Bounds.Width > 0 && n.Bounds.Height == 1);
        var hits = arranged.Where(n => n.Node.Hit is Layout.HitResult.ListItemHit).ToList();
        hits.Count.ShouldBe(2);
        hits.ShouldAllBe(n => n.Bounds.Width > 0 && n.Bounds.Height == 1);
    }
}
