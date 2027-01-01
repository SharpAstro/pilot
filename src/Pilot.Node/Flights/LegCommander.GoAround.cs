using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;
using Pilot.Contracts;
using Pilot.Node.Sessions;

namespace Pilot.Node.Flights;

/// <summary>
/// The go-around verb: a leg flown again with a fresh worker.
/// </summary>
public sealed partial class LegCommander
{
    /// <summary>The card kind of a leg held at its go-around cap: what each round said, and the person's choice of one more fresh worker.</summary>
    public const string GoAroundCapKind = "go-around-cap";

    /// <summary>The Handled card of a waiting round the node dropped, said because nothing else would say it.</summary>
    public const string RoundDroppedKind = "go-around-dropped";

    /// <summary>
    /// Whether the machine with this key may still command this node, asked before a round it asked for is sent; null (a test's commander,
    /// a node with no LAN) lets it go.
    /// </summary>
    public Func<string, CancellationToken, Task<bool>>? MayCommand { get; set; }

    private void RaiseGoAroundCap(FlightRow flight, LegRow leg, int cap, string asked)
    {
        var target = Verbs.LegTarget(flight.Code, leg.Name);
        var rounds = leg.GoAroundReasons.Select((r, i) => $"{i + 1}. {r.Why} ({r.By}, {r.At:u})").ToList();
        if (rounds.Count < leg.GoArounds)
        {
            rounds.Insert(0, $"({leg.GoArounds - rounds.Count} earlier rounds were not recorded)");
        }
        var detail = $"Redone {leg.GoArounds} times, the most is {cap}. Each time said:\n{string.Join('\n', rounds)}\nAnother round asked for: {asked}";
        state.RaiseCard(CardBin.Ring, GoAroundCapKind, target,
            $"{flight.Code}/{leg.Name} was redone {leg.GoArounds} times, its limit of {cap}",
            Models.NextWorkerNote(leg) is { } note ? $"{detail}\n{note}" : detail,
            [
                new CardChoice { Label = Verbs.FreshWorker, Verb = Verbs.GoAround, Target = target, Args = [asked] },
            ],
            // No override that takes the leg as done: that stays the CLI's, with a reason (#797).
            summary: $"Decide whether {flight.Code}/{leg.Name} gets one more fresh worker: the node and the watchtower start no more on it by themselves.");
    }

    /// <summary>
    /// Asks admission whether the fresh worker of a go-around of <paramref name="leg"/> may start for <paramref name="flight"/> (#1521), the
    /// old worker, which a go-around stops, not counting. True: it waits, its why on the flight's <c>Queued</c> as a planner's or a reviewer's
    /// is, and is stored on the leg, for the sweep to send. False: it may go.
    /// </summary>
    private bool GoAroundWaits(FlightRow flight, LegRow leg, CommandRequest command, string? findings)
    {
        var next = leg.GoArounds + 2; // the count the new worker flies under: this round is counted once it starts
        var (model, _) = Models.WorkerFor(leg.Model, leg.Effort, next);
        var replacing = leg.Worker is { } old ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) { old } : null;
        if (AdmissionWaits(AdmissionRole.Worker, model, flight, null, replacing))
        {
            KeepRound(leg, command, findings);
            return true;
        }
        // Let go: a round with other words that waited is replaced by this one. The same one stays until its new worker is recorded.
        if (leg.PendingRound is { } waiting && !SameRound(waiting, command))
        {
            ForgetRound(leg.Flight, leg.Name);
        }
        return false;
    }

    private static bool SameRound(PendingRound waiting, CommandRequest command) =>
        string.Equals(waiting.Who, command.Who, StringComparison.Ordinal) && waiting.Args.SequenceEqual(command.Args ?? []);

    /// <summary>
    /// Stores an accepted go-around on its leg, in the one write that accepts it (pilot #1993). The same round sent again by the sweep writes
    /// nothing, so it keeps its time and its findings; another one replaces it.
    /// </summary>
    private void KeepRound(LegRow leg, CommandRequest command, string? findings)
    {
        var now = state.Legs(leg.Flight).FirstOrDefault(l => l.Name == leg.Name) ?? leg;
        if (now.PendingRound is { } waiting && SameRound(waiting, command) && findings is null)
        {
            return;
        }
        state.PutLeg(now with
        {
            PendingRound = new PendingRound
            {
                Args = [.. command.Args ?? []],
                Who = command.Who,
                Agent = command.Agent,
                PersonsWord = command.PersonsWord,
                Grant = command.Grant,
                Machine = command.Machine,
                Remote = command.Remote,
                Since = time.GetUtcNow(),
                Findings = findings,
                DoneLeg = now.State == LegState.Done && findings is null,
            },
        });
    }

    private void ForgetRound(string code, string leg)
    {
        if (state.Legs(code).FirstOrDefault(l => l.Name == leg) is { PendingRound: not null } now)
        {
            state.PutLeg(now with { PendingRound = null });
        }
    }

    // A flight that waits for nothing of its own any more must not rank as queued, or its peers wait behind a step nobody asks.
    private void EndQueued(string code) =>
        state.UpdateFlight(code, f => f.Queued is null ? f : f with { Queued = null, QueuedAt = null, QueuedSince = null, QueuedBehind = null });

    /// <summary>
    /// The sweep's part of a go-around that waits (#1521, #1993): each stored one is sent, in admission's order, once its flight flies. One
    /// the node refuses for good leaves a card saying why.
    /// </summary>
    private async Task SendWaitingGoAroundsAsync(CancellationToken cancellationToken)
    {
        var waiting = state.Legs().Where(l => l.PendingRound is not null).OrderBy(l => l.Order).ToList();
        foreach (var code in Slots.Order(waiting.Select(l => l.Flight).Distinct(StringComparer.Ordinal)).ToList())
        {
            foreach (var leg in waiting.Where(l => l.Flight == code))
            {
                await SendPendingRoundAsync(code, leg.Name, cancellationToken);
            }
        }
        // A wait left on a flight with no round stored: a flight that has a leg to send round or a review to change has no queued review or
        // planner, so what it says it waits for is no longer asked. Nor does one whose next planned leg is queued with its own reason
        // (pilot #1500): that leg's start is what is asked now, and the flight's older wait would be shown over it, naming a holder that may
        // have landed since (PIL1396 named PIL1459, landed, while its leg named PIL1464).
        foreach (var stale in state.Flights().Where(f => f is { State: FlightState.Flying, Queued: not null } && PendingRound.Of(state.Legs(f.Code)) is null && !_plannersWaiting.ContainsKey(f.Code)
            && (f.Review is not null || state.Legs(f.Code).Any(l => l.State == LegState.Failed || l is { State: LegState.Planned, Queued: not null }))).ToList())
        {
            EndQueued(stale.Code);
            // A failed leg's watch sends its go-around again; a findings round an older node lost has no one to send it, so its card is
            // raised, as when the node does not send the round itself.
            if (stale.Review is { State: ReviewState.Changes } review && LastLegOf(stale.Code) is { State: LegState.Done })
            {
                RaiseReviewChanges(FlightOf(Verbs.FlightTarget(stale.Code)), review.Report ?? "");
            }
        }
        SettleLostFixTurns();
    }

    private async Task SendPendingRoundAsync(string code, string legName, CancellationToken cancellationToken)
    {
        if (state.Flights().FirstOrDefault(f => f.Code == code) is not { } flight
            || state.Legs(code).FirstOrDefault(l => l.Name == legName) is not { PendingRound: { } round } leg)
        {
            return;
        }
        if (flight.State == FlightState.Landed)
        {
            DropRound(flight, leg, round, $"{code} has landed");
            return;
        }
        // Held, or on the owner's hold: the round is left alone until the flight flies.
        if (flight.State != FlightState.Flying || flight.OnHold is not null)
        {
            EndQueued(code);
            return;
        }
        // What passes by itself: a start already out, a move, a reboot request, an investigation's hold.
        if (Starting(code) || _moving.ContainsKey(code) || flight.MoveUnknown is not null || Gate.Reboot?.Refusal is not null
            || Alerts?.HoldOf(code) is not null && round.PersonsWord is null && !IsPerson(flight, round.Who))
        {
            return;
        }
        if (round is { Grant: { } grant, Machine: { } machine } && MayCommand is { } may && !await may(machine, cancellationToken))
        {
            RefuseRound(code, legName, round, $"{grant} may no longer command this node");
            return;
        }
        var result = await RunAsync(new CommandRequest
        {
            Verb = Verbs.GoAround, Target = Verbs.LegTarget(code, legName), Args = round.Args, Who = round.Who, Agent = round.Agent,
            PersonsWord = round.PersonsWord, Grant = round.Grant, Machine = round.Machine, Remote = round.Remote,
        }, cancellationToken).ToEndAsync(cancellationToken);
        if (result.Ok)
        {
            // A findings round said only that it waited: now it is said started.
            if (round.Findings is { } changes && (Starting(code) || state.Legs(code).FirstOrDefault(l => l.Name == legName) is { PendingRound: null }))
            {
                SayFindingsRoundStarted(flight, leg, changes);
            }
            return;
        }
        // GitHub's outage or pause, CI's share, a busy or moved flight (#1934): the round stays on its leg for the next sweep.
        if (result.Way is RefusalWays.Unreachable or RefusalWays.WaitsForCi or RefusalWays.RateLimited or RefusalWays.Busy or RefusalWays.Moved or RefusalWays.CutOff)
        {
            return;
        }
        RefuseRound(code, legName, round, result.Error ?? "the node refused it");
    }

    // A round refused for good: it is taken off its leg and its card is raised again, with why.
    private void RefuseRound(string code, string legName, PendingRound round, string why)
    {
        if (state.Flights().FirstOrDefault(f => f.Code == code) is not { } flight
            || state.Legs(code).FirstOrDefault(l => l.Name == legName) is not { } leg
            || leg.PendingRound is { } newer && !ReferenceEquals(newer, round))
        {
            return;
        }
        ForgetRound(code, legName);
        EndQueued(code);
        Error.WriteLine($"go-around of {Verbs.LegTarget(code, legName)} that waited is refused on the sweep's send: {why}");
        if (round.Findings is { } findings)
        {
            RaiseReviewChanges(flight, findings, note: $"The waiting fix round was not sent: {why}.");
            return;
        }
        var words = string.Join(' ', round.Args);
        state.RaiseCard(CardBin.Ring, "leg-failed", Verbs.LegTarget(code, legName), $"{code}/{legName}: the fresh worker that waited was not started",
            $"{why}.\nAsked by {round.Who} at {round.Since:u}: {words}", FailedChoices(state, flight, leg, words), link: flight.PullRequestUrl,
            summary: $"Decide whether {code}/{legName} gets a fresh worker: the one that waited was refused.", cause: why);
    }

    // A round there is nothing left to send for: said, as nothing else would.
    private void DropRound(FlightRow flight, LegRow leg, PendingRound round, string why)
    {
        ForgetRound(flight.Code, leg.Name);
        state.RaiseCard(CardBin.Handled, RoundDroppedKind, Verbs.LegTarget(flight.Code, leg.Name), $"{flight.Code}/{leg.Name}: the waiting fresh worker was dropped",
            $"{why}, so no worker is started. Asked by {round.Who} at {round.Since:u}: {string.Join(' ', round.Args)}");
    }

    private LegRow? LastLegOf(string code) => state.Legs(code).OrderBy(l => l.Order).LastOrDefault();

    /// <summary>
    /// Sends a leg round with a fresh worker. Returns null when the round is started (its worker launched), or the words of the admission
    /// wait that holds it (#1521): then nothing was done to the leg yet, and the sweep sends it again. A refusal throws.
    /// </summary>
    private async Task<string?> GoAroundAsync(CommandRequest command, CancellationToken cancellationToken, bool conflictRound = false, ConflictRung? rung = null, string? findings = null)
    {
        // Before anything is stopped or counted: a reboot request that stands spends no round (#916).
        RefuseIfRebooting();
        var (flight, leg) = LegOf(command.Target);
        // A done leg goes around too for the node's own reasons it knows here: its flight's conflict with the base, or a PR review's design question answered.
        var doneAllowed = conflictRound
            || (_conflictRounds.TryGetValue(flight.Code, out var conflictAsked) && conflictAsked.Brief == string.Join(' ', command.Args ?? []).Trim())
            || _answeredDesign.ContainsKey(flight.Code)
            // A round stored for a done leg was accepted under a reason that may be gone by now (a card that closed, a restart).
            || leg.PendingRound is { DoneLeg: true } stored && SameRound(stored, command);
        if (VerbPreconditions.GoAround(flight, leg, state.Cards(openOnly: true), doneAllowed) is { } refused)
        {
            throw new FlightException(refused.Why);
        }
        // A conflict round is the node's repair, whose caller takes a return as "the round started": a held flight refuses it.
        var held = flight.State == FlightState.Held;
        if (held && (rung is not null || conflictRound || _conflictRounds.TryGetValue(flight.Code, out var heldConflict) && heldConflict.Brief == string.Join(' ', command.Args ?? []).Trim()))
        {
            throw new FlightException($"{ChoiceAvailability.HeldReason(flight)}: no conflict round is sent until it flies");
        }
        RefuseIfStarting(LegsKey(flight.Code), $"a session on {flight.Code}'s plane");
        var why = string.Join(' ', command.Args ?? []).Trim();
        if (why.Length == 0)
        {
            throw new FlightException("a go-around needs why: the next worker is told it");
        }
        // A done leg goes around for its flight's conflict with the base (the node's own send, from a PR open, a sweep or a merge, by
        // ResolveConflictAsync), a PR or none: the round is no answer to a review, so it is not counted as one, the review loop does not
        // hold it, and a passed review is turned to changes below as for any done leg that goes round under one.
        if (!conflictRound && _conflictRounds.TryGetValue(flight.Code, out var asked) && asked.Brief == why)
        {
            conflictRound = true;
            rung = asked.Rung;
            _conflictRounds.TryRemove(KeyValuePair.Create(flight.Code, asked));
        }
        var forConflict = leg.State == LegState.Done && conflictRound;
        // A flight held for an investigation (the same failure hit more than one PR) is sent round by nobody until it lands: the failure
        // is not its work's, and a round would only burn a go-around on a bug with a cause to find. The person's word passes.
        if (Alerts?.HoldOf(flight.Code) is { } failureHold && !IsPerson(flight, command.Who) && command.PersonsWord is null)
        {
            throw new FlightException($"{flight.Code} is {failureHold.Reason}: no go-around is sent until that investigation lands or is withdrawn, as the failure is not in its work. Leave it held");
        }
        // A review that keeps asking may be asking for what no worker can do (an edit to the PR itself, a decision): past
        // MaxReviewGoArounds the watchtower sends the leg round no more, and the card is the person's. Only the go-arounds
        // the review asked for count: a leg that failed and went round again says nothing about what its review wants.
        // TIA1241 went round six times overnight on review findings, the last ones about its PR's body and milestone (SE1, 2026-10-26).
        // The node's own go-arounds count the same: sent round on every conflict with a main that kept moving, PIL338 went round
        // seven times, its review passing and its PR conflicting again before it could merge (SE1, 2026-10-27).
        if (!forConflict && leg.State == LegState.Done && leg.ReviewGoArounds >= MaxReviewGoArounds && (IsWatchtower(command.Who) && command.PersonsWord is null || command.Who == LegWatch.Who))
        {
            throw new FlightException(
                $"{flight.Code}/{leg.Name} has gone around {leg.ReviewGoArounds} times on its review's findings: another is the person's call, as the review may want what no worker can do. Leave the card open for them");
        }

        // Every go-around is capped whatever its reason: PIL277 went round six times on failed checks, conflicts and reviews together.
        // Past the cap the watchtower and the node's own sends are refused and the card is the person's; a person's go-around passes.
        // A conflict round counts here on purpose: only the review cap above exempts it, since a main that keeps moving can send a leg
        // round for ever (PIL338), and the person is rung by the go-around-cap card when it does.
        var cap = Models.MaxGoArounds;
        if (leg.GoArounds >= cap && !IsPerson(flight, command.Who) && command.PersonsWord is null)
        {
            RaiseGoAroundCap(flight, leg, cap, why);
            throw new FlightException(
                $"{flight.Code}/{leg.Name} has gone around {leg.GoArounds} times, the cap is {cap} (set it with `set node max-go-arounds <n>`): another is the person's call. The go-around cap card lists what each round said");
        }

        // Admission (#1521), asked as a leg start asks it: the fresh worker waits behind an older flight queued for the repo, or a flight whose
        // only step left is its review, and the sweep sends the go-around again in admission's order (LegRow.PendingRound). Nothing is done to
        // the leg, the old worker or the PR before it is let go, so the same go-around runs whole later. Two go-arounds skip it, each for a
        // reason: a flying leg already holds the repo (its flight is the holder, and a worker replaced for a full context or a permission prompt
        // must stop at once); a conflict round is the node's repair of an open PR whose caller takes a return as "the round started" and keeps
        // its ladder from it (SendConflictRoundAsync), so it cannot be deferred without a second state.
        if (!held && leg.State != LegState.Flying && !forConflict && rung is null)
        {
            if (GoAroundWaits(flight, leg, command, findings))
            {
                var waits = state.Flights().FirstOrDefault(f => f.Code == flight.Code)?.Queued ?? "it waits for the repo";
                return $"{flight.Code}/{leg.Name} goes around once admission lets it, sent by the sweep: {waits}";
            }
            // Let go, a wait that ended is written on the flight (its Queued cleared, AdmittedAt stamped): read as it is now, or the merge's
            // take-back below finds it "changed while GitHub and git were being asked" and refuses the round the sweep sent.
            flight = FlightOf(Verbs.FlightTarget(flight.Code));
        }

        var loopHeld = !forConflict && leg.State == LegState.Done && ReviewLoopHeld(flight);
        if (loopHeld && !IsPerson(flight, command.Who))
        {
            throw new FlightException(RoundRefusal(flight));
        }

        // A held flight takes the round and sends it once it flies (#1993): what judges it at the send judges it as asked now.
        if (held)
        {
            KeepRound(leg, command, findings);
            var heldTarget = Verbs.LegTarget(flight.Code, leg.Name);
            var waits = $"goes around once {flight.Code} flies ({ChoiceAvailability.HeldReason(flight)})";
            state.CloseCardsAbout(heldTarget, $"{leg.Name} {waits}", "leg-failed", GoAroundCapKind);
            return $"{flight.Code}/{leg.Name} {waits}, sent by the sweep";
        }

        // A round the node or the watchtower sends over a PR whose fix is only in the plane (#1570) is for a head that lacks it: refused with the
        // words of the card (once per plane head), and the person's own go-around passes. Only where the push the card offers can run: every
        // leg done. A flying leg is left out (its worker is replaced whatever the plane holds, its commits go up when its finish pushes them)
        // and so is a failed one, which always holds commits and must still get its round, or it derails silently. A round answering a review's
        // changes is left out too: it works in the plane, which holds the commits, whatever origin has.
        if (leg.State == LegState.Done && flight.Review is not { State: ReviewState.Changes }
            && VerbPreconditions.OpenPr(flight, state.Legs(flight.Code)) is null && flight.PullRequest is not null && !IsPerson(flight, command.Who) && command.PersonsWord is null)
        {
            var seen = flight;
            if (await OffLockAsync(null, () => UnpushedHeadAsync(seen, cancellationToken)) is { } unpushed)
            {
                throw new FlightException($"{unpushed}: no round is sent over a head without them. Push the branch (open the PR again), or go around yourself");
            }
        }

        // A go-around on a flight whose merge is armed or queued takes the merge back first, a refusal refusing the go-around.
        // This turns a passed review back too, so the block below finds it Changes and leaves it.
        await TakeMergeBackAsync(flight, Verbs.GoAround, why, cancellationToken);
        // The lock was let go for GitHub: the leg is read again, as it is now, so one that moved meanwhile is refused here.
        var stateBefore = leg.State;
        (flight, leg) = LegOf(command.Target);
        if (leg.State != stateBefore || flight.State != FlightState.Flying)
        {
            throw new FlightException($"{flight.Code}/{leg.Name} moved while its merge was taken back ({leg.State.ToString().ToLowerInvariant()}); go around again");
        }
        // The person's go-around at a held loop is their word for one more round: the finished worker's review must start.
        // Recorded only once nothing before it can refuse the go-around, so a refused one allows no round.
        if (loopHeld)
        {
            AllowedByPerson(flight);
            flight = FlightOf(Verbs.FlightTarget(flight.Code));
        }

        // A done leg that goes around from the merge card (a failed check, conflicts, behind) sits under a review that passed: it is
        // sent back as the node's own sends are (PR to draft, review to Changes), so its finish pushes the fixed branch and a fresh
        // review starts. Left Passed, the finished go-around neither pushes nor reviews, and the flight would sit with no card.
        if (leg.State == LegState.Done && flight.Review is { State: ReviewState.Passed } && flight.PullRequest is not null)
        {
            using (Calling(flight.Code, "being sent round"))
            {
                await TurnToChangesAsync(flight, why, cancellationToken);
            }
            if (Unchanged(flight.Code, leg) is null)
            {
                throw new FlightException($"{flight.Code}/{leg.Name} changed while GitHub was being asked: nothing more was done, look again and redo the leg again");
            }
            flight = FlightOf(Verbs.FlightTarget(flight.Code));
        }

        if (leg.WorkerJob is { } job)
        {
            // A worker replaced while its leg flies never finished it; one whose leg is done or failed said how it ended.
            if (leg.State == LegState.Flying)
            {
                GaveUp(flight.Code, state.Sessions().FirstOrDefault(s => s.Id == job), "worker given up before it finished its leg");
            }
            DropQueuedJobsOf(job, "its worker went around");
            await StopQuietly(job, cancellationToken);
        }
        // A ticker of the ticking pass (PIL804) goes with the worker it was started for: left running, it could tick or finish the new
        // worker's leg. TickerJob is cleared as it is stopped, so a go-around whose start then fails does not leave the leg pointing at it.
        leg = await StopTickerAsync(leg, "its worker went around", cancellationToken);
        // Counted apart when it answers the review, as that is the count the watchtower is capped by.
        var by = command.PersonsWord is not null ? "the person" : command.Who ?? "unknown";
        var next = leg with { GoArounds = leg.GoArounds + 1, GoAroundReasons = [.. leg.GoAroundReasons, new GoAroundReason { Why = why, By = by, At = time.GetUtcNow() }], ReviewGoArounds = leg.ReviewGoArounds + (leg.State == LegState.Done && !forConflict ? 1 : 0) };
        // What the waste rules need: the new worker flies this round, for this reason.
        Ledger?.Mark(new WasteMark(WasteKinds.Round, flight.Code, leg.Name, null, null, next.GoArounds, WasteReasons.OfGoAround(why), time.GetUtcNow()));
        RingSpendAlert(flight, leg, next.GoArounds);
        var worker = WorkerName(flight, leg);
        var target = Verbs.LegTarget(flight.Code, leg.Name);
        var legs = state.Legs(flight.Code);
        // A conflict worker runs on its rung's model and effort, whatever the leg's plan or go-around count says (PIL846).
        var (attemptModel, attemptEffort) = rung is { } onRung ? (onRung.Model, onRung.Effort) : Models.WorkerFor(leg.Model, leg.Effort, next.GoArounds + 1);
        var rungWords = rung is { } named ? $", {named.Name}" : "";
        // The plane's HEAD as this go-around's worker starts, read off the lock with the plane in place; null when it cannot be read.
        string? startHead = null;
        Launching(LegsKey(flight.Code), $"{worker}, going around {flight.Code}/{leg.Name}{rungWords}", target,
            new CardChoice { Label = Verbs.FreshWorker, Verb = Verbs.GoAround, Target = target, Args = [why] },
            async entering =>
            {
                await planes.EnsureAsync(flight.RepoPath, flight.Worktree, flight.Branch, CancellationToken.None);
                startHead = await PlaneHeadAsync(flight, CancellationToken.None);
                var commits = await git.RunAsync(["log", "--oneline", $"{flight.Base}..HEAD"], flight.Worktree, CancellationToken.None);
                var stat = await git.RunAsync(["diff", "--stat", $"{flight.Base}...HEAD"], flight.Worktree, CancellationToken.None);
                var reboot = RebootFileOf(flight);
                var brief = Briefs.For(flight, next, legs, why, new Briefs.PlaneState(commits.Ok ? commits.Output : "", stat.Ok ? stat.Output : ""), Cli, Socket, machine: options.Machine, update: UpdateInstruction, pilotMd: await PilotMdOfAsync(flight), reboot: BriefedAs(reboot), design: DesignRefOf(flight), nodeLabels: Models.Labels);
                entering();
                return ReadOnStart(reboot, await workers.StartAsync(new WorkerStart(worker, flight.RepoPath, PlaneOf(flight), brief, attemptModel, attemptEffort, Reason: SessionStartReasons.LegLaunch), CancellationToken.None));
            },
            started =>
            {
                if (Unchanged(flight.Code, leg) is null)
                {
                    return $"{flight.Code}/{leg.Name} changed while {worker} was being started";
                }
                // Marked only once the conflict worker started, beside the leg's new count: a start that fails leaves the count as it
                // was, and a mark set before it would let the next (review) go-around, under the same round key, past the gate (the review of #1033).
                if (forConflict)
                {
                    _conflictGoArounds[RoundKey(flight, next)] = 0;
                }
                state.PutLeg(next with { PendingRound = null, State = LegState.Flying, AttemptModel = attemptModel, AttemptEffort = attemptEffort, Worker = worker, WorkerJob = started, StartedAt = time.GetUtcNow(), StartHead = startHead, TickerJob = null, FinishedAt = null, Report = $"go-around: {why}", Wait = null, HeldFinish = null, LeftOutTests = null, Recheck = leg.Recheck is { Outcome: not null } ? null : leg.Recheck });
                EndFixDue(flight.Code);
                // #1724: a stray card about the job just started (raised before the record) is moot: it is the leg's new worker.
                state.CloseCardsAbout(Verbs.SessionTarget(started), "it is the leg's new worker", LegWatch.StraySession);
                // Every card about the leg was about its last worker: failed, stopped, idle, waiting.
                state.CloseCardsAbout(target, $"went around: {why}");
                state.CloseCardsAbout(Verbs.FlightTarget(flight.Code), $"{leg.Name} went around for it", ReviewChanges, ReviewLoopKind, MergeFailed, PrReady);
                return null;
            },
            // Runs once the worker is recorded, with the lock let go: the PR's label reads pilot: fixing from now (PIL1898). A start that
            // failed never gets here, so the label stays pilot: changes.
            after: () => _marks.ApplyAsync(flight.Code, CancellationToken.None),
            // A start that failed has its card: the stored round is not sent again by every sweep.
            failed: () => ForgetRound(flight.Code, leg.Name));
        return null;
    }
}
