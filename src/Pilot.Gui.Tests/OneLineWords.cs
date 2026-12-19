using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Shouldly;

namespace Pilot.Gui.Tests;

/// <summary>
/// PIL1696: reading a <c>WrappedProse.OneLine</c> line in an arranged tree. Its words form carries the whole text as the tooltip of the cell it returns
/// (the bare wrap for Near and Near, else the stack around the wrap, spacers included), never of the wrap inside, so a test finds the cell by its
/// tooltip and the words inside it by their bounds.
/// </summary>
internal static class OneLineWords
{
    /// <summary>The tooltip the pointer at (<paramref name="x"/>, <paramref name="y"/>) shows: the innermost node under it with one (WholeOnHover).</summary>
    public static string? TipAt(IReadOnlyList<Layout.ArrangedNode<float>> arranged, float x, float y) =>
        arranged.Select((a, i) => (a, i))
            .Where(p => p.a.Node.Tooltip is not null && Holds(p.a.Bounds, x, y))
            .OrderBy(p => p.a.Bounds.Width * p.a.Bounds.Height).ThenByDescending(p => p.i)
            .Select(p => p.a.Node.Tooltip).FirstOrDefault();

    /// <summary>The one-line wrap drawn inside <paramref name="cell"/>, the cell itself when it is the bare wrap.</summary>
    public static Layout.ArrangedNode<float> WrapIn(IReadOnlyList<Layout.ArrangedNode<float>> arranged, Layout.ArrangedNode<float> cell, string label)
    {
        var wraps = arranged.Where(a => a.Node is Layout.Node.Wrap { MaxLines: 1 } && Inside(a.Bounds, cell.Bounds)).ToList();
        wraps.Count.ShouldBe(1, $"{label}: one capped wrap inside the line's cell");
        return wraps[0];
    }

    /// <summary>The first word leaf drawn inside <paramref name="wrap"/>: the text a person sees, at its own height.</summary>
    public static Rect<float> FirstWord(IReadOnlyList<Layout.ArrangedNode<float>> arranged, Layout.ArrangedNode<float> wrap, string label)
    {
        var words = arranged.Where(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text } && Inside(a.Bounds, wrap.Bounds)).OrderBy(a => a.Bounds.X).ToList();
        words.ShouldNotBeEmpty($"{label}: the wrap draws its words");
        return words[0].Bounds;
    }

    private static bool Holds(Rect<float> r, float x, float y) => x >= r.X && x <= r.X + r.Width && y >= r.Y && y <= r.Y + r.Height;

    private static bool Inside(Rect<float> inner, Rect<float> outer) =>
        inner.X >= outer.X - 0.5f && inner.Y >= outer.Y - 0.5f && inner.X + inner.Width <= outer.X + outer.Width + 0.5f && inner.Y + inner.Height <= outer.Y + outer.Height + 0.5f;
}
