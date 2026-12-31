using System.Text.Json;
using Pilot.Contracts;

namespace Pilot.Node.Sessions;

/// <summary>
/// One session the node launched, from its start to its end: who it was for, what started it, how it ended and what it cost.
/// Keyed by <see cref="JobId"/>, the first eight characters of its first session id; later ids (a resume, a compaction) follow it.
/// </summary>
public sealed record SessionLedgerEntry
{
    public required string JobId { get; init; }

    /// <summary>Every session id it ran under, the first one first.</summary>
    public string[] SessionIds { get; init; } = [];

    public string Name { get; init; } = "";

    public SessionRole Role { get; init; }

    public string? Flight { get; init; }

    public string? Leg { get; init; }

    public int? Pr { get; init; }

    /// <summary>The command or event that started it (<see cref="SessionStartReasons"/>).</summary>
    public string StartReason { get; init; } = SessionStartReasons.Other;

    public string? Model { get; init; }

    /// <summary>The login (email) the node held when it started the session (#1123); null for an adopted session or one recorded before that.</summary>
    public string? Account { get; init; }

    public DateTimeOffset StartedAt { get; init; }

    public DateTimeOffset? EndedAt { get; init; }

    /// <summary>Why it ended (<see cref="SessionEndReasons"/>); null while it runs.</summary>
    public string? EndReason { get; init; }

    /// <summary>Who ended it: a node component or a person's name, when the node stopped it.</summary>
    public string? EndedBy { get; init; }

    /// <summary>Its spend in weighted tokens, as of the last time the node saw it.</summary>
    public long Tokens { get; init; }

    /// <summary>Wall time from start to end, in seconds; zero while it runs.</summary>
    public long WallSeconds { get; init; }

    /// <summary>What woke it after its start (<c>compaction</c>, <c>say</c>), in order.</summary>
    public string[] Resumes { get; init; } = [];

    /// <summary>When the node last compacted it (the Compactor); null when it never has.</summary>
    public DateTimeOffset? CompactedAt { get; init; }

    /// <summary>Why it was last compacted, in a line.</summary>
    public string? CompactedBecause { get; init; }

    /// <summary>
    /// Set from just before the node stops the session to resume it for a say until the resume ends; null otherwise (and for a ledger
    /// written by an older release). A node that finds it set on a session with no process knows the session as interrupted by the
    /// node's own stop, not as ended (PIL1543).
    /// </summary>
    public SessionResumeMark? ResumeMark { get; init; }

    /// <summary>
    /// When Claude Code last refused to resume the session because its saved state is missing (#1766); null when it never did, and for a
    /// ledger written by an older release. A later resume that works clears it, so a set value means the session is not resumable now.
    /// </summary>
    public DateTimeOffset? ResumeRefusedAt { get; init; }

    /// <summary>The refusal <see cref="ResumeRefusedAt"/> records, in a line.</summary>
    public string? ResumeRefusal { get; init; }
}

/// <summary>The say a session was being stopped and resumed for: when it began, its sender and its text as given (before NodeVoice's prefix).</summary>
/// <remarks>
/// <paramref name="SenderRetries"/>: the sender tells the say again itself (JobRunner's tells), so the next node does not retry it (PIL1543). <paramref name="Persons"/>: the person said it, and
/// <paramref name="Unseen"/>: no session was seen to, so that the next node says it as theirs or not, as this one would have. One of an older release says neither, and is taken for a session's.
/// </remarks>
public sealed record SessionResumeMark(DateTimeOffset At, string Who, string Text, bool SenderRetries = false, bool Compact = false, bool Persons = false, bool Unseen = false);

/// <summary>
/// The node's ledger of every session it launched, in <c>session-ledger.json</c> in its data folder, so a restart keeps it.
/// Its entries outlive the tracker's ended-row retention: the tracker forgets a row after a day, the ledger keeps the account.
/// </summary>
public sealed class SessionLedger(string? file = null, TimeProvider? time = null)
{
    private const int Capacity = 2000;

    private readonly object _lock = new();
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private List<SessionLedgerEntry>? _entries;

    // Positions of the last entry by job id and by each session id (both case-insensitive), so Find is a lookup per id, not a scan of every
    // entry per id (#1365). Dropped by every write and rebuilt by the next Find; a write already rewrites the whole file, so this costs no more.
    private Dictionary<string, int>? _byJob;
    private Dictionary<string, int>? _bySession;

    public TextWriter Error { get; set; } = TextWriter.Null;

    /// <summary>
    /// The email of the login the node holds now, read when a session starts (#1123). A provider set once where the ledger is built, not a
    /// parameter of <see cref="Started"/>, so the call sites (workers, watchtower, many tests) stay as they are.
    /// </summary>
    public Func<string?>? Account { get; set; }

    public static string FileIn(string dataFolder) => Path.Combine(dataFolder, "session-ledger.json");

    /// <summary>Records a session the node started, under <paramref name="jobId"/>; one of the same job id is replaced.</summary>
    public void Started(string jobId, string name, SessionRoleInfo role, string reason, string? model, int? pr = null)
    {
        lock (_lock)
        {
            var entries = Load();
            entries.RemoveAll(e => e.JobId == jobId);
            Dirty();
            entries.Add(new SessionLedgerEntry
            {
                JobId = jobId, SessionIds = [jobId], Name = name, Role = role.Role, Flight = role.Flight, Leg = role.Leg, Pr = pr,
                StartReason = reason, Model = model, Account = Account?.Invoke(), StartedAt = _time.GetUtcNow(),
            });
            if (entries.Count > Capacity)
            {
                entries.RemoveRange(0, entries.Count - Capacity);
                Dirty();
            }
            Save(entries);
        }
    }

    /// <summary>
    /// Takes in a live session the node knows by role but did not record: an entry keyed by the row's id with start reason
    /// <see cref="SessionStartReasons.BeforeLedger"/>. A no-op when the ledger already knows the row.
    /// </summary>
    public void Adopt(SessionRow row, int? pr = null)
    {
        lock (_lock)
        {
            var entries = Load();
            if (FindLocked(entries, [row.SessionId, row.Id, .. row.EarlierSessionIds ?? []]) is not null)
            {
                return;
            }
            Dirty();
            entries.Add(new SessionLedgerEntry
            {
                JobId = row.Id,
                SessionIds = [.. new[] { row.Id, row.SessionId }.Concat(row.EarlierSessionIds ?? []).Distinct()],
                Name = row.Name, Role = row.Role, Flight = row.Flight, Leg = row.Leg, Pr = pr,
                StartReason = SessionStartReasons.BeforeLedger, Model = row.Model, StartedAt = row.StartedAt, Tokens = row.SpendWeighted,
            });
            if (entries.Count > Capacity)
            {
                entries.RemoveRange(0, entries.Count - Capacity);
                Dirty();
            }
            Save(entries);
        }
    }

    /// <summary>The <c>EndedBy</c> of a session that finished or crashed on its own: Claude Code ended it, not the node or a person.</summary>
    public const string ClaudeEnded = "claude";

    /// <summary>The entry of the session known by one of <paramref name="ids"/> (job, row or session ids), else null.</summary>
    public SessionLedgerEntry? Find(IEnumerable<string> ids)
    {
        lock (_lock)
        {
            return FindLocked(Load(), ids);
        }
    }

    /// <summary>Every entry, oldest first.</summary>
    public SessionLedgerEntry[] All()
    {
        lock (_lock)
        {
            return [.. Load()];
        }
    }

    /// <summary>The node stopped the session known by one of <paramref name="ids"/>: its end is recorded with <paramref name="reason"/>, unless it has ended already.</summary>
    public void Stopped(IEnumerable<string> ids, string reason, string by)
    {
        lock (_lock)
        {
            var entries = Load();
            if (FindLocked(entries, ids) is { EndReason: null } entry)
            {
                var now = _time.GetUtcNow();
                Replace(entries, entry, entry with { EndedAt = now, EndReason = reason, EndedBy = by, WallSeconds = Wall(entry, now), ResumeMark = null });
                Save(entries);
            }
        }
    }

    /// <summary>Notes that the node compacted the session known by one of <paramref name="ids"/>, when and why; the session row shows it.</summary>
    public SessionLedgerEntry? Compacted(IEnumerable<string> ids, DateTimeOffset at, string why)
    {
        lock (_lock)
        {
            var entries = Load();
            if (FindLocked(entries, ids) is not { } entry)
            {
                return null;
            }
            var next = entry with { CompactedAt = at, CompactedBecause = why };
            Replace(entries, entry, next);
            Save(entries);
            return next;
        }
    }

    /// <summary>Notes that the node woke the session (a compaction, a say); the resume mark is done with.</summary>
    /// <param name="runs">Whether a process of it runs already, though it is told nothing: its account is open once more then. Any other is opened by its next turn (<see cref="Observe"/>).</param>
    public void Resumed(IEnumerable<string> ids, string how, bool runs = false)
    {
        lock (_lock)
        {
            var entries = Load();
            if (FindLocked(entries, ids) is { } entry)
            {
                // A resume that works proves the session resumable, whatever an earlier refusal said (#1766).
                var next = entry with { Resumes = [.. entry.Resumes, how], ResumeMark = null, ResumeRefusedAt = null, ResumeRefusal = null };
                Replace(entries, entry, runs ? next with { EndedAt = null, EndReason = null, EndedBy = null, WallSeconds = 0 } : next);
                Save(entries);
            }
        }
    }

    /// <summary>Records that Claude Code refused to resume the session known by one of <paramref name="ids"/> because its saved state is missing (#1766).</summary>
    public void ResumeRefused(IEnumerable<string> ids, string refusal)
    {
        lock (_lock)
        {
            var entries = Load();
            if (FindLocked(entries, ids) is { } entry)
            {
                Replace(entries, entry, entry with { ResumeRefusedAt = _time.GetUtcNow(), ResumeRefusal = refusal });
                Save(entries);
            }
        }
    }

    /// <summary>Whether the session known by one of <paramref name="ids"/> was refused a resume for its missing saved state and has not been resumed since (#1766).</summary>
    public bool IsResumeRefused(IEnumerable<string> ids)
    {
        lock (_lock)
        {
            return FindLocked(Load(), ids) is { ResumeRefusedAt: not null };
        }
    }

    /// <summary>Marks the session as about to be stopped and resumed for <paramref name="text"/> from <paramref name="who"/> (PIL1543).</summary>
    public void ResumeBegun(IEnumerable<string> ids, string who, string text, bool senderRetries = false, bool compact = false, bool persons = false, bool unseen = false)
    {
        lock (_lock)
        {
            var entries = Load();
            if (FindLocked(entries, ids) is { EndReason: null } entry)
            {
                Replace(entries, entry, entry with { ResumeMark = new SessionResumeMark(_time.GetUtcNow(), who, text, senderRetries, compact, persons, unseen) });
                Save(entries);
            }
        }
    }

    /// <summary>The resume ended without a resume (a delivery failure the say reports): the mark is cleared.</summary>
    public void ResumeAbandoned(IEnumerable<string> ids)
    {
        lock (_lock)
        {
            var entries = Load();
            if (FindLocked(entries, ids) is { ResumeMark: not null } entry)
            {
                Replace(entries, entry, entry with { ResumeMark = null });
                Save(entries);
            }
        }
    }

    /// <summary>
    /// Whether the session known by one of <paramref name="ids"/> was left stopped by the node's own interrupted resume: marked, and not
    /// ended on purpose. The one test every reader of an owner's end uses.
    /// </summary>
    public bool LeftMidResume(IEnumerable<string> ids)
    {
        lock (_lock)
        {
            return FindLocked(Load(), ids) is { ResumeMark: not null, EndReason: null or SessionEndReasons.Finished };
        }
    }

    /// <summary>
    /// What the tracker saw of a row: its session id (followed), model and spend, and, when it ended with no node stop, an end
    /// by its state (finished, or crashed when Claude Code says failed). Working again after an end reopens the entry.
    /// Returns the entry as it is now, or null when the node did not start the row.
    /// </summary>
    public SessionLedgerEntry? Observe(SessionRow row, DateTimeOffset? endedAt)
    {
        lock (_lock)
        {
            var entries = Load();
            if (FindLocked(entries, [row.SessionId, row.Id, .. row.EarlierSessionIds ?? []]) is not { } entry)
            {
                return null;
            }
            var next = entry with
            {
                SessionIds = entry.SessionIds.Contains(row.SessionId) ? entry.SessionIds : [.. entry.SessionIds, row.SessionId],
                Model = row.Model ?? entry.Model,
                Tokens = Math.Max(entry.Tokens, row.SpendWeighted),
            };
            var ended = row.State is SessionState.Ended or SessionState.Failed;
            var resumedOn = ended && row.EndedBecause?.StartsWith("resumed as", StringComparison.Ordinal) == true;
            if (ended && !resumedOn && next.EndReason is null && next.ResumeMark is null)
            {
                var at = endedAt ?? _time.GetUtcNow();
                next = next with { EndedAt = at, EndReason = row.State == SessionState.Failed ? SessionEndReasons.Crashed : SessionEndReasons.Finished, EndedBy = ClaudeEnded, WallSeconds = Wall(next, at) };
            }
            else if (!ended && next.EndReason is not null && row.State is SessionState.Working or SessionState.Waiting)
            {
                // Working again after it ended: its account is open once more.
                next = next with { EndedAt = null, EndReason = null, EndedBy = null, WallSeconds = 0 };
            }
            if (next != entry)
            {
                Replace(entries, entry, next);
                Save(entries);
            }
            return next;
        }
    }

    /// <summary>
    /// <paramref name="row"/> with the ledger's account of a session the node launched (<see cref="Observe"/>): what started it, and once it
    /// ended, why, when and at what wall time. The row as it is when the node did not start it.
    /// </summary>
    public SessionRow Stamp(SessionRow row, DateTimeOffset? endedAt)
    {
        if (Observe(row, endedAt) is not { } entry)
        {
            return row;
        }
        var ended = entry.EndReason is not null;
        return row with
        {
            StartReason = entry.StartReason,
            NodeStarted = entry.StartReason == SessionStartReasons.BeforeLedger ? null : true,
            Account = entry.Account,
            Pr = entry.Pr ?? row.Pr,
            EndReason = entry.EndReason,
            EndedAt = ended ? entry.EndedAt : null,
            WallSeconds = ended ? entry.WallSeconds : null,
            LastCompactedAt = entry.CompactedAt,
            CompactedBecause = entry.CompactedBecause,
        };
    }

    private static long Wall(SessionLedgerEntry entry, DateTimeOffset end) => Math.Max(0, (long)(end - entry.StartedAt).TotalSeconds);

    private SessionLedgerEntry? FindLocked(List<SessionLedgerEntry> entries, IEnumerable<string> ids)
    {
        if (_byJob is null || _bySession is null)
        {
            var byJob = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var bySession = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < entries.Count; i++)
            {
                // Later entries overwrite earlier ones: the last match wins, as the linear scan's LastOrDefault did.
                byJob[entries[i].JobId] = i;
                foreach (var sessionId in entries[i].SessionIds)
                {
                    bySession[sessionId] = i;
                }
            }
            _byJob = byJob;
            _bySession = bySession;
        }
        foreach (var id in ids)
        {
            var job = id.Length > 8 ? id[..8] : id;
            var at = Math.Max(_byJob.TryGetValue(job, out var j) ? j : -1, _bySession.TryGetValue(id, out var s) ? s : -1);
            if (at >= 0)
            {
                return entries[at];
            }
        }
        return null;
    }

    private void Replace(List<SessionLedgerEntry> entries, SessionLedgerEntry old, SessionLedgerEntry next)
    {
        entries[entries.IndexOf(old)] = next;
        Dirty();
    }

    private void Dirty()
    {
        _byJob = null;
        _bySession = null;
    }

    private List<SessionLedgerEntry> Load()
    {
        if (_entries is not null)
        {
            return _entries;
        }
        var entries = new List<SessionLedgerEntry>();
        try
        {
            if (file is not null && File.Exists(file))
            {
                entries = Parse(File.ReadAllBytes(file));
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            // A broken file is an empty ledger, written afresh by the next start.
        }
        return _entries = entries;
    }

    private void Save(List<SessionLedgerEntry> entries)
    {
        if (file is null)
        {
            return;
        }
        try
        {
            Directory.CreateDirectory(PathFolder.Of(Path.GetFullPath(file)));
            var temp = file + ".tmp";
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var json = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
            {
                Write(json, entries);
            }
            AtomicFile.Replace(temp, file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Error.WriteLine($"session ledger: could not write {file}: {ex.Message}");
        }
    }

    // Written and read by hand: the node is published native AOT, which reflection-based JSON does not survive.
    private static void Write(Utf8JsonWriter json, List<SessionLedgerEntry> entries)
    {
        json.WriteStartArray();
        foreach (var e in entries)
        {
            // Out to the file as it goes: unflushed, the writer held the whole ledger in one buffer it doubled until it fitted, 8 MB
            // on the large object heap at every save of DE1's 2,000 entries (pilot #1443).
            if (json.BytesPending > 32 * 1024)
            {
                json.Flush();
            }
            json.WriteStartObject();
            json.WriteString("job", e.JobId);
            json.WriteStartArray("sessionIds");
            foreach (var id in e.SessionIds)
            {
                json.WriteStringValue(id);
            }
            json.WriteEndArray();
            json.WriteString("name", e.Name);
            json.WriteString("role", e.Role.ToString());
            json.WriteString("flight", e.Flight);
            json.WriteString("leg", e.Leg);
            if (e.Pr is { } pr)
            {
                json.WriteNumber("pr", pr);
            }
            json.WriteString("startReason", e.StartReason);
            json.WriteString("model", e.Model);
            if (e.Account is { } account)
            {
                json.WriteString("account", account);
            }
            json.WriteString("startedAt", e.StartedAt);
            if (e.EndedAt is { } endedAt)
            {
                json.WriteString("endedAt", endedAt);
            }
            json.WriteString("endReason", e.EndReason);
            json.WriteString("endedBy", e.EndedBy);
            json.WriteNumber("tokens", e.Tokens);
            json.WriteNumber("wallSeconds", e.WallSeconds);
            json.WriteStartArray("resumes");
            foreach (var r in e.Resumes)
            {
                json.WriteStringValue(r);
            }
            json.WriteEndArray();
            if (e.CompactedAt is { } compactedAt)
            {
                json.WriteString("compactedAt", compactedAt);
                json.WriteString("compactedBecause", e.CompactedBecause);
            }
            if (e.ResumeRefusedAt is { } refusedAt)
            {
                json.WriteString("resumeRefusedAt", refusedAt);
                json.WriteString("resumeRefusal", e.ResumeRefusal);
            }
            if (e.ResumeMark is { } mark)
            {
                json.WriteStartObject("resumeMark");
                json.WriteString("at", mark.At);
                json.WriteString("who", mark.Who);
                json.WriteString("text", mark.Text);
                if (mark.SenderRetries)
                {
                    json.WriteBoolean("senderRetries", true);
                }
                if (mark.Compact)
                {
                    json.WriteBoolean("compact", true);
                }
                if (mark.Persons)
                {
                    json.WriteBoolean("persons", true);
                }
                if (mark.Unseen)
                {
                    json.WriteBoolean("unseen", true);
                }
                json.WriteEndObject();
            }
            json.WriteEndObject();
        }
        json.WriteEndArray();
    }

    private static List<SessionLedgerEntry> Parse(byte[] bytes)
    {
        var entries = new List<SessionLedgerEntry>();
        using var doc = JsonDocument.Parse(bytes);
        foreach (var item in doc.RootElement.EnumerateArray())
        {
            string? Text(string name) => item.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            string[] List(string name) => item.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array ? [.. v.EnumerateArray().Select(a => a.GetString() ?? "")] : [];
            if (Text("job") is not { Length: > 0 } job)
            {
                continue;
            }
            entries.Add(new SessionLedgerEntry
            {
                JobId = job,
                SessionIds = List("sessionIds"),
                Name = Text("name") ?? "",
                Role = Enum.TryParse<SessionRole>(Text("role"), out var role) ? role : SessionRole.AdHoc,
                Flight = Text("flight"),
                Leg = Text("leg"),
                Pr = item.TryGetProperty("pr", out var pr) && pr.ValueKind == JsonValueKind.Number ? pr.GetInt32() : null,
                StartReason = Text("startReason") ?? SessionStartReasons.Other,
                Model = Text("model"),
                Account = Text("account"),
                StartedAt = DateTimeOffset.TryParse(Text("startedAt"), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var started) ? started : default,
                EndedAt = DateTimeOffset.TryParse(Text("endedAt"), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var ended) ? ended : null,
                EndReason = Text("endReason"),
                EndedBy = Text("endedBy"),
                Tokens = item.TryGetProperty("tokens", out var tokens) && tokens.ValueKind == JsonValueKind.Number ? tokens.GetInt64() : 0,
                WallSeconds = item.TryGetProperty("wallSeconds", out var wall) && wall.ValueKind == JsonValueKind.Number ? wall.GetInt64() : 0,
                Resumes = List("resumes"),
                CompactedAt = DateTimeOffset.TryParse(Text("compactedAt"), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var compactedAt) ? compactedAt : null,
                CompactedBecause = Text("compactedBecause"),
                ResumeRefusedAt = DateTimeOffset.TryParse(Text("resumeRefusedAt"), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var refusedAt) ? refusedAt : null,
                ResumeRefusal = Text("resumeRefusal"),
                ResumeMark = item.TryGetProperty("resumeMark", out var mark) && mark.ValueKind == JsonValueKind.Object
                    && DateTimeOffset.TryParse(mark.TryGetProperty("at", out var markAt) ? markAt.GetString() : null, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var markTime)
                    ? new SessionResumeMark(markTime, mark.TryGetProperty("who", out var who) ? who.GetString() ?? "" : "", mark.TryGetProperty("text", out var markText) ? markText.GetString() ?? "" : "",
                        mark.TryGetProperty("senderRetries", out var retries) && retries.ValueKind == JsonValueKind.True,
                        mark.TryGetProperty("compact", out var compactMark) && compactMark.ValueKind == JsonValueKind.True,
                        mark.TryGetProperty("persons", out var persons) && persons.ValueKind == JsonValueKind.True,
                        mark.TryGetProperty("unseen", out var unseen) && unseen.ValueKind == JsonValueKind.True)
                    : null,
            });
        }
        return entries;
    }
}
