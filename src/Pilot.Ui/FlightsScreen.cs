using DIR.Lib;
using Pilot.Contracts;

namespace Pilot.Ui;

/// <summary>The landed flights one node has archived: how many, for the quiet count and for reading its archive. A null node is this window's.</summary>
internal sealed record ArchivedNode(NodeMark? Node, int Count);

/// <summary>What the Flights page shows: the flights, and where they come from.</summary>
internal sealed record FlightsScreen(IReadOnlyList<FlightLine> Lines, string Source, DateTimeOffset AsOf)
{
    /// <summary>The page with each flight's tokens so far taken from <paramref name="tokens"/> (a flight not in it shows none), as read after the snapshot.</summary>
    public FlightsScreen WithTokens(IReadOnlyDictionary<string, long> tokens) =>
        this with { Lines = [.. Lines.Select(l => l with { Row = l.Row with { Tokens = tokens.TryGetValue(l.Code, out var spent) && spent > 0 ? spent : null } })] };

    /// <summary>What the node said of its Opus count and cap (the line Home and the page show); null from a node that says none, and for a snapshot written before it did.</summary>
    public AdmissionRow? Admission { get; init; }

    /// <summary>The peers' flights that wait for a flight of a node the page shows (<see cref="AdmissionRow.PeerWaiters"/>), each with its waits named by node.</summary>
    public IReadOnlyList<QueueItem> Waiters
    {
        get => field ?? [.. Admission?.PeerWaiters.Select(w => w.ToItem("")) ?? []];
        init;
    }

    /// <summary>Every not-landed flight of the whole page as the one order takes it, set by <see cref="Planned"/>: what says which moves the node would refuse.</summary>
    public IReadOnlyList<QueueItem> Queue { get; init => field = value ?? []; } = [];

    /// <summary>The PR review and review-fix rounds the node runs outside a flight (pilot #1007); empty when none.</summary>
    public IReadOnlyList<PrRoundLine> Rounds { get; init => field = value ?? []; } = [];

    /// <summary>Whether the node's snapshot has come (#518): before it, an empty list is not yet read, and the page says it is loading, not "No …".</summary>
    public bool Read { get; init; } = true;

    /// <summary>The landed flights In play left out, as the header counts them; null while nothing is hidden.</summary>
    public CountMark? HiddenMark { get; init; }

    /// <summary>What In play left out, named (<c>29 landed hidden</c>); null while nothing is hidden.</summary>
    public string? Hidden => HiddenMark?.Text;

    /// <summary>The archived flights of each node shown (archived ones are not in <see cref="Lines"/>); empty when none.</summary>
    public IReadOnlyList<ArchivedNode> Archived { get; init => field = value ?? []; } = [];

    /// <summary>How many flights are archived over every node shown.</summary>
    public int ArchivedCount => Archived.Sum(a => a.Count);

    /// <summary>The flight a jump opened that In play would have left out, named; null while there is none.</summary>
    public string? Outside { get; init; }

    /// <summary>
    /// True while the node is sending the history an in-play snapshot left out (PIL1723): a landed flight's ended sessions are in it, so the page
    /// says in words that they are coming rather than count what the snapshot happened to carry.
    /// </summary>
    public bool HistoryComing { get; init; }

    /// <summary>
    /// The page while its node's history is coming or not (<see cref="HistoryComing"/>): while it is, each landed flight's row says its sessions are
    /// coming instead of a count of the few the in-play snapshot carried (<c>no session</c> for most), which is not what it had.
    /// </summary>
    public FlightsScreen Coming(bool coming) => !coming ? this : this with
    {
        HistoryComing = true,
        Lines = [.. Lines.Select(l => l.Row.State == FlightState.Landed ? l with { Sessions = FlightLine.SessionsComing } : l)],
    };

    /// <summary>
    /// The page's counts without what is hidden, each with its icon: the total, then one count by place (<see cref="FlightPlaceCounts"/>), zero counts left out, and the fix rounds.
    /// A flight on the owner's hold counts as on hold, once, so the header agrees with the rows and with the Fleet line and Home.
    /// </summary>
    public IReadOnlyList<CountMark> CountMarks
    {
        get
        {
            var p = FlightPlaceCounts.Of(Lines.Select(l => l.Row), Lines.SelectMany(l => l.LegRows));
            List<CountMark> marks = [new(Lines.Count, Lines.Count == 1 ? "flight" : "flights")];
            marks.AddRange(new CountMark[]
            {
                CountMark.Of(p.Flying, CountIcon.Flying), CountMark.Of(p.InReview, CountIcon.InReview), CountMark.Of(p.AtTheGate, CountIcon.AtTheGate),
                CountMark.Of(p.Layover, CountIcon.Layover), CountMark.Of(p.Circling, CountIcon.Circling), CountMark.Of(p.OnHold, CountIcon.OnHold),
                CountMark.Of(Rounds.Count, CountIcon.FixRounds),
            }.Where(m => m.Count > 0));
            return marks;
        }
    }

    /// <summary>The counts in words, without what is hidden: <c>10 flights · 6 flying · 3 held · 1 on hold</c>.</summary>
    public string Counts => string.Join(" · ", CountMarks.Select(m => m.Text));

    /// <summary>The header's count, naming what is hidden: <c>10 flights · 6 flying · 4 held · 29 landed hidden</c>.</summary>
    public string Summary => (Hidden is null ? Counts : $"{Counts} · {Hidden}") + (HistoryComing && Lines.Any(l => l.Row.State == FlightState.Landed) ? " · landed flights' sessions are coming" : "");

    /// <summary>
    /// How many flights are planned (<see cref="PlayRule.IsPlanned"/>), counted from the one count by place (<see cref="FlightPlaceCounts"/>): the
    /// number on the bar's Planned segment. A page the choice filtered carries the number of the whole page it came from.
    /// </summary>
    public int PlannedCount => PlannedTotal ?? PlannedIn(Lines);

    /// <summary>The planned count of the whole page a filter took this one from; null on a page nothing filtered.</summary>
    public int? PlannedTotal { get; init; }

    /// <summary>The count of flights in play on the whole page a filter took this one from (<see cref="PlayRule.IsInPlay"/>); null on a page nothing filtered.</summary>
    public int? InPlayTotal { get; init; }

    private static int PlannedIn(IReadOnlyList<FlightLine> lines) =>
        FlightPlaceCounts.Of(lines.Where(PlayRule.IsPlanned).Select(l => l.Row), lines.Where(PlayRule.IsPlanned).SelectMany(l => l.LegRows)).AtTheGate;

    /// <summary>
    /// The page for <paramref name="choice"/>: In play, Planned or all of it (#1894).
    /// </summary>
    /// <param name="choice">The window's choice.</param>
    /// <param name="keep">The code of a flight to show whatever its place (a jump to it), which the page says is outside the choice.</param>
    public FlightsScreen For(PlayChoice choice, string? keep = null) => choice switch
    {
        PlayChoice.InPlay => InPlay(keep),
        PlayChoice.Planned => Planned(keep),
        _ => this,
    };

    /// <summary>
    /// The flights in play: what has left the gate (<see cref="PlayRule.IsInPlay"/>). The landed go, and so do the planned; one a flight shown waits for stands as its ghost on the canvas,
    /// which is drawn for any connected code the page does not have.
    /// </summary>
    /// <param name="keep">The code of a flight to show whatever its place (a jump to it), which the page says is outside In play.</param>
    public FlightsScreen InPlay(string? keep = null)
    {
        var kept = Lines.Where(l => PlayRule.IsInPlay(l) || l.Code == keep).ToList();
        var landed = Lines.Count(l => l.Row.State == FlightState.Landed && l.Code != keep);
        var outside = keep is null ? null : Lines.FirstOrDefault(l => l.Code == keep && !PlayRule.IsInPlay(l));
        return this with
        {
            Lines = kept, HiddenMark = landed > 0 ? CountMark.Of(landed, CountIcon.Landed) : null, PlannedTotal = PlannedCount, InPlayTotal = Lines.Count(PlayRule.IsInPlay),
            Outside = outside is null ? null : $"{outside.Code} is outside In play",
        };
    }

    /// <summary>
    /// The flights planned: at the gate with no session working on them (<see cref="PlayRule.IsPlanned"/>), in the order admission takes them
    /// (a flight admission holds, by its place in its node's queue; the others after), each with what it waits for in its own row.
    /// </summary>
    /// <param name="keep">The code of a flight to show whatever its place (a jump to it), which the page says is outside Planned.</param>
    public FlightsScreen Planned(string? keep = null)
    {
        var kept = PlayRule.AdmissionOrder(Lines, Waiters, l => PlayRule.IsPlanned(l) || l.Code == keep);
        var outside = keep is null ? null : Lines.FirstOrDefault(l => l.Code == keep && !PlayRule.IsPlanned(l));
        return this with { Lines = kept, Queue = PlayRule.QueueItems(Lines, Waiters), HiddenMark = null, PlannedTotal = PlannedCount, InPlayTotal = Lines.Count(PlayRule.IsInPlay), Outside = outside is null ? null : $"{outside.Code} is outside Planned" };
    }
}

/// <summary>
/// The one rule of what In play and Planned list on the flights (#1894), decided by <see cref="FlightPlaces"/> and nothing of its own: a flight At the
/// gate with no session working on it is <b>planned</b>; one that has left the gate, or whose planner (or any session) works, is <b>in play</b>; a landed
/// or moved one is neither. So each flight is listed under exactly one of the two, or under neither once it is done.
/// </summary>
internal static class PlayRule
{
    /// <summary>Whether the flight is done: landed, or moved to another node.</summary>
    public static bool IsDone(FlightLine line) => line.Row.State == FlightState.Landed || line.Place is FlightPlace.Landed or FlightPlace.Moved;

    /// <summary>Whether the flight waits at the gate with no session working on it.</summary>
    public static bool IsPlanned(FlightLine line) => !IsDone(line) && line.Place == FlightPlace.AtTheGate && line.Working.Count == 0;

    /// <summary>Whether the flight has left the gate, or a session works on it, and it is not done.</summary>
    public static bool IsInPlay(FlightLine line) => !IsDone(line) && !IsPlanned(line);

    /// <summary>The name of the node a line's flight is on as the order keys it; empty for this window's node while it is the only one.</summary>
    public static string NodeOf(FlightLine line) => line.Node?.Name ?? "";

    /// <summary>
    /// The not-landed flights of the page as <see cref="QueueOrder.Of"/> takes them: its lines, and the peers' waiting flights
    /// (<paramref name="waiters"/>) no line of the page is.
    /// </summary>
    public static IReadOnlyList<QueueItem> QueueItems(IEnumerable<FlightLine> lines, IEnumerable<QueueItem> waiters)
    {
        var all = lines.ToList();
        var shown = all.Select(l => (NodeOf(l).ToUpperInvariant(), l.Code.ToUpperInvariant())).ToHashSet();
        return [.. all.Where(l => l.Row.State != FlightState.Landed).Select(l => QueueOrder.ItemOf(NodeOf(l), l.Row, l.LegRows, l.Level))
            .Concat(waiters.Where(w => !shown.Contains((w.Node.ToUpperInvariant(), w.Code.ToUpperInvariant()))))];
    }

    /// <summary>
    /// The lines <paramref name="keep"/> picks, in the order admission lets their flights go (#2188): <see cref="QueueOrder.Of"/> over every not-landed
    /// flight of the page, so a flight the pick leaves out can still pull one forward. Each line pulled forward says the flight that did
    /// (<see cref="FlightLine.PulledBy"/>) and goes at its level. A landed line (one kept for a jump) goes last.
    /// </summary>
    public static IReadOnlyList<FlightLine> AdmissionOrder(IReadOnlyList<FlightLine> lines, IReadOnlyList<QueueItem> waiters, Func<FlightLine, bool> keep)
    {
        var spots = QueueOrder.Of(QueueItems(lines, waiters)).ToDictionary(s => (s.Node.ToUpperInvariant(), s.Code.ToUpperInvariant()));
        QueueSpot? SpotOf(FlightLine l) => spots.GetValueOrDefault((NodeOf(l).ToUpperInvariant(), l.Code.ToUpperInvariant()));
        return [.. lines.Where(keep).OrderBy(l => SpotOf(l)?.Position ?? int.MaxValue).Select(l => SpotOf(l) is { ForCode: { } by } spot
            ? l with { PulledBy = string.Equals(spot.ForNode, NodeOf(l), StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(spot.ForNode) ? by : $"{by} on {spot.ForNode}", PulledLevel = spot.Level }
            : l with { PulledBy = null, PulledLevel = null })];
    }

    /// <summary>The words of a band's header: the level's name, or No priority for the unset one.</summary>
    public static string BandName(IssuePriority? level) => level is { } l ? IssuePriorities.Name(l) : "No priority";
}
