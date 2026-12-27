namespace Pilot.Node.Flights;

/// <summary>
/// A pilot job as the finder reads it: the wrapper's pid and start, the time limit it runs under, the scratch folder it works in,
/// and, once it has ended, when. <paramref name="Known"/> are the descendants seen while it lived.
/// </summary>
public sealed record StrayJob(
    string Id,
    int WrapperPid,
    DateTimeOffset StartedAt,
    TimeSpan? TimeLimit,
    string? ScratchFolder,
    DateTimeOffset? EndedAt = null,
    IReadOnlyList<ProcessIdentity>? Known = null);

/// <summary>
/// A Claude Code session as the finder reads it: its process while it runs, the plane (folder) it works in, and when it ended.
/// <paramref name="NodeLaunched"/> is false for a person's interactive session: nothing under it is ever a stray.
/// <paramref name="SessionIds"/> are the Claude Code session ids the row ran under (its current one and those it continued): a
/// <c>claude</c> process whose command line starts one of them under the row's name is the session's own process, wherever it hangs.
/// <paramref name="Watchtower"/> marks the node's watchtower, whose own process the node names but never ends for spinning.
/// <paramref name="SubagentIds"/> are the ids of the session's subagents: one works in <c>.claude\worktrees\agent-&lt;id&gt;</c>, and what works there
/// is the session's, so a live or a person's session lists them and an ended node-launched one does not (pilot #1758).
/// </summary>
public sealed record StraySession(
    string Name,
    bool NodeLaunched,
    int? Pid,
    DateTimeOffset? Start,
    string? Folder,
    DateTimeOffset? EndedAt = null,
    string? Flight = null,
    IReadOnlyList<string>? SessionIds = null,
    bool Watchtower = false,
    IReadOnlyList<string>? SubagentIds = null);

/// <summary>The CPU time one process had at <paramref name="At"/>; the start tells it from another process with the same pid.</summary>
public sealed record CpuSample(DateTimeOffset? Start, TimeSpan Cpu, DateTimeOffset At);

/// <summary>
/// What the previous sweep left: each process's CPU then, and when each owner (by <see cref="Stray.Owner"/>) was last busy.
/// An owner not listed has an unknown last busy time and counts as busy: the finder never calls a session idle on a guess.
/// </summary>
public sealed record StrayHistory(IReadOnlyDictionary<int, CpuSample> Cpu, IReadOnlyDictionary<string, DateTimeOffset> OwnerBusy)
{
    public static readonly StrayHistory Empty = new(new Dictionary<int, CpuSample>(), new Dictionary<string, DateTimeOffset>());
}

/// <summary>One process that should not be there, and why.</summary>
/// <param name="Owner">Who it belongs to: <c>job &lt;id&gt;</c> or <c>session &lt;name&gt;</c>.</param>
/// <param name="Reason">Plain words: what it is still doing and what it should have done.</param>
/// <param name="KillCommand">The command a person runs to end it, for this OS.</param>
/// <param name="NodeLaunched">Whether the node started the owner, so the node may end it itself.</param>
/// <param name="Start">When the process started: with the pid it names the process, as a later one may reuse the pid.</param>
/// <param name="OwnerEnded">Whether the owner has ended; the node ends a stray itself only then.</param>
/// <param name="OwnerFlight">The code of the flight the owning session belongs to (its ledger row's flight), null for a job or a session of no flight (pilot #1270).</param>
/// <param name="OwnerFolder">The plane folder the owning session worked in, null when it had none or was not in a plane (pilot #1270).</param>
/// <param name="ByFolder">Whether it was tied to its owner only by its folder or command line, not by descent from the owner: a person's editor open in a plane looks the same, so the node names it and never ends it.</param>
/// <param name="BySession">Whether it is a node session's own <c>claude</c> process (or below it), found by the session id and name its command line starts:
/// once its row has ended the node ends it itself when it also spins (<paramref name="Spinning"/>), flight or none, and only names it when it is quiet.</param>
/// <param name="SpinningSession">Whether it is a live session's own process, named because it computes while its session is idle (the only
/// reason a live owner's own process is ever a stray): a node session's is ended by the node, as an idle claude has nothing to compute.</param>
/// <param name="Spinning">Whether it averaged <see cref="StrayFinder.IdleCpuCores"/> or more since the last sweep read it: a leftover found by
/// its session id is ended only when it spins, and only named when it is quiet (review of #1354).</param>
/// <param name="Busy">Whether it is any process on the machine, the node's or not, that has computed without a break for
/// <see cref="StraySweep.BusyFor"/> (<see cref="StraySweep.BusyKind"/>): it rings, and only a person ends it.</param>
/// <param name="ParentPid">The parent the process table names, gone or not; null where it was not read.</param>
public sealed record Stray(int Pid, string Name, string? CommandLine, TimeSpan Age, TimeSpan? Cpu, string Owner, string Reason, string KillCommand, bool NodeLaunched, DateTimeOffset? Start = null, bool OwnerEnded = false, bool ByFolder = false, string? OwnerFlight = null, string? OwnerFolder = null, bool BySession = false, bool SpinningSession = false, bool Busy = false, bool Spinning = false, int? ParentPid = null);

/// <summary>What one finding came to: the strays, and the CPU of every process looked at, which the next finding gets as its history.</summary>
public sealed record StrayReading(IReadOnlyList<Stray> Strays, IReadOnlyDictionary<int, CpuSample> Cpu);

/// <summary>
/// Decides which processes of the node's own tree are strays (pilot #909, part 2: the decision only, no service or kill). It
/// walks down from every root the node knows (a job's wrapper, a session's process), then attributes the processes whose parent
/// is gone (re-parented orphans) to an owner by its folder, its command line or the pid of the parent it lost.
/// </summary>
/// <remarks>
/// Never flagged: anything that walks up to, or is attributed to, a session the node did not launch (a person's own), and a
/// process whose pid was reused (the start time must match what the node recorded). Everything is read through
/// <see cref="IProcessTable"/> and <see cref="TimeProvider"/>, so a test runs with no real process and no wait.
/// </remarks>
public sealed partial class StrayFinder(IProcessTable table, TimeProvider time, bool? windows = null)
{
    /// <summary>How long an owner that has ended may still have processes: a job or a session stops its children itself, but not in the same instant.</summary>
    public static readonly TimeSpan EndedGrace = TimeSpan.FromMinutes(2);

    /// <summary>How far past its time limit a job may run before its processes count: the job runner enforces the limit itself, and gets the first go.</summary>
    public static readonly TimeSpan OverLimitGrace = TimeSpan.FromMinutes(1);

    /// <summary>How long a session has had no turn before it counts as idle: a session between two tool calls is quiet for seconds, a finished one for minutes.</summary>
    public static readonly TimeSpan SessionIdleFor = TimeSpan.FromMinutes(10);

    /// <summary>The CPU a process under an idle session may average between two sweeps, in cores: a session with nothing to do has nothing to compute.</summary>
    public const double IdleCpuCores = 0.5;

    /// <summary>The shortest stretch between two sweeps a CPU average is read over: a shorter one is noise from a process's start-up burst.</summary>
    public static readonly TimeSpan MinCpuWindow = TimeSpan.FromSeconds(30);

    private readonly bool _windows = windows ?? OperatingSystem.IsWindows();

    private enum Kind { Session, Job }

    private sealed class Owner
    {
        public required Kind Kind { get; init; }
        public required string Label { get; init; }
        public required bool NodeLaunched { get; init; }
        public int? Pid { get; init; }
        public DateTimeOffset? Start { get; init; }
        public string? Folder { get; init; }
        public DateTimeOffset? EndedAt { get; init; }
        public StrayJob? Job { get; init; }
        public string? Flight { get; init; }
        public IReadOnlyList<string> SessionIds { get; init; } = [];
        public bool Watchtower { get; init; }
        public IReadOnlyList<string> SubagentIds { get; init; } = [];
        // A folder tie goes to a live owner or a person's before an ended node-launched one that works in the same folder.
        public bool Strong => EndedAt is null || !NodeLaunched;
    }

    /// <summary>What a process found by its session's command line is tied by: <see cref="Stray.BySession"/> reads it back.</summary>
    internal const string SessionHow = "its command line runs session ";

    // Root: the process the walk that reached it began at (itself for a root), whose spinning a leftover found by session id follows.
    private sealed record Assigned(Owner Owner, int Depth, string How, int Root);

    /// <summary>The command a person runs to end <paramref name="pid"/> on this OS.</summary>
    public string KillCommandFor(int pid) => _windows ? $"Stop-Process -Id {pid} -Force" : $"kill -9 {pid}";

    /// <param name="noGraceFor">Flight codes whose ended sessions' leftovers count at once, with no <see cref="EndedGrace"/>: the flight is landing, so its sessions are about to be stopped and need no grace (pilot #1270).</param>
    public StrayReading Find(IReadOnlyList<StrayJob> jobs, IReadOnlyList<StraySession> sessions, StrayHistory history, IReadOnlySet<string>? noGraceFor = null)
    {
        var now = time.GetUtcNow();
        var entries = table.Snapshot();
        var byPid = entries.GroupBy(e => e.Pid).ToDictionary(g => g.Key, g => g.First());
        var children = entries.Where(e => e.Pid != e.ParentPid).ToLookup(e => e.ParentPid);

        // A person's sessions first, so what walks up to one is claimed by it before any node owner can claim it.
        var owners = sessions.OrderBy(s => s.NodeLaunched).Select(s => new Owner
        {
            Kind = Kind.Session,
            Label = $"session {s.Name}",
            NodeLaunched = s.NodeLaunched,
            Pid = s.Pid,
            Start = s.Start,
            Folder = s.Folder,
            EndedAt = s.EndedAt,
            Flight = s.Flight,
            SessionIds = s.SessionIds ?? [],
            Watchtower = s.Watchtower,
            SubagentIds = s.SubagentIds ?? [],
        }).Concat(jobs.Select(j => new Owner
        {
            Kind = Kind.Job,
            Label = $"job {j.Id}",
            NodeLaunched = true,
            Pid = j.WrapperPid,
            Start = j.StartedAt,
            Folder = j.ScratchFolder,
            EndedAt = j.EndedAt,
            Job = j,
        })).ToList();

        var assigned = new Dictionary<int, Assigned>();

        void Walk(int pid, DateTimeOffset? start, Owner owner, int depth, string how, int root)
        {
            foreach (var child in children[pid])
            {
                if (assigned.ContainsKey(child.Pid))
                {
                    continue;
                }
                var childStart = table.StartOf(child.Pid);
                // A child cannot have started before its parent: such a "child" has the parent id of a process that ended. No tolerance:
                // Windows creates a child after its parent, always, and with thousands of starts an hour a pid is handed out again within
                // seconds. A 2 s tolerance let a job process that took the pid of Explorer's exited parent (userinit) adopt Explorer and
                // everything under it, and the sweep ended them (SE1, 2026-11-09 22:04). A start the OS will not tell is no child either.
                if (childStart is not { } started || start is { } parentStart && started < parentStart)
                {
                    continue;
                }
                assigned[child.Pid] = new Assigned(owner, depth, how, root);
                Walk(child.Pid, childStart, owner, depth + 1, how, root);
            }
        }

        // 1. Down from each owner's own process, when it is still the process the node recorded (not a later one with the same pid).
        foreach (var owner in owners)
        {
            if (owner.Pid is { } pid && byPid.ContainsKey(pid) && !assigned.ContainsKey(pid) && ProcessIdentity.SameStart(table.StartOf(pid), owner.Start))
            {
                assigned[pid] = new Assigned(owner, 0, "the owner's own process", pid);
                Walk(pid, owner.Start, owner, 1, "below the owner's process", pid);
            }
        }

        // 1b. A node session's own claude process, found by the session id and the name its command line starts, wherever it hangs.
        // se1-fix-tianwen-2480's claude (SE1, 2026-11-23 to 11-25, renamed claude.exe.old.* by a Claude Code self-update) span a core for
        // 33 h: its row read ended ("its process went") while `claude agents` still listed it idle with its pid, so the node held no pid
        // for it and step 1 could not reach it; it hung below Claude Code's own launcher, not the node, and with a live parent it was no
        // orphan for step 3. Why the tracker ended the row is #1355.
        var sessionOwners = owners.Where(o => o.Kind == Kind.Session && o.NodeLaunched && o.SessionIds.Count > 0).ToList();
        if (sessionOwners.Count > 0)
        {
            foreach (var entry in entries.Where(e => !assigned.ContainsKey(e.Pid) && e.Name.StartsWith("claude", StringComparison.OrdinalIgnoreCase)))
            {
                if (assigned.ContainsKey(entry.Pid) || table.DetailsOf(entry.Pid)?.CommandLine is not { Length: > 0 } commandLine)
                {
                    continue;
                }
                var start = table.StartOf(entry.Pid);
                if (OwnSession(commandLine, start, sessionOwners) is { } match)
                {
                    assigned[entry.Pid] = new Assigned(match.Owner, 0, SessionHow + match.SessionId, entry.Pid);
                    Walk(entry.Pid, start, match.Owner, 1, SessionHow + match.SessionId, entry.Pid);
                }
            }
        }

        // 2. The descendants a job was seen to start, which no longer hang below a wrapper that has gone.
        foreach (var owner in owners)
        {
            if (owner.Job?.Known is not { } jobKnown)
            {
                continue;
            }
            foreach (var known in jobKnown)
            {
                // A known start only (ProcessIdentity's rule since #937; this check was its first case): an unknown one matched any process that took the pid, so a
                // protected process recorded with no start was the job's leftover for as long as it ran (wininit, 2026-11-09).
                if (known.Start is not null && byPid.ContainsKey(known.Pid) && !assigned.ContainsKey(known.Pid) && ProcessIdentity.SameStart(table.StartOf(known.Pid), known.Start))
                {
                    assigned[known.Pid] = new Assigned(owner, 1, "started by the job while it ran", known.Pid);
                    Walk(known.Pid, known.Start, owner, 2, "started by the job while it ran", known.Pid);
                }
            }
        }

        // 3. Orphans: the parent is gone (or is init), so the tree says nothing; the parent it lost, its folder or its command line may.
        foreach (var entry in entries.Where(e => !assigned.ContainsKey(e.Pid)).ToList())
        {
            if (assigned.ContainsKey(entry.Pid) || !IsOrphan(entry, byPid))
            {
                continue;
            }
            var start = table.StartOf(entry.Pid);
            var detail = table.DetailsOf(entry.Pid);
            if (Attribute(entry, start, detail, owners) is { } match)
            {
                assigned[entry.Pid] = new Assigned(match.Owner, 1, match.How, entry.Pid);
                Walk(entry.Pid, start, match.Owner, 2, match.How, entry.Pid);
            }
        }

        var strays = new List<Stray>();
        var cpuNow = new Dictionary<int, CpuSample>();
        foreach (var (pid, found) in assigned.OrderBy(a => a.Key))
        {
            var owner = found.Owner;
            // A person's session is never ours to judge.
            if (!owner.NodeLaunched)
            {
                continue;
            }
            var start = table.StartOf(pid);
            var cpu = table.CpuTimeOf(pid);
            if (cpu is { } used)
            {
                cpuNow[pid] = new CpuSample(start, used, now);
            }
            if (Judge(owner, found, pid, start, cpu, history, now, noGraceFor) is not { } reason)
            {
                continue;
            }
            // A process spins on its own reading, or as part of a tree whose root spins: the MCP servers below a session's spinning claude go
            // with it, rather than stay behind as leftovers of their own.
            var spinning = CoresSince(pid, start, cpu, history, now) >= IdleCpuCores
                || found.Root != pid && CoresSince(found.Root, table.StartOf(found.Root), table.CpuTimeOf(found.Root), history, now) >= IdleCpuCores;
            var detail = table.DetailsOf(pid);
            strays.Add(new Stray(pid, byPid[pid].Name, detail?.CommandLine, start is { } at ? now - at : TimeSpan.Zero, cpu, owner.Label, reason, KillCommandFor(pid), owner.NodeLaunched, start, owner.EndedAt is not null, found.How.StartsWith("it works in", StringComparison.Ordinal) || found.How.StartsWith("its command line names", StringComparison.Ordinal), owner.Flight, owner.Folder,
                BySession: found.How.StartsWith(SessionHow, StringComparison.Ordinal),
                // The only reason a live session's own process is a stray is the idle rule in Judge; a live watchtower's is named, never ended
                // by the node, as the node has no second watchtower to speak for it while one restarts (review of #1354).
                SpinningSession: found.Depth == 0 && owner.Kind == Kind.Session && owner.EndedAt is null && !owner.Watchtower,
                Spinning: spinning,
                ParentPid: byPid[pid].ParentPid));
        }
        return new StrayReading(strays, cpuNow);
    }

    private string? Judge(Owner owner, Assigned found, int pid, DateTimeOffset? start, TimeSpan? cpu, StrayHistory history, DateTimeOffset now, IReadOnlySet<string>? noGraceFor)
    {
        // The owner ended: whatever of it is still here, past the grace, was not stopped with it. A landed flight's sessions are about to be stopped
        // (or have ended), so nothing of theirs gets a grace (pilot #1270).
        if (owner.EndedAt is { } ended)
        {
            var landed = owner.Flight is { } code && noGraceFor?.Contains(code) == true;
            return landed || now - ended > EndedGrace ? $"still running {Describe(now - ended)} after {owner.Label} ended ({found.How})" : null;
        }

        if (owner.Job is { TimeLimit: { } limit } job && now - job.StartedAt > limit + OverLimitGrace)
        {
            return $"{owner.Label} has run {Describe(now - job.StartedAt)}, over its time limit of {Describe(limit)}";
        }

        // Busy under a session that has done nothing for a while, or the session's own process busy while it does nothing: an idle claude
        // has nothing to compute, and one that spins is the bug itself. Depth 0 used to be skipped as "the session, not a child of it", and
        // an idle node session's claude span a core for 33 h unseen (se1-fix-tianwen-2480, SE1, 2026-11-23 to 11-25).
        if (owner.Kind == Kind.Session
            && history.OwnerBusy.TryGetValue(owner.Label, out var busy) && now - busy > SessionIdleFor
            && CoresSince(pid, start, cpu, history, now) is { } cores && cores >= IdleCpuCores
            && history.Cpu.TryGetValue(pid, out var before))
        {
            return $"using {cores:0.0} cores for {Describe(now - before.At)} while {owner.Label} has been idle for {Describe(now - busy)}";
        }
        return null;
    }

    /// <summary>
    /// The cores <paramref name="pid"/> averaged since the last sweep read it, when that reading is of the same process (its start) and at least
    /// <see cref="MinCpuWindow"/> old; null when there is no such reading.
    /// </summary>
    private static double? CoresSince(int pid, DateTimeOffset? start, TimeSpan? cpu, StrayHistory history, DateTimeOffset now) =>
        cpu is { } used && history.Cpu.TryGetValue(pid, out var before) && before.Start is not null && ProcessIdentity.SameStart(start, before.Start)
            && now - before.At >= MinCpuWindow
            ? (used - before.Cpu).TotalSeconds / (now - before.At).TotalSeconds
            : null;

    // A process whose parent is not in the table, is init, or started after the child (a reused parent id).
    private bool IsOrphan(ProcessEntry entry, Dictionary<int, ProcessEntry> byPid)
    {
        if (entry.ParentPid <= 1 || !byPid.ContainsKey(entry.ParentPid))
        {
            return true;
        }
        return table.StartOf(entry.ParentPid) is { } parentStart && table.StartOf(entry.Pid) is { } start && start < parentStart;
    }

    private static (Owner Owner, string How)? Attribute(ProcessEntry entry, DateTimeOffset? start, ProcessDetail? detail, List<Owner> owners)
    {
        // The pid of the parent it lost is the owner's own process, and it started after that owner did and, if the owner has ended, before it ended:
        // a person's process that started later and lost a parent which reused the pid of an ended wrapper is not the owner's.
        foreach (var owner in owners)
        {
            if (owner.Pid == entry.ParentPid && entry.ParentPid > 1
                && (owner.Start is not { } ownerStart || start is not { } started || started >= ownerStart)
                && StartedBeforeEnd(owner, start, unknownCounts: false))
            {
                return (owner, "its parent was the owner's process");
            }
        }

        // The deepest folder that holds its working folder or is named in its command line: a plane inside the repo beats the repo.
        // A subagent's worktree (.claude\worktrees\agent-<id>) is its session's folder too. Candidates are kept so a tie in one folder is
        // decided on purpose: an owner that is live or a person's beats an ended one that works in the same folder (pilot #1758).
        var candidates = new List<(Owner Owner, string Folder, string How)>();
        foreach (var owner in owners)
        {
            // A process that started after the owner ended cannot be its leftover, whatever folder it works in.
            if (!StartedBeforeEnd(owner, start, unknownCounts: true))
            {
                continue;
            }
            if (owner.Folder is { Length: > 0 } folder)
            {
                var normal = Normalize(folder);
                if (Mentions(detail?.WorkingDirectory, normal))
                {
                    candidates.Add((owner, normal, $"it works in {folder}"));
                }
                else if (Mentions(detail?.CommandLine, normal))
                {
                    candidates.Add((owner, normal, $"its command line names {folder}"));
                }
            }
            foreach (var id in owner.SubagentIds)
            {
                if (SubagentFolder(detail?.WorkingDirectory, id) is { } cwd)
                {
                    candidates.Add((owner, cwd, $"it works in {cwd}, the worktree of {owner.Label}'s subagent agent-{id}"));
                }
                else if (SubagentFolder(detail?.CommandLine, id) is { } named)
                {
                    candidates.Add((owner, named, $"its command line names {named}, the worktree of {owner.Label}'s subagent agent-{id}"));
                }
            }
        }
        (Owner Owner, string Folder, string How)? best = null;
        foreach (var c in candidates)
        {
            if (best is null || c.Folder.Length > best.Value.Folder.Length)
            {
                best = c;
            }
        }
        if (best is { } top && !top.Owner.Strong)
        {
            foreach (var c in candidates)
            {
                if (c.Owner.Strong && string.Equals(c.Folder, top.Folder, StringComparison.OrdinalIgnoreCase))
                {
                    best = c;
                    break;
                }
            }
        }
        return best is { } found ? (found.Owner, found.How) : null;
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"(?<![^\s])[A-Za-z]:\\")]
    private static partial System.Text.RegularExpressions.Regex DriveRoot();

    // The worktree folder of subagent <id> that the text names (ending at a boundary): the path from its start up to and including agent-<id>.
    private static string? SubagentFolder(string? text, string id)
    {
        if (string.IsNullOrEmpty(text) || id.Length == 0)
        {
            return null;
        }
        var haystack = text.Replace('/', '\\');
        var marker = $"\\.claude\\worktrees\\agent-{id}";
        for (var at = haystack.IndexOf(marker, StringComparison.OrdinalIgnoreCase); at >= 0; at = haystack.IndexOf(marker, at + 1, StringComparison.OrdinalIgnoreCase))
        {
            var end = at + marker.Length;
            if (end == haystack.Length || haystack[end] is '\\' or '"' or '\'' or ' ' or ';' or ',')
            {
                // A space is no boundary inside a path (C:\my repos\x): the path starts at the last drive root in the unquoted run, else after the last space.
                var startAt = haystack.LastIndexOfAny(['"', '\'', ';', ',', '='], at) + 1;
                var drive = -1;
                foreach (System.Text.RegularExpressions.Match m in DriveRoot().Matches(haystack[startAt..at]))
                {
                    drive = startAt + m.Index;
                }
                if (drive < 0)
                {
                    drive = haystack.LastIndexOf(' ', at) + 1;
                    drive = Math.Max(drive, startAt);
                }
                return haystack[drive..end];
            }
        }
        return null;
    }

    /// <summary>
    /// The node session whose own process <paramref name="commandLine"/> is: it starts one of the session's ids (<c>--session-id</c>, else
    /// <c>--resume</c>) under the session's name (<c>-n</c>), as the node launches it. Both must match: a person who resumes a node session
    /// by hand gives no node name. A session that has ended owns only a process that started by then, with <see cref="EndedGrace"/> to spare
    /// for a row ended a moment early: a later resume of the same session is a new process, and never taken for a leftover.
    /// </summary>
    private static (Owner Owner, string SessionId)? OwnSession(string commandLine, DateTimeOffset? start, List<Owner> owners)
    {
        var (name, sessionId, resume) = SessionArgs(commandLine);
        if (name is not { Length: > 0 })
        {
            return null;
        }
        foreach (var id in new[] { sessionId, resume })
        {
            if (id is not { Length: > 0 })
            {
                continue;
            }
            foreach (var owner in owners)
            {
                if (owner.SessionIds.Contains(id, StringComparer.OrdinalIgnoreCase)
                    && string.Equals(owner.Label, $"session {name}", StringComparison.Ordinal)
                    && (owner.EndedAt is not { } ended || start is { } at && at <= ended + EndedGrace))
                {
                    return (owner, id);
                }
            }
        }
        return null;
    }

    /// <summary>The name (<c>-n</c>/<c>--name</c>), <c>--session-id</c> and <c>--resume</c> a claude command line starts a session with; null for one not given.</summary>
    internal static (string? Name, string? SessionId, string? Resume) SessionArgs(string commandLine)
    {
        var args = SplitArgs(commandLine);
        string? Value(string flag)
        {
            var at = args.IndexOf(flag);
            return at >= 0 && at + 1 < args.Count ? args[at + 1] : null;
        }
        return (Value("-n") ?? Value("--name"), Value("--session-id"), Value("--resume"));
    }

    // A Windows command line's arguments, by spaces outside double quotes: enough for the flags the node passes (no escaped quotes in them).
    internal static List<string> SplitArgs(string commandLine)
    {
        var args = new List<string>();
        var current = new System.Text.StringBuilder();
        var quoted = false;
        foreach (var c in commandLine)
        {
            if (c == '"')
            {
                quoted = !quoted;
            }
            else if (char.IsWhiteSpace(c) && !quoted)
            {
                if (current.Length > 0)
                {
                    args.Add(current.ToString());
                    current.Clear();
                }
            }
            else
            {
                current.Append(c);
            }
        }
        if (current.Length > 0)
        {
            args.Add(current.ToString());
        }
        return args;
    }

    // An owner still running has no bound. One that ended can only have left what started before it ended; a start the OS would not say
    // is accepted where the evidence is weak anyway (the folder and command line rules, which the node ends only with a known start, and only in a landed flight's plane) and refused where a process could be ended.
    private static bool StartedBeforeEnd(Owner owner, DateTimeOffset? start, bool unknownCounts) =>
        owner.EndedAt is not { } ended || (start is { } at ? at <= ended + ProcessIdentity.Tolerance : unknownCounts);

    private static string Normalize(string path) => path.Replace('/', '\\').TrimEnd('\\');

    // The folder appears in the text, ending at a boundary (so a folder "plane" is not found in "plane2").
    private static bool Mentions(string? text, string normalFolder)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }
        var haystack = text.Replace('/', '\\');
        for (var at = haystack.IndexOf(normalFolder, StringComparison.OrdinalIgnoreCase); at >= 0; at = haystack.IndexOf(normalFolder, at + 1, StringComparison.OrdinalIgnoreCase))
        {
            var end = at + normalFolder.Length;
            if (end == haystack.Length || haystack[end] is '\\' or '"' or '\'' or ' ' or ';' or ',')
            {
                return true;
            }
        }
        return false;
    }

    private static string Describe(TimeSpan span) =>
        span.TotalHours >= 1 ? $"{(int)span.TotalHours} h {span.Minutes} min"
        : span.TotalMinutes >= 1 ? $"{(int)span.TotalMinutes} min"
        : $"{(int)span.TotalSeconds} s";
}
