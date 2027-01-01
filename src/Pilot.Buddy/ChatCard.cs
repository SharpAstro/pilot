using DIR.Lib;
using Pilot.Contracts;

namespace Pilot.Buddy;

/// <summary>
/// The chat under the bubble when the cat is clicked (#1357; a deliberate addition to the design, whose screens do not show it): the watchtower's ask with
/// its choices as buttons (<c>choice:&lt;i&gt;</c>), its answer as it streams in (a long one ends in "more in the GUI" with a link, <c>more</c>), what the
/// node refused, and the one-line input (<c>input</c>), which stays on screen disabled with the reason when the watchtower is down. The idle cat's
/// shortcut <c>whatsgoing</c> asks "What's going on?".
/// </summary>
public sealed class ChatCard : BuddyCard
{
    /// <summary>The card's width, as an ask's bubble.</summary>
    public const float CardWidth = SpeechBubble.AskWidth;

    /// <summary>The input's and a choice button's heights.</summary>
    public const float InputHeight = 30, ButtonHeight = 28;

    /// <summary>The most lines of an ask's question and of what Always allow would keep, of the question the person said (the muted header of the answer) and of a refusal.</summary>
    public const int MaxQuestionLines = 3, MaxKeepsLines = 3, MaxAskedLines = 2, MaxRefusalLines = 2;

    /// <summary>
    /// The tallest the answer's scroll area gets, in design pixels (the shared constant the window's size is measured with): about eleven lines of 13 px text.
    /// A shorter answer makes the area only as tall as itself; a longer one fills it and scrolls by whole lines.
    /// </summary>
    public const float AnswerMaxHeight = 200;

    /// <summary>
    /// The fewest lines a long answer keeps of its area while the card says why the watchtower does not run (<see cref="StandingId"/>). Those words take their
    /// room from the answer, so the two together are never taller than <see cref="AnswerMaxHeight"/> and the window, sized for that, does not grow for them.
    /// </summary>
    public const int MinAnswerLines = 3;

    /// <summary>The thin scroll indicator's width and its gap to the text.</summary>
    public const float ScrollBarWidth = 3, ScrollBarGap = 5;

    /// <summary>The hit id of the link that opens the peek card.</summary>
    public const string SessionsId = "sessions";

    /// <summary>
    /// Where an input method's candidates belong, in the card's design pixels: at the start of what it composes, so they do not run along with each key, else at the
    /// cursor. Null while the input takes no text.
    /// </summary>
    public RectF32? Typing { get; private set; }

    /// <summary>The hit ids of the revealed card's cut lines (hover only): its summary and its note (the closed outcome, the words line).</summary>
    public const string RevealSummaryId = "revealsummary", RevealNoteId = "revealnote";

    /// <summary>The hit id prefixes of a revealed card's choice button (<c>cardchoice:&lt;id&gt;:&lt;n&gt;</c>, n its 1-based number) and its link in the GUI (<c>cardgui:&lt;id&gt;</c>).</summary>
    public const string ChoicePrefix = "cardchoice:", GuiPrefix = "cardgui:";

    /// <summary>The most lines of a revealed card's summary.</summary>
    public const int MaxSummaryLines = 3;

    /// <summary>The most lines of a revealed pairing: its title and its summary whole, as what that says of the machine that asks has to be known before it is opened.</summary>
    public const int MaxPairingLines = 9;

    /// <summary>The reveal's indent.</summary>
    public const float RevealIndent = 8;

    // The reveal's own parts, from its top in whole-line units (a line of text, a button): a unit is shown whole or not at all, so the answer's scroll by lines never cuts a button.
    private readonly List<(float Start, float End)> _units = [];

    private bool _ask;

    private ChatCard()
    {
        Width = CardWidth;
    }

    /// <inheritdoc />
    protected override bool AmberBorder => _ask;

    /// <summary>The buttons of the pending ask, in order: <c>choice:&lt;i&gt;</c> presses <c>Choices[i]</c>.</summary>
    public IReadOnlyList<ChoiceButton> Choices { get; private set; } = [];

    /// <summary>The URLs of the answer's links: <c>link:&lt;n&gt;</c> presses <c>LinkUrls[n]</c>.</summary>
    public IReadOnlyList<string> LinkUrls { get; private set; } = [];

    /// <summary>The answer's scroll area in the card's own pixels, or null with no answer.</summary>
    public (float X, float Y, float W, float H)? AnswerArea { get; private set; }

    /// <summary>How many lines the whole answer has.</summary>
    public int AnswerRows { get; private set; }

    /// <summary>The index of the first answer line shown (0 is the top).</summary>
    public int TopRow { get; private set; }

    /// <summary>The id of the card revealed in the answer, null with none drawn.</summary>
    public string? RevealedId { get; private set; }

    /// <summary>The answer line (index into the lines counted by <see cref="AnswerRows"/>) the reveal starts at, -1 with none.</summary>
    public int RevealFirstRow { get; private set; } = -1;

    /// <summary>How many answer lines the reveal takes.</summary>
    public int RevealRows { get; private set; }

    /// <summary>The first line shown when the answer is followed to its newest text; 0 when all of it fits (nothing scrolls).</summary>
    public int FollowTop { get; private set; }

    /// <summary>Lays out the chat card for the chat's state. <paramref name="top"/> is the first answer line to show (a scroll position), null to follow the newest text.</summary>
    public static ChatCard Build<TSurface>(Pen<TSurface> pen, BuddyChat chat, int? top = null, string? hovered = null, Func<string, string>? cardTip = null, CardRow? revealed = null, bool revealInView = false, int hoveredNth = 0, int revealedNth = 0)
    {
        var card = new ChatCard();
        var inner = CardWidth - 2 * Padding;
        var y = Padding;

        if (chat.PendingAsk is { } ask)
        {
            card._ask = true;
            card.Items.Add(new CardItem(CardItemKind.WarnIcon, Padding, y + 1, SpeechBubble.IconSize, SpeechBubble.IconSize));
            var textX = Padding + SpeechBubble.IconSize + SpeechBubble.IconGap;
            y = card.AddAskText(pen, ask.Question, textX, y, CardWidth - Padding - textX, 14, CardTone.Header, MaxQuestionLines, AskTextId) + Gap;
            if (ask.Keeps is { } keeps)
            {
                // Over the buttons, so how wide Always allow is is read before it is pressed; whole on hover when it does not fit.
                y = card.AddAskText(pen, keeps, Padding, y, inner, 13, CardTone.Body, MaxKeepsLines, AskKeepsId) + Gap;
            }
            card.Choices = ask.Choices;
            for (var i = 0; i < ask.Choices.Count; i++)
            {
                card.Button(pen, $"choice:{i}", ask.Choices[i].Label, y, inner);
                y += ButtonHeight + 6;
            }
            if (ask.Choices.Count == 0)
            {
                y = card.Link(pen, "Answer in the GUI", "more", y, inner) + Gap;
            }
            else
            {
                y += Gap - 6;
            }
        }

        var answer = chat.Answer;
        if (answer is not null)
        {
            if (chat.Question is { Length: > 0 } asked)
            {
                y = card.AddAsked(pen, asked, y, inner) + 4;
            }
            var lineH = LineHeight(pen, 13);
            var area = MathF.Max(MinAnswerLines * lineH, AnswerMaxHeight - StandingHeight(pen, chat, inner));
            y = card.AddAnswer(pen, answer, y, inner, area, top, revealed, revealInView, revealedNth) + Gap;
            y = card.Link(pen, BuddyChat.MoreInTheGui, "more", y, inner) + Gap;
        }
        else if (chat.Working)
        {
            card.AddLine(pen, "The watchtower is on it.", Padding, y, inner, 13, CardTone.Muted);
            y += LineHeight(pen, 13) + Gap;
        }

        if (chat.Refused is { } refused)
        {
            y = card.AddWrapped(pen, refused, Padding, y, inner, 13, CardTone.Bad, MaxRefusalLines, "refused") + Gap;
        }

        // What the answer left of its area, for the words of a watchtower that does not run.
        var left = AnswerMaxHeight - (card.AnswerArea?.H ?? 0);
        if (chat.DisabledReason is null && chat.Notice is { } notice)
        {
            y = card.AddStanding(pen, notice, Padding, y, inner, left - Gap) + Gap;
        }

        y += card.Input(pen, chat, y, inner, left);
        if (chat.DisabledReason is null && chat.Input.Length == 0 && chat.PendingAsk is null)
        {
            y += 6;
            y = card.Link(pen, BuddyChat.WhatsGoingOn, "whatsgoing", y, inner, arrow: false);
        }
        // The peek card is one link away now that a click on the cat opens the chat.
        y += 6;
        y = card.Link(pen, "Sessions", SessionsId, y, inner, arrow: false);
        card.Height = y + Padding;
        card.ShowHover(pen, hovered, hoveredNth, cardTip);
        return card;
    }

    /// <summary>The hit id over the cut asked lines: hover only, it does nothing when pressed.</summary>
    public const string AskedId = "asked";

    /// <summary>The hit ids over an ask's cut question and its cut 'Always allow keeps' lines: hover only, they show the whole text.</summary>
    public const string AskTextId = "question", AskKeepsId = "askkeeps";

    /// <summary>The hit id over the words of a node or a watchtower that does not run when they are cut, over the input or in it: hover only, the whole text.</summary>
    public const string StandingId = "standing";

    // The space between the input's edge and its text, left and right.
    private const float InputTextInset = 10;

    // How much taller the card is for the whole words of a watchtower that does not run: over the input with their gap, or in it past its first line.
    private static float StandingHeight<TSurface>(Pen<TSurface> pen, BuddyChat chat, float inner)
    {
        float Lines(string text, float width) => LineHeight(pen, 13) * TextWrap.Lines(t => pen.Measure(t, 13).Width, text, width, int.MaxValue).Lines.Count;
        return chat.DisabledReason is { } off ? MathF.Max(0, Lines(off, inner - 2 * InputTextInset) - LineHeight(pen, 13))
            : chat.Notice is { } notice ? Lines(notice, inner) + Gap
            : 0;
    }

    // The words of a watchtower that does not run, whole when they fit in the height; else ended in an ellipsis with the whole on hover.
    private float AddStanding<TSurface>(Pen<TSurface> pen, string text, float x, float y, float width, float height) =>
        AddAskText(pen, text, x, y, width, 13, CardTone.Muted, Math.Max(1, (int)MathF.Floor(height / LineHeight(pen, 13) + 0.001f)), StandingId);

    /// <summary>Whether a hit only shows its line's whole text on hover and does nothing when pressed.</summary>
    public static bool IsCutLine(string id) => id is StandingId or AskedId or AskTextId or AskKeepsId or RevealSummaryId or RevealNoteId;

    // A part of the card, wrapped; one that does not fit its lines ends in an ellipsis and has a hover over it with the whole of it.
    private float AddAskText<TSurface>(Pen<TSurface> pen, string text, float x, float y, float width, float size, CardTone tone, int maxLines, string id)
    {
        var end = AddWrapped(pen, text, x, y, width, size, tone, maxLines, id);
        if (Tooltips.ContainsKey(id))
        {
            Hits.Add(new CardHit(id, x, y, width, end - y));
        }
        return end;
    }

    /// <summary>The most lines of a card id's tooltip: the id, the bin and kind, a long title in full, the subject.</summary>
    public const int MaxTipLines = 10;

    /// <summary>The tooltip text the hovered hit shows, or null: a card id's from <paramref name="cardTip"/>, the whole asked line when it was cut.</summary>
    public static string? TipFor(ChatCard card, string? hovered, Func<string, string>? cardTip)
    {
        if (hovered is null)
        {
            return null;
        }
        if (hovered is StandingId or AskedId or AskTextId or AskKeepsId)
        {
            return card.Tooltips.GetValueOrDefault(hovered);
        }
        if (hovered.StartsWith("reveal", StringComparison.Ordinal) || hovered.StartsWith(ChoicePrefix, StringComparison.Ordinal))
        {
            return card.Tooltips.GetValueOrDefault(hovered);
        }
        return hovered.StartsWith(ChatMarkdown.CardPrefix, StringComparison.Ordinal) && cardTip is not null ? cardTip(hovered[ChatMarkdown.CardPrefix.Length..]) : null;
    }

    // The hovered id run turns accent with an underline and its tooltip is laid over the card, under the line (above it when it would run off). The card's
    // height and hits stay as they were, so nothing moves under the pointer.
    private void ShowHover<TSurface>(Pen<TSurface> pen, string? hovered, int hoveredNth, Func<string, string>? cardTip)
    {
        if (hovered is null || Hits.FirstOrDefault(h => h.Id == hovered && h.Nth == hoveredNth) is not { } hit)
        {
            return;
        }
        if (TipFor(this, hovered, cardTip) is not { } tip)
        {
            return;
        }
        if (hovered.StartsWith(ChatMarkdown.CardPrefix, StringComparison.Ordinal))
        {
            for (var i = 0; i < Items.Count; i++)
            {
                var item = Items[i];
                if (item.Kind == CardItemKind.Text && MathF.Abs(item.X - hit.X) < 0.01f && MathF.Abs(item.Y - hit.Y) < 0.01f)
                {
                    Items[i] = item with { Tone = CardTone.Accent };
                }
            }
            Items.Add(new CardItem(CardItemKind.Underline, hit.X, hit.Y + hit.Height - 2, hit.Width, 1));
        }
        AddTip(pen, tip, hit.Y + hit.Height, MaxTipLines, hit.Y);
    }

    private readonly Dictionary<string, int> _nth = [];

    // The number of the next copy of a card id hit, in layout order (the asked line first); other hits are all 0.
    private int NextNth(string id)
    {
        if (!id.StartsWith(ChatMarkdown.CardPrefix, StringComparison.Ordinal))
        {
            return 0;
        }
        var n = _nth.GetValueOrDefault(id);
        _nth[id] = n + 1;
        return n;
    }

    // The asked line as plain text (no Markdown) in the muted tone, at most MaxAskedLines, its card ids with hits; the whole text is its tooltip when cut.
    private float AddAsked<TSurface>(Pen<TSurface> pen, string asked, float y, float inner)
    {
        const float size = 13;
        var lineH = LineHeight(pen, size);
        var md = ChatMarkdown.LayoutPlain(pen, asked, CardTone.Muted, 0, 0, inner, size, lineH, MaxAskedLines);
        if (md.Truncated)
        {
            // Added before the id hits, so HitAt (the last one wins) finds an id first and the region only where no id is.
            Hits.Add(new CardHit(AskedId, Padding, y, inner, md.Height));
        }
        Items.AddRange(md.Items.Select(i => i with { X = i.X + Padding, Y = i.Y + y }));
        Lines.AddRange(md.Lines.Select(l => l with { X = l.X + Padding, Y = l.Y + y }));
        Hits.AddRange(md.Hits.Select(h => h with { X = h.X + Padding, Y = h.Y + y, Nth = NextNth(h.Id) }));
        if (md.Truncated)
        {
            Tooltips["asked"] = asked;
        }
        return y + md.Height;
    }

    // The whole answer is laid out first; the card gets only the whole lines inside the window (Pen has no clipping), so no line is drawn half-way. A revealed
    // card sits in that content under the row holding its id (at the top for an id of the asked line), counted in whole lines like the answer's own text.
    private float AddAnswer<TSurface>(Pen<TSurface> pen, string answer, float y, float inner, float maxHeight, int? top, CardRow? revealed, bool revealInView, int revealedNth)
    {
        var size = 13f;
        var lineH = LineHeight(pen, size);
        var md = ChatMarkdown.Layout(pen, answer, 0, 0, inner, size, lineH, int.MaxValue);
        var rev = revealed is null ? null : BuildReveal(pen, revealed, inner, lineH);
        var scrolls = md.Height + (rev?.Height ?? 0) > maxHeight;
        if (scrolls)
        {
            // Room for the indicator beside the text.
            inner -= ScrollBarWidth + ScrollBarGap;
            md = ChatMarkdown.Layout(pen, answer, 0, 0, inner, size, lineH, int.MaxValue);
            rev = revealed is null ? null : BuildReveal(pen, revealed, inner, lineH);
        }
        LinkUrls = md.Links;
        // Number the copies of each card id after the asked line's (an id of the asked line opens its reveal at the top of the answer: no answer hit has that Nth).
        foreach (var hit in md.Hits.Where(h => h.Id.StartsWith(ChatMarkdown.CardPrefix, StringComparison.Ordinal)).ToList())
        {
            md.Hits[md.Hits.IndexOf(hit)] = hit with { Nth = NextNth(hit.Id) };
        }

        var insertY = 0f;
        var revH = rev?.Height ?? 0;
        if (rev is not null && revealed is not null && md.Hits.FirstOrDefault(h => h.Id == ChatMarkdown.CardPrefix + revealed.Id && h.Nth == revealedNth) is { } anchor)
        {
            insertY = anchor.Y + lineH;
        }
        // Everything from the reveal's place down moves by its height.
        float Sh(float itemY) => rev is not null && itemY >= insertY - 0.5f ? itemY + revH : itemY;
        var mdItems = md.Items.Select(i => i with { Y = Sh(i.Y) }).ToList();
        var mdLines = md.Lines.Select(l => l with { Y = Sh(l.Y) }).ToList();
        var mdHits = md.Hits.Select(h => h with { Y = Sh(h.Y) }).ToList();

        var rowYs = mdLines.Select(l => l.Y).ToList();
        var revRows = rev is null ? 0 : (int)MathF.Round(revH / lineH);
        for (var k = 0; k < revRows; k++)
        {
            rowYs.Add(insertY + k * lineH);
        }
        var rows = rowYs.Distinct().Order().ToList();
        AnswerRows = rows.Count;
        if (rows.Count == 0)
        {
            return y;
        }
        if (rev is not null && revealed is not null)
        {
            RevealedId = revealed.Id;
            RevealRows = revRows;
            RevealFirstRow = rows.FindIndex(r => r >= insertY - 0.5f);
        }
        // The newest lines: the first row from which the rest fits in the window.
        var follow = 0;
        while (follow < rows.Count - 1 && rows[^1] + lineH - rows[follow] > maxHeight)
        {
            follow++;
        }
        FollowTop = follow;
        var first = Math.Clamp(top ?? follow, 0, follow);
        if (revealInView && rev is not null && RevealFirstRow >= 0)
        {
            // The reveal in view, with the line holding its id above it when both fit.
            var end = Math.Min(RevealFirstRow + revRows, rows.Count) - 1;
            var want = Math.Max(0, RevealFirstRow - 1);
            if (rows[end] + lineH - rows[want] > maxHeight)
            {
                want = RevealFirstRow;
            }
            first = Math.Clamp(want, 0, follow);
        }
        TopRow = first;
        var last = first;
        while (last + 1 < rows.Count && rows[last + 1] + lineH - rows[first] <= maxHeight)
        {
            last++;
        }
        var from = rows[first];
        var to = rows[last] + lineH;
        var shift = y - from;
        bool Shown(float itemY) => itemY >= from && itemY < to;
        Items.AddRange(mdItems.Where(i => Shown(i.Y)).Select(i => i with { X = i.X + Padding, Y = i.Y + shift }));
        Lines.AddRange(mdLines.Where(l => Shown(l.Y)).Select(l => l with { X = l.X + Padding, Y = l.Y + shift }));
        Hits.AddRange(mdHits.Where(h => Shown(h.Y)).Select(h => h with { X = h.X + Padding, Y = h.Y + shift }));
        if (rev is not null)
        {
            // A button of the reveal shows whole or not at all, never cut by the window's edge; its text scrolls by lines, as the answer's does.
            bool UnitShown(float localY)
            {
                foreach (var (s0, e0) in rev._units)
                {
                    if (localY >= s0 - 0.01f && localY < e0 - 0.01f)
                    {
                        return insertY + s0 >= from - 0.01f && insertY + e0 <= to + 0.01f;
                    }
                }
                return false;
            }
            float At(float localY) => localY + insertY + shift;
            Items.AddRange(rev.Items.Where(i => UnitShown(i.Y)).Select(i => i with { Y = At(i.Y) }));
            Lines.AddRange(rev.Lines.Where(l => UnitShown(l.Y)).Select(l => l with { Y = At(l.Y) }));
            Hits.AddRange(rev.Hits.Where(h => !IsCutLine(h.Id) && UnitShown(h.Y)).Select(h => h with { Y = At(h.Y) }));
            // A hover over cut text covers the lines of it that show.
            foreach (var hit in rev.Hits.Where(h => IsCutLine(h.Id)))
            {
                var (start, end) = (MathF.Max(insertY + hit.Y, from), MathF.Min(insertY + hit.Y + hit.Height, to));
                if (end - start > 0.5f)
                {
                    Hits.Add(hit with { Y = start + shift, Height = end - start });
                }
            }
            foreach (var (id, text) in rev.Tooltips)
            {
                Tooltips[id] = text;
            }
        }
        var height = scrolls ? maxHeight : to - from;
        AnswerArea = (Padding, y, CardWidth - 2 * Padding, height);
        if (scrolls)
        {
            // The indicator: a thin track with a thumb whose size and place say how much there is and where the window is.
            var barX = CardWidth - Padding - ScrollBarWidth;
            Items.Add(new CardItem(CardItemKind.ScrollTrack, barX, y, ScrollBarWidth, height));
            var thumbH = MathF.Max(12, height * (to - from) / (rows[^1] + lineH));
            var travel = height - thumbH;
            var thumbY = follow == 0 ? 0 : travel * first / follow;
            Items.Add(new CardItem(CardItemKind.ScrollThumb, barX, y + thumbY, ScrollBarWidth, thumbH));
        }
        return y + height;
    }

    // The revealed card as the bubble shows one, laid out from y 0 in whole lines: its summary (wrapped, cut with the whole text on hover), a button per choice
    // (or a muted line for a choice that needs words, or closed: <outcome>), and the link that opens it in the GUI.
    private static ChatCard BuildReveal<TSurface>(Pen<TSurface> pen, CardRow card, float inner, float lineH)
    {
        var r = new ChatCard();
        var x = Padding + RevealIndent;
        var w = inner - RevealIndent;
        var y = 0f;
        void Unit(float used)
        {
            var h = MathF.Ceiling(used / lineH - 0.001f) * lineH;
            r._units.Add((y, y + h));
            y += h;
        }
        void Wrapped(string text, CardTone tone, int lines, string id)
        {
            var after = r.AddWrapped(pen, text, x, y, w, 13, tone, lines, id);
            if (r.Tooltips.ContainsKey(id))
            {
                r.Hits.Add(new CardHit(id, x, y, w, after - y));
            }
            // A unit a line, so a text taller than the area (a small one, while the card says why the watchtower does not run) is scrolled through, not left out.
            for (var n = (int)MathF.Round((after - y) / lineH); n > 0; n--)
            {
                Unit(lineH);
            }
        }

        if (card.Kind == CardKinds.SessionAsk && card.Detail is { Length: > 0 } call)
        {
            // A session's ask (#2243): its Allow once is pressed here, so the whole call it runs is here, every line of it; the reveal scrolls.
            foreach (var line in call.Split('\n').Where(l => !string.IsNullOrWhiteSpace(l)))
            {
                Wrapped(line.Trim(), CardTone.Body, int.MaxValue, RevealSummaryId);
            }
        }
        else
        {
            Wrapped(SummaryOf(card), CardTone.Body, card.Pairing is null ? MaxSummaryLines : MaxPairingLines, RevealSummaryId);
        }
        if (card.State == CardState.Open)
        {
            var asks = false;
            if (OnlyOpens(card) is { } open)
            {
                // No choice is shown here: one button opens the card, so a stray click on the bubble sends nothing.
                r.Button(pen, GuiPrefix + card.Id, open, y, w, x);
                Unit(ButtonHeight + 4);
            }
            for (var i = 0; OnlyOpens(card) is null && i < card.Choices.Length; i++)
            {
                if (card.Choices[i].AsksFor is not null)
                {
                    asks = true;
                    continue;
                }
                r.Button(pen, $"{ChoicePrefix}{card.Id}:{i + 1}", card.Choices[i].Label, y, w, x);
                // The button and a gap below it, in whole lines.
                Unit(ButtonHeight + 4);
            }
            if (asks)
            {
                Wrapped("A choice that needs your words is answered in the GUI.", CardTone.Muted, 2, RevealNoteId);
            }
        }
        else
        {
            Wrapped(card.Outcome is { Length: > 0 } outcome ? $"closed: {outcome}" : "closed", CardTone.Muted, 2, RevealNoteId);
        }
        if (card.State != CardState.Open || OnlyOpens(card) is null)
        {
            r.Link(pen, "Open in the GUI", GuiPrefix + card.Id, y, w, x: x);
            Unit(lineH);
        }
        r.Height = y;
        return r;
    }

    /// <summary>What the one button of a card is called that shows none of its choices here, a pairing's and one with a choice list (<see cref="ChoiceListRule"/>); null for a card whose choices are buttons.</summary>
    public static string? OnlyOpens(CardRow card) => card.Pairing is not null ? ChoiceListRule.OpenLabel : ChoiceListRule.IsList(card) ? ChoiceListRule.ChooseLabel : null;

    /// <summary>What a revealed card says it is: its summary, else the start of its detail, else its title; one line of text for the wrap. A pairing's is its title, which names the machine, and its summary.</summary>
    public static string SummaryOf(CardRow card) =>
        (card.Pairing is not null ? card.Summary is { Length: > 0 } more ? $"{card.Title}. {more}" : card.Title
            : card.Summary is { Length: > 0 } s ? s : card.Detail is { Length: > 0 } d ? d : card.Title).ReplaceLineEndings(" ").Trim();

    private void Button<TSurface>(Pen<TSurface> pen, string id, string label, float y, float width, float x = Padding)
    {
        Items.Add(new CardItem(CardItemKind.Box, x, y, width, ButtonHeight));
        var (fit, cut) = Fit(pen, label, 13, width - 16);
        var textW = pen.Measure(fit, 13).Width;
        var lineH = LineHeight(pen, 13);
        var left = x + (width - textW) / 2;
        var top = y + (ButtonHeight - lineH) / 2;
        Items.Add(new CardItem(CardItemKind.Text, left, top, textW + 1, lineH, fit, 13, CardTone.Button));
        Lines.Add(new CardLine(fit, left, top, textW + 1, lineH, 13));
        if (cut)
        {
            Tooltips[id] = label;
        }
        Hits.Add(new CardHit(id, x, y, width, ButtonHeight));
    }

    private float Link<TSurface>(Pen<TSurface> pen, string text, string id, float y, float width, bool arrow = true, float x = Padding)
    {
        var textW = pen.Measure(text, 13).Width;
        AddLine(pen, text, x, y, MathF.Min(width, textW + 1), 13, CardTone.Accent);
        var lineH = LineHeight(pen, 13);
        if (arrow)
        {
            Items.Add(new CardItem(CardItemKind.Arrow, x + textW + 4, y + lineH / 2 - 4, 8, 8));
        }
        Hits.Add(new CardHit(id, x, y, textW + (arrow ? 14 : 0), lineH));
        return y + lineH;
    }

    private float Input<TSurface>(Pen<TSurface> pen, BuddyChat chat, float y, float width, float left)
    {
        var disabled = chat.DisabledReason;
        var (boxAt, hitAt) = (Items.Count, Hits.Count);
        var lineH = LineHeight(pen, 13);
        var top = y + (InputHeight - lineH) / 2;
        var room = width - 2 * InputTextInset;
        var height = InputHeight;
        if (disabled is not null)
        {
            // Not hidden: the box stays, and the reason is its text, so the box is as tall as it wraps.
            height = AddStanding(pen, disabled, Padding + InputTextInset, top, room, left + lineH) - top + InputHeight - lineH;
        }
        else if (chat.Input.Length + chat.Composing.Text.Length == 0)
        {
            AddLine(pen, BuddyChat.Placeholder, Padding + 10, top, room, 13, CardTone.Muted);
            Items.Add(new CardItem(CardItemKind.Cursor, Padding + 10, top, 1, lineH));
            Typing = new RectF32(Padding + 10, top, 1, lineH);
        }
        else
        {
            // What is typed shows its end, with an ellipsis in front of what scrolled out: the cursor is always in view.
            var (composing, caret) = chat.Composing;
            var whole = chat.Input + composing;
            var shown = whole;
            while (shown.Length > 2 && pen.Measure(shown, 13).Width > room - 4)
            {
                shown = WithoutFirst(shown);
            }
            if (shown.Length < whole.Length)
            {
                shown = TextWrap.Ellipsis + WithoutFirst(shown);
                Tooltips["input"] = whole;
            }
            var w = pen.Measure(shown, 13).Width;
            // Where the last so many characters begin.
            float Before(int last) => last == 0 ? w : pen.Measure(shown[..Math.Max(0, shown.Length - last)], 13).Width;
            Items.Add(new CardItem(CardItemKind.Text, Padding + 10, top, w + 1, lineH, shown, 13, CardTone.Button));
            Lines.Add(new CardLine(shown, Padding + 10, top, w + 1, lineH, 13));
            var from = Before(composing.Length);
            if (composing.Length > 0)
            {
                // Underlined, as the window's fields have it: not yet text.
                Items.Add(new CardItem(CardItemKind.Underline, Padding + 10 + from, top + lineH - 1, w - from, 1));
            }
            Items.Add(new CardItem(CardItemKind.Cursor, Padding + 10 + Before(composing.Length - caret) + 1, top, 1, lineH));
            Typing = new RectF32(Padding + 10 + from, top, 1, lineH);
        }
        Items.Insert(boxAt, new CardItem(CardItemKind.Box, Padding, y, width, height));
        // Under the hover of a cut reason, which is found first.
        Hits.Insert(hitAt, new CardHit("input", Padding, y, width, height));
        return height;
    }

    private static string WithoutFirst(string text) => text[(char.IsSurrogatePair(text, 0) ? 2 : 1)..];
}
