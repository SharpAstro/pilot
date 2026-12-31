using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>What starts an investigator run (PIL1285).</summary>
public enum InvestigationTrigger
{
    /// <summary>A find-the-cause task (<see cref="CardKinds.RepeatTask"/>): the same card or failure came a second time.</summary>
    Repeat,

    /// <summary>A flight in the air past the stale bound (<see cref="StaleSection"/>).</summary>
    Stale,

    /// <summary>A card on its way to the ring: it waits in Handled (open, silent), until the run's outcome.</summary>
    Ring,

    /// <summary>The digest: a run reads it and may file or act.</summary>
    Digest,
}

/// <summary>What became of a trigger.</summary>
public enum InvestigationStart
{
    /// <summary>A run was started on the subject.</summary>
    Started,

    /// <summary>A run on the same subject was live: the trigger joined it.</summary>
    Joined,

    /// <summary>The per-day bound was reached: a held card rings saying so, any other trigger rings one bound card.</summary>
    Bound,

    /// <summary>The start gate holds starts (the 5-hour window, an outage): a held card rings saying so, any other trigger is taken again later.</summary>
    Held,

    /// <summary>The switch is off: nothing is started.</summary>
    Off,

    /// <summary>
    /// As many runs as may run at once are live (<see cref="Investigator.MostAtOnce"/>): a look's trigger is taken again at a later look,
    /// so a backlog starts one after another as runs end, and a held card rings saying so (#1411).
    /// </summary>
    Busy,

    /// <summary>The subject is a flight held for an unblocker that has not landed (#1721): no run, and the card that waited is quieted with the unblocker named.</summary>
    Quiet,
}

/// <summary>One live investigator run: its subject, the session, what triggered it, the evidence it was given and the cards it holds back from the ring.</summary>
public sealed class InvestigationRun
{
    /// <summary>The subject's key: a flight code (<c>PIL12</c>), a card id (<c>c2737</c>) or <c>digest</c>.</summary>
    public required string Key { get; init; }

    /// <summary>What the subject is as a target (<c>flight/PIL12</c>, <c>card/c2737</c> or <c>card/PIL12c3</c>, <c>node</c>): where its Handled line and decision go.</summary>
    public required string Target { get; init; }

    /// <summary>The session's name, <c>&lt;machine&gt;-investigate-&lt;subject&gt;</c>.</summary>
    public required string Name { get; init; }

    /// <summary>The session's job id once it started; null while it starts.</summary>
    public string? Job { get; set; }

    public required DateTimeOffset StartedAt { get; init; }

    public List<InvestigationTrigger> Triggers { get; } = [];

    public List<string> Evidence { get; } = [];

    /// <summary>The cards on their way to the ring that wait for this run's outcome.</summary>
    public List<string> Held { get; } = [];

    /// <summary>The cards this run's session flagged for the person, held until it ends (<see cref="CardRow.Held"/>, #2220).</summary>
    public List<string> Flagged { get; } = [];
}

/// <summary>
/// Autopilot's thinking tier (PIL1285, the second comment of #1285): the node starts an investigator, a short Opus session with the
/// evidence in its brief, on a find-the-cause task, a flight past its stale bound, a card about to ring the person, and the digest. A run
/// ends with exactly one outcome, reported back by <see cref="Verbs.Investigated"/>: an issue plus a flight, an action recorded with its
/// reason, or one ring to the person that says what was tried and what is needed. Each outcome is a Handled line and a decision by
/// <see cref="DecisionByKinds"/> <c>investigator</c>, and the node ends the session through its own path. With the switch on, a card
/// bound for the ring waits in Handled, silent, until a run decides it (<see cref="Holds"/>); with it off nothing here runs and every ring is as before.
/// One run per subject at a time (a second trigger joins it), under the <see cref="StartGate"/> and <see cref="RoleModels.AutopilotInvestigations"/> a local day.
/// </summary>
public sealed partial class Investigator(NodeState state, IWorkerLauncher workers, RoleModels models, StartGate gate, FailureLedger failures, TimeProvider time)
{
    /// <summary>The Handled line an outcome leaves.</summary>
    public const string HandledKind = "investigation";

    /// <summary>The one ring of a run whose subject has no held card (a stale flight, a repeat, the digest).</summary>
    public const string RingKind = "investigator-ring";

    /// <summary>The one ring that says the per-day bound is reached, for a trigger with no card of its own to ring.</summary>
    public const string BoundKind = "investigator-bound";

    /// <summary>The Handled card the start gate raises while it holds an investigator's start.</summary>
    public const string GateKind = "investigator-held";

    /// <summary>The decision's kind and its <see cref="DecisionRow.ByKind"/>.</summary>
    public const string DecisionKind = "investigation";
    public const string By = "investigator";

    /// <summary>The three endings, as <see cref="Verbs.Investigated"/> takes them.</summary>
    public const string IssueOutcome = "issue";
    public const string ActionOutcome = "action";
    public const string RingOutcome = "ring";
    public static readonly IReadOnlyList<string> Outcomes = [IssueOutcome, ActionOutcome, RingOutcome];

    /// <summary>The outcome a card closes with once a run decided it needs nothing of the person.</summary>
    public const string QuietOutcome = "Not a ring (investigator)";

    /// <summary>What a card's detail starts with once a run decided it needs nothing of the person.</summary>
    public const string QuietPrefix = "Not a ring (investigator): ";

    /// <summary>What a nothing-to-plan card's detail starts with once a run left it with the person (#2167): the run's words follow.</summary>
    public const string LeftPrefix = "Left for you (investigator): ";

    /// <summary>What a ringing card's detail starts with: the run's words.</summary>
    public const string TriedPrefix = "What was tried and what is needed (investigator): ";

    /// <summary>The Handled line of a run that started: it counts toward the day's bound, and its <c>seen:</c> lines are the triggers it took, kept past a restart.</summary>
    public const string StartKind = "investigation-start";

    /// <summary>The Handled line of a trigger that joined a live run, with its <c>seen:</c> line.</summary>
    public const string JoinKind = "investigation-join";

    /// <summary>
    /// The Handled line of an allowance (PIL1480): the person let the node start more investigator runs on one local day. Its detail carries
    /// an <c>allow: yyyy-MM-dd N</c> line, which a restart reads back, so the day's allowance outlives the node.
    /// </summary>
    public const string AllowanceKind = "investigation-allowance";

    private const string SeenLead = "seen: ";
    private const string AllowLead = "allow: ";

    /// <summary>
    /// The words put in front of the detail of a card waiting for an investigator. They mark the card as held, so a node that restarted
    /// while a run was live still finds it and rings it (<see cref="Look"/>); a decision takes them off. They are looked for anywhere in
    /// the detail, not only at its start: a card on a flight the owner holds gets the hold's words in front of them (#771).
    /// </summary>
    public const string HeldLead = "Held for an investigator (it rings only if one decides it must): ";

    /// <summary>How long a held card may wait with no run holding it before a look rings it (a card just raised is between its raise and its hold).</summary>
    private static readonly TimeSpan HeldGrace = TimeSpan.FromMinutes(2);

    /// <summary>Whether a card's detail carries <see cref="HeldLead"/>, wherever it sits.</summary>
    public static bool IsHeld(string? detail) => detail is not null && detail.Contains(HeldLead, StringComparison.Ordinal);

    /// <summary>The detail without <see cref="HeldLead"/>, wherever it sits.</summary>
    public static string Unheld(string? detail)
    {
        if (detail is null)
        {
            return "";
        }
        var at = detail.IndexOf(HeldLead, StringComparison.Ordinal);
        return at < 0 ? detail : detail[..at] + detail[(at + HeldLead.Length)..];
    }

    /// <summary>The machine's code, lower case, that starts every session name.</summary>
    public string Machine { get; init; } = "node";

    /// <summary>Whether the switch is on.</summary>
    public Func<bool> On { get; set; } = () => models.Autopilot;

    /// <summary>The checkout a run of a flight's subject starts in (its repo's main checkout); with null, or for a subject of no flight, <see cref="DefaultFolder"/>.</summary>
    public Func<string, string?>? RepoOf { get; set; }

    /// <summary>Holds a flight's leg (<c>PIL9/parser</c>) for an unblocker flight (<see cref="LegCommander.HoldForUnblockerAsync"/>); null where there is none.</summary>
    public Func<string, string, CancellationToken, Task<string?>>? HoldForUnblocker { get; set; }

    /// <summary>Where a run about no flight starts (the watchtower's folder on a node).</summary>
    public string DefaultFolder { get; init; } = ".";

    /// <summary>The pilot command a brief writes its commands with.</summary>
    public string Pilot { get; init; } = "pilot";

    /// <summary>How long a run may go without an outcome before the node ends it and rings what it held.</summary>
    public TimeSpan RunFor { get; init; } = TimeSpan.FromMinutes(45);

    /// <summary>
    /// The most runs live at once (#1411): turning autopilot on over a day's backlog found nine repeat pairs at one look and started eight
    /// Opus investigators in two seconds, which held the node's process starts for 3 to 10 s each and spent the GraphQL budget.
    /// </summary>
    public int MostAtOnce { get; init; } = 2;

    /// <summary>Where a start, an outcome and a fall back are noted; null notes none.</summary>
    public Action<string>? Log { get; set; }

    private readonly Lock _lock = new();
    private readonly Dictionary<string, InvestigationRun> _runs = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<DateTimeOffset> _starts = [];
    private readonly Dictionary<DateOnly, int> _allowed = [];
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
    private readonly List<Task> _running = [];
    private bool _seeded;
    private bool _recovered;
    private readonly HashSet<string> _stopped = new(StringComparer.Ordinal);

    /// <summary>The live runs.</summary>
    public IReadOnlyList<InvestigationRun> Runs
    {
        get
        {
            lock (_lock)
            {
                Seed();
                return [.. _runs.Values];
            }
        }
    }

    /// <summary>Completes when every start begun so far has been made.</summary>
    public Task SettledAsync()
    {
        lock (_lock)
        {
            return Task.WhenAll(_running);
        }
    }

    /// <summary>The runs started this local day.</summary>
    public int StartedToday
    {
        get
        {
            var today = Day(time.GetUtcNow());
            lock (_lock)
            {
                Seed();
                return _starts.Count(s => Day(s) == today);
            }
        }
    }

    // What an earlier node left (its start and join lines) is what this one knows of the day's starts and the triggers taken: a restart
    // neither starts the day's count again from 0 nor takes a find-the-cause task or a stale flight a second time. Called with the lock held.
    private void Seed()
    {
        if (_seeded)
        {
            return;
        }
        _seeded = true;
        foreach (var card in state.Cards().Where(c => c.Kind is StartKind or JoinKind or AllowanceKind))
        {
            if (card.Kind == StartKind)
            {
                _starts.Add(card.At);
            }
            if (card.Kind == AllowanceKind)
            {
                foreach (var line in (card.Detail ?? "").Split('\n').Where(l => l.StartsWith(AllowLead, StringComparison.Ordinal)))
                {
                    var parts = line[AllowLead.Length..].Trim().Split(' ');
                    if (parts.Length == 2
                        && DateOnly.TryParseExact(parts[0], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
                        && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var more))
                    {
                        _allowed[day] = _allowed.GetValueOrDefault(day) + more;
                    }
                }
            }
            foreach (var line in (card.Detail ?? "").Split('\n').Where(l => l.StartsWith(SeenLead, StringComparison.Ordinal)))
            {
                _seen.Add(line[SeenLead.Length..].Trim());
            }
        }
        Recover();
    }

    /// <summary>The runs the node may start this local day: <c>autopilot-investigations</c> plus what the person allowed for today (it lapses at local midnight).</summary>
    public int BoundToday
    {
        get
        {
            var today = Day(time.GetUtcNow());
            lock (_lock)
            {
                Seed();
                return models.AutopilotInvestigations + _allowed.GetValueOrDefault(today);
            }
        }
    }

    /// <summary>
    /// Lets the node start <paramref name="more"/> runs past the setting on <paramref name="forDay"/> (today when null), kept as a Handled line so
    /// a restart keeps it. A day other than today records nothing (an earlier one is over, a later one is not today's to allow). The setting is left as it is. Answers what happened.
    /// </summary>
    public string Allow(int more, DateOnly? forDay, string? who)
    {
        var today = Day(time.GetUtcNow());
        var day = forDay ?? today;
        if (day < today)
        {
            return $"{day:yyyy-MM-dd} is over and the bound has room again, so nothing was recorded";
        }
        if (day > today)
        {
            return $"{day:yyyy-MM-dd} is a later day than today ({today:yyyy-MM-dd}): an allowance is for the rest of today only, so nothing was recorded";
        }
        lock (_lock)
        {
            Seed();
            _allowed[day] = _allowed.GetValueOrDefault(day) + more;
            var bound = models.AutopilotInvestigations + _allowed[day];
            state.RaiseCard(CardBin.Handled, AllowanceKind, Verbs.NodeTarget, $"{who ?? "someone"} allowed {more} more investigator runs on {day:yyyy-MM-dd}",
                $"{AllowLead}{day:yyyy-MM-dd} {more.ToString(CultureInfo.InvariantCulture)}\nThe bound is {bound} runs for the rest of that local day; the setting is unchanged.");
            Log?.Invoke($"investigator: {more} more runs allowed on {day:yyyy-MM-dd} by {who}, the day's bound is {bound}");
            return $"{more} more investigator runs are allowed for the rest of {day:yyyy-MM-dd} (the bound is {bound} today); the autopilot-investigations setting is unchanged";
        }
    }

    private const string StartedOn = " started on ";

    // Reads back the title Begin writes ("An investigator of {key} started on {trigger}"); keep the two in step.
    private static string? KeyOfStartTitle(string title)
    {
        const string lead = "An investigator of ";
        var at = title.IndexOf(StartedOn, StringComparison.Ordinal);
        return title.StartsWith(lead, StringComparison.Ordinal) && at > lead.Length ? title[lead.Length..at] : null;
    }

    // A run live when the node restarted is taken up again from what is stored: its start line (key, target, triggers, time), its live
    // session row (job) and the cards held for it. Called with the lock held, at the first access and at every look: a session that was
    // still starting when the node went down shows up later. A live session whose outcome was already in is ended once; a session no start
    // line names is left alone, since the node ends only what it started.
    private void Recover()
    {
        var sessions = state.Sessions();
        if (!sessions.Any(s => s.Role == SessionRole.Investigator && SessionPick.IsLive(s)))
        {
            return;
        }
        var cards = state.Cards().OrderBy(c => c.At).ThenBy(c => c.Id, Comparer<string>.Create(CardIds.CompareWithinShape)).ToArray();
        var newest = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < cards.Length; i++)
        {
            if (cards[i].Kind == StartKind && KeyOfStartTitle(cards[i].Title) is { } key)
            {
                newest[key] = i;
            }
        }
        foreach (var (key, at) in newest)
        {
            var start = cards[at];
            var name = NameOf(key);
            if (_runs.ContainsKey(key) || SessionPick.ByName(sessions.Where(s => s.Role == SessionRole.Investigator), name) is not { } row || !SessionPick.IsLive(row) || _stopped.Contains(row.Id))
            {
                continue;
            }
            var decided = false;
            var triggers = new List<InvestigationTrigger>();
            var title = start.Title[(start.Title.IndexOf(StartedOn, StringComparison.Ordinal) + StartedOn.Length)..];
            if (Enum.TryParse<InvestigationTrigger>(title, out var first))
            {
                triggers.Add(first);
            }
            for (var i = at + 1; i < cards.Length; i++)
            {
                var c = cards[i];
                if (c.Subject != start.Subject)
                {
                    continue;
                }
                if (c.Kind == HandledKind)
                {
                    decided = true;
                }
                else if (c.Kind == JoinKind && c.Title.StartsWith("A ", StringComparison.Ordinal) && c.Title.Split(' ') is [_, var word, "trigger", ..] && Enum.TryParse<InvestigationTrigger>(word, out var joined))
                {
                    triggers.Add(joined);
                }
            }
            if (decided)
            {
                _stopped.Add(row.Id);
                Log?.Invoke($"investigator: {name} ({row.Id}) is live with its outcome already in, ending it");
                _running.RemoveAll(t => t.IsCompleted);
                _running.Add(StopAsync(row.Id, $"{SessionEndReasons.Investigated}: its outcome was in before the node restarted"));
                continue;
            }
            var run = new InvestigationRun { Key = key, Target = start.Subject, Name = name, StartedAt = start.At, Job = row.Id };
            run.Triggers.AddRange(triggers);
            foreach (var card in state.Cards(openOnly: true).Where(c => c.Bin == CardBin.Handled && IsHeld(c.Detail) && string.Equals(SubjectOf(c.Subject, c.Id).Key, key, StringComparison.OrdinalIgnoreCase)))
            {
                run.Held.Add(card.Id);
            }
            run.Flagged.AddRange(state.Cards(openOnly: true).Where(c => c.Held?.By == CardHeld.Investigator && c.RaisedBy?.Name == name && c.At >= start.At).Select(c => c.Id));
            _runs[key] = run;
            Log?.Invoke($"investigator: {name} ({row.Id}) adopted after a restart");
        }
    }

    /// <summary>Notes the card <paramref name="id"/>, raised held by <paramref name="run"/>'s session, on the run; one whose run has ended meanwhile is shown at once.</summary>
    public void Flag(InvestigationRun run, string id)
    {
        lock (_lock)
        {
            if (_runs.TryGetValue(run.Key, out var live) && ReferenceEquals(live, run))
            {
                if (!run.Flagged.Contains(id))
                {
                    run.Flagged.Add(id);
                }
                return;
            }
        }
        Show(id, "its investigator had ended");
    }

    /// <summary>What checks a held card's fact before it is shown (pilot #2220); null shows it as it is.</summary>
    public CardSettler? Settler { get; set; }

    private void Show(string id, string why)
    {
        if (Settler is { } settler)
        {
            settler.ShowHeld(id, why);
        }
        else
        {
            state.ShowHeldCard(id, why);
        }
    }

    // The run's flagged cards that are still held.
    private List<CardRow> FlaggedOf(InvestigationRun run)
    {
        string[] ids;
        lock (_lock)
        {
            ids = [.. run.Flagged];
        }
        return [.. state.Cards(openOnly: true).Where(c => c.Held is not null && ids.Contains(c.Id)).OrderBy(c => c.At)];
    }

    private void ShowFlagged(InvestigationRun run, string why)
    {
        foreach (var card in FlaggedOf(run))
        {
            Show(card.Id, why);
        }
    }

    private DateOnly Day(DateTimeOffset at) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(at, time.LocalTimeZone).DateTime);

    /// <summary>
    /// Whether a card of <paramref name="kind"/> raised to ring waits for an investigator instead (<see cref="NodeState.RaiseCard"/>): with the
    /// switch on and a bound above 0, every ring but the investigator's own, what a session asks the person directly, and the code of a pairing or a
    /// remote device's request, which are good for a few minutes only.
    /// </summary>
    public bool Holds(string kind, IReadOnlyList<CardChoice>? choices) =>
        On() && models.AutopilotInvestigations > 0
        && kind is not (RingKind or BoundKind or Watchtower.AskKind or CardKinds.SessionAsk or CardKinds.AssistantAsk or CardKinds.PairAsked or CardKinds.PairReply or CardKinds.PairCode or CardKinds.RemoteAsk);

    /// <summary>A card just filed in Handled on its way to the ring: one run decides whether it rings; past the bound or held by the gate it rings now, saying why.</summary>
    public void Hold(CardRow card)
    {
        var (key, target) = SubjectOf(card.Subject, card.Id);
        var detail = Unheld(card.Detail);
        var evidence = $"Card {card.Id} ({card.Kind}) about {card.Subject}, raised {Stamp(card.At)} to ring: {card.Title}"
            + (string.IsNullOrWhiteSpace(detail) ? "" : $"\n{detail.Trim()}")
            + (card.Choices.Length > 0 ? $"\nIt offers: {string.Join("; ", card.Choices.Select(c => $"{c.Label} ({c.Verb} {c.Target} {string.Join(' ', c.Args ?? [])})".Trim()))}" : "");
        var began = Begin(InvestigationTrigger.Ring, key, target, [evidence], card.Id);
        if (began is InvestigationStart.Bound)
        {
            // Node state, said once a day on the bound's own ring, not on every ring it lets through: nearly every ring of a day carried
            // the bound's line, and the watchtower and the person read it each time (#1441).
            RingCard(card.Id, null);
        }
        else if (began is InvestigationStart.Held or InvestigationStart.Off or InvestigationStart.Busy)
        {
            // A held start is only a Handled line, so its ring still says why; these are rare and pass, where the bound holds all day.
            var why = began switch
            {
                InvestigationStart.Held => "no investigator could start now (the start gate holds starts), so it rings as it would have",
                InvestigationStart.Busy => $"{MostAtOnce} investigators are running already, the most at once, so it rings as it would have",
                _ => "the switch is off, so it rings as it would have",
            };
            RingCard(card.Id, $"Rung without an investigation: {why}.");
        }
        SyncStatus();
    }

    /// <summary>
    /// Sets each flight's <see cref="FlightRow.InvestigatorHold"/> from the held cards that are open (PIL1699): the hold is the flight's status while
    /// an investigator works on it, and goes the moment the card is rung or settled, so the single source is the held card itself.
    /// </summary>
    private void SyncStatus()
    {
        var held = state.Cards(openOnly: true).Where(c => c.Bin == CardBin.Handled && IsHeld(c.Detail) && c.Subject.StartsWith(Verbs.FlightTargetPrefix, StringComparison.Ordinal))
            .GroupBy(c => SubjectOf(c.Subject, c.Id).Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.OrderBy(c => c.At).First().Title, StringComparer.OrdinalIgnoreCase);
        foreach (var flight in state.Flights())
        {
            var why = held.GetValueOrDefault(flight.Code);
            if (why != flight.InvestigatorHold)
            {
                state.UpdateFlight(flight.Code, f => f.InvestigatorHold == why ? null : f with { InvestigatorHold = why });
            }
        }
    }

    /// <summary>
    /// A trigger on <paramref name="key"/>: joins the live run on it, or starts one under the bound and the gate. <paramref name="held"/> is a
    /// card that waits for the outcome. Never throws for a start that fails: the held cards ring and say so.
    /// </summary>
    public InvestigationStart Begin(InvestigationTrigger trigger, string key, string target, IReadOnlyList<string> evidence, string? held = null, string? seen = null)
    {
        if (!On())
        {
            return InvestigationStart.Off;
        }
        // A flight held for an unblocker that has not landed is left alone (#1721): nothing is stuck that the unblocker does not settle.
        if (target.StartsWith(Verbs.FlightTargetPrefix, StringComparison.Ordinal) && LegCommander.UnblockerHeldFor(state, key) is { } unblocker)
        {
            Log?.Invoke($"investigator: {trigger} on {key} is quiet: it is held for {unblocker}");
            if (held is not null)
            {
                QuietCard(held, $"{key} is held for its unblocker {unblocker}, which has not landed; nothing is stuck until it does");
            }
            return InvestigationStart.Quiet;
        }
        InvestigationRun run;
        lock (_lock)
        {
            Seed();
            if (_runs.TryGetValue(key, out var live))
            {
                live.Triggers.Add(trigger);
                live.Evidence.AddRange(evidence);
                if (held is not null && !live.Held.Contains(held))
                {
                    live.Held.Add(held);
                }
                Log?.Invoke($"investigator: {trigger} on {key} joins {live.Name}");
                // Said as a line, so a restart knows the trigger was taken.
                state.RaiseCard(CardBin.Handled, JoinKind, target, $"A {trigger} trigger on {key} joined {live.Name}", SeenDetail($"{trigger} on {key} ({live.Name}).", seen));
                return InvestigationStart.Joined;
            }
            var today = Day(time.GetUtcNow());
            var bound = models.AutopilotInvestigations + _allowed.GetValueOrDefault(today);
            if (_starts.Count(s => Day(s) == today) >= bound)
            {
                Log?.Invoke($"investigator: {trigger} on {key} is past the bound of {bound} a day");
                // A held card past the bound rings with no word of it (#1441), so the bound's own card says it, once a day, for every trigger.
                CloseBoundOfEarlierDays(time.GetUtcNow());
                RingBound(trigger, key, target, bound);
                return InvestigationStart.Bound;
            }
            if (_runs.Count >= MostAtOnce)
            {
                Log?.Invoke($"investigator: {trigger} on {key} waits: {_runs.Count} runs are live, the most at once");
                return InvestigationStart.Busy;
            }
            if (gate.HoldBecause($"investigate {key}", models.StartLimit, models.WeekLimit, GateKind, target, $"An investigator of {key} waits to start", model: models.Model(RoleModels.Investigator)) is { } heldBy)
            {
                Log?.Invoke($"investigator: {trigger} on {key} held ({heldBy.Say})");
                return InvestigationStart.Held;
            }
            run = new InvestigationRun { Key = key, Target = target, Name = NameOf(key), StartedAt = time.GetUtcNow() };
            run.Triggers.Add(trigger);
            run.Evidence.AddRange(evidence);
            if (held is not null)
            {
                run.Held.Add(held);
            }
            _runs[key] = run;
            _starts.Add(run.StartedAt);
            state.RaiseCard(CardBin.Handled, StartKind, target, $"An investigator of {key} started on {trigger}", SeenDetail($"{run.Name} on {string.Join(", ", run.Triggers)}.", seen));
        }
        // Started outside the lock: a launcher that fails at once rings the held cards, which goes through the node's state.
        var start = StartAsync(run);
        lock (_lock)
        {
            _running.RemoveAll(t => t.IsCompleted);
            _running.Add(start);
        }
        return InvestigationStart.Started;
    }

    private static string SeenDetail(string said, string? seen) => seen is null ? said : $"{said}\n{SeenLead}{seen}";

    private async Task StartAsync(InvestigationRun run)
    {
        try
        {
            var flight = run.Target.StartsWith(Verbs.FlightTargetPrefix, StringComparison.Ordinal) ? run.Key : null;
            var folder = flight is not null && RepoOf?.Invoke(flight) is { Length: > 0 } repo ? repo : DefaultFolder;
            string[] evidence;
            lock (_lock)
            {
                evidence = [.. run.Evidence, .. Context(run)];
            }
            var brief = Briefs.Investigator(run.Name, run.Key, run.Target, run.Triggers, evidence, Pilot);
            var job = await workers.StartAsync(new WorkerStart(run.Name, folder, null, brief, models.Model(RoleModels.Investigator), models.Effort(RoleModels.Investigator),
                Reason: SessionStartReasons.Investigator), CancellationToken.None).ConfigureAwait(false);
            gate.Taken($"investigate {run.Key}");
            bool live;
            lock (_lock)
            {
                run.Job = job;
                live = _runs.TryGetValue(run.Key, out var current) && ReferenceEquals(current, run);
            }
            Log?.Invoke($"investigator: {run.Name} started ({job}) on {string.Join(", ", run.Triggers)}");
            if (!live)
            {
                // The run was released while its session was starting (the switch went off, the time ran out): nothing else would stop it.
                await StopAsync(job, $"{SessionEndReasons.Person}: the run ended while its session started").ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log?.Invoke($"investigator: {run.Name} could not start ({ex.Message})");
            End(run, null);
            foreach (var id in run.Held)
            {
                RingCard(id, $"Rung without an investigation: the investigator could not start ({ex.Message}).");
            }
            ShowFlagged(run, "the investigator could not start");
        }
    }

    /// <summary>What the node adds to a flight's evidence: its status lines, its legs, its open cards, its jobs and the failures the ledger holds for it.</summary>
    private IEnumerable<string> Context(InvestigationRun run)
    {
        if (!run.Target.StartsWith(Verbs.FlightTargetPrefix, StringComparison.Ordinal) || state.Flights().FirstOrDefault(f => string.Equals(f.Code, run.Key, StringComparison.OrdinalIgnoreCase)) is not { } flight)
        {
            yield break;
        }
        yield return $"Flight {flight.Code} ({flight.Repo}): {flight.State}{(flight.OnHold is { } hold ? $", on hold by {hold.By} ({hold.Reason})" : "")}{(flight.PullRequestUrl is { } url ? $", PR {url}" : "")}";
        foreach (var leg in state.Legs().Where(l => l.Flight == flight.Code).OrderBy(l => l.Order))
        {
            yield return $"Leg {leg.Name}: {leg.State}, {leg.GoArounds} go-around(s){(leg.Worker is { } worker ? $", worker {worker}" : "")}";
        }
        foreach (var card in state.Cards(openOnly: true).Where(c => c.Subject.StartsWith(Verbs.FlightTarget(flight.Code), StringComparison.Ordinal)).Take(10))
        {
            yield return $"Open card {card.Id} ({card.Kind}, {card.Bin}): {card.Title}";
        }
        foreach (var job in state.Jobs().Where(j => j.Flight == flight.Code).OrderByDescending(j => j.StartedAt).Take(8))
        {
            yield return $"Job {job.Id}: {job.State}{(job.ExitCode is { } code ? $" (exit {code})" : "")}, started {Stamp(job.StartedAt)}: {Cut(job.Command)}";
        }
        foreach (var failure in failures.All().Where(r => string.Equals(r.Flight, flight.Code, StringComparison.OrdinalIgnoreCase)).OrderByDescending(r => r.At).Take(8))
        {
            yield return $"Failure {failure.Signature} at {failure.Where} {Stamp(failure.At)}, head {failure.Head}, test {(failure.Test.Length > 0 ? failure.Test : "none")}: {Cut(failure.Message)}";
        }
    }

    /// <summary>
    /// The run's one outcome, from <paramref name="who"/> (the investigator's session name): recorded as a Handled line and a decision with the why,
    /// the held cards rung once (ring) or left in Handled with the reason, and the session ended by the node. Returns why it is refused, or null.
    /// </summary>
    public string? Outcome(string who, string subject, string outcome, string why) => Outcome(who, subject, outcome, why, null);

    /// <summary>
    /// <see cref="Outcome(string, string, string, string)"/> that first holds the subject's leg for an unblocker flight the why names (#1721), awaiting the
    /// hold rather than blocking on it. A refused outcome holds nothing.
    /// </summary>
    public async Task<string?> OutcomeAsync(string who, string subject, string outcome, string why, CancellationToken cancellationToken = default)
    {
        string? holdSaid = null;
        if (outcome == IssueOutcome && why.Trim().Length > 0 && Standing.NamesEvidence(why.Trim()))
        {
            InvestigationRun? run;
            lock (_lock)
            {
                Seed();
                run = _runs.Values.FirstOrDefault(r => string.Equals(r.Name, who, StringComparison.Ordinal))
                    ?? (_runs.TryGetValue(KeyOf(subject), out var bySubject) ? bySubject : null);
            }
            if (run is not null)
            {
                holdSaid = await HoldForNamedUnblockerAsync(run, why, cancellationToken);
            }
        }
        return Outcome(who, subject, outcome, why, holdSaid);
    }

    private string? Outcome(string who, string subject, string outcome, string why, string? holdSaid)
    {
        why = why.Trim();
        if (!Outcomes.Contains(outcome))
        {
            return $"{Verbs.Investigated} takes {string.Join(", ", Outcomes)}, not {outcome}";
        }
        if (why.Length == 0)
        {
            return outcome == RingOutcome
                ? $"{Verbs.Investigated} ring needs what was tried and what is needed: they are the ring's words"
                : $"{Verbs.Investigated} {outcome} needs why, naming the evidence";
        }
        var neededAsk = NeededOf(why);
        if (outcome == RingOutcome && neededAsk is null)
        {
            // The ask is the card's title (#1741): a ring that does not say what it asks would put boilerplate on the card's face.
            return $"{Verbs.Investigated} ring needs the one thing the person must do after \"Needed:\" (\"Tried: <what>. Needed: <the one action>.\"): it is the ring's title";
        }
        if (outcome != RingOutcome && !Standing.NamesEvidence(why))
        {
            return outcome == IssueOutcome
                ? $"{Verbs.Investigated} issue names the issue it filed (#123) and the flight it created in its why"
                : $"{Verbs.Investigated} action names the evidence it acted on (a job id such as j962, a card id, a commit, a run) in its why";
        }
        InvestigationRun? run;
        lock (_lock)
        {
            Seed();
            run = _runs.Values.FirstOrDefault(r => string.Equals(r.Name, who, StringComparison.Ordinal))
                ?? (_runs.TryGetValue(KeyOf(subject), out var bySubject) ? bySubject : null);
        }
        if (run is null)
        {
            return $"no investigation of {subject} is running: an outcome is reported once, by the run the node started";
        }
        var words = outcome switch
        {
            IssueOutcome => "filed an issue and a flight",
            ActionOutcome => "acted",
            _ => "rang the person",
        };
        // What the run flagged becomes part of its one line when it filed or acted (#2220): quoted there, closed, and taken out of the state.
        var flagged = outcome == RingOutcome ? [] : FlaggedOf(run);
        var quoted = string.Concat(flagged.Select(c => $"\n\nIt flagged ({c.Id}): {c.Title}" + (string.IsNullOrWhiteSpace(c.Detail) ? "" : $"\n{c.Detail.Trim()}")));
        var line = state.RaiseCard(CardBin.Handled, HandledKind, run.Target, $"The investigator of {run.Key} {words}", $"{why}\n{(holdSaid is null ? "" : holdSaid + "\n")}Triggered by: {string.Join(", ", run.Triggers.Distinct())} ({run.Name}).{quoted}");
        foreach (var card in flagged)
        {
            state.CloseCard(card.Id, $"in the investigator's line {line.Id}", "node");
        }
        state.ForgetQuotedCards([.. flagged.Select(c => c.Id)]);
        state.RecordDecision(run.Target, DecisionKind, $"What does {run.Key} need ({string.Join(", ", run.Triggers.Distinct())})?", [.. Outcomes], outcome, who, By, why);
        if (outcome == RingOutcome && neededAsk is { } asked)
        {
            // The ask is the face (#1741): a held card keeps its own title and says the ask as its first line; the run's own ring is titled by it.
            // The whole ask stays in the detail (TriedPrefix + why); the title and the held card's summary carry it clipped to MaxAsk.
            // The refusal above (NeededOf(why) is null) guarantees a ring has a Needed: ask here, so there is no fallback.
            var needed = ClipAsk(asked);
            ShowFlagged(run, "the investigator ended with a ring");
            var rung = run.Held.Count(id => RingCard(id, TriedPrefix + why, $"The investigator needs you to: {needed}"));
            if (rung == 0)
            {
                // One ring per decision: the subject has no card waiting, so the ring is the run's own. Only the person can do what it asks, so
                // its choice is not a hand-off that cannot do it but the word that it is done, which sends the watchtower back to the subject.
                // A PR the ask names is the title's link, so the title opens what is to be done.
                state.RaiseCard(CardBin.Ring, RingKind, run.Target, $"{run.Key} needs you: {needed}", TriedPrefix + why,
                    [new CardChoice { Label = DoneLabel, Verb = Verbs.Tell, Target = Verbs.WatchtowerTarget, Args = [$"The investigator's ring on {run.Key} is dealt with: I did what it asked ({Cut(needed)}). Take {run.Key} up again from there."] }],
                    link: PullRequestOf(asked) is { } pr ? $"https://github.com/{pr.Repo}/pull/{pr.Number}" : null,
                    summary: $"Only you can do this. Once it is done, the button sends the watchtower back to {run.Key}; what the investigator tried is in the detail.");
            }
        }
        else
        {
            foreach (var id in run.Held)
            {
                if (!LeaveWithThePerson(id, why))
                {
                    QuietCard(id, why);
                }
            }
            // A card the run closed itself (it recorded the wait for a fix PR) is in neither: the flight's hold goes here.
            SyncStatus();
        }
        End(run, $"{SessionEndReasons.Investigated}: {outcome}");
        Log?.Invoke($"investigator: {run.Name} ended with {outcome} ({Cut(why)})");
        return null;
    }

    // The issue outcome's why names a flight of this node made during the run (#1768): when it has no Unblocks yet and the subject has
    // a flying leg, the leg is held for it as --unblocks would have (#1721), but only (#1939) for a flight of the subject's own repo and a leg
    // that was started before the run with a worker that is stuck; a leg started again during the run, a working worker or another repo's flight holds nothing. A refusal is said in the Handled line and never refuses the outcome.
    private async Task<string?> HoldForNamedUnblockerAsync(InvestigationRun run, string why, CancellationToken cancellationToken)
    {
        if (HoldForUnblocker is not { } hold || !run.Target.StartsWith(Verbs.FlightTargetPrefix, StringComparison.Ordinal)
            || state.Flights().FirstOrDefault(f => string.Equals(f.Code, run.Key, StringComparison.OrdinalIgnoreCase)) is not { } subject
            || state.Legs(subject.Code).FirstOrDefault(l => l.State == LegState.Flying) is not { } leg)
        {
            return null;
        }
        var named = System.Text.RegularExpressions.Regex.Matches(why, "[A-Za-z0-9]+").Select(m => m.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var unblocker = state.Flights().FirstOrDefault(f => named.Contains(f.Code) && !string.Equals(f.Code, subject.Code, StringComparison.OrdinalIgnoreCase)
            && f.Unblocks is null && f.CreatedAt >= run.StartedAt && f.State != FlightState.Landed);
        if (unblocker is null)
        {
            return null;
        }
        var target = $"{subject.Code}/{leg.Name}";
        // #1939: the node holds on the words only when the two would wait on each other (#1721): a flight of the leg's own repo, and a leg stuck
        // since before the run. Anything else is held only by flight create --unblocks.
        if (!string.Equals(unblocker.Repo, subject.Repo, StringComparison.OrdinalIgnoreCase))
        {
            return $"Did not hold {target} for {unblocker.Code}: {unblocker.Code} is a fix in {unblocker.Repo}, not {subject.Repo}: only flight create --unblocks holds a leg for another repo";
        }
        if (leg.StartedAt is not { } startedAt)
        {
            return $"Did not hold {target} for {unblocker.Code}: the leg has no recorded start, so the node cannot tell it was stuck before this run";
        }
        if (startedAt >= run.StartedAt)
        {
            return $"Did not hold {target} for {unblocker.Code}: it was started again during this run";
        }
        if (leg.WorkerJob is { } workerJob
            && state.Sessions().FirstOrDefault(s => s.Id == workerJob) is { } workerRow && SessionPick.IsLive(workerRow)
            && workerRow.State == SessionState.Working && !string.Equals(workerRow.Reported, global::Pilot.Node.Sessions.ReportBook.Blocked, StringComparison.OrdinalIgnoreCase))
        {
            return $"Did not hold {target} for {unblocker.Code}: its worker is working";
        }
        try
        {
            var said = await hold(target, unblocker.Code, cancellationToken);
            return $"Held {target} for {unblocker.Code}: {said ?? "done"}";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return $"Did not hold {target} for {unblocker.Code}: {ex.Message}";
        }
    }

    // How long run has waited at asks of its session since it started, overlapping asks counted once.
    internal static TimeSpan WaitedAtAsks(InvestigationRun run, CardRow[] asked, DateTimeOffset now)
    {
        var waited = TimeSpan.Zero;
        var counted = run.StartedAt;
        foreach (var card in asked.Where(c => SessionAskCards.Parse(c.Subject)?.RowId == run.Job).OrderBy(c => c.At))
        {
            var from = card.At > counted ? card.At : counted;
            var to = card.ClosedAt ?? now;
            if (to > from)
            {
                waited += to - from;
                counted = to;
            }
        }
        return waited;
    }

    /// <summary>
    /// One look: runs past <see cref="RunFor"/> ended with their held cards rung, and the triggers taken: new find-the-cause tasks, flights past
    /// the stale bound, the open digest. Off, a live run's held cards ring as they would have and the run is ended.
    /// </summary>
    public void Look()
    {
        var now = time.GetUtcNow();
        CloseBoundOfEarlierDays(now);
        lock (_lock)
        {
            Seed();
            Recover();
        }
        if (!On())
        {
            foreach (var run in Runs)
            {
                Release(run, "the switch was turned off before it decided", SessionEndReasons.Person);
            }
            RingStranded(now, "the switch is off");
            SyncStatus();
            return;
        }
        // Time a run waited at an ask of its own is the person's, not the run's (#2243).
        var asked = state.Cards().Where(c => c.Kind == CardKinds.SessionAsk).ToArray();
        foreach (var run in Runs.Where(r => now - r.StartedAt - WaitedAtAsks(r, asked, now) >= RunFor))
        {
            Release(run, $"the investigator gave no outcome in {Waited.Coarse(RunFor)}", SessionEndReasons.InvestigatorTimedOut);
        }

        // A run whose session died while the node was down (or crashed) is released like a timeout, without a stop: the ledger closes the row.
        var sessions = state.Sessions();
        foreach (var run in Runs.Where(r => r.Job is not null))
        {
            // The run's own row by its job id: the name is reused by every run on the key, so an earlier run's ended row must not count.
            if (sessions.FirstOrDefault(s => s.Id == run.Job) is { } row && !SessionPick.IsLive(row))
            {
                Release(run, "its session ended without an outcome", SessionEndReasons.InvestigatorTimedOut, stop: false);
            }
        }

        RingStranded(now, null);
        SyncStatus();
        var cards = state.Cards();
        foreach (var task in cards.Where(c => c.Kind == CardKinds.RepeatTask && now - c.At < TimeSpan.FromDays(1)).OrderBy(c => c.At))
        {
            var (key, target) = SubjectOf(task.Subject, task.Id);
            Take($"repeat:{task.Id}", InvestigationTrigger.Repeat, key, target, $"Find-the-cause task {task.Id} raised {Stamp(task.At)}: {task.Title}\n{task.Detail}");
        }
        foreach (var item in StaleSection.Read(state, now, models.Stale).Where(i => i.Kind == StaleKind.Flight))
        {
            if (item.Flight is not { } staleFlight)
            {
                continue;
            }
            var since = (now - item.Age).ToUnixTimeSeconds() / 60;
            Take($"stale:{item.Flight}:{since}", InvestigationTrigger.Stale, staleFlight, Verbs.FlightTarget(staleFlight), $"Past the stale bound: {StaleSection.Line(item, state.Flights())}");
        }
        (HashSet<string> Items, List<string> Ids)? covered = null;
        foreach (var digest in cards.Where(c => c.Kind == Digest.Kind && c.State == CardState.Open))
        {
            var seen = $"digest:{digest.Id}";
            lock (_lock)
            {
                if (_seen.Contains(seen))
                {
                    continue;
                }
            }
            // A digest is taken only when it carries news (#1701): an item the last decided digest did not list.
            covered ??= CoveredByDecidedDigest(cards);
            var news = Digest.NewsItems(state, digest).Where(i => !covered.Value.Items.Contains(i)).ToList();
            if (news.Count == 0)
            {
                lock (_lock)
                {
                    _seen.Add(seen);
                }
                Log?.Invoke($"investigator: digest {digest.Id} carries no news against {(covered.Value.Ids.Count > 0 ? $"the decided digest {string.Join(", ", covered.Value.Ids)}" : "any decided digest (it lists nothing)")}, so no investigator is started");
                continue;
            }
            Take(seen, InvestigationTrigger.Digest, "digest", Verbs.NodeTarget, $"The digest {digest.Id}, raised {Stamp(digest.At)}: {digest.Title}\n{digest.Detail}");
        }
    }

    // The items the digest last decided by an investigator listed, read from the store so a restart keeps them: the newest decision on the
    // digest key, and the digests named by the seen lines of the start and join cards between that run's start and its decision. A run
    // released with no outcome made no decision, so it covers nothing.
    private (HashSet<string> Items, List<string> Ids) CoveredByDecidedDigest(IReadOnlyList<CardRow> cards)
    {
        var items = new HashSet<string>(StringComparer.Ordinal);
        var ids = new List<string>();
        var decided = state.Decisions()
            .Where(d => d.Kind == DecisionKind && d.ByKind == By && d.Subject == Verbs.NodeTarget && d.Question.StartsWith("What does digest need", StringComparison.Ordinal))
            .OrderByDescending(d => d.At).ThenByDescending(d => d.Seq).FirstOrDefault();
        if (decided is null)
        {
            return (items, ids);
        }
        var start = cards.Where(c => c.Kind == StartKind && c.Subject == Verbs.NodeTarget && c.At <= decided.At && KeyOfStartTitle(c.Title) == "digest")
            .OrderByDescending(c => c.At).FirstOrDefault();
        if (start is null)
        {
            return (items, ids);
        }
        foreach (var card in cards.Where(c => (c.Id == start.Id || (c.Kind == JoinKind && c.Subject == Verbs.NodeTarget && c.At >= start.At && c.At <= decided.At))))
        {
            foreach (var line in (card.Detail ?? "").Split('\n').Where(l => l.StartsWith(SeenLead + "digest:", StringComparison.Ordinal)))
            {
                var id = line[(SeenLead.Length + "digest:".Length)..].Trim();
                if (ids.Contains(id) || cards.FirstOrDefault(c => c.Id == id && c.Kind == Digest.Kind) is not { } digest)
                {
                    continue;
                }
                ids.Add(id);
                items.UnionWith(Digest.NewsItems(state, digest));
            }
        }
        return (items, ids);
    }

    // A card held for an investigator that no live run holds is stranded: its run died with the node (an update, a settings save) or
    // never began. The first look of a node rings what the last one left, saying so; a later look rings one that has waited past the
    // grace, which is more than the instant between a card's raise and its hold. Without this the person would never hear of it.
    private void RingStranded(DateTimeOffset now, string? why)
    {
        bool first;
        HashSet<string> holding;
        lock (_lock)
        {
            first = !_recovered;
            _recovered = true;
            holding = [.. _runs.Values.SelectMany(r => r.Held.Concat(r.Flagged))];
        }
        // A flag with no live run to decide it is shown (#2220), after the same grace.
        foreach (var card in state.Cards(openOnly: true).Where(c => c.Held?.By == CardHeld.Investigator && !holding.Contains(c.Id)))
        {
            if (first || now - card.At >= HeldGrace)
            {
                Show(card.Id, why ?? (first ? "the node restarted before the investigator ended" : "no investigator run holds it"));
            }
        }
        foreach (var card in state.Cards(openOnly: true).Where(c => c.Bin == CardBin.Handled && IsHeld(c.Detail) && !holding.Contains(c.Id)))
        {
            if (first || now - card.At >= HeldGrace)
            {
                RingCard(card.Id, $"Rung without an investigation: {why ?? (first ? "the node restarted before an investigator decided it" : "no investigator holds it")}.");
            }
        }
    }

    // A trigger the look found: taken once, unless the gate held it or as many runs as may run at once were live (it is taken again at a later look).
    private void Take(string seen, InvestigationTrigger trigger, string key, string target, string evidence)
    {
        lock (_lock)
        {
            Seed();
            if (_seen.Contains(seen))
            {
                return;
            }
        }
        if (Begin(trigger, key, target, [evidence], seen: seen) is InvestigationStart.Held or InvestigationStart.Off or InvestigationStart.Busy)
        {
            return;
        }
        lock (_lock)
        {
            _seen.Add(seen);
        }
    }

    private void Release(InvestigationRun run, string why, string reason, bool stop = true)
    {
        foreach (var id in run.Held)
        {
            RingCard(id, $"Rung without an investigation: {why}.");
        }
        ShowFlagged(run, why);
        state.RaiseCard(CardBin.Handled, HandledKind, run.Target, $"The investigator of {run.Key} ended with no outcome", $"{why} ({run.Name}); what it held rang as it would have.");
        End(run, stop ? $"{reason}: {why}" : null);
    }

    private void End(InvestigationRun run, string? reason)
    {
        lock (_lock)
        {
            if (_runs.TryGetValue(run.Key, out var live) && ReferenceEquals(live, run))
            {
                _runs.Remove(run.Key);
            }
        }
        if (reason is not null && run.Job is { } job)
        {
            lock (_lock)
            {
                _running.RemoveAll(t => t.IsCompleted);
                _running.Add(StopAsync(job, reason));
            }
        }
    }

    private async Task StopAsync(string job, string reason)
    {
        lock (_lock)
        {
            _stopped.Add(job);
        }
        // A session resumed as a copy runs as another job than its row id (pilot #1564): stop both, each in its own try.
        await Sessions.SessionJobs.StopQuietlyAsync(workers, state.Sessions(), job, reason, "node", CancellationToken.None,
            (stop, ex) => Log?.Invoke($"investigator: ending {stop} failed ({ex.Message})")).ConfigureAwait(false);
    }

    // Rings a held card once, with the words in front of its detail; false when it is closed, gone or rung already.
    // Rings a held card with its own detail, after the words that say why it rang unheld (none when its own card says that).
    private bool RingCard(string id, string? words, string? summary = null)
    {
        if (state.Cards(openOnly: true).FirstOrDefault(c => c.Id == id) is not { Bin: not CardBin.Ring } now)
        {
            return false;
        }
        var detail = Unheld(now.Detail);
        var text = words is null ? detail?.Trim() ?? "" : words + (string.IsNullOrWhiteSpace(detail) ? "" : "\n\n" + detail);
        state.UpdateCard(now.Id, now.Title, text, now.Choices, now.Link, summary: summary, bin: CardBin.Ring);
        SyncStatus();
        return true;
    }

    /// <summary>The run's own ring's one choice: the person did what it asks.</summary>
    public const string DoneLabel = "Mark it done";

    /// <summary>
    /// What a ring's words ask of the person: what follows the last <c>Needed:</c>, on one line and without its closing full stop; null when
    /// they name nothing after it. It is the ring's title (#1741).
    /// </summary>
    internal static string? NeededOf(string why)
    {
        var at = why.LastIndexOf("Needed:", StringComparison.OrdinalIgnoreCase);
        if (at < 0)
        {
            return null;
        }
        var needed = why[(at + "Needed:".Length)..].ReplaceLineEndings(" ").Trim().TrimEnd('.').Trim();
        return needed.Length == 0 ? null : needed;
    }

    /// <summary>The first PR <paramref name="needed"/> names, as <c>owner/repo#n</c> or a GitHub pull URL; null when it names none.</summary>
    internal static PrRef? PullRequestOf(string needed) =>
        PullRequestNames().Matches(needed).Select(m => PrRef.Parse(m.Value)).FirstOrDefault(pr => pr is not null);

    [GeneratedRegex(@"https?://github\.com/[A-Za-z0-9._-]+/[A-Za-z0-9._-]+/pull/\d+|[A-Za-z0-9._-]+/[A-Za-z0-9._-]+#\d+")]
    private static partial Regex PullRequestNames();

    // #2167: only the person can withdraw a flight, so the card of a nothing-to-plan report that still stands (no wait for a PR) is never
    // closed by a run that did something else: it moves to For you, which does not ring, with the run's words. False for every other card.
    private bool LeaveWithThePerson(string id, string why)
    {
        if (state.Cards(openOnly: true).FirstOrDefault(c => c.Id == id) is not { Bin: not CardBin.Ring, Kind: LegCommander.NothingToPlanKind } now
            || state.Flights().FirstOrDefault(f => Verbs.FlightTarget(f.Code) == now.Subject) is not { PlannerAsks: { NothingToPlan: true, Answer: null } } flight
            || FlightWaiting.WaitsForFixPr(flight))
        {
            return false;
        }
        var detail = Unheld(now.Detail);
        state.UpdateCard(now.Id, now.Title, LeftPrefix + why + (string.IsNullOrWhiteSpace(detail) ? "" : "\n\n" + detail), now.Choices, now.Link, bin: CardBin.ForYou);
        return true;
    }

    private void QuietCard(string id, string why)
    {
        if (state.Cards(openOnly: true).FirstOrDefault(c => c.Id == id) is not { Bin: not CardBin.Ring } now)
        {
            return;
        }
        var detail = Unheld(now.Detail);
        state.UpdateCard(now.Id, now.Title, QuietPrefix + why + (string.IsNullOrWhiteSpace(detail) ? "" : "\n\n" + detail), now.Choices, now.Link, bin: CardBin.Handled);
        // Nothing is asked of the person, so the card is a closed line in Handled, not an open card nobody answers (PIL1699).
        state.CloseCard(now.Id, QuietOutcome, "node");
        SyncStatus();
    }

    // The bound is a per-day cause: a card raised on an earlier local day closes once the day turns, so it neither keeps ringing
    // nor stands in (RaiseCard returns an open card of the same kind and subject) for the new day's ring.
    private void CloseBoundOfEarlierDays(DateTimeOffset now)
    {
        var today = Day(now);
        foreach (var card in state.CardsOf(BoundKind, Verbs.NodeTarget).Where(c => c.State == CardState.Open && Day(c.At) < today))
        {
            state.CloseCard(card.Id, "a new day: the bound has room again", "node");
        }
    }

    // The bound's one ring of the day, for a trigger with no card of its own; an open one is the same card (RaiseCard's own rule).
    private void RingBound(InvestigationTrigger trigger, string key, string target, int bound)
    {
        var today = Day(time.GetUtcNow());
        state.RaiseCard(CardBin.Ring, BoundKind, Verbs.NodeTarget, $"The investigator bound of {bound} runs a day is reached",
            $"No investigator was started for {trigger} on {key} ({target}): the node started {bound} today. The button allows twice as many for the rest of today only; the allowance lapses at midnight. "
            + $"mcp__pilot__settings ({NodeSettings.AutopilotInvestigationsKey} <n>) raises the bound for good. Or look at it yourself.",
            [new CardChoice { Label = "Allow twice as many today", Verb = Verbs.AllowInvestigations, Target = Verbs.NodeTarget, Args = [Math.Max(1, bound).ToString(CultureInfo.InvariantCulture), $"{today:yyyy-MM-dd}"] }],
            cause: $"{BoundKind} {today:yyyy-MM-dd}");
    }

    /// <summary>The key and the target of a subject: a flight's code for anything in a flight, else the card's id (or <paramref name="fallback"/>).</summary>
    public static (string Key, string Target) SubjectOf(string subject, string fallback)
    {
        if (subject.StartsWith(Verbs.FlightTargetPrefix, StringComparison.Ordinal))
        {
            var code = subject[Verbs.FlightTargetPrefix.Length..].Split('/')[0];
            if (code.Length > 0)
            {
                return (code, Verbs.FlightTarget(code));
            }
        }
        if (subject.StartsWith(Verbs.SessionTargetPrefix, StringComparison.Ordinal))
        {
            // A session's subject is the session, not the card: two cards on one session join one run (#1927). The key cannot be a card id or a flight code.
            var id = subject[Verbs.SessionTargetPrefix.Length..].Split('/')[0];
            if (id.Length > 0)
            {
                return (SessionKeyPrefix + id, Verbs.SessionTarget(id));
            }
        }
        return (fallback, Verbs.CardTarget(fallback));
    }

    private const string SessionKeyPrefix = "session-";

    private static string KeyOf(string subject) =>
        subject.StartsWith(Verbs.SessionTargetPrefix, StringComparison.Ordinal) && subject[Verbs.SessionTargetPrefix.Length..].Split('/')[0] is { Length: > 0 } sessionId
            ? SessionKeyPrefix + sessionId
            : subject.StartsWith(Verbs.FlightTargetPrefix, StringComparison.Ordinal) || subject.StartsWith(Verbs.CardTargetPrefix, StringComparison.Ordinal)
                ? subject[(subject.IndexOf('/') + 1)..].Split('/')[0]
                : subject;

    /// <summary>The session name of a run on <paramref name="key"/>: <c>&lt;machine&gt;-investigate-&lt;subject&gt;</c>, lower case.</summary>
    public string NameOf(string key) => $"{Machine.ToLowerInvariant()}-investigate-{Slug().Replace(key.ToLowerInvariant(), "-").Trim('-')}";

    [GeneratedRegex("[^a-z0-9._-]+", RegexOptions.CultureInvariant)]
    private static partial Regex Slug();

    private static string Stamp(DateTimeOffset at) => at.ToUniversalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " UTC";

    /// <summary>The longest ask a ring's title or a held card's summary carries; the detail holds the whole of it.</summary>
    internal const int MaxAsk = 120;

    /// <summary>An ask cut to <see cref="MaxAsk"/> characters at a word, with an ellipsis.</summary>
    internal static string ClipAsk(string ask)
    {
        if (ask.Length <= MaxAsk)
        {
            return ask;
        }
        var cut = ask[..(MaxAsk - 1)];
        var space = cut.LastIndexOf(' ');
        return (space > MaxAsk / 2 ? cut[..space] : cut).TrimEnd() + "…";
    }

    private static string Cut(string? text)
    {
        var line = (text ?? "").ReplaceLineEndings(" ").Trim();
        return line.Length <= 240 ? line : line[..240] + "...";
    }
}

/// <summary>Takes up the investigator's triggers and its runs out of time every minute (<see cref="Investigator.Look"/>).</summary>
public sealed class InvestigatorSweep(Investigator investigator) : BackgroundService
{
    public static readonly TimeSpan Every = TimeSpan.FromMinutes(1);

    /// <summary>The clock of the look's timer; a test moves it.</summary>
    public TimeProvider Time { get; init; } = TimeProvider.System;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Every, Time);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    investigator.Look();
                }
                catch (Exception ex) when (ex is not OutOfMemoryException && (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested))
                {
                    investigator.Log?.Invoke($"investigator: a look failed ({ex.Message})");
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }
}
