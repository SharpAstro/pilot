using DIR.Lib;

namespace Pilot.Ui;

// The wheel over the Flights map, given to it ahead of the router (#747).
internal sealed partial class FlightsView<TSurface>
{
    /// <summary>
    /// The wheel over the map, for the chrome to give it ahead of the router (#747): on a window shorter than the page's floor the whole page sits in a
    /// scroll, and the router gave that scroll the wheel, so the map never panned there. Over the open layer menu it is left to the router, for the menu's
    /// own list, as before. True when the map took it (a pan, or Ctrl+wheel's zoom).
    /// </summary>
    internal bool TakesMapWheel(InputEvent.Scroll wheel)
    {
        if (IsDetailOpen || Wizard.IsOpen)
        {
            return false;
        }
        if (_layersOnShow)
        {
            MapLayers.Palette.NotePointer(wheel.X, wheel.Y);
            if (MapLayers.Palette.IsEngaged)
            {
                return false;
            }
        }
        return HandleMapScroll(wheel);
    }
}
