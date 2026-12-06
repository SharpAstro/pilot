namespace Pilot.Ui;

/// <summary>
/// A <see cref="PilotLink"/> a window was started with, or was handed by a second launch, until it has opened (#1716). A link that needs no cards
/// opens at once; a card link opens once the card it names is in the window's cards (open or handled), or once <see cref="Deadline"/> has passed
/// since the link was taken, whichever is first. A first view that holds some other cards is no reason to open: a fresh window's snapshot can arrive
/// part-filled, and a link opened on it would say "does not know" for a card the next view holds.
/// </summary>
internal sealed class PendingLink(PilotLink link, TimeProvider clock)
{
    /// <summary>How long a card link waits for its card, from when the link was taken.</summary>
    public static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    private long _taken = clock.GetTimestamp();

    /// <summary>The link waiting to open.</summary>
    public PilotLink Link { get; private set; } = link;

    /// <summary>Takes a newer link (a hand-off): it replaces the one waiting, and its deadline runs from now.</summary>
    public void Replace(PilotLink next)
    {
        Link = next;
        _taken = clock.GetTimestamp();
    }

    /// <summary>
    /// Whether the link is due to open on <paramref name="cards"/>. A card id is unique on its node and a card row carries no node, so a link with
    /// <c>?node=</c> waits on the card id as well: the window's cards are those of the nodes it shows.
    /// </summary>
    public bool IsDue(CardsScreen? cards)
    {
        if (Link.Kind != PilotLinkKind.Card && Link.Node is null)
        {
            return true;
        }
        if (Link.Kind == PilotLinkKind.Card && Link.CardId is null)
        {
            // The bare cards link names no card: it opens the bar on any view.
            return true;
        }
        if (Link.CardId is { } id && cards is not null && (cards.Open.Any(c => c.Id == id) || cards.Handled.Any(c => c.Id == id)))
        {
            return true;
        }
        // A flight or session link naming a node waits for the window to hold that node's view; the cards arriving is its sign, as before.
        if (Link.Kind != PilotLinkKind.Card && cards is { Open.Count: > 0 } or { Handled.Count: > 0 })
        {
            return true;
        }
        return clock.GetElapsedTime(_taken) > Deadline;
    }
}
