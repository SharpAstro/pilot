using DIR.Lib;

namespace Pilot.Ui;

/// <summary>
/// One-of-few as the library's accent Segmented bar, each segment its own hit, built once for the Settings page and the chat's model switch: while a
/// segment's press is with the node that one shows chosen and the bar takes no press (every segment says it waits for the node).
/// </summary>
internal static class PressBar
{
    /// <summary>
    /// The bar of <paramref name="items"/> (label and the press key and hit of its segment). <paramref name="chosen"/> is the node's answer, never the
    /// click: a pressed segment reads chosen only as long as its press is with the node. <paramref name="pick"/> gets the index of a pressed segment.
    /// <paramref name="keyPrefix"/> goes before a segment's action to make its press key, for a bar whose presses go to one of several nodes (the hit stays
    /// the same on each). <paramref name="waiting"/> makes the bar take no press while another bar's press is with the node. <paramref name="tooltip"/> says what the bar is for,
    /// on its pixel and its cell form alike.
    /// </summary>
    public static Layout.Node Build(Presses presses, ListCursor cursor, string listId, IReadOnlyList<(string Label, string Action)> items, int chosen, Action<int> pick,
        string keyPrefix = "", bool waiting = false, string? tooltip = null)
    {
        var pending = -1;
        for (var i = 0; i < items.Count && pending < 0; i++)
        {
            pending = presses.PendingOf(keyPrefix + items[i].Action) is null ? -1 : i;
        }
        var options = new Layout.ButtonGroupOption<int>[items.Count];
        for (var i = 0; i < items.Count; i++)
        {
            Presses.MarkMade(items[i].Action);
            options[i] = new Layout.ButtonGroupOption<int>(i, items[i].Label) { Hit = new HitResult.ButtonHit(items[i].Action), DisabledReason = pending >= 0 || waiting ? "Waiting for the node" : null };
        }
        var bar = Layout.Builder.Segmented<int>(options, pending >= 0 ? pending : chosen, pick, UiThemes.Current, cursor, listId, SegmentedLook.Accent, wrap: true, fontSize: 12f);
        if (tooltip is null)
        {
            return bar;
        }
        // The cell form is a tree of its own, so what is set on the bar is not on it.
        var told = bar.WithTooltip(tooltip, Layout.DockSide.Top);
        return bar.CellForm is { } cells
            ? told.OrInCells((cells.NarrowForm is { } narrow ? cells.OrWhenNarrow(narrow.WithTooltip(tooltip, Layout.DockSide.Top)) : cells).WithTooltip(tooltip, Layout.DockSide.Top))
            : told;
    }
}
