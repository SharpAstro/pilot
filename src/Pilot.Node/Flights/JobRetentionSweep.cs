using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// Takes ended jobs out of the live state (#2038): every <see cref="Interval"/>, each job that ended longer ago than the
/// <see cref="NodeSettings.ForgetEndedAfterKey"/> setting leaves through one journaled <see cref="JobsRemovedEvent"/> per <see cref="Batch"/> of ids, with the state's lock
/// released and a pause between batches, so the first sweep over thousands of old jobs neither holds startup nor makes one event per job. Each row is on disk beside
/// the job's log before its event (<see cref="JobRecords"/>), so <c>pilot job &lt;id&gt;</c> still answers for it. A job stays when it is queued or running, when its
/// flight is still in the state, or when a live leg, flight or PR review row still names it.
/// </summary>
public sealed class JobRetentionSweep(NodeState state, TimeProvider time) : BackgroundService
{
    /// <summary>How often the node sweeps.</summary>
    public TimeSpan Interval { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>How long after the start the first sweep waits, so starting never competes with it.</summary>
    public TimeSpan StartDelay { get; init; } = TimeSpan.FromSeconds(45);

    /// <summary>How many job ids one event takes out.</summary>
    public int Batch { get; init; } = 300;

    /// <summary>The pause between batches.</summary>
    public TimeSpan Pause { get; init; } = TimeSpan.FromMilliseconds(250);

    /// <summary>How long an ended job stays in the state, read at each sweep; null is off.</summary>
    public Func<TimeSpan?> After { get; init; } = () => NodeSettings.DefaultForgetEndedAfter;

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
                    await Error.WriteLineAsync($"job retention sweep failed: {ex.Message}");
                }
                await Task.Delay(Interval, time, stopping);
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
        }
    }

    /// <summary>One sweep; returns how many jobs it took out of the state.</summary>
    public async Task<int> SweepAsync(CancellationToken cancellationToken = default)
    {
        if (After() is not { } after)
        {
            return 0;
        }
        var cutoff = time.GetUtcNow() - after;
        var named = NamedJobs();
        var flights = state.Flights().Select(f => f.Code).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var due = state.Jobs()
            .Where(j => j.State is not (JobState.Queued or JobState.Running)
                && (j.EndedAt ?? j.StartedAt) <= cutoff
                && !(j.Flight is { } code && flights.Contains(code))
                && !named.Contains(j.Id))
            .Select(j => j.Id)
            .ToList();
        var removed = 0;
        for (var at = 0; at < due.Count; at += Batch)
        {
            cancellationToken.ThrowIfCancellationRequested();
            removed += state.RemoveJobs(due.GetRange(at, Math.Min(Batch, due.Count - at)));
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

    // The jobs a row of the state still names: a leg's worker, validator and ticker, a flight's reviewer, a PR review's reviewer and fixers.
    private HashSet<string> NamedJobs()
    {
        var named = new HashSet<string>(StringComparer.Ordinal);
        void Add(string? id)
        {
            if (!string.IsNullOrEmpty(id))
            {
                named.Add(id);
            }
        }
        foreach (var leg in state.Legs())
        {
            Add(leg.WorkerJob);
            Add(leg.ValidatorJob);
            Add(leg.TickerJob);
        }
        foreach (var flight in state.Flights())
        {
            Add(flight.Review?.ReviewerJob);
        }
        foreach (var review in state.PrReviews())
        {
            Add(review.ReviewerJob);
            Add(review.FixerJob);
            Add(review.FixerResumedJob);
            Add(review.FixerClaimsLookedJob);
        }
        return named;
    }
}
