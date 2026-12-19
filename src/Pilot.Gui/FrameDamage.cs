using DIR.Lib;

namespace Pilot.Gui;

/// <summary>
/// One ask for a frame, as the window tells the frame schedule of SdlVulkan.Renderer 9.2 (SDL244): the cause, and the whole rectangle it
/// changed (what it left as well as what it reached, in the window's pixels). A null <paramref name="Changed"/> is a cause that cannot say what it
/// changed, and a frame with one is full.
/// </summary>
internal readonly record struct FrameAsk(FrameCause Cause, RectF32? Changed)
{
    /// <summary>Whether the cause stated what it changed.</summary>
    public bool Narrow => Changed is not null;
}

/// <summary>What the window owes a frame for now, as the redraw check reads it: each is one cause the check polls (the others raise their own ask).</summary>
internal readonly record struct FrameOwes(bool Glyphs, bool Tooltip, bool Hover, bool Fade, bool Highlight);

/// <summary>
/// The rectangle each narrow cause changed, as the last frame painted it (null where it is not known): the tooltip's old and new boxes, the For you
/// bar's strip, bar and toasts, the toast stack, a lit card's frame and the update light's glyph.
/// </summary>
internal readonly record struct FrameBoxes(RectF32? Tooltip, RectF32? Hover, RectF32? Toasts, RectF32? Card, RectF32? Light);

/// <summary>
/// What owes pilot-gui a frame and what each cause changed (pilot #1443): the redraw check's decision, out of Program.cs so a test reaches it with
/// a fake clock. The window states the rectangles to the loop's frame schedule, which narrows a frame only when EVERY cause since the last frame
/// stated one; so the rule here is the other half: a cause says its rectangle only when it knows it, and the first frame, a resize and anything
/// that cannot say what it changed stay full. Causes that cannot name a rectangle (a page build, a <c>Redraw</c>, glyphs filling, a hand-off) are
/// not polled here: they ask in full where they happen.
/// </summary>
internal sealed class FrameDamage(TimeProvider time)
{
    /// <summary>The longest the redraw check goes unasked while nothing is owed and nothing wakes the loop, as tianwen's GUI has it.</summary>
    public static readonly TimeSpan IdleWhileNothingOwed = TimeSpan.FromMilliseconds(250);

    // A hair past a deadline: the owner reads its own clock, and a check a tick early would wait a whole idle interval.
    private static readonly TimeSpan PastDue = TimeSpan.FromMilliseconds(10);

    private static readonly FrameAsk[] None = [];

    private long _pointerMoved;
    private int _pulse;
    private bool _drawnOnce;
    private bool _resized;

    /// <summary>The pointer moved: a tooltip falls due its delay after it comes to rest, with no event to say so.</summary>
    public void PointerMoved() => Volatile.Write(ref _pointerMoved, time.GetTimestamp());

    /// <summary>The update light changes phase: asked from any thread (the page builder's), and polled on the loop's, which knows where the glyph is.</summary>
    public void LightPulsed() => Volatile.Write(ref _pulse, 1);

    /// <summary>A frame was drawn: the first one has been, so what follows may be narrowed, and the resize it answered is done.</summary>
    public void Drawn()
    {
        _drawnOnce = true;
        _resized = false;
    }

    /// <summary>The window was resized: every rectangle known is of the old size, so the next frame and the asks before it are full.</summary>
    public void Resized() => _resized = true;

    /// <summary>
    /// When the redraw check is next worth asking while nothing is owed: <see cref="IdleWhileNothingOwed"/>, or sooner for a resting pointer's
    /// tooltip to fall due (<paramref name="tooltipDelay"/> after the pointer came to rest) and for a lit card to run out
    /// (<paramref name="highlightWait"/>, null when none is lit or it is due already).
    /// </summary>
    public TimeSpan Idle(TimeSpan tooltipDelay, TimeSpan? highlightWait)
    {
        var idle = IdleWhileNothingOwed;
        if (Volatile.Read(ref _pointerMoved) is not 0 and var moved)
        {
            var sinceMove = time.GetElapsedTime(moved);
            if (sinceMove < tooltipDelay)
            {
                var due = tooltipDelay - sinceMove + PastDue;
                idle = due < idle ? due : idle;
            }
        }
        if (highlightWait is { } wait && wait + PastDue < idle)
        {
            idle = wait + PastDue;
        }
        return idle;
    }

    /// <summary>
    /// The asks the window owes now, each with the rectangle it changed, or without when it cannot say. Every one is full until a first frame has
    /// been drawn and again after a resize, and a narrow one whose box is not known is full.
    /// </summary>
    public IReadOnlyList<FrameAsk> Poll(FrameOwes owes, FrameBoxes boxes)
    {
        var pulse = Interlocked.Exchange(ref _pulse, 0) == 1;
        if (!owes.Glyphs && !owes.Tooltip && !owes.Hover && !owes.Fade && !owes.Highlight && !pulse)
        {
            return None;
        }
        var asks = new List<FrameAsk>(2);
        var stated = _drawnOnce && !_resized;
        void Ask(FrameCause cause, RectF32? changed) => asks.Add(new FrameAsk(cause, stated ? changed : null));
        if (owes.Glyphs)
        {
            // The atlas filling can change any text drawn: no rectangle.
            asks.Add(new FrameAsk(FrameCause.Glyphs, null));
        }
        if (owes.Tooltip)
        {
            Ask(FrameCause.Tooltip, boxes.Tooltip);
        }
        if (owes.Hover)
        {
            Ask(FrameCause.Hover, boxes.Hover);
        }
        if (owes.Fade)
        {
            Ask(FrameCause.Fade, boxes.Toasts);
        }
        if (owes.Highlight)
        {
            Ask(FrameCause.Highlight, boxes.Card);
        }
        if (pulse)
        {
            Ask(FrameCause.Light, boxes.Light);
        }
        return asks;
    }
}
