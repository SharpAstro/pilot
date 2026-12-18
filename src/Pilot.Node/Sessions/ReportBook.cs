using System.Collections.Concurrent;
using System.Text.Json;
using Pilot.Contracts;

namespace Pilot.Node.Sessions;

/// <summary>
/// What a session said of its own state (<c>pilot session report idle|working|blocked</c>): herdr's vocabulary, with an optional
/// <paramref name="Message"/> saying why it is blocked, and a <paramref name="Seq"/> that must rise.
/// </summary>
public sealed record SessionReport(string State, string? Message, long Seq, DateTimeOffset At);

/// <summary>
/// The latest accepted report per session (by full session id). A report is accepted only when its seq is above the last
/// accepted one, as in herdr, so a late or replayed report cannot undo a newer one.
/// </summary>
public sealed class ReportBook(string? file = null)
{
    public const string Idle = "idle";

    public const string Working = "working";

    public const string Blocked = "blocked";

    /// <summary>The most blocked reports kept in the file; the oldest go first.</summary>
    private const int Capacity = 200;

    /// <summary>The file's state word for a wait's end: an older reader skips it, since it keeps only blocked entries.</summary>
    private const string EndedEntry = "ended";

    public static bool IsState(string? state) => state is Idle or Working or Blocked;

    /// <summary>The book's file, in <paramref name="dataFolder"/>.</summary>
    public static string FileIn(string dataFolder) => Path.Combine(dataFolder, "session-reports.json");

    private readonly ConcurrentDictionary<string, SessionReport> _bySession = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>When a session's wait last ended (a blocked report dropped, or answered by working or idle), kept beside the blocked reports.</summary>
    private readonly ConcurrentDictionary<string, DateTimeOffset> _endedAt = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _lock = new();
    private bool _loaded;

    /// <summary>Where this says what it would have said on stderr; nothing for one built without.</summary>
    public TextWriter Error { get; set; } = TextWriter.Null;

    /// <summary>The latest accepted report of <paramref name="sessionId"/>, or null when it made none.</summary>
    public SessionReport? Of(string sessionId)
    {
        lock (_lock)
        {
            Load();
            return _bySession.GetValueOrDefault(sessionId);
        }
    }

    /// <summary>When <paramref name="sessionId"/>'s last wait ended, or null when none did (or the book never saw one).</summary>
    public DateTimeOffset? WaitEndedAt(string sessionId)
    {
        lock (_lock)
        {
            Load();
            return _endedAt.TryGetValue(sessionId, out var at) ? at : null;
        }
    }

    /// <summary>
    /// The session took up work through the node (a plane-git commit, a test, a build, a run): the wait it reported is over, so its blocked
    /// report goes and <see cref="WaitEndedAt"/> says when. The end is recorded with no blocked report held too: a worker whose report was
    /// lost (an update from a release with no file) still ended the wait an investigator settled.
    /// </summary>
    public void Worked(string sessionId, DateTimeOffset at) => EndWait(sessionId, at, dropBlockedAfter: null);

    /// <summary>
    /// A person answered the session through the node (an ask card's allow or deny, said in the node's voice): its wait is over, as by a
    /// person's own prompt. Recorded with no blocked report held too.
    /// </summary>
    public void Answered(string sessionId, DateTimeOffset at) => EndWait(sessionId, at, dropBlockedAfter: null);

    /// <summary>Records the end of a wait and drops a blocked report (one not after <paramref name="dropBlockedAfter"/> when given).</summary>
    private void EndWait(string sessionId, DateTimeOffset at, DateTimeOffset? dropBlockedAfter)
    {
        lock (_lock)
        {
            Load();
            if (_bySession.TryGetValue(sessionId, out var last) && last.State == Blocked && (dropBlockedAfter is not { } limit || last.At <= limit))
            {
                _bySession.TryRemove(new KeyValuePair<string, SessionReport>(sessionId, last));
            }
            if (!_endedAt.TryGetValue(sessionId, out var before) || before < at)
            {
                _endedAt[sessionId] = at;
                Save();
            }
        }
    }

    /// <summary>Stores the report when <paramref name="seq"/> is above the last accepted one (default: <paramref name="at"/> in ms); false when ignored.</summary>
    public bool Accept(string sessionId, string state, string? message, long? seq, DateTimeOffset at)
    {
        lock (_lock)
        {
            Load();
            var next = new SessionReport(state, message is { Length: > 0 } ? message : null, seq ?? at.ToUnixTimeMilliseconds(), at);
            var hadBlocked = false;
            var accepted = false;
            _bySession.AddOrUpdate(sessionId, _ =>
            {
                accepted = true;
                return next;
            }, (_, last) =>
            {
                accepted = next.Seq > last.Seq;
                hadBlocked = last.State == Blocked;
                return accepted ? next : last;
            });
            if (accepted && hadBlocked && state != Blocked)
            {
                _endedAt[sessionId] = at;
            }
            if (accepted && (state == Blocked || hadBlocked))
            {
                Save();
            }
            return accepted;
        }
    }

    /// <summary>
    /// Drops a blocked report once the session takes up work again: a person's prompt (their answer) or its end. The report
    /// command's own tool hooks and the turn's Stop leave it, since they come with the report itself, and so does a prompt in the
    /// node's voice (a nudge, a wake, a tell: <see cref="HookState.NodeVoiced"/>), since the worker answering it and ending its turn
    /// with no work is still waiting; the turn's Stop applies the report again with its own At, so the wait keeps its start.
    /// </summary>
    public void Heard(string sessionId, HookState hook)
    {
        if (hook.Event is not ("UserPromptSubmit" or "SessionEnd") || hook is { Event: "UserPromptSubmit", NodeVoiced: true })
        {
            return;
        }
        EndWait(sessionId, hook.At, hook.At);
    }

    /// <summary>Forgets what <paramref name="sessionId"/> reported: its row is archived.</summary>
    public void Forget(string sessionId)
    {
        lock (_lock)
        {
            Load();
            var hadEnded = _endedAt.TryRemove(sessionId, out _);
            if (_bySession.TryRemove(sessionId, out var last) && last.State == Blocked || hadEnded)
            {
                Save();
            }
        }
    }

    /// <summary>Reads the file once: only blocked reports are restored (a working or idle one is outranked by hooks a restart loses too).</summary>
    private void Load()
    {
        if (_loaded)
        {
            return;
        }
        _loaded = true;
        try
        {
            if (file is not null && File.Exists(file))
            {
                using var doc = JsonDocument.Parse(File.ReadAllBytes(file));
                foreach (var item in doc.RootElement.EnumerateArray())
                {
                    if (item.TryGetProperty("session", out var ended) && ended.GetString() is { Length: > 0 } endedSession
                        && item.TryGetProperty("state", out var endedState) && endedState.GetString() == EndedEntry
                        && item.TryGetProperty("at", out var endedAt) && endedAt.TryGetDateTimeOffset(out var endedValue))
                    {
                        _endedAt[endedSession] = endedValue;
                        continue;
                    }
                    if (item.TryGetProperty("session", out var id) && id.GetString() is { Length: > 0 } session
                        && item.TryGetProperty("state", out var state) && state.GetString() == Blocked
                        && item.TryGetProperty("seq", out var seq) && seq.TryGetInt64(out var s)
                        && item.TryGetProperty("at", out var at) && at.TryGetDateTimeOffset(out var a))
                    {
                        var message = item.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
                        _bySession[session] = new SessionReport(Blocked, message is { Length: > 0 } ? message : null, s, a);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            // A broken or unreadable file is an empty book: it is written afresh by the next blocked report.
            _bySession.Clear();
            _endedAt.Clear();
        }
    }

    private void Save()
    {
        if (file is null)
        {
            return;
        }
        try
        {
            var blocked = _bySession.Where(p => p.Value.State == Blocked).OrderBy(p => p.Value.At).TakeLast(Capacity).ToList();
            Directory.CreateDirectory(PathFolder.Of(Path.GetFullPath(file)));
            var temp = file + ".tmp";
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var json = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
            {
                json.WriteStartArray();
                foreach (var (session, r) in blocked)
                {
                    json.WriteStartObject();
                    json.WriteString("session", session);
                    json.WriteString("state", r.State);
                    json.WriteString("message", r.Message);
                    json.WriteNumber("seq", r.Seq);
                    json.WriteString("at", r.At);
                    json.WriteEndObject();
                }
                foreach (var (session, at) in _endedAt.OrderBy(p => p.Value).TakeLast(Capacity))
                {
                    json.WriteStartObject();
                    json.WriteString("session", session);
                    json.WriteString("state", EndedEntry);
                    json.WriteString("at", at);
                    json.WriteEndObject();
                }
                json.WriteEndArray();
            }
            AtomicFile.Replace(temp, file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Error.WriteLine($"session reports: could not write {file}: {ex.Message}");
        }
    }
}
