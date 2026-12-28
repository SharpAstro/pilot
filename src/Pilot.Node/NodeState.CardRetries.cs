using Pilot.Contracts;
using Pilot.Node.Flights;

namespace Pilot.Node;

public sealed partial class NodeState
{
    // The open card a raise of this kind and subject is, released when nothing tries any more; else what still tries, for a card to be held.
    private (CardRow? Open, string? Trying) RetryOf(CardRetries retries, string kind, string subject, string? detail, IReadOnlyList<CardChoice>? choices, CardFact? settledBy, bool unpushed)
    {
        var open = CardsOf(kind, subject).FirstOrDefault(c => c.State == CardState.Open && c.SettledBy == settledBy && c.Held?.By != CardHeld.Investigator);
        var trying = retries.Trying(kind, subject, detail, choices, open, unpushed);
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

    private const string ShownLead = "Shown now: ";

    // The detail of a card shown now: one line saying why, in place of the one of an earlier showing.
    private static string ShownDetail(string? detail, string why)
    {
        var rest = detail ?? "";
        if (rest.StartsWith(ShownLead, StringComparison.Ordinal))
        {
            var end = rest.IndexOf(ParagraphBreak, StringComparison.Ordinal);
            rest = end < 0 ? "" : rest[(end + ParagraphBreak.Length)..];
        }
        var line = $"{ShownLead}{why}.";
        return string.IsNullOrWhiteSpace(rest) ? line : $"{line}{ParagraphBreak}{rest}";
    }

    /// <summary>What still tries a failed thing (<see cref="Flights.CardRetries"/>); null holds no card for a retry.</summary>
    public CardRetries? Retries { get; set; }

    /// <summary>Whether the node's press has looked at a card (<see cref="Flights.NodePress.Looked"/>): until then a card it would press is being tried.</summary>
    public Func<string, bool>? NodeLooked { get; set; }

    /// <summary>
    /// Holds a shown card again while another try goes (<see cref="Flights.CardRetries.HoldsAgain"/>): silent in Handled until it fails too.
    /// </summary>
    public void HoldForRetry(string id, string why)
    {
        lock (_gate)
        {
            if (_cards.TryGetValue(id, out var card) && card is { State: CardState.Open, Held: null, Answering: null, Bin: CardBin.ForYou })
            {
                Publish(new CardChangedEvent { Seq = _seq + 1, At = _time.GetUtcNow(), Card = card with { Bin = CardBin.Handled, Held = new CardHeld { Bin = CardBin.ForYou, By = CardHeld.Retry, Why = why } } });
            }
        }
    }

    /// <summary>
    /// <see cref="CloseCardsAbout"/> for a try that went through: a card that was never shown, as it was held, leaves one Handled line saying so.
    /// </summary>
    public void CloseCardsThatWentThrough(string subject, string outcome, params string[] kinds)
    {
        var under = subject + "/";
        var held = Cards(openOnly: true).Where(c => c.Held is { By: CardHeld.Retry } && kinds.Contains(c.Kind) && IsAbout(c, subject, under)).ToList();
        CloseCardsAbout(subject, outcome, kinds);
        foreach (var card in held)
        {
            SayWentThrough(card, outcome);
        }
    }

    /// <summary>The Handled line of a held card closed because its try went through.</summary>
    public void SayWentThrough(CardRow card, string outcome) => RaiseCard(CardBin.Handled, StaleCards.HandledKind, card.Subject, $"{card.Title}: {outcome}",
        $"Card {card.Id} ({card.Title}) closed before it was shown: {outcome}.", link: card.Link);

    /// <summary>Closes the held cards of these kinds about a subject that a newer failure replaces: the next raise is a card of its own.</summary>
    public void CloseHeldCards(string subject, params string[] kinds)
    {
        foreach (var card in Cards(openOnly: true).Where(c => c.Held is { By: CardHeld.Retry } && c.Subject == subject && kinds.Contains(c.Kind)).ToList())
        {
            CloseCard(card.Id, "a newer failure of the same kind", "node");
        }
    }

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
            var detail = ShownDetail(now.Detail, why);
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
