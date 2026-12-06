using Pilot.Contracts;

namespace Pilot.Ui;

/// <summary>
/// The card a <see cref="PilotLink"/> names, asked of its node with <c>card-show</c> the moment the window takes the link (PIL1716), so the notifications
/// panel shows it before the first snapshot (8.5 s on a closed GUI) arrives. <see cref="Merge"/> adds the fetched card to the cards a frame draws until the
/// feed's own view holds that id; then the feed's row takes over the same card in place. The answer is set from the pool and read on the render thread.
/// </summary>
internal sealed class LinkCardFetch(PilotLink link, TimeProvider clock, string how = "start")
{
    private readonly long _started = clock.GetTimestamp();
    private CardLookup? _answer;
    private bool _logged;

    /// <summary>Whether the refusal has been said in the panel (once).</summary>
    public bool RefusalSaid { get; set; }

    /// <summary>The link this fetch is for.</summary>
    public PilotLink Link { get; } = link;

    /// <summary>The card id asked for.</summary>
    public string? CardId => Link.Kind == PilotLinkKind.Card ? Link.CardId : null;

    /// <summary>Records the node's answer (a card, or the refusal that says what to do). Safe from any thread.</summary>
    public void Complete(CardLookup answer) => Volatile.Write(ref _answer, answer);

    /// <summary>The node's answer, or null while it is awaited.</summary>
    public CardLookup? Answer => Volatile.Read(ref _answer);

    /// <summary>The refusal, once the node has answered with one.</summary>
    public string? Refusal => Answer is { Card: null } a ? a.Refusal : null;

    /// <summary>
    /// <paramref name="cards"/> with the fetched card added when the feed's view does not hold its id yet (open, or closed into the handled list);
    /// the same instance when there is nothing to add.
    /// </summary>
    public CardsScreen? Merge(CardsScreen? cards)
    {
        if (Answer is not { Card: { } card })
        {
            return cards;
        }
        if (cards is not null && (cards.Open.Any(c => c.Id == card.Id) || cards.Handled.Any(c => c.Id == card.Id)))
        {
            return cards;
        }
        var open = cards?.Open ?? [];
        var handled = cards?.Handled ?? [];
        var shown = cards is null ? new CardsScreen([], []) : cards;
        return card.State == CardState.Open
            ? shown with { Open = [card, .. open] }
            : shown with { Handled = [card, .. handled] };
    }

    /// <summary>
    /// The gui.log line for the frame that showed the card, once: <c>link card &lt;id&gt; shown &lt;n&gt; ms after start</c> (or <c>after hand-off</c>).
    /// Null when already said.
    /// </summary>
    public string? ShownLine()
    {
        if (_logged || CardId is not { } id)
        {
            return null;
        }
        _logged = true;
        return $"link card {id} shown {(long)clock.GetElapsedTime(_started).TotalMilliseconds} ms after {how}";
    }
}
