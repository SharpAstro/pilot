using Pilot.Contracts;

namespace Pilot.Ui;

/// <summary>
/// The card a <see cref="PilotLink"/> names, asked of its node with <c>card-show</c> the moment the window takes the link (PIL1716), so the notifications
/// panel shows it before the first snapshot (8.5 s on a closed GUI) arrives. <see cref="Merge"/> adds the fetched card to the cards a frame draws until the
/// feed's own view holds that id; then the feed's row takes over the same card in place. The answer is set from the pool and read on the render thread.
/// </summary>
internal sealed class LinkCardFetch(PilotLink link, TimeProvider clock, string how = "start", long? startedAt = null)
{
    /// <summary>How a card is asked of one node: its <c>card-show</c> through that node's client.</summary>
    public delegate Task<CardLookup> Send(string id, CancellationToken cancellationToken);

    // From when the process started, when the caller says so (a window's start link), so the logged time is the click-to-card time and not the time
    // since the window came up; from the moment of the fetch otherwise (a hand-off).
    private readonly long _started = startedAt ?? clock.GetTimestamp();
    private CardLookup? _answer;
    private bool _logged;
    private int _asked;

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

    /// <summary>
    /// The refusal, once the node itself has answered that it does not hold the card. A failed ask (the node down or not yet up, a 401 or 403 from a peer
    /// that holds no grant for this user, a timeout) is no answer: the link keeps waiting for the snapshot and its deadline.
    /// </summary>
    public string? Refusal => Answer is { Card: null, NodeRefused: true } a ? a.Refusal : null;

    /// <summary>Whether the card was asked of a node (or is being).</summary>
    public bool Asked => Volatile.Read(ref _asked) != 0;

    /// <summary>
    /// Asks the node the link names, once. <paramref name="resolve"/> gives the send for a node name (null: this window's own node), or null while that
    /// node is not known yet (a <c>?node=</c> peer the window has not met): then nothing is asked and the next call tries again, so the fetch happens once the
    /// node is known and until then the snapshot wait covers the link. Returns the task of the ask, or null when nothing was started.
    /// </summary>
    public Task? TryAsk(Func<string?, Send?> resolve, TimeSpan deadline)
    {
        if (CardId is not { } id || Asked)
        {
            return null;
        }
        var send = resolve(Link.Node is { Length: > 0 } node ? node : null);
        if (send is null || Interlocked.Exchange(ref _asked, 1) != 0)
        {
            return null;
        }
        return AskAsync(send, id, deadline);
    }

    private async Task AskAsync(Send send, string id, TimeSpan deadline)
    {
        using var cts = new CancellationTokenSource(deadline);
        try
        {
            Complete(await send(id, cts.Token).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or IOException)
        {
            Complete(new CardLookup(null, $"The node did not answer for card {id}: {ex.Message}", false));
        }
    }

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
