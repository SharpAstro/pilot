using Pilot.Contracts;
using Pilot.Node.Sessions;

namespace Pilot.Node.Flights;

/// <summary>
/// The node's watch on every flying leg's worker, the reason v2 exists: a flight never derails silently. A worker the
/// usage limit stopped is resumed once the limit resets; one that went idle with its leg unfinished is nudged, and rung
/// for when nudging did not help; one that waits on a person, failed, or never showed up is rung for at once (a
/// permission prompt only past <see cref="LegWatch.PromptPatience"/>). Every such card closes by itself when the worker is working again, and a go-around or a finished leg closes them too.
/// </summary>
/// <remarks>
/// What it has resumed and nudged is kept in memory only: a node restarted mid-flight may nudge a worker once more than
/// it would have, which costs a turn, never a silent stall.
/// A flight on the owner's hold (#771) is left alone: no restart, nudge, resume, compaction, go-around, wake, tell, plan or ring
/// for its legs, validators, planner or reviewer. A wait or a recheck outcome that came meanwhile is kept, and the first look
/// after the release takes up every stall from the top, as a fresh one.
/// </remarks>
public sealed partial class LegWatch(NodeState state, Func<CommandRequest, CancellationToken, Task<CommandResult>> run, TimeProvider time) : BackgroundService
{
    /// <summary>Where this says what it would have said on stderr: the node's log (pilot #416), nothing for one built without.</summary>
    public TextWriter Error { get; set; } = TextWriter.Null;

    /// <summary>GitHub's budget: a held finish (<see cref="LegRow.HeldFinish"/>) is not run while it holds.</summary>
    public GhBudget GhBudget { get; set; } = NodeTraffic.Shared.GhBudget;

    /// <summary>The kinds of card the watch raises, all about a leg; the watch closes them when its worker works again.</summary>
    public static readonly string[] Kinds = [Stopped, Idle, Waiting, Failed, Missing, NeverTurned, WorkerEnded];

    /// <summary>The models the redo choice names for its next worker (the worker ladder, PIL402); the node sets it.</summary>
    public RoleModels Models { get; set; } = RoleModels.Unset;

    /// <summary>The Claude Code background tasks of the sessions, read from their transcripts (#1834); none when unset, so a worker's own background task is then not waited on.</summary>
    public BackgroundTaskBook? Background { get; set; }

    // Each kind below says whether it needs someone (PIL474): a card is raised only when the node cannot do the thing itself within
    // its rules, and its title says what is wrong, its first detail line why it needs someone, each choice what it does in this case.

    /// <summary>
    /// A worker the API stopped. Before its usage limit resets nothing is anyone's: the node resumes it itself, so that is a Handled line
    /// said once (<see cref="LimitWait"/>), no open card. A stop with no reset time, or one the resume did not cure, rings: nobody else can fix it.
    /// </summary>
    public const string Stopped = "worker-stopped";

    /// <summary>The Handled line for a usage-limit stop the node resumes by itself once the window resets: no card is open, so nobody is asked.</summary>
    public const string LimitWait = "worker-limit-wait";

    /// <summary>A worker idle past the nudges: the node nudged it twice, so it rings, with the nudge and the fresh worker as the ways on.</summary>
    public const string Idle = "worker-idle";

    /// <summary>A worker waiting on a question or permission only a person can answer: rings, the answer is given in its own session.</summary>
    public const string Waiting = "worker-waiting";

    /// <summary>The Handled line of a worker read idle while the wait an investigator settled still holds: it is neither nudged nor rung (PIL1981).</summary>
    public const string SettledWaitHeld = "worker-wait-settled";

    /// <summary>The Handled line saying a stalled worker is not rung as stuck while its own worker-waiting ring is open (PIL1988).</summary>
    public const string WaitRungHeld = "worker-wait-rung";

    /// <summary>The tail of the Idle ring's title when the node could not tell a worker how its check rerun ended; the Failed case reads it to ring once.</summary>
    private const string CheckEndNotToldTitle = "its worker cannot be told its checks ended";

    /// <summary>The tail of the Idle ring's title when the node could not tell a worker its held finish was refused.</summary>
    private const string HeldFinishNotToldTitle = "its worker cannot be told its held finish was refused";

    /// <summary>A worker whose session failed: rings, since nothing the node may do brings it back but a say or a fresh worker.</summary>
    public const string Failed = "worker-failed";

    /// <summary>A worker that never showed up in the session listing: rings, the fresh worker is the way on.</summary>
    public const string Missing = "worker-missing";

    /// <summary>A leg's worker that showed no first turn after two starts.</summary>
    public const string NeverTurned = "worker-never-turned";

    /// <summary>A worker past its leg's budget: not a stall, so not among <see cref="Kinds"/>; it closes when the budget is extended or the leg ends.</summary>
    public const string OverBudget = "over-budget";

    /// <summary>A flight's reviewer that stopped, or never showed up, without its verdict.</summary>
    public const string ReviewStalled = "review-stalled";

    /// <summary>The kind of ring for a leg's validator that stopped without its answer.</summary>
    public const string ValidationStalled = "validation-stalled";

    /// <summary>What a <see cref="ValidationStalled"/> card is closed with once its leg no longer waits for its validator (#1469).</summary>
    public const string ValidationMovedOn = "its leg no longer waits for its validator";

    /// <summary>A leg past <see cref="StaleLegs.MostGoArounds"/> go-arounds or <see cref="StaleLegs.MostFlying"/> flying: a Handled line, once per leg, with its check runs as a table.</summary>
    public const string LegStale = "leg-stale";

    /// <summary>The files a flight's change touches (repo-relative), to tell its failures from others'; null when unread. The node sets it.</summary>
    public Func<FlightRow, CancellationToken, Task<IReadOnlyList<string>?>> ChangedFiles { get; set; } = (_, _) => Task.FromResult<IReadOnlyList<string>?>(null);

    /// <summary>A flight in the air with no legs whose planner stopped, or never started.</summary>
    public const string PlanStalled = "plan-stalled";

    /// <summary>The Ring card of a planner's question about a flight with no legs, once the asking session has ended (#1929).</summary>
    public const string PlannerAsksKind = "planner-asks";

    /// <summary>Who the watch's commands are from, in the command log and on the cards it closes.</summary>
    public const string Who = "node";

    /// <summary>How often it looks.</summary>
    public TimeSpan Interval { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>How long after its limit resets a stopped worker is resumed: the reset time is the API's, not this clock's.</summary>
    public TimeSpan ResetMargin { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>How long a worker sits idle on an unfinished leg before it is nudged: a turn that just ended may be followed by its report.</summary>
    public TimeSpan IdleGrace { get; init; } = TimeSpan.FromMinutes(3);

    /// <summary>How long a started worker has to show up in the session listing.</summary>
    public TimeSpan ShowUpGrace { get; init; } = TimeSpan.FromMinutes(3);

    /// <summary>How long a flight may be in the air with no legs and no planner before the watch starts one: whoever created it plans it first.</summary>
    public TimeSpan PlanGrace { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>How long a started planner has to show a first turn (context above 0, or a response) before the node stops it and starts it once more.</summary>
    public TimeSpan FirstTurnGrace { get; init; } = TimeSpan.FromMinutes(3);

    /// <summary>The planner this node started for a flight (by flight code): its job and when, for one the session listing never shows; the node sets it.</summary>
    public Func<string, (string Job, DateTimeOffset At)?> StartedPlanner { get; set; } = _ => null;

    /// <summary>Whether a plan: start of the flight is out and not recorded yet (#1616); wired from the commander as StartedPlanner is.</summary>
    public Func<string, bool> PlannerStarting { get; set; } = _ => false;

    /// <summary>Whether a leg session start (worker, ticker, validator or go-around) is out for the flight and not recorded yet (#1724): its brand-new worker is not a duplicate; wired from the commander.</summary>
    public Func<string, bool> LegsStarting { get; set; } = _ => false;

    /// <summary>
    /// Whether a leg's wake, its wait come, waits for admission (#1211): a waiting leg holds no repo, so another flight may have taken it. Wired to
    /// <see cref="LegCommander.WakeWaits"/>; a watch without admission wakes at once.
    /// </summary>
    public Func<FlightRow, LegRow, bool> WakeWaits { get; set; } = (_, _) => false;

    /// <summary>Whether the 5-hour start gate holds a flight's planner start, and since when and why; the node sets it. Held is a wait, not a stall (PIL1190).</summary>
    public Func<string, (DateTimeOffset Since, string Why)?> PlannerGateHeld { get; set; } = _ => null;

    /// <summary>Whether a flight has a live call out (a fold, a move): such a flight's planner stop is the call's, not a stall; the node sets it (PIL1558).</summary>
    public Func<string, bool> CallingAnything { get; set; } = _ => false;

    /// <summary>Stops a flight's planner (claude stop), forgets it, and starts a fresh one in its place; the node sets it. Throws when the start is refused.</summary>
    public Func<string, CancellationToken, Task> RestartPlanner { get; set; } = (_, _) => Task.CompletedTask;

    /// <summary>Stops a flight's planner (claude stop) and forgets it, with no fresh one; the node sets it.</summary>
    public Func<string, CancellationToken, Task> StopPlanner { get; set; } = (_, _) => Task.CompletedTask;

    /// <summary>Stops a leg's worker and starts a fresh one in its place, not counted as a go-around (flight code, leg name); the node sets it. Throws when the start is refused.</summary>
    public Func<string, string, CancellationToken, Task> RestartWorker { get; set; } = (_, _, _) => Task.CompletedTask;

    /// <summary>As <see cref="RestartWorker"/>, for the leg's validator.</summary>
    public Func<string, string, CancellationToken, Task> RestartValidator { get; set; } = (_, _, _) => Task.CompletedTask;

    /// <summary>
    /// The plane's HEAD for a flight (by code), read off the lock; the node sets it. Null when it cannot be read, which keeps the ticking
    /// pass off: a leg whose HEAD is unknown rings as it always did.
    /// </summary>
    public Func<string, CancellationToken, Task<string?>> PlaneHead { get; set; } = (_, _) => Task.FromResult<string?>(null);

    /// <summary>
    /// The number of commits in a flight's plane since a commit (flight code, the leg's StartHead), read off the lock; the node sets it.
    /// Null when it cannot be read: a card then says the count is unknown, never none.
    /// </summary>
    public Func<string, string, CancellationToken, Task<int?>> PlaneCommits { get; set; } = (_, _, _) => Task.FromResult<int?>(null);

    /// <summary>Starts a leg's ticking pass (flight code, leg name; PIL804): the node sets it. Throws when the start is refused.</summary>
    public Func<string, string, CancellationToken, Task> StartTicker { get; set; } = (_, _, _) => Task.CompletedTask;

    /// <summary>Stops a session by its job (claude stop); the node sets it.</summary>
    public Func<string, CancellationToken, Task> StopSession { get; set; } = (_, _) => Task.CompletedTask;

    /// <summary>How long a background session waits on its person before it rings rather than being a card for you.</summary>
    public TimeSpan RingAfter { get; init; } = TimeSpan.FromMinutes(15);

    /// <summary>
    /// How long a session waits on its person before it is a card at all: a prompt answered at its terminal within it is no
    /// card, where every one was a card raised and closed again within a look or two, piling up in Handled.
    /// </summary>
    public TimeSpan CardAfter { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// How long a worker's permission prompt stands before it rings. Claude Code's built-in safety check (a removal it cannot read)
    /// denies its own prompt after 2 minutes and the worker goes on (measured on 2.1.358: 120.0 s after the prompt). An ask rule's
    /// prompt has no limit, but the PermissionRequest hook's input does not say which kind a prompt is, so every one gets those
    /// 2 minutes and a margin. A question to the person rings at the first look.
    /// </summary>
    public TimeSpan PromptPatience { get; init; } = TimeSpan.FromSeconds(150);

    /// <summary>The cards of held asks, which this watch rings once they have outlasted <see cref="PromptPatience"/>; null in a test with none.</summary>
    public SessionAskCards? AskCards { get; set; }

    /// <summary>How many times one worker is nudged before the watch rings instead.</summary>
    public int MaxNudges { get; init; } = 2;

    /// <summary>How a worker runs the CLI, socket and all, for the nudge: <see cref="Briefs.Run"/>, as its brief says it.</summary>
    public string Pilot { get; init; } = "pilot";

    /// <summary>The share of its window past which an idle worker is compacted, then replaced, never nudged.</summary>
    public double FullShare { get; init; } = 0.9;

    /// <summary>What holds a compaction while the 5-hour window is spent: the node's one gate; null in a test with none.</summary>
    public StartGate? Gate { get; set; }

    /// <summary>Whether sessions are taking turns at all (PIL791): while an outage is open the first-turn ladders neither restart nor ring per session. The node shares its one; a test gets its own.</summary>
    public TurnOutage Outage { get => _outage ??= new TurnOutage(state); set => _outage = value; }
    private TurnOutage? _outage;

    // PIL791: what the ending of an outage redoes. The window of the outage that ended last, kept until one whole look has run on it; the
    // outage it was last seen for; each subject's job the outage held a first-turn restart of (by the ladder's key); and the jobs redone,
    // so one start is redone once.
    private (DateTimeOffset Since, DateTimeOffset Until)? _redoWindow;
    private (DateTimeOffset Since, DateTimeOffset Until)? _seenWindow;
    private readonly Dictionary<string, string> _outageHeld = new(StringComparer.Ordinal);
    private readonly HashSet<string> _redone = new(StringComparer.Ordinal);

    // By worker job: the response it had when it was compacted for a full context; by leg subject: the worker job the leg was sent round from for one.
    private readonly Dictionary<string, DateTimeOffset?> _compactedFull = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _replacedFull = new(StringComparer.Ordinal);

    // By worker job: the reset each was resumed after, and how often it was nudged.
    private readonly Dictionary<string, DateTimeOffset> _resumedEarly = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _resumedAfter = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
    // By worker job: the reset a usage-limit stop was said to be waiting for, so the Handled line is written once, not every look.
    private readonly Dictionary<string, DateTimeOffset> _limitSaid = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);

    private readonly Dictionary<string, int> _nudges = new Dictionary<string, int>(StringComparer.Ordinal);

    // By worker job: when it was last nudged, and how many of the nudges before that it answered, so a ring can say.
    private readonly Dictionary<string, DateTimeOffset> _nudgedAt = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _answered = new Dictionary<string, int>(StringComparer.Ordinal);

    // By worker job: when a leg's wait ended and the worker was woken for it. The wake counts as the worker's last word, so
    // the idle grace runs from it and the same worker is not nudged on top of its wake.
    private readonly Dictionary<string, DateTimeOffset> _wokenAt = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);

    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        while (!stopping.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(Interval, time, stopping);
                await LookAsync(stopping);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // The watch must outlive anything one look throws: a dead watch is the silent derail itself.
                await Error.WriteLineAsync($"leg watch: one look failed, looking again: {ex.Message}");
            }
        }
    }

    /// <summary>One look at every flying leg's worker, and every flight's reviewer, acting on what it finds.</summary>
    public async Task LookAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var sessions = state.Sessions();
        _ladderLooked.Clear();
        Outage.JudgeLimit(sessions, now);
        Outage.Look(sessions, now, state.Usage());
        if (Outage.LastWindow is { } ended && ended != _seenWindow)
        {
            // An outage ended since the last look: every start that fell in it is redone once, before any ladder of its own.
            _seenWindow = ended;
            _redoWindow = ended;
        }
        // A leg left flying on a landed flight (by a landing of an earlier version, or any path that lands without ending its legs) ends here.
        state.EndFlyingLegsOfLanded();
        AskCards?.Look(now, PromptPatience);
        // A reboot request that stands (#916): every ladder below nudges, restarts or rings a session the request just ended, so none runs.
        if (Gate?.Reboot?.Stands == true)
        {
            return;
        }
        // A grounded flight's sessions are told, then ended past the grace; a released one's are started afresh, before any stall look sees them.
        await LookAtGroundedAsync(sessions, now, cancellationToken);
        sessions = state.Sessions();
        await LookAtReviewsAsync(sessions, now, cancellationToken);
        await LookAtValidatorsAsync(sessions, now, cancellationToken);
        await LookAtStraysAsync(sessions, now, cancellationToken);
        LookAtWaiting(sessions, now);
        await LookAtLegWaitsAsync(now, cancellationToken);
        await LookAtFollowUpResumesAsync(now, cancellationToken);
        await LookAtLegRechecksAsync(now, cancellationToken);
        LookAtHeldFinishes(now, cancellationToken);
        await LookAtStaleLegsAsync(now, cancellationToken);
        await LookAtPlannersAsync(sessions, now, cancellationToken);
        var asking = SessionAskCards.Asking(state.Cards(openOnly: true));
        foreach (var leg in LegsInPlay().Where(l => l.State == LegState.Flying && l.WorkerJob is not null))
        {
            if (OnHold(leg.Flight))
            {
                continue;
            }
            if (leg.WorkerJob is not { } workerJob)
            {
                continue;
            }
            var subject = Verbs.LegTarget(leg.Flight, leg.Name);
            var worker = sessions.FirstOrDefault(s => s.Id == workerJob);
            // A leg in its ticking pass is its ticker's: the worker ended, and the ticker ticks what its commits cover and finishes.
            // An idle worker is left alive while its ticker works, on purpose: it costs nothing idle, ticks are idempotent should it be
            // woken, and the finish (StopWorkerAfterFinishAsync) or a go-around (StopTickerAsync) stops both sessions.
            if (leg.TickerJob is not null)
            {
                await LookAtTickerAsync(leg, sessions, now, cancellationToken);
                continue;
            }
            // A worker whose ask has a card of its own (#2243) is at that card: no other card says it waits or has stopped.
            if (asking.Contains(workerJob))
            {
                state.CloseCardsAbout(subject, "it is answered on its card", Kinds);
                continue;
            }
            // A session that owns a job queued or running by its own row id has plainly started (it ran the command that made the job), whatever
            // its listing shows: no first-turn restart or ring for it (PIL1229). By row only, never by name, so a replacement of a stalled
            // worker (which keeps the name) is still judged on its own turns.
            if (worker is not null && NoTurnYet(worker) && state.Jobs().Any(j => j.State is JobState.Running or JobState.Queued
                && j.Owner is { Length: > 0 } owner && (owner == worker.Id || owner == worker.SessionId)))
            {
                continue;
            }
            // A worker that shows no first turn is stopped and started once more, before any ring or nudge.
            var (turned, twice) = await FirstTurnLadderAsync(subject, workerJob, worker, leg.StartedAt ?? now, "worker", NeverTurned, subject, Name(leg), now,
                token => RestartWorker(leg.Flight, leg.Name, token), cancellationToken);
            if (twice is not null && worker is not null)
            {
                state.RaiseCard(CardBin.Ring, NeverTurned, subject, $"{Name(leg)}'s worker never took a turn after two starts", twice, Choices(leg, null, "Resume"),
                    summary: $"The worker of {Name(leg)} never started working, even after two starts. Only a fresh start can get the leg going.");
            }
            if (turned)
            {
                continue;
            }
            if (worker is null)
            {
                if (leg.StartedAt is { } started && Quiet(now, started) > ShowUpGrace)
                {
                    Ring(leg, Missing, $"{Name(leg)}'s worker {leg.Worker} never showed up, {Ago(now, started)} after it started",
                        $"started as job {leg.WorkerJob}, and no session of that id is running on this machine, so there is nobody to say anything to"
                        + (twice is null ? "" : $"; {twice}"));
                }
                continue;
            }
            state.CloseCardsAbout(subject, "it showed up", Missing);
            if (worker.Budget is { } budget && worker.SpendWeighted > budget)
            {
                await NotePlaneAsync(leg, cancellationToken);
                var more = budget + budget / 2;
                var inv = System.Globalization.CultureInfo.InvariantCulture;
                // Needs someone: only the controller may spend past a budget the leg was given.
                state.RaiseCard(CardBin.Ring, OverBudget, subject, string.Create(inv, $"{Name(leg)}'s worker has spent {worker.SpendWeighted:N0} of its {budget:N0} budget"),
                    string.Join(' ', new[] { $"{PlaneState(leg)}; it keeps working until you choose, and nothing is stopped by itself. Raising the budget lets it spend up to {more:N0}.", Models.NextWorkerNote(leg) }.Where(s => s is not null)),
                    [
                        new CardChoice { Label = "Raise the budget", Verb = Verbs.ExtendBudget, Target = subject, Args = [more.ToString(System.Globalization.CultureInfo.InvariantCulture)] },
                        new CardChoice { Label = Verbs.RestartWorker, Verb = Verbs.GoAround, Target = subject, Args = [string.Create(inv, $"the last worker spent {worker.SpendWeighted:N0} of a {budget:N0} budget")] },
                    ],
                    summary: $"The worker of {leg.Flight}/{leg.Name} is past its budget but keeps working. Give it more room, or let it go and start another.");
            }

            // The plane's state (one git run) is read only where a card is about to be raised, not on every look of an idle worker.
            switch (worker.State)
            {
                case SessionState.Working:
                    state.CloseCardsAbout(subject, "working again", Kinds);
                    break;
                case SessionState.Waiting:
                    // Waiting on its own work, not on a person (PIL800): a recorded wait, a check rerun not yet told, a check job or a job
                    // of its own queued or running is a normal wait, as for an idle worker, and the end of that work wakes it. A question or
                    // a tool call that needs approval is the exception: it waits on a person whatever its jobs are doing.
                    var own = AsksThePerson(worker) ? OwnWait.None : WaitsOnOwnWork(leg, worker);
                    if (own != OwnWait.None)
                    {
                        NoteWaitingOnOwnWork(leg, own);
                        break;
                    }
                    // Waiting on the node, not on a person (#799 rule 3, row c17099): no ring while the node has the next move.
                    if (WaitsOnNode(leg, worker) && await NodeTakesOverAsync(leg, worker, cancellationToken))
                    {
                        break;
                    }
                    // A call that only acts inside its own plane needs no person (PermissionGate allows it by hook): still waiting a look later,
                    // the hook was missed or came too late, so the leg goes round once with a brief that says how to do it without the prompt,
                    // and a repeat rings.
                    if (await SafeCallRoundAsync(leg, worker, subject, now, cancellationToken))
                    {
                        break;
                    }
                    // A permission prompt may still end by itself: nothing is raised until it has outlasted Claude Code's own limit. One
                    // with no time to it (no hook told of it) rings at once.
                    var prompt = IsPermissionPrompt(worker);
                    if (prompt && worker.WaitingSince is { } asked && Quiet(now, asked) < PromptPatience)
                    {
                        break;
                    }
                    // What a ring says of the wait's end: the worker cannot go on past a question, while a prompt may end by itself. Nobody is sent
                    // into a session the node started (#2243): a question in words is answered on the card, and a prompt it holds no answer to is not.
                    var where = Where(worker);
                    var held = !prompt ? null
                        : worker.WaitingSince is { } stood ? $"the prompt has stood {Ago(now, stood)} and outlasted Claude Code's own limit{where.Prompt}"
                        : $"the prompt waits for an answer{where.Waiting}";
                    // A real question keeps its own words; a permission prompt is said by the call it asks leave for, when that is known.
                    await NotePlaneAsync(leg, cancellationToken, Waiting);
                    if (WantedCall(leg, worker) is { } wants)
                    {
                        Ring(leg, Waiting, $"{Name(leg)}'s worker wants to {wants}",
                            $"it wants to {wants}; {held ?? "it cannot go on until it is answered" + where.Waiting} ({PlaneState(leg)})", worker,
                            lead: $"The worker of {Name(leg)} wants to {wants}.", cause: WaitCause(worker, wants));
                        break;
                    }
                    var asks = worker.WaitingFor is { Length: > 0 } what ? what : "a question or a permission";
                    Ring(leg, Waiting, $"{Name(leg)}'s worker waits on you for {Clip(asks)}",
                        $"{asks}; {held ?? "the worker cannot go on until it is answered" + where.Waiting} ({PlaneState(leg)})", worker, cause: WaitCause(worker, asks));
                    break;
                case SessionState.Failed:
                    // A worker that died while its finish is the node's to run, or while work of its own is open, is not failed in a way that
                    // needs a person (#1903): the same one test as for a waiting worker, and the node's own finish run counts too.
                    if (_resuming.ContainsKey(subject))
                    {
                        state.CloseCardsAbout(subject, "the node runs its finish", Failed);
                        break;
                    }
                    if (WaitsOnOwnWork(leg, worker) is var failedOwn && failedOwn != OwnWait.None)
                    {
                        state.CloseCardsAbout(subject, $"it waits on its own work, not on you ({DescribeOwnWait(failedOwn)})", Failed);
                        break;
                    }
                    // Spoken to just now (a recheck outcome, a wait's wake, a held finish's refusal): the say resumes it, and it is judged
                    // again past the grace. When that tell failed and rang by itself, no second card is raised beside it.
                    if (_wokenAt.TryGetValue(workerJob, out var toldAt) && Quiet(now, toldAt) < IdleGrace)
                    {
                        break;
                    }
                    if (state.Cards().Any(c => c.State == CardState.Open && c.Kind == Idle && c.Subject == subject
                        && (c.Title.EndsWith(CheckEndNotToldTitle, StringComparison.Ordinal) || c.Title.EndsWith(HeldFinishNotToldTitle, StringComparison.Ordinal))))
                    {
                        break;
                    }
                    await NotePlaneAsync(leg, cancellationToken, Failed);
                    Ring(leg, Failed, worker.ApiError is { } why ? $"{Name(leg)}'s worker failed: the API said {why}" : $"{Name(leg)}'s worker failed with {PlaneState(leg)}",
                        $"its session is in a failed state and the leg is not finished ({PlaneState(leg)}), which the node cannot cure by itself", worker);
                    break;
                case SessionState.Idle or SessionState.Ended when worker.ApiError is { } error:
                    // Stopped by the API with work of its own open: the work's end tells it, and the stop is judged after (PIL1229).
                    if (WaitsOnOwnWork(leg, worker) != OwnWait.None)
                    {
                        break;
                    }
                    await StoppedAsync(leg, worker, error, now, cancellationToken);
                    break;
                case SessionState.Idle or SessionState.Ended:
                    await IdleAsync(leg, worker, now, cancellationToken);
                    break;
            }
        }
        foreach (var key in _firstTurns.Keys.Where(k => !_ladderLooked.Contains(k)).ToArray())
        {
            _firstTurns.Remove(key);
        }
        if (_redoWindow is not null)
        {
            // A whole look has run on the window: what it held and did not redo was a session that took a turn, or one that is gone.
            _redoWindow = null;
            _outageHeld.Clear();
            _redone.Clear();
        }
    }

    /// <summary>Whether the flight is on the owner's hold now, read from the row as it is kept, since a hold can come mid-look.</summary>
    private bool OnHold(string code) =>
        state.Flights().Any(f => f.OnHold is not null && string.Equals(f.Code, code, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// A flying leg whose worker waits on a file or a time (<see cref="LegRow.Wait"/>): once the file exists or the time comes the
    /// wait is cleared first, so it fires once, and the worker is woken with a say naming what came. Every wait ends by waking the
    /// worker: at its <c>--until</c> with or without a file, and a file wait with none at <see cref="LegWait.DefaultFileWait"/>.
    /// </summary>
    private async Task LookAtLegWaitsAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        foreach (var leg in LegsInPlay().Where(l => l is { State: LegState.Flying, Wait: not null }))
        {
            // A held flight's worker is not woken: the wait stays, and fires on the first look after the release.
            if (OnHold(leg.Flight))
            {
                continue;
            }
            if (leg.Wait is not { } wait)
            {
                continue;
            }
            var wakeAt = wait.WakeAt;
            var came = wait.Path is { } path && (File.Exists(path) || Directory.Exists(path))
                ? $"`{path}` now exists"
                : now >= wakeAt
                    ? (wait.Path is { } missing
                        ? $"it is {wakeAt.ToLocalTime():HH:mm}, the time you gave, and `{missing}` has not come"
                        : $"it is {wakeAt.ToLocalTime():HH:mm}, the time you waited until")
                    : null;
            var subject = Subject(leg);
            if (came is null)
            {
                continue;
            }
            // Its wait held no repo, so the wake takes its turn: while admission says wait, the wait stays (the leg still holds nothing) and the
            // leg's Queued says why; the next look asks again (#1211).
            if (state.Flights().FirstOrDefault(f => f.Code == leg.Flight) is { } flight && WakeWaits(flight, leg))
            {
                continue;
            }
            state.PutLeg((state.Legs(leg.Flight).FirstOrDefault(l => l.Name == leg.Name) ?? leg) with { Wait = null });
            state.CloseCardsAbout(subject, "the wait is over", LegCommander.WaitLateKind);
            if (leg.WorkerJob is not { } job)
            {
                continue;
            }
            _wokenAt[job] = now;
            var result = await SayAsync(job, $"Your wait is over: {came}.{(wait.Why.Length > 0 ? $" You waited because: {wait.Why}." : "")} Carry on with your leg `{leg.Name}` of {leg.Flight}.", cancellationToken);
            if (!result.Ok)
            {
                Ring(leg, Idle, $"{leg.Flight} is stuck: its wait is over but its worker cannot be woken", $"the node tried to tell it what came: {result.Error ?? "no reason given"}; nothing else will wake the leg, so start a fresh worker for it");
            }
        }
    }

    /// <summary>
    /// A flying leg whose finish's check rerun ended with an outcome its worker may not have heard (<see cref="LegRecheck.Outcome"/>: the
    /// finish was answered queued, or a retry was refused, or the node restarted): the recheck is cleared first, so it is said once, and the
    /// worker is told what came of it. Rings when it cannot be told, as a wait that cannot be woken does. The node's own finish of a
    /// restarted rerun (<see cref="ResumeFinishAsync"/>) ends the same way, with its word kept as the outcome, on a leg that may be Done.
    /// </summary>
    private async Task LookAtLegRechecksAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        // A rerun the node restarted under and that names who asked: the node runs that same finish itself, once, detached from this loop
        // and under its own stopping token (never a caller's), so the worker has nothing to repeat (pilot #819).
        foreach (var leg in LegsInPlay().Where(l => l is { State: LegState.Flying, Recheck: { Resume: true, Outcome: null } }))
        {
            if (_resuming.TryAdd(Subject(leg), 0))
            {
                state.CloseCardsAbout(Subject(leg), "the node runs the finish its worker asked for", Failed);
                var resume = Task.Run(() => ResumeFinishAsync(leg, cancellationToken), CancellationToken.None);
                lock (_heldRuns)
                {
                    _heldRuns.Add(resume);
                }
            }
        }
        // A Done leg is told only the word of the node's own finish (ResumeFinishAsync), kept on the leg until told so a node that stops
        // between that finish and this look still tells it after the restart. Any other outcome a Done leg carries (an accepted finish whose
        // rerun then ended, say) was written for a worker that is gone, and is not said to anyone. A Flying leg of a landed flight is not in
        // play, so its outcome is not said either (pilot #797).
        foreach (var leg in LegsInPlay().Where(l => l is { State: LegState.Flying, Recheck.Outcome: not null }).Concat(state.Legs().Where(IsNodeFinishWord)).Where(l => !_resuming.ContainsKey(Subject(l))))
        {
            if (OnHold(leg.Flight))
            {
                continue;
            }
            if (leg.Recheck is not { Outcome: { } outcome })
            {
                continue;
            }
            state.PutLeg(leg with { Recheck = null });
            // The ticker's finish is the one being told of when it is the leg's active session (its worker ended).
            if ((leg.TickerJob ?? leg.WorkerJob) is not { } job)
            {
                continue;
            }
            _wokenAt[job] = now;
            var result = await SayAsync(job, outcome, cancellationToken);
            // A worker whose leg is done is on its way out: no ring that it could not be told.
            if (!result.Ok && leg.State == LegState.Flying)
            {
                Ring(leg, Idle, $"{leg.Flight} is stuck: {CheckEndNotToldTitle}", $"the node tried to tell it how the check rerun ended: {result.Error ?? "no reason given"}");
            }
        }
    }

    /// <summary>
    /// A flying leg whose finish GitHub's pause refused (<see cref="LegRow.HeldFinish"/>): once its time has passed and GitHub's budget no longer
    /// holds, the node runs that same finish itself, detached and under its own token, one at a time per leg (pilot #1414). Its time is the reset
    /// the refusal named, which can be the next hour's: a budget GitHub frees before it ends the wait too (<see cref="GhBudget.FreedSince"/>, #1550).
    /// </summary>
    private void LookAtHeldFinishes(DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (GhBudget.HeldUntil() is not null)
        {
            return;
        }
        // The runs that ended are dropped on every look, so the list holds only runs in flight, never a task per finish since the node started.
        lock (_heldRuns)
        {
            _heldRuns.RemoveAll(t => t.IsCompleted);
        }
        foreach (var leg in LegsInPlay().Where(l => l is { State: LegState.Flying, HeldFinish: { } held } && (held.Until <= now || GhBudget.FreedSince(held.Since))))
        {
            if (!OnHold(leg.Flight) && _resuming.TryAdd(Subject(leg), 0))
            {
                state.CloseCardsAbout(Subject(leg), "the node runs the finish its worker asked for", Failed);
                var run = Task.Run(() => RunHeldFinishAsync(leg, cancellationToken), CancellationToken.None);
                lock (_heldRuns)
                {
                    _heldRuns.Add(run);
                }
            }
        }
    }

    // The detached runs of the node's own finishes (held and resumed), so a caller can await their end instead of polling for it.
    private readonly List<Task> _heldRuns = [];

    /// <summary>Completes once every finish the node runs itself, started so far has ended (each run catches its own failures, so this never throws).</summary>
    public async Task WhenNodeFinishesEndAsync()
    {
        while (true)
        {
            Task[] runs;
            lock (_heldRuns)
            {
                runs = [.. _heldRuns];
                _heldRuns.Clear();
            }
            if (runs.Length == 0)
            {
                return;
            }
            await Task.WhenAll(runs);
        }
    }

    private async Task RunHeldFinishAsync(LegRow leg, CancellationToken cancellationToken)
    {
        var subject = Subject(leg);
        if (leg.HeldFinish is not { } held)
        {
            return;
        }
        try
        {
            await Ready.WaitAsync(cancellationToken);
            var command = new CommandRequest
            {
                Verb = Verbs.FinishLeg,
                Target = subject,
                Args = held.Report.Length > 0 ? ["done", held.Report] : ["done"],
                Who = held.By,
            };
            CommandResult result;
            try
            {
                result = await run(command, cancellationToken).ToEndAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                result = state.Complete(command, ex.Message);
            }
            if (state.Legs(leg.Flight).FirstOrDefault(l => l.Name == leg.Name) is not { State: LegState.Flying, HeldFinish: { } still } now)
            {
                // Done (the finish ends the worker as any finish does), or the leg ended or went round meanwhile: nothing more.
                return;
            }
            if (result.Ok || result.Way is RefusalWays.Busy or RefusalWays.Unreachable or RefusalWays.WaitsForCi)
            {
                // Ok with the leg still flying is a finish held again (by the command, at the new reset); busy, and GitHub being unreachable
                // (#1934), stay held and are tried at the next look.
                return;
            }
            if (result.Way == RefusalWays.RateLimited)
            {
                // Refused by the limit again and not re-held by the command (the caller was not the worker): held again here, nothing said.
                if (still == held)
                {
                    var at = time.GetUtcNow();
                    var until = result.RateLimitResetAt is { } reset && reset > at ? reset : GhBudget.HeldUntil() is { } budget ? budget : at + GhBudget.UnknownReset;
                    state.PutLeg(now with { HeldFinish = held with { Until = until } });
                }
                return;
            }
            // Refused for another cause: the hold is cleared and the worker told once, in words of its own.
            state.PutLeg(now with { HeldFinish = null });
            if ((now.TickerJob ?? now.WorkerJob) is { } job)
            {
                _wokenAt[job] = time.GetUtcNow();
                var told = await SayAsync(job, $"Your `leg finish done` was held for GitHub's pause, and the node ran it itself once the pause was over, but it was refused: {result.Error ?? "no reason given"}. Fix what it says, then run `leg finish done` again.", cancellationToken);
                if (!told.Ok)
                {
                    Ring(now, Idle, $"{now.Flight} is stuck: {HeldFinishNotToldTitle}", $"the node tried to tell it: {told.Error ?? "no reason given"}");
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            await Error.WriteLineAsync($"leg watch: running the held finish of {subject} failed: {ex.Message}");
        }
        finally
        {
            _resuming.TryRemove(subject, out _);
        }
    }

    private static bool IsNodeFinishWord(LegRow leg) =>
        leg is { State: LegState.Done, Recheck: { Outcome: { } outcome } recheck } && outcome == LegRecheck.NodeFinishedOutcome(recheck.Check);

    /// <summary>Completes when the job runner has taken up what a previous node left, so a resumed finish attaches to a carried check job instead of queueing a second; the node sets it.</summary>
    public Task Ready { get; set; } = Task.CompletedTask;

    // The legs (by subject) whose restarted finish the node is running now, so each is resumed once.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _resuming = new(StringComparer.Ordinal);

    /// <summary>How many restarted finishes the node is running now, or has started and that still wait on <see cref="Ready"/>.</summary>
    public int ResumesInFlight => _resuming.Count;

    /// <summary>
    /// Runs the <c>leg finish done</c> a restart interrupted, for the worker that asked it (its report and who, kept on the leg's
    /// <see cref="LegRecheck"/>): the finish waits on the carried check job, or runs the check afresh when the job died, and records the leg
    /// done or leaves it flying exactly as the worker's own would have. A cancellation (the node stopping again) leaves everything as it is
    /// for the next node. A finish refused because the leg changed meanwhile or is no longer flying only clears the mark.
    /// </summary>
    private async Task ResumeFinishAsync(LegRow leg, CancellationToken cancellationToken)
    {
        var subject = Subject(leg);
        if (leg.Recheck is not { } recheck)
        {
            return;
        }
        try
        {
            await Ready.WaitAsync(cancellationToken);
            var command = new CommandRequest
            {
                Verb = Verbs.FinishLeg,
                Target = subject,
                Args = recheck.Report is { Length: > 0 } report ? ["done", report] : ["done"],
                Who = recheck.By ?? Who,
            };
            string? error;
            var busy = false;
            try
            {
                var result = await run(command, cancellationToken).ToEndAsync(cancellationToken);
                error = result.Ok ? null : result.Error ?? "refused";
                busy = !result.Ok && result.Way == RefusalWays.Busy;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // The node is stopping again: the leg keeps its recheck, and the next node resumes it.
                return;
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }
            if (state.Legs(leg.Flight).FirstOrDefault(l => l.Name == leg.Name) is not { } now)
            {
                return;
            }
            // A refusal because the flight had calls out is no verdict on the leg: another command holds it, in whatever phase (merging the base,
            // rerunning the check, pushing), and when it is the worker's own finish it answers for itself. Nothing is told or written; a mark
            // still on the leg is run again by the next look, once the flight is free.
            if (busy)
            {
                return;
            }
            // A fresh open rerun (no outcome, no mark) is another finish's: the worker's own took the call in the gap before this one did
            // (this one was refused as already rerunning), and it answers for itself. Nothing is told or cleared here.
            if (now.Recheck is { Resume: false, Outcome: null })
            {
                return;
            }
            // The node's word is kept on the leg, as the recheck's outcome, and told by the watch's next look (below, in
            // LookAtLegRechecksAsync): a node that stops before that look is not silent, since the next node's look tells it from the journal.
            if (now.State == LegState.Done && error is null)
            {
                state.PutLeg(now with { Recheck = new LegRecheck { Check = recheck.Check, Since = recheck.Since, Outcome = LegRecheck.NodeFinishedOutcome(recheck.Check) } });
            }
            else if (now.State == LegState.Flying && error is not null)
            {
                state.PutLeg(now with { Recheck = new LegRecheck { Check = recheck.Check, Since = recheck.Since, Outcome = LegRecheck.NodeFinishRefusedOutcome(recheck.Check, error) } });
            }
            else if (now is { State: LegState.Flying, Recheck: { } left } && (left.Resume || left.Outcome is not null))
            {
                // Whatever the finish left of the recheck is spent, and nothing is told of it.
                state.PutLeg(now with { Recheck = null });
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            await Error.WriteLineAsync($"leg watch: finishing {subject} after a restart failed: {ex.Message}");
        }
        finally
        {
            _resuming.TryRemove(subject, out _);
        }
    }

    /// <summary>
    /// A flying leg past <see cref="StaleLegs"/>'s limits raises one Handled <see cref="LegStale"/> card, ever, whose detail is the table of
    /// its check runs. Handled: the node already acts on the leg (the go-around cap and stale watch own the asks); this says why it is slow.
    /// </summary>
    private async Task LookAtStaleLegsAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        foreach (var leg in state.Legs().Where(l => l.State == LegState.Flying))
        {
            // A held flight is parked on purpose, not stale (#771): its leg's card waits for the release, as Staleness skips it.
            if (OnHold(leg.Flight))
            {
                continue;
            }
            var subject = Subject(leg);
            if (state.Cards().Any(c => c.Kind == LegStale && c.Subject == subject))
            {
                continue;
            }
            if (StaleLegs.Why(leg, now, state.Slept()) is not { } why)
            {
                continue;
            }
            var checks = state.Jobs().Where(j => j.Kind == JobKind.Check
                && string.Equals(j.Flight, leg.Flight, StringComparison.OrdinalIgnoreCase) && string.Equals(j.Leg, leg.Name, StringComparison.OrdinalIgnoreCase)).ToArray();
            var flight = state.Flights().FirstOrDefault(f => f.Code == leg.Flight);
            IReadOnlyList<string>? changed = null;
            try
            {
                changed = flight is null ? null : await ChangedFiles(flight, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                changed = null;
            }
            var table = StaleLegs.Table(checks, changed, leg.Check ?? "");
            state.RaiseCard(CardBin.Handled, LegStale, subject, $"{Name(leg)} is stale: {why}",
                checks.Length == 0 ? "no check has run for this leg yet" : table,
                summary: $"{Name(leg)} has gone round or flown past the stale limits. The detail lists its check runs and whether each failure was the flight's. Nothing to do unless the cause is yours to fix.");
        }
    }

    private async Task StoppedAsync(LegRow leg, SessionRow worker, string error, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (leg.WorkerJob is not { } job)
        {
            return;
        }
        if (worker.ApiErrorResetsAt is not { } resets)
        {
            await NotePlaneAsync(leg, cancellationToken, Stopped);
            Ring(leg, Stopped, $"{Name(leg)}'s worker was stopped by the API: {error}", $"the API gave no time the stop clears, so the node cannot resume it by itself ({PlaneState(leg)})", worker);
            return;
        }
        if (now < resets + ResetMargin && Outage.EndedEarly(worker, now) is { } early
            && !(_resumedEarly.TryGetValue(job, out var earlyFor) && earlyFor >= resets))
        {
            // The account limit ended before its reset (PIL1770): resume at once, once per stop.
            _resumedEarly[job] = resets;
            var carry = await SayAsync(worker, "The limit that stopped you has ended. Carry on with your leg from where you left off.", cancellationToken);
            if (carry.Ok)
            {
                state.CloseCardsAbout(Subject(leg), "resumed after the limit ended early", Stopped);
                state.RaiseCard(CardBin.Handled, "worker-resumed", Subject(leg), $"{Name(leg)}'s worker resumed: its usage limit ended early",
                    $"{error}; the limit ended before its reset at {LocalMoment.Of(resets, now)} because {early}");
            }
            else
            {
                Ring(leg, Stopped, $"{Name(leg)}'s worker could not be resumed after its limit ended early", $"the node tried to say carry on to it: {carry.Error ?? "no reason given"}", worker,
                    lead: $"The worker of {Name(leg)} could not be resumed after its usage limit ended early.");
            }
            return;
        }
        if (now < resets + ResetMargin)
        {
            // Needs nobody: the node resumes it itself once the limit resets, so it is a Handled line, said once per reset, not a card.
            if (!_limitSaid.TryGetValue(job, out var said) || said != resets)
            {
                _limitSaid[job] = resets;
                state.RaiseCard(CardBin.Handled, LimitWait, Subject(leg), $"{Name(leg)}'s worker hit the usage limit; the node resumes it at {(resets + ResetMargin).ToLocalTime():HH:mm}",
                    $"{error}; the limit resets at {resets.ToLocalTime():HH:mm} and the node resumes the worker {ResetMargin.TotalMinutes:0} minutes after");
            }
            return;
        }
        if (_resumedAfter.TryGetValue(job, out var done) && done >= resets)
        {
            // Resumed for this reset already and stopped again on the same one: the resume did not take.
            Ring(leg, Stopped, $"{Name(leg)}'s worker is still stopped after its limit reset: {error}", $"the node resumed it once at {done.ToLocalTime():HH:mm} to no effect, and will not say it again", worker,
                lead: $"The worker of {Name(leg)} is still stopped after its usage limit reset, though it was resumed once.");
            return;
        }

        _resumedAfter[job] = resets;
        var result = await SayAsync(worker, "The usage limit that stopped you has reset. Carry on with your leg from where you left off.", cancellationToken);
        if (result.Ok)
        {
            state.CloseCardsAbout(Subject(leg), "resumed after the limit reset", Stopped);
            state.RaiseCard(CardBin.Handled, "worker-resumed", Subject(leg), $"{Name(leg)}'s worker resumed after its usage limit reset");
        }
        else
        {
            Ring(leg, Stopped, $"{Name(leg)}'s worker could not be resumed after its limit reset: {Clip(result.Error ?? "no reason given")}", $"the node tried to say carry on to it: {result.Error}", worker,
                lead: $"The worker of {Name(leg)} could not be resumed after its usage limit reset.");
        }
    }

    /// <summary>The kind of the Handled card that says the node ended a flying leg's current worker by mistake and started a fresh one (#1737).</summary>
    public const string WorkerEndedRestarted = "worker-ended-restarted";

    /// <summary>The kind of the ring for a flying leg's current worker the node or a person ended on purpose, which is never nudged (#1737).</summary>
    public const string WorkerEnded = "worker-ended";

    private readonly HashSet<string> _endedHandled = new(StringComparer.Ordinal);
    private readonly HashSet<string> _endedRestarted = new(StringComparer.Ordinal);

    /// <summary>
    /// A flying leg's current worker that the node or a person ended (its ledger entry has an end by someone other than Claude Code, and
    /// it is not left mid-resume) is not idle: nobody nudges a session that was stopped on purpose, and nothing rings it as stopped working.
    /// One the stray sweep ended as a done or replaced leg's worker while the leg flies on it is started afresh once; any other end, a
    /// refused restart or the same mistake again rings once, naming who ended it and why (#1737). True when the end was handled here.
    /// </summary>
    private async Task<bool> EndedOnPurposeAsync(LegRow leg, SessionRow worker, CancellationToken cancellationToken)
    {
        if (Ledger is null || (worker.State != SessionState.Ended && !worker.Gone))
        {
            return false;
        }
        string[] ids = [worker.SessionId, worker.Id, .. worker.EarlierSessionIds ?? []];
        if (Ledger.Find(ids) is not { EndedAt: not null, EndedBy: { } by } entry || by == SessionLedger.ClaudeEnded || Ledger.LeftMidResume(ids))
        {
            return false;
        }
        if (leg.WorkerJob is not { } job)
        {
            return false;
        }
        var subject = Subject(leg);
        var reason = entry.EndReason ?? "no reason recorded";
        // A reboot made ready ended it so the leg can resume after done: the old path owns it, nothing rings.
        if (reason.Contains(SessionEndReasons.RebootPrep, StringComparison.Ordinal))
        {
            return false;
        }
        // A go-around stops the old worker itself and records the new one a moment later: the leg still names the old row meanwhile.
        if (LegsStarting(leg.Flight))
        {
            return true;
        }
        var mistake = reason.Contains(SessionEndReasons.LegDone, StringComparison.Ordinal) || reason.Contains(SessionEndReasons.DuplicateWorker, StringComparison.Ordinal);
        if (!_endedHandled.Add(job))
        {
            return true;
        }
        if (state.Flights().Any(f => f.State == FlightState.Landed && f.Code == leg.Flight))
        {
            return true;
        }
        string? failed = null;
        if (mistake && _endedRestarted.Add(subject))
        {
            try
            {
                await RestartWorker(leg.Flight, leg.Name, cancellationToken);
                state.RaiseCard(CardBin.Handled, WorkerEndedRestarted, subject, $"{Name(leg)}'s worker (job {job}) was ended by the node and started again",
                    $"{by} ended {job} ({reason}) while it was the current worker of {Name(leg)}, which is flying on it. The node started a fresh worker on the leg.",
                    summary: $"The node ended the worker of {Name(leg)} by mistake and started a fresh one. Nothing to do.");
                return true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failed = ex.Message;
            }
        }
        var again = mistake && failed is null ? "; a fresh worker was ended the same way once before" : "";
        var restart = failed is null ? "" : $"; starting a fresh one failed: {failed}";
        state.RaiseCard(CardBin.Ring, WorkerEnded, subject, $"{Name(leg)}'s worker (job {job}) was ended by {by}: {Clip(reason)}",
            $"{by} ended {job} with the reason \"{reason}\" while the leg is unfinished{again}{restart}. It is not nudged, since a nudge cannot reach a session that was ended on purpose.",
            [new CardChoice { Label = Verbs.RestartWorker, Verb = Verbs.GoAround, Target = subject, Args = [$"the last worker was ended by {by}: {reason}"] }],
            summary: $"The worker of {Name(leg)} was ended by {by} ({Clip(reason)}). A fresh worker takes the leg over from the branch.");
        return true;
    }

    private async Task IdleAsync(LegRow leg, SessionRow worker, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (await EndedOnPurposeAsync(leg, worker, cancellationToken))
        {
            return;
        }
        // A worker that ended its turn on a wait it recorded (pilot leg wait), on a finish whose check is being rerun (the node tells it
        // the outcome, pilot #487) or on a leg whose check job is queued or running is waiting, as it was told to: the wait, the
        // outcome or the job's end wakes it. Never a nudge to a session that has not taken its first turn either (the first-turn
        // check owns it). A job of its own is read further down, after the tell of an ended job and the grace.
        if (LegWait(leg) != OwnWait.None || NoTurnYet(worker))
        {
            return;
        }
        if (leg.WorkerJob is not { } job)
        {
            return;
        }
        var since = worker.LastResponseAt ?? worker.StartedAt;
        if (_wokenAt.TryGetValue(job, out var woken) && woken > since)
        {
            since = woken;
        }
        // A worker the job runner just retold (#756: it sat idle on a job's end) has been spoken to: the silence is counted from that
        // tell, so the retell and this watch's nudge never both fire for the same silence.
        if (state.Jobs().Where(j => j.RetoldAt is { } at && at > since && (j.Owner == worker.Id || j.Owner == worker.SessionId)).Select(j => j.RetoldAt).Max() is { } retold)
        {
            since = retold;
        }
        // Likewise one whose own job's outcome was just told (a --bg worker ended by design resumes on it, #893): its turn comes first.
        if (OwnJobsWait(worker).Spoken is { } spoken && spoken > since)
        {
            since = spoken;
        }
        if (Quiet(now, since) < IdleGrace)
        {
            return;
        }
        // An ended job of this worker its owner was never told (a node restart lost the watch) is told now, instead of nudging
        // or ringing a worker that waits for exactly that word. A tell that fails falls through to the nudge.
        if (await TellEndedJobAsync(leg, worker, cancellationToken))
        {
            return;
        }
        // A worker idle while a job of its own runs or waits its turn is waiting, as it was told to: the job wakes it, so it
        // is not stalled. Its own by row, or by name: a worker Claude Code continued as a copy is a row of its own, while
        // the job it handed over is still the first row's (TIA1739's j13 rang c205 to c207 as stalls, 2026-10-23).
        var cause = ClassifyIdle(leg, worker);
        if (cause == IdleCause.OwnJob)
        {
            if (!OwnJobsWait(worker, leg).Open && HasBackgroundTask(worker))
            {
                if (_ownJobNoted.Add("background:" + job))
                {
                    state.RaiseCard(CardBin.Handled, "worker-waiting-job", Subject(leg), $"{leg.Flight}'s worker is waiting for its background task to end", "idle because it waits on a Claude Code background task of its own (a timer, a monitor); the task's end wakes it, and past the task's bound it is nudged as any idle worker");
                }
            }
            else if (_ownJobNoted.Add(job))
            {
                state.RaiseCard(CardBin.Handled, "worker-waiting-job", Subject(leg), $"{leg.Flight}'s worker is waiting for its job to end", "idle because it waits on a job of its own or of its leg; the job wakes it");
            }
            return;
        }
        // A worker that ended with commits made and steps unticked gets the ticking pass, not a nudge or a go-around (PIL804).
        var tickingTried = false;
        if (worker.State == SessionState.Ended || worker.Gone)
        {
            tickingTried = true;
            if (await TickingPassAsync(leg, now, cancellationToken))
            {
                return;
            }
        }
        // A worker whose context is near full is never nudged: a nudge is a turn it has no room for. It is compacted once, then
        // the leg goes round with a fresh worker (pilot #578). This holds when it has commits too, on purpose: a worker that ran out of
        // room is almost always mid-task, so work remains that a ticker (which only ticks what commits cover) cannot do, and the fresh
        // worker's brief carries the commits so far. An ended worker is the ticking pass's, above, before this.
        if (cause == IdleCause.Full)
        {
            await FullAsync(leg, worker, since, now, cancellationToken);
            return;
        }
        // A worker whose blocked wait an investigator settled and that now reads Idle (its report lost, as on an update from a release with no
        // session-reports.json) still waits on the same thing: no nudge, no worker-idle ring, no new investigator while that wait has not
        // ended and the hold lasts (PIL1981). Said once on a Handled line naming the settled card.
        if (worker is { State: not SessionState.Ended, Gone: false } && SettledWaitOf(leg, worker, now) is { } settled)
        {
            if (_settledIdleNoted.Add(settled.Id))
            {
                state.RaiseCard(CardBin.Handled, SettledWaitHeld, Subject(leg), $"{leg.Flight}'s worker still waits as {settled.Id} settled",
                    $"idle because it still waits on the wait an investigator settled on card {settled.Id}; it is not nudged or rung until that wait ends or the hold of {state.DismissalHolds} passes");
            }
            return;
        }
        var nudges = _nudges.GetValueOrDefault(job);
        if (nudges >= MaxNudges)
        {
            // A held stall (an open waiting ring, or a settled stall) is checked first: it is in memory, and the ticking pass's plane head
            // is a git run that would otherwise be paid at every look of a held stall (PIL1988 R1.1).
            if (NoteWaitRungHeld(leg, worker) || HeldStallOf(leg, worker, now))
            {
                return;
            }
            // Idle past its nudges where it would ring: with commits made and steps unticked, its ticker is started instead.
            if (!tickingTried && await TickingPassAsync(leg, now, cancellationToken))
            {
                return;
            }
            // A worker that answered its nudges and went idle again is waiting on something the node cannot see (a job it
            // handed to another node), not deaf: said so. The leg's report is said only when it is this go-around's own, not
            // the go-around's reason (TIA1241's domain-instruments, SE1 2026-10-25: rung as nudged to no avail while it
            // answered each nudge, under the last worker's stall).
            // Each nudge counted as answered when a turn ended after it and before the next: the last one by the response now.
            // (An open worker-waiting ring of this very worker, or a stall an investigator settled or a person dismissed for its last turn,
            // held above: no plane read, no ring.)
            await NotePlaneAsync(leg, cancellationToken, Idle);
            var answered = _answered.GetValueOrDefault(job) + (_nudgedAt.TryGetValue(job, out var nudgedAt) && worker.LastResponseAt > nudgedAt ? 1 : 0);
            var report = leg.Report is { Length: > 0 } r && !r.StartsWith("go-around:", StringComparison.Ordinal) && !r.StartsWith(LegCommander.HeldForUnblockerLead, StringComparison.Ordinal) ? $"; leg's report: {r.Split('\n')[0]}" : "";
            Ring(leg, Idle, $"{leg.Flight} is stuck: its worker stopped working",
                answered > 0
                    ? $"no turn for {Ago(now, since)}, {PlaneState(leg)}; {LastEnd(worker)}{RoomLead(worker)}nudged {nudges} {(nudges == 1 ? "time" : "times")} and it answered {(answered >= nudges ? "each" : $"{answered} of them")}, then went idle again: its transcript says what it waits on{report}"
                    : $"no turn for {Ago(now, since)}, {PlaneState(leg)}; {LastEnd(worker)}{RoomLead(worker)}nudged {nudges} {(nudges == 1 ? "time" : "times")} with no answer, and the node nudges no more{report}",
                worker, cause: StallCause(worker));
            return;
        }

        _nudges[job] = nudges + 1;
        // The nudge before this one was answered if a turn ended since it.
        if (_nudgedAt.TryGetValue(job, out var before) && worker.LastResponseAt > before)
        {
            _answered[job] = _answered.GetValueOrDefault(job) + 1;
        }
        _nudgedAt[job] = now;
        await NotePlaneAsync(leg, cancellationToken);
        var result = await SayAsync(worker, Nudge(leg), cancellationToken);
        if (result.Ok)
        {
            state.RaiseCard(CardBin.Handled, "worker-nudged", Subject(leg), $"{leg.Flight}'s worker went idle and was nudged", $"nudge {nudges + 1} of {MaxNudges}; the leg is unfinished ({PlaneState(leg)})");
        }
        else if (!NoteWaitRungHeld(leg, worker) && !HeldStallOf(leg, worker, now))
        {
            Ring(leg, Idle, $"{leg.Flight} is stuck: its worker stopped and cannot be nudged", $"no turn for {Ago(now, since)}, {PlaneState(leg)}; {LastEnd(worker)}{RoomLead(worker)}the node tried to nudge it: {result.Error ?? "no reason given"}", worker, cause: StallCause(worker));
        }
    }

    /// <summary>Why the worker's last turn ended, for a stuck card, so a limit and a hang read differently; says it is unknown when no source does.</summary>
    internal static string LastEnd(SessionRow worker) =>
        worker.LastTurnEnd is { Length: > 0 } end ? $"its last turn ended on {end}; " : "why its last turn ended is unknown; ";

    // By worker job: when the ticking pass was asked for, once, so a worker's ticker is started a single time even when its start
    // is refused or fails (the start's own card says so); and by ticker job: when the watch first saw it, and which stalls rang.
    private readonly Dictionary<string, DateTimeOffset> _tickerTried = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _tickerSeen = new(StringComparer.Ordinal);
    private readonly HashSet<string> _tickerRung = new(StringComparer.Ordinal);

    /// <summary>
    /// The ticking pass (PIL804): a worker that ended, or sat idle past its nudges, with steps unticked and commits made since the leg's
    /// <see cref="LegRow.StartHead"/> is not nudged or rung for; its ticker is started, once, and the leg is left to it. True when the
    /// leg is the pass's (started now, or being started); false when it is not (no commits, no recorded start, nothing unticked, the
    /// plane unreadable, or a start given up), and the ordinary ladder goes on. The plane's HEAD is read through <see cref="PlaneHead"/>,
    /// off any lock.
    /// </summary>
    private async Task<bool> TickingPassAsync(LegRow leg, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (leg.TickerJob is not null || leg.WorkerJob is not { } workerJob || leg.StartHead is not { Length: > 0 } startHead || leg.Checklist.All(i => i.Done))
        {
            return false;
        }
        // Asked for already: given the show-up grace to appear on the leg, then the ordinary ladder takes it back.
        if (_tickerTried.TryGetValue(workerJob, out var tried))
        {
            // A ticker start that fails is rung once, and by the ladder only: the watch's start has no command waiting on it, so
            // Launching raises no start-failed card of its own, and once the grace passes the ladder's worker-idle ring is the only one.
            return Quiet(now, tried) < ShowUpGrace;
        }
        string? head;
        try
        {
            head = await PlaneHead(leg.Flight, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            head = null;
        }
        if (head is not { Length: > 0 } || string.Equals(head, startHead, StringComparison.Ordinal))
        {
            return false;
        }
        _tickerTried[workerJob] = now;
        try
        {
            await StartTicker(leg.Flight, leg.Name, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await Error.WriteLineAsync($"leg watch: the ticking pass of {Name(leg)} was not started: {ex.Message}");
        }
        return true;
    }

    /// <summary>
    /// A leg in its ticking pass is left alone while its ticker works. A ticker that stops without finishing the leg (it never showed up
    /// or took no turn, ended, failed, or sat idle past <see cref="IdleGrace"/> with the leg still flying) rings worker-idle once, saying
    /// so; it is not started again. A ticker whose finish's check is rerunning is waiting, as a worker is, whatever its session is doing:
    /// it ran <c>leg finish done</c>, was told the check is rerunning and ended its turn as told, and the rerun finishes the leg (PIL852).
    /// A ticker that stopped with every step ticked and the leg still flying is finished by the node, as <see cref="NodeTakesOverAsync"/>
    /// finishes for a worker; only a refused finish rings. A ticker that stopped with steps unticked sends the leg round once, the go-around
    /// reason naming those steps, and rings only when that go-around is refused or the leg already went round this way.
    /// </summary>
    private async Task LookAtTickerAsync(LegRow leg, SessionRow[] sessions, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (leg.TickerJob is not { } job)
        {
            return;
        }
        if (!_tickerSeen.TryGetValue(job, out var seen))
        {
            _tickerSeen[job] = seen = now;
        }
        var row = sessions.FirstOrDefault(s => s.Id == job);
        var since = row is null ? seen : row.LastResponseAt ?? row.StartedAt;
        if (_wokenAt.TryGetValue(job, out var woken) && woken > since)
        {
            since = woken;
        }
        // A finish whose check is rerunning is the leg's next move, whatever the ticker's session shows: the rerun's end finishes the leg
        // (or tells the ticker why not). Looked at before the session's state, as an ended ticker is not stopped but done with its turn.
        if (leg.Recheck is { Outcome: null })
        {
            return;
        }
        // Idle on a job of the leg: its end wakes it.
        // The one shared test (OwnJobsWait): a job of the ticker's own (by row, session id or name) or of its leg, queued or running, also
        // when its turn ended and Claude Code dropped it from its listing, as for a worker, reviewer and validator (PIL1229).
        var ownJobs = row is null ? default : OwnJobsWait(row, leg);
        var waiting = ownJobs.Open || state.Jobs().Any(j => j.State is JobState.Running or JobState.Queued
                && string.Equals(j.Flight, leg.Flight, StringComparison.OrdinalIgnoreCase) && string.Equals(j.Leg, leg.Name, StringComparison.OrdinalIgnoreCase));
        if (ownJobs.Spoken is { } spokenOf && spokenOf > since)
        {
            since = spokenOf;
        }
        // A ticker the node has just told something (how its finish's check rerun ended, in this look or a recent one) is given its turn on
        // it: its session still shows the turn it ended before it was told, so "ended" is not yet a stop, and the node's own finish is not
        // asked for on top of what it was told. Past the idle grace without a turn of its own, it is stopped as any other. The hold is
        // deliberately that simple: an ended ticker is held for up to IdleGrace after ANY tell of it (_wokenAt is written only by the node's
        // tells), not only after a tell of a rerun's outcome, and never longer, so a ticker that really stopped is stopped at most that late.
        var told = _wokenAt.TryGetValue(job, out var toldAt) && Quiet(now, toldAt) < IdleGrace;
        var ticker = $"{Name(leg)}'s ticker";
        string? why = row switch
        {
            null when Quiet(now, seen) > ShowUpGrace => "its session never showed up",
            null => null,
            { State: SessionState.Failed } => "its session failed",
            { State: SessionState.Ended } or { Gone: true } => told || waiting ? null : "its session ended",
            _ when NoTurnYet(row) => Quiet(now, row.StartedAt) > FirstTurnGrace ? "it never took a turn" : null,
            { State: SessionState.Working or SessionState.Waiting } => null,
            _ when waiting => null,
            _ => Quiet(now, since) >= IdleGrace ? $"it went idle {Ago(now, since)} ago" : null,
        };
        if (why is null || !_tickerRung.Add(job))
        {
            return;
        }
        // The session is stopped, as a ticker that took no turn or went idle would linger holding the plane's folder open.
        if (row is { Gone: false } && row.State is not (SessionState.Ended or SessionState.Failed))
        {
            await StopSession(job, CancellationToken.None);
        }
        var subject = Subject(leg);
        // Every step ticked and the leg still flying: the ticker's work is done and only its finish is left, so the node runs it, once per
        // ticker, by the same finish the ticker would have run (steps, check and push all asked). A refusal rings as a stopped worker does.
        if (leg.Checklist.Length > 0 && leg.Checklist.All(i => i.Done))
        {
            // Detached from this loop, as a restarted finish is (LookAtLegRechecksAsync): the finish reruns the check, whose Later can take
            // minutes, and awaiting it here would hold every other leg's look behind it. The ticker's one-time rung mark already keeps it to
            // one finish per ticker.
            _ = Task.Run(() => FinishForTickerAsync(leg, subject, ticker, why, cancellationToken), CancellationToken.None);
            return;
        }
        // Steps still unticked: the ticker found the commits did not cover them (or died before saying), so the leg goes round once, the
        // reason naming each step so the fresh worker sees what remains and no ring is raised. Once per leg (keyed by leg, so a later
        // worker's own ticker does not get a second round from it); a refused go-around, or a second stop, rings as before.
        string? refused = null;
        var unticked = leg.Checklist.Select((item, index) => (item, number: index + 1)).Where(s => !s.item.Done).ToList();
        if (unticked.Count > 0 && !WentRoundForTicker(leg))
        {
            var named = string.Join("; ", unticked.Select(s => $"step {s.number}: {s.item.Text}"));
            var reason = $"{TickerRoundLead} ({why}); unticked: {named}";
            var sent = await run(new CommandRequest { Verb = Verbs.GoAround, Target = subject, Args = [reason], Who = Who }, cancellationToken).ToEndAsync(cancellationToken);
            if (sent.Ok)
            {
                state.RaiseCard(CardBin.Handled, TickerSentRound, subject, $"{leg.Flight} flies again: its worker ended with steps still open",
                    $"the ticking pass stopped with {Steps(leg)} ({why}); the leg went round once, telling the fresh worker which steps remain: {named}");
                return;
            }
            refused = sent.Error ?? "refused";
        }
        var goAroundRefusal = refused is null ? "" : $"; the node's go-around was refused: {refused}";
        // Needs someone: the worker's commits were not ticked and finished by the ticking pass, which is run once, and what covers the steps is the controller's to say.
        state.RaiseCard(CardBin.Ring, Idle, subject, $"{leg.Flight} is stuck: its worker ended with the leg unfinished",
            $"{ticker} stopped without finishing it: {why}. The worker ended with commits made and {Steps(leg)}, so the node started its ticking pass instead of sending the leg round, and starts no second ticker{goAroundRefusal}",
            [new CardChoice { Label = Verbs.RestartWorker, Verb = Verbs.GoAround, Target = subject, Args = [$"the last worker ended with steps unticked and its ticker stopped without finishing: {why}"] }],
            summary: $"The worker of {Name(leg)} ended with the leg unfinished and the node's own attempt to finish it failed. Start another worker to carry the leg on.",
            // The reason in the detail carries an age that changes each look; a go-around or a redo of the leg is a new cause (#853).
            cause: $"ticker-stopped:{leg.GoArounds}:{leg.ReviewGoArounds}");
    }

    /// <summary>The card kind of a leg the node sent round because its ticking pass stopped with steps unticked.</summary>
    public const string TickerSentRound = "ticker-sent-round";

    /// <summary>How the go-around reason of a leg sent round for a stopped ticker begins; it is also how that go-around is told from others.</summary>
    private const string TickerRoundLead = "the last worker's commits did not cover every step, and its ticking pass stopped without finishing";

    /// <summary>
    /// Whether the leg was sent round once already for a stopped ticker; a second stop on the same leg rings. Read from the leg's own go-around
    /// reasons, which are persisted, so a node restart does not forget it and send the leg round a second time.
    /// </summary>
    private static bool WentRoundForTicker(LegRow leg) =>
        leg.GoAroundReasons.Any(r => r.Why.StartsWith(TickerRoundLead, StringComparison.Ordinal));

    /// <summary>
    /// The node's finish of a leg whose ticker stopped with every step ticked, awaited with its <c>Later</c> off the watch loop. A refusal
    /// rings as a stopped worker does; a node that is stopping leaves the leg as it is, and anything else thrown is written, not lost.
    /// </summary>
    private async Task FinishForTickerAsync(LegRow leg, string subject, string ticker, string why, CancellationToken cancellationToken)
    {
        try
        {
            var done = await run(new CommandRequest { Verb = Verbs.FinishLeg, Target = subject, Args = ["done", "finished by the node: its ticker stopped with every step ticked"], Who = Who }, cancellationToken).ToEndAsync(cancellationToken);
            if (!done.Ok)
            {
                var refusal = done.Error ?? "refused";
                Ring(leg, Idle, $"{leg.Flight} is stuck: the node could not finish its leg",
                    $"{ticker} stopped ({why}); the node ran `leg finish done` for it, since {Steps(leg)}, and it was refused: {refusal}");
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            await Error.WriteLineAsync($"leg watch: the node's finish of {Name(leg)} for its ticker failed: {ex.Message}");
        }
    }

    /// <summary>Tells the owners given their ended, untold jobs (JobRunner.TellUntoldOf); whether any was told. The node sets it.</summary>
    public Func<IReadOnlyCollection<string>, CancellationToken, Task<bool>>? TellEndedJobs { get; set; }

    private async Task<bool> TellEndedJobAsync(LegRow leg, SessionRow worker, CancellationToken cancellationToken)
    {
        if (TellEndedJobs is null)
        {
            return false;
        }
        var mine = new HashSet<string>(StringComparer.Ordinal) { worker.Id };
        foreach (var earlier in worker.EarlierSessionIds ?? [])
        {
            mine.Add(earlier);
        }
        var owners = state.Jobs()
            .Where(j => j is { EndedAt: not null, Told: false } && j.Kind != JobKind.Check
                && j.Owner is { } owner && (mine.Contains(owner) || string.Equals(j.OwnerName, worker.Name, StringComparison.OrdinalIgnoreCase)
                    || (string.Equals(j.Flight, leg.Flight, StringComparison.OrdinalIgnoreCase) && string.Equals(j.Leg, leg.Name, StringComparison.OrdinalIgnoreCase))))
            .Select(j => j.Owner).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
        if (owners.Count == 0)
        {
            return false;
        }
        bool told;
        try
        {
            told = await TellEndedJobs(owners, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
        if (told)
        {
            state.RaiseCard(CardBin.Handled, "worker-told-job", Subject(leg), $"{leg.Flight}'s worker was told its job had ended", "it was idle because a job of its own had ended without it being told; the node told it");
        }
        return told;
    }

    /// <summary>What a worker waits on that is its own work and not a person (PIL800), or <see cref="None"/>.</summary>
    internal enum OwnWait
    {
        None,
        /// <summary>A wait the leg recorded (<c>pilot leg wait</c>): a file or a time that wakes the worker.</summary>
        Recorded,
        /// <summary>The leg's check rerun, or its outcome not yet told to the worker (<see cref="LegRecheck"/>).</summary>
        Recheck,
        /// <summary>A finish GitHub's pause refused, which the node runs itself once the pause is over (<see cref="LegRow.HeldFinish"/>).</summary>
        HeldFinish,
        /// <summary>A check job of the leg, queued or running: it has the flight and leg but no owner, and its end wakes the worker.</summary>
        CheckJob,
        /// <summary>A job of the worker's own or of its leg (<see cref="IdleCause.OwnJob"/>), queued or running.</summary>
        OwnJob,
    }

    /// <summary>
    /// The leg-level part of <see cref="WaitsOnOwnWork"/>, read for an idle worker before its grace and for a waiting one at once: a recorded
    /// wait, a check rerun not yet told, or a check job of the leg queued or running.
    /// </summary>
    private OwnWait LegWait(LegRow leg) =>
        leg.Wait is not null ? OwnWait.Recorded
        : leg.HeldFinish is not null ? OwnWait.HeldFinish
        : leg.Recheck is not null ? OwnWait.Recheck
        : state.Jobs().Any(j => j.Kind == JobKind.Check && j.State is JobState.Running or JobState.Queued
            && string.Equals(j.Flight, leg.Flight, StringComparison.OrdinalIgnoreCase) && string.Equals(j.Leg, leg.Name, StringComparison.OrdinalIgnoreCase)) ? OwnWait.CheckJob
        : OwnWait.None;

    /// <summary>
    /// The one test of whether a worker waits on its own work: the leg's wait, recheck or check job (<see cref="LegWait"/>), else a job of its
    /// own or of its leg queued or running (<see cref="ClassifyIdle"/>'s <see cref="IdleCause.OwnJob"/>). An idle worker and a waiting one
    /// are both left alone then, as the work's end wakes them.
    /// </summary>
    internal OwnWait WaitsOnOwnWork(LegRow leg, SessionRow worker)
    {
        var wait = LegWait(leg);
        if (wait != OwnWait.None)
        {
            return wait;
        }
        return ClassifyIdle(leg, worker) == IdleCause.OwnJob ? OwnWait.OwnJob : OwnWait.None;
    }

    /// <summary>
    /// A worker that asks a person something: a question (a question mark), a tool call that needs approval, or a session blocked on an
    /// approval Claude Code cannot ask for in the background (<see cref="SessionStates.BlockedWaitingFor"/>, no question mark and no
    /// pending call). Its jobs do not answer it, so it rings whatever they are doing.
    /// </summary>
    private static bool AsksThePerson(SessionRow worker) =>
        worker.WaitingFor?.Contains('?') == true || worker.Asking is not null || worker.WaitingFor == SessionStates.BlockedWaitingFor;

    /// <summary>
    /// Whether a Waiting worker sits at a permission prompt, not at a question or a report of its own: it names a call it asks leave
    /// for, or what it waits on is a permission.
    /// </summary>
    private static bool IsPermissionPrompt(SessionRow worker) =>
        worker.Reported != ReportBook.Blocked
        && worker.WaitingFor?.Contains('?') != true
        && worker.WaitingFor != SessionStates.BlockedWaitingFor
        && (worker.Asking is not null || worker.WaitingFor?.Contains("permission", StringComparison.OrdinalIgnoreCase) == true);

    /// <summary>The words for what a worker waits on, used in the outcome of the card closed for it.</summary>
    private static string DescribeOwnWait(OwnWait wait) => wait switch
    {
        OwnWait.Recorded => "a wait it recorded",
        OwnWait.Recheck => "its leg's check rerun",
        OwnWait.HeldFinish => "its finish, which the node runs once GitHub's pause is over",
        OwnWait.CheckJob => "its leg's check job",
        _ => "a job of its own or of its leg",
    };

    /// <summary>
    /// A waiting worker that waits on its own work: an open Waiting card of the leg closes saying so, and a job of its own raises the
    /// same once-only Handled line as for an idle worker.
    /// </summary>
    private void NoteWaitingOnOwnWork(LegRow leg, OwnWait wait)
    {
        var what = DescribeOwnWait(wait);
        state.CloseCardsAbout(Subject(leg), $"it waits on its own work, not on you ({what})", Waiting);
        if (wait == OwnWait.OwnJob && leg.WorkerJob is { } ownJob && _ownJobNoted.Add(ownJob))
        {
            // The same plain line as the idle look's (#797): what happened in the title, the why in the detail.
            state.RaiseCard(CardBin.Handled, "worker-waiting-job", Subject(leg), $"{leg.Flight}'s worker is waiting for its job to end", "waiting on a job of its own or of its leg; the job wakes it");
        }
    }

    /// <summary>Why an idle worker is idle (pilot #578): its context is full, it waits on a job of its own, or it is idle with room.</summary>
    internal enum IdleCause { Full, OwnJob, Room }

    /// <summary>
    /// The one place an idle worker's cause is read. A job of its own is one it owns (by row or name, since Claude Code may continue a
    /// session as a copy) or one of its flight and leg; a live job of its own wins over a full context, as the job wakes the worker.
    /// </summary>
    internal IdleCause ClassifyIdle(LegRow leg, SessionRow worker)
    {
        if (OwnJobWait.Of(state, worker, leg, failedCounts: true).Open || HasBackgroundTask(worker))
        {
            return IdleCause.OwnJob;
        }
        return worker.ContextWindow > 0 && worker.ContextTokens > FullShare * worker.ContextWindow ? IdleCause.Full : IdleCause.Room;
    }

    /// <summary>Whether the worker (by its row's session id or an earlier one, and not ended or gone: a task dies with its session's process) has a Claude Code background task running within its bound (#1834): its end wakes the worker, as a job's does.</summary>
    private bool HasBackgroundTask(SessionRow worker) =>
        Background is not null
        && worker.State != SessionState.Ended && !worker.Gone
        && new[] { worker.SessionId, worker.Id }.Concat(worker.EarlierSessionIds ?? []).OfType<string>().Where(id => id.Length > 0).Distinct(StringComparer.Ordinal)
            .Any(id => Background.Running(id).Count > 0);

    private OwnJobWait OwnJobsWait(SessionRow row, LegRow? leg = null) => OwnJobWait.Of(state, row, leg);

    /// <summary>The detail's lead for a worker idle with room in its context: the cause, in plain words.</summary>
    private static string RoomLead(SessionRow worker) => worker.ContextWindow > 0
        ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"idle with room in its context ({100.0 * worker.ContextTokens / worker.ContextWindow:0}% of its window used) and no job of its own running; ")
        : "idle (its context size is unknown) and no job of its own running; ";

    private readonly HashSet<string> _compactRefused = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _compactedWhen = new(StringComparer.Ordinal);

    /// <summary>How long an accepted compaction may stay unanswered before it counts as spent (Claude Code may answer /compact with an error and no turn).</summary>
    public static readonly TimeSpan CompactWait = TimeSpan.FromMinutes(10);

    private readonly HashSet<string> _ownJobNoted = new(StringComparer.Ordinal);

    /// <summary>What a full worker's summary keeps: the leg, and a way of reading that does not fill the window again.</summary>
    public const string FullFocus = "Keep your leg: its goal, the steps done and left, and what you were doing when this was cut. "
        + "From here read job summaries (`pilot jobs`, the end of a log), not whole logs.";

    private async Task FullAsync(LegRow leg, SessionRow worker, DateTimeOffset since, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (leg.WorkerJob is not { } job)
        {
            return;
        }
        var subject = Subject(leg);
        var share = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{100.0 * worker.ContextTokens / worker.ContextWindow:0}%");
        // A go-around already sent for this worker is still starting: do not send another.
        if (_replacedFull.TryGetValue(subject, out var sent) && sent == job)
        {
            return;
        }
        if (_replacedFull.TryGetValue(subject, out var older) && older != job)
        {
            // The fresh worker filled and stalled too: another one would do the same, so a person decides.
            await NotePlaneAsync(leg, cancellationToken, Idle);
            Ring(leg, Idle, $"{leg.Flight} is stuck: its worker's memory is full again",
                $"context full: the last worker's context was full and the node sent the leg round; this one is at {share} of its window and idle {Ago(now, since)} with {PlaneState(leg)}, so the node nudges and replaces no more",
                worker);
            return;
        }
        var compacted = _compactedFull.TryGetValue(job, out var at);
        var spent = _compactRefused.Contains(job) || (compacted && _compactedWhen.TryGetValue(job, out var when) && Quiet(now, when) >= CompactWait);
        if (compacted && !spent && !(worker.LastResponseAt > (at ?? DateTimeOffset.MinValue)))
        {
            // Compacted and the compaction has not answered yet (and is not spent): nothing to nudge, nothing to replace.
            return;
        }
        if (!compacted)
        {
            var limit = Models.StartLimitFor(state.Flights().FirstOrDefault(f => f.Code == leg.Flight)?.Repo ?? "");
            if (Gate?.Hold($"{Verbs.Compact} {worker.Id}", limit, Models.WeekLimit, "worker-compacted", subject, $"{leg.Flight}'s worker waits to be compacted", model: worker.Model) == true)
            {
                return;
            }
            var result = await run(new CommandRequest { Verb = Verbs.Compact, Target = Verbs.SessionTarget(worker.Id), Args = [FullFocus], Who = Who }, cancellationToken);
            _compactedFull[job] = worker.LastResponseAt;
            _compactedWhen[job] = now;
            if (result.Ok)
            {
                Gate?.Taken($"{Verbs.Compact} {worker.Id}");
                state.RaiseCard(CardBin.Handled, "worker-compacted", subject, $"{leg.Flight}'s worker was compacted: its memory was nearly full",
                    $"it went idle at {share} of its context window; compacted, not nudged");
                return;
            }
            // A compaction refused is a compaction spent: the next look sends the leg round instead of trying again.
            _compactRefused.Add(job);
            state.RaiseCard(CardBin.Handled, "worker-compacted", subject, $"{leg.Flight}'s worker could not be compacted",
                $"it went idle at {share} of its context window; compaction refused: {result.Error}");
            return;
        }
        // Idle and still near full after its compaction: a fresh worker, the go-around's own reason naming the share.
        var reason = $"the last worker's context was full ({share} of its window) after a compaction";
        // LegCommander.GoAroundAsync takes a go-around on a flying leg from any caller, this watch's Who included.
        var around = await run(new CommandRequest { Verb = Verbs.GoAround, Target = subject, Args = [reason], Who = Who }, cancellationToken);
        if (around.Ok)
        {
            _replacedFull[subject] = job;
            state.RaiseCard(CardBin.Handled, "worker-replaced", subject, $"{leg.Flight}'s worker was replaced: its memory stayed full",
                $"it was still at {share} of its context window after a compaction; sent round with a fresh worker");
        }
        else
        {
            Ring(leg, Idle, $"{leg.Flight} is stuck: its worker's memory is full",
                $"context full at {share}: the node compacted it, and it is still full; the go-around was refused: {around.Error ?? "no reason given"}", worker);
        }
    }

    /// <summary>
    /// A reviewer working is left alone; one that never showed up, failed, ended, or sat idle past the grace without its
    /// verdict is told to give it, then given a fresh review, and only then rings, with a fresh review as the way on.
    /// </summary>
    private async Task LookAtReviewsAsync(SessionRow[] sessions, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var reviewing = new HashSet<string>(StringComparer.Ordinal);
        foreach (var flight in state.Flights().Where(f => f.State != FlightState.Landed && f.OnHold is null))
        {
            if (flight.Review is not { State: ReviewState.Reviewing, ReviewerJob: { } reviewerJob } flightReview)
            {
                continue;
            }
            var subject = Verbs.FlightTarget(flight.Code);
            reviewing.Add(subject);
            await LookAtReviewerAsync(sessions, now, reviewerJob, flightReview.StartedAt, subject, flight.Code, Verbs.StartReview, cancellationToken);
        }
        // Any PR's reviewer (#113) is watched as a flight's is.
        foreach (var review in state.PrReviews().Where(r => r.State == PrReviewState.Reviewing))
        {
            if (review.ReviewerJob is not { } prReviewerJob)
            {
                continue;
            }
            var subject = Verbs.PrTarget(review.Repo, review.Number);
            reviewing.Add(subject);
            await LookAtReviewerAsync(sessions, now, prReviewerJob, review.StartedAt, subject, $"{review.Repo}#{review.Number}", Verbs.ReviewPr, cancellationToken);
        }
        // A subject no longer Reviewing (a verdict landed) starts its next round's ladder from the telling again.
        foreach (var subject in _reviewStalls.Keys.Where(k => !reviewing.Contains(k)).ToArray())
        {
            _reviewStalls.Remove(subject);
        }
    }

    /// <summary>
    /// A leg's validator (#34) that never shows up, fails, or stops without its GO or NO-GO rings, with the leg's ways on:
    /// started anyway, or taken out. Unwatched, its leg waited for an answer that was not coming (the review of #160).
    /// </summary>
    private async Task LookAtValidatorsAsync(SessionRow[] sessions, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var validating = LegsInPlay().Where(l => l is { State: LegState.Planned, Validation: LegValidation.Pending, ValidatorJob: not null }).ToArray();
        // A stalled card still open once its leg no longer waits for its validator (flying, done, removed, its validation answered) offers
        // to start or remove a leg that has moved on: closed as the node's own (pilot #1469, PIL1437's c33883 open over a flying leg). A
        // leg still Planned/Pending keeps its card while a validator is being started again with no job yet.
        var waitingOnValidation = LegsInPlay().Where(l => l is { State: LegState.Planned, Validation: LegValidation.Pending }).Select(Subject).ToHashSet(StringComparer.Ordinal);
        foreach (var moved in state.Cards(openOnly: true).Where(c => c.Kind == ValidationStalled && !waitingOnValidation.Contains(c.Subject)).Select(c => c.Subject).Distinct().ToArray())
        {
            state.CloseCardsAbout(moved, ValidationMovedOn, ValidationStalled);
        }
        // A told state belongs to a subject and validator job: dropped once the leg leaves Planned/Pending or gets a new validator.
        foreach (var subject in _validatorTold.Keys.ToArray())
        {
            if (!validating.Any(l => Subject(l) == subject && l.ValidatorJob == _validatorTold[subject].Job))
            {
                _validatorTold.Remove(subject);
            }
        }
        foreach (var leg in validating)
        {
            if (OnHold(leg.Flight))
            {
                continue;
            }
            if (leg.ValidatorJob is not { } validatorJob)
            {
                continue;
            }
            var subject = Subject(leg);
            var startedAt = state.Cards().Where(c => c.Kind == LegCommander.ValidatingKind && c.Subject == subject).Select(c => c.At).DefaultIfEmpty(now).Max();
            var row = sessions.FirstOrDefault(s => s.Id == leg.ValidatorJob);
            var (done, twice) = await FirstTurnLadderAsync(subject + "/validator", validatorJob, row, startedAt, "validator", ValidationStalled, subject, Name(leg), now,
                token => RestartValidator(leg.Flight, leg.Name, token), cancellationToken);
            if (done && twice is null)
            {
                continue;
            }
            // Waiting on a job of its own, even after its turn ended, is not stalled: the job's end resumes it (#893).
            var wait = row is null ? default : OwnJobsWait(row);
            if (twice is null && wait.Open)
            {
                state.CloseCardsAbout(subject, "waiting on its own job", ValidationStalled);
                continue;
            }
            var idleSince = row is null ? startedAt : new[] { row.LastResponseAt ?? row.StartedAt, wait.Spoken ?? DateTimeOffset.MinValue }.Max();
            // Only the idle arm (a validator that took its turns and stopped without an answer) gets the tell; it is decided here, not read back from the text.
            var idleWithoutAnswer = false;
            string? why = twice is not null ? $"its validator never took a turn after two starts: {twice}" : row switch
            {
                null when Quiet(now, startedAt) > ShowUpGrace => $"started {Ago(now, startedAt)} ago and never showed up",
                null => null,
                { State: SessionState.Working or SessionState.Waiting } => null,
                { State: SessionState.Failed } => "it failed",
                _ when Quiet(now, idleSince) >= IdleGrace => IdleArm($"it stopped {Ago(now, idleSince)} ago without its GO or NO-GO", out idleWithoutAnswer),
                _ => null,
            };
            if (idleWithoutAnswer && row is not null)
            {
                // The tell: a GO sent while the node restarted may have been refused, so the validator is asked once before anyone rings.
                if (!_validatorTold.TryGetValue(subject, out var told) || told.Job != leg.ValidatorJob)
                {
                    var said = await SayAsync(row.Id, "The node has no GO or NO-GO recorded from you (a command you sent may have been refused while the node restarted). File one now: pilot leg validate go \"<why>\" or pilot leg validate no-go \"<why>\".", cancellationToken);
                    if (said.Ok)
                    {
                        _validatorTold[subject] = (validatorJob, now);
                        state.RaiseCard(CardBin.Handled, ValidationStalled, subject, $"{Name(leg)}'s validator was told to file its GO or NO-GO", why);
                        continue;
                    }
                }
                else if (Quiet(now, told.At) < IdleGrace)
                {
                    continue;
                }
            }
            // An answered card (Start without validation, a dismissal) is not raised again for this validation round: the leg stays
            // Planned/Pending until its validator is stopped and the worker starts, and a tick in that window found no open card (PIL1437).
            var answered = why is not null && state.Cards().Any(c => c is { Kind: ValidationStalled, State: CardState.Closed } && c.Subject == subject && c.At >= startedAt
                && !string.IsNullOrEmpty(c.ClosedBy) && c.ClosedBy != "node");
            if (why is not null && !answered)
            {
                // Needs someone: whether to fly a leg nobody checked against the tree is the controller's.
                state.RaiseCard(CardBin.Ring, ValidationStalled, subject, $"{leg.Flight} cannot start: its validator stopped without an answer", $"{why}; the leg waits for a GO or NO-GO that is not coming, so it cannot start by itself",
                [
                    new CardChoice { Label = "Start without validation", Verb = Verbs.StartLeg, Target = subject, Args = ["anyway"] },
                    new CardChoice { Label = "Remove the leg", Verb = Verbs.RemoveLeg, Target = subject, Args = ["its validation stalled"] },
                ],
                summary: $"The check of {leg.Flight}/{leg.Name} against the tree never answered, so the leg cannot start. Fly it unchecked, or take the leg off the flight.");
                // A person brings this leg now, so a review's fix waiting on it keeps the repo's turn no longer (#2134).
                LegCommander.EndFixDue(state, leg.Flight);
            }
        }
    }

    /// <summary>
    /// Every session waiting on its person that no leg already rings for (a flying leg's worker has its own, see
    /// <see cref="Waiting"/>) is a card from this node: For you, or a ring once a background one (nobody's terminal, so
    /// nobody sees the prompt) has waited over <see cref="RingAfter"/>, once it has waited <see cref="CardAfter"/>. The card
    /// closes when the session stops waiting or its process is gone. A card dismissed is not raised again for the same wait,
    /// nor rung for: the person has seen it. The wait's start tells one wait from the next.
    /// </summary>
    private void LookAtWaiting(SessionRow[] sessions, DateTimeOffset now)
    {
        var workers = state.Legs().Where(l => l.State == LegState.Flying && l.WorkerJob is not null).Select(l => l.WorkerJob).ToHashSet(StringComparer.Ordinal);
        var cards = state.Cards();
        var asking = SessionAskCards.Asking(cards);
        var waiting = sessions.Where(s => s is { State: SessionState.Waiting, Gone: false, ApiError: null, Archived: false } && !workers.Contains(s.Id) && !asking.Contains(s.Id))
            .ToDictionary(s => Verbs.SessionTarget(s.Id), StringComparer.Ordinal);
        foreach (var card in cards.Where(c => c.State == CardState.Open && c.Kind == CardKinds.SessionWaiting && !waiting.ContainsKey(c.Subject)))
        {
            var row = sessions.FirstOrDefault(s => Verbs.SessionTarget(s.Id) == card.Subject);
            state.CloseCardsAbout(card.Subject, row is null ? "the session is gone" : row.Gone ? "its process is gone" : asking.Contains(row.Id) ? "it is answered on its card" : "it stopped waiting", CardKinds.SessionWaiting);
        }
        foreach (var (subject, session) in waiting)
        {
            var since = session.WaitingSince ?? session.LastResponseAt ?? session.StartedAt;
            if (Quiet(now, since) < CardAfter)
            {
                continue;
            }
            var carded = cards.Where(c => c.Kind == CardKinds.SessionWaiting && c.Subject == subject && c.At >= since).ToArray();
            var rings = session.Kind == SessionKind.Background && session.WaitingSince is { } at && Quiet(now, at) > RingAfter;
            // Rung already, dismissed by its person (the node closes only its own For-you card on the way to a ring), held open for an
            // investigator or settled by one (PIL1927): the look neither closes that card nor raises another for the same wait.
            if (carded.Any(c => c.Bin == CardBin.Ring || c is { State: CardState.Closed, ClosedBy: not "node" } || NodeState.IsInvestigatorsSettling(c)
                    || c is { State: CardState.Open, Bin: CardBin.Handled } && Investigator.IsHeld(c.Detail)) || (carded.Length > 0 && !rings))
            {
                continue;
            }
            var cause = SessionWaitCause(session, since);
            if (rings)
            {
                state.CloseCardsAbout(subject, "it has waited over " + Waited.Say(RingAfter) + ", so it rings", CardKinds.SessionWaiting);
            }
            var age = session.WaitingSince is { } started ? $" · since {Waited.Say(now - started)}" : "";
            // A session the node started has no link into it (#2243): it is answered on this card, in words when it asked in words.
            var nodeStarted = session.NodeStarted == true;
            var link = nodeStarted ? null : session.RemoteControlUrl;
            var answer = nodeStarted && SessionMessenger.AsksInWords(session) ? new[] { AnswerChoice(session) } : [];
            var summary = !nodeStarted ? null
                : answer.Length > 0 ? "A session the node started asks you a question. Your answer on this card reaches it as its next turn, and the card closes once it works."
                : "A session the node started waits at a prompt the node holds no answer to. It ends by itself at Claude Code's limit, or end the session.";
            // The same words as a leg's worker gets: the call it asks leave for, unless it asks a real question.
            var wants = session.WaitingFor?.Contains('?') == true ? null : PermissionAsks.FromAsking(session.Asking);
            if (wants is not null)
            {
                state.RaiseCard(rings ? CardBin.Ring : CardBin.ForYou, CardKinds.SessionWaiting, subject, $"{session.Name} wants to {wants}{age}",
                    nodeStarted ? null : "answering in its own session lets it go on with the call", answer, link: link, summary: summary, cause: cause);
                continue;
            }
            var what = session.WaitingFor is { Length: > 0 } w ? w : "a question or a permission";
            state.RaiseCard(rings ? CardBin.Ring : CardBin.ForYou, CardKinds.SessionWaiting, subject, $"{session.Name} {(answer.Length > 0 ? "asks you:" : "waits on")} {what}{age}", answer.Length > 0 ? session.WaitingFor : session.Asking, answer, link: link, summary: summary, cause: cause);
        }
    }

    // Each review subject's stalls the node has acted on, and when it last did: told once, restarted once, then rung. A review
    // stalled "3 min ago without its verdict" only rang, and nobody pressed Review again (PIL274, SE1, 2026-10-27).
    private readonly Dictionary<string, (int Tries, DateTimeOffset At)> _reviewStalls = new(StringComparer.Ordinal);

    // Each validator the node told once to file its GO or NO-GO, by subject and job. In memory: after a node restart it is told once more, which is right, since a restart is when a GO may have been refused.
    private readonly Dictionary<string, (string Job, DateTimeOffset At)> _validatorTold = new(StringComparer.Ordinal);

    private async Task LookAtReviewerAsync(SessionRow[] sessions, DateTimeOffset now, string job, DateTimeOffset startedAt, string subject, string name, string again, CancellationToken cancellationToken)
    {
        var row = sessions.FirstOrDefault(s => s.Id == job);
        var (done, twice) = await FirstTurnLadderAsync(subject, job, row, startedAt, "reviewer", ReviewStalled, subject, name, now, async token =>
        {
            var restarted = await run(new CommandRequest { Verb = again, Target = subject, Who = Who }, token);
            if (!restarted.Ok)
            {
                throw new InvalidOperationException(restarted.Error);
            }
        }, cancellationToken);
        if (twice is not null)
        {
            state.RaiseCard(CardBin.Ring, ReviewStalled, subject, $"{name}'s reviewer never took a turn after two starts", twice,
                [new CardChoice { Label = "Restart the reviewer", Verb = again, Target = subject }],
                summary: $"The reviewer of {name} never started working, even after two starts. Only a fresh start can get the review going.");
        }
        if (done || twice is not null)
        {
            return;
        }
        // Waiting on a job of its own (pilot #777) is not stalled: the job's end wakes the reviewer.
        // Also one whose turn ended with the job open (Ended, maybe Gone from Claude Code's listing): the job's end resumes it (#893).
        var wait = row is null ? default : OwnJobsWait(row);
        if (wait.Open)
        {
            state.CloseCardsThatWentThrough(subject, "waiting on its own job", ReviewStalled);
            return;
        }
        // The idle clock starts at the latest of its last response, the end of its last job and the telling of its outcome.
        var idleSince = row is null ? startedAt
            : new[] { row.LastResponseAt ?? row.StartedAt, wait.Spoken ?? DateTimeOffset.MinValue }.Max();
        string? why = row switch
        {
            null when Quiet(now, startedAt) > ShowUpGrace => $"started {Ago(now, startedAt)} ago and never showed up",
            null => null,
            { State: SessionState.Working or SessionState.Waiting } => null,
            { State: SessionState.Failed } => "it failed",
            _ when Quiet(now, idleSince) >= IdleGrace => $"it stopped {Ago(now, idleSince)} ago without its verdict",
            _ => null,
        };
        if (row is { State: SessionState.Working })
        {
            state.CloseCardsThatWentThrough(subject, "reviewing again", ReviewStalled);
        }
        if (why is null)
        {
            return;
        }
        var (tries, at) = _reviewStalls.TryGetValue(subject, out var acted) ? acted : (0, DateTimeOffset.MinValue);
        // What was done last is given the grace to work before the next step.
        if (Quiet(now, at) < IdleGrace)
        {
            return;
        }
        if (tries == 0 && row is { State: not SessionState.Failed })
        {
            _reviewStalls[subject] = (1, now);
            var told = await SayAsync(row.Id, "Your review stopped without its verdict. Finish it now: give your verdict with the review command your brief names (pass, changes or comment), with what you checked.", cancellationToken);
            if (told.Ok)
            {
                state.RaiseCard(CardBin.Handled, ReviewStalled, subject, $"{name}'s reviewer was told to give its verdict", why);
                return;
            }
            tries = 1;
        }
        if (tries <= 1)
        {
            _reviewStalls[subject] = (2, now);
            var restarted = await run(new CommandRequest { Verb = again, Target = subject, Who = Who }, cancellationToken);
            if (restarted.Ok)
            {
                state.RaiseCard(CardBin.Handled, ReviewStalled, subject, $"{name}'s review started afresh", $"{why}; told to finish, it did not");
                return;
            }
        }
        // Needs someone: the node told the reviewer and started it afresh once each, and a third try is a choice to make.
        state.RaiseCard(CardBin.Ring, ReviewStalled, subject, $"The review of {name} stopped without a verdict", $"{why}; the node told it to give its verdict and started it afresh, and it did not finish either time",
            [new CardChoice { Label = "Restart the reviewer", Verb = again, Target = subject }],
            summary: $"The review of {name} stopped twice without a verdict. A fresh start is the way on.");
    }

    // Each flight's planner stalls the node has acted on, as _reviewStalls: an idle planner told once, a gone one replaced once, then rung.
    private readonly Dictionary<string, (int Tries, DateTimeOffset At)> _planStalls = new(StringComparer.Ordinal);

    /// <summary>What the node did about a planner-less flight's stall so far (told the idle planner, started a fresh one, was refused), for the Ring's detail.</summary>
    private readonly Dictionary<string, List<string>> _planActs = new(StringComparer.Ordinal);

    // The act said of a fresh planner whose start the gate held, admission queued or a lock kept waiting; dropped once a planner is listed (PIL1190).
    private const string HeldAct = "asked for a fresh planner, and its start is held: ";

    // The planner situation (job) a flight's plan-stalled ring was last raised for: the ring is not raised again for the same one.
    private readonly Dictionary<string, string> _planRung = new(StringComparer.Ordinal);

    // Each flight's planners that never took a first turn: one is started once more, the second rings.
    private readonly Dictionary<string, int> _noFirstTurn = new(StringComparer.Ordinal);

    // The first-turn ladder of every other session the node starts, by subject: the starts that showed nothing so far, the job
    // last acted on, and when. The subjects looked at in this look are kept; the rest are forgotten.
    private readonly Dictionary<string, (int Seen, string Job, DateTimeOffset At)> _firstTurns = new(StringComparer.Ordinal);
    private readonly HashSet<string> _ladderLooked = new(StringComparer.Ordinal);

    /// <summary>
    /// Whether the start of <paramref name="job"/> under <paramref name="key"/>, which shows no first turn, is one the outage that just ended is
    /// to redo (and only past <see cref="FirstTurnGrace"/> from its start, as any first-turn restart): it was started inside the outage's window, or its restart was held by the outage. Once per job.
    /// </summary>
    private bool RedoNow(string key, string job, DateTimeOffset startedAt, DateTimeOffset now) =>
        _redoWindow is { } window && !_redone.Contains(job) && Quiet(now, startedAt) > FirstTurnGrace
        && ((startedAt >= window.Since && startedAt <= window.Until) || (_outageHeld.TryGetValue(key, out var held) && held == job));

    /// <summary>A live session that has shown no first turn: no context and no response yet. The one rule for planners, workers, validators and reviewers.</summary>
    private static bool NoTurnYet(SessionRow row) =>
        row is { Gone: false, State: SessionState.Working or SessionState.Idle, ContextTokens: 0, LastResponseAt: null };

    /// <summary>
    /// The first-turn ladder for a session the node started: no row, or <see cref="NoTurnYet"/>, past <see cref="FirstTurnGrace"/>
    /// from its start. The first time it is stopped by <paramref name="restart"/> and started afresh (a Handled card says so);
    /// the second time the job is stopped and the text for a ring is returned. Done is true when the caller has nothing more to
    /// look at for it (a restart was made, a fresh start is awaited, or the ring text is the answer); a ring text with Done false
    /// is for a session that never showed in the listing, which the caller rings in its own words.
    /// </summary>
    private async Task<(bool Done, string? Ring)> FirstTurnLadderAsync(string key, string job, SessionRow? row, DateTimeOffset knownStart, string what, string cardKind,
        string subject, string name, DateTimeOffset now, Func<CancellationToken, Task> restart, CancellationToken cancellationToken)
    {
        _ladderLooked.Add(key);
        var has = _firstTurns.TryGetValue(key, out var acted);
        if (row is not null && (row.ContextTokens > 0 || row.LastResponseAt is not null))
        {
            Outage.Turned(key);
            _firstTurns.Remove(key);
            return (false, null);
        }
        if (has && acted.Seen >= 2 && acted.Job != job)
        {
            // A start from outside (a person's redo) after the ladder gave up: its own ladder from the top.
            _firstTurns.Remove(key);
            has = false;
        }
        var since = row is null ? knownStart : NoTurnYet(row) ? row.StartedAt : (DateTimeOffset?)null;
        if (since is { } startedAt && !(has && acted.Seen >= 2) && RedoNow(key, job, startedAt, now))
        {
            // The outage this start fell in has ended and it still shows no first turn: stopped and started afresh once, and its
            // ladder starts from the top, as the start before it never had a fair try. One the ladder gave up on is the person's.
            _redone.Add(job);
            _outageHeld.Remove(key);
            _firstTurns.Remove(key);
            has = false;
            try
            {
                await restart(cancellationToken);
                state.CloseCardsAbout(subject, "started again", cardKind);
                state.RaiseCard(CardBin.Handled, cardKind, subject, $"{name}'s {what} was started again: no session took a turn",
                    $"its {what} (job {job}) was started at {startedAt.ToLocalTime():HH:mm}, while no session took a turn, and still shows no first turn; stopped it and started a fresh {what}, whose first-turn ladder starts from the top");
                return (true, null);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                await Error.WriteLineAsync($"leg watch: redoing the {what} of {name} after an outage failed, its own ladder goes on: {ex.Message}");
            }
        }
        if (has && acted.Seen == 1 && acted.Job == job)
        {
            // Stopped and a fresh one asked for: given the grace to appear, then rung for as one that could not be started.
            if (Quiet(now, acted.At) <= FirstTurnGrace)
            {
                return (true, null);
            }
            Outage.Observe(key, now);
            if (Outage.IsOpen)
            {
                _outageHeld[key] = job;
                return (true, null);
            }
            _firstTurns[key] = (2, job, now);
            return (row is not null, $"the {what} of {name} took no first turn and was stopped, and a fresh one did not appear in {Ago(now, acted.At)}");
        }
        if (since is not { } at || Quiet(now, at) <= FirstTurnGrace)
        {
            return (has && acted.Seen >= 2 && row is not null && NoTurnYet(row), null);
        }
        Outage.Observe(key, now);
        if (Outage.IsOpen)
        {
            // Nothing is taking turns: stopping and restarting this one would change nothing, so it waits with the rest.
            _outageHeld[key] = job;
            return (true, null);
        }
        var took = $"{name}'s {what} (job {job}) took no first turn in {Ago(now, at)}";
        if (!has)
        {
            _firstTurns[key] = (1, job, now);
            try
            {
                await restart(cancellationToken);
                state.CloseCardsAbout(subject, "started again", cardKind);
                state.RaiseCard(CardBin.Handled, cardKind, subject, $"{name}'s {what} (job {job}) took no first turn and was started again", $"{took}; stopped it and started a fresh {what}");
                return (true, null);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _firstTurns[key] = (2, job, now);
                return (true, $"{took}; the fresh {what} could not be started: {ex.Message}");
            }
        }
        // The fresh one showed nothing either: stopped, and the person's to decide.
        if (acted.Seen == 1)
        {
            _firstTurns[key] = (2, job, now);
            await StopSession(job, cancellationToken);
            return (row is not null, $"{took}; its first start showed nothing either");
        }
        return (row is not null, null);
    }

    /// <summary>
    /// A flight in the air with no legs is its planner's: one working or waiting is left alone; one idle past the grace
    /// without its legs is told to hand them in; one ended, failed or never started gets a fresh planner, once; then the
    /// flight rings. Unwatched, PIL221 sat flying with no legs and no planner for days, and nothing woke a watchtower (SE1,
    /// 2026-10-28). A flight with anything else open about it (an overlap to answer, a start held for the usage window)
    /// is left to that card.
    /// </summary>
    private async Task LookAtPlannersAsync(SessionRow[] sessions, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var planned = state.Legs().Select(l => l.Flight).ToHashSet(StringComparer.Ordinal);
        var cards = state.Cards();
        var unplanned = new HashSet<string>(StringComparer.Ordinal);
        foreach (var flight in state.Flights().Where(f => f is { State: FlightState.Flying, FoldedInto: null } && !planned.Contains(f.Code)))
        {
            var subject = Verbs.FlightTarget(flight.Code);
            unplanned.Add(subject);
            // Counted as unplanned, so its stall's ladder and card stand through the hold, and nothing is done about them until the release.
            if (flight.OnHold is not null)
            {
                continue;
            }
            // A call (a fold, a move) owns the planner stop: nothing is done about the flight until the call ends (PIL1558).
            if (CallingAnything(flight.Code))
            {
                continue;
            }
            // #2083: a dismissed ask is the sweep's to answer: no word to its idle planner, no fresh one and no stall ring meanwhile.
            if (LegCommander.DismissedAsk(flight, cards) is not null)
            {
                continue;
            }
            var planner = sessions.Where(s => s.Role == SessionRole.Planner && s.Flight == flight.Code).MaxBy(s => s.StartedAt);
            // #1929: a planner that reported blocked is asking the person; nothing replaces, tells or rings it while the question stands.
            if (LookAtPlannerQuestion(flight, planner, sessions, now))
            {
                await LookAtFixPrAsync(flight, now, cancellationToken);
                await LookAtNothingToPlanCardAsync(flight, now, cancellationToken);
                continue;
            }
            if (planner is { State: SessionState.Working })
            {
                _planRung.Remove(subject);
                state.CloseCardsAbout(subject, "planning again", PlanStalled);
            }
            // A live planner is listed, so a start the node found held has been let go: a later ring no longer says it is held.
            if (planner is { Gone: false, State: SessionState.Working or SessionState.Idle or SessionState.Waiting } && _planActs.TryGetValue(subject, out var heldActs))
            {
                heldActs.RemoveAll(a => a.StartsWith(HeldAct, StringComparison.Ordinal));
            }
            if (planner is { State: SessionState.Working or SessionState.Idle or SessionState.Waiting, Gone: false }
                && (planner.ContextTokens > 0 || planner.LastResponseAt is not null))
            {
                _noFirstTurn.Remove(subject);
                // A planner that took its turn after all no longer counts toward an outage, as a worker, validator or reviewer does (the review of #972).
                Outage.Turned(subject);
            }
            // #1929: a planner listed with another job than the one the held fresh-planner step replaced is that step's planner, started by the sweep.
            if (_heldFresh.TryGetValue(subject, out var replacedJob) && planner is not null && planner.Id != replacedJob)
            {
                _heldFresh.Remove(subject);
                _freshUsed.Add(subject);
            }
            if (cards.Any(c => c.State == CardState.Open && c.Subject == subject && c.Kind != PlanStalled))
            {
                continue;
            }
            // Its planner waits for admission (the Opus cap, the repo mode): waiting, not stalled, and the sweep starts it.
            if (flight.Queued is not null)
            {
                state.CloseCardsAbout(subject, "its planner waits for admission", PlanStalled);
                continue;
            }
            // Its planner start is held by the 5-hour gate: waiting, not stalled; the clock starts when the gate lets it go.
            if (PlannerGateHeld(flight.Code) is { } gateHeld)
            {
                state.CloseCardsAbout(subject, $"{gateHeld.Why} (since {gateHeld.Since.ToLocalTime():HH:mm})", PlanStalled);
                continue;
            }
            // A planner that never took a turn: telling it to finish is pointless, so this comes before the idle ladder.
            var started = StartedPlanner(flight.Code);
            // A start is pending only while no listed planner row carries the started job's id (by identity, not by comparing clocks; PIL1190).
            var pending = started is { } fresh && !sessions.Any(r => r.Role == SessionRole.Planner && r.Flight == flight.Code && r.Id == fresh.Job);
            DateTimeOffset? neverSince = pending && started is { } pendingStart
                ? pendingStart.At
                : planner is not null && NoTurnYet(planner) ? planner.StartedAt : null;
            var plannerJob = planner?.Id ?? started?.Job ?? "unknown";
            if (neverSince is { } begun && _noFirstTurn.GetValueOrDefault(subject) < 2 && RedoNow(subject, plannerJob, begun, now))
            {
                // Started inside an outage that has ended and still no first turn: started afresh once, its ladder from the top.
                _redone.Add(plannerJob);
                _outageHeld.Remove(subject);
                _noFirstTurn.Remove(subject);
                state.CloseCardsAbout(subject, "planning again", PlanStalled);
                try
                {
                    await RestartPlanner(flight.Code, cancellationToken);
                    state.RaiseCard(CardBin.Handled, PlanStalled, subject, $"{flight.Code}'s planner was started again: no session took a turn",
                        $"its planner (job {plannerJob}) was started at {begun.ToLocalTime():HH:mm}, while no session took a turn, and still shows no first turn; stopped it and started a fresh planner, whose first-turn ladder starts from the top");
                    continue;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    await Error.WriteLineAsync($"leg watch: redoing {flight.Code}'s planner after an outage failed, its own ladder goes on: {ex.Message}");
                }
            }
            if (neverSince is { } since && Quiet(now, since) > FirstTurnGrace)
            {
                Outage.Observe(subject, now);
                if (Outage.IsOpen)
                {
                    _outageHeld[subject] = plannerJob;
                    continue;
                }
                var seen = _noFirstTurn.GetValueOrDefault(subject);
                var job = plannerJob;
                var took = $"{flight.Code}'s planner (job {job}) took no first turn in {Ago(now, since)}";
                state.CloseCardsAbout(subject, "planning again", PlanStalled);
                if (seen == 0)
                {
                    _noFirstTurn[subject] = 1;
                    try
                    {
                        await RestartPlanner(flight.Code, cancellationToken);
                        state.RaiseCard(CardBin.Handled, PlanStalled, subject, $"{flight.Code}'s planner (job {job}) took no first turn and was started again", $"{took}; stopped it and started a fresh planner");
                        continue;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        took += $"; the fresh planner could not be started: {ex.Message}";
                    }
                }
                else
                {
                    await StopPlanner(flight.Code, cancellationToken);
                }
                _noFirstTurn[subject] = 2;
                state.RaiseCard(CardBin.Ring, PlanStalled, subject, $"{flight.Code}'s planner never took a turn, twice", took,
                    [new CardChoice { Label = $"Plan {flight.Code} again", Verb = Verbs.PlanFlight, Target = subject }],
                    summary: $"{flight.Code}'s planner never took a first turn after two starts. Plan {flight.Code} again starts a fresh one.");
                continue;
            }
            if (_noFirstTurn.GetValueOrDefault(subject) >= 2 && planner is null or { Gone: true } or { State: SessionState.Failed or SessionState.Ended })
            {
                continue;
            }
            // A planner with a job of its own queued or running waits, not stalls, also after its turn ended: the job's end resumes it (#893).
            if (planner is not null && OwnJobsWait(planner).Open)
            {
                state.CloseCardsAbout(subject, "its planner waits on its own job", PlanStalled);
                continue;
            }
            // The no-planner clock starts when the flight could first plan: not while its plan waited in admission.
            var clock = flight.CreatedAt;
            if (flight.AdmittedAt is { } admitted && admitted > clock)
            {
                clock = admitted;
            }
            // #1616: the ladder judges by the newest planner, not an ended old row. A planner start that is out (not recorded yet) is a planner
            // coming, as a started one not listed yet is (pending covers that): no why, so no plan-flight beside the pickup's start (PIL1484).
            var coming = pending || PlannerStarting(flight.Code);
            string? why = coming ? null : planner switch
            {
                null when Quiet(now, clock) > PlanGrace => $"it has had no legs and no planner for {Ago(now, clock)}",
                null => null,
                { State: SessionState.Working or SessionState.Waiting } => null,
                { State: SessionState.Failed } => "its planner failed before planning any legs",
                { State: SessionState.Ended } => "its planner ended without planning any legs",
                { State: SessionState.Idle, Gone: true } => "its planner was stopped without planning any legs",
                _ when Quiet(now, planner.LastResponseAt ?? planner.StartedAt) >= IdleGrace => $"its planner stopped {Ago(now, planner.LastResponseAt ?? planner.StartedAt)} ago without planning any legs",
                _ => null,
            };
            if (why is null)
            {
                continue;
            }
            // Rung already for this planner situation: an answered ring whose replan is held or queued is not raised again; a new planner start is a new situation.
            if (_planRung.TryGetValue(subject, out var rungFor) && rungFor == plannerJob)
            {
                continue;
            }
            var (tries, at) = _planStalls.TryGetValue(subject, out var acted) ? acted : (0, DateTimeOffset.MinValue);
            if (Quiet(now, at) < IdleGrace)
            {
                continue;
            }
            // An idle row with no process is gone, not idle: a stop from outside frees the planner's place.
            var idle = planner is { State: SessionState.Idle, Gone: false };
            if (tries == 0 && idle && planner is { } idlePlanner)
            {
                _planStalls[subject] = (1, now);
                var told = await SayAsync(idlePlanner.Id, $"You stopped before {flight.Code} has any legs. Finish the plan now: plan each leg and hand them in with the planned command your brief names; if the flight looks like part of another, say so with the overlap command.", cancellationToken);
                if (told.Ok)
                {
                    PlanActed(subject, "told the idle planner to finish");
                    state.RaiseCard(CardBin.Handled, PlanStalled, subject, $"{flight.Code}'s planner was told to hand in its legs", why);
                    continue;
                }
                tries = 1;
            }
            // An idle planner holds the flight's one planner place, so a fresh one would be refused: only a gone one is replaced.
            if (tries <= 1 && !idle && !_freshUsed.Contains(subject))
            {
                _planStalls[subject] = (2, now);
                var restarted = await run(new CommandRequest { Verb = Verbs.PlanFlight, Target = subject, Who = Who }, cancellationToken);
                // A start the gate held, admission queued or a lock kept waiting answers Ok, but no planner started: a wait, not a fresh
                // planner (PIL1190). The gate's hold is in memory, so after a node restart this plan-flight is where it first shows.
                if (restarted.Ok && HeldStart(flight.Code, restarted) is { } waits)
                {
                    // Held by the gate or queued by admission, it is not the ladder's fresh-planner step: the sweeps pass a held or queued planner
                    // by, and the one started at the release is still told to finish before a ring. A command a lock keeps waiting starts its
                    // planner by itself once the lock is free, so it keeps the step and its pacing, and the next sweep does not ask again.
                    if (restarted.Waiting is null)
                    {
                        _planStalls[subject] = (tries, now);
                        // #1929: remember the step was asked for; the planner the sweep starts later (another job) is the ladder's fresh one.
                        _heldFresh[subject] = plannerJob;
                    }
                    PlanActed(subject, HeldAct + waits);
                    continue;
                }
                if (restarted.Ok)
                {
                    PlanActed(subject, planner is null ? "started a planner" : "started a fresh planner");
                    state.RaiseCard(CardBin.Handled, PlanStalled, subject, $"{flight.Code}'s planner started afresh", why);
                    continue;
                }
                // The sweep's snapshot may be old: the flight folded or landed since (PIL1558, CON114), and that is why the command was refused.
                var current = state.Flights().FirstOrDefault(f => string.Equals(f.Code, flight.Code, StringComparison.OrdinalIgnoreCase));
                if (current is not { State: FlightState.Flying, FoldedInto: null })
                {
                    _planStalls.Remove(subject);
                    _planActs.Remove(subject);
                    _planRung.Remove(subject);
                    _noFirstTurn.Remove(subject);
                    unplanned.Remove(subject);
                    state.CloseCardsAbout(subject, current?.FoldedInto is { } into ? $"{flight.Code} folded into {into}" : current is null ? $"{flight.Code} is gone" : current.State == FlightState.Held ? $"{flight.Code} is held" : $"{flight.Code} has landed", PlanStalled);
                    continue;
                }
                // Refused only because the flight had a call out (a fold's, between its planner stop and its landing): a wait, not a stall, so
                // no ring; the step and its pacing are kept and the next sweep asks again, or finds the flight folded and clears the ladder.
                if (restarted.Way == RefusalWays.Busy)
                {
                    _planStalls[subject] = (tries, now);
                    PlanActed(subject, $"asked for a fresh planner and was told the flight is busy: {restarted.Error ?? "no reason given"}");
                    continue;
                }
                // #1616: refused because a planner is starting, or started and not listed yet (the pickup's start won the lock while this
                // plan-flight waited on it, PIL1484): a planner is coming, a wait and not a stall, so no ring; the step and its pacing are kept.
                if (PlannerStarting(flight.Code) || (StartedPlanner(flight.Code) is { } fresher
                    && !sessions.Any(r => r.Role == SessionRole.Planner && r.Flight == flight.Code && r.Id == fresher.Job)))
                {
                    _planStalls[subject] = (tries, now);
                    PlanActed(subject, $"asked for a fresh planner and was told one is starting already: {restarted.Error ?? "no reason given"}");
                    continue;
                }
                PlanActed(subject, $"asked for a fresh planner and was refused: {restarted.Error ?? "no reason given"}");
            }
            _planRung[subject] = plannerJob;
            var did = _planActs.TryGetValue(subject, out var acts) && acts.Count > 0 ? string.Join("; ", acts) : "did nothing to its planner";
            state.RaiseCard(CardBin.Ring, PlanStalled, subject, $"{flight.Code} has no legs and its planning stalled: {why}", $"the node {did}, and the flight still has no legs",
                idle && planner is { } finishPlanner
                    ? [new CardChoice { Label = $"Tell {flight.Code}'s planner to finish", Verb = Verbs.Say, Target = Verbs.SessionTarget(finishPlanner.Id), Args = [$"Finish {flight.Code}'s plan now: plan its legs and hand them in."] }]
                    : [new CardChoice { Label = $"Plan {flight.Code} again", Verb = Verbs.PlanFlight, Target = subject }]);
        }
        // A flight that has legs now, landed, was held, folded or withdrawn asks no question any more.
        foreach (var gone in state.Flights().Where(f => f.PlannerAsks is not null && !unplanned.Contains(Verbs.FlightTarget(f.Code))))
        {
            ClearPlannerQuestion(gone.Code, $"{gone.Code} is not waiting for a plan any more");
        }
        // A flight with legs now (or landed, or held) starts its next stall's ladder from the start.
        foreach (var subject in _planStalls.Keys.Where(k => !unplanned.Contains(k)).ToArray())
        {
            _planStalls.Remove(subject);
            _planActs.Remove(subject);
            _planRung.Remove(subject);
            _heldFresh.Remove(subject);
            _freshUsed.Remove(subject);
            state.CloseCardsAbout(subject, "it has legs now", PlanStalled);
        }
        foreach (var subject in _noFirstTurn.Keys.Where(k => !unplanned.Contains(k)).ToArray())
        {
            _noFirstTurn.Remove(subject);
        }
    }

    // #1929: per flight, the job of the planner a held or queued fresh-planner step replaced; and the flights whose fresh planner has started.
    // Memory only, as the HeldStart gate note is: after a node restart between a held start and the fresh planner's end the ladder may
    // ask for a third planner once. Accepted: a restart is rare, the cost is one planner, and the ring after it still comes.
    private readonly Dictionary<string, string> _heldFresh = new(StringComparer.Ordinal);
    private readonly HashSet<string> _freshUsed = new(StringComparer.Ordinal);

    // The (session, report time) of every question recorded, so one report is one question: a planner stopped for its answer is not asked about again.
    private readonly HashSet<(string Session, DateTimeOffset At)> _plannerQuestions = [];

    /// <summary>
    /// #1929: a planner of a flight with no legs that reported blocked is asking the person. Its question is recorded on the flight (once per
    /// report); while it stands unanswered the planner ladder does nothing to the flight. While the asking session lives its session-waiting card
    /// carries the question; once it is no longer live one Ring card of the flight carries it, with an Answer and Plan again. Returns whether the
    /// question holds the flight (the ladder is skipped for it).
    /// </summary>
    private bool LookAtPlannerQuestion(FlightRow flight, SessionRow? planner, SessionRow[] sessions, DateTimeOffset now)
    {
        var subject = Verbs.FlightTarget(flight.Code);
        var asks = flight.PlannerAsks;
        if (asks is null)
        {
            // Read from a live row only. A planner that reports blocked and ends before the next look leaves nothing to read: the report book
            // drops a blocked report at the session's end (ReportBook.Heard on SessionEnd), and SessionRowBuilder applies a report only while
            // the process lives. Accepted gap: a planner that asks and then quits its own session is treated as one that ended, so the ladder
            // starts its one fresh planner and then rings, bounded as before #1929; the question it asked is in its transcript for that ring.
            if (planner is not { Reported: { } reported, ReportedAt: { } at } || !string.Equals(reported, ReportBook.Blocked, StringComparison.OrdinalIgnoreCase)
                || planner.Gone || !_plannerQuestions.Add((planner.Id, at)))
            {
                return false;
            }
            var question = planner.WaitingFor is { Length: > 0 } words ? words : "the planner reported blocked and gave no words";
            asks = new PlannerQuestion { Session = planner.Id, Question = question, At = at };
            state.UpdateFlight(flight.Code, f => f with { PlannerAsks = asks });
            state.CloseCardsAbout(subject, "its planner asks a question", PlanStalled);
        }
        if (asks.Answer is not null)
        {
            // Answered: a start waiting in admission or behind a gate carries the words; the ladder goes on as for any flight with no planner.
            return false;
        }
        var asker = sessions.FirstOrDefault(s => s.Id == asks.Session);
        var live = asker is { Gone: false, State: SessionState.Working or SessionState.Idle or SessionState.Waiting };
        if (asks.NothingToPlan == true)
        {
            // #1929: a nothing-to-plan report has its own card (LegCommander.NothingToPlanKind), raised with it; nothing replaces the planner while it stands.
            // Checked before the works-again test: the planner still reads Working while the node stops it (it is mid-turn, running the very
            // command), and that is no reason to clear the record. Only Plan again, Withdraw, legs or landing end it.
            return true;
        }
        // The session works again after its report: a person's prompt reached it, or it said it works or is idle.
        if (asker is { Gone: false } && (asker.State == SessionState.Working
            || asker.Reported is { } report && asker.ReportedAt > asks.At && !string.Equals(report, ReportBook.Blocked, StringComparison.OrdinalIgnoreCase)))
        {
            ClearPlannerQuestion(flight.Code, $"{asker.Name} works again after its question");
            return false;
        }
        if (live)
        {
            // Its session-waiting card carries the question: no second card beside it.
            return true;
        }
        var cut = asks.Question.Length > 140 ? asks.Question[..137] + "..." : asks.Question;
        state.RaiseCard(CardBin.Ring, PlannerAsksKind, subject, $"{flight.Code}'s planner asks: {cut}",
            $"{asks.Question} (asked {Ago(now, asks.At)} ago; its session has ended, so nothing replaces it until you answer)",
            [
                new CardChoice { Label = "Answer the planner", Verb = Verbs.PlanFlight, Target = subject, AsksFor = "Your answer" },
                new CardChoice { Label = $"Plan {flight.Code} again", Verb = Verbs.PlanFlight, Target = subject },
            ],
            cause: $"{PlannerAsksKind} {asks.At:O}",
            summary: $"The planner of {flight.Code} asked a question and its session ended: {asks.Question} Answer starts the next planner with your words; Plan again starts it with the question alone.");
        return true;
    }

    private void ClearPlannerQuestion(string code, string why)
    {
        state.UpdateFlight(code, f => f.PlannerAsks is null ? f : f with { PlannerAsks = null });
        state.CloseCardsAbout(Verbs.FlightTarget(code), why, PlannerAsksKind, LegCommander.NothingToPlanKind);
    }

    // Why a plan-flight that answered Ok started no planner: the start gate holds it, the command waits for a lock, or admission queued it; null when it started.
    private string? HeldStart(string code, CommandResult answer) =>
        PlannerGateHeld(code)?.Why ?? answer.Waiting ?? state.Flights().FirstOrDefault(f => string.Equals(f.Code, code, StringComparison.OrdinalIgnoreCase))?.Queued;

    private void PlanActed(string subject, string what)
    {
        if (!_planActs.TryGetValue(subject, out var acts))
        {
            _planActs[subject] = acts = [];
        }
        acts.Add(what);
    }

    /// <summary>What an idle worker is told: its leg is not finished, and the two ways to finish it.</summary>
    internal string Nudge(LegRow leg)
    {
        var open = leg.Checklist.Count(i => !i.Done);
        var steps = leg.Checklist.Length == 0 ? "" : open == 0 ? " Every step is ticked." : $" {open} of {leg.Checklist.Length} steps are not ticked yet.";
        return $"Your leg `{leg.Name}` of {leg.Flight} is not finished yet.{steps} If there is more to do, carry on. When every step is done and "
            + $"the Done-when holds, run `{Pilot} leg finish done \"<one-line report>\"`; if something stops the Done-when, run `{Pilot} leg finish failed \"<why>\"`; anything else you could not do goes in the report of a done leg. "
            + $"If only a person can unblock you, run `{Pilot} session report blocked \"<what you need>?\"` and end your turn.";
    }

    private Task<CommandResult> SayAsync(SessionRow worker, string text, CancellationToken cancellationToken) => SayAsync(worker.Id, text, cancellationToken);

    private Task<CommandResult> SayAsync(string sessionId, string text, CancellationToken cancellationToken)
    {
        var command = new CommandRequest { Verb = Verbs.Say, Target = Verbs.SessionTarget(sessionId), Args = [text], Who = Who };
        // Never a nudge, a resume or a say to a session wound down: it is to be gone, not woken.
        return WindDown.Is(state, Ledger, sessionId)
            ? Task.FromResult(state.Complete(command, $"session {sessionId} is wound down (its flight landed or merged), so it is not woken"))
            : run(command, cancellationToken);
    }

    /// <summary>The kind of the ring for a session still running whose flight, leg or PR is closed, or that the node cannot account for.</summary>
    public const string StraySession = "stray-session";

    /// <summary>The kind of the quiet For-you card for a session the node did not start that holds a person's own prompts (#1844): left alone, never rung with Stop.</summary>
    public const string PersonSession = "person-session";

    // The person's own sessions already told of, once each.
    private readonly HashSet<string> _personSessions = new(StringComparer.Ordinal);

    // The sessions already rung for: once each, not every look.
    private readonly HashSet<string> _strays = new(StringComparer.Ordinal);

    /// <summary>Whether the row is the leg's new worker (#1724, #1737): a legs start is out for the flight, whatever the leg's state (Done included, a findings go-around), or the leg's fresh record already names this job.</summary>
    private bool IsNewWorker(string flight, string legName, string rowId)
    {
        if (LegsStarting(flight))
        {
            return true;
        }
        return state.Legs(flight).FirstOrDefault(l => l.Name == legName) is { WorkerJob: { } fresh } && fresh == rowId;
    }

    /// <summary>
    /// A live background session whose flight has landed, whose leg is done or was redone (its worker is no longer the leg's), or
    /// that the ledger has no entry for rings once, with Stop as the way on. Every look sees it again; the card is raised once.
    /// </summary>
    private async Task LookAtStraysAsync(SessionRow[] sessions, DateTimeOffset now, CancellationToken cancellationToken)
    {
        // A stray card for a session that is no longer live closes: Stop it would have nothing to stop.
        foreach (var card in state.Cards(openOnly: true).Where(c => c.Kind is StraySession or PersonSession).ToList())
        {
            var gone = sessions.FirstOrDefault(s => Verbs.SessionTarget(s.Id) == card.Subject);
            if (gone is { Gone: false, Archived: false } && gone.State is not (SessionState.Ended or SessionState.Failed))
            {
                continue;
            }
            var outcome = "the session ended";
            if (gone is { Gone: true })
            {
                outcome += ": its process is gone";
            }
            else if (gone is not null && Ledger?.Find([gone.SessionId, gone.Id, .. gone.EarlierSessionIds ?? []]) is { EndedAt: not null } entry)
            {
                outcome += entry.EndedBy == SessionLedger.ClaudeEnded
                    ? ": it finished by itself"
                    : $": stopped by {entry.EndedBy}" + (string.IsNullOrEmpty(entry.EndReason) ? "" : $" ({entry.EndReason})");
            }
            state.CloseCardsAbout(card.Subject, outcome, card.Kind);
        }
        // A person's session no longer listed is forgotten, so the set does not grow for the node's life; one still listed (its card
        // dismissed, or ended and not yet dropped) keeps its id, so its card is not raised again.
        _personSessions.RemoveWhere(id => !sessions.Any(s => s.Id == id));
        foreach (var row in sessions.Where(s => s is { Kind: SessionKind.Background, Gone: false, Archived: false } && s.State is not (SessionState.Ended or SessionState.Failed)))
        {
            string? why = WindDown.Why(state, Ledger, row);
            string? currentWorker = null;
            var doneLeg = false;
            // A role's current session (the watchtower now, a flying leg's current worker, a live flight's planner or reviewer, an
            // open PR's reviewer or fixer) is never rung with Stop here, whatever a landed flight or the ledger's end reason says
            // of an earlier session of that role.
            if (KnownByRole(row, sessions, out var pr) && IsCurrent(row, why))
            {
                if (Ledger is not null && Ledger.Find([row.SessionId, row.Id, .. row.EarlierSessionIds ?? []]) is null)
                {
                    Ledger.Adopt(row, pr);
                }
                continue;
            }
            // #1724, #1737: a leg's brand-new worker is not "redone and has another worker", nor the worker of a done leg: a findings
            // go-around on a done leg starts its worker before the record runs, so the leg still says Done with the old WorkerJob. While a
            // legs start is out that holds whatever the leg's state; record() puts WorkerJob before the start's reservation ends, so the leg is
            // re-read after LegsStarting. The old worker is judged as before.
            if (why is null && row is { Role: SessionRole.Worker, Flight: { } startingFlight, Leg: { } startingLeg }
                && state.Legs(startingFlight).FirstOrDefault(l => l.Name == startingLeg) is { WorkerJob: { } named } && named != row.Id
                && IsNewWorker(startingFlight, startingLeg, row.Id))
            {
                // Not a duplicate and not a stranger either: skipped whole, so the stranger check below never rings it.
                continue;
            }
            // Precedence is deliberate: `&&` binds tighter than `||`, so StrayGrace applies only to a Done leg's worker; a session that is
            // not the leg's current worker (a redone leg's old worker, a ticker) is a duplicate at once, inside StrayGrace too.
            if (why is null && row is { Role: SessionRole.Worker, Flight: { } flight, Leg: { } legName }
                && state.Legs(flight).FirstOrDefault(l => l.Name == legName) is { } leg
                && (leg is { State: LegState.Done, FinishedAt: { } finished } && now - finished > StrayGrace || (leg.WorkerJob is not null && leg.WorkerJob != row.Id)))
            {
                why = leg.State == LegState.Done ? $"its leg {flight}/{legName} is done" : $"its leg {flight}/{legName} was redone and has another worker";
                doneLeg = leg.State == LegState.Done;
                if (leg.State != LegState.Done && sessions.Any(r => r.Id == leg.WorkerJob && r.State is SessionState.Working or SessionState.Waiting or SessionState.Idle))
                {
                    // Only when the leg's current worker is a live row: otherwise this is the leg's only session and a person chooses (Stop it).
                    currentWorker = leg.WorkerJob;
                }
            }
            if (why is null && Ledger is not null && Ledger.Find([row.SessionId, row.Id, .. row.EarlierSessionIds ?? []]) is null)
            {
                // A true stranger: it matches no role, leg, flight or PR. It rings only once it has outlived the grace.
                if (now - row.StartedAt < StrangerGrace)
                {
                    continue;
                }
                var cwd = string.IsNullOrEmpty(row.Cwd) ? "unknown" : row.Cwd;
                if (row.PersonPromptAt is not null)
                {
                    // The person's own session (their prompt is in its transcript): ending it ends their live work, so it is never rung with Stop (#1844).
                    var personSubject = Verbs.SessionTarget(row.Id);
                    state.CloseCardsAbout(personSubject, "the node leaves it alone: it holds the person's own prompts", StraySession);
                    if (_personSessions.Add(row.Id) && !state.Cards(openOnly: true).Any(c => c.Kind == PersonSession && c.Subject == personSubject))
                    {
                        state.RaiseCard(CardBin.ForYou, PersonSession, personSubject, $"{row.Name} is your own session",
                            $"The node did not start it and leaves it alone, because it holds your own prompts and ending it would end your live work; cwd {cwd}.",
                            [new CardChoice { Label = "Mark it read", Verb = Verbs.Dismiss, Target = "" }],
                            summary: $"{row.Name} holds your own prompts, so the node leaves it running.");
                    }
                    continue;
                }
                why = $"the node did not start it and it is no role, leg, flight or PR of this node; cwd {cwd}, running {Ago(now, row.StartedAt)}";
            }
            if (why is not null && NodeIsEnding(row, now))
            {
                // The node stopped it, or its flight just landed: give the stop time to take before a person is rung.
                continue;
            }
            var subject = Verbs.SessionTarget(row.Id);
            if (why is not null && doneLeg)
            {
                // A live worker of a done leg past StrayGrace (#1392): the node ends it itself, as it ends a duplicate, and tells afterwards.
                if (!_duplicateTried.TryGetValue(row.Id, out var triedDone) || now - triedDone >= StopGrace)
                {
                    _duplicateTried[row.Id] = now;
                    await EndWorkerAsync(row, why, SessionEndReasons.LegDone, "a done leg's worker", "the worker of a done leg", null, cancellationToken);
                }
                continue;
            }
            if (why is not null && currentWorker is not null)
            {
                // A duplicate of a redone leg's worker (PIL1206): the node ends it itself and tells the person afterwards.
                // A stop tried is not tried again before the stop grace, so a stop that does not take is not retried on every look.
                if (!_duplicateTried.TryGetValue(row.Id, out var tried) || now - tried >= StopGrace)
                {
                    _duplicateTried[row.Id] = now;
                    await EndDuplicateWorkerAsync(row, why, currentWorker, cancellationToken);
                }
                continue;
            }
            if (why is null || state.Cards(openOnly: true).Any(c => c.Kind == StraySession && c.Subject == subject) || !_strays.Add(row.Id))
            {
                continue;
            }
            state.RaiseCard(CardBin.Ring, StraySession, subject, $"{row.Name} is running but should not be", why,
                [new CardChoice { Label = "Stop it", Verb = Verbs.Stop, Target = subject }],
                summary: $"{row.Name} is still running: {why}. Stop it ends the session.");
        }
    }

    /// <summary>The kind of the Handled card that says afterwards the node ended a duplicate worker of a redone leg.</summary>
    public const string DuplicateWorkerEnded = "duplicate-worker-ended";

    // Duplicate workers the node ended and said so for, once each.
    private readonly HashSet<string> _duplicatesEnded = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _duplicateTried = new(StringComparer.Ordinal);

    /// <summary>
    /// Ends a live worker of a redone leg (its WorkerJob is another row) through the node's own end-session path, says so in a
    /// Handled card once the stop is confirmed, and raises the stop-unconfirmed ring when it does not take. The leg's current worker never gets here.
    /// </summary>
    private Task EndDuplicateWorkerAsync(SessionRow row, string why, string currentWorker, CancellationToken cancellationToken)
        => EndWorkerAsync(row, why, SessionEndReasons.DuplicateWorker, "a duplicate worker", "a duplicate worker of a redone leg", currentWorker, cancellationToken);

    /// <summary>The kind of the Handled card that says afterwards the node ended the live worker of a done leg (#1392).</summary>
    public const string DoneWorkerEnded = "done-worker-ended";

    private async Task EndWorkerAsync(SessionRow row, string why, string endReason, string titleWords, string whatItIs, string? currentWorker, CancellationToken cancellationToken)
    {
        var subject = Verbs.SessionTarget(row.Id);
        var reason = currentWorker is null ? $"{endReason}: {why}" : $"{endReason}: {why}; the current worker is {currentWorker}";
        CommandResult result;
        try
        {
            result = await run(new CommandRequest { Verb = Verbs.EndSession, Target = subject, Args = [reason], Who = Who }, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            result = state.Complete(new CommandRequest { Verb = Verbs.EndSession, Target = subject, Who = Who }, ex.Message);
        }
        // A session that ended between the look and the stop is done, not unconfirmed.
        var ended = !result.Ok && state.Sessions().FirstOrDefault(r => r.Id == row.Id) is not { State: SessionState.Working or SessionState.Waiting or SessionState.Idle };
        if (!result.Ok && !ended)
        {
            // The messenger raises this card itself when its stop fails; it is one card per session, so a second raise is the same card.
            Sessions.SessionMessenger.RaiseStopUnconfirmed(state, row, $"{row.Name} ({row.Id}) is {whatItIs} and could not be stopped: {result.Error}. Not confirmed: the session may still run.",
                "end-session by the node", reason);
            return;
        }
        if (_duplicatesEnded.Add(row.Id))
        {
            if (currentWorker is null)
            {
                state.RaiseCard(CardBin.Handled, DoneWorkerEnded, subject, $"{row.Name} was ended: {titleWords}",
                    $"{why}. The node ended {row.Id}, so it no longer sits idle in the plane.",
                    summary: $"The node ended {row.Name} ({row.Id}), the worker of a leg that is done. Nothing to do.");
                return;
            }
            state.RaiseCard(CardBin.Handled, DuplicateWorkerEnded, subject, $"{row.Name} was ended: {titleWords}",
                $"{why}. The node ended {row.Id}; the leg's current worker is {currentWorker}, which is untouched.",
                summary: $"The node ended {row.Name} ({row.Id}), a second worker of a redone leg. The current worker, {currentWorker}, goes on. Nothing to do.");
        }
    }

    /// <summary>How long a node stop (or the landing of a flight) may take to end a session before one still running needs a person. Separate from <see cref="StrayGrace"/>, which is about a done leg's worker.</summary>
    public TimeSpan StopGrace { get; init; } = TimeSpan.FromMinutes(5);

    private bool NodeIsEnding(SessionRow row, DateTimeOffset now)
    {
        if (Ledger?.Find([row.SessionId, row.Id, .. row.EarlierSessionIds ?? []]) is { EndedAt: { } endedAt, EndedBy: not SessionLedger.ClaudeEnded } && now - endedAt < StopGrace)
        {
            return true;
        }
        return row.Flight is { } code && state.Flights().FirstOrDefault(f => f.Code == code) is { State: FlightState.Landed, LandedAt: { } landed } && now - landed < StopGrace;
    }

    /// <summary>How long a session no role claims may run before it rings as a stranger, measured from its start.</summary>
    public TimeSpan StrangerGrace { get; init; } = TimeSpan.FromMinutes(15);

    /// <summary>
    /// Whether a session the node knows by role is still that role's current one: not a landed flight's, not a done leg's, not an
    /// open PR's once it merged. The watchtower and a flying leg's worker are current whatever the ledger says.
    /// </summary>
    private bool IsCurrent(SessionRow row, string? why)
    {
        if (row.Role == SessionRole.Watchtower)
        {
            return true;
        }
        if (row is { Role: SessionRole.Worker, Flight: { } flight, Leg: { } legName })
        {
            return state.Legs(flight).FirstOrDefault(l => l.Name == legName) is { State: not LegState.Done }
                && state.Flights().FirstOrDefault(f => f.Code == flight) is not { State: FlightState.Landed };
        }
        if (row.Flight is { } code && state.Flights().FirstOrDefault(f => f.Code == code) is { State: FlightState.Landed })
        {
            return false;
        }
        return why is null;
    }

    /// <summary>
    /// Whether the node knows <paramref name="row"/> by its role: the current watchtower, a flying leg's worker, a planner of an
    /// existing flight, a flight reviewer, or a PR reviewer or fixer (<paramref name="pr"/> is that PR's number).
    /// </summary>
    private bool KnownByRole(SessionRow row, SessionRow[] sessions, out int? pr)
    {
        pr = null;
        if (row.Role == SessionRole.Watchtower)
        {
            return Sessions.SessionMessenger.ReplacedBy(row, sessions, state.CurrentWatchtower) is null;
        }
        if (row is { Role: SessionRole.Worker, Flight: { } flight, Leg: { } legName }
            && state.Legs(flight).FirstOrDefault(l => l.Name == legName) is { } leg && leg.WorkerJob == row.Id)
        {
            return true;
        }
        if (row is { Role: SessionRole.Planner, Flight: { } planned } && state.Flights().Any(f => f.Code == planned))
        {
            return true;
        }
        if (state.Flights().Any(f => f.Review?.ReviewerJob == row.Id))
        {
            return true;
        }
        if (state.PrReviews().FirstOrDefault(r => r.ReviewerJob == row.Id || r.FixerJob == row.Id) is { } review)
        {
            pr = review.Number;
            return true;
        }
        return false;
    }

    /// <summary>How long a leg may be done before its worker still running is a stray: the node stops a finished worker itself, after its grace.</summary>
    public TimeSpan StrayGrace { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>The ledger of launched sessions: which were stopped on a land or merge, and which the node does not know; null in a test with none.</summary>
    public Sessions.SessionLedger? Ledger { get; set; }

    /// <summary>The workers' own reports, read for the end of a wait an investigator settled (PIL1981). Null keeps the idle ladder as it was.</summary>
    public Sessions.ReportBook? Reports { get; init; }

    /// <summary>
    /// The legs of flights that have not landed. A landed flight's cards are closed at its landing (<c>CloseCardsAbout</c>), so a leg left
    /// flying in one (c3651, 2026-11-06: TIA2000's review-notes-2 after TIA2000 landed) must raise nothing again: the watch looks at no leg of it.
    /// </summary>
    private IEnumerable<LegRow> LegsInPlay()
    {
        var landed = state.Flights().Where(f => f.State == FlightState.Landed).Select(f => f.Code).ToHashSet(StringComparer.Ordinal);
        return landed.Count == 0 ? state.Legs() : state.Legs().Where(l => !landed.Contains(l.Flight));
    }

    /// <summary>
    /// The phrases (any case) by which a waiting worker says it waits on the node, or that its work is committed or done, rather than on a
    /// question to the person: the one place they are kept, read by <see cref="WaitsOnNode"/>.
    /// </summary>
    internal static readonly string[] NodePhrases =
    [
        "waiting for the node", "waiting on the node", "waits on the node", "waits for the node", "node's check", "node to finish", "node finishes",
        "node reruns", "node is rerunning", "check to pass", "check passes", "check is running", "check to finish",
        "work is committed", "work committed", "all committed", "everything is committed", "changes are committed", "work is done", "leg is done", "work is finished", "leg is finished", "all done", "nothing left to do", "ready to finish",
    ];

    /// <summary>
    /// Whether a Waiting worker waits on the node, not on its person: its leg's check is rerunning (the run finishes the leg), or what it
    /// waits for holds no question (no question mark) and says the work is committed, finished or done, or that it waits on the node or its check.
    /// </summary>
    internal static bool WaitsOnNode(LegRow leg, SessionRow worker) =>
        // A question mark is a question to the person, whatever the leg's check is doing: that worker waits on them.
        worker.WaitingFor?.Contains('?') != true
        && (leg.Recheck is not null
            || worker.WaitingFor is { Length: > 0 } says && NodePhrases.Any(p => says.Contains(p, StringComparison.OrdinalIgnoreCase)));

    // By worker job: the workers whose leg the node tried to finish for them once already; a second look at one still waiting rings.
    private readonly HashSet<string> _finishTried = new(StringComparer.Ordinal);

    /// <summary>
    /// A worker waiting on the node. With the leg's check rerunning nothing is done: the run finishes the leg. Otherwise the node finishes
    /// the leg done, once per worker, by the same finish its worker would run (steps, check and push all asked). True when no ring is due
    /// (the leg is finished, or the worker is told why not and gets its turn); false when that was tried already and the worker still waits.
    /// </summary>
    private async Task<bool> NodeTakesOverAsync(LegRow leg, SessionRow worker, CancellationToken cancellationToken)
    {
        if (leg.Recheck is not null)
        {
            return true;
        }
        if (!_finishTried.Add(leg.WorkerJob ?? worker.Id))
        {
            return false;
        }
        var done = await run(new CommandRequest { Verb = Verbs.FinishLeg, Target = Subject(leg), Args = ["done", $"finished by the node: its worker waited on the node ({Clip(worker.WaitingFor ?? "work done")})"], Who = Who }, cancellationToken);
        if (!done.Ok)
        {
            await SayAsync(worker, $"You wait on the node, but the node could not finish your leg for you: {done.Error} Put that right and run `{Pilot} leg finish done \"<one-line report>\"` yourself.", cancellationToken);
        }
        return true;
    }

    // By leg subject: the legs sent round once already for a safe in-plane call their worker waited on; a worker of the same leg waiting again rings.
    private readonly HashSet<string> _safeCallTried = new(StringComparer.Ordinal);

    /// <summary>
    /// A worker still Waiting on a call <see cref="PermissionGate"/> would allow (it only acts inside the leg's plane), a look after the wait
    /// began: the leg goes round once per leg with a brief naming the call and how to do it without the prompt. True when it was sent
    /// round, or when the wait is younger than one look and is left to the next (no ring is due either way); false when the call is not
    /// such a one, the go-around was refused, or it was sent round already and the worker still waits.
    /// </summary>
    private async Task<bool> SafeCallRoundAsync(LegRow leg, SessionRow worker, string subject, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (worker.WaitingFor?.Contains('?') == true
            || PermissionAsks.Split(worker.Asking) is not var (tool, path)
            || state.Flights().FirstOrDefault(f => f.Code == leg.Flight)?.Worktree is not { Length: > 0 } plane
            || path is not { Length: > 0 }
            || !PermissionGate.SafeInPlane(plane, tool, path))
        {
            return false;
        }
        // Only a worker still waiting missed the node's answer. A wait younger than one look may be one the node is answering right now (the
        // hook's allow on its way, or a notification of the prompt landing a moment before the call ran), so it is left to the next look,
        // neither sent round nor rung. A wait with no time to it (no hook told of it) was missed for sure.
        if (worker.WaitingSince is { } since && now - since < Interval)
        {
            return true;
        }
        if (!_safeCallTried.Add(subject))
        {
            return false;
        }
        var call = PermissionAsks.Describe(tool, path, plane);
        var instead = tool == "EnterWorktree" ? $"run `cd {plane}` in your shell instead of EnterWorktree: the plane is already your folder, and every command of yours runs there" : FileInstead(tool, path, plane);
        var reason = $"the last worker waited on a permission prompt for a call that only acts inside its own plane ({call}); do it without the prompt: {instead}";
        var around = await run(new CommandRequest { Verb = Verbs.GoAround, Target = subject, Args = [reason], Who = Who }, cancellationToken);
        return around.Ok;
    }

    /// <summary>
    /// How a worker reads or edits a file under its plane without a prompt: a worker runs in auto mode, where Claude Code asks for a file
    /// tool only when it does not take the path as inside the session's folder, so the brief says that and gives the path spelled from the
    /// plane's own folder (absolute, same case and separators, no <c>..</c>).
    /// </summary>
    private static string FileInstead(string tool, string path, string plane)
    {
        string spelled;
        try
        {
            spelled = Path.Combine(plane, Path.GetRelativePath(plane, Path.GetFullPath(path, plane)));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            spelled = plane;
        }
        return $"Claude Code asks before the {tool} tool only when it does not take the path as inside your folder (a relative path, a `..`, "
            + $"another case or a linked folder), so give the {tool} the absolute path spelled from the plane, `{spelled}`, and it runs without asking";
    }

    /// <summary>
    /// What a Waiting worker's pending call would do, as <see cref="PermissionAsks"/> says it, or null when no call is known or the
    /// worker asks a real question (a question mark in what it waits on), which keeps its own words.
    /// </summary>
    private string? WantedCall(LegRow leg, SessionRow worker)
    {
        if (worker.WaitingFor?.Contains('?') == true)
        {
            return null;
        }
        var plane = state.Flights().FirstOrDefault(f => f.Code == leg.Flight)?.Worktree;
        return PermissionAsks.FromAsking(worker.Asking, plane);
    }

    /// <summary>
    /// The cause naming one worker wait (PIL1768): the worker's row id, when its wait began and what it waits on. A new wait, or the worker
    /// working and waiting again, changes it; the same wait seen on every look does not. A row with no <c>WaitingSince</c> falls back to its last
    /// response, which moves whenever the worker works, so a re-wait still reads as a new one.
    /// </summary>
    internal static string WaitCause(SessionRow worker, string what) =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture, $"worker {worker.Id} waiting since {worker.WaitingSince ?? worker.LastResponseAt:O} on {what}");

    /// <summary>
    /// The cause naming one worker stall (PIL1988): the worker's row id and its own last turn (a node tell or retell it never answered is the
    /// same stall). The worker taking a turn makes a new cause, so a later stall still rings.
    /// </summary>
    internal static string StallCause(SessionRow worker) =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture, $"worker {worker.Id} idle since {worker.LastResponseAt ?? worker.StartedAt:O}");

    /// <summary>True for a cause made by <see cref="StallCause"/>.</summary>
    internal static bool IsStallCause(string cause) =>
        cause.StartsWith("worker ", StringComparison.Ordinal) && cause.Contains(" idle since ", StringComparison.Ordinal);

    /// <summary>
    /// True when a worker-idle card of this leg for this very stall was settled by an investigator or dismissed by a person, closed within the
    /// hold: the look raises nothing and spares the plane read (PIL1988). The raise hold stays the rule.
    /// </summary>
    private bool HeldStallOf(LegRow leg, SessionRow worker, DateTimeOffset now)
    {
        var subject = Subject(leg);
        var cause = StallCause(worker);
        return state.Cards().Any(c => c.Kind == Idle && c.Subject == subject && c.Cause == cause
            && (NodeState.IsInvestigatorsSettling(c) || NodeState.IsPersonsDismissal(c))
            && c.ClosedAt is { } closed && now - closed < state.DismissalHolds);
    }

    /// <summary>
    /// The cause naming one wait of a session no leg rings for (PIL1927): its row id and when the wait began. The For-you raise and the ring raise of
    /// one wait share it; a new wait (a later start) has another, so it still cards.
    /// </summary>
    internal static string SessionWaitCause(SessionRow session, DateTimeOffset since) =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture, $"session {session.Id} waiting since {since:O}");

    /// <summary>The start every <see cref="WaitCause"/> of this worker shares, whatever it waits on or since when.</summary>
    internal static string WaitCausePrefix(SessionRow worker) => $"worker {worker.Id} waiting since ";

    /// <summary>Open waiting cards whose held stall ring was already said on a Handled line.</summary>
    private readonly HashSet<string> _waitRungNoted = new(StringComparer.Ordinal);

    /// <summary>
    /// The newest open card (any bin) of kind waiting about this leg whose cause names this very worker row's wait; an earlier worker row's
    /// wait holds nothing.
    /// </summary>
    private CardRow? OpenWaitRingOf(LegRow leg, SessionRow worker)
    {
        var prefix = WaitCausePrefix(worker);
        var subject = Subject(leg);
        var ended = Reports?.WaitEndedAt(worker.SessionId);
        return state.Cards()
            .Where(c => c.Kind == Waiting && c.Subject == subject && c.ClosedAt is null
                // A ring whose answer is underway (the person pressed a choice) no longer holds: the worker is about to be told, and
                // a stall after that rings (PIL1988 R1.3).
                && c.Answering is null
                // A ring the person answered in the worker's own session (a prompt after the card), or whose wait the book saw end after the card,
                // holds nothing: the worker's wait is over though the card only closes on a Working look (PIL1988 R1.3).
                && !(worker.PersonPromptAt is { } p && p > c.At)
                && !(ended is { } e && e > c.At)
                && c.Cause is { } cause && cause.StartsWith(prefix, StringComparison.Ordinal))
            .OrderByDescending(c => c.At)
            .FirstOrDefault();
    }

    /// <summary>True when an open worker-waiting ring holds the stall ring; says so once per card on a Handled line.</summary>
    private bool NoteWaitRungHeld(LegRow leg, SessionRow worker)
    {
        if (OpenWaitRingOf(leg, worker) is not { } open)
        {
            return false;
        }
        if (_waitRungNoted.Add(open.Id))
        {
            state.RaiseCard(CardBin.Handled, WaitRungHeld, Subject(leg), $"{leg.Flight}'s worker still waits as {open.Id} rings",
                $"idle because it still waits on card {open.Id}; it is not rung as stuck while that ring is open");
        }
        return true;
    }

    /// <summary>Settled cards whose held idle worker was already said on a Handled line.</summary>
    private readonly HashSet<string> _settledIdleNoted = new(StringComparer.Ordinal);

    /// <summary>
    /// The newest worker-waiting card of this leg an investigator settled, closed within the hold, for this very worker (row id), when its wait has
    /// not ended since the card was raised: a person's prompt, or the book's record of the wait's end, after the card ends it. Null without a
    /// <see cref="Reports"/>, which keeps the ladder as it was.
    /// </summary>
    private CardRow? SettledWaitOf(LegRow leg, SessionRow worker, DateTimeOffset now)
    {
        if (Reports is not { } reports)
        {
            return null;
        }
        var prefix = WaitCausePrefix(worker);
        var subject = Subject(leg);
        var card = state.Cards()
            .Where(c => c.Kind == Waiting && c.Subject == subject && NodeState.IsInvestigatorsSettling(c)
                && c.ClosedAt is { } closed && now - closed < state.DismissalHolds
                && c.Cause is { } cause && cause.StartsWith(prefix, StringComparison.Ordinal))
            .OrderByDescending(c => c.At)
            .FirstOrDefault();
        if (card is null)
        {
            return null;
        }
        var ended = reports.WaitEndedAt(worker.SessionId);
        return (ended is { } e && e > card.At) || (worker.PersonPromptAt is { } p && p > card.At) ? null : card;
    }

    // Where a waiting worker is answered, as the words after "answered" and after a prompt's age (#2243).
    private static (string Waiting, string Prompt) Where(SessionRow worker) =>
        worker.NodeStarted != true ? (" in its own session", ", so answer it in its own session")
        : SessionMessenger.AsksInWords(worker) ? (" on this card", ", so answer it on this card")
        : ("", ", and the node holds no answer to it");

    private void Ring(LegRow leg, string kind, string title, string? detail, SessionRow? worker = null, string? lead = null, string? cause = null)
    {
        // A leg of a landed flight raises no card, whichever path got here.
        if (state.Flights().Any(f => f.State == FlightState.Landed && f.Code == leg.Flight))
        {
            return;
        }
        // A flight held for an unblocker that has not landed raises no worker card for its legs (#1721): the unblocker's landing starts the leg again.
        if (kind.StartsWith("worker-", StringComparison.Ordinal) && LegCommander.UnblockerHeldFor(state, leg.Flight) is not null)
        {
            return;
        }
        var choices = Choices(leg, worker, kind);
        // What the next worker runs on is for the detail, not the button that starts it.
        var nodeStarted = worker?.NodeStarted == true;
        var card = state.RaiseCard(CardBin.Ring, kind, Subject(leg), title, detail is null ? null : detail + NextWorker(leg, detail), choices, summary: RingSummary(leg, kind, choices, lead, nodeStarted), cause: cause);
        // An open card of this kind and subject comes back unchanged, so one raised before Claude Code refused the resume still carries the
        // say to a worker that can no longer be resumed (#1766): it loses the button and its summary follows the choices.
        if (card.State == CardState.Open && card.Choices.Any(c => c.Verb == Verbs.Say) != choices.Any(c => c.Verb == Verbs.Say)
            && (card.Choices.Any(c => c.Verb == Verbs.Say) || kind == Waiting))
        {
            state.UpdateCard(card.Id, card.Title, card.Detail, choices, card.Link, summary: RingSummary(leg, kind, choices, lead, nodeStarted));
        }
    }

    /// <summary>
    /// What a stall ring says, built from the kind and the choices the card really carries: the say to the worker is named only when
    /// the card has one (a waiting or missing worker gets the fresh start alone). It never repeats a button's own words (#797 rule 5).
    /// </summary>
    internal static string RingSummary(LegRow leg, string kind, IReadOnlyList<CardChoice> choices, string? lead = null, bool nodeStarted = false)
    {
        var what = Name(leg);
        var say = choices.FirstOrDefault(c => c.Verb == Verbs.Say)?.Label;
        var then = say is null
            ? "Only a fresh start gets the leg going again."
            : say == NudgeLabel
                ? "A nudge may get it going again; if it does not, a fresh worker takes the leg over from the branch."
                : "Telling it to carry on may get it going again; if it does not, a fresh worker takes the leg over from the branch.";
        return kind switch
        {
            Stopped => $"{lead ?? $"The worker of {what} was stopped by the API and no reset time is known."} {then}",
            Waiting => $"{lead ?? $"The worker of {what} waits on you for an answer."} {WaitingAnswer(choices, nodeStarted)}a fresh start stops this one and starts another on the leg from the branch.",
            Failed => $"The worker of {what} failed. {then}",
            Missing => $"The worker of {what} never showed up. {then}",
            Idle => $"The worker of {what} stopped with its leg unfinished. {then}",
            _ => $"The worker of {what} stalled. {then}",
        };
    }

    private static string WaitingAnswer(IReadOnlyList<CardChoice> choices, bool nodeStarted) =>
        choices.Any(c => c.Verb == Verbs.Say) ? "Your answer on this card reaches this worker as its next turn; "
        : nodeStarted ? "There is no answer to give here; "
        : "Answering in its own session lets this worker go on with the call; ";

    /// <summary>The button that answers a waiting session in words (#2243).</summary>
    internal const string AnswerLabel = "Answer it";

    /// <summary>Whether <paramref name="choice"/> of <paramref name="card"/> is the answer in words to a question a session asked in words (#2243): the person's to give.</summary>
    internal static bool IsAnswerInWords(CardRow card, CardChoice choice) =>
        card.Kind is CardKinds.SessionWaiting or Waiting && choice is { Verb: Verbs.Say, AsksFor: not null } && choice.Target.StartsWith(Verbs.SessionTargetPrefix, StringComparison.Ordinal);

    /// <summary>The words' choice of a session the node started that asks in words: a say to it, which is its next turn.</summary>
    private static CardChoice AnswerChoice(SessionRow session) =>
        new() { Label = AnswerLabel, Verb = Verbs.Say, Target = Verbs.SessionTarget(session.Id), AsksFor = "Your answer" };

    /// <summary>The button that nudges an idle worker to finish its leg or say why not.</summary>
    private const string NudgeLabel = "Nudge the worker";

    /// <summary>The button that tells a stopped or failed worker to carry on.</summary>
    private const string CarryOnLabel = "Tell the worker to carry on";

    /// <summary>
    /// A say to the worker when there is one to say it to (a nudge for an idle one, a carry on otherwise), and a go-around, which starts a
    /// fresh one; a waiting worker gets the go-around, and an answer in words when the node started it and it asks in words (#2243). The buttons say only what they do: why the
    /// last worker is let go, and what the next one runs on, are in the card's detail.
    /// </summary>
    private CardChoice[] Choices(LegRow leg, SessionRow? worker, string kind)
    {
        var goAround = new CardChoice
        {
            Label = Verbs.RestartWorker,
            Verb = Verbs.GoAround,
            Target = Subject(leg),
            Args = [$"the last worker stalled ({worker?.ApiError ?? worker?.State.ToString().ToLowerInvariant() ?? "never showed up"})"],
        };
        // A worker Claude Code refused to resume for its missing saved state cannot be told anything (#1766): the fresh start only, as for no worker.
        var refused = worker is not null && Ledger?.IsResumeRefused([worker.SessionId, worker.Id, .. worker.EarlierSessionIds ?? []]) == true;
        if (worker is null || worker.State == SessionState.Waiting || refused)
        {
            return worker is { NodeStarted: true } && !refused && SessionMessenger.AsksInWords(worker) ? [AnswerChoice(worker), goAround] : [goAround];
        }
        var nudge = kind == Idle;
        var text = nudge ? Nudge(leg) : "Carry on with your leg from where you left off.";
        return [new CardChoice { Label = nudge ? NudgeLabel : CarryOnLabel, Verb = Verbs.Say, Target = Verbs.SessionTarget(worker.Id), Args = [text] }, goAround];
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _planeStates = new(StringComparer.Ordinal);

    /// <summary>
    /// What the plane shows of a leg, read once per look for the cards that follow: the commits since the leg started and the ticked steps,
    /// so a card never says a worker did nothing while the plane holds its commits (c19376). An unread count is said as unknown, never as none.
    /// A leg with no <see cref="LegRow.StartHead"/> (an adopted flight's, or one started before the field) has no count to read, so its
    /// cards say only the steps, as they did before.
    /// </summary>
    private async Task<string> PlaneStateAsync(LegRow leg, CancellationToken cancellationToken)
    {
        if (leg.StartHead is not { Length: > 0 } head)
            return Steps(leg);
        int? commits = null;
        try
        {
            commits = await PlaneCommits(leg.Flight, head, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
        }
        return PlaneStateText(commits, Steps(leg));
    }

    /// <summary>The one sentence of a plane's state: <c>3 commits since the leg started, 0 of 6 steps ticked</c>.</summary>
    internal static string PlaneStateText(int? commits, string steps) => commits switch
    {
        null => $"the commits since the leg started are unknown, {steps}",
        0 => $"nothing committed since the leg started, {steps}",
        1 => $"1 commit since the leg started, {steps}",
        var n => $"{n} commits since the leg started, {steps}",
    };

    /// <summary>Reads the plane's state for the cards that follow in this look; a leg's entry is replaced each time, so none is stale.</summary>
    private async Task NotePlaneAsync(LegRow leg, CancellationToken cancellationToken, string? ringKind = null)
    {
        // A read is for a card about to be raised: none for a leg of a landed flight (Ring raises nothing there), and none while a
        // card of the kind the look is about to ring is still open (Ring raises that card again as the same one).
        if (ringKind is not null
            && (state.Flights().Any(f => f.State == FlightState.Landed && f.Code == leg.Flight)
                || state.CardsOf(ringKind, Subject(leg)).Any(c => c.State == CardState.Open)))
        {
            _planeStates.TryRemove(Subject(leg), out _);
            return;
        }
        _planeStates[Subject(leg)] = await PlaneStateAsync(leg, cancellationToken);
    }

    private string PlaneState(LegRow leg) => _planeStates.TryGetValue(Subject(leg), out var text) ? text : Steps(leg);

    /// <summary>What a leg's checklist stands at, as a title says it: <c>3 of 6 steps ticked</c>.</summary>
    private static string Steps(LegRow leg) =>
        leg.Checklist.Length == 0 ? "no steps listed" : $"{leg.Checklist.Count(i => i.Done)} of {leg.Checklist.Length} steps ticked";

    /// <summary>The detail's closing sentence on the next worker's round and model once it is a second round or later; empty before that.</summary>
    // The note joins the detail with a full stop only when the detail does not end in one (the review of #797: a detail ending in a stop got "..").
    private string NextWorker(LegRow leg, string detail) => NoteAfter(detail, Models.NextWorkerNote(leg));

    /// <summary>What follows <paramref name="detail"/> to add <paramref name="note"/> as its next sentence: one full stop between them, never two (PIL797's ".."); empty with no note.</summary>
    internal static string NoteAfter(string detail, string? note) => note is null ? "" : $"{(detail.TrimEnd().EndsWith('.') ? "" : ".")} {note}";
    private static string Clip(string text) => text.Length <= 70 ? text : text[..67].TrimEnd() + "...";

    private static string Subject(LegRow leg) => Verbs.LegTarget(leg.Flight, leg.Name);

    private static string Name(LegRow leg) => $"{leg.Flight}/{leg.Name}";

    /// <summary>Hands back <paramref name="why"/> and marks it as the idle arm of the validator's switch.</summary>
    private static string IdleArm(string why, out bool idle)
    {
        idle = true;
        return why;
    }

    /// <summary>The time since <paramref name="since"/> the machine was awake (#1889): what every quiet-time grace is compared with, so a sleep is not a worker gone quiet.
    /// Clocks against an outside time (a usage reset, a wait's --until, a held finish's Until) stay on the wall clock and do not use it.</summary>
    private TimeSpan Quiet(DateTimeOffset now, DateTimeOffset since) => AwakeTime.Between(since, now, state.Slept());

    private string Ago(DateTimeOffset now, DateTimeOffset then) => AwakeTime.Say(then, now, state.Slept(), Short);

    private static string Short(TimeSpan span) =>
        span.TotalHours >= 1 ? $"{span.TotalHours:0.#} h" : $"{Math.Max(1, (int)span.TotalMinutes)} min";
}
