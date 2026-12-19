namespace Pilot.Buddy;

/// <summary>What <see cref="BuddyTextScale.Fit"/> decided: the scale to draw at and, when it is below the Windows factor, why.</summary>
public readonly record struct TextScaleFit(float Factor, float Scale, string? CutReason);

/// <summary>
/// The scale the cards and bubbles draw at: the Windows text size factor, cut down only as far as the tallest card needs to fit above the cat on the cat's
/// display, never below 1. Pure and SDL-free, so a test needs no display.
/// </summary>
public static class BuddyTextScale
{
    private const int MaxSteps = 40;

    private const float Step = 0.025f;

    /// <summary>
    /// <paramref name="factor"/> is the desktop's text size (clamped 1 to 2.25). <paramref name="area"/> is the display the cat is placed on, in window units, and
    /// <paramref name="unitsPerDesign"/> the window units per design pixel (how the cat's box converts); null area keeps the factor. The window is measured by
    /// <see cref="BuddyWindowSize.Measure"/> at the largest cat size, <paramref name="catSize"/>.
    /// </summary>
    public static TextScaleFit Fit(string fontPath, float factor, DisplayArea? area, float unitsPerDesign, float catSize)
    {
        var wanted = BuddyScene.ClampTextScale(factor);
        if (area is not { } display || unitsPerDesign <= 0 || display.Height <= 0)
        {
            return new TextScaleFit(wanted, wanted, null);
        }
        var available = display.Height / unitsPerDesign;
        float Height(float scale) => BuddyWindowSize.Measure(fontPath, catSize, scale).Height;
        var wantedHeight = Height(wanted);
        if (wantedHeight <= available)
        {
            return new TextScaleFit(wanted, wanted, null);
        }
        // The window is fixed parts (cat, margins, gap) plus the card part, which grows by the scale: solve for the largest scale that fits, then confirm.
        var h1 = Height(1f);
        var cardPart = Height(2f) - h1;
        var fixedPart = h1 - cardPart;
        var scale = cardPart > 0 ? (available - fixedPart) / cardPart : 1f;
        scale = MathF.Min(wanted, MathF.Max(1f, MathF.Floor(scale / Step) * Step));
        for (var i = 0; i < MaxSteps && scale > 1f && Height(scale) > available; i++)
        {
            scale = MathF.Max(1f, scale - Step);
        }
        // The estimate is linear and the wrapping is not: step up while the next step still fits, so the scale is the largest step that does.
        for (var i = 0; i < MaxSteps && scale + Step <= wanted && Height(scale + Step) <= available; i++)
        {
            scale += Step;
        }
        var reason = $"the tallest card at {wanted:0.##} needs {wantedHeight:0} design px but the display has {available:0} (work area {display.Height} units on {display.Name})"
            + (scale <= 1f && Height(1f) > available ? "; even 1 is tight, kept at 1" : string.Empty);
        return new TextScaleFit(wanted, scale, reason);
    }
}
