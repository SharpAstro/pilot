using DIR.Lib;

namespace Pilot.Ui;

/// <summary>
/// Paints the For you bar's frame over the page (PIL1184): the toasts while the bar is collapsed, the edge strip and
/// the open bar's header row (its pin). The window's pages and the cards panel are the chrome's own leaves, so they paint nothing here; the
/// panel is drawn after this layer, over it. The layer registers the strip's and the row's regions with the router, and is listed
/// among the widgets after the page and before the cards panel, so the strip and the open bar take the input over the page beneath.
/// It stands on <see cref="PilotWidgetBase{TSurface}"/> so the live text check sees the toasts as it sees every page (a toast's lines drew
/// over each other on SE1, 2026-11-23, and nothing reported it).
/// </summary>
internal sealed class NotificationsLayer<TSurface>(Renderer<TSurface> renderer) : PilotWidgetBase<TSurface>(renderer)
{
    // Kept between frames (PIL1443): the frame is built again only when what NotificationsHost.Frame reads moves (its key), the area, the scale or the palette.
    private readonly KeptPart<NotificationsKey> _kept = new(KeptPartName.Layer);

    /// <summary>How many times the layer's tree was built.</summary>
    internal int Builds => _kept.Builds;

    /// <summary>
    /// Paints the frame <paramref name="frame"/> builds in <paramref name="area"/>, from the kept arrangement while <paramref name="key"/> stands. <paramref name="keepable"/> is
    /// false while a toast's card buttons could change with a press's own timers (a built tree is then not kept).
    /// </summary>
    public void Render(in NotificationsKey key, bool keepable, Func<Layout.Node> frame, RectF32 area)
    {
        BeginFrame();
        Boxes?.TakeLayer(RenderKept(_kept, key, keepable, area, frame));
    }

    /// <summary>Paints <paramref name="frame"/> in <paramref name="area"/>, the content right of the rail.</summary>
    public void Render(Layout.Node frame, RectF32 area)
    {
        BeginFrame();
        Boxes?.TakeLayer(RenderLayout(frame, area));
    }
}
