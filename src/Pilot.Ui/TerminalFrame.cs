using System.Collections.Immutable;
using DIR.Lib;
using Pilot.Contracts;

namespace Pilot.Ui;

/// <summary>
/// pilot-tui's whole frame: the page bar's row above the page, and the cards panel beside the page when there is one. Program.cs
/// arranges this tree each frame, and the tests arrange the same one, so what a test checks is what the terminal gets.
/// </summary>
internal static class TerminalFrame
{
    /// <summary>The fewest columns at which the cards panel stands beside the page.</summary>
    public const int CardsPanelColumns = 120;

    /// <summary>The columns the page itself has: the terminal's, less the cards panel's (design units, 8 to a column) when it stands beside the page.</summary>
    public static int PageColumns(int columns, bool cardsShown)
        => cardsShown ? columns - (int)Math.Ceiling(CardsView<RgbaImage>.Width / 8f) : columns;

    /// <summary>The columns the edge strip reserves (#1421): its <see cref="NotificationsHost.StripWidth"/> design units, 8 to a column.</summary>
    public static int StripColumns => (int)Math.Ceiling(NotificationsHost.StripWidth / 8f);

    /// <summary>The columns the page has with the For you bar: the terminal's less the bar's when it is docked, and less the strip's when it is not (collapsed or open over the page, where the strip's column is reserved).</summary>
    public static int PageColumnsWithBar(int columns, bool docked = false) => docked ? columns - (int)Math.Ceiling(CardsView<RgbaImage>.Width / 8f) : NotificationsHost.TerminalRoom(columns) >= NotificationsHost.MinPageUnits ? columns - StripColumns : columns;

    /// <summary>
    /// The columns the page has as <see cref="NotificationsHost.Frame"/> lays it out: unpinned, the columns less the strip's; pinned with the bar shown,
    /// the columns less the bar's; pinned with nothing to show (the Notifications page, or no cards), every column, since a docked bar then draws no strip.
    /// </summary>
    public static int PageColumnsWithBar(int columns, bool pinned, bool shown) => !pinned ? PageColumnsWithBar(columns) : shown ? PageColumnsWithBar(columns, true) : columns;

    /// <summary>
    /// The frame's tree.<paramref name="cards"/> is the cards panel's tree, or null for none (a narrow terminal, nothing to show).
    /// </summary>
    public static Layout.Node Tree(Layout.Node rail, Layout.Node page, Layout.Node? cards, (NotificationsHost Host, PilotPage Shown)? bar = null)
    {
        if (bar is { } withBar)
        {
            // The For you bar (PIL1184): the page takes the row less the edge strip's column (the page shown sets the toast rule), and the cards panel is laid over its right side and the strip
            // while the bar is open over the page, or beside it while docked (the page is then the width that is left).
            return Layout.Builder.VStack(rail, withBar.Host.Frame(page, cards, withBar.Shown).HStar()).Bg(Palette.Current.Ground).Stretch();
        }
        // The panel takes 38 columns (the GUI's 300 units) beside the page.
        var beside = cards is not null
            ? Layout.Builder.HStack(page.WStar(), cards.WFixed(CardsView<RgbaImage>.Width)).Stretch()
            : page;
        // The bar takes the row above the page, as the page needs the width: one row (its RowH), and the page the rest.
        return Layout.Builder.VStack(rail, beside.HStar()).Bg(Palette.Current.Ground).Stretch();
    }

    /// <summary>
    /// The frame as the terminal paints it: <see cref="Tree"/> arranged in the <paramref name="columns"/> by <paramref name="rows"/> grid and
    /// cropped by <see cref="Clip"/>, the open attachment <paramref name="viewer"/> over all of it (the one declaration the GUI paints too), and the router's due <paramref name="tooltip"/> (cell coordinates) arranged last, so it paints over the page and the panel, as the GUI's tooltip layer does. It is added after the crop and registers no region, so the hit test is unchanged. Program.cs paints this result and the wireframe sweep judges it, so a test arranges exactly what the
    /// terminal draws. <paramref name="measure"/> is Console.Lib's CellMeasureContext.PixelAuthored, which Pilot.Ui does not hold.
    /// </summary>
    public static ImmutableArray<Layout.ArrangedNode<int>> Build(Layout.Node rail, Layout.Node page, Layout.Node? cards, int columns, int rows, Layout.IMeasureContext<int> measure, TooltipRequest? tooltip = null, (NotificationsHost Host, PilotPage Shown)? bar = null, Layout.Node? viewer = null)
    {
        var window = new Rect<int>(0, 0, columns, rows);
        if (bar is { } sized)
        {
            // A cell is 8 design units wide; a docked bar that would leave the page too narrow is drawn over it.
            sized.Host.RoomUnits = NotificationsHost.TerminalRoom(columns);
        }
        var frame = Clip(Layout.Engine.Arrange(Tree(rail, page, cards, bar), window, measure));
        // An open attachment viewer covers the whole terminal, after the crop and before the tooltip; it registers its close region, so a click anywhere hits it.
        if (viewer is not null)
        {
            frame = frame.AddRange(Layout.Engine.Arrange(viewer, window, measure));
        }
        return Plain(tooltip is { } due ? frame.AddRange(Layout.Engine.Arrange(TooltipLayer<RgbaImage>.Tree(due), window, measure)) : frame);
    }

    // The frame as a terminal may have it. Most of its texts were written elsewhere, on GitHub, by a session or on another machine, and there are characters that a terminal acts on in place of showing them: they are left out
    // (PlainText.Row). A link is told to the terminal, which opens it by itself: only one to a web page or to a page of pilot's is (Told). Any other is a button here, and its click is answered by pilot as before.
    private static ImmutableArray<Layout.ArrangedNode<int>> Plain(ImmutableArray<Layout.ArrangedNode<int>> frame)
    {
        ImmutableArray<Layout.ArrangedNode<int>>.Builder? plain = null;
        for (var i = 0; i < frame.Length; i++)
        {
            var node = frame[i].Node;
            if (node is Layout.Node.Leaf { Content: Layout.Content.Text text } leaf && PlainText.Row(text.Value) is var words && !ReferenceEquals(words, text.Value))
            {
                node = leaf with { Content = text with { Value = words } };
            }
            // A field is what the keyboard and the caret know it by, so what it was filled with is made plain in it. It has one row, and nobody types a line end into it here: Enter sends it.
            if (node is Layout.Node.Leaf { Content: Layout.Content.TextInput { State: var field } })
            {
                var (value, placeholder) = (field.Text, field.Placeholder);
                if (PlainText.Field(value) is var typed && !ReferenceEquals(typed, value))
                {
                    field.Text = typed;
                }
                field.Placeholder = PlainText.Row(placeholder);
            }
            if (node.Hit is HitResult.LinkHit { Url: var url } && Told(url) is var told && told != url)
            {
                node = node with { Hit = told is null ? new HitResult.ButtonHit("link:" + PlainText.Row(url)) : new HitResult.LinkHit(told) };
            }
            if (!ReferenceEquals(node, frame[i].Node))
            {
                (plain ??= frame.ToBuilder())[i] = frame[i] with { Node = node };
            }
        }
        return plain?.ToImmutable() ?? frame;
    }

    private static string? Told(string url) => url.StartsWith($"{ToastLink.Scheme}://", StringComparison.Ordinal) ? PlainText.Row(url) : WebLink.Of(url);

    /// <summary>
    /// Paints the arranged frame. The terminal's caret is sticky state (a parked caret stays at its cell until withdrawn), and
    /// CellLayout.Paint parks it only for a focused field it paints. So each frame withdraws the caret first and states it afresh from
    /// its own rects: the caret follows its field when the page moved, and is hidden when the field is not painted (scrolled out,
    /// clipped, or on another page), instead of staying where an earlier frame left it. Pilot.Ui holds no Console.Lib, so the viewport's
    /// HideCaret and CellLayout.Paint come in as actions.
    /// </summary>
    public static void Paint(Action hideCaret, Action paint)
    {
        hideCaret();
        paint();
    }

    /// <summary>
    /// The arranged tree with every node cropped, or dropped, to the rect it belongs in: a node under a scroll container stays inside the
    /// container's bounds, and the page and the cards panel stay inside their own (the frame's children, depth 2). A node wholly outside
    /// its clip is dropped with its subtree; a text leaf only partly inside is dropped too, as cropping its rect would wrap it again.
    /// A node only partly inside a Scroll container's clip keeps its arranged bounds: Console.Lib's CellLayout.Paint and CellInputSurface
    /// clip to the viewport themselves, so a cut card runs on past the edge and is not closed with a border at the cut, and Console.Lib's
    /// rules see the cut. Anything only partly inside the page's or panel's clip (not a Scroll) is still cropped. The intersection is what
    /// the children are clipped against either way.
    /// </summary>
    public static ImmutableArray<Layout.ArrangedNode<int>> Clip(ImmutableArray<Layout.ArrangedNode<int>> arranged)
    {
        var result = ImmutableArray.CreateBuilder<Layout.ArrangedNode<int>>(arranged.Length);
        var clips = new Stack<(int Depth, Rect<int> Clip, bool Scroll)>();
        var droppedAt = int.MaxValue;
        foreach (var a in arranged)
        {
            if (a.Depth > droppedAt)
            {
                continue;
            }
            droppedAt = int.MaxValue;
            while (clips.Count > 0 && clips.Peek().Depth >= a.Depth)
            {
                clips.Pop();
            }
            var b = a.Bounds;
            // What this node's children are clipped against: its bounds cut to the clip; the arranged bounds are what it keeps under a Scroll clip.
            var clipped = b;
            if (clips.Count > 0)
            {
                var (_, c, fromScroll) = clips.Peek();
                var x0 = Math.Max(b.X, c.X);
                var y0 = Math.Max(b.Y, c.Y);
                var x1 = Math.Min(b.X + b.Width, c.X + c.Width);
                var y1 = Math.Min(b.Y + b.Height, c.Y + c.Height);
                var empty = x1 <= x0 || y1 <= y0;
                var cropped = !empty && (x0 != b.X || y0 != b.Y || x1 - x0 != b.Width || y1 - y0 != b.Height);
                if (empty || (cropped && a.Node is Layout.Node.Leaf { Content: Layout.Content.Text }))
                {
                    droppedAt = a.Depth;
                    continue;
                }
                if (cropped)
                {
                    clipped = new Rect<int>(x0, y0, x1 - x0, y1 - y0);
                    if (!fromScroll)
                    {
                        b = clipped;
                    }
                }
            }
            result.Add(a with { Bounds = b });
            if (a.Node.Scroll is not null || a.Depth == 2)
            {
                clips.Push((a.Depth, clipped, a.Node.Scroll is not null));
            }
        }
        return result.ToImmutable();
    }
}
