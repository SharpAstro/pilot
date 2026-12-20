using DIR.Lib;

namespace Pilot.Ui;

/// <summary>
/// The one drag gesture the ideas board (an item onto a milestone) and the Flights page (a flight to its place) both use: a
/// left press lifts the row, every move says where the pointer is, and the release is the drop. Written here, not twice;
/// it belongs in DIR.Lib and is filed there (pilot follow-up SharpAstro/DIR.Lib), kept in Pilot.Ui until that package is out.
/// </summary>
internal static class RowDrag
{
    /// <summary>
    /// Starts a drag from <paramref name="press"/>: null (declined, nothing lifted) unless it is the left button and
    /// <paramref name="allowed"/>. <paramref name="lifted"/> runs at once, <paramref name="moved"/> on each move and
    /// <paramref name="dropped"/> once, on the release, after which the capture is spent.
    /// </summary>
    public static DragCapture? Begin(PointerPress press, bool allowed, Action lifted, Action<PointerMove> moved, Action<PointerMove> dropped)
    {
        if (press.Button != MouseButton.Left || !allowed)
        {
            return null;
        }
        lifted();
        return new DragCapture(moved, dropped);
    }

    /// <summary>The picks a pointer near a scroll viewport's edge scrolls by: -1 near the top, +1 near the bottom, 0 elsewhere (including outside it).</summary>
    public static int EdgeStep(RectF32 viewport, float x, float y, float edge)
    {
        if (!viewport.Contains(x, y))
        {
            return 0;
        }
        return y < viewport.Y + edge ? -1 : y > viewport.Y + viewport.Height - edge ? 1 : 0;
    }
}
