using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Pilot.Contracts;

namespace Pilot.Node.Sessions;

/// <summary>
/// The verb <c>say session/&lt;id&gt; &lt;text&gt;</c>: the text to a Claude session on this machine, the way its kind
/// and state allow. An idle or ended background session is stopped (when idle) and resumed with the text as a real user
/// turn, and its row follows it to the new session id; a background session mid-turn, and any live interactive
/// session, gets the text over the intercom, as a cross-session message. An interactive session is never stopped: it
/// is someone's open terminal.
/// <para>
/// <c>compact session/&lt;id&gt; [focus…]</c> is a say of <c>/compact</c> that may only resume: an idle background session
/// is resumed with it as its first prompt, which Claude Code runs as the command. Said over the intercom to a session
/// mid-turn, it would be words, so a session no longer idle at the fresh look is refused instead.
/// </para>
/// </summary>
/// <remarks>
/// Done outside <see cref="NodeState.Execute"/>, as a delivery takes seconds; its result goes on the stream when it is
/// done (<see cref="NodeState.Complete"/>). Every say is logged to the node's log: who, the target, the way and the
/// outcome, with how long it took.
/// </remarks>
public sealed class SessionMessenger(NodeState state, SessionTracker tracker, ISessionDelivery delivery, TextWriter log, StartOptionsBook? starts = null, SessionLedger? ledger = null)
{
    // One say at a time per row: a second resume of a session mid-resume would continue the old id twice. A person's say goes
    // in ahead of the node's own queued words (PIL794).
    private readonly ConcurrentDictionary<string, SayGate> _busy = new ConcurrentDictionary<string, SayGate>(StringComparer.Ordinal);

    /// <summary>Does <paramref name="command"/>, a <c>say</c>, and puts its result on the stream.</summary>
    public Task<CommandResult> SayAsync(CommandRequest command, CancellationToken cancellationToken) => DoAsync(command, compact: false, cancellationToken);

    /// <summary>
    /// A say that answers a prompt nobody holds any more (pilot #2243). A background session still at the prompt takes no word of a plain
    /// say (it is relayed and it stays blocked), so its process is stopped and it is resumed with the words, the way an idle one is: its
    /// name, model, options and jobs stay. A session that is not waiting is said to as ever.
    /// </summary>
    public Task<CommandResult> AnswerPromptAsync(CommandRequest command, CancellationToken cancellationToken) => DoAsync(command, compact: false, cancellationToken, answersPrompt: true);

    /// <summary>Does <paramref name="command"/>, a <c>compact</c>, and puts its result on the stream.</summary>
    public Task<CommandResult> CompactAsync(CommandRequest command, CancellationToken cancellationToken) => DoAsync(command, compact: true, cancellationToken);

    /// <summary>The command a compaction resumes a session with: Claude Code's own, its words what the summary keeps.</summary>
    public static string CompactPrompt(string focus) => focus.Length == 0 ? "/compact" : $"/compact {focus}";

    /// <summary>How a message another node's watchtower passed on begins, its node's name following.</summary>
    public const string FromWatchtowerPrefix = "[From the watchtower of node ";

    /// <summary>The reboot request that, while it stands, lets the node wake no session that is not live (#916); null holds nothing on it.</summary>
    public Flights.RebootHold? Reboot { get; init; }

    /// <summary>
    /// The account's limit (PIL1035). A say or compact refused with the limit's own text opens it; while it is on, the node's own says are held
    /// and delivered once when it ends (a person's or a session's say goes as before). Null: no limit is known.
    /// </summary>
    public Flights.TurnOutage? Outage
    {
        get;
        init
        {
            field = value;
            if (value is not null)
            {
                value.LimitEnded += OnLimitEnded;
                // A model's cap ending delivers the says it held; one the account limit still holds is held again by DoAsync.
                value.CapEnded += _ => OnLimitEnded();
            }
        }
    }

    /// <summary>The clock the limit's reset is read against.</summary>
    public TimeProvider Clock { get; init; } = TimeProvider.System;

    private readonly Lock _heldLock = new();
    private readonly List<(CommandRequest Command, DateTimeOffset HeldAt)> _held = [];
    private Task _heldDelivery = Task.CompletedTask;

    /// <summary>The delivery of the says held by the last limit, for a test to await.</summary>
    internal Task HeldDelivery
    {
        get { lock (_heldLock) { return _heldDelivery; } }
    }

    private void OnLimitEnded()
    {
        lock (_heldLock)
        {
            var batch = _held.ToArray();
            _held.Clear();
            if (batch.Length == 0)
            {
                return;
            }
            var previous = _heldDelivery;
            _heldDelivery = Task.Run(async () =>
            {
                await previous;
                foreach (var (held, heldAt) in batch)
                {
                    try
                    {
                        if (DroppedWhy(held, heldAt) is { } dropped)
                        {
                            // Its first result went out as held, so nothing is completed: one line says it was not acted on (PIL1479).
                            await log.WriteLineAsync($"say: who={held.Who} from=node target={held.Target} way=none dropped: {held.Target} {dropped}");
                            await log.FlushAsync(CancellationToken.None);
                            continue;
                        }
                        // Through the normal path, so each is a say line in the log; its first result went out as held.
                        await DoAsync(held with { RequestId = null }, compact: false, CancellationToken.None);
                    }
                    catch (Exception ex)
                    {
                        await log.WriteLineAsync($"say: who={held.Who} target={held.Target} held say failed: {ex.GetType().Name}: {ex.Message}");
                    }
                }
            });
        }
    }

    /// <summary>
    /// Why a say held until the limit's end is no longer acted on, or null: its target is wound down now, or the node or a person
    /// stopped it since the say was held. An idle designer is meant to be resumed by its next brief piece, and a session that finished or
    /// crashed by itself is resumed by any say, so neither is a reason (PIL1479).
    /// </summary>
    private string? DroppedWhy(CommandRequest held, DateTimeOffset heldAt)
    {
        var id = held.Target.StartsWith(Verbs.SessionTargetPrefix, StringComparison.Ordinal) ? held.Target[Verbs.SessionTargetPrefix.Length..] : null;
        return id is null || Find(state.Sessions(), id) is not { } row ? null : DroppedWhy(row, heldAt);
    }

    /// <summary>The rule itself, on a row already found: shared by a held say and by the retry of a say the node's stop cut (PIL1543).</summary>
    private string? DroppedWhy(SessionRow row, DateTimeOffset heldAt)
    {
        var entry = ledger?.Find([row.SessionId, row.Id, .. row.EarlierSessionIds ?? []]);
        if (Flights.WindDown.Why(state, entry, row) is { } why)
        {
            // It may have been wound down already when the say was held; the line does not claim when.
            return $"is wound down ({why})";
        }
        return entry is { EndedAt: { } at, EndReason: { } reason, EndedBy: { } by }
            && at >= heldAt && by != SessionLedger.ClaudeEnded && reason != SessionEndReasons.DesignerIdle
            ? $"was stopped since the say was held ({reason})"
            : null;
    }

    // The says whose sender tells them again itself (JobRunner's tells, PIL1543), by target and text: the node's wiring registers each
    // before it goes through the command path, and the resume's ledger mark records it. Not a member of the wire type CommandRequest.
    private readonly ConcurrentDictionary<string, DateTimeOffset> _senderRetries = new(StringComparer.Ordinal);

    private static string SayKey(string target, string text) => $"{target}\n{text}";

    /// <summary>Marks <paramref name="command"/>, a say, as retried by its own sender; returns it, to wrap the node's wiring of such a sender.</summary>
    internal CommandRequest RetriedBySender(CommandRequest command)
    {
        var now = Clock.GetUtcNow();
        foreach (var old in _senderRetries.Where(p => now - p.Value > DeliveredRetention).Select(p => p.Key).ToList())
        {
            _senderRetries.TryRemove(old, out _);
        }
        _senderRetries[SayKey(command.Target, string.Join(' ', command.Args).Trim())] = now;
        return command;
    }

    private bool IsSenderRetried(CommandRequest command, string text) => _senderRetries.ContainsKey(SayKey(command.Target, text));

    private bool TryHold(CommandRequest command, bool compact, [NotNullWhen(true)] out CommandResult? result)
    {
        result = null;
        if (compact || SenderKind(command) != "node" || Outage is null)
        {
            return false;
        }
        var now = Clock.GetUtcNow();
        string why;
        DateTimeOffset until;
        if (Outage.LimitUntil is { } limit && now < limit)
        {
            (until, why) = (limit, "the account is on its usage limit");
        }
        else if (command.Target.StartsWith(Verbs.SessionTargetPrefix, StringComparison.Ordinal)
            && Find(state.Sessions(), command.Target[Verbs.SessionTargetPrefix.Length..]) is { } target
            && Outage.CapOf(Verbs.ModelFamily(target.Model), now) is { } cap)
        {
            // A model's own cap (PIL1510) holds the say to a session on that family only.
            (until, why) = (cap.Until, $"{Verbs.ModelFamily(target.Model)} is on its cap");
        }
        else
        {
            return false;
        }
        lock (_heldLock)
        {
            var text = string.Join(' ', command.Args).Trim();
            if (!_held.Any(h => h.Command.Target == command.Target && string.Join(' ', h.Command.Args).Trim() == text))
            {
                _held.Add((command, Clock.GetUtcNow()));
            }
        }
        var line = $"held until {LocalMoment.Of(until, now)}: {why}, so the node's say is delivered then";
        result = state.Complete(command, null, waiting: line);
        _ = log.WriteLineAsync($"say: who={command.Who} from=node target={command.Target} way=none {line}");
        return true;
    }

    private void OpenLimitFrom(string error)
    {
        var now = Clock.GetUtcNow();
        if (Outage is { } outage && Flights.AccountLimit.ParseText(error, now) is { } until)
        {
            outage.OpenLimit(until, error, now);
        }
    }

    /// <summary>
    /// Takes each ledger mark left by a say the previous node's stop cut (PIL1543), once, after the tracker's first poll. A session with no
    /// process is resumed with the recorded say through <see cref="DoAsync"/>, as any say; the mark is cleared, with a line saying why, when
    /// the session has a process, the say is no longer to be acted on (the held-say rule, <see cref="DroppedWhy(SessionRow, DateTimeOffset)"/>),
    /// its leg names another worker, or its sender retries it. A sender-retried mark on a session that still owns a job to be told is left
    /// for that tell, which clears it. A cancellation (the node stopping) leaves the marks for the next node.
    /// </summary>
    public async Task RetryInterruptedAsync(CancellationToken cancellationToken)
    {
        if (ledger is null)
        {
            return;
        }
        foreach (var entry in ledger.All())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry.ResumeMark is not { } mark)
            {
                continue;
            }
            string[] ids = [entry.JobId, .. entry.SessionIds];
            var rows = state.Sessions();
            var row = rows.FirstOrDefault(r => ids.Contains(r.Id) || ids.Contains(r.SessionId) || r.EarlierSessionIds?.Any(ids.Contains) == true);
            var name = row?.Name ?? entry.Name;
            string? why = null;
            if (row is null)
            {
                why = "no session row is known for it";
            }
            else if (row.State is SessionState.Working or SessionState.Waiting or SessionState.Idle)
            {
                why = "it has a process";
            }
            else if (mark.Compact)
            {
                why = "it was a compaction, which only an idle session can take as its next turn, and this one has no process";
            }
            else if (mark.SenderRetries)
            {
                if (OwnsUntoldJob(row, ids))
                {
                    // The sender's sweep tells it on a later tick; the mark stays until that tell's resume clears it, so the session is not
                    // judged ended (and its jobs dropped) before then.
                    await log.WriteLineAsync($"say: who={mark.Who} target=session/{row.Id} way=none not retried here: the say the node's stop cut to {name} is left to its sender, which tells its job's end again");
                    await log.FlushAsync(CancellationToken.None);
                    continue;
                }
                why = "its sender retries it itself";
            }
            else if (ReplacedWorker(row, rows, out _) is { } replacedBy)
            {
                why = $"its leg names another worker ({replacedBy})";
            }
            else if (DroppedWhy(row, mark.At) is { } dropped)
            {
                why = dropped;
            }
            else if (entry.EndReason is { } ended && ended != SessionEndReasons.Finished)
            {
                why = $"it was ended since ({ended})";
            }
            if (row is null || why is not null)
            {
                ledger.ResumeAbandoned(ids);
                await log.WriteLineAsync($"say: who={mark.Who} target=session/{row?.Id ?? entry.JobId} way=none not retried: the say the node's stop cut to {name} is dropped, {why}");
                await log.FlushAsync(CancellationToken.None);
                continue;
            }
            await log.WriteLineAsync($"say: who={mark.Who} target=session/{row.Id} retrying a say the node's stop cut to {name}");
            await log.FlushAsync(CancellationToken.None);
            try
            {
                var result = await DoAsync(new CommandRequest
                {
                    Verb = Verbs.Say, Target = Verbs.SessionTarget(row.Id), Args = [mark.Text], Who = mark.Who, Agent = !mark.Persons && mark.Who != Flights.LegWatch.Who, Unseen = mark.Unseen,
                }, compact: false, cancellationToken);
                if (!result.Ok)
                {
                    await log.WriteLineAsync($"say: who={mark.Who} target=session/{row.Id} retry of the say the node's stop cut was refused, so {name} stays stopped: {result.Error ?? "no reason given"}");
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                await log.WriteLineAsync($"say: who={mark.Who} target=session/{row.Id} retry of the say the node's stop cut failed, so {name} stays stopped: {ex.GetType().Name}: {ex.Message}");
            }
            // Once: whatever came of it, the mark does not stay for a third node.
            ledger.ResumeAbandoned(ids);
        }
    }

    /// <summary>Whether <paramref name="row"/> owns a job whose end is still to be told, or one still running whose end will be.</summary>
    private bool OwnsUntoldJob(SessionRow row, string[] ids) =>
        state.Jobs().Any(j => j.Owner is { } owner && (owner == row.Id || owner == row.SessionId || ids.Contains(owner))
            && j.Kind != JobKind.Check && (j.EndedAt is null || !j.Told));

    private async Task<CommandResult> DoAsync(CommandRequest command, bool compact, CancellationToken cancellationToken, bool answersPrompt = false)
    {
        if (TryHold(command, compact, out var heldResult))
        {
            return heldResult;
        }
        var clock = Stopwatch.StartNew();
        var parts = new SayParts();
        string? way = null;
        string? sessionId = null;
        string? route = null;
        var duplicate = false;
        string? error;
        try
        {
            (way, sessionId, route, duplicate) = await DeliverAsync(command, compact, answersPrompt, parts, cancellationToken);
            error = null;
        }
        catch (SessionDeliveryException ex)
        {
            error = ex.Message;
        }
        catch (Exception ex) when (ex is TimeoutException or FileNotFoundException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            error = $"The delivery failed: {ex.Message}";
        }
        catch (Exception ex)
        {
            // A cancelled say (the client's connection went) or an unexpected failure used to leave no line at all, so a say
            // that was lost, or went on in the background, was invisible in node.log (PIL595).
            var kind = ex is OperationCanceledException ? "cancelled" : $"failed: {ex.GetType().Name}: {ex.Message}";
            await log.WriteLineAsync($"{(compact ? "compact" : "say")}: who={command.Who} from={SenderKind(command)} target={command.Target} way={way ?? "none"} {kind} ({parts.Line(clock.Elapsed)})");
            await log.FlushAsync(CancellationToken.None);
            throw;
        }

        if (error is not null)
        {
            OpenLimitFrom(error);
        }
        var result = state.Complete(command, error, way, sessionId, made: parts.Note);
        var outcome = duplicate ? $"skipped: request id {command.RequestId} was already sent{(sessionId is null ? "" : $" as {sessionId}")}"
            : error is null ? (parts.Note ?? "delivered") + (sessionId is null ? "" : $" as {sessionId}") : $"refused: {error}";
        await log.WriteLineAsync($"{(compact ? "compact" : "say")}: who={command.Who} from={SenderKind(command)} target={command.Target} way={way ?? "none"}{(route is null ? "" : $" route={route}")} {outcome} ({parts.Line(clock.Elapsed)})");
        await log.FlushAsync(CancellationToken.None);
        return result;
    }

    /// <summary>The kind of sender a say log line marks: <c>owner</c> (a pilot UI), <c>node</c> (its own words) or <c>session</c> (a session, a program or a peer's watchtower).</summary>
    internal static string SenderKind(CommandRequest command) =>
        ByOwner(command) ? "owner" : command.Who == Flights.LegWatch.Who ? "node" : "session";

    // The person at a client: not a program that only calls itself one (the disk's watcher says things as `cli`).
    private static bool ByOwner(CommandRequest command) => Standing.IsThePersons(command) && ClaudeCliDelivery.IsOwner(command.Who);

    /// <summary>
    /// The words as the session reads them: the person's as they are, and anybody else's with whose they are in front, whichever way they go, so that the session and a reader of its transcript take nobody's for the person's.
    /// </summary>
    private static string Voiced(CommandRequest command, string text) =>
        // The node's own (a card it says, a nudge, a wake-up).
        Standing.IsNodesOwn(command) ? NodeVoice.Prefix + text
        // Another node's watchtower passing work on (fleet chat): marked with its node, so this one reports back with `tell --node`.
        : FromAnotherWatchtower(command) is { } node ? $"{FromWatchtowerPrefix}{node}] {text}"
        : command.Remote is { } device ? SessionVoice.MarkRemote(device) + text
        : Standing.IsThePersons(command) ? text : SessionVoice.Mark(command.Who, seen: !command.Unseen) + text;

    /// <summary><c>stop session/&lt;id&gt;</c>: a running background session stopped; an interactive or ended one refused.</summary>
    public async Task<CommandResult> StopAsync(CommandRequest command, CancellationToken cancellationToken, string? reason = null) =>
        await StopCoreAsync(command, cancellationToken, reason, cancelJobs: false);

    /// <summary>The kind of the Ring card a stop that was not confirmed raises.</summary>
    public const string StopUnconfirmedKind = "stop-unconfirmed";

    /// <summary>
    /// Raises the one Ring card per session for a stop that was not confirmed: which session, which process, what was tried, and an
    /// End-it-again choice. Shared by a stop that failed here and by a landing whose own stop of a session failed (PIL1270:R1.9).
    /// </summary>
    public static CardRow RaiseStopUnconfirmed(NodeState state, SessionRow row, string message, string tried, string why) =>
        state.RaiseCard(CardBin.Ring, StopUnconfirmedKind, Verbs.SessionTarget(row.Id), $"{row.Name} was told to stop and did not",
            $"{message} Tried: {tried}",
            [new CardChoice { Label = "End it again", Verb = Verbs.EndSession, Target = Verbs.SessionTarget(row.Id), Args = [why] }]);

    /// <summary>Cancels the queued and running jobs a session owns, by its row ids and who asked; set by the node. Null: none are cancelled.</summary>
    public Func<IReadOnlyCollection<string>, string, int>? CancelJobs { get; init; }

    /// <summary>
    /// <c>end-session session/&lt;id&gt; &lt;why&gt;</c>: <see cref="StopAsync"/> with a reason that is required, the session's jobs cancelled,
    /// and the reason (with who asked) kept in the ledger.
    /// </summary>
    public async Task<CommandResult> EndAsync(CommandRequest command, CancellationToken cancellationToken)
    {
        var why = string.Join(' ', command.Args ?? []).Trim();
        if (why.Length == 0)
        {
            return state.Complete(command, "end-session needs a reason: pilot session end <id> <why>");
        }
        // The node's own end (the watchtower's replacement of a session, run as the node) is the watchtower's, not a person's.
        var by = command.Who.EndsWith("-watchtower", StringComparison.OrdinalIgnoreCase) || command.Who == Flights.LegWatch.Who ? SessionEndReasons.Watchtower : SessionEndReasons.Person;
        return await StopCoreAsync(command, cancellationToken, $"{by}: {why}", cancelJobs: true, why);
    }

    private async Task<CommandResult> StopCoreAsync(CommandRequest command, CancellationToken cancellationToken, string? reason, bool cancelJobs, string? why = null)
    {
        var id = command.Target.StartsWith(Verbs.SessionTargetPrefix, StringComparison.Ordinal) ? command.Target[Verbs.SessionTargetPrefix.Length..] : null;
        if (id is null || state.Sessions().FirstOrDefault(r => r.Id == id) is not { } row)
        {
            return state.Complete(command, id is null ? $"stop takes a session target, {Verbs.SessionTargetPrefix}<id>, not {command.Target}" : $"There is no session {id}");
        }
        if (row.Kind != SessionKind.Background)
        {
            return state.Complete(command, $"{row.Name} is interactive: someone is at it, so it is stopped there, not from here");
        }
        if (row.State is SessionState.Ended or SessionState.Failed)
        {
            return state.Complete(command, $"{row.Name} has {row.State.ToString().ToLowerInvariant()} already");
        }
        // A stop from the watchtower's own session is the watchtower's; any other is a person's.
        reason ??= command.Who.EndsWith("-watchtower", StringComparison.OrdinalIgnoreCase) ? SessionEndReasons.Watchtower : SessionEndReasons.Person;
        var captured = CaptureWatchers(row);
        try
        {
            // The process just before the stop, kept for a resume that follows soon: the row ends and the listing drops the pid while that process still exits.
            if (WaitGone is not null && !(Streams?.Invoke() is { } own && own.Handles(row)) && await tracker.PidNowAsync(row, cancellationToken) is { } before)
            {
                RememberStoppedPid(row.Id, before);
            }
            if (Streams?.Invoke() is { } streams && streams.Handles(row))
            {
                // The node's own process: ended directly, not by claude stop, which knows no such job. The ledger first, as below: the row the
                // exit publishes observes an end, and must find the node's reason there, not "finished".
                ledger?.Stopped([row.SessionId, row.Id, .. row.EarlierSessionIds ?? []], reason, command.Who);
                await streams.StopAsync(row, reason, cancellationToken);
            }
            else
            {
                await delivery.StopAsync(row.SessionId, cancellationToken);
            }
        }
        catch (Exception ex) when (ex is SessionDeliveryException or TimeoutException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            var pid = tracker.PidOf(row.Id);
            var message = $"{row.Name} ({row.Id}{(pid is { } p ? $", process {p}" : "")}) could not be stopped: {ex.Message}. Not confirmed: the session may still run.";
            RaiseStopUnconfirmed(state, row, message, "claude stop on its job, then ending its process by pid, then waiting for it to go.", why ?? "stop again");
            return state.Complete(command, message);
        }
        string[] ids = [row.SessionId, row.Id, .. row.EarlierSessionIds ?? []];
        // The ledger first: the row's put observes an end, and must find the node's reason there, not "finished".
        ledger?.Stopped(ids, reason, command.Who);
        // The process is gone: the row says ended at once, not when a later listing happens to agree.
        tracker.MarkStopped(row.Id, reason);
        var cancelled = cancelJobs ? CancelJobs?.Invoke(ids, command.Who) ?? 0 : 0;
        await EndWatchersAsync(row, captured);
        tracker.Kick();
        await log.WriteLineAsync($"stop: who={command.Who} target={command.Target} stopped reason={reason}{(cancelJobs ? $" jobs-cancelled={cancelled}" : "")}");
        if (Removal is not null)
        {
            await Removal.RemoveAsync([row.Id, row.SessionId], reason, cancellationToken);
        }
        return state.Complete(command, null);
    }

    private sealed record Delivered(string? Way, string? SessionId, string? Route, DateTime At);

    // Request ids already delivered, per session row: a row keeps its id across a resume, so the key outlives the session id.
    private readonly ConcurrentDictionary<string, Delivered> _delivered = new ConcurrentDictionary<string, Delivered>(StringComparer.Ordinal);

    /// <summary>How long a delivered request id is remembered, as long as the node remembers a command's request id.</summary>
    internal static readonly TimeSpan DeliveredRetention = TimeSpan.FromMinutes(15);

    /// <summary>Ends the background shells a stopped session leaves (#870); null leaves them to the stray sweep.</summary>
    public SessionWatchers? Watchers { get; init; }

    private IReadOnlyList<SessionWatcher> CaptureWatchers(SessionRow row) =>
        Watchers is { } w && row.Kind == SessionKind.Background && tracker.PidOf(row.Id) is { } pid ? w.Capture(pid) : [];

    private async Task EndWatchersAsync(SessionRow row, IReadOnlyList<SessionWatcher> captured)
    {
        if (Watchers is null || captured.Count == 0)
        {
            return;
        }
        var ended = Watchers.EndSurvivors(captured);
        if (ended.Count > 0)
        {
            await log.WriteLineAsync(SessionWatchers.Line(row.Name, ended));
            await log.FlushAsync(CancellationToken.None);
        }
    }

    /// <summary>Removes the stopped session's Claude Code job once a stop is confirmed (#891); null removes none.</summary>
    public ClaudeJobRemoval? Removal { get; init; }

    /// <summary>
    /// The node's own stream sessions (the watchtower, PIL855), resolved when needed: a say to one is written to its standard input and a
    /// stop ends its process, ahead of every other way. Null (a test's messenger) has none.
    /// </summary>
    public Func<IStreamRoute?>? Streams { get; init; }

    /// <summary>The sends delivered, kept for the chat to give each one's transcript entry and queued line its id (PIL595). Null keeps none.</summary>
    public SendLog? Sends { get; init; }

    /// <summary>How long each resume and relay took, for <c>pilot status</c> (PIL584). Null keeps none.</summary>
    public SendTimings? Timings { get; init; }

    private void Remember(string? key, string way, string? sessionId, string? route, CommandRequest command, string text, DateTimeOffset began)
    {
        Sends?.Record(command.RequestId, text, began);
        if (key is not null)
        {
            _delivered[key] = new Delivered(way, sessionId, route, DateTime.UtcNow);
        }
    }

    private void ForgetDelivered()
    {
        var now = DateTime.UtcNow;
        foreach (var p in _delivered.Where(p => now - p.Value.At > DeliveredRetention).ToList())
        {
            _delivered.TryRemove(p.Key, out _);
        }
    }

    /// <summary>
    /// Where a say's time went, for its node.log line: the wait for the target's gate, the fresh look at the target, the choice of
    /// way, and the delivery itself (relay or resume). A 51 s say whose relay took 185 ms (DE1, 2026-11-07) said only its total.
    /// </summary>
    internal sealed class SayParts
    {
        public TimeSpan? Gate { get; set; }
        public TimeSpan? Look { get; set; }
        public TimeSpan? Choose { get; set; }

        /// <summary>What a say redirected to a leg's current worker tells the sender; null when it went where it was addressed.</summary>
        public string? Note { get; set; }
        public TimeSpan? Deliver { get; set; }

        /// <summary><c>51118 ms: gate 3 ms, look 12 ms, choose 0 ms, deliver 185 ms</c>; a part not reached is left out.</summary>
        public string Line(TimeSpan total)
        {
            var named = new List<string>();
            foreach (var (name, took) in new[] { ("gate", Gate), ("look", Look), ("choose", Choose), ("deliver", Deliver) })
            {
                if (took is { } t)
                {
                    named.Add($"{name} {(long)t.TotalMilliseconds} ms");
                }
            }
            return named.Count == 0 ? $"{(long)total.TotalMilliseconds} ms" : $"{(long)total.TotalMilliseconds} ms: {string.Join(", ", named)}";
        }
    }

    private async Task<(string? Way, string? SessionId, string? Route, bool Duplicate)> DeliverAsync(CommandRequest command, bool compact, bool answersPrompt, SayParts parts, CancellationToken cancellationToken)
    {
        if (!command.Target.StartsWith(Verbs.SessionTargetPrefix, StringComparison.Ordinal) || command.Target.Length == Verbs.SessionTargetPrefix.Length)
        {
            throw new SessionDeliveryException($"{command.Verb} takes a session target, {Verbs.SessionTargetPrefix}<id>, not {command.Target}");
        }
        var began = DateTimeOffset.UtcNow;
        var id = command.Target[Verbs.SessionTargetPrefix.Length..];
        var text = string.Join(' ', command.Args).Trim();
        var say = text;
        if (compact)
        {
            // What the summary is to keep is an instruction to the session as well; the node's own has no need of a mark.
            text = CompactPrompt(text.Length == 0 || command.Who == Flights.LegWatch.Who ? text : Voiced(command, text));
        }
        else if (text.Length == 0)
        {
            throw new SessionDeliveryException("say session needs the text to say");
        }
        else
        {
            text = Voiced(command, text);
        }

        var gate = _busy.GetOrAdd(id, _ => new SayGate());
        var step = Stopwatch.StartNew();
        await gate.WaitAsync(urgent: command.Who != Flights.LegWatch.Who, cancellationToken);
        parts.Gate = step.Elapsed;
        try
        {
            // A fresh look first, as v1's say() does: a session idle a poll ago may be mid-turn now, and stopping it would
            // cut its turn off. At the target alone (its process, record, hooks and transcript), not a poll of every session,
            // whose listing waited behind every other process start of a loaded node (PIL794); one it cannot read so is polled.
            step.Restart();
            if (Find(state.Sessions(), id) is { } target)
            {
                await tracker.LookAsync(target.Id, cancellationToken);
            }
            else
            {
                await tracker.PollAsync(cancellationToken);
            }
            parts.Look = step.Elapsed;
            step.Restart();
            var rows = state.Sessions();
            var row = Find(rows, id) ?? FindReplacedWorker(rows, id) ?? throw new SessionDeliveryException($"There is no session {id}: give its row id, or the name of one live session, as pilot sessions lists them");
            // A say carried to the leg's current worker goes by its session id: the replaced one may still be live under the same name.
            var redirected = false;
            if (ReplacedWorker(row, rows, out var currentWorker) is { } replacedJob)
            {
                // A worker its leg no longer names (stopped, ended or replaced by a go-around) is never resumed, for any sender and
                // however it was named (#1206): the words go to the leg's current worker, or are refused when that one is not live.
                if (currentWorker is null)
                {
                    throw new SessionDeliveryException($"{row.Name} ({row.Id}) was replaced by {replacedJob}; the node does not wake a replaced worker");
                }
                parts.Note = $"delivered to {currentWorker.Id} ({currentWorker.Name}), the leg's current worker; {row.Id} was replaced";
                // The node's own words (LegWatch.Who) to a replaced worker land here too: that is meant, they belong to the current one.
                var addressed = row;
                // The same fresh look the addressed row got: a current worker idle a poll ago may be mid-turn now, and Choose would
                // then stop and resume it.
                await tracker.LookAsync(currentWorker.Id, cancellationToken);
                row = Find(state.Sessions(), currentWorker.Id) is { } looked && looked.State is SessionState.Working or SessionState.Waiting or SessionState.Idle
                    ? looked
                    : throw new SessionDeliveryException($"{addressed.Name} ({addressed.Id}) was replaced by {replacedJob}, which is no longer live; the node does not wake a replaced worker");
                redirected = true;
            }
            // The same request id said to this row again, by resume or relay, is the first's delivery, not a second one (PIL595).
            var deliveredKey = command.RequestId is { Length: > 0 } rid ? $"{row.Id}\n{rid}" : null;
            if (deliveredKey is not null)
            {
                ForgetDelivered();
                if (_delivered.TryGetValue(deliveredKey, out var first))
                {
                    return (first.Way, first.SessionId, first.Route, true);
                }
            }
            var replacedBy = command.Who == Flights.LegWatch.Who ? ReplacedBy(row, rows, state.CurrentWatchtower) : null;
            if (replacedBy is { } newer && Choose(row) == SayWays.Resumed)
            {
                // The node's own words go to a role's current session only (#542): this one was replaced, and resuming it would
                // bring back a conversation nobody is meant to be having. One still mid-turn is relayed to, not woken: the node
                // tells it that it is replaced before ending it (PIL556).
                throw new SessionDeliveryException($"{row.Name} ({row.Id}) was replaced by {newer.Id}, the current session of its role; the node does not wake a replaced session");
            }
            if (command.Who == Flights.LegWatch.Who && (compact || Choose(row) == SayWays.Resumed) && Flights.WindDown.Why(state, ledger, row) is { } windDown)
            {
                // The node's own words never wake a wound-down session, whatever path brought them here (PIL1479). A relay into a live one is not refused.
                throw new SessionDeliveryException($"{row.Name} ({row.Id}) is wound down ({windDown}); the node does not wake a wound-down session");
            }
            if (Reboot?.Stands == true && !ByOwner(command) && row is { Kind: SessionKind.Background, State: SessionState.Ended or SessionState.Failed } && Choose(row) == SayWays.Resumed)
            {
                // A reboot request that stands (#916) wakes no session that is not live, for the node's own say, a job's tell or a retried say: its words are refused
                // with the reason (a retry keeps its mark and asks again once the request ends); the person's own say still goes.
                throw new SessionDeliveryException($"{row.Name} ({row.Id}) is not live, and {Flights.RebootHold.Words}; its words are kept by the sender and go once the request ends");
            }
            if (Streams?.Invoke() is { } streams && streams.Handles(row))
            {
                // The node's own stream session (PIL855): the text is written to its standard input at once, read at its next step when
                // it is working, with no stop, no resume and no intercom. A compaction is /compact on that stdin, which only an idle
                // session takes: said into a turn it would be words.
                if (compact && row.State != SessionState.Idle)
                {
                    throw new SessionDeliveryException($"{row.Name} is {row.State.ToString().ToLowerInvariant()}, not idle: a compaction is only ever its next turn, never words said into one");
                }
                await streams.SendAsync(row, text, compact, cancellationToken);
                Remember(deliveredKey, SayWays.Streamed, null, null, command, text, began);
                return (SayWays.Streamed, null, null, false);
            }
            if (compact && row is not { Kind: SessionKind.Background, State: SessionState.Idle })
            {
                throw new SessionDeliveryException(row.Kind == SessionKind.Background
                    ? $"{row.Name} is {row.State.ToString().ToLowerInvariant()}, not idle: a compaction is only ever its next turn, never words said into one"
                    : $"{row.Name} is interactive: someone is at it, so /compact is typed there, not sent from here");
            }

            // A watchtower kept live is idle between turns with its process running: a message goes into that process over the intercom,
            // with no stop and no resume (PIL584). A compaction stays a resume, since /compact has to be the session's own next turn; a
            // failed direct relay (no live endpoint) falls back to the resume.
            var way = answersPrompt && row is { Kind: SessionKind.Background, State: SessionState.Waiting } ? SayWays.Resumed : Choose(row);
            parts.Choose = step.Elapsed;
            step.Restart();
            // The owner's say (from a pilot UI) to a background session that is not mid-turn is not relayed: Claude Code tags every
            // intercom message as a peer's, so only a resume lands it as the owner's own user turn (PIL625). A Working background
            // session is still relayed (a resume would cut its turn) and so is an interactive one (someone is at its terminal);
            // the result's Way says which happened.
            var ownerTurn = !compact && way == SayWays.Resumed && ByOwner(command);
            var from = ClaudeCliDelivery.RelayFrom(command.Who, Standing.IsThePersons(command));
            if (way == SayWays.Resumed && !compact && !ownerTurn && row is { Kind: SessionKind.Background, Role: SessionRole.Watchtower } && (row.State == SessionState.Idle || AsksInWords(row)))
            {
                var liveClock = Stopwatch.StartNew();
                try
                {
                    var liveRoute = await delivery.RelayAsync(new RelayRequest(row.Name, row.Kind, text, from, ReplyTo(rows, row, command.Who), row.SessionId, DirectOnly: true), cancellationToken);
                    Timings?.Record(SendTimings.Relay, liveClock.Elapsed, $"target={command.Target}");
                    parts.Deliver = step.Elapsed;
                    Remember(deliveredKey, SayWays.Relayed, null, liveRoute, command, text, began);
                    return (SayWays.Relayed, null, liveRoute, false);
                }
                catch (SessionDeliveryException)
                {
                    // No live endpoint, or it refused: wake it by the resume below.
                }
            }

            switch (way)
            {
                case SayWays.Resumed:
                    var resumeClock = Stopwatch.StartNew();
                    var resumedAs = await ResumeAsync(row, text, command, say, IsSenderRetried(command, say), compact, cancellationToken);
                    if (resumedAs is null)
                    {
                        // The job is in a turn (#1555) or its old process outlived the stop (#1206): a resume would cut the turn or run a second
                        // copy beside it, so the words go to the one running.
                        string liveRoute;
                        try
                        {
                            liveRoute = await delivery.RelayAsync(new RelayRequest(row.Name, row.Kind, text, from, ReplyTo(rows, row, command.Who), row.SessionId, DirectOnly: true), cancellationToken);
                        }
                        catch (SessionDeliveryException ex)
                        {
                            // Stopped and still exiting, so no live endpoint takes the words: say so, rather than a bare relay error that hides why the session sits stopped.
                            throw new SessionDeliveryException($"{row.Name} was not resumed (a turn in progress, or a stopped process still exiting after {GoneWait.TotalSeconds:0} s) and has no live endpoint for the words ({ex.Message}). Say it again: if a stopped process was still exiting, it resumes once that process is gone; if a turn was in progress, once the turn ends.");
                        }
                        parts.Deliver = step.Elapsed;
                        Remember(deliveredKey, SayWays.Relayed, null, liveRoute, command, text, began);
                        return (SayWays.Relayed, null, liveRoute, false);
                    }
                    Timings?.Record(SendTimings.Resume, resumeClock.Elapsed, $"target={command.Target}");
                    parts.Deliver = step.Elapsed;
                    Remember(deliveredKey, SayWays.Resumed, resumedAs, null, command, text, began);
                    return (SayWays.Resumed, resumedAs, null, false);
                default:
                    // A replaced session shares its name with its successor: it is reached by its session id only, never by the
                    // name, which would carry the words to the successor.
                    // The node's own say (a job's outcome, a card, a nudge) to a session it names by row id goes the same way when
                    // another live session shares the name: it is the node that knows which session it means, so it is not refused (#841).
                    var direct = replacedBy is not null || redirected || (command.Who == Flights.LegWatch.Who && HasLiveNamesakes(row, rows));
                    if (!direct)
                    {
                        RefuseAmbiguous(row, rows);
                    }
                    var relayClock = Stopwatch.StartNew();
                    var route = await delivery.RelayAsync(new RelayRequest(row.Name, row.Kind, text, from, ReplyTo(rows, row, command.Who), row.SessionId, DirectOnly: direct), cancellationToken);
                    Timings?.Record(SendTimings.Relay, relayClock.Elapsed, $"target={command.Target}");
                    parts.Deliver = step.Elapsed;
                    Remember(deliveredKey, SayWays.Relayed, null, route, command, text, began);
                    return (SayWays.Relayed, null, route, false);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// The node whose watchtower sent <paramref name="command"/> over the LAN under its grant, else null. The node is named by
    /// the watchtower's own session name (<c>de1-watchtower</c> after the grant's <c>/</c>), which is the prefix <c>--node</c>
    /// resolves; the grant's label (<c>user@machine</c> by default) is no node's name, so it is only the fallback.
    /// </summary>
    internal static string? FromAnotherWatchtower(CommandRequest command)
    {
        if (command.Grant is not { Length: > 0 } grant || !command.Who.EndsWith("-watchtower", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var session = command.Who[(command.Who.LastIndexOf('/') + 1)..];
        var node = session[..^"-watchtower".Length].ToUpperInvariant();
        return node.Length > 0 ? node : grant;
    }

    /// <summary>
    /// The session a say names: by its row id, else by its name when one live session has it. A name was refused
    /// ("There is no session de1-pilot-4d", 2026-10-28), though pilot sessions shows it and the intercom finds a session by it.
    /// </summary>
    public static SessionRow? Find(SessionRow[] rows, string idOrName) =>
        SessionNames.Find(rows, idOrName);

    /// <summary>
    /// The row a relayed message's answer goes to: the sender's, when it is a live session on this node other than the
    /// recipient; null for a person or a client, who reads the answer in the recipient's own reply.
    /// </summary>
    public static string? ReplyTo(SessionRow[] rows, SessionRow recipient, string? who) =>
        who is { Length: > 0 } && Find(rows, who) is { } sender && sender.Id != recipient.Id ? sender.Id : null;

    /// <summary>
    /// The job a worker's leg now names when that is not <paramref name="row"/>, else null; <paramref name="current"/> is that job's row when it is
    /// live (working, waiting or idle), else null. Not a worker row, or a leg that names no job: null.
    /// </summary>
    private string? ReplacedWorker(SessionRow row, SessionRow[] rows, out SessionRow? current)
    {
        current = null;
        if (row is not { Role: SessionRole.Worker, Flight: { Length: > 0 } flight, Leg: { Length: > 0 } leg }
            || state.Legs(flight).FirstOrDefault(l => l.Name == leg) is not { WorkerJob: { Length: > 0 } job }
            || job == row.Id)
        {
            return null;
        }
        current = rows.FirstOrDefault(r => r.Id == job && r.State is SessionState.Working or SessionState.Waiting or SessionState.Idle);
        return job;
    }

    /// <summary>A name or session id that only an ended worker row has, whose leg flies another job now: that row, so the say is refused as replaced and not as unknown.</summary>
    private SessionRow? FindReplacedWorker(SessionRow[] rows, string name) =>
        rows.Where(r => r.Role == SessionRole.Worker && (r.Name == name || r.SessionId == name || r.EarlierSessionIds?.Contains(name) == true)).OrderByDescending(r => r.StartedAt)
            .FirstOrDefault(r => ReplacedWorker(r, rows, out _) is not null);

    /// <summary>The live session that replaced <paramref name="row"/>: a background one of the same name and role, started later, that is not an earlier copy of it. Null when none.</summary>
    internal static SessionRow? ReplacedBy(SessionRow row, SessionRow[] rows, string? watchtower = null)
    {
        if (row.Kind == SessionKind.Background && row.Role == SessionRole.Watchtower && watchtower is { Length: > 0 }
            && rows.FirstOrDefault(r => r.Id == watchtower && r.Role == SessionRole.Watchtower) is { } current
            && current.State is SessionState.Working or SessionState.Waiting or SessionState.Idle)
        {
            // The watchtower role has one record: the keeper's. A row is replaced by it, never by a newer row the node is ending.
            return current.Id == row.Id ? null : current;
        }
        return ReplacedByNewest(row, rows);
    }

    private static SessionRow? ReplacedByNewest(SessionRow row, SessionRow[] rows) =>
        row.Kind != SessionKind.Background ? null
        : rows.Where(r => r.Id != row.Id && r.Kind == SessionKind.Background && r.Name == row.Name && r.Role == row.Role && r.StartedAt > row.StartedAt
                && r.State is SessionState.Working or SessionState.Waiting or SessionState.Idle
                && r.EarlierSessionIds?.Contains(row.SessionId) != true && row.EarlierSessionIds?.Contains(r.SessionId) != true)
            .OrderByDescending(r => r.StartedAt).FirstOrDefault();

    /// <summary>Whether <paramref name="row"/> waits because it reported blocked and ended its turn: it asks in words, and no prompt stands.</summary>
    public static bool AsksInWords(SessionRow row) =>
        row.State == SessionState.Waiting && string.Equals(row.Reported, ReportBook.Blocked, StringComparison.OrdinalIgnoreCase);

    /// <summary>The way to <paramref name="row"/>, or why there is none.</summary>
    public static string Choose(SessionRow row) => (row.Kind, row.State) switch
    {
        (SessionKind.Background, SessionState.Idle or SessionState.Ended or SessionState.Failed) => SayWays.Resumed,
        // Waiting by its own blocked report (#2243): its turn has ended and the listing has it idle, so the words are its next turn.
        (SessionKind.Background, SessionState.Waiting) when AsksInWords(row) => SayWays.Resumed,
        (SessionKind.Background, _) => SayWays.Relayed,
        (SessionKind.Interactive, SessionState.Working or SessionState.Waiting or SessionState.Idle) => SayWays.Relayed,
        _ => throw new SessionDeliveryException(
            $"{row.Name} is an interactive session that has ended: nothing reaches it until someone opens it again, and the node does not reopen someone's terminal"),
    };

    /// <summary>
    /// The intercom addresses a session by its name, and a name is not unique: refused when another live session has it
    /// too, rather than guessed. A session's own earlier copies (a resume leaves them, ended) are told apart by the relay.
    /// The node's own says (<see cref="Flights.LegWatch.Who"/>) are not refused: they go by session id, never by name.
    /// </summary>
    private static void RefuseAmbiguous(SessionRow row, SessionRow[] rows)
    {
        var namesakes = LiveNamesakes(row, rows);
        if (namesakes.Count > 0)
        {
            throw new SessionDeliveryException(
                $"{namesakes.Count + 1} live sessions are named {row.Name} ({string.Join(", ", namesakes.Select(r => r.Id).Prepend(row.Id))}), and the intercom finds a session by its name; rename one first (/rename)");
        }
    }

    private static List<SessionRow> LiveNamesakes(SessionRow row, SessionRow[] rows) =>
        rows.Where(r => r.Id != row.Id && r.Name == row.Name && r.State is SessionState.Working or SessionState.Waiting or SessionState.Idle).ToList();

    private static bool HasLiveNamesakes(SessionRow row, SessionRow[] rows) => LiveNamesakes(row, rows).Count > 0;

    /// <summary>
    /// The process a stop of this node's left (or a refused wait gave up on), per session id, with when it was noted on <see cref="Clock"/>:
    /// the next resume of that session waits for it, though the listing no longer shows its pid.
    /// </summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (int Pid, DateTimeOffset At)> _stoppedPids = new(StringComparer.Ordinal);

    /// <summary>
    /// How long the pid of a process this node stopped is remembered for a resume: the wait for it plus a margin. Past that the process is
    /// long gone and the pid may belong to an unrelated one, which a wait would take for the session's.
    /// </summary>
    private TimeSpan StoppedPidMemory => GoneWait + TimeSpan.FromSeconds(30);

    private void RememberStoppedPid(string id, int pid)
    {
        var now = Clock.GetUtcNow();
        // Pruned on write, so an ended session's entry does not outlive its memory for the node's life.
        foreach (var (key, value) in _stoppedPids)
        {
            if (now - value.At >= StoppedPidMemory)
            {
                _stoppedPids.TryRemove(new KeyValuePair<string, (int Pid, DateTimeOffset At)>(key, value));
            }
        }
        _stoppedPids[id] = (pid, now);
    }

    /// <summary>How long a stopped session's process is given to end before a resume is refused (#1206); a test shortens it.</summary>
    public TimeSpan GoneWait { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Waits for process <c>pid</c> to end, at most the given time (an await on its exit, never a spin); true when it is gone. A test replaces
    /// it with a fake. Null (a test's messenger) checks nothing; the node sets <see cref="WaitProcessGoneAsync"/>.
    /// </summary>
    public Func<int, TimeSpan, CancellationToken, Task<bool>>? WaitGone { get; init; }

    /// <summary>The real check: awaits the process's exit for at most <paramref name="wait"/>.</summary>
    internal static async Task<bool> WaitProcessGoneAsync(int pid, TimeSpan wait, CancellationToken cancellationToken)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            // Not this node's child to end: waited for, never killed.
            return await Flights.ProcessContainment.WaitForExitAsync(process, wait, TimeProvider.System, cancellationToken, killTree: false);
        }
        catch (ArgumentException)
        {
            return true; // no such process
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }

    private const string FolderGoneTail = " is gone, and a session is resumed in its own folder";

    /// <summary>The refusal for a session whose folder is gone: the one source of its wording, which <see cref="IsFolderGone"/> recognises (#1395).</summary>
    public static string FolderGone(string? name, string? cwd) => $"{name}'s folder {cwd}{FolderGoneTail}";

    /// <summary>True when <paramref name="error"/> is the folder-gone refusal built by <see cref="FolderGone"/>, possibly with a prefix or suffix added on its way out.</summary>
    public static bool IsFolderGone(string? error) => error is not null && error.Contains("'s folder ", StringComparison.Ordinal) && error.Contains(FolderGoneTail, StringComparison.Ordinal);

    /// <summary>True when <paramref name="error"/> carries Claude Code's own refusal "its saved state is missing" (#1766), anywhere in the text,
    /// e.g. <c>claude --bg --resume failed (1): ... Can't restart this session, its saved state is missing</c>. Only these words: a missing job folder is not it.</summary>
    public static bool IsSavedStateMissing(string? error) => error is not null && error.Contains("its saved state is missing", StringComparison.Ordinal);

    /// <summary>
    /// Resumes <paramref name="row"/>'s session. Null when it is still running: either Claude Code's job record shows it in a turn (#1555,
    /// nothing is stopped), or its old process outlived the stop. A resume then would cut the turn or start a second session beside it (#1206),
    /// so the caller relays to the live one instead. A compaction into a job in a turn is refused, never relayed.
    /// </summary>
    private async Task<string?> ResumeAsync(SessionRow row, string text, CommandRequest command, string said, bool senderRetries, bool compact, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(row.Cwd))
        {
            throw new SessionDeliveryException(FolderGone(row.Name, row.Cwd));
        }

        // Claude Code's own record of the job says whether it is in a turn (tempo active), which the row's Idle can lag behind: a resume
        // stops the session first, so it cut the turn short, and Claude Code then woke a copy on the person's default model and effort,
        // which the model check found and copied again (#1555: PIL1521's worker, 2026-12-01 12:39, two duplicate workers). The words
        // go to the running job instead, as for a Working row.
        // One that reported blocked reads as waiting from the report on, before its turn has ended (#2243).
        if ((row.State == SessionState.Idle || AsksInWords(row)) && tracker.Profile.JobTempo(row.SessionId) == ClaudeProfile.ActiveTempo)
        {
            if (compact)
            {
                // A compaction is only ever the session's next turn: relayed it would be a peer's words, and the callers would record it done.
                throw new SessionDeliveryException($"{row.Name} is working, not idle: a compaction is only ever its next turn, never words said into one");
            }
            await log.WriteLineAsync($"{row.Name} ({row.Id}): Claude Code shows its job in a turn (tempo {ClaudeProfile.ActiveTempo}) though its row reads {row.State.ToString().ToLowerInvariant()}; not stopped or resumed, the words go to it");
            await log.FlushAsync(CancellationToken.None);
            return null;
        }

        // From here a stop and a resume run to their end on their own bounds (each delivery step keeps its limit), not on the caller's
        // token: a node stop cancelling it would kill the claude child halfway and leave the worker stopped (PIL1543).
        var started = Clock.GetUtcNow();
        // The command that asked is waited for with it (#2126). A compaction is not retried by the next node, so its words are not kept.
        using var resuming = Commands?.Resuming(() => !compact && ledger?.LeftMidResume(LedgerIds(row)) == true);
        var task = Task.Run(() => ResumeToEndAsync(row, text, command, said, senderRetries, compact, resuming));
        var key = new object();
        _resuming[key] = (row.Name ?? row.Id, started, task);
        try
        {
            return await task;
        }
        finally
        {
            _resuming.TryRemove(key, out _);
        }
    }

    private readonly ConcurrentDictionary<object, (string Name, DateTimeOffset Started, Task Task)> _resuming = new();

    /// <summary>The resumes in flight: session name, when each began and its task.</summary>
    internal IReadOnlyList<(string Name, DateTimeOffset Started, Task Task)> ResumesInFlight => [.. _resuming.Values];

    /// <summary>
    /// Waits for the resumes in flight to end, up to <paramref name="budget"/> on <see cref="Clock"/> or the <paramref name="cancellationToken"/>,
    /// whichever comes first; a resume still running then is left for the next node to take up.
    /// </summary>
    public async Task DrainResumesAsync(TimeSpan budget, CancellationToken cancellationToken)
    {
        var pending = ResumesInFlight;
        if (pending.Count == 0)
        {
            return;
        }
        var drained = Task.WhenAll(pending.Select(p => p.Task.ContinueWith(static _ => { }, TaskScheduler.Default)));
        try
        {
            await drained.WaitAsync(budget, Clock, cancellationToken);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
        }
        var now = Clock.GetUtcNow();
        foreach (var (name, started, task) in pending)
        {
            await log.WriteLineAsync(task.IsCompleted
                ? $"node stop: waited for the resume of {name} ({(now - started).TotalMilliseconds:0} ms)"
                : $"node stop: gave up on the resume of {name} after {(now - started).TotalMilliseconds:0} ms; the next node takes it up");
        }
        await log.FlushAsync(CancellationToken.None);
    }

    /// <summary>The commands running, told of each resume one of them begins; null (a test's messenger) tells none.</summary>
    public RunningCommands? Commands { get; init; }

    private static string[] LedgerIds(SessionRow row) => [row.SessionId, row.Id, .. row.EarlierSessionIds ?? []];

    private async Task<string?> ResumeToEndAsync(SessionRow row, string text, CommandRequest command, string said, bool senderRetries, bool compact, RunningCommands.Resume? resuming)
    {
        var ids = LedgerIds(row);
        // The mark stays from just before the stop until the resume (ledger.Resumed clears it): a node that dies or gives up in between
        // leaves it, and the next node knows the session as interrupted, not ended (PIL1543). A failure this say reports clears it.
        ledger?.ResumeBegun(ids, command.Who, said, senderRetries, compact, Standing.IsThePersons(command), command.Unseen);
        try
        {
            var resumed = await ResumeToEndCoreAsync(row, text);
            if (resumed is null)
            {
                ledger?.ResumeAbandoned(ids);
            }
            else
            {
                resuming?.Delivered();
                // Inside the drained task, so a node that exits right after the resume leaves no mark on a session that was resumed.
                ledger?.Resumed(ids, compact ? SessionStartReasons.Compaction : "say");
            }
            return resumed;
        }
        catch (Exception ex)
        {
            ledger?.ResumeAbandoned(ids);
            // Claude Code's refusal for a missing saved state is final (#1766): recorded here, the one place every resume passes, so the
            // job tell, a card's own say and LegWatch's say all leave it for the cards to read.
            if (ex is SessionDeliveryException && IsSavedStateMissing(ex.Message))
            {
                ledger?.ResumeRefused(ids, ex.Message.ReplaceLineEndings(" "));
            }
            throw;
        }
    }

    private async Task<string?> ResumeToEndCoreAsync(SessionRow row, string text)
    {
        var cancellationToken = CancellationToken.None;
        using (tracker.BeginResume(row))
        {
            int? stoppedPid = null;
            int? rememberedPid = null;
            // A stop this node made a moment ago (a session end, which leaves the row ended), or a wait a refused say gave up on, left a
            // process that may still be exiting. Taken for an idle row too: its listing no longer shows a pid once the stop has dropped it.
            if (_stoppedPids.TryRemove(row.Id, out var earlier) && Clock.GetUtcNow() - earlier.At < StoppedPidMemory)
            {
                rememberedPid = earlier.Pid;
            }
            // A waiting row reaches here only to answer its prompt (AnswerPromptAsync): its process is stopped first, as an idle one's is.
            if (row.State is not (SessionState.Idle or SessionState.Waiting))
            {
                stoppedPid = rememberedPid;
            }
            else
            {
                // The process the session has just before its stop: claude stop returns, and the listing drops the pid, while that process
                // is still exiting. A resume in that gap finds the session "already running in the background" and starts a copy on the
                // person's defaults (--model opus, no name, no MCP config): 29 of 496 resumes on DE1 from 2026-11-30 to 12-01, among them
                // #1563's fixer 3ae0b115, woken as 541a1a11 on Opus at xhigh. So the resume waits for this process too.
                stoppedPid = WaitGone is null ? null : await tracker.PidNowAsync(row, cancellationToken);
                var captured = CaptureWatchers(row);
                await delivery.StopAsync(row.SessionId, cancellationToken);
                await EndWatchersAsync(row, captured);
            }
            // The pids are read from listings taken now, just before and after the stop, not the last poll's: that one may have ended and been
            // reused, and a wait on it would take another process for the session. Only a background row reaches here (Choose resumes no other kind).
            if (WaitGone is { } waitGone)
            {
                var nowPid = await tracker.PidNowAsync(row, cancellationToken);
                foreach (var pid in new[] { nowPid, stoppedPid, rememberedPid }.OfType<int>().Distinct())
                {
                    var exitClock = Stopwatch.StartNew();
                    var exited = await waitGone(pid, GoneWait, cancellationToken);
                    // The stop-to-exit time is logged (kind "stop-exit", outside the status rows) so GoneWait can be judged from real numbers.
                    Timings?.Record("stop-exit", exitClock.Elapsed, $"target={row.Id} pid={pid} exited={exited}");
                    if (!exited)
                    {
                        // Kept, so the say the refusal asks for waits on this process again even when the listing has dropped its pid.
                        RememberStoppedPid(row.Id, pid);
                        await log.WriteLineAsync($"{row.Name} ({row.Id}): process {pid} still runs after its stop; not resumed, the words go to it");
                        await log.FlushAsync(CancellationToken.None);
                        return null;
                    }
                }
            }
            var listedName = tracker.ListedName(row);
            // The options the node started the session with: by its ids (a compaction's continuation keeps the row's id and
            // earlier ids) and else by its name, which a compaction keeps too.
            var recorded = starts?.Find([row.SessionId, row.Id, .. row.EarlierSessionIds ?? []], [listedName, row.Name]);
            // A mismatched session (another model than it was started on) is resumed as a copy on its recorded options even when Claude Code has options on file,
            // and so is one whose flags on file lost the name or model it was started with (a copy an earlier resume made).
            var onFile = tracker.Profile.HasRespawnFlags(row.SessionId) && !tracker.IsMismatched(row.Id)
                && (recorded is null || tracker.Profile.RespawnFlagsCover(row.SessionId, recorded.Arguments));
            // The recorded name (--name at the start) wins over the listed one, which Claude Code retitles.
            var named = recorded?.Name ?? listedName;
            var resumed = await delivery.ResumeAsync(new ResumeRequest(row.SessionId, named, row.Cwd, text, RemoteControl: row.RemoteControlUrl is not null,
                StartOptions: recorded?.Arguments, OptionsOnFile: onFile), cancellationToken);
            if (tracker.IsMismatched(row.Id))
            {
                await log.WriteLineAsync($"{row.Name} ({row.Id}): resumed as a copy on its recorded options under the name {named}, after the old process was seen gone");
                await log.FlushAsync(CancellationToken.None);
            }
            tracker.CompleteResume(row.Id, resumed);
            return resumed;
        }
    }
}
