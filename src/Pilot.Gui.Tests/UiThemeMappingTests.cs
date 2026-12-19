using DIR.Lib;
using Pilot.Ui;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>The one Palette-to-UiTheme mapping (PIL1232): one theme per palette, filled from pilot's own colours, with ink that reads on the accent.</summary>
public sealed class UiThemeMappingTests
{
    public static IEnumerable<TheoryDataRow<string>> Palettes() => [new("standard"), new("night")];

    private static Palette Of(string name) => name == "night" ? Palette.Night : Palette.Standard;

    [Theory]
    [MemberData(nameof(Palettes))]
    public void TheInkOnTheAccentReadsAtAaAndBodyTextOnTheGroundReads(string name)
    {
        var ui = UiThemes.For(Of(name)).Palette;
        var ink = ui.InkOn(ui.Accent);
        Contrast.Ratio(ink, ui.Accent).ShouldBeGreaterThanOrEqualTo(UiThemes.InkRatio, $"{name}: the ink on the accent fill");
        // The night palette is red on black and no red under full brightness reaches 4.5:1 on black as text, so it holds to what its own Bright does.
        Contrast.Ratio(ui.BodyText, ui.ContentBg).ShouldBeGreaterThanOrEqualTo(name == "night" ? 3.0 : UiThemes.InkRatio, $"{name}: body text on the ground");
    }

    [Fact]
    public void ThemesAreCachedPerPaletteAndTakePilotsColours()
    {
        UiThemes.For(Palette.Standard).ShouldBeSameAs(UiThemes.For(Palette.Standard));
        UiThemes.For(Palette.Night).ShouldNotBeSameAs(UiThemes.For(Palette.Standard));
        var ui = UiThemes.For(Palette.Standard).Palette;
        ui.ContentBg.ShouldBe(Palette.Standard.Ground);
        ui.Error.ShouldBe(Palette.Standard.Failed);
        UiThemes.For(Palette.Standard).Metrics.ButtonHeight.ShouldBe(AboutCard.HeaderButton);
    }

    /// <summary>
    /// pilot #2001: the colour emoji tint is the night UiPalette's (DIR.Lib's <see cref="UiPalette.ColorGlyphTint"/>, SharpAstro/.github#35), named from
    /// night's own reds (#400000 to #f00000, as PR #1997 drew them); the standard palette states none, so its emoji keep their colours.
    /// </summary>
    [Fact]
    public void TheNightPaletteStatesTheEmojiTintFromItsOwnRedsAndTheStandardNone()
    {
        var tint = UiThemes.For(Palette.Night).Palette.ColorGlyphTint.ShouldNotBeNull();
        tint.Dark.ShouldBe(new RGBAColor32(0x40, 0x00, 0x00, 0xff));
        tint.Bright.ShouldBe(new RGBAColor32(0xf0, 0x00, 0x00, 0xff));
        (tint.Dark, tint.Bright).ShouldBe((Palette.Night.RailDisabled, Palette.Night.SelectionBg));
        UiThemes.For(Palette.Standard).Palette.ColorGlyphTint.ShouldBeNull();
    }

    /// <summary>The window's per-frame helper hands the palette to the renderer: night sets the tint, the standard palette clears it again.</summary>
    [Fact]
    public void UsingAPaletteSetsTheRenderersTintAndTheStandardOneClearsIt()
    {
        using var renderer = new RgbaImageRenderer(4, 4);
        try
        {
            Palette.Use(new NightSwitch { On = true }, renderer);
            renderer.ColorGlyphTint.ShouldBe(UiThemes.For(Palette.Night).Palette.ColorGlyphTint);
            Palette.Use(new NightSwitch { On = false }, renderer);
            renderer.ColorGlyphTint.ShouldBeNull();
        }
        finally
        {
            Palette.Use(null);
        }
    }
}
