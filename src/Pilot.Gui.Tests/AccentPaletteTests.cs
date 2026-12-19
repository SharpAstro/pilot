using DIR.Lib;
using Pilot.Contracts;
using Pilot.Ui;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>The Standard palette built from a desktop accent: accent roles follow it or fall back to the blue, state colours stay, Night is untouched.</summary>
public sealed class AccentPaletteTests
{
    private static readonly RGBAColor32 Navy = new(0x1f, 0x2a, 0x6b, 0xff);
    private static readonly RGBAColor32 PaleYellow = new(0xff, 0xf2, 0x9a, 0xff);
    private static readonly RGBAColor32 Red = new(0xe8, 0x1e, 0x2a, 0xff);
    private static readonly RGBAColor32 Amber = new(0xf2, 0xa6, 0x1c, 0xff);
    private static readonly RGBAColor32 Grey = new(0x80, 0x80, 0x80, 0xff);
    private static readonly RGBAColor32 White = new(0xff, 0xff, 0xff, 0xff);
    private static readonly RGBAColor32 BrightCyan = new(0x1e, 0xff, 0xff, 0xff);
    private static readonly RGBAColor32 Teal = new(0x4f, 0xd1, 0xc5, 0xff);

    // The light ones are built on the light base; "light" is no accent on it. Teal (#00e5d5, pale) and blue (#0063b1, deep) are the two accents that
    // read on one chrome and not the other, so each runs on both.
    public static TheoryData<string> Names => new() { "navy", "yellow", "red", "amber", "grey", "white", "cyan", "teal", "blue", "light", "light-teal", "light-blue" };

    private static readonly RGBAColor32 PaleTeal = new(0x00, 0xe5, 0xd5, 0xff);
    private static readonly RGBAColor32 DeepBlue = new(0x00, 0x63, 0xb1, 0xff);

    private static bool IsLight(string name) => name.StartsWith("light", StringComparison.Ordinal);

    private static Palette BaseOf(string name) => IsLight(name) ? Palette.BuiltInLight : Palette.BuiltIn;

    /// <summary>The Standard palette the name stands for: its accent on the dark or the light base.</summary>
    private static Palette Build(string name) => Palette.StandardFor(IsLight(name) ? AccentOrNull(name["light".Length..].TrimStart('-')) : Accent(name), dark: !IsLight(name));

    private static RGBAColor32? AccentOrNull(string name) => name.Length == 0 ? null : Accent(name);

    private static RGBAColor32 Accent(string name) => name switch
    {
        "teal" => PaleTeal,
        "blue" => DeepBlue,
        "navy" => Navy,
        "yellow" => PaleYellow,
        "red" => Red,
        "amber" => Amber,
        "white" => White,
        "cyan" => BrightCyan,
        _ => Grey,
    };

    [Theory]
    [MemberData(nameof(Names))]
    public void EveryAccentRoleReadsOnItsSurfaceOrIsTheBuiltInBlue(string name)
    {
        var b = BaseOf(name);
        var p = Build(name);
        foreach (var s in new[] { p.Ground, p.PanelBg, p.MenuBg, p.HeaderBg })
        {
            (p.RailAccent == b.RailAccent || Contrast.Ratio(p.RailAccent, s) >= 3.0).ShouldBeTrue($"RailAccent on {s}");
            (p.Link == b.Link || Contrast.Ratio(p.Link, s) >= 4.5).ShouldBeTrue($"Link on {s}");
            (p.LinkSoft == b.LinkSoft || Contrast.Ratio(p.LinkSoft, s) >= 4.5).ShouldBeTrue($"LinkSoft on {s}");
        }
        (p.RowFocusBg == b.RowFocusBg || Contrast.Ratio(p.RowFocusBg, p.Bright) >= 4.5).ShouldBeTrue("Bright on RowFocusBg");
        (p.SelectionBg == b.SelectionBg || Contrast.Ratio(p.SelectionBg, p.SelectionText) >= 4.5).ShouldBeTrue("SelectionText on SelectionBg");
        Contrast.Ratio(p.Chosen, p.Strong).ShouldBeGreaterThanOrEqualTo(4.0);
    }

    // The pill of every choice status (Merge, Merged, Blocked, Waits for its legs, Merging...): its ink reads 4.5:1 on its rest and hover fill
    // in every theme, and in Night every one of those colours is red only (no green, no blue).
    [Theory]
    [MemberData(nameof(Themes))]
    public void EveryChoiceStatusInkReadsAtFourPointFiveOnItsRestAndHoverFill(string name)
    {
        var was = Palette.Current;
        try
        {
            Palette.Current = ThemePalette(name);
            foreach (var status in ChoiceStatus.Rows.Keys)
            {
                var ink = CardsView<RgbaImage>.StatusInk(status);
                var (rest, hover) = CardsView<RgbaImage>.StatusTint(status) ?? UiThemes.NeutralNow;
                Contrast.Ratio(ink, rest).ShouldBeGreaterThanOrEqualTo(UiThemes.InkRatio, $"{name}: {status} on its rest fill");
                Contrast.Ratio(ink, hover).ShouldBeGreaterThanOrEqualTo(UiThemes.InkRatio, $"{name}: {status} on its hover fill");
                if (name == "night")
                {
                    foreach (var c in new[] { ink, rest, hover })
                    {
                        (c.Green, c.Blue).ShouldBe(((byte)0, (byte)0), $"{status}: night is red only");
                    }
                }
            }
            var noTone = CardsView<RgbaImage>.StatusInk(null);
            Contrast.Ratio(noTone, UiThemes.NeutralNow.Bg).ShouldBeGreaterThanOrEqualTo(UiThemes.InkRatio, $"{name}: no tone");
            Contrast.Ratio(noTone, UiThemes.NeutralNow.Hover).ShouldBeGreaterThanOrEqualTo(UiThemes.InkRatio, $"{name}: no tone, hover");
        }
        finally
        {
            Palette.Current = was;
        }
    }

    public static TheoryData<string> Themes => new() { "standard", "night", "navy", "yellow", "red", "amber", "grey", "white", "cyan", "teal", "blue", "light", "light-teal", "light-blue" };

    private static Palette ThemePalette(string name) => name switch
    {
        "standard" => Palette.BuiltIn,
        "night" => Palette.Night,
        _ => Build(name),
    };

    // Every ink of a library control (button, switch label, segmented bar) must read 4.5:1 against the fill it is drawn on, in the
    // standard palette, every accent and Night: the controls take their colours from UiThemes, so this is the one place the pairs are held.
    [Theory]
    [MemberData(nameof(Themes))]
    public void EveryButtonSwitchAndBarInkReadsAtFourPointFiveOnItsFill(string name)
    {
        var p = ThemePalette(name);
        var theme = UiThemes.For(p);
        var controls = theme.Controls;
        var page = new[] { ("ground", p.Ground), ("panel", p.PanelBg), ("header", p.HeaderBg) };
        void Reads(string what, RGBAColor32 ink, RGBAColor32 fill) =>
            Contrast.Ratio(ink, fill).ShouldBeGreaterThanOrEqualTo(UiThemes.InkRatio, $"{name}: {what}");

        foreach (var (kind, style) in new[] { ("Standard", controls.Standard), ("Accent", controls.Accent), ("Destructive", controls.DestructiveOrDerived), ("Subtle", controls.Subtle) })
        {
            foreach (var (state, fill) in new[] { ("rest", style.RestFill), ("hover", style.HoverFill), ("pressed", style.PressedFill) })
            {
                if (fill is { } f)
                {
                    Reads($"Button {kind} ink on its {state} fill", style.Ink, f);
                }
                else
                {
                    foreach (var (where, bg) in page)
                    {
                        Reads($"Button {kind} ink on {where}", style.Ink, bg);
                    }
                }
            }
        }

        var sw = controls.SwitchOrDerived;
        foreach (var (where, bg) in page)
        {
            Reads($"Switch label on {where}", sw.LabelInk, bg);
        }

        var bar = controls.SegmentedAccentOrDerived;
        Reads("Segmented chosen ink on the chosen fill", bar.ChosenInk, bar.ChosenFill);
        Reads("Segmented ink on the tint", bar.TintInk, bar.TintFill);
        Reads("Segmented ink on the tint hover", bar.TintInk, bar.TintHoverFill);
        Reads("Segmented ink on the tint pressed", bar.TintInk, bar.TintPressedFill);
    }

    private static double Lum(RGBAColor32 c) => Contrast.Luminance(c);

    [Theory]
    [MemberData(nameof(Names))]
    public void TheSelectedHoverFillsReadAndStepAwayFromTheFocusFillForEveryAccent(string name)
    {
        AssertSelectedHover(Build(name));
    }

    [Fact]
    public void TheSelectedHoverFillsReadAndAreLighterInBuiltIn() => AssertSelectedHover(Palette.BuiltIn);

    private static void AssertSelectedHover(Palette p)
    {
        Contrast.Ratio(p.RowFocusHoverBg, p.Bright).ShouldBeGreaterThanOrEqualTo(4.5, "Bright on RowFocusHoverBg");
        Contrast.Ratio(p.RowFocusHoverBg, p.Body).ShouldBeGreaterThanOrEqualTo(4.5, "Body on RowFocusHoverBg");
        Contrast.Ratio(p.FailedFocusHoverBg, p.FailedText).ShouldBeGreaterThanOrEqualTo(4.5, "FailedText on FailedFocusHoverBg");
        Contrast.Ratio(p.FailedFocusHoverBg, p.Body).ShouldBeGreaterThanOrEqualTo(4.5, "Body on FailedFocusHoverBg");
        // Dark pages lift a hover lighter, light pages darken it: a step toward the page's own ink.
        var sign = p.IsDark ? 1 : -1;
        (sign * (Lum(p.RowFocusHoverBg) - Lum(p.RowFocusBg))).ShouldBeGreaterThan(0, "a step from the focus fill, toward the ink");
        (sign * (Lum(p.RowFocusHoverBg) - Lum(p.RowHoverBg))).ShouldBeGreaterThan(0);
        (sign * (Lum(p.FailedFocusHoverBg) - Lum(p.FailedFocusBg))).ShouldBeGreaterThan(0);
    }

    [Fact]
    public void TheSelectedHoverFillsReadAndAreDarkerInBuiltInLight() => AssertSelectedHover(Palette.BuiltInLight);

    // Night is red only: no red reads Bright at 4.5:1 (Bright is 3.5:1 even on black), so Night proves order, channels and pure red (a card id) at AA.
    [Fact]
    public void NightsSelectedHoverFillSitsBetweenThePlainHoverAndTheFocusFillAndIsRedOnly()
    {
        var n = Palette.Night;
        var pureRed = new RGBAColor32(0xff, 0x00, 0x00, 0xff);
        Lum(n.RowFocusHoverBg).ShouldBeGreaterThan(Lum(n.RowHoverBg));
        Lum(n.RowFocusHoverBg).ShouldBeLessThan(Lum(n.RowFocusBg));
        Lum(n.FailedFocusHoverBg).ShouldBeGreaterThan(Lum(n.FailedFocusBg));
        Contrast.Ratio(n.FailedFocusHoverBg, n.FailedText).ShouldBeGreaterThanOrEqualTo(4.5);
        Contrast.Ratio(pureRed, n.RowFocusBg).ShouldBeGreaterThanOrEqualTo(Contrast.AA, "pure red on RowFocusBg");
        Contrast.Ratio(pureRed, n.RowFocusHoverBg).ShouldBeGreaterThanOrEqualTo(Contrast.AA, "pure red on RowFocusHoverBg");
        foreach (var c in new[] { n.RowFocusHoverBg, n.FailedFocusHoverBg })
        {
            c.Green.ShouldBe((byte)0);
            c.Blue.ShouldBe((byte)0);
        }
    }

    // Why the fill is darker than the focus fill: no red-only fill above RowFocusBg carries pure red at 4.5:1.
    [Fact]
    public void PureRedIsBelowAAOnEveryRedOnlyFillAboveNightsFocusFill()
    {
        var pureRed = new RGBAColor32(0xff, 0x00, 0x00, 0xff);
        for (var r = Palette.Night.RowFocusBg.Red + 1; r <= 0xff; r++)
        {
            Contrast.Ratio(pureRed, new RGBAColor32((byte)r, 0x00, 0x00, 0xff)).ShouldBeLessThan(Contrast.AA, $"pure red on 0x{r:x2}0000");
        }
    }

    [Fact]
    public void NavyDoesNotReachItsRolesSoTheBlueStays()
    {
        Palette.StandardFor(Navy).Link.ShouldBe(Palette.BuiltIn.Link);
        Palette.StandardFor(Navy).RailAccent.ShouldBe(Palette.BuiltIn.RailAccent);
    }

    [Fact]
    public void AReadableAccentIsTaken()
    {
        var p = Palette.StandardFor(PaleYellow);
        p.Link.ShouldBe(PaleYellow);
        p.RailAccent.ShouldBe(PaleYellow);
        Palette.StandardFor(Teal).Link.ShouldBe(Teal);
    }

    [Theory]
    [InlineData("red")]
    [InlineData("amber")]
    public void ARedOrAmberAccentDoesNotColourASelectedRowLikeFailedOrHeld(string name)
    {
        var p = Palette.StandardFor(Accent(name));
        Contrast.HueNear(p.SelectionBg, p.Failed, 30).ShouldBeFalse();
        Contrast.HueNear(p.SelectionBg, p.Held, 30).ShouldBeFalse();
        Contrast.HueNear(p.RowFocusBg, p.Failed, 30).ShouldBeFalse();
        Contrast.HueNear(p.RowFocusBg, p.Held, 30).ShouldBeFalse();
        p.SelectionBg.ShouldBe(Palette.BuiltIn.SelectionBg);
        p.RowFocusBg.ShouldBe(Palette.BuiltIn.RowFocusBg);
    }

    [Fact]
    public void ATealAccentTintsTheFocusedRowAndSelection()
    {
        var p = Palette.StandardFor(Teal);
        p.RowFocusBg.ShouldNotBe(Palette.BuiltIn.RowFocusBg);
        p.SelectionBg.ShouldNotBe(Palette.BuiltIn.SelectionBg);
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void StateColoursStayLiteral(string name)
    {
        var b = BaseOf(name);
        var p = Build(name);
        (p.Landed, p.Flying, p.Held, p.Failed, p.Ok, p.Running, p.FailedBg, p.FailedText)
            .ShouldBe((b.Landed, b.Flying, b.Held, b.Failed, b.Ok, b.Running, b.FailedBg, b.FailedText));
    }

    [Fact]
    public void NoAccentIsExactlyTodaysStandard()
    {
        Palette.StandardFor(null).ShouldBe(Palette.BuiltIn);
        Palette.Standard.ShouldBe(Palette.BuiltIn);
    }

    [Fact]
    public void NightIsTheSameRecordWhateverTheAccent()
    {
        var night = Palette.Night;
        Palette.StandardFor(PaleYellow);
        Palette.Night.ShouldBeSameAs(night);
        night.Link.ShouldBe(new RGBAColor32(0xc8, 0x00, 0x00, 0xff));
        night.SelectionBg.ShouldBe(new RGBAColor32(0xf0, 0x00, 0x00, 0xff));
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void TheCardBorderIsAMarkOnThePanelAndOnTheCardInEveryPalette(string name)
    {
        foreach (var p in new[] { Palette.Standard, Palette.Night, Build(name) })
        {
            // The panel is drawn on RowAltBg, a card on MenuBg (CardsView); a mark needs 3:1 on what it is drawn on.
            Contrast.Ratio(p.CardBorder, p.RowAltBg).ShouldBeGreaterThanOrEqualTo(3.0, "CardBorder on the panel");
            Contrast.Ratio(p.CardBorder, p.MenuBg).ShouldBeGreaterThanOrEqualTo(3.0, "CardBorder on a card");
        }
    }

    [Fact]
    public void TheSharedContrastHelperMatchesKnownRatios()
    {
        Contrast.Ratio(new RGBAColor32(0, 0, 0, 0xff), new RGBAColor32(0xff, 0xff, 0xff, 0xff)).ShouldBe(21.0, 0.01);
    }
}
