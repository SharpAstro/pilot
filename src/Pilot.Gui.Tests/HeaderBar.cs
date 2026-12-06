using DIR.Lib;
using Layout = DIR.Lib.Layout;

namespace Pilot.Gui.Tests;

/// <summary>
/// Names the header bars' segments the way the separate pills were named (PIL1713): <c>nodes:all</c>, <c>nodes:&lt;key&gt;</c>,
/// <c>play:in-play</c>, <c>play:everything</c>. Each segment keeps its own <see cref="HitResult.ButtonHit"/> with that action
/// (<c>NodeFilter.Pills</c>, <c>PlayFilter.Pills</c>; DIR.Lib's Segmented keeps an option's own hit over its list-item one), which
/// also keeps the segments off a page's Left/Right walk, so a test finds a segment by its action as it found a pill.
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
