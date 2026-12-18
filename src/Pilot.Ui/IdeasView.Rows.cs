using DIR.Lib;
using Pilot.Contracts;

namespace Pilot.Ui;

// The item rows (List and Canvas), the tree grid's rows and its detail, kept across frames while what their build reads stands (DIR.Lib KeptRows, as
// SessionsView, FlightsView, FleetView and HomeView keep theirs, #1428): a repeat frame builds and measures no row, and a scrolled stack can skip
// re-measuring a row whose node is the same instance. A key holds everything the build reads; a handler in a row reads state when it runs and captures
// nothing computed at build time that is not in the key.
internal sealed partial class IdeasView<TSurface>
{
    private readonly KeptRows<string, ItemKey> _keptItems = new();
    private readonly KeptRows<string, TreeKey> _keptTree = new();
    private readonly ColumnsShape _shape = new();
    private int _builtOpen;

    /// <summary>How many rows (item rows, tree rows and the detail) were built since the view was made: the observable for "an unchanged row builds nothing".</summary>
    internal int RowBuilds => _keptItems.Builds + _keptTree.Builds + _builtOpen;

    /// <summary>
    /// A board item compared by what it holds: a fresh read of the same ideas makes new Images, Designs and Reasons arrays, which a record compares by reference.
    /// </summary>
    internal readonly struct ItemContent(BoardItem item) : IEquatable<ItemContent>
    {
        public BoardItem Item { get; } = item;

        public bool Equals(ItemContent other) => Same(Item, other.Item);

        public override bool Equals(object? obj) => obj is ItemContent other && Equals(other);

        public override int GetHashCode() => Item.Key.GetHashCode(StringComparison.Ordinal);

        internal static bool Same(BoardItem a, BoardItem b)
        {
            if (ReferenceEquals(a, b))
            {
                return true;
            }
            if (a.Idea is null != b.Idea is null || (a with { Idea = null }) != (b with { Idea = null }))
            {
                return false;
            }
            return a.Idea is not { } x || b.Idea is not { } y || ReferenceEquals(x, y) || SameIdea(x, y);
        }

        private static bool SameIdea(IdeaRow x, IdeaRow y) =>
            (x with { Images = [], Designs = [] }) == (y with { Images = [], Designs = [] })
            && x.Images.AsSpan().SequenceEqual(y.Images) && x.Designs.AsSpan().SequenceEqual(y.Designs);
    }

    // Which view an item row is kept for: the same item is a row of the list, a card of the canvas and the tree's detail, each its own node.
    private const string ListRows = "list:";
    private const string CanvasRows = "canvas:";
    private const string DetailRows = "detail:";

    private sealed record ItemKey(ItemContent Item, BoardSectionKind Kind, bool Compact, bool Grip, string? Flight, IssueReadiness? Readiness, string? ReadyAge,
        ItemSuggestion? Suggestion, int Busy, bool Dragging, bool PriorityOpen, int Handlers, string? Pending, (string Hit, bool Refused)? Mark, string? Refusal, string? Doing,
        string Notices, string Pictures, Same Palette, Same Current, Same Theme);

    private sealed record TreeKey(ItemContent Item, bool Odd, bool Selected, bool Dragging, bool Grip, string Columns, string? Flight, IssueReadiness? Readiness, int Handlers,
        Same Palette, Same Current, Same Theme);

    // The host's design opener as a handler that reads OnDesign when it runs: a kept row must not hold the delegate of the frame it was built in.
    private Action<string>? DesignOpener => OnDesign is null ? null : id => OnDesign?.Invoke(id);

    private int HandlersOf() =>
        (Send is not null ? 1 : 0) | (OnChatAbout is not null ? 2 : 0) | (OnDesign is not null ? 4 : 0) | (OnFlight is not null ? 8 : 0) | (OnOpen is not null ? 16 : 0) | (Cells ? 32 : 0);

    // The verbs that can be working on an item, one bit each, as the row's buttons read them (Buttons, ReadinessRows, SuggestionOf).
    private static readonly string[] BusyVerbs = ["ready:", "suggest:", "pin:", "flight:", "accept:", "priority:", "design-mark:"];

    private int BusyOf(BoardItem item)
    {
        var bits = 0;
        for (var i = 0; i < BusyVerbs.Length; i++)
        {
            if (IsBusy(BusyVerbs[i] + item.Key))
            {
                bits |= 1 << i;
            }
        }
        return bits;
    }

    // The picture state of each of the idea's images as the gallery reads it: failed, shown or still coming.
    private string PicturesOf(IdeaRow? idea) =>
        idea is { Images.Length: > 0 } ? Gallery.StateOf(CopiesOf(idea)) : "";

    // The newer design versions the idea's flight is behind (DesignNotices), as one string: none is the empty one.
    private string NoticesKey(IdeaRow idea)
    {
        if (NoticesOf(idea) is not { } found || found.Newer.Count == 0)
        {
            return "";
        }
        return found.Flight.Code + "|" + string.Join(',', found.Newer.Select(n => $"{n.Design}:{n.Now}:{n.Built}"));
    }

    // Whether an action is open on the item: its editors change as typed, so such a row is built every frame and not keyed on editor text.
    private bool OpenOn(BoardItem item) =>
        _open is { } open && (item.Idea ?? (open.Mode == Mode.BreakUp ? RowOf(item) : null)) is { } openOn && open.Key == KeyOf(openOn);

    private Layout.Node ItemRow(BoardItem item, BoardSection section, string view, bool compact = false)
    {
        if (OpenOn(item))
        {
            _builtOpen++;
            return BuildItemRow(item, section, compact);
        }
        var idea = item.Idea;
        var pressKey = idea is null ? null : KeyOf(idea);
        var readiness = ReadinessOf(item);
        var mark = pressKey is null ? null : Presses.MarkOf(pressKey);
        var key = new ItemKey(new ItemContent(item), section.Kind, compact, GripShown, FlightCodeOf(item), readiness,
            readiness is null ? null : _screen.AsOf == default ? "" : IdeaIds.Age(readiness.CheckedAt, _screen.AsOf),
            _suggestions.GetValueOrDefault(item.Key), BusyOf(item), _dragging == item.Key, _priorityOpen.Contains(item.Key), HandlersOf(),
            pressKey is null ? null : Presses.PendingOf(pressKey), mark is { } m ? (m.Hit, m.Refused) : null, pressKey is null ? null : Presses.RefusedOf(pressKey),
            pressKey is null ? null : _doing.GetValueOrDefault(pressKey), idea is null ? "" : NoticesKey(idea), PicturesOf(idea),
            new Same(P), new Same(Palette.Current), new Same(UiThemes.Current));
        return _keptItems.Row(view + item.Key, key, _ => BuildItemRow(item, section, compact));
    }

    private Layout.Node TreeRow(BoardItem item, IReadOnlyList<ListColumn> columns, int index)
    {
        var key = new TreeKey(new ItemContent(item), (index & 1) == 1, _selected == item.Key, _dragging == item.Key, GripShown,
            _shape.Of(columns, _table.Saved), FlightCodeOf(item), ReadinessOf(item), HandlersOf(), new Same(P), new Same(Palette.Current), new Same(UiThemes.Current));
        return _keptTree.Row(item.Key, key, _ => BuildTreeRow(item, columns, index));
    }
}
