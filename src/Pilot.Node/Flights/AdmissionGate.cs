using System.Collections.Concurrent;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// Admission for the sessions this node starts: builds <see cref="Admission"/>'s input from the node's own sessions, the starts
/// still out (not listed yet) and its flights, and keeps what a start needs between asks (the <c>pilot: priority</c> label read from
/// an issue, the cycle cards already said). One gate shared by every start (a leg's worker, a planner, a reviewer, a PR review
/// and a PR fixer), so the rules cannot drift between them. A flight holds its repo only while a step of it runs, and a session whose step is
/// over holds nothing (#1521); <see cref="AdmissionPhases"/> is that one rule, shared with the peers' flights. The fleet is counted too (<see cref="FleetAdmission"/>): the peers' flights
/// feed the repo mode and its wait-for graph, one node keeps the Opus count and the settings for every node and a start takes its slot
/// there, and a node that reaches no peer admits by what it knows and says <c>peers not counted</c>.
/// </summary>
public sealed class AdmissionGate(NodeState state, Func<RoleModels> models, string machine, TimeProvider? time = null)
{
    /// <summary>The card said once when a flight is admitted to break a cycle.</summary>
    public const string CycleKind = "admission-cycle";

    private sealed record Start(object Token, string Label, string? Flight, AdmissionRole Role, string? Model, DateTimeOffset? Since = null);

    private readonly ConcurrentDictionary<string, Start> _starts = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, bool> _issuePriority = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _said = new(StringComparer.Ordinal);

    /// <summary>The fleet: the peers read, and the leases this node keeps when it holds the count.</summary>
    public FleetAdmission Fleet { get; } = new(machine, time ?? TimeProvider.System);

    /// <summary>Applies a setting the keeper of the count was sent (<c>opus-cap</c>, <c>one-flight-per-repo</c>): the node saves it as its own and runs with it; the error, or null.</summary>
    public Func<string[], string?>? SettingApplier { get; set; }

    /// <summary>A session is being started (its start is out, the tracker has not listed it): it counts from now, until <see cref="End"/>.</summary>
    public void Begin(string key, object token, string label, string? flight, AdmissionRole role, string? model) =>
        _starts[key] = new Start(token, label, flight, role, model);

    public void End(string key, object token)
    {
        if (_starts.TryGetValue(key, out var start) && ReferenceEquals(start.Token, token))
        {
            _starts.TryRemove(KeyValuePair.Create(key, start));
        }
    }

    /// <summary>What the issue's labels said at the last start: <c>pilot: priority</c> on it, or not. Taking it off puts the flight back under the rules.</summary>
    public void SetIssuePriority(string code, bool priority) => _issuePriority[code] = priority;

    /// <summary>Whether the flight's issue or PR carries <c>pilot: priority</c>.</summary>
    public bool IsPriority(FlightRow flight) =>
        IssuePriorities.IsPriority(flight.HasPriorityField, flight.IssuePriority, flight.GitHubLabel, _issuePriority.GetValueOrDefault(flight.Code));

    /// <summary>The flight's place in the queue: its Priority field where the repo has it, else High when the label marks it.</summary>
    public IssuePriority? LevelOf(FlightRow flight) =>
        flight.HasPriorityField ? flight.IssuePriority : IsPriority(flight) ? IssuePriority.High : null;

    /// <summary>The sessions this node counts, before any peer's: its live sessions, and the starts out or recorded that the tracker has not listed.</summary>
    public IReadOnlyList<FleetSession> OwnSessions(IReadOnlySet<string>? ignoring = null) => Input(null, ignoring, Fleet.Cached, localOnly: true).Sessions;

    /// <summary>The fleet as this node last read it. <paramref name="asking"/> is the flight that asks (it wants to start); sessions named in <paramref name="ignoring"/> are being replaced and do not count.</summary>
    public AdmissionInput Input(string? asking = null, IReadOnlySet<string>? ignoring = null) => Input(asking, ignoring, Fleet.Cached);

    private AdmissionInput Input(string? asking, IReadOnlySet<string>? ignoring, FleetAdmission.View view, bool localOnly = false)
    {
        var settings = models();
        var jobs = state.Jobs();
        var cards = state.Cards(openOnly: true);
        var legs = state.Legs();
        // Every live-listed row decides a flight's phase and repo hold; only the counted subset takes an Opus slot (an Idle row counts while it has work pending).
        // A PR fixer is an ad-hoc session the node started for a PR fix: it counts as a fixer (#912), where it was not counted at all.
        var live = state.Sessions().Where(s => !s.Archived && (s.Role is SessionRole.Worker or SessionRole.Reviewer or SessionRole.Planner || IsFixer(s)) && ignoring?.Contains(s.Name) != true
            && s.State is SessionState.Working or SessionState.Waiting or SessionState.Idle).ToArray();
        var counted = live.Select(s => (Row: s, Note: s.State == SessionState.Idle ? PendingWork(s, jobs, cards, legs) : null))
            .Where(c => c.Row.State != SessionState.Idle || c.Note is not null).ToArray();
        // Starts out, and sessions the node recorded (a flying leg's worker, a review's reviewer) that the tracker has not listed yet: they count by what they
        // were started with, until a session row of their name takes over.
        var rows = state.Sessions();
        bool Listed(Start s) => rows.Any(r => string.Equals(r.Name, s.Label, StringComparison.OrdinalIgnoreCase)
            && (r.State is SessionState.Working or SessionState.Waiting or SessionState.Idle || (s.Since is { } since && r.StartedAt >= since)));
        // A leg whose worker waits holds nothing (#1211), so it is no start that would hold the repo either.
        var recorded = state.Legs()
            .Select(l => l is { State: LegState.Flying, Worker: { } legWorker, Wait: null }
                ? new Start(l, legWorker, l.Flight, AdmissionRole.Worker, l.Model ?? settings.Model(RoleModels.Worker), l.StartedAt)
                : null)
            .OfType<Start>()
            .Concat(state.Flights()
                .Select(f => f.Review is { State: ReviewState.Reviewing, Reviewer: { } reviewer } review
                    ? new Start(f, reviewer, f.Code, AdmissionRole.Reviewer, settings.ReviewerModel(ReviewDepth.Standard), review.StartedAt)
                    : null)
                .OfType<Start>());
        var allStarts = _starts.Values.Concat(recorded).Where(s => ignoring?.Contains(s.Label) != true).ToArray();
        var starts = allStarts.Where(s => !Listed(s)).ToArray();
        var sessions = counted.Select(c => new FleetSession(machine, c.Row.Name, c.Row.Model) { Identity = FleetAdmission.IdentityOf(RoleOf(c.Row), c.Row.Flight), Note = c.Note, Role = RoleOf(c.Row) })
            .Concat(starts.Select(s => new FleetSession(machine, s.Label, s.Model) { Identity = FleetAdmission.IdentityOf(s.Role, s.Flight), Role = s.Role })).ToArray();
        // The live reading the job queue takes too (one source of free memory), not the sampled machine row.
        var free = FreeMemory();
        if (localOnly)
        {
            return new AdmissionInput(sessions, [], settings.OpusCap, settings.OneFlightPerRepo) { ReviewLimit = settings.ReviewLimit, FreeMemory = free, MemoryFloor = SessionMemoryFloor };
        }
        var flights = state.Flights().Select(f =>
        {
            // One rule for what holds the repo (#1521): a session whose step is over holds nothing. The start-window guard: a start out is read
            // from allStarts, listed or not, because LegCommander.Launching keeps it (Slots.Begin ... Slots.End) until its callback has recorded
            // the step (PutLeg Flying, PutFlight Review Reviewing) under the same lock, so a session listed before the callback still holds.
            // allStarts is wider than the start window: every recorded Flying leg with a worker and every Reviewing review holds too, listed or not,
            // so a crashed worker's Flying leg or a dead reviewer's Reviewing row holds the repo until the node clears it (that is the Done-when:
            // a Flying leg holds), where a listed but finished row holds nothing.
            var (phase, byPlannerOnly) = AdmissionPhases.Read(f, live.Where(s => string.Equals(s.Flight, f.Code, StringComparison.OrdinalIgnoreCase)), state.Legs(f.Code),
                allStarts.Where(s => string.Equals(s.Flight, f.Code, StringComparison.OrdinalIgnoreCase)).Select(s => s.Role), string.Equals(f.Code, asking, StringComparison.OrdinalIgnoreCase));
            var waits = f.Connections.Select(c => new FlightWait(machine, c, WaitKind.Connection))
                .Concat(f.PeerConnections.Select(c => new FlightWait(c.Node, c.Code, WaitKind.PeerConnection)))
                .Concat(f.PackageWaits.Select(w => new FlightWait(machine, w.Producer, WaitKind.Package)));
            if (f.FoldedInto is { } into)
            {
                waits = waits.Append(new FlightWait(machine, into, WaitKind.Fold));
            }
            return new FleetFlight(machine, f.Code, f.Repo, phase) { Waits = [.. waits], Priority = IsPriority(f), Level = LevelOf(f), Place = QueueOrder.LiveRank(f.QueuePlace, LevelOf(f)), Given = f.QueuePlace?.Given == true, Since = f.CreatedAt, ReviewNext = AdmissionPhases.ReviewNext(f, state.Legs(f.Code)), ByPlannerOnly = byPlannerOnly };
        }).Concat(FleetAdmission.FlightsOf(view)).ToArray();
        var (cap, onePerRepo) = Fleet.Settings(view, settings);
        return new AdmissionInput(sessions, flights, cap, onePerRepo) { ReviewLimit = settings.ReviewLimit, FreeMemory = free, MemoryFloor = SessionMemoryFloor };
    }

    /// <summary>
    /// What an Idle session has pending that still holds its slot, said as <c>idle, leg wait</c>; null when it has nothing, and then it holds no
    /// slot. See <see cref="Pending"/>: a session waiting on a person or a job holds none (a woken one resumes without admission).
    /// </summary>
    private static string? PendingWork(SessionRow session, JobRow[] jobs, CardRow[] cards, LegRow[] legs) => Pending(session, jobs, cards, legs).Holds;

    /// <summary>
    /// Splits an Idle session's pending work in two. <c>Holds</c> keeps its slot: no first turn yet, a job result not yet told (the node wakes it
    /// now) and a leg wait. <c>Waiting</c> is a session waiting on a person (an open card it asked, or one for the owner about its flight or leg,
    /// which covers a planner whose plan is filed and whose planned card waits) or on a job of its own queued or running: it holds no slot, and a
    /// woken session resumes without admission. The two are not mutually exclusive in the data, but <c>Holds</c> wins.
    /// </summary>
    private static (string? Holds, string? Waiting) Pending(SessionRow session, JobRow[] jobs, CardRow[] cards, LegRow[] legs)
    {
        // A session the node just started has taken no first turn: it holds the slot it was admitted for.
        if (session is { ContextTokens: 0, LastResponseAt: null, Gone: false })
        {
            return ("idle, no first turn yet", null);
        }
        // The owner is matched as JobRunner.WakeTarget does: by the row's id, session id or an earlier session id (a continuation, #560).
        bool Owns(string? owner) => owner is not null && (string.Equals(owner, session.Id, StringComparison.Ordinal) || string.Equals(owner, session.SessionId, StringComparison.Ordinal)
            || session.EarlierSessionIds?.Contains(owner) == true);
        // A job that ended but whose owner the node has not told yet: the node wakes the owner with its result, so it holds its slot until then.
        if (jobs.FirstOrDefault(j => !j.Told && j.State is not (JobState.Queued or JobState.Running) && j.Kind != JobKind.Check && Owns(j.Owner)) is { } ended)
        {
            return ($"idle, job {ended.Id} result to tell", null);
        }
        if (session.Flight is not null && session.Leg is not null
            && legs.Any(l => l.Wait is not null && string.Equals(l.Flight, session.Flight, StringComparison.OrdinalIgnoreCase) && string.Equals(l.Name, session.Leg, StringComparison.OrdinalIgnoreCase)))
        {
            return ("idle, leg wait", null);
        }
        if (jobs.FirstOrDefault(j => j.State is JobState.Queued or JobState.Running && Owns(j.Owner)) is { } job)
        {
            return (null, $"idle, job {job.Id} {(job.State == JobState.Queued ? "queued" : "running")}");
        }
        var subjects = session.Flight is null ? [] : session.Leg is null ? new[] { $"flight/{session.Flight}" } : [$"flight/{session.Flight}", $"flight/{session.Flight}/{session.Leg}"];
        var card = cards.FirstOrDefault(c => c.State == CardState.Open
            && (string.Equals(c.AskedBy, session.Name, StringComparison.OrdinalIgnoreCase) || c.AlsoAskedBy.Contains(session.Name, StringComparer.OrdinalIgnoreCase)
                || c.Bin is CardBin.Ring or CardBin.ForYou && subjects.Contains(c.Subject, StringComparer.OrdinalIgnoreCase)));
        return card is not null ? (null, $"idle, card {card.Id} open") : (null, null);
    }

    /// <summary>
    /// The Idle Opus sessions that wait on a person or a job and so hold no slot, as <c>label (note)</c>, for the status line. Only Opus ones are
    /// listed: the line says "not counted" against the Opus cap, and a Sonnet or Haiku session never counted, so naming it would explain nothing.
    /// </summary>
    private string[] WaitingOnPerson()
    {
        var jobs = state.Jobs();
        var cards = state.Cards(openOnly: true);
        var legs = state.Legs();
        return [.. state.Sessions().Where(s => !s.Archived && s.Role is SessionRole.Worker or SessionRole.Reviewer or SessionRole.Planner && s.State == SessionState.Idle
                && Admission.IsOpus(s.Model))
            .Select(s => (Row: s, Pending: Pending(s, jobs, cards, legs))).Where(p => p.Pending.Holds is null && p.Pending.Waiting is not null)
            .Select(p => $"{p.Row.Name} ({p.Pending.Waiting})")];
    }

    private static AdmissionRole RoleOf(SessionRole role) => role switch
    {
        SessionRole.Planner => AdmissionRole.Planner,
        SessionRole.Reviewer => AdmissionRole.Reviewer,
        _ => AdmissionRole.Worker,
    };

    private static AdmissionRole RoleOf(SessionRow row) => IsFixer(row) ? AdmissionRole.Fixer : RoleOf(row.Role);

    // A PR fixer: the session the node starts to make a review's changes. A row stored before the Fixer role is ad hoc with a PR fix start.
    internal static bool IsFixer(SessionRow row) =>
        row.Role == SessionRole.Fixer || row.Role == SessionRole.AdHoc && row.StartReason == SessionStartReasons.PrFix;

    /// <summary>The free memory a session start needs (#912): a claude session and its build take 0.5 to 1 GB, so under 1.5 GB nothing starts.</summary>
    public long SessionMemoryFloor { get; set; } = 1536L * 1024 * 1024;

    /// <summary>The machine's free memory now, as the job queue reads it; a test swaps it.</summary>
    public Func<long?> FreeMemory { get; init; } = () => MachineFreeMemory();

    /// <summary>
    /// Where a gate given no <see cref="FreeMemory"/> of its own reads the machine's free memory: <see cref="MachineMemory.Available"/>.
    /// The test assembly sets it to read nothing (null: no memory wait), so a unit test of a start never waits on the memory of the
    /// machine it runs on; a test of the memory wait gives its gate or its input the free memory it means.
    /// </summary>
    internal static Func<long?> MachineFreeMemory { get; set; } = MachineMemory.Available;

    /// <summary>
    /// Whether a session of <paramref name="role"/> on <paramref name="model"/> may start now for <paramref name="flight"/> (null for a bare PR's, named by
    /// <paramref name="subject"/>). The peers' flights and settings count, and an Opus start takes its slot on the node that keeps the count; a node
    /// that cannot reach that one admits by its own count and says <c>peers not counted</c>.
    /// </summary>
    public AdmissionDecision Ask(AdmissionRole role, string? model, FlightRow? flight, IReadOnlySet<string>? ignoring = null, string? subject = null)
    {
        var view = Fleet.Current();
        var input = Input(flight?.Code, ignoring, view);
        var decision = Admission.Decide(input, new AdmissionRequest(role, model, machine, flight?.Code));
        var note = FleetAdmission.Note(view);
        if (decision is AdmissionDecision.Wait)
        {
            return Noted(decision, note, view.NotCountedNames);
        }
        // Peers known but silent still count through the leases they hold here, until those expire.
        if (view.Known > 0 && input.OpusCap > 0 && Admission.IsOpus(model))
        {
            var identity = flight is null ? "pr:" + (subject ?? role.ToString().ToLowerInvariant()) : FleetAdmission.IdentityOf(role, flight.Code);
            var label = $"{flight?.Code ?? subject ?? "pr"} {role.ToString().ToLowerInvariant()}";
            var force = flight is not null && input.Flights.FirstOrDefault(f => f.Code.Equals(flight.Code, StringComparison.OrdinalIgnoreCase) && f.Node.Equals(machine, StringComparison.OrdinalIgnoreCase))?.Priority == true;
            AdmissionDecision.Wait? refused = null;
            if (Fleet.IsOwner(view))
            {
                refused = (Fleet.Claim(machine, identity, label, model, input.OpusCap, [.. input.Sessions.Where(s => s.Node.Equals(machine, StringComparison.OrdinalIgnoreCase))], force) as AdmissionDecision.Wait);
            }
            else if (Fleet.OwnerPeer(view) is { } owner)
            {
                try
                {
                    refused = Fleet.SendClaim(owner, identity, label, model, role, flight?.Code, force);
                }
                catch (Exception ex) when (FleetAdmission.Unreachable(ex))
                {
                    // The keeper cannot be asked: this node's own count stands, and says so.
                    Fleet.Forget();
                    var unreached = $"{owner.Name} (did not answer: {FirstLine(ex.Message)})";
                    note = note is null ? $"peers not counted: {unreached}" : $"{note}; {unreached}";
                }
            }
            if (refused is not null)
            {
                return Noted(refused, note, view.NotCountedNames);
            }
        }
        return Noted(decision, note, view.NotCountedNames);
    }

    /// <summary>
    /// An ask that only looks: the decision of <see cref="Admission.Decide"/> on the node's input, as <see cref="Ask"/> reads it, with no Opus claim,
    /// no lease and no card. A wait it gives is the wait a full ask would give from the same state; an admit is no promise, since the start asks in full.
    /// </summary>
    public AdmissionDecision Look(AdmissionRole role, string? model, FlightRow flight, IReadOnlySet<string>? ignoring = null)
    {
        var view = Fleet.Current();
        var decision = Admission.Decide(Input(flight.Code, ignoring, view), new AdmissionRequest(role, model, machine, flight.Code));
        return Noted(decision, FleetAdmission.Note(view), view.NotCountedNames);
    }

    private static string FirstLine(string text) => text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "no reason given";

    // A wait carries the note only when it is behind a peer the note names (a silent node's lease holds the slot): a wait for a repo a flight here
    // holds, or for memory, waits whatever the silent peer would say, and the note on it only repeats a node being off on every queued line.
    private static AdmissionDecision Noted(AdmissionDecision decision, string? note, IReadOnlyList<string> silent) => note is null ? decision : decision switch
    {
        AdmissionDecision.Wait wait when Concerns(wait, silent) => wait with { Why = $"{wait.Why}; {note}" }, // Behind passes on unchanged
        AdmissionDecision.Wait => decision,
        AdmissionDecision.Admit admit => admit with { Note = note },
        _ => decision,
    };

    // Whether the wait's Why or Behind names one of the silent peers, by its grant key or its machine prefix (a lease label says 'on DE1' for a grant keyed 'DE1.local:47731').
    internal static bool Concerns(AdmissionDecision.Wait wait, IReadOnlyList<string> silent)
    {
        var said = $"{wait.Why} {wait.Behind}";
        return silent.Any(name => System.Text.RegularExpressions.Regex.IsMatch(said, $@"(?<![\w.-]){System.Text.RegularExpressions.Regex.Escape(name)}(?![\w-])", System.Text.RegularExpressions.RegexOptions.IgnoreCase));
    }

    /// <summary>Reads the peers and tells the node that keeps the Opus count which Opus sessions this node has now, so a session that ended frees its slot and a live one renews its lease.</summary>
    public async Task SweepAsync(CancellationToken cancellationToken)
    {
        var view = await Fleet.RefreshAsync(cancellationToken);
        PublishState();
        var opus = OwnSessions().Where(s => !s.Meta && Admission.IsOpus(s.Model)).ToArray();
        if (Fleet.IsOwner(view))
        {
            // The keeper's own slots (taken for starts that were out) are what it runs now: one whose session ended is freed.
            Fleet.Sync(machine, opus.Select(s => (s.Identity.Length > 0 ? s.Identity : s.Label, s.Label, s.Model)));
            return;
        }
        if (Fleet.OwnerPeer(view) is not { } owner)
        {
            return;
        }
        try
        {
            await Task.Run(() => Fleet.SendSync(owner, opus), cancellationToken);
        }
        catch (Exception ex) when (FleetAdmission.Unreachable(ex) && !cancellationToken.IsCancellationRequested)
        {
            Fleet.Forget();
        }
    }

    /// <summary>
    /// Puts what the clients show of the admission on the snapshot: the Opus sessions counted (this node's, and the leases of the other nodes when it
    /// keeps the count), the cap, the priority flights and whether peers were left out. Called on the sweep; a count that did not change adds no delta.
    /// </summary>
    public void PublishState()
    {
        var view = Fleet.Cached;
        var (cap, onePerRepo) = Fleet.Settings(view, models());
        var own = OwnSessions().Where(s => !s.Meta && Admission.IsOpus(s.Model)).Select(s => s.Note is null ? s.Label : $"{s.Label} ({s.Note})");
        var leased = Fleet.IsOwner(view)
            ? Fleet.Leases().Where(l => !l.Node.Equals(machine, StringComparison.OrdinalIgnoreCase) && Admission.IsOpus(l.Model)).Select(l => $"{l.Label} on {l.Node}")
            : [];
        var counted = own.Concat(leased).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        state.PutAdmission(new AdmissionRow
        {
            OpusCount = counted.Length,
            OpusCap = cap,
            OneFlightPerRepo = onePerRepo,
            Counted = counted,
            Priority = [.. state.Flights().Where(f => f.State != FlightState.Landed && IsPriority(f)).Select(f => f.Code).Order(StringComparer.Ordinal)],
            PeersNotCounted = FleetAdmission.Note(view),
            PeersAway = [.. view.Away],
            WaitingOnPerson = WaitingOnPerson(),
            PeerWaiters = PeerWaiters(view),
        });
    }

    // The peers' flights that wait for one of this node's, directly or through others, as the snapshot carries them (AdmissionRow.PeerWaiters):
    // the fleet's flights as admission itself reads them, with a wait on this node named by the empty node.
    private PeerWaiter[] PeerWaiters(FleetAdmission.View view)
    {
        var rest = FleetAdmission.FlightsOf(view).Where(f => f.Phase != AdmissionPhase.Landed).ToList();
        var reached = state.Flights().Where(f => f.State != FlightState.Landed).Select(f => Admission.KeyOf(machine, f.Code)).ToHashSet(StringComparer.Ordinal);
        var waiting = new List<FleetFlight>();
        while (rest.Where(f => f.Waits.Any(w => reached.Contains(Admission.KeyOf(w.Node, w.Code)))).ToList() is { Count: > 0 } next)
        {
            waiting.AddRange(next);
            reached.UnionWith(next.Select(f => f.Key));
            rest.RemoveAll(next.Contains);
        }
        return [.. waiting.OrderBy(f => f.Key, StringComparer.Ordinal).Select(f => new PeerWaiter
        {
            Node = f.Node, Code = f.Code, Level = f.Level, Rank = f.Place, Given = f.Given, ReviewNext = f.ReviewNext, Since = f.Since,
            Waits = [.. f.Waits.Select(w => new QueueWait(w.Node.Equals(machine, StringComparison.OrdinalIgnoreCase) ? "" : w.Node, w.Code))],
        })];
    }

    /// <summary>What this node publishes of its admission: its settings, the sessions it counts and, when it keeps the count, the leases.</summary>
    public (int OpusCap, bool OneFlightPerRepo, string[] Counted, AdmissionLease[] Leases) Publish()
    {
        var settings = models();
        return (settings.OpusCap, settings.OneFlightPerRepo, [.. OwnSessions().Where(s => !s.Meta).Select(s => $"{s.Label} ({s.Model ?? "default"})")], Fleet.Leases());
    }

    /// <summary>
    /// Sends a setting that is held once for the fleet (<c>opus-cap</c>, <c>one-flight-per-repo</c>) to the node that keeps it. Returns what to tell the
    /// person about where it is held; null when this node knows no peer.
    /// </summary>
    public string? PushSetting(string key, string[] values)
    {
        var view = Fleet.Current();
        if (view.Peers.Count == 0)
        {
            return FleetAdmission.Note(view) is { } unreached ? $"held on this node alone; {unreached}" : null;
        }
        if (Fleet.IsOwner(view))
        {
            return "this node holds it for the fleet";
        }
        if (Fleet.OwnerPeer(view) is not { } owner)
        {
            return "the fleet's owner is not among the peers this node reached, so the setting stays on this node";
        }
        try
        {
            var result = Fleet.SendSetting(owner, key, values);
            return result.Ok ? $"sent to {owner.Name}, which holds it for the fleet" : $"{owner.Name} refused it: {result.Error}";
        }
        catch (Exception ex) when (FleetAdmission.Unreachable(ex))
        {
            Fleet.Forget();
            return $"saved here only: {owner.Name} holds it for the fleet and did not answer ({FirstLine(ex.Message)})";
        }
    }

    /// <summary>One peer's answer to a fleet value sent to it.</summary>
    /// <param name="Outcome">What happened: sent, refused or unreachable.</param>
    public sealed record FleetSent(string Node, FleetSendOutcome Outcome, string? Why = null)
    {
        public override string ToString() => Outcome switch
        {
            FleetSendOutcome.Sent => $"{Node}: sent",
            FleetSendOutcome.Refused => $"{Node}: refused ({Why})",
            _ => Why is null ? Node : $"{Node}: did not answer ({Why})",
        };
    }

    public enum FleetSendOutcome { Sent, Refused, Unreachable }

    /// <summary>
    /// Sends a role range set for the fleet to every peer the fleet view reaches (not only the keeper of the count): each saves it as its fleet
    /// layer and does not send it on. Peers known but silent are named as unreachable. <paramref name="values"/> empty clears the fleet's value.
    /// </summary>
    public IReadOnlyList<FleetSent> PushFleet(string key, string[] values)
    {
        var view = Fleet.Current();
        var sent = new List<FleetSent>();
        foreach (var peer in view.Peers)
        {
            try
            {
                var result = Fleet.SendSetting(peer, key, ["--fleet", .. values]);
                sent.Add(result.Ok ? new FleetSent(peer.Name, FleetSendOutcome.Sent) : new FleetSent(peer.Name, FleetSendOutcome.Refused, result.Error));
            }
            catch (Exception ex) when (FleetAdmission.Unreachable(ex))
            {
                Fleet.Forget();
                sent.Add(new FleetSent(peer.Name, FleetSendOutcome.Unreachable, FirstLine(ex.Message)));
            }
        }
        // Peers the read could not reach already say why, as <c>host (did not answer: ...)</c>.
        sent.AddRange(view.NotCounted.Select(n => new FleetSent(n, FleetSendOutcome.Unreachable)));
        sent.AddRange(view.Away.Select(a => new FleetSent(a, FleetSendOutcome.Unreachable)));
        return sent;
    }

    /// <summary>The reachable nodes whose effective range for <paramref name="role"/> differs from the fleet's, each as name and value, and the fleet's own value (null when none is set).</summary>
    public (SettingDeviation[] Deviations, string? FleetValue) DeviationsOf(string role)
    {
        var mine = models();
        var fleet = mine.FleetRange(role)?.ToString();
        if (fleet is null)
        {
            return ([], null);
        }
        var list = new List<SettingDeviation>();
        var here = mine.Range(role).ToString();
        if (here != fleet)
        {
            list.Add(new SettingDeviation(machine, here));
        }
        foreach (var peer in Fleet.Cached.Peers)
        {
            if (peer.Info.Ranges?.FirstOrDefault(r => r.Role == role) is { } r && r.Range != fleet)
            {
                list.Add(new SettingDeviation(peer.Name, r.Range));
            }
        }
        return ([.. list], fleet);
    }

    /// <summary>Answers a fleet admission verb sent by another node: a claim, a renewal list or a setting.</summary>
    public CommandResult Handle(CommandRequest command)
    {
        var args = command.Args ?? [];
        string? error = null;
        switch (command.Verb)
        {
            case Verbs.AdmissionClaim when args.Length >= 5:
                var decision = Fleet.Claim(args[0], args[1], args[2], args[3].Length > 0 ? args[3] : null, models().OpusCap, [.. OwnSessions().Where(s => !s.Meta)], force: args.Length > 6 && args[6] == "force");
                error = decision is AdmissionDecision.Wait refused ? refused.Why + (refused.Behind is { Length: > 0 } who ? FleetAdmission.BehindMarker + who : "") : null;
                break;
            case Verbs.AdmissionSync when args.Length >= 1:
                Fleet.Sync(args[0], args.Skip(1).Select(a => a.Split('|')).Where(p => p.Length >= 2).Select(p => (p[0], p[1], p.Length > 2 && p[2].Length > 0 ? p[2] : null)));
                break;
            case Verbs.AdmissionSetting when args.Length >= 2 && (args[0] is NodeSettings.OpusCapKey or NodeSettings.OneFlightPerRepoKey || NodeSettings.IsLayeredKey(args[0])):
                // A peer may only set the fleet layer of a role range, never this node's own range.
                error = NodeSettings.IsLayeredKey(args[0]) && !args.Skip(1).Contains("--fleet", StringComparer.OrdinalIgnoreCase)
                    ? $"a peer may only set the fleet layer of {args[0]}; send it with --fleet"
                    : SettingApplier is null ? "this node cannot apply settings" : SettingApplier(args);
                break;
            default:
                error = $"{command.Verb} is not understood as sent";
                break;
        }
        return state.Complete(command, error);
    }

    /// <summary>The codes in the order admission lets them go.</summary>
    public IReadOnlyList<string> Order(IEnumerable<string> codes) => Admission.Order(Input(), machine, codes);

    /// <summary>Raises the cycle card once per text: it said the flight was admitted to break a wait, and naming both flights.</summary>
    public void SayCycle(string subject, string text)
    {
        if (_said.TryAdd(text, 0))
        {
            state.RaiseCard(CardBin.Handled, CycleKind, subject, text);
        }
    }

    /// <summary>Lets a cycle card be said again (the cycle is over).</summary>
    public void Forget() => _said.Clear();
}
