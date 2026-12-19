using System.Runtime.CompilerServices;
using DIR.Lib;
using SharpAstro.Fonts.Rendering;

namespace Pilot.Ui;

/// <summary>
/// The one place pilot's <see cref="Palette"/> becomes DIR.Lib's <see cref="UiTheme"/> (PIL1232), so every library control
/// (icon toggle, icon action, segmented control) is drawn from pilot's own colours and a later control takes the theme from here.
/// </summary>
internal static class UiThemes
{
    // One theme per palette, built once: a UiPalette is a reference type and building one in a draw call is a per-frame allocation.
    private static readonly ConditionalWeakTable<Palette, UiTheme> _themes = new();

    /// <summary>The theme for <paramref name="palette"/>: the standard palette's, the night palette's or an accent-built standard one.</summary>
    public static UiTheme For(Palette palette) => _themes.GetValue(palette, Build);

    /// <summary>The theme for the palette the page being built paints with.</summary>
    public static UiTheme Current => For(Palette.Current);

    /// <summary>
    /// The fill of a control pilot still draws itself (a status pill, a picker row, a list header) when it is plain: the library's neutral control
    /// fill and its hover, so a hand-drawn control and DIR.Lib's Standard button are one grey. Not a button fill: a button is Builder.Button.
    /// </summary>
    public static (RGBAColor32 Bg, RGBAColor32 Hover) Neutral(Palette p) => (For(p).Palette.ControlFill, For(p).Palette.ControlFillHover);

    /// <summary>The fill of such a control while it is the chosen one: the palette's Chosen (the accent mixed into the ground; night's own red) and its hover.</summary>
    public static (RGBAColor32 Bg, RGBAColor32 Hover) Lit(Palette p) => (p.Chosen, Contrast.Mix(p.Chosen, p.Bright, 0.12));

    /// <summary>The neutral pair for the palette the page being built paints with.</summary>
    public static (RGBAColor32 Bg, RGBAColor32 Hover) NeutralNow => Neutral(Palette.Current);

    /// <summary>The lit pair for the palette the page being built paints with.</summary>
    public static (RGBAColor32 Bg, RGBAColor32 Hover) LitNow => Lit(Palette.Current);

    /// <summary>Ink on an accent fill must read at this ratio (WCAG AA body text).</summary>
    public const double InkRatio = 4.5;

    /// <summary>
    /// Which pilot colour feeds each slot: ContentBg=Ground, PanelBg=PanelBg, HeaderBg=HeaderBg, RaisedBg=MenuBg, Edge=CardBorder,
    /// Separator=RailSeparator, BodyText=Bright, DimText=Dim, HeaderText=Bright, Accent=RailAccent (the colour the pinned bar's button
    /// already used) unless the ink that reads on it misses <see cref="InkRatio"/>, then SelectionBg (night: RailAccent is a dim red no
    /// ink reads on, SelectionBg is the brightest red with black on it), Selection=SelectionBg, SelectionText=SelectionText,
    /// Info=Link, Warn=Held, Error=Failed, Success=Ok. Metrics: ButtonHeight is AboutCard.HeaderButton, the height of the header's own buttons.
    /// </summary>
    private static UiTheme Build(Palette p)
    {
        var accent = InkRatioOn(p, p.RailAccent) >= InkRatio ? p.RailAccent : p.SelectionBg;
        var theme = new UiTheme
        {
            Palette = new UiPalette
            {
                ContentBg = p.Ground,
                PanelBg = p.PanelBg,
                HeaderBg = p.HeaderBg,
                RaisedBg = p.MenuBg,
                Edge = p.CardBorder,
                Separator = p.RailSeparator,
                BodyText = p.Bright,
                DimText = p.Dim,
                HeaderText = p.Bright,
                Accent = accent,
                Selection = p.SelectionBg,
                SelectionText = p.SelectionText,
                Info = p.Link,
                Warn = p.Held,
                Error = p.Failed,
                Success = p.Ok,
            },
            Metrics = new UiMetrics(12f, 6f, AboutCard.HeaderButton, 24f, AboutCard.HeaderButton),
        };
        // The neutral control roles default to a step of the panel towards white, a grey; night's steps go towards its red, and stay dark
        // enough (red channel 0x38 or less) for pure red ink to read 4.5:1 on every step, rest, hover and pressed: no other night red reaches it
        // (Bright c80000 is 3.2:1 on the first step). Its ink for the controls, and the Error ink of a destroying button, are that pure red
        // (FailedText); SharpAstro/DIR.Lib#397 asks the library to derive the steps from the ink so this goes. Set before anything reads theme.Controls, which derives from the palette it sees first.
        if (ReferenceEquals(p, Palette.Night))
        {
            var panel = theme.Palette.PanelBg;
            theme = theme with { Palette = theme.Palette with
            {
                BodyText = p.FailedText,
                Error = p.FailedText,
                ControlFill = RGBAColor32.Mix(panel, p.Bright, 0.06f),
                ControlFillHover = RGBAColor32.Mix(panel, p.Bright, 0.12f),
                ControlFillPressed = RGBAColor32.Mix(panel, p.Bright, 0.18f),
                ControlEdge = p.Bright, // 0.6 of the way from the panel left a 1.9:1 edge on black; Bright is 3.4:1, the 3:1 an edge needs
                // A colour emoji is recoloured between night's dimmest red (a disabled rail icon's, #400000) and its brightest (the selection's, #f00000):
                // DIR.Lib hands it to the renderer with UsePalette (SharpAstro/.github#35), so pilot wires no tint of its own (pilot #2001).
                ColorGlyphTint = new GlyphTint(p.RailDisabled, p.SelectionBg),
            } };
        }
        // The library derives the off switch's knob and ring in a neutral grey; night paints nothing but red on black, so they take the palette's reds.
        if (ReferenceEquals(p, Palette.Night))
        {
            theme = theme with { Controls = theme.Controls with { Switch = theme.Controls.SwitchOrDerived with { OffKnob = p.Bright, OffHoverKnob = p.Bright, OffEdge = p.Bright, OffKnobEdge = null, LabelInk = p.FailedText, DisabledInk = p.Dim } } };
        }
        return theme;
    }

    // The ratio of the ink DIR.Lib would pick (BodyText or ContentBg, the better) on a fill.
    private static double InkRatioOn(Palette p, RGBAColor32 fill) => Math.Max(Contrast.Ratio(p.Bright, fill), Contrast.Ratio(p.Ground, fill));
}
