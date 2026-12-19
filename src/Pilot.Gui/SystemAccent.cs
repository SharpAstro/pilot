using DIR.Lib;
using SharpAstro.AppShell;

namespace Pilot.Gui;

/// <summary>
/// The desktop's accent for the GUI's dark chrome, read through AppShell (<see cref="DesktopAccent"/>) instead of pilot's own registry reader.
/// AppShell reads the registry itself and keeps the answer live; <see cref="LogOnce"/> touches it at startup so the first read is not on the render thread.
/// </summary>
internal static class SystemAccent
{
    /// <summary>
    /// The accent step matched to the chrome in use (AppShell: Light2 on dark chrome, Dark1 on light, as design-language.md section 1 says),
    /// or null where none is published (see <see cref="Reason"/>).
    /// </summary>
    public static RGBAColor32? For(bool dark) => Map(DesktopAccent.For(darkChrome: dark));

    /// <summary>The accent for the chrome the desktop is in now.</summary>
    public static RGBAColor32? Current => For(DesktopAppearance.IsDark);

    /// <summary>AppShell's colour as pilot's, drawn opaque; null stays null.</summary>
    internal static RGBAColor32? Map(AccentColor? c) => c is { } v ? new RGBAColor32(v.R, v.G, v.B, 0xff) : null;

    /// <summary>The line gui.log gets when there is no accent.</summary>
    internal static string NoAccentLine(string? reason) => $"pilot-gui: no desktop accent colour: {reason}";

    /// <summary>Why there is no accent; null when there is one.</summary>
    public static string? Reason => DesktopAccent.Reason;

    private static int _logged;

    /// <summary>Says once, at startup, why there is no desktop accent; nothing when there is one.</summary>
    public static void LogOnce(Action<string> log)
    {
        if (Current is null && Interlocked.Exchange(ref _logged, 1) == 0)
        {
            log(NoAccentLine(Reason));
        }
    }
}
