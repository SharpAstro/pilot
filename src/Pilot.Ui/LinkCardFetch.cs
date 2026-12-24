using Pilot.Contracts;

namespace Pilot.Ui;

/// <summary>
/// The card a <see cref="PilotLink"/> names, asked of its node with <c>card-show</c> the moment the window takes the link (PIL1716), so the notifications
/// panel shows it before the first snapshot (8.5 s on a closed GUI) arrives. <see cref="Merge"/> adds the fetched card to the cards a frame draws until the
/// feed's own view holds that id; then the feed's row takes over the same card in place, for good. The answer is set from the pool and read on the render thread.
/// </summary>
internal sealed class LinkCardFetch(PilotLink link, TimeProvider clock, string how = "start", long? startedAt = null)
{
    /// <summary>How a card is asked of one node: its <c>card-show</c> through that node's client.</summary>
    public delegate Task<CardLookup> Send(string id, CancellationToken cancellationToken);

    /// <summary>
    /// The longest a fetched card read open stands in for a feed that has never held its id, from the node's answer. A card the feed has not shown by
    /// then is closed (a closed Ring or For-you card is in none of the feed's lists) or on a node the window does not show, and the copy, read once, is
    /// stale. Well past the first snapshot of a closed GUI (8.5 s); a peer is asked only once the window knows it, which is once its feed is connected
    /// (<c>CardSendFor</c> looks it up among the node choices), so its first snapshot follows the answer closely too. A copy read closed has no bound:
    /// what it says stays true, and it sits among the handled lines, which no pointer holds still, so a bound would take it away while it is read.
    /// </summary>
    public static readonly TimeSpan StandIn = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The longest after its link opened that a drawn card is the click's answer. A panel that is not drawn (a window too narrow for it) shows the card
    /// whenever the person next makes room, and a time that long is not how long the click took.
    /// </summary>
    public static readonly TimeSpan ShownWithin = TimeSpan.FromSeconds(30);

    // From when the process started, when the caller says so (a window's start link), so the logged time is the click-to-card time and not the time
    // since the window came up; from the moment of the fetch otherwise (a hand-off).
    private readonly long _started = startedAt ?? clock.GetTimestamp();
    private CardLookup? _answer;
    private long _answeredAt;
    private bool _logged;
    private long? _openedAt;
    private int _asked;

    // Set once the feed has held the card, or the stand-in ran out: from then on the feed alone says what the card is, and its close takes it off the
    // panel. Render thread only (Merge).
    private bool _handedOver;

    /// <summary>Whether the refusal has been said in the panel (once).</summary>
    public bool RefusalSaid { get; set; }

    /// <summary>The link this fetch is for.</summary>
    public PilotLink Link { get; } = link;

    /// <summary>The card id asked for.</summary>
    public string? CardId => Link.Kind == PilotLinkKind.Card ? Link.CardId : null;

    /// <summary>Records the node's answer (a card, or the refusal that says what to do). Safe from any thread.</summary>
    public void Complete(CardLookup answer)
    {
        // The time first, so a reader that sees the answer sees when it came.
        Volatile.Write(ref _answeredAt, clock.GetTimestamp());
        Volatile.Write(ref _answer, answer);
    }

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

    private async Task AskAsync(Send send, string id, TimeSpan deadline) => Complete(await LookUpAsync(send, id, deadline).ConfigureAwait(false));

    /// <summary>One <c>card-show</c> of <paramref name="id"/> with a deadline: a node that does not answer is a refusal in words, never a throw.</summary>
    public static async Task<CardLookup> LookUpAsync(Send send, string id, TimeSpan deadline)
    {
        using var cts = new CancellationTokenSource(deadline);
        try
        {
            return await send(id, cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or IOException)
        {
            return new CardLookup(null, $"The node did not answer for card {id}: {ex.Message}", false);
        }
    }

    /// <summary>
    /// <paramref name="cards"/> with the fetched card added when the feed's view has not held its id yet (open, closed into the handled list, or
    /// lingering as merged) and, for a copy read open, the answer is at most <see cref="StandIn"/> old; the same instance when there is nothing to add.
    /// Once the feed has held the id the copy is never added again: the feed's lists leave out a closed Ring or For-you card, and adding the copy back
    /// then drew a closed card as open (SE1, 2026-12-14: PDF613c14, answered at 07:53, stood on the panel until 09:42 and every press on it was refused
    /// "closed already").
    /// </summary>
    public CardsScreen? Merge(CardsScreen? cards)
    {
        if (_handedOver || Answer is not { Card: { } card })
        {
            return cards;
        }
        if (cards is not null && (cards.Open.Any(c => c.Id == card.Id) || cards.Handled.Any(c => c.Id == card.Id) || cards.Merged.Any(c => c.Id == card.Id)))
        {
            _handedOver = true;
            return cards;
        }
        if (card.State == CardState.Open && clock.GetElapsedTime(Volatile.Read(ref _answeredAt)) > StandIn)
        {
            _handedOver = true;
            return cards;
        }
        var open = cards?.Open ?? [];
        var handled = cards?.Handled ?? [];
        var shown = cards is null ? new CardsScreen([], []) : cards;
        return card.State == CardState.Open
            ? shown with { Open = [card, .. open] }
            : shown with { Handled = [card, .. handled] };
    }

    /// <summary>Records that the link opened: from here a frame that draws the card is awaited (<see cref="AwaitsShown"/>). Render thread only.</summary>
    public void NoteOpened() => _openedAt = clock.GetTimestamp();

    /// <summary>Whether the link has opened and no frame has shown its card yet, within <see cref="ShownWithin"/>.</summary>
    public bool AwaitsShown => !_logged && _openedAt is { } at && clock.GetElapsedTime(at) <= ShownWithin;

    /// <summary>
    /// The gui.log line for the frame that showed the card, once: <c>link card &lt;id&gt; shown &lt;n&gt; ms after start</c> (or <c>after hand-off</c>).
    /// Asked for only once <c>PilotChrome.ShowsLinkedCard</c> says the card was drawn, so the time is what the person waited, not when the link opened.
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
