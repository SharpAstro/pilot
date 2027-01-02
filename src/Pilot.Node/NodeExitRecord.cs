using System.Globalization;
using System.Text.Json;
using Pilot.Contracts;

namespace Pilot.Node;

/// <summary>
/// What a node run leaves in <c>node-run.json</c> in the data folder (#1377): written at start (pid, start time, version, parent,
/// how it was started, whether it sat in a kill-on-close job) and given an exit reason by every planned way out. A record found at the
/// next start with no reason means the last node vanished (TerminateProcess, a tree kill, a closed console job) with nothing said.
/// Every member is nullable: an older or newer node's file reads with the members it lacks as null.
/// </summary>
internal sealed record NodeRunRecord(int? Pid, DateTimeOffset? StartedAt, string? Version, string? Parent, string? StartedHow, string? Job,
    DateTimeOffset? EndedAt, string? ExitReason);

/// <summary>
/// What the machine knows of a restart (#1765), asked once at a start whose previous node ended unclean. Every member is nullable: the real seam
/// knows <see cref="BootedAt"/> (the clock minus TickCount64, the fallback); the Windows event log comes first and adds when and by whom it shut down.
/// </summary>
internal sealed record MachineRestart(DateTimeOffset? BootedAt, DateTimeOffset? ShutdownAt = null, string? By = null, string? Kind = null,
    IReadOnlyList<MachineRestart>? Restarts = null)
{
    public const string UserKind = "user";
    public const string PowerButtonKind = "power button";
    public const string WindowsUpdateKind = "Windows Update";
    public const string UnknownKind = "unknown";

    /// <summary>A restart a person made (the signed-in user, the power button) is no news for them; any other is.</summary>
    public bool ByThePerson => Kind is UserKind or PowerButtonKind;
}

/// <summary>What <see cref="NodeExitRecord.Begin"/> found: the previous node left no exit reason, or a ringing signal.</summary>
internal sealed record UncleanEnd(NodeRunRecord Previous, string? LastLine, DateTimeOffset DownSince, int Minutes, int? WatchdogSeconds = null,
    MachineRestart? Restart = null, DateTimeOffset? NodeStart = null)
{
    /// <summary>A node wait past this after the boot means nobody was signed in: the node starts only at logon.</summary>
    public static readonly TimeSpan LogonWait = TimeSpan.FromMinutes(15);

    /// <summary>The gap a person cares about: the watchdog's own measure from the death to the restart when it restarted the node, else the time since the last log line.</summary>
    public string Gap => WatchdogSeconds is { } s ? Span(TimeSpan.FromSeconds(s)) : $"{Minutes} min";

    public string Title => Restart is { BootedAt: { } boot } ? $"The machine restarted at {boot.ToLocalTime():HH:mm}; the node was back {Span(NodeWait)} after the boot" : $"The node was down {Gap}";

    /// <summary>Set when the machine booted after the previous node's last line: the end is the restart, not an outside kill.</summary>
    public bool IsMachineRestart => Restart is { BootedAt: not null };

    /// <summary>The machine's time down: shutdown to boot when the shutdown is known, else at most from the last log line to the boot.</summary>
    public TimeSpan MachineDown => Restart is { BootedAt: { } boot } ? Max0(boot - (Restart.ShutdownAt ?? DownSince)) : TimeSpan.Zero;

    /// <summary>The node's wait: the boot to this start.</summary>
    public TimeSpan NodeWait => Restart is { BootedAt: { } boot } && NodeStart is { } start ? Max0(start - boot) : TimeSpan.Zero;

    public bool LogonOnly => IsMachineRestart && NodeWait > LogonWait;

    /// <summary>A restart by the signed-in user or the power button that the node was quick to follow is a Handled line; the rest is for the person.</summary>
    public bool Handled => Restart is { BootedAt: not null } restart && restart.ByThePerson && !LogonOnly;

    /// <summary>The previous record's reason when it is a console close or a logoff, which says why and still rings; null for no reason or a plain one.</summary>
    public string? Signalled => Previous.ExitReason is { } r && NodeExitRecord.RingsOnNextStart(r) ? r : null;

    internal static TimeSpan Max0(TimeSpan t) => t < TimeSpan.Zero ? TimeSpan.Zero : t;

    internal static string Span(TimeSpan t) => t.TotalSeconds < 120 ? $"{(int)Math.Round(t.TotalSeconds)} s" : $"{(int)Math.Round(t.TotalMinutes)} min";

    private string Previously =>
        $"the previous node (pid {Previous.Pid?.ToString(CultureInfo.InvariantCulture) ?? "?"}, version {Previous.Version ?? "?"}, started at {Previous.StartedAt?.ToString("O", CultureInfo.InvariantCulture) ?? "?"})";

    private string LastLineSaid =>
        $"its last log line at {DownSince.ToString("O", CultureInfo.InvariantCulture)} ({Minutes} min before this start) was {(LastLine is { Length: > 0 } ? $"\"{LastLine}\"" : "none")}";

    public string Said => Restart is { BootedAt: { } booted } restart
        ? $"{Previously} ended with the machine's restart (booted at {booted.ToString("O", CultureInfo.InvariantCulture)}{(restart.By is { } by ? $", restarted by {by}" : "")}); {LastLineSaid}; " +
          $"the machine was down {(restart.ShutdownAt is null ? "at most " : "")}{Span(MachineDown)}, the node waited {Span(NodeWait)} after the boot"
        : $"{Previously} " + (Signalled is { } why ? $"was ended by {why}" : "ended with nothing said") + $"; {LastLineSaid}; down {Gap}";
}

/// <summary>What the process knows about itself at start, so a test can say it without a real process.</summary>
internal sealed record NodeRunFacts(int Pid, DateTimeOffset StartedAt, string Version, string? Parent, string? StartedHow, string? Job)
{
    public NodeRunRecord ToRecord() => new(Pid, StartedAt, Version, Parent, StartedHow, Job, null, null);
}

/// <summary>The run record: begin, end with a reason, and the check for a last run that never said it ended.</summary>
internal sealed class NodeExitRecord(string dataFolder, TimeProvider time)
{
    public const string FileName = "node-run.json";

    /// <summary>
    /// A reason that is no person's stop: the console window closing (SIGHUP, CTRL_CLOSE) or a logoff or shutdown. Only CTRL_C is a person's stop; the others still
    /// ring the "down" card at the next start, since a closed console is the open lead for the SE1 exits.
    /// </summary>
    internal static bool RingsOnNextStart(string reason) =>
        IsSessionEnd(reason)
        || reason.StartsWith("signal ", StringComparison.Ordinal)
        && (reason.Contains("CTRL_CLOSE", StringComparison.Ordinal) || reason.Contains("CTRL_LOGOFF", StringComparison.Ordinal) || reason.Contains("SIGHUP", StringComparison.Ordinal));

    /// <summary>A Windows shutdown, restart or logoff heard through the hidden window (<see cref="SessionEndWatcher"/>); its <c>EndedAt</c> is when Windows said so.</summary>
    internal static bool IsSessionEnd(string reason) => reason.StartsWith(SessionEndWatcher.ReasonPrefix, StringComparison.Ordinal);

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, NodeExitRecord> ByFolder = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The one record of the node whose data folder this is, on the system clock; a test builds its own with a fake one.</summary>
    public static NodeExitRecord For(string dataFolder) => ByFolder.GetOrAdd(dataFolder, f =>
    {
        var notes = new System.Collections.Concurrent.ConcurrentQueue<string>();
        return new NodeExitRecord(f, TimeProvider.System) { Machine = after => MachineBoot.Read(after, TimeProvider.System, notes.Enqueue), MachineNotes = notes };
    });

    /// <summary>What the real machine seam wants said in node.log (why the event log read fell back); said once by <see cref="RaiseCards"/>.</summary>
    internal System.Collections.Concurrent.ConcurrentQueue<string>? MachineNotes { get; init; }

    /// <summary>
    /// What the machine knows of a restart after the given time (the previous node's last log line); asked once, only when the previous end is unclean.
    /// A record built with <c>new</c> answers null, so a test that sets no seam sees no machine restart.
    /// </summary>
    public Func<DateTimeOffset, MachineRestart?> Machine { get; init; } = _ => null;

    private readonly object _gate = new();
    private NodeRunRecord? _own;
    private string? _watchdogSaid;

    public NodeRunRecord? Own => _own;

    /// <summary>
    /// Raises what the start found: one card when the last node ended with nothing said (naming the gap and its last log line), and one when this node
    /// sits in a kill-on-close job, since that job's owner ending takes it down. Each is said in the log too; a clean previous end raises nothing.
    /// </summary>
    public void RaiseCards(NodeState? state, Action<string> say)
    {
        while (MachineNotes is not null && MachineNotes.TryDequeue(out var note))
        {
            say($"pilot-node: {note}");
        }
        if (Unclean is { } end)
        {
            say($"pilot-node: {end.Said}");
            if (end.IsMachineRestart)
            {
                var title = end.Title;
                state?.RaiseCard(end.Handled ? CardBin.Handled : CardBin.ForYou, NodeLifecycleLog.MachineRestartKind, Verbs.NodeTarget, title,
                    MachineRestartDetail(end),
                    end.Handled ? null : [new CardChoice { Label = "I have seen it", Verb = Verbs.Dismiss, Target = "" }],
                    cause: $"machine-restart:{end.Previous.Pid}:{end.Previous.StartedAt:O}");
            }
            else
            {
                // What the exit code the watchdog saw says, where it says something (#2299).
                var code = NodeWatchdog.Decode(_watchdogSaid)?.PreviousExit;
                var why = NodeWatchdog.SaidOfExit(code) is { } meaning
                    ? $" The watchdog saw it end with exit code {code} ({meaning}); node-start.log names what ended with it."
                    : end.Signalled is null
                        ? " Nothing in the log or the run record says why: it was ended from outside (TerminateProcess, a process-tree kill) or its console or job closed."
                        : "";
                state?.RaiseCard(CardBin.ForYou, NodeLifecycleLog.DownKind, Verbs.NodeTarget, end.Title,
                    $"{char.ToUpperInvariant(end.Said[0])}{end.Said[1..]}." + why,
                    [new CardChoice { Label = "I have seen it", Verb = Verbs.Dismiss, Target = "" }],
                    cause: $"node-down:{end.Previous.Pid}:{end.Previous.StartedAt:O}");
            }
        }
        if (NodeWatchdog.Decode(_watchdogSaid) is { FastDeaths: >= NodeWatchdog.FastDeathLimit } loop)
        {
            say($"pilot-node: restarted by the watchdog after {loop.SecondsDown} s; {loop.FastDeaths} nodes died within {(int)NodeWatchdog.FastWindow.TotalMinutes} min");
            state?.RaiseCard(CardBin.ForYou, NodeLifecycleLog.RestartLoopKind, Verbs.NodeTarget, "The node keeps dying and the watchdog keeps restarting it",
                $"{loop.FastDeaths} nodes died within {(int)NodeWatchdog.FastWindow.TotalMinutes} min (the last one's exit code: {loop.PreviousExit?.ToString(CultureInfo.InvariantCulture) ?? "unknown"}), so the watchdog waited {(int)NodeWatchdog.Backoff.TotalMinutes} min before this start. Look at the node's log and the crash dumps for what ends it.",
                [new CardChoice { Label = "I have seen it", Verb = Verbs.Dismiss, Target = "" }],
                cause: $"node-restart-loop:{_own?.Pid}:{_own?.StartedAt:O}");
        }
        if (_own is { Job: { } job } && job == NodeEnds.KillOnCloseText)
        {
            say($"pilot-node: this node runs {job}; parent {_own.Parent ?? "unknown"}");
            state?.RaiseCard(CardBin.ForYou, NodeLifecycleLog.JobKind, Verbs.NodeTarget, "The node runs inside a job that ends it when the job closes",
                $"Started by {_own.Parent ?? "an unknown parent"} ({_own.StartedHow}), the node is {job}. When whatever owns that job ends (a Claude Code session, a console), the node ends with it. Start it from the GUI's autostart or a task instead.",
                [new CardChoice { Label = "I have seen it", Verb = Verbs.Dismiss, Target = "" }],
                cause: $"node-in-job:{_own.Pid}:{_own.StartedAt:O}");
        }
    }

    private static string MachineRestartDetail(UncleanEnd end)
    {
        var text = $"{char.ToUpperInvariant(end.Said[0])}{end.Said[1..]}.";
        if (end.LogonOnly)
        {
            text += $" The node waited {UncleanEnd.Span(end.NodeWait)} after the boot because it starts only at logon (the HKCU Run entry), so after an unattended restart it waits for someone to sign in. " +
                "Options: Windows' \"Use my sign-in info to automatically finish setting up after an update\" (Settings, Accounts, Sign-in options), or a scheduled task that starts the node at boot.";
        }
        return text;
    }

    /// <summary>What the watchdog told this node about how it was started (<see cref="NodeWatchdog.Variable"/>); a test replaces it.</summary>
    public Func<string?> WatchdogValue { get; init; } = () => Environment.GetEnvironmentVariable(NodeWatchdog.Variable);

    public string Path { get; } = System.IO.Path.Combine(dataFolder, FileName);

    /// <summary>The finding of the last <see cref="Begin"/>, kept for the node's start to raise its card from; null when the last node ended cleanly.</summary>
    public UncleanEnd? Unclean { get; private set; }

    public bool Begun => _own is not null;

    /// <summary>The record on disk; null when there is none or it cannot be read.</summary>
    public NodeRunRecord? Read()
    {
        try
        {
            return File.Exists(Path) ? Parse(File.ReadAllText(Path)) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Takes the previous record before it is replaced: with no exit reason it is an <see cref="UncleanEnd"/>, whose last line is the last one in
    /// <paramref name="logPath"/> stamped before this node started. Then writes this run's record.
    /// </summary>
    public UncleanEnd? Begin(NodeRunFacts facts, string? logPath)
    {
        lock (_gate)
        {
            try { Directory.CreateDirectory(dataFolder); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            var previous = Read();
            Unclean = null;
            // Read once and cleared, so a successor this node starts (a restart, an update) does not inherit the watchdog's word about how this one began.
            _watchdogSaid = WatchdogValue();
            if (previous is { ExitReason: null, EndedAt: null } || previous is { ExitReason: { } reason } && RingsOnNextStart(reason))
            {
                var (line, at) = LastLineBefore(logPath, facts.StartedAt);
                // A session end carries the time Windows said it, which is the machine's shutdown: better than the last log line, and the node's own line of it is no later.
                var since = previous.ExitReason is { } said && IsSessionEnd(said) && previous.EndedAt is { } endedAt ? endedAt : at ?? previous.StartedAt ?? facts.StartedAt;
                var minutes = (int)Math.Max(0, Math.Round((time.GetUtcNow() - since).TotalMinutes));
                var watchdogSeconds = NodeWatchdog.Decode(_watchdogSaid)?.SecondsDown;
                // A watchdog restart is no machine restart (the watchdog outlived the node), so its own gap stays. Otherwise a boot after the last line
                // (and not after this start, a skewed clock) names the end as the restart.
                // Windows logs User32 1074 when the shutdown starts, before it sends WM_ENDSESSION, so a read from EndedAt would drop the 1074 and lose
                // who restarted the machine. Nor is the last log line safe after a session end: the watcher logs its own line at WM_ENDSESSION, and the
                // node may log more between the 1074 and its death. So a session end is asked from SessionEndLookback before EndedAt (never before the
                // node started, so an earlier restart cannot be in the window); any other end from its last log line.
                var asked = previous.ExitReason is { } ended && IsSessionEnd(ended) && previous.EndedAt is { } sessionEnd
                    ? Later(sessionEnd - SessionEndLookback, previous.StartedAt)
                    : at ?? previous.StartedAt ?? facts.StartedAt;
                if (asked > since) { asked = since; }
                var restart = watchdogSeconds is null && Machine(asked) is { BootedAt: { } boot } found && boot > since && boot <= facts.StartedAt ? found : null;
                Unclean = new UncleanEnd(previous, line, since, minutes, watchdogSeconds, restart, facts.StartedAt);
            }
            _own = facts.ToRecord();
            Environment.SetEnvironmentVariable(NodeWatchdog.Variable, null);
            Write(_own);
            return Unclean;
        }
    }

    /// <summary>Gives this run its exit reason; the first one stays (a signal that began the stop is not overwritten by the plain stop line).</summary>
    public void Planned(string reason)
    {
        lock (_gate)
        {
            // Only a record that was begun is ended; Planned never creates the data folder (only Begin does).
            if (_own is null || _own.ExitReason is not null)
            {
                return;
            }
            _own = _own with { ExitReason = reason, EndedAt = time.GetUtcNow() };
            Write(_own);
        }
    }

    /// <summary>
    /// How far before a session end's <c>EndedAt</c> the event log is asked from: Windows logs User32 1074 when a shutdown starts and sends
    /// WM_ENDSESSION once the apps it asked first have answered, which is seconds, at most a few minutes, later.
    /// </summary>
    internal static readonly TimeSpan SessionEndLookback = TimeSpan.FromMinutes(10);

    private static DateTimeOffset Later(DateTimeOffset a, DateTimeOffset? b) => b is { } other && other > a ? other : a;

    /// <summary>The last non-empty line of the log stamped before <paramref name="before"/>, and its time; (null, null) when none can be read.</summary>
    internal static (string? Line, DateTimeOffset? At) LastLineBefore(string? logPath, DateTimeOffset before)
    {
        if (logPath is null || !File.Exists(logPath))
        {
            return (null, null);
        }
        try
        {
            var cutoff = before.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);
            string? best = null;
            foreach (var line in File.ReadLines(logPath))
            {
                if (line.Length > 23 && string.CompareOrdinal(line, 0, cutoff, 0, 23) <= 0)
                {
                    best = line;
                }
            }
            if (best is null)
            {
                return (null, null);
            }
            DateTimeOffset? at = DateTime.TryParseExact(best[..23], "yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var parsed)
                ? new DateTimeOffset(parsed) : null;
            return (best[24..].Trim(), at);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return (null, null);
        }
    }

    private void Write(NodeRunRecord record)
    {
        try
        {
            using var stream = new MemoryStream();
            using (var json = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
            {
                json.WriteStartObject();
                if (record.Pid is { } pid) { json.WriteNumber("pid", pid); }
                if (record.StartedAt is { } started) { json.WriteString("startedAt", started); }
                if (record.Version is { } version) { json.WriteString("version", version); }
                if (record.Parent is { } parent) { json.WriteString("parent", parent); }
                if (record.StartedHow is { } how) { json.WriteString("startedHow", how); }
                if (record.Job is { } job) { json.WriteString("job", job); }
                if (record.EndedAt is { } ended) { json.WriteString("endedAt", ended); }
                if (record.ExitReason is { } reason) { json.WriteString("exitReason", reason); }
                json.WriteEndObject();
            }
            var temp = Path + ".tmp";
            File.WriteAllBytes(temp, stream.ToArray());
            AtomicFile.Replace(temp, Path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The record is evidence; a folder that cannot take it is no reason to stop the node.
        }
    }

    private static NodeRunRecord Parse(string text)
    {
        using var doc = JsonDocument.Parse(text);
        var root = doc.RootElement;
        string? Str(string name) => root.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
        DateTimeOffset? At(string name) => root.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String && p.TryGetDateTimeOffset(out var v) ? v : null;
        int? pid = root.TryGetProperty("pid", out var pp) && pp.ValueKind == JsonValueKind.Number && pp.TryGetInt32(out var n) ? n : null;
        return new NodeRunRecord(pid, At("startedAt"), Str("version"), Str("parent"), Str("startedHow"), Str("job"), At("endedAt"), Str("exitReason"));
    }
}

/// <summary>
/// The real machine seam (#1765). On Windows it reads the System event log (<see cref="MachineRestarts"/>: who shut down, when, and the boot) within a
/// deadline; when that fails or times out it falls back to the clock minus <see cref="Environment.TickCount64"/> (Fast Startup's hybrid shutdown does not
/// reset TickCount64, so after one that boot reads too early) and says why. On Linux it is btime from /proc/stat; elsewhere, or on any error, null.
/// </summary>
internal static class MachineBoot
{
    public static MachineRestart? Read(DateTimeOffset after) => Read(after, TimeProvider.System, null);

    internal static MachineRestart? Read(DateTimeOffset after, TimeProvider time, Action<string>? note)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var tickBoot = time.GetUtcNow() - TimeSpan.FromMilliseconds(Environment.TickCount64);
                var xml = MachineRestarts.Query(after, out var why);
                if (xml is null)
                {
                    note?.Invoke($"machine restart: the System event log could not be read ({why}); the boot is taken from the tick count");
                    return new MachineRestart(tickBoot);
                }
                var parsed = MachineRestarts.Parse(xml, after, time.GetUtcNow());
                // A shutdown after the last line with no boot event still names a restart: its boot is the tick count's, when that is after the shutdown.
                return parsed switch
                {
                    null => new MachineRestart(tickBoot),
                    { BootedAt: null } p when p.ShutdownAt is { } down && tickBoot > down => p with { BootedAt = tickBoot },
                    _ => parsed,
                };
            }
            if (OperatingSystem.IsLinux() && File.Exists("/proc/stat"))
            {
                foreach (var line in File.ReadLines("/proc/stat"))
                {
                    if (line.StartsWith("btime ", StringComparison.Ordinal) && long.TryParse(line.AsSpan(6), CultureInfo.InvariantCulture, out var seconds))
                    {
                        return new MachineRestart(DateTimeOffset.FromUnixTimeSeconds(seconds));
                    }
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentOutOfRangeException)
        {
        }
        return null;
    }
}
