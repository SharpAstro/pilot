using System.Collections.Immutable;
using DIR.Lib;
using Shouldly;
using Xunit;
using Layout = DIR.Lib.Layout;

namespace Pilot.Gui.Tests;

/// <summary>
/// <see cref="TextOverlap.Faults"/> compares only the leaves that can meet vertically (ordered by their top edge). It must find the same
/// faults, in the same order, as comparing every pair: the card names the first. The plain comparison is kept here, in the test.
/// </summary>
public sealed class TextOverlapPairsTests
{
    private static readonly RGBAColor32 Opaque = new(10, 10, 10, 255);
    private static readonly RGBAColor32 Glass = new(10, 10, 10, 128);

    // What the generator knows about a leaf it placed: enough to run the plain every-pair comparison with no help from the code under test.
    private sealed record Placed(string Text, Rect<float> Bounds, int Scroll, Rect<float> Visible, List<Rect<float>> Covers);

    private static Layout.ArrangedNode<float> At(Layout.Node node, Rect<float> r, int depth) => new(node, r) { Depth = depth };

    private static Rect<float> Intersect(Rect<float> a, Rect<float> b)
    {
        var x = Math.Max(a.X, b.X);
        var y = Math.Max(a.Y, b.Y);
        var right = Math.Min(a.X + a.Width, b.X + b.Width);
        var bottom = Math.Min(a.Y + a.Height, b.Y + b.Height);
        return new Rect<float>(x, y, Math.Max(0f, right - x), Math.Max(0f, bottom - y));
    }

    private static bool Inside(Rect<float> area, Rect<float> c, float tol) =>
        area.X >= c.X - tol && area.Y >= c.Y - tol && area.X + area.Width <= c.X + c.Width + tol && area.Y + area.Height <= c.Y + c.Height + tol;

    // The plain comparison: every pair, in (a, b) order.
    private static List<(string A, string B)> EveryPair(List<Placed> leaves, float tol)
    {
        var found = new List<(string, string)>();
        for (var a = 0; a < leaves.Count; a++)
        {
            for (var b = a + 1; b < leaves.Count; b++)
            {
                var same = leaves[a].Scroll == leaves[b].Scroll;
                var (ra, rb) = same ? (leaves[a].Bounds, leaves[b].Bounds) : (leaves[a].Visible, leaves[b].Visible);
                if (ra.Width <= 0 || ra.Height <= 0 || rb.Width <= 0 || rb.Height <= 0)
                {
                    continue;
                }

                if (ra.X < rb.X + rb.Width - tol && rb.X < ra.X + ra.Width - tol && ra.Y < rb.Y + rb.Height - tol && rb.Y < ra.Y + ra.Height - tol)
                {
                    var meet = Intersect(ra, rb);
                    if (leaves[a].Covers.Any(c => Inside(meet, c, tol)) || leaves[b].Covers.Any(c => Inside(meet, c, tol)))
                    {
                        continue;
                    }

                    found.Add((leaves[a].Text, leaves[b].Text));
                }
            }
        }

        return found;
    }

    // A page of sections in a column-less 1000 x 1000 root: plain leaves, a scroll with its rows, or an overlay with a base and a top layer
    // (opaque, glass or none). Positions are on a 10 px grid, so edges touch, meet within the tolerance, and share whole rows.
    private static (ImmutableArray<Layout.ArrangedNode<float>> Arranged, List<Placed> Leaves) Generate(int seed)
    {
        var random = new Random(seed);
        var root = new Rect<float>(0, 0, 1000, 1000);
        var arranged = new List<Layout.ArrangedNode<float>> { At(Layout.Builder.Spacer(), root, 0) };
        var leaves = new List<Placed>();
        var count = 0;

        Rect<float> Cell(float left, float top, float span) =>
            new(left + (random.Next(0, (int)span / 10) * 10), top + (random.Next(0, (int)span / 10) * 10), random.Next(1, 7) * 10 + (random.Next(0, 2) == 0 ? 0 : 5), random.Next(1, 4) * 10);

        Placed Leaf(int depth, Rect<float> r, int scroll, Rect<float> shown)
        {
            var text = $"t{count++}";
            arranged.Add(At(Layout.Builder.Text(text, 12f, Opaque), r, depth));
            var placed = new Placed(text, r, scroll, Intersect(r, shown), []);
            leaves.Add(placed);
            return placed;
        }

        for (var section = 0; section < 12; section++)
        {
            var left = random.Next(0, 6) * 100f;
            var top = random.Next(0, 6) * 100f;
            switch (random.Next(0, 3))
            {
                case 0:
                    for (var i = random.Next(5, 40); i > 0; i--)
                    {
                        Leaf(1, Cell(left, top, 400), -1, root);
                    }
                    break;
                case 1:
                {
                    var view = new Rect<float>(left, top, random.Next(10, 30) * 10, random.Next(10, 30) * 10);
                    var index = arranged.Count;
                    arranged.Add(At(Layout.Builder.VStack([]).WithScroll(new ListScrollController()), view, 1));
                    for (var i = random.Next(5, 40); i > 0; i--)
                    {
                        // Rows run past the viewport as a scrolled list's do.
                        Leaf(2, Cell(left, top - 100, 500), index, Intersect(view, root));
                    }
                    break;
                }
                default:
                {
                    arranged.Add(At(Layout.Builder.Overlay(Layout.Builder.Spacer(), Layout.Builder.Spacer()), new Rect<float>(left, top, 500, 500), 1));
                    arranged.Add(At(Layout.Builder.Spacer(), new Rect<float>(left, top, 500, 500), 2));
                    var baseLeaves = new List<Placed>();
                    for (var i = random.Next(5, 30); i > 0; i--)
                    {
                        baseLeaves.Add(Leaf(3, Cell(left, top, 400), -1, root));
                    }
                    var kind = random.Next(0, 3);
                    var card = new Rect<float>(left + random.Next(0, 3) * 50, top + random.Next(0, 3) * 50, random.Next(5, 20) * 10, random.Next(5, 20) * 10);
                    var topNode = Layout.Builder.Spacer();
                    if (kind < 2)
                    {
                        topNode = topNode.Bg(kind == 0 ? Opaque : Glass);
                    }
                    arranged.Add(At(topNode, card, 2));
                    if (kind == 0)
                    {
                        foreach (var l in baseLeaves.Where(l => Intersect(card, l.Bounds) is { Width: > 0, Height: > 0 }))
                        {
                            l.Covers.Add(card);
                        }
                    }
                    for (var i = random.Next(0, 8); i > 0; i--)
                    {
                        Leaf(3, Cell(card.X, card.Y, 100), -1, root);
                    }
                    break;
                }
            }
        }

        return ([.. arranged], leaves);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    public void TheFaultsAreThoseOfComparingEveryPairInTheSameOrder(int seed)
    {
        var (arranged, leaves) = Generate(seed);
        var expected = EveryPair(leaves, TextOverlap.Tolerance);
        var overlaps = TextOverlap.Faults(arranged).Where(f => f.Kind == TextFaultKind.Overlap).Select(f => (f.Text, B: f.Other ?? "")).ToList();

        expected.Count.ShouldBeGreaterThan(0, "the generated page has overlaps to find");
        overlaps.ShouldBe(expected, $"seed {seed}");
    }

    [Fact]
    public void TheGeneratedPagesHaveCoveredAndScrolledLeavesAmongTheirFaults()
    {
        // Not vacuous: across the seeds a cover hides a pair and a scroll's visible part decides one.
        var covered = 0;
        var scrolled = 0;
        for (var seed = 1; seed <= 8; seed++)
        {
            var (_, leaves) = Generate(seed);
            covered += leaves.Count(l => l.Covers.Count > 0);
            scrolled += leaves.Count(l => l.Scroll >= 0 && !l.Visible.Equals(l.Bounds));
        }

        covered.ShouldBeGreaterThan(0);
        scrolled.ShouldBeGreaterThan(0);
    }

    [Fact]
    public void TouchingEdgesAndTheToleranceAreNotOverlaps()
    {
        ImmutableArray<Layout.ArrangedNode<float>> Page(float second) =>
        [
            At(Layout.Builder.Spacer(), new Rect<float>(0, 0, 200, 200), 0),
            At(Layout.Builder.Text("a", 12f, Opaque), new Rect<float>(0, 0, 50, 20), 1),
            At(Layout.Builder.Text("b", 12f, Opaque), new Rect<float>(0, second, 50, 20), 1),
        ];

        TextOverlap.Faults(Page(20f)).ShouldBeEmpty("b starts where a ends");
        TextOverlap.Faults(Page(19.6f)).ShouldBeEmpty("within the tolerance");
        TextOverlap.Faults(Page(19f)).Count.ShouldBe(1);
    }

    [Theory]
    [InlineData("transcript")]
    [InlineData("chat")]
    public async Task TheLongPageAt2880x1814IsReadWhole(string page)
    {
        // The page's text leaves at the size of #307's window: the check's bound holds them all, with room.
        using var prepared = await PageTextOverlapTests.Prepare(page, "long", 2880, 1.5f, height: 1814);
        var ctx = new PixelMeasureContext<RgbaImage>(prepared.Renderer, SessionsCapture.FontPath, 1.5f);
        var arranged = Layout.Engine.Arrange(prepared.Tree, prepared.Rect, ctx);
        var leaves = arranged.Count(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text { Value.Length: > 0 } t } && !string.IsNullOrWhiteSpace(t.Value));
        // A quarter of the bound spare: the long chat has about 1900, against 4000.
        leaves.ShouldBeLessThan(LiveTextCheck.MaxLeaves * 3 / 4, $"{page}: the live check reads every text leaf, with room");
    }
}
