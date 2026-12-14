namespace Pilot.Buddy;

/// <summary>
/// The digest the cat shows once when the person is back (#1846): "While you were away", the counts in words (failures first, then asks, then merged or
/// landed, a zero count left out) and a row per item that came in and is still open. A row press hands the GUI that item's card or flight (hit id
/// <c>row:&lt;index&gt;</c>; a say has no link and opens the chat), and "Later" (hit id <see cref="LaterId"/>) ends the digest. The border and the header icon
/// are those of the most serious item, and each row has an icon of its kind, so colour never carries the meaning alone. A title or second line too long for the
/// card ends in an ellipsis with its whole text in <see cref="BuddyCard.Tooltips"/>; more rows than <see cref="MaxRows"/> end in a line that says how many are left.
/// </summary>
public sealed class DigestCard : BuddyCard
{
    /// <summary>The card's width.</summary>
    public const float CardWidth = 336;

    /// <summary>The most rows drawn.</summary>
    public const int MaxRows = 6;

    /// <summary>The title, and the dismiss button's hit id.</summary>
    public const string Title = "While you were away", LaterId = "later";

    /// <summary>The dismiss button's height.</summary>
    public const float ButtonHeight = 28;

    private CardTone? _edge;

    private DigestCard()
    {
        Width = CardWidth;
    }

    /// <inheritdoc />
    protected override CardTone? Edge => _edge;

    /// <summary>The counts in words, e.g. "1 failed · 2 ask you · 3 merged or landed"; only the non-zero ones.</summary>
    public static string Counts(BuddyDigest digest)
    {
        var parts = new List<string>();
        if (digest.Failures > 0)
        {
            parts.Add($"{digest.Failures} failed");
        }
        if (digest.Asks > 0)
        {
            parts.Add($"{digest.Asks} {(digest.Asks == 1 ? "asks" : "ask")} you");
        }
        if (digest.Landed > 0)
        {
            parts.Add($"{digest.Landed} merged or landed");
        }
        return string.Join(" · ", parts);
    }

    private static CardItemKind IconOf(NoticeKind kind) => kind switch
    {
        NoticeKind.Trouble => CardItemKind.ErrorIcon,
        NoticeKind.Ask => CardItemKind.WarnIcon,
        _ => CardItemKind.OkIcon,
    };

    /// <summary>Lays <paramref name="digest"/> out. <paramref name="hovered"/> is the hit id under the pointer (<c>row:N</c>), which gets the highlight and, when cut, its whole text.</summary>
    public static DigestCard Build<TSurface>(Pen<TSurface> pen, BuddyDigest digest, string? hovered = null)
    {
        var card = new DigestCard();
        var inner = CardWidth - 2 * Padding;
        var lineH = LineHeight(pen, 13);
        var smallH = LineHeight(pen, 12);
        var titleH = LineHeight(pen, 14);
        var worst = digest.Failures > 0 ? NoticeKind.Trouble : digest.Asks > 0 ? NoticeKind.Ask : NoticeKind.GoodNews;
        card._edge = worst switch { NoticeKind.Trouble => CardTone.Bad, NoticeKind.Ask => CardTone.Warn, _ => null };

        var y = Padding;
        card.Items.Add(new CardItem(IconOf(worst), Padding, y + (titleH - PeekCard.IconSize) / 2, PeekCard.IconSize, PeekCard.IconSize));
        var textX = Padding + PeekCard.IconSize + PeekCard.IconGap;
        card.AddLine(pen, Title, textX, y, CardWidth - Padding - textX, 14, CardTone.Header);
        y += titleH + 2;
        y = card.AddWrapped(pen, Counts(digest), Padding, y, inner, 13, CardTone.Muted, 2, "counts");
        y += Gap;
        card.Items.Add(new CardItem(CardItemKind.Rule, Padding, y, inner, 1));
        y += 1 + Gap;

        var shown = Math.Min(MaxRows, digest.Items.Count);
        var hoverY = -1f;
        var hoverId = hovered;
        for (var i = 0; i < shown; i++)
        {
            var item = digest.Items[i];
            var id = $"row:{i}";
            var top = y;
            if (id == hovered)
            {
                // Under the row's own parts, over its hit rectangle.
                var rowH = lineH + (item.Body.Length > 0 ? smallH : 0);
                card.Items.Add(new CardItem(CardItemKind.RowHover, 4, top - 4, CardWidth - 8, rowH + 8));
                hoverY = top + rowH + 4;
            }
            card.Items.Add(new CardItem(IconOf(item.Kind), Padding, y + (lineH - PeekCard.IconSize) / 2, PeekCard.IconSize, PeekCard.IconSize));
            var rowX = Padding + PeekCard.IconSize + PeekCard.IconGap;
            var room = CardWidth - Padding - rowX;
            card.AddLine(pen, item.Title, rowX, y, room, 13, CardTone.Body, id);
            y += lineH;
            if (item.Body.Length > 0)
            {
                card.AddLine(pen, item.Body, rowX, y, room, 12, CardTone.Muted, id + ":where");
                y += smallH;
            }
            card.Hits.Add(new CardHit(id, 0, top - 4, CardWidth, y - top + 8));
            y += Gap;
        }
        if (digest.Items.Count > shown)
        {
            card.AddLine(pen, $"+ {digest.Items.Count - shown} more in the GUI", Padding, y, inner, 13, CardTone.Muted);
            y += lineH + Gap;
        }
        card.Items.Add(new CardItem(CardItemKind.Box, Padding, y, inner, ButtonHeight));
        var labelW = pen.Measure(SpeechBubble.LaterLabel, 13).Width;
        var labelX = Padding + (inner - labelW) / 2;
        var labelY = y + (ButtonHeight - lineH) / 2;
        card.Items.Add(new CardItem(CardItemKind.Text, labelX, labelY, labelW + 1, lineH, SpeechBubble.LaterLabel, 13, CardTone.Button));
        card.Lines.Add(new CardLine(SpeechBubble.LaterLabel, labelX, labelY, labelW + 1, lineH, 13));
        card.Hits.Add(new CardHit(LaterId, Padding, y, inner, ButtonHeight));
        card.Height = y + ButtonHeight + Padding;
        if (hoverId is not null && hoverY >= 0)
        {
            // The title or the second line, whichever the row cut; the title's whole text first.
            if (card.Tooltips.TryGetValue(hoverId, out var whole) || card.Tooltips.TryGetValue(hoverId + ":where", out whole))
            {
                card.AddTip(pen, whole, hoverY);
            }
        }
        return card;
    }
}
