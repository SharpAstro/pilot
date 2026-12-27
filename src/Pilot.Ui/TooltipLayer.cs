using DIR.Lib;

namespace Pilot.Ui;

/// <summary>
/// The window's one tooltip, painted last, over everything: DIR.Lib's router says which hover text is due and where it is
/// anchored, and this layer paints it in DIR.Lib's tooltip box (<see cref="Layout.Builder.Tooltip(RectF32, Layout.Node, Layout.TooltipStyle, Layout.DockSide)"/>),
/// its text broken into lines here. Without it every <c>WithTooltip</c> in the window was dead: a card's whole title, the
/// rail's page names, the view switch's words (SE1, 2026-10-25). It registers no region, so painting it changes nothing
/// the router resolves.
/// </summary>
internal sealed class TooltipLayer<TSurface>(Renderer<TSurface> renderer) : PilotWidgetBase<TSurface>(renderer)
{
    private static Layout.TooltipStyle Style => new(
        Background: Palette.Current.TipBg,
        Text: Palette.Current.Bright,
        Border: Palette.Current.TipBorder,
        FontSize: 12f);

    /// <summary>How wide a tooltip's text may grow, in design units, before it breaks onto another line.</summary>
    internal const float MaxWidth = 420f;

    /// <summary>Paints <paramref name="request"/> in <paramref name="window"/>, or nothing when none is due.</summary>
    public void Render(TooltipRequest? request, RectF32 window)
    {
        BeginFrame();
        LastBox = null;
        if (request is { } due)
        {
            var (arranged, box) = Arrange(due, window);
            LastBox = box;
            PaintLayout(arranged, MeasureContext());
        }
    }

    /// <summary>How many times the tooltip's tree was built and arranged: once per tooltip and window, however many of <see cref="Changed"/> and <see cref="Render"/> read it.</summary>
    internal int Arrangements { get; private set; }

    // What the last arrangement was made for: the request's words, anchor and side, the window, and what the tree reads besides (the palette, the font, the scale).
    private readonly record struct ArrangedFor(string Text, RectF32 Anchor, object Side, RectF32 Window, Palette Palette, string? Font, object? Scale);

    private ArrangedFor? _arrangedFor;
    private System.Collections.Immutable.ImmutableArray<Layout.ArrangedNode<float>> _arranged = [];
    private RectF32? _arrangedBox;

    // The tooltip's arranged tree and its box, built and arranged once for one request in one window: the frame that shows it asks Changed for the box to
    // repaint and then Render paints it, and each arranged it again before (R1.4, PIL1443).
    private (System.Collections.Immutable.ImmutableArray<Layout.ArrangedNode<float>> Arranged, RectF32? Box) Arrange(TooltipRequest due, RectF32 window)
    {
        var key = new ArrangedFor(due.Text, due.Anchor, due.Side, window, Palette.Current, FontPath, Scale);
        if (_arrangedFor != key)
        {
            _arranged = ArrangeLayout(Tree(due, Measure()), window);
            _arrangedBox = BoxOf(_arranged, window);
            _arrangedFor = key;
            Arrangements++;
        }
        return (_arranged, _arrangedBox);
    }

    /// <summary>Where the last frame painted the tooltip (a rectangle with its border), or null when it painted none.</summary>
    internal RectF32? LastBox { get; private set; }

    /// <summary>
    /// What the frame that shows <paramref name="request"/> (the tooltip falling due) or hides it (null) changes: the box the last frame painted
    /// and the box the tooltip will take, joined, so the frame repaints what it leaves as well as what it reaches. Null when either box is not
    /// known, and then the frame is full.
    /// </summary>
    internal RectF32? Changed(TooltipRequest? request, RectF32 window)
    {
        RectF32? next = null;
        if (request is { } due)
        {
            if (Arrange(due, window).Box is not { } box)
            {
                return null;
            }
            next = box;
        }
        return PaintedBoxes.Union(LastBox, next);
    }

    // As the text is drawn, what the UI face lacks in the face that has it: Chinese is wider than the gap the UI face leaves for it.
    private Func<string, float>? Measure() => FontPath is { Length: > 0 } font
        ? text => (FontFallback is { } fonts ? fonts.Measure(Renderer, text, Style.FontSize) : Renderer.MeasureText(text.AsSpan(), font, Style.FontSize)).Width
        : null;

    // The tooltip's own box among the arranged nodes: every node smaller than the window (the tree's root may be the window-sized layer the box is
    // anchored in), joined, padded for the border; null when none is smaller.
    private static RectF32? BoxOf(System.Collections.Immutable.ImmutableArray<Layout.ArrangedNode<float>> arranged, RectF32 window)
    {
        RectF32? box = null;
        foreach (var a in arranged)
        {
            if (a.Bounds.Width * a.Bounds.Height < window.Width * window.Height * 0.98f && a.Bounds.Width > 0 && a.Bounds.Height > 0)
            {
                box = PaintedBoxes.Union(box, new RectF32(a.Bounds.X, a.Bounds.Y, a.Bounds.Width, a.Bounds.Height));
            }
        }
        return box is { } found ? PaintedBoxes.Pad(found) : null;
    }

    /// <summary>
    /// The tooltip as a tree: a text that fits <see cref="MaxWidth"/> as one line, a longer one broken at words into lines
    /// that each fit, as <paramref name="width"/> measures them in design units (by characters when it is null, as a test
    /// without a font has it). Laid out as one line, a card's whole detail was a box as wide as the window, its end cut off
    /// by the edge; wrapped by the engine, the box took its height before the words wrapped and the last lines hung out
    /// under it (SE1, 2026-10-25). Lines broken here are each one text leaf, so the box is as tall as they are; a blank line
    /// stays a gap between paragraphs.
    /// </summary>
    internal static Layout.Node Tree(TooltipRequest due, Func<string, float>? width = null)
    {
        width ??= ByChars;
        var content = due.Text.Contains('\n') || width(due.Text) > MaxWidth
            ? Layout.Builder.VStack([.. Lines(due.Text, width).Select(l => l.Length == 0
                    ? Layout.Builder.Spacer().HFixed(ParagraphGap)
                    : Layout.Builder.Text(l, Style.FontSize, Style.Text))])
                .WithGap(2f)
            : Layout.Builder.Text(due.Text, Style.FontSize, Style.Text);
        return Layout.Builder.Tooltip(due.Anchor, content, Style, due.Side);
    }

    // The height of a blank line between paragraphs: half a line at the tooltip's 12 units.
    private const float ParagraphGap = 6f;

    // A line's width without a font: an average glyph's at the tooltip's size, so 58 characters fill a line.
    private static float ByChars(string text) => text.Length * (MaxWidth / 58f);

    // Past this a word is cut before it is measured, after a path's separators where it has them: a word longer than a
    // line would stand out of the box, and a draft's path did.
    private const int LongWord = 40;

    /// <summary>
    /// The text's lines: each of its own lines broken at words so that every line fits <see cref="MaxWidth"/> by
    /// <paramref name="width"/>, a long word in pieces; a blank line between paragraphs kept as an empty one, runs of them
    /// and those at either end dropped.
    /// </summary>
    internal static IEnumerable<string> Lines(string text, Func<string, float> width)
    {
        var lines = new List<string>();
        var unspaced = UnspacedText.In(text);
        foreach (var paragraph in text.ReplaceLineEndings("\n").Split('\n'))
        {
            if (paragraph.Trim().Length == 0)
            {
                if (lines.Count > 0 && lines[^1].Length > 0)
                {
                    lines.Add("");
                }
                continue;
            }
            var line = "";
            foreach (var (piece, joined) in paragraph.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).SelectMany(w => Pieces(w, width, unspaced).Select((c, i) => (c, i > 0))))
            {
                var next = line.Length == 0 ? piece : joined ? line + piece : $"{line} {piece}";
                if (line.Length > 0 && width(next) > MaxWidth)
                {
                    lines.Add(line);
                    next = piece;
                }
                line = next;
            }
            lines.Add(line);
        }
        if (lines.Count > 0 && lines[^1].Length == 0)
        {
            lines.RemoveAt(lines.Count - 1);
        }
        return lines;
    }

    // A word in pieces that each fit a line: Chinese and Japanese where their lines may break, any other cut by Chunks, and a piece of wide glyphs still
    // too wide halved until it fits.
    private static IEnumerable<string> Pieces(string word, Func<string, float> width, bool unspaced) =>
        (UnspacedText.In(word) ? UnspacedText.Pieces(word) : [word]).SelectMany(piece => Chunks(piece, unspaced)).SelectMany(chunk => Halve(chunk, width, unspaced));

    // A piece that fits whole, else its two halves each measured and halved in turn; a single glyph is never cut, and
    // a cut never falls inside a surrogate pair or before a closing mark (WrappedProse.CutAt), so no piece holds half of one.
    private static IEnumerable<string> Halve(string piece, Func<string, float> width, bool unspaced)
    {
        if (piece.Length <= 1 || width(piece) <= MaxWidth)
        {
            yield return piece;
            yield break;
        }
        var half = WrappedProse.CutAt(piece, piece.Length / 2, unspaced);
        if (half >= piece.Length)
        {
            // Only a lone pair is left: one glyph, as wide as it is.
            yield return piece;
            yield break;
        }
        foreach (var part in Halve(piece[..half], width, unspaced).Concat(Halve(piece[half..], width, unspaced)))
        {
            yield return part;
        }
    }

    // A word in pieces no longer than LongWord, each cut after a / or \ where one falls in reach and no closing mark follows it, else at the length.
    private static IEnumerable<string> Chunks(string word, bool unspaced)
    {
        var at = 0;
        while (word.Length - at > LongWord)
        {
            var end = at + LongWord;
            while (end > at + 1 && !(word[end - 1] is '/' or '\\' && WrappedProse.MayPart(word.AsSpan(at, end - at), word.AsSpan(end), unspaced)))
            {
                end--;
            }
            if (end == at + 1)
            {
                end = at + WrappedProse.CutAt(word.AsSpan(at), LongWord, unspaced);
            }
            yield return word[at..end];
            at = end;
        }
        yield return word[at..];
    }

    public override bool HandleInput(InputEvent evt) => false;
}
