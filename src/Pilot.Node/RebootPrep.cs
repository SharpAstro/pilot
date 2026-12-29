using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Pilot.Contracts;
using Pilot.Node.Flights;

namespace Pilot.Node;

/// <summary>
/// A reboot made ready (#916): <c>pilot node reboot request [why]</c> puts the node in maintenance mode, tells every live session the
/// node started to commit, push and write its state to <c>&lt;data&gt;/reboot/&lt;name&gt;-reboot-&lt;stamp&gt;.md</c>, ends each session
/// once its file is in, writes the file itself for a session silent past <see cref="Bound"/> (from what the node knows of it) and
/// ends that one too, and says when the machine can reboot. The node never reboots the machine. <c>cancel</c> drops the request and
/// leaves maintenance mode; <c>done</c> (after the reboot) leaves maintenance mode and names each file on the flight it belongs to,
/// so its next session starts from it.
/// </summary>
/// <remarks>
/// The owner, 2026-11-09: "a pending reboot feature of the pilot that first puts into maint mode, then tells every active session to
/// write its state in a flight-&lt;code&gt;-reboot-&lt;reboot request date and time&gt;.md, and the node collect those, then it gets
/// terminated. once we have all, we show a message in the panel that reboot is ready." SE1 had to reboot for a kernel leak with
/// fixers, reviewers and workers running, and what was in their heads was saved by hand.
/// </remarks>
public sealed class RebootPrep : BackgroundService
{
    private readonly NodeState state;
    private readonly TimeProvider time;
    private readonly string folder;
    private readonly RebootHold? hold;

    /// <summary>
    /// The request is read back from <c>request.json</c> in <paramref name="folder"/> as the node is made (#916), so a restart goes on from it:
    /// <paramref name="hold"/> (what every start asks) stands again at once.
    /// </summary>
    public RebootPrep(NodeState state, TimeProvider time, string folder, RebootHold? hold = null)
    {
        this.state = state;
        this.time = time;
        this.folder = folder;
        this.hold = hold;
        _firstList = !RebootFiles.HasList(folder);
        Load();
    }

    // Whether this is the first start that finds no list of the files taken in: the one after a release that kept none.
    private bool _firstList;

    /// <summary>The card kind that says the machine can reboot now: every session's file is in.</summary>
    public const string ReadyKind = "reboot-ready";

    /// <summary>The Handled card kind of a request, a cancel and a done.</summary>
    public const string Kind = "reboot";

    /// <summary>Tells a session (its row id) the words; true when they reached it.</summary>
    public Func<string, string, CancellationToken, Task<bool>>? Say { get; set; }

    /// <summary>Ends a session (its row id) with the reason.</summary>
    public Func<string, string, CancellationToken, Task>? End { get; set; }

    /// <summary>Turns maintenance mode on or off, as the setting does.</summary>
    public Action<bool>? SetMaintenance { get; set; }

    /// <summary>Whether maintenance mode is on now; null reads it as off. Asked as a request is made, so cancel and done leave on what was on before it.</summary>
    public Func<bool>? MaintenanceOn { get; set; }

    /// <summary>Called once a request is gone (cancel or done): what a hold kept waiting is looked at again, as the job queue is.</summary>
    public Action? Lifted { get; set; }

    /// <summary>Where a failed tick is said: node.log.</summary>
    public TextWriter Error { get; set; } = TextWriter.Null;

    private TimeSpan _bound = TimeSpan.FromMinutes(5);

    /// <summary>The setting <c>reboot-bound</c> as it stands now, read at each look (null: <see cref="Bound"/> is what a test or the default says).</summary>
    public Func<TimeSpan>? BoundSetting { get; set; }

    /// <summary>How long a told session has to write its file before the node writes it and ends the session (the <c>reboot-bound</c> setting, 5 minutes by default).</summary>
    public TimeSpan Bound
    {
        get => BoundSetting?.Invoke() ?? _bound;
        set => _bound = value;
    }

    /// <summary>
    /// Ends a session (its row id) with the reason, <b>without</b> cancelling the jobs it queued: a queued job stays queued for the session that starts
    /// again. Set by the node to <c>SessionMessenger.StopAsync</c>; <see cref="End"/> is the older seam a test sets.
    /// </summary>
    public Func<string, string, CancellationToken, Task>? EndKeepingJobs { get; set; }

    /// <summary>
    /// Puts back what an ended session held, through the commander that owns the row (leg, validation, plan, flight review, PR review, fixer): called
    /// as the session ends, with the row as it stood just before. Null: nothing is put back.
    /// </summary>
    public Func<SessionRow, string, CancellationToken, Task>? Restore { get; set; }

    /// <summary>
    /// What the node knows of the work a session left in its folder: "2 commits not pushed, uncommitted changes", or null when none or unread. Read off
    /// every lock; said on the session's status line and in its file, and holds nothing up.
    /// </summary>
    public Func<SessionRow, CancellationToken, Task<string?>>? WorkOf { get; set; }

    /// <summary>
    /// The jobs of this node running now (a job on another node is not among them); null counts none. A request waits for each to end within
    /// <see cref="Bound"/>, then stops the rest through <see cref="StopJobs"/>.
    /// </summary>
    public Func<IReadOnlyList<JobRow>>? RunningJobs { get; set; }

    /// <summary>Stops the running jobs (their ids) for the reboot: each is queued again in its old place, its owner told nothing. Returns how many.</summary>
    public Func<IReadOnlyCollection<string>, int>? StopJobs { get; set; }

    /// <summary>
    /// Moves a flight in the air (its code) to a willing node with its reboot files, bounded; null moves none and every flight stays. Set by the node to
    /// <c>LegCommander.RebootMoveAsync</c>.
    /// </summary>
    public Func<string, RebootMove, CancellationToken, Task<RebootMoveOutcome>>? MoveFlight { get; set; }

    /// <summary>When the machine last booted after the given time, or null when it did not (a test sets it; the node reads the event log).</summary>
    public Func<DateTimeOffset, DateTimeOffset?>? BootedAfter { get; set; }

    /// <summary>Whether the machine booted after the request: the reboot happened, so nothing is told or ended and the request waits for Resume.</summary>
    public bool Rebooted
    {
        get
        {
            DateTimeOffset at;
            lock (_gate)
            {
                if (_requestedAt is not { } asked)
                {
                    return false;
                }
                if (_rebooted)
                {
                    return true;
                }
                at = asked;
            }
            if (BootedAfter?.Invoke(at) is { } booted && booted > at)
            {
                lock (_gate)
                {
                    _rebooted = true;
                }
                return true;
            }
            return false;
        }
    }

    private bool _rebooted;

    /// <summary>How often a request in progress is looked at.</summary>
    public TimeSpan Tick { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>One session a request waits on: where its file goes, when it was told, and how it ended.</summary>
    public sealed record Expected(string SessionId, string Name, string? Flight, string File, DateTimeOffset ToldAt, string? Outcome = null, string? Work = null);

    private readonly object _gate = new();

    // One telling or one look at a time: a look in the middle of the telling would take the sessions not told yet for late ones, and tell them twice.
    // Cancel and done do not wait for it (a telling or a move can take minutes): they drop the request, and the telling or the look stops at its next step.
    private readonly SemaphoreSlim _working = new(1, 1);

    // The record's file is written and deleted under this, so a save begun before a cancel cannot put the record back after it.
    private readonly object _record = new();

    // The session being put back and ended right now: a cancel leaves its file, which its next session starts from.
    private string? _saving;

    private DateTimeOffset? _requestedAt;
    private string _why = "";
    private List<Expected> _expected = [];
    private string _by = "";
    private bool _maintenanceWasOn;
    private string? _unreadable;
    private readonly Dictionary<string, RebootMoveOutcome> _moves = new(StringComparer.Ordinal);

    /// <summary>The sessions the request waits on, as they stand; empty with no request.</summary>
    public IReadOnlyList<Expected> Sessions
    {
        get
        {
            lock (_gate)
            {
                return [.. _expected];
            }
        }
    }

    /// <summary>Whether a request is in progress or ready.</summary>
    public bool Requested
    {
        get
        {
            lock (_gate)
            {
                return _requestedAt is not null;
            }
        }
    }

    /// <summary>Whether every session the request waits on is saved: the machine can reboot.</summary>
    public bool Ready
    {
        get
        {
            lock (_gate)
            {
                return _requestedAt is not null && _expected.All(e => e.Outcome is not null) && PendingFlights().Count == 0 && (RunningJobs?.Invoke().Count ?? 0) == 0;
            }
        }
    }

    /// <summary><c>reboot node &lt;request|status|cancel|done&gt; [why]</c>.</summary>
    public async Task<CommandResult> RunAsync(CommandRequest command, CancellationToken cancellationToken)
    {
        var args = command.Args ?? [];
        var what = args.FirstOrDefault()?.Trim().ToLowerInvariant() ?? "status";
        var why = string.Join(' ', args.Skip(1)).Trim();
        string? error = null;
        string? way = null;
        switch (what)
        {
            case "request":
                (error, way) = await RequestAsync(command.Who, why, cancellationToken);
                break;
            case "status":
                way = Status();
                break;
            case "cancel":
                (error, way) = Cancel(command.Who);
                break;
            case "done":
                (error, way) = Done(command.Who);
                break;
            default:
                error = $"reboot takes request [why], status, cancel or done, not {what}";
                break;
        }
        return state.Complete(command, error, way: way);
    }

    /// <summary>The request: maintenance mode, then every live node-started session told to save itself.</summary>
    public async Task<(string? Error, string? Way)> RequestAsync(string who, string why, CancellationToken cancellationToken)
    {
        if (Requested)
        {
            return (null, Status());
        }
        await _working.WaitAsync(cancellationToken);
        try
        {
            return await RequestOneAsync(who, why, cancellationToken);
        }
        finally
        {
            _working.Release();
        }
    }

    // Whether the request made at that time still stands: a cancel, a done or a later request ends what was begun for it.
    private bool Stands(DateTimeOffset at)
    {
        lock (_gate)
        {
            return _requestedAt == at;
        }
    }

    private async Task<(string? Error, string? Way)> RequestOneAsync(string who, string why, CancellationToken cancellationToken)
    {
        DateTimeOffset at;
        lock (_gate)
        {
            if (_requestedAt is not null)
            {
                return (null, Status());
            }
            at = time.GetUtcNow();
            _requestedAt = at;
            _why = why;
            _by = who;
            _maintenanceWasOn = MaintenanceOn?.Invoke() ?? false;
            _expected = [];
            _moves.Clear();
        }
        hold?.Set(at);
        Save();
        SetMaintenance?.Invoke(true);
        Directory.CreateDirectory(folder);
        var count = 0;
        var live = LiveNodeSessions().ToList();
        foreach (var row in live)
        {
            if (!Stands(at))
            {
                break;
            }
            var told = await TellAsync(row, live, at, why, cancellationToken);
            lock (_gate)
            {
                if (_requestedAt != at)
                {
                    break;
                }
                _expected.Add(told);
            }
            count++;
            Save();
        }
        if (!Stands(at))
        {
            return (null, "the reboot request was cancelled while its sessions were being told");
        }
        state.RaiseCard(CardBin.Handled, Kind, Verbs.NodeTarget, $"Preparing to reboot: {count} {(count == 1 ? "session" : "sessions")} told to save their state",
            $"{who}{(why.Length > 0 ? $": {why}" : "")}. Maintenance mode is on: nothing new starts. Each session writes its state to {folder} and is ended once it is in; "
                + $"one silent for {Bound.TotalMinutes:0} minutes gets a file the node writes from what it knows. pilot node reboot status says how far it is.");
        await LookAsync(cancellationToken);
        return (null, Status());
    }

    // Tells one session to save itself and notes it on the list: its file, when it was told, and (not reached) a time that has the bound run out.
    private async Task<Expected> TellAsync(SessionRow row, IReadOnlyList<SessionRow> live, DateTimeOffset at, string why, CancellationToken cancellationToken)
    {
        var file = Path.Combine(folder, FileName(row, Stamp(at), live));
        var reached = false;
        try
        {
            reached = Say is not null && await Say(row.Id, Tell(at, why, file), cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Not reached: the bound writes its file for it.
        }
        return new Expected(row.Id, row.Name, row.Flight, file, reached ? time.GetUtcNow() : at - Bound);
    }

    /// <summary>
    /// One look: a file that is in ends its session, a session past the bound gets the node's file and is ended, and all in is ready. One that comes
    /// while the sessions are still being told, or while another look is on, does nothing: the next one sees what it would have.
    /// </summary>
    public async Task TickAsync(CancellationToken cancellationToken)
    {
        if (!await _working.WaitAsync(0, cancellationToken))
        {
            return;
        }
        try
        {
            await LookAsync(cancellationToken);
        }
        finally
        {
            _working.Release();
        }
    }

    private async Task LookAsync(CancellationToken cancellationToken)
    {
        if (Rebooted)
        {
            // The machine booted after the request: the sessions are gone already, so nothing is told or ended. The card says so, and Resume starts them.
            RaiseRebooted();
            return;
        }
        List<Expected> open;
        DateTimeOffset requestedAt;
        string requestedWhy;
        List<SessionRow> late;
        lock (_gate)
        {
            if (_requestedAt is not { } asked)
            {
                return;
            }
            requestedAt = asked;
            requestedWhy = _why;
            // A live session the request does not know: its start was out when the request came. Told once; it is then on the list.
            late = [.. LiveNodeSessions().Where(s => !_expected.Any(e => e.SessionId == s.Id))];
        }
        foreach (var row in late)
        {
            if (!Stands(requestedAt))
            {
                return;
            }
            var told = await TellAsync(row, [.. LiveNodeSessions()], requestedAt, requestedWhy, cancellationToken);
            lock (_gate)
            {
                if (_requestedAt != requestedAt)
                {
                    return;
                }
                _expected.Add(told);
            }
            state.CloseCardsAbout(Verbs.NodeTarget, $"{row.Name} came up after the request and was told", ReadyKind);
            Save();
        }
        lock (_gate)
        {
            open = [.. _expected.Where(e => e.Outcome is null)];
        }
        if (open.Count == 0)
        {
            await AfterSessionsAsync(requestedAt, cancellationToken);
            return;
        }
        var now = time.GetUtcNow();
        foreach (var expected in open)
        {
            var row = state.Sessions().FirstOrDefault(s => s.Id == expected.SessionId);
            string? outcome = null;
            if (!Stands(requestedAt))
            {
                return;
            }
            var pastBound = now - expected.ToldAt >= Bound;
            // A file is taken as in when it has text and its session's turn is over; one still being written, or empty, waits for the bound.
            if (HasText(expected.File) && (row is null || row.State != SessionState.Working || pastBound))
            {
                outcome = "saved";
            }
            else if (pastBound)
            {
                var work = await WorkNoteAsync(row, cancellationToken);
                File.WriteAllText(expected.File, NodeWritten(expected, now, work));
                outcome = "written by the node";
            }
            if (outcome is null)
            {
                continue;
            }
            var workNote = outcome == "saved" ? await WorkNoteAsync(row, cancellationToken) : null;
            if (workNote is not null)
            {
                SayWorkInFile(expected.File, workNote);
            }
            RebootFiles.Take(expected.File);
            lock (_gate)
            {
                // A cancel that came while the work was read ends nobody more; from here this session is ended, whatever comes meanwhile.
                if (_requestedAt != requestedAt)
                {
                    return;
                }
                _saving = expected.SessionId;
            }
            try
            {
                if (row is not null && Restore is not null)
                {
                    await Restore(row, expected.File, cancellationToken);
                }
                var why = $"{SessionEndReasons.RebootPrep}; its state is in {expected.File}";
                if (EndKeepingJobs is not null)
                {
                    await EndKeepingJobs(expected.SessionId, why, cancellationToken);
                }
                else if (End is not null)
                {
                    await End(expected.SessionId, why, cancellationToken);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Gone already: its file is what counts.
            }
            finally
            {
                if (row is { State: SessionState.Working })
                {
                    // Past the bound and still at work: it may have written on until now.
                    RebootFiles.Take(expected.File);
                }
                lock (_gate)
                {
                    _saving = null;
                }
            }
            lock (_gate)
            {
                if (_requestedAt != requestedAt)
                {
                    return;
                }
                var at = _expected.FindIndex(e => e.SessionId == expected.SessionId);
                if (at >= 0)
                {
                    _expected[at] = _expected[at] with { Outcome = outcome, Work = workNote ?? _expected[at].Work };
                }
            }
            Save();
        }
        await AfterSessionsAsync(requestedAt, cancellationToken);
    }

    // Once a flight's sessions are saved it moves, with its files; a job past the bound is stopped; and ready needs both settled.
    private async Task AfterSessionsAsync(DateTimeOffset requestedAt, CancellationToken cancellationToken)
    {
        await MoveFlightsAsync(requestedAt, cancellationToken);
        if (!Stands(requestedAt))
        {
            return;
        }
        StopJobsPastBound();
        if (Ready)
        {
            RaiseReady();
        }
    }

    // The flights in the air that no request move has settled yet.
    private List<string> PendingFlights()
    {
        if (MoveFlight is null)
        {
            return [];
        }
        lock (_gate)
        {
            return [.. state.Flights().Where(f => f.State != FlightState.Landed && f.MovedTo is null && !_moves.ContainsKey(f.Code)).Select(f => f.Code)];
        }
    }

    private async Task MoveFlightsAsync(DateTimeOffset requestedAt, CancellationToken cancellationToken)
    {
        if (MoveFlight is not { } move)
        {
            return;
        }
        List<string> due;
        lock (_gate)
        {
            // Nothing of a flight is moved while one of its sessions has not saved: its file is not in, and it may still be at work.
            due = [.. PendingFlights().Where(code => !_expected.Any(e => e.Flight == code && e.Outcome is null))];
        }
        foreach (var code in due)
        {
            if (!Stands(requestedAt))
            {
                return;
            }
            var reboot = new RebootMove { Files = FilesOf(code), Bound = Bound };
            RebootMoveOutcome outcome;
            try
            {
                outcome = await move(code, reboot, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                outcome = new RebootMoveOutcome(code, null, $"{code} did not move: {ex.Message}");
            }
            lock (_gate)
            {
                if (_requestedAt == requestedAt)
                {
                    _moves[code] = outcome;
                }
            }
            if (outcome.MovedTo is not null && outcome.FilesNote is null)
            {
                // The other node holds the files: this node's copies are read.
                foreach (var file in reboot.Files)
                {
                    var path = Path.Combine(folder, file.Name);
                    if (File.Exists(path))
                    {
                        MarkRead(path);
                    }
                }
            }
            Save();
        }
    }

    // The saved files of the flight's sessions, as a move carries them.
    private List<RebootFileText> FilesOf(string code)
    {
        List<string> files;
        lock (_gate)
        {
            files = [.. _expected.Where(e => e.Flight == code && e.Outcome is not null).Select(e => e.File)];
        }
        var carried = new List<RebootFileText>();
        foreach (var file in files)
        {
            try
            {
                if (RebootFiles.Text(file) is { Length: > 0 } text && text.Trim().Length > 0)
                {
                    carried.Add(new RebootFileText { Name = Path.GetFileName(file), Text = text.Length > MaxBriefText ? text[..MaxBriefText] : text });
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Not read: it stays here and the flight moves without it.
            }
        }
        return carried;
    }

    // Past the bound a job still running is stopped and queued again; before it, it is let finish.
    private void StopJobsPastBound()
    {
        if (RunningJobs is not { } running || StopJobs is not { } stop)
        {
            return;
        }
        DateTimeOffset at;
        lock (_gate)
        {
            if (_requestedAt is not { } asked)
            {
                return;
            }
            at = asked;
        }
        if (time.GetUtcNow() - at >= Bound && running() is { Count: > 0 } jobs)
        {
            stop([.. jobs.Select(j => j.Id)]);
        }
    }

    private static string JobWord(JobRow job) =>
        job.Kept is not null ? "kept job" : job.Kind == JobKind.Bench ? "benchmark" : job.Kind == JobKind.Check ? $"check of {job.Flight}/{job.Leg}" : "job";

    private static bool HasText(string file)
    {
        try
        {
            return File.Exists(file) && File.ReadAllText(file).Trim().Length > 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // What the node reads of the work a session left: uncommitted changes and commits not on origin, off every lock. Never holds anything up.
    private async Task<string?> WorkNoteAsync(SessionRow? row, CancellationToken cancellationToken)
    {
        if (row is null || WorkOf is null)
        {
            return null;
        }
        try
        {
            return await WorkOf(row, cancellationToken) is { Length: > 0 } work ? work : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    private static void SayWorkInFile(string file, string work)
    {
        try
        {
            File.AppendAllText(file, $"{Environment.NewLine}{Environment.NewLine}Node check when the session was saved: {work}.{Environment.NewLine}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The status line still says it.
        }
    }

    /// <summary>The request as a row for the windows (<see cref="RebootRow"/>); null with no request. Its <see cref="RebootRow.Headline"/> is the status line.</summary>
    public RebootRow? Row()
    {
        lock (_gate)
        {
            return _requestedAt is { } at ? BuildRow(at) : null;
        }
    }

    // Built under the lock, from the same facts the status lines read.
    private RebootRow BuildRow(DateTimeOffset at)
    {
        var saved = _expected.Count(e => e.Outcome is not null);
        var pending = PendingFlights().Count;
        var running = RunningJobs?.Invoke() ?? [];
        var stopped = state.Jobs().Count(j => j.StoppedForRebootAt is { } stoppedAt && stoppedAt >= at);
        var phase = _rebooted ? RebootRow.Rebooted
            : _expected.All(e => e.Outcome is not null) && pending == 0 && running.Count == 0 ? RebootRow.Ready
            : RebootRow.Preparing;
        return new RebootRow
        {
            Phase = phase, At = at, By = _by.Length > 0 ? _by : null, Why = _why.Length > 0 ? _why : null,
            Told = _expected.Count, Saved = saved, JobsRunning = running.Count, JobsStopped = stopped, FlightsPending = pending,
            Moved = [.. _moves.Values.Where(m => m.MovedTo is not null).GroupBy(m => m.MovedTo, StringComparer.OrdinalIgnoreCase).Select(g => new RebootMovedRow { To = g.Key, Count = g.Count() })],
            Stays = [.. _moves.Values.Where(m => m.Stays is not null).OrderBy(m => m.Flight, StringComparer.Ordinal).Select(m => new RebootStayRow { Flight = m.Flight, Why = m.Stays, Unknown = m.Unknown ? true : null })],
            Sessions = [.. _expected.Select(e => new RebootSessionRow { Name = e.Name, Flight = e.Flight, Outcome = e.Outcome, File = e.File, Work = e.Work })],
        };
    }

    /// <summary>Where the request stands, in a line per session; "no reboot requested" with none.</summary>
    public string Status()
    {
        lock (_gate)
        {
            if (_requestedAt is not { } at)
            {
                return "no reboot requested";
            }
            var row = BuildRow(at);
            var running = RunningJobs?.Invoke() ?? [];
            var stopped = state.Jobs().Where(j => j.StoppedForRebootAt is { } stoppedAt && stoppedAt >= at).ToList();
            var stays = _moves.Values.Where(m => m.Stays is not null).ToList();
            var head = row.Headline;
            var lines = new List<string> { head };
            lines.AddRange(_expected.Select(e => $"  {e.Name}: {e.Outcome ?? "told, waiting for its file"}{(e.Work is { Length: > 0 } w ? $" ({w})" : "")} ({e.File})"));
            lines.AddRange(_moves.Values.OrderBy(m => m.Flight, StringComparer.Ordinal).Select(m => m.MovedTo is { } to
                ? $"  {m.Flight}: moved to {to}{(m.FilesNote is { } note ? $" ({note})" : "")}"
                : $"  {m.Flight}: stays here{(m.Unknown ? ", not known whether the other node took it" : "")} ({m.Stays})"));
            lines.AddRange(running.Select(j => $"  {j.Id} ({JobWord(j)}): running, it ends within {Bound.TotalMinutes:0} minutes of the request or is stopped and queued again"));
            lines.AddRange(stopped.Select(j => $"  {j.Id} ({JobWord(j)}): stopped for the reboot, queued again, runs after done"));
            if (_expected.Where(e => e.Outcome == "written by the node").Select(e => Path.GetFileName(e.File)).ToList() is { Count: > 0 } wrote)
            {
                lines.Add($"  files the node wrote: {string.Join(", ", wrote)}");
            }
            return string.Join('\n', lines);
        }
    }

    /// <summary>Drops the request before the reboot and leaves maintenance mode; nothing new is started by it.</summary>
    public (string? Error, string? Way) Cancel(string who)
    {
        bool wasOn;
        List<string> unused;
        lock (_gate)
        {
            if (_requestedAt is null)
            {
                if (File.Exists(RequestFile))
                {
                    // A record this node could not read: cancel drops it, as the card about it says.
                    Forget();
                    return (null, "the unreadable reboot record is dropped; maintenance mode is as it was");
                }
                return ("no reboot was requested", null);
            }
            wasOn = _maintenanceWasOn;
            unused = [.. _expected.Where(e => e.Outcome is null && e.SessionId != _saving).Select(e => e.File)];
            _requestedAt = null;
            _rebooted = false;
            _expected = [];
            _moves.Clear();
        }
        // A session that was told and not ended works on: what it wrote goes stale, so no later session is handed it.
        foreach (var file in unused.Where(File.Exists))
        {
            MarkRead(file);
        }
        Forget();
        if (!wasOn)
        {
            SetMaintenance?.Invoke(false);
        }
        var mode = wasOn ? "Maintenance mode stays on, as it was before the request" : "Maintenance mode is off";
        state.CloseCardsAbout(Verbs.NodeTarget, $"the reboot was cancelled by {who}", ReadyKind);
        state.RaiseCard(CardBin.Handled, Kind, Verbs.NodeTarget, $"The reboot was cancelled by {who}", $"{mode}; a session that was ended starts again from its file in {folder}, and the file of one still at work is kept in its read folder.");
        return (null, wasOn ? "the reboot request is cancelled; maintenance mode stays on, as it was before it" : "the reboot request is cancelled and maintenance mode is off");
    }

    /// <summary>After the reboot: leaves maintenance mode and names each saved file on its flight, for its next session to start from.</summary>
    public (string? Error, string? Way) Done(string who)
    {
        List<Expected> saved;
        bool wasOn;
        HashSet<string> movedAway;
        lock (_gate)
        {
            movedAway = [.. _moves.Values.Where(m => m.MovedTo is not null && m.FilesNote is null).Select(m => m.Flight)];
            saved = [.. _expected];
            wasOn = _requestedAt is not null && _maintenanceWasOn;
            _requestedAt = null;
            _rebooted = false;
            _expected = [];
            _moves.Clear();
        }
        Forget();
        if (!wasOn)
        {
            SetMaintenance?.Invoke(false);
        }
        state.CloseCardsAbout(Verbs.NodeTarget, $"resumed by {who}", ReadyKind);
        foreach (var file in saved.Where(e => e.Outcome is null && HasText(e.File)))
        {
            // The machine went down before the node had looked at it.
            RebootFiles.Take(file.File);
        }
        var files = saved.Count > 0 ? saved : Directory.Exists(folder) ? [.. Directory.EnumerateFiles(folder, "*-reboot-*.md").Where(RebootFiles.IsTaken).Select(f => new Expected("", Path.GetFileName(f), FlightOf(f), f, DateTimeOffset.MinValue, "saved"))] : [];
        foreach (var file in files)
        {
            if (file.Flight is not { } flight || movedAway.Contains(flight))
            {
                continue;
            }
            if (File.Exists(file.File) && RebootFiles.Text(file.File) is null)
            {
                state.RaiseCard(CardBin.Handled, Kind, Verbs.FlightTarget(flight), $"{file.Flight} resumes without its reboot file",
                    $"{file.File} is not as it was when its session ended, so nobody is briefed from it: the next session of {file.Flight} starts from the plane and the branch. Look into the file, and tell it what it needs of that.");
                continue;
            }
            state.RaiseCard(CardBin.Handled, Kind, Verbs.FlightTarget(flight), $"{file.Flight} resumes from its reboot file",
                $"Its session's state before the reboot is in {file.File}: the next worker of {file.Flight} is briefed from it, and the file then moves to read/.");
        }
        state.RaiseCard(CardBin.Handled, Kind, Verbs.NodeTarget, $"Resumed after the reboot by {who}", $"{(wasOn ? "Maintenance mode stays on, as it was before the request" : "Maintenance mode is off")}; {files.Count} saved {(files.Count == 1 ? "state" : "states")} in {folder}.");
        return (null, $"{(wasOn ? "maintenance mode stays on, as it was before the request" : "maintenance mode is off")}; {files.Count} saved {(files.Count == 1 ? "state is" : "states are")} named on their flights");
    }

    /// <summary>
    /// As the node starts: a request read back from disk goes on (maintenance mode on, the hold standing, nobody told twice); a record that could
    /// not be read is said on one card, and ends nothing by itself.
    /// </summary>
    public void Resume()
    {
        if (_unreadable is { } why)
        {
            _unreadable = null;
            state.RaiseCard(CardBin.Handled, Kind, Verbs.NodeTarget, "A reboot request could not be read back", $"{RequestFile} was left by a request made before the node restarted, and reads {why}. "
                + "The node ends nothing by itself: maintenance mode stays as it is. Look at the file, then pilot node reboot cancel or done, or request again.");
        }
        SayUnlisted();
        if (Requested)
        {
            SetMaintenance?.Invoke(true);
        }
    }

    // What stood unread in the folder before the node kept a list, and is not of the request that stands (those are taken in at Load, at the next look or at done), is handed to nobody: said once, with the names,
    // as a person can still look into them.
    private void SayUnlisted()
    {
        if (!_firstList || !Directory.Exists(folder))
        {
            return;
        }
        _firstList = false;
        var asked = Sessions.Select(s => Path.GetFileName(s.File)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var left = Directory.EnumerateFiles(folder, "*-reboot-*.md").Where(f => !asked.Contains(Path.GetFileName(f)) && !RebootFiles.IsTaken(f) && HasText(f)).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToList();
        if (left.Count > 0)
        {
            state.RaiseCard(CardBin.Handled, Kind, Verbs.NodeTarget, $"{left.Count} saved {(left.Count == 1 ? "state is" : "states are")} handed to nobody",
                $"Unread in {folder} from before this release, which hands on only what it noted as it came in: {string.Join(", ", left.Take(20))}{(left.Count > 20 ? ", …" : "")}. The next session of each starts from its plane and its branch. "
                + "Look into the files, and tell a session what it needs of them.");
        }
        RebootFiles.Begin(folder);
    }

    /// <summary>Where the request is kept: <c>request.json</c> in the reboot folder.</summary>
    public string RequestFile => Path.Combine(folder, "request.json");

    // Reads the record a node before this one left: what was asked, when, whom, and how each session stands.
    private void Load()
    {
        try
        {
            if (!File.Exists(RequestFile))
            {
                return;
            }
            var record = JsonSerializer.Deserialize(File.ReadAllText(RequestFile), PilotJsonContext.Default.RebootRequestRecord);
            if (record?.At is not { } at)
            {
                _unreadable = "no time of request";
                return;
            }
            lock (_gate)
            {
                _requestedAt = at;
                _why = record.Why ?? "";
                _by = record.By ?? "";
                _maintenanceWasOn = record.MaintenanceWasOn ?? false;
                _expected = [.. (record.Told ?? []).Select(t => new Expected(t.SessionId ?? "", t.Name ?? "", t.Flight, t.File ?? "", t.ToldAt ?? at - Bound, t.Outcome, t.Work))];
                foreach (var saved in _expected.Where(e => e is { Outcome: not null, File.Length: > 0 } && !RebootFiles.IsTaken(e.File) && HasText(e.File)))
                {
                    // Saved under a release that kept no list of them.
                    RebootFiles.Take(saved.File);
                }
                _moves.Clear();
                foreach (var m in record.Moves ?? [])
                {
                    if (m.Flight is { Length: > 0 } flight)
                    {
                        _moves[flight] = new RebootMoveOutcome(flight, m.To, m.Stays ?? (m.To is null ? "it stayed" : null), m.Unknown == true, m.FilesNote);
                    }
                }
            }
            hold?.Set(at);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            _unreadable = ex.Message.ReplaceLineEndings(" ");
        }
    }

    // Writes the request as it stands, whole and atomically, at every change.
    private void Save()
    {
        lock (_record)
        {
            SaveOne();
        }
    }

    private void SaveOne()
    {
        RebootRequestRecord record;
        lock (_gate)
        {
            if (_requestedAt is not { } at)
            {
                return;
            }
            record = new RebootRequestRecord
            {
                At = at, By = _by, Why = _why, MaintenanceWasOn = _maintenanceWasOn,
                Told = [.. _expected.Select(e => new RebootToldRecord { SessionId = e.SessionId, Name = e.Name, Flight = e.Flight, File = e.File, ToldAt = e.ToldAt, Outcome = e.Outcome, Work = e.Work })],
                Moves = [.. _moves.Values.Select(m => new RebootMoveRecord { Flight = m.Flight, To = m.MovedTo, Stays = m.Stays, Unknown = m.Unknown ? true : null, FilesNote = m.FilesNote })],
            };
        }
        try
        {
            Directory.CreateDirectory(folder);
            var temp = RequestFile + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(record, PilotJsonContext.Default.RebootRequestRecord));
            AtomicFile.Replace(temp, RequestFile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The request stands in memory; the next change writes it again.
        }
    }

    // Cancel and done: the record goes, and so does the hold every start asks.
    private void Forget()
    {
        hold?.Set(null);
        Lifted?.Invoke();
        try
        {
            lock (_record)
            {
                File.Delete(RequestFile);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Left behind: the next node reads it as a request, so a failed delete is said by the file still being there.
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        Resume();
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(Tick, time, stoppingToken);
                await TickAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
            {
                // A file that could not be read or written now, or a call that gave up on its own time limit, is tried at the next tick.
                await Error.WriteLineAsync($"reboot prep: one tick failed, trying again next time: {ex.Message}");
            }
        }
    }

    private void RaiseReady()
    {
        if (state.Cards(openOnly: true).Any(c => c.Kind == ReadyKind))
        {
            return;
        }
        // In the panel, as the owner asked ("we show a message in the panel that reboot is ready"): nothing to press but the reboot itself.
        state.RaiseCard(CardBin.ForYou, ReadyKind, Verbs.NodeTarget, "Ready to reboot: every session's state is saved", "The Home and Flights pages list the sessions and what stays.",
            [new CardChoice { Label = "Cancel reboot", Verb = Verbs.Reboot, Target = Verbs.NodeTarget, Args = ["cancel"] }],
            summary: "Reboot the machine now; once it is back, run mcp__pilot__node_reboot_done and each flight resumes from its file.");
    }

    private void RaiseRebooted()
    {
        if (state.Cards(openOnly: true).Any(c => c.Kind == ReadyKind && c.Title.StartsWith("The machine rebooted", StringComparison.Ordinal)))
        {
            return;
        }
        state.CloseCardsAbout(Verbs.NodeTarget, "the machine rebooted", ReadyKind);
        // The machine rebooted: the one thing left to press is Resume, which is done.
        state.RaiseCard(CardBin.ForYou, ReadyKind, Verbs.NodeTarget, "The machine rebooted: resume the saved sessions", "The Home and Flights pages say who was saved.",
            [new CardChoice { Label = "Resume sessions", Verb = Verbs.Reboot, Target = Verbs.NodeTarget, Args = ["done"] }],
            summary: "The machine booted after the reboot request. Resume leaves maintenance mode, and each saved session starts again from its file.");
    }

    // The background sessions the node started that are live now: workers, validators, planners, reviewers, fixers and the watchtower.
    private IEnumerable<SessionRow> LiveNodeSessions() =>
        state.Sessions().Where(s => !s.Archived && s.Kind == SessionKind.Background && s.State is SessionState.Working or SessionState.Waiting or SessionState.Idle
            && (s.Role != SessionRole.AdHoc || s.StartReason is not null));

    /// <summary>
    /// The file a session writes, <c>&lt;key&gt;-reboot-&lt;stamp&gt;.md</c>, where <see cref="KeyOf"/> gives every live session a key of its own: the session
    /// at work on a flight keeps the issue's name (<c>flight-&lt;code&gt;-reboot-…</c>), any other of that flight adds its role; a PR's reviewer or fixer
    /// writes <c>pr-&lt;repo&gt;-&lt;n&gt;-reboot-…</c> (with its role when both live), the watchtower <c>watchtower-reboot-…</c>.
    /// </summary>
    internal static string FileName(SessionRow row, string stamp, IReadOnlyList<SessionRow>? live = null) => $"{KeyOf(row, live ?? [row])}-reboot-{stamp}.md";

    private static string Safe(string text) => string.Concat(text.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '-'));

    // What a session is, as its file's key says it: validator, planner, reviewer, fixer, worker, or its role's name.
    private static string RoleWord(SessionRow row) =>
        row.StartReason == SessionStartReasons.LegValidator ? "validator"
        : row.StartReason == SessionStartReasons.LegTicker ? "ticker"
        : row.StartReason == SessionStartReasons.Planner ? "planner"
        : row.StartReason == SessionStartReasons.FlightReview ? "reviewer"
        : row.StartReason == SessionStartReasons.PrReview ? "reviewer"
        : row.StartReason == SessionStartReasons.PrFix ? "fixer"
        : row.Role.ToString().ToLowerInvariant();

    private static bool IsWorkerOf(SessionRow row) => row.Role == SessionRole.Worker && row.StartReason != SessionStartReasons.LegValidator && row.StartReason != SessionStartReasons.LegTicker;

    /// <summary>The key a session's file is named by: unique among <paramref name="live"/> (two sessions never share a file, so neither is overwritten).</summary>
    internal static string KeyOf(SessionRow row, IReadOnlyList<SessionRow> live)
    {
        if (row.Role == SessionRole.Watchtower)
        {
            return "watchtower";
        }
        string key;
        if (row.Flight is { Length: > 0 } flight)
        {
            // The session at work on the flight (its worker, the one that flies a leg) keeps the issue's name; any other adds its role.
            var primary = live.Where(s => s.Flight == flight && IsWorkerOf(s)).OrderBy(s => s.State == SessionState.Working ? 0 : 1).ThenBy(s => s.Id, StringComparer.Ordinal).FirstOrDefault();
            key = primary is not null && primary.Id == row.Id ? $"flight-{flight}" : $"flight-{flight}-{RoleWord(row)}";
        }
        else if (row.Pr is { } pr && row.Repo is { Length: > 0 } repo)
        {
            var both = live.Any(s => s.Id != row.Id && s.Pr == pr && s.Repo == repo);
            key = $"pr-{Safe(repo)}-{pr.ToString(CultureInfo.InvariantCulture)}{(both ? "-" + RoleWord(row) : "")}";
        }
        else
        {
            key = Safe(row.Name);
        }
        // Still shared (two validators, two names of one role): the row id tells them apart.
        return live.Any(s => s.Id != row.Id && s.Id.CompareTo(row.Id) < 0 && KeyOfBase(s, live) == key) ? $"{key}-{Safe(row.Id)}" : key;
    }

    private static string KeyOfBase(SessionRow row, IReadOnlyList<SessionRow> live) => row.Role == SessionRole.Watchtower ? "watchtower" : row.Flight is { Length: > 0 } f
        ? (live.Where(s => s.Flight == f && IsWorkerOf(s)).OrderBy(s => s.State == SessionState.Working ? 0 : 1).ThenBy(s => s.Id, StringComparer.Ordinal).FirstOrDefault() is { } p && p.Id == row.Id ? $"flight-{f}" : $"flight-{f}-{RoleWord(row)}")
        : row.Pr is { } pr && row.Repo is { Length: > 0 } repo ? $"pr-{Safe(repo)}-{pr.ToString(CultureInfo.InvariantCulture)}{(live.Any(s => s.Id != row.Id && s.Pr == pr && s.Repo == repo) ? "-" + RoleWord(row) : "")}" : Safe(row.Name);

    /// <summary>Where the reboot files are kept: <c>&lt;data&gt;/reboot</c>.</summary>
    public static string FolderIn(string dataFolder) => Path.Combine(dataFolder, "reboot");

    /// <summary>The longest part of a reboot file a brief carries: a session's four parts fit many times over.</summary>
    public const int MaxBriefText = 8_000;

    /// <summary>
    /// The newest reboot file of flight <paramref name="code"/> not yet handed to a session, with its text (cut at <see cref="MaxBriefText"/>);
    /// null when there is none. Its next worker's brief carries the text and names the file, so the session starts where the one before
    /// the reboot stopped (#916); <see cref="MarkRead"/> then moves it to <c>read/</c>, so it is handed on once.
    /// </summary>
    public static (string File, string Text)? FileFor(string folder, string code) => FileForKey(folder, $"flight-{code}");

    /// <summary>
    /// The newest unread file of the session keyed <paramref name="key"/> (<c>flight-PIL916</c>, <c>flight-PIL916-planner</c>, <c>pr-pilot-12-fixer</c>,
    /// <c>watchtower</c>), with its text cut at <see cref="MaxBriefText"/>; null when there is none. A file of the old name (<c>flight-&lt;code&gt;-reboot-…</c>)
    /// is the same key, so a file an older node wrote is still read. One that the node did not take in, or that was changed since, is handed to nobody (<see cref="RebootFiles"/>).
    /// </summary>
    public static (string File, string Text)? FileForKey(string folder, string key)
    {
        try
        {
            if (!Directory.Exists(folder))
            {
                return null;
            }
            var newest = Directory.EnumerateFiles(folder, $"{key}-reboot-*.md").Where(f => string.Equals(KeyOfFile(f), key, StringComparison.OrdinalIgnoreCase) && RebootFiles.IsTaken(f))
                .OrderByDescending(f => Path.GetFileName(f), StringComparer.Ordinal).FirstOrDefault();
            // Never an older one in its place: what that says is no longer so.
            if (newest is null || RebootFiles.Text(newest) is not { } text)
            {
                return null;
            }
            return (newest, text.Length > MaxBriefText ? text[..MaxBriefText] + "\n(cut: the rest is in the file)" : text);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The keys of the flight's PR sessions are named by the PR: <c>pr-&lt;repo&gt;-&lt;n&gt;</c>, plus the role when both a reviewer and a fixer live.</summary>
    public static string PrKey(string repo, int number, string? role = null) =>
        $"pr-{Safe(repo)}-{number.ToString(CultureInfo.InvariantCulture)}{(role is { Length: > 0 } ? "-" + role : "")}";

    /// <summary>The key of a flight's session: no role for the session at work on it, else its role.</summary>
    public static string FlightKey(string code, string? role = null) => role is { Length: > 0 } ? $"flight-{code}-{role}" : $"flight-{code}";

    /// <summary>Where <see cref="MarkRead"/> moves a reboot file: <c>read/</c> beside it.</summary>
    public static string ReadPathOf(string file) => Path.Combine(Path.GetDirectoryName(file) ?? "", "read", Path.GetFileName(file));

    /// <summary>
    /// Moves a reboot file handed to a session to <c>read/</c>, with every older one of the same flight (an earlier reboot's, which the
    /// newer supersedes and no later brief may carry as current), so none is handed on again; a file that cannot be moved stays.
    /// </summary>
    public static void MarkRead(string file)
    {
        var folder = Path.GetDirectoryName(file) ?? "";
        var name = Path.GetFileName(file);
        var key = KeyOfFile(file);
        var older = key is not null && Directory.Exists(folder)
            ? Directory.EnumerateFiles(folder, $"{key}-reboot-*.md").Where(f => string.Equals(KeyOfFile(f), key, StringComparison.OrdinalIgnoreCase)
                && StringComparer.Ordinal.Compare(Path.GetFileName(f), name) < 0).ToList()
            : [];
        foreach (var each in older.Prepend(file))
        {
            try
            {
                var to = ReadPathOf(each);
                Directory.CreateDirectory(PathFolder.Of(to));
                AtomicFile.Replace(each, to);
                RebootFiles.Forget(each);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Left in place (or moved already by a leg started at the same time): the next brief carries it again, which is better than none.
            }
        }
    }

    /// <summary>The request's first status line for <c>pilot status</c>; null with no request.</summary>
    public string? Headline => Row()?.Headline;

    /// <summary>The request's time as the files name it: <c>20261109-1912</c>, local time.</summary>
    internal static string Stamp(DateTimeOffset at) => at.ToLocalTime().ToString("yyyyMMdd-HHmm", CultureInfo.InvariantCulture);

    // The key a file name carries: everything before "-reboot-<stamp>.md".
    private static string? KeyOfFile(string path) =>
        Path.GetFileName(path) is var name && name.LastIndexOf("-reboot-", StringComparison.Ordinal) is > 0 and var end ? name[..end] : null;

    /// <summary>Whether <paramref name="name"/> is a file name of a session of flight <paramref name="code"/>, as <see cref="FileName"/> makes one: a plain name, and no other flight's (<c>TIA1</c> is not <c>TIA10</c>).</summary>
    internal static bool IsFileOf(string name, string code) =>
        name.EndsWith(".md", StringComparison.Ordinal) && name.All(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.')
        && KeyOfFile(name) is { } key && (key == FlightKey(code) || key.StartsWith(FlightKey(code) + "-", StringComparison.Ordinal));

    // The flight a file belongs to: flight-<code>-reboot-… and flight-<code>-<role>-reboot-…; null for any other file.
    private static string? FlightOf(string path) =>
        KeyOfFile(path) is { } key && key.StartsWith("flight-", StringComparison.Ordinal) ? key[7..].Split('-')[0] : null;

    /// <summary>What a session is told: commit and push first, then the file and what it says, then end the turn.</summary>
    internal static string Tell(DateTimeOffset at, string why, string file) =>
        $"The node is preparing to reboot the machine (asked {at.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture)}{(why.Length > 0 ? $": {why}" : "")}). "
        + "Stop where you are. First commit and push what you can: unpushed work is lost work. "
        + $"Then write {file} with four parts: what you were doing and where you stopped; what is committed and pushed, and what is not; "
        + "what you were waiting on; the exact next step. Then end your turn: the node ends this session once the file is in.";

    // The file the node writes for a session that did not answer: what the node itself knows of it.
    private string NodeWritten(Expected expected, DateTimeOffset now, string? work)
    {
        var text = new StringBuilder();
        text.AppendLine($"# {expected.Name}: state before the reboot, written by the node");
        text.AppendLine();
        text.AppendLine($"The session did not write its own file within {Bound.TotalMinutes:0} minutes of being told ({now.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}), so this is what the node knows.");
        if (expected.Flight is { } code && state.Flights().FirstOrDefault(f => f.Code == code) is { } flight)
        {
            text.AppendLine();
            text.AppendLine($"- Flight {flight.Code}: {flight.Title}, {flight.State.ToString().ToLowerInvariant()}, branch {flight.Branch}, plane {flight.Worktree}");
            foreach (var leg in state.Legs(code).OrderBy(l => l.Order))
            {
                var done = leg.Checklist.Count(i => i.Done);
                text.AppendLine($"- Leg {leg.Name}: {leg.State.ToString().ToLowerInvariant()}, {done}/{leg.Checklist.Length} steps{(leg.Worker == expected.Name ? " (this session's leg)" : "")}");
                if (leg.Worker == expected.Name && leg.Report is { Length: > 0 } report)
                {
                    text.AppendLine($"  - Its last report: {report.ReplaceLineEndings(" ")}");
                }
            }
            text.AppendLine();
            text.AppendLine("Next step: the next session of this flight checks the plane for uncommitted or unpushed work first, then carries on the leg that was flying.");
        }
        if (work is not null)
        {
            text.AppendLine();
            text.AppendLine($"Node check of the session's folder: {work}.");
        }
        return text.ToString();
    }
}
