using Pilot.Contracts;

namespace Pilot.Ui;

/// <summary>Where a leg is on the map: its airport's state.</summary>
internal enum AirportState { Done, Flying, Planned, Failed }

/// <summary>Where a flight's PR is, as its destination airport says it.</summary>
internal enum DestinationStatus
{
    /// <summary>No PR yet: the legs are not all in.</summary>
    NoPr,
    Open,
    Draft,
    Reviewing,
    Passed,
    Changes,
    /// <summary>A merge asked for waits for the PR's checks (<see cref="FlightRow.MergeWhenGreen"/>).</summary>
    Armed,
    Queued,
    Conflicts,
    /// <summary>Red CI: the PR branch's latest finished run is red and nothing green followed (<see cref="FlightCi.RedSince"/> is set).</summary>
    ChecksRed,
    /// <summary>
    /// Mergeable but not rebaseable on a base that merges by rebase (<see cref="FlightRow.RebaseOnly"/>): known and handled, it lands
    /// squashed. Drawn as handled, never as trouble (pilot #1299).
    /// </summary>
    RebaseOnly,
    /// <summary>Merged: the flight has landed.</summary>
    Merged,
}

/// <summary>What a map point is: the plane, an airport, a destination or a gate.</summary>
internal enum MapHitKind { Plane, Airport, Destination, Gate }

/// <summary>A node's continent: a box in design units holding its flights' routes. Greyed while the node is unreachable.</summary>
internal sealed record MapContinent(string Key, string Name, bool Here, bool Unreachable, float X, float Y, float Width, float Height, IReadOnlyList<string> Flights);

/// <summary>A leg as an airport on its flight's route.</summary>
internal sealed record MapAirport(string Flight, string Leg, int Order, AirportState State, float X, float Y, int StepsDone = 0, int StepsTotal = 0);

/// <summary>The PR as the route's last airport.</summary>
internal sealed record MapDestination(string Flight, int? PullRequest, DestinationStatus Status, float X, float Y);

/// <summary>Where a held flight is parked, and what it waits for.</summary>
internal sealed record MapGate(string Flight, string WaitsFor, float X, float Y);

/// <summary>
/// The plane: at the airport of the leg a worker flies, and nowhere else (no plane at a gate, at the destination or on a planned leg).
/// A landed flight has none.
/// </summary>
internal sealed record MapPlane(string Flight, string? Leg, float X, float Y);

/// <summary>A flight's route: its gate (held only), airports in leg order, then its destination.</summary>
internal sealed record MapRoute(string Flight, string Node, MapGate? Gate, IReadOnlyList<MapAirport> Airports, MapDestination Destination, MapPlane? Plane)
{
    /// <summary>The flight's phase from the one state model (<see cref="FlightPhases.Of"/>), which the destination's colour and words read.</summary>
    public FlightPhase Phase { get; init; } = FlightPhase.BetweenLegs;

    /// <summary>Why a <see cref="FlightPhase.Queued"/> flight waits for admission; null otherwise.</summary>
    public string? QueuedWhy { get; init; }

    /// <summary>
    /// What the row says beside its code when no plane tells it (pilot #1298): queued and why, between legs, a failed leg, on hold,
    /// making review changes. Null for a flight whose flying leg, gate or landing already says where it is.
    /// </summary>
    public MapRowNote? Note { get; init; }
}

/// <summary>
/// A row's note, drawn on the code line right of the flight code: <paramref name="Text"/> as drawn (whole up to
/// <see cref="FlightMap.MaxNoteChars"/>, the continent widened to hold it) and <paramref name="Whole"/> for its hover.
/// </summary>
internal sealed record MapRowNote(string Text, string Whole);

/// <summary>
/// A connection from the flight waited for (<paramref name="From"/> on <paramref name="FromNode"/>, its destination) to the one it
/// holds (<paramref name="To"/> on <paramref name="ToNode"/>, its gate or first airport). Domestic when both are on one node, else an
/// intercontinental arc; <paramref name="Held"/> while it still holds, which draws it dashed. A code is unique on its node only, so
/// each end carries its node.
/// </summary>
internal sealed record MapConnection(string FromNode, string From, string ToNode, string To, bool Domestic, bool Held, float X0, float Y0, float X1, float Y1)
{
    /// <summary>
    /// A domestic connection's route as axis-aligned stops, out of the destination's right side, down to the corridor between two
    /// rows, along it to the continent's left margin, then to the entry's row and in from the left: it never crosses a label.
    /// Empty for an intercontinental arc, which is drawn as a curve.
    /// </summary>
    public IReadOnlyList<(float X, float Y)> Path { get; init; } = [];
}

/// <summary>What a point on the map is: the flight by its code and its node's key.</summary>
internal readonly record struct MapHit(MapHitKind Kind, string Flight, string? Leg = null, int? PullRequest = null, string Node = "");

/// <summary>
/// The Flights page as a map in pure geometry (design units, no renderer): a continent per node, a route per flight, arcs between
/// continents. Laid out by node and flight identity (not by state or refresh order), so a refresh moves nothing but what changed.
/// </summary>
internal sealed class FlightMap
{
    /// <summary>The hover for a rebase-only PR, on the map and on the Pull requests page: known, harmless, why.</summary>
    internal const string RebaseOnlyTip = PullRequestStates.RebaseOnlyLabel + ". A merge of the base that resolved a conflict cannot be replayed by rebase, so the PR lands squashed as one commit. Nothing to fix.";

    public const float Slot = 72f;
    public const float RowHeight = 72f;
    /// <summary>
    /// A row's label band under its airport: two text lines in boxes starting 12 and 23 down, 12.6 high. The next row's flight code
    /// starts 45 down: the corridor connections run in lies between, 40 down.
    /// </summary>
    public const float LabelBandTop = 12f;
    /// <summary>The second line's box under a stop: its state, or what a gate waits for.</summary>
    public const float LabelLineTwo = 23f;
    public const float LabelBandBottom = 36f;
    public const float CorridorOffset = 40f;
    /// <summary>
    /// How far right of a destination a domestic connection drops to its corridor: past the words of the sign under it, which are no
    /// wider than a leg's name, and short of the next continent.
    /// </summary>
    public const float DropOffset = 30f;
    /// <summary>Half the width of an airport's label: a leg name cut to ten characters at 9 units.</summary>
    public const float LabelHalfWidth = 26f;
    /// <summary>The flight code's box above a route's first stop: left aligned at the slot's left edge.</summary>
    public const float CodeWidth = 44f;
    public const float CodeTop = -27f;
    /// <summary>Where a row's note starts, right of the flight's first slot edge: past the code's box with a gap.</summary>
    public const float NoteLeft = CodeWidth + 12f;
    /// <summary>The note's text size and the advance of one of its glyphs, a generous average so the width laid out holds the words.</summary>
    public const float NoteSize = 10f;
    public const float NoteAdvance = 0.6f * NoteSize;
    /// <summary>The longest note drawn whole; a longer one is cut with an ellipsis, the whole text on its hover.</summary>
    public const int MaxNoteChars = 72;
    public const float CodeBottom = -11f;
    public const float Header = 32f;
    public const float Pad = 24f;
    public const float ContinentGap = 96f;
    public const float AirportRadius = 10f;
    /// <summary>
    /// The plane's ring, its stroke inside it: no further out than the label band under its stop and the flight code over it, so it
    /// never cuts their words (at 14 it ran into both).
    /// </summary>
    public const float PlaneRadius = 11f;

    public IReadOnlyList<MapContinent> Continents { get; private init; } = [];

    public IReadOnlyList<MapRoute> Routes { get; private init; } = [];

    public IReadOnlyList<MapConnection> Connections { get; private init; } = [];

    /// <summary>Connections within one node.</summary>
    public IEnumerable<MapConnection> Domestic => Connections.Where(c => c.Domestic);

    /// <summary>Connections between nodes.</summary>
    public IEnumerable<MapConnection> Arcs => Connections.Where(c => !c.Domestic);

    public float Width { get; private init; }

    public float Height { get; private init; }

    /// <summary>
    /// Every flight <paramref name="code"/> on <paramref name="node"/> waits on or is waited on by, through any number of
    /// connections, itself among them when it has any: what the map lights when a flight is picked. Keyed by (node, code), as one
    /// code on two nodes is two flights.
    /// </summary>
    public IReadOnlySet<(string Node, string Code)> Chain(string node, string code)
    {
        var chain = new HashSet<(string Node, string Code)> { (node, code) };
        var next = new Queue<(string Node, string Code)>([(node, code)]);
        while (next.TryDequeue(out var at))
        {
            foreach (var c in Connections)
            {
                var (from, to) = ((c.FromNode, c.From), (c.ToNode, c.To));
                if ((from == at ? to : to == at ? from : ((string, string)?)null) is { } other && chain.Add(other))
                {
                    next.Enqueue(other);
                }
            }
        }
        return chain.Count > 1 ? chain : new HashSet<(string Node, string Code)>();
    }

    /// <summary>The margin a row's band leaves at each side of its continent, the same the picked row's highlight leaves.</summary>
    public const float BandInset = 6f;

    /// <summary>
    /// A route's row band: the continent's inner width wide and <see cref="RowHeight"/> high, centred on the route's line, so it
    /// covers the code above the line and the labels below it. A click anywhere in it picks the flight.
    /// </summary>
    public (float X, float Y, float Width, float Height) RowBand(MapRoute route)
    {
        var c = Continents.First(c => c.Key == route.Node);
        return (c.X + BandInset, route.Destination.Y - RowHeight / 2f, c.Width - 2f * BandInset, RowHeight);
    }

    /// <summary>The route of <paramref name="flight"/>, on <paramref name="node"/> when given, else the first of that code.</summary>
    public MapRoute? Route(string flight, string? node = null) => Routes.FirstOrDefault(r => r.Flight == flight && (node is null || r.Node == node));

    /// <summary>
    /// The destination's status from what the row carries. Red CI is told by <see cref="FlightCi.RedSince"/> and wins over an armed
    /// merge, a review state and rebase only, but not over a conflict, a merge queue or a merge. Not told by the row: conflicts
    /// before the node's look has set the label; those read as the state before them.
    /// </summary>
    public static DestinationStatus StatusOf(FlightRow flight)
    {
        var pr = FlightMarks.PrState(flight);
        if (pr == "merged")
        {
            return DestinationStatus.Merged;
        }
        if (pr == "queued")
        {
            return DestinationStatus.Queued;
        }
        if (pr is null)
        {
            return DestinationStatus.NoPr;
        }
        if (flight.Review?.LabelOverride?.Contains("conflicts", StringComparison.OrdinalIgnoreCase) == true)
        {
            return DestinationStatus.Conflicts;
        }
        if (flight.Ci?.RedSince is not null)
        {
            return DestinationStatus.ChecksRed;
        }
        if (flight.MergeWhenGreen is { Length: > 0 })
        {
            return DestinationStatus.Armed;
        }
        var status = flight.Review?.State switch
        {
            ReviewState.Reviewing => DestinationStatus.Reviewing,
            ReviewState.Passed => DestinationStatus.Passed,
            ReviewState.Changes => DestinationStatus.Changes,
            _ => pr == "draft" ? DestinationStatus.Draft : DestinationStatus.Open,
        };
        // Rebase only is a note on a PR that is otherwise fine: a review under way or asking for changes still says so first.
        return flight.RebaseOnly is not null && status is DestinationStatus.Passed or DestinationStatus.Open or DestinationStatus.Draft ? DestinationStatus.RebaseOnly : status;
    }

    /// <summary>
    /// The map of <paramref name="lines"/> as <paramref name="layers"/> leave it: a layer turned off drops its flights before the
    /// layout, so its routes, airports, gates and hit regions are gone, not hidden. Null shows everything.
    /// </summary>
    public static FlightMap Build(IReadOnlyList<FlightLine> lines, FlightMapLayerState? layers = null)
    {
        layers ??= new FlightMapLayerState();
        var shown = lines
            .Where(l => layers.ShowLanded || l.Row.State != FlightState.Landed)
            .Where(l => layers.ShowHeld || l.Row.State != FlightState.Held)
            .Where(l => layers.OnlyNode is null || (l.Node?.Key ?? "") == layers.OnlyNode)
            .ToList();
        var map = LayMap(shown);
        if (!layers.ArcsOnly)
        {
            return map;
        }
        // Only the flights an arc joins stay, each by its node and code, and the arcs alone are drawn between them.
        var ends = map.Arcs.SelectMany(c => new[] { (c.FromNode, c.From), (c.ToNode, c.To) }).ToHashSet();
        var arcs = LayMap([.. shown.Where(l => ends.Contains((l.Node?.Key ?? "", l.Code)))]);
        return new FlightMap
        {
            Continents = arcs.Continents,
            Routes = arcs.Routes,
            Connections = [.. arcs.Connections.Where(c => !c.Domestic)],
            Width = arcs.Width,
            Height = arcs.Height,
        };
    }

    private static FlightMap LayMap(IReadOnlyList<FlightLine> lines)
    {
        static string KeyOf(FlightLine l) => l.Node?.Key ?? "";

        var nodes = lines.GroupBy(KeyOf, StringComparer.Ordinal)
            .OrderByDescending(g => g.First().Node?.Here ?? true)
            .ThenBy(g => g.First().Node?.Name ?? "", StringComparer.Ordinal)
            .ThenBy(g => g.Key, StringComparer.Ordinal)
            .ToList();

        var continents = new List<MapContinent>();
        var routes = new List<MapRoute>();
        var x = 0f;
        var height = 0f;
        foreach (var node in nodes)
        {
            var flights = node.OrderBy(l => l.Row.CreatedAt).ThenBy(l => l.Code, StringComparer.Ordinal).ToList();
            var slots = flights.Max(l => SlotsOf(l));
            var h = Header + Pad + flights.Count * RowHeight;
            var mark = node.First().Node;
            var laid = new List<MapRoute>();
            for (var r = 0; r < flights.Count; r++)
            {
                laid.Add(Lay(flights[r], KeyOf(flights[r]), x + Pad, Header + Pad / 2 + r * RowHeight + RowHeight / 2));
            }
            // Wide enough for its longest route and for each row's note read whole (to MaxNoteChars), so a reason is not cut at rest.
            var noteChars = laid.Max(r => r.Note is { } n ? Math.Min(n.Text.Length, MaxNoteChars) : 0);
            var width = Math.Max(Pad * 2 + slots * Slot, noteChars == 0 ? 0f : Pad * 2 + NoteLeft + noteChars * NoteAdvance);
            routes.AddRange(laid);
            continents.Add(new MapContinent(node.Key, mark?.Name ?? "this node", mark?.Here ?? true, node.Any(l => l.Stale is not null), x, 0f, width, h, [.. flights.Select(l => l.Code)]));
            x += width + ContinentGap;
            height = Math.Max(height, h);
        }

        return new FlightMap
        {
            Continents = continents,
            Routes = routes,
            Connections = Connect(lines, routes),
            Width = continents.Count == 0 ? 0f : x - ContinentGap,
            Height = height,
        };
    }

    private static int SlotsOf(FlightLine l) => (l.Row.State == FlightState.Held ? 1 : 0) + l.LegRows.Count + 1;

    private static MapRoute Lay(FlightLine line, string node, float x0, float y)
    {
        var held = line.Row.State == FlightState.Held;
        var at = x0 + Slot / 2;
        MapGate? gate = null;
        if (held)
        {
            gate = new MapGate(line.Code, FlightWaiting.For(line.Row), at, y);
            at += Slot;
        }
        var airports = new List<MapAirport>();
        foreach (var leg in line.LegRows.OrderBy(l => l.Order))
        {
            var state = leg.State switch { LegState.Done => AirportState.Done, LegState.Flying => AirportState.Flying, LegState.Failed => AirportState.Failed, _ => AirportState.Planned };
            airports.Add(new MapAirport(line.Code, leg.Name, leg.Order, state, at, y, leg.Checklist.Count(i => i.Done), leg.Checklist.Length));
            at += Slot;
        }
        var status = StatusOf(line.Row);
        var destination = new MapDestination(line.Code, line.Row.PullRequest, status, at, y);

        // The plane is drawn only where a worker flies: the airport of a Flying leg. A queued, held, between-legs, failed or parked
        // flight has none (pilot #1298): a plane at a gate, on the destination or on the next planned leg said "flying" when nothing flew.
        MapPlane? plane = null;
        if (status != DestinationStatus.Merged && line.Row.State != FlightState.Landed
            && airports.FirstOrDefault(a => a.State == AirportState.Flying) is { } flying)
        {
            plane = new MapPlane(line.Code, flying.Leg, flying.X, flying.Y);
        }
        var phase = FlightPhases.Of(line.Row, line.LegRows);
        var queuedWhy = phase == FlightPhase.Queued ? FlightPhases.QueuedWhy(line.Row, line.LegRows) : null;
        return new MapRoute(line.Code, node, gate, airports, destination, plane) { Phase = phase, QueuedWhy = queuedWhy, Note = line.Stale is null ? NoteOf(line, phase, line.Queued ?? queuedWhy) : null };
    }

    /// <summary>
    /// The row's note from the flight's phase: the words for what the map cannot show with a plane. A queued flight says why it waits
    /// whether it has planned legs, none yet (queued for its planner) or all done (queued for review).
    /// </summary>
    internal static MapRowNote? NoteOf(FlightLine line, FlightPhase phase, string? queuedWhy) => phase switch
    {
        FlightPhase.Queued when queuedWhy is { Length: > 0 } why => new($"queued: {why}", $"Queued, not flying: {why}"),
        FlightPhase.Queued => new("queued: waits for admission", "Queued, not flying: it waits for admission."),
        FlightPhase.BetweenLegs when line.LegRows.Count == 0 => new("no legs yet: the node plans them", "Between legs: no leg is planned yet; the node plans them."),
        FlightPhase.BetweenLegs when line.LegRows.Any(l => l.State == LegState.Planned)
            => new("between legs: the node picks the next", "Between legs: no worker flies; the node picks the next leg."),
        FlightPhase.Failed when line.LegRows.Where(l => l.State == LegState.Failed).OrderBy(l => l.Order).FirstOrDefault() is { } leg
            => new($"leg failed: {leg.Name}", $"Leg {leg.Name} failed; no leg flies. Go around or ground it."),
        FlightPhase.Failed => new("a leg failed", "A leg failed; no leg flies."),
        FlightPhase.MakingChanges => new("fixing", "Making the changes or notes the review left: the PR changes again before it merges, and its label reads pilot: fixing."),
        FlightPhase.OnHold when FlightWaiting.OnHoldText(line.Row) is { } hold => new(hold, Capital(hold) + "."),
        _ => null,
    };

    private static string Capital(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];

    /// <summary>
    /// The connections between the flights on the map. <see cref="FlightRow.Connections"/> and <see cref="FlightRow.FoldedIn"/> name
    /// flights of the holder's own node, so they join only there: one code on another node is another flight. A wait for a flight of
    /// another node is a <see cref="FlightRow.PeerConnections"/> entry, which names that node by its machine prefix, the name its
    /// <see cref="NodeMark"/> carries; it is an arc while it holds (the node drops it once that flight lands). A wait whose flight is
    /// not on the map draws nothing; the gate's words still name it.
    /// </summary>
    private static List<MapConnection> Connect(IReadOnlyList<FlightLine> lines, List<MapRoute> routes)
    {
        var byNodeCode = lines.ToLookup(l => (l.Node?.Key ?? "", l.Code));
        var routeOf = routes.ToDictionary(r => (r.Flight, r.Node));
        var seen = new HashSet<(string, string, string)>();
        var result = new List<MapConnection>();

        FlightLine? OnItsNode(FlightLine holder, string code) => byNodeCode[(holder.Node?.Key ?? "", code)].FirstOrDefault();

        FlightLine? OnPeer(PeerConnection wait) =>
            lines.FirstOrDefault(l => l.Node is { } n && string.Equals(n.Name, wait.Node, StringComparison.OrdinalIgnoreCase) && l.Code == wait.Code);

        void Add(FlightLine holder, FlightLine? from, bool holds)
        {
            var node = holder.Node?.Key ?? "";
            if (from is null || ReferenceEquals(from, holder) || !seen.Add((from.Node?.Key ?? "", from.Code, holder.Code + "@" + node)))
            {
                return;
            }
            var a = routeOf[(from.Code, from.Node?.Key ?? "")];
            var b = routeOf[(holder.Code, node)];
            var entry = b.Gate is { } g ? (g.X, g.Y) : b.Airports.Count > 0 ? (b.Airports[0].X, b.Airports[0].Y) : (b.Destination.X, b.Destination.Y);
            var domestic = a.Node == b.Node;
            IReadOnlyList<(float X, float Y)> path = [];
            if (domestic)
            {
                var (dx, dy) = (a.Destination.X, a.Destination.Y);
                var corridor = dy + CorridorOffset;
                var margin = entry.Item1 - Slot / 2f - 6f - 4f * (result.Count % 3);
                path =
                [
                    (dx + AirportRadius, dy), (dx + DropOffset, dy), (dx + DropOffset, corridor), (margin, corridor),
                    (margin, entry.Item2), (entry.Item1 - AirportRadius, entry.Item2),
                ];
            }
            result.Add(new MapConnection(a.Node, from.Code, b.Node, holder.Code, domestic, holds && holder.Row.State == FlightState.Held, a.Destination.X, a.Destination.Y, entry.Item1, entry.Item2) { Path = path });
        }

        foreach (var line in lines.OrderBy(l => l.Node?.Key ?? "", StringComparer.Ordinal).ThenBy(l => l.Code, StringComparer.Ordinal))
        {
            foreach (var code in line.Row.Connections.Distinct())
            {
                var waited = OnItsNode(line, code);
                var holds = waited is not null && (waited.Row.State != FlightState.Landed || line.Row.PackageWaits.Any(w => w.Producer == code));
                Add(line, waited, holds);
            }
            foreach (var wait in line.Row.PeerConnections)
            {
                Add(line, OnPeer(wait), true);
            }
            // A flight folded into this one is a connection that has landed with it, never held.
            foreach (var folded in line.Row.FoldedIn)
            {
                Add(line, OnItsNode(line, folded.From), false);
            }
        }
        return result;
    }

    /// <summary>
    /// What is at a design-unit point: the plane first (it is drawn over its airport or gate), then a gate, an airport, a
    /// destination; null on empty sea.
    /// </summary>
    public MapHit? At(float x, float y)
    {
        static bool Near(float px, float py, float cx, float cy, float r) => (px - cx) * (px - cx) + (py - cy) * (py - cy) <= r * r;

        foreach (var route in Routes)
        {
            if (route.Plane is { } p && Near(x, y, p.X, p.Y, PlaneRadius))
            {
                return new MapHit(MapHitKind.Plane, route.Flight, p.Leg, Node: route.Node);
            }
        }
        foreach (var route in Routes)
        {
            if (route.Gate is { } g && Near(x, y, g.X, g.Y, AirportRadius))
            {
                return new MapHit(MapHitKind.Gate, route.Flight, Node: route.Node);
            }
            foreach (var a in route.Airports)
            {
                if (Near(x, y, a.X, a.Y, AirportRadius))
                {
                    return new MapHit(MapHitKind.Airport, route.Flight, a.Leg, Node: route.Node);
                }
            }
            if (Near(x, y, route.Destination.X, route.Destination.Y, AirportRadius))
            {
                return new MapHit(MapHitKind.Destination, route.Flight, PullRequest: route.Destination.PullRequest, Node: route.Node);
            }
        }
        return null;
    }
}
