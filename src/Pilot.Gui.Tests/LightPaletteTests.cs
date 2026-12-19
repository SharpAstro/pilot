using DIR.Lib;
using Pilot.Ui;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// The light Standard palette (PIL1745) held to its promises, read from the palette itself: inks read on the surfaces they are drawn on, marks reach 3:1,
/// every hover is a step darker than its rest fill. Each failure names the role pair. In memory only: no window, no renderer.
/// </summary>
public sealed class LightPaletteTests
{
    private static readonly Palette P = Palette.BuiltInLight;

    private const double Text = 4.5;
    private const double Mark = 3.0;

    private static IEnumerable<(string Name, RGBAColor32 Colour)> Surfaces(Palette p) =>
    [
        (nameof(Palette.Ground), p.Ground),
        (nameof(Palette.PanelBg), p.PanelBg),
        (nameof(Palette.MenuBg), p.MenuBg),
        (nameof(Palette.HeaderBg), p.HeaderBg),
        (nameof(Palette.RowAltBg), p.RowAltBg),
        (nameof(Palette.RowHoverBg), p.RowHoverBg),
        (nameof(Palette.RowFocusBg), p.RowFocusBg),
        (nameof(Palette.RowFocusHoverBg), p.RowFocusHoverBg),
    ];

    private static void Reads(string ink, RGBAColor32 fg, string on, RGBAColor32 bg, double ratio) =>
        Contrast.Ratio(fg, bg).ShouldBeGreaterThanOrEqualTo(ratio, $"{ink} on {on}");

    private static double Lum(RGBAColor32 c) => Contrast.Luminance(c);

    private static void Darker(string hover, RGBAColor32 h, string rest, RGBAColor32 r) =>
        Lum(h).ShouldBeLessThan(Lum(r), $"{hover} is a step darker than {rest}");

    [Fact]
    public void ItIsALightPageWithAGreyGroundAndWhitePanels()
    {
        P.IsDark.ShouldBeFalse();
        Palette.BuiltIn.IsDark.ShouldBeTrue();
        Palette.Night.IsDark.ShouldBeTrue();
        Lum(P.Ground).ShouldBeLessThan(Lum(P.PanelBg), "the ground is a grey and the panels white");
        P.Ground.ShouldNotBe(new RGBAColor32(0xff, 0xff, 0xff, 0xff));
        Contrast.Ratio(P.CardBorder, P.Ground).ShouldBeGreaterThanOrEqualTo(Mark, "a card keeps an edge on the grey ground");
    }

    [Fact]
    public void BrightAndBodyReadOnEverySurface()
    {
        foreach (var (surface, bg) in Surfaces(P))
        {
            Reads(nameof(Palette.Bright), P.Bright, surface, bg, Text);
            Reads(nameof(Palette.Body), P.Body, surface, bg, Text);
        }
    }

    [Fact]
    public void DimAndHeldTextReadOnEverySurface()
    {
        foreach (var (surface, bg) in Surfaces(P))
        {
            Reads(nameof(Palette.Dim), P.Dim, surface, bg, Text);
            Reads(nameof(Palette.HeldText), P.HeldText, surface, bg, Text);
        }
    }

    [Fact]
    public void LinksReadOnThePageSurfaces()
    {
        foreach (var (surface, bg) in Surfaces(P).Take(4))
        {
            Reads(nameof(Palette.Link), P.Link, surface, bg, Text);
            Reads(nameof(Palette.LinkSoft), P.LinkSoft, surface, bg, Text);
        }
    }

    [Fact]
    public void EveryStateColourDrawnAsTextReadsOnTheRowsItIsDrawnOn()
    {
        var states = new (string Name, RGBAColor32 Colour)[]
        {
            (nameof(Palette.Flying), P.Flying), (nameof(Palette.Held), P.Held), (nameof(Palette.Landed), P.Landed),
            (nameof(Palette.Failed), P.Failed), (nameof(Palette.Ok), P.Ok), (nameof(Palette.Running), P.Running),
        };
        foreach (var (name, colour) in states)
        {
            foreach (var (surface, bg) in Surfaces(P))
            {
                Reads(name, colour, surface, bg, Text);
            }
        }
    }

    [Fact]
    public void TheMapNoteReadsOnTheLand()
    {
        Reads(nameof(Palette.MapNote), P.MapNote, nameof(Palette.Land), P.Land, Text);
        Reads(nameof(Palette.MapNote), P.MapNote, nameof(Palette.LandHere), P.LandHere, Text);
    }

    [Fact]
    public void FailedRowsReadOnTheirRedFills()
    {
        foreach (var (fill, bg) in new[] { (nameof(Palette.FailedBg), P.FailedBg), (nameof(Palette.FailedFocusBg), P.FailedFocusBg), (nameof(Palette.FailedFocusHoverBg), P.FailedFocusHoverBg) })
        {
            Reads(nameof(Palette.FailedText), P.FailedText, fill, bg, Text);
            Reads(nameof(Palette.Body), P.Body, fill, bg, Text);
            Reads(nameof(Palette.Bright), P.Bright, fill, bg, Text);
        }
        Darker(nameof(Palette.FailedFocusBg), P.FailedFocusBg, nameof(Palette.FailedBg), P.FailedBg);
        Darker(nameof(Palette.FailedFocusHoverBg), P.FailedFocusHoverBg, nameof(Palette.FailedFocusBg), P.FailedFocusBg);
    }

    [Fact]
    public void InksOnTheTintsAndTheFillsReadAtFourPointFive()
    {
        foreach (var (name, bg) in new[]
        {
            (nameof(Palette.PassTint), P.PassTint), (nameof(Palette.PassTintHover), P.PassTintHover), (nameof(Palette.PendTint), P.PendTint),
            (nameof(Palette.PendTintHover), P.PendTintHover), (nameof(Palette.FailTint), P.FailTint), (nameof(Palette.FailTintHover), P.FailTintHover),
        })
        {
            Reads(nameof(Palette.Strong), P.Strong, name, bg, Text);
            Reads(nameof(Palette.Bright), P.Bright, name, bg, Text);
        }
        Reads(nameof(Palette.ArmedText), P.ArmedText, nameof(Palette.ArmedBg), P.ArmedBg, Text);
        Reads(nameof(Palette.RetryText), P.RetryText, nameof(Palette.RetryBg), P.RetryBg, Text);
        Reads(nameof(Palette.RetryText), P.RetryText, nameof(Palette.RetryHover), P.RetryHover, Text);
        Reads(nameof(Palette.SelectionText), P.SelectionText, nameof(Palette.SelectionBg), P.SelectionBg, Text);
        Reads(nameof(Palette.Strong), P.Strong, nameof(Palette.Chosen), P.Chosen, Text);
        Reads(nameof(Palette.LightText), P.LightText, nameof(Palette.LightOff), P.LightOff, Text);
    }

    [Fact]
    public void TheRetryButtonStandsOffTheRedRowsItSitsOn()
    {
        foreach (var (fill, bg) in new[] { (nameof(Palette.FailedBg), P.FailedBg), (nameof(Palette.FailedFocusBg), P.FailedFocusBg), (nameof(Palette.FailedFocusHoverBg), P.FailedFocusHoverBg) })
        {
            Reads(nameof(Palette.RetryBg), P.RetryBg, fill, bg, Mark);
            Reads(nameof(Palette.RetryHover), P.RetryHover, fill, bg, Mark);
        }
    }

    [Fact]
    public void TheMarksReachThreeToOne()
    {
        foreach (var (surface, bg) in new[] { (nameof(Palette.PanelBg), P.PanelBg), (nameof(Palette.MenuBg), P.MenuBg), (nameof(Palette.RowAltBg), P.RowAltBg), (nameof(Palette.Ground), P.Ground) })
        {
            Reads(nameof(Palette.CardBorder), P.CardBorder, surface, bg, Mark);
            Reads(nameof(Palette.TipBorder), P.TipBorder, surface, bg, Mark);
        }
        foreach (var (surface, bg) in new[] { (nameof(Palette.PanelBg), P.PanelBg), (nameof(Palette.Ground), P.Ground), (nameof(Palette.HeaderBg), P.HeaderBg) })
        {
            Reads(nameof(Palette.RailAccent), P.RailAccent, surface, bg, Mark);
        }
        Reads(nameof(Palette.ChainEdge), P.ChainEdge, nameof(Palette.Land), P.Land, Mark);
        Reads(nameof(Palette.ChainEdge), P.ChainEdge, nameof(Palette.LandHere), P.LandHere, Mark);
    }

    [Fact]
    public void EveryHoverFillIsAStepDarkerThanItsRestFill()
    {
        Darker(nameof(Palette.RowHoverBg), P.RowHoverBg, nameof(Palette.RowAltBg), P.RowAltBg);
        Darker(nameof(Palette.RowFocusBg), P.RowFocusBg, nameof(Palette.RowHoverBg), P.RowHoverBg);
        Darker(nameof(Palette.RowFocusHoverBg), P.RowFocusHoverBg, nameof(Palette.RowFocusBg), P.RowFocusBg);
        Darker(nameof(Palette.PassTintHover), P.PassTintHover, nameof(Palette.PassTint), P.PassTint);
        Darker(nameof(Palette.PendTintHover), P.PendTintHover, nameof(Palette.PendTint), P.PendTint);
        Darker(nameof(Palette.FailTintHover), P.FailTintHover, nameof(Palette.FailTint), P.FailTint);
        Darker(nameof(Palette.DangerHover), P.DangerHover, nameof(Palette.Danger), P.Danger);
        Darker(nameof(Palette.GoHover), P.GoHover, nameof(Palette.Go), P.Go);
        Darker(nameof(Palette.RetryHover), P.RetryHover, nameof(Palette.RetryBg), P.RetryBg);
        var (rest, hover) = UiThemes.Lit(P);
        Darker("Lit hover", hover, "Lit rest", rest);
    }

    [Fact]
    public void HeldStaysClearOfTheAccentBlueAndTheFailedRed()
    {
        Contrast.HueNear(P.Held, P.RailAccent, 30).ShouldBeFalse("Held is not near the accent blue");
        Contrast.HueNear(P.Held, P.Failed, 20).ShouldBeFalse("Held is not near Failed");
    }

    [Fact]
    public void TheLightStandardGivesTextInputsPaletteColoursAndTheDarkOneKeepsTheirDefaults()
    {
        var was = Palette.Current;
        try
        {
            Palette.Current = P;
            var input = Palette.Input.ShouldNotBeNull();
            input.Background.ShouldBe(P.PanelBg);
            input.Text.ShouldBe(P.Bright);
            input.Border.ShouldBe(P.CardBorder);
            Contrast.Ratio(input.Text, input.Background).ShouldBeGreaterThanOrEqualTo(Text, "input text on its field");
            Contrast.Ratio(input.Placeholder, input.Background).ShouldBeGreaterThanOrEqualTo(Text, "placeholder on its field");
            Contrast.Ratio(input.Border, input.Background).ShouldBeGreaterThanOrEqualTo(Mark, "input edge on its field");
            Contrast.Ratio(input.Text, input.Selection).ShouldBeGreaterThanOrEqualTo(Text, "input text on its selection");

            Palette.Current = Palette.BuiltIn;
            Palette.Input.ShouldBeNull();
        }
        finally
        {
            Palette.Current = was;
        }
    }

    [Fact]
    public void TheLightThemeIsLightAndItsControlsReadOnTheirFills()
    {
        var theme = UiThemes.For(P);
        theme.Palette.ContentBg.ShouldBe(P.Ground);
        var controls = theme.Controls;
        foreach (var (kind, style) in new[] { ("Standard", controls.Standard), ("Accent", controls.Accent), ("Subtle", controls.Subtle) })
        {
            foreach (var (state, fill) in new[] { ("rest", style.RestFill), ("hover", style.HoverFill), ("pressed", style.PressedFill) })
            {
                var on = fill ?? P.PanelBg;
                Contrast.Ratio(style.Ink, on).ShouldBeGreaterThanOrEqualTo(Text, $"{kind} ink on its {state} fill");
            }
        }
    }
}
