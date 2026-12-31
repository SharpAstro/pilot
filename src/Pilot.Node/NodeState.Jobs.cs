using Pilot.Contracts;
using Pilot.Node.Flights;

namespace Pilot.Node;

public sealed partial class NodeState
{
    // The jobs newest first, sorted once and kept until a job is added or changes (ApplyToState drops it). Jobs() sorted every job at
    // every call, and JobRunner calls it at every tick and for each job it looks at: on DE1 (9,288 jobs, 2026-11-28) each sort put a
    // key array of 150 KB on the large object heap, 42 MB in 30 s (pilot #1443, #1365's second point). The array is shared: no caller
    // changes it, and a change of the jobs makes a new one.
    private JobRow[]? _jobsNewestFirst;
    private JobRow[]? _localJobsNewestFirst;

    /// <summary>The jobs, newest first. The array is shared and must not be changed.</summary>
    public JobRow[] Jobs()
    {
        lock (_gate)
        {
            return _jobsNewestFirst ??= [.. _jobs.Values.OrderByDescending(j => j.StartedAt)];
        }
    }

    /// <summary>
    /// The jobs of this node's own, newest first: <see cref="Jobs"/> without the mirror rows (<see cref="JobRow.Node"/>) of jobs that run on another node (pilot #229) and the rows of checks that run on CI (<see cref="JobRow.Ci"/>, PIL987).
    /// Every path that starts, recovers, counts, holds or kills a job reads this, never <see cref="Jobs"/>: a mirror row has no process, slot or log here. The readers
    /// that ask what a session still waits on read <see cref="Jobs"/>, which keeps the mirror rows. The array is shared and must not be changed.
    /// </summary>
    public JobRow[] LocalJobs()
    {
        lock (_gate)
        {
            return _localJobsNewestFirst ??= [.. Jobs().Where(j => !j.IsMirror && !j.IsOnCi)];
        }
    }

    // The highest job number (j<n>) ever given, kept in the state: from every job added, from the snapshot and from each removal event, so
    // a job taken out of the state (#2038) never lets its id, and so its log and artifacts folder on disk, be used again.
    private long _jobHighWater;

    /// <summary>The highest job number given so far.</summary>
    public long JobHighWater
    {
        get
        {
            lock (_gate)
            {
                return _jobHighWater;
            }
        }
    }

    private static long JobNumber(string id) => id.Length > 1 && id[0] == 'j' && long.TryParse(id.AsSpan(1), out var n) ? n : 0;

    /// <summary>The next job id, <c>j&lt;n&gt;</c>, never one used before, whether its job is still in the state or not.</summary>
    public string NextJobId()
    {
        lock (_gate)
        {
            // Taken now, not at the add: two ids asked before either row is put are still two.
            _jobHighWater++;
            return $"j{_jobHighWater}";
        }
    }

    /// <summary>The rows of jobs taken out of the state, kept in the job store (<see cref="IJobRecords"/>: on disk beside their logs in the node); null where the node keeps none (a test that drops no jobs).</summary>
    public Flights.IJobRecords? JobRecords { get; set; }

    /// <summary>The job <paramref name="id"/>: live, else the row kept on disk after the node took it out of the state (#2038), else null.</summary>
    public JobRow? FindJob(string id)
    {
        lock (_gate)
        {
            if (_jobs.TryGetValue(id, out var live))
            {
                return live;
            }
        }
        return JobRecords?.Read(id);
    }

    /// <summary>
    /// Takes the ended jobs <paramref name="ids"/> out of the live state through one journaled event: each row is written to disk first, then the event
    /// goes out, so a crash between leaves files for jobs still live and nothing lost. A job that is gone, still queued or running is left. Returns how many went.
    /// </summary>
    public int RemoveJobs(IReadOnlyCollection<string> ids)
    {
        lock (_gate)
        {
            var records = JobRecords ?? throw new InvalidOperationException("this node keeps no job records");
            var rows = ids.Select(id => _jobs.GetValueOrDefault(id)).OfType<JobRow>().Where(j => j.State is not (JobState.Queued or JobState.Running)).ToList();
            if (rows.Count == 0)
            {
                return 0;
            }
            records.Save(rows);
            Publish(new JobsRemovedEvent { Seq = _seq + 1, At = _time.GetUtcNow(), Ids = [.. rows.Select(r => r.Id)], HighestJobNumber = _jobHighWater });
            return rows.Count;
        }
    }

    /// <summary>Puts a job: added when new, changed when it differs, nothing when it is the same.</summary>
    public void PutJob(JobRow job)
    {
        lock (_gate)
        {
            if (_jobs.TryGetValue(job.Id, out var held))
            {
                if (held != job)
                {
                    Publish(new JobChangedEvent { Seq = _seq + 1, At = _time.GetUtcNow(), Job = job });
                }
            }
            else
            {
                Publish(new JobAddedEvent { Seq = _seq + 1, At = _time.GetUtcNow(), Job = job });
            }
        }
    }

    /// <summary>The PR reviews, newest start first.</summary>
    public PrReviewRow[] PrReviews()
    {
        lock (_gate)
        {
            return [.. _prReviews.Values.OrderByDescending(r => r.StartedAt)];
        }
    }

    /// <summary>Puts a PR review, by its repo and number: added when new, changed when it differs, nothing when it is the same.</summary>
    public void PutPrReview(PrReviewRow review)
    {
        lock (_gate)
        {
            if (_prReviews.TryGetValue(Verbs.PrTarget(review.Repo, review.Number), out var held))
            {
                if (held != review)
                {
                    Publish(new PrReviewChangedEvent { Seq = _seq + 1, At = _time.GetUtcNow(), Review = review });
                }
            }
            else
            {
                Publish(new PrReviewAddedEvent { Seq = _seq + 1, At = _time.GetUtcNow(), Review = review });
            }
        }
    }

    /// <summary>
    /// The one atomic read-modify-write of a PR review row (pilot #1711): <paramref name="change"/> is applied to the row as it stands now, under the
    /// gate, never to a copy read before an await, so a field another writer set meanwhile (a post, a card, a queue time) is kept. Returns the row
    /// written, or null, doing nothing, when the row is gone or is another review than <paramref name="basis"/>'s (a fresh review replaced it: a different
    /// StartedAt or Head). Carry on with the row it returns. A review kept on disk (<see cref="FindPrReview"/>) comes back with its first change.
    /// </summary>
    public PrReviewRow? UpdatePrReview(PrReviewRow basis, Func<PrReviewRow, PrReviewRow> change)
    {
        // Read before the lock, which waits for no disk.
        var found = FindPrReview(basis.Repo, basis.Number);
        lock (_gate)
        {
            var live = _prReviews.GetValueOrDefault(Verbs.PrTarget(basis.Repo, basis.Number));
            if ((live ?? found) is not { } held
                || held.StartedAt != basis.StartedAt
                || !string.Equals(held.Head, basis.Head, StringComparison.Ordinal))
            {
                return null;
            }
            var next = change(held);
            if (next != held)
            {
                Publish(live is null
                    ? new PrReviewAddedEvent { Seq = _seq + 1, At = _time.GetUtcNow(), Review = next }
                    : new PrReviewChangedEvent { Seq = _seq + 1, At = _time.GetUtcNow(), Review = next });
            }
            return next;
        }
    }
}
