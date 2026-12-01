using Pilot.Contracts;
using Pilot.Node.Flights;

namespace Pilot.Node.Sessions;

/// <summary>Which Claude Code jobs a session named by a row id runs as: a resume as a copy (a say, a nudge) runs it as another job (pilot #1564).</summary>
public static class SessionJobs
{
    /// <summary>The job a row's session runs as now: the first eight characters of its SessionId, as ClaudeProfile names jobs; its row id when the session id starts with it.</summary>
    public static string CurrentJobOf(SessionRow row) =>
        row.SessionId.StartsWith(row.Id, StringComparison.Ordinal) || row.SessionId.Length < 8 ? row.Id : row.SessionId[..8];

    /// <summary>Stops the session named <paramref name="job"/> and the job it runs as now (<see cref="ToStop"/>), each in its own try: one already gone leaves the next stopped all the same.</summary>
    public static Task StopQuietlyAsync(IWorkerLauncher workers, IEnumerable<SessionRow> rows, string job, string reason, string by, CancellationToken cancellationToken, Action<string, Exception>? onFailed = null) =>
        StopAllQuietlyAsync(workers, ToStop(rows, job), reason, by, cancellationToken, onFailed);

    /// <summary>Stops each of <paramref name="jobs"/> in its own try. A failure is quiet (gone already or never there); with <paramref name="onFailed"/> every failure but out-of-memory is reported to it instead of thrown.</summary>
    public static async Task StopAllQuietlyAsync(IWorkerLauncher workers, IEnumerable<string> jobs, string reason, string by, CancellationToken cancellationToken, Action<string, Exception>? onFailed = null)
    {
        foreach (var stop in jobs)
        {
            try
            {
                await workers.StopAsync(stop, reason, by, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (onFailed is not null
                ? ex is not OutOfMemoryException
                : ex is Flights.FlightException or IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                onFailed?.Invoke(stop, ex);
            }
        }
    }

    /// <summary>The jobs to stop for the session named <paramref name="job"/>: the current job of the row with that id first (when it differs), then <paramref name="job"/> itself, distinct.</summary>
    public static IReadOnlyList<string> ToStop(IEnumerable<SessionRow> rows, string job)
    {
        var jobs = new List<string>(2);
        var row = rows.FirstOrDefault(r => string.Equals(r.Id, job, StringComparison.Ordinal));
        if (row is not null)
        {
            var current = CurrentJobOf(row);
            if (current.Length > 0 && !string.Equals(current, job, StringComparison.Ordinal))
            {
                jobs.Add(current);
            }
        }
        jobs.Add(job);
        return jobs;
    }
}
