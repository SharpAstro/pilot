using System.Globalization;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// The node's heartbeat over the background sessions it will wake again: the watchtower while there is something to
/// watch, and any session waiting on a job of its own (a worker that handed a suite over with <c>pilot run</c>). Claude
/// Code's prompt cache lives an hour; a session woken after that reads its whole context again at full price, which is
/// what made v1's long-lived sessions dear. So one idle for <see cref="IdleFor"/> with more than <see cref="Above"/> of
/// context is compacted (<c>compact session/&lt;id&gt;</c>, Claude Code's <c>/compact</c>) while its cache is still
/// warm, and wakes on a summary; one past <see cref="WindowShare"/> of its window is compacted as soon as it is idle.
/// </summary>
/// <remarks>
/// A session is compacted once per stretch of idleness: not again until it has answered something since. The compaction
/// is its next turn, never words said into one (<see cref="Sessions.SessionMessenger"/> refuses a session mid-turn), and
/// an interactive session is never touched: someone is at it. Each compaction leaves a Handled line, done or refused.
/// </remarks>
public sealed class Compactor(NodeState state, Watchtower watchtower, Func<CommandRequest, CancellationToken, Task<CommandResult>> run, TimeProvider time) : BackgroundService
{
    /// <summary>Where this says what it would have said on stderr: the node's log (pilot #416), nothing for one built without.</summary>
    public TextWriter Error { get; set; } = TextWriter.Null;

    /// <summary>The ledger of launched sessions, which says which were stopped on a land or merge; null in a test with none.</summary>
    public Sessions.SessionLedger? Ledger { get; set; }

    /// <summary>What its Handled lines are.</summary>
    public const string Kind = "session-compacted";

    /// <summary>The limits a compaction's resume waits on; a test's compactor takes the defaults.</summary>
    public RoleModels Models { get; set; } = RoleModels.Unset;

    /// <summary>What holds a start while the 5-hour window is spent: the node's one gate, shared with the leg sweep and the watchtower.</summary>
    public StartGate Gate { get; set; } = new(state, time);

    /// <summary>
    /// How many person messages a session's transcript holds (node says are not counted); the long-chat trigger compares it with what it was at
    /// the last compaction. Null in a test with none, which switches the trigger off.
    /// </summary>
    public Func<SessionRow, int>? PersonMessages { get; set; }

    /// <summary>How often it looks.</summary>
    public TimeSpan Interval { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>How long a session sits idle before it is compacted: inside the prompt cache's hour, so the compaction reads it warm.</summary>
    public TimeSpan IdleFor { get; init; } = TimeSpan.FromMinutes(50);

    /// <summary>
    /// How much context makes a compaction worth its turn: below it, a cold read costs little more than the summary. A fresh
    /// session starts near 50k (Claude Code's own prompt and tools), which no compaction takes away.
    /// </summary>
    public long Above { get; init; } = 100_000;

    /// <summary>The share of its window past which an idle session is compacted at once, however long it has been idle.</summary>
    public double WindowShare { get; init; } = 0.7;

    /// <summary>
    /// How far past its starting size a watchtower must have grown, as a share of its window, to count as full (#1397). A watchtower starts at
    /// its brief plus Claude Code's own prompt, and after a compaction it is back near that: SE1 watchtowers read 128k to 130k of 200k right
    /// after a start or a compaction, over the bare 60% share, so judged on the share alone they were compacted and replaced for ever.
    /// </summary>
    public double StartMargin { get; init; } = 0.10;

    /// <summary>How long after a refused compaction the next one is tried.</summary>
    public TimeSpan RetryAfter { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>
    /// How long a session is left alone after a compaction or a replacement: the context the node reads is the last turn's, so for a
    /// while after a <c>/compact</c> it may still be the size before it, and a look in that while would judge the old figure (a
    /// watchtower's verdict on a compaction is its first fresh reading, see <see cref="FreshCeiling"/>; this is the pause before the next
    /// action on it). SE1, 2026-11-10:
    /// the watchtower was compacted and "replaced" every 30 s for four minutes, each time "still at 62% after a compaction", on a reading
    /// taken before the compaction; once it settled it read 25%.
    /// </summary>
    public TimeSpan Settle { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How long after a watchtower compaction a reading still equal to the size at the compaction is waited on before it is judged as it
    /// stands. The compaction's verdict is the first fresh reading (one that differs from that size), and a reading that has not changed is
    /// the one from before the compaction, so judging it would replace a watchtower whose compaction worked (#1413) or compact it again
    /// for a figure the compaction has not yet replaced (#961). A compaction that truly changed nothing is judged once this has passed.
    /// </summary>
    public TimeSpan FreshCeiling { get; init; } = TimeSpan.FromMinutes(15);

    /// <summary>The card kind that says the watchtower is still past its share after a compaction and an attempt at a fresh one: raised once, not looped.</summary>
    public const string StuckKind = "watchtower-still-full";

    /// <summary>The card kind that says compactions are being refused for one reason, session after session: none goes through any more.</summary>
    public const string RefusedKind = "compactions-refused";

    // As many refusals in a row, for one reason and over at least two sessions, raise the card.
    private const int RefusalsForCard = 5;

    /// <summary>
    /// How a watchtower still past its share is replaced, and how it went (an error, or the way: <see cref="Watchtower.JoinedWay"/> when the
    /// restart joined a start already in flight). The watchtower's own restart unless a test gives another: one that joins or fails while
    /// the old row stays current, as on SE1, which the watchtower's own start path cannot be put in from a test.
    /// </summary>
    public Func<string, CancellationToken, Task<(string? Error, string? Way)>>? Restart { get; set; }

    /// <summary>What the watchtower's summary keeps.</summary>
    public const string WatchtowerFocus = "Keep what you are watching and waiting on: the flights, legs, jobs and cards you know of, what you did about "
        + "each, and what you told the controller. `pilot status` and `pilot cards` say where things stand now.";

    /// <summary>What a session waiting on its job keeps.</summary>
    public const string JobFocus = "Keep your task: what it is, what is done and left, and the job you handed to the node, which wakes you with how "
        + "it ended. Wait for that; do not poll it.";

    // By row: the response it had when it was last compacted, and when a refused one may be tried again.
    private readonly Dictionary<string, DateTimeOffset?> _compactedAt = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _retryAt = new(StringComparer.Ordinal);

    // By role for the watchtower (a replacement is a new row of the same role), by row otherwise: until when it is left to settle,
    // and the watchtowers replaced and still found full, which are not compacted or replaced again until they read below their share.
    private readonly Dictionary<string, DateTimeOffset> _settleUntil = new(StringComparer.Ordinal);
    private readonly HashSet<string> _stuck = new(StringComparer.Ordinal);

    // By watchtower role: the last replacement asked and what it came to ("a fresh one started", "the restart joined a start already in
    // progress", "the restart failed: ..."). Kept by role, not row, as a replacement that worked is a new row of the same role.
    private readonly Dictionary<string, string> _replaced = new(StringComparer.Ordinal);

    // By worker row: compacted for being past its share, and so not compacted for that again until it reads under it or takes a turn of
    // its own (a worker has no replacement to try); and those told so once on a Handled line. Review of #957: with the settle alone a
    // worker whose reading stayed past its share was compacted every 5 min with no end. The bound keeps the reading the compaction was
    // asked on and the first one after it, what the compaction left (#1586).
    private readonly Dictionary<string, FullBound> _compactedFull = new(StringComparer.Ordinal);
    private readonly HashSet<string> _saidFull = new(StringComparer.Ordinal);

    // By watchtower row: the reading the last compaction was asked on, and when. Pending until the first fresh reading (one differing from
    // that size, seen whatever the watchtower is doing) or the ceiling; that reading is the verdict: still past its share (Worked false:
    // replaced at an idle look after the settle) or under it (Worked true: a later full reading is regrowth, compacted again).
    private readonly Dictionary<string, WatchtowerMark> _marks = new(StringComparer.Ordinal);

    private sealed record WatchtowerMark(DateTimeOffset? Response, int Persons, bool Pending, long Asked, DateTimeOffset At, bool? Worked = null);

    private sealed record FullBound(long Asked, long? Settled = null);

    // The refusals in a row for one reason, since the last compaction that went through; null when the last one did. In memory: a
    // restarted node counts from nothing, and an open card an earlier node raised is closed by the next compaction that goes through.
    private RefusalRun? _refusals;

    // Sessions by row id, with the name each was refused under.
    private sealed record RefusalRun(string Reason, DateTimeOffset Since, int Count, Dictionary<string, string> Sessions);

    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        while (!stopping.IsCancellationRequested)
        {
            try
            {
                await LookAsync(stopping);
                await Task.Delay(Interval, time, stopping);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // As with the leg watch: a heartbeat that died on one bad look would leave every session to go cold.
                await Error.WriteLineAsync($"compactor: one look failed, looking again: {ex.Message}");
            }
        }
    }

    /// <summary>The background sessions the node will wake again, idle now, with what their summary keeps.</summary>
    public IEnumerable<(SessionRow Row, string Focus)> Kept()
    {
        var waiting = state.Jobs().Where(j => j.State is JobState.Running or JobState.Queued).Select(j => j.Owner).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var watching = watchtower.Keeping() is not null;
        var current = watchtower.Current()?.Id;
        // A stream watchtower is never stopped for being quiet, so an idle one with nothing to watch is kept small too: it never fills up
        // mid-turn when the next card arrives (PIL855).
        var streaming = watchtower.CurrentStream() is not null;
        foreach (var row in state.Sessions().Where(r => r is { Kind: SessionKind.Background, State: SessionState.Idle }))
        {
            if (row.Name == watchtower.Name && row.Id != current)
            {
                // A replaced watchtower is never compacted or resumed: the role's current session is the only one the node wakes (#542).
                continue;
            }
            if (WindDown.Why(state, Ledger, row) is not null)
            {
                // A session of a landed flight, or one stopped on land or merge, is never compacted: it is to be gone.
                continue;
            }
            if (waiting.Contains(row.Id))
            {
                yield return (row, row.Name == watchtower.Name ? WatchtowerFocus : JobFocus);
            }
            else if (row.Name == watchtower.Name && (watching || streaming))
            {
                yield return (row, WatchtowerFocus);
            }
        }
    }

    /// <summary>One look: compacts each kept session that has sat idle long enough with enough context, or grown past its share.</summary>
    public async Task LookAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        // A row id gone from the node's sessions is forgotten, as the other guards are.
        _readUnder.IntersectWith(state.Sessions().Select(r => r.Id));
        // A watchtower's compaction is judged on its first fresh reading, whatever the watchtower is doing, not on the first idle look.
        var currentId = watchtower.Current()?.Id;
        if (state.Sessions().FirstOrDefault(r => r.Name == watchtower.Name && r.Id == currentId) is { } live
            && _marks.TryGetValue(live.Id, out var pending) && pending is { Pending: true } && live.ContextTokens != pending.Asked)
        {
            _marks[live.Id] = pending with { Pending = false, Worked = !IsFull(live) };
        }
        // A worker's bound for its size follows its readings at every look, whatever it is doing, as the watchtower's marks do (#1586):
        // the first reading other than the one its compaction was asked on is what the compaction left, and a later change is a turn of
        // its own, a new episode, which ends the bound. Only a look finding it under its share ended it, so a worker its job woke inside
        // the settle, refilled past its share, read as still full after the compaction and was not compacted again.
        foreach (var session in state.Sessions())
        {
            if (_compactedFull.TryGetValue(session.Id, out var bound) && session.ContextTokens != (bound.Settled ?? bound.Asked))
            {
                if (bound.Settled is null)
                {
                    _compactedFull[session.Id] = bound with { Settled = session.ContextTokens };
                }
                else
                {
                    _compactedFull.Remove(session.Id);
                    _saidFull.Remove(session.Id);
                }
            }
        }
        foreach (var (row, focus) in Kept().ToList())
        {
            var last = row.LastResponseAt ?? row.StartedAt;
            if (_compactedAt.TryGetValue(row.Id, out var compacted) && compacted == row.LastResponseAt
                || _retryAt.TryGetValue(row.Id, out var retry) && now < retry)
            {
                continue;
            }
            var isTower = row.Name == watchtower.Name;
            var key = isTower ? row.Name : row.Id;
            if (_settleUntil.TryGetValue(key, out var until) && now < until)
            {
                // Just compacted or replaced: its reading is not yet what the compaction left (see Settle).
                continue;
            }
            var share = isTower ? Models.WatchtowerCompactShare / 100.0 : WindowShare;
            var full = IsFull(row);
            if (isTower && !_stuck.Contains(key) && state.CardsOf(StuckKind, Verbs.WatchtowerTarget).Any(c => c.State == CardState.Open))
            {
                // A node restarted since the card was raised: what it keeps says the watchtower was found still full, so it is left alone as before.
                _stuck.Add(key);
            }
            if (_stuck.Contains(key))
            {
                if (full)
                {
                    // Compacted and replaced, and still full: said once on a card; looping would only spend turns.
                    continue;
                }
                _stuck.Remove(key);
                state.CloseCardsAbout(Verbs.WatchtowerTarget, "its context is back under its share", StuckKind);
            }
            if (!full)
            {
                // Under its share: an earlier replacement did its work, and a later episode may be replaced again.
                _replaced.Remove(key);
                if (isTower)
                {
                    _readUnder.Add(row.Id);
                }
            }
            if (!isTower && _compactedFull.ContainsKey(key))
            {
                if (full)
                {
                    // Compacted for its size and, settled, still past its share: said once, then left until it reads under it.
                    if (_saidFull.Add(key))
                    {
                        var at = string.Create(CultureInfo.InvariantCulture, $"{100.0 * row.ContextTokens / row.ContextWindow:0}%");
                        state.RaiseCard(CardBin.Handled, Kind, Subject(row), $"{row.Name} is still full after a compaction",
                            $"It still reads {at} of its window once the compaction settled, so it is not compacted again until it reads under {share * 100:0}%.");
                    }
                    continue;
                }
                _compactedFull.Remove(key);
                _saidFull.Remove(key);
            }
            // The watchtower's idle time and context threshold are node settings (Settings); a worker waiting on its job keeps the fixed ones.
            var cooling = now - last >= (isTower ? Models.WatchtowerCompactIdle : IdleFor) && row.ContextTokens > (isTower ? Models.WatchtowerCompactAbove : Above);
            string? chatty = null;
            if (isTower)
            {
                _marks.TryGetValue(row.Id, out var mark);
                if (mark is { Pending: true })
                {
                    if (now < mark.At + FreshCeiling)
                    {
                        // No fresh reading yet: the one it has is from before the compaction, so it is neither replaced nor compacted
                        // again for its size or idleness (#961), until the reading changes or the ceiling passes.
                        continue;
                    }
                    // Past the ceiling the unchanged reading is judged as it stands.
                    _marks[row.Id] = mark = mark with { Pending = false, Worked = !full };
                }
                if (mark is { Worked: false })
                {
                    // The first fresh reading was still past the share: the compaction did not work. Still full at this idle look: replaced.
                    _marks[row.Id] = mark = mark with { Worked = null };
                    if (full)
                    {
                        await ReplaceAsync(row, key, cancellationToken);
                        continue;
                    }
                }
                var limit = Models.WatchtowerChatMessages;
                if (limit > 0 && PersonMessages is not null)
                {
                    var persons = PersonMessages(row);
                    if (mark is null)
                    {
                        // First sight (after a node restart too): the count runs from here, not from the transcript's whole history.
                        _marks[row.Id] = mark = new WatchtowerMark(row.LastResponseAt, persons, Pending: false, row.ContextTokens, now);
                    }
                    var since = persons >= mark.Persons ? persons - mark.Persons : persons;
                    if (since >= limit)
                    {
                        chatty = $"the chat has {since} person messages since its last compaction";
                    }
                }
            }
            var compactWhy = full
                ? string.Create(CultureInfo.InvariantCulture, $"its context reached {100.0 * row.ContextTokens / row.ContextWindow:0}% of its window")
                : cooling ? $"idle {Minutes(now - last)} with {Tokens(row.ContextTokens)} of context, before its prompt cache went cold" : chatty;
            if (compactWhy is null)
            {
                continue;
            }
            var didCompact = await CompactAsync(row, focus, compactWhy, cancellationToken);
            if (didCompact && full && !isTower)
            {
                _compactedFull[key] = new FullBound(row.ContextTokens);
            }
        }
    }

    // Past its share by the node's test: a worker's is the share alone; a watchtower must also have grown past where it started by the margin.
    // Read at every look of a watchtower, full or not: the first reading the node sees of it is stamped as its start (#1397).
    private bool IsFull(SessionRow row)
    {
        var isTower = row.Name == watchtower.Name;
        var share = isTower ? Models.WatchtowerCompactShare / 100.0 : WindowShare;
        var full = row.ContextWindow > 0 && row.ContextTokens > share * row.ContextWindow;
        if (isTower && watchtower.StartTokensOf(row) is { } start && full)
        {
            full = row.ContextTokens > start + StartMargin * row.ContextWindow;
        }
        return full;
    }

    // A watchtower whose first fresh reading after a compaction is still past its share (no settle needed to see it): a fresh one in its place, from the node's state, as a full
    // worker is sent round (pilot #578). Once only: still full after that, it is said on one card and left until it reads under its share.
    private async Task ReplaceAsync(SessionRow row, string key, CancellationToken cancellationToken)
    {
        var share = string.Create(CultureInfo.InvariantCulture, $"{100.0 * row.ContextTokens / row.ContextWindow:0}%");
        // The reason as said in the log and on the card; the stored Why carries the prefix too, which StartedByWhy reads after a restart.
        var reason = $"still at {share} of its window after a compaction";
        var why = $"{ReplaceWhyPrefix}{reason}";
        _settleUntil[key] = time.GetUtcNow() + Settle;
        if (!_replaced.ContainsKey(key) && !_readUnder.Contains(row.Id) && watchtower.StartedByWhy(row, ReplaceWhyPrefix))
        {
            // After a node restart the in-memory record is gone: the generation's Why, kept in watchtower-sessions, says this watchtower is
            // already the replacement of a compaction, so it is not replaced again (#1397).
            _replaced[key] = FreshStarted;
        }
        if (_replaced.TryGetValue(key, out var came))
        {
            // Asked for a fresh one once already and still full: said once, and left until it reads under its share. The title and the
            // choice claim a replacement only when one started; a restart that failed or joined a start in progress replaced nothing.
            _stuck.Add(key);
            var afterWhat = came == FreshStarted ? "a compaction and a replacement" : "a compaction";
            state.RaiseCard(CardBin.ForYou, StuckKind, Verbs.WatchtowerTarget, $"{row.Name} is still full after {afterWhat}",
                $"The node compacted {row.Name} and asked for a fresh one ({came}), and it still reads {share} of its window. It is left as it is, not compacted or replaced again, until it reads under its share. Restart it to start a fresh one now.",
                [new CardChoice { Label = "Restart the watchtower", Verb = Verbs.RestartWatchtower, Target = Verbs.WatchtowerTarget, Args = [$"still at {share} of its window after {afterWhat} ({came})"] }]);
            await Error.WriteLineAsync($"compactor: {row.Name} ({row.Id}) {reason} ({came}); left alone until it reads under its share");
            return;
        }
        var (error, way) = await (Restart ?? watchtower.RestartWithWayAsync)(why, cancellationToken);
        // A restart that joined a start already in flight started nothing: said as it is, never as a replacement (SE1 said "Replaced" four times over one session).
        var joined = error is null && way == Watchtower.JoinedWay;
        var title = error is not null ? $"Could not replace {row.Name}" : joined ? $"Did not replace {row.Name}: a watchtower start was in progress" : $"Replaced {row.Name}";
        _replaced[key] = error is not null ? $"the restart failed: {error}" : joined ? "the restart joined a start already in progress" : FreshStarted;
        state.RaiseCard(CardBin.Handled, Kind, Verbs.WatchtowerTarget, title, $"{reason}{(error is null ? "" : $": {error}")}");
        await Error.WriteLineAsync($"compactor: {title} ({row.Id}): {reason}{(error is null ? "" : $": {error}")}");
    }

    /// <summary>What the Why of a watchtower the compactor replaced starts with, so a restarted node can tell such a generation from its kept record.</summary>
    public const string ReplaceWhyPrefix = "compactor: ";

    // Watchtower rows seen under their share: a later episode of one may be replaced again, so the kept Why no longer counts against it.
    private readonly HashSet<string> _readUnder = new(StringComparer.Ordinal);

    // What a replacement that started a fresh watchtower came to: the one outcome after which the card may say "a replacement".
    private const string FreshStarted = "a fresh one started";

    // The subject a session's compaction lines are about: its leg or flight, the watchtower, or the node.
    private string Subject(SessionRow row) => row.Flight is { } flight ? row.Leg is { } leg ? Verbs.LegTarget(flight, leg) : Verbs.FlightTarget(flight)
        : row.Name == watchtower.Name ? Verbs.WatchtowerTarget : Verbs.NodeTarget;

    // True when the session was compacted; false when the start gate held it or the compaction was refused.
    private async Task<bool> CompactAsync(SessionRow row, string focus, string why, CancellationToken cancellationToken)
    {
        var subject = Subject(row);
        // A compaction resumes a session for a turn of its own, so a spent 5-hour window holds it as it holds any start: not marked
        // compacted, so the next look takes it once the window has reset. The flight's repo may have runway, as for its legs.
        var limit = row.Flight is { } code && state.Flights().FirstOrDefault(f => f.Code == code) is { } owner ? Models.StartLimitFor(owner.Repo) : Models.StartLimit;
        if (Gate.Hold($"{Verbs.Compact} {row.Id}", limit, Models.WeekLimit, Kind, subject, $"Compaction of {row.Name} waits ({why})", model: row.Model))
        {
            return false;
        }
        var result = await run(new CommandRequest { Verb = Verbs.Compact, Target = Verbs.SessionTarget(row.Id), Args = [focus], Who = LegWatch.Who }, cancellationToken);
        if (result.Ok)
        {
            Gate.Taken($"{Verbs.Compact} {row.Id}");
            _compactedAt[row.Id] = row.LastResponseAt;
            _retryAt.Remove(row.Id);
            _refusals = null;
            if (state.CardsOf(RefusedKind, Verbs.NodeTarget).Any(c => c.State == CardState.Open))
            {
                state.CloseCardsAbout(Verbs.NodeTarget, "a compaction went through", RefusedKind);
            }
            var at = time.GetUtcNow();
            _settleUntil[row.Name == watchtower.Name ? row.Name : row.Id] = at + Settle;
            if (row.Name == watchtower.Name)
            {
                _marks[row.Id] = new WatchtowerMark(row.LastResponseAt, PersonMessages?.Invoke(row) ?? 0, Pending: true, row.ContextTokens, at);
            }
            // The compaction took seconds: stamp the row as the state holds it now, not the copy read before it ran.
            var stamped = (state.Sessions().FirstOrDefault(r => r.Id == row.Id) ?? row) with { LastCompactedAt = at, CompactedBecause = why };
            if (Ledger?.Compacted([row.SessionId, row.Id, .. row.EarlierSessionIds ?? []], at, why) is not null)
            {
                state.PutSession(stamped);
            }
            await Error.WriteLineAsync($"compactor: compacted {row.Name} ({row.Id}): {why}");
            state.RaiseCard(CardBin.Handled, Kind, subject, $"Compacted {row.Name}", why);
            return true;
        }
        _retryAt[row.Id] = time.GetUtcNow() + RetryAfter;
        state.RaiseCard(CardBin.Handled, Kind, subject, $"Could not compact {row.Name}; trying again in {RetryAfter.TotalMinutes:0} min", $"{why}: {result.Error}");
        Refused(row, Verbs.SessionTarget(row.Id), result.Error ?? "no reason given");
        return false;
    }

    // Each refusal has its own Handled line, which nobody reads by the hundred: a run of them for one reason over several sessions
    // means nothing is compacted any more, and is said once on a card.
    private void Refused(SessionRow row, string target, string error)
    {
        // The session's own marks taken out, so the same refusal of two sessions compares equal.
        var reason = new[] { target, row.SessionId, row.Id, row.Name }.Where(mark => mark.Length > 0)
            .Aggregate(error, (said, mark) => said.Replace(mark, "<session>", StringComparison.Ordinal));
        var run = _refusals is { } held && held.Reason == reason ? held : new RefusalRun(reason, time.GetUtcNow(), 0, new(StringComparer.Ordinal));
        run.Sessions[row.Id] = row.Name;
        _refusals = run = run with { Count = run.Count + 1 };
        if (run.Count < RefusalsForCard || run.Sessions.Count < 2)
        {
            return;
        }
        var since = run.Since.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        state.RaiseCard(CardBin.ForYou, RefusedKind, Verbs.NodeTarget, $"{run.Count} compactions refused in a row",
            $"None has gone through since {since} UTC. Sessions refused: {string.Join(", ", run.Sessions.Values.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))}. The reason: {run.Reason}",
            [new CardChoice { Label = "Mark it read", Verb = Verbs.Dismiss, Target = "" }],
            // The title's count grows with each refusal, so a dismissal is remembered by the run: a later run is said again.
            cause: $"{run.Since:O} {run.Reason}");
    }

    private static string Minutes(TimeSpan span) => span.TotalHours >= 1 ? $"{(int)span.TotalHours}h {span.Minutes}m" : $"{(int)span.TotalMinutes} min";

    private static string Tokens(long tokens) => tokens >= 1_000_000
        ? string.Create(CultureInfo.InvariantCulture, $"{tokens / 1_000_000.0:0.#}M")
        : string.Create(CultureInfo.InvariantCulture, $"{tokens / 1000}k");
}
