using Pilot.Contracts;

namespace Pilot.Ui;

/// <summary>One step of a leg's checklist, ticked or not.</summary>
internal sealed record StepLine(string Text, bool Done);

/// <summary>
/// One artifact a leg's sessions recorded, in words, with what opening it means: a web address opens the browser, a path opens the
/// file (its viewer) and its folder, on the machine it is on (<see cref="Artifact.MadeOn"/>).
/// </summary>
internal sealed record ArtifactLine(string Title, string Location, string Leg, string When, bool IsUrl, string? Folder, string? Attachment = null, string? AttachmentExt = null, string? MadeOn = null);

/// <summary>
/// One line of the flight's checklist, a leg at a glance: ticked when done, its state in words otherwise, its steps count, and
/// where its sub-task is in the tracker when it has one. <see cref="Leg"/> is the leg's name, which the block below it is found by.
/// </summary>
internal sealed record ChecklistLine(int Order, string Leg, bool Done, bool Failed, string State, string? StepsText, string? SubTaskUrl)
{
    /// <summary>The line's tick, a word of its own beside the state so a colour never says it alone: <c>[x]</c> done, <c>[!]</c> failed, <c>[ ]</c> otherwise.</summary>
    public string Mark => Done ? "[x]" : Failed ? "[!]" : "[ ]";

    /// <summary>The leg as the line names it (<c>2. render</c>).</summary>
    public string Title => $"{Order}. {Leg}";
}

/// <summary>
/// One session of a flight in words: its name, model and effort, state and, once it ended, how it ended and when. <see cref="Role"/>
/// is <c>worker</c>, <c>validator</c>, <c>planner</c> or <c>reviewer</c>.
/// </summary>
internal sealed record LegSessionLine(SessionRow Row, string Role, string Name, string Model, string State, string? Ended)
{
    public bool IsLive => Row.State is SessionState.Working or SessionState.Waiting or SessionState.Idle && !Row.Gone;

    public static LegSessionLine From(SessionRow row, string role, DateTimeOffset now)
    {
        var state = row.Gone && row.State is SessionState.Waiting or SessionState.Idle ? "gone" : row.State switch
        {
            SessionState.Working => "working",
            SessionState.Waiting => "waiting",
            SessionState.Idle => "idle",
            SessionState.Ended => "ended",
            _ => "failed",
        };
        string? ended = null;
        if (row.State is SessionState.Ended or SessionState.Failed)
        {
            var how = row.EndReason ?? row.EndedBecause ?? state;
            ended = row.EndedAt is { } at ? $"{how} {SessionLine.Ago(now - at)}" : how;
        }
        return new LegSessionLine(row, role, row.Name, SessionLine.ModelText(row.Model, row.Effort), state, ended);
    }

    /// <summary>The session as the dump writes it: <c>worker | name | Opus 5.5 · xhigh | working</c>, or its end in place of the state.</summary>
    public string ToDumpText() => $"{Role} | {Name} | {Model} | {Ended ?? State}";
}

/// <summary>One leg as the flight's page shows it, every field already in words.</summary>
internal sealed record LegDetail
{
    public required LegRow Row { get; init; }

    public required string Name { get; init; }

    public required int Order { get; init; }

    /// <summary>planned, holding (for a package, said in full by the report), flying, done, failed.</summary>
    public required string State { get; init; }

    /// <summary>Its go-arounds when it had any (<c>go-around 2</c>); null otherwise.</summary>
    public string? GoArounds { get; init; }

    /// <summary>The attempt and the model and effort its current worker started on, from the leg row (<c>redo 3, on Opus</c>); null before a worker starts.</summary>
    public string? Attempt { get; init; }

    /// <summary>When it started and finished and how long it took (<see cref="FlightEtas.LegTimes"/>); null before it starts.</summary>
    public string? Times { get; init; }

    public required string Goal { get; init; }

    public required string DoneWhen { get; init; }

    /// <summary>The command the node reruns to take the leg as done; null when the Done-when is judged by reading.</summary>
    public string? Check { get; init; }

    public required IReadOnlyList<StepLine> Steps { get; init; }

    /// <summary><c>2/3 steps</c>, or null for a leg with no checklist.</summary>
    public string? StepsText { get; init; }

    /// <summary>What the last finish or check said; null before there is one.</summary>
    public string? Report { get; init; }

    /// <summary>Each artifact at its latest, newest first.</summary>
    public required IReadOnlyList<ArtifactLine> Artifacts { get; init; }

    /// <summary>What a failed leg waits for (pilot #1718): each --package and chained follow-up of its flight in chain order, with a live state; null when the leg waits for nothing.</summary>
    public LegWaitsFor? Waits { get; init; }

    /// <summary>The side the leg's check ran on and why (<see cref="CheckSides"/>); null under a fixed max-jobs and before a check.</summary>
    public string? Side => CheckSides.Words(Row);

    /// <summary>The CI run's page when the check ran on CI and the run is found.</summary>
    public string? SideUrl => Row.CheckUrl;

    /// <summary>The redo (go-arounds) its current worker is on, and the model and effort of the current worker, as recorded on the row; null when none is.</summary>
    public static string? AttemptOf(LegRow leg) =>
        Verbs.AttemptOf(leg);

    /// <summary>The leg's current session: its worker row; null for a leg that never started.</summary>
    public LegSessionLine? Session { get; init; }

    /// <summary>The leg's other worker and validator sessions, newest first.</summary>
    public IReadOnlyList<LegSessionLine> Earlier { get; init; } = [];

    public static LegDetail From(LegRow leg, DateTimeOffset now, IReadOnlyList<SessionRow>? sessions = null)
    {
        var validatorLeg = leg.Name + "-validator";
        var mine = (sessions ?? [])
            .Where(s => s.Flight == leg.Flight && ((s.Leg == validatorLeg && s.Role != SessionRole.Planner) || (s.Leg == leg.Name && s.Role == SessionRole.Worker)))
            .ToList();
        var workers = mine.Where(s => s.Leg == leg.Name).ToList();
        var current = workers.FirstOrDefault(s => leg.WorkerJob is not null && s.Id == leg.WorkerJob)
            ?? workers.Where(s => s.State is SessionState.Working or SessionState.Waiting or SessionState.Idle && !s.Gone).OrderByDescending(s => s.StartedAt).FirstOrDefault();
        return Make(leg, now) with
        {
            Session = current is null ? null : LegSessionLine.From(current, "worker", now),
            Earlier = [.. mine.Where(s => s != current).OrderByDescending(s => s.StartedAt)
                .Select(s => LegSessionLine.From(s, s.Leg == validatorLeg ? "validator" : "worker", now))],
        };
    }

    private static LegDetail Make(LegRow leg, DateTimeOffset now) => new()
    {
        Row = leg,
        Name = leg.Name,
        Order = leg.Order,
        State = leg.PendingRound is not null ? FlightWaiting.LegState(leg) : leg.Hold is not null ? "holding" : leg.Recheck is { Outcome: null } && leg.State == LegState.Flying ? FlightWaiting.LegState(leg) : leg.Wait is { } wait && leg.State == LegState.Flying ? FlightWaiting.WaitText(wait) : leg.State.ToString().ToLowerInvariant(),
        GoArounds = leg.GoArounds > 0 ? $"go-around {leg.GoArounds}" : null,
        Attempt = AttemptOf(leg),
        Times = FlightEtas.LegTimes(leg, now),
        Goal = leg.Goal,
        DoneWhen = leg.DoneWhen,
        Check = string.IsNullOrWhiteSpace(leg.Check) ? null : leg.Check,
        Steps = [.. leg.Checklist.Select(i => new StepLine(i.Text, i.Done))],
        StepsText = leg.Checklist.Length == 0 ? null : $"{leg.Checklist.Count(i => i.Done)}/{leg.Checklist.Length} steps",
        Report = string.IsNullOrWhiteSpace(leg.Report) ? null : leg.Report.Trim(),
        Artifacts = Latest(leg, now),
    };

    /// <summary>
    /// A title recorded again replaces the earlier one on the node, so each is already at its latest; the newest of any
    /// that arrive twice is kept all the same, so a page never lists a title's old version beside its new one.
    /// </summary>
    private static IReadOnlyList<ArtifactLine> Latest(LegRow leg, DateTimeOffset now) =>
    [
        .. leg.Artifacts
            .GroupBy(a => a.Title, StringComparer.Ordinal)
            .Select(g => g.OrderByDescending(a => a.At).First())
            .OrderByDescending(a => a.At)
            .Select(a =>
            {
                var isUrl = WebLink.Of(a.Location) is not null;
                return new ArtifactLine(a.Title, a.Location, leg.Name, SessionLine.Ago(now - a.At), isUrl, isUrl ? null : FolderOf(a.Location), a.Attachment, a.AttachmentExt, a.MadeOn);
            }),
    ];

    private static string? FolderOf(string path)
    {
        // Split on both slash kinds by hand: the path comes from the node's machine, and Path.GetDirectoryName only
        // knows this OS's separators, so a Windows path would have no folder on Linux.
        var trimmed = path.TrimEnd('/', '\\');
        var cut = trimmed.LastIndexOfAny(['/', '\\']);
        return cut <= 0 ? null : trimmed[..cut];
    }
}

/// <summary>
/// A flight as its own page shows it: every leg in its order with its state, Done-when, checklist, go-arounds and the
/// artifacts its sessions recorded (each at its latest), what the flight's row has no room for in the Flights table.
/// </summary>
internal sealed record FlightDetail
{
    public required FlightLine Line { get; init; }

    public required IReadOnlyList<LegDetail> Legs { get; init; }

    /// <summary>The checklist the page leads with: one line per leg, in the flight's order, read from the legs so the two cannot disagree.</summary>
    public IReadOnlyList<ChecklistLine> Checklist =>
    [
        .. Legs.Select(l => new ChecklistLine(l.Order, l.Name, l.Row.State == LegState.Done, l.Row.IsFailed, l.State, l.StepsText,
            l.Row.SubTask is { Url: { Length: > 0 } url } ? url : null)),
    ];

    /// <summary>The work item's sub-tasks that are no leg's (a person added them in the tracker), as the node last read them; listed read-only.</summary>
    public IReadOnlyList<SubTaskItem> OtherSubTasks => Line.Row.OtherSubTasks ?? [];

    /// <summary>The node's copy of every image the legs recorded, each leg's in the leg's order; empty when there is none.</summary>
    public IReadOnlyList<AttachmentRef> Attachments =>
    [
        .. Legs.SelectMany(l => l.Artifacts
            .Select(a => a is { Attachment: { } id, AttachmentExt: { } ext } ? new AttachmentRef(id, Legs.Count > 1 ? $"{l.Name}: {a.Title}" : a.Title, ext, Line.Node) : null)
            .OfType<AttachmentRef>()),
    ];

    /// <summary>What the ledger says the flight has spent so far, per leg and round; null where the node has not told or the flight has spent nothing.</summary>
    public SpendFlightReport? Spend { get; init; }

    /// <summary>The decisions made on the flight, oldest first; empty when none was read or made.</summary>
    public IReadOnlyList<DecisionRow> Decisions { get; init; } = [];

    /// <summary>One line a decision: when, kind, the choice among the options, who and as what, then the reason.</summary>
    public static string DecisionText(DecisionRow d)
    {
        var options = d.Options.Length > 1 ? $" (of {string.Join(" / ", d.Options)})" : "";
        var reason = d.Reason.Length > 0 ? $": {d.Reason}" : "";
        return $"{d.At.ToUniversalTime().ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture)} {d.Kind}: {d.Choice}{options}, by {DecisionByKinds.Shown(d.By)} ({DecisionByKinds.Shown(d.ByKind)}){reason}";
    }

    /// <summary>The flight's own planner and reviewer sessions: live first, then ended, newest first.</summary>
    public IReadOnlyList<LegSessionLine> Sessions { get; init; } = [];

    public static FlightDetail From(FlightLine line, DateTimeOffset now, SpendFlightReport? spend = null, IReadOnlyList<DecisionRow>? decisions = null, IReadOnlyList<FlightLine>? flights = null) => new()
    {
        Line = line,
        Decisions = decisions is null ? [] : [.. decisions.OrderBy(d => d.At).ThenBy(d => d.Seq)],
        Sessions = [.. line.AllSessions
            .Where(s => s.Role is SessionRole.Planner or SessionRole.Reviewer)
            .Select(s => LegSessionLine.From(s, s.Role == SessionRole.Planner ? "planner" : "reviewer", now))
            .OrderByDescending(l => l.IsLive).ThenByDescending(l => l.Row.StartedAt)],
        Spend = spend is { Messages: > 0 } ? spend : null,
        Legs = [.. line.LegRows.OrderBy(l => l.Order).Select(l => LegDetail.From(l, now, line.AllSessions) with { Waits = LegWaitsFor.Of(l, line.Row, flights ?? [line]) })],
    };

    /// <summary>The page as a dump writes it, one line per leg, step and artifact.</summary>
    public string ToDump()
    {
        var lines = new List<string> { Line.ToDumpLine(), Line.OpenedText };
        if (Line.EtaFact is { } eta)
        {
            lines.Add(eta);
        }
        if (Checklist.Count > 0)
        {
            lines.Add($"checklist: {Checklist.Count(c => c.Done)}/{Checklist.Count} legs done");
            lines.AddRange(Checklist.Select(c => $"  {c.Mark} {c.Title} | {string.Join(" · ", new[] { c.State, c.StepsText }.OfType<string>())}{(c.SubTaskUrl is { } url ? $" | {url}" : "")}"));
        }
        if (Spend is { } spend)
        {
            lines.AddRange(SpendText.FlightLines(spend).Select(l => $"spend: {new string(' ', l.Indent * 2)}{l.Text}"));
        }
        lines.AddRange(Decisions.Select(d => $"decision: {DecisionText(d)}"));
        if (OtherSubTasks.Count > 0)
        {
            lines.Add("other sub-tasks:");
            lines.AddRange(OtherSubTasks.Select(s => $"  [{(s.Done ? "x" : " ")}] {s.Title}{(s.Url.Length > 0 ? $" | {s.Url}" : "")}"));
        }
        lines.AddRange(Sessions.Select(x => $"session: {x.ToDumpText()}"));
        foreach (var leg in Legs)
        {
            lines.Add($"{leg.Order}. {leg.Name} | {string.Join(" · ", new[] { leg.State, leg.StepsText, leg.GoArounds, leg.Attempt }.OfType<string>())}");
            if (leg.Times is { } times)
            {
                lines.Add($"   {times}");
            }
            lines.Add($"   goal: {leg.Goal}");
            lines.Add($"   done when: {leg.DoneWhen}");
            if (leg.Side is { } side)
            {
                lines.Add($"   check side: {side}{(leg.SideUrl is { } runUrl ? $" | {runUrl}" : "")}");
            }
            lines.AddRange(leg.Steps.Select(s => $"   [{(s.Done ? "x" : " ")}] {s.Text}"));
            if (leg.Session is { } current)
            {
                lines.Add($"   session: {current.ToDumpText()}");
            }
            lines.AddRange(leg.Earlier.Select(e => $"   earlier session: {e.ToDumpText()}"));
            lines.AddRange(leg.Artifacts.Select(a => $"   artifact {a.Title}: {a.Location}"));
        }
        return string.Join('\n', lines);
    }
}
