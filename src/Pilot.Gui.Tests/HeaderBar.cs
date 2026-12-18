using Console.Lib;
using DIR.Lib;
using Layout = DIR.Lib.Layout;

namespace Pilot.Gui.Tests;

/// <summary>
/// Names the header bars' segments the way the separate pills were named (PIL1713): <c>nodes:all</c>, <c>nodes:&lt;key&gt;</c>,
/// <c>play:in-play</c>, <c>play:planned</c>, <c>play:everything</c>. Each segment keeps its own <see cref="HitResult.ButtonHit"/> with that action
/// (<c>NodeFilter.Pills</c>, <c>PlayFilter.Pills</c>; DIR.Lib's Segmented keeps an option's own hit over its list-item one), so a
/// test finds a segment by its action as it found a pill. Since DIR.Lib 11.129 (#389) the own hits also keep the bar off the arrow
/// keys: a bar whose every segment has its own hit declares no list (11.128 declared it, and it took a terminal page's Up/Down).
/// </summary>
internal static class HeaderBar
{
    /// <summary>Whether <paramref name="node"/> is the button or header bar segment whose action is <paramref name="action"/>.</summary>
    public static bool Is(Layout.Node node, string action) =>
        node.Hit is HitResult.ButtonHit b && b.Action == action;

    /// <summary>
    /// What a header says of what In play hides (<c>3 landed hidden: click to show everything</c>): the tooltip of its icon and number, none when nothing
    /// is hidden. <paramref name="action"/> names the page's clause: <c>flights:play-all</c>, <c>jobs:play-all</c>.
    /// </summary>
    public static string? HiddenSaid(Layout.Node tree, string action = "flights:play-all") =>
        Layout.Engine.Arrange(tree, new Rect<int>(0, 0, 200, 50), CellMeasureContext.PixelAuthored).Select(a => a.Node).FirstOrDefault(n => Is(n, action))?.Tooltip;

    /// <summary>Whether <paramref name="node"/> is a segment of the node bar or the In play bar.</summary>
    public static bool IsSegment(Layout.Node node) =>
        node.Hit is HitResult.ButtonHit { Action: var action }
        && (action.StartsWith("nodes:", StringComparison.Ordinal) || action.StartsWith("play:", StringComparison.Ordinal));

    /// <summary>Whether <paramref name="node"/> is a segment of the node bar.</summary>
    public static bool IsNodeSegment(Layout.Node node) =>
        node.Hit is HitResult.ButtonHit { Action: var action } && action.StartsWith("nodes:", StringComparison.Ordinal);
}
