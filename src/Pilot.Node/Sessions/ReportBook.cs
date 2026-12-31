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
    /// <summary>The sessions whose end the file holds (or is about to): only such an end, or one that dropped a blocked report, is written again.</summary>
    private readonly HashSet<string> _endsFiled = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Taken by the writes only (a report, an end, a forget): a read (<see cref="Of"/>, <see cref="WaitEndedAt"/>) takes no lock.</summary>
    private readonly object _lock = new();
    /// <summary>Taken by the first read of the file only.</summary>
    private readonly object _loadLock = new();
    /// <summary>Taken by the disk write, outside <see cref="_lock"/>, so a write never waits for the disk and a read never waits at all.</summary>
    private readonly object _saveLock = new();
    private volatile bool _loaded;
    /// <summary>The version of the newest snapshot taken (under <see cref="_lock"/>) and of the newest written (under <see cref="_saveLock"/>).</summary>
    private long _taken;
    private long _written;

    /// <summary>Where this says what it would have said on stderr; nothing for one built without.</summary>
    public TextWriter Error { get; set; } = TextWriter.Null;

    /// <summary>The latest accepted report of <paramref name="sessionId"/>, or null when it made none.</summary>
    public SessionReport? Of(string sessionId)
    {
        Load();
        return _bySession.GetValueOrDefault(sessionId);
    }

    /// <summary>When <paramref name="sessionId"/>'s last wait ended, or null when none did (or the book never saw one).</summary>
    public DateTimeOffset? WaitEndedAt(string sessionId)
    {
        Load();
        return _endedAt.TryGetValue(sessionId, out var at) ? at : null;
    }

    /// <summary>
    /// The session took up work through the node (a plane-git commit, a test, a build, a run): the wait it reported is over, so its blocked
    /// report goes and <see cref="WaitEndedAt"/> says when. The end is recorded with no blocked report held too: a worker whose report was
    /// lost (an update from a release with no file) still ended the wait an investigator settled. Such an end is kept in memory only, unless
    /// the file already holds one for the session, so the node's every commit, test and build does not rewrite the file.
    /// </summary>
    public void Worked(string sessionId, DateTimeOffset at) => EndWait(sessionId, at, dropBlockedAfter: null);

    /// <summary>
    /// A person answered the session through the node (an ask card's allow or deny, said in the node's voice): its wait is over, as by a
    /// person's own prompt. Recorded with no blocked report held too, kept as <see cref="Worked"/> keeps it. A report made after
    /// <paramref name="at"/> stays: it is the next question, not the one answered.
    /// </summary>
    public void Answered(string sessionId, DateTimeOffset at) => EndWait(sessionId, at, dropBlockedAfter: at);

    /// <summary>Records the end of a wait and drops a blocked report (one not after <paramref name="dropBlockedAfter"/> when given).</summary>
    private void EndWait(string sessionId, DateTimeOffset at, DateTimeOffset? dropBlockedAfter)
    {
        Snapshot? save = null;
        lock (_lock)
        {
            Load();
            var dropped = _bySession.TryGetValue(sessionId, out var last) && last.State == Blocked && (dropBlockedAfter is not { } limit || last.At <= limit)
                && _bySession.TryRemove(new KeyValuePair<string, SessionReport>(sessionId, last));
            var later = !_endedAt.TryGetValue(sessionId, out var before) || before < at;
            if (later)
            {
                _endedAt[sessionId] = at;
            }
            if (dropped || later && _endsFiled.Contains(sessionId))
            {
                save = Take(fileEndOf: sessionId);
            }
        }
        Write(save);
    }

    /// <summary>Stores the report when <paramref name="seq"/> is above the last accepted one (default: <paramref name="at"/> in ms); false when ignored.</summary>
    public bool Accept(string sessionId, string state, string? message, long? seq, DateTimeOffset at)
    {
        Snapshot? save = null;
        bool accepted;
        lock (_lock)
        {
            Load();
            var next = new SessionReport(state, message is { Length: > 0 } ? message : null, seq ?? at.ToUnixTimeMilliseconds(), at);
            var hadBlocked = false;
            accepted = false;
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
                save = Take(fileEndOf: hadBlocked && state != Blocked ? sessionId : null);
            }
        }
        Write(save);
        return accepted;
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
        Snapshot? save = null;
        lock (_lock)
        {
            Load();
            _endedAt.TryRemove(sessionId, out _);
            var hadFiled = _endsFiled.Remove(sessionId);
            if (_bySession.TryRemove(sessionId, out var last) && last.State == Blocked || hadFiled)
            {
                save = Take(fileEndOf: null);
            }
        }
        Write(save);
    }

    /// <summary>Reads the file once: only blocked reports are restored (a working or idle one is outranked by hooks a restart loses too).</summary>
    private void Load()
    {
        if (_loaded)
        {
            return;
        }
        lock (_loadLock)
        {
            if (!_loaded)
            {
                ReadFile();
                _loaded = true;
            }
        }
    }

    private void ReadFile()
    {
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
                        _endsFiled.Add(endedSession);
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
            _endsFiled.Clear();
        }
    }

    /// <summary>What one write puts in the file: taken under <see cref="_lock"/>, written after it.</summary>
    private sealed record Snapshot(long Version, List<KeyValuePair<string, SessionReport>> Blocked, List<KeyValuePair<string, DateTimeOffset>> Ended);

    /// <summary>
    /// Takes what the file is to hold, under <see cref="_lock"/>: the blocked reports and the ends already filed, plus <paramref name="fileEndOf"/>'s
    /// (an end that dropped a blocked report). An end kept only in memory stays out. Null for a book with no file.
    /// </summary>
    private Snapshot? Take(string? fileEndOf)
    {
        if (file is null)
        {
            return null;
        }
        if (fileEndOf is not null)
        {
            _endsFiled.Add(fileEndOf);
        }
        var blocked = _bySession.Where(p => p.Value.State == Blocked).OrderBy(p => p.Value.At).TakeLast(Capacity).ToList();
        var ended = _endedAt.Where(p => _endsFiled.Contains(p.Key)).OrderBy(p => p.Value).TakeLast(Capacity).ToList();
        return new Snapshot(++_taken, blocked, ended);
    }

    /// <summary>Writes <paramref name="snapshot"/> outside <see cref="_lock"/>; one older than a snapshot already written is skipped.</summary>
    private void Write(Snapshot? snapshot)
    {
        if (snapshot is null || file is null)
        {
            return;
        }
        lock (_saveLock)
        {
            if (snapshot.Version <= _written)
            {
                return;
            }
            _written = snapshot.Version;
            try
            {
                Directory.CreateDirectory(PathFolder.Of(Path.GetFullPath(file)));
                var temp = file + ".tmp";
                using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
                using (var json = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
                {
                    json.WriteStartArray();
                    foreach (var (session, r) in snapshot.Blocked)
                    {
                        json.WriteStartObject();
                        json.WriteString("session", session);
                        json.WriteString("state", r.State);
                        json.WriteString("message", r.Message);
                        json.WriteNumber("seq", r.Seq);
                        json.WriteString("at", r.At);
                        json.WriteEndObject();
                    }
                    foreach (var (session, at) in snapshot.Ended)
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
}
