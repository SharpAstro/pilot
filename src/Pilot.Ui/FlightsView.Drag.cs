using DIR.Lib;
using Pilot.Contracts;

namespace Pilot.Ui;

// The Planned list's drag (#260): a flight lifted by the grip at its row's start, dropped in a gap of the banded list. The drag is DIR.Lib's RowDrag, shared with the
// ideas board, and Escape calls it off (nothing is sent). The insertion line is a border of the row beside the gap (no layout change), the words of what a drop does sit in a row reserved
// under the table header, and the row stays where it is until the node's read moves it.
internal sealed partial class FlightsView<TSurface>
{
    /// <summary>The width of a row's grip, which the Flight column gains while the grips show.</summary>
    internal const float GripWidth = 22f;

    /// <summary>The height of the reserved row that says what a drop would do (and, idle, how to drag).</summary>
    internal const float DropWordsHeight = 26f;

    /// <summary>The thickness of the insertion line.</summary>
    internal const float GapLineHeight = 3f;

    /// <summary>How near the list's top or bottom edge a pointer scrolls it, in pixels.</summary>
    internal const float EdgeScrollBand = 40f;

    /// <summary>The words the reserved row shows while nothing is dragged.</summary>
    internal const string DragHint = "Drag a flight by its ≡ to set its level and place";

    /// <summary>Where a drop would put the dragged flight: the gap (the index of the row it goes before, and whether it is the gap above a band's header), the level and the neighbour.</summary>
    internal sealed record DropPlace(int Before, bool AboveHeader, IssuePriority? Level, string? Neighbour, bool After, bool Stays)
    {
        /// <summary>Why the node would refuse this drop; null when it would take it. A refused drop sends nothing.</summary>
        public string? Refused { get; init; }

        /// <summary>What the drop does, in words.</summary>
        public string Words => Refused is { } why ? $"Drop: refused, {why}"
            : Stays ? "Drop: stays where it is"
            : Neighbour is null ? $"Drop: {PlayRule.BandName(Level)}, first"
            : $"Drop: {PlayRule.BandName(Level)}, {(After ? "after" : "before")} {Neighbour}";
    }

    private string? _dragKey;
    private DropPlace? _drop;

    /// <summary>The key of the flight being dragged (its code and node), or null.</summary>
    internal string? Dragging => _dragKey;

    /// <summary>Where the drag in progress would drop now, null outside the list.</summary>
    internal DropPlace? Drop => _drop;

    /// <summary>The list's scrolled viewport and offset, for the edge scroll's test.</summary>
    internal RectF32 ListViewport => _scroll.Viewport;

    internal float ListOffset => _scroll.Offset;

    private static string DragKeyOf(FlightLine line) => line.Code + "|" + (line.Node?.Name ?? "");

    /// <summary>Whether the grips show at all: the banded list, in a window that can command and has a node to send to.</summary>
    private bool GripsShown => Banded && CanCommand && OnAction is not null;

    /// <summary>Whether <paramref name="line"/> can be dragged: grips shown, not stale, and its node is one this window commands. A flight that is done (one a jump keeps in the list) has no place to be dragged to.</summary>
    private bool DragOffered(FlightLine line) => GripsShown && !PlayRule.IsDone(line) && line.Stale is null && WatchOnly(line) is null;

    private Layout.Node? Grip(FlightLine line) =>
        DragOffered(line)
            ? Layout.Builder.Text("≡", 15f, P.Dim, TextAlign.Center).WFixed(GripWidth).BgHover(RowHoverBg)
                .WithTooltip("Drag to set the flight's level and place: drop it in a band, between flights")
                .Pressable(new HitResult.ButtonHit("flights:drag:" + DragKeyOf(line)), press => BeginDrag(line, press), CursorKind.Move)
            : null;

    internal DragCapture? BeginDrag(FlightLine line, PointerPress press) =>
        RowDrag.Begin(press, DragOffered(line),
            () =>
            {
                _dragKey = DragKeyOf(line);
                _drop = null;
                Presses.Changed?.Invoke();
            },
            move =>
            {
                ScrollAtEdge(move);
                var next = DropAt(line, move.X, move.Y);
                if (next != _drop)
                {
                    _drop = next;
                    Presses.Changed?.Invoke();
                }
            },
            release =>
            {
                var drop = DropAt(line, release.X, release.Y);
                _dragKey = null;
                _drop = null;
                Presses.Changed?.Invoke();
                if (drop is { Stays: false, Refused: null } place && DragOffered(line) && Presses.PendingOf(OrderKey(line.Code)) is null)
                {
                    _ = RunOrder(FlightAction.Place(line, place.Level, place.Neighbour, place.After), line.Code);
                }
            },
            () =>
            {
                _dragKey = null;
                _drop = null;
                Presses.Changed?.Invoke();
            });

    // A pointer near the list's top or bottom edge scrolls it, a step on each move (the moves drive it: no timer).
    private void ScrollAtEdge(PointerMove move)
    {
        if (RowDrag.EdgeStep(_scroll.Viewport, move.X, move.Y, EdgeScrollBand) is var step and not 0)
        {
            _scroll.HandleInput(new InputEvent.Scroll(-step * 0.34f, move.X, move.Y));
        }
    }

    /// <summary>The drop at a pointer: the gap its place in the painted list names, null where it is outside the list.</summary>
    internal DropPlace? DropAt(FlightLine dragged, float x, float y)
    {
        var lines = _screen.Lines;
        var own = -1;
        for (var i = 0; i < lines.Count; i++)
        {
            if (DragKeyOf(lines[i]) == DragKeyOf(dragged))
            {
                own = i;
                break;
            }
        }
        if (own < 0 || GapAt(x, y, lines) is not var (before, above))
        {
            return null;
        }
        var level = above ? lines[before - 1].Band : lines[before].Band;
        if (level == lines[own].Band && (before == own || before == own + 1))
        {
            return new DropPlace(before, above, level, null, false, Stays: true);
        }
        var node = dragged.Node?.Key ?? "";
        string? neighbour = null;
        var after = false;
        var nearest = int.MaxValue;
        for (var j = 0; j < lines.Count; j++)
        {
            // Only a waiting flight whose own level is the band's: the node refuses any other (#2188).
            if (j == own || PlayRule.IsDone(lines[j]) || lines[j].Band != level || lines[j].Level != level || (lines[j].Node?.Key ?? "") != node)
            {
                continue;
            }
            // The upper flight counts its rows up to the gap, the lower one its rows down from it: a tie goes to the upper (after it).
            var upper = j < before;
            var distance = upper ? before - j : j - before + 1;
            if (distance < nearest || (distance == nearest && upper && !after))
            {
                nearest = distance;
                neighbour = lines[j].Code;
                after = upper;
            }
        }
        var pulled = level == lines[own].Band ? PulledRefusal(lines[own]) : null;
        return new DropPlace(before, above, level, neighbour, after, Stays: false) { Refused = pulled ?? Refusal(lines[own], level, neighbour, after) };
    }

    // The gap under a pointer, from what was painted: the index of the row it goes before (0 to the row count), and whether it is the gap above a band's
    // header (the end of the band above) rather than below it (the start of the band under it). A row's upper half is the gap above it, its lower half the
    // gap under it; a header's upper half is above it, its lower half below it. Null outside the list's viewport.
    private (int Before, bool Above)? GapAt(float x, float y, IReadOnlyList<FlightLine> lines)
    {
        if (!_scroll.Viewport.Contains(x, y) || lines.Count == 0)
        {
            return null;
        }
        var regions = new List<ClickableRegion>();
        CollectPaintedRegions(regions);
        var rows = new SortedDictionary<int, (float Y, float Height)>();
        var headers = new Dictionary<int, (float Y, float Height)>();
        foreach (var region in regions)
        {
            if (region is { Result: HitResult.ListItemHit { ListId: ListId } item })
            {
                rows[item.Index] = (region.Y, region.Height);
            }
            else if (region is { Result: HitResult.ButtonHit hit } && hit.Action.StartsWith(BandHit, StringComparison.Ordinal)
                && int.TryParse(hit.Action.AsSpan(BandHit.Length), System.Globalization.CultureInfo.InvariantCulture, out var index))
            {
                headers[index] = (region.Y, region.Height);
            }
        }
        if (rows.Count == 0)
        {
            return null;
        }
        (int, bool) Gap(int before, bool above)
        {
            // Above a header only where a header is: between two rows of one band the gap is just the gap.
            above = above && (before >= lines.Count || (before > 0 && lines[before].Band != lines[before - 1].Band));
            return (before, above || before >= lines.Count);
        }
        var first = rows.First();
        if (y < first.Value.Y && !(headers.TryGetValue(first.Key, out var top) && y >= top.Y))
        {
            return Gap(first.Key, false);
        }
        foreach (var (index, (rowY, rowHeight)) in rows)
        {
            if (headers.TryGetValue(index, out var header) && y >= header.Y && y < header.Y + header.Height)
            {
                return y < header.Y + header.Height / 2f ? Gap(index, true) : Gap(index, false);
            }
            if (y >= rowY && y < rowY + rowHeight)
            {
                return y < rowY + rowHeight / 2f ? Gap(index, false) : Gap(index + 1, true);
            }
        }
        return Gap(rows.Last().Key + 1, true);
    }

    /// <summary>The hit id prefix of a band header, so the painted list says where each band starts (the digits are the index of its first row).</summary>
    internal const string BandHit = "flights:band:";

    /// <summary>The ink of the insertion line: whichever of the accents reads best on the worst of the grounds it is drawn over.</summary>
    internal static RGBAColor32 GapInk(Palette p) =>
        new[] { p.Link, p.Bright, p.Held, p.Flying }.MaxBy(c => new[] { p.Ground, p.RowAltBg, p.RowFocusBg, p.RowHoverBg, p.HeaderBg }.Min(bg => Contrast.Ratio(c, bg)));

    // Which edge of row <index> carries the insertion line now: 1 its top, 2 its bottom, 0 none.
    private int GapEdge(int index, int count) =>
        _drop is { Stays: false, Refused: null } drop
            ? drop.Before < count && !drop.AboveHeader && drop.Before == index ? 1
              : drop.Before - 1 == index && (drop.AboveHeader || drop.Before >= count) ? 2 : 0
            : 0;

    /// <summary>The reserved row: what a drop does while one is dragged, else how to drag.</summary>
    private Layout.Node DropWordsRow()
    {
        var words = _drop?.Words ?? (_dragKey is null ? DragHint : "Drop: outside the list, nothing changes");
        return Layout.Builder.HStack(Whole(Layout.Builder.Text(words, 12f, BandInk(P)).WStar(), words, 0))
            .Pad(Gutter, 0f).RowH(DropWordsHeight).Bg(P.HeaderBg);
    }
}
