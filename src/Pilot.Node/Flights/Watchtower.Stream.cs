using Pilot.Contracts;
using Pilot.Node.Sessions;

namespace Pilot.Node.Flights;

/// <summary>
/// The watchtower on a <see cref="StreamSession"/> (PIL855): one long-lived <c>claude -p --input-format stream-json</c> process the node
/// owns, so says and tells reach its standard input at once (mid-turn too: it reads them at its next step) and its prompt cache stays warm.
/// A fresh generation starts only on a changed brief (#22) or on request; a crash resumes the same session; a compaction is
/// <c>/compact</c> on its input, and a generation of its own so the chat shows a divider. Nothing stops or replaces it for being quiet,
/// for the age of its cache, or after a finished turn.
/// </summary>
/// <remarks>
/// The node publishes its <see cref="SessionRow"/> from the stream (Working or Idle, the watchtower role), straight to the state: the
/// session tracker follows listed sessions and leaves this one out (<see cref="OwnsSession"/>), so <see cref="Current"/>,
/// <see cref="Generations"/>, <see cref="NodeState.CurrentWatchtower"/> and the one-watchtower rule read it as they read any row.
/// </remarks>
public sealed partial class Watchtower : IStreamRoute
{
    /// <summary>
    /// How the watchtower's process is started. Set, the watchtower runs as a stream session; null keeps the <c>claude --bg</c> start of
    /// <see cref="IWorkerLauncher"/>, which a node still holding an older node's background watchtower, and the tests of that path, use.
    /// </summary>
    public IStreamProcessLauncher? Streams { get; set; }

    /// <summary>The ledger a stream watchtower's start, resume and stop are recorded in; null (a test's watchtower) records none.</summary>
    public SessionLedger? Ledger { get; set; }

    /// <summary>The start with its MCP config written (<see cref="ClaudeWorkerLauncher.WithMcp"/>); unchanged by default.</summary>
    public Func<WorkerStart, WorkerStart> Prepare { get; set; } = start => start;

    /// <summary>What a compaction generation's job is named after its row: <c>&lt;row&gt;.c1</c>, <c>&lt;row&gt;.c2</c>.</summary>
    private const string CompactionMark = ".c";

    // What a row's sessions have spent, and where that is read. One object per row, handed from the entry of one process to the next, so a relaunch
    // reads only what was added since, and a transcript deleted in between keeps what it had counted.
    private sealed class SpendBooks
    {
        /// <summary>Guards the three books: <see cref="Publish"/> runs on the reader thread and on the look.</summary>
        public Lock Gate { get; } = new();

        /// <summary>The transcript of each session id of the row, located once and kept, so a refresh reads only what was added.</summary>
        public Dictionary<string, SessionTranscripts> Transcripts { get; } = new(StringComparer.Ordinal);

        /// <summary>What each session id's transcript last counted: kept when the file is gone, so the spend never falls back to 0.</summary>
        public Dictionary<string, long> Spent { get; } = new(StringComparer.Ordinal);

        /// <summary>When an earlier session's transcript was looked for and not found (a past one is looked for again only after <see cref="WatchtowerChat.MissingLookAgain"/>).</summary>
        public Dictionary<string, DateTimeOffset> Missing { get; } = new(StringComparer.Ordinal);
    }

    // One entry per stream session the node has run this start (a replaced one still mid-turn lives beside the current), by row id.
    private sealed class StreamEntry(string rowId, WorkerStart start, DateTimeOffset startedAt)
    {
        public string RowId { get; } = rowId;
        public WorkerStart Start { get; } = start;
        /// <summary>When the row began: the first start of the conversation, kept across resumes.</summary>
        public DateTimeOffset StartedAt { get; } = startedAt;
        public StreamSession? Session { get; set; }
        /// <summary>The session of an entry that has started one; an entry without is a fault in the order of the stream's steps.</summary>
        public StreamSession Live => Session ?? throw new InvalidOperationException($"the stream entry {RowId} has no session yet");
        public DateTimeOffset ProcessStartedAt { get; set; }
        /// <summary>The Claude account this machine was signed in to when the process started, and so whose its link in the Claude app is; null when none was on record.</summary>
        public AccountRow? Account { get; init; }
        /// <summary>Whether that is another one by now: the link opens nothing for the person any more, and is not shown.</summary>
        public bool IsLinkOld { get; set; }
        /// <summary>Why this process was ended for a restart that could not start the next one: the node still has that to start. Null for any other end.</summary>
        public string? OwedRestart { get; set; }
        /// <summary>The place of its launch among the node's: the highest is the newest, whatever the clock says.</summary>
        public long Launched { get; init; }
        /// <summary>The Claude Code of this launch once it was found, and when: the process started, or the one <c>cmd.exe</c> runs.</summary>
        public (int Pid, DateTimeOffset ListedAt)? ClaudeCode { get; set; }
        public DateTimeOffset? LastResponseAt { get; set; }
        public List<string> Earlier { get; set; } = [];
        public string KnownSessionId { get; set; } = "";
        /// <summary>Why the node ended it, when it did; null for an end nobody asked for.</summary>
        public string? StopReason { get; set; }
        public int? ExitCode { get; set; }
        public string? ExitError { get; set; }
        public DateTimeOffset? EndedAt { get; set; }
        /// <summary>
        /// A /compact turn is under way. Kept in <see cref="CompactingRows"/> too, which <see cref="Generations"/> reads without the streams
        /// lock (it runs inside that lock elsewhere, so taking it there would invert the order).
        /// </summary>
        public bool Compacting
        {
            get => _compacting;
            set
            {
                _compacting = value;
                if (value)
                {
                    CompactingRows?.TryAdd(RowId, 0);
                }
                else
                {
                    CompactingRows?.TryRemove(RowId, out _);
                }
            }
        }

        private bool _compacting;

        /// <summary>The watchtower's set of rows mid-compaction, which <see cref="Compacting"/> keeps.</summary>
        public System.Collections.Concurrent.ConcurrentDictionary<string, byte>? CompactingRows { get; init; }
        public int Compactions { get; set; }
        public bool Counted { get; set; }

        /// <summary>What the row has spent, kept with the row: the entry of a resume takes over the one of the process before it.</summary>
        public SpendBooks Books { get; init; } = new();
    }

    /// <summary>
    /// Where the transcripts of the stream watchtower's sessions are read from, for its row's spend; null (a test's watchtower) counts none.
    /// The row's spend is what <see cref="SessionTranscripts"/> counts for any session, so the Sessions page, the ledger and the chat meter agree.
    /// </summary>
    public ClaudeProfile? Profile { get; set; }

    /// <summary>
    /// The weighted spend of the row: every message once, subagents included, summed over the current and the earlier session ids. A transcript
    /// not found leaves what it counted before. Read only at a turn's start and end and at an exit, never on streamed words.
    /// </summary>
    private long SpendOf(StreamEntry e, string current, IReadOnlyList<string> earlier)
    {
        var books = e.Books;
        lock (books.Gate)
        {
            if (Profile is { } profile)
            {
                var now = time.GetUtcNow();
                foreach (var id in earlier.Append(current).Distinct())
                {
                    if (!books.Transcripts.TryGetValue(id, out var transcripts))
                    {
                        var past = !string.Equals(id, current, StringComparison.Ordinal);
                        if (past && books.Missing.TryGetValue(id, out var lookedAt) && now - lookedAt < WatchtowerChat.MissingLookAgain)
                        {
                            continue;
                        }
                        var fresh = new SessionTranscripts(profile, id);
                        if (!fresh.Locate())
                        {
                            books.Missing[id] = now;
                            continue;
                        }
                        books.Missing.Remove(id);
                        books.Transcripts[id] = transcripts = fresh;
                    }
                    books.Spent[id] = transcripts.Refresh().SpendWeighted;
                }
            }
            return books.Spent.Values.Sum();
        }
    }

    private ChatNudge? _chatNudge;

    private ChatNudge Nudge => _chatNudge ??= new ChatNudge(time, state.NotifyChatChanged);

    /// <summary>
    /// The stream session of the current watchtower (the one <see cref="Current"/> names), while its process runs; null when there is
    /// none: a watchtower that is a <c>claude --bg</c> one, or that has ended.
    /// </summary>
    public StreamSession? CurrentStream()
    {
        if (Current() is not { } row)
        {
            return null;
        }
        lock (_streamsLock)
        {
            return _streams.TryGetValue(row.Id, out var entry) && entry.Session is { ExitCode: null } session ? session : null;
        }
    }

    /// <summary>The processes of this machine, which say what a <c>cmd.exe</c> the node started runs.</summary>
    public IProcessTable Processes { get; set; } = OsProcessTable.Instance;

    /// <summary>
    /// The Claude Code of the stream launched last, with its row id and when it was known to have that id; null when there was none, it has
    /// exited, or the node has ended it. An older one never stands in: a watchtower replaced in the middle of its turn does not count any more.
    /// The listing leaves a stream session out (<see cref="OwnsSession"/>), so this is how the node knows its own watchtower's process.
    /// <para>Where <c>claude</c> on the PATH is <c>claude.cmd</c> (an npm install on Windows) the node starts <c>cmd.exe</c>, and Claude Code
    /// is the process that one runs; null until it runs it.</para>
    /// </summary>
    public (string RowId, int ProcessId, DateTimeOffset ProcessStartedAt)? NewestStreamProcess()
    {
        StreamEntry? newest;
        int started;
        // From _streams alone, not through Current(): every command on the socket asks, and the look writes what Current() reads without a lock.
        lock (_streamsLock)
        {
            newest = _streams.Values.MaxBy(e => e.Launched);
            if (newest is not { StopReason: null, Session: { ExitCode: null } session })
            {
                return null;
            }
            if (newest.ClaudeCode is { } known)
            {
                return (newest.RowId, known.Pid, known.ListedAt);
            }
            started = session.ProcessId;
        }
        // Outside the lock: it reads the system's processes.
        if (ClaudeCodeOf(started, newest.ProcessStartedAt) is not { } found)
        {
            return null;
        }
        lock (_streamsLock)
        {
            newest.ClaudeCode = found;
        }
        return (newest.RowId, found.Pid, found.ListedAt);
    }

    private (int Pid, DateTimeOffset ListedAt)? ClaudeCodeOf(int started, DateTimeOffset startedAt)
    {
        if (Processes.EntryOf(started) is not { } entry || !entry.Name.Equals("cmd.exe", StringComparison.OrdinalIgnoreCase))
        {
            return (started, startedAt);
        }
        // A parent id can be an ended process's that cmd.exe has since, so what started before cmd.exe is not its child.
        if (Processes.StartOf(started) is not { } shellStart)
        {
            return null;
        }
        foreach (var child in Processes.Snapshot())
        {
            if (child.ParentPid == started && Processes.StartOf(child.Pid) is { } start && start >= shellStart - ProcessIdentity.Tolerance
                && SessionProcesses.IsClaudeCode(child, Processes.DetailsOf(child.Pid)?.CommandLine))
            {
                // Listed now, not at the launch: cmd.exe may start it after Start has returned.
                return (child.Pid, time.GetUtcNow());
            }
        }
        return null;
    }

    private long _launches;
    private readonly Dictionary<string, StreamEntry> _streams = new(StringComparer.Ordinal);
    // The rows whose stream is mid-compaction: between the new session's init and the compaction's result the row already carries the new
    // session id, and Generations must not write it onto the generation before (PIL770's CI, 2026-11-09).
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _compactingRows = new(StringComparer.Ordinal);
    private readonly Lock _streamsLock = new();
    // Starts, resumes and stops of the stream processes, one at a time: the look and a say that finds it ended both resume it.
    private readonly SemaphoreSlim _streamGate = new(1, 1);

    /// <summary>Whether <paramref name="sessionId"/> is, or was, a session of a stream watchtower the node runs: the tracker leaves its listing out.</summary>
    public bool OwnsSession(string sessionId)
    {
        lock (_streamsLock)
        {
            return _streams.Values.Any(e => e.KnownSessionId == sessionId || e.Earlier.Contains(sessionId));
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// An ended row of a stream watchtower that an earlier start of the node ran is taken too: a say to it goes to a stream process or is
    /// refused (<see cref="SendAsync"/>), and never starts a background copy by <c>claude --resume</c> (#2301). One that reads live is left to
    /// the tracker, so that a stop of it still ends a process.
    /// </remarks>
    public bool Handles(SessionRow row)
    {
        lock (_streamsLock)
        {
            if (_streams.ContainsKey(row.Id))
            {
                return true;
            }
        }
        return Streams is not null && row.State is SessionState.Ended or SessionState.Failed && Generations().Any(g => g.Stream && g.Job == row.Id);
    }

    /// <summary>The words of the watchtower's process, as it runs, for the node log.</summary>
    private void LogStream(string line)
    {
        try
        {
            Error.WriteLine($"watchtower: {line}");
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // A log that cannot be written is no reason to lose the stream.
        }
    }

    private WorkerStart StreamStartOf(string brief, string reason) =>
        new(Name, options.WatchtowerFolder, null, brief, Model: Models.Model(RoleModels.Watchtower), Effort: Models.Effort(RoleModels.Watchtower),
            // No disallowed tools: with --permission-prompt-tool stdio an AskUserQuestion reaches the chat as a question the person answers.
            // Remote Control is a control request the stream session writes once it is up (StreamSession.RemoteControlLine), not a flag.
            RemoteControl: true, AllowedTools: AllowedTools, Reason: reason);

    /// <summary>
    /// Starts a fresh stream watchtower with <paramref name="start"/>'s brief as its first message; returns its row id (the first eight
    /// of its session id). The process is ended again when the brief cannot be written to it.
    /// </summary>
    private async Task<string> StartStreamAsync(WorkerStart start, string why, CancellationToken cancellationToken)
    {
        // The stream session does not go through the launcher, whose backstop this is for it: while a reboot request stands none starts (#916).
        if (Gate.Reboot?.Refusal is { } rebooting)
        {
            throw new FlightException(rebooting);
        }
        await _streamGate.WaitAsync(cancellationToken);
        try
        {
            start = Prepare(start);
            var entry = Launch(start, resumeId: null, rowId: null, time.GetUtcNow(), []);
            Ledger?.Started(entry.RowId, start.Name, SessionRoles.Resolve(start.Name, background: true), start.Reason ?? SessionStartReasons.Other, start.Model);
            Publish(entry);
            try
            {
                // Up: anything sent while it started is written now, then the brief as its first message.
                await entry.Live.ReadyAsync(cancellationToken);
                await entry.Live.SendAsync(start.Brief, cancellationToken);
            }
            catch
            {
                // Ended by the node, so the next look starts a fresh one rather than resuming a conversation that never began.
                lock (_streamsLock)
                {
                    entry.StopReason = "its brief could not be written to it";
                }
                await entry.Live.DisposeAsync();
                throw;
            }
            LogStream($"a stream session {entry.RowId} runs the watchtower: {why}");
            return entry.RowId;
        }
        finally
        {
            _streamGate.Release();
        }
    }

    private StreamEntry Launch(WorkerStart start, string? resumeId, string? rowId, DateTimeOffset startedAt, IEnumerable<string> earlier, SpendBooks? books = null)
    {
        // Starting: what is sent to it before the caller has finished its bookkeeping (the row, the ledger) is held, and written by ReadyAsync.
        var session = StreamSession.Start(start, resumeId, Streams ?? throw new InvalidOperationException("no stream launcher"), time, LogStream, starting: true);
        var entry = new StreamEntry(rowId ?? session.SessionId[..Math.Min(8, session.SessionId.Length)], start, startedAt)
        {
            Session = session,
            ProcessStartedAt = time.GetUtcNow(),
            Launched = Interlocked.Increment(ref _launches),
            Account = Account?.Invoke(),
            Earlier = [.. earlier],
            KnownSessionId = session.SessionId,
            CompactingRows = _compactingRows,
            Books = books ?? new SpendBooks(),
        };
        lock (_streamsLock)
        {
            entry.Compactions = Generations().Count(g => g.IsCompaction && g.Job.StartsWith(entry.RowId + CompactionMark, StringComparison.Ordinal));
            _streams[entry.RowId] = entry;
        }
        // What only acts inside the watchtower's own folder is allowed here, as PIL843's gate allows a worker's calls inside its plane;
        // every other prompt and every question waits on the person, unless a rule the person kept (always allow) matches: the node answers
        // that alone, and tells Claude Code no updatedPermissions, so a revoked rule holds at once.
        LogAllowedProblem();
        session.AutoAnswer = ask =>
        {
            if (PermissionGate.SafeInPlane(options.WatchtowerFolder, options.WatchtowerFolder, ask.Tool, ask.Input)
                || PermissionGate.SafeInMemory(options.WatchtowerFolder, ask.Tool, ask.Input))
            {
                return AskAnswer.Allowed;
            }
            if (_allowed.Find(ask) is not { } rule)
            {
                return null;
            }
            // The ask never reaches Pending, so no Answered change says it: the chat page's last answers do, naming the rule.
            NoteAnswer(entry.RowId, ask, $"allowed by a kept rule: {rule.Words}");
            return AskAnswer.Allowed;
        };
        session.Changed += change => OnChange(entry, change);
        return entry;
    }

    /// <summary>Puts the row of <paramref name="e"/> into the node's state, as the stream sees it now.</summary>
    private void Publish(StreamEntry e)
    {
        var session = e.Live;
        SessionRow row;
        lock (_streamsLock)
        {
            var id = session.SessionId;
            if (id != e.KnownSessionId)
            {
                // Claude Code continued the conversation under another session id (a resume, a compaction): the row follows it.
                e.Earlier = [.. e.Earlier.Append(e.KnownSessionId).Distinct()];
                e.KnownSessionId = id;
            }
        }
        var spend = SpendOf(e, session.SessionId, e.Earlier.ToArray());
        lock (_streamsLock)
        {
            var id = session.SessionId;
            var tokens = session.ContextTokens;
            var code = e.ExitCode;
            // The model it runs on, as Claude Code named it at the start; the alias it was started with until then.
            var model = session.Model ?? e.Start.Model;
            row = new SessionRow
            {
                Id = e.RowId,
                SessionId = id,
                EarlierSessionIds = e.Earlier.Count > 0 ? [.. e.Earlier] : null,
                Name = e.Start.Name,
                Kind = SessionKind.Background,
                Cwd = e.Start.RepoPath,
                Role = SessionRole.Watchtower,
                Model = model,
                Effort = e.Start.Effort,
                ContextTokens = tokens,
                ContextWindow = ContextWindows.For(model, e.Start.Model, tokens),
                LastResponseAt = e.LastResponseAt,
                State = code is null ? session.Working ? SessionState.Working : SessionState.Idle
                    : e.StopReason is not null || e.OwedRestart is not null || code == 0 ? SessionState.Ended : SessionState.Failed,
                SpendWeighted = spend,
                StartedAt = e.StartedAt,
                RemoteControlUrl = e.IsLinkOld ? null : session.RemoteControlUrl,
                RemoteControlRefused = session.RemoteControlRefused,
                EndedBecause = code is null ? null
                    : e.StopReason ?? (e.OwedRestart is not null ? "it exited for a restart that could not be made yet" : $"it exited ({code}){(string.IsNullOrWhiteSpace(e.ExitError) ? "" : ": " + LegCommander.OneLine(e.ExitError))}"),
            };
        }
        state.PutSession(Ledger?.Stamp(row, e.EndedAt) ?? row);
    }

    private void OnChange(StreamEntry e, StreamSessionChange change)
    {
        // The chat page carries the stream live (PIL855): words nudge it at most ten times a second, everything else at once.
        if (change.Kind == StreamChangeKind.Text)
        {
            Nudge.Words();
        }
        else if (change.Kind is not StreamChangeKind.Init)
        {
            Nudge.Now();
        }
        switch (change.Kind)
        {
            case StreamChangeKind.Init or StreamChangeKind.TurnStarted or StreamChangeKind.RemoteControl:
                Publish(e);
                if (change.Kind == StreamChangeKind.Init)
                {
                    CheckTools(e);
                }
                if (change.Kind == StreamChangeKind.RemoteControl)
                {
                    RemoteControlAnswered(e.Live);
                }
                break;
            case StreamChangeKind.Asked when change.Ask is { } asked:
                if (!IsRemoteAsk(e, asked))
                {
                    RaiseAskCard(asked);
                }
                break;
            case StreamChangeKind.AnsweredInClaude when change is { Ask: { } question, Answers: { } answers }:
                _ = AnsweredInClaudeAsync(e, question, answers);
                break;
            case StreamChangeKind.Answered when change.Ask is { } answered:
                NoteAnswer(e.RowId, answered, change.Outcome ?? "answered");
                CloseAskCard(answered, change.Outcome ?? "answered");
                break;
            case StreamChangeKind.Refused when change.Command is { } command:
                Refused(command, change.Outcome ?? "a permission check");
                break;
            case StreamChangeKind.ToolFinished when change.Tool == PushTool:
                PushFinished(change.Outcome ?? "", change.Command);
                break;
            case StreamChangeKind.TurnEnded:
                lock (_streamsLock)
                {
                    e.LastResponseAt = time.GetUtcNow();
                }
                // The stream session's turn end is what the node trusts for a turn's end: the turn that answers a standing run
                // says what that run came to (#1858, StandingJobs.OutcomeOf).
                if (!e.Compacting && Interlocked.Exchange(ref _standingAsked, null) is { } standingJob)
                {
                    Schedules?.Ended(standingJob, StandingJobs.OutcomeOf(change.Turn));
                }
                if (e.Compacting)
                {
                    // Before the row is published with the session id it may have changed to: the chat's earlier segment keeps the old one.
                    CompleteCompaction(e, change.Turn);
                }
                Publish(e);
                break;
            case StreamChangeKind.Exited:
                lock (_streamsLock)
                {
                    e.ExitCode = change.ExitCode ?? -1;
                    e.ExitError = change.Error;
                    e.EndedAt = time.GetUtcNow();
                    e.Compacting = false;
                }
                // Its process went with the run unanswered: the next turn is not the run's.
                if (Interlocked.Exchange(ref _standingAsked, null) is { } unanswered)
                {
                    Schedules?.Ended(unanswered, change.Requested ? StandingJobs.StoppedOutcome : StandingJobs.FailedOutcome);
                }
                Publish(e);
                if (!change.Requested)
                {
                    LogStream($"the stream session {e.RowId} exited ({change.ExitCode}) with nobody asking: {(string.IsNullOrWhiteSpace(change.Error) ? "no word on stderr" : LegCommander.OneLine(change.Error))}");
                }
                break;
        }
    }

    /// <summary>A /compact turn ended: the conversation goes on as a generation of its own (<see cref="Compacted"/>), which the chat divides at.</summary>
    private void CompleteCompaction(StreamEntry e, TurnTiming? turn)
    {
        if (turn is { IsError: true })
        {
            e.Compacting = false;
            LogStream($"the compaction of {e.RowId} ended in error; no generation recorded");
            return;
        }
        lock (_generationsLock)
        {
            _generations ??= LoadGenerations();
            // The compaction generation gets no StartTokens of its own (#1397): the compactor judges growth against the row's fresh generation,
            // so a look right after a compaction has a start, and one that hardly shrank the context cannot lift its own bar.
            var n = ++e.Compactions;
            _generations.Add(new Generation($"{e.RowId}{CompactionMark}{n}", e.Live.SessionId, time.GetUtcNow(), Compacted, Stream: true));
            _generations = [.. _generations.OrderBy(g => g.StartedAt)];
            SaveGenerations(_generations);
            // Cleared only now, inside the lock Generations() holds: it sees the flag or the generation, never neither (else the row's
            // new session id would be written onto the generation before).
            e.Compacting = false;
        }
    }

    /// <summary>
    /// A node that stopped (or died) before the exit of its stream watchtower reached the state leaves the row as the snapshot last had it,
    /// Idle or Working, while the session ledger already says it ended (<see cref="SessionEndReasons.NodeStopped"/>). Nothing in this node
    /// runs it and nothing republishes it, so it would read live for ever. The ledger is the authority on how a session this node started
    /// ended: such a row is closed with the ledger's reason, and the resume (<see cref="StreamToResume"/>) then replaces it as it does any
    /// ended one. Only before this node has run a stream, and only a row the ledger closed.
    /// </summary>
    private void CloseStoredStreamRows()
    {
        if (Streams is null || Ledger is null)
        {
            return;
        }
        lock (_streamsLock)
        {
            if (_streams.Count > 0)
            {
                return;
            }
        }
        // Background watchtower rows the node itself ran as a stream (no Claude Code agent behind them); what closes one is the ledger's EndReason (checked below), not its kind.
        foreach (var row in state.Sessions().Where(r => r.Role == SessionRole.Watchtower && r.Kind == SessionKind.Background && r.State is not (SessionState.Ended or SessionState.Failed)))
        {
            if (Ledger.Find([row.SessionId, row.Id, .. row.EarlierSessionIds ?? []]) is { EndReason: { } why, EndedAt: var at })
            {
                state.PutSession(Ledger.Stamp(row with { State = SessionState.Ended, EndedBecause = why }, at));
            }
        }
    }

    /// <summary>What a stream watchtower that ended with nobody asking is resumed as: its row, session and history.</summary>
    private sealed record StreamResume(string RowId, string SessionId, DateTimeOffset StartedAt, string[] Earlier, StreamEntry? Entry)
    {
        /// <summary>Whether it goes on with the model and effort it ran on, whatever the settings say by now.</summary>
        public bool KeepsModel { get; init; }
    }

    /// <summary>
    /// The stream session to resume, when there is one: <paramref name="row"/> is one that ended with nobody asking (a crash), or there is
    /// no row at all and the newest generation on file is a stream one the node's own end left (a node that stopped or went). Not when the node
    /// or a person ended it (that is an end, not a crash). Whether its brief is still the current one is the caller's to ask
    /// (<see cref="IsBriefCurrent"/>): on a changed brief it is not resumed, but a fresh one takes its place (#22).
    /// </summary>
    private StreamResume? StreamToResume(SessionRow? row)
    {
        if (row is not null && row.State is not (SessionState.Ended or SessionState.Failed))
        {
            return null;
        }
        lock (_streamsLock)
        {
            if (_streams.Count > 0)
            {
                // This node ran it: its own record of how it ended says whether anybody asked.
                return row is not null && _streams.TryGetValue(row.Id, out var e) && e.StopReason is null && e.ExitCode is not null
                    ? new StreamResume(e.RowId, row.SessionId, e.StartedAt, [.. e.Earlier], e)
                    : null;
            }
        }
        // A node that restarted: nothing of it is in memory, and its row (restored from the journal, ended by the tracker as not listed, or
        // gone) says nothing; the newest generation on file does, when it is a stream one that ended with nobody asking.
        var all = Generations();
        if (all.LastOrDefault() is not { Stream: true, SessionId: { Length: > 0 } session } last)
        {
            return null;
        }
        var baseId = last.Job.Split('.')[0];
        var first = all.FirstOrDefault(g => g.Job == baseId) ?? last;
        if (row is not null && row.Id != baseId || !EndedUnasked(first.EndedBecause))
        {
            return null;
        }
        var earlier = all.Where(g => g.Job == baseId || g.Job.StartsWith(baseId + CompactionMark, StringComparison.Ordinal))
            .Select(g => g.SessionId).OfType<string>().Where(id => id != session).Distinct().ToArray();
        return new StreamResume(baseId, session, first.StartedAt, earlier, null);
    }

    /// <summary>Whether the watchtower last started was told the brief a fresh one would be told now.</summary>
    private bool IsBriefCurrent => Briefed() == BriefFingerprint();

    /// <summary>Whether a stream generation's end was nobody's decision: none noted, the node's own stop, the tracker not finding its process after a restart, or a crash.</summary>
    private static bool EndedUnasked(string? why) =>
        why is null or SessionEndReasons.NodeStopped || why.StartsWith("its process went", StringComparison.Ordinal) || why.StartsWith("it exited", StringComparison.Ordinal);

    private async Task ResumeAfterEndAsync(StreamResume dead, string watching, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (_parked && !ParkedChanged())
        {
            return;
        }
        if (now < _nextTry)
        {
            return;
        }
        if (dead.Entry is { Counted: false, EndedAt: { } ended } entry && ended - entry.ProcessStartedAt < ShowUpGrace)
        {
            // It died at once: a failed start, not a crash after service. Tried again after the retry time, and parked when the same thing keeps happening.
            entry.Counted = true;
            _nextTry = now + RetryAfter;
            var reason = $"the stream session exited at once ({entry.ExitCode})";
            if (!NoteFailure(reason))
            {
                RaiseDown("The watchtower keeps ending as it starts", $"{reason}: {LegCommander.OneLine(entry.ExitError ?? "no word on stderr")}");
            }
            return;
        }
        // It ran a moment before: the pace of the window does not hold it (#2301).
        if (HoldsComeBack())
        {
            return;
        }
        try
        {
            await _streamGate.WaitAsync(cancellationToken);
            try
            {
                await ResumeLockedAsync(dead, dead.Entry is null ? "the node started again" : "crashed", cancellationToken);
            }
            finally
            {
                _streamGate.Release();
            }
            _startedAt = now;
            _resumedAfter = null;
            await Error.WriteLineAsync($"watchtower: resumed the stream session {dead.RowId} after it ended ({watching})");
            state.CloseCardsAbout(Verbs.WatchtowerTarget, "it runs again", Down);
            Gate.Taken(WatchtowerGateKey);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            _nextTry = now + RetryAfter;
            if (!NoteFailure(ex.Message))
            {
                RaiseDown("The watchtower could not be resumed", ex.Message);
            }
        }
    }

    // The gate for a watchtower that ended with nobody asking, resumed or, on a changed brief, started fresh (#2301).
    private bool HoldsComeBack() =>
        Gate.HoldComeBack(WatchtowerGateKey, Models.WeekLimit, Waits, Verbs.WatchtowerTarget, StartWaits, model: Models.Model(RoleModels.Watchtower));

    // What the node does by itself about a card of RaiseDown.
    private string TriesAgain => $"the node tries again in {RetryAfter.TotalMinutes:0} minutes, in the same conversation";

    private void RaiseDown(string title, string why) => state.RaiseCard(CardBin.Ring, Down, Verbs.WatchtowerTarget, title, $"{why}; {TriesAgain}", [FreshNow]);

    // For a person who would not wait for what the node tries by itself.
    private static CardChoice FreshNow => new()
    {
        Label = "Start a fresh watchtower now", Verb = Verbs.RestartWatchtower, Target = Verbs.WatchtowerTarget, Args = ["asked for on its card"],
        Consequence = "Starts a fresh one, which knows nothing of the conversation so far.",
    };

    /// <summary>Starts the process again on <c>--resume</c> of the same session, in the same row; with <see cref="_streamGate"/> held. The one already running is returned as it is.</summary>
    private async Task<StreamEntry> ResumeLockedAsync(StreamResume plan, string why, CancellationToken cancellationToken)
    {
        lock (_streamsLock)
        {
            if (_streams.TryGetValue(plan.RowId, out var running) && running.Session is { ExitCode: null })
            {
                return running;
            }
        }
        using var starting = UnderWay();
        // The model and effort are the setting's as of now, not those the process ran on: a restart after a changed setting runs on the new ones.
        var wanted = plan.Entry?.Start ?? StreamStartOf("", SessionStartReasons.WatchtowerStart);
        var start = Prepare(!plan.KeepsModel && Models.Model(RoleModels.Watchtower) is { } model ? wanted with { Model = model, Effort = Models.Effort(RoleModels.Watchtower) } : wanted);
        var fresh = Launch(start, plan.SessionId, plan.RowId, plan.StartedAt, plan.Earlier, plan.Entry?.Books);
        if (plan.Entry?.Session is { } old)
        {
            _ = old.DisposeAsync().AsTask();
        }
        // One this node resumed was not running when it started: it has not seen the open cards.
        _adopted = true;
        // It runs from here on, told something or not: a node that dies before its next turn is followed by one that goes on with it.
        Ledger?.Resumed([plan.SessionId, plan.RowId, .. plan.Earlier], why, runs: true);
        _job = plan.RowId;
        Publish(fresh);
        // Up again: whatever was sent while it restarted is written now, in order.
        await fresh.Live.ReadyAsync(cancellationToken);
        return fresh;
    }

    /// <summary>
    /// The model and effort the settings now ask for when the running stream watchtower of <paramref name="row"/> was started on others
    /// (the setting changed since); null when it runs on them, or is not a stream session.
    /// </summary>
    private (string? Model, string? Effort)? StreamSettingDrift(SessionRow row)
    {
        lock (_streamsLock)
        {
            return _streams.TryGetValue(row.Id, out var entry) && entry.Session is { ExitCode: null } ? DriftOf(entry) : null;
        }
    }

    // The settings' model and effort, where the entry was started on others.
    private (string? Model, string? Effort)? DriftOf(StreamEntry entry)
    {
        var model = Models.Model(RoleModels.Watchtower);
        var effort = Models.Effort(RoleModels.Watchtower);
        // With a model set (the node's own settings, not a bare test node), the effort is the setting's too: none means Claude Code's own for that model.
        return model is not null && (!string.Equals(model, entry.Start.Model, StringComparison.Ordinal) || !string.Equals(effort, entry.Start.Effort, StringComparison.Ordinal))
            ? (model, effort) : null;
    }

    // Who switched the watchtower's model by watchtower-model and has not yet been told it happened: the line written to the relaunched
    // stream names them, so what it knows of itself is that a person chose it, not that a setting drifted.
    private string? _switchedBy;

    /// <summary>
    /// Records that <paramref name="who"/> switched the watchtower to <paramref name="pair"/> (the setting is already saved) and says what it runs on now
    /// and when it switches: at its next idle (after the running turn, never in it); already on it; held by the start gate, in the gate's words; or once a restart that is still to be made has gone on with the
    /// conversation.
    /// </summary>
    public string SwitchWay(ModelPair pair, string who)
    {
        var row = Current();
        var wanted = pair.ToString();
        if (Streams is null || row is null || !Live(row))
        {
            if (row is null || Owing(row) is not { } owing)
            {
                return $"the watchtower is not running a stream session now; the next start or resume runs on {wanted}";
            }
            if (DriftOf(owing) is not { } toCome)
            {
                _switchedBy = null;
                return $"the next start goes on with its conversation on {wanted}, as it ran before";
            }
            // That start keeps the pair it ran on, and the look after it makes the switch (RetryRestartAsync).
            _switchedBy = who;
            return $"the next start goes on with its conversation on {RanOn(row)}{Held(toCome.Model) ?? $", and switches to {wanted} at its next idle after that"}";
        }
        if (StreamSettingDrift(row) is not { } drift)
        {
            _switchedBy = null;
            return $"already on {wanted}: nothing to restart";
        }
        _switchedBy = who;
        return $"it runs on {RanOn(row)} now{Held(drift.Model) ?? $" and switches to {wanted} at its next idle, on --resume of the same session; never mid-turn"}";

        string? Held(string? model) => SwitchHeld(model) is { } held ? $"; the switch to {wanted} is held by the start gate: {held.Say}" : null;
    }

    private static string RanOn(SessionRow row) => $"{row.Model ?? "its model"}{(row.Effort is null ? "" : "-" + row.Effort)}";

    // Why the start gate would hold the relaunch on model, by the rules its Hold asks, read without taking the probe of a turn outage: a page is read every few seconds.
    private StartHeld? SwitchHeld(string? model) => Gate.CheckLimit(model) ?? Gate.Check(Models.StartLimit) ?? Gate.OutageHold();

    /// <summary>
    /// Why the running stream watchtower is not on the pair of the settings yet, in plain words: its turn ends first (a switch is never
    /// mid-turn), or the start gate's hold in its words. Null when it runs on the pair, or is not a live stream session.
    /// </summary>
    public string? SwitchWait()
    {
        var row = Current();
        if (Streams is null || row is null || !Live(row) || StreamSettingDrift(row) is not { } drift)
        {
            return null;
        }
        if (SwitchHeld(drift.Model) is { } held)
        {
            return $"held by the start gate: {held.Say}";
        }
        return CurrentStream() is { Working: true } or { Pending.Count: > 0 }
            ? "its turn ends first"
            : "at its next idle look";
    }

    /// <summary>Which Claude account this machine is signed in to, as Claude Code's own file says now; null when none is on record, and in a test without it.</summary>
    public Func<AccountRow?>? Account { get; set; }

    /// <summary>
    /// Restarts an idle stream watchtower once this machine is signed in to another Claude account: a process that starts now reads the login of now, so its link in the Claude app is the new account's. It is told
    /// nothing and takes no turn, so no usage limit holds it. A reboot that was asked for does. Whether it was tried, which is all that this look does then.
    /// </summary>
    private async Task<bool> FollowAccountAsync(SessionRow row, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (Streams is null || !IsSignedInAnew(row) || row.State != SessionState.Idle || now < _nextTry || Gate.Reboot?.Stands == true)
        {
            return false;
        }
        if (await RelaunchAsync(row, AccountChange, say: null, cancellationToken))
        {
            await Error.WriteLineAsync($"watchtower: restarted the stream session {row.Id} for a new link in the Claude app: {AccountChange}");
        }
        return true;
    }

    private const string AccountChange = "this machine is signed in to another Claude account now, and its link was the old one's";

    // A restart that keeps the conversation could not be made: the next try comes after the usual time, and the person hears of it.
    private void RestartFailed(string why, Exception ex)
    {
        _nextTry = time.GetUtcNow() + RetryAfter;
        if (!NoteFailure(ex.Message))
        {
            RaiseDown(why == AccountChange ? "The watchtower could not restart under the new Claude account" : "The watchtower could not restart on its new model", ex.Message);
        }
    }

    // The ended process whose restart is still to be made (RelaunchAsync). None where the brief changed since, as a fresh watchtower is told the new one.
    private StreamEntry? Owing(SessionRow row)
    {
        StreamEntry? entry;
        lock (_streamsLock)
        {
            _streams.TryGetValue(row.Id, out entry);
        }
        return entry is { OwedRestart: not null, StopReason: null } && Briefed() == BriefFingerprint() ? entry : null;
    }

    /// <summary>
    /// Tries the start that <see cref="RelaunchAsync"/> could not make, whether or not there is anything to watch: the same conversation on the model it ran on, told nothing. A changed model is then
    /// switched to as ever (<see cref="RelaunchOnSettingAsync"/>). True while that start is this look's business, so that no fresh watchtower takes its place.
    /// </summary>
    private async Task<bool> RetryRestartAsync(SessionRow row, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (Owing(row) is not { OwedRestart: { } why } entry)
        {
            return false;
        }
        if ((_parked && !ParkedChanged()) || now < _nextTry || Gate.Reboot?.Stands == true)
        {
            return true;
        }
        try
        {
            await _streamGate.WaitAsync(cancellationToken);
            try
            {
                await ResumeLockedAsync(new StreamResume(entry.RowId, entry.Live.SessionId, entry.StartedAt, [.. entry.Earlier], entry) { KeepsModel = true }, why, cancellationToken);
            }
            finally
            {
                _streamGate.Release();
            }
            ClearFailures();
            state.CloseCardsAbout(Verbs.WatchtowerTarget, "it runs again", Down);
            await Error.WriteLineAsync($"watchtower: restarted the stream session {row.Id}, tried again: {why}");
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            RestartFailed(why, ex);
        }
        return true;
    }

    /// <summary>
    /// Whether this machine is signed in to another Claude account than when the process of <paramref name="row"/> started. Its link in the Claude app is the old account's then, and the new one cannot open it: it is
    /// taken off the row at once, and is back there when the first account is signed in again before the restart. The node's figures name the account every minute, and Claude Code's file is only read again when
    /// they name another one, or while the link is off.
    /// </summary>
    private bool IsSignedInAnew(SessionRow row)
    {
        StreamEntry? entry;
        lock (_streamsLock)
        {
            if (!_streams.TryGetValue(row.Id, out entry) || entry.Session is not { ExitCode: null })
            {
                return false;
            }
        }
        if (entry.Account is not { } was || state.Usage()?.Account is not { } seen || (IsSame(was, seen) && !entry.IsLinkOld ? seen : Account?.Invoke()) is not { } now)
        {
            return false;
        }
        var isOld = !IsSame(was, now);
        if (entry.IsLinkOld != isOld)
        {
            entry.IsLinkOld = isOld;
            Publish(entry);
        }
        return isOld;
    }

    private static bool IsSame(AccountRow one, AccountRow other) => string.Equals(one.Email, other.Email, StringComparison.OrdinalIgnoreCase) && string.Equals(one.Organization, other.Organization, StringComparison.Ordinal);

    /// <summary>
    /// Restarts an idle stream watchtower on the model and effort of the settings, on <c>--resume</c> of its own session so the conversation
    /// goes on (a changed setting is no fresh generation). The one place a setting reaches a running brain.
    /// </summary>
    private Task<bool> RelaunchOnSettingAsync(SessionRow row, string why, CancellationToken cancellationToken) => RelaunchAsync(row, why, fresh =>
    {
        // Its brief names the model it started on ("You run on ..."): say the new one, so what it knows of itself is true.
        var by = Interlocked.Exchange(ref _switchedBy, null);
        var because = by is null ? "as Settings now say" : $"because {by} switched your model";
        return $"The node restarted you on {fresh.Start.Model}{(fresh.Start.Effort is null ? "" : " at effort " + fresh.Start.Effort)}, {because}. Carry on; nothing else changed.";
    }, cancellationToken);

    /// <summary>
    /// Restarts the process of an idle stream watchtower, on <c>--resume</c> of its own session so the conversation goes on. Never mid-turn and never with an ask open. False when it did not, with a card when
    /// it was tried: the old process is gone then, and the conversation goes on at the next try (<see cref="RetryRestartAsync"/>), or with a say before that.
    /// </summary>
    /// <param name="say">What it is told once it is up; null for nothing, which costs no turn. It goes on with the model it ran on then, as it is told of a new one: a switch still to come is left to come.</param>
    private async Task<bool> RelaunchAsync(SessionRow row, string why, Func<StreamEntry, string>? say, CancellationToken cancellationToken)
    {
        await _streamGate.WaitAsync(cancellationToken);
        try
        {
            StreamEntry? entry;
            lock (_streamsLock)
            {
                _streams.TryGetValue(row.Id, out entry);
            }
            if (entry?.Session is not { ExitCode: null } session || session.Working || session.Starting || session.Pending.Count > 0)
            {
                return false;
            }
            lock (_streamsLock)
            {
                entry.StopReason = why;
            }
            // The restart is under way from the end of the old process until the new one is up or has failed.
            using var starting = UnderWay();
            // The reader reports the exit as requested before this returns.
            await session.DisposeAsync();
            try
            {
                var fresh = await ResumeLockedAsync(new StreamResume(entry.RowId, session.SessionId, entry.StartedAt, [.. entry.Earlier], entry) { KeepsModel = say is null }, why, cancellationToken);
                if (say is not null)
                {
                    // Only a restart that takes the setting's model ends the gate's wait for it: with nothing said, a held switch is still to be made.
                    Gate.Taken(WatchtowerGateKey);
                    await fresh.Live.SendAsync(say(fresh), cancellationToken);
                }
                return true;
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                bool noneCame;
                lock (_streamsLock)
                {
                    noneCame = _streams.GetValueOrDefault(entry.RowId) == entry;
                    if (noneCame)
                    {
                        // That end was nobody's wish.
                        (entry.StopReason, entry.OwedRestart) = (null, why);
                    }
                }
                if (noneCame)
                {
                    // Its row says so too, by which a node that starts before the next try goes on with it.
                    Publish(entry);
                }
                RestartFailed(why, ex);
                return false;
            }
        }
        finally
        {
            _streamGate.Release();
        }
    }

    /// <inheritdoc />
    public async Task SendAsync(SessionRow row, string text, bool compact, CancellationToken cancellationToken)
    {
        await _streamGate.WaitAsync(cancellationToken);
        try
        {
            StreamEntry? entry;
            lock (_streamsLock)
            {
                _streams.TryGetValue(row.Id, out entry);
            }
            if (entry?.Session is not { ExitCode: null } session)
            {
                if (compact)
                {
                    throw new SessionDeliveryException($"{row.Name} has ended, not idle: a compaction is only ever its next turn");
                }
                // It ended with nobody asking: a say starts it again on --resume of its session, so a chat never waits for the next look.
                // None in memory is a node that started again, which goes on with the newest generation on file.
                var plan = entry is null
                    ? StreamToResume(null) is { } stored && stored.RowId == row.Id ? stored : null
                    : entry.StopReason is null ? new StreamResume(entry.RowId, row.SessionId, entry.StartedAt, [.. entry.Earlier], entry) : null;
                if (plan is null)
                {
                    throw new SessionDeliveryException($"{row.Name} was ended by the node ({entry?.StopReason ?? row.EndedBecause ?? "no such stream session"}) and is not woken by a say");
                }
                if (entry is null && !IsBriefCurrent)
                {
                    // Resumed it would go on with the brief of before the update, until the next look replaced it.
                    throw new SessionDeliveryException($"{row.Name} was told an older brief than the node has now and is not woken by a say: pilot tell starts a fresh one and reaches it");
                }
                var owed = entry?.OwedRestart is not null;
                try
                {
                    entry = await ResumeLockedAsync(plan with { KeepsModel = owed }, "a say reached it after it ended", cancellationToken);
                }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    throw new SessionDeliveryException($"{row.Name} could not be started again: {ex.Message}");
                }
                if (owed)
                {
                    // That was the restart that could not be made before, so nothing tries it again (RetryRestartAsync).
                    ClearFailures();
                    state.CloseCardsAbout(Verbs.WatchtowerTarget, "it runs again", Down);
                }
                session = entry.Live;
            }
            if (compact)
            {
                if (session.Working)
                {
                    throw new SessionDeliveryException($"{row.Name} is working, not idle: a compaction is only ever its next turn, never words said into one");
                }
                entry.Compacting = true;
            }
            try
            {
                await session.SendAsync(text, cancellationToken);
            }
            catch (Exception ex)
            {
                // Whatever stopped the say (a cancelled wait for the write included) means no compaction turn is coming.
                entry.Compacting = false;
                if (ex is InvalidOperationException or IOException)
                {
                    throw new SessionDeliveryException($"{row.Name} ended as the say was written: {ex.Message}");
                }
                throw;
            }
        }
        finally
        {
            _streamGate.Release();
        }
    }

    /// <inheritdoc />
    public async Task StopAsync(SessionRow row, string reason, CancellationToken cancellationToken)
    {
        StreamEntry? entry;
        lock (_streamsLock)
        {
            if (!_streams.TryGetValue(row.Id, out entry) || entry.Session is not { ExitCode: null })
            {
                return;
            }
            entry.StopReason = reason;
        }
        // The reader reports the exit as requested before this returns, so the row says ended, with the reason, by then.
        await entry.Session.DisposeAsync();
    }

    /// <summary>A node stop ends the process it owns, and the ledger and the generations record why (<see cref="SessionEndReasons.NodeStopped"/>).</summary>
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        StreamEntry[] live;
        lock (_streamsLock)
        {
            live = [.. _streams.Values.Where(e => e.Session is { ExitCode: null })];
        }
        foreach (var entry in live)
        {
            Ledger?.Stopped([entry.KnownSessionId, entry.RowId, .. entry.Earlier], SessionEndReasons.NodeStopped, "node");
            await StopAsync(new SessionRow { Id = entry.RowId, SessionId = entry.KnownSessionId, Name = entry.Start.Name, Kind = SessionKind.Background, Cwd = entry.Start.RepoPath,
                Role = SessionRole.Watchtower, ContextTokens = 0, ContextWindow = 0, State = SessionState.Idle, SpendWeighted = 0, StartedAt = entry.StartedAt }, SessionEndReasons.NodeStopped, cancellationToken);
        }
        if (live.Length > 0)
        {
            // Noted on its generation now, so the next node resumes it rather than starting a fresh one.
            Generations();
        }
    }
}
