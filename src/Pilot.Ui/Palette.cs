using DIR.Lib;

namespace Pilot.Ui;

/// <summary>The views of the Flights page, in the order the header's switch offers them.</summary>
internal enum FlightsViewMode
{
    Canvas,
    Grid,
    List,
}

/// <summary>
/// Every colour the Flights page paints with, so a view is a palette handed to the same builders: the canvas and the night
/// view are one code path, and night is only another record.
/// </summary>
internal sealed record Palette(
    RGBAColor32 Ground,
    RGBAColor32 HeaderBg,
    RGBAColor32 RowAltBg,
    RGBAColor32 RowHoverBg,
    RGBAColor32 RowFocusBg,
    RGBAColor32 RowFocusHoverBg,
    RGBAColor32 Bright,
    RGBAColor32 Body,
    RGBAColor32 Dim,
    RGBAColor32 Faint,
    RGBAColor32 Flying,
    RGBAColor32 Held,
    RGBAColor32 Landed,
    RGBAColor32 PanelBg,
    RGBAColor32 Button,
    RGBAColor32 ButtonHover,
    RGBAColor32 Failed,
    RGBAColor32 MenuBg,
    RGBAColor32 GhostBg,
    RGBAColor32 LinkedBg,
    RGBAColor32 SelectionBg,
    RGBAColor32 SelectionText,
    RGBAColor32 Action,
    RGBAColor32 ActionHover,
    RGBAColor32 LightOff,
    RGBAColor32 LightText,
    RGBAColor32 Well,
    RGBAColor32 Scrim,
    RGBAColor32 LitBg,
    RGBAColor32 LitHover,
    RGBAColor32 Link,
    RGBAColor32 CardHover,
    RGBAColor32 HeldText,
    RGBAColor32 ArmedBg,
    RGBAColor32 ArmedText,
    RGBAColor32 Marked,
    RGBAColor32 Away,
    RGBAColor32 StaleText,
    RGBAColor32 LogBg,
    RGBAColor32 Danger,
    RGBAColor32 DangerHover,
    RGBAColor32 LinkMenuMenuBg,
    RGBAColor32 Highlight,
    RGBAColor32 NavControlsFaint,
    RGBAColor32 HighlightBg,
    RGBAColor32 Go,
    RGBAColor32 GoHover,
    RGBAColor32 Track,
    RGBAColor32 Low,
    RGBAColor32 Chosen,
    RGBAColor32 Ok,
    RGBAColor32 Running,
    RGBAColor32 OutputShade,
    RGBAColor32 CardBorder,
    RGBAColor32 OutputText,
    RGBAColor32 OutputFailed,
    RGBAColor32 PillLit,
    RGBAColor32 PillLitHover,
    RGBAColor32 AmberChip,
    RGBAColor32 AmberChipHover,
    RGBAColor32 StaleChip,
    RGBAColor32 StaleChipHover,
    RGBAColor32 PassTint,
    RGBAColor32 PassTintHover,
    RGBAColor32 PendTint,
    RGBAColor32 PendTintHover,
    RGBAColor32 FailTint,
    RGBAColor32 FailTintHover,
    RGBAColor32 TipBg,
    RGBAColor32 TipBorder,
    RGBAColor32 Strong,
    RGBAColor32 LinkSoft,
    RGBAColor32 RailSeparator,
    RGBAColor32 RailAccent,
    RGBAColor32 RailActiveText,
    RGBAColor32 RailInactiveText,
    RGBAColor32 RailClose,
    RGBAColor32 RailDisabled,
    RGBAColor32 Land,
    RGBAColor32 LandHere,
    RGBAColor32 ChainEdge,
    RGBAColor32 RoutePassed,
    RGBAColor32 RouteAhead,
    RGBAColor32 FailedBg,
    RGBAColor32 FailedFocusBg,
    RGBAColor32 FailedFocusHoverBg,
    RGBAColor32 FailedText,
    RGBAColor32 RetryBg,
    RGBAColor32 RetryHover,
    RGBAColor32 RetryText,
    RGBAColor32 MapNote)
{
    // Ambient per async flow, as DIR.Lib keeps its own: a test that sets it changes nothing for tests running beside it or after it.
    private static readonly AsyncLocal<Palette?> _current = new();

    /// <summary>The palette the page being built paints with: set by each page and the chrome from the Night switch at the start of a build, read by the colour properties.</summary>
    public static Palette Current
    {
        get => _current.Value ?? Standard;
        set => _current.Value = value;
    }

    /// <summary>Makes the page about to be built paint with the window's palette: night while the switch is on, else the standard one.</summary>
    public static void Use(NightSwitch? night) => _current.Value = night?.Palette ?? Standard;

    /// <summary>The colours a text input paints with while Night is on, else null so the input keeps its own defaults.</summary>
    public static TextInputColors? Input => ReferenceEquals(Current, Night) ? _nightInput ??= NightInputColors() : null;

    /// <summary>A colour emoji while the standard palette is on, else a mark the UI face draws: a colour glyph cannot be painted red, and the UI face has no emoji.</summary>
    public static string Glyph(string emoji, string plain) => ReferenceEquals(Current, Night) ? plain : emoji;

    private static TextInputColors? _nightInput;

    private static TextInputColors NightInputColors() => new()
    {
        Background = Night.RowAltBg,
        BackgroundActive = Night.HeaderBg,
        Border = Night.Faint,
        BorderActive = Night.Dim,
        Text = Night.Bright,
        Placeholder = Night.Dim,
        Cursor = Night.Held,
        Selection = Night.RowFocusBg,
    };

    private static Palette? _standard;

    /// <summary>
    /// The standard palette: today's colours until <see cref="UseStartupAccent"/> sets it once at startup, then built from the
    /// desktop accent. Tests and pilot-tui never set it, so they keep the built-in colours.
    /// </summary>
    public static Palette Standard => _captureStandard.Value ?? _standard ?? BuiltIn;

    private static readonly AsyncLocal<Palette?> _captureStandard = new();

    /// <summary>
    /// For a capture or a test: until the returned scope is disposed, <see cref="Standard"/> in this async flow is built for
    /// <paramref name="accent"/>, as the window's startup accent would build it. Null changes nothing.
    /// </summary>
    public static IDisposable StandardForCapture(RGBAColor32? accent)
    {
        var was = _captureStandard.Value;
        if (accent is { } a)
        {
            _captureStandard.Value = StandardFor(a);
        }
        return new Restore(() => _captureStandard.Value = was);
    }

    private sealed class Restore(Action undo) : IDisposable
    {
        public void Dispose() => undo();
    }

    /// <summary>Builds the standard palette from the desktop accent, once, before the first frame; null keeps the built-in colours. Throws when set twice.</summary>
    public static void UseStartupAccent(RGBAColor32? accent)
    {
        if (Interlocked.CompareExchange(ref _standard, StandardFor(accent), null) is not null)
        {
            throw new InvalidOperationException("The standard palette is set once, at startup.");
        }
    }

    /// <summary>Today's Standard colours, with the blue accent literals.</summary>
    internal static Palette BuiltIn { get; } = new(
        Ground: new(0x12, 0x12, 0x18, 0xff),
        HeaderBg: new(0x1b, 0x1c, 0x24, 0xff),
        RowAltBg: new(0x16, 0x17, 0x1e, 0xff),
        RowHoverBg: new(0x22, 0x24, 0x2e, 0xff),
        RowFocusBg: new(0x26, 0x33, 0x4a, 0xff),
        // A selected row under the pointer: RowFocusBg a little lighter, lighter than both the focus and hover fills; Bright is 8.6:1 on it, Body 6.3:1.
        RowFocusHoverBg: new(0x32, 0x3e, 0x5a, 0xff),
        Bright: new(0xe6, 0xe7, 0xee, 0xff),
        Body: new(0xc4, 0xc6, 0xd0, 0xff),
        Dim: new(0x86, 0x89, 0x98, 0xff),
        Faint: new(0x5c, 0x5f, 0x6c, 0xff),
        Flying: new(0x4c, 0xc3, 0x8a, 0xff),
        Held: new(0xf0, 0xb4, 0x3c, 0xff),
        Landed: new(0x6f, 0x9b, 0xd8, 0xff),
        PanelBg: new(0x18, 0x19, 0x21, 0xff),
        Button: new(0x2a, 0x3a, 0x58, 0xff),
        ButtonHover: new(0x35, 0x4a, 0x70, 0xff),
        Failed: new(0xe0, 0x5a, 0x5a, 0xff),
        MenuBg: new(0x1f, 0x21, 0x2b, 0xff),
        GhostBg: new(0x14, 0x15, 0x1c, 0xff),
        LinkedBg: new(0x20, 0x27, 0x36, 0xff),
        // Selected text is drawn again on its bar, in the page's brightest ink (6.6:1 on the bar).
        SelectionBg: new(0x2f, 0x4d, 0x8a, 0xff),
        SelectionText: new(0xe6, 0xe7, 0xee, 0xff),
        Action: new(0x2c, 0x35, 0x4a, 0xff),
        ActionHover: new(0x3a, 0x46, 0x62, 0xff),
        LightOff: new(0x5c, 0x48, 0x22, 0xff),
        LightText: new(0x1a, 0x14, 0x08, 0xff),
        Well: new(0x12, 0x13, 0x19, 0xff),
        Scrim: new(0x0b, 0x0c, 0x10, 0xf4),
        LitBg: new(0x3d, 0x6f, 0xb8, 0xff),
        LitHover: new(0x4c, 0x82, 0xd0, 0xff),
        Link: new(0x8a, 0xb4, 0xf8, 0xff),
        CardHover: new(0x2a, 0x2d, 0x3a, 0xff),
        HeldText: new(0x9a, 0x9d, 0xac, 0xff),
        ArmedBg: new(0x4a, 0x35, 0x7a, 0xff),
        ArmedText: new(0xe6, 0xe7, 0xee, 0xff),
        Marked: new(0x2a, 0x24, 0x18, 0xff),
        Away: new(0x6a, 0x6d, 0x7a, 0xff),
        StaleText: new(0xb4, 0xb7, 0xc4, 0xff),
        LogBg: new(0x10, 0x10, 0x15, 0xff),
        Danger: new(0xb3, 0x26, 0x1e, 0xff),
        DangerHover: new(0xbd, 0x2c, 0x23, 0xff),
        LinkMenuMenuBg: new(0x38, 0x3e, 0x54, 0xff),
        Highlight: new(0x4a, 0x58, 0x7a, 0xff),
        NavControlsFaint: new(0x4a, 0x4d, 0x5a, 0xff),
        HighlightBg: new(0x33, 0x40, 0x5c, 0xff),
        Go: new(0x1f, 0x6b, 0x45, 0xff),
        GoHover: new(0x27, 0x85, 0x56, 0xff),
        Track: new(0x2a, 0x2c, 0x38, 0xff),
        Low: new(0x5a, 0x8f, 0xd8, 0xff),
        Chosen: new(0x2f, 0x5f, 0xa8, 0xff),
        Ok: new(0x5c, 0xb8, 0x6e, 0xff),
        Running: new(0xe8, 0xb0, 0x4a, 0xff),
        OutputShade: new(0x1e, 0x20, 0x2a, 0xff),
        // The frame of a card and the panel's edge: 3:1 or better on the panel and on the card (a mark, not text).
        CardBorder: new(0x6c, 0x72, 0x86, 0xff),
        OutputText: new(0xd0, 0xd3, 0xde, 0xff),
        OutputFailed: new(0xf0, 0x7a, 0x7a, 0xff),
        PillLit: new(0x2f, 0x5a, 0x8c, 0xff),
        PillLitHover: new(0x3a, 0x6c, 0xa6, 0xff),
        AmberChip: new(0x6b, 0x52, 0x1c, 0xff),
        AmberChipHover: new(0x85, 0x66, 0x23, 0xff),
        StaleChip: new(0x26, 0x28, 0x32, 0xff),
        StaleChipHover: new(0x31, 0x34, 0x40, 0xff),
        PassTint: new(0x1f, 0x6b, 0x45, 0xff),
        PassTintHover: new(0x23, 0x74, 0x4c, 0xff),
        PendTint: new(0x6b, 0x52, 0x1c, 0xff),
        PendTintHover: new(0x78, 0x5c, 0x20, 0xff),
        FailTint: new(0x7a, 0x28, 0x28, 0xff),
        FailTintHover: new(0x96, 0x32, 0x32, 0xff),
        TipBg: new(0x24, 0x26, 0x31, 0xf4),
        TipBorder: new(0x3a, 0x3d, 0x4c, 0xff),
        Strong: new(0xff, 0xff, 0xff, 0xff),
        LinkSoft: new(0x8f, 0xb8, 0xf0, 0xff),
        RailSeparator: new(0x3a, 0x3a, 0x48, 0xff),
        RailAccent: new(0x44, 0x88, 0xff, 0xff),
        RailActiveText: new(0xf0, 0xf0, 0xf0, 0xff),
        RailInactiveText: new(0x9a, 0x9a, 0xa6, 0xff),
        RailClose: new(0xc0, 0xc0, 0xc8, 0xff),
        RailDisabled: new(0x4a, 0x4a, 0x58, 0xff),
        // The map's land is a shade off the ground, the node the window runs on a shade lighter; routes passed are bright, ahead dim.
        Land: new(0x1a, 0x1e, 0x2a, 0xff),
        LandHere: new(0x1e, 0x2a, 0x38, 0xff),
        // The edge round a picked flight's chained rows on the map (pilot #494), with the land left under their words: LinkedBg, a shade of the
        // page's ground, all but vanished on the land (1.03:1 over LandHere). A teal mark, 3.58:1 over LandHere and 4.09:1 over Land, and an
        // edge where the picked row is a blue fill.
        ChainEdge: new(0x38, 0x8a, 0x8a, 0xff),
        RoutePassed: new(0x6f, 0x9b, 0xd8, 0xff),
        RouteAhead: new(0x5c, 0x5f, 0x6c, 0xff),
        // A flight whose move failed: a red ground for its row and band, words on it (Bright, Body and FailedText are 6:1 or
        // more on it), and a light Retry button that stands out from the red (its edge is 11:1 against it, its words 13:1).
        FailedBg: new(0x4a, 0x1a, 0x1e, 0xff),
        // The same red with the row selected: FailedText is 4.9:1 on it, Body 6:1.
        FailedFocusBg: new(0x66, 0x24, 0x2a, 0xff),
        // That selected red row under the pointer, a step lighter: FailedText is 4.67:1 on it, Body 6.2:1 (a lift past this drops FailedText under 4.5:1).
        FailedFocusHoverBg: new(0x6c, 0x28, 0x2e, 0xff),
        FailedText: new(0xff, 0x8a, 0x8a, 0xff),
        RetryBg: new(0xf3, 0xd9, 0xd9, 0xff),
        RetryHover: new(0xff, 0xff, 0xff, 0xff),
        RetryText: new(0x12, 0x12, 0x18, 0xff),
        // The map's notes under a stop (the queue reason, between legs): a step up from Dim, which is 4.2:1 on the land; this is 5.4:1.
        MapNote: new(0x9a, 0x9d, 0xac, 0xff));

    private const double MarkRatio = 3.0;
    private const double TextRatio = 4.5;

    // How near (degrees of hue) an accent may sit to Held or Failed before a selected row would read as that state.
    private const double StateHueGap = 30.0;

    /// <summary>
    /// The Standard palette with the accent roles taken from <paramref name="accent"/> (a colour that reads on dark chrome); null is exactly
    /// <see cref="BuiltIn"/>. Which roles follow the desktop and which are meaning:
    /// ACCENT (follow it): RailAccent (a mark), Link and LinkSoft (text), RowFocusBg, RowFocusHoverBg (the focus fill lifted toward Bright by the largest step that still reads) and SelectionBg (tints mixed from the accent and the
    /// ground), LitBg/LitHover, Chosen, PillLit/PillLitHover and Button/ButtonHover (fills mixed from the accent and the ground, hover mixed
    /// toward Bright). MEANING (always literal): Flying, Held, Landed (a state colour, not an accent), Failed and its tints (FailedFocusBg, FailedFocusHoverBg), Ok, Running,
    /// severities, lights, Armed, Go, Danger, Retry. Night is another record and never takes an accent.
    /// Each accent role is measured (WCAG) against what it is drawn on and falls back to the built-in blue for that role when it misses
    /// 3:1 as a mark or 4.5:1 as text; SelectionBg and RowFocusBg also fall back when the accent's hue is near Held or Failed, so a selected row
    /// never reads as a held or failed one.
    /// </summary>
    internal static Palette StandardFor(RGBAColor32? accent)
    {
        var b = BuiltIn;
        if (accent is not { } a)
        {
            return b;
        }
        var surfaces = new[] { b.Ground, b.PanelBg, b.MenuBg, b.HeaderBg };
        bool Reads(RGBAColor32 c, double ratio) => surfaces.All(s => Contrast.Ratio(c, s) >= ratio);
        var stateLike = Contrast.HueNear(a, b.Held, StateHueGap) || Contrast.HueNear(a, b.Failed, StateHueGap);

        var rail = Reads(a, MarkRatio) ? a : b.RailAccent;
        var link = Reads(a, TextRatio) ? a : b.Link;
        var linkSoft = Contrast.Mix(link, b.Bright, 0.1);
        if (!Reads(linkSoft, TextRatio))
        {
            linkSoft = b.LinkSoft;
        }

        // A fill is the accent mixed into the ground; its words must read on it, and it must stand off the ground as a mark.
        RGBAColor32 Fill(double t, RGBAColor32 words, RGBAColor32 fallback, bool mark = true)
        {
            var c = Contrast.Mix(b.Ground, a, t);
            return Contrast.Ratio(c, words) >= TextRatio && (!mark || Contrast.Ratio(c, b.Ground) >= MarkRatio) ? c : fallback;
        }
        (RGBAColor32 Fill, RGBAColor32 Hover) Pair(double t, RGBAColor32 words, RGBAColor32 fill, RGBAColor32 hover)
        {
            var c = Fill(t, words, fill);
            if (c == fill)
            {
                return (fill, hover);
            }
            var h = Contrast.Mix(c, b.Bright, 0.12);
            return Contrast.Ratio(h, words) >= TextRatio ? (c, h) : (fill, hover);
        }

        var focus = Contrast.Mix(b.RowAltBg, a, 0.22);
        if (stateLike || Contrast.Ratio(focus, b.Bright) < TextRatio || Contrast.Ratio(focus, b.Body) < TextRatio)
        {
            focus = b.RowFocusBg;
        }
        // The accent's own focus fill is lifted toward Bright by the largest step that still reads; never to a fill that is not lighter than focus.
        var focusHover = b.RowFocusHoverBg;
        if (focus != b.RowFocusBg)
        {
            focusHover = focus;
            foreach (var t in new[] { 0.10, 0.08, 0.06, 0.04, 0.02 })
            {
                var h = Contrast.Mix(focus, b.Bright, t);
                if (Contrast.Ratio(h, b.Bright) >= TextRatio && Contrast.Ratio(h, b.Body) >= TextRatio)
                {
                    focusHover = h;
                    break;
                }
            }
        }
        var selection = stateLike ? b.SelectionBg : Fill(0.5, b.SelectionText, b.SelectionBg, mark: false);
        var lit = Pair(0.55, b.Strong, b.LitBg, b.LitHover);
        var pill = Pair(0.45, b.Strong, b.PillLit, b.PillLitHover);
        var button = Pair(0.3, b.Bright, b.Button, b.ButtonHover);
        var chosen = Fill(0.45, b.Strong, b.Chosen);

        return b with
        {
            RailAccent = rail,
            Link = link,
            LinkSoft = linkSoft,
            RowFocusBg = focus,
            RowFocusHoverBg = focusHover,
            SelectionBg = selection,
            LitBg = lit.Fill,
            LitHover = lit.Hover,
            PillLit = pill.Fill,
            PillLitHover = pill.Hover,
            Button = button.Fill,
            ButtonHover = button.Hover,
            Chosen = chosen,
        };
    }

    // Night's Bright, written once: the map's row notes (MapNote) are drawn in it too, so the two cannot drift apart.
    // Declared before Night, since static initializers run in the order they are written.
    private static readonly RGBAColor32 NightBright = new(0xc8, 0x00, 0x00, 0xff);

    /// <summary>Dim reds on black and nothing else: no green or blue in any channel, so the eye stays dark-adapted.</summary>
    public static Palette Night { get; } = new(
        Ground: new(0x00, 0x00, 0x00, 0xff),
        HeaderBg: new(0x14, 0x00, 0x00, 0xff),
        RowAltBg: new(0x0c, 0x00, 0x00, 0xff),
        RowHoverBg: new(0x26, 0x00, 0x00, 0xff),
        // 0x37 rather than 0x3a so a card id in pure red reaches AA (4.52:1) on a focused row (owner decision on PIL1484c40).
        RowFocusBg: new(0x37, 0x00, 0x00, 0xff),
        // Between RowHoverBg (0x26) and RowFocusBg (0x37), red only, and darker than the focus fill on purpose: pure red (a card id) reaches 4.5:1 only on a red channel of 0x37 or below (0x38 gives 4.498),
        // so no red above RowFocusBg carries it. 0x2e keeps the hovered selection distinct from both neighbours.
        RowFocusHoverBg: new(0x2e, 0x00, 0x00, 0xff),
        Bright: NightBright,
        Body: new(0xa0, 0x00, 0x00, 0xff),
        Dim: new(0x70, 0x00, 0x00, 0xff),
        Faint: new(0x50, 0x00, 0x00, 0xff),
        Flying: new(0xb0, 0x00, 0x00, 0xff),
        Held: new(0xe0, 0x00, 0x00, 0xff),
        Landed: new(0x60, 0x00, 0x00, 0xff),
        PanelBg: new(0x10, 0x00, 0x00, 0xff),
        Button: new(0x30, 0x00, 0x00, 0xff),
        ButtonHover: new(0x44, 0x00, 0x00, 0xff),
        Failed: new(0xf0, 0x00, 0x00, 0xff),
        MenuBg: new(0x18, 0x00, 0x00, 0xff),
        GhostBg: new(0x08, 0x00, 0x00, 0xff),
        LinkedBg: new(0x1e, 0x00, 0x00, 0xff),
        // A bar as bright as the palette goes with black on it (4.7:1): the night view has no red dark enough to read its own ink on.
        SelectionBg: new(0xf0, 0x00, 0x00, 0xff),
        SelectionText: new(0x00, 0x00, 0x00, 0xff),
        Action: new(0x2d, 0x00, 0x00, 0xff),
        ActionHover: new(0x3b, 0x00, 0x00, 0xff),
        LightOff: new(0x3e, 0x00, 0x00, 0xff),
        LightText: new(0x11, 0x00, 0x00, 0xff),
        Well: new(0x10, 0x00, 0x00, 0xff),
        Scrim: new(0x0a, 0x00, 0x00, 0xf4),
        LitBg: new(0x5a, 0x00, 0x00, 0xff),
        LitHover: new(0x6a, 0x00, 0x00, 0xff),
        Link: new(0xc8, 0x00, 0x00, 0xff),
        CardHover: new(0x27, 0x00, 0x00, 0xff),
        HeldText: new(0x86, 0x00, 0x00, 0xff),
        // Black on the brightest red (4.7:1): no dark red in the night palette lets red words read at 4.5:1, which the armed chip's words need.
        ArmedBg: new(0xf0, 0x00, 0x00, 0xff),
        ArmedText: new(0x00, 0x00, 0x00, 0xff),
        Marked: new(0x1f, 0x00, 0x00, 0xff),
        Away: new(0x5d, 0x00, 0x00, 0xff),
        StaleText: new(0x9c, 0x00, 0x00, 0xff),
        LogBg: new(0x0e, 0x00, 0x00, 0xff),
        Danger: new(0x39, 0x00, 0x00, 0xff),
        DangerHover: new(0x3f, 0x00, 0x00, 0xff),
        LinkMenuMenuBg: new(0x35, 0x00, 0x00, 0xff),
        Highlight: new(0x4a, 0x00, 0x00, 0xff),
        NavControlsFaint: new(0x42, 0x00, 0x00, 0xff),
        HighlightBg: new(0x36, 0x00, 0x00, 0xff),
        Go: new(0x4b, 0x00, 0x00, 0xff),
        GoHover: new(0x5d, 0x00, 0x00, 0xff),
        Track: new(0x26, 0x00, 0x00, 0xff),
        Low: new(0x74, 0x00, 0x00, 0xff),
        Chosen: new(0x4d, 0x00, 0x00, 0xff),
        Ok: new(0x87, 0x00, 0x00, 0xff),
        Running: new(0x99, 0x00, 0x00, 0xff),
        OutputShade: new(0x1b, 0x00, 0x00, 0xff),
        CardBorder: new(0xd0, 0x00, 0x00, 0xff),
        OutputText: new(0xb3, 0x00, 0x00, 0xff),
        OutputFailed: new(0x7d, 0x00, 0x00, 0xff),
        PillLit: new(0x48, 0x00, 0x00, 0xff),
        PillLitHover: new(0x56, 0x00, 0x00, 0xff),
        AmberChip: new(0x47, 0x00, 0x00, 0xff),
        AmberChipHover: new(0x58, 0x00, 0x00, 0xff),
        StaleChip: new(0x22, 0x00, 0x00, 0xff),
        StaleChipHover: new(0x2c, 0x00, 0x00, 0xff),
        PassTint: new(0x4b, 0x00, 0x00, 0xff),
        PassTintHover: new(0x52, 0x00, 0x00, 0xff),
        PendTint: new(0x47, 0x00, 0x00, 0xff),
        PendTintHover: new(0x50, 0x00, 0x00, 0xff),
        FailTint: new(0x30, 0x00, 0x00, 0xff),
        FailTintHover: new(0x3c, 0x00, 0x00, 0xff),
        TipBg: new(0x20, 0x00, 0x00, 0xf4),
        TipBorder: new(0x34, 0x00, 0x00, 0xff),
        Strong: new(0xd9, 0x00, 0x00, 0xff),
        LinkSoft: new(0x98, 0x00, 0x00, 0xff),
        RailSeparator: new(0x32, 0x00, 0x00, 0xff),
        RailAccent: new(0x6e, 0x00, 0x00, 0xff),
        RailActiveText: new(0xcc, 0x00, 0x00, 0xff),
        RailInactiveText: new(0x84, 0x00, 0x00, 0xff),
        RailClose: new(0xa3, 0x00, 0x00, 0xff),
        RailDisabled: new(0x40, 0x00, 0x00, 0xff),
        Land: new(0x14, 0x00, 0x00, 0xff),
        LandHere: new(0x1c, 0x00, 0x00, 0xff),
        // A chained row's edge: every Night colour is a red of one hue, and a fill that stepped 1.1:1 over both the land and the picked row hid
        // the row's Dim words (1.28:1 on it). As an edge the words keep the land; Bright is the one night red a mark reaches 3:1 with (3.3:1).
        ChainEdge: NightBright,
        RoutePassed: new(0xa0, 0x00, 0x00, 0xff),
        RouteAhead: new(0x58, 0x00, 0x00, 0xff),
        FailedBg: new(0x20, 0x00, 0x00, 0xff),
        FailedFocusBg: new(0x30, 0x00, 0x00, 0xff),
        // Above FailedFocusBg, red only; FailedText (0xff red) is 4.58:1 on it.
        FailedFocusHoverBg: new(0x34, 0x00, 0x00, 0xff),
        FailedText: new(0xff, 0x00, 0x00, 0xff),
        RetryBg: new(0xf0, 0x00, 0x00, 0xff),
        RetryHover: new(0xff, 0x00, 0x00, 0xff),
        RetryText: new(0x00, 0x00, 0x00, 0xff),
        // Night is red only, so no text reaches 4.5:1 on the land: Bright is its strongest ramp step that is not the accent, 3.3:1, where Dim is 1.6:1.
        MapNote: NightBright);
}
