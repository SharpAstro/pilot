using DIR.Lib;

namespace Pilot.Ui;

/// <summary>
/// What the desktop says the app should look like (PIL1743): its accent for the chrome (null where none is published), whether
/// apps are in dark mode, and the Text size factor (1 = 100%, the factor PilotChrome.TextScale takes). A plain value, so Pilot.Ui takes no AppShell type;
/// Pilot.Gui maps AppShell's snapshot to it.
/// </summary>
public sealed record DesktopLook(RGBAColor32? Accent, bool Dark, float TextScale = 1f);

/// <summary>
/// The one place a desktop look becomes the Standard palette. A watcher thread only marks that the desktop changed; the UI thread calls
/// <see cref="Apply"/> at the start of a frame with the latest look, and an unchanged look is a no-op (no rebuild of the palette or its theme).
/// Night is a window setting, not the desktop's: it keeps <see cref="Palette.Night"/> whatever the accent, since it is a separate palette.
/// </summary>
public sealed class DesktopFollow
{
    private DesktopLook? _applied;

    /// <summary>The look last applied, or null before the first.</summary>
    public DesktopLook? Applied => _applied;

    /// <summary>
    /// Applies <paramref name="look"/> on the calling (UI) thread. Returns what changed from the last applied look
    /// (everything for the first), or null when it is the same look and nothing was done.
    /// </summary>
    public DesktopLookChange? Apply(DesktopLook look)
    {
        var was = _applied;
        if (was is not null && was == look)
        {
            return null;
        }
        var accentChanged = was is null || was.Accent != look.Accent;
        var modeChanged = was is null || was.Dark != look.Dark;
        var scaleChanged = was is null || was.TextScale != look.TextScale;
        if (accentChanged)
        {
            Palette.UseDesktopAccent(look.Accent);
        }
        _applied = look;
        return new DesktopLookChange(accentChanged, modeChanged, scaleChanged);
    }
}

/// <summary>Which parts of the look an <see cref="DesktopFollow.Apply"/> changed.</summary>
public readonly record struct DesktopLookChange(bool Accent, bool Dark, bool TextScale)
{
    /// <summary>The gui.log line for the change.</summary>
    public string Describe(DesktopLook look)
    {
        var parts = new List<string>(3);
        if (Accent)
        {
            parts.Add(look.Accent is { } a ? $"accent #{a.Red:x2}{a.Green:x2}{a.Blue:x2}" : "accent none (built-in blue)");
        }
        if (Dark)
        {
            parts.Add(look.Dark ? "mode dark" : "mode light (Pilot.Gui has no light palette)");
        }
        if (TextScale)
        {
            parts.Add($"text scale {look.TextScale:0.##}");
        }
        return "pilot-gui: desktop look applied: " + string.Join(", ", parts);
    }
}
