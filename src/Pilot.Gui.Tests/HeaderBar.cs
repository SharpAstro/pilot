using DIR.Lib;
using Layout = DIR.Lib.Layout;

namespace Pilot.Gui.Tests;

/// <summary>
/// Names the header bars' segments the way the separate pills were named (PIL1713): <c>nodes:all</c>, <c>nodes:&lt;key&gt;</c>,
/// <c>play:in-play</c>, <c>play:everything</c>. Each segment keeps its own <see cref="HitResult.ButtonHit"/> with that action
/// (<c>NodeFilter.Pills</c>, <c>PlayFilter.Pills</c>; DIR.Lib's Segmented keeps an option's own hit over its list-item one), so a
/// test finds a segment by its action as it found a pill. The own hit does not by itself keep the bar off the arrow keys: in 11.128
/// the library still declares the bar's list, which takes a terminal page's Up/Down until DIR.Lib#389.
/// </summary>
internal static class HeaderBar
{
    /// <summary>Whether <paramref name="node"/> is the button or header bar segment whose action is <paramref name="action"/>.</summary>
    public static bool Is(Layout.Node node, string action) =>
        node.Hit is HitResult.ButtonHit b && b.Action == action;

    /// <summary>Whether <paramref name="node"/> is a segment of the node bar or the In play bar.</summary>
    public static bool IsSegment(Layout.Node node) =>
        node.Hit is HitResult.ButtonHit { Action: var action }
        && (action.StartsWith("nodes:", StringComparison.Ordinal) || action.StartsWith("play:", StringComparison.Ordinal));

    /// <summary>Whether <paramref name="node"/> is a segment of the node bar.</summary>
    public static bool IsNodeSegment(Layout.Node node) =>
        node.Hit is HitResult.ButtonHit { Action: var action } && action.StartsWith("nodes:", StringComparison.Ordinal);
}
