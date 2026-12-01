using Pilot.Contracts;

namespace Pilot.Node;

/// <summary>
/// The card table's indexes (pilot #886): the open cards, every card by its kind and subject, and the highest card number node-wide and per
/// flight, which every new card's id is one past. The table holds every card the node
/// has raised, 21,154 on DE1 when this was written and nearly all of them closed, and the calls made at every look (is a card of this kind
/// about this subject open, close the open cards about a flight) went through all of them, the subject test building a string per card. Kept
/// by the table's only writers, <see cref="PutCard"/> and <see cref="RemoveCard"/>, under the state's lock as the table is.
/// </summary>
public sealed partial class NodeState
{
    private readonly HashSet<string> _openCards = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Kind, string Subject), HashSet<string>> _cardsByKey = [];

    // The highest c<n> any card has had, and each flight's highest <code>c<n>, a withdrawal's named one included. Never lowered when cards
    // leave the table: an archived flight's are the archive's highest anyway, and a flight moved away is not to have its ids given again.
    private int _nodeWideMax;
    private readonly Dictionary<string, int> _flightMax = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Puts <paramref name="card"/> in the table and in both indexes.</summary>
    private void PutCard(CardRow card)
    {
        if (_cards.TryGetValue(card.Id, out var old) && (old.Kind != card.Kind || old.Subject != card.Subject))
        {
            Unkey(old);
        }
        _cards[card.Id] = card;
        if (card.State == CardState.Open)
        {
            _openCards.Add(card.Id);
        }
        else
        {
            _openCards.Remove(card.Id);
        }
        if (!_cardsByKey.TryGetValue((card.Kind, card.Subject), out var ids))
        {
            _cardsByKey[(card.Kind, card.Subject)] = ids = new(StringComparer.Ordinal);
        }
        ids.Add(card.Id);
        NoteNumber(card);
    }

    // What NextCardId read off every card at every raise, once per card now.
    private void NoteNumber(CardRow card)
    {
        var key = card.Id;
        if (key.Length > 1 && key[0] == 'c' && int.TryParse(key.AsSpan(1), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var plain))
        {
            _nodeWideMax = Math.Max(_nodeWideMax, plain);
        }
        else if (key.Length > 1 && !(key[0] == 'c' && char.IsAsciiDigit(key[1])) && CardIds.TryParse(key, out var of, out var number) && of is not null)
        {
            _flightMax[of] = Math.Max(_flightMax.GetValueOrDefault(of), number);
        }
        // A withdrawal drops every card about the flight and frees its code, so the card that says so names how far its ids ran.
        if (card.Kind == Pilot.Node.Flights.FlightCommander.WithdrawnKind && card.Detail is { } detail
            && card.Title.IndexOf(" withdrawn by ", StringComparison.OrdinalIgnoreCase) is > 0 and var at)
        {
            var code = card.Title[..at];
            _flightMax[code] = Math.Max(_flightMax.GetValueOrDefault(code), Pilot.Node.Flights.FlightCommander.WithdrawnRanTo(detail, code));
        }
    }

    /// <summary>Takes the card <paramref name="id"/> out of the table and both indexes.</summary>
    private void RemoveCard(string id)
    {
        if (_cards.Remove(id, out var old))
        {
            _openCards.Remove(id);
            Unkey(old);
        }
    }

    private void Unkey(CardRow card)
    {
        if (_cardsByKey.TryGetValue((card.Kind, card.Subject), out var ids) && ids.Remove(card.Id) && ids.Count == 0)
        {
            _cardsByKey.Remove((card.Kind, card.Subject));
        }
    }

    /// <summary>The open cards, in no order. A caller that changes cards while it goes through them takes a list first.</summary>
    private IEnumerable<CardRow> OpenCards() => _openCards.Select(id => _cards[id]);

    /// <summary>The cards of one kind about one subject, open and closed, in no order.</summary>
    private IEnumerable<CardRow> CardsKeyed(string kind, string subject) =>
        _cardsByKey.TryGetValue((kind, subject), out var ids) ? ids.Select(id => _cards[id]) : [];

    /// <summary>Whether <paramref name="card"/> is about <paramref name="subject"/> or anything under it (<paramref name="under"/> is the subject and a slash).</summary>
    private static bool IsAbout(CardRow card, string subject, string under) =>
        card.Subject == subject || card.Subject.StartsWith(under, StringComparison.Ordinal);
}
