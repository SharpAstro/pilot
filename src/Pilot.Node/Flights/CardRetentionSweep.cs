using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// Takes closed cards out of the live state (#2038), the cards' half of <see cref="JobRetentionSweep"/> and on the same <see cref="NodeSettings.ForgetEndedAfterKey"/> setting:
/// every <see cref="Interval"/>, each card closed longer ago than the setting leaves through one journaled <see cref="CardsRemovedEvent"/> per <see cref="Batch"/> of ids, with the
/// state's lock released and a pause between batches (the first sweep meets about 20,000 cards). Each card is on disk (<see cref="CardRecords"/>) before its event. A card stays
/// when it is open, when it is about a flight still in the state, or while a hold still reads it: a person's dismissal or an investigator's settling
/// (<see cref="NodeState.DismissalHolds"/>, also what the chain hold reads) and <see cref="DiskSweep"/>'s reopen window. So a card is never dropped sooner than the longest of those holds,
/// whatever the setting says (<see cref="NodeSettings.LongestCardHold"/> is also the setting's floor).
/// </summary>
public sealed class CardRetentionSweep(NodeState state, TimeProvider time) : BackgroundService
{
    /// <summary>How often the node sweeps.</summary>
    public TimeSpan Interval { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>How long after the start the first sweep waits, so starting never competes with it.</summary>
    public TimeSpan StartDelay { get; init; } = TimeSpan.FromSeconds(75);

    /// <summary>How many card ids one event takes out.</summary>
    public int Batch { get; init; } = 300;

    /// <summary>The pause between batches.</summary>
    public TimeSpan Pause { get; init; } = TimeSpan.FromMilliseconds(250);

    /// <summary>How long a closed card stays in the state, read at each sweep; null is off.</summary>
    public Func<TimeSpan?> After { get; init; } = () => NodeSettings.DefaultForgetEndedAfter;

    /// <summary>The window of <see cref="DiskSweep"/>'s reopen of a card the node closed; a card closed within it may be opened again, so it stays.</summary>
    public TimeSpan ReopenWithin { get; init; } = DiskSweep.DefaultReopenWithin;

    /// <summary>Told after each batch, so a count shown from the state follows.</summary>
    public Action? Removed { get; init; }

    public TextWriter Error { get; set; } = TextWriter.Null;

    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        try
        {
            await Task.Delay(StartDelay, time, stopping);
            while (!stopping.IsCancellationRequested)
            {
                try
                {
                    await SweepAsync(stopping);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    await Error.WriteLineAsync($"card retention sweep failed: {ex.Message}");
                }
                await Task.Delay(Interval, time, stopping);
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
        }
    }

    /// <summary>One sweep; returns how many cards it took out of the state.</summary>
    public async Task<int> SweepAsync(CancellationToken cancellationToken = default)
    {
        if (After() is not { } after)
        {
            return 0;
        }
        // Never sooner than the longest hold that reads a closed card.
        var keep = new[] { after, state.DismissalHolds, ReopenWithin }.Max();
        var cutoff = time.GetUtcNow() - keep;
        var due = state.DroppableCards(cutoff);
        var removed = 0;
        for (var at = 0; at < due.Count; at += Batch)
        {
            cancellationToken.ThrowIfCancellationRequested();
            removed += state.RemoveCards(due.GetRange(at, Math.Min(Batch, due.Count - at)), cutoff);
            Removed?.Invoke();
            if (at + Batch < due.Count)
            {
                if (Pause > TimeSpan.Zero)
                {
                    await Task.Delay(Pause, time, cancellationToken);
                }
                else
                {
                    await Task.Yield();
                }
            }
        }
        return removed;
    }
}
