using DIR.Lib;
using Pilot.Buddy;
using Pilot.Ui;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>Runs alone: these tests swap the process-wide Standard palette, which every other test reads.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class GlobalPaletteCollection
{
    public const string Name = "GlobalPalette";
}

/// <summary>
/// The desktop look applied on the UI thread (PIL1743): an accent change rebuilds Standard and its theme, Night keeps Night, the same
/// look twice does nothing, no accent keeps the built-in blue, Buddy's palette follows dark or bright. Fake looks only: no registry, no window.
/// </summary>
[Collection(GlobalPaletteCollection.Name)]
public sealed class DesktopFollowTests : IDisposable
{
    private static readonly RGBAColor32 Red = new(0xe8, 0x1e, 0x2a, 0xff);
    private static readonly RGBAColor32 Teal = new(0x4f, 0xd1, 0xc5, 0xff);

    // Other tests read Standard: put it back to the built-in colours.
    public void Dispose() => Palette.UseDesktopLook(null, true);

    [Fact]
    public void AnAccentChangeRebuildsStandardAndItsTheme()
    {
        var follow = new DesktopFollow();
        follow.Apply(new DesktopLook(Red, true));
        var redStandard = Palette.Standard;
        var redTheme = UiThemes.For(redStandard);
        redStandard.ShouldNotBeSameAs(Palette.BuiltIn);

        var change = follow.Apply(new DesktopLook(Teal, true));

        change.ShouldNotBeNull().Accent.ShouldBeTrue();
        Palette.Standard.ShouldNotBeSameAs(redStandard);
        Palette.Standard.SelectionBg.ShouldBe(Palette.StandardFor(Teal).SelectionBg);
        UiThemes.For(Palette.Standard).ShouldNotBeSameAs(redTheme);
        UiThemes.Current.ShouldBeSameAs(UiThemes.For(Palette.Standard));
    }

    [Fact]
    public void TheSameLookTwiceIsANoOp()
    {
        var follow = new DesktopFollow();
        follow.Apply(new DesktopLook(Red, true, 1.25f)).ShouldNotBeNull();
        var standard = Palette.Standard;

        follow.Apply(new DesktopLook(Red, true, 1.25f)).ShouldBeNull();

        Palette.Standard.ShouldBeSameAs(standard);
    }

    [Fact]
    public void ANightWindowKeepsNightWhateverTheAccent()
    {
        var follow = new DesktopFollow();
        var night = new NightSwitch();
        night.On = true;
        Palette.Use(night);
        var theme = UiThemes.For(Palette.Night);

        follow.Apply(new DesktopLook(Teal, true));

        Palette.Current.ShouldBeSameAs(Palette.Night);
        UiThemes.For(Palette.Night).ShouldBeSameAs(theme);
        Palette.Use(null);
    }

    [Fact]
    public void ANullAccentKeepsTheBuiltInBlueAndAReturnToItWorks()
    {
        var follow = new DesktopFollow();
        follow.Apply(new DesktopLook(null, true));
        Palette.Standard.ShouldBeSameAs(Palette.BuiltIn);

        follow.Apply(new DesktopLook(Red, true));
        Palette.Standard.ShouldNotBeSameAs(Palette.BuiltIn);

        follow.Apply(new DesktopLook(null, true));
        Palette.Standard.ShouldBeSameAs(Palette.BuiltIn);
    }

    [Fact]
    public void AModeSwitchWithTheSameAccentRebuildsStandardLightAndBack()
    {
        var follow = new DesktopFollow();
        follow.Apply(new DesktopLook(Red, true));
        var dark = Palette.Standard;
        var darkGeneration = Palette.GenerationOf(dark);
        dark.IsDark.ShouldBeTrue();

        var toLight = follow.Apply(new DesktopLook(Red, false)).ShouldNotBeNull();

        toLight.ShouldBe(new DesktopLookChange(false, true, false));
        var light = Palette.Standard;
        light.ShouldNotBeSameAs(dark);
        light.IsDark.ShouldBeFalse();
        Contrast.Luminance(light.Ground).ShouldBeGreaterThan(0.5, "a light Ground");
        Palette.GenerationOf(light).ShouldNotBe(darkGeneration);
        var lightText = toLight.Describe(new DesktopLook(Red, false));
        lightText.ShouldContain("mode light");
        lightText.ShouldNotContain("has no light palette");

        var toDark = follow.Apply(new DesktopLook(Red, true)).ShouldNotBeNull();

        toDark.ShouldBe(new DesktopLookChange(false, true, false));
        Palette.Standard.IsDark.ShouldBeTrue();
        Palette.GenerationOf(Palette.Standard).ShouldNotBe(Palette.GenerationOf(light));
        toDark.Describe(new DesktopLook(Red, true)).ShouldContain("mode dark");
        follow.Apply(new DesktopLook(Red, true)).ShouldBeNull();
    }

    [Fact]
    public void ANullAccentOnLightIsExactlyTheLightBuiltIn()
    {
        var follow = new DesktopFollow();
        follow.Apply(new DesktopLook(null, false));
        Palette.Standard.ShouldBeSameAs(Palette.BuiltInLight);

        follow.Apply(new DesktopLook(null, true));
        Palette.Standard.ShouldBeSameAs(Palette.BuiltIn);
    }

    [Fact]
    public void ALogLineNamesTheNewAccent()
    {
        new DesktopLookChange(true, false, false).Describe(new DesktopLook(Red, true)).ShouldContain("#e81e2a");
        new DesktopLookChange(true, false, false).Describe(new DesktopLook(null, true)).ShouldContain("built-in");
    }

    [Fact]
    public void BuddysPaletteFollowsDarkAndBright()
    {
        var dark = BuddyTheme.PaletteFor(new BuddyTheme.Reading(true, Teal, null));
        var bright = BuddyTheme.PaletteFor(new BuddyTheme.Reading(false, Teal, null));

        dark.ShouldNotBe(bright);
        dark.ShouldBe(BuddyPalette.For(true, Teal));
        bright.ShouldBe(BuddyPalette.For(false, Teal));
    }

    [Fact]
    public void ATextScaleChangeIsReportedAndTheChromeTakesItOnceIntoItsLayoutScale()
    {
        var follow = new DesktopFollow();
        follow.Apply(new DesktopLook(Red, true, 1f));

        var change = follow.Apply(new DesktopLook(Red, true, 2.25f)).ShouldNotBeNull();

        change.ShouldBe(new DesktopLookChange(false, false, true));
        change.Describe(new DesktopLook(Red, true, 2.25f)).ShouldContain("text scale 2.25");
        using var renderer = new RgbaImageRenderer(900, 600);
        var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath, DpiScale = 1.5f };
        chrome.TextScale = 2.25f;
        chrome.DpiScale.ShouldBe(1.5f);
        chrome.LayoutScale.ShouldBe(1.5f * 2.25f);
        chrome.Home.DpiScale.ShouldBe(1.5f * 2.25f);
        chrome.TextScale = 9f;
        chrome.TextScale.ShouldBe(PilotChrome<RgbaImage>.MaxTextScale);
        chrome.TextScale = 0.5f;
        chrome.TextScale.ShouldBe(PilotChrome<RgbaImage>.MinTextScale);
        chrome.TextScale = float.NaN;
        chrome.TextScale.ShouldBe(1f);
    }
}
