using System.Collections.Immutable;
using DIR.Lib;
using DIR.Lib.Notifications;

namespace Pilot.Ui;

/// <summary>
/// Where the window painted the things that repaint alone (pilot #1443): the toast stack, the For you bar's edge strip, the update light's
/// glyph and a link-lit card's frame, as the last frame arranged them, in the window's pixels. The frame schedule narrows a frame to one of
/// these only when a cause names it, so a cause whose box is not known (not painted, not arranged, scrolled out of view) is null and its
/// frame stays full. Written on the render thread while it paints, read on the loop's thread between frames, which is the same thread.
/// </summary>
internal sealed class PaintedBoxes
{
    /// <summary>The room added round a box: a border, a soft edge and the pixel the rounding of the arrangement can move.</summary>
    internal const float Margin = 4f;

    /// <summary>The toasts' stack, as the layer last painted it; null while none stands.</summary>
    public RectF32? Toasts { get; private set; }

    /// <summary>The For you bar's edge strip, as the layer last painted it; null while none was.</summary>
    public RectF32? Strip { get; private set; }

    /// <summary>The update light's glyph, as a page's header last painted it; null while none shows.</summary>
    public RectF32? Light { get; private set; }

    /// <summary>The card a link lit, as the cards panel last painted its frame; null while none is lit or it lies out of view.</summary>
    public RectF32? Card { get; private set; }

    /// <summary>Starts a frame: nothing is known of it yet, so whatever this frame does not paint is not a box a cause may name.</summary>
    public void BeginFrame()
    {
        Toasts = Strip = Light = Card = null;
    }

    /// <summary>Notes the update light of a page's arranged nodes (the light is the header button the page's tree carries when a newer pilot is installed).</summary>
    public void TakeHeader(ImmutableArray<Layout.ArrangedNode<float>> arranged)
    {
        foreach (var a in arranged)
        {
            if (a.Node.Hit is HitResult.ButtonHit { Action: AboutCard.RestartAction })
            {
                Light = Union(Light, Of(a));
            }
        }
    }

    /// <summary>Notes the toasts and the strip of the notifications layer's arranged nodes.</summary>
    public void TakeLayer(ImmutableArray<Layout.ArrangedNode<float>> arranged)
    {
        RectF32? toasts = null, strip = null;
        foreach (var a in arranged)
        {
            if (NotificationsLayout.ToastIdOf(a.Node.Hit) is not null)
            {
                toasts = Union(toasts, Of(a));
            }
            else if (a.Node.Hit is HitResult.ButtonHit { Action: NotificationsHost.HandleAction })
            {
                strip = Union(strip, Of(a));
            }
        }
        Toasts = toasts;
        Strip = strip;
    }

    /// <summary>Notes the lit card's frame (or none).</summary>
    public void NoteCard(RectF32? frame) => Card = frame is { } f ? Pad(f) : null;

    /// <summary>
    /// What the For you bar's hover open or close changes: the strip, the open bar beside it (<paramref name="barPixels"/> wide, as tall as the
    /// strip, ending where it ends) and the toasts, which the bar's opening takes away. Null while the strip's place is not known.
    /// </summary>
    public RectF32? Hover(float barPixels)
    {
        if (Strip is not { } strip)
        {
            return null;
        }
        var bar = new RectF32(strip.X + strip.Width - barPixels - Margin, strip.Y, barPixels + Margin, strip.Height);
        return Union(Union(strip, bar), Toasts);
    }

    private static RectF32 Of(Layout.ArrangedNode<float> a) => Pad(new RectF32(a.Bounds.X, a.Bounds.Y, a.Bounds.Width, a.Bounds.Height));

    internal static RectF32 Pad(RectF32 r) => new(r.X - Margin, r.Y - Margin, r.Width + 2 * Margin, r.Height + 2 * Margin);

    /// <summary>The smallest rectangle holding both; a null side is the other.</summary>
    internal static RectF32? Union(RectF32? a, RectF32? b)
    {
        if (a is not { } x)
        {
            return b;
        }
        if (b is not { } y)
        {
            return x;
        }
        var left = MathF.Min(x.X, y.X);
        var top = MathF.Min(x.Y, y.Y);
        return new RectF32(left, top, MathF.Max(x.X + x.Width, y.X + y.Width) - left, MathF.Max(x.Y + x.Height, y.Y + y.Height) - top);
    }
}
