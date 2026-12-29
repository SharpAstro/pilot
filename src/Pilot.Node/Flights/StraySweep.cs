using System.Globalization;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// Looks, on a timer, for processes of the node's own tree that should not be there (pilot #909, part 2): a job's or a session's leftovers
/// (a test host that kept running, a shell that never ended), as <see cref="StrayFinder"/> decides them. Each stray gets one For you card
/// that names the process (pid, name, command line, age, CPU), its owner, why, and the exact command that ends it; a card a person
/// dismissed is not raised again for the same pid and start, and it closes once the process is gone or is no longer a stray. The strays are also put on the
/// machine row, which <c>pilot strays</c> and <c>pilot status</c> read.
/// </summary>
/// <remarks>
/// The node ends a stray itself only in three cases: a landed flight's session (pilot #1270), which the node started and which has ended, whose
/// process descends from it or works in the landed plane's folder, and whose start was read; a node session's own claude process, found by
/// its identity, that spins after its row has ended or while its session is idle (see <c>CanEnd</c>); and a known toolchain helper (pilot
/// #2142, <see cref="ToolchainHelpers"/>) that an ended owner the node launched left behind, with no card for it or its own conhost. A shared
/// helper is held, with no card and no row, while a build is seen alive (<see cref="CompilerServer.BuildAlive"/>), from a landing's end too. Everything else is named and left to a
/// person, who ends it on its card or with <c>pilot strays end</c>. Any process on the machine that computes without a break for
/// <see cref="BusyFor"/> rings a <see cref="BusyKind"/> card, for the person to end (the shared compiler server only while no build is alive,
/// see <c>FindBusy</c>). Waiting is a timer (<see cref="TimeProvider"/>), never a
/// loop on the CPU. A sweep reads the process table twice: the finder for the node's own trees, and the busy look for every process's CPU time.
/// </remarks>
public sealed class StraySweep(NodeState state, IProcessTable table, TimeProvider time) : BackgroundService
{
    /// <summary>What a stray the node only names, or could not end, is.</summary>
    public const string Kind = "stray-process";

    /// <summary>What a stray the node ended itself is.</summary>
    public const string KilledKind = "stray-killed";

    /// <summary>
    /// The outcome a stray card closes with when its process still runs but the sweep no longer names it (a live session or job of its
    /// folder owns it now, or it left the plane): not "gone", so its later re-raise is no repeat (pilot #1759).
    /// </summary>
    public const string StillRunningOutcome = "still running, no longer a stray: ";

    /// <summary>What a process that has computed without a break for <see cref="BusyFor"/> is: a Ring card, any process on the machine.</summary>
    public const string BusyKind = "busy-process";

    /// <summary>
    /// The outcome the compiler server's busy card closes with when it computes on and a build has started (pilot #2164): it did not stop.
    /// </summary>
    public const string BuildRunningOutcome = "a build is running that it may be compiling for";

    /// <summary>The outcome an open stray card closes with when its process turns out to be a shared helper held while a build is alive.</summary>
    public const string HeldOutcome = StillRunningOutcome + "a toolchain helper, left running while a build is alive";

    /// <summary>The CPU, in cores, a process uses in every sweep's interval to count as busy: one thread spinning is a whole core.</summary>
    public double BusyCores { get; init; } = 0.8;

    /// <summary>How long a process stays busy, sweep after sweep with no interval under <see cref="BusyCores"/>, before it rings.</summary>
    public TimeSpan BusyFor { get; init; } = TimeSpan.FromMinutes(30);

    /// <summary>How often the node looks: a stray is hours old before anyone minds, and the table read costs a file or handle per process.</summary>
    public TimeSpan Interval { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>The wait before the first look: the session tracker and the job runner have not said what is live at the very start.</summary>
    public TimeSpan FirstAfter { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>How far back an ended session or job still counts as an owner whose leftovers are looked for.</summary>
    public TimeSpan Remembered { get; init; } = TimeSpan.FromDays(7);

    /// <summary>The live sessions' processes as (row id, pid), from the session tracker.</summary>
    public Func<IReadOnlyList<(string Id, int Pid)>> LivePids { get; init; } = () => [];

    /// <summary>The processes seen below a job while it ran that still live (<see cref="JobRunner.KnownOf"/>).</summary>
    public Func<string, IReadOnlyList<ProcessIdentity>> KnownOf { get; init; } = _ => [];

    /// <summary>Where the sweep says what it did: node.log.</summary>
    public TextWriter Error { get; init; } = TextWriter.Null;

    /// <summary>Whose kill command the cards name: null reads the OS the node runs on (a seam for tests).</summary>
    public bool? Windows { get; init; }

    /// <summary>
    /// The node's own process, which is named as the node and never ended. A test sets it: over a made-up process table the test host's real pid can be
    /// one of the made-up ones (5100 on a CI runner, run 49911410886), and the sweep then took that process for the node.
    /// </summary>
    public int SelfPid { get; init; } = Environment.ProcessId;

    private StrayFinder? _finder;

    private StrayFinder Finder => _finder ??= new StrayFinder(table, time, Windows);

    // What the last sweep saw of each process's CPU and of when each session was last busy: the finder reads a rate from two sweeps.
    private StrayHistory _history = StrayHistory.Empty;

    // The last process pid and start the sweep saw for each live session (by row id), kept for when the row has ended.
    private readonly Dictionary<string, (int? Pid, DateTimeOffset? Start)> _lastSeen = new(StringComparer.Ordinal);

    private static bool IsPlane(string? folder) =>
        folder is { Length: > 0 } && folder.Replace('/', '\\').Contains(@"\.claude\worktrees\", StringComparison.OrdinalIgnoreCase);

    // The strays the node already tried to end: a second try is never made, the card says it is still there.
    private readonly HashSet<string> _tried = new(StringComparer.Ordinal);

    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        try
        {
            await Task.Delay(FirstAfter, time, stopping);
            using var timer = new PeriodicTimer(Interval, time);
            do
            {
                try
                {
                    await Task.Run(() => SweepOnce(), stopping);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !stopping.IsCancellationRequested)
                {
                    // One bad sweep is no reason to stop sweeping: the next one looks again.
                    await Error.WriteLineAsync($"stray sweep: failed, trying again next time: {ex.Message}");
                }
            }
            while (await timer.WaitForNextTickAsync(stopping));
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            // The node is stopping.
        }
    }

    /// <summary>One look; returns the strays it named, those it ended itself left out.</summary>
    public IReadOnlyList<MachineStray> SweepOnce()
    {
        lock (_gate)
        {
            return SweepLocked();
        }
    }

    // A sweep and a landing's look (EndOfLanded) share the history and the tried set: one at a time.
    private readonly object _gate = new();

    private IReadOnlyList<MachineStray> SweepLocked()
    {
        var now = time.GetUtcNow();
        // The sessions' busy times as of now, before the finder judges idleness by them: a turn taken since the last sweep counts at once.
        var owners = BusyOwners(now);
        var reading = Finder.Find(GatherJobs(now), GatherSessions(now), _history with { OwnerBusy = owners });
        _history = new StrayHistory(reading.Cpu, owners);

        var landed = LandedFlights();
        var named = new List<MachineStray>();
        var current = new HashSet<string>(StringComparer.Ordinal);

        // Each process's command line is read at most once a sweep, and whether a build is alive is asked at most once, over one snapshot.
        var lines = new Dictionary<int, string?>();
        string? LineOf(int pid) => lines.TryGetValue(pid, out var line) ? line : lines[pid] = table.DetailsOf(pid)?.CommandLine;
        var buildAlive = new Lazy<bool>(() => CompilerServer.BuildAlive(table.Snapshot(), LineOf, table.StartOf));

        // The toolchain helpers first, as one's conhost can have the lower pid: each the node may end, and those held for a build.
        var helpers = new Dictionary<int, DateTimeOffset>();
        var held = new Dictionary<int, DateTimeOffset>();
        var handled = new HashSet<string>(StringComparer.Ordinal);
        foreach (var stray in reading.Strays.Where(s => !NeverEnded(s.Name)))
        {
            if (stray.Start is not { } start || ToolchainHelpers.Of(stray.Name, () => stray.CommandLine) is not { } helper)
            {
                continue;
            }
            // What NodeMayEnd asks before the node presses End on a card.
            var asHelper = stray is { NodeLaunched: true, OwnerEnded: true, ByFolder: false, BySession: false };
            if (!asHelper && !CanEnd(stray, landed))
            {
                continue;
            }
            var key = KeyOf(stray);
            // A shared helper is held whichever rule would end it, a landed flight's included.
            if (!_tried.Contains(key) && helper.Shared && buildAlive.Value)
            {
                held[stray.Pid] = start;
                handled.Add(key);
                continue;
            }
            if (!asHelper)
            {
                // A landed flight's, tied by its folder or session id: CanEnd ends it below.
                continue;
            }
            helpers[stray.Pid] = start;
            if (_tried.Contains(key))
            {
                // It survived its end: named below.
                continue;
            }
            _tried.Add(key);
            var outcome = End(stray, now, WhyEnded(stray, "its flight has landed", helper));
            if (outcome is not EndOutcome.Failed)
            {
                handled.Add(key);
            }
        }

        // A helper's conhost goes with it, one that survived its end included.
        foreach (var console in reading.Strays.Where(s => IsConsoleOf(s, held)).ToList())
        {
            held[console.Pid] = console.Start ?? default;
            handled.Add(KeyOf(console));
        }
        foreach (var console in reading.Strays.Where(s => IsConsoleOf(s, helpers)))
        {
            handled.Add(KeyOf(console));
        }

        // The shell, the browser and Windows' own processes are never a job's or a session's: one read as a stray is a misattribution,
        // and a card offering its kill command (Explorer's, Edge's) is the last thing to put in front of a person (review of #924).
        foreach (var stray in reading.Strays.Where(s => !NeverEnded(s.Name)))
        {
            var key = KeyOf(stray);
            if (handled.Contains(key))
            {
                continue;
            }
            if (CanEnd(stray, landed) && !_tried.Contains(key))
            {
                _tried.Add(key);
                if (End(stray, now, WhyEnded(stray, "its flight has landed")) is not EndOutcome.Failed)
                {
                    continue;
                }
            }
            current.Add(key);
            var row = Row(stray, now);
            named.Add(row);
            Raise(stray, row, key);
        }

        // Any process on the machine that computes without a break (NO BUSY SPINNING): it rings, as the owner wants it named at once.
        var busy = new HashSet<string>(StringComparer.Ordinal);
        var building = new HashSet<string>(StringComparer.Ordinal);
        // A held helper is on no card, so the busy look must still see it.
        var carded = reading.Strays.Select(s => s.Pid).Where(pid => !held.ContainsKey(pid)).ToHashSet();
        foreach (var (stray, busyFor, chain) in FindBusy(now, carded, building, LineOf, buildAlive))
        {
            var key = KeyOf(stray);
            busy.Add(key);
            current.Add(key);
            var row = Row(stray, now);
            // Held by another process's card (a settled or dismissed arm of the same chain): still listed, so it can be ended, and the row says why it did not ring (PIL1884).
            if (RaiseBusy(stray, row, key, busyFor, chain) is { } card && card.Subject != key)
            {
                row = row with { Reason = $"{row.Reason} (no card: {card.Id}, {(NodeState.IsInvestigatorsSettling(card) ? "settled" : "dismissed")} for another process of the same chain)" };
            }
            named.Add(row);
        }

        // A card whose process is gone closes; what the node tried and no longer sees is forgotten.
        var heldKeys = reading.Strays.Where(s => held.ContainsKey(s.Pid)).Select(KeyOf).ToHashSet(StringComparer.Ordinal);
        foreach (var card in state.Cards(openOnly: true).Where(c => c.Kind == Kind && !current.Contains(c.Subject)))
        {
            state.CloseCardsAbout(card.Subject, ProcessGone(card.Subject)
                ? "the process is gone"
                : heldKeys.Contains(card.Subject) ? HeldOutcome
                : StillRunningOutcome + "the sweep no longer finds it a stray (no ended owner claims it now)", Kind);
        }
        foreach (var card in state.Cards(openOnly: true).Where(c => c.Kind == BusyKind && !busy.Contains(c.Subject)))
        {
            state.CloseCardsAbout(card.Subject, building.Contains(card.Subject) ? BuildRunningOutcome : "the process stopped computing or is gone", BusyKind);
        }
        _tried.RemoveWhere(k => !current.Contains(k) && !reading.Strays.Any(s => KeyOf(s) == k));
        foreach (var gone in _named.Keys.Where(k => !current.Contains(k)).ToList())
        {
            _named.TryRemove(gone, out _);
        }
        state.PutStrays(named);
        return named;
    }

    // A conhost did not start before its parent, or its parent id is a reused one.
    private static bool IsConsoleOf(Stray stray, Dictionary<int, DateTimeOffset> parents) =>
        CompilerServer.Image(stray.Name, "conhost") && stray.ParentPid is { } parent && parents.TryGetValue(parent, out var began)
        && stray.Start is { } start && start >= began;

    /// <summary>
    /// A landing's own look (pilot #1270): reads the table once and ends the strays of <paramref name="flight"/>'s sessions and of its plane
    /// folder at once, with no <see cref="StrayFinder.EndedGrace"/> (the landing is about to stop those sessions, which may still be running, or they had ended already), before the plane is removed so
    /// a process holding the folder no longer keeps it. A shared toolchain helper is left running while a build is seen alive, for a later sweep to end. Each ended stray's card closes. Returns the rows it ended; never throws.
    /// </summary>
    public IReadOnlyList<MachineStray> EndOfLanded(FlightRow flight)
    {
        try
        {
            lock (_gate)
            {
                var now = time.GetUtcNow();
                var reading = Finder.Find(GatherJobs(now), GatherSessions(now), _history with { OwnerBusy = BusyOwners(now) }, new HashSet<string>([flight.Code], StringComparer.Ordinal));
                var ended = new List<MachineStray>();
                // A shared helper is held at a landing as in a sweep, and its conhost with it.
                var buildAlive = new Lazy<bool>(() => CompilerServer.BuildAlive(table.Snapshot(), pid => table.DetailsOf(pid)?.CommandLine, table.StartOf));
                var held = new Dictionary<int, DateTimeOffset>();
                foreach (var stray in reading.Strays)
                {
                    if (stray.Start is { } start && ToolchainHelpers.Of(stray.Name, () => stray.CommandLine) is { Shared: true } && buildAlive.Value)
                    {
                        held[stray.Pid] = start;
                    }
                }
                foreach (var stray in reading.Strays.Where(s => !held.ContainsKey(s.Pid) && !IsConsoleOf(s, held)))
                {
                    var ofFlight = string.Equals(stray.OwnerFlight, flight.Code, StringComparison.Ordinal)
                        || (stray.OwnerFolder is { Length: > 0 } folder && InFolder(folder, flight.Worktree));
                    if (!ofFlight || !CanEnd(stray, [flight]))
                    {
                        continue;
                    }
                    var key = KeyOf(stray);
                    if (End(stray, now, WhyEnded(stray, $"{flight.Code} has landed")) is EndOutcome.Ended)
                    {
                        ended.Add(Row(stray, now));
                        _named.TryRemove(key, out _);
                        _tried.Add(key);
                        state.CloseCardsAbout(key, $"ended: {flight.Code} landed", Kind);
                    }
                }
                state.PutStrays([.. state.Strays().Where(m => !ended.Any(e => e.Pid == m.Pid && e.StartedAt == m.StartedAt))]);
                CloseCardsOf(flight, $"{flight.Code} landed");
                return ended;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Error.WriteLine($"stray sweep: the look at {flight.Code}'s landing failed: {ex.Message}");
            return [];
        }
    }

    /// <summary>
    /// Closes the open stray cards of processes owned by <paramref name="flight"/>'s sessions or working in its plane (pilot #1270): a landed
    /// flight has no owner left to answer for them. A process still running is named again by a later sweep only if the node may not end it.
    /// </summary>
    public void CloseCardsOf(FlightRow flight, string outcome)
    {
        lock (_gate)
        {
            foreach (var (key, stray) in _named.ToList())
            {
                if (string.Equals(stray.OwnerFlight, flight.Code, StringComparison.Ordinal)
                    || (stray.OwnerFolder is { Length: > 0 } folder && InFolder(folder, flight.Worktree)))
                {
                    state.CloseCardsAbout(key, outcome, Kind);
                }
            }
        }
    }

    /// <summary>
    /// Whether the process a card subject <c>process:&lt;pid&gt;@&lt;unix seconds&gt;</c> names is gone: nothing at that pid has that start
    /// (within <see cref="ProcessIdentity.Tolerance"/>). A key with an unknown start is gone only when no process holds the pid.
    /// A subject that is not a process key reads as gone.
    /// </summary>
    public bool ProcessGone(string subject)
    {
        if (!subject.StartsWith(SubjectPrefix, StringComparison.Ordinal))
        {
            return true;
        }
        var body = subject[SubjectPrefix.Length..];
        var at = body.IndexOf('@');
        if (at < 0 || !int.TryParse(body[..at], NumberStyles.None, CultureInfo.InvariantCulture, out var pid))
        {
            return true;
        }
        var startText = body[(at + 1)..];
        if (long.TryParse(startText, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
        {
            return !ProcessIdentity.SameStart(table.StartOf(pid), DateTimeOffset.FromUnixTimeSeconds(seconds));
        }
        return table.StartOf(pid) is null && !table.Snapshot().Any(e => e.Pid == pid);
    }

    /// <summary>What a process card's subject starts with.</summary>
    public const string SubjectPrefix = "process:";

    /// <summary>The card's subject for a process: its pid and its start, so a later process with the same pid is another card.</summary>
    public static string KeyOf(Stray stray) => KeyOf(stray.Pid, stray.Start);

    public static string KeyOf(int pid, DateTimeOffset? start) =>
        $"{SubjectPrefix}{pid.ToString(CultureInfo.InvariantCulture)}@{(start is { } at ? at.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture) : "unknown")}";

    // The sweep ends almost nothing: it names a stray on a card, with its kill command, and the person decides. It used to end what it
    // attributed to an ended job, and an attribution through a reused pid ended Explorer, Edge, RuntimeBroker and TabTip (SE1,
    // 2026-11-09 22:04). The owner: "I NEVER MEANT FOR YOU TO KILL NOTHING YOU DIDN'T LAUNCH". What a job starts dies with the job
    // already, through its ContainedProcess (Node.Lib), which knows its members exactly; nothing here guesses.
    // The one exception (pilot #1270): a stray of a node-launched session of a flight that has LANDED, or one working in a landed flight's
    // plane folder, once its owner has ended. Once the flight landed and its plane is removed, nothing of a person's runs there: a person's
    // own session is never an owner here (the finder skips it), and a process of a flight still flying stays name-only. A stray whose start
    // was never read is named only: the reuse check in End compares against a null start, which any process at that pid satisfies.
    // Two more, both a node session's own claude process found by identity, never by folder, and both only while it spins
    // (se1-fix-tianwen-2480 span a core for 33 h, SE1, 2026-11-23 to 11-25, with the owner's NO BUSY SPINNING rule in force): one whose row
    // has ended, found by the session id and name its command line starts (BySession), and a live one that computes while its session is idle
    // (SpinningSession), ended so the node's liveness resumes or rings it instead of a core burning under a row that reads idle. A quiet one
    // found by identity after its row ended is only named: the row may have ended wrongly (#1355) with the session still at work, and Claude
    // Code's own launcher started that process, not the node (review of #1354). The watchtower's own process is never ended for spinning while
    // its row is live; once its row has ended, its spinning process is ended like any session's.
    // The other exception is not decided here (pilot #2142): a toolchain helper an ended owner left, see ToolchainHelpers and SweepLocked.
    // What may be ended is a short list of exact names, never a guess.
    private static bool CanEnd(Stray stray, IReadOnlyList<FlightRow> landed) =>
        stray is { NodeLaunched: true, Start: not null }
        && stray.Owner.StartsWith("session ", StringComparison.Ordinal)
        && !NeverEnded(stray.Name)
        && (stray is { OwnerEnded: true, BySession: true, Spinning: true, ByFolder: false } || stray is { SpinningSession: true, ByFolder: false }
            || stray.OwnerEnded && landed.Any(f => (stray.OwnerFlight is { } code && string.Equals(code, f.Code, StringComparison.Ordinal))
                || (stray.OwnerFolder is { Length: > 0 } folder && InFolder(folder, f.Worktree))));

    private static bool InFolder(string folder, string plane)
    {
        var inner = folder.Replace('/', '\\').TrimEnd('\\');
        var outer = plane.Replace('/', '\\').TrimEnd('\\');
        return outer.Length > 0 && (inner.Equals(outer, StringComparison.OrdinalIgnoreCase) || inner.StartsWith(outer + "\\", StringComparison.OrdinalIgnoreCase));
    }

    // The flights that have landed.
    private IReadOnlyList<FlightRow> LandedFlights() =>
        [.. state.Flights().Where(f => f.State == FlightState.Landed)];

    /// <summary>The processes the sweep would never end, whatever the attribution: a backstop for the landed-flight exception in CanEnd and for ending on a person's word.</summary>
    internal static readonly HashSet<string> NeverEnd = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer", "dwm", "sihost", "ShellExperienceHost", "StartMenuExperienceHost", "SearchHost", "SearchApp", "SearchIndexer", "TextInputHost",
        "TabTip", "ctfmon", "RuntimeBroker", "ApplicationFrameHost", "SystemSettings", "LockApp", "Widgets", "WidgetService", "PhoneExperienceHost",
        "msedge", "msedgewebview2", "chrome", "firefox", "svchost", "services", "lsass", "csrss", "smss", "wininit", "winlogon", "fontdrvhost",
        "WmiPrvSE", "taskhostw", "userinit", "dllhost", "sppsvc", "MsMpEng", "NisSrv", "SecurityHealthService", "SecurityHealthSystray",
        "audiodg", "spoolsv", "Taskmgr", "OneDrive", "Teams", "ms-teams", "slack", "Code", "devenv", "rider64",
    };

    internal static bool NeverEnded(string name) =>
        NeverEnd.Contains(name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name);

    private enum EndOutcome { Ended, Changed, Failed }

    private EndOutcome End(Stray stray, DateTimeOffset now, string why)
    {
        // The same process still: the pid may be another's by now.
        if (!ProcessIdentity.SameStart(table.StartOf(stray.Pid), stray.Start))
        {
            return EndOutcome.Changed;
        }
        try
        {
            table.Kill(stray.Pid);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Error.WriteLine($"stray sweep: could not end {stray.Name} {stray.Pid}: {ex.Message}");
            return EndOutcome.Failed;
        }
        var row = Row(stray, now);
        Error.WriteLine($"stray sweep: ended {row.Line()}");
        state.RaiseCard(CardBin.Handled, KilledKind, KeyOf(stray),
            $"Ended stray {stray.Name} {stray.Pid} of {stray.Owner}",
            Describe(row, $"{why}, so the node ended it with {stray.KillCommand}."),
            cause: KeyOf(stray));
        return EndOutcome.Ended;
    }

    /// <summary>Why the node ended <paramref name="stray"/> itself, as its Handled line says it: the toolchain helper it is, or the case <c>CanEnd</c> let it through by.</summary>
    internal static string WhyEnded(Stray stray, string landed, ToolchainHelpers.Helper? helper = null) =>
        helper is not null ? $"The node started the owner, the owner has ended, and it is {helper.What}, a known toolchain helper"
        : stray.SpinningSession ? "The node started the session, and its own process computes while the session is idle"
        : stray is { BySession: true, Spinning: true } ? "The node started the session, its row has ended, and the session's own process, found by its session id and name, still computes"
        : $"The node started the owner, the owner has ended, and {landed}";

    private void Raise(Stray stray, MachineStray row, string key)
    {
        // What the node did not end itself (CanEnd, or a toolchain helper): each card says why the process is named, and the person decides.
        var how = stray.NodeLaunched && stray.OwnerEnded && stray.ByFolder
            ? "It is tied to its owner by its folder or command line only (it may be a person's own): end it by hand if it is not."
            : stray.NodeLaunched && stray.OwnerEnded && stray.BySession
                ? "It is the session's own process by its session id and name, and it is quiet, so the node only names it (the row may have ended while the session still works): end it by hand if the session is done."
            : stray.NodeLaunched && stray.OwnerEnded
                ? "Its owner has ended. The node ends a process itself only for a landed flight, a node session's own process that spins, or a known toolchain helper: end this one by hand if it should not be running."
                : stray.NodeLaunched
                    ? "Its owner has not ended: end it by hand if it should not be running."
                    : "The node did not start its owner, so it only names it: end it by hand if it should not be running.";
        _named[key] = stray;
        // The one action is ending it, on the person's word (EndOnWord); leaving it running is the panel's own Dismiss, not a second button.
        state.RaiseCard(CardBin.ForYou, Kind, key,
            $"Stray {stray.Name} {stray.Pid} of {stray.Owner} is still running",
            $"{stray.Reason}\n{Describe(row, how)}",
            [new CardChoice { Label = $"End process {stray.Pid}", Verb = Verbs.EndStray, Target = key }],
            summary: $"Press the button if this process should not be running: {stray.Reason}",
            cause: key);
    }

    // By process key: since when it has been busy in every interval (null while it is not), and its CPU time at the last reading.
    private readonly Dictionary<string, (DateTimeOffset? Since, TimeSpan Cpu, DateTimeOffset At)> _busy = new(StringComparer.Ordinal);

    /// <summary>
    /// The processes, of the whole machine, that have used <see cref="BusyCores"/> or more in every interval between sweeps for <see cref="BusyFor"/>
    /// (se1-fix-tianwen-2480's claude span a core for 33 h, SE1, 2026-11-23 to 11-25, while the machine sampler read its CPU every few seconds and
    /// said nothing). Left out: a running job's tree (its time limit is its bound, and the finder names it when it runs over), the System
    /// and Idle pseudo-processes, and what the finder already named. Its own reading of each process's CPU, against the process's start, so a
    /// reused pid starts afresh. A helper held for a build is not on a card, so it is looked at here. Also left out: the shared compiler server (<see cref="CompilerServer"/>) at any sweep that finds a build alive,
    /// in a running job's tree or outside any job, as it computes for that build (pilot #2164). Its streak restarts there and it goes into
    /// <paramref name="building"/>. A job that does not build does not hide it. Builds are seen at each sweep, not between two.
    /// </summary>
    private List<(Stray Stray, TimeSpan For, CardProcess? Chain)> FindBusy(DateTimeOffset now, HashSet<int> named, HashSet<string> building, Func<int, string?> lineOf, Lazy<bool> buildAlive)
    {
        var entries = table.Snapshot();
        var parents = entries.GroupBy(e => e.Pid).ToDictionary(g => g.Key, g => g.First().ParentPid);
        var jobs = new HashSet<int>();
        foreach (var job in state.LocalJobs().Where(j => j.EndedAt is null))
        {
            if (job.Pid is { } wrapper)
            {
                jobs.Add(wrapper);
            }
            foreach (var known in KnownOf(job.Id))
            {
                jobs.Add(known.Pid);
            }
        }
        var rows = state.Sessions();
        var names = rows.ToDictionary(s => s.Id, s => s.Name, StringComparer.Ordinal);
        // A live session's claude by its session id and name, for a session the tracker gives no pid (the watchtower, a stream session).
        var byId = rows.Where(r => r.State is not (SessionState.Ended or SessionState.Failed))
            .SelectMany(r => SessionIdsOf(r).Select(id => (Id: id, r.Name)))
            .GroupBy(p => p.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Name, StringComparer.OrdinalIgnoreCase);
        var sessions = new Dictionary<int, string>();
        var livePids = new HashSet<int>();
        foreach (var (id, pid) in LivePids())
        {
            livePids.Add(pid);
            if (names.TryGetValue(id, out var name))
            {
                sessions[pid] = name;
            }
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var found = new List<(Stray, TimeSpan, CardProcess?)>();
        var processNames = entries.GroupBy(e => e.Pid).ToDictionary(g => g.Key, g => g.First().Name);
        foreach (var entry in entries.DistinctBy(e => e.Pid))
        {
            // 0 is Windows' Idle (or Linux's swapper), 4 Windows' System: neither is anything anyone runs.
            if (entry.Pid <= 4 || table.CpuTimeOf(entry.Pid) is not { } cpu || table.StartOf(entry.Pid) is not { } start)
            {
                continue;
            }
            var key = KeyOf(entry.Pid, start);
            seen.Add(key);
            if (!_busy.TryGetValue(key, out var before))
            {
                _busy[key] = (null, cpu, now);
                continue;
            }
            var window = now - before.At;
            if (window < StrayFinder.MinCpuWindow)
            {
                // Too short a stretch to read a rate over: the older reading is kept.
                continue;
            }
            var cores = (cpu - before.Cpu).TotalSeconds / window.TotalSeconds;
            DateTimeOffset? since = cores >= BusyCores ? before.Since ?? before.At : null;
            var compiler = since is not null && CompilerServer.Is(entry.Name, () => lineOf(entry.Pid));
            if (compiler && buildAlive.Value)
            {
                building.Add(key);
                since = null;
            }
            _busy[key] = (since, cpu, now);
            if (since is not { } from || now - from < BusyFor || named.Contains(entry.Pid) || Chain(entry.Pid, parents).Any(jobs.Contains))
            {
                continue;
            }
            var commandLine = lineOf(entry.Pid);
            var session = Chain(entry.Pid, parents).Select(p => sessions.GetValueOrDefault(p)).FirstOrDefault(n => n is not null)
                ?? OwnSessionName(commandLine, byId);
            // The node's own process is named as the node: its card was read as a stranger's for 4 h while the node spun a core (DE1, 2026-11-26).
            // Its kill command stays the shell line 'pilot node restart', as every other stray's is a shell line (taskkill, kill) a person runs; the card's words for the watchtower (RaiseBusy, the End refusal) name mcp__pilot__node_restart (#1691).
            var self = entry.Pid == SelfPid;
            var owner = self ? "the node itself" : session is not null ? $"session {session}" : "no job or session of the node's";
            var why = self
                ? $"it has used {cores:0.0} cores without a break for {StrayAge(now - from)}; that is the node's own work, which is a bug in the node"
                : $"it has used {cores:0.0} cores without a break for {StrayAge(now - from)}, and {(compiler ? "no build is running that it could be compiling for" : "nothing that waits computes")}";
            // The ancestors that name its work, read only for a process about to be named: a later arm of the same chain is held by this card's fate (PIL1884).
            var chain = new CardProcess { Name = entry.Name, Ancestors = ProcessChain.Of(entry.Pid, start, parents, processNames, table, livePids, SelfPid) };
            found.Add((new Stray(entry.Pid, entry.Name, commandLine, now - start, cpu, owner, why,
                self ? "pilot node restart" : Finder.KillCommandFor(entry.Pid), NodeLaunched: false, start, Busy: true), now - from, chain));
        }
        foreach (var gone in _busy.Keys.Where(k => !seen.Contains(k)).ToList())
        {
            _busy.Remove(gone);
        }
        return found;
    }

    // The live session a claude command line starts, by its session id and the name it gives; null when it names none of them.
    private static string? OwnSessionName(string? commandLine, Dictionary<string, string> byId)
    {
        if (commandLine is not { Length: > 0 } || StrayFinder.SessionArgs(commandLine) is not { Name: { Length: > 0 } name } args)
        {
            return null;
        }
        return new[] { args.SessionId, args.Resume }.Any(id => id is not null && byId.TryGetValue(id, out var row) && row == name) ? name : null;
    }

    // A process and its ancestors, nearest first; bounded, and never a pid twice, as a reused pid can close a loop.
    private static IEnumerable<int> Chain(int pid, Dictionary<int, int> parents)
    {
        var visited = new HashSet<int>();
        for (var hop = 0; hop < 64 && pid > 0 && visited.Add(pid); hop++)
        {
            yield return pid;
            if (!parents.TryGetValue(pid, out pid))
            {
                yield break;
            }
        }
    }

    private static string StrayAge(TimeSpan span) => MachineStray.Age((long)span.TotalSeconds);

    private CardRow RaiseBusy(Stray stray, MachineStray row, string key, TimeSpan busyFor, CardProcess? chain = null)
    {
        _named[key] = stray;
        // The node's own process and the shell's, the browser's and Windows' own are named only: a press would end the node, or the desktop.
        var self = stray.Pid == SelfPid;
        var endable = !self && !NeverEnded(stray.Name);
        var name = stray.Name.Length > 24 ? stray.Name[..24] : stray.Name;
        var what = endable ? "End it on this card if it should not be computing, or dismiss the card if it should (it is not raised again for a day, nor is the next process of the same chain: the same image name under the same living script runner)."
            // A restart frees the core only until the same work comes round again, and it loses what a trace would show.
            : self ? $"Find what spins before restarting: take a trace (dotnet-trace collect -p {stray.Pid} --profile dotnet-sampled-thread-time --duration 00:00:00:30) and file the cause. mcp__pilot__node_restart frees the core only until the same work comes round again."
            : "The node does not end this one: end it by hand if it should not be computing.";
        return state.RaiseCard(CardBin.Ring, BusyKind, key,
            self ? $"The node itself has computed without a break for {StrayAge(busyFor)}" : $"{name} {stray.Pid} has computed without a break for {StrayAge(busyFor)}",
            $"{stray.Reason}.\n{Describe(row, what)}",
            endable ? [new CardChoice { Label = $"End process {stray.Pid}", Verb = Verbs.EndStray, Target = key }] : [],
            summary: self ? $"The node itself ({stray.Name} {stray.Pid}): {stray.Reason}." : $"Process {stray.Pid} ({stray.Name}), of {stray.Owner}: {stray.Reason}.",
            cause: key, process: chain);
    }

    // The strays the last sweeps named on a card, by key: what end-stray may end, and nothing else.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Stray> _named = new(StringComparer.Ordinal);

    /// <summary>
    /// Whether the node may press End on this stray's card itself (#1269): it launched the owner, the owner has ended, and the
    /// process is not tied to it by folder only (never kill what pilot did not launch).
    /// </summary>
    // Not one found by its session id (BySession): the sweep ends that one itself while it spins, and a quiet one is a person's to end, as its
    // row may have ended with the session still at work (#1355; review of #1354).
    public bool NodeMayEnd(string key) =>
        _named.TryGetValue(key, out var stray) && stray is { NodeLaunched: true, OwnerEnded: true, ByFolder: false, BySession: false } && !NeverEnded(stray.Name);

    /// <summary>
    /// <c>end-stray process:&lt;pid&gt;@&lt;start&gt;</c>, the person's End on a stray's card: ends the process, whether its card is open or was
    /// dismissed, when the sweep currently names it, it is none of the shell's, the browser's or Windows' own, and its pid still starts when the sweep saw it (a reused pid is
    /// another process, which is never ended). The card closes and a Handled line says who ended it.
    /// </summary>
    public CommandResult EndOnWord(CommandRequest command)
    {
        var key = command.Target;
        // The sweep still naming it is what counts (pilot #1270): a card a person dismissed stays dismissed, and the stray can still be ended.
        if (!_named.TryGetValue(key, out var stray))
        {
            // The machine row dates a stray whose start was never read by its age, so its key there is not the sweep's (@unknown).
            var prefix = key[..(key.LastIndexOf('@') + 1)];
            if (prefix.Length > 0 && _named.Values.FirstOrDefault(n => n.Start is null && KeyOf(n.Pid, null).StartsWith(prefix, StringComparison.Ordinal)) is { } unknown)
            {
                return state.Complete(command, $"the start of process {unknown.Pid} was never read, so the node cannot tell it from another that took the pid; end it by hand if it is still the stray: {unknown.KillCommand}");
            }
            return state.Complete(command, $"the sweep names no stray {key}: the process may be gone; 'pilot strays' lists what it names now");
        }
        if (NeverEnded(stray.Name))
        {
            return state.Complete(command, $"{stray.Name} is the shell's, the browser's or Windows' own, and the node never ends it");
        }
        if (stray.Pid == SelfPid)
        {
            return state.Complete(command, $"process {stray.Pid} is the node itself; restart it with mcp__pilot__node_restart instead");
        }
        if (stray.Start is null || !ProcessIdentity.SameStart(table.StartOf(stray.Pid), stray.Start))
        {
            return state.Complete(command, $"process {stray.Pid} no longer starts when the sweep saw it, so it may be another by now; end it by hand if it is still the stray: {stray.KillCommand}");
        }
        try
        {
            table.Kill(stray.Pid);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return state.Complete(command, $"could not end {stray.Name} {stray.Pid}: {ex.Message}");
        }
        _named.TryRemove(key, out _);
        state.CloseCardsAbout(key, $"ended on {command.Who}'s word", stray.Busy ? BusyKind : Kind);
        state.RaiseCard(CardBin.Handled, KilledKind, key, $"Ended stray {stray.Name} {stray.Pid} of {stray.Owner}",
            $"Ended on {command.Who}'s word, with the same effect as {stray.KillCommand}.", cause: key);
        return state.Complete(command, null);
    }

    private static string Describe(MachineStray row, string how) =>
        $"Process {row.Pid} ({row.Name}) of {row.Owner}, started {(row.StartedAt is { } at ? at.ToString("yyyy-MM-dd HH:mm'Z'", CultureInfo.InvariantCulture) : "at a time the OS would not say")}, "
        + $"running {MachineStray.Age(row.AgeSeconds)}{(row.CpuSeconds is { } cpu ? $", CPU time {MachineStray.Age((long)cpu)}" : "")}. "
        + $"Command line: {row.CommandLine ?? "not readable"}. Why: {row.Reason}. {how} Kill command: {row.KillCommand}";

    private static MachineStray Row(Stray stray, DateTimeOffset now) => new()
    {
        Pid = stray.Pid,
        Name = stray.Name,
        CommandLine = stray.CommandLine is { Length: > 1000 } text ? text[..1000] : stray.CommandLine,
        StartedAt = stray.Start ?? (stray.Age > TimeSpan.Zero ? now - stray.Age : null),
        AgeSeconds = (long)stray.Age.TotalSeconds,
        CpuSeconds = stray.Cpu?.TotalSeconds,
        Owner = stray.Owner,
        Reason = stray.Reason,
        KillCommand = stray.KillCommand,
        NodeLaunched = stray.NodeLaunched,
    };

    private List<StrayJob> GatherJobs(DateTimeOffset now)
    {
        // A sweep that runs on wake can come before the sleep clock's own tick. Its look first, so that the slept
        // time is on the job rows read below and a limit is not counted as passed by the sleep (#1889). `now` is
        // from before the look, which can only make a job younger.
        _ = state.Slept();
        var jobs = new List<StrayJob>();
        foreach (var job in state.LocalJobs())
        {
            if (job.Pid is not { } pid || (job.EndedAt is { } ended && now - ended > Remembered))
            {
                continue;
            }
            // A paused job runs on the clock too, but its limit is pushed out by the time it was frozen.
            var paused = job.PausedFor + (job.PausedAt is { } since ? now - since : TimeSpan.Zero);
            jobs.Add(new StrayJob(job.Id, pid, job.ProcessStartedAt ?? job.StartedAt, job.Timeout + paused + job.SleptFor, null, job.EndedAt, KnownOf(job.Id)));
        }
        return jobs;
    }

    private List<StraySession> GatherSessions(DateTimeOffset now)
    {
        var pids = LivePids().GroupBy(p => p.Id).ToDictionary(g => g.Key, g => g.First().Pid, StringComparer.Ordinal);
        var live = new List<StraySession>();
        var ended = new List<StraySession>();
        var rows = state.Sessions();
        foreach (var row in rows)
        {
            var launched = row.StartReason is { Length: > 0 } reason && reason != SessionStartReasons.BeforeLedger;
            if (row.State is SessionState.Ended or SessionState.Failed)
            {
                if (row.EndedAt is { } at && now - at <= Remembered)
                {
                    // The process the session had while it lived: what it left re-parented names it as the parent it lost.
                    _lastSeen.TryGetValue(row.Id, out var seen);
                    // Only a plane's folder ties a leftover to an ended session: a repo root is where a person's own tools work too.
                    // A pid whose start was never read is not handed over: it would match whatever process holds that pid now.
                    var known = seen.Start is not null;
                    ended.Add(new StraySession(row.Name, launched, known ? seen.Pid : null, known ? seen.Start : null, IsPlane(row.Cwd) ? row.Cwd : null, at, row.Flight, SessionIdsOf(row), row.Role == SessionRole.Watchtower, launched ? null : row.Subagents?.Select(a => a.Id).ToList()));
                }
            }
            else
            {
                var pid = pids.TryGetValue(row.Id, out var p) ? p : (int?)null;
                var start = pid is { } id ? table.StartOf(id) : null;
                if (pid is not null)
                {
                    // The first start seen for a pid is kept. A later sweep reading another start for the same pid means a different
                    // process took it (the session's own died): the start is then cleared, never overwritten, so once the row ends
                    // that other process is not taken for the session's own and ended. A start that could not be read (null) says nothing
                    // about reuse: the remembered one is kept, and only a different start that was read clears it.
                    // A known limit, left on purpose: a start never read at first sight stays unread (a null before is kept as
                    // (pid, null)), so a later successful read does not fill it in, and the leftovers of that session are named
                    // on a card and never ended. That is the safe direction, and a cleared start cannot be told from a never-read
                    // one without a second field.
                    _lastSeen[row.Id] = _lastSeen.TryGetValue(row.Id, out var before) && before.Pid == pid
                        ? (before.Start is null || (start is not null && !ProcessIdentity.SameStart(start, before.Start)) ? (pid, null) : before)
                        : (pid, start);
                }
                live.Add(new StraySession(row.Name, launched, pid, start, row.Cwd, null, row.Flight, SessionIdsOf(row), row.Role == SessionRole.Watchtower, row.Subagents?.Select(a => a.Id).ToList()));
            }
        }
        // Bounded: a session the node no longer holds is forgotten with its row.
        var held = rows.Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var gone in _lastSeen.Keys.Where(k => !held.Contains(k)).ToList())
        {
            _lastSeen.Remove(gone);
        }
        // A live session claims what works in a plane before an ended one of the same plane does, and a subagent's worktree (.claude\worktrees\agent-<id>) is its session's plane: only a live row (or one the node did not launch) lists its subagents, so an ended session never gains folders by it (pilot #1758).
        return [.. live, .. ended];
    }

    // The session ids a row ran under: its own and the ones it continued (a resume moves a row to a new id).
    private static List<string> SessionIdsOf(SessionRow row) => [row.SessionId, .. row.EarlierSessionIds ?? []];

    // The sessions' last busy times: now for one taking a turn or waiting on a person; kept for an idle one, which starts at its last answer.
    private Dictionary<string, DateTimeOffset> BusyOwners(DateTimeOffset now)
    {
        var busy = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        foreach (var row in state.Sessions().Where(s => s.State is not (SessionState.Ended or SessionState.Failed)))
        {
            var label = $"session {row.Name}";
            if (row.State is SessionState.Working or SessionState.Waiting)
            {
                busy[label] = now;
            }
            else
            {
                // The later of what the last sweep kept and the row's last answer: a session that took a turn between two sweeps (idle at
                // both) was busy then, and the CPU its turn used is not idle CPU (review of #1354).
                DateTimeOffset? kept = _history.OwnerBusy.TryGetValue(label, out var before) ? before : null;
                var since = kept is { } k && row.LastResponseAt is { } a ? (k > a ? k : a) : kept ?? row.LastResponseAt;
                if (since is { } at)
                {
                    busy[label] = at;
                }
            }
        }
        return busy;
    }
}
