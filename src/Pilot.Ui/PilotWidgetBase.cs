using System.Collections.Immutable;
using DIR.Lib;

namespace Pilot.Ui;

/// <summary>
/// What every page's widget stands on: DIR.Lib's <see cref="PixelWidgetBase{TSurface}"/>, with the one hook the live text check
/// reads (<see cref="Arranged"/>): the page's arranged nodes, as <c>RenderLayout</c> arranged them and before it painted them.
/// </summary>
internal abstract class PilotWidgetBase<TSurface> : PixelWidgetBase<TSurface>
{
    protected PilotWidgetBase(Renderer<TSurface> renderer) : base(renderer)
    {
        ListCursor.Moved += CursorMoved;
    }

    /// <summary>Picks the window's palette for the frame or tree about to be built, and sets this renderer's colour glyph tint with it (<see cref="Palette.Use{T}(NightSwitch?, Renderer{T})"/>), so a view drawn alone at night draws as in the window.</summary>
    protected void UsePalette(NightSwitch? night) => Palette.Use(night, Renderer);

    /// <summary>
    /// The UI face, and the bold one beside it (<see cref="BoldFaceOf"/>) for the runs a page marks bold: without it DIR.Lib draws them in the
    /// regular face, and a bold label looks like its explanation (#953).
    /// </summary>
    public override string FontPath
    {
        get => base.FontPath;
        set
        {
            base.FontPath = value;
            Ui.BoldFontPath = BoldFaceOf(value);
            FontFallback = WindowFonts.Resolver(value, EmojiFontPath);
        }
    }

    /// <summary>The emoji face, kept with <see cref="FontPath"/> and the machine's own faces as the one fallback resolver of the window's faces (<see cref="WindowFonts"/>), so a view built alone draws as in the window.</summary>
    public override string? EmojiFontPath
    {
        get => base.EmojiFontPath;
        set
        {
            base.EmojiFontPath = value;
            FontFallback = WindowFonts.Resolver(FontPath, value);
        }
    }

    /// <summary>The bold face shipped beside <paramref name="fontPath"/> (<c>DejaVuSans-Bold.ttf</c> beside <c>DejaVuSans.ttf</c>), or null when there is none.</summary>
    internal static string? BoldFaceOf(string? fontPath) =>
        fontPath is { Length: > 0 } && Path.ChangeExtension(fontPath, null) + "-Bold" + Path.GetExtension(fontPath) is var bold && File.Exists(bold) ? bold : null;

    /// <summary>The lists the page scrolls; a view names them so a cell host can take their scroll bars away.</summary>
    protected virtual IEnumerable<ListScrollController> PageScrolls => [];

    /// <summary>
    /// For a terminal, which draws no scroll bar: the engine still reserves 6 columns beside every overflowing list (Console.Lib's CellLayout says a cell host
    /// sets the mode to None), so rows were laid out for a page 6 columns wider than they had and their last cells lay past the list.
    /// </summary>
    internal void WithoutScrollBars()
    {
        foreach (var scroll in PageScrolls)
        {
            scroll.Mode = ScrollBarMode.None;
        }
    }

    /// <summary>Gives <paramref name="scrolls"/> the current palette's scroll bar: its <see cref="Palette.Track"/> under its <see cref="Palette.Faint"/> thumb.</summary>
    internal static void PaintScrollBars(IEnumerable<ListScrollController> scrolls)
    {
        var palette = Palette.Current;
        foreach (var scroll in scrolls)
        {
            scroll.TrackColor = palette.Track;
            scroll.ThumbColor = palette.Faint;
        }
    }

    /// <summary>Whether <see cref="TextWidth"/> measures with the real font; a page may narrow it; the default is a font alone.</summary>
    protected virtual bool CanMeasure => !string.IsNullOrEmpty(FontPath);

    /// <summary>Starts the frame's text-width memo over; a page calls it where it builds its tree.</summary>
    protected void ResetTextWidth() => _measured = null;

    // A text's width in design units: measured with the font the page draws with, or a guess where there is none (a terminal, before a first render).
    // One measure context and one memo a frame (Tree starts them over), not a context per row: the same text at the same size is measured once.
    private Func<string, float, float>? _measured;

    protected Func<string, float, float> TextWidth()
    {
        if (_measured is { } cached)
        {
            return cached;
        }
        if (!CanMeasure || string.IsNullOrEmpty(FontPath))
        {
            return _measured = (text, size) => text.Length * size * 0.6f;
        }
        var context = MeasureContext();
        var scale = Scale.X <= 0f ? 1f : Scale.X;
        var memo = new Dictionary<(string, float), float>();
        return _measured = (text, size) =>
        {
            if (!memo.TryGetValue((text, size), out var width))
            {
                memo[(text, size)] = width = context.MeasureText(text, size).Width / scale;
            }
            return width;
        };
    }

    /// <summary>Where the window paints what repaints alone (the update light, here); set by the chrome, null where nobody looks (a terminal, a test).</summary>
    internal PaintedBoxes? Boxes { get; set; }

    /// <summary>Told the arranged nodes each time the page is rendered (the chrome's <see cref="LiveTextCheck"/>); null when nobody looks.</summary>
    public Action<ImmutableArray<Layout.ArrangedNode<float>>>? Arranged { get; set; }

    // Hides the base's call every page's Render makes, so each one reports its arrangement without a line of its own.
    protected new ImmutableArray<Layout.ArrangedNode<float>> RenderLayout(Layout.Node root, RectF32 bounds, string? fontPath = null,
        DesignScale? scale = null, Action<Layout.Content.Fill, RectF32>? drawFill = null)
    {
        // The engine draws a list's scroll bar in the controller's colours, which default to DIR.Lib's blue-greys: every page's bars take the
        // palette in front instead, so Night's are red on black like the rest of it (#406, #1484). Set on each paint, as the Night switch flips live.
        PaintScrollBars(PageScrolls);
        // The selection's Fill leaf (WithPageSelection, which lays the base's WithSelection) is painted by PaintLayout itself, after the text it covers.
        // Arrange and paint apart, as the base's RenderLayout does them over one measure context, so the frame's stages can tell them.
        var context = MeasureContext(fontPath, scale);
        var stages = FrameStages.Current;
        var t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        var arranged = ArrangeLayout(root, bounds, context);
        var t1 = System.Diagnostics.Stopwatch.GetTimestamp();
        PaintLayout(arranged, context, drawFill);
        stages?.Layout(System.Diagnostics.Stopwatch.GetElapsedTime(t0, t1), System.Diagnostics.Stopwatch.GetElapsedTime(t1));
        Arranged?.Invoke(arranged);
        Boxes?.TakeHeader(arranged);
        return arranged;
    }

    /// <summary>
    /// <see cref="RenderLayout(Layout.Node, RectF32, string?, DesignScale?, Action{Layout.Content.Fill, RectF32}?)"/> for a page whose tree
    /// follows its own arrangement (the cards panel's ▸ more goes under the texts the engine cut): <paramref name="settle"/> reads the
    /// arrangement and answers a tree built from what it read, or null when nothing changed. A rebuilt tree is arranged in its place, once,
    /// and only then is the page painted, once: no frame shows the unsettled tree, and nothing is painted twice.
    /// </summary>
    protected ImmutableArray<Layout.ArrangedNode<float>> RenderSettled(Layout.Node root, RectF32 bounds,
        Func<ImmutableArray<Layout.ArrangedNode<float>>, Layout.Node?> settle, Action<Layout.Content.Fill, RectF32>? drawFill = null)
    {
        PaintScrollBars(PageScrolls);
        // One context for every half, as the base's RenderLayout threads one through both: measure and paint cannot drift.
        var context = MeasureContext();
        var arranged = ArrangeLayout(root, bounds, context);
        if (settle(arranged) is { } settled)
        {
            arranged = ArrangeLayout(settled, bounds, context);
        }
        PaintLayout(arranged, context, drawFill);
        Arranged?.Invoke(arranged);
        Boxes?.TakeHeader(arranged);
        return arranged;
    }

    /// <summary>
    /// <see cref="RenderSettled"/> for a chrome part whose arranged tree is kept (<see cref="KeptPart{TKey}"/>, PIL1443): the tree is built, settled and arranged
    /// only when <paramref name="key"/> (with the bounds, the scale, the font and the palette) is not the kept one, and painted from the kept arrangement every frame,
    /// so its regions and its hover register as they do for a built one. <paramref name="keepable"/> false builds this frame and keeps nothing.
    /// </summary>
    protected ImmutableArray<Layout.ArrangedNode<float>> RenderKept<TKey>(KeptPart<TKey> part, in TKey key, bool keepable, RectF32 bounds,
        Func<Layout.Node> tree, Func<ImmutableArray<Layout.ArrangedNode<float>>, Layout.Node?>? settle = null, Action<Layout.Content.Fill, RectF32>? drawFill = null)
        where TKey : struct, IEquatable<TKey>
    {
        PaintScrollBars(PageScrolls);
        var context = MeasureContext();
        var stages = FrameStages.Current;
        var t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        var arranged = part.Get(key, keepable, bounds, Scale, FontPath, () =>
        {
            var built = ArrangeLayout(tree(), bounds, context);
            return settle?.Invoke(built) is { } settled ? ArrangeLayout(settled, bounds, context) : built;
        });
        var t1 = System.Diagnostics.Stopwatch.GetTimestamp();
        PaintLayout(arranged, context, drawFill);
        stages?.Layout(System.Diagnostics.Stopwatch.GetElapsedTime(t0, t1), System.Diagnostics.Stopwatch.GetElapsedTime(t1));
        Arranged?.Invoke(arranged);
        Boxes?.TakeHeader(arranged);
        return arranged;
    }

    /// <summary>
    /// The page's own list cursor (declared on its rows with <c>Node.ListOf</c>) moved onto row <paramref name="index"/>, by a key or a
    /// click: a page that remembers its selection by more than the index takes it here. Nothing by default.
    /// </summary>
    protected virtual void CursorMoved(int index) { }

    // The hit under the pointer as the last paint found it, which the next frame is built with.
    private HitResult? _hoveredHit;

    /// <summary>
    /// Whether the link whose hit is <paramref name="hit"/> has the pointer on any of its words, as the last paint found it: a wrapped link
    /// lights all its words together (the base lights only the rect under the pointer, one word). Settles one frame after the pointer moves.
    /// </summary>
    internal bool IsHovered(HitResult hit) => _hoveredHit is { } over && over.Equals(hit);

    /// <summary>
    /// Records the hit under the pointer, asked at the end of a render (the hit regions are this frame's only then); when it differs from the
    /// one the frame was built with, <paramref name="redraw"/> asks one more frame, which is built with it. One redraw per change, never a loop.
    /// </summary>
    protected void NoteHover(Action? redraw)
    {
        var now = Pointer is { } p ? HitTest(p.X, p.Y) : null;
        if (Equals(now, _hoveredHit))
        {
            return;
        }
        _hoveredHit = now;
        redraw?.Invoke();
    }

    /// <summary>
    /// The room's height in design units as the last <c>Render</c> had it (null before the first, and in a terminal): a page shorter than
    /// <see cref="ShortPageHeight"/> is laid out that tall and scrolls (<see cref="WhenShort"/>).
    /// </summary>
    internal float? PageHeight { get; set; }

    /// <summary>The least height a page is laid out in: its header (which wraps onto many lines at a narrow width) and a body of some use. A window shorter than this scrolls the page, as it does one too long.</summary>
    internal const float ShortPageHeight = 480f;

    private readonly ListScrollController _shortScroll = new() { Mode = ScrollBarMode.Interactive };

    /// <summary>How far a short window's page scroll (<see cref="WhenShort"/>) is moved, for a test to tell it from a scroll nested in it (#747).</summary>
    internal float ShortPageOffset => _shortScroll.Offset;

    /// <summary>Takes the height of the room <paramref name="bounds"/> the page is rendered in, for <see cref="WhenShort"/>; call it before building the tree.</summary>
    protected void NoteHeight(RectF32 bounds) => PageHeight = Scale.ToDesignY(bounds.Height);

    private readonly ListScrollController _headScroll = new() { Mode = ScrollBarMode.Interactive };

    /// <summary>The room the body under a <see cref="ScrollingHead"/> keeps while the window is short: the page's own foot (the chat's box) stays in view.</summary>
    protected float BodyFloor => PageHeight is { } height && height < ShortPageHeight ? 160f : 0f;

    /// <summary>
    /// <paramref name="head"/> (a page's top bar, which wraps onto many lines at a narrow width) as it is, or, where the room is shorter than
    /// <see cref="ShortPageHeight"/>, taking what it needs of the room but leaving the body <see cref="BodyFloor"/> and scrolling itself past that: for
    /// the page whose foot must stay in reach (a chat's box), where <see cref="WhenShort"/> would scroll the box away.
    /// </summary>
    protected Layout.Node ScrollingHead(Layout.Node head) =>
        PageHeight is { } height && height < ShortPageHeight
            ? Layout.Builder.VStack(head).WithScroll(_headScroll).WStar().HStarUpToContent()
            : head;

    /// <summary>
    /// <paramref name="page"/> as it is, or, where the room is shorter than <see cref="ShortPageHeight"/>, laid out that tall inside a scroll: the
    /// body the page's own scrolls share would otherwise be left no room and the text of the page lie past its foot, cut (the 500 px
    /// window of the text-overlap sweep). A taller window gets the page itself, so nothing changes there.
    /// </summary>
    protected Layout.Node WhenShort(Layout.Node page) =>
        PageHeight is { } height && height < ShortPageHeight
            ? Layout.Builder.VStack(page.HFixed(ShortPageHeight)).WithScroll(_shortScroll).Stretch()
            : page;

    // The text selected on the page is DIR.Lib's: PixelWidgetBase's Selection, WithSelection, SelectionKey, SelectionViewport and colours.
    // Pilot opts in (WithPageSelection calls the base's WithSelection) but routes the input itself, so which widget a press belongs to,
    // the Copied notice, the link menus and the chat box keeping the keyboard stay pilot's (HandleSelection here, PilotChrome.HandleSelection).

    /// <summary>
    /// Pilot routes a page's selection itself (HandleSelection, ahead of the router: it knows which widget a press belongs to, shows the
    /// Copied notice through the link menu and leaves the keyboard to the chat's box), so DIR.Lib's InputRouter must never drive it too.
    /// </summary>
    protected override bool SelectionRouted => false;

    /// <summary>The highlight's colour, read live from the palette in front so Night flips it.</summary>
    protected override RGBAColor32 SelectionBackground => Palette.Current.SelectionBg;

    /// <summary>The glyph colour drawn on the highlight, read live from the palette in front.</summary>
    protected override RGBAColor32 SelectionForeground => Palette.Current.SelectionText;

    /// <summary>Puts selected text on the clipboard: the view's own CopyText. Null where the host has no clipboard, and the page then selects nothing.</summary>
    internal virtual Action<string>? SelectionCopy => null;

    /// <summary>The view's link menu, which shows the "Copied" notice and the right-click Copy; null for a view with none (Ctrl+C then copies without a notice).</summary>
    internal virtual LinkMenu? SelectionLinks => null;

    /// <summary>Whether the page has text to select now (a flight's page only while it is open).</summary>
    internal virtual bool SelectionOn => SelectionCopy is not null;

    /// <summary>Whether a menu, wizard or viewer is up: their presses are theirs, and the selection lets go of them.</summary>
    internal virtual bool SelectionBlocked => SelectionLinks is { MenuItems.Count: > 0 };

    /// <summary>Lets go of the selected text: the page or panel it was made on was left.</summary>
    internal void ClearSelection() => Selection.Clear();

    /// <summary>Lets go of the selection and of an armed row press (the page was left, or the panel closed).</summary>
    internal void CancelSelection() => Selection.Cancel();

    /// <summary><paramref name="page"/> with the selection's Fill leaf laid over it, where the host has a clipboard to copy to; place it after the page's text and before the menus over it.</summary>
    protected Layout.Node WithPageSelection(Layout.Node page)
    {
        if (!SelectionOn)
        {
            return page;
        }
        if (SelectionLinks is { } links)
        {
            links.SelectedText ??= () => Selection.Text;
        }
        return base.WithSelection(page);
    }

    /// <summary>
    /// The page's selection, ahead of the router: a left drag over its text selects it, Ctrl+C and a right-click on the
    /// selection copy it through <see cref="SelectionCopy"/>. Never takes a press that is a button's, a link's, a field's or a
    /// scrollbar's, and lets go while a menu or the viewer is up (those presses are theirs). True for what it took.
    /// </summary>
    internal bool HandleSelection(InputEvent evt)
    {
        if (SelectionCopy is not { } copy || !SelectionOn || SelectionBlocked)
        {
            return false;
        }
        var links = SelectionLinks;
        switch (evt)
        {
            case InputEvent.KeyDown { Key: InputKey.C, Modifiers: InputModifier.Ctrl } when Selection.Text is { } text:
                if (links is not null)
                {
                    links.Copy(text, Selection.Pointer.X, Selection.Pointer.Y);
                }
                else
                {
                    copy(text);
                }
                return true;
            case InputEvent.MouseDown { Button: MouseButton.Right } right:
                // A link keeps its own menu (Copy URL, and Copy beside it); the selection's is for the text itself.
                if (links is null || !Selection.Contains(right.X, right.Y) || Under(right.X, right.Y, r => r is { OnContextMenu: not null }))
                {
                    return false;
                }
                links.OpenSelection(new PointerPress(right.X, right.Y, right.Button, right.Modifiers, right.ClickCount));
                return true;
            default:
                // A region that only carries a tooltip (plain chrome, no press role) is looked through to the region beneath it, so a
                // clickable row's own hit decides and the router gets the press (#1221). A region that is not plain chrome, or has
                // anything to do with a press, is not ours.
                return Selection.HandleInput(evt, (x, y) => !Under(x, y, r => r is not { Result: HitResult.ChromeHit } || TakesPress(r),
                    lookThrough: r => r is { Result: HitResult.ChromeHit } && !TakesPress(r)),
                    // A clickable list row (the topmost region once tooltip-only ones are looked through): a drag on its text selects the text.
                    (x, y) => Under(x, y, r => r is { Result: HitResult.ListItemHit },
                        lookThrough: r => r is { Result: HitResult.ChromeHit } && !TakesPress(r)));
        }
    }

    // Whether a region has anything to do with a press.
    private static bool TakesPress(ClickableRegion r) =>
        r is { OnPress: not null } or { OnActivate: not null } or { OnDoubleClick: not null } or { Opens: not null }
            or { Dismisses: not null } or { FocusOnOpen: true };

    // Whether the topmost region painted under the point is one the test holds for.
    // With lookThrough, the regions it holds for are skipped, so the topmost one beneath them decides.
    private bool Under(float x, float y, Func<ClickableRegion, bool> test, Func<ClickableRegion, bool>? lookThrough = null)
    {
        var regions = new List<ClickableRegion>();
        CollectPaintedRegions(regions);
        for (var i = regions.Count - 1; i >= 0; i--)
        {
            var r = regions[i];
            if (x >= r.X && x < r.X + r.Width && y >= r.Y && y < r.Y + r.Height)
            {
                if (lookThrough?.Invoke(r) == true)
                {
                    continue;
                }
                return test(r);
            }
        }
        return false;
    }
}
