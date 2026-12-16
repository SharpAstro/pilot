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
    /// The page's counts without what is hidden, each with its icon: the total, then flying, and the others where there are any. A flight on the
    /// owner's hold counts as on hold and not as flying (<see cref="FlightCounts"/>), so the header agrees with the rows that say <c>on hold</c>.
    /// </summary>
    public IReadOnlyList<CountMark> CountMarks
    {
        get
        {
            var (flying, held, onHold, queued) = FlightCounts.Of(Lines.Select(l => l.Row), Lines.SelectMany(l => l.LegRows));
            List<CountMark> marks = [new(Lines.Count, Lines.Count == 1 ? "flight" : "flights"), new(flying, "flying", CountIcon.Flying)];
            marks.AddRange(new CountMark[]
            {
                new(queued, "queued", CountIcon.Queued), new(held, "held", CountIcon.Held), new(onHold, "on hold", CountIcon.OnHold),
                new(Rounds.Count, Rounds.Count == 1 ? "fix round" : "fix rounds", CountIcon.FixRounds),
            }.Where(m => m.Count > 0));
            return marks;
        }
    }

    /// <summary>The counts in words, without what is hidden: <c>10 flights · 6 flying · 3 held · 1 on hold</c>.</summary>
    public string Counts => string.Join(" · ", CountMarks.Select(m => m.Text));

    /// <summary>The header's count, naming what is hidden: <c>10 flights · 6 flying · 4 held · 29 landed hidden</c>.</summary>
    public string Summary => (Hidden is null ? Counts : $"{Counts} · {Hidden}") + (HistoryComing && Lines.Any(l => l.Row.State == FlightState.Landed) ? " · landed flights' sessions are coming" : "");

    /// <summary>
    /// The flights in play: flying and held. The landed go; one a flight shown waits for stands as its ghost on the canvas,
    /// which is drawn for any connected code the page does not have.
    /// </summary>
    /// <param name="keep">The code of a flight to show whatever its state (a jump to it), which the page says is outside In play.</param>
    public FlightsScreen InPlay(string? keep = null)
    {
        static bool Moves(FlightLine l) => l.Row.State is FlightState.Flying or FlightState.Held;
        var kept = Lines.Where(l => Moves(l) || l.Code == keep).ToList();
        var hidden = Lines.Count - kept.Count;
        var outside = keep is null ? null : Lines.FirstOrDefault(l => l.Code == keep && !Moves(l));
        return this with { Lines = kept, HiddenMark = hidden > 0 ? new CountMark(hidden, "landed hidden", CountIcon.Landed) : null, Outside = outside is null ? null : $"{outside.Code} is outside In play" };
    }
}
