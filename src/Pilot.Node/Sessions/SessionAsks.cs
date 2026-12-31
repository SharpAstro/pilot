using System.Text.Json;
using System.Text.Json.Nodes;
using Pilot.Contracts;

namespace Pilot.Node.Sessions;

/// <summary>Why a held ask ended; only <see cref="Answered"/> gives Claude Code a decision.</summary>
public enum SessionAskEnd
{
    /// <summary>The person answered it.</summary>
    Answered,

    /// <summary>Claude Code closed the request.</summary>
    Closed,

    /// <summary>A hook of the session said its turn went on or ended: <c>Stop</c>, <c>StopFailure</c>, <c>UserPromptSubmit</c>, <c>SessionStart</c> or <c>SessionEnd</c>.</summary>
    Hook,

    /// <summary>Two looks of the tracker found the session gone, or no longer waiting.</summary>
    GoneOn,

    /// <summary>It was held for <see cref="SessionAsks.Bound"/>.</summary>
    Bound,

    /// <summary>The node is stopping.</summary>
    Stopping,
}

/// <summary>A permission prompt or question of a session the node holds the <c>PermissionRequest</c> hook of.</summary>
/// <param name="Id">What an answer names.</param>
/// <param name="SessionId">The Claude session.</param>
/// <param name="AgentId">The subagent that asks, when the hook names one.</param>
/// <param name="Tool">The tool's name.</param>
/// <param name="Input">The tool's whole input, cloned off the request.</param>
/// <param name="Questions">The questions of an <c>AskUserQuestion</c>; null for any other tool.</param>
/// <param name="At">When the hook came.</param>
public sealed record SessionAsk(string Id, string SessionId, string? AgentId, string Tool, JsonElement Input, IReadOnlyList<AskQuestion>? Questions, DateTimeOffset At)
{
    /// <summary>Whether this is a question to the person rather than leave for a tool.</summary>
    public bool IsQuestion => Tool == PendingAsk.QuestionTool;
}

/// <summary>
/// An ask that opened (<c>End</c> null) or ended, with the words of how; <paramref name="Standing"/> says that an ask cut off without a
/// decision was since seen to still hold its session at the prompt.
/// </summary>
public sealed record SessionAskChange(SessionAsk Ask, SessionAskEnd? End, string? Outcome, bool Standing = false);

/// <summary>
/// An ask that ended without an answer and still takes one (pilot #2243). <paramref name="MayStand"/>: the node no longer holds its
/// hook but the prompt may still stand (a restart, the bound, a closed request). Otherwise the session went on, at <paramref name="EndedAt"/>.
/// <paramref name="Standing"/>: a look has since seen the session still at that prompt, and no answer to it is on its way.
/// </summary>
public sealed record LateAsk(SessionAsk Ask, bool MayStand, DateTimeOffset? EndedAt, bool Standing = false);

/// <summary>
/// The permission prompts and questions of the node's own background sessions (pilot #2243): the node holds the session's
/// <c>PermissionRequest</c> hook and answers it with what the person decides, so nobody has to open the session. Each ask ends
/// once, and only <see cref="SessionAskEnd.Answered"/> says anything to Claude Code: the rest answer the hook 204, which leaves
/// the prompt as it was. Nothing here polls: every end is an event, a completed task or a timer of the <see cref="TimeProvider"/>.
/// <para>
/// An ask that ended without an answer still takes one (<see cref="Late"/>): for <see cref="LateWindow"/> once its session went on,
/// and while the prompt may still stand otherwise. Open and late asks are kept in <c>session-asks.json</c> (owner-only, as the input
/// can hold a secret, which goes to no log), so a restarted node knows the exact call.
/// </para>
/// </summary>
/// <remarks>
/// Claude Code does not close the request when its own two-minute safety check denies a prompt (measured on 2.1.358), and the
/// hook input has no tool call id, so the listing's status is the only sign that such a prompt has gone (<see cref="Looked"/>).
/// </remarks>
public sealed class SessionAsks
{
    /// <summary>How long after a session went on an answer to its ask is still taken, and how long a late Allow once is kept.</summary>
    public static readonly TimeSpan LateWindow = TimeSpan.FromMinutes(30);

    private readonly HookBook hooks;
    private readonly TimeProvider time;
    private readonly string? file;
    private readonly TextWriter error;

    /// <param name="hooks">The hooks' state, told of each answer.</param>
    /// <param name="time">The clock.</param>
    /// <param name="file">The store (<see cref="FileIn"/>), read here; null keeps none.</param>
    /// <param name="error">Where a store that cannot be read or written is said; null says it nowhere.</param>
    public SessionAsks(HookBook hooks, TimeProvider time, string? file = null, TextWriter? error = null)
    {
        this.hooks = hooks;
        this.time = time;
        this.file = file;
        this.error = error ?? TextWriter.Null;
        Load();
    }

    /// <summary>The store's file, in <paramref name="dataFolder"/>.</summary>
    public static string FileIn(string dataFolder) => Path.Combine(dataFolder, "session-asks.json");

    /// <summary>The ids of a session: the one asked about and its earlier ones, so a grant follows a resume.</summary>
    public Func<string, IReadOnlyCollection<string>> IdsOf { get; set; } = id => [id];

    /// <summary>How long a <c>PermissionRequest</c> hook may run (<see cref="HookCommands"/> writes it as the entry's timeout).</summary>
    public static readonly TimeSpan HookTimeout = TimeSpan.FromHours(12);

    /// <summary>The longest an ask is held: a little under <see cref="HookTimeout"/>, so the node ends it and not Claude Code.</summary>
    public static readonly TimeSpan Bound = HookTimeout - TimeSpan.FromMinutes(1);

    /// <summary>A look taken sooner than this after the hook may be older than the prompt, or of a status not yet written: it says nothing.</summary>
    public static readonly TimeSpan Settles = TimeSpan.FromSeconds(10);

    /// <summary>How many looks in a row must find the session gone or not waiting.</summary>
    private const int Looks = 2;

    /// <summary>How many ended asks are remembered, so a late answer is told what became of its ask.</summary>
    private const int Remembered = 64;

    private sealed class Open(SessionAsk ask)
    {
        public SessionAsk Ask { get; } = ask;

        public TaskCompletionSource<string?> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Misses { get; set; }
    }

    // An ask that ended without an answer. Claimed: an answer to it is on its way, so no look or hook moves it meanwhile.
    private sealed class Ended(SessionAsk ask, DateTimeOffset? endedAt)
    {
        public SessionAsk Ask { get; } = ask;

        public DateTimeOffset? EndedAt { get; set; } = endedAt;

        public bool Claimed { get; set; }

        public bool SaidStanding { get; set; }
    }

    // A late Allow once: the sessions it is for, the tool and the input, byte for byte.
    private sealed record Allowance(string AskId, HashSet<string> Sessions, string Tool, string Input, DateTimeOffset At);

    private readonly object _gate = new();
    private readonly Dictionary<string, Open> _open = new(StringComparer.Ordinal);
    private readonly Queue<(string Id, string Outcome)> _ended = new();
    private readonly Dictionary<string, Ended> _late = new(StringComparer.Ordinal);
    private readonly List<Allowance> _allowances = [];
    private readonly object _saveLock = new();
    private bool _stopping;

    /// <summary>Told of each ask that opens or ends; the card of the next leg reads it.</summary>
    public event Action<SessionAskChange>? Changed;

    /// <summary>Called after an answer, so the rows are built again at once.</summary>
    public Action? Kick { get; set; }

    /// <summary>Whether the session with this id is the watchtower, whose prompts come over its stream and keep their own card.</summary>
    public Func<string, bool> IsWatchtower { get; set; } = _ => false;

    /// <summary>The asks open now, oldest first.</summary>
    public IReadOnlyList<SessionAsk> Pending()
    {
        lock (_gate)
        {
            return [.. _open.Values.Select(o => o.Ask).OrderBy(a => a.At)];
        }
    }

    /// <summary>
    /// Holds the <c>PermissionRequest</c> <paramref name="hook"/> until it ends: the body to answer it with, or null to answer
    /// with no decision. Null at once for a hook that names no session or tool, and once the node is stopping.
    /// </summary>
    /// <param name="hook">The hook's input.</param>
    /// <param name="closed">Cancelled when the request is closed.</param>
    public async Task<string?> HoldAsync(JsonElement hook, CancellationToken closed)
    {
        if (ClaudeAgentsJson.Text(hook, "session_id") is not { Length: > 0 } sessionId
            || ClaudeAgentsJson.Text(hook, "tool_name") is not { Length: > 0 } tool)
        {
            return null;
        }
        var input = hook.TryGetProperty("tool_input", out var given) ? given.Clone() : default;
        var ask = new SessionAsk(
            Guid.NewGuid().ToString("N")[..12], sessionId, ClaudeAgentsJson.Text(hook, "agent_id") is { Length: > 0 } agent ? agent : null, tool, input,
            tool == PendingAsk.QuestionTool && input.ValueKind == JsonValueKind.Object ? StreamSession.QuestionsOf(input) : null, time.GetUtcNow());
        var open = new Open(ask);
        List<SessionAsk> before;
        lock (_gate)
        {
            if (_stopping)
            {
                return null;
            }
            _open.Add(ask.Id, open);
            // One cut off before, of the same asker, has ended: it asks something else now. One of the same moment may stand beside this
            // one, as calls run side by side, so that is left to the looks.
            before = [.. _late.Values.Where(e => e is { EndedAt: null, Claimed: false } && e.Ask.SessionId == sessionId && e.Ask.AgentId == ask.AgentId
                && ask.At - e.Ask.At >= Settles).Select(e => e.Ask)];
            foreach (var earlier in before)
            {
                _late[earlier.Id].EndedAt = ask.At;
            }
        }
        Save();
        foreach (var earlier in before)
        {
            Changed?.Invoke(new SessionAskChange(earlier, SessionAskEnd.GoneOn, "the session went on to another prompt"));
        }
        Changed?.Invoke(new SessionAskChange(ask, null, null));
        await using var bound = time.CreateTimer(_ => End(ask.Id, SessionAskEnd.Bound, $"no answer in {Waited.Say(Bound)}"), null, Bound, Timeout.InfiniteTimeSpan);
        using var abort = closed.Register(() => End(ask.Id, SessionAskEnd.Closed, "Claude Code closed the request"));
        return await open.Done.Task;
    }

    /// <summary>
    /// Answers ask <paramref name="askId"/> of one of <paramref name="sessionIds"/> (a session's id and its earlier ones). Null when the
    /// held hook got the decision; otherwise why not, and the ask stays open if it was. An ask is answered once.
    /// </summary>
    public string? Answer(IReadOnlyCollection<string> sessionIds, string askId, AskAnswer answer)
    {
        Open open;
        lock (_gate)
        {
            if (!_open.TryGetValue(askId, out var found) || !sessionIds.Contains(found.Ask.SessionId))
            {
                var outcome = _ended.LastOrDefault(e => e.Id == askId).Outcome;
                return $"ask {askId} is not waiting on this session: {outcome ?? "it was never asked, or the node was restarted since"}";
            }
            if (Refusal(found.Ask, answer) is { } refused)
            {
                return refused;
            }
            open = found;
            Remove(open.Ask.Id, "it was answered already");
        }
        var ask = open.Ask;
        Save();
        Working(ask.SessionId);
        open.Done.TrySetResult(Body(ask, answer));
        Kick?.Invoke();
        Changed?.Invoke(new SessionAskChange(ask, SessionAskEnd.Answered,
            !answer.Allow ? answer.Message is { Length: > 0 } why ? $"denied: {why}" : "denied"
            : answer.Answers is { } answers ? "answered: " + string.Join("; ", answers.Select(a => $"{a.Key} {a.Value}"))
            : "allowed"));
        return null;
    }

    /// <summary>A hook of the session's own turn (never a subagent's): these five say that no prompt of it stands any more.</summary>
    public void Heard(string sessionId, string hookName)
    {
        if (hookName is not ("Stop" or "StopFailure" or "UserPromptSubmit" or "SessionStart" or "SessionEnd"))
        {
            return;
        }
        var outcome = $"the session went on by itself ({hookName})";
        EndAll(a => a.SessionId == sessionId, SessionAskEnd.Hook, outcome);
        List<SessionAsk> over;
        lock (_gate)
        {
            over = [.. _late.Values.Where(e => e is { EndedAt: null, Claimed: false } && e.Ask.SessionId == sessionId).Select(e => e.Ask)];
            foreach (var ask in over)
            {
                _late[ask.Id].EndedAt = time.GetUtcNow();
            }
        }
        if (over.Count > 0)
        {
            Save();
        }
        foreach (var ask in over)
        {
            Changed?.Invoke(new SessionAskChange(ask, SessionAskEnd.Hook, outcome));
        }
    }

    /// <summary>
    /// One look of the tracker: <paramref name="listed"/> at <paramref name="at"/>. A session with an open ask that two looks in a row
    /// find unlisted, without a process, or with a status other than waiting has gone on; a look that says no status says nothing.
    /// An ask already cut off is decided by one look: gone on, or still standing at the prompt.
    /// </summary>
    public void Looked(DateTimeOffset at, IReadOnlyList<ClaudeAgentRow> listed)
    {
        List<SessionAsk> gone = [];
        List<SessionAsk> over = [];
        List<SessionAsk> standing = [];
        lock (_gate)
        {
            Expire();
            foreach (var open in _open.Values)
            {
                if (at - open.Ask.At < Settles)
                {
                    continue;
                }
                var row = listed.FirstOrDefault(r => r.SessionId == open.Ask.SessionId && r.Pid is not null);
                if (row is { Status: null })
                {
                    continue;
                }
                open.Misses = row is { Status: SessionStates.WaitingStatus } ? 0 : open.Misses + 1;
                if (open.Misses >= Looks)
                {
                    gone.Add(open.Ask);
                }
            }
            foreach (var cut in _late.Values.Where(e => e is { EndedAt: null, Claimed: false } && at - e.Ask.At >= Settles))
            {
                var row = listed.FirstOrDefault(r => r.SessionId == cut.Ask.SessionId && r.Pid is not null);
                if (row is { Status: null })
                {
                    continue;
                }
                if (row is not { Status: SessionStates.WaitingStatus })
                {
                    cut.EndedAt = time.GetUtcNow();
                    over.Add(cut.Ask);
                }
                else if (!cut.SaidStanding)
                {
                    cut.SaidStanding = true;
                    standing.Add(cut.Ask);
                }
            }
        }
        foreach (var ask in gone)
        {
            End(ask.Id, SessionAskEnd.GoneOn, "the session went on by itself, or ended");
        }
        if (over.Count > 0)
        {
            Save();
        }
        foreach (var ask in over)
        {
            Changed?.Invoke(new SessionAskChange(ask, SessionAskEnd.GoneOn, "the session went on by itself, or ended"));
        }
        foreach (var ask in standing)
        {
            Changed?.Invoke(new SessionAskChange(ask, null, "the request ended without a decision", Standing: true));
        }
    }

    /// <summary>Ends every held ask with no decision and holds no more: the node's shutdown waits for no request of them.</summary>
    public void Stop()
    {
        lock (_gate)
        {
            _stopping = true;
        }
        EndAll(_ => true, SessionAskEnd.Stopping, "the node stopped");
    }

    /// <summary>The ask <paramref name="askId"/> that ended without an answer and still takes one, or null.</summary>
    public LateAsk? Late(string askId)
    {
        lock (_gate)
        {
            Expire();
            return _late.TryGetValue(askId, out var e) ? new LateAsk(e.Ask, e.EndedAt is null, e.EndedAt, e is { EndedAt: null, SaidStanding: true, Claimed: false }) : null;
        }
    }

    /// <summary>
    /// Takes a late ask of one of <paramref name="sessionIds"/> to answer it: null when there is none, or another answer has it. It is
    /// then <see cref="Finish"/>ed once the answer is with the session, or <see cref="Release"/>d when it is not.
    /// </summary>
    public LateAsk? Claim(IReadOnlyCollection<string> sessionIds, string askId)
    {
        lock (_gate)
        {
            Expire();
            if (!_late.TryGetValue(askId, out var e) || e.Claimed || !sessionIds.Contains(e.Ask.SessionId))
            {
                return null;
            }
            e.Claimed = true;
            return new LateAsk(e.Ask, e.EndedAt is null, e.EndedAt);
        }
    }

    /// <summary>The claimed answer did not reach the session: the ask takes another.</summary>
    public void Release(string askId)
    {
        lock (_gate)
        {
            if (_late.TryGetValue(askId, out var e))
            {
                e.Claimed = false;
            }
        }
    }

    /// <summary>The ask is done with: its answer reached the session, or the person dropped it.</summary>
    public void Finish(string askId)
    {
        lock (_gate)
        {
            if (!_late.Remove(askId))
            {
                return;
            }
            Note(askId, "it was answered already");
        }
        Save();
    }

    /// <summary>
    /// Lets the call of <paramref name="ask"/> through once, for <see cref="LateWindow"/>: the next <c>PermissionRequest</c> of these
    /// sessions with the same tool and the very same input. One per ask.
    /// </summary>
    public void Grant(SessionAsk ask, IEnumerable<string> sessionIds)
    {
        lock (_gate)
        {
            _allowances.RemoveAll(a => a.AskId == ask.Id);
            _allowances.Add(new Allowance(ask.Id, [.. sessionIds, ask.SessionId], ask.Tool, Raw(ask.Input), time.GetUtcNow()));
        }
    }

    /// <summary>Takes back the grant of ask <paramref name="askId"/>.</summary>
    public void Revoke(string askId)
    {
        lock (_gate)
        {
            _allowances.RemoveAll(a => a.AskId == askId);
        }
    }

    /// <summary>The body that allows <paramref name="hook"/> when a late Allow once covers it, which it then spends; else null.</summary>
    public string? TakeGrant(JsonElement hook)
    {
        if (ClaudeAgentsJson.Text(hook, "session_id") is not { Length: > 0 } sessionId || ClaudeAgentsJson.Text(hook, "tool_name") is not { Length: > 0 } tool)
        {
            return null;
        }
        var input = hook.TryGetProperty("tool_input", out var given) ? Raw(given) : "";
        lock (_gate)
        {
            if (_allowances.Count == 0)
            {
                return null;
            }
        }
        var ids = IdsOf(sessionId);
        lock (_gate)
        {
            _allowances.RemoveAll(a => time.GetUtcNow() - a.At > LateWindow);
            var at = _allowances.FindIndex(a => a.Tool == tool && string.Equals(a.Input, input, StringComparison.Ordinal) && (a.Sessions.Contains(sessionId) || ids.Any(a.Sessions.Contains)));
            if (at < 0)
            {
                return null;
            }
            _allowances.RemoveAt(at);
        }
        return Decision("allow", null, null);
    }

    private static string Raw(JsonElement input) => input.ValueKind == JsonValueKind.Undefined ? "" : input.GetRawText();

    // Under the gate: a session that went on takes an answer for the window only. A cut ask stays while its prompt may stand.
    private void Expire()
    {
        foreach (var id in _late.Values.Where(e => !e.Claimed && e.EndedAt is { } at && time.GetUtcNow() - at > LateWindow).Select(e => e.Ask.Id).ToList())
        {
            _late.Remove(id);
        }
    }

    private void EndAll(Func<SessionAsk, bool> which, SessionAskEnd end, string outcome)
    {
        foreach (var ask in Pending().Where(which))
        {
            End(ask.Id, end, outcome);
        }
    }

    // Whoever takes the ask off the list ends it, so it ends once.
    private void End(string id, SessionAskEnd end, string outcome)
    {
        Open? open;
        lock (_gate)
        {
            if (!_open.TryGetValue(id, out open))
            {
                return;
            }
            Remove(id, outcome);
            // The session went on: a late answer is taken for a while. Else only the hook is gone, and the prompt may still stand.
            _late[id] = new Ended(open.Ask, end is SessionAskEnd.Hook or SessionAskEnd.GoneOn ? time.GetUtcNow() : null);
        }
        Save();
        open.Done.TrySetResult(null);
        Changed?.Invoke(new SessionAskChange(open.Ask, end, outcome));
    }

    // Under the gate.
    private void Remove(string id, string outcome)
    {
        _open.Remove(id);
        Note(id, outcome);
    }

    private void Note(string id, string outcome)
    {
        _ended.Enqueue((id, outcome));
        while (_ended.Count > Remembered)
        {
            _ended.Dequeue();
        }
    }

    // The prompt is gone once answered, and no hook says so until the call's own: the hooks' state says working at once, as it does
    // for a call the node allows itself, so no watch acts on the prompt. Another ask still open keeps the session waiting on that one.
    private void Working(string sessionId)
    {
        var still = Pending().LastOrDefault(a => a.SessionId == sessionId && a.AgentId is null);
        if (still is null)
        {
            hooks.Answered(sessionId, time.GetUtcNow());
        }
        else
        {
            hooks.Asks(sessionId, still.Tool, still.Input, still.At);
        }
    }

    internal static string? Refusal(SessionAsk ask, AskAnswer answer)
    {
        if (!answer.Allow)
        {
            return null;
        }
        if (!ask.IsQuestion)
        {
            return answer.Answers is null ? null : $"ask {ask.Id} is leave for {ask.Tool}, not a question: allow or deny it";
        }
        if (answer.Answers is not { } answers)
        {
            return $"ask {ask.Id} is a question: answer it, or deny it";
        }
        return ask.Questions?.FirstOrDefault(q => !answers.ContainsKey(q.Question)) is { } missing
            ? $"ask {ask.Id} needs an answer to \"{missing.Question}\""
            : null;
    }

    /// <summary>The body a <c>PermissionRequest</c> hook reads its decision from; a question's answers go in beside its input's own fields.</summary>
    private static string Body(SessionAsk ask, AskAnswer answer)
    {
        JsonObject? updated = null;
        if (answer is { Allow: true, Answers: { } answers })
        {
            var input = ask.Input.ValueKind == JsonValueKind.Object && JsonNode.Parse(ask.Input.GetRawText()) is JsonObject own ? own : new JsonObject();
            var chosen = new JsonObject();
            foreach (var (question, label) in answers)
            {
                chosen[question] = label;
            }
            input["answers"] = chosen;
            updated = input;
        }
        return Decision(answer.Allow ? "allow" : "deny", answer.Allow ? null : answer.Message is { Length: > 0 } why ? why : "The person refused this.", updated);
    }

    private static string Decision(string behavior, string? message, JsonObject? updatedInput)
    {
        var decision = new JsonObject { ["behavior"] = behavior };
        if (message is not null)
        {
            decision["message"] = message;
        }
        if (updatedInput is not null)
        {
            decision["updatedInput"] = updatedInput;
        }
        return HookCommands.Write(new JsonObject
        {
            ["hookSpecificOutput"] = new JsonObject { ["hookEventName"] = "PermissionRequest", ["decision"] = decision },
        });
    }

    // Read once, at the start. Every member may be missing (a stored record): an entry without an id, session or tool is skipped.
    // Every ask that was held when the last node ended is cut off now.
    private void Load()
    {
        if (file is null || !File.Exists(file))
        {
            return;
        }
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(file));
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (ClaudeAgentsJson.Text(item, "id") is not { Length: > 0 } id
                    || ClaudeAgentsJson.Text(item, "session") is not { Length: > 0 } session
                    || ClaudeAgentsJson.Text(item, "tool") is not { Length: > 0 } tool
                    || !item.TryGetProperty("at", out var at) || !at.TryGetDateTimeOffset(out var asked))
                {
                    continue;
                }
                var input = item.TryGetProperty("input", out var given) ? given.Clone() : default;
                var agent = ClaudeAgentsJson.Text(item, "agent") is { Length: > 0 } a ? a : null;
                var questions = tool == PendingAsk.QuestionTool && input.ValueKind == JsonValueKind.Object ? StreamSession.QuestionsOf(input) : null;
                var endedAt = item.TryGetProperty("endedAt", out var ended) && ended.ValueKind == JsonValueKind.String && ended.TryGetDateTimeOffset(out var e) ? e : (DateTimeOffset?)null;
                _late[id] = new Ended(new SessionAsk(id, session, agent, tool, input, questions, asked), endedAt);
            }
            Expire();
        }
        catch (Exception ex) when (ex is JsonException or IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            // Only the kind: the file holds tool inputs.
            _late.Clear();
            error.WriteLine($"session asks: could not read {file} ({ex.GetType().Name})");
        }
    }

    // Writes what is open and what still takes a late answer; the lock makes the last write the newest.
    private void Save()
    {
        if (file is null)
        {
            return;
        }
        lock (_saveLock)
        {
            List<(SessionAsk Ask, DateTimeOffset? EndedAt)> kept;
            lock (_gate)
            {
                Expire();
                kept = [.. _open.Values.Select(o => (o.Ask, (DateTimeOffset?)null)), .. _late.Values.Select(e => (e.Ask, e.EndedAt))];
            }
            try
            {
                using var bytes = new MemoryStream();
                using (var json = new Utf8JsonWriter(bytes, new JsonWriterOptions { Indented = true }))
                {
                    json.WriteStartArray();
                    foreach (var (ask, endedAt) in kept)
                    {
                        json.WriteStartObject();
                        json.WriteString("id", ask.Id);
                        json.WriteString("session", ask.SessionId);
                        json.WriteString("agent", ask.AgentId);
                        json.WriteString("tool", ask.Tool);
                        if (ask.Input.ValueKind != JsonValueKind.Undefined)
                        {
                            json.WritePropertyName("input");
                            json.WriteRawValue(ask.Input.GetRawText());
                        }
                        json.WriteString("at", ask.At);
                        if (endedAt is { } over)
                        {
                            json.WriteString("endedAt", over);
                        }
                        json.WriteEndObject();
                    }
                    json.WriteEndArray();
                }
                Directory.CreateDirectory(PathFolder.Of(Path.GetFullPath(file)));
                var temp = file + ".tmp";
                OwnerOnlyFile.WriteAllText(temp, System.Text.Encoding.UTF8.GetString(bytes.ToArray()));
                AtomicFile.Replace(temp, file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                error.WriteLine($"session asks: could not write {file} ({ex.GetType().Name})");
            }
        }
    }
}
