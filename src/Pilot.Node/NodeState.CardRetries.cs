using Pilot.Contracts;
using Pilot.Node.Flights;

namespace Pilot.Node;

public sealed partial class NodeState
{
    // The open card a raise of this kind and subject is, released when nothing tries any more; else what still tries, for a card to be held.
    private (CardRow? Open, string? Trying) RetryOf(CardRetries retries, string kind, string subject, string? detail, IReadOnlyList<CardChoice>? choices, CardFact? settledBy)
    {
        var open = CardsOf(kind, subject).FirstOrDefault(c => c.State == CardState.Open && c.SettledBy == settledBy && c.Held?.By != CardHeld.Investigator);
        var trying = retries.Trying(kind, subject, detail, choices, open);
        if (open is null)
        {
            return (null, trying);
        }
        if (open.Held is not null && trying is null)
        {
            ReleaseRetry(open.Id, "nothing tries it any more");
        }
        return (FindCard(open.Id) ?? open, trying);
    }

    /// <summary>What still tries a failed thing (<see cref="Flights.CardRetries"/>); null holds no card for a retry.</summary>
    public CardRetries? Retries { get; set; }

    /// <summary>Whether the node's press has looked at a card (<see cref="Flights.NodePress.Looked"/>): until then a card it would press is being tried.</summary>
    public Func<string, bool>? NodeLooked { get; set; }

    /// <summary>
    /// Shows a card held for a retry. One bound for the ring goes the way of any ring: the investigator holds it, else the ring judge is asked,
    /// else it rings. False when it is not held for a retry.
    /// </summary>
    public bool ReleaseRetry(string id, string why)
    {
        if (FindCard(id) is not { State: CardState.Open, Held: { By: CardHeld.Retry } held } card)
        {
            return false;
        }
        var investigated = held.Bin == CardBin.Ring && Investigations is { } holds && holds.Holds(card.Kind, card.Choices);
        var judged = !investigated && held.Bin == CardBin.Ring && RingJudge is { CanJudge: true } && RingJudge.Wants(card.Kind, card.Choices);
        if (!investigated && !judged)
        {
            return ShowHeldCard(id, why);
        }
        CardRow next;
        lock (_gate)
        {
            if (!_cards.TryGetValue(card.Id, out var now) || now.State != CardState.Open || now.Held is null)
            {
                return false;
            }
            var detail = string.IsNullOrWhiteSpace(now.Detail) ? $"Shown now: {why}." : $"Shown now: {why}.{ParagraphBreak}{now.Detail}";
            next = now with { Held = null, Bin = investigated ? CardBin.Handled : CardBin.ForYou, Detail = investigated ? Investigator.HeldLead + detail : detail };
            Publish(new CardChangedEvent { Seq = _seq + 1, At = _time.GetUtcNow(), Card = next });
        }
        if (investigated)
        {
            Investigations?.Hold(next);
        }
        else
        {
            RingJudge?.Begin(next);
        }
        return true;
    }
}
