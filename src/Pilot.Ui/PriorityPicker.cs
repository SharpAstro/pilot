using DIR.Lib;
using Pilot.Contracts;

namespace Pilot.Ui;

/// <summary>
/// The priority dropdown (PIL1491), declared once for every page that sets an issue's priority: a pill that reads the current level
/// ('Priority: High ▾', or 'Priority…' when none is set) and, open, the four levels plus a clear choice with the current one lit and marked with a check (the Ideas board shares this, so it shows the mark too).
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

    /// <summary>The picker's lit colours (the open pill and the current choice): one source for every page that draws it, and for the Ideas board's other lit pills.</summary>
    internal static (RGBAColor32 Bg, RGBAColor32 Hover) Lit(Palette p) =>
        ReferenceEquals(p, Palette.Night) ? (p.RowFocusBg, p.ButtonHover) : (p.PillLit, p.PillLitHover);

    /// <summary>The picker's plain colours: the closed pill and the other choices.</summary>
    internal static (RGBAColor32 Bg, RGBAColor32 Hover) Tint(Palette p) => (p.Button, p.ButtonHover);

    /// <summary>The closed pill's words.</summary>
    internal static string PillLabel(IssuePriority? current, bool open) =>
        current is { } now ? "Priority: " + IssuePriorities.Name(now) + (open ? " ▴" : " ▾") : "Priority…";

    /// <summary>
    /// The words of the choice for <paramref name="level"/>, the current one marked: the night palette's lit fill is barely told from the
    /// others (about 1.1 to 1), so the colour does not carry the current level alone.
    /// </summary>
    internal static string ChoiceLabel(IssuePriority? level, IssuePriority? current) =>
        (level == current ? "✓ " : "") + (level is { } l ? IssuePriorities.Name(l) : NoPriorityLabel);

    /// <summary>
    /// The pill, then (open) one choice per level and the clear choice, the current one lit and marked; a dead note while <paramref name="busy"/>. A page whose picks go
    /// through its <see cref="Presses"/> passes <paramref name="choice"/>, given each choice's hit and its pill, to make the choice there.
    /// </summary>
    internal static IEnumerable<Layout.Node> Nodes(IssuePriority? current, bool open, bool busy, string prefix, string key, Action toggle, Action<IssuePriority?> pick,
        Func<string, Func<Layout.Node>, Layout.Node>? choice = null)
    {
        if (busy)
        {
            yield return CardsView<TSurface>.Dead(BusyLabel);
            yield break;
        }
        yield return Layout.Builder.Button(PillLabel(current, open), open ? Layout.ButtonKind.Accent : Layout.ButtonKind.Standard, toggle, UiThemes.Current, hit: new HitResult.ButtonHit(ToggleHit(prefix, key)));
        if (!open)
        {
            yield break;
        }
        foreach (var level in new IssuePriority?[] { IssuePriority.Urgent, IssuePriority.High, IssuePriority.Medium, IssuePriority.Low, null })
        {
            var chosen = level;
            var hit = PickHit(prefix, key, chosen);
            Layout.Node Idle() => Layout.Builder.Button(ChoiceLabel(chosen, current), current == chosen ? Layout.ButtonKind.Accent : Layout.ButtonKind.Standard, () => pick(chosen), UiThemes.Current, hit: new HitResult.ButtonHit(hit));
            yield return choice is { } through ? through(hit, Idle) : Idle();
        }
    }
}
