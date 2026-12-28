using Pilot.Contracts;
using Pilot.Node.Flights;

namespace Pilot.Node;

public sealed partial class NodeState
{
    /// <summary>The closed cards taken out of the state, kept in the card store (<see cref="ICardRecords"/>: on disk in the node); null where the node keeps none (a test that drops no cards).</summary>
    public ICardRecords? CardRecords { get; set; }

    /// <summary>
    /// The card <paramref name="id"/>: live, else the one kept on disk after the node took it out of the state (#2038), with when it was dropped; null when neither.
    /// </summary>
    public DroppedCardRow? FindDroppedCard(string? id) => string.IsNullOrEmpty(id) || FindCard(id) is not null ? null : CardRecords?.Find(id);

    /// <summary>The words for a card id no live card has: a card kept on disk says it was closed and dropped, and when; else there is none.</summary>
    public string NoCardText(string? id) =>
        FindDroppedCard(id) is { } kept
            ? $"Card {kept.Card.Id} was closed {(kept.Card.ClosedAt ?? kept.Card.At).UtcDateTime:yyyy-MM-dd HH:mm} UTC and dropped from the live state on {kept.DroppedAt.UtcDateTime:yyyy-MM-dd HH:mm} UTC; `pilot card show {kept.Card.Id}` reads it from the node's disk"
            : $"There is no card {id}";

    /// <summary>
    /// The ids of the closed cards that may leave the live state: closed before <paramref name="cutoff"/>, and not about a flight still in the state (those leave with the
    /// flight's archive or withdrawal, as before). Never an open card. The caller picks a <paramref name="cutoff"/> at least as old as every hold that reads a closed card
    /// (<see cref="DismissalHolds"/>, <see cref="DiskSweep"/>'s reopen window); <see cref="RemoveCards"/> asks again under the lock.
    /// </summary>
    public List<string> DroppableCards(DateTimeOffset cutoff)
    {
        lock (_gate)
        {
            var live = LiveFlightCodes();
            return [.. _cards.Values.Where(c => Droppable(c, cutoff, live)).OrderBy(c => c.ClosedAt).Select(c => c.Id)];
        }
    }

    // The codes of the flights in the state, and the pull requests (owner/name#n) they hold, so a card about either is known without a string per flight per card.
    private sealed record LiveFlights(HashSet<string> Codes, HashSet<string> Prs);

    private LiveFlights LiveFlightCodes() => new(
        new HashSet<string>(_flights.Keys, StringComparer.OrdinalIgnoreCase),
        new HashSet<string>(_flights.Values.Where(f => f.PullRequest is not null).Select(f => $"{PrMarks.RepoOf(f.PullRequestUrl)}#{f.PullRequest}"), StringComparer.OrdinalIgnoreCase));

    private static bool Droppable(CardRow card, DateTimeOffset cutoff, LiveFlights liveFlights)
    {
        if (card.State != CardState.Closed || (card.ClosedAt ?? card.At) > cutoff)
        {
            return false;
        }
        // Whatever flight the card names by its id or its subject, in whatever shape (a flight, a leg, a card, a PR of its own): one still live keeps it.
        if (CardIds.TryParse(card.Id, out var own, out _) && own is not null && liveFlights.Codes.Contains(own))
        {
            return false;
        }
        var subject = card.Subject;
        if (subject.StartsWith(Verbs.FlightTargetPrefix, StringComparison.Ordinal))
        {
            var rest = subject.AsSpan(Verbs.FlightTargetPrefix.Length);
            var slash = rest.IndexOf('/');
            return !liveFlights.Codes.GetAlternateLookup<ReadOnlySpan<char>>().Contains(slash < 0 ? rest : rest[..slash]);
        }
        if (subject.StartsWith(Verbs.CardTargetPrefix, StringComparison.Ordinal))
        {
            return !(CardIds.TryParse(subject[Verbs.CardTargetPrefix.Length..], out var about, out _) && about is not null && liveFlights.Codes.Contains(about));
        }
        return !(subject.StartsWith(Verbs.PrTargetPrefix, StringComparison.Ordinal) && liveFlights.Prs.Contains(subject[Verbs.PrTargetPrefix.Length..]));
    }

    /// <summary>
    /// Takes the closed cards <paramref name="ids"/> out of the live state through one journaled <see cref="CardsRemovedEvent"/>: each card is appended to disk first, then
    /// the event goes out, so a crash between leaves lines for cards still live and nothing lost. A card that is gone, open again or no longer droppable is left. The event
    /// carries the highest node-wide and per-flight numbers among the cards, so their ids never come back. Returns how many went.
    /// </summary>
    public int RemoveCards(IReadOnlyCollection<string> ids, DateTimeOffset cutoff)
    {
        lock (_gate)
        {
            var records = CardRecords ?? throw new InvalidOperationException("this node keeps no card records");
            var live = LiveFlightCodes();
            return Drop([.. ids.Select(id => _cards.GetValueOrDefault(id)).OfType<CardRow>().Where(c => Droppable(c, cutoff, live))], records);
        }
    }

    /// <summary>
    /// Takes closed cards out of the live state whatever flight they are about, for cards whose words another card now holds (an investigator's
    /// flags, quoted in its line, #2220): as <see cref="RemoveCards"/> does, with each kept on disk. A node that keeps no records leaves them closed.
    /// </summary>
    public int ForgetQuotedCards(IReadOnlyCollection<string> ids)
    {
        lock (_gate)
        {
            return CardRecords is { } records
                ? Drop([.. ids.Select(id => _cards.GetValueOrDefault(id)).OfType<CardRow>().Where(c => c.State == CardState.Closed)], records)
                : 0;
        }
    }

    // Under the lock.
    private int Drop(List<CardRow> cards, ICardRecords records)
    {
        if (cards.Count == 0)
        {
            return 0;
        }
        var now = _time.GetUtcNow();
        records.Save(cards, now);
        var perFlight = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var nodeWide = 0;
        foreach (var card in cards)
        {
            if (!CardIds.TryParse(card.Id, out var of, out var number))
            {
                continue;
            }
            if (of is null)
            {
                nodeWide = Math.Max(nodeWide, number);
            }
            else
            {
                perFlight[of] = Math.Max(perFlight.GetValueOrDefault(of), number);
            }
        }
        Publish(new CardsRemovedEvent
        {
            Seq = _seq + 1, At = now, Ids = [.. cards.Select(c => c.Id)],
            HighestNodeWide = nodeWide == 0 ? null : nodeWide, HighestPerFlight = perFlight.Count == 0 ? null : perFlight,
        });
        return cards.Count;
    }

    // As the event applies it, to the state and its indexes; the high-water marks only ever rise.
    private void ApplyCardsRemoved(CardsRemovedEvent gone)
    {
        foreach (var id in gone.Ids)
        {
            if (_cards.TryGetValue(id, out var card))
            {
                NoteNumber(card);
            }
            RemoveCard(id);
        }
        _nodeWideMax = Math.Max(_nodeWideMax, gone.HighestNodeWide ?? 0);
        foreach (var (code, number) in gone.HighestPerFlight ?? [])
        {
            _flightMax[code] = Math.Max(_flightMax.GetValueOrDefault(code), number);
        }
    }
}
