using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Pilot.Contracts;

namespace Pilot.Node.Sessions;

/// <summary>One assistant message's usage as a transcript holds it: what the ledger is fed.</summary>
/// <param name="Id">The message id; Claude Code repeats a message on every content block it streamed, so the id is the key.</param>
/// <param name="At">The transcript line's <c>timestamp</c>; null when the line had none.</param>
public sealed record SpendMessage(string Id, MessageUsage Usage, DateTimeOffset? At, string? Model, string? Effort);

/// <summary>One message in the ledger: its usage against the session, flight, leg, role, model, effort and round it was spent under.</summary>
public sealed record SpendEntry(
    string Id,
    string Session,
    string? Name,
    string? Flight,
    string? Leg,
    string Role,
    string? Model,
    string? Effort,
    int Round,
    MessageUsage Usage,
    DateTimeOffset At)
{
    public long Tokens => Usage.Input + Usage.CacheCreation + Usage.CacheRead + Usage.Output;
}

/// <summary>A leg's spend in the 7-day window: its tokens, its share of the window's spend in percent, and its latest model and effort.</summary>
public sealed record LegSpend(long Tokens, double Share, string? Model, string? Effort);

/// <summary>The window a <see cref="SpendReport"/> covers.</summary>
public static class SpendWindows
{
    public static readonly string[] Names = ["5h", "today", "week"];

    /// <summary>
    /// <c>5h</c> and <c>week</c> are the account's windows when the usage figures give a reset still ahead (the window ends
    /// there and began a span before it), else the span counted back from <paramref name="now"/>. <c>today</c> is the local day.
    /// </summary>
    /// <returns>Null for a name that is no window.</returns>
    public static (DateTimeOffset From, DateTimeOffset To, bool FromAccount)? Resolve(string window, DateTimeOffset now, TimeZoneInfo zone, UsageRow? usage)
    {
        switch (window)
        {
            case "5h":
                return Span(TimeSpan.FromHours(5), usage?.FiveHour?.ResetsAt, now);
            case "week":
                return Span(TimeSpan.FromDays(7), usage?.SevenDay?.ResetsAt, now);
            case "today":
                var local = TimeZoneInfo.ConvertTime(now, zone);
                var midnight = new DateTimeOffset(local.Date, zone.GetUtcOffset(local.Date));
                var next = local.Date.AddDays(1);
                return (midnight, new DateTimeOffset(next, zone.GetUtcOffset(next)), false);
            default:
                return null;
        }
    }

    private static (DateTimeOffset, DateTimeOffset, bool) Span(TimeSpan span, DateTimeOffset? resets, DateTimeOffset now) =>
        resets is { } end && end > now ? (end - span, end, true) : (now - span, now, false);
}

/// <summary>Which role of the ledger a session is: the node's fixers carry no role of their own.</summary>
public static partial class SpendRoles
{
    /// <summary>planner, worker, reviewer, fixer, watchtower, investigator, pilot or adhoc.</summary>
    public static string Of(string? sessionName, SessionRole role) =>
        role == SessionRole.Fixer || SessionRoles.IsFixerName(sessionName)
            ? "fixer"
            : role switch
            {
                SessionRole.Watchtower => "watchtower",
                SessionRole.Pilot => "pilot",
                SessionRole.Worker => "worker",
                SessionRole.Reviewer => "reviewer",
                SessionRole.Planner => "planner",
                SessionRole.Investigator => "investigator",
                _ => "adhoc",
            };
}

/// <summary>
/// The node's token ledger: every assistant message's usage once, timestamped, against the session's flight, leg, role,
/// model, effort and round. Kept as <c>spend.jsonl</c> beside the store, append-only and never compacted with the journal, so
/// it survives a restart and outlives the day a session row is listed. A message whose usage grew since it was written (a
/// streamed one) is appended again, and the later line wins on load.
/// </summary>
public sealed partial class SpendLedger
{
    public const string FileName = "spend.jsonl";

    /// <summary>
    /// How far back from the ledger's clock a message is held in memory (#2038): the week window, which <see cref="SpendWindows.Resolve"/> never
    /// starts more than 7 days back, plus a day. An older message is folded into the kept sums and dropped; <c>spend.jsonl</c> keeps it.
    /// </summary>
    public static readonly TimeSpan Window = TimeSpan.FromDays(8);

    /// <summary>How often the held messages are scanned for those that left the window: a pass, not a scan on every <see cref="Record"/>.</summary>
    public static readonly TimeSpan PruneEvery = TimeSpan.FromMinutes(5);

    // While loading, a message is folded once it is this much older than the newest line read, so a message's later lines (they lie close
    // together in the file) have all been seen first.
    private static readonly TimeSpan LoadSlack = TimeSpan.FromDays(1);
    private const int LoadFoldEvery = 4096;

    private readonly object _lock = new();
    private readonly string? _file;
    private readonly TimeProvider _clock;
    private readonly Dictionary<string, SpendEntry> _entries = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _rounds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _pool = new(StringComparer.Ordinal);
    private DateTimeOffset _nextPrune = DateTimeOffset.MinValue;
    private int _poolLive;

    /// <summary>A ledger in <paramref name="file"/>, read now if it is there; null keeps it in memory only. <paramref name="time"/> is the clock the window is counted back from.</summary>
    public SpendLedger(string? file = null, TimeProvider? time = null)
    {
        _file = file;
        _clock = time ?? TimeProvider.System;
        Load();
    }

    public static string FileIn(string dataFolder) => Path.Combine(dataFolder, FileName);

    /// <summary>Where this says what it would have said on stderr; nothing for one built without.</summary>
    public TextWriter Error { get; set; } = TextWriter.Null;

    /// <summary>How many messages are held in memory now: never more than the window's (plus up to <see cref="PruneEvery"/> of them not yet dropped).</summary>
    public int Held
    {
        get
        {
            lock (_lock)
            {
                return _entries.Count;
            }
        }
    }

    /// <summary>
    /// The held messages at or after <paramref name="from"/>: a copy of just those. Only the window is held, so a <paramref name="from"/> older than
    /// <see cref="Window"/> reads the window; the sums answer anything about the whole history.
    /// </summary>
    public IReadOnlyList<SpendEntry> Since(DateTimeOffset from)
    {
        lock (_lock)
        {
            var found = new List<SpendEntry>();
            foreach (var entry in _entries.Values)
            {
                if (entry.At >= from)
                {
                    found.Add(entry);
                }
            }
            return found;
        }
    }

    /// <summary>
    /// Takes a session's messages: the new ones, and those whose usage changed, are appended. A session keeps the round it
    /// first had, however many go-arounds its leg has had since. A message older than the window that the ledger does not hold is
    /// taken as one already folded away (a transcript read again from its start gives every message again), so it counts nowhere.
    /// </summary>
    /// <param name="round">The leg's go-around count now; used for a session the ledger has not seen.</param>
    /// <returns>Whether any message was new or changed (so <see cref="Version"/> moved).</returns>
    public bool Record(string sessionId, string? name, SessionRoleInfo role, string roleName, int round, IEnumerable<SpendMessage> messages, DateTimeOffset now)
    {
        var text = new StringBuilder();
        var changed = false;
        lock (_lock)
        {
            var cut = _clock.GetUtcNow() - Window;
            if (!_rounds.TryGetValue(sessionId, out var kept))
            {
                _rounds[Pooled(sessionId) ?? sessionId] = kept = round;
            }
            foreach (var message in messages)
            {
                _entries.TryGetValue(message.Id, out var held);
                if (held is not null && held.Usage == message.Usage)
                {
                    continue;
                }
                var at = message.At ?? held?.At ?? now;
                if (held is null && at < cut)
                {
                    continue;
                }
                var entry = new SpendEntry(message.Id, Pooled(sessionId) ?? sessionId, Pooled(name), Pooled(role.Flight), Pooled(role.Leg), Pooled(roleName) ?? roleName,
                    Pooled(message.Model), Pooled(message.Effort), kept, message.Usage, at);
                _entries[message.Id] = entry;
                Account(held, entry);
                text.Append(Line(entry)).Append('\n');
            }
            Prune();
            if (text.Length > 0)
            {
                Append(text.ToString());
                changed = true;
            }
        }
        if (changed)
        {
            Recorded?.Invoke();
        }
        return changed;
    }

    /// <summary>Raised, outside the lock, after a <see cref="Record"/> that added or changed a message; a test awaits it instead of polling.</summary>
    public event Action? Recorded;

    // The one copy of a string every entry repeats (session, name, flight, leg, role, model, effort). A pool the ledger owns and rebuilds at each prune
    // from what is still held, so it never keeps a string nothing refers to (string.Intern would, for the life of the process). Under _lock.
    private string? Pooled(string? value)
    {
        if (value is null)
        {
            return null;
        }
        if (_pool.TryGetValue(value, out var shared))
        {
            return shared;
        }
        _pool[value] = value;
        return value;
    }

    // Drops the messages that left the window, at most once per PruneEvery: their sums are already kept, so nothing is lost by it. Under _lock.
    private void Prune()
    {
        var now = _clock.GetUtcNow();
        if (now < _nextPrune)
        {
            return;
        }
        _nextPrune = now + PruneEvery;
        FoldBefore(now - Window);
    }

    private void FoldBefore(DateTimeOffset cut)
    {
        var dropped = false;
        foreach (var (id, entry) in _entries)
        {
            if (entry.At < cut)
            {
                _entries.Remove(id);
                dropped = true;
            }
        }
        // Rebuilt only when the pool has doubled since the last rebuild (and holds a few thousand): a rebuild walks every held entry, so doing it at each
        // prune would cost the whole window every few minutes for strings that are a few dozen bytes each.
        if (!dropped || _pool.Count < Math.Max(4096, 2 * _poolLive))
        {
            return;
        }
        _pool.Clear();
        foreach (var entry in _entries.Values)
        {
            _pool.TryAdd(entry.Session, entry.Session);
            Keep(entry.Name);
            Keep(entry.Flight);
            Keep(entry.Leg);
            Keep(entry.Role);
            Keep(entry.Model);
            Keep(entry.Effort);
        }
        _poolLive = _pool.Count;

        void Keep(string? value)
        {
            if (value is not null)
            {
                _pool.TryAdd(value, value);
            }
        }
    }

    /// <summary>What was spent over <paramref name="window"/>, by flight and by role; null for a name that is no window.</summary>
    public SpendReport? Report(string window, DateTimeOffset now, TimeZoneInfo zone, UsageRow? usage)
    {
        if (SpendWindows.Resolve(window, now, zone, usage) is not var (from, to, account))
        {
            return null;
        }
        // One pass over the held messages, summed into one small row per flight and per role: no copy of the messages.
        var flights = new Dictionary<string, Tally>(StringComparer.Ordinal);
        var roles = new Dictionary<string, Tally>(StringComparer.Ordinal);
        Tally all = default;
        lock (_lock)
        {
            foreach (var e in _entries.Values)
            {
                if (e.At < from || e.At >= to)
                {
                    continue;
                }
                all.Add(e);
                Bump(flights, e.Flight ?? "-", e);
                Bump(roles, e.Role, e);
            }
        }
        return new SpendReport
        {
            Window = window,
            From = from,
            To = to,
            FromAccount = account,
            Messages = all.Count,
            Tokens = all.Tokens,
            Weighted = all.Twentieths / 20,
            Flights = Rows(flights),
            Roles = Rows(roles),
        };
    }

    private struct Tally
    {
        public long Count;
        public long Tokens;
        public long Twentieths;

        public void Add(SpendEntry e)
        {
            Count++;
            Tokens += e.Tokens;
            Twentieths += e.Usage.WeightedTwentieths;
        }
    }

    private static void Bump(Dictionary<string, Tally> by, string key, SpendEntry e)
    {
        by.TryGetValue(key, out var tally);
        tally.Add(e);
        by[key] = tally;
    }

    /// <summary>
    /// What a leg's rounds have spent inside the 7-day window, as tokens and as a share (percent) of everything the ledger holds for
    /// that window, with the model and effort of the leg's latest message. Null when the leg has spent nothing in it.
    /// </summary>
    public LegSpend? LegInWeek(string flight, string leg, DateTimeOffset now, UsageRow? usage)
    {
        if (SpendWindows.Resolve("week", now, TimeZoneInfo.Utc, usage) is not var (from, to, _))
        {
            return null;
        }
        long total = 0;
        Tally mine = default;
        SpendEntry? last = null;
        lock (_lock)
        {
            foreach (var e in _entries.Values)
            {
                if (e.At < from || e.At >= to)
                {
                    continue;
                }
                total += e.Usage.WeightedTwentieths;
                if (string.Equals(e.Flight, flight, StringComparison.OrdinalIgnoreCase) && string.Equals(e.Leg, leg, StringComparison.Ordinal))
                {
                    mine.Add(e);
                    if (last is null || e.At >= last.At)
                    {
                        last = e;
                    }
                }
            }
        }
        if (last is null || total <= 0)
        {
            return null;
        }
        return new LegSpend(mine.Tokens, mine.Twentieths * 100.0 / total, last.Model, last.Effort);
    }

    private Dictionary<string, long>? _byFlight;

    /// <summary>Every flight's tokens so far (keyed by code, case-insensitive), read from the per-flight sums and kept until a message changes them.</summary>
    public IReadOnlyDictionary<string, long> TokensByFlight()
    {
        lock (_lock)
        {
            return _byFlight ??= _flightSums.ToDictionary(p => p.Key, p => p.Value.Tokens, StringComparer.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// What <paramref name="flight"/> has spent so far, in all and per leg and round: every message the ledger has had for it, so since
    /// its first, read from the sums kept as the messages came in. Null for a flight the ledger has nothing for.
    /// </summary>
    public SpendFlightReport? FlightReport(string flight, DateTimeOffset now)
    {
        lock (_lock)
        {
            if (!_flightSums.TryGetValue(flight, out var sum) || sum.Messages == 0)
            {
                return null;
            }
            return new SpendFlightReport
            {
                Flight = sum.Name ?? flight,
                From = sum.FirstAt,
                To = now,
                Messages = sum.Messages,
                Tokens = sum.Tokens,
                Weighted = sum.Twentieths / 20,
                Legs =
                [
                    .. sum.Legs.Where(l => l.Value.Messages > 0).Select(l => new SpendLegRow
                    {
                        Leg = l.Key,
                        Messages = l.Value.Messages,
                        Tokens = l.Value.Tokens,
                        Weighted = l.Value.Twentieths / 20,
                        Rounds = [.. l.Value.Rounds.Where(r => r.Value.Messages > 0).OrderBy(r => r.Key).Select(r => new SpendRoundRow
                        {
                            Round = r.Key, Messages = r.Value.Messages, Tokens = r.Value.Tokens, Weighted = r.Value.Twentieths / 20,
                        })],
                    }),
                ],
            };
        }
    }

    // The rows of one grouping, the largest first. Shares are in tenths of a percent by the largest remainder, so they add up to 100.
    private static SpendRow[] Rows(Dictionary<string, Tally> by)
    {
        var groups = by.Select(p => (Key: p.Key, Count: p.Value.Count, Tokens: p.Value.Tokens, Twentieths: p.Value.Twentieths))
            .OrderByDescending(g => g.Twentieths).ThenBy(g => g.Key, StringComparer.Ordinal)
            .ToArray();
        var total = groups.Sum(g => g.Twentieths);
        var tenths = new long[groups.Length];
        if (total > 0)
        {
            var remainders = new (long Remainder, int Index)[groups.Length];
            for (var i = 0; i < groups.Length; i++)
            {
                var scaled = groups[i].Twentieths * 1000;
                tenths[i] = scaled / total;
                remainders[i] = (scaled % total, i);
            }
            var left = 1000 - tenths.Sum();
            foreach (var (_, index) in remainders.OrderByDescending(r => r.Remainder).ThenBy(r => r.Index).Take((int)left))
            {
                tenths[index]++;
            }
        }
        return [.. groups.Select((g, i) => new SpendRow { Key = g.Key, Messages = g.Count, Tokens = g.Tokens, Weighted = g.Twentieths / 20, Share = tenths[i] / 10.0 })];
    }

    private void Load()
    {
        if (_file is null || !File.Exists(_file))
        {
            return;
        }
        try
        {
            var newest = DateTimeOffset.MinValue;
            var lines = 0;
            foreach (var line in File.ReadLines(_file))
            {
                if (line.Length == 0)
                {
                    continue;
                }
                if (++lines % LoadFoldEvery == 0)
                {
                    FoldBefore(newest - Window - LoadSlack);
                }
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("mark", out _))
                    {
                        if (ParseMark(doc.RootElement) is { } mark)
                        {
                            _marks.Add(mark);
                        }
                    }
                    else if (Parse(doc.RootElement) is { } entry)
                    {
                        entry = Shared(entry);
                        _entries.TryGetValue(entry.Id, out var heldBefore);
                        _entries[entry.Id] = entry;
                        Account(heldBefore, entry);
                        _rounds.TryAdd(entry.Session, entry.Round);
                        if (entry.At > newest)
                        {
                            newest = entry.At;
                        }
                    }
                }
                catch (JsonException)
                {
                    // A line a crash cut short: the ledger goes on without it, and the transcript gives the message again.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Error.WriteLine($"spend ledger: could not read {_file}: {ex.Message}");
        }
        lock (_lock)
        {
            FoldBefore(_clock.GetUtcNow() - Window);
            _nextPrune = _clock.GetUtcNow() + PruneEvery;
        }
    }

    // A loaded entry with its repeated strings taken from the pool.
    private SpendEntry Shared(SpendEntry e) =>
        e with { Session = Pooled(e.Session) ?? e.Session, Name = Pooled(e.Name), Flight = Pooled(e.Flight), Leg = Pooled(e.Leg), Role = Pooled(e.Role) ?? e.Role, Model = Pooled(e.Model), Effort = Pooled(e.Effort) };

    private void Append(string text)
    {
        if (_file is null)
        {
            return;
        }
        try
        {
            Directory.CreateDirectory(PathFolder.Of(Path.GetFullPath(_file)));
            File.AppendAllText(_file, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Error.WriteLine($"spend ledger: could not write {_file}: {ex.Message}");
        }
    }

    private static string Line(SpendEntry e)
    {
        using var stream = new MemoryStream();
        using (var json = new Utf8JsonWriter(stream))
        {
            json.WriteStartObject();
            json.WriteString("id", e.Id);
            json.WriteString("session", e.Session);
            WriteOptional(json, "name", e.Name);
            WriteOptional(json, "flight", e.Flight);
            WriteOptional(json, "leg", e.Leg);
            json.WriteString("role", e.Role);
            WriteOptional(json, "model", e.Model);
            WriteOptional(json, "effort", e.Effort);
            json.WriteNumber("round", e.Round);
            json.WriteNumber("input", e.Usage.Input);
            json.WriteNumber("output", e.Usage.Output);
            json.WriteNumber("cacheRead", e.Usage.CacheRead);
            json.WriteNumber("cacheWrite", e.Usage.CacheCreation);
            json.WriteString("at", e.At.ToString("O", CultureInfo.InvariantCulture));
            json.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static void WriteOptional(Utf8JsonWriter json, string name, string? value)
    {
        if (value is not null)
        {
            json.WriteString(name, value);
        }
    }

    private static SpendEntry? Parse(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || Text(root, "id") is not { } id || Text(root, "session") is not { } session
            || Text(root, "role") is not { } role || Text(root, "at") is not { } at
            || !DateTimeOffset.TryParse(at, CultureInfo.InvariantCulture, DateTimeStyles.None, out var when))
        {
            return null;
        }
        return new SpendEntry(id, session, Text(root, "name"), Text(root, "flight"), Text(root, "leg"), role, Text(root, "model"), Text(root, "effort"),
            (int)Count(root, "round"), new MessageUsage(Count(root, "input"), Count(root, "cacheWrite"), Count(root, "cacheRead"), Count(root, "output")), when);
    }

    private static string? Text(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static long Count(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : 0;
}
