using System.Collections.Concurrent;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

public sealed partial class PrReviews
{
    // The PRs whose fix worktree is being pushed now, by target: their cards about that work wait (#2220).
    private readonly ConcurrentDictionary<string, byte> _pushing = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The minute sweep's read of git for the cards held until it has read again (<see cref="CardRetries.ReadAgain"/>): a fix worktree that holds
    /// no commit past the PR's head any more closes its card, one that does (or that git cannot read) lets the card be shown once nothing pushes.
    /// </summary>
    private async Task ReadUnpushedCardsAsync(CancellationToken cancellationToken)
    {
        if (state.Retries is not { } retries)
        {
            return;
        }
        foreach (var card in state.Cards(openOnly: true).Where(c => c.Kind is FixEndedKind or FixerWorkHeldKind && c.Held?.Why == CardRetries.ReadAgain).ToList())
        {
            if (PrRef.Parse(card.Subject) is not { } pr || Of(pr) is not { } review || FixWorktreeOf(review, null) is not { } worktree)
            {
                retries.Confirm(card.Id);
                continue;
            }
            WorkPast? work;
            try
            {
                work = await WorkPastAsync(worktree, review.Head, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
                retries.Confirm(card.Id);
                continue;
            }
            if (work is { Commits: > 0 })
            {
                retries.Confirm(card.Id);
            }
            else
            {
                state.CloseCardsThatWentThrough(card.Subject, "the fix worktree holds no commit past the PR's head", card.Kind);
            }
        }
    }
}
