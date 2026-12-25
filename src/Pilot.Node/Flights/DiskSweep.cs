using Pilot.Contracts;
using Pilot.Node.Sessions;

namespace Pilot.Node.Flights;

/// <summary>
/// Deletes what jobs and probes leave on disk (pilot #711): the <c>tmp</c> folder of a job (<c>~/.claude/jobs/&lt;id&gt;/tmp</c>)
/// once its session has ended in a flight that landed, or once nothing in it was written for <see cref="ScratchDays"/>; and
/// <c>p2o-*</c> probe outputs in the temp folder older than <see cref="ProbeAge"/>. Only <c>tmp</c> goes: a job's
/// <c>state.json</c> and timeline stay, and no job whose session is live is touched. Under the same rule it deletes the
/// scratch Claude Code keeps in <c>&lt;temp&gt;/claude</c> (<see cref="SessionScratch"/>) of ended sessions pilot started,
/// and of no others (#2146). A sweep that freed something says so on one Handled card, the size counted by unique bytes
/// (<see cref="DiskUsage"/>). Scratch there that it does not delete, a person's own included, the disk-low card only names.
/// </summary>
public sealed class DiskSweep(string jobsFolder, string tempFolder, NodeState state, TimeProvider time) : BackgroundService
{
    /// <summary>What the Handled card is.</summary>
    public const string Kind = "disk-swept";

    /// <summary>How often the node sweeps.</summary>
    public TimeSpan Interval { get; init; } = TimeSpan.FromMinutes(30);

    /// <summary>How many days scratch may sit before it goes whatever its session was; read at each sweep, so a saved setting is in force at once.</summary>
    public Func<int> ScratchDays { get; init; } = () => NodeSettings.DefaultScratchDays;

    /// <summary>How old a <c>p2o-*</c> folder in the temp folder is before it goes.</summary>
    public TimeSpan ProbeAge { get; init; } = TimeSpan.FromDays(1);

    /// <summary>The folder of the per-session MCP configs that hold a token (<see cref="SessionMcpConfig.SessionsFolder"/>); null sweeps none.</summary>
    public string? McpSessionsFolder { get; init; }

    /// <summary>The node's own jobs folder (logs and <c>&lt;id&gt;.artifacts</c>): artifact folders in it older than the scratch days go whether or not the job still has a row (#2038); null looks only at jobs in the state.</summary>
    public string? JobLogsFolder { get; init; }

    /// <summary>Drops the endpoint's kept rows (<c>mcp-streams.json</c>) of every name not in the set; null keeps them all.</summary>
    public Func<IReadOnlySet<string>, int>? PruneMcpStreams { get; init; }

    /// <summary>A token config younger than this is kept even with no row yet: <c>WithMcp</c> writes it before the tracker lists the session.</summary>
    public static readonly TimeSpan McpConfigGrace = TimeSpan.FromHours(1);

    /// <summary>The sessions the node started; without it and <see cref="Profile"/> nothing in <c>&lt;temp&gt;/claude</c> is deleted.</summary>
    public SessionLedger? Ledger { get; init; }

    /// <summary>Claude Code's profile, whose transcripts name the owner of an <c>s/&lt;digits&gt;</c> scratch folder.</summary>
    public ClaudeProfile? Profile { get; init; }

    private readonly SessionScratch _sessionScratch = new();

    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        while (!stopping.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(Interval, time, stopping);
                await SweepAsync(stopping);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                return;
            }
            catch (Exception)
            {
                // One bad sweep is no reason to stop sweeping: the next one looks again.
            }
        }
    }

    /// <summary>One sweep; returns how many job scratch folders and probe folders it removed and the unique bytes it freed.</summary>
    public async Task<(int Scratch, int Probes, long Bytes)> SweepAsync(CancellationToken cancellationToken = default)
    {
        var now = time.GetUtcNow();
        var sessions = state.Sessions();
        var landed = state.Flights().Where(f => f.State == FlightState.Landed).Select(f => f.Code).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // A job folder is named by the session id current when it started, so every id a row ever had counts (a resume only replaces SessionId).
        var live = sessions.Where(s => s.State is not (SessionState.Ended or SessionState.Failed)).SelectMany(JobFolderNames).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var done = sessions
            .Where(s => s.State is SessionState.Ended or SessionState.Failed && s.Flight is { } code && landed.Contains(code))
            .SelectMany(JobFolderNames).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var cutoff = now - TimeSpan.FromDays(Math.Max(1, ScratchDays()));
        int scratch = 0, probes = 0;
        long bytes = 0;

        foreach (var job in Safe(() => Directory.EnumerateDirectories(jobsFolder)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var id = Path.GetFileName(job);
            var tmp = Path.Combine(job, "tmp");
            if (live.Contains(id) || !Directory.Exists(tmp))
            {
                continue;
            }
            if (done.Contains(id) || Newest(tmp) < cutoff)
            {
                Remove(tmp, ref scratch, ref bytes);
            }
        }

        var (sessionFolders, sessionBytes) = SweepSessionScratch(sessions, landed, cutoff, cancellationToken);
        bytes += sessionBytes;

        // A job's artifacts go with its log: once it ended longer ago than the scratch days. Found by the folder, not by a row in the state:
        // an ended job leaves the state after forget-ended-after (#2038), which may be sooner than the scratch days, and its folder stays.
        var localJobs = state.LocalJobs();
        var running = localJobs.Where(j => j.State is JobState.Queued or JobState.Running).Select(j => j.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        const string ArtifactsSuffix = ".artifacts";
        var artifactFolders = localJobs.Where(j => j.EndedAt is { } ended && ended < cutoff && j.State is not (JobState.Queued or JobState.Running))
            .Select(JobRunner.ArtifactsOf).Where(Directory.Exists);
        if (JobLogsFolder is { } logs)
        {
            artifactFolders = artifactFolders.Concat(Safe(() => Directory.EnumerateDirectories(logs, "*" + ArtifactsSuffix)).Where(d => Newest(d) < cutoff));
        }
        foreach (var dir in artifactFolders.Distinct(StringComparer.OrdinalIgnoreCase).ToList())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var id = Path.GetFileName(dir)[..^ArtifactsSuffix.Length];
            if (running.Contains(id))
            {
                continue;
            }
            var size = DiskUsage.UniqueBytes(dir);
            JobArtifacts.Sweep(dir);
            if (!Directory.Exists(dir))
            {
                bytes += size;
            }
        }

        PruneMcpConfigs(sessions);
        PruneMcpStreams?.Invoke(sessions.Select(s => s.Name).ToHashSet(StringComparer.Ordinal));

        var (obj, artifacts, objBytes) = SweepObjFolders(sessions);
        bytes += objBytes;

        var probeCutoff = now - ProbeAge;
        foreach (var probe in Safe(() => Directory.EnumerateDirectories(tempFolder, "p2o-*")))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Newest(probe) < probeCutoff)
            {
                Remove(probe, ref probes, ref bytes);
            }
        }

        if (scratch + probes + obj + artifacts + sessionFolders > 0)
        {
            var sessionDetail = sessionFolders > 0 ? $", {sessionFolders} scratch folders of ended pilot sessions in the temp folder's claude" : "";
            var objDetail = obj > 0 ? $", {obj} obj folders in planes whose legs are done and idle (bin kept)" : "";
            var artifactsDetail = artifacts > 0
                ? $", {artifacts} artifacts folders in planes whose legs are done and idle (artifacts/obj, and the artifacts/bin of sibling projects that do not live in the plane; the bin of the plane's own projects kept)"
                : "";
            state.RaiseCard(CardBin.Handled, Kind, Verbs.NodeTarget,
                $"The disk sweep freed {Size(bytes)}",
                $"Deleted {scratch} job scratch folders (jobs/<id>/tmp of landed flights' ended sessions, or older than the scratch-days setting) and {probes} p2o-* probe folders older than a day{sessionDetail}{objDetail}{artifactsDetail}; {Size(bytes)} by unique bytes. state.json and the timeline of each job stay.");
        }

        var reclaimable = new List<(string Name, string Path)>();
        await SweepWorktreesAsync(sessions, reclaimable, cancellationToken);
        RetryLandedPlanes(sessions, reclaimable);
        RingDisk(reclaimable, cancellationToken);
        return (scratch, probes, bytes);
    }

    /// <summary>
    /// Deletes <c>mcp-sessions/&lt;name&gt;-*.json</c> once no session row of that name is left (#1385): each holds a token. A
    /// resume whose recorded config is gone writes it again first (<see cref="ClaudeWorkerLauncher.RestoreMcpConfig"/>). A file written within
    /// <see cref="McpConfigGrace"/> stays. Returns how many went.
    /// </summary>
    public int PruneMcpConfigs(IReadOnlyList<SessionRow> sessions)
    {
        if (McpSessionsFolder is not { Length: > 0 } folder)
        {
            return 0;
        }
        var prefixes = sessions.Select(s => SessionMcpConfig.FilePrefix(s.Name)).ToList();
        var removed = 0;
        foreach (var file in Safe(() => Directory.EnumerateFiles(folder, "*.json")))
        {
            var name = Path.GetFileName(file);
            if (prefixes.Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase))
                || time.GetUtcNow() - new DateTimeOffset(File.GetLastWriteTimeUtc(file), TimeSpan.Zero) < McpConfigGrace)
            {
                continue;
            }
            try
            {
                File.Delete(file);
                removed++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
        return removed;
    }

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

    // The scratch in <temp>/claude of sessions pilot started and that ended: every owner of a folder has to be one, and a
    // session the ledger does not know is a person's, whose scratch is never deleted.
    private (int Folders, long Bytes) SweepSessionScratch(IReadOnlyList<SessionRow> sessions, HashSet<string> landed, DateTimeOffset cutoff, CancellationToken cancellationToken)
    {
        int folders = 0;
        long bytes = 0;
        if (Ledger is not { } ledger || Profile is not { } profile)
        {
            return (folders, bytes);
        }
        var live = sessions.Where(s => s.State is not (SessionState.Ended or SessionState.Failed)).SelectMany(JobFolderNames).ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool Live(string id) => live.Contains(id[..Math.Min(8, id.Length)]);
        foreach (var folder in _sessionScratch.Find(tempFolder, profile, cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var owners = new List<SessionLedgerEntry>();
            foreach (var id in folder.Owners)
            {
                if (!Live(id) && ledger.Find([id]) is { EndReason: not null, ResumeMark: null } entry
                    && entry.StartReason != SessionStartReasons.BeforeLedger && !entry.SessionIds.Any(Live))
                {
                    owners.Add(entry);
                }
            }
            // With a transcript unread, the owners read may not be all of them.
            if (folder.OwnersUnread || owners.Count == 0 || owners.Count != folder.Owners.Count)
            {
                continue;
            }
            // Last, as it walks the folder: a landed flight's scratch goes at once, any other once it is old.
            if (owners.All(e => e.Flight is { } code && landed.Contains(code)) || Newest(folder.Path) < cutoff)
            {
                Remove(folder.Path, ref folders, ref bytes);
            }
        }
        return (folders, bytes);
    }

    // The last done leg's FinishedAt a plane was swept for: a plane is swept once per finished leg.
    private readonly Dictionary<string, DateTimeOffset> _objSwept = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// A flight not landed with a leg done, none flying, no live session and no queued or running job inside its plane loses
    /// every <c>obj</c> folder under it (rebuilt on demand); bin stays for the next leg or the review. It also loses what a
    /// node job built into the plane's <c>artifacts</c> folder (<see cref="PlaneOutput"/>): <c>artifacts/obj</c> whole, and the
    /// <c>artifacts/bin/&lt;Project&gt;</c> of every project that does not live in the plane (a sibling clone's output, which no
    /// project file in the plane names); the bin of the plane's own projects stays like any other bin. Reparse points and
    /// <c>.git</c> are not entered. Returns the obj folders and the artifacts folders removed and the unique bytes freed.
    /// </summary>
    private (int Obj, int Artifacts, long Bytes) SweepObjFolders(IReadOnlyList<SessionRow> sessions)
    {
        int folders = 0, artifactFolders = 0;
        long bytes = 0;
        var liveCwds = sessions.Where(s => s.State is not (SessionState.Ended or SessionState.Failed)).Select(s => s.Cwd).Where(c => !string.IsNullOrEmpty(c)).ToList();
        var jobCwds = state.LocalJobs().Where(j => j.State is JobState.Running or JobState.Queued).Select(j => j.Cwd).Where(c => !string.IsNullOrEmpty(c)).ToList();
        foreach (var flight in state.Flights().Where(f => f.State != FlightState.Landed && !string.IsNullOrEmpty(f.Worktree)))
        {
            try
            {
                var legs = state.Legs(flight.Code);
                if (legs.Length == 0 || legs.Any(l => l.State == LegState.Flying) || !legs.Any(l => l.State == LegState.Done)
                    || liveCwds.Any(c => Inside(flight.Worktree, c)) || jobCwds.Any(c => Inside(flight.Worktree, c))
                    || !Directory.Exists(flight.Worktree))
                {
                    continue;
                }
                var finished = legs.Where(l => l.State == LegState.Done).Max(l => l.FinishedAt ?? DateTimeOffset.MinValue);
                if (_objSwept.TryGetValue(flight.Worktree, out var seen) && seen >= finished)
                {
                    continue;
                }
                var allGone = true;
                var (objs, projects) = Scan(flight.Worktree);
                foreach (var obj in objs)
                {
                    var size = DiskUsage.UniqueBytes(obj);
                    if (RemovalQueue.TryDelete(obj, out _))
                    {
                        folders++;
                        bytes += size;
                    }
                    else
                    {
                        allGone = false;
                    }
                }
                foreach (var artifact in ArtifactsFolders(flight.Worktree, projects))
                {
                    var size = DiskUsage.UniqueBytes(artifact);
                    if (RemovalQueue.TryDelete(artifact, out _))
                    {
                        artifactFolders++;
                        bytes += size;
                    }
                    else
                    {
                        allGone = false;
                    }
                }
                if (allGone)
                {
                    _objSwept[flight.Worktree] = finished;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                // Left for the next sweep.
            }
        }
        return (folders, artifactFolders, bytes);
    }

    private const string ArtifactsFolder = "artifacts";

    private static bool IsReparsePoint(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    /// <summary>
    /// Walks a plane for the <c>obj</c> folders with a project file beside them, and for the names of the projects that live in
    /// it (a <c>*proj</c> file's name without its extension, which is the <c>&lt;Project&gt;</c> folder MSBuild's artifacts layout
    /// gives it). The plane's own <c>artifacts</c> folder is not walked: <see cref="ArtifactsFolders"/> reads it, and no project
    /// that counts lives inside it.
    /// </summary>
    private static (List<string> Objs, HashSet<string> Projects) Scan(string root)
    {
        var found = new List<string>();
        var projects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var dir = pending.Pop();
            var projectFiles = Safe(() => Directory.EnumerateFiles(dir, "*proj"))
                .Where(f => Path.GetExtension(f).EndsWith("proj", StringComparison.OrdinalIgnoreCase)).ToList();
            foreach (var file in projectFiles)
            {
                projects.Add(Path.GetFileNameWithoutExtension(file));
            }
            foreach (var sub in Safe(() => Directory.EnumerateDirectories(dir)))
            {
                var name = Path.GetFileName(sub);
                if (name.Equals(".git", StringComparison.OrdinalIgnoreCase)
                    || (dir == root && name.Equals(ArtifactsFolder, StringComparison.OrdinalIgnoreCase))
                    || IsReparsePoint(sub))
                {
                    continue;
                }
                if (name.Equals("obj", StringComparison.OrdinalIgnoreCase))
                {
                    // Build output only: a project file sits beside it. A tracked folder of model files named obj stays.
                    if (projectFiles.Count > 0)
                    {
                        found.Add(sub);
                    }
                    else
                    {
                        pending.Push(sub);
                    }
                }
                else
                {
                    pending.Push(sub);
                }
            }
        }
        return (found, projects);
    }

    /// <summary>
    /// What a node job built under <c>&lt;plane&gt;/artifacts</c> that is not kept: <c>artifacts/obj</c> whole, and each
    /// <c>artifacts/bin/&lt;Project&gt;</c> whose project is not in <paramref name="projects"/> (a sibling clone's output; its
    /// project file sits in the sibling, not here). No project file sits beside either, so <see cref="Scan"/> never finds them.
    /// Reparse points are not entered.
    /// </summary>
    private static List<string> ArtifactsFolders(string plane, HashSet<string> projects)
    {
        var found = new List<string>();
        var artifacts = Path.Combine(plane, ArtifactsFolder);
        if (!Directory.Exists(artifacts) || IsReparsePoint(artifacts))
        {
            return found;
        }
        var obj = Path.Combine(artifacts, "obj");
        if (Directory.Exists(obj) && !IsReparsePoint(obj))
        {
            found.Add(obj);
        }
        var bin = Path.Combine(artifacts, "bin");
        if (Directory.Exists(bin) && !IsReparsePoint(bin))
        {
            foreach (var project in Safe(() => Directory.EnumerateDirectories(bin)))
            {
                if (!projects.Contains(Path.GetFileName(project)) && !IsReparsePoint(project))
                {
                    found.Add(project);
                }
            }
        }
        return found;
    }

    /// <summary>The repo folders whose <c>.claude/worktrees</c> the sweep looks in; none (no worktree pass) unless set.</summary>
    public Func<IReadOnlyList<string>> Repos { get; init; } = () => [];

    /// <summary>Lists, checks and removes worktrees; the worktree pass is skipped without it.</summary>
    public Planes? Planes { get; init; }

    /// <summary>Reads a branch's PR; the worktree pass is skipped without it.</summary>
    public IGitHub? GitHub { get; init; }

    /// <summary>Where a held folder waits for the node's next start.</summary>
    public RemovalQueue? Queue { get; init; }

    /// <summary>Free gigabytes on the repos' drive below which the sweep rings; read at each sweep.</summary>
    public Func<int> DiskAlertGb { get; init; } = () => NodeSettings.DefaultDiskAlertGb;

    /// <summary>Free and total bytes and the name of the drive holding a path (a seam for tests).</summary>
    public Func<string, (long Free, long Total, string Name)?> FreeSpace { get; init; } = DiskUsage.FreeSpace;

    /// <summary>What a worktree the sweep removed is.</summary>
    public const string WorktreeRemovedKind = "worktree-removed";

    /// <summary>What a worktree left because it holds changes is.</summary>
    public const string WorktreeDirtyKind = "worktree-dirty";

    /// <summary>What low free space is.</summary>
    public const string DiskLowKind = "disk-low";

    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static string Norm(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static bool Same(string a, string b) => string.Equals(Norm(a), Norm(b), PathComparison);

    private static bool Inside(string folder, string path) =>
        Norm(path).StartsWith(Norm(folder) + Path.DirectorySeparatorChar, PathComparison) || Same(folder, path);

    private async Task SweepWorktreesAsync(IReadOnlyList<SessionRow> sessions, List<(string Name, string Path)> reclaimable, CancellationToken cancellationToken)
    {
        if (Planes is null || GitHub is null)
        {
            return;
        }
        var kept = state.Flights().Select(f => f.Worktree).Where(w => !string.IsNullOrEmpty(w))
            .Concat(state.PrReviews().SelectMany(r => new[] { r.Worktree, r.FixWorktree }).OfType<string>()).ToList();
        var liveCwds = sessions.Where(s => s.State is not (SessionState.Ended or SessionState.Failed)).Select(s => s.Cwd).Where(c => !string.IsNullOrEmpty(c)).ToList();
        foreach (var repo in Repos())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var root = Path.Combine(repo, ".claude", "worktrees");
            IReadOnlyList<WorktreeEntry>? listed;
            try
            {
                if (!Directory.Exists(repo) || !Directory.Exists(root))
                {
                    continue;
                }
                listed = await Planes.WorktreesAsync(repo, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                continue;
            }
            foreach (var entry in listed ?? [])
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    await SweepWorktreeAsync(repo, root, entry, kept, liveCwds, reclaimable, cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // One row's git or gh failure leaves that worktree for the next sweep.
                }
            }
        }
    }

    private async Task SweepWorktreeAsync(string repo, string root, WorktreeEntry entry, List<string> kept, List<string> liveCwds, List<(string Name, string Path)> reclaimable, CancellationToken cancellationToken)
    {
        if (Planes is not { } planes || GitHub is not { } github)
        {
            return;
        }
        if (entry.Branch is not { Length: > 0 } branch || entry.Prunable
            || Path.GetDirectoryName(Norm(entry.Path)) is not { } parent || !Same(parent, root)
            || kept.Any(k => Same(k, entry.Path))
            || System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(Norm(entry.Path)), @"^b\d+$")
            || liveCwds.Any(c => Inside(entry.Path, c))
            || !Directory.Exists(entry.Path))
        {
            return;
        }
        if (Queue?.Contains(entry.Path) == true)
        {
            // Held when it was removed: try again each sweep; the queue drops the entry once the folder is gone.
            if (Queue.TryOne(entry.Path))
            {
                state.CloseCardsAbout(entry.Path, "the folder is gone", WorktreeDirtyKind);
            }
            else
            {
                reclaimable.Add(($"worktree {Path.GetFileName(Norm(entry.Path))} (held)", entry.Path));
            }
            return;
        }
        var pr = await github.PullRequestAsync(repo, branch, cancellationToken);
        if (pr is null || !(string.Equals(pr.State, "MERGED", StringComparison.OrdinalIgnoreCase) || string.Equals(pr.State, "CLOSED", StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }
        var name = Path.GetFileName(Norm(entry.Path));
        var size = DiskUsage.UniqueBytes(entry.Path);
        if (await planes.IsDirtyAsync(entry.Path, cancellationToken) is not { } dirty)
        {
            return;
        }
        if (dirty)
        {
            reclaimable.Add(($"worktree {name} (holds changes)", entry.Path));
            // A Handled line, not For you: there is nothing to press (the review of #797), and the folder is kept, which is safe. The
            // disk-low card lists it among the items to reclaim when space runs short. Said once per folder, not on every sweep; an
            // older node's open For-you card about it is closed.
            state.CloseCardsAbout(entry.Path, "kept worktrees are a Handled line now", WorktreeDirtyKind);
            if (state.Cards().Any(c => c.Kind == WorktreeDirtyKind && c.Subject == entry.Path && c.Bin == CardBin.Handled))
            {
                return;
            }
            state.RaiseCard(CardBin.Handled, WorktreeDirtyKind, entry.Path,
                $"Kept worktree {name}: it has changes not committed",
                $"{entry.Path} on branch {branch}: PR #{pr.Number} is {pr.State.ToLowerInvariant()}, so the disk sweep would remove it, but it holds changes not committed ({Size(size)} by unique bytes). Commit or discard them by hand and the next sweep removes it.");
            return;
        }
        var held = await planes.RemoveAsync(repo, entry.Path, cancellationToken);
        if (held is not null)
        {
            Queue?.Add(entry.Path, RemovalQueue.PlaneKind, branch, held);
            reclaimable.Add(($"worktree {name} (held)", entry.Path));
        }
        else
        {
            state.CloseCardsAbout(entry.Path, "the folder is gone", WorktreeDirtyKind);
        }
        state.RaiseCard(CardBin.Handled, WorktreeRemovedKind, entry.Path,
            $"Removed worktree {name}: PR #{pr.Number} is {pr.State.ToLowerInvariant()}, {Size(size)}{(held is null ? "" : ", folder held and queued for the next start")}",
            $"{entry.Path} on branch {branch} was clean and its PR #{pr.Number} {pr.State.ToLowerInvariant()}; the worktree is removed and the branch kept. {Size(size)} by unique bytes.{(held is null ? "" : " " + held)}");
    }

    private void RetryLandedPlanes(IReadOnlyList<SessionRow> sessions, List<(string Name, string Path)> reclaimable)
    {
        if (Queue is null)
        {
            return;
        }
        var liveCwds = sessions.Where(s => s.State is not (SessionState.Ended or SessionState.Failed)).Select(s => s.Cwd).Where(c => !string.IsNullOrEmpty(c)).ToList();
        foreach (var flight in state.Flights().Where(f => f.State == FlightState.Landed && !string.IsNullOrEmpty(f.Worktree)))
        {
            try
            {
                if (!Directory.Exists(flight.Worktree) || liveCwds.Any(c => Inside(flight.Worktree, c)))
                {
                    continue;
                }
                var gone = Queue.Contains(flight.Worktree)
                    ? Queue.TryOne(flight.Worktree)
                    : RemovalQueue.TryDelete(flight.Worktree, out var why) || QueueHeld(flight, why);
                if (gone)
                {
                    state.CloseCardsAbout(Verbs.FlightTarget(flight.Code), "the plane folder is gone", "plane-left");
                }
                else
                {
                    reclaimable.Add(($"landed plane {flight.Code}", flight.Worktree));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                // Left for the next sweep.
            }
        }
    }

    // Queues a plane that could not be deleted; always false, so the caller reads "still there".
    private bool QueueHeld(FlightRow flight, string why)
    {
        Queue?.Add(flight.Worktree, RemovalQueue.PlaneKind, flight.Code, why);
        return false;
    }

    /// <summary>
    /// The idle-time maintenance sweep's last run (PIL1102), read when the disk-low card is made: a null function means the node has no
    /// sweep wired and the card says nothing of it; a function that returns null means no run yet.
    /// </summary>
    public Func<MaintenanceRun?>? LastMaintenance { get; init; }

    /// <summary>The sentence the disk-low card says of the last maintenance run: when, what each step freed, what it could not touch; or that none ran yet.</summary>
    public static string MaintenanceSentence(MaintenanceRun? last)
    {
        if (last is null)
        {
            return "No maintenance run yet; 'pilot node maintenance --dry-run' shows what one would free.";
        }
        var steps = string.Join(", ", last.Steps.Select(s => $"{s.Name} {IdleMaintenance.Gb(s.Bytes)}"));
        var untouched = last.Untouched is { } u ? $" Could not touch: {u}." : " Nothing was left untouched.";
        return $"Last maintenance run {last.At.UtcDateTime:yyyy-MM-dd HH:mm} UTC freed {IdleMaintenance.Gb(last.Bytes)}{(steps.Length > 0 ? $" ({steps})" : "")}.{untouched}";
    }

    /// <summary>The size an item must reach to be named as reclaimable on the disk-low card: 1 GB unless a test says less.</summary>
    public long BigItem { get; init; } = 1L << 30;

    /// <summary>The free size at which a disk-low card closes: the alert plus a margin of a tenth of it, at least 1 GB (a 14.0 GB alert closes at 15.4 GB).</summary>
    public static long CloseMark(long threshold) => threshold + Math.Max(threshold / 10, 1L << 30);

    /// <summary>How long after the node closed a disk-low card a dip below the alert opens that same card again. Its own knob: a person's dismissal hold (<see cref="NodeState.DismissalHolds"/>) is a different rule.</summary>
    public TimeSpan ReopenWithin { get; init; } = DefaultReopenWithin;

    /// <summary>The default of <see cref="ReopenWithin"/>; the card retention sweep (#2038) keeps a closed card at least this long.</summary>
    public static readonly TimeSpan DefaultReopenWithin = TimeSpan.FromDays(1);

    // How long a folder whose owner has no row must have been left alone before it counts as an ended session's: ended rows leave
    // the state after a day, so a session with none may just not be listed yet.
    private static readonly TimeSpan NoRowQuiet = TimeSpan.FromDays(1);

    private const string ByHand = "The node never deletes the scratch of a session you started, so look inside and delete the folder by hand.";

    private void RingDisk(List<(string Name, string Path)> items, CancellationToken cancellationToken)
    {
        var probe = Repos().FirstOrDefault(Directory.Exists) ?? jobsFolder;
        if (FreeSpace(probe) is not { } space)
        {
            return;
        }
        var threshold = Math.Max(1, DiskAlertGb()) * (1L << 30);
        var mark = CloseMark(threshold);
        if (space.Free >= mark)
        {
            state.CloseCardsAbout(space.Name, $"free space is back above {Size(mark)} (the alert plus a margin)", DiskLowKind);
            return;
        }
        if (space.Free >= threshold)
        {
            // Between the alert and the mark: an open card stays as it is and none is raised, so a drive hovering at the alert does not ring again.
            return;
        }
        var earlier = state.CardsOf(DiskLowKind, space.Name);
        var now = time.GetUtcNow();
        // A person's dismissal holds for the day whatever the free size in the title: a card dismissed before the stable cause existed was
        // kept by its title (which carried the size), so the cause match alone would let it ring once more (R1.3).
        // It is a dismissal of this alert only: a changed alert is a new cause (R2.1), so the cause must match; a legacy card (no cause stored, so the cause is
        // its title) is matched by the alert its title names.
        var cause = $"{space.Name} below {Size(threshold)}";
        if (earlier.Any(c => NodeState.IsPersonsDismissal(c) && c.ClosedAt is { } dismissedAt && now - dismissedAt < state.DismissalHolds
            && (c.Cause is { } dismissedCause && dismissedCause != c.Title ? dismissedCause == cause : c.Title.EndsWith($"below the {Size(threshold)} alert", StringComparison.Ordinal))))
        {
            return;
        }
        // Sized only now: unique bytes cost a file open each, so a pass with free space in hand, or a shortage the person dismissed, skips it.
        var reclaimable = items.Select(i => (i.Name, i.Path, Bytes: DiskUsage.UniqueBytes(i.Path), ByHand: false)).ToList();
        foreach (var job in Safe(() => Directory.EnumerateDirectories(jobsFolder)))
        {
            var tmp = Path.Combine(job, "tmp");
            if (Directory.Exists(tmp))
            {
                reclaimable.Add(($"job scratch {Path.GetFileName(job)}", tmp, DiskUsage.UniqueBytes(tmp), false));
            }
        }
        var (scratch, unread, leftOut) = EndedSessionScratch(space.Name, cancellationToken);
        reclaimable.AddRange(scratch);
        // Only what would free real space is a finding (#797 rule 8): a list of items of a few bytes is no answer.
        var top = reclaimable.Where(r => r.Bytes >= BigItem).OrderByDescending(r => r.Bytes).Take(5).ToList();
        const string notAllRead = "the temp folder's claude could not be read in full (a folder or a session's transcript)";
        var nothing = unread ? $"Nothing big found to reclaim, but {notAllRead}, so what it holds is not all counted."
            : leftOut ? "Nothing big to reclaim here yet: the temp folder's claude holds big scratch of sessions still running or written too recently to count as ended, which is not listed."
            : "Nothing big to reclaim here: the space is used outside pilot.";
        var missed = unread ? $" The list may miss some: {notAllRead}." : "";
        // The first line names the items, the detail names the same ones with their paths.
        string Listed(bool paths) => top.Count == 0
            ? nothing
            : $"Biggest items to reclaim, by unique bytes: {string.Join("; ", top.Select(r => $"{r.Name} {Size(r.Bytes)}{(paths ? $" ({r.Path})" : "")}"))}.{missed}";
        var byHand = top.Any(r => r.ByHand) ? " " + ByHand : "";
        var maintenance = LastMaintenance is { } last ? " " + MaintenanceSentence(last()) : "";
        var title = $"Drive {space.Name} has {Size(space.Free)} free, below the {Size(threshold)} alert";
        var detail = $"{space.Name} has {Size(space.Free)} free of {Size(space.Total)}; the alert is {Size(threshold)} (setting disk-alert-gb). {Listed(true)}{byHand}{maintenance}";
        // The one thing the node can do on the person's word: the alert itself. Freeing space is by hand, and the panel's Dismiss
        // already says "I have seen it": no second button says it again (the review of #797).
        CardChoice[] choices = [new CardChoice { Label = "Lower the disk alert", Verb = Verbs.Set, Target = Verbs.NodeTarget, Args = [NodeSettings.DiskAlertGbKey], AsksFor = "The new alert, in GB" }];
        var summary = $"Free some space on {space.Name}, or lower the alert. {Listed(false)}";
        if (!earlier.Any(c => c.State == CardState.Open)
            && earlier.FirstOrDefault() is { State: CardState.Closed, ClosedBy: "node", ClosedAt: { } closed } card
            && now - closed < ReopenWithin
            && state.ReopenCardAs(card.Id, title, detail, choices, summary, "node", "the same shortage",
                $"Free space on {space.Name} went back above {Size(mark)} and fell below the {Size(threshold)} alert again, so this card is open again instead of a second one."))
        {
            // The node closed it within its window: the same shortage is back, so that card opens again (one event) instead of a second one.
            return;
        }
        state.RaiseCard(CardBin.ForYou, DiskLowKind, space.Name, title, detail, choices, summary: summary,
            // A stable cause: the title carries the free size, which changes, and a person's dismissal is kept by cause.
            cause: cause);
    }

    // The scratch in <temp>/claude of ended sessions that is big enough to name on the card, whether it could not all be read, and whether something
    // big was left out as still in use. Nothing is deleted here, and a folder a live session owns is never named.
    private (List<(string Name, string Path, long Bytes, bool ByHand)> Found, bool Unread, bool LeftOut) EndedSessionScratch(string drive, CancellationToken cancellationToken)
    {
        var found = new List<(string Name, string Path, long Bytes, bool ByHand)>();
        var root = Path.Combine(tempFolder, "claude");
        if (FreeSpace(root) is { } on && !string.Equals(on.Name, drive, PathComparison))
        {
            return (found, false, false);
        }
        if (Profile is not { } profile)
        {
            // Nobody can tell whose anything is, so what is there was not looked at.
            return (found, Path.Exists(root), false);
        }
        var folders = _sessionScratch.Find(tempFolder, profile, cancellationToken);
        var unread = _sessionScratch.Unread;
        var leftOut = false;
        var now = time.GetUtcNow();
        var sessions = state.Sessions();
        var live = sessions.Where(s => s.State is not (SessionState.Ended or SessionState.Failed)).SelectMany(JobFolderNames).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var ended = sessions.Where(s => s.State is SessionState.Ended or SessionState.Failed).SelectMany(JobFolderNames).ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool Live(string id) => live.Contains(id[..Math.Min(8, id.Length)]);
        foreach (var folder in folders)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var owners = folder.Owners.Select(id => (Id: id[..Math.Min(8, id.Length)], Entry: Ledger?.Find([id]))).ToList();
            var inUse = folder.Owners.Any(Live) || owners.Any(o => o.Entry is { ResumeMark: not null } || o.Entry?.SessionIds.Any(Live) == true);
            var measured = Measure(folder.Path);
            unread |= measured.Partial;
            if (!inUse && folder.OwnersUnread)
            {
                // An owner nobody read may be a live session, whose folder is never named.
                unread = true;
                continue;
            }
            // How long it must have been left alone: not at all when every owner is known to have ended.
            var quiet = owners.Count == 0 ? TimeSpan.FromDays(Math.Max(1, ScratchDays()))
                : owners.All(o => ended.Contains(o.Id) || o.Entry?.EndReason is not null) ? TimeSpan.Zero
                : NoRowQuiet;
            if (measured.Length < BigItem)
            {
                continue;
            }
            if (inUse || (quiet > TimeSpan.Zero && measured.Newest >= now - quiet))
            {
                leftOut = true;
                continue;
            }
            var (name, byHand) = ScratchName(owners);
            found.Add((measured.Partial ? name + " at least" : name, folder.Path, DiskUsage.UniqueBytes(folder.Path), byHand));
        }
        return (found, unread, leftOut);
    }

    // What the card calls a scratch folder, by its first owner: "your" unless pilot started every one of them. ByHand when it may be a
    // session the person started, which the node never deletes.
    private static (string Name, bool ByHand) ScratchName(List<(string Id, SessionLedgerEntry? Entry)> owners)
    {
        if (owners.Count == 0)
        {
            return ("scratch of a session not known", true);
        }
        var yours = owners.Where(o => o.Entry is not { } e || e.StartReason == SessionStartReasons.BeforeLedger).ToList();
        if (yours.Count > 0)
        {
            return ($"scratch of your ended session {yours[0].Id}", true);
        }
        return ($"scratch of ended session {(owners[0].Entry is { Name.Length: > 0 } entry ? entry.Name : owners[0].Id)}", false);
    }

    // The plain file lengths under a folder, as the directory listing gives them (no file opened, no link followed), and the newest
    // write in it. Partial says a folder in it could not be listed, so both are of what could be.
    private static (long Length, DateTimeOffset Newest, bool Partial) Measure(string folder)
    {
        long length = 0;
        var newest = DateTime.MinValue;
        var partial = false;
        var pending = new Stack<string>([folder]);
        while (pending.TryPop(out var current))
        {
            try
            {
                var written = Directory.GetLastWriteTimeUtc(current);
                newest = written > newest ? written : newest;
                foreach (var entry in new DirectoryInfo(current).EnumerateFileSystemInfos("*", OneFolderNoLinks))
                {
                    if (entry is FileInfo file)
                    {
                        length += file.Length;
                        newest = entry.LastWriteTimeUtc > newest ? entry.LastWriteTimeUtc : newest;
                    }
                    else
                    {
                        pending.Push(entry.FullName);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                partial = true;
            }
        }
        return (length, new DateTimeOffset(newest, TimeSpan.Zero), partial);
    }

    private static readonly EnumerationOptions OneFolderNoLinks = new() { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false };

    private static void Remove(string folder, ref int count, ref long bytes)
    {
        var size = DiskUsage.UniqueBytes(folder);
        if (RemovalQueue.TryDelete(folder, out _))
        {
            count++;
            bytes += size;
        }
    }

    // Every file and folder below, with no link or junction entered: what is behind one is not part of this folder.
    private static readonly EnumerationOptions BelowNotThroughLinks = new() { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false };

    // The newest write under a folder, the folder itself included.
    private static DateTimeOffset Newest(string folder)
    {
        var newest = Directory.GetLastWriteTimeUtc(folder);
        try
        {
            foreach (var entry in new DirectoryInfo(folder).EnumerateFileSystemInfos("*", BelowNotThroughLinks))
            {
                if (entry.LastWriteTimeUtc > newest)
                {
                    newest = entry.LastWriteTimeUtc;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Not readable now: what was seen so far stands.
        }
        return new DateTimeOffset(newest, TimeSpan.Zero);
    }

    private static IEnumerable<string> Safe(Func<IEnumerable<string>> list)
    {
        try
        {
            return [.. list()];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static string Size(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.0} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0.0} MB",
        >= 1L << 10 => $"{bytes / (double)(1L << 10):0.0} KB",
        _ => $"{bytes} B",
    };
}
