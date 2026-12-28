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
    RGBAColor32 Failed,
    RGBAColor32 MenuBg,
    RGBAColor32 GhostBg,
    RGBAColor32 LinkedBg,
    RGBAColor32 SelectionBg,
    RGBAColor32 SelectionText,
    RGBAColor32 LightOff,
    RGBAColor32 LightText,
    RGBAColor32 Well,
    RGBAColor32 Scrim,
    RGBAColor32 Link,
    RGBAColor32 CardHover,
    RGBAColor32 HeldText,
    RGBAColor32 ArmedBg,
    RGBAColor32 ArmedText,
    RGBAColor32 Marked,
    RGBAColor32 Away,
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

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Palette, System.Runtime.CompilerServices.StrongBox<int>> Generations = new();
    private static int _lastGeneration;

    /// <summary>
    /// A number that is the same for as long as <paramref name="palette"/> (this instance) is the one in front and differs from every other palette's: the theme
    /// generation of a kept layout (<see cref="KeptPart{TKey}"/>), so a Night switch or a live accent change rebuilds every kept tree without each key listing colours.
    /// By instance, not by value: a palette made with <c>with</c> is another palette.
    /// </summary>
    public static int GenerationOf(Palette palette) => Generations.GetValue(palette, _ => new System.Runtime.CompilerServices.StrongBox<int>(Interlocked.Increment(ref _lastGeneration))).Value;

    /// <summary>Makes the page about to be built paint with the window's palette: night while the switch is on, else the standard one.</summary>
    public static void Use(NightSwitch? night) => _current.Value = night?.Palette ?? Standard;

    /// <summary>
    /// Makes the page about to be built paint with the window's palette (<see cref="Use(NightSwitch?)"/>) and hands its UiPalette to the renderer
    /// (<see cref="Renderer{TSurface}.UsePalette(UiPalette)"/>), which takes the palette's <see cref="UiPalette.ColorGlyphTint"/>, so a colour emoji is
    /// recoloured wherever a frame picks night. Cheap to do each frame.
    /// </summary>
    public static void Use<TSurface>(NightSwitch? night, Renderer<TSurface> renderer)
    {
        Use(night);
        renderer.UsePalette(UiThemes.For(Current).Palette);
    }

    /// <summary>The colours a text input paints with while Night is on, else null so the input keeps its own defaults.</summary>
    public static TextInputColors? Input => ReferenceEquals(Current, Night) ? _nightInput ??= NightInputColors()
        : Current.IsDark ? null
        : LightInputs.GetValue(Current, LightInputColors);

    // One input colour set per light palette instance, as UiThemes keeps one theme: a live accent change builds a new palette and so a new set.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Palette, TextInputColors> LightInputs = new();

    // The light Standard's inputs: a white field on the pale page with a visible edge (3:1), the accent on focus, dark ink, a placeholder that reads (4.5:1).
    private static TextInputColors LightInputColors(Palette p) => new()
    {
        Background = p.PanelBg,
        BackgroundActive = p.PanelBg,
        Border = p.CardBorder,
        BorderActive = p.RailAccent,
        Text = p.Bright,
        Placeholder = p.Dim,
        Cursor = p.Bright,
        Selection = p.SelectionBg,
    };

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
    /// The standard palette: today's colours until <see cref="UseDesktopLook"/> sets it at startup or on a live change, then built from the
    /// desktop accent and mode (dark or light). Tests and pilot-tui never set it, so they keep the built-in colours.
    /// </summary>
    public static Palette Standard => _captureStandard.Value ?? Volatile.Read(ref _standard) ?? BuiltIn;

    private static readonly AsyncLocal<Palette?> _captureStandard = new();

    /// <summary>
    /// For a capture or a test: until the returned scope is disposed, <see cref="Standard"/> in this async flow is built for
    /// <paramref name="accent"/>, as the window's startup accent would build it. Null changes nothing.
    /// </summary>
    public static IDisposable StandardForCapture(RGBAColor32? accent, bool dark = true)
    {
        var was = _captureStandard.Value;
        if (accent is not null || !dark)
        {
            _captureStandard.Value = StandardFor(accent, dark);
        }
        return new Restore(() => _captureStandard.Value = was);
    }

    private sealed class Restore(Action undo) : IDisposable
    {
        public void Dispose() => undo();
    }

    /// <summary>
    /// Builds the standard palette from the desktop accent and mode (dark or light chrome) and swaps it in atomically; a null accent on dark is
    /// exactly <see cref="BuiltIn"/>, on light exactly <see cref="BuiltInLight"/>.
    /// Callable again whenever the desktop accent or mode changes: a frame reads <see cref="Standard"/> once and sees the old or the new palette, never a mix.
    /// <see cref="UiThemes"/> keys its themes on the palette instance, so the new palette gets a fresh theme and the old one is collected with it.
    /// </summary>
    public static void UseDesktopLook(RGBAColor32? accent, bool dark) => Volatile.Write(ref _standard, accent is null && dark ? null : StandardFor(accent, dark));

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
        Failed: new(0xe0, 0x5a, 0x5a, 0xff),
        MenuBg: new(0x1f, 0x21, 0x2b, 0xff),
        GhostBg: new(0x14, 0x15, 0x1c, 0xff),
        LinkedBg: new(0x20, 0x27, 0x36, 0xff),
        // Selected text is drawn again on its bar, in the page's brightest ink (6.6:1 on the bar).
        SelectionBg: new(0x2f, 0x4d, 0x8a, 0xff),
        SelectionText: new(0xe6, 0xe7, 0xee, 0xff),
        LightOff: new(0x5c, 0x48, 0x22, 0xff),
        LightText: new(0x1a, 0x14, 0x08, 0xff),
        Well: new(0x12, 0x13, 0x19, 0xff),
        Scrim: new(0x0b, 0x0c, 0x10, 0xf4),
        Link: new(0x8a, 0xb4, 0xf8, 0xff),
        CardHover: new(0x2a, 0x2d, 0x3a, 0xff),
        HeldText: new(0x9a, 0x9d, 0xac, 0xff),
        ArmedBg: new(0x4a, 0x35, 0x7a, 0xff),
        ArmedText: new(0xe6, 0xe7, 0xee, 0xff),
        Marked: new(0x2a, 0x24, 0x18, 0xff),
        Away: new(0x6a, 0x6d, 0x7a, 0xff),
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

    /// <summary>
    /// The Standard palette for a light desktop (PIL1745), designed role by role beside <see cref="BuiltIn"/>: a light grey ground with white panels and
    /// cards that keep an edge, dark inks, state colours deep enough to read as text on the pale rows, tints as pale fills with dark ink, and every
    /// hover or pressed fill a step darker than its rest fill (the dark palette lifts them lighter). Held stays amber-brown, clear of the accent blue.
    /// </summary>
    internal static Palette BuiltInLight { get; } = new(
        Ground: new(0xec, 0xee, 0xf3, 0xff),
        HeaderBg: new(0xe2, 0xe5, 0xed, 0xff),
        RowAltBg: new(0xf6, 0xf7, 0xfa, 0xff),
        RowHoverBg: new(0xe3, 0xe8, 0xf2, 0xff),
        RowFocusBg: new(0xd6, 0xe3, 0xf7, 0xff),
        // A selected row under the pointer: a step darker than RowFocusBg, as every light hover is; Bright is 11:1 on it, Dim 5:1.
        RowFocusHoverBg: new(0xc8, 0xd9, 0xf3, 0xff),
        Bright: new(0x14, 0x16, 0x1c, 0xff),
        Body: new(0x2a, 0x2d, 0x37, 0xff),
        Dim: new(0x45, 0x49, 0x58, 0xff),
        // Faint is text too (column headers, "ended"): 4.5:1 on the ground and the header, still a step lighter than Dim.
        Faint: new(0x5e, 0x63, 0x73, 0xff),
        // The state colours are text on the pale rows as well as marks: each is 4.5:1 or better on the page surfaces and the row fills.
        Flying: new(0x0c, 0x62, 0x3d, 0xff),
        Held: new(0x85, 0x52, 0x00, 0xff),
        Landed: new(0x22, 0x50, 0x9e, 0xff),
        PanelBg: new(0xff, 0xff, 0xff, 0xff),
        Failed: new(0xad, 0x22, 0x1b, 0xff),
        MenuBg: new(0xff, 0xff, 0xff, 0xff),
        GhostBg: new(0xf3, 0xf4, 0xf8, 0xff),
        LinkedBg: new(0xe6, 0xed, 0xf9, 0xff),
        // Selected text is drawn again on its bar: the page's darkest ink on a light blue bar.
        SelectionBg: new(0xb9, 0xd0, 0xf5, 0xff),
        SelectionText: new(0x0b, 0x12, 0x20, 0xff),
        // The lamp that is off: a pale straw with a deep brown word on it.
        LightOff: new(0xe8, 0xd9, 0xb0, 0xff),
        LightText: new(0x3d, 0x2e, 0x0a, 0xff),
        Well: new(0xf1, 0xf2, 0xf6, 0xff),
        // The sheet behind a modal: a pale veil, since the page itself is pale.
        Scrim: new(0xe9, 0xeb, 0xf1, 0xf4),
        Link: new(0x16, 0x50, 0xb8, 0xff),
        CardHover: new(0xe8, 0xec, 0xf5, 0xff),
        HeldText: new(0x4c, 0x50, 0x61, 0xff),
        ArmedBg: new(0xd9, 0xcc, 0xf2, 0xff),
        ArmedText: new(0x2a, 0x1a, 0x5a, 0xff),
        Marked: new(0xff, 0xf4, 0xd6, 0xff),
        Away: new(0x6b, 0x6f, 0x7e, 0xff),
        LogBg: new(0xf7, 0xf8, 0xfa, 0xff),
        // A red button with white ink on it (6.5:1); the hover is a step darker.
        Danger: new(0xb3, 0x26, 0x1e, 0xff),
        DangerHover: new(0x9c, 0x1f, 0x18, 0xff),
        LinkMenuMenuBg: new(0xd6, 0xdc, 0xea, 0xff),
        Highlight: new(0xa9, 0xbd, 0xe6, 0xff),
        NavControlsFaint: new(0xa3, 0xa8, 0xb6, 0xff),
        HighlightBg: new(0xd0, 0xdc, 0xf3, 0xff),
        Go: new(0x1f, 0x7a, 0x4d, 0xff),
        GoHover: new(0x18, 0x6a, 0x41, 0xff),
        Track: new(0xd5, 0xd9, 0xe3, 0xff),
        Low: new(0x2f, 0x64, 0xc0, 0xff),
        // The chosen control: a light blue fill with the strongest ink (black) on it, hover a step darker.
        Chosen: new(0xb4, 0xcd, 0xf3, 0xff),
        Ok: new(0x16, 0x66, 0x2b, 0xff),
        Running: new(0x85, 0x52, 0x00, 0xff),
        OutputShade: new(0xee, 0xf0, 0xf5, 0xff),
        // The frame of a card and the panel's edge: 3:1 or better on the panel, the card and the ground (a mark, not text).
        CardBorder: new(0x7b, 0x81, 0x94, 0xff),
        OutputText: new(0x23, 0x26, 0x2f, 0xff),
        OutputFailed: new(0xa0, 0x1c, 0x1c, 0xff),
        // The status pills' fills: pale, with dark ink; the hover is a step darker.
        PassTint: new(0xc6, 0xeb, 0xd5, 0xff),
        PassTintHover: new(0xb4, 0xe2, 0xc7, 0xff),
        PendTint: new(0xf5, 0xe2, 0xb0, 0xff),
        PendTintHover: new(0xec, 0xd5, 0x95, 0xff),
        FailTint: new(0xf6, 0xc9, 0xc9, 0xff),
        FailTintHover: new(0xef, 0xb4, 0xb4, 0xff),
        TipBg: new(0xff, 0xff, 0xff, 0xf4),
        TipBorder: new(0x7b, 0x81, 0x94, 0xff),
        Strong: new(0x00, 0x00, 0x00, 0xff),
        LinkSoft: new(0x27, 0x5c, 0xb0, 0xff),
        RailSeparator: new(0xc3, 0xc8, 0xd6, 0xff),
        RailAccent: new(0x1f, 0x62, 0xd4, 0xff),
        RailActiveText: new(0x14, 0x16, 0x1c, 0xff),
        RailInactiveText: new(0x55, 0x5a, 0x6a, 0xff),
        RailClose: new(0x4a, 0x4e, 0x5c, 0xff),
        RailDisabled: new(0xa8, 0xad, 0xbb, 0xff),
        // The map's land is a shade off the ground, the node the window runs on a shade bluer; routes passed are strong, ahead faint.
        Land: new(0xe2, 0xe6, 0xee, 0xff),
        LandHere: new(0xd5, 0xe0, 0xee, 0xff),
        // The edge round a picked flight's chained rows: a deep teal, 3.5:1 or better over both lands.
        ChainEdge: new(0x0b, 0x72, 0x72, 0xff),
        RoutePassed: new(0x2f, 0x64, 0xb8, 0xff),
        RouteAhead: new(0x8c, 0x91, 0xa0, 0xff),
        // A flight whose move failed: a pale red ground, words on it, a darker red when selected and darker again under the pointer;
        // FailedText is a deep red that reads 4.5:1 on all three, and Retry is a dark red button with white words that stands off the pale red.
        FailedBg: new(0xf9, 0xda, 0xda, 0xff),
        FailedFocusBg: new(0xf4, 0xc9, 0xc9, 0xff),
        FailedFocusHoverBg: new(0xee, 0xb9, 0xb9, 0xff),
        FailedText: new(0x86, 0x12, 0x12, 0xff),
        RetryBg: new(0x7d, 0x1d, 0x1d, 0xff),
        RetryHover: new(0x66, 0x16, 0x16, 0xff),
        RetryText: new(0xff, 0xff, 0xff, 0xff),
        // The map's notes under a stop: a step up from Dim, which is as dark as the page's dim ink goes.
        MapNote: new(0x3c, 0x40, 0x50, 0xff));

    private const double MarkRatio = 3.0;
    private const double TextRatio = 4.5;

    // How far a light accent fill (Chosen) must stand off the pale ground: visible, with the strongest ink on it; not a 3:1 mark.
    private const double LightFillRatio = 1.25;

    /// <summary>Whether this palette is a dark page (its Ground is dark), for builders that need to choose a direction (lift or darken, light or dark ink).</summary>
    public bool IsDark => _isDark;

    // Worked out once at construction: builders ask on every frame. A palette is never copied with a different Ground (with-expressions here set other roles).
    private readonly bool _isDark = Contrast.Luminance(Ground) < 0.4;

    // How near (degrees of hue) an accent may sit to Held or Failed before a selected row would read as that state.
    private const double StateHueGap = 30.0;

    /// <summary>
    /// The Standard palette with the accent roles taken from <paramref name="accent"/> (a colour that reads on dark chrome); null is exactly
    /// <see cref="BuiltIn"/>. Which roles follow the desktop and which are meaning:
    /// ACCENT (follow it): RailAccent (a mark), Link and LinkSoft (text), RowFocusBg, RowFocusHoverBg (the focus fill lifted toward Bright by the largest step that still reads) and SelectionBg (tints mixed from the accent and the
    /// ground), Chosen (a fill mixed from the accent and the ground, hover mixed
    /// toward Bright). MEANING (always literal): Flying, Held, Landed (a state colour, not an accent), Failed and its tints (FailedFocusBg, FailedFocusHoverBg), Ok, Running,
    /// severities, lights, Armed, Go, Danger, Retry. Night is another record and never takes an accent.
    /// Each accent role is measured (WCAG) against what it is drawn on and falls back to the built-in blue for that role when it misses
    /// 3:1 as a mark or 4.5:1 as text; SelectionBg and RowFocusBg also fall back when the accent's hue is near Held or Failed, so a selected row
    /// never reads as a held or failed one.
    /// </summary>
    internal static Palette StandardFor(RGBAColor32? accent, bool dark = true)
    {
        // The base is the dark or the light built-in; every surface, fallback and lift below is taken from it. On the light base the focus-hover
        // "lift toward Bright" is a darkening (Bright is the dark ink) and an accent fill need only stand off the pale ground, not reach 3:1.
        var b = dark ? BuiltIn : BuiltInLight;
        if (accent is not { } a)
        {
            return b;
        }
        var fillMark = dark ? MarkRatio : LightFillRatio;
        var surfaces = new[] { b.Ground, b.PanelBg, b.MenuBg, b.HeaderBg };
        bool Reads(RGBAColor32 c, double ratio) => surfaces.All(s => Contrast.Ratio(c, s) >= ratio);
        var stateLike = Contrast.HueNear(a, b.Held, StateHueGap) || Contrast.HueNear(a, b.Failed, StateHueGap);

        var rail = Reads(a, MarkRatio) ? a : b.RailAccent;
        // Link is text on the pale tints of a light page too (a highlighted or linked row, a hovered or selected one), not only on its surfaces.
        var linkSurfaces = dark ? surfaces : [.. surfaces, b.HighlightBg, b.LinkedBg, b.RowHoverBg, b.RowFocusBg, b.RowFocusHoverBg, b.CardHover];
        var link = linkSurfaces.All(s => Contrast.Ratio(a, s) >= TextRatio) ? a : b.Link;
        var linkSoft = Contrast.Mix(link, b.Bright, 0.1);
        if (!Reads(linkSoft, TextRatio))
        {
            linkSoft = b.LinkSoft;
        }

        // A fill is the accent mixed into the ground; its words must read on it, and it must stand off the ground as a mark.
        RGBAColor32 Fill(double t, RGBAColor32 words, RGBAColor32 fallback, bool mark = true)
        {
            var c = Contrast.Mix(b.Ground, a, t);
            return Contrast.Ratio(c, words) >= TextRatio && (!mark || Contrast.Ratio(c, b.Ground) >= fillMark) ? c : fallback;
        }

        var focus = Contrast.Mix(b.RowAltBg, a, 0.22);
        // The words drawn on a selected row: the inks; on the light base also the link and the state colours (a flight's state, a card's id), which are dark inks there and fail on a deepened tint.
        bool ReadsOn(RGBAColor32 fill) => (dark ? new[] { b.Bright, b.Body } : [b.Bright, b.Body, link, b.Held, b.Flying, b.Landed, b.Failed]).All(ink => Contrast.Ratio(ink, fill) >= TextRatio);
        if (stateLike || !ReadsOn(focus))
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
                if (ReadsOn(h))
                {
                    focusHover = h;
                    break;
                }
            }
        }
        var selection = stateLike ? b.SelectionBg : Fill(0.5, b.SelectionText, b.SelectionBg, mark: false);
        var chosen = Fill(0.45, b.Strong, b.Chosen);

        return b with
        {
            RailAccent = rail,
            Link = link,
            LinkSoft = linkSoft,
            RowFocusBg = focus,
            RowFocusHoverBg = focusHover,
            SelectionBg = selection,
            Chosen = chosen,
        };
    }

    // Night's Bright, written once: the map's row notes (MapNote) are drawn in it too, so the two cannot drift apart.
    // Declared before Night, since static initializers run in the order they are written.
    private static readonly RGBAColor32 NightBright = new(0xc8, 0x00, 0x00, 0xff);

    /// <summary>
    /// The one red above Night's Bright: what a link that must read at AA on a toned fill reaches toward there, since Night's Bright reaches only
    /// about 3.4:1 on it (the pure red a card id is drawn in).
    /// </summary>
    internal static readonly RGBAColor32 NightPureRed = new(0xff, 0x00, 0x00, 0xff);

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
        Failed: new(0xf0, 0x00, 0x00, 0xff),
        MenuBg: new(0x18, 0x00, 0x00, 0xff),
        GhostBg: new(0x08, 0x00, 0x00, 0xff),
        LinkedBg: new(0x1e, 0x00, 0x00, 0xff),
        // A bar as bright as the palette goes with black on it (4.7:1): the night view has no red dark enough to read its own ink on.
        SelectionBg: new(0xf0, 0x00, 0x00, 0xff),
        SelectionText: new(0x00, 0x00, 0x00, 0xff),
        LightOff: new(0x3e, 0x00, 0x00, 0xff),
        LightText: new(0x11, 0x00, 0x00, 0xff),
        Well: new(0x10, 0x00, 0x00, 0xff),
        Scrim: new(0x0a, 0x00, 0x00, 0xf4),
        Link: new(0xc8, 0x00, 0x00, 0xff),
        CardHover: new(0x27, 0x00, 0x00, 0xff),
        HeldText: new(0x86, 0x00, 0x00, 0xff),
        // Black on the brightest red (4.7:1), the one pill that stays bright: it says a merge is under way. The other pills are dark reds (#370000 or darker) with pure red words, which read 4.5:1 up to #370000.
        ArmedBg: new(0xf0, 0x00, 0x00, 0xff),
        ArmedText: new(0x00, 0x00, 0x00, 0xff),
        Marked: new(0x1f, 0x00, 0x00, 0xff),
        Away: new(0x5d, 0x00, 0x00, 0xff),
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
        // The status pills' fills: no brighter than #370000, the last red the library's pure red ink (#ff0000) reads 4.5:1 on. The hover is a step darker.
        PassTint: new(0x37, 0x00, 0x00, 0xff),
        PassTintHover: new(0x2c, 0x00, 0x00, 0xff),
        PendTint: new(0x34, 0x00, 0x00, 0xff),
        PendTintHover: new(0x2a, 0x00, 0x00, 0xff),
        FailTint: new(0x30, 0x00, 0x00, 0xff),
        FailTintHover: new(0x26, 0x00, 0x00, 0xff),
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
