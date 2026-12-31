using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// Takes ended jobs out of the live state (#2038): each job that ended longer ago than the <see cref="NodeSettings.ForgetEndedAfterKey"/> setting leaves through one
/// journaled <see cref="JobsRemovedEvent"/> per batch of ids (<see cref="RetentionSweep"/>). Each row is on disk beside the job's log before its event
/// (<see cref="JobRecords"/>), so <c>pilot job &lt;id&gt;</c> still answers for it. A job stays when it is queued or running, when its
/// flight is still in the state, or when a live leg, flight or PR review row still names it.
/// </summary>
public sealed class JobRetentionSweep(NodeState state, TimeProvider time) : RetentionSweep(time, "job", TimeSpan.FromSeconds(45))
{
    protected override async Task<int> SweepAsync(DateTimeOffset now, TimeSpan after, CancellationToken cancellationToken)
    {
        var cutoff = now - after;
        var named = NamedJobs();
        var flights = state.Flights().Select(f => f.Code).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var due = state.Jobs()
            .Where(j => j.State is not (JobState.Queued or JobState.Running)
                && (j.EndedAt ?? j.StartedAt) <= cutoff
                && !(j.Flight is { } code && flights.Contains(code))
                && !named.Contains(j.Id))
            .Select(j => j.Id)
            .ToList();
        return await RemoveInBatchesAsync(due, state.RemoveJobs, cancellationToken);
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
