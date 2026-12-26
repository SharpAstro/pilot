using Pilot.Contracts;
using Pilot.Node.Sessions;

namespace Pilot.Node.Flights;

public sealed partial class LegCommander
{
    // Planner rows this node ended once planned: the tracker closes the row a poll later, and until it does a new plan-flight must not see it as live.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _plannersEnded = new();

    /// <summary>
    /// Ends the planner of every flying flight that has a leg started (flying or done) once the planner is idle or waiting: its plan is
    /// done, and it would otherwise hold an Opus admission slot another flight waits for (#568). A planner still working, one of a flight
    /// with an open overlap card or one waiting for its own start is left alone.
    /// </summary>
    private async Task EndPlannedPlannersAsync(CancellationToken cancellationToken)
    {
        foreach (var flight in state.Flights().Where(f => f.State == FlightState.Flying).ToList())
        {
            if (!state.Legs(flight.Code).Any(l => l.State is LegState.Flying or LegState.Done)
                || _plannersWaiting.ContainsKey(flight.Code)
                || state.Cards(openOnly: true).Any(c => c.Kind == OverlapKind && c.Subject == Verbs.FlightTarget(flight.Code)))
            {
                continue;
            }
            var planner = PlannerName(flight);
            var rows = state.Sessions().Where(s => string.Equals(s.Name, planner, StringComparison.OrdinalIgnoreCase) && !s.Gone
                && s.State is SessionState.Working or SessionState.Waiting or SessionState.Idle && !_plannersEnded.ContainsKey(s.Id)).ToList();
            if (rows.Count == 0 || rows.Any(r => r.State == SessionState.Working))
            {
                continue;
            }
            var allRows = state.Sessions().ToList();
            var jobs = rows.Select(r => r.Id).Concat(_plannerJobs.TryGetValue(flight.Code, out var job) ? new[] { job } : []).Distinct()
                .SelectMany(j => Sessions.SessionJobs.ToStop(allRows, j)).Distinct(StringComparer.Ordinal).ToList();
            await Sessions.SessionJobs.StopAllQuietlyAsync(workers, jobs, SessionEndReasons.Planned, "node", cancellationToken);
            foreach (var row in rows)
            {
                _plannersEnded[row.Id] = true;
            }
            _plannerJobs.TryRemove(flight.Code, out _);
            _plannersStarted.TryRemove(flight.Code, out _);
            state.RaiseCard(CardBin.Handled, "planner-ended", Verbs.FlightTarget(flight.Code), $"{flight.Code}'s planner was ended: its plan is done",
                $"Ended {planner} once planned: {flight.Code}'s first leg is flying, so its plan is done");
        }
    }

    /// <summary>The kind of the Handled card that says the node ended the extra planner of a flight that had two (#1616).</summary>
    public const string DuplicatePlannerEnded = "duplicate-planner-ended";

    /// <summary>
    /// #1616 (PIL1484 kept a0a7a863 and d3712584 both idle): when a second live planner of one flight got through the one-planner guard anyway,
    /// keeps the node's recorded planner job (else the newest row) and ends the others, naming both in a Handled card. A duplicate that is still
    /// working is left alone unless the kept one is the recorded job, since without a record the node cannot say which of the two is the real one.
    /// </summary>
    private async Task EndDuplicatePlannersAsync(CancellationToken cancellationToken)
    {
        foreach (var flight in state.Flights().Where(f => f.State is FlightState.Flying or FlightState.Held).ToList())
        {
            var planner = PlannerName(flight);
            var rows = state.Sessions().Where(s => string.Equals(s.Name, planner, StringComparison.OrdinalIgnoreCase) && !s.Gone
                && s.State is SessionState.Working or SessionState.Waiting or SessionState.Idle && !_plannersEnded.ContainsKey(s.Id)).ToList();
            if (rows.Count < 2)
            {
                continue;
            }
            var recorded = _plannerJobs.TryGetValue(flight.Code, out var job) ? rows.FirstOrDefault(r => r.Id == job) : null;
            var kept = recorded ?? rows.OrderByDescending(r => r.StartedAt).First();
            var extras = rows.Where(r => r != kept && (recorded is not null || r.State != SessionState.Working)).ToList();
            if (extras.Count == 0)
            {
                continue;
            }
            var allRows = state.Sessions().ToList();
            var jobs = extras.Select(r => r.Id).SelectMany(j => Sessions.SessionJobs.ToStop(allRows, j)).Distinct(StringComparer.Ordinal)
                .Where(j => !Sessions.SessionJobs.ToStop(allRows, kept.Id).Contains(j, StringComparer.Ordinal)).ToList();
            await Sessions.SessionJobs.StopAllQuietlyAsync(workers, jobs, SessionEndReasons.DuplicatePlanner, "node", cancellationToken);
            foreach (var row in extras)
            {
                _plannersEnded[row.Id] = true;
            }
            var stopped = string.Join(", ", extras.Select(r => r.Id));
            state.RaiseCard(CardBin.Handled, DuplicatePlannerEnded, Verbs.FlightTarget(flight.Code), $"{flight.Code} had more than one planner: {stopped} ended",
                $"{planner} was running as {kept.Id} and as {stopped}. The node kept {kept.Id} and ended {stopped}.");
        }
    }

    /// <summary>
    /// <c>plan-flight</c>. On a flight whose planner asked a question (#1929) the words after the verb that are not <c>correct=</c> are the person's answer,
    /// kept on <see cref="FlightRow.PlannerAsks"/> so an admission queue or a gate hold carries them to the planner that starts later; a live asking planner is
    /// stopped first and the start counts as replacing it.
    /// </summary>
    private async Task PlanFlightAsync(CommandRequest command, CancellationToken cancellationToken)
    {
        var flight = FlightOf(command.Target);
        var args = command.Args ?? [];
        var correct = args.FirstOrDefault(a => a.StartsWith(Verbs.CorrectArg, StringComparison.OrdinalIgnoreCase)) is { } arg ? arg[Verbs.CorrectArg.Length..].Trim() : null;
        var replacing = false;
        if (flight.PlannerAsks is { } asks && flight.State != FlightState.Landed && flight.OnHold is null)
        {
            var answer = string.Join(' ', args.Where(a => !a.StartsWith(Verbs.CorrectArg, StringComparison.OrdinalIgnoreCase))).Trim();
            // #2167: a plan asked for while the flight waits for a fix PR ends the wait, and the next planner is told who asked; the node's own has its reason.
            if (FlightWaiting.WaitsForFixPr(flight) && command.Who != LegWatch.Who)
            {
                var asker = command.Agent ? command.Who : "the person";
                answer = answer.Length > 0 ? $"{asker} asked for the plan to be made again: {answer}" : $"{asker} asked for the plan to be made again";
            }
            if (answer.Length > 0 && asks.Answer != answer)
            {
                state.UpdateFlight(flight.Code, f => f.PlannerAsks is { } kept ? f with { PlannerAsks = kept with { Answer = answer } } : f);
                flight = FlightOf(command.Target);
            }
            if (state.Sessions().Any(s => s.Id == asks.Session && !s.Gone && s.State is SessionState.Working or SessionState.Waiting or SessionState.Idle && !_plannersEnded.ContainsKey(s.Id)))
            {
                await StopPlannerAsync(flight, cancellationToken);
                await StopQuietly(asks.Session, cancellationToken);
                _plannersEnded[asks.Session] = true;
                replacing = true;
            }
        }
        StartPlanner(flight, replacing, correct);
    }

    /// <summary>
    /// A planner in the flight's plane: it reads the issue and the code, plans the legs, and says <c>planned</c>. It writes
    /// no code; a flight that has legs already gets more after them.
    /// </summary>
    /// <param name="replacing">The planner on it was stopped by the caller: the one-planner refusal does not look at it.</param>
    private void StartPlanner(FlightRow flight, bool replacing = false, string? correct = null)
    {
        // A fold has its call out while it stops the planner and takes the plane down, with this lock let go: a planner started now would
        // run in a plane being removed (PIL1558). The ladder asks before it sends the command; this is the command's own refusal.
        // Asked before Landed: the retirement marks the flight Landed while the call is still out, and which of the two a plan-flight
        // that got the lock in that window met depended on timing; busy is the answer for the whole of the fold.
        if (IsCalling(flight.Code, "being folded"))
        {
            throw new FlightBusyException(BusyRefusal(flight.Code, "being folded", "wait for the fold to end, then ask again"));
        }
        if (flight.State == FlightState.Landed)
        {
            throw new FlightException($"{flight.Code} has landed");
        }
        RefuseIfOnHold(flight.Code);
        // Correct <leg> (#1839): the planner is told to correct this one planned leg, with the leg's brief and the validator's report.
        LegRow? toCorrect = null;
        if (correct is { Length: > 0 })
        {
            toCorrect = state.Legs(flight.Code).FirstOrDefault(l => l.Name == correct)
                ?? throw new FlightException($"{flight.Code} has no leg {correct} to correct");
            if (toCorrect.State != LegState.Planned)
            {
                throw new FlightException($"{flight.Code}/{toCorrect.Name} is {toCorrect.State.ToString().ToLowerInvariant()}, not planned: only a planned leg is corrected");
            }
        }
        var planner = PlannerName(flight);
        var rebootFile = RebootFileOfRole(flight, "planner");
        // One planner a flight: a second would plan the same legs over the first's. Live by its row, started here so
        // lately that the tracker has not listed it yet (PIL118's plan-flight, sent twice two seconds apart, 2026-10-23), or
        // still being started: its start is out and not recorded yet (PIL338). Before the held wait below: a held flight with a planner
        // going is refused as before, as "waits for ..." would be false and its Queued would never clear.
        if (!replacing && (state.Sessions().Any(s => string.Equals(s.Name, planner, StringComparison.OrdinalIgnoreCase)
                && s.State is SessionState.Working or SessionState.Waiting or SessionState.Idle && !s.Gone && !_plannersEnded.ContainsKey(s.Id))
            // #1616: a planner this node started counts as live until its own job id is listed (then its row's state decides, above) or the
            // listing window passes. An older ended row of the same name (PIL1484's se1-pil1484-plan) must not switch this off, or the
            // ladder's plan-flight, queued on the lock behind the pickup's start, passed the guard and a second planner started.
            || (_plannersStarted.TryGetValue(flight.Code, out var at) && time.GetUtcNow() - at < PlannerListedWithin
                && !(_plannerJobs.TryGetValue(flight.Code, out var ownJob) && state.Sessions().Any(s => s.Id == ownJob)))
            || IsStarting(PlanKey(flight.Code))))
        {
            throw new FlightException($"{planner} is planning {flight.Code} already; wait for its planned card, or stop it first");
        }
        if (flight.State == FlightState.Held && !replacing)
        {
            // (A replan after an overlap answer is not this: it replaces a planner already going and starts the fresh one at once.)
            // A flight waiting for a connected flight starts no planner (PIL1222). The wait is its Queued, which the release to Flying keeps, so
            // the sweep's queued-planner pickup starts the planner then, a node restarted meanwhile included.
            // Race with create's plan-on-create and a connect: connect first, this wait applies and the planner starts on release; connect after a
            // planner was started on the still-flying flight, that planner is left be (its planned card goes to Handled for a held flight).
            // Limits: Queued is a snapshot of what the flight waits for now, so it keeps naming a flight whose connection has landed while
            // another remains; and the pickup after a restart needs no legs, so a held flight with legs asked to plan more is not picked up.
            var waits = $"{flight.Code} waits for {FlightWaiting.For(flight)}: its planner starts when that has landed";
            // R1.1: a change of words is stamped now, and QueuedBehind (an admission wait's) is cleared, so the time never belongs to an older admission wait.
            var waitedAt = time.GetUtcNow();
            state.UpdateFlight(flight.Code, f => f.Queued == waits && f.QueuedAt is { } last && waitedAt - last < FlightPhases.QueuedRefresh ? f
                : f with { Queued = waits, QueuedAt = waitedAt, QueuedBehind = null, QueuedSince = f.Queued is null ? waitedAt : f.QueuedSince ?? waitedAt });
            _plannersWaiting[flight.Code] = true;
            if (_heldAnswer.Value is { } box)
            {
                box.Value = waits;
            }
            return;
        }
        // Asked for while the 5-hour window is spent: it waits, and the sweep starts it once the window has reset.
        if (Gate.HoldBecause($"{Verbs.PlanFlight} {Verbs.FlightTarget(flight.Code)}", Models.StartLimitFor(flight.Repo), Models.WeekLimit, NextStepKind, Verbs.FlightTarget(flight.Code), $"{flight.Code} waits to start its planner", Models.WeekPaceFor(flight.Repo), Models.Model(RoleModels.Planner)) is { } heldBy)
        {
            SayHeld(heldBy);
            HoldReplacesWait(flight.Code, null, Gate.HeldAnswer(heldBy));
            _plannersWaiting[flight.Code] = true;
            // The wait is recorded for the stall watch: a planner the gate holds is waiting, not stalled (PIL1190).
            _plannersGateHeld.TryAdd(flight.Code, (time.GetUtcNow(), $"{flight.Code} waits to start its planner: the start gate holds it"));
            return;
        }
        if (_plannersGateHeld.TryRemove(flight.Code, out _))
        {
            // The gate let the start go: the no-planner clock starts now, as it does when admission lets a plan go.
            var released = time.GetUtcNow();
            state.UpdateFlight(flight.Code, f => f with { AdmittedAt = released });
        }
        // The Opus cap and the repo mode: queued on the flight, and the sweep starts it once admitted.
        var plannerModel = Models.Model(RoleModels.Planner);
        // The flight's own planner is left out of every ask, not only a replacing one: the one-planner guard above has refused a live one, so
        // a row still listed here is one the node stopped. Counted, a queued planner's next ask would read it as this flight holding its repo
        // (#2083), and FirstHolderGate would let the older flight in beside the flying leg.
        if (AdmissionWaits(AdmissionRole.Planner, plannerModel, flight, null, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { planner }))
        {
            _plannersWaiting[flight.Code] = true;
            return;
        }
        var subject = Verbs.FlightTarget(flight.Code);
        if (replacing)
        {
            // The plan of the planner before this one is thrown away.
            Ledger?.Mark(new WasteMark(WasteKinds.Replanned, flight.Code, null, null, null, 0, "replanned", time.GetUtcNow()));
        }
        else if (state.Legs(flight.Code).Length == 0)
        {
            // A planner before this one that ended with no legs and no planned card since it started is given up.
            foreach (var gone in state.Sessions().Where(s => string.Equals(s.Name, planner, StringComparison.OrdinalIgnoreCase) && s.State is SessionState.Ended or SessionState.Failed
                && !state.Cards().Any(c => c.Kind == PlannedKind && c.Subject == subject && c.At >= s.StartedAt)))
            {
                GaveUp(flight.Code, gone, "planner given up without planning any legs");
            }
        }
        Launching(PlanKey(flight.Code), $"{planner}, to plan {flight.Code}'s legs", subject,
            new CardChoice { Label = "Start the planner again", Verb = Verbs.PlanFlight, Target = subject },
            async entering =>
            {
                await planes.EnsureAsync(flight.RepoPath, flight.Worktree, flight.Branch, CancellationToken.None);
                // A plan is made on the latest base (#892): a flight held for days had its planner read an old main.
                await planes.CatchUpAsync(flight.Worktree, flight.Base, CancellationToken.None);
                // Read at the launch, not at the command: an answer given while the start waited in a queue or behind a gate is on the flight by now.
                var asked = state.Flights().FirstOrDefault(f => string.Equals(f.Code, flight.Code, StringComparison.OrdinalIgnoreCase))?.PlannerAsks;
                var brief = Briefs.Plan(flight, state.Legs(flight.Code), Briefs.Run(Cli, Socket), options.Machine, await PilotMdOfAsync(flight), DesignRefOf(flight), toCorrect, BriefedAs(rebootFile), asked, Models.Labels);
                entering();
                return ReadOnStart(rebootFile, await workers.StartAsync(new WorkerStart(planner, flight.RepoPath, PlaneOf(flight), brief, Models.Model(RoleModels.Planner), Models.Effort(RoleModels.Planner), Reason: SessionStartReasons.Planner), CancellationToken.None));
            },
            job =>
            {
                if (state.Flights().FirstOrDefault(f => f.Code == flight.Code) is not { State: not FlightState.Landed })
                {
                    return $"{flight.Code} landed while {planner} was being started";
                }
                _plannerJobs[flight.Code] = job;
                _plannersStarted[flight.Code] = time.GetUtcNow();
                Gate.Taken($"{Verbs.PlanFlight} {subject}");
                state.RaiseCard(CardBin.Handled, "planner-started", subject, $"Started {planner} to plan {flight.Code}'s legs");
                // #1929: the start is the answer taken up, so the question stands no longer, and its card goes.
                if (state.Flights().FirstOrDefault(f => string.Equals(f.Code, flight.Code, StringComparison.OrdinalIgnoreCase))?.PlannerAsks is not null)
                {
                    state.UpdateFlight(flight.Code, f => f with { PlannerAsks = null });
                    state.CloseCardsAbout(subject, $"{planner} was started with the answer", LegWatch.PlannerAsksKind, NothingToPlanKind);
                }
                return null;
            },
            replacing: replacing, model: plannerModel);
    }

    // The flights whose planner a spent window holds, until the sweep starts it; kept in memory, so a node restarted meanwhile
    // asks again (flight plan), as it would for a planner that had not been asked for yet.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _plannersWaiting = new(StringComparer.OrdinalIgnoreCase);

    // The flights whose planner start the 5-hour gate holds, since when and why; LegWatch reads it so the hold is a wait, never a stall.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTimeOffset Since, string Why)> _plannersGateHeld = new(StringComparer.OrdinalIgnoreCase);

    internal (DateTimeOffset Since, string Why)? PlannerGateHeld(string code) => _plannersGateHeld.TryGetValue(code, out var held) ? held : null;

    // When this node last started each flight's planner: the tracker lists a new session a poll later.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> _plannersStarted = new(StringComparer.OrdinalIgnoreCase);

    // The job of each flight's planner this node started, so an overlap answer can stop it; one of an earlier run is found by its session row.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _plannerJobs = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan PlannerListedWithin = TimeSpan.FromMinutes(2);

    /// <summary><c>planned flight/&lt;code&gt; &lt;summary&gt;</c>: a card with the legs and the first one's start.</summary>
    private void Planned(CommandRequest command)
    {
        var flight = FlightOf(command.Target);
        HoldForOverlap(flight);
        var legs = state.Legs(flight.Code).OrderBy(l => l.Order).ToList();
        if (legs.FirstOrDefault(l => l.State == LegState.Planned) is not { } first)
        {
            // A fold whose planner adds no leg still ends its plan here: the cleared count is taken afresh, so the flight is not left
            // with no leg cap for the rest of its life (pilot #1453). Only a flight a fold cleared and that has legs: a fresh flight, or
            // one journaled before PIL795, has no cap by design. A fold's planner that says planned before it plans any leg is capped at
            // the old count, as the fold's later legs then count past it.
            if (flight.PlannedLegs is null && flight.FoldedIn.Length > 0 && legs.Count > 0)
            {
                state.PutFlight(flight with { PlannedLegs = legs.Count });
            }
            throw new FlightException($"{flight.Code} has no leg waiting to start: plan them with plan-leg first");
        }
        // #1656: the same plan said again while its planned card is open would close that card and raise it anew, which the repeat
        // detector read as a loop (the watchtower re-said PIL1654's plan). Any change to the legs, a closed card or a cleared plan passes.
        var signature = LegsSignature(legs);
        if (flight.PlanSaidAt is not null && flight.PlannedLegs is not null && flight.PlanSaidLegs == signature
            && state.Cards(openOnly: true).FirstOrDefault(c => c.Kind == PlannedKind && c.Subject == Verbs.FlightTarget(flight.Code)) is { } open)
        {
            throw new FlightException($"{flight.Code}'s plan was already said with these legs and its card {open.Id} is open: press Start there, or plan or change a leg first");
        }
        var summary = string.Join(' ', command.Args ?? []).Trim();
        var lines = legs.Select(l => $"{l.Order}. {l.Name}: {l.Goal}");
        // PIL795: the plan's leg count is kept, so a flight that grows past it (TIA2000 absorbed five unrelated fixes as legs) is noticed.
        // Taken while no leg has flown, or when no count is recorded: a fold clears the count so its plan is taken afresh (pilot #1453).
        // A planned line said later would otherwise move the cap with the growth it measures.
        if (flight.PlannedLegs is null || legs.All(l => l.State == LegState.Planned))
        {
            state.PutFlight(flight with { PlannedLegs = legs.Count });
        }
        // The plan is said now: a planner started after this is a fresh one that is still planning (AdmissionPhases).
        Record(flight.Code, f => f with { PlanSaidAt = time.GetUtcNow(), PlanSaidLegs = signature });
        // A plan re-said after its legs changed is one decision replacing another: the old card is closed as superseded, so the repeat
        // detector does not pair the two cards and raise a find-the-cause task for a deliberate change (pilot #1656).
        // A flight journaled before PlanSaidLegs existed has it null, so its first re-said plan closes the card as "planned again" and the
        // detector can pair the two cards once. A one-time edge; the refuse path above does not depend on it (R2.1 of PIL1656).
        var legsChanged = flight.PlanSaidLegs is not null && flight.PlanSaidLegs != signature;
        state.CloseCardsAbout(Verbs.FlightTarget(flight.Code), legsChanged ? SupersededOutcome + "the plan was said again with changed legs" : "planned again", PlannedKind);
        // A held flight's card offers nothing to press (the node refuses a start), so it is no card for the person yet: it is Handled
        // until the hold lifts, and then comes to them with its Start (NodeState.RefreshPlannedCard). PIL797's "5 legs planned" sat in
        // For you with only Chat and Dismiss (2026-11-09).
        state.RaiseCard(PlannedBin(flight), PlannedKind, Verbs.FlightTarget(flight.Code),
            $"{flight.Code}: {legs.Count} {(legs.Count == 1 ? "leg" : "legs")} planned",
            PlannedDetail(string.Join('\n', (summary.Length > 0 ? new[] { summary } : []).Concat(lines)), flight),
            PlannedChoices(flight, first));
    }

    /// <summary>A stable signature of the legs a plan is said with: order, name, goal, done-when, check and items (#1656).</summary>
    private static string LegsSignature(IEnumerable<LegRow> legs)
        => string.Join('\u001e', legs.Select(l => string.Join('\u001f', l.Order, l.Name, l.Goal, l.DoneWhen, l.Check ?? "", string.Join('\u001d', l.Checklist.Select(i => i.Text)))));

    /// <summary>The line a planned card of a held flight carries in place of Start (#799 rule 6): what the flight waits for.</summary>
    internal const string PlannedWaitingPrefix = "Waiting for ";

    /// <summary>
    /// The choices of a planned card: Start the first leg while the flight is flying, none while it is held (a connected flight waiting for
    /// another to land, or for a package), since the node refuses a start on a flight that is not flying. The card offers Start once the hold
    /// lifts (<see cref="NodeState.PutFlight"/> gives it then).
    /// </summary>
    internal static CardChoice[] PlannedChoices(FlightRow flight, LegRow first)
        => flight.State == FlightState.Flying
            ? [new CardChoice { Label = $"Start {first.Name}", Verb = Verbs.StartLeg, Target = Verbs.LegTarget(flight.Code, first.Name) }]
            : [];

    /// <summary>Where a planned card goes: For you while its Start can be pressed (the flight flies), Handled while the flight is held.</summary>
    internal static CardBin PlannedBin(FlightRow flight) => flight.State == FlightState.Flying ? CardBin.ForYou : CardBin.Handled;

    /// <summary>A planned card's detail with the waiting line of a held flight (and none for a flying one): any waiting line it carried is replaced.</summary>
    internal static string? PlannedDetail(string? detail, FlightRow flight)
    {
        var kept = (detail ?? "").Split('\n').Where(l => !l.StartsWith(PlannedWaitingPrefix, StringComparison.Ordinal)).ToList();
        if (flight.State == FlightState.Held)
        {
            kept.Add($"{PlannedWaitingPrefix}{FlightWaiting.For(flight)}: Start is offered here once it lifts.");
        }
        var text = string.Join('\n', kept).Trim('\n');
        return text.Length == 0 ? null : text;
    }

    /// <summary>
    /// A PR in review is never a draft (PIL483): once a reviewer is recorded, a draft PR of the flight is marked ready, the draft a
    /// changes verdict or a send-back left. Run without the lock (it follows the start), so it asks GitHub directly. GitHub refusing it is a card, never a lost review start.
    /// </summary>
    private async Task MarkReadyForReviewAsync(FlightRow flight)
    {
        try
        {
            var pr = await github.PullRequestAsync(flight.RepoPath, flight.Branch, CancellationToken.None);
            if (pr is { State: "OPEN", Draft: true })
            {
                await github.SetDraftAsync(flight.RepoPath, pr.Number, draft: false, CancellationToken.None);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            state.RaiseCard(CardBin.Handled, PrMarks.RefusedKind, Verbs.FlightTarget(flight.Code), $"GitHub refused to mark {flight.Code}'s PR ready",
                $"{ex.Message}. The review itself started.");
        }
    }
}
