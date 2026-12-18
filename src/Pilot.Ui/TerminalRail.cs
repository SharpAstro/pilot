using DIR.Lib;

namespace Pilot.Ui;

/// <summary>How pilot-tui draws a page's glyph on its bar: the emoji where the terminal draws them two cells wide, else initials.</summary>
internal enum GlyphMode
{
    /// <summary>Emoji where the terminal is known to draw them two wide (see <see cref="TerminalRail.Detect"/>), else initials.</summary>
    Auto,
    Emoji,
    Initials,
}

/// <summary>
/// pilot-tui's page bar: one row of entries built from <see cref="PilotChrome{TSurface}.Pages"/>, so a page added there shows
/// in the terminal with no second list. Each entry is a glyph (the emoji, or initials where the terminal cannot be trusted to
/// draw an emoji two cells wide) and the key that reaches the page, a button whose hit shows the page. Every entry is
/// <see cref="EntryCells"/> cells wide in either mode, so the bar never shifts as a count or a glyph changes.
/// </summary>
internal static class TerminalRail
{
    /// <summary>The cells one entry takes: a space, the glyph's area, its key and a space.</summary>
    public const int EntryCells = 8;

    /// <summary>The cells one entry takes in a narrow terminal: the glyph's area is one cell less, so 13 entries fit 80 columns.</summary>
    public const int NarrowEntryCells = 6;

    /// <summary>The columns the 13 full entries need; a terminal with fewer gets narrow entries.</summary>
    public const int FullColumns = 104;

    /// <summary>An entry's width in the layout's units, where one terminal cell is 8 wide: declared once, so the tree holds no sum.</summary>
    private const float EntryWidth = EntryCells * 8f;

    /// <summary>
    /// The cells an entry takes in a narrow terminal: only Ideas carries a count after its glyph, so it keeps <see cref="NarrowEntryCells"/>
    /// and every other entry is one cell less (13 pages fit 72 columns, as 12 did at 6 each).
    /// </summary>
    public static int NarrowCellsOf(PilotPage page) => page == PilotPage.Ideas ? NarrowEntryCells : NarrowEntryCells - 1;

    /// <summary>A narrow entry's width in the layout's units: Ideas keeps <see cref="NarrowEntryCells"/>, every other entry is a cell less. Declared, so the tree holds no sum.</summary>
    private const float NarrowIdeasWidth = NarrowEntryCells * 8f;

    private const float NarrowEntryWidth = (NarrowEntryCells - 1) * 8f;

    private static float WidthOf(PilotPage page, bool narrow) => !narrow ? EntryWidth : page == PilotPage.Ideas ? NarrowIdeasWidth : NarrowEntryWidth;

    private static int NarrowGlyphCellsOf(PilotPage page) => NarrowCellsOf(page) - 3;

    /// <summary>Whether a terminal this many columns wide gets narrow entries.</summary>
    public static bool IsNarrow(int columns) => columns < FullColumns;

    /// <summary>The cells the glyph has: a light bulb and "99+" is the longest.</summary>
    private const int GlyphCells = 5;

    /// <summary>The key of Spend: Ctrl+Shift+S is not told apart from Ctrl+S in most terminals, so it has a plain key.</summary>
    public const char SpendKey = '$';

    /// <summary>The key of Designs: every digit is taken and Ctrl+Shift+D is not told apart from Ctrl+D in most terminals, so it has a plain letter, which a field that has the keyboard types instead.</summary>
    public const char DesignsKey = 'd';

    /// <summary>The key of Notifications: Ctrl+N is the For you bar's own toggle and Ctrl+Shift+N is not told apart from it in most terminals, so it has a plain letter.</summary>
    public const char NotificationsKey = 'n';

    /// <summary>The environment variable with the same meaning as the <c>--glyphs</c> option.</summary>
    public const string GlyphsVariable = "PILOT_TUI_GLYPHS";

    /// <summary>An entry's action id, as a click on it reaches the host and as a test finds it.</summary>
    public static string Action(PilotPage page) => $"tui-rail:{page}";

    /// <summary>What a page is on the bar: its page, name and the key that reaches it, in the GUI rail's order.</summary>
    public static IReadOnlyList<(PilotPage Page, string Label, char Key)> Keys { get; } =
        [.. PilotChrome<RgbaImage>.Pages.Select(p => (p.Page, p.Label, KeyOf(p.Shortcut)))];

    private static char KeyOf(KeyChord chord) =>
        chord.Key is >= InputKey.D0 and <= InputKey.D9 ? (char)('0' + (chord.Key - InputKey.D0)) : chord.Key == InputKey.D ? DesignsKey : chord.Key == InputKey.N ? NotificationsKey : SpendKey;

    /// <summary>The key a page has on the bar.</summary>
    public static char KeyFor(PilotPage page) => Keys.First(k => k.Page == page).Key;

    /// <summary>The plain key of a page's bar key, as a declared chord: the digit, or Shift+4 for '$' (a terminal that reports only the character is mapped to it by the input).</summary>
    public static KeyChord PlainChord(char key) =>
        key == SpendKey ? new KeyChord(InputKey.D4, InputModifier.Shift) : key == DesignsKey ? new KeyChord(InputKey.D, InputModifier.None) : key == NotificationsKey ? new KeyChord(InputKey.N, InputModifier.None) : new KeyChord(InputKey.D0 + (key - '0'), InputModifier.None);

    /// <summary>The chord the GUI's rail gives a page (Ctrl+digit), declared on the page's bar entry.</summary>
    public static KeyChord ChordFor(PilotPage page) => PilotChrome<RgbaImage>.Pages.First(p => p.Page == page).Shortcut;

    /// <summary>
    /// The mode a terminal gets from its environment: emoji where it is known to draw them two cells wide (Windows Terminal,
    /// VS Code's, WezTerm, iTerm2, kitty), else initials.
    /// </summary>
    public static GlyphMode Detect(Func<string, string?> env) =>
        env("WT_SESSION") is { Length: > 0 } || env("KITTY_WINDOW_ID") is { Length: > 0 }
        || env("TERM_PROGRAM") is "vscode" or "WezTerm" or "iTerm.app"
            ? GlyphMode.Emoji
            : GlyphMode.Initials;

    /// <summary>The mode an option's or the variable's text names (auto, emoji, initials); null when it names none.</summary>
    public static GlyphMode? Parse(string? text) => text?.Trim().ToLowerInvariant() switch
    {
        "auto" => GlyphMode.Auto,
        "emoji" => GlyphMode.Emoji,
        "initials" => GlyphMode.Initials,
        _ => null,
    };

    /// <summary>Resolves Auto against the environment.</summary>
    public static GlyphMode Resolve(GlyphMode mode, Func<string, string?> env) => mode == GlyphMode.Auto ? Detect(env) : mode;

    /// <summary>
    /// The glyph an entry shows. Emoji mode is the page's emoji (the Background tasks one following its jobs, Ideas with its
    /// count); a one-char symbol (the plane, the cog) gets U+FE0F, which asks for the two-wide emoji form. Initials mode is the
    /// terminal's own letters (see <see cref="Initial"/>), with Fl and Se for Flights and Settings.
    /// </summary>
    public static string Glyph(PilotPage page, GlyphMode mode, JobsScreen? jobs, IdeasScreen? ideas, DateTimeOffset now, BellState? bell = null)
    {
        var icon = PilotChrome<RgbaImage>.Pages.First(p => p.Page == page).Icon;
        var glyph = page switch
        {
            PilotPage.Jobs => PilotChrome<RgbaImage>.JobsGlyph(jobs, now).Glyph,
            PilotPage.Ideas => PilotChrome<RgbaImage>.IdeasGlyph(ideas).Glyph,
            PilotPage.Notifications => PilotChrome<RgbaImage>.NotificationsGlyph(bell).Glyph,
            _ => icon,
        };
        if (mode == GlyphMode.Emoji)
        {
            return glyph.Length == 1 ? glyph + "️" : glyph;
        }
        return page switch
        {
            PilotPage.Flights => "Fl",
            PilotPage.Settings => "Se",
            PilotPage.Ideas => (ideas?.Noted ?? 0) is > 0 and var n ? $"I{(n > 99 ? "99+" : n)}" : "I",
            PilotPage.Notifications => BellInitials(bell),
            _ => Initial(page, glyph),
        };
    }

    /// <summary>The terminal's initials mode letter for a page: its initial (the Background tasks one adds ! for a failed job, ~ for a running one, … for a waiting one).</summary>
    internal static string Initial(PilotPage page, string glyph) => page != PilotPage.Jobs ? Initials.GetValueOrDefault(page, glyph)
        : glyph == PilotChrome<RgbaImage>.JobFailedGlyph ? "B!" : glyph == CountIcon.Running.Emoji ? "B~" : glyph == CountIcon.Queued.Emoji ? "B…" : "B";

    /// <summary>The Notifications entry's initials: N, then the count (99+ past two digits), with ! while a card rings.</summary>
    internal static string BellInitials(BellState? bell) =>
        $"N{(bell is { Ringing: true } ? "!" : "")}{(bell is { Count: > 0 } b ? (b.Count > 99 ? "99+" : b.Count) : "")}";

    private static readonly Dictionary<PilotPage, string> Initials = new()
    {
        [PilotPage.Home] = "H", [PilotPage.Chat] = "C", [PilotPage.Sessions] = "S", [PilotPage.Repos] = "R",
        [PilotPage.Jobs] = "B", [PilotPage.Fleet] = "F", [PilotPage.PullRequests] = "P", [PilotPage.Ideas] = "I", [PilotPage.Spend] = "$", [PilotPage.Designs] = "D", [PilotPage.Notifications] = "N",
    };

    /// <summary>An entry's text, <see cref="EntryCells"/> chars (one cell each, as a cell holds one UTF-16 char).</summary>
    public static string EntryText(PilotPage page, GlyphMode mode, JobsScreen? jobs, IdeasScreen? ideas, DateTimeOffset now, bool narrow = false, BellState? bell = null)
    {
        var glyph = Glyph(page, mode, jobs, ideas, now, bell);
        var cells = narrow ? NarrowGlyphCellsOf(page) : GlyphCells;
        if (glyph.Length > cells)
        {
            glyph = glyph[..cells];
        }
        // A counted Ideas entry puts a middle dot between its count and the key, so the count never reads as one number with the
        // key. The dot takes the leading space's cell, so the entry keeps its width.
        if (page is PilotPage.Ideas or PilotPage.Notifications && glyph.Any(char.IsAsciiDigit))
        {
            return $"{glyph.PadRight(cells)}·{KeyFor(page)} ";
        }
        return $" {glyph.PadRight(cells)}{KeyFor(page)} ";
    }

    /// <summary>
    /// What the bar remembers between frames to work round Console.Lib's CellBuffer, which diffs one UTF-16 char per cell: an
    /// emoji that changes to another sharing its high surrogate (the clipboard to the red dot) would flush only the low half, which
    /// the terminal draws as a replacement character. An entry whose glyph changes is drawn with its glyph blank for one frame,
    /// so the next frame writes the new glyph whole. <see cref="Settling"/> says a frame did so and the caller draws again at once.
    /// </summary>
    public sealed class Memory
    {
        private readonly Dictionary<PilotPage, string> _shown = [];
        private readonly HashSet<PilotPage> _blank = [];

        /// <summary>Whether the last <see cref="Tree"/> blanked an entry, so another frame is due.</summary>
        public bool Settling { get; internal set; }

        internal string Entry(PilotPage page, string text)
        {
            // The blank frame is over whatever follows it: forget it first, so an unchanged entry does not leave it standing.
            var wasBlank = _blank.Remove(page);
            if (!_shown.TryGetValue(page, out var before) || before == text || wasBlank)
            {
                _shown[page] = text;
                return text;
            }
            _shown[page] = text;
            _blank.Add(page);
            Settling = true;
            return $" {new string(' ', text.Length - 3)}{KeyFor(page)} ";
        }
    }

    private static string Remember(Memory? memory, PilotPage page, string text) => memory?.Entry(page, text) ?? text;

    /// <summary>The bar's tree: one row of entries, the active page marked with a background, each a button that shows its page and declares the page's Ctrl+digit chord. <paramref name="chords"/> are zero-size nodes that ride in the row (the input's other declared keys).</summary>
    public static Layout.Node Tree(PilotPage active, GlyphMode mode, JobsScreen? jobs, IdeasScreen? ideas, DateTimeOffset now, Action<PilotPage> show, Memory? memory = null, int columns = FullColumns, IEnumerable<Layout.Node>? chords = null, BellState? bell = null)
    {
        if (memory is not null)
        {
            memory.Settling = false;
        }
        var palette = Palette.Current;
        var narrow = IsNarrow(columns);
        var entries = Keys.Select(k =>
        {
            var on = k.Page == active;
            return Layout.Builder.Text(Remember(memory, k.Page, EntryText(k.Page, mode, jobs, ideas, now, narrow, bell)), 12f, on ? palette.Bright : palette.Dim, TextAlign.Near, TextAlign.Center)
                .WFixed(WidthOf(k.Page, narrow))
                .HFixed(16f)
                .Bg(on ? palette.RowFocusBg : palette.RowAltBg)
                .BgHover(palette.RowHoverBg)
                .WithTooltip(k.Page == PilotPage.Notifications && PilotChrome<RgbaImage>.NotificationsGlyph(bell).Said is { } said ? $"{k.Label}: {said} ({k.Key})" : $"{k.Label} ({k.Key})")
                .Follows(new HitResult.ButtonHit(Action(k.Page)), _ => show(k.Page))
                .WithShortcut(ChordFor(k.Page));
        }).ToArray();
        // One row across: Stretch() would set the height to Star as well and overwrite the HFixed, and in the frame's VStack the bar
        // and the page then shared the height equally, the page and its ? card getting only the lower half (pilot #1027).
        return Layout.Builder.HStack([.. entries, .. chords ?? []]).RowH(16f).Bg(palette.Ground);
    }
}
