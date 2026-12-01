using Pilot.Ui;

namespace Pilot.Gui.Tests;

/// <summary>
/// The room the collapsed For you bar takes from a page beside the rail (#1184, PIL1205, #1421). The bell is on the rail (PIL1205), and
/// since #1421 the collapsed bar is a thin full-height strip at the window's right edge whose column is reserved, so the page is the window less the strip.
/// A test written for the page a window of some width gave, and about that page rather than the window, asks for <see cref="Beside"/>
/// that width: at DPI 1 its page is as wide as it was.
/// </summary>
internal static class PageRoom
{
    /// <summary>The collapsed bar's width in design units: the edge strip's reserved column (#1421), so Beside is the window and the strip.</summary>
    public static readonly int Width = (int)Pilot.Ui.NotificationsHost.StripWidth;

    /// <summary>A window <paramref name="window"/> wide with the collapsed bar's room added.</summary>
    public static int Beside(int window) => window + Width;
}
