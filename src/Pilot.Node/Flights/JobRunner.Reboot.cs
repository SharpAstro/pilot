using System.Collections.Concurrent;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// A reboot made ready (#916) lets each running job finish within the bound; one past it is stopped through the launcher's tree end and goes back to
/// Queued in its old place with <see cref="JobRow.StoppedForRebootAt"/> set. Its owner is not told it failed, its first log is kept beside the new one,
/// and a check's or a benchmark's waiter stays, so the finish that waits for it gets the result of the run after <c>done</c>.
/// </summary>
public sealed partial class JobRunner
{
    // The jobs a stop for a reboot has asked to end: their watch sees the mark as the process goes, and queues the job again instead of ending it.
    private readonly ConcurrentDictionary<string, byte> _rebootStopping = new(StringComparer.Ordinal);

    /// <summary>The jobs of this node running now: what a reboot waits for. A job on another node (a mirror row) and a benchmark on a VM are not among them.</summary>
    public IReadOnlyList<JobRow> RunningHere() =>
        [.. state.LocalJobs().Where(j => j.State == JobState.Running && _running.ContainsKey(j.Id) && !_cloud.ContainsKey(j.Id))];

    /// <summary>Stops the running jobs <paramref name="ids"/> for a reboot: each ends its tree and is queued again. Returns how many were stopped.</summary>
    public int StopForReboot(IReadOnlyCollection<string> ids)
    {
        var count = 0;
        foreach (var id in ids)
        {
            if (_ending.ContainsKey(id) || !_running.TryGetValue(id, out var process) || _cancelled.ContainsKey(id))
            {
                continue;
            }
            _rebootStopping[id] = 0;
            Kill(id, process);
            Tree.KillAll(id, process);
            Nudge(id);
            count++;
        }
        return count;
    }

    // The job's row after its process was stopped for a reboot: Queued again as it was handed over (its place in the line is its QueuedAt), its first log kept.
    private void RequeueForReboot(JobRow job, DateTimeOffset at)
    {
        try
        {
            if (File.Exists(job.LogPath))
            {
                AtomicFile.Replace(job.LogPath, $"{job.LogPath}.before-reboot");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The new run writes over the old log: the reboot is no reason to hold the job.
        }
        JobRow again;
        lock (_rowLock)
        {
            var current = state.Jobs().FirstOrDefault(j => j.Id == job.Id) ?? job;
            again = Unpaused(current, at) with
            {
                State = JobState.Queued, EndedAt = null, Error = null, ExitCode = null, Pid = null, ProcessStartedAt = null, ScriptPath = null, Held = null,
                Step = "stopped for a reboot; queued again", StoppedForRebootAt = at, TestsDone = 0, TestsTotal = null, Progress = null, HoldIdleSince = null,
                QueuedAt = current.QueuedAt ?? current.StartedAt,
            };
            state.PutJob(again);
        }
        _running.TryRemove(job.Id, out _);
        _signals.Writer.TryWrite(new HandedOver(again));
    }
}
