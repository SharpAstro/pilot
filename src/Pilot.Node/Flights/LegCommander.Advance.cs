using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;
using Pilot.Contracts;
using Pilot.Node.Sessions;

namespace Pilot.Node.Flights;

/// <summary>
/// The node's advance loop: what each flight is due next (a planner, a leg, a review, a PR) and the step it takes.
/// </summary>
public sealed partial class LegCommander
{
    /// <summary>The kind of card that says a flight's next step waits, or did not go.</summary>
    public const string NextStepKind = "next-step";

    // The step each flight's advance last carded: said once, not every sweep, until the flight moves on.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _rung = new(StringComparer.Ordinal);

    // The step each flight's advance was refused once: one miss rings nothing and the next sweep tries again; a second miss of the same step rings.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _missedOnce = new(StringComparer.Ordinal);

    /// <summary>The end of the pause GitHub's rate limit put on a flight's next step (or its review-notes plan), kept until the step has run, even once the time has passed; null when none.</summary>
    public DateTimeOffset? GitHubPauseOf(string code) => _stepHeldUntil.TryGetValue(code, out var until) ? until : null;

    /// <summary>Tests: sets or lifts (null) the pause GitHub's rate limit puts on a flight's next step, as a refused start does.</summary>
    internal void SetGitHubPause(string code, DateTimeOffset? until)
    {
        if (until is { } at)
        {
            _stepHeldUntil[code] = at;
        }
        else
        {
            _stepHeldUntil.TryRemove(code, out _);
        }
    }

    // When each flight's next step may be asked again after GitHub's rate limit refused it (the limit's reset, or UnknownReset past then when unknown).
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> _stepHeldUntil = new(StringComparer.Ordinal);

    /// <summary>The latch's key for a step: the verb as well as the target, as open-pr and start-review share flight/&lt;code&gt;, so a latched one opened by hand does not skip the other.</summary>
    private static string LatchKey(CommandRequest step) => $"failed {step.Verb} {step.Target}";

    /// <summary>
    /// Latches the flight's next step (<see cref="_rung"/>) and ends its admission wait: a latched flight is no longer waiting for the repo, so admission
    /// stops ranking it first (AdmissionPhases reads a Queued flight as Ready) and its peers stop waiting behind a step the sweep skips at every look
    /// (39 flights waited behind PIL1776). Stamped admitted first, as <see cref="AdmissionWaits"/> does, then the leg's and the flight's wait rows cleared.
    /// </summary>
    private void Latch(string code, string key)
    {
        _rung[code] = key;
        // Nor does the node bring a review's fix by a step it no longer tries.
        EndFixDue(code);
        // A step latched is no longer waiting for GitHub, whatever an earlier outage stamped.
        ClearGitHubAway(code);
        var legs = state.Legs(code).Where(l => l.Queued is not null || l.QueuedAt is not null).ToList();
        if (legs.Count == 0 && state.Flights().FirstOrDefault(f => f.Code == code) is not { Queued: not null } and not { QueuedAt: not null })
        {
            return;
        }
        StampAdmitted(code);
        foreach (var leg in legs)
        {
            if (state.Legs(code).FirstOrDefault(l => l.Name == leg.Name) is { } now)
            {
                state.PutLeg(now with { Queued = null, QueuedAt = null });
            }
        }
        state.UpdateFlight(code, f => f with { Queued = null, QueuedAt = null, QueuedSince = null, QueuedBehind = null });
    }

    /// <summary>Awaits a start-leg, start-review or open-pr step; one that went through lifts the flight's latch (an exception skips the lift).</summary>
    private async Task Lifting(string target, Task step)
    {
        await step;
        LiftLatch(CodeOf(target));
    }

    /// <summary>A step of the flight that went through (also one that only came to wait for admission) lifts its latch and noted miss: the sweep takes the step once its turn comes.</summary>
    private void LiftLatch(string code)
    {
        _rung.TryRemove(code, out _);
        _missedOnce.TryRemove(code, out _);
        _movedOnce.TryRemove(code, out _);
    }

    /// <summary>True when this refusal of <paramref name="key"/> is the flight's first (it is noted and nothing rings); false on the second in a row, which rings.</summary>
    private bool FirstMiss(string code, string key)
    {
        if (_missedOnce.TryGetValue(code, out var seen) && seen == key)
        {
            _missedOnce.TryRemove(code, out _);
            return false;
        }
        _missedOnce[code] = key;
        return true;
    }

    // The step each flight's advance was last refused as Moved, and when first (#1982): a Moved refusal of the same step waits for StuckAfter,
    // then counts as a miss again, so a writer that moves the flight on every sweep still rings. It is cleared on success and on a reset only:
    // a step refused for other reasons for longer than StuckAfter and then refused Moved counts that Moved as a miss at once, which is harmless,
    // since a first miss is only noted.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string Key, DateTimeOffset Since)> _movedOnce = new(StringComparer.Ordinal);

    /// <summary>True while a Moved refusal of <paramref name="key"/> is a wait: the first one, and each after it within <see cref="StuckAfter"/> of the first. Another step's refusal replaces the note.</summary>
    private bool MovedWaits(string code, string key)
    {
        var now = time.GetUtcNow();
        if (_movedOnce.TryGetValue(code, out var noted) && noted.Key == key)
        {
            return now - noted.Since <= StuckAfter;
        }
        _movedOnce[code] = (key, now);
        return true;
    }

    /// <summary>The step key of the flight's noted Moved refusal (see <see cref="MovedWaits"/>), or null when none is noted: a success clears it.</summary>
    internal string? MovedOnceOf(string code) => _movedOnce.TryGetValue(code, out var noted) ? noted.Key : null;

    /// <summary>The step key of the flight's noted first miss (see FirstMiss), or null when none is noted: a hold that is a wait leaves it null.</summary>
    internal string? MissedOnceOf(string code) => _missedOnce.TryGetValue(code, out var key) ? key : null;

    /// <summary>The key of the flight's latched step (see <see cref="Latch"/>), or null when none stands.</summary>
    internal string? LatchedOf(string code) => _rung.TryGetValue(code, out var key) ? key : null;

    /// <summary>Where the design of a flight built from one is on this node, and its terminal sizes, for its briefs (PIL1153); null for any other flight.</summary>
    private Briefs.DesignRef? DesignRefOf(FlightRow flight)
    {
        if (flight.Designs.Length == 0)
        {
            return null;
        }
        var store = new Designs.DesignStore(options.DataFolder);
        var terminals = flight.Designs.ToDictionary(d => d.Id, d => store.Find(d.Id)?.Terminals ?? [], StringComparer.OrdinalIgnoreCase);
        return new Briefs.DesignRef(store.Root, terminals.Values.FirstOrDefault() ?? [], terminals, id => store.Find(id)?.Id, id => store.Find(id)?.ShownId);
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _pilotMdRung = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The text of the repo's PILOT.md at the flight's base for a brief, or null when there is none or it is over the limit; an
    /// over-long file raises one card per flight and line count (not on every brief), and is not quoted. With <paramref name="at"/>, a commit of the base, it is read there.
    /// </summary>
    public async Task<string?> PilotMdOfAsync(FlightRow flight, string? at = null)
    {
        var read = await PilotMd.ReadAsync(git, at is null ? flight : flight with { Base = at }, CancellationToken.None);
        if (read.TooLongBy is { } lines && _pilotMdRung.TryAdd($"{flight.Code}:{lines}", true))
        {
            state.RaiseCard(CardBin.Ring, PilotMd.TooLongKind, Verbs.FlightTarget(flight.Code),
                $"{flight.Repo}'s PILOT.md is too long to quote for {flight.Code}",
                $"The {flight.Repo} repo's PILOT.md has {lines} lines, over the {PilotMd.MaxLines} limit, and was not quoted into {flight.Code}'s briefs. Shorten it to its rules.");
        }
        return read.Text;
    }

    /// <summary>One flight's next step, where it has one, as <see cref="AdvanceAllAsync"/> takes it for every flying flight: what a flight just handed over by another node goes on with.</summary>
    public Task AdvanceFlightAsync(string code, CancellationToken cancellationToken) =>
        state.Flights().FirstOrDefault(f => string.Equals(f.Code, code, StringComparison.Ordinal)) is { } flight ? AdvanceAsync(flight, cancellationToken) : Task.CompletedTask;

    /// <summary>Every flying flight's next step, where it has one: what the node's sweep runs every minute.</summary>
    public async Task AdvanceAllAsync(CancellationToken cancellationToken)
    {
        using var ghScope = GhCallCounter.Scope("LegCommander.AdvanceAll");
        // A landed or archived flight is never primed again: its kept read goes (#1403), so the maps do not grow with every flight ever flown.
        ForgetLandedPrimes();
        SweepGitHubOutageCard();
        // A stopped-unpushed card whose branch is on origin by any push closes here (#2024); with none open this asks git nothing.
        await CloseUnpushedRingsAsync(cancellationToken);
        // The peers are read and the node that keeps the Opus count is told what this one runs, so a slot freed anywhere is seen before the starts below ask.
        try
        {
            await Slots.SweepAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A peer that cannot be read is no reason to hold this node's own flights: its starts say so as they ask.
        }
        // A planner held by the window goes by itself once it has reset: the same start, said again by the node.
        // Also a planner admission holds (queued on its flight, as a node restarted meanwhile has lost its memory of it), in the order admission gives.
        foreach (var queued in state.Flights().Where(f => f is { State: FlightState.Flying, Queued: not null, OnHold: null } && state.Legs(f.Code).Length == 0 && !FlightWaiting.WaitsForFixPr(f)))
        {
            _plannersWaiting.TryAdd(queued.Code, true);
        }
        foreach (var code in Slots.Order(_plannersWaiting.Keys).ToList())
        {
            _plannersWaiting.TryRemove(code, out _);
            if (state.Flights().FirstOrDefault(f => f.Code == code) is { } waits && FlightWaiting.WaitsForFixPr(waits))
            {
                // Waiting for a fix PR (#2167): the watch starts its planner if the PR will not bring the fix.
                continue;
            }
            if (state.Flights().FirstOrDefault(f => f.Code == code) is { State: FlightState.Held })
            {
                // Waiting for a connected flight: kept quietly, with no plan-flight asked every minute; the release to Flying starts it.
                _plannersWaiting[code] = true;
                continue;
            }
            if (state.Flights().FirstOrDefault(f => f.Code == code) is { OnHold: not null })
            {
                // The owner's hold (#771): no planner starts; the sweep asks again once it is released.
                _plannersWaiting[code] = true;
                continue;
            }
            if (state.Flights().FirstOrDefault(f => f.Code == code) is { } asking)
            {
                await PrimeAsync(asking, cancellationToken, $"{Verbs.PlanFlight} {Verbs.FlightTarget(code)}");
            }
            if (Gate.Check(Models.StartLimitFor(state.Flights().FirstOrDefault(f => f.Code == code)?.Repo ?? "")) is { } planHeld)
            {
                // PIL1749: the sweep does not ask admission while the window holds the planner, so the hold's words replace an admission wait's.
                HoldReplacesWait(code, null, Gate.HeldAnswer(planHeld));
                _plannersWaiting[code] = true;
            }
            else
            {
                await RunAsync(new CommandRequest { Verb = Verbs.PlanFlight, Target = Verbs.FlightTarget(code), Who = LegWatch.Who }, cancellationToken).ToEndAsync(cancellationToken);
            }
        }
        // A round for checks that failed on a head since replaced by a green one is dropped for the flight's review (#2155), before it is sent.
        await DropRoundsOfReplacedHeadsAsync(cancellationToken);
        // A go-around admission holds (#1521) is sent again in admission's order, so a freed repo goes to the flight it ranks first.
        await SendWaitingGoAroundsAsync(cancellationToken);
        // Two flights that each hold an overlap card on the other are planned in parallel by the node itself (PIL664).
        await AnswerMutualPendingAsync(cancellationToken);
        // A pending overlap whose other flight has landed has nothing to wait for: closed by the node, no card (PIL824).
        await AnswerLandedPendingAsync(cancellationToken);
        // A planner-asked overlap card a person dismissed is taken as plan in parallel (#2083).
        await AnswerDismissedPendingAsync(cancellationToken);
        // A planner whose plan is done is ended, so it frees its slot before the starts below ask for one.
        await EndPlannedPlannersAsync(cancellationToken);
        // #1616: a second live planner that slipped past the one-planner guard is ended, so it holds no planner place.
        await EndDuplicatePlannersAsync(cancellationToken);
        // The starts admission holds go first, in the order it gives, so a freed slot goes to the one it ranks first.
        var flying = state.Flights().Where(f => f.State == FlightState.Flying).ToList();
        var queuedFirst = Slots.Order(flying.Where(f => f.Queued is not null || state.Legs(f.Code).Any(l => l.Queued is not null)).Select(f => f.Code));
        foreach (var flight in flying.OrderBy(f => queuedFirst.ToList().IndexOf(f.Code) is var at && at >= 0 ? at : int.MaxValue))
        {
            await AdvanceAsync(flight, cancellationToken);
        }
    }

    /// <summary>
    /// What a flight does once a leg of it is done: its next planned leg starts, or, every leg done and no PR open yet, its
    /// PR opens and its review starts (a review a spent window held, with its PR open and no review kept, starts here
    /// too). The merge stays the controller's. The one thing that holds it is the account's 5-hour window
    /// (<see cref="RoleModels.StartLimit"/>): while that is spent the step waits, says until when, and the sweep takes it
    /// once the window resets. PIL118, TIA1737 and TIA1778 sat for hours with a leg done and no one told,
    /// 2026-10-23.
    /// </summary>
    private async Task AdvanceAsync(FlightRow flight, CancellationToken cancellationToken)
    {
        // A flight whose move may have been taken by another node is flown on no node until that is known: it is asked about, never advanced.
        if (state.Flights().FirstOrDefault(f => f.Code == flight.Code) is { MoveUnknown: not null })
        {
            await SettleMoveAsync(flight.Code, cancellationToken);
            return;
        }
        // The owner's hold (#771) and the rest of what keeps the sweep off a flight are SweepAdvances, which WillStartItself reads too.
        if (state.Flights().FirstOrDefault(f => f.Code == flight.Code) is not { } current || !SweepAdvances(current)
            || await InMaintenanceAsync(current, cancellationToken))
        {
            return;
        }
        if (Due(current) is not { } due)
        {
            ClearGitHubAway(current.Code);
            return;
        }
        if (due.Step is not { } step)
        {
            if (!await ReviewUnreadHeadAsync(current, cancellationToken))
            {
                _rung.TryRemove(current.Code, out _);
            }
            return;
        }
        if (step.Verb is Verbs.StartLeg or Verbs.StartReview or Verbs.OpenPr or Verbs.Merge)
        {
            await PrimeAsync(current, cancellationToken, $"{step.Verb} {step.Target}");
            // The prime reads the issue's labels, and a hold on GitHub it found is the owner's hold now (#771): nothing to gate or ring about.
            if (state.Flights().FirstOrDefault(f => f.Code == current.Code) is { OnHold: not null })
            {
                return;
            }
        }
        var label =step.Verb == Verbs.StartLeg ? $"start {step.Target.Split('/')[^1]}" : step.Verb == Verbs.StartReview ? "start its reviewer" : "open its PR";
        var stepModel = StepModel(current, step);
        // A latched step writes no wait: nothing puts back what Latch ended.
        var latched = _rung.TryGetValue(current.Code, out var latchedKey) && latchedKey == LatchKey(step);
        if (Gate.HoldBecause($"{step.Verb} {step.Target}", Models.StartLimitFor(current.Repo), Models.WeekLimit, NextStepKind, Verbs.FlightTarget(current.Code), $"{current.Code} waits to {label}", Models.WeekPaceFor(current.Repo), stepModel) is { } heldBy)
        {
            if (!latched && step.Verb is Verbs.StartLeg or Verbs.StartReview)
            {
                HoldReplacesWait(current.Code, StartedLegOf(step), Gate.HeldAnswer(heldBy), review: step.Verb == Verbs.StartReview);
            }
            // The step is not tried, so it waits for nothing from GitHub: a stamp from an earlier outage would still say so.
            ClearGitHubAway(current.Code);
            return;
        }
        if (latched)
        {
            return;
        }
        // A step GitHub's rate limit refused waits for the reset by itself: no card, asked again by a later sweep (PIL1390).
        if (_stepHeldUntil.TryGetValue(current.Code, out var heldUntil))
        {
            if (time.GetUtcNow() < heldUntil)
            {
                if (step.Verb is Verbs.StartLeg or Verbs.StartReview)
                {
                    HoldReplacesWait(current.Code, StartedLegOf(step), PauseReason(heldUntil), review: step.Verb == Verbs.StartReview);
                }
                ClearGitHubAway(current.Code);
                return;
            }
        }
        // An open that conflicted was put to a worker (ResolveConflictAsync) and is not tried again at the same plane head and base head: it
        // would only conflict again. Once the worker has merged the base and pushed, or the base moves, the sweep opens the PR itself.
        if (step.Verb == Verbs.OpenPr && _conflictOpenTried.TryGetValue(current.Code, out var tried) && tried == await ConflictHeadsAsync(current, cancellationToken))
        {
            return;
        }
        // Another step's calls are out for the flight (a push, a check rerun, a rebase): open-pr would wait for them, as a person's does, but
        // the sweep takes its flights one at a time, so it leaves this one to the next sweep rather than hold every flight behind it (pilot #871).
        if (step.Verb == Verbs.OpenPr && IsCallingAnything(current.Code))
        {
            return;
        }
        var result = await RunAsync(step, cancellationToken).ToEndAsync(cancellationToken);
        if (result.Ok)
        {
            _rung.TryRemove(current.Code, out _);
            _missedOnce.TryRemove(current.Code, out _);
            _movedOnce.TryRemove(current.Code, out _);
            _stepHeldUntil.TryRemove(current.Code, out _);
            ClearGitHubAway(current.Code);
            if (step.Verb == Verbs.OpenPr)
            {
                // The PR is open: the start-leg and start-review steps end their own line where their session starts (a later guard may still hold those).
                Gate.Taken($"{step.Verb} {step.Target}");
            }
            // It went on here, so a move that failed once is no longer what it waits on (while the node is in maintenance it is held, and says so).
            if (!Models.Maintenance && current.MoveFailure is not null)
            {
                Record(current.Code, f => f with { MoveFailure = null });
                state.CloseCardsAbout(Verbs.FlightTarget(current.Code), $"{current.Code} flies on here", MoveFailedKind);
            }
            return;
        }
        // Taken meanwhile by another path: a validator's go starts its leg's worker itself, and until the worker is up the
        // leg still reads planned, so a sweep in that gap asks for the same start and is refused as the leg is flying by
        // then. The step is done, not failed, and a ring offering it again would only be refused again (TIA1818's
        // web-header, DE1 2026-10-25). The same return answers a node open-pr refused busy because a finish-leg holds the leg-end mark (#1982):
        // Due(now) is null while the mark is held, so it records no miss and rings no card, and the next sweep asks again once the finish is done.
        if (state.Flights().FirstOrDefault(f => f.Code == current.Code) is not { State: FlightState.Flying } now
            || Due(now)?.Step is not { } still || still.Verb != step.Verb || still.Target != step.Target)
        {
            ClearGitHubAway(current.Code);
            return;
        }
        // An open that conflicted was put to a worker already and rings no one: no ring for the owner, and no latch, so the sweep opens the PR
        // once the plane or the base has moved.
        if (step.Verb == Verbs.OpenPr && result.Error is { } error && IsConflict(error))
        {
            return;
        }
        // The flight changed while the step's calls were out (#1982): the refusal itself says to ask again, and each part of open-pr is safe to say
        // again (a PR made and not recorded is found by its branch). So it is a wait: no miss, no latch, no card, and a miss already noted is left
        // as it is. Bounded by StuckAfter (MovedWaits), so a writer that moves the flight every sweep still rings.
        if (result.Way == RefusalWays.Moved && MovedWaits(current.Code, $"{step.Verb} {step.Target}"))
        {
            return;
        }
        if (result.Way == RefusalWays.RateLimited)
        {
            var at = time.GetUtcNow();
            _stepHeldUntil[current.Code] = result.RateLimitResetAt is { } reset && reset > at ? reset : at + GhBudget.UnknownReset;
            if (step.Verb is Verbs.StartLeg or Verbs.StartReview)
            {
                HoldReplacesWait(current.Code, StartedLegOf(step), PauseReason(_stepHeldUntil[current.Code]), review: step.Verb == Verbs.StartReview);
            }
            return;
        }
        // The push waits for room in the fleet's CI share (PIL987): the same wait, with no miss, no latch and no ring; the line says it waits for CI.
        if (result.Way == RefusalWays.WaitsForCi)
        {
            WaitsForCi(current, StartedLegOf(step), review: step.Verb == Verbs.StartReview);
            return;
        }
        // GitHub could not be reached (#1934): the step waits and the next sweep asks again, with no miss, no latch and no ring.
        if (result.Way == RefusalWays.Unreachable)
        {
            if (WaitsForGitHub(current, StartedLegOf(step), review: step.Verb == Verbs.StartReview))
            {
                return;
            }
        }
        else
        {
            ClearGitHubAway(current.Code);
        }
        // PrimeAsync and the lock wait sit between the gate's ask and StartAsync's, so a reading can land in that gap (#1505): the start the
        // gate now holds is a wait, not a miss, and rings no 'could not start'.
        if (step.Verb == Verbs.StartLeg && Gate.HoldBecause($"{step.Verb} {step.Target}", Models.StartLimitFor(current.Repo), Models.WeekLimit, NextStepKind, Verbs.FlightTarget(current.Code), $"{current.Code} waits to {label}", Models.WeekPaceFor(current.Repo), StepModel(current, step)) is { } gapHeld)
        {
            HoldReplacesWait(current.Code, StartedLegOf(step), Gate.HeldAnswer(gapHeld));
            return;
        }
        if (FirstMiss(current.Code, $"{step.Verb} {step.Target}"))
        {
            return;
        }
        Latch(current.Code, LatchKey(step));
        // Needs someone: the node tried the step itself and was refused, and says it once; asking again is the choice.
        var reason = result.Error is { Length: > 0 } refused ? refused : "no reason given";
        // The reason is the detail's, not the title's, where it was cut.
        state.RaiseCard(CardBin.Ring, NextStepKind, Verbs.FlightTarget(current.Code), $"{current.Code} could not {label}",
            $"The node tried to {label} as the flight's next step and was refused, and it will not try again by itself: {reason}",
            [new CardChoice { Label = "Try that step again", Verb = step.Verb, Target = step.Target, Args = step.Args }]);
    }

    /// <summary>What the flight is to do next by itself, its <see cref="DueStep.Step"/> null when nothing is left to it; or null when it waits on something else (a leg flying or failed, a validator, an overlap's answer).</summary>
    private DueStep? Due(FlightRow current)
    {
        // Its planner's question about an overlapping flight is not answered: no leg starts until it is.
        if (current.Overlaps.Any(o => o.Answer == OverlapAnswer.Pending))
        {
            return null;
        }
        // The overlap check of a leg just finished has not rung or decided yet: nothing starts until it has, so a card cannot arrive after the next leg flies.
        if (LegEndChecking(current.Code))
        {
            return null;
        }
        // A session of it is being started: its next step waits for it to be up, as a step asked now would be refused.
        if (Starting(current.Code))
        {
            return null;
        }
        // Its PR is being opened already (by another sweep or a person): joined, not asked again, so no second call and no miss to ring.
        if (IsCalling(current.Code, OpeningPr))
        {
            return null;
        }
        var legs = state.Legs(current.Code).OrderBy(l => l.Order).ToList();
        if (legs.Count == 0 || legs.Any(l => l.State is LegState.Flying or LegState.Failed))
        {
            return null;
        }
        // A leg held for a package starts when the node finds it on nuget.org, not before: nothing starts while it holds.
        if (legs.Any(l => l.Hold is not null))
        {
            return null;
        }
        // A next leg whose validator is reading it, or whose validator said no-go, waits for that answer or a person: the
        // sweep starts neither a second validator nor the worker.
        if (legs.FirstOrDefault(l => l.State == LegState.Planned) is { Validation: LegValidation.Pending or LegValidation.NoGo })
        {
            return null;
        }
        // Someone but the node took out the last planned leg (pilot #1839): the flight waits for Open the PR or a new leg, and lays nothing meanwhile.
        if (current.PullRequest is null && !legs.Any(l => l.State == LegState.Planned) && ReadyToLayOpen(current.Code))
        {
            return null;
        }
        return new DueStep(legs.FirstOrDefault(l => l.State == LegState.Planned) is { } next
            ? new CommandRequest { Verb = Verbs.StartLeg, Target = Verbs.LegTarget(current.Code, next.Name), Who = "node" }
            : current.PullRequest is null
                ? new CommandRequest { Verb = Verbs.OpenPr, Target = Verbs.FlightTarget(current.Code), Who = "node" }
                : current.Review is null
                    ? new CommandRequest { Verb = Verbs.StartReview, Target = Verbs.FlightTarget(current.Code), Who = "node" }
                    : null);
    }

    /// <summary>
    /// Whether the sweep takes a flight's next step at all (<see cref="AdvanceAsync"/>): the node advances flights, the flight is flying,
    /// no move of it waits to be settled (such a flight is asked about, never advanced), and it is not on the owner's hold (#771: a held
    /// flight is advanced by no sweep, no finish and no card, until it is released). Maintenance is asked after this, by
    /// <see cref="InMaintenanceAsync"/>, which may move the flight.
    /// </summary>
    private bool SweepAdvances(FlightRow flight)
        => Models.Advances && flight is { State: FlightState.Flying, MoveUnknown: null, OnHold: null };

    /// <summary>
    /// Whether the sweep will start leg <paramref name="legName"/> of flight <paramref name="code"/> itself: it advances the flight
    /// (<see cref="SweepAdvances"/>), the node is not in maintenance (where <see cref="InMaintenanceAsync"/> moves a flight or holds its
    /// next leg, and starts none), and the flight's next step is that very start (#1691).
    /// </summary>
    public bool WillStartItself(string code, string legName)
        => !Models.Maintenance && state.Flights().FirstOrDefault(f => f.Code == code) is { } current && SweepAdvances(current)
            && Due(current)?.Step is { Verb: Verbs.StartLeg } step && step.Target == Verbs.LegTarget(code, legName);

    /// <summary>
    /// Whether the node will open flight <paramref name="code"/>'s PR itself (pilot #2024): it is not in maintenance, the sweep advances the
    /// flight, no PR is open, every leg is done (none planned, flying, failed or held for a package), no overlap answer is pending and no
    /// ready-to-lay card is open (#1839). A start-gate hold on the open-PR step leaves it true (the gate holds when, not whether), and so do
    /// the moments <see cref="Due"/> reads as busy (a finish's leg-end check, a session starting, the PR being opened): they pass.
    /// </summary>
    public bool OpensPrItself(string code)
    {
        if (Models.Maintenance || state.Flights().FirstOrDefault(f => f.Code == code) is not { } current || !SweepAdvances(current) || current.PullRequest is not null)
        {
            return false;
        }
        var legs = state.Legs(code);
        return legs.Length > 0 && legs.All(l => l.State == LegState.Done && l.Hold is null)
            && !current.Overlaps.Any(o => o.Answer == OverlapAnswer.Pending) && !ReadyToLayOpen(code);
    }

    private sealed record DueStep(CommandRequest? Step);

    // The model the sweep's next step runs on, for the gate's model cap (PIL1510). A leg's start asks with the exact model StartLegAsync
    // uses (the leg's plan and the ladder's rung for its next attempt); a review with the model its round runs on (ReviewModelAhead).
    // A deep first review is chosen only after the diff stat, so it is left to the cap's evidence here. Opening a PR starts no session.
    private string? StepModel(FlightRow current, CommandRequest step)
    {
        switch (step.Verb)
        {
            case Verbs.StartLeg:
                var leg = state.Legs(current.Code).FirstOrDefault(l => Verbs.LegTarget(current.Code, l.Name) == step.Target);
                return leg is null ? Models.Model(RoleModels.Worker) : Models.WorkerFor(leg.Model, leg.Effort, leg.GoArounds + 1).Model;
            case Verbs.StartReview:
                return ReviewModelAhead(current);
            default:
                return null;
        }
    }

    /// <summary>The model the flight's next review round starts on, as far as it is known before the diff is read: a re-review runs on the
    /// last leg's model, a first review on the standard reviewer's. A first deep review (reviewer range's max) is only known later.</summary>
    private string? ReviewModelAhead(FlightRow flight) =>
        Models.ReviewerModelFor(ReviewDepth.Standard, (flight.ReviewRounds?.Length ?? 0) + 1, state.Legs(flight.Code).OrderBy(l => l.Order).LastOrDefault()?.Model);

    /// <summary>What a flight is <see cref="Calling"/> while its PR is opened.</summary>
    private const string OpeningPr = "having its PR opened";

    /// <summary>The argument of the node's own <see cref="Verbs.StartReview"/> that pushes a head the PR lacks before the review starts.</summary>
    internal const string UnreadHeadArg = "unread-head";

    /// <summary>
    /// The invariant on every sweep and at node start: a flying flight whose legs are all done, whose PR is open and whose review is
    /// not running has a review started when the plane's head is not the head its last review read. A review that read no head (one
    /// that never started) is left alone: its card is the controller's, "Review again" or "Ready anyway", and a start retried on
    /// every sweep would override both while the cause lasts. A finish marked done by hand, a finish check rerun after a restart and a fix
    /// pushed after a go-around reached none of the paths that start a review before (PIL395, PIL411, TIA1874, TIA1875, TIA1910).
    /// A head the PR has not got is pushed first. Returns true when a failed step holds the flight, so its ring stays.
    /// </summary>
    private async Task<bool> ReviewUnreadHeadAsync(FlightRow current, CancellationToken cancellationToken)
    {
        if (current.PullRequest is null || current.Review is not { State: not ReviewState.Reviewing, ReviewedHead: { Length: > 0 } read })
        {
            ClearGitHubAway(current.Code);
            return false;
        }
        // PIL1478: while the CI budget stop is in force the budget card owns the decision, and a start offered here can only be refused by
        // the push stop: no miss, no latch, no card. A miss from before the stop is dropped, so it does not ring on the first sweep after it lifts.
        if (CiStop(current) is not null)
        {
            _missedOnce.TryRemove(current.Code, out _);
            return false;
        }
        var key = $"failed {Verbs.FlightTarget(current.Code)} {UnreadHeadArg}";
        if (_rung.TryGetValue(current.Code, out var failed) && failed == key)
        {
            return true;
        }
        // A push GitHub's pause refused waits for the pause end by itself, on the clock a refused next step uses: no miss, no latch, no card (PIL1438).
        if (_stepHeldUntil.TryGetValue(current.Code, out var heldUntil))
        {
            if (time.GetUtcNow() < heldUntil)
            {
                return false;
            }
        }
        // The sweep holds no lock, so git is asked plainly here.
        var head = await git.RunAsync(["rev-parse", "HEAD"], current.Worktree, cancellationToken);
        var planeHead = head.Ok && head.Output.Trim() is { Length: > 0 } sha ? sha : current.GitHubHead;
        if (string.IsNullOrEmpty(planeHead) || string.Equals(read, planeHead, StringComparison.OrdinalIgnoreCase))
        {
            ClearGitHubAway(current.Code);
            return false;
        }
        // A plane with changes not committed, or a merge in progress, is somebody's: the next sweep looks again.
        var status = await git.RunAsync(["status", "--porcelain"], current.Worktree, cancellationToken);
        if (!status.Ok || status.Output.Trim().Length > 0)
        {
            return false;
        }
        if (Gate.Hold($"{Verbs.StartReview} {Verbs.FlightTarget(current.Code)}", Models.StartLimitFor(current.Repo), Models.WeekLimit, NextStepKind, Verbs.FlightTarget(current.Code), $"{current.Code} waits to start its reviewer", Models.WeekPaceFor(current.Repo), ReviewModelAhead(current)))
        {
            return false;
        }
        var result = await RunAsync(new CommandRequest { Verb = Verbs.StartReview, Target = Verbs.FlightTarget(current.Code), Args = [UnreadHeadArg], Who = "node" }, cancellationToken).ToEndAsync(cancellationToken);
        if (result.Ok)
        {
            _missedOnce.TryRemove(current.Code, out _);
            _movedOnce.TryRemove(current.Code, out _);
            _stepHeldUntil.TryRemove(current.Code, out _);
            ClearGitHubAway(current.Code);
            return false;
        }
        // The flight changed under the start (#1982): a wait, as in AdvanceAsync, bounded by StuckAfter.
        if (result.Way == RefusalWays.Moved && MovedWaits(current.Code, key))
        {
            return false;
        }
        if (result.Way == RefusalWays.RateLimited)
        {
            var at = time.GetUtcNow();
            _stepHeldUntil[current.Code] = result.RateLimitResetAt is { } reset && reset > at ? reset : at + GhBudget.UnknownReset;
            return false;
        }
        // The review start's push waits for room in CI's share (PIL987): the line reads CiWaitSince, nothing rings.
        if (result.Way == RefusalWays.WaitsForCi)
        {
            WaitsForCi(current, null, review: false, hold: false);
            return false;
        }
        // GitHub could not be reached (#1934): the review start waits and the next sweep asks again, with no miss and no ring. FlightRow.Queued is
        // not written (SendWaitingGoAroundsAsync clears it on a flight whose review is kept and raises its review-changes card); the line reads
        // GitHubAwaySince.
        if (result.Way == RefusalWays.Unreachable)
        {
            if (WaitsForGitHub(current, null, review: false, hold: false))
            {
                return false;
            }
        }
        else
        {
            ClearGitHubAway(current.Code);
        }
        // A push that met a merged PR was answered by the push itself: the commits go to a follow-up PR, and a start offered again would
        // meet the same refusal, so nothing rings (PIL836). Decided from what the push did (the result's way), never from the refusal's text.
        if (result.Way == RefusalWays.HandedOn)
        {
            return false;
        }
        // A GH006 the push could not answer (the PR was taken out of the queue and the branch is still locked, or a ruleset protects
        // it): one card says so and what to do, with no reviewer start to offer, and the sweep stops asking.
        if (result.Way == RefusalWays.ProtectedBranch)
        {
            Latch(current.Code, key);
            var locked = result.Error is { Length: > 0 } text ? text : "no reason given";
            state.RaiseCard(CardBin.Ring, NextStepKind, Verbs.FlightTarget(current.Code), $"{current.Code}'s new head cannot be pushed: GitHub locks {current.Branch}",
                $"GitHub refused the push of {current.Branch} as a protected branch (GH006) and the node could not clear it: the PR was not in the merge queue, or it was taken out and the branch stayed locked, or a ruleset protects the branch. The node will not try again by itself. On GitHub, take the PR out of the queue or lift what protects the branch, then start the reviewer again: {locked}");
            return true;
        }
        // The first refusal rings nothing: the next sweep asks again, and a second in a row rings.
        if (FirstMiss(current.Code, key))
        {
            return false;
        }
        Latch(current.Code, key);
        var refusedBy = result.Error is { Length: > 0 } why ? why : "no reason given";
        state.RaiseCard(CardBin.Ring, NextStepKind, Verbs.FlightTarget(current.Code), $"{current.Code} could not start its reviewer at its new head",
            $"The node tried to start a reviewer at the head it has not reviewed and was refused, and it will not try again by itself: {refusedBy}",
            [new CardChoice { Label = "Start the reviewer", Verb = Verbs.StartReview, Target = Verbs.FlightTarget(current.Code), Args = [UnreadHeadArg] }]);
        return true;
    }

    /// <summary>
    /// The one way to a review of a branch's new head: pushed first when the PR does not hold it (plain, never forced, as
    /// a go-around's), then a fresh reviewer, quiet. <paramref name="always"/> pushes without asking what the PR holds (a go-around's finish);
    /// <paramref name="brought"/> says the plane has its base merged in already (a finish did it before its check ran).
    /// </summary>
    private async Task PushAndReviewAsync(FlightRow flight, string? planeHead, CancellationToken cancellationToken, bool always = false, bool brought = false)
    {
        var needsPush = always;
        if (!needsPush)
        {
            // What the PR holds: GitHub's word, asked with the lock let go; a head it lacks is the plane's to push.
            planeHead ??= (await git.RunAsync(["rev-parse", "HEAD"], flight.Worktree, cancellationToken)) is { Ok: true } rp ? rp.Output.Trim() : flight.GitHubHead;
            var remote = await OffLockAsync(null, async () => (await github.PullRequestAsync(flight.RepoPath, flight.Branch, cancellationToken))?.Head);
            needsPush = remote is { Length: > 0 } && planeHead is { Length: > 0 } && !string.Equals(remote, planeHead, StringComparison.OrdinalIgnoreCase);
        }
        if (needsPush)
        {
            using (Calling(flight.Code, "being pushed"))
            {
                await OffLockAsync(null, () => PushAsync(flight, cancellationToken, brought));
            }
        }
        await StartReviewAsync(FlightOf(Verbs.FlightTarget(flight.Code)), cancellationToken, quiet: true);
        if (needsPush)
        {
            await TellDesignsAsync(FlightOf(Verbs.FlightTarget(flight.Code)), cancellationToken);
            // What the push added may share a file with another flight; last, as it lets the lock go and the review is already started.
            await CheckAfterPushAsync(flight, cancellationToken);
        }
    }
}
