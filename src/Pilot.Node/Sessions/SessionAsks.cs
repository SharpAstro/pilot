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

/// <summary>An ask that opened (<c>End</c> null) or ended, with the words of how.</summary>
public sealed record SessionAskChange(SessionAsk Ask, SessionAskEnd? End, string? Outcome);

/// <summary>
/// The permission prompts and questions of the node's own background sessions (pilot #2243): the node holds the session's
/// <c>PermissionRequest</c> hook and answers it with what the person decides, so nobody has to open the session. Each ask ends
/// once, and only <see cref="SessionAskEnd.Answered"/> says anything to Claude Code: the rest answer the hook 204, which leaves
/// the prompt as it was. Nothing here polls: every end is an event, a completed task or a timer of the <see cref="TimeProvider"/>.
/// </summary>
/// <remarks>
/// Claude Code does not close the request when its own two-minute safety check denies a prompt (measured on 2.1.358), and the
/// hook input has no tool call id, so the listing's status is the only sign that such a prompt has gone (<see cref="Looked"/>).
/// </remarks>
public sealed class SessionAsks(HookBook hooks, TimeProvider time)
{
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

    private readonly object _gate = new();
    private readonly Dictionary<string, Open> _open = new(StringComparer.Ordinal);
    private readonly Queue<(string Id, string Outcome)> _ended = new();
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
        lock (_gate)
        {
            if (_stopping)
            {
                return null;
            }
            _open.Add(ask.Id, open);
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
        EndAll(a => a.SessionId == sessionId, SessionAskEnd.Hook, $"the session went on by itself ({hookName})");
    }

    /// <summary>
    /// One look of the tracker: <paramref name="listed"/> at <paramref name="at"/>. A session with an open ask that two looks in a row
    /// find unlisted, without a process, or with a status other than waiting has gone on; a look that says no status says nothing.
    /// </summary>
    public void Looked(DateTimeOffset at, IReadOnlyList<ClaudeAgentRow> listed)
    {
        List<SessionAsk> gone = [];
        lock (_gate)
        {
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
        }
        foreach (var ask in gone)
        {
            End(ask.Id, SessionAskEnd.GoneOn, "the session went on by itself, or ended");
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
        }
        open.Done.TrySetResult(null);
        Changed?.Invoke(new SessionAskChange(open.Ask, end, outcome));
    }

    // Under the gate.
    private void Remove(string id, string outcome)
    {
        _open.Remove(id);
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

    private static string? Refusal(SessionAsk ask, AskAnswer answer)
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
        var decision = new JsonObject { ["behavior"] = answer.Allow ? "allow" : "deny" };
        if (!answer.Allow)
        {
            decision["message"] = answer.Message is { Length: > 0 } why ? why : "The person refused this.";
        }
        else if (answer.Answers is { } answers)
        {
            var input = ask.Input.ValueKind == JsonValueKind.Object && JsonNode.Parse(ask.Input.GetRawText()) is JsonObject own ? own : new JsonObject();
            var chosen = new JsonObject();
            foreach (var (question, label) in answers)
            {
                chosen[question] = label;
            }
            input["answers"] = chosen;
            decision["updatedInput"] = input;
        }
        return HookCommands.Write(new JsonObject
        {
            ["hookSpecificOutput"] = new JsonObject { ["hookEventName"] = "PermissionRequest", ["decision"] = decision },
        });
    }
}
