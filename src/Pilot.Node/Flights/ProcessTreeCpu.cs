using DetachedGroupMembers = global::Node.Lib.Processes.DetachedGroupMembers;

namespace Pilot.Node.Flights;

/// <summary>
/// The CPU time a process and everything it started has used. A job runs in a shell, and the work (a test run) is its
/// child's, so the shell's own time alone would call a busy job idle. It is read from the job's group where there is one
/// (on Windows the job object's accounting, ended processes included), else by walking the parent ids of the process table,
/// which misses a descendant whose parent id names an ended process (as MSYS leaves it, pilot #2093). Null when it cannot be read.
/// </summary>
public static class ProcessTreeCpu
{
    /// <summary>
    /// Keeps the last CPU time seen for each process of a job's tree, keyed by pid and start time (a reused pid is a new
    /// process), so the total never falls when a child ends: an ended process keeps counting what it last used.
    /// </summary>
    public sealed class Tally
    {
        private readonly Dictionary<(int Pid, long Start), TimeSpan> _seen = [];

        /// <summary>Whether a look at this tree has read its group; from then on the walk is not read, as its total is lower.</summary>
        internal bool GroupRead { get; set; }

        /// <summary>Notes what <paramref name="pid"/>, started at <paramref name="start"/> (the table's own unit), has used so far.</summary>
        public void Note(int pid, long start, TimeSpan cpu)
        {
            var key = (pid, start);
            _seen[key] = _seen.TryGetValue(key, out var before) && before > cpu ? before : cpu;
        }

        public void Note(int pid, DateTime start, TimeSpan cpu) => Note(pid, start.Ticks, cpu);

        /// <summary>The pids the walk has found in the tree so far.</summary>
        internal IReadOnlyCollection<int> Pids => [.. _seen.Keys.Select(k => k.Pid).Distinct()];

        public TimeSpan Total => _seen.Values.Aggregate(TimeSpan.Zero, (sum, t) => sum + t);
    }

    /// <summary>
    /// The CPU time of a job's tree: the group's (<paramref name="group"/>) where it says one, else the walk from
    /// <paramref name="rootPid"/>. Once <paramref name="tally"/> had a group reading, a look with none (the wrapper has just ended
    /// and the group's name is gone) is null, not the walk's lower total, which would read as a fall.
    /// </summary>
    public static TimeSpan? Of(int rootPid, Tally tally, Func<DetachedGroupMembers?> group, Func<List<SystemProcess>, bool>? read = null)
    {
        if (group()?.CpuTime is { } used)
        {
            tally.GroupRead = true;
            return used;
        }
        return tally.GroupRead ? null : Of(rootPid, tally, read);
    }

    /// <summary>
    /// The CPU time of <paramref name="rootPid"/>'s tree, from ONE read of the process table (<paramref name="read"/>, the OS's by
    /// default): every process's parent, CPU time and start in one <c>NtQuerySystemInformation</c>. It opened a handle on each process
    /// of the tree with <see cref="System.Diagnostics.Process.GetProcessById(int)"/> before, each of which read the whole table again
    /// to find it, every idle check of every running job. Null when the table cannot be read.
    /// </summary>
    public static TimeSpan? Of(int rootPid, Tally tally, Func<List<SystemProcess>, bool>? read = null)
    {
        var all = new List<SystemProcess>();
        if (!(read ?? OsProcessTable.Instance.ReadAll)(all))
        {
            return null;
        }
        var started = new Dictionary<int, long>();
        foreach (var p in all)
        {
            started[p.Pid] = p.Started;
        }
        var tree = new HashSet<int> { rootPid };
        // A parent id can be reused, so only descendants found by walking from the root are counted; repeat to a fixpoint. A process
        // that started before the one its parent id names is not its child but an older process whose parent's pid was reused (#932);
        // an unknown start (0) is not counted as a child either.
        for (var grew = true; grew;)
        {
            grew = false;
            foreach (var p in all)
            {
                grew |= p.Pid != p.ParentPid && tree.Contains(p.ParentPid) && !tree.Contains(p.Pid)
                    && p.Started != 0 && started.TryGetValue(p.ParentPid, out var parentStart) && parentStart != 0 && p.Started >= parentStart
                    && tree.Add(p.Pid);
            }
        }
        foreach (var p in all)
        {
            if (tree.Contains(p.Pid))
            {
                tally.Note(p.Pid, p.Started, p.Cpu);
            }
        }
        return tally.Total;
    }
}
