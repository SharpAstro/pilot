using System.Text;
using System.Text.Json;
using Pilot.Contracts;
using Pilot.Node.Sessions;

namespace Pilot.Node.Flights;

/// <summary>
/// The node's answer to a Stop hook: a session ending its turn in a flight's plane with files not committed there is
/// told to commit them, revert them (a scratch edit to a tracked file) or delete them (an untracked scratch file), and carries on, once per turn; a second stop is let through and rings, so a
/// session that will not commit cannot loop.
/// The files are charged to the flying leg's own worker: another session of the plane (a Done leg's) stopping while the flying
/// leg has a live worker or a queued or running job is let through with no nudge and no ring (#1392).
/// The flying leg's own worker or ticker stopping while a job of that leg is live is let through too, and an open card is left
/// as it is, even when the plane is clean, until the next stop after the job ends (#1533).
/// So is one whose job of that leg ended during the session's current turn (since its previous stop) with the end relayed to it or still to be told:
/// that tell starts its next turn (#1705).
/// So is one with a Claude Code background task of its own (a run_in_background Bash or PowerShell, a Monitor) that its transcript shows
/// started and not ended, within the task's bound: it is waiting on its own timer, and the task's end wakes it (#1834).
/// The ring offers 'Tell it to commit', 'Tell it to revert them' too when every file is a tracked modification, and 'Tell it to delete them'
/// instead when every file is untracked.
/// A clean plane whose HEAD holds commits not on origin/&lt;flight branch&gt; gets the same once-then-ring treatment (kind <see cref="UnpushedKind"/>),
/// but only for a branch pushed before (its tracking ref exists: before the first push, unpushed commits are normal) and never
/// for a leg on 'leg wait', and never for the flying leg's own current worker or ticker: its finish pushes the commits, and LegWatch's idle
/// ladder (IdleGrace, its nudges, worker-idle) catches a worker that stopped without finishing (#1834). The node pushes when the leg finishes. With no leg flying and every leg done, a node-started session
/// (a worker, validator, ticker or planner) is never nudged or rung for: the node's open-PR step or its review start pushes (pilot #2024).
/// Nothing is left behind starts here, before a leg finishes or a flight lands.
/// </summary>
/// <remarks>
/// Only a plane the node flies counts: Claude Code makes its own worktrees under <c>.claude/worktrees</c> too, and a
/// session in one of those is none of the node's business. Every other session, and a hook it cannot read, gets no
/// answer, which lets the stop through.
/// </remarks>
public sealed class StopGate(NodeState state, Planes planes, TimeProvider? time = null, BackgroundTaskBook? background = null)
{
    /// <summary>
    /// Whether the node opens a flight's PR itself (<c>LegCommander.OpensPrItself</c>, pilot #2024): false when unset. A session the node
    /// did not start is let through when it is true, since the node's open-PR step pushes.
    /// </summary>
    public Func<string, bool> OpensPrItself { get; init; } = _ => false;

    /// <summary>The newest unpushed commit each session (its row id, else the hook's session id) was rung for, per flight: a later stop at the same commits is let through (pilot #2024).</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(string Session, string Flight), string> _rungAt = new();

    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>The gate's own start: the turn start of a session whose previous stop it never saw, so an older tell never counts (#1705).</summary>
    private readonly DateTimeOffset _started = (time ?? TimeProvider.System).GetUtcNow();

    /// <summary>When the gate last saw a Stop for each session row id: the start of that session's current turn (#1705).</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> _lastStop = new(StringComparer.Ordinal);

    /// <summary>The ring raised when a session stops a second time with the files still there.</summary>
    public const string Kind = "stopped-uncommitted";

    /// <summary>The ring raised when a session stops a second time with commits not on origin's copy of the flight branch.</summary>
    public const string UnpushedKind = "stopped-unpushed";

    /// <summary>The hold's reason when files are not committed (#1834).</summary>
    public const string FilesNotCommitted = "files not committed";

    /// <summary>The hold's reason when commits are not pushed (#1834).</summary>
    public const string CommitsNotPushed = "commits not pushed";

    /// <summary>A Stop decision (the JSON for Claude Code, null to let the stop through) and, when held, why.</summary>
    public readonly record struct StopHold(string? Decision, string? Reason)
    {
        public static StopHold None => default;
    }

    /// <summary>
    /// The Stop decision for <paramref name="hook"/>, as Claude Code reads it on stdout
    /// (<c>{"decision":"block","reason":…}</c>), or null to let the stop through.
    /// </summary>
    public async Task<string?> DecideAsync(JsonElement hook, CancellationToken cancellationToken) =>
        (await DecideWithHoldAsync(hook, cancellationToken)).Decision;

    /// <summary>
    /// <see cref="DecideAsync"/>'s answer with the reason of the hold when the stop is held: <see cref="FilesNotCommitted"/> or
    /// <see cref="CommitsNotPushed"/>, null when the stop is let through (a ring is a let-through) (#1834).
    /// </summary>
    public async Task<StopHold> DecideWithHoldAsync(JsonElement hook, CancellationToken cancellationToken)
    {
        if (hook.ValueKind != JsonValueKind.Object
            || ClaudeAgentsJson.Text(hook, "hook_event_name") != "Stop"
            || ClaudeAgentsJson.Text(hook, "session_id") is not { Length: > 0 } sessionId
            || ClaudeAgentsJson.Text(hook, "cwd") is not { Length: > 0 } cwd
            // A subagent's stop is its parent's business, as in HookBook.
            || ClaudeAgentsJson.Text(hook, "agent_id") is { Length: > 0 }
            || PlaneAt(state, cwd) is not { } flight)
        {
            return StopHold.None;
        }

        // The files are charged to the flying leg's worker. A session that is not it (a Done leg's worker, a redone leg's old one)
        // stopping while that leg's work is live is not told to commit it, and rings nothing: the work is in progress (#1392).
        var turnStart = NoteStop(flight, sessionId);
        if (IsBystander(flight, sessionId))
        {
            return StopHold.None;
        }

        // The flying leg's own worker or ticker stopping while a job of that leg is queued or running: the dirty plane is that job's
        // edit in progress (a mutation test, say), and the job's end wakes the session. No nudge, no card, and an open card is neither
        // closed nor rung again; the next stop after the job ends is checked as before (#1533).
        // So is a job of the leg that ended during this turn and whose end is relayed to the session or still to be told: that tell
        // starts the next turn, as a running job's end would (#1705). The turn began at the session's previous stop.
        // So is a background task of the session's own (a run_in_background timer) that its transcript shows started and not ended: its end
        // wakes the session (#1834).
        if (IsOwnerOfLiveWork(flight, sessionId, turnStart))
        {
            return StopHold.None;
        }

        var files = await planes.UncommittedFilesAsync(flight.Worktree, cancellationToken);
        var uncommitted = Planes.Describe(files);
        var subject = Subject(flight);
        if (uncommitted is null)
        {
            state.CloseCardsAbout(subject, "committed", Kind);
            var unpushed = await DecideUnpushedAsync(flight, sessionId, subject, hook, cancellationToken);
            return unpushed is null ? StopHold.None : new StopHold(unpushed, CommitsNotPushed);
        }

        // Real work is committed. A file the session made only to look (a scratch test or capture) is deleted by the session
        // itself, on this nudge or a button a person pressed, and named in its report: the node never removes a file.
        var scratch = files.Where(l => l.StartsWith("??", StringComparison.Ordinal)).Select(Name).Where(IsLikelyScratch).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var likely = scratch.Count > 0 ? $" {string.Join(", ", scratch)} looks like scratch." : "";
        var reason = $"{uncommitted} in {flight.Worktree}: Commit real work; a scratch edit to a tracked file is reverted with git restore --staged --worktree <file> (clears staged and unstaged edits alike; never deleted: that removes the source file); an untracked scratch file you made (a look-only test or capture) is deleted. Check git status is clean after.{likely} A file that is not work but must stay goes in .gitignore. Nothing is left behind in a plane.";
        // Claude Code sets stop_hook_active on a stop that a Stop hook already sent back to work: told once this turn.
        if (hook.TryGetProperty("stop_hook_active", out var active) && active.ValueKind == JsonValueKind.True)
        {
            var choices = new List<CardChoice> { new() { Label = "Tell it to commit", Verb = Verbs.Say, Target = Verbs.SessionTarget(sessionId), Args = [reason] } };
            if (files.Count > 0 && files.All(IsTrackedModification))
            {
                // Space-joined, each path one shell argument, so the instruction pasted literally is a valid command.
                var named = string.Join(" ", files.Select(Planes.PorcelainPath).Distinct(StringComparer.Ordinal).Select(ShellArg));
                choices.Add(new CardChoice { Label = "Tell it to revert them", Verb = Verbs.Say, Target = Verbs.SessionTarget(sessionId),
                    Args = [$"Revert these scratch edits in {flight.Worktree} with git restore --staged --worktree {named}. Then check git status is clean, and say so in your report."], Consequence = ChoiceConsequences.RevertLine });
            }
            else if (files.Count > 0 && files.All(l => l.StartsWith("??", StringComparison.Ordinal)))
            {
                // Paths from the plane's root, so a name that exists in two folders is not ambiguous.
                var named = string.Join(", ", files.Select(Planes.PorcelainPath).Distinct(StringComparer.Ordinal));
                choices.Add(new CardChoice { Label = "Tell it to delete them", Verb = Verbs.Say, Target = Verbs.SessionTarget(sessionId),
                    Args = [$"Delete these untracked files from {flight.Worktree}: {named}. Then check git status is clean, and say so in your report."], Consequence = ChoiceConsequences.DeleteLine });
            }
            state.RaiseCard(CardBin.Ring, Kind, subject, $"{flight.Code}: a session stopped with {uncommitted}", $"it was told once to commit, revert or delete them and stopped again, so the node will not tell it a third time by itself",
                choices,
                summary: Summary(flight.Code, files));
            return StopHold.None;
        }
        return new StopHold(Decision(reason), FilesNotCommitted);
    }

    /// <summary>
    /// The plane is clean: commits on its HEAD that origin's copy of the branch lacks are nudged once and rung on the second stop.
    /// A branch never pushed, a leg on 'leg wait' and a plane with every commit up say nothing (the last closes the open ring).
    /// The flying leg's own current worker or ticker is told nothing and rung for nothing, and an open card is left as it is (a push still
    /// closes it): the leg's finish pushes the commits, and LegWatch's idle ladder catches a worker that stopped without finishing (#1834).
    /// A session the node has no row for or a non-current session keeps the nudge then ring, once per newest unpushed commit; with no leg flying, a node-started session is let through and any other only when the node will not open the PR itself (pilot #2024).
    /// </summary>
    private async Task<string?> DecideUnpushedAsync(FlightRow flight, string sessionId, string subject, JsonElement hook, CancellationToken cancellationToken)
    {
        // A leg waiting on a file ends its turn on purpose; its commits go up when it finishes.
        if (state.Legs(flight.Code).FirstOrDefault(l => l.State == LegState.Flying) is { Wait: not null })
        {
            return null;
        }
        // Said only where a push is the next step: a flying leg finishes, or every leg is done and mcp__pilot__flight_pr pushes. A failed or
        // otherwise open leg cannot push, so a nudge would be one the session cannot act on.
        var legs = state.Legs(flight.Code);
        if (!legs.Any(l => l.State == LegState.Flying) && VerbPreconditions.OpenPr(flight, legs) is not null)
        {
            return null;
        }
        var unpushed = await planes.UnpushedAsync(flight.Worktree, flight.Branch, cancellationToken);
        if (unpushed is null)
        {
            return null;
        }
        if (unpushed.Count == 0)
        {
            state.CloseCardsAbout(subject, "pushed", UnpushedKind);
            return null;
        }
        // The flying leg's own worker or ticker is neither nudged nor rung for: its finish pushes (#1834). An open card stays until a push closes it.
        if (Lookup(flight, sessionId) is var (_, ownRow, ownCurrent) && ownCurrent.Contains(ownRow.Id, StringComparer.Ordinal))
        {
            return null;
        }
        var flying = state.Legs(flight.Code).Any(l => l.State == LegState.Flying);
        var row = KnownRow(sessionId);
        var rungKey = (row?.Id ?? sessionId, flight.Code);
        var newest = unpushed[0];
        if (!flying)
        {
            // Every leg is done. A session the node started for this flight is never told to push or run flight_pr (PILOT.md forbids both):
            // the node's own open-PR step, or its review start at an unread head, pushes. Any other session is let through while the node opens the PR.
            if (NodeStartedFor(row, flight.Code) || OpensPrItself(flight.Code))
            {
                return null;
            }
        }
        // One ring per answer: a session already rung at these commits is let through, and its open card stays until a push closes it.
        if (_rungAt.TryGetValue(rungKey, out var rungFor) && rungFor == newest)
        {
            return null;
        }
        var count = $"{unpushed.Count} commit{(unpushed.Count == 1 ? "" : "s")}";
        var way = flying
            ? "Finish the leg ('pilot leg finish done ...'), on which the node pushes the branch"
            : $"No leg is flying, so run mcp__pilot__flight_pr {flight.Code}, which pushes the branch";
        var reason = $"{count} in {flight.Worktree} not on origin/{flight.Branch} ({string.Join("; ", unpushed.Take(3))}{(unpushed.Count > 3 ? "; ..." : "")}). {way}; never a bare git push.";
        if (hook.TryGetProperty("stop_hook_active", out var active) && active.ValueKind == JsonValueKind.True)
        {
            PruneRung();
            _rungAt[rungKey] = newest;
            state.RaiseCard(CardBin.Ring, UnpushedKind, subject, $"{flight.Code}: a session stopped with {count} not on origin/{flight.Branch}",
                "it was told once and stopped again, so the node will not tell it a third time by itself",
                [new CardChoice { Label = "Tell it once more", Verb = Verbs.Say, Target = Verbs.SessionTarget(sessionId), Args = [reason] }],
                summary: $"A session of {flight.Code} was told once that {count} {(unpushed.Count == 1 ? "is" : "are")} not on origin and stopped again. It can be told once more; the commits stay in the plane until a push (the node's or a person's) puts them up.");
            return null;
        }
        return Decision(reason);
    }

    /// <summary>Drops the entries of sessions whose row ended and of flights that landed, so the map stays bounded as <see cref="_lastStop"/> does (a session with no row has none to end: its entry goes with its flight).</summary>
    private void PruneRung()
    {
        var ended = state.Sessions().Where(s => s.State == SessionState.Ended).SelectMany(s => new[] { s.Id, s.SessionId }).ToHashSet(StringComparer.Ordinal);
        foreach (var key in _rungAt.Keys.Where(k => ended.Contains(k.Session) || state.Flights().All(f => f.Code != k.Flight || f.State == FlightState.Landed)).ToList())
        {
            _rungAt.TryRemove(key, out _);
        }
    }

    /// <summary>The session's row by the hook's id, its row id or an earlier id; null when the node has none.</summary>
    private SessionRow? KnownRow(string sessionId) => state.Sessions().FirstOrDefault(s => s.SessionId == sessionId || s.Id == sessionId
        || (s.EarlierSessionIds?.Contains(sessionId, StringComparer.Ordinal) ?? false));

    /// <summary>Whether the row is a session the node started for the flight: a worker, validator or ticker of a leg, or its planner (a row naming the flight with a leg or the planner role).</summary>
    private static bool NodeStartedFor(SessionRow? row, string flight) =>
        row is { Flight: { } f } && f == flight && (row.Leg is not null || row.Role == SessionRole.Planner);

    /// <summary>
    /// Whether <paramref name="sessionId"/> is a known session that is not the flying leg's current worker or ticker, while that leg has a
    /// live worker or ticker session or a queued or running job: the dirty files are that live work's, not this session's. A session the
    /// node has no row for, or a plane with no flying leg or no live work, is not one (today's behaviour).
    /// </summary>
    private bool IsBystander(FlightRow flight, string sessionId)
    {
        if (Lookup(flight, sessionId) is not var (leg, row, current))
        {
            return false;
        }
        if (current.Contains(row.Id, StringComparer.Ordinal))
        {
            return false;
        }
        var liveWorker = state.Sessions().Any(s => s.State is SessionState.Working or SessionState.Waiting or SessionState.Idle
            && s.Id != row.Id && current.Contains(s.Id, StringComparer.Ordinal));
        return liveWorker || HasLiveJob(state, flight.Code, leg.Name);
    }

    /// <summary>Whether a job of this leg is queued or running: the one test for 'this leg has live work' (#1392, #1533).</summary>
    internal static bool HasLiveJob(NodeState state, string flight, string leg) =>
        state.Jobs().Any(j => j.Flight == flight && j.Leg == leg && j.State is JobState.Queued or JobState.Running);

    /// <summary>
    /// Whether the session is the flying leg's current worker or ticker and a job of that leg is live (#1533) or has a tell pending
    /// that will start its next turn (#1705).
    /// </summary>
    private bool IsOwnerOfLiveWork(FlightRow flight, string sessionId, DateTimeOffset turnStart)
    {
        return Lookup(flight, sessionId) is var (leg, row, current)
            && current.Contains(row.Id, StringComparer.Ordinal)
            && (HasLiveJob(state, flight.Code, leg.Name) || HasPendingTell(state, flight.Code, leg.Name, row.Id, turnStart)
                || HasBackgroundTask(row, sessionId));
    }

    /// <summary>Whether the session (by the hook's id, its row's id or an earlier one) has a Claude Code background task running (#1834).</summary>
    private bool HasBackgroundTask(SessionRow row, string sessionId) =>
        background is not null
        && new[] { sessionId, row.SessionId }.Concat(row.EarlierSessionIds ?? []).OfType<string>().Where(id => id.Length > 0).Distinct(StringComparer.Ordinal)
            .Any(id => background.Running(id).Count > 0);

    /// <summary>
    /// Whether a job of this leg ended after <paramref name="turnStart"/> and its end is relayed to session row <paramref name="rowId"/> or still
    /// to be told to it (or its replacement): the tell starts the session's next turn. A Check job has no owner and is no tell (#1705).
    /// The turn start is the previous Stop, so the idle gap after it counts as this turn; a job that ends in that gap and is relayed lets one more
    /// stop through. That is accepted: an idle worker is resumed (ToldWay 'resumed', no tell here), so it is narrow.
    /// </summary>
    internal static bool HasPendingTell(NodeState state, string flight, string leg, string rowId, DateTimeOffset turnStart) =>
        state.Jobs().Any(j => j.Flight == flight && j.Leg == leg && j.Kind != JobKind.Check
            && j.State is not (JobState.Queued or JobState.Running)
            && j.EndedAt is { } ended && ended > turnStart
            && ((j.Owner == rowId && (!j.Told || j.ToldWay == SayWays.Relayed))
                || j.ToldWay == "replaced-to " + rowId));

    /// <summary>
    /// The start of the session's current turn: when the gate saw its previous Stop, else the gate's own start. Records this stop, on every path
    /// once the row is found, and drops entries of rows that ended or are gone, so the map stays bounded.
    /// </summary>
    private DateTimeOffset NoteStop(FlightRow flight, string sessionId)
    {
        if (Lookup(flight, sessionId) is not var (_, row, _))
        {
            return _started;
        }
        var turnStart = _lastStop.TryGetValue(row.Id, out var previous) ? previous : _started;
        _lastStop[row.Id] = _time.GetUtcNow();
        var live = state.Sessions().Where(s => s.State != SessionState.Ended).Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var id in _lastStop.Keys.Where(id => !live.Contains(id)).ToList())
        {
            _lastStop.TryRemove(id, out _);
        }
        background?.Retain(state.Sessions().Where(s => s.State != SessionState.Ended)
            .SelectMany(s => new[] { s.SessionId }.Concat(s.EarlierSessionIds ?? [])).OfType<string>().Where(id => id.Length > 0).ToHashSet(StringComparer.Ordinal));
        return turnStart;
    }

    /// <summary>
    /// The flying leg, the session's row and the leg's current worker and ticker ids, or null when the plane has no flying leg or the
    /// node has no row for the session: the one lookup behind <see cref="IsBystander"/> and <see cref="IsOwnerOfLiveWork"/>.
    /// </summary>
    private (LegRow Leg, SessionRow Row, string[] Current)? Lookup(FlightRow flight, string sessionId)
    {
        var leg = state.Legs(flight.Code).FirstOrDefault(l => l.State == LegState.Flying);
        var row = state.Sessions().FirstOrDefault(s => s.SessionId == sessionId || s.Id == sessionId
            || (s.EarlierSessionIds?.Contains(sessionId, StringComparer.Ordinal) ?? false));
        if (leg is null || row is null)
        {
            return null;
        }
        return (leg, row, new[] { leg.WorkerJob, leg.TickerJob }.OfType<string>().Where(j => j.Length > 0).ToArray());
    }

    /// <summary>
    /// What the ring says: which files (their names, or how many plus the first few), that the session was told once and stopped
    /// again, and that they stay in the plane until committed. It does not repeat the choice's label.
    /// </summary>
    internal static string Summary(string code, IReadOnlyList<string> porcelain)
    {
        // Names only, never a path: a path of three folders would read as a log line and the summary would be thrown away.
        var names = porcelain.Select(Name).Where(n => n.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        var count = porcelain.Count;
        var which = count == 1 && names.Count == 1
            ? $"{names[0]}"
            : $"{count} files, {string.Join(", ", names.Take(3))}{(count > 3 ? " and more" : "")}";
        return $"The worker of {code} was told once to commit, revert or delete {which} and stopped again with {(count == 1 ? "it" : "them")} still there. It can be told once more; the files stay in the plane until committed, reverted or deleted.";
    }

    /// <summary>Whether a porcelain line is a tracked file modified (M in either column), not an add, delete, rename or untracked.</summary>
    private static bool IsTrackedModification(string porcelain) =>
        porcelain.Length > 3 && porcelain[0] is (' ' or 'M') && porcelain[1] is (' ' or 'M') && (porcelain[0] == 'M' || porcelain[1] == 'M');

    /// <summary>A path as one shell argument: quoted when it holds a space, so a joined list pastes into a command.</summary>
    private static string ShellArg(string path) => path.Contains(' ') ? $"\"{path}\"" : path;

    private static string Name(string porcelain) => Path.GetFileName(Planes.PorcelainPath(porcelain));

    /// <summary>Whether a file name (not its path) looks like scratch: *Scratch*, Zz* or Tmp*, any case.</summary>
    internal static bool IsLikelyScratch(string name) =>
        name.Contains("Scratch", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("Zz", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("Tmp", StringComparison.OrdinalIgnoreCase);

    /// <summary>The flight not landed whose plane holds <paramref name="cwd"/>, the plane itself or a folder in it.</summary>
    internal static FlightRow? PlaneAt(NodeState state, string cwd)
    {
        string folder;
        try
        {
            folder = Normal(cwd);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
        var comparison = PathComparison;
        return state.Flights().FirstOrDefault(f => f.State != FlightState.Landed && Normal(f.Worktree) is var plane
            && (folder.Equals(plane, comparison) || folder.StartsWith(plane + Path.DirectorySeparatorChar, comparison)));
    }

    /// <summary>How paths compare on this machine: case-insensitive on Windows.</summary>
    internal static StringComparison PathComparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    internal static string Normal(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    /// <summary>The flying leg, whose worker it most likely is, else the flight: its cards close when that finishes or lands.</summary>
    private string Subject(FlightRow flight) =>
        state.Legs(flight.Code).FirstOrDefault(l => l.State == LegState.Flying) is { } leg
            ? Verbs.LegTarget(flight.Code, leg.Name)
            : Verbs.FlightTarget(flight.Code);

    // Written through a Utf8JsonWriter, which needs no serializer metadata, as HookCommands does.
    private static string Decision(string reason)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("decision", "block");
            writer.WriteString("reason", reason);
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }
}
