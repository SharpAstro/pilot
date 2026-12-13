using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Pilot.Contracts;

namespace Pilot.Node.Sessions;

/// <summary>A Claude Code background task of a session's own turns (a Bash or PowerShell run_in_background, a Monitor) started and not yet ended.</summary>
/// <param name="Id">The task id Claude Code gave it (<c>bymoazd0i</c>).</param>
/// <param name="Tool">How it was started: <c>Bash</c> for a background shell, <c>Monitor</c> for a Monitor.</param>
/// <param name="StartedAt">When its start line was written; null when the line had no timestamp.</param>
/// <param name="TimeoutMs">A Monitor's own timeout, else null.</param>
public sealed record BackgroundTask(string Id, string Tool, DateTimeOffset? StartedAt, long? TimeoutMs);

/// <summary>
/// One transcript read incrementally by byte offset (as <see cref="TranscriptTail"/> does: a cut-short last line is left for the next
/// read, a shrunk file starts over, a byte check comes before any JSON parse, a large tool result is never built as a document), keeping
/// the main transcript's (not a subagent's) background tasks that started and have not ended (#1834).
/// A start is a user tool_result line whose <c>toolUseResult.backgroundTaskId</c> is set, or a Monitor's whose <c>toolUseResult.taskId</c> is
/// set. An end is a task-notification naming the task that carries a status (a Monitor's event notification has none and is no end), or a
/// TaskStop or KillShell call on it whose result is no error.
/// </summary>
internal sealed partial class BackgroundTasks(string path)
{
    /// <summary>
    /// How long a task counts as running from its start: 15 minutes, or a Monitor's own timeout when shorter. A task whose process a resume
    /// or a crash ended without a notification, or one that hangs, would otherwise hold its worker unnudged for ever; past the bound the
    /// stop gate treats the worker as having nothing live and nudges or rings as it does without the exemption.
    /// </summary>
    public static readonly TimeSpan Bound = TimeSpan.FromMinutes(15);

    /// <summary>Lines longer than this are never parsed: a start, an end and a stop are all small, a tool result that large is not one.</summary>
    private const int MaxParsedLine = 1 << 20;

    private static readonly byte[] StartKey = "\"backgroundTaskId\""u8.ToArray();
    private static readonly byte[] MonitorKey = "\"taskId\""u8.ToArray();
    private static readonly byte[] NotificationKey = "task-notification"u8.ToArray();
    private static readonly byte[] ToolResult = "tool_result"u8.ToArray();
    private static readonly byte[] TaskStopKey = "TaskStop"u8.ToArray();
    private static readonly byte[] KillShellKey = "KillShell"u8.ToArray();
    private static readonly byte[] AssistantType = "\"type\":\"assistant\""u8.ToArray();

    private readonly Dictionary<string, BackgroundTask> _tasks = new(StringComparer.Ordinal);
    // A TaskStop or KillShell call, by tool_use id, until its result shows whether it worked.
    private readonly Dictionary<string, string> _stops = new(StringComparer.Ordinal);
    private long _offset;

    public string Path { get; } = path;

    /// <summary>The tasks started and not ended, oldest first, whatever their age: <see cref="Running"/> applies the bound.</summary>
    public IReadOnlyCollection<BackgroundTask> Open => _tasks.Values.OrderBy(t => t.StartedAt ?? DateTimeOffset.MinValue).ToList();

    /// <summary>The tasks within their bound at <paramref name="now"/>, after reading what was appended since the last call.</summary>
    public IReadOnlyList<BackgroundTask> Running(DateTimeOffset now)
    {
        Refresh();
        return Open.Where(t => IsWithinBound(t, now)).ToList();
    }

    /// <summary>Whether the task's start is within <see cref="Bound"/> (or its Monitor timeout, when shorter) of <paramref name="now"/>. A start with no timestamp never counts (it cannot be aged).</summary>
    internal static bool IsWithinBound(BackgroundTask task, DateTimeOffset now)
    {
        var bound = task.TimeoutMs is > 0 and var ms && TimeSpan.FromMilliseconds(ms) < Bound ? TimeSpan.FromMilliseconds(ms) : Bound;
        return task.StartedAt is { } started && now - started <= bound;
    }

    /// <summary>Reads what was appended since the last call. Returns whether anything new was read.</summary>
    public bool Refresh()
    {
        try
        {
            using var file = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (file.Length < _offset)
            {
                _offset = 0;
                _tasks.Clear();
                _stops.Clear();
            }
            if (file.Length == _offset)
            {
                return false;
            }

            var changed = false;
            var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(64 * 1024);
            try
            {
                while (true)
                {
                    file.Position = _offset;
                    var filled = 0;
                    int read;
                    while (filled < buffer.Length && (read = file.Read(buffer, filled, buffer.Length - filled)) > 0)
                    {
                        filled += read;
                    }

                    var consumed = Consume(buffer.AsMemory(0, filled));
                    if (consumed > 0)
                    {
                        _offset += consumed;
                        changed = true;
                    }
                    if (consumed == 0 && filled == buffer.Length)
                    {
                        var grown = System.Buffers.ArrayPool<byte>.Shared.Rent(buffer.Length * 2);
                        System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
                        buffer = grown;
                        continue;
                    }
                    if (filled < buffer.Length)
                    {
                        return changed;
                    }
                }
            }
            finally
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Takes the complete lines of <paramref name="data"/>; returns how many bytes that was, up to and including the last newline.</summary>
    internal int Consume(ReadOnlyMemory<byte> data)
    {
        var start = 0;
        while (true)
        {
            var newline = data.Span[start..].IndexOf((byte)'\n');
            if (newline < 0)
            {
                return start;
            }
            HandleLine(data.Slice(start, newline));
            start += newline + 1;
        }
    }

    private void HandleLine(ReadOnlyMemory<byte> line)
    {
        if (line.Length > 0 && line.Span[^1] == (byte)'\r')
        {
            line = line[..^1];
        }
        var span = line.Span;
        if (span.IsEmpty || span.Length > MaxParsedLine)
        {
            return;
        }

        var hasStart = span.IndexOf(StartKey) >= 0 || span.IndexOf(MonitorKey) >= 0;
        var hasNotification = span.IndexOf(NotificationKey) >= 0;
        var hasStop = span.IndexOf(TaskStopKey) >= 0 || span.IndexOf(KillShellKey) >= 0;
        var hasResult = _stops.Count > 0 && span.IndexOf(ToolResult) >= 0;
        if (!hasStart && !hasNotification && !hasStop && !hasResult)
        {
            return;
        }

        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || (root.TryGetProperty("isSidechain", out var side) && side.ValueKind == JsonValueKind.True))
            {
                return;
            }
            var type = ClaudeAgentsJson.Text(root, "type");
            var toolResult = span.IndexOf(ToolResult) >= 0;

            if (type == "user" && hasStart && toolResult)
            {
                NoteStart(root);
            }
            if (hasNotification && !toolResult)
            {
                NoteNotification(root, type);
            }
            if (type == "assistant" && hasStop && span.IndexOf(AssistantType) >= 0)
            {
                NoteStopCall(root);
            }
            if (type == "user" && hasResult && toolResult)
            {
                NoteStopResult(root);
            }
        }
        catch (JsonException)
        {
            // Not a line of ours to read.
        }
    }

    private void NoteStart(JsonElement root)
    {
        if (!root.TryGetProperty("toolUseResult", out var result) || result.ValueKind != JsonValueKind.Object)
        {
            return;
        }
        var stamp = ClaudeAgentsJson.Text(root, "timestamp") is { } text && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) ? at : (DateTimeOffset?)null;
        if (ClaudeAgentsJson.Text(result, "backgroundTaskId") is { Length: > 0 } shell)
        {
            _tasks[shell] = new BackgroundTask(shell, "Bash", stamp, null);
        }
        else if (ClaudeAgentsJson.Text(result, "taskId") is { Length: > 0 } monitor
            && (result.TryGetProperty("timeoutMs", out _) || result.TryGetProperty("persistent", out _)))
        {
            long? timeout = result.TryGetProperty("timeoutMs", out var ms) && ms.ValueKind == JsonValueKind.Number && ms.TryGetInt64(out var value) ? value : null;
            _tasks[monitor] = new BackgroundTask(monitor, "Monitor", stamp, timeout);
        }
    }

    /// <summary>A notification as a user line (text or content blocks) or a queued_command attachment's prompt: its status ends the task.</summary>
    private void NoteNotification(JsonElement root, string? type)
    {
        var text = new StringBuilder();
        if (type == "attachment" && root.TryGetProperty("attachment", out var attachment) && attachment.ValueKind == JsonValueKind.Object)
        {
            text.Append(ClaudeAgentsJson.Text(attachment, "prompt"));
        }
        else if (type == "user" && root.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object
            && message.TryGetProperty("content", out var content))
        {
            if (content.ValueKind == JsonValueKind.String)
            {
                text.Append(content.GetString());
            }
            else if (content.ValueKind == JsonValueKind.Array)
            {
                foreach (var block in content.EnumerateArray())
                {
                    if (block.ValueKind == JsonValueKind.Object)
                    {
                        text.Append(ClaudeAgentsJson.Text(block, "text")).Append('\n');
                    }
                }
            }
        }
        var all = text.ToString();
        if (all.Length == 0)
        {
            return;
        }
        // One text can hold several notifications: each block names its task and, for an end, a status.
        foreach (Match block in NotificationBlock().Matches(all))
        {
            var body = block.Groups[1].Value;
            if (TaskId().Match(body) is { Success: true } id && Status().IsMatch(body))
            {
                _tasks.Remove(id.Groups[1].Value.Trim());
            }
        }
    }

    private void NoteStopCall(JsonElement root)
    {
        if (!root.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object
            || !message.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
        {
            return;
        }
        foreach (var block in content.EnumerateArray())
        {
            if (block.ValueKind == JsonValueKind.Object && ClaudeAgentsJson.Text(block, "type") == "tool_use"
                && ClaudeAgentsJson.Text(block, "name") is "TaskStop" or "KillShell"
                && ClaudeAgentsJson.Text(block, "id") is { Length: > 0 } callId
                && block.TryGetProperty("input", out var input) && input.ValueKind == JsonValueKind.Object
                && (ClaudeAgentsJson.Text(input, "task_id") ?? ClaudeAgentsJson.Text(input, "shell_id")) is { Length: > 0 } target)
            {
                _stops[callId] = target;
            }
        }
    }

    private void NoteStopResult(JsonElement root)
    {
        if (!root.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object
            || !message.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
        {
            return;
        }
        foreach (var block in content.EnumerateArray())
        {
            if (block.ValueKind == JsonValueKind.Object && ClaudeAgentsJson.Text(block, "type") == "tool_result"
                && ClaudeAgentsJson.Text(block, "tool_use_id") is { } callId && _stops.Remove(callId, out var target))
            {
                var failed = block.TryGetProperty("is_error", out var error) && error.ValueKind == JsonValueKind.True;
                if (!failed)
                {
                    _tasks.Remove(target);
                }
            }
        }
    }

    [GeneratedRegex(@"<task-notification>(.*?)</task-notification>", RegexOptions.Singleline)]
    private static partial Regex NotificationBlock();

    [GeneratedRegex(@"<task-id>\s*([^<\s]+)\s*</task-id>")]
    private static partial Regex TaskId();

    [GeneratedRegex(@"<status>\s*(completed|failed|killed|stopped)\s*</status>")]
    private static partial Regex Status();
}

/// <summary>
/// The node-wide book of <see cref="BackgroundTasks"/> readers, one per session id: the transcript is found once by
/// <see cref="ClaudeProfile.FindTranscript"/> and cached, and a reader is dropped by <see cref="Retain"/> once its session row ends,
/// as the stop gate bounds its own per-session map (#1834).
/// </summary>
public sealed class BackgroundTaskBook(ClaudeProfile profile, TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, BackgroundTasks> _readers = new(StringComparer.Ordinal);

    /// <summary>The session's background tasks running now (within their bound), refreshed from its transcript at the call; empty when it has none.</summary>
    public IReadOnlyList<BackgroundTask> Running(string sessionId)
    {
        if (string.IsNullOrEmpty(sessionId))
        {
            return [];
        }
        if (!_readers.TryGetValue(sessionId, out var reader))
        {
            if (profile.FindTranscript(sessionId) is not { } found)
            {
                return [];
            }
            reader = _readers.GetOrAdd(sessionId, _ => new BackgroundTasks(found));
        }
        lock (reader)
        {
            return reader.Running(_time.GetUtcNow());
        }
    }

    /// <summary>Whether any of <paramref name="sessionIds"/> has a task running.</summary>
    public bool AnyRunning(IEnumerable<string> sessionIds) => sessionIds.Any(id => Running(id).Count > 0);

    /// <summary>Drops every reader whose session id is not in <paramref name="live"/>, so the map stays bounded.</summary>
    public void Retain(IReadOnlySet<string> live)
    {
        foreach (var id in _readers.Keys.Where(id => !live.Contains(id)).ToList())
        {
            _readers.TryRemove(id, out _);
        }
    }
}
