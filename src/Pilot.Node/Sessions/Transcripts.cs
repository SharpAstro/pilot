using System.Globalization;
using System.Text;
using System.Text.Json;
using Pilot.Contracts;

namespace Pilot.Node.Sessions;

/// <summary>The last real response of a transcript: what the row's model, effort, context and last response come from.</summary>
public sealed record AssistantTurn(string? Model, string? RequestedModel, string? Effort, long ContextTokens, DateTimeOffset? At, DateTimeOffset? RequestAt = null);

/// <summary>A tool call the main transcript holds with no result yet: what a session waiting on a permission prompt asks.</summary>
/// <param name="Name">The tool (<c>Bash</c>).</param>
/// <param name="Summary">One line of its command or input (<c>git push origin main</c>), or null when its input says nothing short.</param>
/// <param name="At">When the call was written; null when the line had no timestamp.</param>
public sealed record PendingTool(string Name, string? Summary, DateTimeOffset? At);

/// <summary>What a session's transcripts say, as of the last read.</summary>
public sealed record TranscriptFacts(
    string? Model,
    string? RequestedModel,
    string? Effort,
    long ContextTokens,
    DateTimeOffset? LastResponseAt,
    long SpendWeighted,
    string? PendingQuestion,
    ApiStop? Stop = null,
    IReadOnlyList<SubagentRow>? Subagents = null,
    PendingTool? PendingTool = null,
    IReadOnlyList<SpendMessage>? Spend = null,
    string? StopReason = null,
    DateTimeOffset? LastRequestAt = null,
    DateTimeOffset? PersonPromptAt = null)
{
    public static readonly TranscriptFacts None = new(null, null, null, 0, null, 0, null);
}

/// <summary>A turn the API ended with an error and no reply: its <c>apiError</c>, and when its limit resets, if it said.</summary>
public sealed record ApiStop(string Error, DateTimeOffset? ResetsAt);

/// <summary>
/// One transcript file, read incrementally by byte offset: a partial trailing line is left for the next read, and a
/// message's usage is kept once per message id, since Claude Code repeats it on every content block it streamed. Port
/// of v1's <c>Meter</c>, which also keeps the last assistant turn and the question a turn is waiting on.
/// </summary>
internal sealed class TranscriptTail(string path)
{
    private static readonly byte[] ToolUse = "tool_use"u8.ToArray();
    private static readonly byte[] AssistantType = "\"type\":\"assistant\""u8.ToArray();
    private static readonly byte[] Usage = "\"usage\""u8.ToArray();
    private static readonly byte[] UserType = "\"type\":\"user\""u8.ToArray();
    private static readonly byte[] ToolResult = "tool_result"u8.ToArray();
    private static readonly byte[] ApiErrorKey = "\"apiError\""u8.ToArray();
    private static readonly byte[] Handback = "\"name\":\"SubagentHandback\""u8.ToArray();

    private readonly Dictionary<string, MessageUsage> _messages = new Dictionary<string, MessageUsage>(StringComparer.Ordinal);
    // When each message was written, on which model and effort: what the spend ledger buckets by.
    private readonly Dictionary<string, (DateTimeOffset? At, string? Model, string? Effort)> _details = new Dictionary<string, (DateTimeOffset?, string?, string?)>(StringComparer.Ordinal);
    private long _offset;
    private string? _pendingToolId;
    private string? _pendingQuestion;
    private string? _lastMessageId;
    // When the last user line (a prompt or a tool result: a request the model answers) was written, and the one behind the last reply.
    private DateTimeOffset? _lastUserAt;
    // The main transcript's calls with no result yet, oldest first: parallel calls are written as lines of one message.
    private readonly List<(string Id, PendingTool Tool)> _pendingTools = [];

    public string Path { get; } = path;

    /// <summary>The usage of every message read so far, by message id.</summary>
    public IReadOnlyDictionary<string, MessageUsage> Messages => _messages;

    /// <summary>When, on which model and at which effort each message of <see cref="Messages"/> was written.</summary>
    public IReadOnlyDictionary<string, (DateTimeOffset? At, string? Model, string? Effort)> Details => _details;

    /// <summary>The last response that was not Claude Code's own error line, from a turn of this session itself (not a subagent's).</summary>
    public AssistantTurn? LastTurn { get; private set; }

    /// <summary>The question of an AskUserQuestion call the transcript holds but has no result for, else null.</summary>
    public string? PendingQuestion => _pendingQuestion;

    /// <summary>The last tool call of this session's own turns that has no result yet, else null.</summary>
    public PendingTool? PendingTool => _pendingTools.Count == 0 ? null : _pendingTools[^1].Tool;

    /// <summary>The API error that ended the last turn, until a real reply comes after it.</summary>
    public ApiStop? Stop { get; private set; }

    /// <summary>
    /// The <c>stop_reason</c> of the last real assistant message of this session's own turns (<c>end_turn</c>, <c>tool_use</c>,
    /// <c>max_tokens</c>, …); null before any message that carried one. A streamed message repeats on several lines and only a
    /// later one carries the reason, so a line without one leaves what was read.
    /// </summary>
    public string? StopReason { get; private set; }

    /// <summary>A subagent's transcript that has called <c>SubagentHandback</c>: its report is in, and it is done.</summary>
    public bool HandedBack { get; private set; }

    /// <summary>When the main transcript last held a person's own prompt (typed, human origin, no relay), else null (#1844).</summary>
    public DateTimeOffset? PersonPromptAt { get; private set; }

    /// <summary>Reads what was appended since the last call. Returns whether anything new was read.</summary>
    public bool Refresh()
    {
        try
        {
            using var file = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (file.Length < _offset)
            {
                // Rewritten under us: start over rather than read the middle of a line.
                Reset();
            }
            if (file.Length == _offset)
            {
                return false;
            }

            var changed = false;
            // Rented, and 64 KB to begin with: a fresh 1 MiB array at every refresh with anything new was one on the large object
            // heap per session per poll (47 of them in DE1's heap at once, 2026-11-28, pilot #1443). Doubled only for a line longer
            // than it, the smaller one going back to the pool.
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
                        // One line longer than the buffer: grow until it fits.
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

    private void Reset()
    {
        _offset = 0;
        _messages.Clear();
        _details.Clear();
        LastTurn = null;
        Stop = null;
        StopReason = null;
        HandedBack = false;
        _pendingToolId = _pendingQuestion = _lastMessageId = null;
        _lastUserAt = null;
        PersonPromptAt = null;
        _pendingTools.Clear();
    }

    private void HandleLine(ReadOnlyMemory<byte> line)
    {
        if (line.Length > 0 && line.Span[^1] == (byte)'\r')
        {
            line = line[..^1];
        }
        if (line.IsEmpty)
        {
            return;
        }

        var span = line.Span;
        if (span.IndexOf(ApiErrorKey) >= 0)
        {
            NoteApiError(line);
        }
        if (span.IndexOf(Handback) >= 0)
        {
            HandedBack = true;
        }
        // The answer to a call is a user line carrying its id: even one whose result mentions "usage".
        if ((_pendingToolId is not null || _pendingTools.Count > 0) && span.IndexOf(ToolResult) >= 0 && span.IndexOf(AssistantType) < 0)
        {
            Resolve(span);
        }
        if (span.IndexOf(AssistantType) < 0 && span.IndexOf(UserType) >= 0)
        {
            NoteUser(line);
        }
        if (span.IndexOf(Usage) < 0)
        {
            return;
        }

        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || ClaudeAgentsJson.Text(root, "type") != "assistant"
                || !root.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object
                || !message.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            var id = ClaudeAgentsJson.Text(message, "id") ?? ClaudeAgentsJson.Text(root, "uuid");
            var tokens = new MessageUsage(Count(usage, "input_tokens"), Count(usage, "cache_creation_input_tokens"), Count(usage, "cache_read_input_tokens"), Count(usage, "output_tokens"));
            if (id is not null)
            {
                _messages[id] = tokens;
                var stamped = ClaudeAgentsJson.Text(root, "timestamp") is { } stampText && DateTimeOffset.TryParse(stampText, CultureInfo.InvariantCulture, DateTimeStyles.None, out var wrote) ? wrote : (DateTimeOffset?)null;
                _details[id] = (stamped, ClaudeAgentsJson.Text(message, "model"), ClaudeAgentsJson.Text(root, "effort"));
            }

            // A later message means the turn moved on, so a question it asked is answered or abandoned.
            var sidechain = root.TryGetProperty("isSidechain", out var side) && side.ValueKind == JsonValueKind.True;
            var priorId = _lastMessageId;
            if (id is not null && id != _lastMessageId)
            {
                _pendingToolId = _pendingQuestion = null;
                if (!sidechain)
                {
                    _pendingTools.Clear();
                }
            }
            _lastMessageId = id;

            var model = ClaudeAgentsJson.Text(message, "model");
            if (model != "<synthetic>" && !sidechain)
            {
                // A real reply: whatever stopped an earlier turn is behind it.
                Stop = null;
                // A new message starts without a reason until a line of it says one.
                StopReason = ClaudeAgentsJson.Text(message, "stop_reason") is { Length: > 0 } reason ? reason : id is not null && id == priorId ? StopReason : null;
                LastTurn = new AssistantTurn(
                    model,
                    ClaudeAgentsJson.Text(root, "requestedModel"),
                    ClaudeAgentsJson.Text(root, "effort"),
                    tokens.Context,
                    ClaudeAgentsJson.Text(root, "timestamp") is { } stamp && DateTimeOffset.TryParse(stamp, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) ? at : null,
                    id is not null && id == priorId && LastTurn is { } same ? same.RequestAt : _lastUserAt);
            }

            if (span.IndexOf(ToolUse) >= 0 && message.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
            {
                NoteTools(content, sidechain, ClaudeAgentsJson.Text(root, "timestamp"));
            }
        }
        catch (JsonException)
        {
            // Not a line of ours to read.
        }
    }

    /// <summary>A user line of the main transcript: its timestamp is when the request the next reply answers was sent.</summary>
    private void NoteUser(ReadOnlyMemory<byte> line)
    {
        // A user line can carry a large tool result: only its top-level type, isSidechain and timestamp are read, and every nested value
        // is skipped by the reader without building a document.
        try
        {
            var reader = new Utf8JsonReader(line.Span);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return;
            }
            string? type = null;
            string? stamp = null;
            var sidechain = false;
            string? originKind = null;
            string? promptSource = null;
            var meta = false;
            var compact = false;
            var toolResult = false;
            var text = new StringBuilder();
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                var name = reader.ValueSpan;
                var isType = name.SequenceEqual("type"u8);
                var isStamp = name.SequenceEqual("timestamp"u8);
                var isSide = name.SequenceEqual("isSidechain"u8);
                var isOrigin = name.SequenceEqual("origin"u8);
                var isSource = name.SequenceEqual("promptSource"u8);
                var isMeta = name.SequenceEqual("isMeta"u8);
                var isCompact = name.SequenceEqual("isCompactSummary"u8);
                var isMessage = name.SequenceEqual("message"u8);
                if (!reader.Read())
                {
                    return;
                }
                if (isOrigin && reader.TokenType == JsonTokenType.StartObject)
                {
                    var depth = reader.CurrentDepth;
                    while (reader.Read() && reader.CurrentDepth > depth)
                    {
                        if (reader.TokenType == JsonTokenType.PropertyName && reader.ValueSpan.SequenceEqual("kind"u8) && reader.Read() && reader.TokenType == JsonTokenType.String)
                        {
                            originKind = reader.GetString();
                        }
                        else if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                        {
                            reader.Skip();
                        }
                    }
                }
                else if (isSource && reader.TokenType == JsonTokenType.String)
                {
                    promptSource = reader.GetString();
                }
                else if (isMeta && reader.TokenType is JsonTokenType.True or JsonTokenType.False)
                {
                    meta = reader.TokenType == JsonTokenType.True;
                }
                else if (isCompact && reader.TokenType is JsonTokenType.True or JsonTokenType.False)
                {
                    compact = reader.TokenType == JsonTokenType.True;
                }
                else if (isMessage && reader.TokenType == JsonTokenType.StartObject)
                {
                    ReadMessage(ref reader, text, ref toolResult);
                }
                else if (isType && reader.TokenType == JsonTokenType.String)
                {
                    type = reader.GetString();
                }
                else if (isStamp && reader.TokenType == JsonTokenType.String)
                {
                    stamp = reader.GetString();
                }
                else if (isSide && reader.TokenType is JsonTokenType.True or JsonTokenType.False)
                {
                    sidechain = reader.TokenType == JsonTokenType.True;
                }
                else
                {
                    // Any other value, an object or an array included, is skipped whole, so its members are never read as the line's.
                    reader.Skip();
                }
            }
            if (type == "user" && !sidechain && stamp is not null
                && DateTimeOffset.TryParse(stamp, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at))
            {
                _lastUserAt = at;
                var typed = originKind == "human" || promptSource == "typed";
                if (typed && !meta && !compact && !toolResult && originKind is null or "human" && !IsRelay(text.ToString()))
                {
                    PersonPromptAt = at;
                }
            }
        }
        catch (JsonException)
        {
        }
    }

    // The text of a user line's message and whether it carries a tool_result; every nested value that is no text is skipped whole.
    private static void ReadMessage(ref Utf8JsonReader reader, StringBuilder text, ref bool toolResult)
    {
        var depth = reader.CurrentDepth;
        while (reader.Read() && reader.CurrentDepth > depth)
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                continue;
            }
            var isContent = reader.ValueSpan.SequenceEqual("content"u8);
            if (!reader.Read())
            {
                return;
            }
            if (!isContent)
            {
                if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                {
                    reader.Skip();
                }
                continue;
            }
            if (reader.TokenType == JsonTokenType.String)
            {
                text.Append(reader.GetString());
            }
            else if (reader.TokenType == JsonTokenType.StartArray)
            {
                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                {
                    if (reader.TokenType != JsonTokenType.StartObject)
                    {
                        reader.Skip();
                        continue;
                    }
                    var blockDepth = reader.CurrentDepth;
                    while (reader.Read() && reader.CurrentDepth > blockDepth)
                    {
                        if (reader.TokenType != JsonTokenType.PropertyName)
                        {
                            continue;
                        }
                        var key = reader.ValueSpan;
                        var isType = key.SequenceEqual("type"u8);
                        var isText = key.SequenceEqual("text"u8);
                        if (!reader.Read())
                        {
                            return;
                        }
                        if (isType && reader.TokenType == JsonTokenType.String && reader.ValueTextEquals("tool_result"u8))
                        {
                            toolResult = true;
                        }
                        else if (isText && reader.TokenType == JsonTokenType.String)
                        {
                            text.Append(reader.GetString());
                        }
                        else if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                        {
                            reader.Skip();
                        }
                    }
                }
            }
            else if (reader.TokenType is JsonTokenType.StartObject)
            {
                reader.Skip();
            }
        }
    }

    // A node's relay: text ending in the relay mark, or a cross-session-message envelope, or what the node says as its own or another session's. None is the person's.
    private static bool IsRelay(string text)
    {
        var trimmed = text.TrimStart();
        return trimmed.StartsWith("<" + Intercom.EnvelopeTag, StringComparison.Ordinal) || trimmed.StartsWith(NodeVoice.Prefix, StringComparison.Ordinal) || SessionVoice.Is(trimmed)
            || text.TrimEnd().EndsWith(')') && text.LastIndexOf(ClaudeCliDelivery.RelayMark, StringComparison.Ordinal) >= 0;
    }

    /// <summary>
    /// An assistant line the API wrote instead of a reply (<c>model</c> <c>&lt;synthetic&gt;</c>, with <c>apiError</c>):
    /// "You've hit your session limit", with <c>apiErrorParams.rate_limit_info.resetsAt</c> in epoch seconds.
    /// </summary>
    private void NoteApiError(ReadOnlyMemory<byte> line)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || ClaudeAgentsJson.Text(root, "type") != "assistant"
                || (root.TryGetProperty("isSidechain", out var side) && side.ValueKind == JsonValueKind.True)
                || ClaudeAgentsJson.Text(root, "apiError") is not { Length: > 0 } error)
            {
                return;
            }

            DateTimeOffset? resets = null;
            if (root.TryGetProperty("apiErrorParams", out var parameters) && parameters.ValueKind == JsonValueKind.Object
                && parameters.TryGetProperty("rate_limit_info", out var info) && info.ValueKind == JsonValueKind.Object
                && info.TryGetProperty("resetsAt", out var at) && at.ValueKind == JsonValueKind.Number && at.TryGetInt64(out var seconds))
            {
                resets = DateTimeOffset.FromUnixTimeSeconds(seconds);
            }
            Stop = new ApiStop(error, resets);
        }
        catch (JsonException)
        {
        }
    }

    /// <summary>Drops the calls (and the question) whose id the user line <paramref name="span"/> carries a result for.</summary>
    private void Resolve(ReadOnlySpan<byte> span)
    {
        if (_pendingToolId is not null && span.IndexOf(Encoding.UTF8.GetBytes(_pendingToolId)) >= 0)
        {
            _pendingToolId = _pendingQuestion = null;
        }
        foreach (var (id, _) in _pendingTools.ToArray())
        {
            if (span.IndexOf(Encoding.UTF8.GetBytes(id)) >= 0)
            {
                _pendingTools.RemoveAll(t => t.Id == id);
            }
        }
    }

    private void NoteTools(JsonElement content, bool sidechain, string? stamp)
    {
        DateTimeOffset? at = stamp is not null && DateTimeOffset.TryParse(stamp, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) ? parsed : null;
        foreach (var block in content.EnumerateArray())
        {
            if (block.ValueKind != JsonValueKind.Object || ClaudeAgentsJson.Text(block, "type") != "tool_use"
                || ClaudeAgentsJson.Text(block, "id") is not { Length: > 0 } toolId || ClaudeAgentsJson.Text(block, "name") is not { Length: > 0 } tool)
            {
                continue;
            }

            if (!sidechain)
            {
                _pendingTools.RemoveAll(t => t.Id == toolId);
                _pendingTools.Add((toolId, new PendingTool(tool, block.TryGetProperty("input", out var toolInput) ? Summarize(tool, toolInput) : null, at)));
            }
            if (tool == "AskUserQuestion")
            {
                NoteQuestion(block, toolId);
            }
        }
    }

    private const int SummaryLength = 200;

    // The input keys that say best what a call is about, in the order they are tried.
    private static readonly string[] SummaryKeys = ["command", "file_path", "notebook_path", "path", "pattern", "url", "query", "skill", "description", "prompt"];

    /// <summary>One line of a call's input: its command, or its file, pattern, …; the first line of it, cut at <see cref="SummaryLength"/>.</summary>
    internal static string? Summarize(string tool, JsonElement input)
    {
        if (input.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        string? text = null;
        if (tool == "AskUserQuestion" && input.TryGetProperty("questions", out var questions) && questions.ValueKind == JsonValueKind.Array)
        {
            foreach (var q in questions.EnumerateArray())
            {
                text = q.ValueKind == JsonValueKind.Object ? ClaudeAgentsJson.Text(q, "question") : null;
                break;
            }
        }
        foreach (var key in SummaryKeys)
        {
            if (text is { Length: > 0 })
            {
                break;
            }
            text = ClaudeAgentsJson.Text(input, key);
        }

        if (text is null)
        {
            return null;
        }
        var line = text.AsSpan().Trim();
        var newline = line.IndexOfAny('\r', '\n');
        line = (newline >= 0 ? line[..newline] : line).Trim();
        if (line.IsEmpty)
        {
            return null;
        }
        return line.Length > SummaryLength ? string.Concat(line[..SummaryLength], "…") : line.ToString();
    }

    private void NoteQuestion(JsonElement block, string toolId)
    {
        string? question = null;
        if (block.TryGetProperty("input", out var input) && input.ValueKind == JsonValueKind.Object
            && input.TryGetProperty("questions", out var questions) && questions.ValueKind == JsonValueKind.Array)
        {
            foreach (var q in questions.EnumerateArray())
            {
                question = q.ValueKind == JsonValueKind.Object ? ClaudeAgentsJson.Text(q, "question") ?? ClaudeAgentsJson.Text(q, "header") : null;
                break;
            }
        }
        _pendingToolId = toolId;
        _pendingQuestion = question is { Length: > 300 } ? question[..300] : question ?? "a question";
    }

    private static long Count(JsonElement usage, string name) =>
        usage.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var n) ? n : 0;
}

/// <summary>
/// A session's transcript and its subagents', followed: the main file's last turn, and the spend of every file with
/// each message counted once, wherever it appears. Port of v1's <c>spend()</c>.
/// </summary>
internal sealed class SessionTranscripts(ClaudeProfile profile, string sessionId)
{
    private readonly Dictionary<string, TranscriptTail> _subagents = new Dictionary<string, TranscriptTail>(StringComparer.Ordinal);
    private TranscriptTail? _main;
    private long _spend;
    private MessageUsage _usage;
    private bool _dirty = true;

    public string SessionId { get; } = sessionId;

    /// <summary>The four token counts summed over every message of the files read so far, each counted once: what <see cref="TranscriptFacts.SpendWeighted"/> weighs.</summary>
    public MessageUsage Usage => _usage;

    /// <summary>The main transcript's path once found.</summary>
    public string? Path => _main?.Path;

    /// <summary>When the main transcript was last written, or null while there is none.</summary>
    public DateTimeOffset? LastWrite
    {
        get
        {
            try
            {
                return _main is null ? null : new DateTimeOffset(File.GetLastWriteTimeUtc(_main.Path), TimeSpan.Zero);
            }
            catch (IOException)
            {
                return null;
            }
        }
    }

    /// <summary>Finds the transcript if it was not found yet.</summary>
    public bool Locate()
    {
        if (_main is null && profile.FindTranscript(SessionId) is { } found)
        {
            _main = new TranscriptTail(found);
        }
        return _main is not null;
    }

    /// <summary>Reads what the files gained since the last call, and says what the transcripts hold now.</summary>
    public TranscriptFacts Refresh()
    {
        if (!Locate() || _main is null)
        {
            return TranscriptFacts.None;
        }

        _dirty |= _main.Refresh();
        foreach (var file in ClaudeProfile.SubagentFiles(_main.Path))
        {
            if (!_subagents.TryGetValue(file, out var tail))
            {
                _subagents[file] = tail = new TranscriptTail(file);
            }
            _dirty |= tail.Refresh();
        }

        List<SpendMessage>? spend = null;
        if (_dirty)
        {
            var once = new Dictionary<string, SpendMessage>(StringComparer.Ordinal);
            void Take(TranscriptTail tail)
            {
                foreach (var (id, usage) in tail.Messages)
                {
                    var (at, model, effort) = tail.Details.TryGetValue(id, out var d) ? d : default;
                    once[id] = new SpendMessage(id, usage, at, model, effort);
                }
            }
            Take(_main);
            foreach (var tail in _subagents.Values)
            {
                Take(tail);
            }
            _spend = once.Values.Sum(m => m.Usage.WeightedTwentieths) / 20;
            _usage = new MessageUsage(once.Values.Sum(m => m.Usage.Input), once.Values.Sum(m => m.Usage.CacheCreation), once.Values.Sum(m => m.Usage.CacheRead), once.Values.Sum(m => m.Usage.Output));
            // What the ledger is told: once per message id, and only when something was read since it was last told.
            spend = [.. once.Values.Where(m => m.Model != "<synthetic>")];
            _dirty = false;
        }

        var turn = _main.LastTurn;
        return new TranscriptFacts(turn?.Model, turn?.RequestedModel, turn?.Effort, turn?.ContextTokens ?? 0, turn?.At, _spend, _main.PendingQuestion, _main.Stop,
            _subagents.Count == 0 ? null : Subagents(), _main.PendingTool, spend, _main.StopReason, turn?.RequestAt, _main.PersonPromptAt);
    }

    // The subagents in the order they started, each as its record (agent-<id>.meta.json) says: what it is, what it was
    // asked, the call that started it, and whether it finished. The record is read again only while it is still at it.
    private List<SubagentRow> Subagents()
    {
        foreach (var (file, tail) in _subagents)
        {
            if (!_records.TryGetValue(file, out var known) || known.Working)
            {
                var record = SubagentRecord.Read(file, known?.Started, known?.Row.Prompt);
                _records[file] = record with { Working = record.Working && !tail.HandedBack };
            }
        }
        return [.. _records.Values.OrderBy(r => r.Started).Select(r => r.Row with { Working = r.Working })];
    }

    private readonly Dictionary<string, SubagentRecord> _records = new(StringComparer.Ordinal);

    private sealed record SubagentRecord(SubagentRow Row, DateTime Started, bool Working)
    {
        // How much of a prompt's first line the row carries: the GUI clips it again to the chip.
        private const int PromptChars = 120;

        public static SubagentRecord Read(string file, DateTime? started, string? prompt)
        {
            var name = System.IO.Path.GetFileNameWithoutExtension(file);
            var id = name.StartsWith("agent-", StringComparison.Ordinal) ? name["agent-".Length..] : name;
            string? type = null, description = null, toolUseId = null;
            var finished = false;
            try
            {
                var meta = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(file) ?? "", name + ".meta.json");
                if (File.Exists(meta))
                {
                    using var doc = JsonDocument.Parse(File.ReadAllBytes(meta));
                    var root = doc.RootElement;
                    type = ClaudeAgentsJson.Text(root, "agentType");
                    description = ClaudeAgentsJson.Text(root, "description");
                    toolUseId = ClaudeAgentsJson.Text(root, "toolUseId");
                    finished = root.TryGetProperty("finished", out var f) && f.ValueKind == JsonValueKind.True;
                }
                started ??= File.GetCreationTimeUtc(file);
                // The prompt never changes once it is written: read once, while its transcript has none yet.
                prompt ??= FirstPromptLine(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
            }
            return new SubagentRecord(new SubagentRow { Id = id, Type = type, Description = description, Prompt = prompt, ToolUseId = toolUseId }, started ?? DateTime.MinValue, !finished);
        }

        // The first non-blank line of the first user message of a subagent's transcript, which is the prompt it was started
        // with (its content is a string, or blocks of which the text ones count); null while the transcript has none.
        private static string? FirstPromptLine(string file)
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            for (var read = 0; read < 20 && reader.ReadLine() is { } line; read++)
            {
                if (!line.Contains("\"type\":\"user\"", StringComparison.Ordinal))
                {
                    continue;
                }
                using var doc = JsonDocument.Parse(line);
                if (!doc.RootElement.TryGetProperty("message", out var message) || !message.TryGetProperty("content", out var content))
                {
                    continue;
                }
                var text = content.ValueKind == JsonValueKind.String
                    ? content.GetString()
                    : content.ValueKind == JsonValueKind.Array
                        ? string.Join('\n', content.EnumerateArray().Where(b => b.ValueKind == JsonValueKind.Object).Select(b => ClaudeAgentsJson.Text(b, "text")).Where(t => t is { Length: > 0 }))
                        : null;
                var first = text?.ReplaceLineEndings("\n").Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0);
                if (first is not null)
                {
                    return first.Length <= PromptChars ? first : first[..PromptChars];
                }
            }
            return null;
        }
    }
}
