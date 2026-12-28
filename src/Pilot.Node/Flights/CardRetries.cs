using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// Whether something still tries what a card of the node's says failed (pilot #2220), from the rows the node holds: a fixer or review of the PR that runs,
/// is saved for a restart or waits for a slot, or a press of the card the node has not made yet. A card raised while it does is held
/// (<see cref="CardHeld.Retry"/>); <see cref="CardSettler"/> shows it, or closes it, when that is over.
/// </summary>
public sealed class CardRetries(NodeState state, PrReviews reviews)
{
    // A fixer's failure and its leftovers, and a review's, each about a PR.
    private static readonly HashSet<string> FixerKinds = new(StringComparer.Ordinal)
    {
        PrReviews.FixFailedKind, PrReviews.FixEndedKind, PrReviews.FixHeadMovedKind, PrReviews.PushedUnreviewedKind,
    };

    private static readonly HashSet<string> ReviewKinds = new(StringComparer.Ordinal) { PrReviews.LostKind, PrReviews.WaitingKind, LegWatch.ReviewStalled };

    // What a review's verdict given after the card settles. The other fixer kinds are closed where a fixer starts.
    private static readonly HashSet<string> SettledByVerdict = new(StringComparer.Ordinal)
    {
        PrReviews.FixHeadMovedKind, PrReviews.PushedUnreviewedKind, PrReviews.LostKind, PrReviews.WaitingKind, LegWatch.ReviewStalled,
    };

    /// <summary>Whether a card of this kind about this subject is one whose retries are looked at.</summary>
    public static bool Watches(string kind, string subject) =>
        (FixerKinds.Contains(kind) || ReviewKinds.Contains(kind)) && subject.StartsWith(Verbs.PrTargetPrefix, StringComparison.Ordinal);

    /// <summary>What still tries, in a few words, for a card of this kind and subject; null when nothing does. <paramref name="card"/> is the card already raised, if one is.</summary>
    public string? Trying(string kind, string subject, string? detail, IReadOnlyList<CardChoice>? choices, CardRow? card = null)
    {
        if (!Watches(kind, subject) || PrRef.Parse(subject) is not { } pr)
        {
            return null;
        }
        var now = reviews.RetryStateOf(pr);
        if (now.FixerWorks)
        {
            return "a fixer works on the PR";
        }
        if (now.Review?.FixerDue == true)
        {
            return "its fixer is saved for a restart";
        }
        if (now.Queued)
        {
            return "a start waits for a free slot";
        }
        // The review a stall card is about is the one running, so only a review started after the card is another try.
        if (now.Review is { State: PrReviewState.Reviewing } running && (kind != LegWatch.ReviewStalled || card is not null && running.StartedAt > card.At))
        {
            return "a review of the PR runs";
        }
        if (state.NodePresses?.Invoke(kind, subject, detail, choices) == true && (card is null || state.NodeLooked?.Invoke(card.Id) != true))
        {
            return "the node is about to press it";
        }
        return null;
    }

    /// <summary>The fact that settled a held card: a review of its PR gave its verdict since. Null when none did.</summary>
    public string? Settled(CardRow card)
    {
        if (!SettledByVerdict.Contains(card.Kind) || PrRef.Parse(card.Subject) is not { } pr)
        {
            return null;
        }
        return reviews.RetryStateOf(pr).Review is { State: not PrReviewState.Reviewing, Verdict: { } verdict, FinishedAt: { } finished } && finished > card.At
            ? $"the review of {pr} gave its verdict ({verdict})"
            : null;
    }
}

public sealed partial class PrReviews
{
    /// <summary>What the node holds of a PR's tries: its row, whether a fixer of it still works, and whether a start waits for a slot.</summary>
    internal (PrReviewRow? Review, bool FixerWorks, bool Queued) RetryStateOf(PrRef pr)
    {
        var review = Of(pr);
        return (review, review is not null && LiveFixersOf(review).Any(s => !FixerFinished(s)), _queued.ContainsKey(Verbs.PrTarget(pr.Repo, pr.Number)));
    }
}
