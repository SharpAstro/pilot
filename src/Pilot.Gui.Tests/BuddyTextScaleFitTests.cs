using DIR.Lib;
using Pilot.Buddy;
using Pilot.Ui;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// The scale the buddy's cards draw at (<see cref="BuddyTextScale.Fit"/>): Windows' text size when the tallest card's window fits the cat's display, else the largest
/// scale from 1 up that does, never below 1. Pure: no display and no window, only the CPU measure of the cards.
/// </summary>
public sealed class BuddyTextScaleFitTests
{
    private static string Font => SessionsCapture.FontPath;

    private static readonly float LargestCat = BuddySettings.SizeScales.Max();

    private static DisplayArea Area(int height) => new("DISPLAY1", 0, 0, 2560, height);

    // 1552 is 2560x1600 at 100% less the taskbar, 2160 a tall work area: both hold the tallest card at 2.25.
    [Theory]
    [InlineData(1552)]
    [InlineData(2160)]
    public void TheLargestTextScaleIsDrawnWholeOnATallWorkArea(int height)
    {
        var fit = BuddyTextScale.Fit(Font, 2.25f, Area(height), 1f, LargestCat);
        fit.Scale.ShouldBe(2.25f);
        fit.CutReason.ShouldBeNull();
        BuddyWindowSize.Measure(Font, LargestCat, fit.Scale).Height.ShouldBeLessThanOrEqualTo(height);
    }

    [Fact]
    public void ADisplayTooShortForTheLargestScaleGetsTheLargestOneThatFitsWithAReason()
    {
        var fit = BuddyTextScale.Fit(Font, 2.25f, Area(1040), 1f, LargestCat);
        fit.Scale.ShouldBeLessThan(2.25f);
        fit.Scale.ShouldBeGreaterThanOrEqualTo(1f);
        fit.CutReason.ShouldNotBeNullOrWhiteSpace();
        BuddyWindowSize.Measure(Font, LargestCat, fit.Scale).Height.ShouldBeLessThanOrEqualTo(1040);
    }

    [Fact]
    public void A1440HighDisplayAtOneHundredPercentCutsTheLargestScaleWithAReason()
    {
        // 1440 less a 48 unit taskbar: the work area of a 2560x1440 display, or of 4K at 150%.
        var fit = BuddyTextScale.Fit(Font, 2.25f, Area(1392), 1f, LargestCat);
        fit.Scale.ShouldBeLessThan(2.25f);
        fit.Scale.ShouldBeGreaterThanOrEqualTo(1f);
        fit.CutReason.ShouldNotBeNullOrWhiteSpace();
        BuddyWindowSize.Measure(Font, LargestCat, fit.Scale).Height.ShouldBeLessThanOrEqualTo(1392);
    }

    [Fact]
    public void TheCutScaleIsTheLargestStepThatFits()
    {
        var fit = BuddyTextScale.Fit(Font, 2.25f, Area(1040), 1f, LargestCat);
        BuddyWindowSize.Measure(Font, LargestCat, fit.Scale + 0.025f).Height.ShouldBeGreaterThan(1040, "a little more would not fit");
    }

    [Fact]
    public void ADisplayTooShortEvenAtOneKeepsOne()
    {
        var fit = BuddyTextScale.Fit(Font, 2.25f, Area(680), 1f, LargestCat);
        fit.Scale.ShouldBe(1f);
        fit.CutReason.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public void WindowUnitsThatAreNotDesignPixelsAreConvertedBeforeTheFit()
    {
        // A work area of 1040 units where one unit is half a design pixel holds 2080 design pixels: the whole scale fits.
        BuddyTextScale.Fit(Font, 2.25f, Area(1040), 0.5f, LargestCat).Scale.ShouldBe(2.25f);
    }

    [Fact]
    public void NoDisplayKnownKeepsTheFactor()
    {
        var fit = BuddyTextScale.Fit(Font, 2.25f, null, 1f, LargestCat);
        fit.Scale.ShouldBe(2.25f);
        fit.CutReason.ShouldBeNull();
    }

    [Theory]
    [InlineData(float.NaN, 1f)]
    [InlineData(0.5f, 1f)]
    [InlineData(9f, 2.25f)]
    [InlineData(1.5f, 1.5f)]
    public void AnOutOfRangeFactorIsClampedAsPilotChromeClampsIt(float factor, float expected)
    {
        BuddyScene.ClampTextScale(factor).ShouldBe(expected);
        BuddyTextScale.Fit(Font, factor, null, 1f, LargestCat).Scale.ShouldBe(expected);
        BuddyTextScale.Fit(Font, factor, Area(2160), 1f, LargestCat).Scale.ShouldBe(expected);
    }

    [Fact]
    public void BuddyAndTheGuiClampToTheSameRange()
    {
        BuddyScene.MinTextScale.ShouldBe(PilotChrome<RgbaImage>.MinTextScale);
        BuddyScene.MaxTextScale.ShouldBe(PilotChrome<RgbaImage>.MaxTextScale);
    }
}
