using DIR.Lib;

namespace Pilot.Buddy;

/// <summary>What <see cref="BuddyTextFollow.Refit"/> answers when the scale drawn changes: the fit and the window to measure it for, in design pixels.</summary>
internal readonly record struct TextScaleRefit(TextScaleFit Fit, float DesignWidth, float DesignHeight)
{
    /// <summary>The line logged for one applied change: the factor, the scale drawn, the cut reason and the new window size.</summary>
    public string Line() =>
        $"pilot-buddy: text size changed: factor {Fit.Factor:0.##}, drawn at {Fit.Scale:0.##}"
        + (Fit.CutReason is { } cut ? $" (cut to fit: {cut})" : " (not cut)")
        + $", window {DesignWidth:0}x{DesignHeight:0} design px";
}

/// <summary>
/// The compare-and-refit of the live Windows text size (#1746), apart from SDL as <c>DesktopFollow</c> is for the GUI: given the factor now and the display the
/// cat sits on it answers the scale to draw at and the window to measure, or nothing when the scale drawn is unchanged (so the window is resized only then).
/// </summary>
internal sealed class BuddyTextFollow(string fontPath, float largestCat, float drawn)
{
    /// <summary>The scale the cards are drawn at now.</summary>
    public float Drawn { get; private set; } = drawn;

    // The (factor, area height, units per design pixel) the last fit was made for.
    private (float Factor, int AreaHeight, float UnitsPerDesign)? _last;

    /// <summary>
    /// Fits <paramref name="factor"/> for <paramref name="area"/> (the cat's display, in window units; <paramref name="unitsPerDesign"/> window units per design
    /// pixel). Null when the scale drawn stays; otherwise the new scale is recorded as drawn and the window to measure at it is returned.
    /// </summary>
    public TextScaleRefit? Refit(float factor, DisplayArea? area, float unitsPerDesign)
    {
        // Nothing the fit reads has changed since the last answer (an accent or light/dark change, a display event that moved nothing): no card is measured.
        var inputs = (factor, area?.Height ?? 0, unitsPerDesign);
        if (_last == inputs)
        {
            return null;
        }
        _last = inputs;
        var fit = BuddyTextScale.Fit(fontPath, factor, area, unitsPerDesign, largestCat);
        if (Math.Abs(fit.Scale - Drawn) < 0.0001f)
        {
            return null;
        }
        Drawn = fit.Scale;
        var (w, h) = BuddyWindowSize.Measure(fontPath, largestCat, fit.Scale);
        return new TextScaleRefit(fit, w, h);
    }
}
