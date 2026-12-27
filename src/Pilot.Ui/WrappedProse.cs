using DIR.Lib;

namespace Pilot.Ui;

/// <summary>Text that wraps at the width it is given, for the views whose sentences must follow the window and the terminal alike.</summary>
internal static class WrappedProse
{
    /// <summary>
    /// A sentence that wraps at the width it is given, each word a text leaf ending in its space as Markdown's paragraphs
    /// are: a text leaf is one line, and wrapping the words is what lets it follow the window and the terminal alike.
    /// <paramref name="maxLines"/> cuts it after that many lines, the last kept line ending in an ellipsis (#923: never cut silently); 0 is no cap. <paramref name="link"/> may answer a word (with its
    /// punctuation) with a node of its own, drawn in the word's place: a link in the middle of the sentence. <paramref name="selectable"/>
    /// marks each word's run selectable, for the page whose host offers a selection (a word is a region; the copy joins them as the page reads).
    /// </summary>
    public static Layout.Node Of(string text, float size, RGBAColor32 color, int maxLines = 0, Func<string, Layout.Node?>? link = null, bool selectable = true, int lineChars = 0, bool bold = false, LegText? legs = null, Func<string, LegNamed, Layout.Node?>? legLink = null)
    {
        var split = (maxLines > 0 && lineChars > 0 ? Bound(text, maxLines * lineChars) : text).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var unspaced = UnspacedText.In(text);
        // The words that name a leg (#954) carry its tip, each piece of a long one too.
        var named = legs is { } book && LegWords.MayName(text) ? book.Scan(split) : null;
        var words = split
            .SelectMany((word, i) => link?.Invoke(word) is { } linked ? [linked] : named?[i] is { } mentioned && legLink?.Invoke(word, mentioned) is { } own ? [own] : Pieces(word, unspaced).Select(piece =>
            {
                var leaf = (bold ? Layout.Builder.Text(piece, size, color).Bold() : Layout.Builder.Text(piece, size, color)).WAuto().Selectable(selectable);
                return named?[i] is { } hit && legs is not null ? legs.Tip(leaf, hit, LegWords.Bare(word)) : leaf;
            }))
            .ToArray();
        var wrap = Layout.Builder.WrapH(words).WithLineGap(size * 0.2f);
        return (maxLines > 0 ? wrap.WithMaxLines(maxLines, ellipsis: true) : wrap).WStar();
    }

    /// <summary>
    /// One line of <paramref name="text"/> that ends in an ellipsis where the column is narrower than it: its words in a wrap capped at one
    /// line, whole on hover. Since DIR.Lib 11.95 the engine ends any leaf wider than its line in an ellipsis, a capped wrap's last word included
    /// (SharpAstro/DIR.Lib#275), not only a wrap that drops a child. For a line that keeps its own line (a command's or its output's, a message
    /// typed as lines) where <see cref="Of"/>'s words would reflow it. <paramref name="cut"/> takes the words form whatever the length: a line of
    /// at most 80 characters is otherwise one text leaf, whole in a copy and in a test (#1160, the design page's title line).
    /// <para>
    /// The words form places its one line as <paramref name="vAlign"/> and <paramref name="hAlign"/> say, as the text leaf does (PIL1696): Near and
    /// Near is the bare capped wrap; otherwise the wrap (Auto height) is the one child of an HStack whose cross placement is vAlign's, and for a
    /// Center or Far hAlign the wrap is WAuto between star spacers (still ending in an ellipsis where the cell is narrower). The node returned is
    /// the cell the caller sizes, WStar unless the caller says otherwise; a caller that sizes it WAuto passes <c>fill: false</c> so the line keeps its content width.
    /// The whole text is the tooltip of the node returned (the bare wrap, or the cell with its spacers), never of a node inside it, so a caller's own
    /// tooltip on it replaces it.
    /// </para>
    /// </summary>
    public static Layout.Node OneLine(string text, float size, RGBAColor32 color, TextAlign hAlign = TextAlign.Near, TextAlign vAlign = TextAlign.Near, bool selectable = true, bool cut = false, bool fill = true)
    {
        if (!cut && text.Length <= OneLineChars)
        {
            return Layout.Builder.Text(text, size, color, hAlign, vAlign).Selectable(selectable).WStar();
        }
        var wrap = Of(text, size, color, maxLines: 1, selectable: selectable);
        if (hAlign == TextAlign.Near && vAlign == TextAlign.Near)
        {
            return wrap.WithTooltip(text);
        }
        var cross = vAlign switch
        {
            TextAlign.Center => Layout.CrossAlign.Center,
            TextAlign.Far => Layout.CrossAlign.End,
            _ => Layout.CrossAlign.Start,
        };
        var cell = hAlign switch
        {
            TextAlign.Center => Layout.Builder.HStack(Layout.Builder.Spacer().WStar().HAuto(), wrap.WAuto(), Layout.Builder.Spacer().WStar().HAuto()),
            TextAlign.Far => Layout.Builder.HStack(Layout.Builder.Spacer().WStar().HAuto(), wrap.WAuto()),
            // The wrap keeps the cell's width (WStar), as the bare wrap did; fill: false is for a cell the caller sizes WAuto, where a star child has no width.
            _ => Layout.Builder.HStack(fill ? wrap : wrap.WAuto()),
        };
        // The tooltip is the cell's, spacers included, and the wrap inside carries none: the innermost tooltip wins, so a caller's
        // .Whole or .WithTooltip on the cell (a chip's open line, a picker's 'Link it to') replaces it as it did the bare wrap's.
        return cell.Align(cross).WStar().WithTooltip(text);
    }

    /// <summary>A line this short stays one text leaf (a command, a path: whole in a copy and in a test); a longer one is words, so it can end in an ellipsis.</summary>
    private const int OneLineChars = 80;

    /// <summary>
    /// A link that wraps: every word of <paramref name="text"/> is a leaf run through <paramref name="decorate"/>, which gives it the link's
    /// hit, hover and menu, so a click or the pointer on any word is on the whole link. <paramref name="tail"/> (the ↗ of a link that leaves
    /// the app) ends the last word, so it can never wrap onto a line of its own. <paramref name="maxLines"/> and <paramref name="lineChars"/> are as in <see cref="Of"/>.
    /// <paramref name="lit"/> is the colour every word takes while the pointer is on any of them, so the link lights as a whole (null: not hovered).
    /// </summary>
    public static Layout.Node Linked(string text, float size, RGBAColor32 color, int maxLines, Func<Layout.Node, Layout.Node> decorate, string tail = "",
        int lineChars = 0, RGBAColor32? lit = null)
    {
        var unspaced = UnspacedText.In(text);
        var pieces = (maxLines > 0 && lineChars > 0 ? Bound(text, maxLines * lineChars) : text).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .SelectMany(word => Pieces(word, unspaced))
            .ToList();
        if (tail.Length > 0 && pieces.Count > 0)
        {
            pieces[^1] = pieces[^1].TrimEnd() + tail + " ";
        }
        var words = pieces.Select(piece => decorate(lit is { } on ? Layout.Builder.Text(piece, size, color).WAuto().Bg(on) : Layout.Builder.Text(piece, size, color).WAuto())).ToArray();
        var wrap = Layout.Builder.WrapH(words).WithLineGap(size * 0.2f);
        return (maxLines > 0 ? wrap.WithMaxLines(maxLines, ellipsis: true) : wrap).WStar();
    }

    /// <summary>
    /// <paramref name="text"/> cut after the last whole word within <paramref name="chars"/> characters: the words past what
    /// <paramref name="chars"/> could fill the capped lines with are never made into leaves, so each frame fits a bounded few
    /// however long the text (the whole text is on hover where the caller keeps it). A text with no whitespace within the budget
    /// (one word longer than it: a path, a URL) is cut at the budget itself, so it too is a bounded few pieces (<see cref="Break"/>).
    /// </summary>
    internal static string Bound(string text, int chars)
    {
        if (text.Length <= chars)
        {
            return text;
        }
        var cut = text.LastIndexOfAny([' ', '\t', '\n'], chars);
        return cut > 0 ? text[..cut] : text[..chars];
    }

    /// <summary>A word this long may not fit a line of its own: a check's name, a path, a URL.</summary>
    internal const int LongWord = 24;

    /// <summary>
    /// A word as the leaves that draw it, each ending in its space as Markdown's paragraphs are, except that a long one is
    /// broken after its separators (<c>, + / \ . : _ - | ~</c>), the leaves of a piece running on without a space, so a long check
    /// name or path wraps instead of running past the box (ui-changes.md section 3). Chinese and Japanese of any length are broken too (<see cref="UnspacedText"/>).
    /// </summary>
    private static IEnumerable<string> Pieces(string word, bool unspaced)
    {
        if (word.Length < LongWord && !UnspacedText.In(word))
        {
            yield return word + " ";
            yield break;
        }
        var pieces = Break(word, unspaced: unspaced).ToArray();
        for (var i = 0; i < pieces.Length; i++)
        {
            yield return i == pieces.Length - 1 ? pieces[i] + " " : pieces[i];
        }
    }

    /// <summary>
    /// <paramref name="word"/> cut after each of its separators (<c>, + / \ . : _ - | ~</c>; the last two are a test filter's), a separator that ends it left with it;
    /// the pieces joined are the word, so the copy of a run of them has no space the text did not. A piece still longer than
    /// <see cref="LongWord"/> (a type's name, a long identifier) is cut again at its humps (<c>fooBar</c> into <c>foo</c> and
    /// <c>Bar</c>), and one with none every <see cref="LongWord"/> characters: a piece wider than the page is a line cut by the clip.
    /// <paramref name="longWord"/> is that length for a narrower box than a line of the page (a table's cell, #1441).
    /// Chinese and Japanese are cut where their lines may break (<see cref="UnspacedText"/>), and a long name or path among them as it would be alone, but for
    /// the marks after it: no piece begins with a closing mark or an accent (<see cref="MayPart"/>), and none is longer than <paramref name="longWord"/> for it.
    /// <paramref name="unspaced"/> says that the text the word is from holds Chinese or Japanese, where the word itself does not.
    /// </summary>
    internal static IEnumerable<string> Break(string word, int longWord = LongWord, bool unspaced = false) =>
        UnspacedText.In(word)
            ? UnspacedText.Pieces(word).SelectMany(piece => piece.Length < longWord ? [piece] : AtSeparators(piece, longWord, unspaced: true))
            : AtSeparators(word, longWord, unspaced);

    /// <summary>
    /// Whether a word too long for its line may be cut into <paramref name="before"/> and <paramref name="after"/> (neither empty), going by the marks beside the
    /// cut: no line begins with a closing mark or an accent or ends with an opening mark, and no surrogate pair is halved. <see cref="UnspacedText.MayBreak"/> says no between
    /// two Latin letters, where such a word has to be cut, so each side is asked about beside a Chinese character. A mark outside ASCII counts in any text:
    /// Chinese shares <c>”</c> and <c>…</c> with other scripts, so a piece that holds one need hold nothing Chinese. One of ASCII, of which a path is full, counts only
    /// with <paramref name="unspaced"/>, for a text of Chinese or Japanese; other text is cut there as it always was.
    /// </summary>
    internal static bool MayPart(ReadOnlySpan<char> before, ReadOnlySpan<char> after, bool unspaced) =>
        ((!unspaced && char.IsAscii(before[^1])) || UnspacedText.MayBreak(before, "中"))
        && ((!unspaced && char.IsAscii(after[0])) || UnspacedText.MayBreak("中", after));

    /// <summary>
    /// Whether two parts of one word that are styled apart (a code span and the mark after it) stay on one line: where the marks say so
    /// (<see cref="MayPart"/>), and where a piece of a Chinese or Japanese sentence runs on into the next part.
    /// </summary>
    internal static bool StayTogether(string before, string after, bool unspaced) =>
        ((UnspacedText.In(before) || UnspacedText.In(after)) && !UnspacedText.MayBreak(before, after)) || !MayPart(before, after, unspaced);

    /// <summary>
    /// Where a word too long for its line is cut when its first <paramref name="fits"/> characters fit: there, or further back where the rest would begin
    /// with a mark no line begins with (<c>，</c>, <c>”</c>, an accent), so the character before the mark goes with it. A run of such marks is cut at
    /// <paramref name="fits"/> all the same, since one piece of it would run past the line. At least one character stays on the line.
    /// <paramref name="unspaced"/> says whether the text the word is from holds Chinese or Japanese (<see cref="MayPart"/>).
    /// </summary>
    internal static int CutAt(ReadOnlySpan<char> word, int fits, bool unspaced)
    {
        fits = Math.Clamp(fits, 1, word.Length);
        if (fits == word.Length || CutBack(word, fits, unspaced) is not (> 0 and var cut))
        {
            // Nowhere better: what fits, a surrogate pair kept whole.
            return fits < word.Length && char.IsLowSurrogate(word[fits]) ? (fits > 1 ? fits - 1 : 2) : fits;
        }
        return cut;
    }

    /// <summary>The last place at or before <paramref name="fits"/> where <paramref name="word"/> may be cut, or 0 for none.</summary>
    internal static int CutBack(ReadOnlySpan<char> word, int fits, bool unspaced)
    {
        var cut = Math.Min(fits, word.Length - 1);
        while (cut > 0 && !MayPart(word[..cut], word[cut..], unspaced))
        {
            cut--;
        }
        return Math.Max(cut, 0);
    }

    // Two marks of ASCII side by side are a path's own (src/.github), so a cut after a separator looks only at a mark outside it, whatever the text.
    private static IEnumerable<string> AtSeparators(string word, int longWord, bool unspaced)
    {
        var start = 0;
        for (var i = 0; i + 1 < word.Length; i++)
        {
            if (word[i] is ',' or '+' or '/' or '\\' or '.' or ':' or '_' or '-' or '|' or '~' && MayPart(word.AsSpan(0, i + 1), word.AsSpan(i + 1), unspaced: false))
            {
                foreach (var piece in Shorter(word[start..(i + 1)], longWord, unspaced))
                {
                    yield return piece;
                }
                start = i + 1;
            }
        }
        foreach (var piece in Shorter(word[start..], longWord, unspaced))
        {
            yield return piece;
        }
    }

    // A piece cut at its humps once it has run half a long word, then by length.
    private static IEnumerable<string> Shorter(string piece, int longWord, bool unspaced)
    {
        if (piece.Length <= longWord)
        {
            yield return piece;
            yield break;
        }
        var start = 0;
        for (var i = 1; i < piece.Length; i++)
        {
            var hump = char.IsUpper(piece[i]) && char.IsLower(piece[i - 1]) && i - start >= longWord / 2;
            if (hump || i - start >= longWord)
            {
                // By length the cut may move back, and the next piece begins there.
                i = hump ? i : start + CutAt(piece.AsSpan(start), longWord, unspaced);
                yield return piece[start..i];
                start = i;
            }
        }
        yield return piece[start..];
    }

    /// <summary>
    /// Lines of text, each its own wrapped paragraph and none cut: a list read as a list (a design card's options, a whole detail). The
    /// caller bounds the text; <paramref name="link"/> is as in <see cref="Of"/>.
    /// </summary>
    public static Layout.Node Lines(IEnumerable<string> lines, float size, RGBAColor32 color, Func<string, Layout.Node?>? link = null, LegText? legs = null, Func<string, LegNamed, Layout.Node?>? legLink = null)
    {
        // Each line a paragraph of its own, uncapped, the gap between them as in Paragraphs. One line is that paragraph alone.
        var rows = lines.Where(l => !string.IsNullOrWhiteSpace(l)).Select(l => Of(l, size, color, link: link, legs: legs, legLink: legLink)).ToArray();
        return rows.Length == 1 ? rows[0] : Layout.Builder.VStack(rows).WithGap(2f).WStar().HAuto();
    }

    /// <summary>
    /// Lines of text, each its own wrapped paragraph (an explicit newline stays a break), together at most
    /// <paramref name="maxLines"/> lines tall: the first paragraph gets what the others leave of the cap, the others one each.
    /// </summary>
    public static Layout.Node Paragraphs(string text, float size, RGBAColor32 color, int maxLines, int lineChars = 0, LegText? legs = null)
    {
        var lines = (lineChars > 0 ? Bound(text, maxLines * lineChars * 2) : text).Split('\n').Where(l => !string.IsNullOrWhiteSpace(l)).Take(maxLines).ToArray();
        var rows = lines.Select((l, i) => Of(l, size, color, i == 0 ? maxLines - (lines.Length - 1) : 1, lineChars: lineChars, legs: legs)).ToArray();
        // Gap of 2 design units between paragraphs, a literal the way the views' other fixed gaps are.
        return Layout.Builder.VStack(rows).WithGap(2f).WStar().HAuto();
    }
}
