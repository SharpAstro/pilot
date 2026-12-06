using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Ui;

namespace Pilot.Gui.Tests;

/// <summary>
/// Names the header bars' segments the way the separate pills were named (PIL1713): <c>nodes:all</c>, <c>nodes:&lt;key&gt;</c>,
/// <c>play:in-play</c>, <c>play:everything</c>. The bars' segments carry the library's own list-item hit (that is what puts them on
/// the Left/Right walk; a segment with a hit of its own is off it), so a test names one by its place in its bar.
/// </summary>
internal static class HeaderBar
{
    /// <summary>The keys a test's node choices usually have, in order.</summary>
    private static readonly string[] DefaultKeys = ["a", "b", "c"];

    /// <summary>The action name of a header bar's segment hit, or null where the hit is not one.</summary>
    public static string? ActionOf(HitResult? hit, string[]? keys = null)
    {
        if (hit is not HitResult.ListItemHit list)
        {
            return null;
        }
        keys ??= DefaultKeys;
        if (list.ListId == PlayFilter.BarListId)
        {
            return list.Index == 0 ? "play:in-play" : "play:everything";
        }
        if (list.ListId == NodeFilter.BarListId)
        {
            return list.Index == 0 ? "nodes:all" : $"nodes:{keys[list.Index - 1]}";
        }
        return null;
    }

    /// <summary>Whether <paramref name="node"/> is what <paramref name="action"/> names: a button with that action, or a header bar's segment of that name.</summary>
    public static bool Is(Layout.Node node, string action, string[]? keys = null) =>
        node.Hit is HitResult.ButtonHit b ? b.Action == action : ActionOf(node.Hit, keys) == action;
}
