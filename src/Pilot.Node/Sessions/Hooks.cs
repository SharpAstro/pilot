using System.Collections.Concurrent;
using System.Text.Json;
using Pilot.Contracts;

namespace Pilot.Node.Sessions;

/// <summary>
/// What a session's latest hook said: the state it puts the session in, what it waits on, the API error that stopped
/// it, and when. Null fields say nothing, and leave the row to what the agents listing and transcripts say. <c>Asking</c> is the call a
/// permission prompt asks leave for, as <see cref="Pilot.Contracts.SessionRow.Asking"/> says it (<c>Bash: git push origin main</c>), kept from
/// the PermissionRequest hook's tool name and input so the words exist before the transcript is read. <c>NodeVoiced</c> is set on a
/// UserPromptSubmit: true when its prompt begins <see cref="NodeVoice.Prefix"/> (the node's own say), false for a person's. In memory only.
/// </summary>
public sealed record HookState(string Event, DateTimeOffset At, SessionState? State, string? WaitingFor, string? ApiError, string? EndReason = null, string? Asking = null, bool? StopHeld = null, string? StopHeldReason = null, bool? NodeVoiced = null);

/// <summary>
/// The hooks Claude Code posts to the node (<c>POST /api/v1/hooks</c>, by <c>pilot-node hook</c>), per session. A hook
/// fires on every transition the moment it happens, so a session that runs them is shown as it is, not as it was at
/// the last poll: working on a prompt or a tool call, waiting on a permission prompt (with its words), idle after a
/// turn, stopped by an API error (<c>StopFailure</c>) or a usage limit (<c>quota_auto_resume_*</c>).
/// </summary>
/// <remarks>
/// Event and field names are Claude Code's hooks reference (code.claude.com/docs/en/hooks). An event this does not
/// know changes nothing.
/// </remarks>
public sealed class HookBook
{
    private readonly ConcurrentDictionary<string, HookState> _bySession = new(StringComparer.Ordinal);

    /// <summary>The sessions' own reports, told of each hook so a blocked one goes once a person's prompt or an end comes (a node-voiced prompt keeps it); null tells none.</summary>
    public ReportBook? Reports { get; init; }

    /// <summary>Records that the node held the session's latest Stop and why ("files not committed" when null, "commits not pushed"), so a turn end later read from a failed job says so.</summary>
    public void MarkStopHeld(string sessionId, string? reason = null)
    {
        if (_bySession.TryGetValue(sessionId, out var latest) && latest.Event == "Stop")
        {
            _bySession[sessionId] = latest with { StopHeld = true, StopHeldReason = reason };
        }
    }

    /// <summary>The latest hook state of <paramref name="sessionId"/>, or null when none came.</summary>
    public HookState? Of(string sessionId) => _bySession.GetValueOrDefault(sessionId);

    /// <summary>Takes one hook's stdin, as Claude Code sends it; returns the session it was about, or null for one it cannot read.</summary>
    /// <param name="hook">The hook's stdin.</param>
    /// <param name="at">When it came.</param>
    /// <param name="allowed">The node answered this PermissionRequest itself (<see cref="Pilot.Node.Flights.PermissionGate"/>): the session
    /// runs the call at once and shows no prompt, so it is working, not waiting. Kept as waiting, it stayed so until the session's next hook,
    /// which can be minutes away (no PostToolUse follows), and the leg watch sent round a worker the node had just let go on.</param>
    public string? Apply(JsonElement hook, DateTimeOffset at, bool allowed = false)
    {
        if (hook.ValueKind != JsonValueKind.Object
            || ClaudeAgentsJson.Text(hook, "session_id") is not { Length: > 0 } sessionId
            || ClaudeAgentsJson.Text(hook, "hook_event_name") is not { Length: > 0 } name)
        {
            return null;
        }

        // A subagent's hooks are its parent session's events, not the session's own turn.
        if (ClaudeAgentsJson.Text(hook, "agent_id") is { Length: > 0 } && name is not ("SubagentStart" or "SubagentStop"))
        {
            return sessionId;
        }

        var previous = Of(sessionId);
        HookState? next = name switch
        {
            // Hooks run async, so they can arrive out of order: a background session's UserPromptSubmit reached the
            // node before its SessionStart. A start says idle only of a session no hook has spoken for yet, or of one a
            // hook said ended: a session resumed in place starts again under the same id.
            "SessionStart" => previous is null or { State: SessionState.Ended } ? new HookState(name, at, SessionState.Idle, null, null) : null,
            "UserPromptSubmit" => new HookState(name, at, SessionState.Working, null, null,
                NodeVoiced: ClaudeAgentsJson.Text(hook, "prompt") is { } prompt && prompt.StartsWith(NodeVoice.Prefix, StringComparison.Ordinal)),
            "PreToolUse" or "PostToolUse" or "PostToolUseFailure" or "SubagentStart"
                => new HookState(name, at, SessionState.Working, null, null),
            "PermissionRequest" => allowed ? new HookState(name, at, SessionState.Working, null, null) : PermissionRequest(hook, name, at),
            "Notification" => FromNotification(hook, name, at, previous),
            "Stop" => new HookState(name, at, SessionState.Idle, null, null),
            "StopFailure" => new HookState(name, at, SessionState.Idle, null, ClaudeAgentsJson.Text(hook, "error") ?? "unknown"),
            "SessionEnd" => new HookState(name, at, SessionState.Ended, null, null, ClaudeAgentsJson.Text(hook, "reason")),
            _ => null,
        };
        if (next is not null)
        {
            _bySession[sessionId] = next;
            Reports?.Heard(sessionId, next);
        }
        return sessionId;
    }

    /// <summary>The node answered a prompt it held (<see cref="SessionAsks"/>): the session goes on, so it is working, not waiting.</summary>
    public void Answered(string sessionId, DateTimeOffset at) => Set(sessionId, new HookState("PermissionRequest", at, SessionState.Working, null, null));

    /// <summary>The session waits on another prompt that is still held, since <paramref name="at"/>.</summary>
    public void Asks(string sessionId, string tool, JsonElement input, DateTimeOffset at) => Set(sessionId, Waits(tool, input, "PermissionRequest", at));

    private void Set(string sessionId, HookState state)
    {
        _bySession[sessionId] = state;
        Reports?.Heard(sessionId, state);
    }

    private static HookState PermissionRequest(JsonElement hook, string name, DateTimeOffset at) =>
        Waits(ClaudeAgentsJson.Text(hook, "tool_name"), hook.TryGetProperty("tool_input", out var input) ? input : default, name, at);

    private static HookState Waits(string? tool, JsonElement input, string name, DateTimeOffset at)
    {
        var summary = tool is not null && input.ValueKind != JsonValueKind.Undefined ? TranscriptTail.Summarize(tool, input) : null;
        var waitingFor = tool == PendingAsk.QuestionTool ? Question(summary) : tool is not null ? $"permission to use {tool}" : "a permission";
        return new HookState(name, at, SessionState.Waiting, waitingFor, null, Asking: PermissionAsks.Asking(tool, summary));
    }

    /// <summary>
    /// What an AskUserQuestion waits on: the first question's words, ending in a question mark whatever it was written with, since a
    /// question mark is how everything that reads a wait tells a question to the person from a permission prompt.
    /// </summary>
    private static string Question(string? first) =>
        first is not { Length: > 0 } words ? "an answer to its question?" : words.Contains('?') ? words : words + "?";

    private static HookState? FromNotification(JsonElement hook, string name, DateTimeOffset at, HookState? previous)
    {
        var message = ClaudeAgentsJson.Text(hook, "message");
        return ClaudeAgentsJson.Text(hook, "notification_type") switch
        {
            // Claude Code notifies of a permission prompt about 6 s after its PermissionRequest hook: the request already says more
            // (the call it asks leave for, or the question) and when the wait began, so the notification changes nothing.
            "permission_prompt" when previous is { Event: "PermissionRequest", State: SessionState.Waiting } => null,
            "permission_prompt" or "elicitation_dialog" or "elicitation_url_dialog" or "agent_needs_input"
                => new HookState(name, at, SessionState.Waiting, message ?? "your answer", null),
            "idle_prompt" => new HookState(name, at, SessionState.Idle, null, previous?.ApiError),
            // Claude Code paused it at a usage limit and resumes it when the window resets: stopped until then.
            "quota_auto_resume_fired" or "quota_auto_resume_stale" or "quota_auto_resume_disabled"
                => new HookState(name, at, SessionState.Idle, null, "usage_limit_reached"),
            _ => null,
        };
    }
}
