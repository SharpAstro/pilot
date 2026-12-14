using DIR.Lib;
using Pilot.Ui;

namespace Pilot.Buddy;

/// <summary>What the GPU draws for one frame: the scene's inputs, so the surface needs no model.</summary>
internal sealed record BuddyFrame(BuddyPalette Palette, BuddyView View, int Corner, float CatSize);

/// <summary>The window side of one turn of the buddy's loop: what <see cref="BuddyStage"/> asks of the real window, so a test drives the same steps with a fake one (no SDL, no GPU).</summary>
internal interface IBuddySurface
{
    /// <summary>Moves the window to the top left (x, y) in window units.</summary>
    void SetPosition(int x, int y);

    /// <summary>Sets the click-through region from the mask's non-zero alpha pixels; false when the window refused it.</summary>
    bool SetShape(RgbaImage mask);

    /// <summary>Turns the window's own click-through style on or off.</summary>
    void SetClickThrough(bool through);

    /// <summary>Draws <paramref name="frame"/> on the GPU and presents it; null presents an empty (fully transparent) frame.</summary>
    void Present(BuddyFrame? frame);

    /// <summary>Shows the window.</summary>
    void Show();

    /// <summary>Whether the renderer's atlas still had glyphs to upload after the last frame (they were skipped in it).</summary>
    bool AtlasDirty { get; }
}

/// <summary>
/// The per-turn window steps of the buddy (placing the window for the phase, the CPU pass with its shape and click-through, the GPU present), apart from
/// SDL so a test runs them on a fake surface. The order is the point (#1870): the window is never moved, restyled or shown before the frame for the new
/// phase is ready, and an empty silhouette never reaches the shape (SDL would drop the region and the borderless frame would show).
/// </summary>
internal sealed class BuddyStage(
    IBuddySurface surface,
    BuddyModel model,
    BuddyFramePolicy policy,
    Func<BuddySettings> settings,
    Func<BuddyPalette> palette,
    Func<List<DisplayArea>> displays,
    Func<BuddyPlacement.CatBox> catBox,
    Func<Func<Pen<RgbaImage>, BuddyCard>?> cpuCards,
    Action<BuddyGeometry> geometry,
    string font,
    int pixelWidth,
    int pixelHeight,
    int unitWidth,
    int unitHeight,
    float scale,
    BuddyGlyphWarmer? warmer = null)
{
    private int _sceneCorner;
    private AwayPhase _placedPhase = AwayPhase.Present;
    private byte[]? _shape;
    private bool _clickThrough;

    /// <summary>The corner the scene draws the cat in now.</summary>
    public int SceneCorner => _sceneCorner;

    /// <summary>Puts the window in its place at once (the chosen corner of the chosen monitor, in Free the stored place for the phase).</summary>
    public void Place()
    {
        if (BuddyPlacement.Chosen(displays(), settings().Monitor) is { } area)
        {
            var s = settings();
            var phase = s.IsFree ? model.Phase : AwayPhase.Present;
            var (x, y, corner) = BuddyPlacement.Resolve(s, area, unitWidth, unitHeight, catBox(), phase);
            surface.SetPosition(x, y);
            if (corner != _sceneCorner || phase != _placedPhase)
            {
                policy.Redraw();
            }
            _sceneCorner = corner;
            _placedPhase = phase;
        }
    }

    /// <summary>One turn: in Free the window follows the phase, then a frame is drawn when the scene changed.</summary>
    public void Turn()
    {
        if (settings().IsFree && model.Phase != _placedPhase)
        {
            Place();
        }
        if (policy.NeedsFrame())
        {
            DrawFrame();
        }
    }

    /// <summary>One frame: the scene on the CPU first (its layout and its click-through shape), then the same scene on the GPU.</summary>
    public void DrawFrame()
    {
        var view = BuddyScene.ViewOf(model) with { BadgeWhileWalking = !settings().IsFree };
        var corner = _sceneCorner;
        var catSize = settings().SizeScale;
        var colours = palette();
        policy.Time(() =>
        {
            using var cpu = new RgbaImageRenderer((uint)pixelWidth, (uint)pixelHeight);
            // The CPU pass names every text the scene draws: the glyphs new to the atlas are rasterised before the GPU frame begins, so that
            // frame's flush uploads them and its draw finds them (BuddyGlyphWarmer says why the first frame used to be empty).
            if (warmer is not null)
            {
                Pen<RgbaImage>.TextSeen = warmer.Collect;
            }
            SceneLayout layout;
            try
            {
                layout = BuddyScene.Draw(cpu, font, colours, view, scale, false, corner, cpuCards(), catSize);
            }
            finally
            {
                if (warmer is not null)
                {
                    Pen<RgbaImage>.TextSeen = null;
                }
            }
            warmer?.Warm();
            var geo = new BuddyGeometry(layout);
            geometry(geo);
            SetShape(BuddySilhouette.Of(cpu.Surface));
            SetClickThrough(BuddySilhouette.PassesClicks(geo, model.Current is null, settings().ClicksPassThrough));
            surface.Present(new BuddyFrame(colours, view, corner, catSize));
        });
        // Anything the warm-up missed was skipped this frame and the atlas says so: draw the same state again, a bounded number of times.
        policy.AtlasSettled(surface.AtlasDirty);
    }

    private void SetClickThrough(bool through)
    {
        if (through != _clickThrough)
        {
            _clickThrough = through;
            surface.SetClickThrough(through);
        }
    }

    /// <summary>Sets the window's click-through shape, only when it differs from the one set (it costs a few milliseconds).</summary>
    private void SetShape(RgbaImage mask)
    {
        if (_shape is not null && _shape.AsSpan().SequenceEqual(mask.Pixels))
        {
            return;
        }
        _shape = (byte[])mask.Pixels.Clone();
        surface.SetShape(mask);
    }
}
