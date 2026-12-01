using DIR.Lib;
using Pilot.Contracts;

namespace Pilot.Ui;

/// <summary>
/// The priority dropdown (PIL1491), declared once for every page that sets an issue's priority: a pill that reads the current level
/// ('Priority: High ▾', or 'Priority…' when none is set) and, open, the four levels plus a clear choice with the current one lit.
/// A page calls <see cref="Nodes"/> and owns only the open flag and what picking does; none draws these itself.
/// </summary>
internal static class PriorityPicker<TSurface>
{
    /// <summary>The label of the choice that clears the Priority field.</summary>
    internal const string NoPriorityLabel = "No priority";

    /// <summary>What the pill says while the node has a pick.</summary>
    internal const string BusyLabel = "Setting priority…";

    /// <summary>The id of the pill that opens and closes the list.</summary>
    internal static string ToggleHit(string prefix, string key) => $"{prefix}:priority:{key}";

    /// <summary>The id of the choice for <paramref name="level"/>; null is the clear choice.</summary>
    internal static string PickHit(string prefix, string key, IssuePriority? level) =>
        $"{prefix}:priority-{(level is { } l ? l.ToString().ToLowerInvariant() : "none")}:{key}";

    /// <summary>The closed pill's words.</summary>
    internal static string PillLabel(IssuePriority? current, bool open) =>
        current is { } now ? "Priority: " + IssuePriorities.Name(now) + (open ? " ▴" : " ▾") : "Priority…";

    /// <summary>The pill, then (open) one choice per level and the clear choice; a dead note while <paramref name="busy"/>.</summary>
    internal static IEnumerable<Layout.Node> Nodes(IssuePriority? current, bool open, bool busy, string prefix, string key, Action toggle, Action<IssuePriority?> pick,
        (RGBAColor32 Bg, RGBAColor32 Hover) tint, (RGBAColor32 Bg, RGBAColor32 Hover) lit, RGBAColor32 text)
    {
        if (busy)
        {
            yield return CardsView<TSurface>.Dead(BusyLabel);
            yield break;
        }
        yield return CardsView<TSurface>.Pill(PillLabel(current, open), ToggleHit(prefix, key), toggle, open ? lit : tint, text);
        if (!open)
        {
            yield break;
        }
        foreach (var level in new IssuePriority?[] { IssuePriority.Urgent, IssuePriority.High, IssuePriority.Medium, IssuePriority.Low, null })
        {
            var chosen = level;
            yield return CardsView<TSurface>.Pill(chosen is { } l ? IssuePriorities.Name(l) : NoPriorityLabel, PickHit(prefix, key, chosen), () => pick(chosen), current == chosen ? lit : tint, text);
        }
    }
}
