using Pilot.Commands;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// The node's one watchtower session, <c>&lt;machine&gt;-watchtower</c>, kept running while there is something to watch
/// (<see cref="Watching"/>: a flight not landed, a job, a ring): started with Remote Control on so
/// the controller reaches it from claude.ai or a phone, briefed from the node's state, and fed every Ring and For-you
/// card as it opens. One that ended or failed is started again; one the usage limit stopped is resumed once the limit
/// resets. A watchtower that cannot be started rings, never stays silent.
/// <para>
/// It keeps its conversation: what it did and told the controller is worth more than a fresh brief. Long idle, or grown
/// past its share of the window, it is compacted instead (<see cref="Compactor"/>), so it wakes on a summary rather than
/// re-reading a long conversation whose prompt cache has gone cold. Stalls are the node's to find (<see cref="LegWatch"/>),
/// so it is not sent on rounds to keep its cache warm.
/// </para>
/// <para>
/// With nothing to watch it costs nothing: none is started, and one idle <see cref="QuietFor"/> after the last thing to
/// watch is stopped. A round every 50 minutes with no flight in the air spent 3.5M tokens in a day on "quiet". The next
/// flight, job or ring starts a fresh one, briefed from the state: cheaper than waking an old conversation whose cache
/// has gone cold.
/// </para>
/// </summary>
/// <remarks>
/// Which cards it was told is kept in memory: a node restarted finds its watchtower by name and takes the open cards
/// as told, since that session saw them; a fresh one has them in its brief.
/// <para>
/// Which brief it was started with is kept in a file (<see cref="BriefFile"/>), as a fingerprint of the brief's fixed part
/// (<see cref="Briefs.WatchtowerFingerprint"/>), because a say resumes the session and so keeps the brief it had: a node
/// updated to a changed brief finds one still running on the old, and starts a fresh one in its place before telling it
/// anything (#22). One whose start the node has no record of is taken as briefed by an older node.
/// </para>
/// <para>
/// Why it ends about two minutes after each reply (PIL815, SE1: 49 starts in 24 h, each "watchtower start"): it is a
/// <c>claude --bg</c> job (template bg, backend daemon), and Claude Code ends the process of such a job a minute or two after
/// its turn reaches a terminal state. Its <c>state.json</c> then reads done or blocked with <c>lastTerminalAt</c> set (a
/// blocked one has sometimes none), and the listing says "done (or blocked) with no process"; the session itself is whole and
/// resumes with its conversation. So the watchtower ends after every reply by design, not by a crash. It used to be met with a
/// fresh start on the next look whenever a flight was in the air and no card was untold to resume it with (<see cref="LookAsync"/>),
/// each one a cold read of the brief. Now an ended row whose job record reads a finished turn (<see cref="Sessions.ClaudeJobRecord.TurnFinished"/>)
/// with nothing untold is left ended: the next card resumes it in place while its cache is warm and a fresh one starts only
/// when it is cold or past <see cref="ResumeBelow"/>, and a chat resumes it through the messenger. Such an end is no churn
/// (<see cref="Health"/>). The session ledger still records it as Finished; only the row's <c>EndedBecause</c> text carries the
/// by-design wording ("Claude Code ended the job after its turn finished"). One that ended with no finished turn (a crash, or no record)
/// is started again as before.
/// </para>
/// </remarks>
public sealed partial class Watchtower(
    NodeState state, IWorkerLauncher launcher, Func<CommandRequest, CancellationToken, Task<CommandResult>> run, NodeOptions options, TimeProvider time) : BackgroundService
{
    /// <summary>Where this says what it would have said on stderr: the node's log (pilot #416), nothing for one built without.</summary>
    public TextWriter Error { get; set; } = TextWriter.Null;

    public const string Down = "watchtower-down";

    /// <summary>The model and effort the watchtower starts on; a test's watchtower passes none.</summary>
    public RoleModels Models { get; set; } = RoleModels.Unset;

    /// <summary>What wakes it on autopilot besides a new card (PIL1285): a stalled flight, a peer going or coming, a repeat; null for one built without.</summary>
    public AutopilotWakes? Wakes
    {
        get;
        set
        {
            field = value;
            if (value is not null)
            {
                value.Told = id =>
                {
                    lock (_tellsLock)
                    {
                        return Tells().ContainsKey(id);
                    }
                };
            }
        }
    }

    /// <summary>
    /// The standing jobs (#1858): a due run is said as its own message in the node's voice, once, when it is not on a turn. A due run counts as
    /// something to say (it starts or resumes the watchtower as an untold card does); a job alone keeps it live between runs no more than a quiet node does.
    /// </summary>
    public StandingJobs? Schedules { get; set; }

    // The job of the standing run last said, until the turn that answers it ends (OnChange's TurnEnded); null with none.
    private volatile string? _standingAsked;

    /// <summary>The standing runs to say to <paramref name="row"/> now: none while it is on a turn, so a run waits for the turn's end and is said once.</summary>
    private IReadOnlyList<StandingRun> DueRuns(SessionRow? row) =>
        Schedules is { } jobs && row is not { State: SessionState.Working or SessionState.Waiting } ? jobs.Pending : [];

    /// <summary>What holds a start while the 5-hour window is spent: the node's one gate, shared with the leg sweep and the compactor.</summary>
    public StartGate Gate { get; set; } = new(state, time);

    public const string Stopped = "watchtower-stopped";

    /// <summary>The Handled card that says a fresh watchtower was started, and why.</summary>
    public const string Started = "watchtower-started";

    /// <summary>The Handled card that says its start waits for the 5-hour window.</summary>
    public const string Waits = "watchtower-waits";

    /// <summary>The key the start gate says the watchtower's held start under, and the key its start ends the line of.</summary>
    internal const string WatchtowerGateKey = "watchtower";

    /// <summary>What its own raises are: a card it raised is never said back to it.</summary>
    public const string RaisedKind = "watchtower";

    /// <summary>How often it looks.</summary>
    public TimeSpan Interval { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How long a Ring card it was told may stay open before it is told once more, which wakes or starts it if it has gone.
    /// Told only once, an ended watchtower was never woken for a card it had heard of and left open: PIL338's review asked
    /// for changes and nobody sent the leg round until the person asked why nothing landed (SE1, 2026-10-27).
    /// </summary>
    public TimeSpan RetellAfter { get; init; } = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Whether any UI (GUI or TUI, local or over the LAN) is connected: on a node with no flight to watch it keeps the watchtower live,
    /// so a chat is relayed into the live process. A CLI command or an MCP call is no UI.
    /// </summary>
    public Func<bool> UiConnected { get; set; } = () => false;

    /// <summary>How long it is kept once there is nothing to watch and no UI is connected, idle, before it is stopped.</summary>
    public TimeSpan QuietFor { get; init; } = TimeSpan.FromMinutes(15);

    /// <summary>How long after a failed start the next one is tried.</summary>
    public TimeSpan RetryAfter { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>How long after its limit resets a stopped watchtower is resumed.</summary>
    public TimeSpan ResetMargin { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>How long a started watchtower has to show up in the listing before it counts as gone.</summary>
    public TimeSpan ShowUpGrace { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// How long after its last reply an ended watchtower is resumed rather than replaced: inside the prompt cache's hour, with a
    /// margin. Resumed warm, its context is read from the cache; past it, the whole context is read again at full price, more
    /// than a fresh one's brief, so a fresh one starts instead.
    /// </summary>
    public TimeSpan CacheWarmFor { get; init; } = TimeSpan.FromMinutes(55);

    /// <summary>The share of its context window past which an ended watchtower is replaced, not resumed, warm or not.</summary>
    public double ResumeBelow { get; init; } = 0.75;

    /// <summary>Claude Code's record of a job it started (state.json); null reads none. A started job whose record reads failed is a failed start.</summary>
    public Func<string, Sessions.ClaudeJobRecord?> JobRecord { get; init; } = _ => null;

    /// <summary>The node's version: a new release starts a parked watchtower again.</summary>
    public string Version { get; set; } = typeof(Watchtower).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
        .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion ?? "0.0.0";

    /// <summary>How many starts in a row failed for the same reason before the node stops trying on a timer.</summary>
    public int ParkAfter { get; init; } = 2;

    /// <summary>How it runs the CLI, socket and all: <see cref="Briefs.Run"/>.</summary>
    public string Pilot { get; init; } = "pilot";

    /// <summary>The allow rules its session starts with (<see cref="ClaudePermissions.SessionRules"/>), so its presses are never sent to the auto-mode classifier; null for none.</summary>
    public string[]? AllowedTools { get; init; }

    /// <summary>Completes when the session tracker has had its first look: before it, a running watchtower looks missing.</summary>
    public Func<Task> Ready { get; init; } = () => Task.CompletedTask;

    /// <summary>Its session name, <c>du1-watchtower</c>.</summary>
    public string Name { get; } = $"{options.Machine.ToLowerInvariant()}-watchtower";

    /// <summary>Where the fingerprint of the brief the running watchtower was started with is kept, in the node's data folder.</summary>
    public string BriefFile => Path.Combine(options.DataFolder, "watchtower-brief");

    /// <summary>
    /// Where the watchtower's rules are written when the node starts one; the brief names this path. In the watchtower's own folder, its
    /// working folder, so its first read of them is inside it and needs no leave asked of the person (the stream session allows calls
    /// inside that folder and asks for any outside it).
    /// </summary>
    public string RulesFile => Path.Combine(options.WatchtowerFolder, Briefs.WatchtowerRulesFileName);

    private readonly SemaphoreSlim _one = new(1, 1);
    private string? _briefed;
    private bool _briefedRead;
    /// <summary>
    /// What the watchtower was told of one card: when first, whether again, whether it was told to push it to the person's phone (#1861), and whether
    /// somebody other than the watchtower rang the card where it is, which asks for a push whatever its kind.
    /// </summary>
    private sealed record Tell(DateTimeOffset At, bool Retold = false, bool Pushed = false, bool Rung = false);

    // The cards a say under way marks for the phone: a ring answered meanwhile (TakePush) must not ask for the same push again.
    // Guarded by _tellsLock.
    private readonly HashSet<string> _pushing = new(StringComparer.Ordinal);

    // Each open card it was told, and when; a Ring card still open RetellAfter on is told once more. Kept per card in TellsFile
    // (read once, lazily, under _tellsLock), so a node restart or a replaced watchtower does not tell a card again.
    private readonly Lock _tellsLock = new();
    private Dictionary<string, Tell>? _tells;

    /// <summary>Where the cards the watchtower was told are kept, in the node's data folder: a line each, id, first told, then re-told, pushed and rung (1 or 0). A line of an older node has no pushed: such a card still open is pushed once.</summary>
    public string TellsFile => Path.Combine(options.DataFolder, "watchtower-told");

    private Dictionary<string, Tell> Tells()
    {
        if (_tells is not null)
        {
            return _tells;
        }
        var found = new Dictionary<string, Tell>(StringComparer.Ordinal);
        try
        {
            foreach (var line in File.Exists(TellsFile) ? File.ReadAllLines(TellsFile) : [])
            {
                var parts = line.Split('\t');
                if (parts.Length >= 2 && parts[0].Length > 0
                    && DateTimeOffset.TryParse(parts[1], System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var at))
                {
                    found[parts[0]] = new Tell(at, parts.Length > 2 && parts[2] == "1", parts.Length > 3 && parts[3] == "1", parts.Length > 4 && parts[4] == "1");
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Unreadable counts as nothing told.
        }
        return _tells = found;
    }

    private void SaveTells()
    {
        var tells = Tells();
        // A repeat task is a Handled line (closed from its birth) whose being told is what keeps its wake from being made again.
        var open = state.Cards().Where(c => c.State == CardState.Open || c.Kind == CardKinds.RepeatTask).Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        // A stall said is kept while its flight is in the air; a landed or gone flight's stalls go.
        var inAir = state.Flights().Where(Staleness.InAir).Select(f => f.Code).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var gone in tells.Keys.Where(id => !open.Contains(id) && !(AutopilotWakes.StallFlight(id) is { } code && inAir.Contains(code))).ToList())
        {
            tells.Remove(gone);
        }
        try
        {
            Directory.CreateDirectory(options.DataFolder);
            File.WriteAllLines(TellsFile, tells.Select(t =>
                string.Join('\t', t.Key, t.Value.At.ToString("O", System.Globalization.CultureInfo.InvariantCulture), t.Value.Retold ? "1" : "0", t.Value.Pushed ? "1" : "0", t.Value.Rung ? "1" : "0")));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Kept in memory all the same; a restarted node then tells those cards once more.
        }
    }
    private string? _jobId;

    // The one record of which row is the role's watchtower: set here, published on NodeState so the messenger reads the same one.
    private string? _job
    {
        get => _jobId;
        set
        {
            _jobId = value;
            state.CurrentWatchtower = value;
        }
    }

    private DateTimeOffset? _startedAt;
    private DateTimeOffset _nextTry = DateTimeOffset.MinValue;
    private DateTimeOffset? _resumedAfter;
    // The reset an early resume (PIL1770) was said for; kept apart from _resumedAfter so one that did not take still waits for the reset.
    private DateTimeOffset? _resumedEarlyFor;

    // The last failed start's reason and how many in a row had it; at ParkAfter the node stops trying until something changes.
    private string? _failReason;
    private int _failures;
    private bool _parked;
    private string? _failCounted;
    private string? _parkedVersion;
    private HashSet<string> _parkedOpen = [];

    // A row a say did not reach (the session is gone, or "No agent named ... is reachable"): its cards are held, and it is not said to
    // again until RetryAfter has passed, instead of failing on every look (DE1 2026-10-29 logged ~60 failed says).
    private string? _unreachableId;
    private DateTimeOffset _unreachableAt;
    private const string HeldMark = " Held for it: ";

    // An ended watchtower a resuming say did not reach: replaced by a fresh one, not said to again.
    private string? _resumeRefused;
    private bool _adopted;
    private bool _lastSayTransient;

    /// <summary>Consecutive says refused for a transient config read, to the same ended row, after which the session is taken as lost (#553).</summary>
    public int TransientTries { get; init; } = 3;

    /// <summary>How long the same row may keep refusing says for a transient config read before it is taken as lost (#553).</summary>
    public TimeSpan TransientFor { get; init; } = TimeSpan.FromMinutes(30);

    private string? _transientId;
    private int _transientCount;
    private DateTimeOffset _transientSince;
    private int _sayRuns;
    private string? _transientWhy;
    // Rows this node has stopped as a second watchtower; the sweep leaves them alone until the tracker shows them ended.
    private readonly HashSet<string> _stopped = new(StringComparer.Ordinal);
    // When there was last something to watch; the node's start counts, so one running then is kept QuietFor first.
    private DateTimeOffset? _watchingAt;

    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        try
        {
            // With the stopping token: a node that stops before the tracker's first poll runs never sees that poll complete,
            // and a wait without the token held its stop to the host's shutdown timeout.
            await Ready().WaitAsync(stopping);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        while (!stopping.IsCancellationRequested)
        {
            try
            {
                await LookAsync(stopping);
                await Task.Delay(Interval, time, stopping);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // As with the leg watch: a keeper that died on one bad look would be the silent derail itself.
                await Error.WriteLineAsync($"watchtower: one look failed, looking again: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Whether a row is a watchtower of this node, by id and not by name (pilot #517): its row id is a <see cref="Generation"/>'s
    /// job, or its session id (or an earlier one) is a generation's session. Renamed, it is still the node's. A background row
    /// of the watchtower's name counts too, which is how one an older node started is adopted into <see cref="Generations"/>.
    /// </summary>
    private bool IsWatchtower(SessionRow row)
    {
        if (row.Name == Name)
        {
            return true;
        }
        lock (_generationsLock)
        {
            _generations ??= LoadGenerations();
            // A plain loop: it is asked of every session row many times a poll, and a lambda here made one closure per row.
            foreach (var g in _generations)
            {
                if (g.Job == row.Id || g.SessionId is { } session && (row.SessionId == session || row.EarlierSessionIds?.Contains(session) == true))
                {
                    return true;
                }
            }
            return false;
        }
    }

    /// <summary>Whether the Claude session <paramref name="sessionId"/> is a watchtower's (<see cref="KnowsId"/>, or its row's).</summary>
    public bool IsWatchtowerSession(string sessionId) =>
        KnowsId(sessionId) || state.Sessions().Any(r => (r.SessionId == sessionId || r.EarlierSessionIds?.Contains(sessionId) == true) && IsWatchtower(r));

    /// <summary>Whether <paramref name="id"/> is a row id or a session id of a watchtower the node has had, whatever it is called now.</summary>
    public bool KnowsId(string id)
    {
        lock (_generationsLock)
        {
            _generations ??= LoadGenerations();
            return _generations.Any(g => g.Job == id || g.SessionId == id);
        }
    }

    /// <summary>
    /// The watchtower's row now: the one it started, else the newest the node knows as its watchtower, live first. Known by id
    /// (<see cref="IsWatchtower"/>), never by name: a say resumes it as a copy that Claude Code titles after its work, and taken
    /// by name the renamed current one was stopped as another (<see cref="StopOthersAsync"/>) after every answer (SE1,
    /// 2026-10-31: 44f74bec, d4ccbfc7, b61b72f3). Cards go to the current one only.
    /// </summary>
    public SessionRow? Current()
    {
        var rows = state.Sessions().Where(IsWatchtower).ToList();
        if (rows.FirstOrDefault(r => r.Id == _job) is { } own)
        {
            if (!Live(own) || _stopped.Contains(own.Id) || _replaced.Contains(own.Id))
            {
                // The record never points at an ended or ending session while another watchtower row of this node is live.
                if (rows.Where(r => r.Id != own.Id && r.Kind == SessionKind.Background && Live(r) && !_stopped.Contains(r.Id) && !_replaced.Contains(r.Id))
                        .OrderByDescending(r => r.StartedAt).FirstOrDefault() is { } live)
                {
                    return live;
                }
            }
            return own;
        }
        // The session the node started has vanished from the list: an older ended one is never adopted in its place (pilot #542,
        // cf26a311 gone and fd282f70, ended 4 h earlier, named), so only a live one stands in and else the look starts a fresh one.
        var vanished = _job is not null;
        return rows.Where(r => !_replaced.Contains(r.Id) && (!vanished || Live(r))).OrderByDescending(Live).ThenByDescending(r => r.StartedAt).FirstOrDefault();
    }

    /// <summary>How the node words an end it chose itself: a replacement (a compaction or a brief-changed restart, the duplicate sweep).</summary>
    private const string ReplacedByPrefix = "replaced by";

    /// <summary>
    /// Whether the node chose this end (#1397): a replacement (<see cref="ReplacedByPrefix"/>) or a stop with the node on an upgrade
    /// (<see cref="SessionEndReasons.NodeStopped"/>). Such an end says nothing about how long a watchtower lives on its own.
    /// </summary>
    public static bool IsNodeMadeEnd(string? endedBecause)
    {
        if (endedBecause is null)
        {
            return false;
        }
        // SessionMessenger stores an end the watchtower asked for as "<by>: <why>", so the replacement wording sits behind that prefix.
        var asked = SessionEndReasons.Watchtower + ": ";
        var why = endedBecause.StartsWith(asked, StringComparison.Ordinal) ? endedBecause[asked.Length..] : endedBecause;
        return why.StartsWith(ReplacedByPrefix, StringComparison.Ordinal)
            || endedBecause.StartsWith(SessionEndReasons.NodeStopped, StringComparison.Ordinal);
    }

    /// <summary>The context the row's current watchtower generation started at (#1397), read through <see cref="Generations"/> so the first reading is stamped and kept; null when none is read yet.</summary>
    public long? StartTokensOf(SessionRow row)
    {
        var all = Generations();
        // Always the fresh start, never a compaction's own: a compaction generation is stamped only after a later reply, so judged on it the
        // look right after a compaction had no start, and a compaction that hardly shrank would lift its own bar (#1397).
        var latest = all.ToList().FindLastIndex(g => g.Job == row.Id && !g.IsCompaction);
        return latest >= 0 ? all[latest].StartTokens : null;
    }

    /// <summary>Whether the row's current watchtower generation was started with a Why beginning <paramref name="prefix"/>, from what the node keeps (#1397).</summary>
    public bool StartedByWhy(SessionRow row, string prefix)
    {
        var all = Generations();
        var latest = all.ToList().FindLastIndex(g => g.Job == row.Id);
        return latest >= 0 && all[latest].Why?.StartsWith(prefix, StringComparison.Ordinal) == true;
    }

    /// <summary>Where the watchtower sessions there have been are kept, in the node's data folder: a line each (<see cref="Generation"/>).</summary>
    public string SessionsFile => Path.Combine(options.DataFolder, "watchtower-sessions");

    /// <summary>One watchtower the node has had: the row it ran as, its latest Claude session (a say resumes it under a new id that holds the history), when it began and why.
    /// <c>AfterFinishedTurn</c>: whether its job record read a finished turn when it was first seen ended, which Claude Code does by design; null when not known.
    /// <c>StartTokens</c>: the context its first reading showed (brief plus Claude Code's own prompt), what the compactor judges growth against (#1397); null until read.</summary>
    public sealed record Generation(string Job, string? SessionId, DateTimeOffset StartedAt, string? Why,
        DateTimeOffset? EndedAt = null, DateTimeOffset? LastReplyAt = null, string? EndedBecause = null, bool? AfterFinishedTurn = null, bool Stream = false, long? StartTokens = null)
    {
        /// <summary>A compaction of a stream watchtower (<see cref="Compacted"/>) is a generation of its own, so the chat shows a divider, but no fresh start.</summary>
        public bool IsCompaction => Why == Compacted;
    }

    /// <summary>The <see cref="Generation.Why"/> of a stream watchtower's compaction.</summary>
    public const string Compacted = "compacted";

    private readonly Lock _generationsLock = new();
    private List<Generation>? _generations;

    /// <summary>
    /// Every watchtower there has been, oldest first: each start the node made (kept in <see cref="SessionsFile"/>, so a restarted
    /// node knows them and the chat reads the earlier conversations after the rows are archived) and any row of the watchtower's
    /// name the node has seen, which brings in one an older node started. Each one's latest session id follows its row.
    /// </summary>
    public IReadOnlyList<Generation> Generations()
    {
        lock (_generationsLock)
        {
            _generations ??= LoadGenerations();
            var changed = false;
            foreach (var row in state.Sessions().Where(IsWatchtower))
            {
                var at = _generations.FindIndex(g => g.Job == row.Id);
                if (at < 0)
                {
                    _generations.Add(new Generation(row.Id, row.SessionId, row.StartedAt, null));
                    at = _generations.Count - 1;
                    changed = true;
                }
                else if (_generations[at].SessionId != row.SessionId && !_compactingRows.ContainsKey(row.Id) && !_generations.Any(g => g.IsCompaction && g.Job.StartsWith(row.Id + CompactionMark, StringComparison.Ordinal)))
                {
                    // (A stream watchtower's compactions are generations of their own, which keep the sessions after them: this one keeps its own,
                    // and while a compaction is under way the new session id is the coming generation's, not this one's.)
                    _generations[at] = _generations[at] with { SessionId = row.SessionId };
                    changed = true;
                }
                var known = _generations[at];
                if (row.State is SessionState.Ended or SessionState.Failed && known.EndedAt is null)
                {
                    // Noted as the row is first seen ended: when it ended, when it last replied and why.
                    _generations[at] = known with { EndedAt = time.GetUtcNow(), LastReplyAt = row.LastResponseAt, EndedBecause = row.EndedBecause, AfterFinishedTurn = JobRecord(row.Id) is { TurnFinished: true } };
                    changed = true;
                }
                else if (known.EndedAt is not null && row.EndedBecause is { } because && because != known.EndedBecause)
                {
                    _generations[at] = known with { EndedBecause = because };
                    changed = true;
                }
                else if (known is { Stream: true, EndedAt: not null } && row.State is not (SessionState.Ended or SessionState.Failed))
                {
                    // A stream watchtower resumed after a crash is the same generation going on: its end is no longer one.
                    _generations[at] = known with { EndedAt = null, EndedBecause = null };
                    changed = true;
                }
            }
            foreach (var row in state.Sessions().Where(IsWatchtower))
            {
                // The row's own (fresh) generation takes the first reading that has one as its start. A compaction's generation is never
                // stamped: judged on it, the look right after a compaction had no start, and one that hardly shrank the context would lift its own bar.
                var latest = _generations.FindLastIndex(g => g.Job == row.Id);
                if (latest >= 0 && _generations[latest] is { StartTokens: null } g && row.ContextTokens > 0)
                {
                    _generations[latest] = g with { StartTokens = row.ContextTokens };
                    changed = true;
                }
            }
            if (changed)
            {
                _generations = [.. _generations.OrderBy(g => g.StartedAt)];
                SaveGenerations(_generations);
            }
            return [.. _generations];
        }
    }

    private void RememberStart(string job, string why)
    {
        lock (_generationsLock)
        {
            _generations ??= LoadGenerations();
            _generations.RemoveAll(g => g.Job == job);
            _generations.Add(new Generation(job, null, time.GetUtcNow(), why, Stream: Streams is not null));
            _generations = [.. _generations.OrderBy(g => g.StartedAt)];
            SaveGenerations(_generations);
        }
    }

    private List<Generation> LoadGenerations()
    {
        var found = new List<Generation>();
        try
        {
            foreach (var line in File.Exists(SessionsFile) ? File.ReadAllLines(SessionsFile) : [])
            {
                var parts = line.Split('\t');
                if (parts.Length >= 3 && DateTimeOffset.TryParse(parts[2], System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var at))
                {
                    found.Add(new Generation(parts[0], parts[1].Length == 0 ? null : parts[1], at, parts.Length > 3 && parts[3].Length > 0 ? parts[3] : null,
                        TimeAt(parts, 4), TimeAt(parts, 5), parts.Length > 6 && parts[6].Length > 0 ? parts[6] : null,
                        parts.Length > 7 && parts[7].Length > 0 ? parts[7] == "1" : null as bool?,
                        Stream: parts.Length > 8 && parts[8] == "1",
                        StartTokens: parts.Length > 9 && long.TryParse(parts[9], System.Globalization.CultureInfo.InvariantCulture, out var start) ? start : null as long?));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Unreadable counts as none kept: the rows of its name still bring back the sessions the node knows.
        }
        return found;
    }

    private static DateTimeOffset? TimeAt(string[] parts, int at) =>
        parts.Length > at && DateTimeOffset.TryParse(parts[at], System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var found) ? found : null;

    private static string Stamp(DateTimeOffset? at) => at?.ToString("O", System.Globalization.CultureInfo.InvariantCulture) ?? "";

    private static string OneLine(string? text) => (text ?? "").ReplaceLineEndings(" ").Replace('\t', ' ');

    private void SaveGenerations(List<Generation> generations)
    {
        try
        {
            Directory.CreateDirectory(options.DataFolder);
            File.WriteAllLines(SessionsFile, generations.Select(g =>
                string.Join('\t', g.Job, g.SessionId ?? "", g.StartedAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture), OneLine(g.Why),
                Stamp(g.EndedAt), Stamp(g.LastReplyAt), OneLine(g.EndedBecause), g.AfterFinishedTurn is { } finished ? finished ? "1" : "0" : "", g.Stream ? "1" : "", g.StartTokens?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "")));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Kept in memory all the same; the rows of its name bring back what a restart loses.
        }
    }

    /// <summary>More watchtowers started in the last hour than this is churning.</summary>
    public int MaxStartsPerHour { get; set; } = 3;

    /// <summary>Watchtowers that end a median of less than this after their last reply, over the last hour, are churning.</summary>
    public TimeSpan ShortLifetime { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>How many that replied and ended in the last hour it takes before their lifetime is judged.</summary>
    public int MinEndedToJudge { get; set; } = 2;

    /// <summary>
    /// How the watchtower is doing, from <see cref="Generations"/> and its row; null when the node keeps none. Churn is fresh starts
    /// per hour and ends with no finished turn: one Claude Code ended after its turn did so by design (PIL815) and is no churn, so it
    /// counts toward no lifetime either. So does an end the node made itself (<see cref="IsNodeMadeEnd"/>: a replacement or a stop with the
    /// node, #1397); a replacement is still a start, so the starts per hour keep counting it.
    /// </summary>
    public WatchtowerHealth? Health()
    {
        if (!options.Watchtower)
        {
            return null;
        }
        var now = time.GetUtcNow();
        var all = Generations();
        var row = Current();
        // A compaction is the same watchtower going on, under a divider in the chat: no start, so no churn.
        var lastHour = all.Count(g => !g.IsCompaction && now - g.StartedAt <= TimeSpan.FromHours(1));
        var last24 = all.Count(g => !g.IsCompaction && now - g.StartedAt <= TimeSpan.FromHours(24));
        var lifetimes = all
            .SelectMany(g => g is { EndedAt: { } end, LastReplyAt: { } replied } && now - end <= TimeSpan.FromHours(1) && g.AfterFinishedTurn != true && !IsNodeMadeEnd(g.EndedBecause) ? new[] { end - replied } : [])
            .Order()
            .ToList();
        TimeSpan? typical = lifetimes.Count == 0 ? null
            : lifetimes.Count % 2 == 1 ? lifetimes[lifetimes.Count / 2] : (lifetimes[lifetimes.Count / 2 - 1] + lifetimes[lifetimes.Count / 2]) / 2;
        var lastEnded = all.Where(g => g.EndedAt is not null).OrderByDescending(g => g.EndedAt).FirstOrDefault()?.EndedBecause;
        var churning = lastHour > MaxStartsPerHour || (lifetimes.Count >= MinEndedToJudge && typical < ShortLifetime);

        var summary = $"{lastHour} watchtower{(lastHour == 1 ? "" : "s")} in the last hour ({last24} in 24 h)";
        if (typical is { } after)
        {
            var secs = Math.Max(0, (int)Math.Round(after.TotalSeconds));
            var mins = (int)Math.Round(after.TotalMinutes);
            var span = secs < 60 ? $"{secs} second{(secs == 1 ? "" : "s")}" : $"{mins} minute{(mins == 1 ? "" : "s")}";
            summary += $"; each ended about {span} after its reply";
        }
        if (lastEnded is { Length: > 0 })
        {
            summary += $"; the last ended because: {lastEnded}";
        }
        return new WatchtowerHealth
        {
            State = row?.State,
            Id = row?.Id,
            StartedAt = row?.StartedAt,
            ContextTokens = row?.ContextTokens ?? 0,
            ContextWindow = row?.ContextWindow ?? 0,
            StartsLastHour = lastHour,
            StartsLast24h = last24,
            TypicalLifetimeAfterReply = typical,
            LastEndedBecause = lastEnded,
            Churning = churning,
            Summary = summary,
            Down = DownNow(),
        };
    }

    /// <summary>One For-you card while it churns, its text kept to the counts; closed once it calms down.</summary>
    private void KeepChurnCard(WatchtowerHealth? health)
    {
        if (health is not { Churning: true })
        {
            state.CloseCardsAbout(Verbs.WatchtowerTarget, "it calmed down", CardKinds.WatchtowerChurning);
            return;
        }
        const string title = "The watchtower keeps ending";
        var card = state.RaiseCard(CardBin.ForYou, CardKinds.WatchtowerChurning, Verbs.WatchtowerTarget, title, health.Summary, link: InAppLinks.Fleet);
        state.UpdateCard(card.Id, title, health.Summary, card.Choices, InAppLinks.Fleet);
    }

    private volatile bool _lastFromPerson;

    /// <summary>
    /// Notes who sent the latest message to the watchtower's session: the person (from the GUI chat, a TUI or a human's
    /// <c>pilot tell</c>) or the node (a card it says, a nudge). The watchtower's turn began with that message.
    /// </summary>
    public void NoteMessage(bool fromPerson, string? text = null)
    {
        _lastFromPerson = fromPerson;
        if (Fold(text) is not { Length: > 0 } folded)
        {
            return;
        }
        lock (_routed)
        {
            // A say the node routes reaches the session past the node too (resumed, it is a plain line), so what a non-person
            // said is kept to tell it from the person's; the person saying the same words again makes them theirs.
            _routed.Remove(folded);
            if (!fromPerson)
            {
                _routed.Add(folded);
                if (_routed.Count > MaxRouted)
                {
                    _routed.RemoveAt(0);
                }
            }
        }
    }

    /// <summary>How many of the latest non-person messages routed to the watchtower are kept.</summary>
    private const int MaxRouted = 64;

    private readonly List<string> _routed = [];

    /// <summary>
    /// Whether the watchtower is acting on a message the person sent it: its latest message was theirs, and its session has not
    /// gone idle since. Then what it asks for in the person's name is an assistant's ask (run at once, see <see cref="Autopilot"/>); on its own it
    /// is the lookout, who is never to do what is theirs.
    /// </summary>
    public bool ActingForPerson => _lastFromPerson && Current() is { State: SessionState.Working or SessionState.Waiting };

    /// <summary>
    /// The watchtower's transcripts, which are all the node has of what the person says to it on Remote Control: that goes to
    /// the session past the node. Null (a test's watchtower) reads none, so no word of the person's is ever found.
    /// </summary>
    public Sessions.TranscriptBook? Transcripts { get; set; }

    /// <summary>The shortest <c>--why</c> that can be matched to the person's message: a letter or two is in any message.</summary>
    private const int MinWordsLength = 6;

    /// <summary>
    /// The person's word for what the watchtower asks of a card: the words of the latest line that fed its current session's
    /// turn (<see cref="Sessions.TranscriptBook.LastPrompt"/>, meta lines included), when that line is the person's, its turn
    /// is still running, and <paramref name="command"/>'s <c>--why</c> quotes it or is quoted by it (whitespace and case
    /// folded). Null when there is none, and the watchtower stays fenced.
    /// </summary>
    public string? PersonsWord(CommandRequest command)
    {
        if (Transcripts is null || Fold(command.Why) is not { Length: > 0 } why
            || Current() is not { State: SessionState.Working or SessionState.Waiting, SessionId: { Length: > 0 } sessionId }
            || Transcripts.LastPrompt(sessionId) is not { } prompt || !IsPersons(prompt))
        {
            return null;
        }
        var said = Fold(prompt.Text);
        return said.Length > 0 && Quotes(said, why) ? command.Why?.Trim() : null;
    }

    /// <summary>
    /// Whether a line that fed the watchtower's turn is the person's: typed or resumed text (Remote Control, the GUI, a
    /// <c>tell</c>) or a cross-session message from the controller (the node relaying the person's words), and not the node's
    /// voice, another session's (<see cref="SessionVoice"/>), another node's watchtower, or a say the node routed for someone else. A message from any other session, the
    /// node's own envelope, a task finishing, a scheduled wake, a hand-back, a compaction or a slash command is not; nor is
    /// the session's first prompt, which is always its brief: Claude Code records it as typed with no <c>[node] </c> in
    /// front, and a fresh watchtower works through the open cards it lists with no line of the node's after it (the review of
    /// PIL473).
    /// </summary>
    private bool IsPersons(Sessions.TranscriptBook.TurnPrompt prompt)
    {
        if (prompt.First)
        {
            return false;
        }
        var persons = prompt.Origin switch
        {
            "human" => true,
            "peer" => string.Equals(prompt.From, Sessions.ClaudeCliDelivery.ControllerName, StringComparison.OrdinalIgnoreCase),
            _ => false,
        };
        var text = prompt.Text.TrimStart();
        if (!persons || text.StartsWith(NodeVoice.Prefix, StringComparison.Ordinal) || SessionVoice.Is(text) || text.StartsWith(Sessions.SessionMessenger.FromWatchtowerPrefix, StringComparison.Ordinal))
        {
            return false;
        }
        var said = Fold(text);
        lock (_routed)
        {
            return !_routed.Any(r => said == r || r.Length >= MinWordsLength && said.Contains(r, StringComparison.Ordinal));
        }
    }

    /// <summary>
    /// Whether <paramref name="why"/> is the person's message or quotes it: equal at any length (a one-word reply such as
    /// Allow), otherwise one holds the other on word boundaries and the shorter side is at least <see cref="MinWordsLength"/>
    /// long, so an ok or a yes never lets an unrelated reason through.
    /// </summary>
    private static bool Quotes(string said, string why)
    {
        if (said == why)
        {
            return true;
        }
        var (shorter, longer) = said.Length <= why.Length ? (said, why) : (why, said);
        if (shorter.Length < MinWordsLength)
        {
            return false;
        }
        for (var i = longer.IndexOf(shorter, StringComparison.Ordinal); i >= 0; i = longer.IndexOf(shorter, i + 1, StringComparison.Ordinal))
        {
            var before = i == 0 || !char.IsLetterOrDigit(longer[i - 1]);
            var after = i + shorter.Length == longer.Length || !char.IsLetterOrDigit(longer[i + shorter.Length]);
            if (before && after)
            {
                return true;
            }
        }
        return false;
    }

    private static string Fold(string? text) =>
        string.Join(' ', (text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant();

    private DateTimeOffset? _wokeAt;
    // The row a say resumed in place at _wokeAt, once it went through: the listing may show it ended a moment longer.
    private string? _wokeIn;

    private static bool Live(SessionRow row) => row.State is SessionState.Working or SessionState.Waiting or SessionState.Idle;

    /// <summary>
    /// What there is to watch, in words, or null for nothing: a flight not landed, a job running or waiting, a ring open
    /// (other than about the watchtower itself).
    /// </summary>
    public string? Watching()
    {
        if (state.Flights().FirstOrDefault(f => f.State != FlightState.Landed) is { } flight)
        {
            return $"{flight.Code} is {(flight.State == FlightState.Held ? "held" : "in the air")}";
        }
        if (state.LocalJobs().FirstOrDefault(j => j.State is JobState.Running or JobState.Queued) is { } job)
        {
            return $"job {job.Id} is {(job.State == JobState.Running ? "running" : "waiting")}";
        }
        if (Schedules?.Pending.FirstOrDefault() is { } due)
        {
            return $"standing job {due.JobId} is due";
        }
        return state.CardsForAll(openOnly: true).FirstOrDefault(c => c.Bin == CardBin.Ring && c.Subject != Verbs.WatchtowerTarget) is { } ring
            ? $"{ring.Id} rings"
            : null;
    }

    /// <summary>What keeps it live: <see cref="Watching"/>, else a connected UI, else null (the quiet stop applies after <see cref="QuietFor"/>).</summary>
    public string? Keeping() => Watching() ?? (UiConnected() ? "a UI is connected" : null);

    /// <summary>One look: keeps it running while there is something to watch, and tells it the cards it has not heard of.</summary>
    public async Task LookAsync(CancellationToken cancellationToken)
    {
        if (!options.Watchtower)
        {
            return;
        }
        await _one.WaitAsync(cancellationToken);
        try
        {
            var now = time.GetUtcNow();
            CloseStoredStreamRows();
            var row = Current();
            // Kept every look, so a row archived before anyone asked for the chat is still known by its session.
            Generations();
            KeepChurnCard(Health());
            RingLongAsks(now);
            var watching = Keeping();
            NoteHeld();
            if (watching is not null || _watchingAt is null)
            {
                _watchingAt = now;
            }
            if (!_adopted)
            {
                // A watchtower already running when the node starts saw the cards open now.
                _adopted = true;
                if (row is not null && Live(row))
                {
                    _job = row.Id;
                    TellAllOpen();
                }
            }
            if (row is not null && Live(row) && _job is not null && row.Id != _job && !StartInFlight())
            {
                // The recorded row ended or is being stopped and another one is live: the role moves to the live one.
                await Error.WriteLineAsync($"watchtower: the role moved to session {row.Id} from {_job}: the recorded one is no longer live");
                _job = row.Id;
                TellAllOpen();
            }
            // Every look: a watchtower of this node but the current, renamed or not, is stopped.
            await StopOthersAsync(row?.Id, cancellationToken);

            if (row is not null && !Live(row) && await RetryRestartAsync(row, now, cancellationToken))
            {
                return;
            }

            // A stream watchtower that ended with nobody asking it to (a crash, or a node that went).
            var unasked = Streams is null ? null : StreamToResume(row);
            if (watching is null)
            {
                if (unasked is not null && IsBriefCurrent)
                {
                    // Its person may reach it in the Claude app alone, and resumed it takes no turn until told something.
                    await ResumeAfterEndAsync(unasked, "nothing to watch yet", now, cancellationToken);
                    return;
                }
                // Nothing to watch: none is started, and an idle one goes once it has been quiet long enough.
                // A stream watchtower is never stopped for being quiet: it keeps its warm prompt cache, and idle it costs nothing (PIL855).
                if (Streams is null && row is { State: SessionState.Idle } && now - _watchingAt >= QuietFor)
                {
                    await StopQuietAsync(row, cancellationToken);
                }
                else if (row is { ApiError: null } && Live(row))
                {
                    // Its person may be away, and reach it in the Claude app alone.
                    await FollowAccountAsync(row, now, cancellationToken);
                }
                return;
            }

            if (row is { ApiError: { } error } && row.State != SessionState.Working)
            {
                await StoppedAsync(row, error, now, cancellationToken);
                return;
            }
            if (row is null || !Live(row))
            {
                CountFailedJob(now);
                if (_parked && !ParkedChanged())
                {
                    return;
                }
                if (_startedAt is { } started && now - started < ShowUpGrace && (row is null || row.Id != _job))
                {
                    return;
                }
                if (_startedAt is not null && _job is { } unseen && _failCounted != unseen && (row is null || row.Id != unseen)
                    && state.Sessions().All(s => s.Id != unseen))
                {
                    // Started, and never showed up past the grace: a failed start like any other.
                    _failCounted = unseen;
                    _startedAt = null;
                    _nextTry = now + RetryAfter;
                    if (NoteFailure($"the session it started never showed up within {ShowUpGrace.TotalMinutes:0} minutes"))
                    {
                        return;
                    }
                }
                if (unasked is not null && IsBriefCurrent)
                {
                    // Its conversation goes on, on --resume of the same session, never a fresh brief. One that dies at once is counted as
                    // a failed start (RetryAfter, ParkAfter).
                    await ResumeAfterEndAsync(unasked, watching, now, cancellationToken);
                    return;
                }
                // One that ended (its turn over, or stopped when quiet) on the brief it has: with cards untold and its cache warm the
                // say resumes it in place; otherwise a fresh one is started below, since something keeps it. That start costs a cold
                // read of the brief (SE1 began 83 in a day on 2026-10-25 when sessions ended after each turn), so watch the start count
                // in pilot status's send timings on a node like that.
                if (Streams is null && row is { State: SessionState.Ended } && IsBriefCurrent && row.Id != _resumeRefused)
                {
                    // Past the check above, something keeps it (a flight in the air, or a connected UI), so one that is not live is
                    // started with no card to wait for: chatting never waits for a cold start (PIL584). With cards untold and its cache
                    // warm, the say resumes it in place; otherwise a fresh one is started below, unless nothing is untold and its job
                    // record reads a finished turn (ended by design, PIL815), which is left ended.
                    if (_wokeAt is { } woke && row.Id == _job && now - woke < ShowUpGrace)
                    {
                        // Resumed in place a moment ago: the listing may still show it ended, which is no reason to start a second.
                        return;
                    }
                    var untold = Untold().Count > 0 || Wakes?.Pending.Count > 0 || DueRuns(row).Count > 0;
                    if (untold && Warm(row, now))
                    {
                        _job = row.Id;
                        _wokeAt = now;
                        var runsBefore = _sayRuns;
                        bool? told;
                        using (UnderWay())
                        {
                            told = await TellNewCardsAsync(row, cancellationToken);
                            _wokeIn = told == true ? row.Id : null;
                        }
                        if (told == false)
                        {
                            if (!_lastSayTransient)
                            {
                                // Not delivered: the next look starts a fresh one rather than trying this one again. A refusal that
                                // was a transient read of the config file keeps the session: it is tried again after the retry time (#542).
                                _resumeRefused = row.Id;
                            }
                            else if (_sayRuns != runsBefore)
                            {
                                // ... but not forever: the same row refusing past the bound is lost (#553).
                                if (_transientId != row.Id)
                                {
                                    _transientId = row.Id;
                                    _transientCount = 0;
                                    _transientSince = now;
                                }
                                _transientCount++;
                                if (_transientCount >= TransientTries || now - _transientSince >= TransientFor)
                                {
                                    _resumeRefused = row.Id;
                                    _transientWhy = $"its says kept failing on a config read ({_transientCount} tries over {(now - _transientSince).TotalMinutes:0} minutes)";
                                }
                            }
                        }
                        return;
                    }
                    if (!untold && JobRecord(row.Id) is { TurnFinished: true })
                    {
                        // Claude Code ended the job after its turn finished, which it does by design a minute or two after every reply
                        // (PIL815). With nothing to tell it is left ended, not replaced: the next card resumes it in place while warm
                        // and starts a fresh one when cold, and a chat resumes it through the messenger (PIL584).
                        return;
                    }
                }
                // Kept by the node by itself, so held while the 5-hour window is spent, and started by the next look once it has reset;
                // a restart asked for (restart-watchtower, or the card's button) is a person's, and goes ahead. One that ended unasked
                // and is here for its changed brief starts at once, under the hold a resume of it would have had (#2301).
                if (now >= _nextTry && !(unasked is not null ? HoldsComeBack() : Gate.Hold(WatchtowerGateKey, Models.StartLimit, Models.WeekLimit, Waits, Verbs.WatchtowerTarget, "The watchtower waits to start", model: Models.Model(RoleModels.Watchtower))))
                {
                    var lost = _transientWhy is { } cause && row is not null && row.Id == _resumeRefused ? $"{watching}, and the last one ended and {cause}" : null;
                    _transientWhy = null;
                    await StartAsync(lost ?? $"{watching}, and {(row is null ? "none was running" : $"the last one {row.State.ToString().ToLowerInvariant()}")}", cancellationToken);
                }
                return;
            }

            if (row.Id != _unreachableId)
            {
                state.CloseCardsAbout(Verbs.WatchtowerTarget, "it is running", Down);
            }
            ClearFailures();
            if (!IsBriefCurrent)
            {
                // A say would resume it on its old brief: a fresh one is told the new. A start that failed is tried again
                // after the retry time, as any other start is, not stopped and started on every look.
                if (now >= _nextTry && !_parked)
                {
                    await StartAsync("its brief changed since the node started it", cancellationToken, row);
                }
                return;
            }
            if (await FollowAccountAsync(row, now, cancellationToken))
            {
                return;
            }
            if (Streams is not null && row.State == SessionState.Idle && now >= _nextTry && StreamSettingDrift(row) is { } drift)
            {
                // The brain's model or effort changed in Settings: at its next idle it restarts on the new ones, in the same conversation.
                var change = $"the settings now say {drift.Model ?? "its model"}{(drift.Effort is null ? "" : " at " + drift.Effort)}, it ran on {row.Model}{(row.Effort is null ? "" : " at " + row.Effort)}";
                if (!Gate.Hold(WatchtowerGateKey, Models.StartLimit, Models.WeekLimit, Waits, Verbs.WatchtowerTarget, "The watchtower waits to restart on its new model", model: drift.Model ?? Models.Model(RoleModels.Watchtower)))
                {
                    if (await RelaunchOnSettingAsync(row, change, cancellationToken))
                    {
                        await Error.WriteLineAsync($"watchtower: restarted the stream session {row.Id} on its new model and effort: {change}");
                    }
                }
                return;
            }
            if (Streams is null && row.State == SessionState.Idle && Models.Model(RoleModels.Watchtower) is { } setting && Sessions.SessionModelCheck.ModelDiffers(setting, row.Model) && now >= _nextTry)
            {
                // Never mid-turn, and never by changing the model of the session: a fresh one on the setting.
                await StartAsync($"it ran on {row.Model}, the setting says {setting}", cancellationToken, row);
                return;
            }
            await TellNewCardsAsync(row, cancellationToken);
        }
        finally
        {
            NoteDown();
            _one.Release();
        }
    }

    /// <summary><c>restart-watchtower</c>: a fresh watchtower in place of the one running, if any.</summary>
    public async Task<string?> RestartAsync(string why, CancellationToken cancellationToken) =>
        (await RestartWithWayAsync(why, cancellationToken)).Error;

    /// <summary>The words a restart that joined a start in progress says, instead of starting a second watchtower.</summary>
    public const string JoinedWay = "joined the watchtower start already in progress; nothing new was started";

    /// <summary><see cref="RestartAsync"/> with how it went: a restart asked while a start is in flight joins it (<see cref="JoinedWay"/>) and launches nothing.</summary>
    public async Task<(string? Error, string? Way)> RestartWithWayAsync(string why, CancellationToken cancellationToken)
    {
        await _one.WaitAsync(cancellationToken);
        try
        {
            if (StartInFlight())
            {
                return (null, JoinedWay);
            }
            // Asked for by a person or a card, so it says why it does not go, and touches neither the running watchtower nor its failures (#916).
            if (Gate.Reboot?.Refusal is { } rebooting)
            {
                return ($"the watchtower does not restart: {rebooting}", null);
            }
            var row = Current();
            ClearFailures();
            return await StartAsync(why, cancellationToken, row is not null && Live(row) ? row : null) ? (null, null) : ("the watchtower did not start; its card says why", null);
        }
        finally
        {
            _one.Release();
        }
    }

    /// <summary>Whether the watchtower has a row that is working, waiting or idle now (an ended one is not live).</summary>
    public bool IsLive() => Current() is { } row && Live(row);

    /// <summary>The target a <c>tell</c> goes to: the watchtower's row, or why there is none to tell.</summary>
    public (string? Target, string? Error) TellTarget()
    {
        var row = Current();
        return row is not null && (Live(row) || row.State == SessionState.Ended)
            ? (Verbs.SessionTarget(row.Id), null)
            : (null, options.Watchtower && DownNow() is { } down ? WatchtowerWords.Down(down, time.GetUtcNow()) : KeepsNone);
    }

    private async Task StoppedAsync(SessionRow row, string error, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (row.ApiErrorResetsAt is not { } resets)
        {
            state.RaiseCard(CardBin.Ring, Stopped, Verbs.WatchtowerTarget, $"The watchtower was stopped by the API with no time it clears: {LegCommander.OneLine(error)}", $"{error}. The node cannot tell when it can resume it, so rings come straight to you until it runs again.",
                [new CardChoice { Label = "Start a fresh watchtower now", Verb = Verbs.RestartWatchtower, Target = Verbs.WatchtowerTarget, Args = ["stopped by the API"] }]);
            return;
        }
        if (now < resets + ResetMargin && Gate.Outage?.EndedEarly(row, now) is { } early
            && !(_resumedEarlyFor is { } earlyFor && earlyFor >= resets))
        {
            // The account limit ended before its reset (PIL1770): resume at once, once per stop. If it does not take, the reset wait applies.
            _resumedEarlyFor = resets;
            var carry = await run(new CommandRequest
            {
                Verb = Verbs.Say,
                Target = Verbs.SessionTarget(row.Id),
                Args = ["The limit that stopped you has ended. Carry on; `" + Pilot + " cards` shows what opened meanwhile."],
                Who = LegWatch.Who,
            }, cancellationToken);
            if (carry.Ok)
            {
                state.CloseCardsAbout(Verbs.WatchtowerTarget, "resumed after the limit ended early", Stopped);
                state.RaiseCard(CardBin.Handled, "watchtower-resumed", Verbs.WatchtowerTarget, "The watchtower resumed: its usage limit ended early",
                    $"{error}; the limit ended before its reset at {LocalMoment.Of(resets, now)} because {early}");
                return;
            }
        }
        if (now < resets + ResetMargin)
        {
            // The node resumes it by itself at the reset: a Handled line, not a card that needs someone.
            state.RaiseCard(CardBin.Handled, Stopped, Verbs.WatchtowerTarget, $"The watchtower hit the usage limit; it resumes at {resets.ToLocalTime():HH:mm}",
                $"{error}; until then no card reaches it, so rings come straight to you");
            return;
        }
        if (_resumedAfter is { } done && done >= resets)
        {
            // Resumed once for this reset to no effect: a fresh one instead.
            await StartAsync("it stayed stopped after its limit reset", cancellationToken, row);
            return;
        }

        _resumedAfter = resets;
        var result = await run(new CommandRequest
        {
            Verb = Verbs.Say,
            Target = Verbs.SessionTarget(row.Id),
            Args = ["The usage limit that stopped you has reset. Carry on; `" + Pilot + " cards` shows what opened meanwhile."],
            Who = LegWatch.Who,
        }, cancellationToken);
        if (result.Ok)
        {
            state.CloseCardsAbout(Verbs.WatchtowerTarget, "resumed after the limit reset", Stopped);
            state.RaiseCard(CardBin.Handled, "watchtower-resumed", Verbs.WatchtowerTarget, "The watchtower resumed after its usage limit reset");
        }
    }

    /// <summary>Starts a fresh watchtower, stopping <paramref name="replacing"/> first; false, with a ring, when it could not.</summary>
    private async Task<bool> StartAsync(string why, CancellationToken cancellationToken, SessionRow? replacing = null)
    {
        // A reboot request that stands starts no watchtower, whichever look asked, and stops none to replace it (#916).
        if (!options.Watchtower || Gate.Reboot?.Stands == true)
        {
            return false;
        }
        // Single flight across processes: an old and a new node overlapping an update must not both start one (#782). A lock held
        // means a start is in progress, which this caller joins.
        FileStream? gate = null;
        try
        {
            Directory.CreateDirectory(options.DataFolder);
            gate = new FileStream(StartLockFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1);
        }
        catch (IOException) when (File.Exists(StartLockFile))
        {
            await Error.WriteLineAsync("watchtower: a start is already in progress in another process, joined it");
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // No lock to be had (a folder that cannot be written): the in-process gate still holds.
        }
        try
        {
            if (JoinStartFromOtherProcess(replacing))
            {
                return true;
            }
            return await StartLockedAsync(why, cancellationToken, replacing);
        }
        finally
        {
            gate?.Dispose();
        }
    }

    /// <summary>Held by the one start in progress, in the node's data folder (<see cref="StartAsync"/>).</summary>
    public string StartLockFile => Path.Combine(options.DataFolder, "watchtower-start.lock");

    /// <summary>
    /// Whether a start is in flight: this node started one inside <see cref="ShowUpGrace"/> whose session has not been listed yet.
    /// A second start in that window is the doubled watchtower of #782.
    /// </summary>
    private bool StartInFlight() =>
        _startedAt is { } started && _job is { } job && time.GetUtcNow() - started is { } age && age >= TimeSpan.Zero && age < ShowUpGrace && state.Sessions().All(s => s.Id != job);

    /// <summary>
    /// Re-reads the generations file under the start lock: a start another process recorded inside <see cref="ShowUpGrace"/>, not yet
    /// listed or still live, is adopted as this node's own instead of being doubled.
    /// </summary>
    private bool JoinStartFromOtherProcess(SessionRow? replacing)
    {
        var now = time.GetUtcNow();
        lock (_generationsLock)
        {
            _generations ??= LoadGenerations();
            var added = LoadGenerations().Where(d => _generations.All(g => g.Job != d.Job)).ToList();
            if (added.Count > 0)
            {
                _generations = [.. _generations.Concat(added).OrderBy(g => g.StartedAt)];
            }
            // Any start inside the grace that is not this node's own current one, nor one it replaced, and has not ended: a start
            // another process made (its record may have been read in by an earlier look, so not only the ones added just now).
            // Only starts a node recorded (they carry a reason), not a row seen by name.
            var recent = _generations.Where(g => g.Why is not null && now - g.StartedAt is { } age && age >= TimeSpan.Zero && age < ShowUpGrace && g.Job != _job && g.Job != replacing?.Id && !_replaced.Contains(g.Job) && g.EndedAt is null
                && (state.Sessions().FirstOrDefault(s => s.Id == g.Job) is not { } row || Live(row))).OrderByDescending(g => g.StartedAt).FirstOrDefault();
            if (recent is null)
            {
                return false;
            }
            _job = recent.Job;
            _startedAt = recent.StartedAt;
            return true;
        }
    }

    private async Task<bool> StartLockedAsync(string why, CancellationToken cancellationToken, SessionRow? replacing)
    {
        // Under way from here until it is up or has failed: disposed as this returns, after all is noted of it.
        using var starting = UnderWay();
        if (replacing is not null)
        {
            // Never taken as current again, ended or not. An idle one is ended now, through the node's end-session path (stop confirmed,
            // jobs cancelled, reason ledgered); one mid-turn is told it is replaced once the fresh one has an id (StopOthersAsync), and
            // ended when idle or after the grace. One whose end did not take is not in _stopped: later looks end it again.
            _replaced.Add(replacing.Id);
            if (replacing.State != SessionState.Working)
            {
                await EndOneAsync(replacing, $"{ReplacedByPrefix} a fresh watchtower: {why}", time.GetUtcNow(), cancellationToken);
            }
        }

        // Every other live background watchtower the node still has is ended before the launch, not only the row passed as replacing and
        // not only on a later look (StopOthersAsync): the start at the 'none was running' path passes no replacing, and an idle one left
        // beside the fresh one is two watchtowers live under one name, so a say to that name is refused as ambiguous (#841). One mid-turn
        // (Working) keeps the tell-then-grace path of StopOthersAsync once the fresh one has an id; it is marked replaced here all the same.
        var endedBefore = new List<SessionRow>();
        foreach (var other in state.Sessions()
            .Where(r => r.Kind == SessionKind.Background && IsWatchtower(r) && Live(r) && r.Id != replacing?.Id && !_stopped.Contains(r.Id))
            .OrderBy(r => r.StartedAt)
            .ToList())
        {
            _replaced.Add(other.Id);
            if (other.State != SessionState.Working && await EndOneAsync(other, $"{ReplacedByPrefix} a fresh watchtower: {why}", time.GetUtcNow(), cancellationToken))
            {
                endedBefore.Add(other);
            }
        }
        if (endedBefore.Count > 0)
        {
            state.RaiseCard(CardBin.Handled, "watchtower-duplicate", Verbs.WatchtowerTarget,
                $"Stopped {(endedBefore.Count == 1 ? "another watchtower" : $"{endedBefore.Count} other watchtowers")} (one per node): {string.Join(", ", endedBefore.Select(r => $"{r.Name} ({r.Id})"))}");
        }

        var folder = options.WatchtowerFolder;
        var attemptedAt = time.GetUtcNow();
        string fingerprint;
        HashSet<string> alreadyTold;
        // The open cards as the brief lists them, and those it marks for the phone: claimed until the start is over, as a say's are.
        // What is shown on this machine only is not for it, but a remote device's request (Tellable).
        CardRow[] open = [.. state.Cards(openOnly: true).Where(c => c.Held is null && (!c.ThisMachineOnly || c.Kind == CardKinds.RemoteAsk))];
        HashSet<string> marked = [];
        // What was counted of unsent pushes was the watchtower's before this one.
        _unsent.Clear();
        try
        {
            Directory.CreateDirectory(folder);
            // Read before TellAllOpen runs: which cards an earlier watchtower already had, so the brief lists them as a summary (#665).
            lock (_tellsLock)
            {
                alreadyTold = [.. Tells().Keys];
                var asked = time.GetUtcNow();
                marked = [.. open.Where(c => Tellable(c) && PushDue(c, asked)).Select(c => c.Id)];
                _pushing.UnionWith(marked);
            }
            // The fixed rules are a file the brief points to, written fresh on every start so the file is the text the fingerprint covers (PIL855).
            Directory.CreateDirectory(options.WatchtowerFolder);
            File.WriteAllText(RulesFile, Briefs.WatchtowerRules(Name, Pilot, options.Machine, stream: Streams is not null, autopilot: Models.Autopilot));
            var rebootFile = RebootPrep.FileForKey(RebootPrep.FolderIn(options.DataFolder), "watchtower");
            var brief = Briefs.Watchtower(Name, state.Flights(), state.Legs(), open, Pilot, Models.Model(RoleModels.Watchtower), options.Machine, alreadyTold, StaleSection.Read(state, time.GetUtcNow(), Models.Stale), state.StandingOrders(), Path.GetFullPath(RulesFile), Schedules?.Standing(), time.LocalTimeZone, marked,
                reboot: rebootFile is { } saved ? (RebootPrep.ReadPathOf(saved.File), saved.Text) : null);
            fingerprint = BriefFingerprint();
            brief += Streams is null ? "" : AsksInClaude(open);
            var start = new WorkerStart(Name, folder, null, brief, Model: Models.Model(RoleModels.Watchtower), Effort: Models.Effort(RoleModels.Watchtower),
                // The bg session takes --remote-control; the stream session, a print-mode process, asks for Remote Control by a control request (PIL1861).
                RemoteControl: true,
                // A background session's AskUserQuestion blocks until someone answers it in claude agents, and a say to the chat is read only between tool calls: it asks in an ask block instead.
                // The stream watchtower keeps the tool: with --permission-prompt-tool stdio the question reaches the person's chat (PIL855).
                DisallowedTools: Streams is null ? ["AskUserQuestion"] : null,
                AllowedTools: AllowedTools,
                Reason: replacing is null ? SessionStartReasons.WatchtowerStart : SessionStartReasons.WatchtowerRestart);
            // The stream session is the node's own process: its brief is its first message, and its row is published from the stream.
            _job = Streams is not null ? await StartStreamAsync(start, why, cancellationToken) : await launcher.StartAsync(start, cancellationToken);
            if (rebootFile is { } read)
            {
                RebootPrep.MarkRead(read.File);
            }
            NoteTold(open.Where(c => marked.Contains(c.Id) && Briefs.ListsForPush(brief, c)), marked);
        }
        catch (Exception ex) when (ex is FlightException or IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // The launcher threw, but the session may have come up before it did: a live watchtower row begun since this attempt is
            // adopted, never answered with a second start.
            var attempted = time.GetUtcNow();
            if (state.Sessions().Where(r => r.Kind == SessionKind.Background && IsWatchtower(r) && Live(r) && r.StartedAt >= attemptedAt && !_replaced.Contains(r.Id))
                    .OrderByDescending(r => r.StartedAt).FirstOrDefault() is { } came)
            {
                _job = came.Id;
                _startedAt = attempted;
                RememberStart(came.Id, why);
                RecordBrief(BriefFingerprint());
                await Error.WriteLineAsync($"watchtower: the launcher failed ({ex.Message}) but session {came.Id} came up, adopted");
                Gate.Taken(WatchtowerGateKey);
                return true;
            }
            _nextTry = attempted + RetryAfter;
            _job = null;
            _startedAt = null;
            if (NoteFailure(ex.Message))
            {
                return false;
            }
            var untrusted = ex.Message.Contains("not trusted", StringComparison.OrdinalIgnoreCase);
            state.RaiseCard(CardBin.Ring, Down, Verbs.WatchtowerTarget, untrusted ? "The watchtower cannot start: its folder is not trusted" : "The watchtower could not be started",
                untrusted
                    ? $"Claude Code starts no background session in a folder never trusted. Press {LegCommander.TrustLabel(folder)} to trust {folder} (or run `claude` in it once by hand and accept the prompt, or start the node with --watchtower-folder <a trusted folder>); the node tries again every {RetryAfter.TotalMinutes:0} minutes."
                    : $"{ex.Message}; the node tries again in {RetryAfter.TotalMinutes:0} minutes",
                [.. untrusted ? [new CardChoice { Label = LegCommander.TrustLabel(folder), Verb = Verbs.Setup, Target = Verbs.NodeTarget, Args = ["trust", folder] }] : (CardChoice[])[],
                    new CardChoice { Label = "Start it now", Verb = Verbs.RestartWatchtower, Target = Verbs.WatchtowerTarget, Args = ["tried again from its card"] }],
                summary: untrusted
                    ? $"Press {LegCommander.TrustLabel(folder)} to trust {folder}, or run `claude` once there and answer yes to its prompt: Claude Code starts no background session in a folder it was never shown."
                    : $"{LegCommander.OneLine(ex.Message)}. The node tries again in {RetryAfter.TotalMinutes:0} minutes.");
            return false;
        }
        finally
        {
            lock (_tellsLock)
            {
                _pushing.ExceptWith(marked);
            }
        }

        Error.WriteLine($"watchtower: the role moved to session {_job}{(replacing is null ? "" : $" from {replacing.Id}")}: {why}");
        _startedAt = time.GetUtcNow();
        _resumedAfter = null;
        _resumedEarlyFor = null;
        _failCounted = null;
        RememberStart(_job, why);
        KeepChurnCard(Health());
        RecordBrief(fingerprint);
        TellAllOpen();
        CountSummaryAsRetell(alreadyTold);
        state.CloseCardsAbout(Verbs.WatchtowerTarget, "a fresh one started", Down, Stopped);
        state.RaiseCard(CardBin.Handled, Started, Verbs.WatchtowerTarget, $"Started a fresh watchtower: {why}");
        Gate.Taken(WatchtowerGateKey);
        await StopOthersAsync(_job, cancellationToken);
        return true;
    }

    /// <summary>A started job whose record reads failed is a failed start with that detail as its reason; counted once per job.</summary>
    private void CountFailedJob(DateTimeOffset now)
    {
        if (_job is not { } job || _failCounted == job || JobRecord(job) is not { Failed: true } record)
        {
            return;
        }
        _failCounted = job;
        _startedAt = null;
        _nextTry = now + RetryAfter;
        var reason = $"the session it started failed: {record.Detail ?? "no detail"}";
        if (NoteFailure(reason))
        {
            return;
        }
        state.RaiseCard(CardBin.Ring, Down, Verbs.WatchtowerTarget, "The watchtower could not be started",
            $"{reason}; the node tries again in {RetryAfter.TotalMinutes:0} minutes",
            [new CardChoice { Label = "Try now", Verb = Verbs.RestartWatchtower, Target = Verbs.WatchtowerTarget, Args = ["tried again from its card"] }]);
    }

    /// <summary>
    /// Counts a failed start; true when this one parks it (the same reason <see cref="ParkAfter"/> times in a row), with its one
    /// Ring card raised or updated. A different reason counts afresh.
    /// </summary>
    private bool NoteFailure(string reason)
    {
        _failures = reason == _failReason ? _failures + 1 : 1;
        _failReason = reason;
        if (_failures < ParkAfter)
        {
            return false;
        }
        _parked = true;
        _parkedVersion = Version;
        const string title = "The watchtower cannot start";
        var detail = $"{reason}; it failed {_failures} times in a row for this reason, so the node stopped trying on a timer. "
            + "It tries again when a new node release is installed or when a card is closed.";
        CardChoice[] choices = [FreshNow];
        var card = state.RaiseCard(CardBin.Ring, Down, Verbs.WatchtowerTarget, title, detail, choices);
        state.UpdateCard(card.Id, title, detail, choices, null);
        _parkedOpen = [.. state.Cards(openOnly: true).Select(c => c.Id)];
        return true;
    }

    /// <summary>Whether something changed that retries a parked watchtower: a new release, or a card closed since it parked; the count is reset then.</summary>
    private bool ParkedChanged()
    {
        var open = state.Cards(openOnly: true).Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        if (Version == _parkedVersion && _parkedOpen.All(open.Contains))
        {
            return false;
        }
        ClearFailures();
        _nextTry = DateTimeOffset.MinValue;
        return true;
    }

    private void ClearFailures()
    {
        _failReason = null;
        _failures = 0;
        _parked = false;
        _parkedOpen = [];
    }

    /// <summary>How long a replaced watchtower still mid-turn is given, once told, before it is ended all the same.</summary>
    public TimeSpan ReplacedGrace { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>How long after an end that did not take the same session is ended again.</summary>
    public TimeSpan EndRetryAfter { get; init; } = TimeSpan.FromMinutes(1);

    // Rows the node replaced (never current again), the mid-turn ones told so, when each one's grace began, and when each end was last tried.
    private readonly HashSet<string> _replaced = new(StringComparer.Ordinal);
    private readonly HashSet<string> _toldReplaced = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _graceFrom = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _endTried = new(StringComparer.Ordinal);

    /// <summary>
    /// Ends a watchtower session as <c>pilot session end</c> does (<see cref="Verbs.EndSession"/> run as the node: the stop confirmed
    /// by the messenger, its jobs cancelled, the reason ledgered, a card raised when the stop did not take). It joins <c>_stopped</c>
    /// only once confirmed, so a later look tries a session still live again. False when it was not confirmed or was tried lately.
    /// </summary>
    private async Task<bool> EndOneAsync(SessionRow row, string why, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (_endTried.TryGetValue(row.Id, out var tried) && now - tried < EndRetryAfter)
        {
            return false;
        }
        _endTried[row.Id] = now;
        CommandResult result;
        try
        {
            result = await run(new CommandRequest { Verb = Verbs.EndSession, Target = Verbs.SessionTarget(row.Id), Args = [why], Who = LegWatch.Who }, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            await Error.WriteLineAsync($"watchtower: ending {row.Id} failed: {ex.Message}");
            return false;
        }
        if (!result.Ok)
        {
            await Error.WriteLineAsync($"watchtower: ending {row.Id} was not confirmed, tried again after {EndRetryAfter.TotalSeconds:0} s: {result.Error}");
            return false;
        }
        _stopped.Add(row.Id);
        _endTried.Remove(row.Id);
        return true;
    }

    /// <summary>
    /// One watchtower per node: ends every live background watchtower row but <paramref name="keep"/>, and says which in one Handled
    /// line. A replaced one mid-turn is told once (the node's voice) and ended when idle or after <see cref="ReplacedGrace"/>; one
    /// whose end did not take is ended again on a later look. An interactive session is someone's terminal, never ended.
    /// </summary>
    private async Task StopOthersAsync(string? keep, CancellationToken cancellationToken)
    {
        // Known by id (IsWatchtower), whatever its name or role now: a renamed one is still the node's. Ones whose end was confirmed
        // wait for the tracker to show them ended, and are not ended and reported again on every look.
        var others = state.Sessions()
            .Where(r => r.Kind == SessionKind.Background && IsWatchtower(r) && Live(r) && r.Id != keep && !_stopped.Contains(r.Id))
            .OrderBy(r => r.StartedAt)
            .ToList();
        if (others.Count == 0)
        {
            return;
        }
        var now = time.GetUtcNow();
        var ended = new List<SessionRow>();
        foreach (var other in others)
        {
            var replaced = _replaced.Contains(other.Id);
            if (other.State == SessionState.Working && !await GraceOverAsync(other, keep, now, cancellationToken))
            {
                continue;
            }
            var why = replaced ? $"{ReplacedByPrefix} {keep ?? "a fresh watchtower"}" : $"a second watchtower beside {keep ?? "the current one"}";
            if (await EndOneAsync(other, why, now, cancellationToken))
            {
                ended.Add(other);
            }
        }
        if (ended.Count > 0)
        {
            state.RaiseCard(CardBin.Handled, "watchtower-duplicate", Verbs.WatchtowerTarget,
                $"Stopped {(ended.Count == 1 ? "another watchtower" : $"{ended.Count} other watchtowers")} (one per node): {string.Join(", ", ended.Select(r => $"{r.Name} ({r.Id})"))}");
        }
    }

    /// <summary>
    /// Tells a session mid-turn it is replaced, until the say is delivered once; true when <see cref="ReplacedGrace"/> has passed
    /// since the first try, told or not, so a session the tell never reaches is still ended.
    /// </summary>
    private async Task<bool> GraceOverAsync(SessionRow row, string? by, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (!_graceFrom.TryGetValue(row.Id, out var from))
        {
            _graceFrom[row.Id] = from = now;
        }
        if (now - from >= ReplacedGrace)
        {
            return true;
        }
        if (_toldReplaced.Contains(row.Id))
        {
            return false;
        }
        var line = $"You are replaced by session {by ?? "a fresh one"}. Finish what you are on and keep nothing only you hold; the node ends this session when you are idle.";
        try
        {
            var result = await run(new CommandRequest { Verb = Verbs.Say, Target = Verbs.SessionTarget(row.Id), Args = [line], Who = LegWatch.Who }, cancellationToken);
            if (result.Ok)
            {
                _toldReplaced.Add(row.Id);
            }
            else
            {
                await Error.WriteLineAsync($"watchtower: telling {row.Id} it is replaced failed, tried again on the next look: {result.Error}");
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            await Error.WriteLineAsync($"watchtower: telling {row.Id} it is replaced failed, tried again on the next look: {ex.Message}");
        }
        return false;
    }

    /// <summary>Ends a watchtower with nothing left to watch, and says so; the next thing to watch starts a fresh one.</summary>
    private async Task StopQuietAsync(SessionRow row, CancellationToken cancellationToken)
    {
        if (!await EndOneAsync(row, $"quiet: no flight in the air and no UI connected for {QuietFor.TotalMinutes:0} minutes", time.GetUtcNow(), cancellationToken))
        {
            // Not confirmed: kept as current, so the next look ends it again; the messenger's card says when it will not stop.
            return;
        }
        _job = null;
        _startedAt = null;
        state.RaiseCard(CardBin.Handled, "watchtower-parked", Verbs.WatchtowerTarget,
            "Stopped the watchtower: no flight in the air, no UI",
            $"No flight in the air and no UI connected for {QuietFor.TotalMinutes:0} minutes; a flight taking off or a UI connecting resumes it within the hour, else starts a fresh one.");
    }

    // A stream watchtower's model is not part of it: a changed model restarts the process on --resume at its next idle (RelaunchOnSettingAsync),
    // in the same conversation, instead of ending it for a fresh generation on a new brief.
    internal string BriefFingerprint() => Briefs.WatchtowerFingerprint(Name, Pilot, Streams is null ? Models.Model(RoleModels.Watchtower) : null, options.Machine, stream: Streams is not null, autopilot: Models.Autopilot);

    /// <summary>The fingerprint of the brief the running watchtower was started with, or null when the node has no record of it.</summary>
    private string? Briefed()
    {
        if (!_briefedRead)
        {
            _briefedRead = true;
            try
            {
                _briefed = File.Exists(BriefFile) ? File.ReadAllText(BriefFile).Trim() : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Unreadable counts as no record: one fresh watchtower, rather than one on a brief nobody can vouch for.
            }
        }
        return _briefed;
    }

    private void RecordBrief(string fingerprint)
    {
        _briefed = fingerprint;
        _briefedRead = true;
        try
        {
            Directory.CreateDirectory(options.DataFolder);
            File.WriteAllText(BriefFile, fingerprint);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Kept in memory all the same; a restarted node then finds no record and starts one afresh.
        }
    }

    /// <summary>
    /// The brief's summary block told a fresh watchtower the cards in <paramref name="listed"/>, promising it would not hear them
    /// again, so each counts as re-told: no later look says it to the new session as a card that opened, except one to mark it for the phone
    /// (<see cref="PushDue"/>) when its push falls due later, or the brief had no room for it.
    /// </summary>
    private void CountSummaryAsRetell(HashSet<string> listed)
    {
        lock (_tellsLock)
        {
            var tells = Tells();
            var changed = false;
            foreach (var id in listed)
            {
                if (tells.TryGetValue(id, out var told) && !told.Retold)
                {
                    tells[id] = told with { Retold = true };
                    changed = true;
                }
            }
            if (changed)
            {
                SaveTells();
            }
        }
    }

    /// <summary>Takes every open card as told: a fresh watchtower has them in its brief. None is taken as pushed by that: the ones its brief marked are noted at the start, and the next look says any other to push.</summary>
    private void TellAllOpen()
    {
        var now = time.GetUtcNow();
        lock (_tellsLock)
        {
            var tells = Tells();
            var added = false;
            foreach (var card in state.Cards(openOnly: true).Where(c => c.Held is null))
            {
                added |= tells.TryAdd(card.Id, new Tell(now));
            }
            if (added)
            {
                SaveTells();
            }
        }
    }

    /// <summary>
    /// The open cards it has not heard of, oldest first: not its own, not Handled lines, not about itself; and once, a Ring
    /// card it was told <see cref="RetellAfter"/> ago that is still open. A card whose push is due (<see cref="PushDue"/>) is said too, told before or
    /// not, a ring raised by hand included; never the card of its own ask (it waits while that is open, and reads a say only once it is answered)
    /// nor the one saying its push was not sent, which is the person's.
    /// </summary>
    internal List<CardRow> Untold()
    {
        Wakes?.Look();
        // A second occurrence is said with its find-the-cause task, not as a fresh card: it is left out only while that wake is pending
        // (said, it is marked told with it), so a say that fails or a restart before it never hides a card for good.
        var covered = Wakes?.Covered;
        var now = time.GetUtcNow();
        lock (_tellsLock)
        {
            var tells = Tells();
            return state.Cards(openOnly: true)
                .Where(c => Tellable(c) && covered?.Contains(c.Id) != true
                    && (PushDue(c, now) || c.Kind != RaisedKind
                        && (!tells.TryGetValue(c.Id, out var told) || c.Bin == CardBin.Ring && now - told.At >= RetellAfter && !told.Retold)))
                .OrderBy(c => c.At)
                .ToList();
        }
    }

    // Not a Handled line, not about itself, not its own ask, its unsent push nor its refused Remote Control. Nor a card that is shown on this machine only: that one asks what only the person at its screen can see, and other machines
    // show the watchtower's chat. But a remote device's request is told, so that the person hears of it on their phone: they are away, and it says nothing that the device does not know.
    private static bool Tellable(CardRow card) =>
        card.Bin != CardBin.Handled && card.Kind is not (AskKind or PushUnsentKind or RemoteRefusedKind) && card.Subject != Verbs.WatchtowerTarget && (!card.ThisMachineOnly || card.Kind == CardKinds.RemoteAsk)
        // A session's prompt that may end by itself is told once it rings (#2086): until then it bothers nobody.
        && !(card.Kind == CardKinds.SessionAsk && card.Bin == CardBin.ForYou);

    /// <summary>
    /// Whether the watchtower is to be told now to push <paramref name="card"/> to the person's phone (#1861): the phone table says so of the card
    /// as it stands (<see cref="PhonePush.Pushes"/>), or somebody rang it where it is, and nobody told it to push it before. Kept per card
    /// (<see cref="Tell.Pushed"/>) rather than read from "told before", so a ring first told as a For-you card, in a brief with no room for it or in a wake still has its
    /// push, and none has two. Under <c>_tellsLock</c>.
    /// </summary>
    private bool PushDue(CardRow card, DateTimeOffset now)
    {
        var told = Tells().GetValueOrDefault(card.Id);
        return told is not { Pushed: true }
            && (card.Bin == CardBin.Ring && told is { Rung: true }
                || PhonePush.Pushes(card.Kind, card.Bin, stillOpen: told is not null && now - told.At >= RetellAfter));
    }

    /// <summary>
    /// Takes the one push of card <paramref name="id"/>, which the watchtower itself just rang, so the answer can tell it to push: true once, and only
    /// for a card that rings now. One the ring judge or an investigator still holds is not taken, so it is said with the mark if it rings; one that is
    /// shown on this machine only never is.
    /// </summary>
    public bool TakePush(string id)
    {
        lock (_tellsLock)
        {
            if (state.FindCard(id) is not { State: CardState.Open, Bin: CardBin.Ring, ThisMachineOnly: false } card || _pushing.Contains(card.Id))
            {
                return false;
            }
            var tells = Tells();
            var told = tells.GetValueOrDefault(card.Id) ?? new Tell(time.GetUtcNow());
            if (told.Pushed)
            {
                return false;
            }
            tells[card.Id] = told with { Pushed = true };
            SaveTells();
            return true;
        }
    }

    /// <summary>Notes that somebody other than the watchtower rang the open card <paramref name="id"/> where it is: the next look says it, marked, unless it was pushed.</summary>
    public void NoteRung(string id)
    {
        lock (_tellsLock)
        {
            if (state.FindCard(id) is not { State: CardState.Open } card)
            {
                return;
            }
            var tells = Tells();
            tells[card.Id] = (tells.GetValueOrDefault(card.Id) ?? new Tell(time.GetUtcNow())) with { Rung = true };
            SaveTells();
        }
    }

    /// <summary>Whether an ended watchtower is resumed rather than replaced: its cache still warm, and room left in its window.</summary>
    private bool Warm(SessionRow row, DateTimeOffset now) =>
        row.LastResponseAt is { } last && now - last < CacheWarmFor
        && (row.ContextWindow <= 0 || row.ContextTokens < row.ContextWindow * ResumeBelow);

    /// <summary>
    /// Says the cards it has not heard of to it, in one message: null when there were none, else whether the say went through.
    /// </summary>
    private async Task<bool?> TellNewCardsAsync(SessionRow row, CancellationToken cancellationToken)
    {
        var told = await TellCardsAsync(row, cancellationToken);
        // A standing run is its own message, said only when nothing else was said this look (the say that was sent starts a turn): it waits for the next.
        return told is null ? await TellStandingAsync(row, cancellationToken) : told;
    }

    /// <summary>
    /// Says the oldest due standing run (#1858) as '[standing job sj1, every 1h] text' in the node's voice, through the same say path as the cards:
    /// null when none is due, else whether the say went through. One run a look, so each is a message and a turn of its own with an outcome of its
    /// own; the others wait for the next idle look. The run is marked said (its fingerprint kept) only once the say went through.
    /// </summary>
    private async Task<bool?> TellStandingAsync(SessionRow row, CancellationToken cancellationToken)
    {
        if (DueRuns(row).FirstOrDefault() is not { } due || Schedules is not { } jobs)
        {
            return null;
        }
        if (_unreachableId == row.Id && time.GetUtcNow() - _unreachableAt < RetryAfter)
        {
            return false;
        }
        if (jobs.Standing().FirstOrDefault(j => j.Id == due.JobId) is not { } job)
        {
            // Stopped since it was read as due.
            return null;
        }
        var text = StandingJobs.RunMessage(due.JobId, job.Every, due.Text);
        _sayRuns++;
        var result = await run(new CommandRequest { Verb = Verbs.Say, Target = Verbs.SessionTarget(row.Id), Args = [text], Who = LegWatch.Who,
            RequestId = $"standing:{row.Id}:{due.Key}" }, cancellationToken);
        _lastSayTransient = !result.Ok && result.Error is { } refused && Sessions.ClaudeCliDelivery.IsTransientConfigRead(refused);
        if (result.Ok)
        {
            _unreachableId = null;
            jobs.Said([due]);
            // The say began a turn (it is never said mid-turn): the turn end that follows records how this run came out.
            _standingAsked = due.JobId;
        }
        else
        {
            // The run stays pending (said once it goes through); held until the retry time like a card's say.
            _unreachableId = row.Id;
            _unreachableAt = time.GetUtcNow();
        }
        return result.Ok;
    }

    private async Task<bool?> TellCardsAsync(SessionRow row, CancellationToken cancellationToken)
    {
        var fresh = Untold();
        var wakes = Wakes?.Pending ?? [];
        if (fresh.Count == 0 && wakes.Count == 0)
        {
            return null;
        }
        if (_unreachableId == row.Id && time.GetUtcNow() - _unreachableAt < RetryAfter)
        {
            // Held: not said again until the retry time, and not rung per card.
            return false;
        }

        var wakeText = string.Join("\n\n", wakes.Select(w => w.Text));
        int retells;
        HashSet<string> marked;
        lock (_tellsLock)
        {
            var tells = Tells();
            var asked = time.GetUtcNow();
            retells = fresh.Count(c => tells.ContainsKey(c.Id));
            marked = [.. fresh.Where(c => PushDue(c, asked)).Select(c => c.Id)];
            _pushing.UnionWith(marked);
        }
        // The phone table (#1861) decides which cards the watchtower pushes: it is told by the mark, never left to decide alone.
        var composed = fresh.Count == 0 ? "" : CardNotice.Compose(fresh, c => marked.Contains(c.Id)) + AsksInClaude(fresh, row);
        var text = fresh.Count == 0 ? wakeText : wakes.Count == 0 ? composed : wakeText + "\n\n" + composed;
        _sayRuns++;
        CommandResult result;
        try
        {
            result = await run(new CommandRequest { Verb = Verbs.Say, Target = Verbs.SessionTarget(row.Id), Args = [text], Who = LegWatch.Who,
                // The same cards said to the same row twice (a slow resume, then a retry by relay) reach it once (PIL595). The marked ones are
                // named, so a card said again to mark it and the retell after it are two says.
                RequestId = $"cards:{row.Id}:{string.Join(',', fresh.Select(c => c.Id))}:{retells}{(marked.Count > 0 ? ":push=" + string.Join(',', marked) : "")}{string.Concat(wakes.Select(w => '|' + w.Key))}" }, cancellationToken);
            if (result.Ok)
            {
                NoteTold(fresh, marked);
            }
        }
        finally
        {
            lock (_tellsLock)
            {
                _pushing.ExceptWith(marked);
            }
        }
        _lastSayTransient = !result.Ok && result.Error is { } refused && Sessions.ClaudeCliDelivery.IsTransientConfigRead(refused);
        if (result.Ok)
        {
            _unreachableId = null;
            _transientId = null;
            _transientCount = 0;
            Wakes?.Sent(wakes);
            var now = time.GetUtcNow();
            lock (_tellsLock)
            {
                var tells = Tells();
                // The cards a wake was about (a repeat's task and its second card) are told with it.
                foreach (var id in wakes.SelectMany(w => w.Cards ?? []))
                {
                    tells.TryAdd(id, new Tell(now));
                }
                // A stall said is kept too, so a restarted node does not wake it again for the same stall (PIL1285).
                foreach (var stall in wakes.Where(w => AutopilotWakes.StallFlight(w.Key) is not null))
                {
                    tells.TryAdd(stall.Key, new Tell(now));
                }
                SaveTells();
            }
        }
        else
        {
            // Its cards stay untold: the next watchtower that starts has them in its brief. One ring says it is down.
            _unreachableId = row.Id;
            _unreachableAt = time.GetUtcNow();
            const string title = "The watchtower cannot be reached";
            var detail = $"{result.Error ?? "a say to it failed"}; its cards are held, not rung one by one, and the node tries again in {RetryAfter.TotalMinutes:0} minutes.";
            CardChoice[] choices = [new CardChoice { Label = "Try now", Verb = Verbs.RestartWatchtower, Target = Verbs.WatchtowerTarget, Args = ["tried again from its card"] }];
            state.RaiseCard(CardBin.Ring, Down, Verbs.WatchtowerTarget, title, detail, choices);
            NoteHeld();
        }
        return result.Ok;
    }

    // Records a say (or a start's brief) that went through: each card told (again, once its retell was due), and the marked ones pushed.
    private void NoteTold(IEnumerable<CardRow> said, HashSet<string> marked)
    {
        var now = time.GetUtcNow();
        lock (_tellsLock)
        {
            var tells = Tells();
            foreach (var card in said)
            {
                var pushed = marked.Contains(card.Id);
                tells[card.Id] = tells.TryGetValue(card.Id, out var was)
                    // One said again only to mark it keeps its retell.
                    ? was with { Retold = was.Retold || now - was.At >= RetellAfter, Pushed = was.Pushed || pushed }
                    : new Tell(now, Pushed: pushed);
            }
            SaveTells();
        }
    }

    /// <summary>Keeps the one watchtower-down ring saying how many cards are held for the watchtower.</summary>
    private void NoteHeld()
    {
        if (state.Cards(openOnly: true).FirstOrDefault(c => c.Kind == Down && c.Subject == Verbs.WatchtowerTarget) is not { } card)
        {
            return;
        }
        var held = Untold().Count;
        var detail = card.Detail ?? "";
        if (detail.IndexOf(HeldMark, StringComparison.Ordinal) is var at and >= 0)
        {
            detail = detail[..at];
        }
        if (held > 0)
        {
            detail += $"{HeldMark}{held} card{(held == 1 ? "" : "s")}, told to the next watchtower that starts.";
        }
        if (detail != card.Detail)
        {
            state.UpdateCard(card.Id, card.Title, detail, card.Choices, card.Link);
        }
    }
}
