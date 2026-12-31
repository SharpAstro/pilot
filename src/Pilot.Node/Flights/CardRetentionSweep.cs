using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// Takes closed cards out of the live state (#2038), the cards' half of <see cref="JobRetentionSweep"/> and on the same <see cref="NodeSettings.ForgetEndedAfterKey"/> setting:
/// each card closed longer ago than the setting leaves through one journaled <see cref="CardsRemovedEvent"/> per batch of ids (<see cref="RetentionSweep"/>; the first
/// sweep meets about 20,000 cards). Each card is on disk (<see cref="CardRecords"/>) before its event. A card stays
/// when it is open, when it is about a flight still in the state, or while a hold still reads it: a person's dismissal or an investigator's settling
/// (<see cref="NodeState.DismissalHolds"/>, also what the chain hold reads) and <see cref="DiskSweep"/>'s reopen window. So a card is never dropped sooner than the longest of those holds,
/// whatever the setting says (<see cref="NodeSettings.LongestCardHold"/> is also the setting's floor).
/// </summary>
public sealed class CardRetentionSweep(NodeState state, TimeProvider time) : RetentionSweep(time, "card", TimeSpan.FromSeconds(75))
{
    /// <summary>The window of <see cref="DiskSweep"/>'s reopen of a card the node closed; a card closed within it may be opened again, so it stays.</summary>
    public TimeSpan ReopenWithin { get; init; } = DiskSweep.DefaultReopenWithin;

    protected override async Task<int> SweepAsync(DateTimeOffset now, TimeSpan after, CancellationToken cancellationToken)
    {
        // Never sooner than the longest hold that reads a closed card.
        var cutoff = now - new[] { after, state.DismissalHolds, ReopenWithin }.Max();
        return await RemoveInBatchesAsync(state.DroppableCards(cutoff), ids => state.RemoveCards(ids, cutoff), cancellationToken);
    }
}
