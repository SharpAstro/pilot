namespace Pilot.Node.Flights;

/// <summary>
/// What the sweeps share that take finished rows out of the live state (<see cref="JobRetentionSweep"/>, <see cref="CardRetentionSweep"/>,
/// <see cref="PrReviewRetentionSweep"/>): one sweep every <see cref="Interval"/>, off the start path, its rows taken out in batches with the state's lock released and a
/// pause between them, so the first sweep over thousands of old rows neither holds startup nor makes one event per row.
/// </summary>
/// <param name="what">What it takes out, for the line that says a sweep failed.</param>
/// <param name="startDelay">How long after the start its first sweep waits, unless <see cref="StartDelay"/> says otherwise.</param>
public abstract class RetentionSweep(TimeProvider time, string what, TimeSpan startDelay) : BackgroundService
{
    /// <summary>How often the node sweeps.</summary>
    public TimeSpan Interval { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>How long after the start the first sweep waits, so starting never competes with it.</summary>
    public TimeSpan StartDelay { get; init; } = startDelay;

    /// <summary>How many rows one event takes out.</summary>
    public int Batch { get; init; } = 300;

    /// <summary>The pause between batches.</summary>
    public TimeSpan Pause { get; init; } = TimeSpan.FromMilliseconds(250);

    /// <summary>How long a finished row stays in the state, read at each sweep; null is off.</summary>
    public Func<TimeSpan?> After { get; init; } = () => NodeSettings.DefaultForgetEndedAfter;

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
                catch (Exception ex) when (ex is not OperationCanceledException || !stopping.IsCancellationRequested)
                {
                    await Error.WriteLineAsync($"{what} retention sweep failed: {ex.Message}");
                }
                await Task.Delay(Interval, time, stopping);
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
        }
    }

    /// <summary>One sweep; returns how many rows it took out of the state.</summary>
    public async Task<int> SweepAsync(CancellationToken cancellationToken = default) =>
        After() is { } after ? await SweepAsync(time.GetUtcNow(), after, cancellationToken) : 0;

    /// <summary>One sweep at <paramref name="now"/> of the rows finished longer than <paramref name="after"/> ago.</summary>
    protected abstract Task<int> SweepAsync(DateTimeOffset now, TimeSpan after, CancellationToken cancellationToken);

    /// <summary>Hands <paramref name="due"/> to <paramref name="remove"/> a <see cref="Batch"/> at a time; returns the sum of what it says went.</summary>
    protected async Task<int> RemoveInBatchesAsync<T>(List<T> due, Func<List<T>, int> remove, CancellationToken cancellationToken)
    {
        var removed = 0;
        for (var at = 0; at < due.Count; at += Batch)
        {
            cancellationToken.ThrowIfCancellationRequested();
            removed += remove(due.GetRange(at, Math.Min(Batch, due.Count - at)));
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
