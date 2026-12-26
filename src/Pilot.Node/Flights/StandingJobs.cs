using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Pilot.Contracts;
using Pilot.Node.Sessions;

namespace Pilot.Node.Flights;

/// <summary>
/// One standing job (#1858): a text the node says to the watchtower every <see cref="Every"/>. Kept in <c>standing-jobs.json</c>; every
/// member is nullable or defaulted, as PILOT.md "Stored records" asks, since an update reads the file the last release wrote.
/// </summary>
public sealed record StandingJob
{
    /// <summary><c>sj1</c>, <c>sj2</c>: never reused, even after the job stopped (and never <c>s1</c>, which reads as a chat send id).</summary>
    public string Id { get; init => field = value ?? ""; } = "";

    public TimeSpan Every { get; init; } = TimeSpan.FromHours(1);

    public string Text { get; init => field = value ?? ""; } = "";

    /// <summary>Who set it.</summary>
    public string? Who { get; init; }

    /// <summary>The key of the machine it was set from, for one that was set on another: it ends when that one may not command this node any more. Null for one from here, and in a file from before this.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Machine { get; init; }

    /// <summary>When it was set: the runs count from here (<c>At + k * Every</c>).</summary>
    public DateTimeOffset At { get; init; }

    public DateTimeOffset NextAt { get; init; }

    /// <summary>When a run was last said to the watchtower.</summary>
    public DateTimeOffset? LastAt { get; init; }

    /// <summary>What the node held, as <see cref="StandingJobs.FingerprintOf"/> reads it, when the last run was said.</summary>
    public string? LastFingerprint { get; init; }

    /// <summary>What the last due run came to: one of <see cref="StandingJobs"/>'s outcomes (<c>said</c>, <c>reported</c>, <c>skipped: nothing changed</c> and the rest).</summary>
    public string? LastOutcome { get; init; }

    /// <summary>When the run that is due and not yet said was due; null with none waiting. Kept in the file, so a restart does not lose the run.</summary>
    public DateTimeOffset? DueAt { get; init; }

    /// <summary>What the node held when the waiting run was last looked at; kept with <see cref="DueAt"/>.</summary>
    public string? DueFingerprint { get; init; }

    public DateTimeOffset? StoppedAt { get; init; }
}

/// <summary>A due run waiting to be said: keyed by job and run time, so it is said once.</summary>
public sealed record StandingRun(string Key, string JobId, string Text, string Fingerprint, DateTimeOffset DueAt);

/// <summary>
/// The schedules the node keeps (#1858): <c>schedule node 1h &lt;text&gt;</c> adds a job, <c>schedules node</c> lists those that stand,
/// <c>schedule-stop node &lt;id&gt;</c> stops one. A job's next run counts from its own start, so a restart neither drifts it nor fires once
/// per missed interval. A due run whose <see cref="Fingerprint"/> is what the last said run had is skipped; otherwise it is a pending
/// <see cref="StandingRun"/> that the watchtower says (<see cref="Said"/> once the say went through).
/// </summary>
public sealed partial class StandingJobs
{
    public static readonly TimeSpan Shortest = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan Longest = TimeSpan.FromDays(7);

    public const string SkippedOutcome = "skipped: nothing changed";
    public const string SaidOutcome = "said";

    /// <summary>The run's turn ended in an error.</summary>
    public const string FailedOutcome = "failed";

    /// <summary>Somebody stopped the run's turn before its reply was done.</summary>
    public const string StoppedOutcome = "stopped";

    /// <summary>The run's turn ended with no words at all, the marker included.</summary>
    public const string NoReplyOutcome = "no reply";

    /// <summary>The run's turn ended with words for the person.</summary>
    public const string ReportedOutcome = "reported";

    /// <summary>The run's turn ended with only <see cref="QuietMarker"/>: nothing needed the person.</summary>
    public const string NothingNewOutcome = "nothing new";

    /// <summary>
    /// What the watchtower replies, and only that, when a standing run finds nothing that needs the person. Not a <c>NODE-WORD</c> answer
    /// (BrainClient reads only those), so it is kept out of the chat by the transcript reader itself, not as a brain exchange.
    /// </summary>
    public const string QuietMarker = "<nothing-new/>";

    /// <summary>The rule every run's message ends with, and the brief's Standing jobs part repeats.</summary>
    public static readonly string QuietRule = $"If nothing needs the person, reply with exactly {QuietMarker} and nothing else.";

    /// <summary>
    /// Whether the words of a turn are only the quiet marker: the run found nothing that needs the person. Words beside the marker are a
    /// report, the same rule the chat shows them by (<see cref="WithoutMarker"/>).
    /// </summary>
    public static bool IsQuiet(string words) => words.Contains(QuietMarker, StringComparison.Ordinal) && WithoutMarker(words).Length == 0;

    /// <summary>What a run came to, from the timing of the turn that answered it.</summary>
    public static string OutcomeOf(TurnTiming? turn) => turn switch
    {
        null => NoReplyOutcome,
        { StoppedBy: not null } => StoppedOutcome,
        { IsError: true } => FailedOutcome,
        { Quiet: true } => NothingNewOutcome,
        { FirstWord: null } => NoReplyOutcome,
        _ => ReportedOutcome,
    };

    /// <summary>The words without the quiet marker (trimmed when it was there): empty for a quiet reply.</summary>
    public static string WithoutMarker(string words) =>
        words.Contains(QuietMarker, StringComparison.Ordinal) ? words.Replace(QuietMarker, "", StringComparison.Ordinal).Trim() : words;

    /// <summary>
    /// <see cref="WithoutMarker"/> for a reply still being written: its words come in pieces, so an end that may yet become the marker
    /// (<c>&lt;nothing</c>) is held back too, until the next piece says what it is.
    /// </summary>
    public static string PartialWithoutMarker(string words)
    {
        words = WithoutMarker(words);
        for (var length = Math.Min(QuietMarker.Length - 1, words.Length); length > 0; length--)
        {
            if (words.AsSpan().EndsWith(QuietMarker.AsSpan(0, length), StringComparison.Ordinal))
            {
                return words[..^length].TrimEnd();
            }
        }
        return words;
    }

    /// <summary>The message a run is said as: its job and interval, the job's text, then the quiet rule.</summary>
    public static string RunMessage(string jobId, TimeSpan every, string text) =>
        $"[standing job {jobId}, every {NodeSettings.DurationText(every)}] {text}\n{QuietRule}";

    /// <summary>The job a run's message (as the transcript reads it, the node's prefix cut off) is of, else null.</summary>
    public static string? JobOf(string message)
    {
        const string Head = "[standing job ";
        if (!message.StartsWith(Head, StringComparison.Ordinal))
        {
            return null;
        }
        var end = message.IndexOf(',', Head.Length);
        return end > Head.Length && message[Head.Length..end] is { Length: > 0 } id && id.All(char.IsAsciiLetterOrDigit) ? id : null;
    }

    private readonly string _file;
    private readonly TimeProvider _time;
    private readonly Lock _lock = new();
    private readonly List<StandingJob> _jobs = [];
    private readonly Action<string>? _log;

    // The highest id number the file was seen to name, jobs that could not be read included, so no id is given twice.
    private int _highestId;

    // Why the file could not be read; it is then never written over, and is tried again at the next use. Null once it was read.
    private string? _unread;
    private string? _logged;

    public StandingJobs(string file, TimeProvider time, Action<string>? log = null)
    {
        _file = file;
        _time = time;
        _log = log;
        Load();
    }

    public static string FileIn(string dataFolder) => Path.Combine(dataFolder, "standing-jobs.json");

    /// <summary>What the person would care about now; a test passes its own. The node wires <see cref="FingerprintOf"/>.</summary>
    public Func<string> Fingerprint { get; set; } = () => "";

    /// <summary>Whether a watchtower runs here at all (<c>--no-watchtower</c> keeps none): with none a job would say nothing, so none is taken.</summary>
    public Func<bool> Enabled { get; set; } = () => true;

    /// <summary>The jobs that stand, oldest first.</summary>
    public IReadOnlyList<StandingJob> Standing()
    {
        lock (_lock)
        {
            return [.. _jobs.Where(j => j.StoppedAt is null)];
        }
    }

    /// <summary>The runs due and not yet said, oldest first.</summary>
    public IReadOnlyList<StandingRun> Pending
    {
        get
        {
            lock (_lock)
            {
                return [.. _jobs.Where(j => j.StoppedAt is null).Select(RunOf).OfType<StandingRun>().OrderBy(r => r.DueAt)];
            }
        }
    }

    // A job's waiting run, read from the job itself, so what waits and what the file keeps are one thing.
    private static StandingRun? RunOf(StandingJob job) =>
        job.DueAt is { } due ? new StandingRun($"standing:{job.Id}:{due.UtcTicks}", job.Id, job.Text, job.DueFingerprint ?? "", due) : null;

    /// <summary>One line per job that stands: id, every, next run, text.</summary>
    public string Lines()
    {
        lock (_lock)
        {
            return string.Join('\n', _jobs.Where(j => j.StoppedAt is null).Select(j =>
                $"{j.Id}  every {NodeSettings.DurationText(j.Every)}  next {j.NextAt.ToUniversalTime():yyyy-MM-dd HH:mm}Z  {j.Text}"
                + (j.LastOutcome is { } outcome ? $"  (last: {outcome})" : "")));
        }
    }

    /// <summary>Adds a job; its id, or why not.</summary>
    /// <param name="machine">The key of the machine it is set from, when that is another one (<see cref="StandingJob.Machine"/>).</param>
    public (string? Id, string? Error) Add(string every, string text, string who, string? machine = null)
    {
        if (!Enabled())
        {
            return (null, "schedule: this node runs with --no-watchtower, so nothing would say a job's text");
        }
        if (NodeSettings.ParseDuration(every, days: true) is not { } span || span < Shortest || span > Longest)
        {
            return (null, "schedule takes how often, 10 minutes to 7 days, as 30m, 1h or 1d (a bare number is minutes), then the text to say");
        }
        if (string.IsNullOrWhiteSpace(text))
        {
            return (null, "schedule needs the text to say to the watchtower");
        }
        lock (_lock)
        {
            if (StillUnread() is { } unread)
            {
                return (null, $"schedule: {unread}");
            }
            var now = _time.GetUtcNow();
            // Ids are never reused, stopped jobs included: the file keeps them.
            var id = $"sj{_highestId + 1}";
            _jobs.Add(new StandingJob { Id = id, Every = span, Text = text.Trim(), Who = who, Machine = machine, At = now, NextAt = now + span });
            if (Save() is { } error)
            {
                // A job a restart would lose is not taken.
                _jobs.RemoveAt(_jobs.Count - 1);
                return (null, $"schedule: the job could not be kept, so it was not added: {error}");
            }
            _highestId++;
            return (id, null);
        }
    }

    /// <summary>Stops a job: its id, or why not. Its pending run goes with it.</summary>
    public (string? Id, string? Error) Stop(string id)
    {
        lock (_lock)
        {
            if (StillUnread() is { } unread)
            {
                return (null, $"schedule-stop: {unread}");
            }
            var at = _jobs.FindIndex(j => j.StoppedAt is null && string.Equals(j.Id, id.Trim(), StringComparison.OrdinalIgnoreCase));
            if (at < 0)
            {
                return (null, id.Trim().Length == 0 ? "schedule-stop needs the job's id (pilot schedules lists them)" : $"No standing job {id.Trim()} stands (pilot schedules lists them)");
            }
            var job = _jobs[at];
            _jobs[at] = job with { StoppedAt = _time.GetUtcNow(), DueAt = null, DueFingerprint = null };
            if (Save() is { } error)
            {
                // A restart would bring it back, so it is not said to have stopped.
                _jobs[at] = job;
                return (null, $"schedule-stop: the stop could not be kept, so {job.Id} still stands: {error}");
            }
            return (job.Id, null);
        }
    }

    /// <summary>Stops every job that was set from the machine with the key <paramref name="machine"/>; their ids.</summary>
    public IReadOnlyList<string> StopFrom(string machine)
    {
        lock (_lock)
        {
            return [.. Standing().Where(j => j.Machine == machine).Select(j => j.Id).ToArray().Where(id => Stop(id).Error is null)];
        }
    }

    /// <summary>
    /// Looks at each job due now. One whose run came to nothing new is skipped; else it becomes a pending run, unless the job's last run is
    /// still unsaid, which then waits (and keeps the newest fingerprint). Its next run moves on past now either way: runs missed while the
    /// node was down are one run, not one each.
    /// </summary>
    public void Look()
    {
        lock (_lock)
        {
            if (StillUnread() is not null)
            {
                return;
            }
            var now = _time.GetUtcNow();
            string? fingerprint = null;
            var changed = false;
            for (var i = 0; i < _jobs.Count; i++)
            {
                var job = _jobs[i];
                if (job.StoppedAt is not null || job.NextAt > now)
                {
                    continue;
                }
                var due = job.NextAt;
                var missed = (long)Math.Floor((now - job.At) / job.Every) + 1;
                job = job with { NextAt = job.At + job.Every * missed };
                fingerprint ??= Fingerprint();
                if (job.DueAt is not null)
                {
                    job = job with { DueFingerprint = fingerprint };
                }
                else if (fingerprint == job.LastFingerprint)
                {
                    job = job with { LastOutcome = SkippedOutcome };
                }
                else
                {
                    job = job with { DueAt = due, DueFingerprint = fingerprint };
                }
                _jobs[i] = job;
                changed = true;
            }
            if (changed)
            {
                Save();
            }
        }
    }

    /// <summary>How long until the next job is due (zero or more); null with no job standing.</summary>
    public TimeSpan? UntilNext()
    {
        lock (_lock)
        {
            var next = _jobs.Where(j => j.StoppedAt is null).Select(j => (DateTimeOffset?)j.NextAt).DefaultIfEmpty().Min();
            return next is { } at ? TimeSpan.FromTicks(Math.Max(0, (at - _time.GetUtcNow()).Ticks)) : null;
        }
    }

    /// <summary>The runs said to the watchtower: each job's last said time and fingerprint are kept, and they are not pending any more.</summary>
    public void Said(IEnumerable<StandingRun> runs)
    {
        lock (_lock)
        {
            var now = _time.GetUtcNow();
            foreach (var run in runs)
            {
                if (_jobs.FindIndex(j => RunOf(j)?.Key == run.Key) is var at and >= 0)
                {
                    _jobs[at] = _jobs[at] with { LastAt = now, LastFingerprint = run.Fingerprint, LastOutcome = SaidOutcome, DueAt = null, DueFingerprint = null };
                }
            }
            Save();
        }
    }

    /// <summary>
    /// The turn that answered the run of <paramref name="jobId"/> ended: the job records what it came to (<see cref="OutcomeOf"/>). A job
    /// stopped meanwhile is left as it is.
    /// </summary>
    public void Ended(string jobId, string outcome)
    {
        lock (_lock)
        {
            if (_jobs.FindIndex(j => j.Id == jobId && j.StoppedAt is null) is var at and >= 0)
            {
                _jobs[at] = _jobs[at] with { LastOutcome = outcome };
                Save();
            }
        }
    }

    /// <summary>
    /// What the person would care about, as one hash: the flights not landed with their state, hold and PR as the node holds it, their legs'
    /// states and the open cards outside Handled. Never a session row, an age, a token count or a Handled line, which move by themselves.
    /// </summary>
    public static string FingerprintOf(NodeState state)
    {
        var lines = new List<string>();
        var prs = state.PullRequests()?.PullRequests ?? [];
        var flights = state.Flights().Where(f => f.State != FlightState.Landed).OrderBy(f => f.Code, StringComparer.Ordinal).ToList();
        foreach (var flight in flights)
        {
            var pr = flight.PullRequest is { } number ? string.Join(',', prs.Where(p => p.Number == number).Select(p => p.Kind).Order()) : "";
            lines.Add($"flight|{flight.Code}|{flight.State}|{flight.OnHold?.Reason}|{flight.PullRequest}|{flight.MergeQueue}|{pr}");
        }
        var codes = flights.Select(f => f.Code).ToHashSet(StringComparer.Ordinal);
        foreach (var leg in state.Legs().Where(l => codes.Contains(l.Flight)).OrderBy(l => l.Flight, StringComparer.Ordinal).ThenBy(l => l.Name, StringComparer.Ordinal))
        {
            lines.Add($"leg|{leg.Flight}|{leg.Name}|{leg.State}");
        }
        foreach (var card in state.Cards(openOnly: true).Where(c => c.Bin != CardBin.Handled).OrderBy(c => c.Id, StringComparer.Ordinal))
        {
            lines.Add($"card|{card.Id}|{card.Kind}");
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', lines))));
    }

    // A file that could not be read is tried again before anything is changed: null once it was, else why the jobs cannot be changed now.
    private string? StillUnread()
    {
        if (_unread is not null)
        {
            Load();
        }
        return _unread;
    }

    // The same trouble is logged once, not at every look.
    private void LogOnce(string line)
    {
        if (_logged != line)
        {
            _logged = line;
            _log?.Invoke($"standing jobs: {line}");
        }
    }

    private void Load()
    {
        _unread = null;
        try
        {
            if (!File.Exists(_file))
            {
                return;
            }
            var text = File.ReadAllText(_file);
            foreach (Match match in IdsInFile().Matches(text))
            {
                _highestId = int.TryParse(match.Groups[1].ValueSpan, out var n) ? Math.Max(_highestId, n) : _highestId;
            }
            var (jobs, problem) = Read(text);
            if (problem is not null)
            {
                // What cannot be read would be lost at the next write: a copy of the file is kept beside it first.
                var copy = $"{_file}.unreadable-{_time.GetUtcNow():yyyyMMddHHmmss}";
                File.Copy(_file, copy, overwrite: true);
                LogOnce($"standing-jobs.json could not be read whole ({problem}): {jobs.Count} jobs were read, and the file is kept as {Path.GetFileName(copy)}");
            }
            _jobs.AddRange(jobs);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Left alone and tried again at the next use: writing now would wipe the jobs it holds.
            _unread = $"standing-jobs.json could not be read, so no job can be changed until it can: {ex.Message}";
            LogOnce(_unread);
        }
    }

    [GeneratedRegex("\"id\"\\s*:\\s*\"sj(\\d{1,9})\"")]
    private static partial Regex IdsInFile();

    // The jobs of the file's text, and what of it could not be read (null: nothing).
    private static (List<StandingJob> Jobs, string? Problem) Read(string text)
    {
        var read = new List<StandingJob>();
        try
        {
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("jobs", out var jobs) || jobs.ValueKind != JsonValueKind.Array)
            {
                return (read, "it holds no list of jobs");
            }
            var skipped = 0;
            foreach (var j in jobs.EnumerateArray())
            {
                string? Str(string name) => j.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                DateTimeOffset? At(string name) => j.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.TryGetDateTimeOffset(out var at) ? at : null;
                if (j.ValueKind != JsonValueKind.Object || Str("id") is not { Length: > 0 } id || At("at") is not { } start
                    || !j.TryGetProperty("everySeconds", out var seconds) || seconds.ValueKind != JsonValueKind.Number || !seconds.TryGetInt64(out var every)
                    || every <= 0 || every > (long)Longest.TotalSeconds)
                {
                    skipped++;
                    continue;
                }
                var span = TimeSpan.FromSeconds(every);
                read.Add(new StandingJob
                {
                    Id = id, Every = span, Text = Str("text") ?? "", Who = Str("who"), At = start, NextAt = At("nextAt") ?? start + span,
                    LastAt = At("lastAt"), LastFingerprint = Str("lastFingerprint"), LastOutcome = Str("lastOutcome"), StoppedAt = At("stoppedAt"),
                    DueAt = At("dueAt"), DueFingerprint = Str("dueFingerprint"),
                });
            }
            return (read, skipped > 0 ? $"{skipped} of its jobs are not whole" : null);
        }
        catch (JsonException ex)
        {
            return (read, ex.Message);
        }
    }

    // Written whole to a temp file and moved over, so a crash leaves the old file or the new, never half.
    // Null when it went through, else why not (which is in the node's log too).
    private string? Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_file)) ?? ".");
            var temp = _file + ".tmp";
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var json = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
            {
                json.WriteStartObject();
                json.WriteStartArray("jobs");
                foreach (var job in _jobs)
                {
                    json.WriteStartObject();
                    json.WriteString("id", job.Id);
                    json.WriteNumber("everySeconds", (long)job.Every.TotalSeconds);
                    json.WriteString("text", job.Text);
                    json.WriteString("who", job.Who);
                    json.WriteString("at", job.At);
                    json.WriteString("nextAt", job.NextAt);
                    if (job.LastAt is { } lastAt) { json.WriteString("lastAt", lastAt); }
                    if (job.LastFingerprint is { } fingerprint) { json.WriteString("lastFingerprint", fingerprint); }
                    if (job.LastOutcome is { } outcome) { json.WriteString("lastOutcome", outcome); }
                    if (job.DueAt is { } dueAt) { json.WriteString("dueAt", dueAt); }
                    if (job.DueFingerprint is { } dueFingerprint) { json.WriteString("dueFingerprint", dueFingerprint); }
                    if (job.StoppedAt is { } stoppedAt) { json.WriteString("stoppedAt", stoppedAt); }
                    json.WriteEndObject();
                }
                json.WriteEndArray();
                json.WriteEndObject();
            }
            AtomicFile.Replace(temp, _file);
            _logged = null;
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogOnce($"standing-jobs.json could not be written: {ex.Message}");
            return ex.Message;
        }
    }
}

/// <summary>Looks at the standing jobs when the next is due (never later than a minute, so a new job is seen): a wait on the clock, never a spin.</summary>
public sealed class StandingJobsTimer(StandingJobs jobs, TimeProvider time) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        while (!stopping.IsCancellationRequested)
        {
            try
            {
                jobs.Look();
                var wait = jobs.UntilNext() is { } until && until < TimeSpan.FromMinutes(1) ? until : TimeSpan.FromMinutes(1);
                // At least a second, so a run due this very moment is not looked at in a tight loop.
                await Task.Delay(wait < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : wait, time, stopping);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                return;
            }
        }
    }
}
