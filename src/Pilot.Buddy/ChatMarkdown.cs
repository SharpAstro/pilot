using DIR.Lib;
using DIR.Lib.Markdown;
using Pilot.Contracts;
using Pilot.Ui;

namespace Pilot.Buddy;

/// <summary>
/// The watchtower's answer laid out as Markdown for the chat card (#1483, part 2): DIR.Lib's own parser (<see cref="MarkdownBlockVisitor"/>, the grammar the
/// GUI's transcript draws with), then the GUI's styling rules (strong in the header tone, emphasis and code in tones of their own, links in the accent) on the
/// card's lines. The buddy draws with a <see cref="Pen{TSurface}"/> into <see cref="CardItem"/>s, not a layout tree, so the words are wrapped here, one
/// word at a time, at the card's inner width. A list item is its marker in the muted tone and its text under a hanging indent; a link is accent-toned words
/// with the arrow after the last one and a hit (<c>link:&lt;n&gt;</c>) over each run of its words.
/// </summary>
public static class ChatMarkdown
{
    /// <summary>The hit id prefix of a link: <c>link:&lt;n&gt;</c> is <see cref="ChatMarkdownLayout.Links"/>[n].</summary>
    public const string LinkPrefix = "link:";

    /// <summary>The hit id prefix of a card id in the text: <c>card:&lt;id&gt;</c> is over exactly the id (#1845).</summary>
    public const string CardPrefix = "card:";

    private const float ArrowWidth = 12, ParagraphGap = 5, ListItemGap = 2, ListIndentGap = 6;

    // A word, with what it is drawn in. Glued: no space before it (the "see" after "**page:**" has one, the ":" after "**page**" has none).
    private sealed class Token(string text, CardTone tone, int link, bool glued, bool arrowAfter, string? cardId = null)
    {
        public string Text { get; set; } = text;

        public CardTone Tone { get; } = tone;

        public int Link { get; } = link;

        public bool Glued { get; } = glued;

        /// <summary>The card id this token is exactly, or null.</summary>
        public string? CardId { get; } = cardId;

        public bool ArrowAfter { get; set; } = arrowAfter;

        public float Width { get; set; }

        /// <summary>This token cut before its character <paramref name="at"/>, the rest glued so no space appears inside it.</summary>
        public (Token Head, Token Tail) Cut(int at) =>
            (new Token(Text[..at], Tone, Link, Glued, false, CardId), new Token(Text[at..], Tone, Link, true, ArrowAfter, CardId));
    }

    // One paragraph, list item's first block or heading to wrap: its tokens, the x its lines start at and the marker its first line carries.
    private sealed record Flow(List<Token> Tokens, float Indent, string? Marker, float MarkerX, float GapBefore, bool Code = false, string CodeLine = "");

    /// <summary>
    /// Lays <paramref name="markdown"/> out from (<paramref name="x"/>, <paramref name="y"/>) in <paramref name="width"/>, at most <paramref name="maxLines"/> lines
    /// (the last ending in an ellipsis when something was left out; <see cref="ChatMarkdownLayout.Truncated"/> says so).
    /// </summary>
    public static ChatMarkdownLayout Layout<TSurface>(Pen<TSurface> pen, string markdown, float x, float y, float width, float size, float lineHeight, int maxLines)
    {
        var links = new List<string>();
        var flows = new List<Flow>();
        var parser = new MarkdownBlockVisitor();
        Blocks(pen, parser.Parse(markdown), 0, size, links, flows);
        if (flows.Count == 0)
        {
            // The parser handed back nothing (an error, or only blanks): show the words as they are rather than nothing.
            flows.Add(new Flow(Words(markdown, CardTone.Body, -1), 0, null, 0, 0));
        }

        return LayOut(pen, flows, links, x, y, width, size, lineHeight, maxLines);
    }

    /// <summary>
    /// Lays <paramref name="text"/> out as plain text (no Markdown parse) in one <paramref name="tone"/>, wrapped and cut as <see cref="Layout{TSurface}"/> does
    /// (the last line ends in an ellipsis when something was left out), its card ids with hits.
    /// </summary>
    public static ChatMarkdownLayout LayoutPlain<TSurface>(Pen<TSurface> pen, string text, CardTone tone, float x, float y, float width, float size, float lineHeight, int maxLines)
        => LayOut(pen, [new Flow(Words(text, tone, -1), 0, null, 0, 0)], [], x, y, width, size, lineHeight, maxLines);

    private static ChatMarkdownLayout LayOut<TSurface>(Pen<TSurface> pen, List<Flow> flows, List<string> links, float x, float y, float width, float size, float lineHeight, int maxLines)
    {
        var space = pen.Measure("a a", size).Width - pen.Measure("aa", size).Width;
        var result = new ChatMarkdownLayout { Links = links };
        var lines = 0;
        var cy = y;
        foreach (var flow in flows)
        {
            if (flow.Code)
            {
                if (lines >= maxLines)
                {
                    result.Truncated = true;
                    break;
                }
                cy += lines > 0 ? flow.GapBefore : 0;
                var room = width - flow.Indent;
                // A code line wraps like prose, at its separators (or anywhere for a long word), never cut: every character stays readable.
                var pieces = WrapCode(t => pen.Measure(t, size).Width, flow.CodeLine, room);
                for (var pi = 0; pi < pieces.Count; pi++)
                {
                    if (pi > 0 && lines >= maxLines)
                    {
                        result.Truncated = true;
                        break;
                    }
                    var text = pieces[pi];
                    var w = pen.Measure(text, size).Width;
                    result.Items.Add(new CardItem(CardItemKind.Text, x + flow.Indent, cy, w + 1, lineHeight, text, size, CardTone.Code));
                    result.Lines.Add(new CardLine(text, x + flow.Indent, cy, w, lineHeight, size));
                    cy += lineHeight;
                    lines++;
                }
                continue;
            }

            var wrapped = Wrap(pen, flow.Tokens, width - flow.Indent, size, space);
            if (wrapped.Count == 0)
            {
                continue;
            }
            if (lines >= maxLines)
            {
                result.Truncated = true;
                break;
            }
            cy += lines > 0 ? flow.GapBefore : 0;
            for (var i = 0; i < wrapped.Count; i++)
            {
                if (lines >= maxLines)
                {
                    result.Truncated = true;
                    break;
                }
                var line = wrapped[i];
                var last = lines == maxLines - 1 && (i < wrapped.Count - 1 || flow != flows[^1]);
                if (last)
                {
                    result.Truncated = true;
                    EndWithEllipsis(pen, line, width - flow.Indent, size, space);
                }
                if (i == 0 && flow.Marker is not null)
                {
                    var mw = pen.Measure(flow.Marker, size).Width;
                    result.Items.Add(new CardItem(CardItemKind.Text, x + flow.MarkerX, cy, mw + 1, lineHeight, flow.Marker, size, CardTone.Muted));
                    result.Lines.Add(new CardLine(flow.Marker, x + flow.MarkerX, cy, mw, lineHeight, size));
                }
                Emit(pen, result, line, x + flow.Indent, cy, size, lineHeight, space);
                cy += lineHeight;
                lines++;
                if (last)
                {
                    break;
                }
            }
            if (result.Truncated && lines >= maxLines)
            {
                break;
            }
        }
        result.Height = cy - y;
        return result;
    }

    private static List<string> WrapCode(Func<string, float> measure, string line, float room)
    {
        var result = new List<string>();
        var rest = line;
        // Asked once for the line, not at every cut: a line of minified JSON is cut over a thousand times on each draw.
        var unspaced = UnspacedText.In(line);
        const string Separators = " /\\-_.,:;=|";
        while (rest.Length > 0)
        {
            var fit = TextWrap.Fitting(measure, rest, room);
            if (fit == rest.Length)
            {
                result.Add(rest);
                break;
            }
            // At least one character a piece, so a room narrower than one still moves on.
            var at = WrappedProse.CutAt(rest, fit, unspaced);
            for (var i = Math.Max(fit, 1) - 1; i > 0; i--)
            {
                if (Separators.Contains(rest[i - 1]) && WrappedProse.MayPart(rest.AsSpan(0, i), rest.AsSpan(i), unspaced))
                {
                    at = i;
                    break;
                }
            }
            result.Add(rest[..at]);
            rest = rest[at..];
        }
        if (result.Count == 0)
        {
            result.Add(string.Empty);
        }
        return result;
    }

    private static void Blocks<TSurface>(Pen<TSurface> pen, IReadOnlyList<MdBlock> blocks, float indent, float size, List<string> links, List<Flow> flows, string? marker = null, float markerX = 0, float firstGap = ParagraphGap)
    {
        var first = true;
        foreach (var block in blocks)
        {
            var gap = first ? firstGap : ParagraphGap;
            switch (block)
            {
                case MdParagraph p:
                    flows.Add(new Flow(Inline(p.Content, CardTone.Body, -1, links), indent, first ? marker : null, markerX, gap));
                    break;
                case MdHeading h:
                    flows.Add(new Flow(Inline(h.Content, CardTone.Header, -1, links), indent, first ? marker : null, markerX, gap));
                    break;
                case MdCodeFence fence:
                    var firstLine = true;
                    foreach (var line in fence.Lines)
                    {
                        // The fence's first line sits a paragraph gap below the text above, as a paragraph would; its other lines are tight.
                        flows.Add(new Flow([], indent, null, 0, firstLine ? gap : 1, true, line));
                        firstLine = false;
                    }
                    break;
                case MdList list:
                    ListFlows(pen, list, indent, size, links, flows, first ? gap : ParagraphGap);
                    break;
                case MdTable table:
                    var rows = new List<(IReadOnlyList<IReadOnlyList<MdInline>> Cells, bool Head)> { (table.Headers, true) };
                    rows.AddRange(table.Rows.Select(r => (r, false)));
                    foreach (var (cells, head) in rows)
                    {
                        // A table is no card's business: its cells go on one line, apart by bars. A bar goes between every two cells, an empty cell
                        // included, so "| | b |" keeps its bar before b and "| a | b |" ends in b, not a bar; a row of only empty cells shows nothing.
                        var tokens = new List<Token>();
                        var filled = false;
                        for (var c = 0; c < cells.Count; c++)
                        {
                            if (c > 0)
                            {
                                tokens.Add(new Token("|", CardTone.Muted, -1, false, false));
                            }
                            var words = Inline(cells[c], head ? CardTone.Header : CardTone.Body, -1, links);
                            filled |= words.Count > 0;
                            tokens.AddRange(words);
                        }
                        flows.Add(new Flow(filled ? tokens : [], indent, null, 0, 1));
                    }
                    break;
                case MdMathBlock math:
                    flows.Add(new Flow(Words(math.Unicode.Length > 0 ? math.Unicode : math.Source, CardTone.Code, -1), indent, null, 0, gap));
                    break;
                default:
                    // A thematic break draws nothing: the paragraph gap is its rule.
                    continue;
            }
            first = false;
        }
    }

    private static void ListFlows<TSurface>(Pen<TSurface> pen, MdList list, float indent, float size, List<string> links, List<Flow> flows, float firstGap)
    {
        var markers = list.Items.Select((_, i) => list.Ordered ? $"{list.OrderedStart + i}." : "•").ToList();
        // The hanging indent is the widest marker and a gap, so the text of every item starts at one x and a wrapped line goes under it, not under the marker.
        var markerWidth = markers.Count == 0 ? 0 : markers.Max(m => pen.Measure(m, size).Width);
        var textIndent = indent + MathF.Ceiling(markerWidth) + ListIndentGap;
        for (var i = 0; i < list.Items.Count; i++)
        {
            Blocks(pen, list.Items[i].Body, textIndent, size, links, flows, markers[i], indent, i == 0 ? firstGap : ListItemGap);
        }
    }

    private static List<Token> Inline(IReadOnlyList<MdInline> inlines, CardTone tone, int link, List<string> links)
    {
        var tokens = new List<Token>();
        var space = true;
        Walk(inlines, tone, link);
        return tokens;

        void Walk(IReadOnlyList<MdInline> items, CardTone t, int l)
        {
            foreach (var inline in items)
            {
                switch (inline)
                {
                    case MdLiteral lit:
                        Add(lit.Text, t, l);
                        break;
                    case MdCodeInline code:
                        Add(code.Content, l >= 0 ? t : CardTone.Code, l);
                        break;
                    case MdEmphasis em:
                        // Strong (level 2 or more) takes the header tone as the GUI's Strong does, emphasis its own tone; neither overrides a link's accent.
                        Walk(em.Content, l >= 0 ? t : em.Level >= 2 ? CardTone.Header : CardTone.Emphasis, l);
                        break;
                    case MdLink a:
                        {
                            var index = links.Count;
                            links.Add(a.Url);
                            var from = tokens.Count;
                            Walk(a.Text, CardTone.Accent, index);
                            if (tokens.Count > from)
                            {
                                tokens[^1].ArrowAfter = true;
                            }
                            else
                            {
                                links.RemoveAt(index);
                            }
                            break;
                        }
                    case MdLineBreak:
                        tokens.Add(new Token("\n", t, -1, false, false));
                        space = true;
                        break;
                    case MdImage img:
                        Walk(img.Alt, t, l);
                        break;
                    case MdColor color:
                        Walk(color.Text, t, l);
                        break;
                    case MdMathInline math:
                        Add(math.Unicode.Length > 0 ? math.Unicode : math.Source, CardTone.Code, l);
                        break;
                }
            }
        }

        void Add(string text, CardTone t, int l)
        {
            // A code span is split into words like prose (and so can wrap inside the span), only in its code tone. White space at an edge of a piece decides whether the next word is glued to the last.
            var parts = text.Split([' ', '\t', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0)
            {
                space |= text.Length > 0;
                return;
            }
            if (text.Length > 0 && char.IsWhiteSpace(text[0]))
            {
                space = true;
            }
            foreach (var part in parts)
            {
                AddWord(tokens, part, t, l, !space && tokens.Count > 0);
                // Another word of the same piece is always separated by the white space that split them.
                space = true;
            }
            space = false;
            if (char.IsWhiteSpace(text[^1]))
            {
                space = true;
            }
        }
    }

    private static List<Token> Words(string text, CardTone tone, int link)
    {
        var tokens = new List<Token>();
        foreach (var part in text.Split([' ', '\t', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries))
        {
            AddWord(tokens, part, tone, link, false);
        }
        return tokens;
    }

    // A word is one token, or, when it holds card ids (outside a link, which stays that link only), the text before, each id and the text after,
    // glued so no space appears and the id alone marked.
    private static void AddWord(List<Token> tokens, string word, CardTone tone, int link, bool glued)
    {
        if (link >= 0 || !CardIds.FreeText().IsMatch(word))
        {
            AddText(tokens, word, tone, link, glued);
            return;
        }
        var at = 0;
        foreach (var m in CardIds.FreeText().Matches(word).Cast<System.Text.RegularExpressions.Match>())
        {
            if (m.Index > at)
            {
                AddText(tokens, word[at..m.Index], tone, link, glued);
                glued = true;
            }
            tokens.Add(new Token(m.Value, tone, link, glued, false, m.Value));
            glued = true;
            at = m.Index + m.Length;
        }
        if (at < word.Length)
        {
            AddText(tokens, word[at..], tone, link, true);
        }
    }

    // One token, or for Chinese and Japanese, which put no space between words, a token for each piece a line may break between, glued.
    private static void AddText(List<Token> tokens, string text, CardTone tone, int link, bool glued)
    {
        foreach (var piece in UnspacedText.In(text) ? UnspacedText.Pieces(text) : [text])
        {
            tokens.Add(new Token(piece, tone, link, glued, false));
            glued = true;
        }
    }

    // Whether a line may not break between two tokens: a comma or a closing quote after a name stays on the name's line.
    private static bool StaysWith(Token before, Token after, bool unspaced) => after.Glued && WrappedProse.StayTogether(before.Text, after.Text, unspaced);

    private static float Gap(Token token, float space) => token.Glued ? 0 : space;

    private static float LineWidth<TSurface>(Pen<TSurface> pen, List<Token> line, float size, float space)
    {
        var w = 0f;
        for (var i = 0; i < line.Count; i++)
        {
            w += (i == 0 ? 0 : Gap(line[i], space)) + Measure(pen, line[i], size);
        }
        return w;
    }

    private static float Measure<TSurface>(Pen<TSurface> pen, Token token, float size)
        => pen.Measure(token.Text, size).Width + (token.ArrowAfter ? ArrowWidth : 0);

    // Words in lines no wider than the room; a hard line break starts a line; a word wider than the room on its own is cut into pieces that fit.
    private static List<List<Token>> Wrap<TSurface>(Pen<TSurface> pen, List<Token> tokens, float room, float size, float space)
    {
        var lines = new List<List<Token>>();
        var line = new List<Token>();
        var x = 0f;
        // Whether the paragraph holds Chinese or Japanese: a code span or a bold name in it is a token with none.
        var unspaced = tokens.Any(t => UnspacedText.In(t.Text));
        // What is still to place, the next one on top: a cut word puts its rest back.
        var pending = new Stack<Token>(Enumerable.Reverse(tokens));
        while (pending.TryPop(out var token))
        {
            if (token.Text == "\n")
            {
                Next([]);
                continue;
            }
            var gap = line.Count == 0 ? 0 : Gap(token, space);
            var w = Measure(pen, token, size);
            if (x + gap + w <= room)
            {
                line.Add(token);
                x += gap + w;
                continue;
            }
            if (line.Count == 0)
            {
                // A path or a name with no space, wider than the room: break it where it fits.
                var at = WrappedProse.CutAt(token.Text, Fitting(token.Text, room), unspaced);
                if (at == token.Text.Length)
                {
                    line.Add(token);
                    x = w;
                    continue;
                }
                var (head, rest) = token.Cut(at);
                line.Add(head);
                Next([]);
                pending.Push(rest);
                continue;
            }

            // What may not begin a line takes the words before it along, unless that leaves none behind or they do not fit beside it.
            var stays = line.Count;
            while (stays > 0 && StaysWith(line[stays - 1], stays < line.Count ? line[stays] : token, unspaced))
            {
                stays--;
            }
            var along = line[stays..];
            var beside = room - LineWidth(pen, along, size, space) - Gap(token, space);
            if (along.Count > 0 && stays > 0 && w <= beside)
            {
                line.RemoveRange(stays, along.Count);
                Next(along);
            }
            else if (along.Count > 0 && !WrappedProse.MayPart(line[^1].Text, token.Text, unspaced))
            {
                var at = WrappedProse.CutBack(token.Text, Fitting(token.Text, beside), unspaced);
                var width = room - Gap(token, space);
                // A closing mark after a name that fills the line: the name's end goes with it, or with what comes before the first cut of a word too long to go whole.
                if ((TakeEnd(stays, width - w) ?? (at == 0 ? TakeEnd(stays, width - ToFirstCut(token.Text)) : null)) is { } end)
                {
                    Next(end);
                }
                else if (at > 0)
                {
                    // An opening mark before a name too long to stand beside it: the name begins on the mark's line.
                    var (head, rest) = token.Cut(at);
                    line.RemoveRange(stays, along.Count);
                    Next([.. along, head]);
                    Next([]);
                    token = rest;
                }
                else
                {
                    Next([]);
                }
            }
            else
            {
                Next([]);
            }
            pending.Push(token);
        }
        Next([]);
        // A break with nothing before it is no empty line: drop blanks at the ends, keep a blank in the middle out too (a paragraph gap is the card's way).
        lines.RemoveAll(l => l.Count == 0);
        return lines;

        float ToFirstCut(string text)
        {
            var at = 1;
            while (at < text.Length && !WrappedProse.MayPart(text.AsSpan(0, at), text.AsSpan(at), unspaced))
            {
                at++;
            }
            return pen.Measure(text[..at], size).Width;
        }

        int Fitting(string text, float width) => TextWrap.Fitting(t => pen.Measure(t, size).Width, text, width);

        // Ends the line and begins the next one with `start`.
        void Next(List<Token> start)
        {
            lines.Add(line);
            line = start;
            x = LineWidth(pen, line, size, space);
        }

        // Cuts the shortest end off the line that may begin the next one and is no wider than `width`, from within its words `from` on; null, and the line as it was, for none.
        List<Token>? TakeEnd(int from, float width)
        {
            for (var i = line.Count - 1; i >= from; i--)
            {
                for (var at = line[i].Text.Length - 1; at > 0; at--)
                {
                    var word = line[i];
                    if (!WrappedProse.MayPart(word.Text.AsSpan(0, at), word.Text.AsSpan(at), unspaced: true))
                    {
                        continue;
                    }
                    var (head, rest) = word.Cut(at);
                    List<Token> end = [rest, .. line[(i + 1)..]];
                    if (LineWidth(pen, end, size, space) > width)
                    {
                        return null;
                    }
                    line.RemoveRange(i, line.Count - i);
                    line.Add(head);
                    return end;
                }
            }
            return null;
        }
    }

    // The last line the card has room for, when more follows: its end gives way to an ellipsis, so nothing is cut silently.
    private static void EndWithEllipsis<TSurface>(Pen<TSurface> pen, List<Token> line, float room, float size, float space)
    {
        if (line.Count == 0)
        {
            return;
        }
        var ellipsis = new Token(TextWrap.Ellipsis, line[^1].Tone, line[^1].Link, true, false);
        line.Add(ellipsis);
        while (line.Count > 1 && LineWidth(pen, line, size, space) > room)
        {
            line.RemoveAt(line.Count - 2);
        }
        // The arrow only follows a link's real last word, which the ellipsis now stands in for.
        foreach (var token in line)
        {
            token.ArrowAfter = false;
        }
    }

    // Merges neighbours of one tone, link and card id into runs, places each at the running x and adds the arrow and a hit per link run.
    private static void Emit<TSurface>(Pen<TSurface> pen, ChatMarkdownLayout result, List<Token> line, float x, float y, float size, float lineHeight, float space)
    {
        var cx = x;
        var i = 0;
        while (i < line.Count)
        {
            var first = line[i];
            var text = first.Text;
            var j = i + 1;
            while (j < line.Count && !line[j - 1].ArrowAfter && line[j].Tone == first.Tone && line[j].Link == first.Link
                && line[j].CardId == first.CardId && (first.CardId is null || line[j].Glued))
            {
                text += (line[j].Glued ? string.Empty : " ") + line[j].Text;
                j++;
            }
            var start = cx + (i == 0 ? 0 : Gap(first, space));
            var w = pen.Measure(text, size).Width;
            result.Items.Add(new CardItem(CardItemKind.Text, start, y, w + 1, lineHeight, text, size, first.Tone));
            result.Lines.Add(new CardLine(text, start, y, w, lineHeight, size));
            var end = start + w;
            var hitW = w;
            if (line[j - 1].ArrowAfter)
            {
                result.Items.Add(new CardItem(CardItemKind.Arrow, end + 4, y + lineHeight / 2 - 4, 8, 8));
                end += ArrowWidth;
                hitW += ArrowWidth;
            }
            if (first.Link >= 0)
            {
                result.Hits.Add(new CardHit(LinkPrefix + first.Link, start, y, hitW, lineHeight));
            }
            if (first.CardId is not null)
            {
                result.Hits.Add(new CardHit(CardPrefix + first.CardId, start, y, w, lineHeight));
                result.CardIds.Add(first.CardId);
            }
            cx = end;
            i = j;
        }
    }
}

/// <summary>What <see cref="ChatMarkdown.Layout{TSurface}"/> made of an answer: the card's parts, from the layout's own origin.</summary>
public sealed class ChatMarkdownLayout
{
    /// <summary>The parts to draw.</summary>
    public List<CardItem> Items { get; } = [];

    /// <summary>The text lines (one per styled run, so two runs of a line stand side by side).</summary>
    public List<CardLine> Lines { get; } = [];

    /// <summary>The pressable places: <c>link:&lt;n&gt;</c> over each run of a link's words.</summary>
    public List<CardHit> Hits { get; } = [];

    /// <summary>The card ids found in the text, in order, one per <c>card:&lt;id&gt;</c> hit.</summary>
    public List<string> CardIds { get; } = [];

    /// <summary>The links' URLs, by the <c>n</c> of their hits.</summary>
    public List<string> Links { get; init; } = [];

    /// <summary>The height of what was laid out.</summary>
    public float Height { get; set; }

    /// <summary>True when the lines ran out before the answer did.</summary>
    public bool Truncated { get; set; }
}
