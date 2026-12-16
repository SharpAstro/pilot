using DIR.Lib;

namespace Pilot.Ui;

/// <summary>
/// What a page says of itself in the top bar (#231): its name, its counts, its own buttons and the lines under the bar. A page
/// builds no header of its own; it hands one of these to <see cref="TopBar.Build"/>, which lays it out beside what every page
/// shares (the node and In play pills, Autopilot, the update light and ?).
/// </summary>
/// <param name="Title">The page's name, the bar's title: <c>Flights</c>, <c>Background tasks</c>. The program's name is in the window's title only.</param>
internal sealed record PageHeader(string Title)
{
    /// <summary>The page's counts line (<c>12 flights · 8 flying</c>); null or empty says none.</summary>
    public string? Counts { get; init; }

    /// <summary>The counts one by one, each an icon and its number in the bar with <see cref="Counts"/> whole as the tooltip; null shows the line in words.</summary>
    public IReadOnlyList<CountMark>? CountMarks { get; init; }

    /// <summary><see cref="Hidden"/> as an icon and its number, on a page that shows <see cref="CountMarks"/>.</summary>
    public CountMark? HiddenMark { get; init; }

    /// <summary>Whether the counts may be longer than the bar has room for: they then stand on a line of their own under the bar, ending in an ellipsis where the page is narrower and carrying the whole line on hover, rather than push the buttons out of the window.</summary>
    public bool CountsFit { get; init; }

    /// <summary>The counts line is a title (a design's id and name) that may be long: always the words form, from the left, ending in an ellipsis with the whole on hover. The counts of the other pages stay right-aligned (#1160).</summary>
    public bool CountsCut { get; init; }

    /// <summary>What In play leaves out (<c>29 landed hidden</c>), after the counts, as a click that shows everything; null says nothing is hidden.</summary>
    public string? Hidden { get; init; }

    /// <summary>The action id of the <see cref="Hidden"/> clause.</summary>
    public string HiddenAction { get; init; } = "";

    /// <summary>What the page says of the bar's Planned segment (#1894): its count, or on a page with nothing that can be planned the reason it shows In play's content (the segment is then dimmed).</summary>
    public PlannedSegment Planned { get; init; }

    /// <summary>The page's own buttons, in the middle of the bar after its counts: Sync, Archive ended, the view switch, New flight.</summary>
    public IReadOnlyList<Layout.Node> Buttons { get; init; } = [];

    /// <summary>The source line under the bar: <c>live from the node on … · as of …</c>, or what the page says in its place.</summary>
    public string? Source { get; init; }

    /// <summary>The source line's colour where it says something the person should see (a feed gone stale); null is the palette's dim.</summary>
    public RGBAColor32? SourceColor { get; init; }

    /// <summary>More lines under the source line: a node in maintenance, the LAN's state, the sync's outcome.</summary>
    public IReadOnlyList<Layout.Node> Lines { get; init; } = [];

    /// <summary>
    /// <c>live from the node on … · as of …</c>, the source line of the pages that list a node's things. Its time is local, as every other time
    /// in the window is (<see cref="PageTime"/>), so a page never reads in two zones (#1167 R1.6).
    /// </summary>
    public static string SourceLine(string source, DateTimeOffset asOf, string? more = null) =>
        $"{source} · as of {PageTime.Text(asOf, "yyyy-MM-dd HH:mm:ss")}{(more is null ? "" : $" · {more}")}";
}

/// <summary>What a page's bar shares with every other page: the window's own pieces, as the chrome holds them.</summary>
/// <param name="Nodes">The window's node selection, whose pills the bar shows while there is more than one node.</param>
/// <param name="Play">The In play / Planned / Everything choice, on the pages that use it; null shows no pills.</param>
/// <param name="Autopilot">The Autopilot switch.</param>
/// <param name="About">The ? card, and the update light before it.</param>
/// <param name="Night">The Night switch, whose state paints the bar on every page.</param>
/// <param name="NodePills">Pills that stand in place of <paramref name="Nodes"/>' multi-select ones: the Chat page's single choice of watchtower.</param>
internal sealed record TopBarParts(NodeFilter? Nodes, PlayFilter? Play, AutopilotSwitch? Autopilot, AboutCard? About, NightSwitch? Night = null, IReadOnlyList<Layout.Node>? NodePills = null);

/// <summary>
/// The one top bar every page shows, Home included (#231): the page's name, then the node pills and the In
/// play pills where the page uses them; the page's counts and buttons in the middle; Autopilot, the update light and ? at the
/// right on every page. Under it, the source line and the page's extra lines. Every page's bar is this one tree, so the heights,
/// the baseline and the order cannot drift.
/// </summary>
internal static class TopBar
{
    /// <summary>The name of this window's node, for a page that shows only that node's rows.</summary>
    public static string ThisNodeName(NodeFilter? nodes) => nodes?.Choices.FirstOrDefault(c => c.Here)?.Name ?? Environment.MachineName;

    /// <summary>The title of a page whose rows are this window's node's only, e.g. "DE1's ideas (this machine)".</summary>
    public static string ThisNodeTitle(NodeFilter? nodes, string page) => $"{ThisNodeName(nodes)}'s {page} (this machine)";

    /// <summary>The room above and below a line of the bar: its row is a line of text and this either side.</summary>
    public const float RowRoom = 8f;

    /// <summary>The row of the bar itself, design units: a line and its room either side, 32.</summary>
    public const float RowHeight = FlowRow.Line + 2 * RowRoom;

    /// <summary>The source line's row.</summary>
    public const float SourceHeight = 20f;

    /// <summary>The line a long counts line stands on (<see cref="PageHeader.CountsFit"/>).</summary>
    public const float CountsHeight = 20f;

    /// <summary>The padding above and below the bar's rows.</summary>
    public const float PadY = 6f;

    /// <summary>The padding either side of the bar.</summary>
    public const float PadX = 16f;

    /// <summary>The bottom of the bar's row of buttons: what the ? card hangs under.</summary>
    public const float ButtonsBottom = PadY + RowHeight;

    /// <summary>The bar with its source line and no extra lines: what the transcript's overlay starts under.</summary>
    public const float Height = RowHeight + SourceHeight + 2 * PadY;

    /// <summary>The title's text size.</summary>
    private const float TitleSize = 20f;

    /// <summary>The text size of the bar's controls: the pills, the view switch, the switches' words.</summary>
    private const float ControlTextSize = 12f;

    /// <summary>The UI face's ascent, a part of its size (DejaVu Sans): how far a line's baseline is below its box's top.</summary>
    private const float Ascent = 0.928f;

    /// <summary>How far the baseline of a word the renderer centres is below its box's middle, a part of its size, as drawn (TopBarBaselineTests reads it from the pixels).</summary>
    private const float CentredDrop = 0.29f;

    /// <summary>The bar's one baseline, from the row's top: the one a control's centred word stands on.</summary>
    private const float Baseline = RowHeight / 2f + CentredDrop * ControlTextSize;

    /// <summary>The room above the title and above the counts that puts their first line on <see cref="Baseline"/>.</summary>
    private const float TitleDrop = Baseline - Ascent * TitleSize, CountsDrop = Baseline - Ascent * PlayFilter.TextSize;

    // The cell of a text. A flow stands its items at the top of their row, so a word of 15 ended 5 above one of 20. Each text of the bar is padded down by what puts its
    // first line's baseline on the bar's; the same below keeps it inside the row. A terminal rounds both away: one row, as before.
    // A leaf's own padding widens its box and leaves its text where it was, so a leaf gets a box round it.
    private static Layout.Node Words(Layout.Node text, float drop) =>
        FlowRow.Cell((text is Layout.Node.Leaf ? Layout.Builder.VStack(text).WAuto().HAuto() : text).Pad(0f, drop), RowRoom);

    // The cell of a button, a pill bar or a switch, in the middle of the row.
    private static Layout.Node Control(Layout.Node control) => FlowRow.Middle(control, RowRoom);

    /// <summary>A title longer than this (the pages that name their node: "SE1's settings (this machine)") always wraps at its spaces, one leaf a word, even where the whole title would fit on one line; the short ones are one leaf.</summary>
    internal const int WrappedTitleChars = 20;

    // The page's name: one leaf where it is short, words that wrap within the bar where it is long (a title 436 px wide cut at the edge of a 422 px page).
    private static Layout.Node Title(string title, RGBAColor32 color) => title.Length > WrappedTitleChars
        ? WrappedProse.Of(title, TitleSize, color, selectable: true).WAuto()
        : Layout.Builder.Text(title, TitleSize, color, TextAlign.Near, TextAlign.Near).WAuto();

    /// <summary>The bar as one tree, <paramref name="page"/> laid out among <paramref name="parts"/>.</summary>
    public static Layout.Node Build(PageHeader page, TopBarParts parts)
    {
        var night = parts.Night?.Palette;
        var palette = night ?? Palette.Standard;
        var items = new List<Layout.Node>();
        items.Add(Words(Title(page.Title, palette.Bright), TitleDrop));
        items.AddRange((parts.NodePills ?? parts.Nodes?.Pills(night) ?? []).Select(Control));
        items.AddRange((parts.Play?.Pills(night, page.Planned) ?? []).Select(Control));
        if (page.CountMarks is { Count: > 0 } marks)
        {
            items.AddRange(PlayFilter.Marks(parts.Play, marks, page.HiddenMark, page.HiddenAction, palette.Body, palette.RowHoverBg, night).Select(n => Words(n, CountsDrop)));
        }
        else if (!page.CountsFit && !string.IsNullOrEmpty(page.Counts))
        {
            items.AddRange(PlayFilter.Summary(parts.Play, page.Counts, page.Hidden, page.HiddenAction, palette.Body, palette.RowHoverBg, night).Select(n => Words(n, CountsDrop)));
        }
        items.AddRange(page.Buttons.Select(Control));
        // Night is on every page, so it stands in the shared corner with Autopilot. It flowed with the page's own buttons only while the
        // corner was a fixed reserve that had to suit the narrowest page; the measured corner keeps it on the first line on every page.
        var shared = new List<Layout.Node>();
        if (parts.Night is { } nightSwitch)
        {
            shared.Add(nightSwitch.Button());
        }
        if (parts.Autopilot is { } autopilot)
        {
            shared.Add(autopilot.Button(night));
        }
        if (parts.About is { } about)
        {
            shared.Add(about.Button(night));
        }

        // The bar flows: what does not fit beside the rest starts a line under it, each item in a cell of the bar's row height so
        // buttons and words of any size share one middle (PIL380). What every page shares stands at the bar's right corner, the same
        // place on every page: the flow's first-line trailing node, measured, so the first line's items take exactly the room left
        // beside it on any surface and the lines after it run the whole width beneath it.
        // The corner's switches stand 8 apart, as the update light and ? do: one cluster, and one cell apart in the terminal.
        // It wraps too: in a window narrower than the whole cluster its switches break onto lines of their own, measured
        // against the bar's width, and the page's buttons start beneath them, so nothing reaches past the page.
        var corner = Layout.Builder.WrapH([.. shared.Select(Control)]).WithGap(8f).WAuto().HAuto();
        var flow = FlowRow.OfCells(12f, shared.Count > 0 ? corner : null, items);
        var rows = new List<Layout.Node> { flow };
        if (page.CountsFit && !string.IsNullOrEmpty(page.Counts))
        {
            // Counts that may be long stand on a line of their own under the bar: cut with an ellipsis and carried whole on hover where
            // the page is narrow, so they never push a button out of the window or past the page's edge.
            rows.Add(WrappedProse.OneLine(page.Counts, 15f, palette.Body, TextAlign.Far, TextAlign.Far, cut: page.CountsCut).WithTooltip(page.Counts).RowH(CountsHeight));
        }
        if (page.Source is { } source)
        {
            rows.Add(WrappedProse.OneLine(source, 12f, page.SourceColor ?? palette.Dim).WithTooltip(source).RowH(SourceHeight));
        }
        rows.AddRange(page.Lines);
        return Layout.Builder.VStack([.. rows]).Pad(PadX, PadY).Bg(palette.HeaderBg).WStar().HAuto();
    }
}
