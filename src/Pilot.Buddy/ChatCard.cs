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

    /// <summary>The most lines of an ask's question, of the question the person said (the muted header of the answer) and of a refusal.</summary>
    public const int MaxQuestionLines = 3, MaxAskedLines = 2, MaxRefusalLines = 2;

    /// <summary>
    /// The tallest the answer's scroll area gets, in design pixels (the shared constant the window's size is measured with): about eleven lines of 13 px text.
    /// A shorter answer makes the area only as tall as itself; a longer one fills it and scrolls by whole lines.
    /// </summary>
    public const float AnswerMaxHeight = 200;

    /// <summary>The thin scroll indicator's width and its gap to the text.</summary>
    public const float ScrollBarWidth = 3, ScrollBarGap = 5;

    /// <summary>The hit id of the link that opens the peek card.</summary>
    public const string SessionsId = "sessions";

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

    /// <summary>The first line shown when the answer is followed to its newest text; 0 when all of it fits (nothing scrolls).</summary>
    public int FollowTop { get; private set; }

    /// <summary>Lays out the chat card for the chat's state. <paramref name="top"/> is the first answer line to show (a scroll position), null to follow the newest text.</summary>
    public static ChatCard Build<TSurface>(Pen<TSurface> pen, BuddyChat chat, int? top = null, string? hovered = null, Func<string, string>? cardTip = null)
    {
        var card = new ChatCard();
        var inner = CardWidth - 2 * Padding;
        var y = Padding;

        if (chat.PendingAsk is { } ask)
        {
            card._ask = true;
            card.Items.Add(new CardItem(CardItemKind.WarnIcon, Padding, y + 1, SpeechBubble.IconSize, SpeechBubble.IconSize));
            var textX = Padding + SpeechBubble.IconSize + SpeechBubble.IconGap;
            y = card.AddWrapped(pen, ask.Question, textX, y, CardWidth - Padding - textX, 14, CardTone.Header, MaxQuestionLines, "question") + Gap;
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
            y = card.AddAnswer(pen, answer, y, inner, top) + Gap;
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

        y += card.Input(pen, chat, y, inner);
        if (chat.DisabledReason is null && chat.Input.Length == 0 && chat.PendingAsk is null)
        {
            y += 6;
            y = card.Link(pen, BuddyChat.WhatsGoingOn, "whatsgoing", y, inner, arrow: false);
        }
        // The peek card is one link away now that a click on the cat opens the chat.
        y += 6;
        y = card.Link(pen, "Sessions", SessionsId, y, inner, arrow: false);
        card.Height = y + Padding;
        card.ShowHover(pen, hovered, cardTip);
        return card;
    }

    /// <summary>The hit id over the cut asked lines: hover only, it does nothing when pressed.</summary>
    public const string AskedId = "asked";

    /// <summary>The most lines of a card id's tooltip: the id, the bin and kind, a long title in full, the subject.</summary>
    public const int MaxTipLines = 10;

    /// <summary>The tooltip text the hovered hit shows, or null: a card id's from <paramref name="cardTip"/>, the whole asked line when it was cut.</summary>
    public static string? TipFor(ChatCard card, string? hovered, Func<string, string>? cardTip)
    {
        if (hovered is null)
        {
            return null;
        }
        if (hovered == AskedId)
        {
            return card.Tooltips.GetValueOrDefault("asked");
        }
        return hovered.StartsWith(ChatMarkdown.CardPrefix, StringComparison.Ordinal) && cardTip is not null ? cardTip(hovered[ChatMarkdown.CardPrefix.Length..]) : null;
    }

    // The hovered id run turns accent with an underline and its tooltip is laid over the card, under the line (above it when it would run off). The card's
    // height and hits stay as they were, so nothing moves under the pointer.
    private void ShowHover<TSurface>(Pen<TSurface> pen, string? hovered, Func<string, string>? cardTip)
    {
        if (hovered is null || Hits.FirstOrDefault(h => h.Id == hovered) is not { } hit)
        {
            return;
        }
        if (TipFor(this, hovered, cardTip) is not { } tip)
        {
            return;
        }
        if (hovered != AskedId)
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
        Hits.AddRange(md.Hits.Select(h => h with { X = h.X + Padding, Y = h.Y + y }));
        if (md.Truncated)
        {
            Tooltips["asked"] = asked;
        }
        return y + md.Height;
    }

    // The whole answer is laid out first; the card gets only the whole lines inside the window (Pen has no clipping), so no line is drawn half-way.
    private float AddAnswer<TSurface>(Pen<TSurface> pen, string answer, float y, float inner, int? top)
    {
        var size = 13f;
        var lineH = LineHeight(pen, size);
        var md = ChatMarkdown.Layout(pen, answer, 0, 0, inner, size, lineH, int.MaxValue);
        var scrolls = md.Height > AnswerMaxHeight;
        if (scrolls)
        {
            // Room for the indicator beside the text.
            inner -= ScrollBarWidth + ScrollBarGap;
            md = ChatMarkdown.Layout(pen, answer, 0, 0, inner, size, lineH, int.MaxValue);
        }
        LinkUrls = md.Links;
        var rows = md.Lines.Select(l => l.Y).Distinct().Order().ToList();
        AnswerRows = rows.Count;
        if (rows.Count == 0)
        {
            return y;
        }
        // The newest lines: the first row from which the rest fits in the window.
        var follow = 0;
        while (follow < rows.Count - 1 && rows[^1] + lineH - rows[follow] > AnswerMaxHeight)
        {
            follow++;
        }
        FollowTop = follow;
        var first = Math.Clamp(top ?? follow, 0, follow);
        TopRow = first;
        var last = first;
        while (last + 1 < rows.Count && rows[last + 1] + lineH - rows[first] <= AnswerMaxHeight)
        {
            last++;
        }
        var from = rows[first];
        var to = rows[last] + lineH;
        var shift = y - from;
        bool Shown(float itemY) => itemY >= from && itemY < to;
        Items.AddRange(md.Items.Where(i => Shown(i.Y)).Select(i => i with { X = i.X + Padding, Y = i.Y + shift }));
        Lines.AddRange(md.Lines.Where(l => Shown(l.Y)).Select(l => l with { X = l.X + Padding, Y = l.Y + shift }));
        Hits.AddRange(md.Hits.Where(h => Shown(h.Y)).Select(h => h with { X = h.X + Padding, Y = h.Y + shift }));
        var height = scrolls ? AnswerMaxHeight : to - from;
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

    private void Button<TSurface>(Pen<TSurface> pen, string id, string label, float y, float width)
    {
        Items.Add(new CardItem(CardItemKind.Box, Padding, y, width, ButtonHeight));
        var (fit, cut) = Fit(pen, label, 13, width - 16);
        var textW = pen.Measure(fit, 13).Width;
        var lineH = LineHeight(pen, 13);
        var left = Padding + (width - textW) / 2;
        var top = y + (ButtonHeight - lineH) / 2;
        Items.Add(new CardItem(CardItemKind.Text, left, top, textW + 1, lineH, fit, 13, CardTone.Button));
        Lines.Add(new CardLine(fit, left, top, textW + 1, lineH, 13));
        if (cut)
        {
            Tooltips[id] = label;
        }
        Hits.Add(new CardHit(id, Padding, y, width, ButtonHeight));
    }

    private float Link<TSurface>(Pen<TSurface> pen, string text, string id, float y, float width, bool arrow = true)
    {
        var textW = pen.Measure(text, 13).Width;
        AddLine(pen, text, Padding, y, MathF.Min(width, textW + 1), 13, CardTone.Accent);
        var lineH = LineHeight(pen, 13);
        if (arrow)
        {
            Items.Add(new CardItem(CardItemKind.Arrow, Padding + textW + 4, y + lineH / 2 - 4, 8, 8));
        }
        Hits.Add(new CardHit(id, Padding, y, textW + (arrow ? 14 : 0), lineH));
        return y + lineH;
    }

    private float Input<TSurface>(Pen<TSurface> pen, BuddyChat chat, float y, float width)
    {
        var disabled = chat.DisabledReason;
        Items.Add(new CardItem(CardItemKind.Box, Padding, y, width, InputHeight));
        var lineH = LineHeight(pen, 13);
        var top = y + (InputHeight - lineH) / 2;
        var room = width - 20;
        if (disabled is not null)
        {
            // Not hidden: the box stays, and the reason is its text.
            AddLine(pen, disabled, Padding + 10, top, room, 13, CardTone.Muted, "input");
        }
        else if (chat.Input.Length == 0)
        {
            AddLine(pen, BuddyChat.Placeholder, Padding + 10, top, room, 13, CardTone.Muted);
            Items.Add(new CardItem(CardItemKind.Cursor, Padding + 10, top, 1, lineH));
        }
        else
        {
            // What is typed shows its end, with an ellipsis in front of what scrolled out: the cursor is always in view.
            var shown = chat.Input;
            while (shown.Length > 1 && pen.Measure(shown, 13).Width > room - 4)
            {
                shown = shown[1..];
            }
            if (shown.Length < chat.Input.Length)
            {
                shown = TextWrap.Ellipsis + shown[1..];
                Tooltips["input"] = chat.Input;
            }
            var w = pen.Measure(shown, 13).Width;
            Items.Add(new CardItem(CardItemKind.Text, Padding + 10, top, w + 1, lineH, shown, 13, CardTone.Button));
            Lines.Add(new CardLine(shown, Padding + 10, top, w + 1, lineH, 13));
            Items.Add(new CardItem(CardItemKind.Cursor, Padding + 10 + w + 1, top, 1, lineH));
        }
        Hits.Add(new CardHit("input", Padding, y, width, InputHeight));
        return InputHeight;
    }
}
