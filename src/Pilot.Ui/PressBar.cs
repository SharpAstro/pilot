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
    /// </summary>
    public static Layout.Node Build(Presses presses, ListCursor cursor, string listId, IReadOnlyList<(string Label, string Action)> items, int chosen, Action<int> pick)
    {
        var pending = -1;
        for (var i = 0; i < items.Count && pending < 0; i++)
        {
            pending = presses.PendingOf(items[i].Action) is null ? -1 : i;
        }
        var options = new Layout.ButtonGroupOption<int>[items.Count];
        for (var i = 0; i < items.Count; i++)
        {
            Presses.MarkMade(items[i].Action);
            options[i] = new Layout.ButtonGroupOption<int>(i, items[i].Label) { Hit = new HitResult.ButtonHit(items[i].Action), DisabledReason = pending >= 0 ? "Waiting for the node" : null };
        }
        return Layout.Builder.Segmented<int>(options, pending >= 0 ? pending : chosen, pick, UiThemes.Current, cursor, listId, SegmentedLook.Accent, wrap: true, fontSize: 12f);
    }
}
