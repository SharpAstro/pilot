using DIR.Lib;
using SharpAstro.AppShell;

namespace Pilot.Buddy;

/// <summary>
/// Whether the desktop is dark and what its accent colour is, read through AppShell (<see cref="DesktopAppearance"/> and <see cref="DesktopAccent"/>),
/// the same source Pilot.Gui uses. A reason, never an exception, where there is none (not Windows, no value), so the cat falls back to the bright
/// palette and the built-in blue.
/// </summary>
public static class BuddyTheme
{
    /// <summary>What the desktop says, or why it says nothing.</summary>
    public sealed record Reading(bool Dark, RGBAColor32? Accent, string? Reason);

    /// <summary>Reads the desktop's theme and accent now.</summary>
    public static Reading Read()
    {
        var dark = DesktopAppearance.IsDark;
        var accent = DesktopAccent.For(dark) is { } c ? new RGBAColor32(c.R, c.G, c.B, 0xff) : (RGBAColor32?)null;
        var reason = DesktopAppearance.Reason ?? DesktopAccent.Reason;
        return new Reading(dark, accent, reason);
    }

    /// <summary>The palette for a reading: dark or bright, the accent the desktop picks for this chrome.</summary>
    public static BuddyPalette PaletteFor(Reading reading) => BuddyPalette.For(reading.Dark, reading.Accent);
}
