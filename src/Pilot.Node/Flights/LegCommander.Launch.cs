using System.Collections.Concurrent;
using Pilot.Contracts;
using Pilot.Node.Sessions;

namespace Pilot.Node.Flights;

/// <summary>
/// How a session starts without holding the commander's lock (PIL338): the command decides under the lock and reserves the
/// start (a second ask for the same planner, leg or reviewer is refused while it is out), then the plane is made ready and
/// the session started in the background, and the lock is taken again, briefly, to record the job, once the flight and leg
/// are seen to be as the reservation saw them. A start that fails, or finds them changed, clears the reservation and says so
/// on a card. The command answers once the start is up, or after <see cref="StartAnswerWithin"/> with "started" and the card
/// to follow: a launcher that takes half a minute never holds another flight's command behind it.
/// </summary>
public sealed partial class LegCommander
{
    /// <summary>
    /// How long a command waits for its session start, once the launcher has been asked, before it answers "started" and leaves
    /// the rest to a card.
    /// </summary>
    public TimeSpan StartAnswerWithin { get; init; } = TimeSpan.FromMilliseconds(500);

    /// <summary>How long a command waits for the plane to be made ready (the work before the launcher is asked) before it answers "started" all the same.</summary>
    public TimeSpan StartReadyWithin { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>The card a start that failed, or was given up as the flight moved on meanwhile, leaves.</summary>
    public const string StartFailedKind = "start-failed";

    // What is being started, by reservation: one planner, one leg session (validator, worker, go-around) and one reviewer at a time
    // a flight. The value is the reservation itself, so a start that was replaced meanwhile finds it is no longer the current one.
    private readonly ConcurrentDictionary<string, Reservation> _starting = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// How long a start reservation may be out before it is given up (PIL530): longer than the launcher's own timeout (two
    /// minutes) plus <see cref="StartReadyWithin"/>. A start whose task never ends (a launcher that hangs) otherwise holds its
    /// key, and so the role, for good.
    /// </summary>
    public TimeSpan StartBound { get; init; } = TimeSpan.FromMinutes(2) + TimeSpan.FromSeconds(15);

    /// <summary>One start's hold on its key: the reservation itself (a replaced start finds it is no longer the current one), when it was made and what it was for.</summary>
    private sealed class Reservation(DateTimeOffset at, string what, string subject, CardChoice? again)
    {
        public DateTimeOffset At { get; } = at;
        public string What { get; } = what;
        public string Subject { get; } = subject;
        public CardChoice? Again { get; } = again;
    }

    /// <summary>
    /// Whether a start is out for the key. A reservation out longer than <see cref="StartBound"/> is given up here: its key is
    /// cleared (its late result, if it ever comes, stops its session quietly) and a card says what was stuck and for how long.
    /// </summary>
    private bool IsStarting(string key)
    {
        if (!_starting.TryGetValue(key, out var held))
        {
            return false;
        }
        var outFor = time.GetUtcNow() - held.At;
        if (outFor < StartBound)
        {
            return true;
        }
        if (EndStart(key, held))
        {
            state.RaiseCard(CardBin.Ring, StartFailedKind, held.Subject, $"{held.What} was stuck starting for {(int)outFor.TotalSeconds} s and was given up",
                $"Its start did not answer within {(int)StartBound.TotalSeconds} s, so it no longer holds its place: the next start is accepted.", held.Again is null ? null : [held.Again]);
        }
        return false;
    }

    // The starts the command running on this flow began, for it to wait on; null outside a command.
    private readonly AsyncLocal<List<Launch>?> _launched = new();

    private static string PlanKey(string code) => $"plan:{code}";

    private static string LegsKey(string code) => $"legs:{code}";

    private static string ReviewKey(string code) => $"review:{code}";

    // Completed, and replaced by a fresh one, each time a start reservation is removed: what a test awaits instead of polling Starting.
    private volatile TaskCompletionSource _startEnded = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private bool EndStart(string key, Reservation held)
    {
        var removed = _starting.TryRemove(KeyValuePair.Create(key, held));
        if (removed)
        {
            Interlocked.Exchange(ref _startEnded, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
        }
        return removed;
    }

    /// <summary>
    /// Completes once no leg session or reviewer start is out for the flight (visible to tests). It waits on the removal of the
    /// reservation, never on a timer; <paramref name="ceiling"/> only bounds a start that never ends.
    /// </summary>
    internal async Task WhenNotStartingAsync(string code, TimeSpan ceiling, CancellationToken ct = default)
    {
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bound.CancelAfter(ceiling);
        while (true)
        {
            var ended = _startEnded.Task;
            if (!Starting(code))
            {
                return;
            }
            await ended.WaitAsync(bound.Token);
        }
    }

    /// <summary>A leg session or a reviewer of the flight is being started: the sweep leaves its next step until it is up.</summary>
    internal bool Starting(string code) => IsStarting(LegsKey(code)) || IsStarting(ReviewKey(code));

    /// <summary>A leg session start (worker, ticker, validator, go-around) of the flight is out and not recorded yet (#1724).</summary>
    internal bool LegsStarting(string code) => IsStarting(LegsKey(code));

    private void RefuseIfStarting(string key, string what, bool coalesce = false)
    {
        if (IsStarting(key))
        {
            // A start asked again while it is live (PIL575): in progress, not refused. One out past StuckAfter is refused as before.
            if (coalesce && _starting.TryGetValue(key, out var held) && time.GetUtcNow() - held.At < StuckAfter)
            {
                throw new InProgressException($"{what} is being started");
            }
            throw new FlightException($"{what} is being started already: wait for its card, or for it to show");
        }
    }

    /// <summary>One start under way: its answer to the command is <see cref="Done"/>, null when it is up or given up silently, else why not.</summary>
    private sealed class Launch(string what, bool quiet)
    {
        public string What { get; } = what;

        /// <summary>Failure is the start's own to say (never the command's error): a review that could not start.</summary>
        public bool Quiet { get; } = quiet;

        public Task<string?> Done { get; set; } = Task.FromResult<string?>(null);

        /// <summary>Completed once the plane is ready and the launcher is being asked: from then on the start is as slow as the launcher.</summary>
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>0 open; 1 the command answered "started", so a failure goes to a card; 2 the failure is the command's to report.</summary>
        public int Decided;
    }

    /// <summary>
    /// Starts a session outside the lock, to be called under it with the reservation <paramref name="key"/> free. <paramref name="start"/>
    /// readies the plane, calls the action it is given as the launcher is asked, and starts the session, returning its job; <paramref name="record"/> runs under the lock again with the
    /// job and returns null once it recorded it, or why the flight is no longer as it was (the job is then stopped);
    /// <paramref name="after"/> runs once it did, with the lock let go: it may ask GitHub.
    /// </summary>
    /// <param name="replacing">Takes the reservation over from a start still out, which then gives itself up silently.</param>
    /// <param name="failed">Runs under the lock when the start threw (not when the flight merely moved on), whoever is told of it.</param>
    /// <param name="quietFailure">Says a failure itself (its text), under the lock, where the command is never told it.</param>
    private void Launching(string key, string what, string subject, CardChoice? again, Func<Action, Task<string>> start, Func<string, string?> record,
        Func<Task>? after = null, bool replacing = false, Func<string, Task>? quietFailure = null, string? model = null, Action? failed = null)
    {
        RefuseIfRebooting();
        RefuseIfMoving(key, what);
        var token = new Reservation(time.GetUtcNow(), what, subject, again);
        if (!replacing && IsStarting(key))
        {
            throw new FlightException($"{what} is being started already: wait for its card, or for it to show");
        }
        _starting[key] = token;
        // Counted by admission from now, before the tracker lists it: a model it is started with, none leaving it to Claude Code's (Opus).
        var code = key[(key.IndexOf(':') + 1)..];
        Slots.Begin(key, token, what.Split(',')[0], code, key.StartsWith("plan:", StringComparison.Ordinal) ? AdmissionRole.Planner : key.StartsWith("review:", StringComparison.Ordinal) ? AdmissionRole.Reviewer : AdmissionRole.Worker, model);
        var launch = new Launch(what, quietFailure is not null);
        launch.Done = Task.Run(async () =>
        {
            string? job = null;
            string? failure = null;
            StartCauseException? cause = null;
            var current = true;
            var recorded = false;
            var threw = false;
            try
            {
                job = await start(() => launch.Entered.TrySetResult());
                await _one.WaitAsync(CancellationToken.None);
                try
                {
                    current = _starting.TryGetValue(key, out var held) && ReferenceEquals(held, token);
                    if (current)
                    {
                        failure = record(job);
                        if (failure is not null)
                        {
                            EndFixDueOfStart(key);
                        }
                        if (failure is null)
                        {
                            state.CloseCardsAbout(subject, $"{what} started", StartFailedKind);
                            StartCameUp(key, what);
                            recorded = true;
                        }
                    }
                }
                finally
                {
                    EndStart(key, token);
                    Slots.End(key, token);
                    _one.Release();
                }
                if (!current || failure is not null)
                {
                    // Taken over by a later start, or the flight moved on while this one was out: the session started is of no use.
                    await StopQuietly(job, CancellationToken.None);
                }
                else if (recorded && after is not null)
                {
                    // What follows a start is GitHub's (a review's marks on its PR): asked without the lock.
                    await after();
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Before the start is let go, so no sweep finds it over with the turn still kept.
                if (_starting.TryGetValue(key, out var mine) && ReferenceEquals(mine, token))
                {
                    EndFixDueOfStart(key);
                }
                EndStart(key, token);
                Slots.End(key, token);
                failure = ex.Message;
                threw = true;
                cause = ex as StartCauseException;
                if (job is not null)
                {
                    await StopQuietly(job, CancellationToken.None);
                }
            }
            if (failure is null || !current)
            {
                return null;
            }
            if (threw && failed is not null)
            {
                await _one.WaitAsync(CancellationToken.None);
                try
                {
                    failed();
                }
                finally
                {
                    _one.Release();
                }
            }
            // A start that failed: the ledger counts the second and later ones of a session as waste, by the session the start made (its
            // Claude session id, as the spend is kept by), or none (empty) when no session came up or it is not listed yet (#533).
            if (Ledger is not null && what.IndexOf(',') is > 0 and var comma)
            {
                var made = job is null ? null : state.Sessions().FirstOrDefault(s => s.Id == job)?.SessionId;
                Ledger.Mark(new WasteMark(WasteKinds.FailedStart, subject.StartsWith(Verbs.FlightTargetPrefix, StringComparison.Ordinal) ? subject[Verbs.FlightTargetPrefix.Length..].Split('/')[0] : null, null, what[..comma], made ?? "", 0, failure, time.GetUtcNow()));
            }
            if (cause is not null)
            {
                // A cause the launcher knows (PIL191): a line on the one card about it, whoever is told, instead of a start-failed card of its own.
                await _one.WaitAsync(CancellationToken.None);
                try
                {
                    RaiseStartCause(cause, key, what, subject, again);
                }
                finally
                {
                    _one.Release();
                }
            }
            if (quietFailure is not null && cause is null)
            {
                await _one.WaitAsync(CancellationToken.None);
                try
                {
                    await quietFailure(failure);
                }
                finally
                {
                    _one.Release();
                }
                return failure;
            }
            // Told to the command when it still waits; else on a card, for the person to retry from.
            if (Interlocked.CompareExchange(ref launch.Decided, 2, 0) == 0 || cause is not null)
            {
                return failure;
            }
            // Needs someone: the start was tried and refused, and nothing retries it by itself.
            state.RaiseCard(CardBin.Ring, StartFailedKind, subject, $"{what} did not start: {Clip(failure.Split('\n')[0])}",
                $"The node tried to start it and was refused, and it will not try again by itself: {failure}", again is null ? null : [again]);
            return failure;
        }, CancellationToken.None);
        _launched.Value?.Add(launch);
    }

    /// <summary>
    /// Waits for the starts a command began, at most <see cref="StartAnswerWithin"/>. What is still out is answered "started"
    /// (its card follows when it is up, or fails); a start that failed meanwhile is the command's error.
    /// </summary>
    private async Task<(string? Made, string? Error)> AwaitLaunchesAsync(List<Launch> launches)
    {
        if (launches.Count == 0)
        {
            return (null, null);
        }
        await Task.WhenAll(launches.Select(async l =>
        {
            // The plane's readying is work, not a launcher that hangs: it is waited for, up to a cap; the launcher's own time is not.
            await Task.WhenAny(l.Done, l.Entered.Task, Task.Delay(StartReadyWithin));
            await Task.WhenAny(l.Done, Task.Delay(StartAnswerWithin));
        }));
        var still = new List<string>();
        string? error = null;
        foreach (var launch in launches)
        {
            if (!launch.Done.IsCompleted && Interlocked.CompareExchange(ref launch.Decided, 1, 0) == 0)
            {
                still.Add(launch.What);
                continue;
            }
            var failure = await launch.Done;
            if (failure is not null && !launch.Quiet)
            {
                error ??= failure;
            }
        }
        return (still.Count > 0 ? $"started {string.Join(" and ", still)}: its card says when it is up, or why not" : null, error);
    }

    /// <summary>
    /// The leg row as it is now when it and its flight are still as the reservation saw them (the flight flying, the leg in the
    /// same state with the same sessions), else null: a leg removed, flown, or sent round meanwhile.
    /// </summary>
    private LegRow? Unchanged(string code, LegRow seen) => Unchanged(code, seen, held: false);

    /// <summary>
    /// <see cref="Unchanged(string, LegRow)"/> for the finish paths: a flight that is held (a connect while the check reruns) still
    /// lets its leg be recorded done. A landed, missing or folded flight still counts as changed.
    /// </summary>
    private LegRow? UnchangedFinishing(string code, LegRow seen) => Unchanged(code, seen, held: true);

    private LegRow? Unchanged(string code, LegRow seen, bool held)
    {
        if (state.Flights().FirstOrDefault(f => f.Code == code) is not { } flight
            || !(flight.State == FlightState.Flying || (held && flight.State == FlightState.Held))
            || state.Legs(code).FirstOrDefault(l => l.Name == seen.Name) is not { } now)
        {
            return null;
        }
        return now.State == seen.State && now.Worker == seen.Worker && now.WorkerJob == seen.WorkerJob && now.Validation == seen.Validation
            && now.Validator == seen.Validator && now.ValidatorJob == seen.ValidatorJob && now.GoArounds == seen.GoArounds
            ? now
            : null;
    }

    /// <summary>The model a worker on <paramref name="leg"/> starts with: the leg's own wins, else the worker role's; none leaves it to Claude Code's.</summary>
    private string? WorkerModel(LegRow leg) => leg.Model ?? Models.Model(RoleModels.Worker);

    /// <summary>
    /// Whether the wake of <paramref name="leg"/>'s worker, whose wait has come, waits for admission (#1211): a waiting leg held nothing, so another flight
    /// may have taken the repo meanwhile. Asked as a start asks, its own live worker left out of the count; while it waits the leg's Queued says why, and
    /// once admitted Queued is cleared and its flight stamped admitted.
    /// </summary>
    public bool WakeWaits(FlightRow flight, LegRow leg)
    {
        var (model, _) = Models.WorkerFor(leg.Model, leg.Effort, leg.GoArounds + 1);
        var self = leg.Worker is { } worker ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) { worker } : null;
        return AdmissionWaits(AdmissionRole.Worker, model, flight, leg, self);
    }

    /// <summary>
    /// Asks admission whether a session of <paramref name="role"/> may start for <paramref name="flight"/> now, beside the 5-hour
    /// window's <see cref="StartGate"/>. True: it waits, its why recorded on the leg (or the flight, for a planner or reviewer) as
    /// the queued reason a row carries; no card, no stall, and the sweep asks again. False: it may go, any queued reason cleared;
    /// admitted to break a wait-for cycle, one card says so naming both flights.
    /// </summary>
    private bool AdmissionWaits(AdmissionRole role, string? model, FlightRow flight, LegRow? leg, IReadOnlySet<string>? replacing = null, bool look = false)
    {
        string? why = null;
        string? behind = null;
        if (look)
        {
            // Only looking (no claim, no lease, no card): a wait is recorded as below and ends the start; let by, nothing is written, as the start asks in full.
            if (Slots.Look(role, model, flight, replacing) is not AdmissionDecision.Wait looked)
            {
                return false;
            }
            why = looked.Why;
            behind = looked.Behind;
        }
        else
        switch (Slots.Ask(role, model, flight, replacing))
        {
            case AdmissionDecision.Wait wait:
                why = wait.Why;
                behind = wait.Behind;
                break;
            case AdmissionDecision.AdmitToBreakCycle breaking:
                Slots.SayCycle(Verbs.FlightTarget(flight.Code), breaking.Card);
                break;
        }
        Slots.PublishState();
        // PIL1749: every ask that still waits stamps QueuedAt; the row is written when the words or who it is behind change, or the stamp is a refresh old.
        var askedAt = time.GetUtcNow();
        if (leg is not null)
        {
            if (state.Legs(flight.Code).FirstOrDefault(l => l.Name == leg.Name) is { } now
                && (now.Queued != why || (why is not null && (now.QueuedAt is not { } last || askedAt - last >= FlightPhases.QueuedRefresh))))
            {
                // Stamped before Queued is cleared: a CI look between the two writes then still sees the wait open, never a cleared wait with no end.
                if (why is null && now.Queued is not null)
                {
                    StampAdmitted(flight.Code);
                }
                state.PutLeg(now with { Queued = why, QueuedAt = why is null ? null : askedAt });
            }
        }
        else
        {
            // One write sets Queued and, when the wait ends, AdmittedAt, so a CI look never sees one without the other.
            state.UpdateFlight(flight.Code, f =>
            {
                if (f.Queued == why && f.QueuedBehind == behind && (why is null || f.QueuedAt is { } last && askedAt - last < FlightPhases.QueuedRefresh))
                {
                    return f;
                }
                var ended = why is null && f.Queued is not null;
                // QueuedSince is the wait's start: kept while Queued was already set (its text and who it is behind may change between sweeps).
                DateTimeOffset? since = why is null ? null : f.Queued is not null ? f.QueuedSince ?? askedAt : askedAt;
                return f with { Queued = why, QueuedSince = since, QueuedAt = why is null ? null : askedAt, QueuedBehind = why is null ? null : behind, AdmittedAt = ended ? askedAt : f.AdmittedAt };
            });
        }
        return why is not null;
    }

    /// <summary>
    /// PIL1749: another hold (the start gate, GitHub's pause) keeps the sweep from asking admission for a start whose flight, or leg, carries an
    /// admission wait: that hold's own reason replaces the old words, so a queued line never reads 'waiting for memory' while something else holds
    /// the start. QueuedAt is now, QueuedSince kept, QueuedBehind cleared, AdmittedAt not stamped (the wait goes on). No wait recorded: nothing written
    /// (the start's Handled card says what holds it). Written when the words change or the stamp is a refresh old, as an ask is.
    /// <paramref name="review"/>: the held start is the flight's review, and its wait is written even where none was. A review a hold lets go
    /// keeps Review null, and with nothing queued admission read the flight as wanting nothing: it fell out of the ranking that lets a flight
    /// whose only step left is its review go first (#1521), and when the hold lifted the sweep took the queued flights first (SE1, 2026-12-15
    /// 08:27: card PIL193c17 held PIL193's re-review at 08:04, PIL229's leg took the repo at 08:27:10, and PIL193 asked 26 s later).
    /// </summary>
    private void HoldReplacesWait(string code, string? legName, string reason, bool review = false)
    {
        var at = time.GetUtcNow();
        if (legName is not null)
        {
            if (state.Legs(code).FirstOrDefault(l => l.Name == legName) is { Queued: not null } leg
                && (leg.Queued != reason || leg.QueuedAt is not { } last || at - last >= FlightPhases.QueuedRefresh))
            {
                state.PutLeg(leg with { Queued = reason, QueuedAt = at });
            }
            return;
        }
        state.UpdateFlight(code, f => f.Queued is null && !review || f.Queued == reason && f.QueuedBehind is null && f.QueuedAt is { } last && at - last < FlightPhases.QueuedRefresh
            ? f
            : f with { Queued = reason, QueuedAt = at, QueuedBehind = null, QueuedSince = f.QueuedSince ?? at });
    }

    /// <summary>GitHub's pause as a queued reason (PIL1749).</summary>
    private string PauseReason(DateTimeOffset until) => $"waiting for GitHub's rate limit until {until.ToLocalTime():HH:mm}";

    /// <summary>The leg a sweep step starts (its name), or null for a step that is the flight's own (a reviewer, a PR).</summary>
    private static string? StartedLegOf(CommandRequest step) => step.Verb == Verbs.StartLeg ? step.Target.Split('/')[^1] : null;

    /// <summary>PIL1321: records that the flight's admission wait ended now (<see cref="FlightRow.AdmittedAt"/>), for the CI red clock.</summary>
    internal void StampAdmitted(string code)
    {
        var at = time.GetUtcNow();
        state.UpdateFlight(code, f => f with { AdmittedAt = at });
    }

    /// <summary>
    /// An issue that carries the <c>pilot: priority</c> label beside the Priority field: the field is set from the label (High when it is empty,
    /// its own value kept otherwise) and the label removed, so it happens once. Returns the level the field has after; a refusal leaves it as it
    /// was (the next start tries again) and never blocks a start.
    /// </summary>
    private static async Task<IssuePriority?> MigratePriorityLabelAsync(ITracker tracker, FlightRow flight, IssuePriority? level, CancellationToken cancellationToken)
    {
        var now = level;
        try
        {
            if (level is null)
            {
                await tracker.SetPriorityAsync(flight.RepoPath, flight.Issue, IssuePriority.High, cancellationToken);
                now = IssuePriority.High;
            }
            await tracker.RemoveLabelAsync(flight.RepoPath, flight.Issue, PilotMarks.Priority, cancellationToken);
        }
        catch (FlightException)
        {
        }
        return now;
    }

    /// <summary>GitHub's budget the prime asks whether a read was answered or refused; the node's shared one, a test gives its own.</summary>
    public GhBudget GhBudget { get; set; } = NodeTraffic.Shared.GhBudget;

    /// <summary>Whether GitHub can be reached (#1934): the guards of a take-back or a push read it after a read that came back empty; the node's shared one, a test gives its own.</summary>
    public GitHubReach GitHubReach { get; set; } = NodeTraffic.Shared.GitHubReach;

    // What each flight's issue was last read for by PrimeAsync: the step (or planner ask) and the issue's UpdatedAt the repo sweep had then.
    // Lock-free: one writer per flight code at a time in practice, and a lost update only costs one extra read.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _primed = new(StringComparer.OrdinalIgnoreCase);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> _primedAt = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The node's own write to a flight's issue (a hold or its label): the next prime reads again instead of trusting the kept read.</summary>
    internal void ForgetPrime(string code)
    {
        _primed.TryRemove(code, out _);
        _primedAt.TryRemove(code, out _);
    }

    /// <summary>Whether a read of the flight's issue is kept (either half of it): a landed or archived flight keeps none.</summary>
    internal bool HoldsPrime(string code) => _primed.ContainsKey(code) || _primedAt.ContainsKey(code);

    /// <summary>Drops the kept read of every flight that landed or is gone (archived), so the two maps hold only flights still in the air.</summary>
    private void ForgetLandedPrimes()
    {
        var live = state.Flights().Where(f => f.State != FlightState.Landed).Select(f => f.Code).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var code in _primed.Keys.Concat(_primedAt.Keys).Where(c => !live.Contains(c)).ToList())
        {
            ForgetPrime(code);
        }
    }

    /// <summary>The longest a kept read of a flight's issue is trusted: a Priority edited on the board in GitHub does not touch the issue's updatedAt, so it is seen within this.</summary>
    internal static readonly TimeSpan PrimeMaxAge = TimeSpan.FromMinutes(45);

    private string PrimeKey(FlightRow flight, string step)
    {
        // The repo sweep's read of the issue (its UpdatedAt) is what tells this node the issue changed, at no GitHub cost of its own.
        var seen = state.Issues().FirstOrDefault(i => i.Number == flight.Issue && string.Equals(i.Repo, flight.Repo, StringComparison.OrdinalIgnoreCase))?.UpdatedAt;
        // The node's own Priority writes (which leave updatedAt alone) read the issue again too; the age bound is checked in PrimeAsync.
        return $"{step}|{seen?.UtcTicks}|{state.PriorityWrites(flight.Repo, flight.Issue)}";
    }

    /// <summary>
    /// Reads the Priority field of the flight's issue at a start, and its <c>pilot: priority</c> label where the repo has no field (its PR's is on the row): taking it off puts the flight back under the rules.
    /// Once per flight per change (#1403): the sweep asked every minute for each flight a gate held, nine at once on SE1 (2026-11-27), about 1,100 GraphQL points an hour.
    /// </summary>
    /// <param name="step">What the read is for (the due step's verb and target, or the planner ask). The same step on an issue the repo sweep saw unchanged is not read again; null reads every time (a person's command).</param>
    internal async Task PrimeAsync(FlightRow flight, CancellationToken cancellationToken, string? step = null)
    {
        var key = step is null ? null : PrimeKey(flight, step);
        if (key is not null && _primed.TryGetValue(flight.Code, out var last) && last == key
            && _primedAt.TryGetValue(flight.Code, out var at) && time.GetUtcNow() - at < PrimeMaxAge)
        {
            return;
        }
        using var scope = GhCallCounter.Scope("LegCommander.Prime");
        await PrimeCoreAsync(flight, cancellationToken, key);
    }

    private async Task PrimeCoreAsync(FlightRow flight, CancellationToken cancellationToken, string? key)
    {
        // A flight waiting on a connected flight reads nothing (pilot #1293): no issue fields, no labels, until the release to Flying starts it.
        if ((state.Flights().FirstOrDefault(f => f.Code == flight.Code)?.State ?? flight.State) == FlightState.Held)
        {
            return;
        }
        try
        {
            if (flights.Trackers?.Of(flight.Tracker) is { } tracker)
            {
                var read = await tracker.PriorityAsync(flight.RepoPath, flight.Issue, cancellationToken);
                var labels = await tracker.LabelsAsync(flight.RepoPath, flight.Issue, cancellationToken);
                // A read made while GitHub refused answered nothing real (no field, no labels): not taken as fresh, so the next sweep reads again,
                // and the flight's row keeps the last values it had until GitHub answers.
                // The same when GitHub could not be reached (#1934): a read with no answer is no labels, and it would be kept for 45 minutes.
                if (GhBudget.HeldUntil() is not null || GitHubReach.IsDown)
                {
                    return;
                }
                if (key is not null)
                {
                    _primed[flight.Code] = key;
                    _primedAt[flight.Code] = time.GetUtcNow();
                }
                else
                {
                    _primed.TryRemove(flight.Code, out _);
                }
                // A hold put on GitHub while this node was down (or from another node) is read here, before the start is gated: the same hold
                // row the repo sweep writes, so a held flight starts nothing on a wake before the sweep's first read has got to its repo.
                // Only a label seen holds: a read that failed answers no labels, and a hold is never released from it.
                if (flight.Tracker == TrackerKind.GitHub && labels.Contains(PilotMarks.Hold, StringComparer.OrdinalIgnoreCase)
                    && state.Flights().FirstOrDefault(f => f.Code == flight.Code) is { State: not FlightState.Landed, OnHold: null })
                {
                    string[]? comments = null;
                    try
                    {
                        comments = await LabelHold.CommentsAsync(github, flight.RepoPath, flight.Issue, cancellationToken);
                    }
                    catch (FlightException)
                    {
                        // The why is not read; the hold stands as "held on GitHub".
                    }
                    await LabelHold.ApplyAsync(state, github, time, flight.Code, comments, cancellationToken);
                }
                var hasLabel = labels.Contains(PilotMarks.Priority, StringComparer.OrdinalIgnoreCase);
                var level = read.Level;
                if (read.HasField && hasLabel)
                {
                    level = await MigratePriorityLabelAsync(tracker, flight, read.Level, cancellationToken);
                }
                // Where the repo has the field it is the only source; the label counts only where there is none.
                Slots.SetIssuePriority(flight.Code, !read.HasField && hasLabel);
                var hasField = read.HasField;
                var human = labels.Contains(PilotMarks.HumanVerification, StringComparer.OrdinalIgnoreCase);
                var siblings = labels.Contains(PilotMarks.SiblingSource, StringComparer.OrdinalIgnoreCase);
                state.UpdateFlight(flight.Code, f => f.HasPriorityField == hasField && f.IssuePriority == level && f.HumanVerification == human && f.SiblingSource == siblings
                    ? f
                    : f with { HasPriorityField = hasField, IssuePriority = level, HumanVerification = human, SiblingSource = siblings });
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Labels that cannot be read leave the flight as the row says (its PR's label): a start never waits on a tracker.
        }
    }
}
