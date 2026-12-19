using DIR.Lib;
using Pilot.Ui;

namespace Pilot.Buddy;

/// <summary>What the GPU draws for one frame: the scene's inputs, so the surface needs no model.</summary>
/// <param name="Changed">The one rectangle this frame repaints, in the window's pixels (the cat's box, for a frame owed to its breath, blink or animation alone); null repaints the whole window.</param>
internal sealed record BuddyFrame(BuddyPalette Palette, BuddyView View, int Corner, float CatSize, RectF32? Changed = null, float TextScale = 1f);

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
    BuddyGlyphWarmer? warmer = null,
    float textScale = 1f)
{
    private int _sceneCorner;
    private AwayPhase _placedPhase = AwayPhase.Present;
    private byte[]? _shape;
    private bool _clickThrough;

    /// <summary>The corner the scene draws the cat in now.</summary>
    public int SceneCorner => _sceneCorner;

    private (int X, int Y)? _at;
    private Action? _pendingMove;

    // Where the window goes for the settings and the phase now, or null when no display is known.
    private (int X, int Y, int Corner, AwayPhase Phase)? Target()
    {
        var s = settings();
        if (BuddyPlacement.Chosen(displays(), s.Monitor) is not { } area)
        {
            return null;
        }
        var phase = s.IsFree ? model.Phase : AwayPhase.Present;
        var (x, y, corner) = BuddyPlacement.Resolve(s, area, unitWidth, unitHeight, catBox(), phase);
        return (x, y, corner, phase);
    }

    private void MoveTo(int x, int y)
    {
        _at = (x, y);
        surface.SetPosition(x, y);
    }

    /// <summary>Puts the window in its place at once (the chosen corner of the chosen monitor, in Free the stored place for the phase).</summary>
    public void Place()
    {
        if (Target() is { } t)
        {
            _pendingMove = null;
            MoveTo(t.X, t.Y);
            if (t.Corner != _sceneCorner || t.Phase != _placedPhase)
            {
                policy.Redraw();
            }
            _sceneCorner = t.Corner;
            _placedPhase = t.Phase;
        }
    }

    /// <summary>
    /// One turn: in Free the window follows the phase, then a frame is drawn when the scene changed. A phase that moves the window does not move it first:
    /// the move waits for the frame of the new phase (see <see cref="DrawFrame"/>), so the frame on screen during it is never the old phase's.
    /// </summary>
    public void Turn()
    {
        if (settings().IsFree && model.Phase != _placedPhase && Target() is { } t)
        {
            _sceneCorner = t.Corner;
            _placedPhase = t.Phase;
            if (_at != (t.X, t.Y))
            {
                _pendingMove = () => MoveTo(t.X, t.Y);
            }
            policy.Redraw();
        }
        if (policy.Need() is var need and not BuddyFrameNeed.None)
        {
            DrawFrame(catOnly: need == BuddyFrameNeed.CatOnly);
        }
        else if (_pendingMove is { } move)
        {
            // No frame is wanted (the window is hidden): nothing shows, so the move is safe at once.
            _pendingMove = null;
            move();
        }
    }

    /// <summary>
    /// One frame: the scene on the CPU first (its layout and its click-through shape), then the same scene on the GPU. The order (#1870): an empty silhouette never
    /// reaches the shape (the last one is kept, nothing is drawn inside it); the click-through style changes after the frame is presented; a window move waiting
    /// for this frame happens after it when it is empty, and otherwise after an empty frame is presented, so a move never shows an old or a not yet placed frame.
    /// </summary>
    /// <param name="catOnly">The frame is owed to the cat's own motion alone: it repaints the cat's box and keeps every other pixel (never with a window move waiting or an empty silhouette, which are full).</param>
    public void DrawFrame(bool catOnly = false)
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
                layout = BuddyScene.Draw(cpu, font, colours, view, scale, false, corner, cpuCards(), catSize, textScale);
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
            var mask = BuddySilhouette.Of(cpu.Surface);
            var empty = BuddySilhouette.IsEmpty(mask);
            var move = _pendingMove;
            _pendingMove = null;
            if (move is not null && !empty)
            {
                // The new frame draws something: show nothing while the window moves, then draw it in its place.
                surface.Present(null);
                move();
                move = null;
            }
            if (!empty)
            {
                SetShape(mask);
            }
            // The cat stands in its box whatever it does: the breath moves its body, the blink its eyes, and the box is what the CPU pass laid out.
            RectF32? changed = catOnly && move is null && !empty ? CatBox(layout) : null;
            surface.Present(new BuddyFrame(colours, view, corner, catSize, changed, textScale));
            SetClickThrough(BuddySilhouette.PassesClicks(geo, model.Current is null, settings().ClicksPassThrough));
            move?.Invoke();
        });
        // Anything the warm-up missed was skipped this frame and the atlas says so: draw the same state again, a bounded number of times.
        policy.AtlasSettled(surface.AtlasDirty);
    }

    // The cat's box in the window's pixels: its width and the height down to the cushion's bottom, at the scene's cat scale, padded so the ink of a
    // pose that leans past its own box (the breath lifts the body) is repainted too.
    private static RectF32 CatBox(SceneLayout layout)
    {
        var scale = layout.CatScale > 0 ? layout.CatScale : layout.Scale;
        var pad = CatBoxPad * layout.Scale;
        return new RectF32(layout.CatX - pad, layout.CatY - pad, (GrumpCat.Width + 4) * scale + 2 * pad, (GrumpCat.CushionY + GrumpCat.CushionHeight) * scale + 2 * pad);
    }

    /// <summary>The room, in design units, added on every side of the cat's box.</summary>
    internal const float CatBoxPad = 12f;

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
