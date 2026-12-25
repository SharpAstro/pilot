namespace Pilot.Node.Flights;

/// <summary>
/// A failed GitHub Actions run, read for what it said: its id and page, the jobs that failed, and the log of those jobs
/// (<c>gh run view --log-failed</c>, its tail when long), which <see cref="FailureSignature"/> reads the failed tests from.
/// </summary>
/// <param name="Id">The run.</param>
/// <param name="Url">Its page.</param>
/// <param name="FailedJobs">The jobs that failed.</param>
/// <param name="Log">The failed jobs' log.</param>
/// <param name="Workflow">The workflow it belongs to, to find the base's run of the same one; null when not read.</param>
public sealed record FailedRun(long Id, string Url, string[] FailedJobs, string Log, string? Workflow = null)
{
    /// <summary>The jobs GitHub force-cancelled while a step still ran (they kept no log); empty when none (in memory only, not a stored record).</summary>
    public IReadOnlyList<ForceCancelledJob> ForceCancelled { get; init; } = [];

    /// <summary>When the run was made, which says which base it was built on (a rerun keeps it); null when not read.</summary>
    public DateTimeOffset? CreatedAt { get; init; }
}

/// <summary>
/// A job cancelled while one of its steps was still running (its step and job timeouts did not act, GitHub kept no log): conclusion
/// cancelled with a step whose status is not completed. A job cancelled by a newer push has every step completed and is none.
/// </summary>
/// <param name="Name">The job's name.</param>
/// <param name="Step">The step left running (the first step not completed).</param>
/// <param name="Started">When the job started; null when not read.</param>
/// <param name="Cancelled">When it was cancelled; null when not read.</param>
public sealed record ForceCancelledJob(string Name, string Step, DateTimeOffset? Started, DateTimeOffset? Cancelled);
