using Pilot.Contracts;

namespace Pilot.Node.Sessions;

/// <summary>What one <see cref="ClaudeJobSweep"/> pass came to.</summary>
/// <param name="Looked">The job folders it read.</param>
/// <param name="Removed">Jobs <c>claude rm</c> took away.</param>
/// <param name="Stopped">Jobs <c>claude stop</c> stopped (a removed job that had a process counts in both).</param>
/// <param name="Kept">Swept jobs left in place because their worktree still exists (the next pass takes them once it is gone).</param>
/// <param name="Failed">
/// Swept jobs whose stop or rm did not work for any other reason than Claude's background service being down: claude refused it, or the call
/// itself failed (a timeout, no <c>claude</c> to run).
/// </param>
/// <param name="Left">
/// Swept jobs left for a later pass because Claude's background service is down (pilot #2116): their call was not made, or answered that
/// the service is down. None of them counts in <paramref name="Failed"/>.
/// </param>
public sealed record ClaudeJobSweepResult(int Looked, int Removed, int Stopped, int Kept, int Failed, int Left = 0);

/// <summary>
/// Stops and removes (<c>claude stop</c>, then <c>claude rm</c>) the Claude Code background jobs pilot started and has as ended or
/// replaced, so they stop piling up in <c>claude agents</c> and under <c>&lt;profile&gt;/jobs</c> (pilot #891: 62 blocked jobs on
/// SE1, 54 of them old watchtowers). It runs once the session tracker has listed, then every <see cref="Interval"/>.
/// </summary>
/// <remarks>
/// A job is pilot's when the ledger has it (its job id, or the first eight characters of any of its session ids) or, failing that,
/// when the name in its <c>state.json</c> resolves to a pilot role for this machine's prefix (a PR fixer, <c>de1-fix-&lt;repo&gt;-&lt;n&gt;</c>,
/// is one: it resolves to <see cref="SessionRole.Fixer"/>, no longer ad hoc). A job is swept when
/// <list type="bullet">
/// <item>its session row is ended or failed, or the ledger has an end reason for it, and it is not the current watchtower's; or</item>
/// <item>it is blocked, has no process in <c>claude agents</c>, has a pilot role's name and was last updated over a day ago.</item>
/// </list>
/// Never swept: a job pilot did not start (an interactive session), a job with a live row
/// under any id it has had, a job whose session owns a pilot job that is queued or running, or ended less than <see cref="BlockedAge"/>
/// ago and is not told yet (the tell resumes it, #893 and #1766), the current watchtower's, and a blocked job under a day old. Only the job goes; the transcript under
/// <c>&lt;profile&gt;/projects</c> is never touched.
/// <para>
/// Claude Code's rule, measured with claude 2.1.357 (pilot #2116): <c>claude rm</c> refuses a job while any other job in a state that is not
/// ended (<see cref="ClaudeJobFolder.Ended"/>) records the same worktreePath, even once that worktree is gone, so two blocked jobs of one
/// plane hold each other for good. The pass therefore chooses first, then stops, then removes: it stops every swept job with a process, and
/// every swept job without one that is not ended and shares a gone worktree with another job folder (<c>claude stop</c> works on a job with
/// no process). A job it stopped stays swept until it is removed, as <c>stopped</c> no longer reads as blocked; that is kept in memory only.
/// </para>
/// <para>
/// With Claude's background service down, <c>claude stop</c> and the <c>claude rm</c> of a blocked job fail and change nothing, while the
/// <c>claude rm</c> of an ended job works, unless a blocked job claims its worktree. After the first such answer a pass makes only the calls
/// that can work, says in its one summary line how many jobs it left, and does not start or wait for the service. A job claude refuses with
/// the same answer pass after pass is logged once, and again when the answer changes.
/// </para>
/// </remarks>
public sealed class ClaudeJobSweep(NodeState state, SessionLedger ledger, IClaudeJobs jobs, IClaudeAgents agents, string machine, TimeProvider time) : BackgroundService
{
    // Both by job id, and the sweep their only writer (one pass at a time). _said: the last stop or rm answer logged. _stopped: why a job this
    // sweep stopped was swept, since the blocked rule no longer matches it once it reads as stopped.
    private readonly Dictionary<string, string> _said = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _stopped = new(StringComparer.OrdinalIgnoreCase);

    private static StringComparer PlaneComparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    // One swept job of a pass, and what its stop came to.
    private sealed class Swept(ClaudeJobFolder job, string why, string? plane, bool needsStop)
    {
        public ClaudeJobFolder Job { get; } = job;
        public string Why { get; } = why;
        public string? Plane { get; } = plane;
        public bool NeedsStop { get; } = needsStop;
        public bool Stopped { get; set; }
        public bool StopRefused { get; set; }
        public string Label => $"job sweep: {Job.Id} {Job.Name ?? "(unnamed)"}, {Why}";
    }

    /// <summary>How often the node sweeps.</summary>
    public TimeSpan Interval { get; init; } = TimeSpan.FromHours(1);

    /// <summary>How long a blocked job with no process sits before it goes: Claude Code ends such a job by design, but never removes it.</summary>
    public TimeSpan BlockedAge { get; init; } = TimeSpan.FromDays(1);

    /// <summary>Completes once the session tracker has listed: a sweep before that reads rows that are not there yet.</summary>
    public Func<Task>? Ready { get; init; }

    /// <summary>The current watchtower's row, whose job is never swept.</summary>
    public Func<SessionRow?> CurrentWatchtower { get; init; } = () => null;

    /// <summary>Where the sweep says what it did: node.log.</summary>
    public TextWriter Error { get; init; } = TextWriter.Null;

    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        try
        {
            if (Ready is not null)
            {
                await Ready().WaitAsync(stopping);
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            return;
        }

        while (!stopping.IsCancellationRequested)
        {
            try
            {
                await SweepAsync(stopping);
                await Task.Delay(Interval, time, stopping);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // One bad sweep is no reason to stop sweeping: the next one looks again.
                await Error.WriteLineAsync($"job sweep: failed, trying again next time: {ex.Message}");
                try
                {
                    await Task.Delay(Interval, time, stopping);
                }
                catch (OperationCanceledException) when (stopping.IsCancellationRequested)
                {
                    return;
                }
            }
        }
    }

    /// <summary>One sweep.</summary>
    public async Task<ClaudeJobSweepResult> SweepAsync(CancellationToken cancellationToken = default)
    {
        // Without the listing there is no telling which job has a process: a pass on a guess could remove a live one.
        var listed = ClaudeAgentsJson.Parse(await ListAsync(cancellationToken));
        if (listed is null)
        {
            await Error.WriteLineAsync("job sweep: claude agents gave no listing, skipped");
            return new ClaudeJobSweepResult(0, 0, 0, 0, 0);
        }

        var now = time.GetUtcNow();
        var pids = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in listed)
        {
            if (row.Pid is { } pid)
            {
                pids[row.ShortId] = pid;
            }
        }

        var sessions = state.Sessions();
        // A job folder is named by the session id current when it started, so every id a row ever had counts (a resume only replaces SessionId).
        // A row that ended after its finished turn while it owns a queued or running pilot job is not done: the job's end resumes it (#893),
        // so it counts as live and its Claude Code job is left alone until then.
        // A job that has ended but is not told yet keeps its owner too, for BlockedAge after it ended (pilot #1766, SE1 2026-12-11: job j9476
        // ended while the node was down, and the start-up sweep removed its crashed owner 51edfa44 0.8 s before the tell's resume, which Claude
        // Code then refused as its saved state was missing). The bound keeps a job whose tell rang and stays untold from holding its owner's
        // Claude Code job for ever (#891).
        bool Holds(JobRow j) => j.Owner is not null && (j.State is JobState.Queued or JobState.Running
            || (!j.Told && j.EndedAt is { } ended && now - ended <= BlockedAge));
        var owners = state.Jobs().Where(Holds).Select(j => j.Owner).OfType<string>().ToHashSet(StringComparer.Ordinal);
        bool Waits(SessionRow s) => owners.Contains(s.Id) || owners.Contains(s.SessionId) || (s.EarlierSessionIds ?? []).Any(owners.Contains);
        var live = sessions.Where(s => s.State is not (SessionState.Ended or SessionState.Failed) || Waits(s)).SelectMany(JobFolderNames).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var ended = sessions.Where(s => s.State is SessionState.Ended or SessionState.Failed && !Waits(s)).SelectMany(JobFolderNames).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var watchtower = CurrentWatchtower() is { } current ? JobFolderNames(current).ToHashSet(StringComparer.OrdinalIgnoreCase) : [];
        var entries = ledger.All();

        var folders = jobs.Folders();
        // How many job folders record each worktree, swept or not: any of them can hold the others (pilot #2116).
        var sharers = folders.Select(PlaneOf).OfType<string>().GroupBy(p => p, PlaneComparer).ToDictionary(g => g.Key, g => g.Count(), PlaneComparer);
        var swept = new List<Swept>();
        foreach (var job in folders)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (live.Contains(job.Id) || watchtower.Contains(job.Id))
            {
                continue;
            }

            var entry = entries.LastOrDefault(e => string.Equals(e.JobId, job.Id, StringComparison.OrdinalIgnoreCase)
                || e.SessionIds.Any(id => id.Length >= job.Id.Length && string.Equals(id[..job.Id.Length], job.Id, StringComparison.OrdinalIgnoreCase)));
            var named = HasPilotName(job.Name);
            if (entry is null && !named)
            {
                continue;
            }

            var hasProcess = pids.ContainsKey(job.Id);
            string? why = null;
            if (entry?.EndReason is { } reason)
            {
                why = $"ended in the ledger ({reason})";
            }
            else if (ended.Contains(job.Id))
            {
                why = "its session row ended";
            }
            else if (named && !hasProcess && job.State.Equals("blocked", StringComparison.OrdinalIgnoreCase)
                && (job.UpdatedAt ?? job.CreatedAt) is { } updated && now - updated > BlockedAge)
            {
                why = $"blocked with no process since {updated:yyyy-MM-dd HH:mm}";
            }
            else if (job.State.Equals("stopped", StringComparison.OrdinalIgnoreCase) && _stopped.TryGetValue(job.Id, out var before))
            {
                why = before;
            }
            if (why is null)
            {
                continue;
            }

            var plane = PlaneOf(job);
            var needsStop = hasProcess || (!job.Ended && plane is not null && sharers[plane] > 1 && !job.HoldsWorktree);
            swept.Add(new Swept(job, why, plane, needsStop));
        }

        int removed = 0, stopped = 0, kept = 0, failed = 0, left = 0;
        var serviceDown = false;

        // Every stop before any rm: a sharer not yet stopped would have the rm refused.
        foreach (var one in swept.Where(s => s.NeedsStop))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (serviceDown)
            {
                break;
            }
            var stop = await jobs.StopAsync(one.Job.Id, cancellationToken);
            if (stop.Ok)
            {
                stopped++;
                one.Stopped = true;
                _stopped[one.Job.Id] = one.Why;
            }
            else if (stop.ServiceDown)
            {
                serviceDown = true;
            }
            else
            {
                failed++;
                one.StopRefused = true;
                await SayOnceAsync(one.Job.Id, $"stop: {stop.Message}", $"{one.Label}: stop failed, left: {stop.Message}");
            }
        }

        // The worktrees a job still claims, swept or not, as it is not ended and this pass did not stop it: with the service down, the rm of
        // another job there cannot work.
        var stoppedIds = swept.Where(s => s.Stopped).Select(s => s.Job.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var claimed = folders.Where(f => !f.Ended && !stoppedIds.Contains(f.Id)).Select(PlaneOf).OfType<string>().ToHashSet(PlaneComparer);
        var gone = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var one in swept)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (job, label, stoppedNow) = (one.Job, one.Label, one.Stopped);
            if (one.NeedsStop && !stoppedNow)
            {
                // Refused is counted as failed already; the rest got no working stop because the service is down.
                if (!one.StopRefused)
                {
                    left++;
                }
                continue;
            }

            // claude rm also deletes the job's worktree "when that is safe", and every pilot session in a plane records the plane as its
            // worktreePath: a clean, pushed plane of a live flight would go with its job. So a job whose worktreePath is still on disk is
            // stopped and not removed; the node's own removal of the plane takes the folder, and the next sweep removes the job. A folder
            // a removal left empty holds nothing (HoldsWorktree), so its job is removed (pilot #1564).
            if (job.HoldsWorktree)
            {
                kept++;
                if (stoppedNow)
                {
                    await Error.WriteLineAsync($"{label}: stopped, kept while its worktree {job.WorktreePath} exists");
                }
                continue;
            }

            // Without the service only the rm of an ended job no one claims the worktree of can work.
            if (serviceDown && (!(stoppedNow || job.Ended) || (one.Plane is { } held && claimed.Contains(held))))
            {
                left++;
                continue;
            }

            var remove = await jobs.RemoveAsync(job.Id, cancellationToken);
            if (remove.Ok)
            {
                removed++;
                gone.Add(job.Id);
                await Error.WriteLineAsync($"{label}: {(stoppedNow ? "stopped and removed" : "removed")}");
            }
            else if (remove.ServiceDown)
            {
                serviceDown = true;
                left++;
            }
            else
            {
                failed++;
                await SayOnceAsync(job.Id, $"rm: {remove.Message}", $"{label}: {(stoppedNow ? "stopped, " : "")}remove failed: {remove.Message}");
            }
        }

        // What is remembered of a job goes with it: removed, no longer swept, or its folder gone.
        var still = swept.Select(s => s.Job.Id).Where(id => !gone.Contains(id)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var memory in new[] { _said, _stopped })
        {
            foreach (var id in memory.Keys.Where(id => !still.Contains(id)).ToList())
            {
                memory.Remove(id);
            }
        }

        var down = serviceDown ? $"; Claude's background service is down, {left} job(s) left for a later pass" : "";
        await Error.WriteLineAsync($"job sweep: read {folders.Count} job folders, removed {removed}, stopped {stopped}, kept {kept} for their worktrees, {failed} failed{down}");
        return new ClaudeJobSweepResult(folders.Count, removed, stopped, kept, failed, left);
    }

    // Logs a job's failed call only when it is not the answer last logged for it.
    private async Task SayOnceAsync(string job, string answer, string line)
    {
        if (_said.TryGetValue(job, out var last) && last == answer)
        {
            return;
        }
        _said[job] = answer;
        await Error.WriteLineAsync(line);
    }

    // The job's worktree as a full path, so two spellings of one folder compare equal; null when it records none.
    private static string? PlaneOf(ClaudeJobFolder job) =>
        job.WorktreePath is { Length: > 0 } path && !path.Contains('\0') ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)) : null;

    private async Task<string?> ListAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await agents.ListAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await Error.WriteLineAsync($"job sweep: claude agents failed: {ex.Message}");
            return null;
        }
    }

    // A name pilot gives: a pilot role (not ad hoc) under this machine's prefix.
    private bool HasPilotName(string? name) =>
        name is { Length: > 0 }
        && string.Equals(SessionRoles.MachinePrefixOf(name), machine, StringComparison.OrdinalIgnoreCase)
        && SessionRoles.Resolve(name).Role != SessionRole.AdHoc;

    private static IEnumerable<string> JobFolderNames(SessionRow row)
    {
        yield return row.Id;
        if (row.SessionId is { Length: > 0 } current)
        {
            yield return current[..Math.Min(8, current.Length)];
        }
        foreach (var earlier in row.EarlierSessionIds ?? [])
        {
            if (earlier.Length > 0)
            {
                yield return earlier[..Math.Min(8, earlier.Length)];
            }
        }
    }
}
