using System.Diagnostics;
using Pilot.Contracts;
using Pilot.Node.Flights;

namespace Pilot.Node.Sessions;

/// <summary>
/// Keeps a live <see cref="SessionRow"/> for every Claude Code session on this machine: polls <c>claude agents --json
/// --all</c>, follows each session's transcripts, and puts a row into <see cref="NodeState"/> only when it changed, so
/// the stream carries one delta per change and none for a row that stayed as it was. A session that is no longer
/// listed stays as <see cref="SessionState.Ended"/> for the retention, then goes.
/// </summary>
public sealed class SessionTracker : BackgroundService
{
    /// <summary>How often a changed client count is looked for while waiting out the interval (never longer than the interval itself).</summary>
    private static readonly TimeSpan Slice = TimeSpan.FromSeconds(1);

    /// <summary>How long a session found too old to list is left alone before its transcript is looked at again.</summary>
    private static readonly TimeSpan StaleRecheck = TimeSpan.FromMinutes(10);

    private readonly NodeState _state;
    private readonly IClaudeAgents _agents;
    private readonly SessionTrackerOptions _options;
    private readonly TaskCompletionSource _firstPoll = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Func<bool> _hasClients;
    private readonly TimeProvider _time;
    private readonly ILogger<SessionTracker> _logger;

    private readonly Dictionary<string, SessionRow> _rows = new Dictionary<string, SessionRow>(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _endedAt = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
    private readonly Dictionary<string, SessionTranscripts> _transcripts = new Dictionary<string, SessionTranscripts>(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _stale = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
    // The role the node gave each session it started (seen from a name that said so), by row id, with its machine prefix.
    private readonly Dictionary<string, (SessionRoleInfo Role, string? Prefix)> _given = new Dictionary<string, (SessionRoleInfo, string?)>(StringComparer.Ordinal);
    // The name each session is listed under, by row id: a row renamed away from the node's naming shows another one, but is resumed under this.
    private readonly Dictionary<string, string> _listedNames = new Dictionary<string, string>(StringComparer.Ordinal);
    private readonly Dictionary<string, string?> _repos =new Dictionary<string, string?>(StringComparer.Ordinal);

    // By row id: that a background row's session turned up listed under a new session id, which this tracker did not resume.
    private readonly Dictionary<string, string> _resumedAs = new Dictionary<string, string>(StringComparer.Ordinal);

    // By row id: rows the node stopped and saw gone, with why. Claude Code keeps a stopped session's last status ("busy") in the
    // listing with no process, which read as working for minutes (DE1, 2026-10-31); the row stays ended while it has no process.
    private readonly Dictionary<string, string> _stopped = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>Called once when a row first turns ended or failed on its own: the owner ids and why; drops the queued jobs they own.</summary>
    public Action<IReadOnlyCollection<string>, string>? DropJobs { get; set; }

    /// <summary>Whether the commander is replacing the reviewer with this row or session id (its jobs are kept for the replacement).</summary>
    public Func<string, bool>? IsBeingReplaced { get; set; }

    /// <summary>
    /// The node stopped row <paramref name="id"/> and its delivery saw the process gone: the row is ended now, with
    /// <paramref name="why"/>, and stays so while the listing gives its session no process. A resume that does clears it.
    /// </summary>
    public void MarkStopped(string id, string why)
    {
        _gate.Wait();
        try
        {
            _stopped[id] = why;
            if (!_resuming.ContainsKey(id))
            {
                _pids.TryRemove(id, out _);
            }
            Changed();
            if (_state.Sessions().FirstOrDefault(r => r.Id == id) is { } row)
            {
                _endedAt[id] = _time.GetUtcNow();
                Put(row with { State = SessionState.Ended, WaitingFor = null, EndedBecause = why });
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// How many ended rows one poll forgets at most. Each goes as an event of its own and has the open cards' choices read again, so a node that
    /// starts with thousands of old rows lets them go over its next polls rather than in one that holds the state.
    /// </summary>
    public const int MostForgottenPerPoll = 200;

    /// <summary>The pid the last listing gave row <paramref name="id"/>, or null when it has no process.</summary>
    public int? PidOf(string id) => _pids.TryGetValue(id, out var held) ? held.Pid : null;

    /// <summary>
    /// The process a listing taken now gives <paramref name="row"/>'s session, or null when it has none (#1206). Not the
    /// last poll's pid: after a stop that one may be gone and reused by another process, which a wait would take for the
    /// session. A listing that cannot be had falls back to the last poll's pid, so a resume still waits rather than guessing gone.
    /// The row is left as it is (it may be held by a resume); only the pid is read.
    /// </summary>
    public async Task<int?> PidNowAsync(SessionRow row, CancellationToken cancellationToken)
    {
        string text;
        try
        {
            text = await _agents.ListAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return PidOf(row.Id);
        }
        return ClaudeAgentsJson.Parse(text) is { } listed
            ? listed.FirstOrDefault(a => a.SessionId == row.SessionId && a.Pid is not null)?.Pid
            : PidOf(row.Id);
    }

    private static bool HasProcess(IReadOnlyList<ClaudeAgentRow> listed, string sessionId) =>
        listed.Any(a => a.SessionId == sessionId && a.Pid is not null);

    // A resumed session continues under a new session id; its row keeps its id and follows it there. By session id:
    // the row each copy belongs to, and the ids it left behind, whose listed rows are not sessions of their own.
    private readonly Dictionary<string, string> _rowOf = new Dictionary<string, string>(StringComparer.Ordinal);
    private readonly HashSet<string> _superseded = new HashSet<string>(StringComparer.Ordinal);

    // The rows being resumed now, with the name and folder their copy will be listed under: left alone until it is.
    private readonly Dictionary<string, (string? Name, string Cwd)> _resuming = new Dictionary<string, (string? Name, string Cwd)>(StringComparer.Ordinal);

    // One poll, or one change of who is resumed, at a time: the node's own loop and a say both poll.
    private readonly SemaphoreSlim _gate = new SemaphoreSlim(1, 1);
    private bool _failing;

    private volatile bool _kicked;

    /// <summary>
    /// Told when a session's row turns ended or failed, and again when the row is forgotten: what the node keeps for the session alone
    /// (its transcript readers, its MCP server) goes then, not when the row ages out. Called under the tracker's gate, so it only drops.
    /// </summary>
    public Action<SessionRow>? SessionGone { get; init; }

    /// <summary>The hooks sessions post: a row follows its session's latest one while the session runs.</summary>
    public HookBook Hooks { get; init; } = new();

    /// <summary>Claude Code's record of a background job by its short id (state.json); null reads none. Read only for a row with no process, to tell an end by design from a crash.</summary>
    public Func<string, ClaudeJobRecord?> JobRecord { get; init; } = _ => null;

    // A job with no process does not change its record again: read once, kept by short id (a poll would otherwise read every ended job's file).
    private readonly Dictionary<string, ClaudeJobRecord> _jobRecords = new Dictionary<string, ClaudeJobRecord>(StringComparer.Ordinal);

    private ClaudeJobRecord? JobRecordOf(ClaudeAgentRow agent)
    {
        if (agent.Pid is not null || agent.Kind != "background")
        {
            // Running (again): what it left when it last ended is stale by its next end.
            _jobRecords.Remove(agent.ShortId);
            return null;
        }
        if (_jobRecords.TryGetValue(agent.ShortId, out var known))
        {
            return known;
        }
        var read = JobRecord(agent.ShortId);
        if (read is { TurnFinished: true } or { Failed: true })
        {
            _jobRecords[agent.ShortId] = read;
        }
        return read;
    }

    /// <summary>
    /// A live session's command line by pid (#1844), read for a background session this tracker has no row for, to see whether it
    /// continues a known row with <c>--resume</c>. The default is the OS read, uncapped; tests pass a fake. Null reads none.
    /// </summary>
    public Func<int, string?> CommandLineOf { get; init; } = ProcessDetails.ReadFullCommandLine;

    // Session ids of copies folded into a row during the poll under way (see Apply).
    private readonly HashSet<string> _foldedNow = new HashSet<string>(StringComparer.Ordinal);

    // By session id: the session its process's `--resume` names, or null for none (#1844). A line read is settled for good; an entry
    // goes when its row is forgotten.
    private readonly Dictionary<string, string?> _resumeNamed = new Dictionary<string, string?>(StringComparer.Ordinal);

    // By session id: polls whose command-line read gave nothing (no pid yet, or the read failed). Such a session is read again on later
    // polls, though it has a row of its own by then, until a read gives a line or ResumeReadTries is spent (#1844).
    private readonly Dictionary<string, int> _resumeUnread = new Dictionary<string, int>(StringComparer.Ordinal);

    /// <summary>How many polls a background session's command line is tried before a read that keeps failing is settled as no resume.</summary>
    internal const int ResumeReadTries = 5;

    /// <summary>The session ids whose command-line answer (or failed reads) the tracker keeps; for tests that it is pruned.</summary>
    internal IReadOnlyCollection<string> ResumeAnswersKept => [.. _resumeNamed.Keys, .. _resumeUnread.Keys];

    /// <summary>What sessions reported of their own state (<c>pilot session report</c>); preferred over the listing and transcripts while newest.</summary>
    public ReportBook Reports { get; init; } = new();

    /// <summary>The token ledger every message's usage goes into; null keeps none.</summary>
    public SpendLedger? Ledger { get; init; }

    /// <summary>What each session was started on, to check a live one against; null checks none.</summary>
    public StartOptionsBook? Starts { get; init; }

    /// <summary>The ledger of the sessions the node launched, which gives each of their rows its start and end reason; null keeps none.</summary>
    public SessionLedger? Launched { get; init; }

    /// <summary>Whether a session or row id is one of the node's watchtowers (known by id, not by name); null knows none.</summary>
    public Func<string, bool>? IsWatchtowerId { get; init; }

    /// <summary>
    /// Whether a session id is one the node runs itself as a stream session (the watchtower, <see cref="StreamSession"/>): the node
    /// publishes its row from the stream, so a listing of the same session (if Claude Code lists a print-mode process at all) is
    /// left out here, and never a second writer of the row.
    /// </summary>
    public Func<string, bool>? IsStreamSession { get; init; }

    /// <summary>Where a model or effort mismatch is said (the node's log, pilot #416); nothing for a tracker built without.</summary>
    public TextWriter Error { get; init; } = TextWriter.Null;

    // By row id: what each live session was found to run on that differs from its start, as last said once; and the rows to
    // resume as a copy on their recorded options because of it.
    private readonly Dictionary<string, string> _saidMismatch = new Dictionary<string, string>(StringComparer.Ordinal);
    private readonly HashSet<string> _mismatched = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>Whether the row's session runs on another model or effort than it was started on: its next wake carries its recorded options.</summary>
    public bool IsMismatched(string rowId)
    {
        lock (_mismatched)
        {
            return _mismatched.Contains(rowId);
        }
    }

    private void CheckModels()
    {
        if (Starts is null)
        {
            return;
        }
        foreach (var (id, row) in _rows)
        {
            string? found = null;
            if (row.State is SessionState.Working or SessionState.Waiting or SessionState.Idle
                && Starts.Find([row.SessionId, row.Id, .. row.EarlierSessionIds ?? []], [ListedName(row), row.Name]) is { } start)
            {
                found = SessionModelCheck.Mismatch(row, start);
            }
            lock (_mismatched)
            {
                if (found is null)
                {
                    _mismatched.Remove(id);
                    _saidMismatch.Remove(id);
                    continue;
                }
                _mismatched.Add(id);
            }
            if (_saidMismatch.TryGetValue(id, out var said) && said == found)
            {
                continue;
            }
            _saidMismatch[id] = found;
            Error.WriteLine($"model check: session {row.Name} ({id}) runs on {found}; the setting says no change mid-session, so a watchtower is replaced and any other wakes as a copy on its recorded options");
        }
    }

    /// <summary>Where the images a session's artifacts name are kept; an archived session's copies go. Null keeps none.</summary>
    public Attachments? Attachments { get; init; }

    /// <summary>
    /// A session working in a flight's worktree belongs to that flight, however it was started: an ad hoc session opened
    /// there is the flight's worker. A name that already says its flight keeps it.
    /// </summary>
    private SessionRoleInfo JoinFlight(SessionRoleInfo role, string? cwd)
    {
        if (role.Role == SessionRole.Watchtower)
        {
            return role;
        }
        // A leg's worker is measured against its leg's budget.
        if (role is { Flight: { } code, Leg: { } name, Budget: null }
            && _state.Legs(code).FirstOrDefault(l => l.Name == name) is { Budget: { } budget })
        {
            role = role with { Budget = budget };
        }
        if (role.Flight is not null || string.IsNullOrEmpty(cwd))
        {
            return role;
        }
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(cwd)) + Path.DirectorySeparatorChar;
        foreach (var flight in _state.Flights())
        {
            var worktree = Path.TrimEndingDirectorySeparator(Path.GetFullPath(flight.Worktree)) + Path.DirectorySeparatorChar;
            if (flight.State != FlightState.Landed && folder.StartsWith(worktree, comparison))
            {
                return role with { Role = role.Role == SessionRole.AdHoc ? SessionRole.Worker : role.Role, Flight = flight.Code };
            }
        }
        return role;
    }

    /// <summary>Told each listing a poll applied, with when it was taken: what the sessions' own status said.</summary>
    public event Action<DateTimeOffset, IReadOnlyList<ClaudeAgentRow>>? ListingApplied;

    /// <summary>Polls at the next second rather than at the end of the interval: a hook said something changed.</summary>
    public void Kick() => _kicked = true;

    public SessionTracker(NodeState state, IClaudeAgents agents, SessionTrackerOptions options, Func<bool> hasClients, TimeProvider time, ILogger<SessionTracker> logger)
    {
        _state = state;
        _agents = agents;
        _options = options;
        _hasClients = hasClients;
        _time = time;
        _logger = logger;
        Seed(time.GetUtcNow());
    }

    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        while (!stopping.IsCancellationRequested)
        {
            try
            {
                _kicked = false;
                await PollAsync(stopping);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Tracking the sessions failed; trying again");
            }

            try
            {
                var polled = _time.GetUtcNow();
                while (_time.GetUtcNow() < polled + Interval() && !_kicked)
                {
                    await Task.Delay(TimeSpan.FromTicks(Math.Min(Slice.Ticks, Interval().Ticks)), _time, stopping);
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private TimeSpan Interval() => _hasClients() ? _options.ActiveInterval : _options.IdleInterval;

    /// <summary>One look at every session: lists them, reads what their transcripts gained and puts the rows that changed.</summary>
    /// <summary>
    /// Completes once a first poll has run to its end, failed listing or not. Before it, the rows are partial: a poll
    /// puts them one by one, and a GUI started with its node captured one session of twelve.
    /// </summary>
    public Task FirstPoll => _firstPoll.Task;

    public async Task PollAsync(CancellationToken cancellationToken)
    {
        // The listing starts a claude process, which on a loaded node waits seconds for Process.Start: it runs outside the
        // gate, so a say's look at one session, a resume's hold and a stop are not held behind it (PIL794). One listing at a
        // time, and one taken while a resume or a stop changed the rows is stale: listed again once, else not applied.
        await _listing.WaitAsync(cancellationToken);
        try
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var changes = Volatile.Read(ref _changes);
                var clock = Stopwatch.StartNew();
                string? text = null;
                string? failure = null;
                try
                {
                    text = await _agents.ListAsync(cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    failure = ex.Message;
                }
                // When the listing named these processes: taken here, as the wait for the gate is no part of it.
                var listedAt = _time.GetUtcNow();

                await _gate.WaitAsync(cancellationToken);
                try
                {
                    if (failure is not null)
                    {
                        Failed(failure);
                        return;
                    }
                    if (changes != Volatile.Read(ref _changes))
                    {
                        continue;
                    }
                    Apply(text, clock, listedAt);
                    return;
                }
                finally
                {
                    _gate.Release();
                }
            }
        }
        finally
        {
            _listing.Release();
            _firstPoll.TrySetResult();
        }
    }

    // One listing at a time; and a count of the changes a listing taken before them would undo (a resume begun or completed, a stop).
    private readonly SemaphoreSlim _listing = new SemaphoreSlim(1, 1);
    private int _changes;

    private void Changed() => Interlocked.Increment(ref _changes);

    // By row id: the listing's row of each session, as last listed or looked at, which a look at one session starts from.
    private readonly Dictionary<string, ClaudeAgentRow> _listed = new Dictionary<string, ClaudeAgentRow>(StringComparer.Ordinal);

    private bool IsAlive(int pid) => (_options.IsAlive ?? ProcessAlive)(pid);

    private static bool ProcessAlive(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return false;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // It runs, and may not be asked about.
            return true;
        }
    }

    /// <summary>
    /// A fresh look at row <paramref name="id"/> alone, before a say: its process, its session record, hooks and transcripts,
    /// with no listing of every session. A say used to poll all of them first, which starts <c>claude agents</c> and waited
    /// behind every other process start of a loaded node (51 s for a 185 ms relay, DE1, 2026-11-07). A row with no process at
    /// its last listing, or whose process has gone, or one never listed, is looked at by a full poll: only a listing says what
    /// became of it (ended, or continued under another id).
    /// </summary>
    /// <returns>Whether the look did without a listing.</returns>
    public async Task<bool> LookAsync(string id, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (LookLocked(id))
            {
                return true;
            }
        }
        finally
        {
            _gate.Release();
        }
        await PollAsync(cancellationToken);
        return false;
    }

    private bool LookLocked(string id)
    {
        if (_resuming.ContainsKey(id))
        {
            // Held as it is while it is resumed: a look would end it, as a poll would.
            return true;
        }
        // A row that left the listing has given up its process: what has the id now may be anybody's, so only a listing says.
        if (!_rows.ContainsKey(id) || !_listed.TryGetValue(id, out var agent) || agent.Pid is not { } pid || _stopped.ContainsKey(id)
            || !_pids.TryGetValue(id, out var held) || !IsAlive(pid) || _options.Profile.ReadSessionRecord(pid) is not { } record)
        {
            return false;
        }
        // The record is what the listing reads a running session's status from: its own, as of now.
        var fresh = record.Status is not null ? agent with { Status = record.Status, WaitingFor = record.WaitingFor } : agent;
        if (fresh != agent)
        {
            // A listing that began before this look would put its older status over the look's at its end: a look that
            // changed the row counts as a change, as a stop or a resume does, so that listing is taken again.
            Changed();
        }
        // Listed when it was last listed: a look sees only that some process has the id.
        Track(fresh, id, _time.GetUtcNow(), held.At, WaitedOn());
        RefreshSpentCosts();
        return true;
    }

    /// <summary>
    /// Holds row <paramref name="row"/> as it is while its session is stopped and resumed: a poll in between would end
    /// it, and add its copy as a session of its own. Disposing lets it go; <see cref="CompleteResume"/> moves it first.
    /// </summary>
    public IDisposable BeginResume(SessionRow row)
    {
        var name = ListedName(row);
        _gate.Wait();
        try
        {
            _resuming[row.Id] = (name, row.Cwd);
            Changed();
        }
        finally
        {
            _gate.Release();
        }
        return new Resuming(this, row.Id);
    }

    /// <summary>Claude Code's profile folder, which says whether a session has respawn flags on file.</summary>
    public ClaudeProfile Profile => _options.Profile;

    /// <summary>
    /// The name a row's session is resumed under, and listed by: its own, not the one its row shows (a renamed session's row
    /// carries the node's prefix before it). Null for a session with no name.
    /// </summary>
    public string? ListedName(SessionRow row)
    {
        var name = _listedNames.TryGetValue(row.Id, out var listed) ? listed : row.Name;
        return name == row.Id ? null : name;
    }

    /// <summary>
    /// Moves row <paramref name="id"/> to the session id its resume continued it under, keeping the row's id and name: one
    /// changed delta. From then on the copy's listed row is this row, and the one it left behind is no session.
    /// </summary>
    public void CompleteResume(string id, string newSessionId)
    {
        _gate.Wait();
        try
        {
            var previous = _rows.TryGetValue(id, out var known) ? known : _state.Sessions().FirstOrDefault(r => r.Id == id);
            if (previous is null)
            {
                return;
            }

            // Resumed in place, under its own id (Claude Code does so for the full session id): nothing is left behind
            // to pass over. Marking its own id superseded hid the running session from every poll, so the row read
            // ended and the watchtower started a fresh one beside it on each say (DE1, 2026-10-23).
            var inPlace = newSessionId == previous.SessionId;
            if (!inPlace)
            {
                _superseded.Add(previous.SessionId);
                _transcripts.Remove(previous.SessionId);
                // The copy may have been listed before the resume finished, by a name the resuming row does not have (a forked
                // resume is listed by the session it forked from at first), and given a row of its own. That row is no session:
                // the copy is this row's (pilot #1355: SE1's aa79e66e read "its process went" the minute it started, while its
                // process ran 33 h under row da69e46a, and `pilot session end aa79e66e` was refused as ended already).
                var copy = newSessionId[..Math.Min(8, newSessionId.Length)];
                if (copy != id && _rows.TryGetValue(copy, out var early) && early.SessionId == newSessionId)
                {
                    Forget(copy, newSessionId, keepStale: true);
                }
            }
            _superseded.Remove(newSessionId);
            _rowOf[newSessionId] = id;
            Changed();
            _endedAt.Remove(id);
            _stopped.Remove(id);
            // A user turn has just been given to it: it is working on it.
            Put(previous with
            {
                // Said to again: back in the lists if it was put away.
                SessionId = newSessionId, State = SessionState.Working, WaitingFor = null, Archived = false, EndedBecause = null,
                EarlierSessionIds = inPlace ? previous.EarlierSessionIds : [.. previous.EarlierSessionIds ?? [], previous.SessionId],
            });
        }
        finally
        {
            _gate.Release();
        }
    }

    private void EndResume(string id)
    {
        _gate.Wait();
        try
        {
            _resuming.Remove(id);
            Changed();
        }
        finally
        {
            _gate.Release();
        }
    }

    private sealed class Resuming(SessionTracker tracker, string id) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                tracker.EndResume(id);
            }
        }
    }

    private void Apply(string? text, Stopwatch clock, DateTimeOffset listedAt)
    {
        // A listing that is not one says nothing about the sessions: they stay as they were.
        if (ClaudeAgentsJson.Parse(text) is not { } listed)
        {
            Failed("its output is not a JSON array");
            return;
        }
        _failing = false;
        var listing = clock.Elapsed;

        var now = _time.GetUtcNow();
        var present = new HashSet<string>(StringComparer.Ordinal);
        // A row stored before its folder was hidden (the summary's or the doing line's one-shots were rows for a day) is forgotten now,
        // not left for EndedRetention (pilot #2038).
        var forgotten = 0;
        foreach (var hidden in _rows.Values.Where(r => _options.IsHidden(r.Cwd) && IsStreamSession?.Invoke(r.SessionId) != true).Take(MostForgottenPerPoll).ToList())
        {
            Forget(hidden.Id, hidden.SessionId);
            forgotten++;
        }
        var waitedOn = WaitedOn();
        foreach (var agent in listed)
        {
            TakeBack(agent, listed);
            if (_superseded.Contains(agent.SessionId) || _options.IsHidden(agent.Cwd) || IsStreamSession?.Invoke(agent.SessionId) == true
                || RowIdOf(agent, listed) is not { } id)
            {
                continue;
            }
            // A copy folded into a row this poll's listing already tracked (the old session listed as stopped, before the copy) is tracked
            // too: it is the row's live session now, and the row must not read ended from the old one's listing (#1844).
            var folded = _foldedNow.Remove(agent.SessionId);
            if ((present.Add(id) || folded) && !_resuming.ContainsKey(id))
            {
                var isNew = !_rows.ContainsKey(id);
                Track(agent, id, now, listedAt, waitedOn);
                if (isNew && agent.Kind == "background" && _rows.TryGetValue(id, out var added))
                {
                    // A background session listed under a new session id, though nobody here resumed it: it continues an
                    // older row of the same name and folder, which has no process now. A session the node's own flights start
                    // (a watchtower, a leg worker, a PR fixer or reviewer) is always started fresh under the same name, so it is never a resume; nor is a
                    // row that already says why it ended.
                    foreach (var older in _rows.Values.Where(r => r.Id != id && r.Kind == SessionKind.Background && r.Name == added.Name
                        && r.Role == SessionRole.AdHoc && added.Role == SessionRole.AdHoc && r.EndedBecause is null
                        && string.Equals(r.Cwd, added.Cwd, StringComparison.OrdinalIgnoreCase) && r.SessionId != added.SessionId).ToList())
                    {
                        if (!_resumedAs.ContainsKey(older.Id) && !HasProcess(listed, older.SessionId))
                        {
                            _resumedAs[older.Id] = $"resumed as {id}";
                        }
                    }
                }
            }
        }

        RefreshSpentCosts();

        foreach (var (id, previous) in _rows.ToList())
        {
            if (present.Contains(id) || _resuming.ContainsKey(id))
            {
                if (_resumedAs.TryGetValue(id, out var resumed) && previous.State is SessionState.Ended or SessionState.Failed && previous.EndedBecause != resumed)
                {
                    Put(previous with { EndedBecause = resumed });
                }
                continue;
            }

            // Not listed: its process is gone, and the id is soon another's.
            _pids.TryRemove(id, out _);

            if (_rowOf.TryGetValue(previous.SessionId, out var holder) && holder != id && _rows.ContainsKey(holder))
            {
                // Its session is another row's now (a resume's copy, listed before the resume finished): it did not end, and it is
                // no row of its own (#1355).
                Forget(id, previous.SessionId, keepStale: true);
                continue;
            }

            if (IsStreamSession?.Invoke(previous.SessionId) == true && _state.Sessions().FirstOrDefault(r => r.Id == id) is { State: not (SessionState.Ended or SessionState.Failed) })
            {
                // The node's own stream session, live again (a resume after a restart) under the row this tracker seeded as ended: the node publishes it, and an
                // ended copy of it here is not to be forgotten, taking the live row with it.
                continue;
            }

            if (previous.State is not (SessionState.Ended or SessionState.Failed))
            {
                // It was running and is no longer listed: its process went. The row stays, as it was, as ended.
                _endedAt[id] = now;
                var why = _resumedAs.TryGetValue(id, out var resumed) ? resumed
                    : Hooks.Of(previous.SessionId) is { State: SessionState.Ended } hook
                        ? hook.EndReason is { Length: > 0 } reason ? $"session ended ({reason})" : "session ended"
                        : "its process went (no longer listed)";
                Put(previous with { State = SessionState.Ended, WaitingFor = null, EndedBecause = why });
            }
            else if (forgotten < MostForgottenPerPoll && now - _endedAt.GetValueOrDefault(id, now) > _options.EndedRetention && !waitedOn(previous))
            {
                Forget(id, previous.SessionId);
                forgotten++;
            }
        }

        DropJobsOfEnded();
        CheckModels();
        ListingApplied?.Invoke(listedAt, listed);
        _logger.LogDebug("Polled {Count} sessions in {Elapsed} ms (listing {Listing} ms)", listed.Count, (long)clock.Elapsed.TotalMilliseconds, (long)listing.TotalMilliseconds);
    }

    /// <summary>
    /// A row a resume moved to a new session id while its session ran on under the old one (pilot #1996): the old id is listed
    /// with a process and the row's new id has none, so the row moves back to the id its process runs under, and keeps the other
    /// in <see cref="SessionRow.EarlierSessionIds"/> so a command that names either still finds it. On a loaded machine the resume
    /// can list the short-lived job it printed before the session's own process, and take that job's id (DE1, 2026-12-19: CON154's
    /// worker 01866cc0 was moved to 6c851eae, read "its process went" and lost its own job's end). A real fork leaves the old id
    /// with no process, and a copy started beside a running session leaves both with one; neither is moved.
    /// </summary>
    private void TakeBack(ClaudeAgentRow agent, IReadOnlyList<ClaudeAgentRow> listed)
    {
        if (agent.Pid is null || !_superseded.Contains(agent.SessionId))
        {
            return;
        }
        var row = _rows.Values.FirstOrDefault(r => r.SessionId != agent.SessionId && r.EarlierSessionIds?.Contains(agent.SessionId) == true
            && !_resuming.ContainsKey(r.Id) && !HasProcess(listed, r.SessionId));
        if (row is null)
        {
            return;
        }
        _superseded.Remove(agent.SessionId);
        _superseded.Add(row.SessionId);
        _transcripts.Remove(row.SessionId);
        _rowOf.Remove(row.SessionId);
        _rowOf[agent.SessionId] = row.Id;
        _endedAt.Remove(row.Id);
        _stopped.Remove(row.Id);
        Changed();
        var gone = row.EndedBecause is { } because && because.StartsWith("its process went", StringComparison.Ordinal);
        Put(row with
        {
            SessionId = agent.SessionId,
            EarlierSessionIds = [.. (row.EarlierSessionIds ?? []).Where(e => e != agent.SessionId), row.SessionId],
            EndedBecause = gone ? null : row.EndedBecause,
        });
        _logger.LogInformation("Session {Row} runs under {SessionId}, not {Taken}, which its resume took: the row follows its process back", row.Id, agent.SessionId, row.SessionId);
    }

    /// <summary>
    /// The row a listed session is: the row it continues when it is a resumed copy, else its own short id. Null for a
    /// copy whose resume has not finished yet, which <see cref="CompleteResume"/> is about to give its row.
    /// </summary>
    private string? RowIdOf(ClaudeAgentRow agent, IReadOnlyList<ClaudeAgentRow> listed)
    {
        if (_rowOf.TryGetValue(agent.SessionId, out var row))
        {
            return row;
        }
        var id = agent.ShortId;
        if (!_rows.ContainsKey(id) && agent.Kind == "background"
            && _resuming.Values.Any(r => r.Name == agent.Name && string.Equals(r.Cwd, agent.Cwd, StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }
        if (!_rows.ContainsKey(id) && agent.Kind == "background" && FoldedInto(agent, listed) is { } older)
        {
            return older;
        }
        if (agent.Kind == "background" && ForkedFrom(agent, listed) is { } forked)
        {
            return forked;
        }
        return id;
    }

    // `--resume <value>` in a command line: the value bare, in quotes, or after an equals sign.
    private static readonly System.Text.RegularExpressions.Regex ResumeFlag = new(
        "(?<![\\w-])--resume(?:=|\\s+)(?:\"(?<q>[^\"]+)\"|(?<p>\\S+))", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// The session id a command line's <c>--resume</c> names: a full session id, a short id (eight or more hex digits), or a path ending in
    /// <c>&lt;id&gt;.jsonl</c>. Null when the line has no <c>--resume</c> or it names a title or anything else.
    /// </summary>
    public static string? ResumedSessionOf(string? commandLine)
    {
        if (string.IsNullOrEmpty(commandLine) || ResumeFlag.Match(commandLine) is not { Success: true } match)
        {
            return null;
        }
        var value = (match.Groups["q"].Success ? match.Groups["q"].Value : match.Groups["p"].Value).Trim('"', '\'');
        if (value.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase))
        {
            value = value[..^".jsonl".Length];
            value = value[(value.LastIndexOfAny(['\\', '/']) + 1)..];
        }
        return value.Length >= 8 && value.All(c => Uri.IsHexDigit(c) || c == '-') ? value : null;
    }

    /// <summary>
    /// The row a background session continues by its process's <c>--resume</c> (#1844): a fork or a resume made outside the node (Claude
    /// Code's own migration into its daemon, a person forking their session), which gets a new session id and often a new name, so the
    /// link is only in the command line. Read once per session id, and only for a session with no row (or no row yet but its own). The
    /// old row is continued when its session has no process now, as <see cref="CompleteResume"/> does for the node's own resumes; while
    /// it still has one the copy keeps a row of its own and is looked at again on later polls. A row under <see cref="BeginResume"/> is
    /// left to <see cref="CompleteResume"/>, and one the node ended (its ledger says so) is not brought back by a person's fork.
    /// </summary>
    private string? ForkedFrom(ClaudeAgentRow agent, IReadOnlyList<ClaudeAgentRow> listed)
    {
        var own = agent.ShortId;
        if (!_resumeNamed.TryGetValue(agent.SessionId, out var named))
        {
            if (_rows.ContainsKey(own) && !_resumeUnread.ContainsKey(agent.SessionId))
            {
                // A row from before this tracker (a restart): its command line is not read now.
                return null;
            }
            var commandLine = agent.Pid is { } pid ? CommandLineOf(pid) : null;
            if (commandLine is null)
            {
                // No pid yet, or a read that failed (the process still starting, or refused for a moment): the copy gets a row of its own
                // this poll, and is read again on the next ones, a bounded number of times, so a fork it hides still folds.
                var tried = _resumeUnread.GetValueOrDefault(agent.SessionId) + 1;
                if (tried >= ResumeReadTries)
                {
                    _resumeUnread.Remove(agent.SessionId);
                    _resumeNamed[agent.SessionId] = null;
                }
                else
                {
                    _resumeUnread[agent.SessionId] = tried;
                }
                return null;
            }
            _resumeUnread.Remove(agent.SessionId);
            named = ResumedSessionOf(commandLine);
            _resumeNamed[agent.SessionId] = named;
        }
        if (named is null || named == agent.SessionId)
        {
            return null;
        }
        var older = _rows.Values.FirstOrDefault(r => r.Id != own && r.Kind == SessionKind.Background && r.SessionId != agent.SessionId
            && (r.SessionId == named || r.Id == named || r.EarlierSessionIds?.Contains(named) == true
                || named.Length < r.SessionId.Length && r.SessionId.StartsWith(named, StringComparison.Ordinal)));
        if (older is null || _resuming.ContainsKey(older.Id) || HasProcess(listed, older.SessionId))
        {
            return null;
        }
        if (Launched?.Find([older.SessionId, older.Id, .. older.EarlierSessionIds ?? []]) is { EndReason: not null } entry && entry.EndedBy != SessionLedger.ClaudeEnded)
        {
            return null;
        }
        if (_rows.TryGetValue(own, out var early) && early.SessionId == agent.SessionId)
        {
            // The copy was listed while the old session still had its process, and has a row of its own: that row is no session (#1355).
            Forget(own, agent.SessionId, keepStale: true);
        }
        _superseded.Add(older.SessionId);
        _transcripts.Remove(older.SessionId);
        _rowOf[agent.SessionId] = older.Id;
        _foldedNow.Add(agent.SessionId);
        _resumedAs.Remove(older.Id);
        _endedAt.Remove(older.Id);
        _stopped.Remove(older.Id);
        var gone = older.EndedBecause is { } because && (because.StartsWith("its process went", StringComparison.Ordinal) || because.StartsWith("resumed as", StringComparison.Ordinal));
        string[] ids = [.. older.EarlierSessionIds ?? [], older.SessionId];
        Changed();
        Put(older with
        {
            SessionId = agent.SessionId, EarlierSessionIds = ids,
            State = older.State is SessionState.Ended or SessionState.Failed ? SessionState.Working : older.State,
            EndedBecause = gone ? null : older.EndedBecause,
        });
        Launched?.Resumed([agent.SessionId, older.Id, .. ids], "forked outside the node (--resume)");
        return older.Id;
    }

    /// <summary>
    /// The row a watchtower's compaction continues: a background watchtower listed under a new session id, while a live row
    /// of the same name and folder has no process under its own any more. The row follows the continuation (the old id goes
    /// to <see cref="SessionRow.EarlierSessionIds"/>), so there is one row, not the old one beside a new one (DE1, 2026-10-29).
    /// A fresh watchtower the node started beside a running one is not folded: the older one still has its process.
    /// </summary>
    private string? FoldedInto(ClaudeAgentRow agent, IReadOnlyList<ClaudeAgentRow> listed)
    {
        if (SessionRoles.Resolve(agent.Name, background: true).Role != SessionRole.Watchtower)
        {
            return null;
        }
        var older = _rows.Values.FirstOrDefault(r => r.Kind == SessionKind.Background && r.Role == SessionRole.Watchtower
            && r.State is SessionState.Working or SessionState.Waiting or SessionState.Idle
            && r.SessionId != agent.SessionId && ListedName(r) == agent.Name
            && string.Equals(r.Cwd, agent.Cwd, StringComparison.OrdinalIgnoreCase)
            && !_resuming.ContainsKey(r.Id) && !HasProcess(listed, r.SessionId));
        if (older is null)
        {
            return null;
        }
        _superseded.Add(older.SessionId);
        _transcripts.Remove(older.SessionId);
        _rowOf[agent.SessionId] = older.Id;
        Put(older with { EarlierSessionIds = [.. older.EarlierSessionIds ?? [], older.SessionId] });
        return older.Id;
    }

    // The process of each live session, by row id, as the last listing gave it, with when that listing returned; read by the machine sampler off the poll's thread.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (int Pid, DateTimeOffset At)> _pids = new(StringComparer.Ordinal);

    /// <summary>The live sessions' processes, as (row id, pid): what the machine sampler marks the node's own processes by.</summary>
    public List<(string Id, int Pid)> LivePids() => [.. _pids.Select(p => (p.Key, p.Value.Pid))];

    /// <summary>The same processes, each with when the listing that named it returned: what tells a session's process from one that has its id since (<see cref="SessionProcesses"/>).</summary>
    public List<(string Id, int Pid, DateTimeOffset ListedAt)> ListedPids() => [.. _pids.Select(p => (p.Key, p.Value.Pid, p.Value.At))];

    // Unknown statuses already warned about; read and written under the gate, like the rest of the tracking state.
    private readonly HashSet<string> _unknownStatuses = new(StringComparer.Ordinal);

    // Whether a session tracked since the last RefreshSpentCosts had a new message; under the gate, as the tracking is.
    private bool _spent;

    // What the choices cost, read again once for a whole look at the sessions and not once a session (each read goes over every session's sum): the
    // open cards are written only where their text moved.
    private void RefreshSpentCosts()
    {
        if (_spent)
        {
            _spent = false;
            _state.RefreshChoiceCosts();
        }
    }

    /// <summary>
    /// Whether something still waits on an ended row, which then outlives <see cref="SessionTrackerOptions.EndedRetention"/>: a flight in the air
    /// (a worker woken by a review's notes days later), a PR review that names it as its fixer (the round is settled from the row, pilot #2279), a
    /// job it owns that is open or untold (its end resumes it) or a design it is the designer of (the next brief piece resumes it). One per poll:
    /// the state is read once, and only when a row is past the retention.
    /// </summary>
    private Func<SessionRow, bool> WaitedOn()
    {
        HashSet<string>? flights = null;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var fixers = new HashSet<string>(StringComparer.Ordinal);
        var designsUnread = false;
        return row =>
        {
            if (flights is null)
            {
                flights = _state.Flights().Where(Staleness.InAir).Select(f => f.Code).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var review in _state.PrReviews())
                {
                    // By the job, else (a row stored before FixerJob) by the name, as the sweep finds the fixer's session.
                    if (review.FixerJob is { } fixing)
                    {
                        ids.Add(fixing);
                    }
                    else if (review.Fixer is { } name)
                    {
                        fixers.Add(name);
                    }
                }
                foreach (var job in _state.Jobs())
                {
                    if (job.Owner is { } owner && (job.State is JobState.Queued or JobState.Running || !job.Told))
                    {
                        ids.Add(owner);
                    }
                }
                try
                {
                    foreach (var design in _state.Designs?.Invoke() ?? [])
                    {
                        if (design.DesignerJob is { } designer)
                        {
                            ids.Add(designer);
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    designsUnread = true;
                }
            }
            return row.Flight is { } code && flights.Contains(code) || fixers.Contains(row.Name) || designsUnread && row.Role == SessionRole.Designer
                || ids.Contains(row.Id) || ids.Contains(row.SessionId) || row.EarlierSessionIds?.Any(ids.Contains) == true;
        };
    }

    private void Track(ClaudeAgentRow agent, string id, DateTimeOffset now, DateTimeOffset listedAt, Func<SessionRow, bool> waitedOn)
    {
        if (agent.Pid is not null && agent.Status is { Length: > 0 } status && !SessionStates.IsKnown(status) && _unknownStatuses.Add(status))
        {
            _logger.LogWarning("Session {Session} reports the status {Status}, which Claude Code added since this code was written; it reads as working while it runs", id, status);
        }
        _listed[id] = agent;
        if (agent.Pid is { } listedPid)
        {
            _pids[id] = (listedPid, listedAt);
        }
        else
        {
            _pids.TryRemove(id, out _);
        }
        var live = agent.Pid is not null;
        if (live)
        {
            _stopped.Remove(id);
        }
        var stopped = !live && _stopped.ContainsKey(id);
        var ended = stopped || !live && SessionStates.Map(agent.Status, agent.State, live) is SessionState.Ended or SessionState.Failed;

        if (ended && !stopped && _stale.TryGetValue(agent.SessionId, out var checkedAt) && now - checkedAt < StaleRecheck)
        {
            return;
        }

        if (!_transcripts.TryGetValue(agent.SessionId, out var transcripts))
        {
            _transcripts[agent.SessionId] = transcripts = new SessionTranscripts(_options.Profile, agent.SessionId);
        }

        if (ended)
        {
            // An ended session is listed while it is recent: by its transcript's last write, else by when it started.
            transcripts.Locate();
            var since = transcripts.LastWrite ?? agent.StartedAt ?? DateTimeOffset.MinValue;
            if (!stopped && now - since > _options.EndedRetention && !(_rows.TryGetValue(id, out var waited) && waitedOn(waited)))
            {
                _stale[agent.SessionId] = now;
                Forget(id, agent.SessionId, keepStale: true);
                return;
            }
            _stale.Remove(agent.SessionId);
            _endedAt.TryAdd(id, stopped ? now : since);
        }
        else
        {
            _endedAt.Remove(id);
        }

        var facts = transcripts.Refresh();
        var record = agent.Pid is { } pid ? _options.Profile.ReadSessionRecord(pid) : null;
        if (!_repos.TryGetValue(agent.Cwd, out var repo))
        {
            _repos[agent.Cwd] = repo = RepoOf.Find(agent.Cwd);
        }

        // A row built afresh from the listing keeps the copies it followed: they are this row's history, not the listing's.
        var role = SessionRoles.Resolve(agent.Name, background: agent.Kind == "background");
        string? renamed = null;
        if (agent.Kind == "background" && (IsWatchtowerId?.Invoke(agent.SessionId) == true || IsWatchtowerId?.Invoke(id) == true))
        {
            // A watchtower the node started, known by id (pilot #517): whatever its title says now, a rename does not change its role.
            _given[id] = (SessionRoleInfo.AdHoc with { Role = SessionRole.Watchtower }, _given.TryGetValue(id, out var was) ? was.Prefix : SessionRoles.MachinePrefixOf(agent.Name));
        }
        if (_given.TryGetValue(id, out var watch) && watch.Role.Role == SessionRole.Watchtower && agent.Name is { Length: > 0 })
        {
            role = watch.Role;
            if (watch.Prefix is { } wprefix && !agent.Name.StartsWith(wprefix + "-", StringComparison.Ordinal))
            {
                renamed = $"{wprefix}-{agent.Name}";
            }
        }
        else if (role.Role != SessionRole.AdHoc)
        {
            // The name says what the node made it: kept by row, so a rename later does not lose it.
            _given[id] = (role, SessionRoles.MachinePrefixOf(agent.Name));
        }
        else if (_given.TryGetValue(id, out var gave) && agent.Name is { Length: > 0 })
        {
            // Renamed away from the node's naming: still the session the node started, and its row still shows the prefix.
            role = gave.Role;
            if (gave.Prefix is { } prefix && !agent.Name.StartsWith(prefix + "-", StringComparison.Ordinal))
            {
                renamed = $"{prefix}-{agent.Name}";
            }
        }
        if (agent.Name is { Length: > 0 })
        {
            _listedNames[id] = agent.Name;
        }
        var joined = JoinFlight(role, agent.Cwd);
        if (Ledger is not null && facts.Spend is { Count: > 0 } spend)
        {
            // The round is the leg's go-around count when the ledger first sees the session, which is as it starts.
            var round = joined is { Flight: { } code, Leg: { } leg } ? _state.Legs(code).FirstOrDefault(l => l.Name == leg)?.GoArounds ?? 0 : 0;
            if (Ledger.Record(agent.SessionId, agent.Name, joined, SpendRoles.Of(agent.Name, joined.Role), round, spend, now))
            {
                // A message changed what a choice costs (#955): read again once every session of this look is in (RefreshSpentCosts).
                _spent = true;
            }
        }
        var built = SessionRowBuilder.Build(agent, facts, record, repo, joined, Hooks.Of(agent.SessionId), Reports.Of(agent.SessionId),
            JobRecordOf(agent),
            Starts?.Find([agent.SessionId, agent.ShortId], [agent.Name]), _time.GetUtcNow());
        if (renamed is not null)
        {
            built = built with { Name = renamed };
        }
        if (stopped)
        {
            built = built with { State = SessionState.Ended, WaitingFor = null, EndedBecause = _stopped[id] };
        }
        Put(built with
        {
            Id = id,
            EarlierSessionIds = _rows.TryGetValue(id, out var known) ? known.EarlierSessionIds : null,
            // A fold or resume keeps the person's prompt the old row saw: the later of it and the new transcript's.
            PersonPromptAt = known?.PersonPromptAt is { } oldPrompt && (built.PersonPromptAt is not { } newPrompt || oldPrompt > newPrompt) ? oldPrompt : built.PersonPromptAt,
            // A watchtower's rename is noted by the watchtower, on the row as the node holds it, not the listing's: it stays
            // while the row is under that name. So does the note that the session was resumed under another id.
            EndedBecause = ended && _resumedAs.TryGetValue(id, out var resumedAs) ? resumedAs
                : built.EndedBecause ?? (_state.Sessions().FirstOrDefault(r => r.Id == id)?.EndedBecause is { } noted && noted == $"renamed to {built.Name}" ? noted : null),
            // Put away stays put away while it stays ended; running again brings it back.
            Archived = known is { Archived: true } && ended,
            Artifacts = known?.Artifacts,
            // The same subagents as before are the same array, or the row would differ on every poll.
            Subagents = known?.Subagents is { } were && built.Subagents is { } are && were.SequenceEqual(are) ? were : built.Subagents,
        });
    }

    /// <summary>
    /// <c>archive session/&lt;id&gt; [undo]</c> or <c>archive sessions [undo]</c>: puts ended sessions away (or back). A
    /// running one is refused: it would only come back.
    /// </summary>
    public CommandResult Archive(CommandRequest command)
    {
        var undo = (command.Args ?? []).Contains("undo");
        _gate.Wait();
        try
        {
            List<SessionRow> rows;
            if (command.Target == Verbs.SessionsTarget)
            {
                rows = [.. _state.Sessions().Where(r => _rows.ContainsKey(r.Id) && r.State is SessionState.Ended or SessionState.Failed && r.Archived == undo)];
            }
            else if (command.Target.StartsWith(Verbs.SessionTargetPrefix, StringComparison.Ordinal)
                     && _rows.TryGetValue(command.Target[Verbs.SessionTargetPrefix.Length..], out var known))
            {
                var row = Published(known);
                if (row.State is not (SessionState.Ended or SessionState.Failed))
                {
                    return _state.Complete(command, $"{row.Name} is {row.State.ToString().ToLowerInvariant()}: only an ended session is archived");
                }
                rows = [row];
            }
            else
            {
                return _state.Complete(command, $"archive takes session/<id> or {Verbs.SessionsTarget}, and there is no {command.Target}");
            }

            foreach (var archived in rows)
            {
                if (!undo)
                {
                    Reports.Forget(archived.SessionId);
                }
                // Its copies go with it: the artifacts stay listed, without what they kept.
                if (!undo && archived.Artifacts is { Length: > 0 } kept && kept.Any(a => a.Attachment is not null))
                {
                    Attachments?.Remove(archived.Id);
                    Put(archived with { Archived = true, Artifacts = [.. kept.Select(a => a with { Attachment = null, AttachmentExt = null })] });
                    continue;
                }
                Put(archived with { Archived = !undo });
            }
            return _state.Complete(command, null, way: $"{rows.Count} {(rows.Count == 1 ? "session" : "sessions")} {(undo ? "back" : "archived")}");
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Records an artifact on a session outside any flight, its image copied under the session's own folder; a second of the
    /// same title replaces the first. A <see cref="FlightException"/> says why not: no such session, or an image that is not there.
    /// </summary>
    public void AddArtifact(string id, Artifact artifact)
    {
        _gate.Wait();
        try
        {
            if (!_rows.TryGetValue(id, out var known))
            {
                throw new FlightException($"there is no session {id}");
            }
            var row = Published(known);
            var had = row.Artifacts ?? [];
            if (Attachments is not null)
            {
                artifact = Attachments.Keep(row.Id, artifact, had.FirstOrDefault(a => a.Title == artifact.Title));
            }
            Put(row with { Artifacts = [.. had.Where(a => a.Title != artifact.Title), artifact] });
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// The row as the node publishes it, which a write of a person's or a session's starts from. It is this tracker's own copy, except for a row
    /// another writer keeps: the node's stream watchtower, which <see cref="Seed"/> took from the store as ended and which runs again under that
    /// row after a restart. Started from the ended copy, an archive put it over the live row and the watchtower was started afresh, its
    /// conversation lost (LE1, 2026-12-01).
    /// </summary>
    private SessionRow Published(SessionRow row) => _state.Sessions().FirstOrDefault(r => r.Id == row.Id) ?? row;

    private void Put(SessionRow row)
    {
        if (Launched is not null)
        {
            // The ledger's account of a session the node launched: what started it, and once it ended, why, when and at what wall time.
            row = Launched.Stamp(row, _endedAt.TryGetValue(row.Id, out var endedAt) ? endedAt : null);
        }
        // Every ended row keeps when it ended, launched or not: its age after a restart is counted from there (Seed).
        if (row.State is SessionState.Ended or SessionState.Failed)
        {
            if (row.EndedAt is null && _endedAt.TryGetValue(row.Id, out var seenEnded))
            {
                row = row with { EndedAt = seenEnded };
            }
        }
        else if (row.EndReason is null && row.EndedAt is not null)
        {
            // Running again under a row that had ended.
            row = row with { EndedAt = null };
        }
        if (row.Role == SessionRole.Fixer && row.FixRound is null)
        {
            // A round is fixed at the first sight: the row keeps its own once it has one, so a round that ended is not renumbered by the
            // PR's current round (every round's session has the same name, <machine>-fix-<repo>-<n>). A row first seen already ended has
            // no way to know its round and stays without one.
            if (_rows.TryGetValue(row.Id, out var known) && known.FixRound is { } kept)
            {
                row = row with { FixRound = kept };
            }
            else if (row.State is not (SessionState.Ended or SessionState.Failed)
                && _state.PrReviews().FirstOrDefault(r => string.Equals(r.Fixer, row.Name, StringComparison.Ordinal)) is { FixRound: { } round })
            {
                row = row with { FixRound = round };
            }
        }
        var wasEnded = _rows.TryGetValue(row.Id, out var before) && before.State is SessionState.Ended or SessionState.Failed;
        _rows[row.Id] = row;
        _state.PutSession(row);
        if (row.State is not (SessionState.Ended or SessionState.Failed))
        {
            // Listed live again: the end was a blip, not one.
            _justEnded.Remove(row.Id);
            _confirmedEnded.TryRemove(row.Id, out _);
            _endedAnswers.TryRemove(row.Id, out _);
        }
        if (row.State is SessionState.Ended or SessionState.Failed)
        {
            if (!wasEnded)
            {
                SessionGone?.Invoke(row);
            }
            // Its first end, not one the node made (those cancel their own jobs) and not a resume (a continuation owns the jobs):
            // noted here, and decided once the poll's whole listing is tracked, since a copy that continues it may be listed after it (#327).
            if (!wasEnded && !_stopped.ContainsKey(row.Id) && !_resumedAs.ContainsKey(row.Id)
                && row.EndedBecause?.StartsWith("resumed as", StringComparison.Ordinal) != true)
            {
                _justEnded[row.Id] = (row, 0);
            }
            // The stop that did not take has taken after all: its card has nothing left to ask.
            _state.CloseCardsAbout(Verbs.SessionTarget(row.Id), "the session is seen ended", SessionMessenger.StopUnconfirmedKind);
            // Its script review cards (#224) have nothing left to ask of an ended session.
            // One still held, as the session was at work when it was refused, is the person's to see: it ended with no script accepted (#2220).
            var scripts = Verbs.SessionTarget(row.Id);
            foreach (var card in _state.Cards(openOnly: true).Where(c => c.Kind is CardKinds.ScriptRefused or CardKinds.ScriptUnreviewed && c.Subject.StartsWith(scripts + "/", StringComparison.Ordinal)).ToList())
            {
                if (!_state.ReleaseRetry(card.Id, "its session ended with no script of that folder accepted"))
                {
                    _state.CloseCard(card.Id, "the session is seen ended", "node");
                }
            }
        }
    }

    // By row id: rows that turned ended on their own, with the polls that have seen them still ended. A single listing that omits a
    // live session (a node's first poll, a blip) must not cost its jobs: the end holds for a second poll before it counts.
    private readonly Dictionary<string, (SessionRow Row, int Polls)> _justEnded = new Dictionary<string, (SessionRow, int)>(StringComparer.Ordinal);

    // Row ids whose own end held for two polls and that nothing replaced: what IsEndedForGood answers.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _confirmedEnded = new System.Collections.Concurrent.ConcurrentDictionary<string, byte>(StringComparer.Ordinal);

    /// <summary>Whether the row ended on its own, held so for two polls, and no live session replaced it: nobody waits on its jobs (#327).</summary>
    public bool IsEndedForGood(string id) => _confirmedEnded.ContainsKey(id);

    /// <summary>
    /// Whether the row is ended after its turn finished (a --bg session Claude Code ended by design once its turn was over, PIL815),
    /// not by a crash: its own job's end is what resumes it (#893). A crash (Failed, or no finished turn) is not one.
    /// </summary>
    public bool EndedAfterFinishedTurn(string id)
    {
        if (_state.Session(id) is not { State: SessionState.Ended } row)
        {
            // Not ended (or not known): what was kept of an earlier end is stale by its next one.
            _endedAnswers.TryRemove(id, out _);
            return false;
        }
        if (row.EndedBecause?.StartsWith(SessionRowBuilder.TurnFinishedEnd, StringComparison.Ordinal) == true)
        {
            return true;
        }
        // An ended row's job record does not change again, so it is read once while the row stays ended: a finished turn or a failure, and
        // a record whose folder Claude Code removed. An unreadable or half-written file is read again (4,378 told jobs read it every tick, and
        // a gone folder threw a DirectoryNotFoundException each time, #1365). Not unconditional: a record in another state (still running or idle
        // on an ended row) and a null record whose folder is still there are read again on every call.
        if (_endedAnswers.TryGetValue(id, out var known))
        {
            return known;
        }
        var record = JobRecord(row.Id);
        var answer = record is { TurnFinished: true };
        if (record is { TurnFinished: true } or { Failed: true } || record is null && JobGone(row.Id))
        {
            _endedAnswers[id] = answer;
        }
        return answer;
    }

    /// <summary>Whether Claude Code's folder for a job is gone (it removed it), so its record will never be there; false reads the record again.</summary>
    public Func<string, bool> JobGone { get; init; } = _ => false;

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _endedAnswers = new System.Collections.Concurrent.ConcurrentDictionary<string, bool>(StringComparer.Ordinal);

    private bool OwnsOpenJob(SessionRow row)
    {
        string[] ids = [row.Id, row.SessionId, .. row.EarlierSessionIds ?? []];
        return _state.Jobs().Any(j => j.State is JobState.Queued or JobState.Running && j.Owner is not null && ids.Contains(j.Owner, StringComparer.Ordinal));
    }

    /// <summary>Drops the queued jobs of rows that ended on their own, unless a live session has taken the row over (a copy Claude Code continued it as): that one owns them now.</summary>
    private void DropJobsOfEnded()
    {
        if (_justEnded.Count == 0)
        {
            return;
        }
        var all = _state.Sessions();
        foreach (var (id, (row, polls)) in _justEnded.ToList())
        {
            if (!_rows.TryGetValue(id, out var now) || now.State is not (SessionState.Ended or SessionState.Failed))
            {
                _justEnded.Remove(id);
            }
            else if (polls + 1 < 2)
            {
                _justEnded[id] = (row, polls + 1);
            }
            // Its open jobs first: a lookup in the state, where EndedAfterFinishedTurn may read the job's record from disk.
            else if (OwnsOpenJob(now) && EndedAfterFinishedTurn(id))
            {
                // Its turn finished and it still owns a queued or running job: it is not ended in the node's eyes. The jobs stay, and
                // the job's end resumes it with the outcome. Looked at again on later polls; once none is open the rule below applies (#893).
            }
            else if (Launched?.LeftMidResume([row.SessionId, row.Id, .. row.EarlierSessionIds ?? []]) == true)
            {
                // Left stopped by the node's own interrupted resume (PIL1543): not ended for good, its jobs stay and their end resumes it.
                // Looked at again on later polls; the mark is cleared by the resume or a stop on purpose.
            }
            else
            {
                _justEnded.Remove(id);
                // A reviewer the commander is replacing is not ended for good: its replacement row is not there yet, and its queued jobs
                // are the replacement's to adopt (the commander drops them itself when the head moved).
                if (SessionMessenger.ReplacedBy(row, all, _state.CurrentWatchtower) is null
                    && IsBeingReplaced?.Invoke(row.Id) != true && IsBeingReplaced?.Invoke(row.SessionId) != true)
                {
                    _confirmedEnded[id] = 0;
                    DropJobs?.Invoke([row.Id, row.SessionId, .. row.EarlierSessionIds ?? []], "its worker ended");
                }
            }
        }
    }

    private void Forget(string id, string sessionId, bool keepStale = false)
    {
        if (!keepStale)
        {
            // The row's command-line answers go with it (#1844): its own session id, its earlier ones and the copies folded into it.
            // keepStale is a copy's own row given up for the row it folds into, whose answer is still the fold's.
            var earlier = _rows.TryGetValue(id, out var forgotten) ? forgotten.EarlierSessionIds ?? [] : [];
            foreach (var session in new[] { sessionId }.Concat(earlier).Concat(_rowOf.Where(c => c.Value == id).Select(c => c.Key)))
            {
                _resumeNamed.Remove(session);
                _resumeUnread.Remove(session);
            }
        }
        _justEnded.Remove(id);
        _confirmedEnded.TryRemove(id, out _);
        var goneRow = _rows.GetValueOrDefault(id);
        _rows.Remove(id);
        _pids.TryRemove(id, out _);
        Attachments?.Remove(id);
        _resumedAs.Remove(id);
        _endedAt.Remove(id);
        _stopped.Remove(id);
        _given.Remove(id);
        _listedNames.Remove(id);
        _listed.Remove(id);
        _jobRecords.Remove(id);
        _endedAnswers.TryRemove(id, out _);
        _transcripts.Remove(sessionId);
        foreach (var copy in _rowOf.Where(c => c.Value == id).Select(c => c.Key).ToList())
        {
            _rowOf.Remove(copy);
        }
        if (!keepStale)
        {
            _stale.Remove(sessionId);
        }
        _state.RemoveSession(id);
        if (goneRow is not null)
        {
            SessionGone?.Invoke(goneRow);
        }
    }

    /// <summary>
    /// The rows a restored journal holds are the tracker's to end or discard too, though it never listed them. Taken when the
    /// tracker is made, not at its first poll: a row put by anyone else after that is not the tracker's, and the first poll
    /// may run at any moment after the host starts.
    /// </summary>
    private void Seed(DateTimeOffset now)
    {
        foreach (var row in _state.Snapshot().Sessions)
        {
            _rows[row.Id] = row;
            // An ended row's age counts from when it ended, not from this start: a node that updates itself several times a day never let one
            // reach the retention (DE1, 2026-12-31: 8,834 ended rows of 8,845, back to 22 days, with a retention of one).
            _endedAt[row.Id] = row.State is SessionState.Ended or SessionState.Failed ? row.EndedAt ?? row.LastResponseAt ?? row.StartedAt : now;
            if (row.Role != SessionRole.AdHoc && SessionRoles.MachinePrefixOf(row.Name) is { } kept)
            {
                _given[row.Id] = (new SessionRoleInfo(row.Role, row.Flight, row.Leg, null), kept);
            }
            // The resumes it followed, as the store kept them: without them, a restarted node would take each copy a
            // resume left behind for a session of its own, and the row's own copy for a new row.
            if (!row.SessionId.StartsWith(row.Id, StringComparison.Ordinal))
            {
                _rowOf[row.SessionId] = row.Id;
            }
            // Never its own: a row stored by a node that took an in-place resume for a copy lists its own id here.
            foreach (var earlier in row.EarlierSessionIds ?? [])
            {
                if (earlier != row.SessionId)
                {
                    _superseded.Add(earlier);
                }
            }
        }
    }

    private void Failed(string why)
    {
        // Once per outage, not once per poll.
        if (!_failing)
        {
            _logger.LogWarning("claude agents could not be listed ({Why}); the sessions stay as they were", why);
        }
        _failing = true;
    }
}
