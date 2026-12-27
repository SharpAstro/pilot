using DIR.Lib;
using Pilot.Contracts;

namespace Pilot.Ui;

/// <summary>One flight as the Flights page shows it, every field already in words, as <see cref="SessionLine"/> is.</summary>
internal sealed record FlightLine
{
    public required FlightRow Row { get; init; }

    /// <summary>Its code, <c>TIA1611</c>.</summary>
    public required string Code { get; init; }

    /// <summary>Its title, or the issue when it has none.</summary>
    public required string Title { get; init; }

    /// <summary><c>tianwen #1611</c>.</summary>
    public required string Where { get; init; }

    /// <summary>The place's word in sentence case (#1891): Flying, In review, At the gate, Layover, Circling, On hold, Landed, Moved.</summary>
    public required string State { get; init; }

    /// <summary>The place, from <see cref="FlightPlaces.Of"/>; every colour and sort reads this, never the <see cref="State"/> text.</summary>
    public FlightPlace Place { get; init; } = FlightPlace.AtTheGate;

    /// <summary>The place's line: what is next, what it waits for, since when, and the whole reason; null on a line built by hand.</summary>
    public FlightPlaceLine? PlaceLine { get; init; }

    /// <summary>The place's word as a sentence has it, lower case (<c>was at the gate when DE1 last answered</c>).</summary>
    public string StateInSentence => FlightPlaces.Lower(Place);

    /// <summary>The place's one-sentence meaning, the first words of its hover.</summary>
    public string StateTip => FlightPlaces.Tooltip(Place);

    /// <summary><c>since 19:55</c> (with <c>, last asked 05:46</c>); null when not known. The word and this are the first line, so a cut never hides the time.</summary>
    public string? StateSince => PlaceLine?.SinceText;

    /// <summary>The word with its since, <c>Layover · since 19:55</c>: a state cell's first line.</summary>
    public string StateHead => StateSince is { } since ? $"{State} · {since}" : State;

    /// <summary>What is next and what it waits for, <c>repos-page is next, waiting for PIL1856 on SE1</c> (an owner's hold, a landing and a move say theirs); null otherwise. The whole line of the header is <see cref="StateLine"/>.</summary>
    public string? StateDetail { get; init; }

    /// <summary>The word with its since, then next and the wait, on one line, <c>Layover · since 19:55 · repos-page is next, waiting for PIL1856 on SE1</c>: the since is before the words a cut takes, so a cut never hides it (a card, a map note).</summary>
    public string StateOneLine => ShownDetail is { } detail ? $"{StateHead} · {detail}" : StateHead;

    /// <summary>The place whole, as the flight page's header says it: <c>Layover · repos-page is next, waiting for PIL1856 on SE1 (since 19:55)</c>.</summary>
    public string StateLine => PlaceLine is { } place && Place is not FlightPlace.Landed ? place.Header()
        : StateDetail is null ? State : $"{State} · {StateDetail}";

    /// <summary>The hover of a place: its meaning first, then the node's whole reason with its as-of when admission holds it, else the whole line.</summary>
    public string StateHover => $"{StateTip}\n{Queued ?? StateLine}";

    /// <summary>Why it waits for admission (<c>waiting for an Opus slot: 3 of 3 flying</c>); null while it waits for nothing. The whole reason, as <see cref="StateHover"/> says it; <see cref="StateDetail"/> has its short form.</summary>
    public string? Queued { get; init; }

    /// <summary>PIL1780: the node's own <see cref="QueuedFlight"/> entry for this flight (what <see cref="QueuedGroup"/> groups on); null while it waits for nothing.</summary>
    public QueuedFlight? QueuedEntry { get; init; }

    /// <summary>PIL1780: the place of <see cref="QueuedEntry"/> in its node's <see cref="QueuedFlight.Of"/> order, the order admission lets the flights go; -1 for none.</summary>
    public int QueuedIndex { get; init; } = -1;

    /// <summary>The level the flight ranks at in admission (<see cref="QueuedFlight.LevelOf"/>: the field's value, High for the label alone, else unset); its own level. Planned lists it in <see cref="Band"/>.</summary>
    public IssuePriority? Level { get; init; }

    /// <summary>The flight that waits for this one and so brought it forward in the admission order, <c>DOT392</c> or <c>DOT392 on SE1</c>; null when it goes on its own. Set on the Planned list's lines (<see cref="PlayRule.AdmissionOrder"/>).</summary>
    public string? PulledBy { get; init; }

    /// <summary>The level of <see cref="PulledBy"/>, which this flight goes at; read only with it, see <see cref="Band"/>.</summary>
    public IssuePriority? PulledLevel { get; init; }

    /// <summary>The level the flight goes at, and the band Planned lists it in: its own, or that of the flight that pulled it forward.</summary>
    public IssuePriority? Band => PulledBy is null ? Level : PulledLevel;

    /// <summary>Why it stands where it does, in words; null when nothing pulled it forward.</summary>
    public string? PulledWords => PulledBy is { } by ? $"goes before {by}, which waits for it" : null;

    /// <summary>The person's place of the flight inside <see cref="Level"/> while it counts (<see cref="QueueOrder.LiveRank"/>); null for none.</summary>
    public int? QueueRank { get; init; }

    /// <summary>Whether only the flight's review is left (<see cref="QueuedFlight.ReviewNext"/>).</summary>
    public bool ReviewNext { get; init; }

    /// <summary>The mark on a priority flight's row and page (<see cref="FlightMarks.PriorityMark"/>); null for any other flight.</summary>
    public string? PriorityMark { get; init; }

    /// <summary>The level of the issue's Priority field as a word (urgent, high, medium, low); null when unset or the repo has no field.</summary>
    public string? LevelMark { get; init; }

    /// <summary>What a row, card, page and queue line say: the level where there is one, else the priority mark.</summary>
    public string? ShownPriority => LevelMark ?? PriorityMark;

    /// <summary>The plane's branch.</summary>
    public required string Branch { get; init; }

    /// <summary>Its legs: <c>3 legs · 1 done · render flying</c>, or <c>no legs yet</c>.</summary>
    public string Legs { get; init; } = "no legs yet";

    /// <summary>Its legs themselves, in their order, for the selected flight's details.</summary>
    public IReadOnlyList<LegRow> LegRows { get; init; } = [];

    /// <summary>Its sessions: <c>2 sessions · 1 live</c>, or <c>no session</c>; <see cref="SessionsComing"/> for a landed flight while the history is coming.</summary>
    public required string Sessions { get; init; }

    /// <summary>What a landed flight's row says of its sessions while its node's history is coming (<see cref="FlightsScreen.Coming"/>).</summary>
    public const string SessionsComing = "sessions coming";

    /// <summary>
    /// The sessions working on it now, or waiting on you for it (its planner, a leg's worker or validator, its reviewer), the
    /// one to watch first. An idle one is not: a planner long done and a validator between runs keep their process, and
    /// listed they read as three sessions at it (PIL208's page, 2026-10-25).
    /// </summary>
    public IReadOnlyList<SessionRow> Working { get; init; } = [];

    /// <summary>Every session of the flight the node still knows, whatever its state or role (the flight page links its legs' sessions from these).</summary>
    public IReadOnlyList<SessionRow> AllSessions { get; init; } = [];

    /// <summary>The node it flies on, when the page merges several; null on a page of one node, this window's.</summary>
    public NodeMark? Node { get; init; }

    /// <summary>
    /// The name of the node this flight's row comes from while the window cannot reach that node (its last known row, which may
    /// be long out of date and cannot be commanded); null while the node answers. Set by <see cref="FleetPages.Merge"/> from the
    /// feed's own reachability, the state the Fleet page and the panel read (pilot #325).
    /// </summary>
    public string? Stale { get; init; }

    /// <summary>What the node says went stale about the flight (#736), the timeline and cause in a line; null while nothing is stale.</summary>
    /// A flight that landed, folded or moved is done, so a summary left on it is not shown (and no Ask the watchtower is offered).
    /// Its first line only: a summary attached before the leg's table of check runs moved to the brief carries the table after a
    /// line break, and the page showed it as a wall of text.
    public string? StaleSummary =>
        Row is { State: not FlightState.Landed, FoldedInto: null, MovedTo: null, StaleSummary: { Length: > 0 } summary } ? FirstLine(summary) : null;

    // A first line that ends in a colon introduced what followed it, so that last phrase goes with it ("…(card c1). Its check runs:").
    private static string FirstLine(string text)
    {
        if (text.IndexOfAny(['\r', '\n']) is not (var at and >= 0))
        {
            return text;
        }
        var first = text[..at].TrimEnd();
        return first.EndsWith(':') && first.LastIndexOf(". ", StringComparison.Ordinal) is var stop and > 0 ? first[..(stop + 1)] : first;
    }

    /// <summary>The node's last priority raise for a stale bound (<c>raised to high: open 19 h</c>), or why it could not be made; null before the first.</summary>
    public string? StaleRaise => Row.StaleRaises is { Length: > 0 } raises ? raises[^1].Note : null;

    /// <summary>
    /// The clock this line was built against. The age below is read from it, not from the snapshot: the page rebuilds its lines with
    /// each frame's clock, so an age ticks while the row does not change. Null for a line built without one.
    /// </summary>
    public DateTimeOffset? Now { get; init; }

    /// <summary>
    /// How long the flight has not really moved (<see cref="FlightRow.LastMovedAt"/> against <see cref="Now"/>); null when the node
    /// gave no last move (an older node) or the line has no clock. Never negative.
    /// </summary>
    public TimeSpan? Idle => Row.LastMovedAt is { } at && Now is { } now ? (now - at is { Ticks: >= 0 } span ? span : TimeSpan.Zero) : null;

    /// <summary>
    /// The short mark under a stale flight's code: <c>stale · no progress for 10 h · raised to high</c> (just <c>stale</c> when the node
    /// gave no last move). The age is <see cref="Waited.Coarse"/>, not <see cref="SessionLine.Ago"/> as the issue named: Ago says
    /// seconds, minutes and an "ago" (<c>10h 5m ago</c>), which reads wrongly in "no progress for ..." and ticks every second and minute,
    /// and it would drift from the number the node's digest and stale lines print for the same flight, which are <see cref="Waited.Coarse"/>
    /// too (whole hours under a day, no "ago"). One format, so they never disagree.
    /// </summary>
    public string? StaleWorkMark => StaleSummary is null ? null
        : string.Join(" · ", new[]
        {
            Idle is { } idle ? $"stale · no progress for {Waited.Coarse(idle)}" : "stale",
            Row.StaleRaises?.LastOrDefault(r => r.Level is not null) is { Level: { } level } ? $"raised to {IssuePriorities.Name(level).ToLowerInvariant()}" : null,
        }.OfType<string>());

    /// <summary>
    /// The one line Haiku wrote of what the flight is doing now (pilot #1854), one line whatever the node kept; the source every page that lists a flight or its
    /// plane reads. Null for a landed, folded, moved or on-hold flight (nothing works on it) and for a stale copy of a node that does not answer (the line is
    /// from before it went quiet), and for a line with no words.
    /// </summary>
    public string? Doing => Stale is null && Place is not (FlightPlace.OnHold or FlightPlace.Landed or FlightPlace.Moved) ? DoingOf(Row) : null;

    /// <summary>The whole line, then when it was written as a clock time, <c>written 14:05</c>, with the day before it when that was not today (not an age, so a row is not rebuilt each minute); null with <see cref="Doing"/>.</summary>
    public string? DoingTip => Doing is { } text ? TipOf(text, Row, Now) : null;

    /// <summary>The line of a flight's row alone (a worktree of the Repos page has no more): null for a landed, folded, moved or held flight, or one with no words.</summary>
    internal static string? DoingOf(FlightRow row) =>
        row is { State: not FlightState.Landed, FoldedInto: null, MovedTo: null, OnHold: null, Doing: { } doing } && doing.Text.ReplaceLineEndings(" ").Trim() is { Length: > 0 } text ? text : null;

    /// <summary><paramref name="text"/> and <c>written 14:05</c> on a line of its own, with the day when it is not that of <paramref name="now"/> (the time alone when null).</summary>
    internal static string? TipOf(string text, FlightRow row, DateTimeOffset? now) => row.Doing is { } doing
        ? $"{text}\nwritten {LocalWhen.Of(doing.At, now ?? doing.At)}" : null;

    /// <summary>The last thing that moved the flight with its local time, <c>last: review passed 12:09</c>; null when the node gave none.</summary>
    public string? LastMoveText => Row is { LastMovedAt: { } at, LastMove: { Length: > 0 } move }
        ? $"last: {move} {at.ToLocalTime().ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture)}" : null;

    /// <summary>The whole text of the stale mark on hover: the mark, the last move with its time, and the stale timeline, one to a line.</summary>
    public string? StaleWorkTip => StaleWorkMark is { } mark
        ? string.Join('\n', new[] { mark, LastMoveText, StaleSummary }.OfType<string>()) : null;

    /// <summary>
    /// How long a flight in the air has been still, for its detail page only (a table row stays clean): <c>last activity 25 m ago</c>,
    /// and for a stale flight the mark's words with the last move, <c>no progress for 10 h · last: review passed 12:09</c>. Null for a
    /// landed, folded or moved flight, or one with no last move.
    /// </summary>
    public string? ActivityText => Row is { State: not FlightState.Landed, FoldedInto: null, MovedTo: null } && Idle is { } idle
        ? StaleSummary is null ? $"last activity {Waited.Coarse(idle)} ago"
            : string.Join(" · ", new[] { $"no progress for {Waited.Coarse(idle)}", LastMoveText }.OfType<string>())
        : null;

    /// <summary>What says the row is a stale copy, <c>stale (DE1 unreachable)</c>, in words so colour never carries it alone; null while not stale.</summary>
    public string? StaleMark => Stale is { } node ? $"stale ({node} unreachable)" : null;

    /// <summary>
    /// What says the last attempt to move the flight to another node failed, in words so the red it is drawn in never carries it
    /// alone (#376); null while none failed. The reason is <see cref="MoveFailure"/>. A stale row keeps its stale mark and no red: it
    /// is the last row the node told, and says nothing of what it is doing now. A landed flight has none: there is nothing left to
    /// move, and no Retry move to press, so a failure a node left on it (before landings cleared it) is no band and no red row.
    /// </summary>
    public string? MoveMark => Row is { MoveFailure.Length: > 0, State: not FlightState.Landed } && Stale is null ? "move failed" : null;

    /// <summary>Why the move failed, as the node worded it (what happened, what to do); null when <see cref="MoveMark"/> is.</summary>
    public string? MoveFailure => MoveMark is null ? null : Row.MoveFailure;

    /// <summary>
    /// Where a flight was placed and why, then where another node handed it over from, in one line:
    /// <c>placed on DE1: needs data/star-removal; moved from SE1 after leg parser</c>. Null for a flight with neither.
    /// </summary>
    public string? Provenance => string.Join("; ", new[] { Row.Placement?.Text, Row.MovedFrom?.Text }.OfType<string>()) is { Length: > 0 } text ? text : null;

    /// <summary>
    /// The state's detail as a row's State column shows it (its stale mark is under its code): the move mark, then what holds the
    /// flight or when it landed, or where it came from when it has nothing else to say.
    /// </summary>
    public string? RowDetail => string.Join(" · ", new[] { MoveMark, StateDetail ?? Provenance }.OfType<string>()) is { Length: > 0 } detail ? detail : null;

    /// <summary>The state's detail as every page shows it: the stale mark first, then <see cref="RowDetail"/>.</summary>
    public string? ShownDetail => StaleMark is { } mark ? (RowDetail is null ? mark : $"{mark} · {RowDetail}") : RowDetail;

    /// <summary>When the flight was opened, <c>opened Sat 19 Dec 11:00</c>: the shared words of <see cref="FlightEtas.Opened"/>, said against this line's own clock.</summary>
    public string OpenedText => FlightEtas.Opened(Row, Now ?? Row.CreatedAt);

    /// <summary>The estimate of the flight's legs (#259) against this line's own <see cref="Now"/>, never the machine clock; null with no clock or no estimate.</summary>
    public FlightEta? Eta => Now is { } now ? FlightEtas.Of(Row, LegRows, now) : null;

    /// <summary>The ETA in a few words for a row's second line, <c>ETA 16:40</c> (minute resolution, so it changes at most once a minute); null when there is none.</summary>
    public string? EtaText => Eta is { } eta && Now is { } now ? $"ETA {LocalMoment.Of(eta.At, now)}" : null;

    /// <summary>The ETA with its basis, <c>ETA 16:40 · 2 of 4 legs done, about 48 m a leg; legs' own time only, not waits, review or merge</c>; null when there is none.</summary>
    public string? EtaLine => Eta is { } eta && Now is { } now ? FlightEtas.Line(eta, now) : null;

    /// <summary>In a few words why there is no ETA (<c>no leg done yet</c>, <c>a leg failed</c>, <c>on hold</c>); null when there is one or nothing to estimate (landed).</summary>
    public string? EtaWhy => Now is { } now ? FlightEtas.Why(Row, LegRows, now) : null;

    /// <summary>What the flight page's facts say of the ETA: the line with its basis, or <c>no ETA: no leg done yet</c>; null for a landed flight.</summary>
    public string? EtaFact => EtaLine ?? (EtaWhy is { } why ? $"no ETA: {why}" : null);

    /// <summary>The When column's whole text on hover: when opened, then the ETA with its basis or why there is none.</summary>
    public string WhenTip => EtaFact is { } fact ? $"{OpenedText}\n{fact}" : OpenedText;

    /// <summary>What its sessions have spent so far, <c>1,234,567 tokens so far</c>; null when the node has no spend for it.</summary>
    public string? TokensText => Row.Tokens is > 0 and var tokens ? FlightTokens.Text(tokens) : null;

    /// <summary>The line as a dump writes it.</summary>
    public string ToDumpLine() => ToDumpLine(true);

    /// <summary>The words of the line the clock counts: how long ago a landed flight landed; null for any other.</summary>
    public string? ClockWords => Place == FlightPlace.Landed ? ShownDetail : null;

    /// <summary><see cref="ToDumpLine()"/>, or with <paramref name="clock"/> false the line without <see cref="ClockWords"/> (pilot #1443).</summary>
    public string ToDumpLine(bool clock)
    {
        var detail = clock || ClockWords is null ? ShownDetail : null;
        var line = string.Join(" | ", new[] { Code, Title, Where, detail is null ? State : $"{State} ({detail})", Legs, Branch, Sessions, Doing is { } doing ? $"doing: {doing}" : null }.OfType<string>());
        return Node is { } node ? $"{node.Name} | {line}" : line;
    }

    /// <summary>
    /// Where the flight stands in the state order, the one the default drawing order and the State column's sort share: its place (#1891), flying first,
    /// then in review, at the gate, on layover, circling, on hold, and landed or moved last. The word says it and so does the order.
    /// </summary>
    public int StateRank => Place switch
    {
        FlightPlace.Flying => 0, FlightPlace.InReview => 1, FlightPlace.AtTheGate => 2, FlightPlace.Layover => 3, FlightPlace.Circling => 4, FlightPlace.OnHold => 5, _ => 6,
    };

    /// <summary>The flights in drawing order: by place as <see cref="StateRank"/> has it, newest first within each.</summary>
    public static IReadOnlyList<FlightLine> Build(IEnumerable<FlightRow> flights, IEnumerable<SessionRow> sessions, DateTimeOffset now, IEnumerable<LegRow>? legs = null, AdmissionRow? admission = null)
    {
        var flightRows = flights as IReadOnlyCollection<FlightRow> ?? [.. flights];
        var legRows = legs as IReadOnlyCollection<LegRow> ?? [.. legs ?? []];
        var queuedFlights = QueuedFlight.Of(flightRows, legRows, admission);
        var queued = queuedFlights.ToDictionary(q => q.Code, q => FlightPhases.WithAsOf(q.Why, q.AskedAt, TimeZoneInfo.Local, now), StringComparer.Ordinal);
        var entries = queuedFlights.Select((q, i) => (q, i)).ToDictionary(x => x.q.Code, x => x, StringComparer.Ordinal);
        legs = legRows;
        flights = flightRows;
        var byFlight = sessions.Where(s => s.Flight is not null).ToLookup(s => s.Flight ?? throw new InvalidOperationException("a session listed without its flight"), StringComparer.Ordinal);
        var legsOf = (legs ?? []).ToLookup(l => l.Flight, StringComparer.Ordinal);
        return Order(flights.Select(f => (From(f, byFlight[f.Code].ToList(), now).Placed(legsOf[f.Code], now, flightRows, legRows) with { Legs = LegsText([.. legsOf[f.Code].OrderBy(l => l.Order)]), LegRows = [.. legsOf[f.Code].OrderBy(l => l.Order)] }).Admitted(queued.GetValueOrDefault(f.Code), admission, entries.GetValueOrDefault(f.Code)) with { ReviewNext = QueuedFlight.ReviewNext(f, legsOf[f.Code]) }));
    }

    // What admission says of the flight: why it queues (a flight that is flying and says nothing else), and the priority mark.
    private FlightLine Admitted(string? queued, AdmissionRow? admission, (QueuedFlight Entry, int Index) entry = default) => this with
    {
        Queued = queued,
        QueuedEntry = entry.Entry,
        QueuedIndex = entry.Entry is null ? -1 : entry.Index,
        PriorityMark = FlightMarks.IsPriority(Row, admission) ? FlightMarks.PriorityMark : null,
        LevelMark = FlightMarks.LevelMark(Row),
        Level = QueuedFlight.LevelOf(Row, admission),
        QueueRank = QueueOrder.LiveRank(Row.QueuePlace, QueuedFlight.LevelOf(Row, admission)),
    };

    /// <summary>Lines in drawing order (<see cref="Build"/>'s), several nodes' merged.</summary>
    public static IReadOnlyList<FlightLine> Order(IEnumerable<FlightLine> lines) =>
        lines.OrderBy(l => l.StateRank)
            .ThenByDescending(l => l.Row.CreatedAt)
            .ToList();

    /// <summary>A flight's legs in a line: how many, how many done, and the one flying or failed.</summary>
    internal static string LegsText(IReadOnlyList<LegRow> legs) => LegsTextOf(legs).Text;

    /// <summary>The tip of the leg <see cref="Legs"/> names (#954); null when it names none.</summary>
    internal LegTip? LegsTip => LegsLeg(LegRows) is { } leg ? LegTip.Of(leg, this) : null;

    /// <summary>The tip of the leg the state detail calls next (<c>repos-page is next</c>), found by the place line's own <c>Next</c> field, never by the words; null when next is a plan, a PR or a review.</summary>
    internal LegTip? NextLegTip => PlaceLine?.Next is { } next && LegRows.FirstOrDefault(l => l.Name == next) is { } leg ? LegTip.Of(leg, this) : null;

    /// <summary>The tip of the leg named <paramref name="name"/> of this flight; null when the flight has no such leg.</summary>
    internal LegTip? TipOf(string name) => LegRows.FirstOrDefault(l => l.Name == name) is { } leg ? LegTip.Of(leg, this) : null;

    /// <summary>The leg <see cref="LegsText"/> names (the failed, else the flying, else the held one), null when it names none: the one place that picks it, so a page never parses the words for it.</summary>
    internal static LegRow? LegsLeg(IReadOnlyList<LegRow> legs) => LegsTextOf(legs).Leg;

    private static (string Text, LegRow? Leg) LegsTextOf(IReadOnlyList<LegRow> legs)
    {
        if (legs.Count == 0)
        {
            return ("no legs yet", null);
        }
        var text = $"{legs.Count} {(legs.Count == 1 ? "leg" : "legs")} · {legs.Count(l => l.State == LegState.Done)} done";
        return legs.FirstOrDefault(l => l.State == LegState.Failed) is { } failed ? ($"{text} · {failed.Name} failed", failed)
            : legs.FirstOrDefault(l => l.State == LegState.Flying) is { } flying ? ($"{text} · {flying.Name} {(flying.Recheck is { Outcome: null } ? FlightWaiting.LegState(flying) : flying.Wait is { } wait ? FlightWaiting.WaitText(wait) : "flying")}{(flying.GoArounds > 0 ? $" (go-around {flying.GoArounds})" : "")}", flying)
            : legs.FirstOrDefault(l => l.Hold is not null) is { } held ? ($"{text} · {held.Name} {FlightWaiting.LegState(held)}", held)
            : (text, null);
    }

    public static FlightLine From(FlightRow flight, IReadOnlyList<SessionRow> sessions, DateTimeOffset now) => Make(flight, sessions, now).Placed([], now);

    /// <summary>
    /// Says the place (#1891): <see cref="State"/>, <see cref="Place"/>, <see cref="PlaceLine"/> and <see cref="StateDetail"/> from
    /// <see cref="FlightPlaces"/>, read off <paramref name="legs"/> (the flight's own; others' are ignored). A landing says when, a move where to, the
    /// owner's hold who and why (the place line has them too, but the detail of these three is what a row says under the word).
    /// </summary>
    internal FlightLine Placed(IEnumerable<LegRow> legs, DateTimeOffset now, IReadOnlyCollection<FlightRow>? known = null, IReadOnlyCollection<LegRow>? allLegs = null)
    {
        var rows = legs as IReadOnlyCollection<LegRow> ?? [.. legs];
        var planning = AllSessions.Any(s => s.Role == SessionRole.Planner && s.State is not (SessionState.Ended or SessionState.Failed));
        var place = FlightPlaces.Describe(Row, allLegs ?? rows, TimeZoneInfo.Local, now, planning: planning, known: known);
        return this with
        {
            Place = place.Place,
            PlaceLine = place,
            State = place.Word,
            StateDetail = place.Place switch
            {
                // The state says "On hold"; the detail says who and why, without saying it twice.
                FlightPlace.OnHold => place.WaitsFor,
                FlightPlace.Moved => Row.MovedTo?.Text,
                FlightPlace.Landed => Row.LandedAt is { } at ? SessionLine.Ago(now - at) : null,
                _ => place.Body,
            },
        };
    }

    private static FlightLine Make(FlightRow flight, IReadOnlyList<SessionRow> sessions, DateTimeOffset now)
    {
        var live = sessions.Count(s => s.State is SessionState.Working or SessionState.Waiting or SessionState.Idle);
        return new FlightLine
        {
            Row = flight,
            Now = now,
            Code = flight.Code,
            Title = flight.Title ?? flight.Item.Noun,
            Where = $"{flight.Repo} {flight.Item.Display}",
            State = "",
            Branch = flight.Branch,
            Sessions = sessions.Count == 0 ? "no session" : $"{sessions.Count} {(sessions.Count == 1 ? "session" : "sessions")} · {live} live",
            AllSessions = [.. sessions],
            Working = [.. sessions
                .Where(s => s.Role is SessionRole.Planner or SessionRole.Worker or SessionRole.Reviewer
                    && s.State is SessionState.Working or SessionState.Waiting)
                .OrderBy(s => s.State == SessionState.Waiting)
                .ThenByDescending(s => s.LastResponseAt)],
        };
    }
}

/// <summary>A flight's tokens so far in words, one wording for the status line, the Flights row and the Home line.</summary>
internal static class FlightTokens
{
    public static string Text(long tokens) => $"{tokens.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)} tokens so far";
}
