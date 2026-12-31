using System.Collections.Immutable;
using DIR.Lib;

namespace Pilot.Ui;

/// <summary>
/// What the person looks at on the Settings page stays where it is when something above it comes late or changes its height, as the setup checks do, which take
/// seconds to run: the list is scrolled by as much as the rows in view have moved. Not at the very top, so that what comes in there is seen.
/// </summary>
internal sealed partial class SettingsView<TSurface>
{
    // The headings and rows of the tree just built, in order, and the names of all that were built: a row has the same name in every tree.
    private List<Layout.Node> _order = [];
    private Dictionary<Layout.Node, string> _names = new(ReferenceEqualityComparer.Instance);
    private string _section = "";

    // Where the rows that the last frame arranged begin and end in the list.
    private List<(string Name, float Start, float End)> _laid = [];

    // The row that is on its way back to its place: where it began, and how far down the list the view was.
    private (string Name, float Start, float Offset)? _keeping;

    // A section's heading was anchored just before it is added.
    private void Name(Part part, Layout.Node node, string? title)
    {
        if (part == Part.Section)
        {
            _names[node] = _section = _jumps[^1].Key;
        }
        else if (title is not null)
        {
            _names[node] = $"{_section}/{title}";
        }
    }

    // A jump moved the list to where the person wants it. What was in view before is not looked for any more: the group that the jump opened may have pushed it down, and the list would go after it.
    private void LeavePlace() => (_keeping, _laid) = (null, []);

    // <paramref name="top"/>: where the view was to begin, before the layout cut that to a list that is shorter now. True when the list was moved and the page wants painting again.
    private bool KeepInPlace(ImmutableArray<Layout.ArrangedNode<float>> arranged, float top)
    {
        var laid = new List<(string Name, float Start, float End)>();
        foreach (var a in arranged)
        {
            if (_names.TryGetValue(a.Node, out var name))
            {
                var (start, end) = _scroll.ContentExtentOf(new RectF32(a.Bounds.X, a.Bounds.Y, a.Bounds.Width, a.Bounds.Height));
                laid.Add((name, start, end));
            }
        }
        _keeping ??= InView(top);
        if (_keeping is not { } row)
        {
            _laid = laid;
            return false;
        }
        var offset = _scroll.AtomOffset;
        if (laid.FindIndex(l => l.Name == row.Name) is >= 0 and var at)
        {
            (_keeping, _laid) = (null, laid);
            var moved = laid[at].Start - row.Start;
            // Less than a pixel is the layout's rounding, and taking it up would hold a slow scroll back.
            if (MathF.Abs(moved) >= 1f || row.Offset != top)
            {
                _scroll.AtomOffset = (int)MathF.Round(row.Offset + moved);
            }
            return _scroll.AtomOffset != offset;
        }
        if (StepToward(_order.FindIndex(n => NameOf(n) == row.Name), laid.Select(l => _order.FindIndex(n => NameOf(n) == l.Name))))
        {
            return true;
        }
        (_keeping, _laid) = (null, laid);
        return false;
    }

    private string? NameOf(Layout.Node node) => _names.GetValueOrDefault(node);

    private int PlaceOf(Layout.Node node) => _order.FindIndex(n => ReferenceEquals(n, node));

    // The section that a row or a heading is in, by its name: a heading has that of its section, and a row's begins with it.
    private static string SectionOf(string name) => name.IndexOf('/') is >= 0 and var end ? name[..end] : name;

    // The first of the rows in view that is on the page still: the one that stood for the checks is not, once they are there.
    private (string Name, float Start, float Offset)? InView(float top)
    {
        if (top <= 0f)
        {
            return null;
        }
        var there = _order.Select(NameOf).ToHashSet();
        foreach (var (name, start, end) in _laid)
        {
            if (end > top && start < top + _scroll.Viewport.Height && there.Contains(name))
            {
                return (name, start, top);
            }
        }
        return null;
    }

    // The layout arranges only what lies near the view, so what is far away has no frame: moves the list a view toward it, given the places in their order of
    // the one wanted and of those arranged. False when that leads nowhere.
    private bool StepToward(int wanted, IEnumerable<int> arranged)
    {
        var first = arranged.Where(static i => i >= 0).DefaultIfEmpty(-1).Min();
        if (wanted < 0 || first < 0)
        {
            return false;
        }
        var offset = _scroll.AtomOffset;
        var step = MathF.Max(1f, _scroll.Viewport.Height);
        _scroll.AtomOffset = (int)MathF.Round(_scroll.Offset + (first > wanted ? -step : step));
        return _scroll.AtomOffset != offset;
    }
}
