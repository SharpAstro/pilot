using DIR.Lib;
using Pilot.Contracts;

namespace Pilot.Ui;

// The Flights page's table: its header, columns, sort keys and the cells of a flight's row.
internal sealed partial class FlightsView<TSurface>
{
    // Each flight row's node, kept across frames while what its build reads stands (DIR.Lib KeptRows, as SessionsView): a repeat frame builds and measures
    // only the rows whose key changed.
    private readonly KeptRows<string, RowKey> _kept = new();
    private readonly ColumnsShape _shape = new();

    /// <summary>How many flight rows were built since the view was made: the observable for "an unchanged row builds nothing".</summary>
    internal int RowBuilds => _kept.Builds;

    // A line holds lists (legs, sessions) that compare by reference, and a fresh read of the same flight makes new ones. What a row reads of them is the
    // brief its tooltip says (the leg and session words are strings of the line itself), so the key holds the line without them and that brief, made
    // once per line object: the line of an unchanged build is the same object and costs a lookup.
    private Dictionary<string, (FlightLine Line, FlightLine Stripped, string Brief, LegTip? Legs, LegTip? Next)> _contentOf = [], _contentNow = [];

    private (FlightLine Stripped, string Brief, LegTip? Legs, LegTip? Next) Content(FlightLine line)
    {
        var id = line.Code + "|" + (line.Node?.Name ?? "");
        if (!_contentOf.TryGetValue(id, out var known) || !ReferenceEquals(known.Line, line))
        {
            known = (line, line with { LegRows = [], Working = [], AllSessions = [] }, ChipBrief.Text(ChipBrief.Flight(line)), line.LegsTip, line.NextLegTip);
        }
        _contentNow[id] = known;
        return (known.Stripped, known.Brief, known.Legs, known.Next);
    }

    private sealed record RowKey(FlightLine Line, string Brief, LegTip? Legs, LegTip? Next, int Index, bool Selected, bool Marked, string Columns, Same Palette, Same Theme, object? PullRequest, bool CanAsk, string? AskPending, string When, bool Grip, bool Ghost, int GapEdge);

    private Layout.Node Header(FlightsScreen screen)
    {
        var buttons = new List<Layout.Node>();
        if (CanvasAvailable && screen.Lines.Count > 0)
        {
            buttons.Add(ViewSwitch());
        }
        if (CanCommand && !Wizard.IsOpen && Wizard.LoadRepos is not null)
        {
            buttons.Add(Layout.Builder.IconAction(Layout.IconKind.Plus, () => Wizard.Open(), UiThemes.Current, "New flight", hit: new HitResult.ButtonHit("flights:new"), iconSize: 12f).WithCursor(CursorKind.Pointer));
        }
        buttons.AddRange(ArchiveHeader(screen));
        // Discovering, discovery down, or an ask still waiting: nothing the dashboard waits for is invisible. The nodes heard
        // are not listed here: the node pills above and the Fleet page (with its Connect) show them, and a chip per node here
        // said it twice (SE1, 2026-10-24).
        var lines = new List<Layout.Node>();
        if (Maintenance && Reboot is null)
        {
            lines.Add(Layout.Builder.Text(MaintenanceNotice.Line, 12f, Held).RowH(20f));
        }
        if (Lan is { Quiet: false } lan)
        {
            lines.Add(Layout.Builder.Text(lan.Line(screen.AsOf), 12f, Held).RowH(LanRowHeight));
        }
        return TopBar.Build(new PageHeader("Flights")
        {
            Counts = screen.Counts,
            CountMarks = screen.CountMarks,
            Hidden = screen.Hidden,
            HiddenMark = screen.HiddenMark,
            HiddenAction = "flights:play-all",
            Planned = new PlannedSegment(screen.PlannedCount),
            Buttons = buttons,
            Source = PageHeader.SourceLine(screen.Source, screen.AsOf, screen.Outside),
            Lines = lines,
        }, new TopBarParts(Nodes, Play, Autopilot, About, Night));
    }

    // The flights' body, and under it the rounds the node runs outside any flight; with no flight, the rounds alone are the page.
    private Layout.Node Main(FlightsScreen screen)
    {
        if (RoundsBand(screen) is not { } rounds)
        {
            return FlightsBody(screen);
        }
        return screen.Lines.Count == 0
            ? Layout.Builder.VStack(rounds).WithScroll(_scroll).Stretch()
            : Layout.Builder.VStack(FlightsBody(screen).HStar(1f, BodyMinHeight), rounds).Stretch();
    }

    // What an empty list says is true of the window's choice (#1894): under In play with flights planned, that nothing is in play and how many wait, with a link to
    // Planned; under Planned with flights in play, the reverse. Otherwise as before.
    private Layout.Node EmptyFlights(FlightsScreen screen)
    {
        var planned = screen.PlannedCount;
        if (screen.Read && Play is { } play && play.Choice == PlayChoice.InPlay && planned > 0)
        {
            return EmptyState.Choice($"Nothing is in play; {planned} {(planned == 1 ? "flight is" : "flights are")} planned", "Show Planned", "flights:show-planned", play.ShowPlanned, P);
        }
        if (screen.Read && Play is { } planning && planning.Choice == PlayChoice.Planned)
        {
            return screen.InPlayTotal is > 0 and var inPlay
                ? EmptyState.Choice($"Nothing is planned; {inPlay} {(inPlay == 1 ? "flight is" : "flights are")} in play", "Show In play", "flights:show-in-play", planning.ShowInPlay, P)
                : Layout.Builder.Text("Nothing is planned: every flight is in play or done. Everything, above, shows all", 16f, Dim, TextAlign.Center).Stretch();
        }
        return Layout.Builder.Text(EmptyState.Line(screen.Read, screen.Source, screen.Hidden is null ? "No flights yet: New flight, above, makes one" : "No flight in play: Everything, above, shows the landed"), 16f, Dim, TextAlign.Center).Stretch();
    }

    private Layout.Node FlightsBody(FlightsScreen screen)
    {
        if (screen.Lines.Count == 0)
        {
            return EmptyFlights(screen);
        }
        if (CanvasShown && MapFits(screen))
        {
            return CanvasBody(screen);
        }
        if (GridShown || CanvasShown)
        {
            return GridBody(screen);
        }

        var marked = screen.Lines.Any(l => l.Node is not null);
        var grips = GripsShown;
        var columns = Table.Fit(Columns(marked, screen.Lines.Any(l => l.Stale is not null || l.StaleSummary is not null), grips));
        var banded = Banded;
        var rows = new List<Layout.Node>(screen.Lines.Count + 5);
        var shape = _shape.Of(columns, Table.Saved);
        var palette = new Same(Palette.Current);
        var theme = new Same(UiThemes.Current);
        var canOpenPr = OnPullRequest is not null;
        for (var i = 0; i < screen.Lines.Count; i++)
        {
            var line = screen.Lines[i];
            // Under Planned a header opens each level's band (a header is no flight row: it has no list item, so the cursor steps over it).
            if (banded && (i == 0 || screen.Lines[i - 1].Band != line.Band))
            {
                rows.Add(BandHeader(line.Band, screen.Lines.Count(l => l.Band == line.Band), i));
            }
            // Everything Row reads: the line, its place (parity, selection), the columns, the palette and theme, the PR the chip shows, and the Ask button's
            // state. The handlers read state when they run.
            var asks = CanAsk(line);
            var (stripped, brief, legsTip, nextTip) = Content(line);
            var key = new RowKey(stripped, brief, legsTip, nextTip, i, i == Selected, marked, shape, palette, theme, canOpenPr ? PullRequestLinks.RowOf(PullRequests, line.Row) : null,
                asks, asks ? Presses.PendingOf(AskKey(line.Code)) : null, line.WhenTip, DragOffered(line), _dragKey == DragKeyOf(line), GapEdge(i, screen.Lines.Count));
            var at = i;
            rows.Add(_kept.Row(line.Code + "|" + (line.Node?.Name ?? ""), key, _ => Row(line, at, marked, columns)));
        }
        _kept.EndFrame();

        var head = Table.Header(columns, Scale, NightOrNull);
        return Layout.Builder.VStack(
                [head, .. (grips ? new[] { DropWordsRow() } : []),
                Layout.Builder.VStack([.. rows]).WithScroll(_scroll).Stretch().ListOf(ListCursor, ListId)])
            .Pad(Gutter, 8f)
            .Stretch();
    }

    /// <summary>Whether the list is drawn in bands (#260): the table under Planned with no column sort, which is the order admission takes.</summary>
    internal bool Banded => !GridShown && !CanvasShown && Play is { Choice: PlayChoice.Planned } && Table.Sort is null;

    /// <summary>The height of a band's header: one line, the same for every band.</summary>
    internal const float BandHeaderHeight = 28f;

    /// <summary>The ink of a band's header words: whichever of Bright, Ground, black and white reads best on the header ground (Bright alone is under 4.5:1 on it in one palette).</summary>
    internal static RGBAColor32 BandInk(Palette p) =>
        new[] { p.Bright, p.Ground, new RGBAColor32(0, 0, 0, 0xff), new RGBAColor32(0xff, 0xff, 0xff, 0xff) }.MaxBy(c => Contrast.Ratio(c, p.HeaderBg));

    /// <summary>The header of one level's band: its name and how many flights it holds, on the header ground in <see cref="BandInk"/>.</summary>
    private Layout.Node BandHeader(IssuePriority? level, int count, int firstRow) =>
        Layout.Builder.HStack(Layout.Builder.Spacer().WFixed(ListTable.StripeWidth).HStar(),
                Layout.Builder.Text($"{PlayRule.BandName(level)} · {count}", 13f, BandInk(P)).WStar())
            .WithGap(8f).RowH(BandHeaderHeight).Bg(P.HeaderBg)
            // Painted so a drag can tell where the header is; it takes no press.
            .Pressable(new HitResult.ButtonHit(BandHit + firstRow), _ => null);

    /// <summary>
    /// The list's columns, header and rows both over them: Node only while the page merges several nodes. A stale row's mark sits
    /// under its code, so the Flight column is wide enough for it while one shows. Repo is dropped on a narrow window, as
    /// Branch and Sessions are: as a fixed column it ran into What at 760 wide and overprinted it. When drops first (a spare
    /// column): it shows only on a window that holds every other column whole beside it, so at 1280 the list keeps Repo,
    /// Branch and Sessions as it did before When was added.
    /// </summary>
    private static IReadOnlyList<ListColumn> Columns(bool marked, bool stale, bool grip)
    {
        var columns = new List<ListColumn>
        {
            Sorted(ListColumn.Fixed("Flight", (stale ? StaleCodeWidth : CodeWidth) + (grip ? GripWidth : 0f), CodeMin + (grip ? GripWidth : 0f))),
            Sorted(new ListColumn("What", Layout.Sizing.Star(1f, 0f), WhatDropBelow)),
            Sorted(ListColumn.Optional("Repo", WhereWidth)),
            Sorted(ListColumn.Fixed("State", StateWidth, StateMin)),
            Sorted(ListColumn.Fixed("Legs", LegsWidth), descendingFirst: true),
            Sorted(ListColumn.Optional("Branch", BranchWidth)),
            Sorted(ListColumn.Spare("When", WhenWidth), descendingFirst: true),
            Sorted(ListColumn.Optional("Sessions", SessionsWidth), descendingFirst: true),
        };
        if (marked)
        {
            columns.Insert(0, Sorted(ListColumn.Fixed("Node", NodeWidth, NodeMin)));
        }
        return columns;
    }

    // A column that sorts by a click on its title, as its squeezed form does.
    private static ListColumn Sorted(ListColumn column, bool descendingFirst = false) =>
        column with
        {
            Sortable = true,
            DescendingFirst = descendingFirst,
            Squeezed = column.Squeezed is { } squeezed ? Sorted(squeezed, descendingFirst) : null,
        };

    // What each column sorts by: the flight by its code, the legs by how many are done, the state in the page's own order.
    private static readonly IReadOnlyDictionary<string, Func<FlightLine, object?>> SortKeys = new Dictionary<string, Func<FlightLine, object?>>(StringComparer.Ordinal)
    {
        ["Node"] = l => l.Node?.Name ?? "",
        ["Flight"] = l => l.Code,
        ["What"] = l => l.Title,
        ["Repo"] = l => l.Row.Repo,
        ["State"] = l => (l.StateRank, l.State),
        ["Legs"] = l => (l.LegRows.Count(r => r.State == LegState.Done), l.LegRows.Count),
        ["Branch"] = l => l.Branch ?? "",
        ["When"] = l => l.Row.CreatedAt,
        ["Sessions"] = l => l.Sessions.Length > 0 && char.IsDigit(l.Sessions[0]) ? int.Parse(l.Sessions.Split(' ')[0], System.Globalization.CultureInfo.InvariantCulture) : 0,
    };

    private Layout.Node Label(string text) => Layout.Builder.Text(text, 12f, Faint).Selectable();

    // Past these a text may well be cut by its column's ellipsis, so it carries its whole text as hover text: what a flight or leg
    // is held for runs past a column ("waiting for PNG243, SharpAstro.Png.Extensions.Experimental 3.23 on nuget.org").
    private const int TitleFits = 40;
    private const int StateDetailFits = 24;
    private const int LegsFits = 28;
    private const int DetailLegFits = 28;
    private const int CardTitleFits = 26;
    private const int CardLineFits = 30;

    private static Layout.Node Whole(Layout.Node node, string text, int fits) => text.Length > fits ? node.WithTooltip(text) : node;

    /// <summary>
    /// The doing line of a flight (#1854), one line that ends in an ellipsis and carries its whole text and when it was written as its own tooltip (the
    /// innermost wins over the row's brief); null with none. Body, not Dim: Dim is 4.1:1 on a failed move's red.
    /// </summary>
    private Layout.Node? DoingNode(FlightLine line, float size) =>
        line.Doing is { } text ? Layout.Builder.Text(text, size, Body).WithTooltip(line.DoingTip ?? text) : null;

    // Why the row stands where it does (#2188), on its second line, whole on hover when cut.
    private Layout.Node? PulledNode(FlightLine line) =>
        line.PulledWords is { } words ? Whole(Layout.Builder.Text(words, 11f, Body), words, 0) : null;

    // The second line under a title: why it stands there, then what it is doing; null with neither.
    private Layout.Node? SecondLine(FlightLine line) => (PulledNode(line), DoingNode(line, 11f)) switch
    {
        ({ } pulled, { } doing) => Layout.Builder.HStack(pulled.WStar(), doing.WStar()).WithGap(6f),
        ({ } pulled, null) => pulled,
        (null, { } doing) => doing,
        _ => null,
    };

    /// <summary>The colour of a flight's state: dim for a stale row, which no longer says what the flight is doing.</summary>
    private RGBAColor32 StateColor(FlightLine line) =>
        line.Stale is not null ? Dim : line.MoveMark is not null ? P.FailedText : line.Place switch
        {
            FlightPlace.Flying => Flying,
            FlightPlace.InReview => P.Link,
            FlightPlace.AtTheGate or FlightPlace.Layover or FlightPlace.Circling or FlightPlace.OnHold => Held,
            _ => Landed,
        };

    /// <summary>The stripe at a row's or card's left edge: <see cref="StateColor"/>, except that a failed move's stripe is the red of a failed leg, its words being the lighter red that holds 4.5:1 on the failed ground.</summary>
    private RGBAColor32 StripeColor(FlightLine line) => line.MoveMark is not null ? Failed : StateColor(line);

    // The legs text with the tip of the leg it names after its whole text (#954); without one it keeps the whole-text hover of a cut text.
    private Layout.Node LegsText(Layout.Node node, FlightLine line, int fits) =>
        line.LegsTip is { } tip ? node.WithLegTip(line.Legs, tip) : Whole(node, line.Legs, fits);

    // The state's detail line: StateHover as before, and under a blank line the tip of the leg it calls next.
    private static Layout.Node DetailTip(Layout.Node node, FlightLine line) =>
        line.NextLegTip is { } tip ? node.WithTooltip($"{line.StateHover}\n\n{tip.Text}") : node.WithTooltip(line.StateHover);

    // The legs, and under them the flight's PR chip when it has one: the list's row (54 with its padding) holds the 22 line and the 20 chip exactly, and the chip is the same as everywhere.
    private Layout.Node LegsCell(FlightLine line, bool landed)
    {
        return PullRequestChip(line, PullRequestChipWidth, PullRequestChipHeight) is { } chip
            ? Layout.Builder.VStack(LegsText(Layout.Builder.Text(line.Legs, 13f, landed ? Dim : Body), line, 0).RowH(22f), chip.HFixed(PullRequestChipHeight))
            : ListTable.Top(LegsText(Layout.Builder.Text(line.Legs, 13f, landed ? Dim : Body), line, LegsFits));
    }

    private Layout.Node Row(FlightLine line, int index, bool marked, IReadOnlyList<ListColumn> columns)
    {
        // A stale row is drawn as a landed one is, dim: its state is the last the node told, not what it is now.
        var landed = line.Row.State == FlightState.Landed || line.Stale is not null;
        var color = StateColor(line);
        var text = landed ? Dim : Bright;
        // A failed move's row is red, and its secondary words are Body rather than Dim: Dim is 4.1:1 on the red, Body is 8:1.
        var failed = line.MoveMark is not null;
        var dim = failed ? Body : Dim;
        var cells = new List<Layout.Node>
        {
            // A stale row's mark is under its code, in words and in the amber of a held thing: at a narrow width the State column is off the page.
            line.StaleMark is { } mark
                ? Layout.Builder.VStack(
                    Layout.Builder.Text(line.Code, 15f, text).RowH(22f),
                    Whole(Layout.Builder.Text(mark, 11f, Held).RowH(18f), mark, 0))
                : line.StaleWorkMark is { } workMark
                    ? Layout.Builder.VStack(
                        Layout.Builder.Text(line.Code, 15f, text).RowH(22f),
                        Whole(Layout.Builder.Text(workMark, 11f, Held).RowH(18f), line.StaleWorkTip ?? workMark, 0))
                : line.ShownPriority is { } priority
                    ? Layout.Builder.VStack(
                        Layout.Builder.Text(line.Code, 15f, text).RowH(22f),
                        Whole(Layout.Builder.Text(priority, 11f, line.PriorityMark is null ? Dim : Held).RowH(18f), priority, 0))
                    : ListTable.Top(Layout.Builder.Text(line.Code, 15f, text)),
            line.StaleSummary is { } staleSummary
                // The stale summary under the title (#736), the row's 22 line and its 20 line as the legs cell has, and the Ask the watchtower button
                // beside the two, on the row's middle: it is 28 high, so on the summary's own 20 line it hung out of the row's foot. The title gives up the
                // button's width, so it may be cut at any length: always whole on hover.
                // The doing line (#1854) follows the summary on that same 20 line, so the row keeps its height.
                ? Layout.Builder.HStack(
                    [Layout.Builder.VStack(
                        Whole(Layout.Builder.Text(line.Title, 14f, landed ? Dim : Body).RowH(22f), line.Title, 0),
                        Layout.Builder.HStack(
                            [.. PulledNode(line) is { } pulledFirst ? new[] { pulledFirst.WStar() } : [],
                             Whole(Layout.Builder.Text(staleSummary, 11f, Held), $"{staleSummary}{(line.StaleRaise is { } raise ? $" ({raise})" : "")}", 0).WStar(),
                             .. (DoingNode(line, 11f) is { } doingAfter ? new[] { doingAfter.WStar() } : [])]).WithGap(6f).RowH(20f)).WStar(),
                     .. (AskButton(line) is { } ask ? new[] { ask } : [])]).WithGap(6f).CrossCenter()
                : SecondLine(line) is { } second
                    // The line under the title, on the 20 high second line the stale summary uses.
                    ? Layout.Builder.VStack(
                        Whole(Layout.Builder.Text(line.Title, 14f, landed ? Dim : Body).RowH(22f), line.Title, TitleFits),
                        second.RowH(20f))
                    : ListTable.Top(Whole(Layout.Builder.Text(line.Title, 14f, landed ? Dim : Body), line.Title, TitleFits)),
            ListTable.Top(Layout.Builder.Text(line.Where, 13f, dim)),
            Layout.Builder.VStack(
                // The word with its since on the first line, so a cut never hides the time (PIL1749 R1.3); next and the wait on the second, cut by an ellipsis
                // with the whole text on hover. Both hovers say the word's meaning first, then the node's whole reason with its as-of.
                Layout.Builder.Text(line.StateHead, 14f, color).RowH(22f).WithTooltip(line.StateHover),
                DetailTip(Layout.Builder.Text(line.RowDetail ?? "", 11f, failed ? P.FailedText : line.Place is not (FlightPlace.Flying or FlightPlace.Landed or FlightPlace.Moved) && line.Stale is null ? Body : Dim).RowH(18f), line)),
            LegsCell(line, landed),
            ListTable.Top(Layout.Builder.Text(line.Branch, 12f, dim)),
            // Body, not Dim: Dim is under 4.5:1 on a selected row in night. Opened on the first line, the ETA on the second (the row's existing two-line grid); the whole text with the ETA's basis on hover.
            (line.EtaText is { } eta
                ? Layout.Builder.VStack(
                    Layout.Builder.Text(line.OpenedText, 12f, WhenColor(P)).RowH(22f),
                    Layout.Builder.Text(eta, 11f, WhenColor(P)).RowH(18f))
                : ListTable.Top(Layout.Builder.Text(line.OpenedText, 12f, WhenColor(P)))).WithTooltip(line.WhenTip),
            line.TokensText is { } spent
                ? Layout.Builder.VStack(
                    Layout.Builder.Text(line.Sessions, 13f, landed ? Dim : Body).RowH(22f),
                    Whole(Layout.Builder.Text(spent, 11f, dim).RowH(18f), spent, 0))
                : ListTable.Top(Layout.Builder.Text(line.Sessions, 13f, landed ? Dim : Body)),
        };
        // The grip of a draggable Planned row sits before its code, in the Flight column.
        if (Grip(line) is { } grip)
        {
            cells[0] = Layout.Builder.HStack(ListTable.Top(grip), cells[0].WStar()).WithGap(0f);
        }
        if (marked)
        {
            cells.Insert(0, ListTable.Top(Layout.Builder.Text(line.Node?.Name ?? "", 13f, landed ? Dim : Body).Whole(line.Node?.Name)));
        }
        var row = Table.Row(columns, Layout.Builder.Spacer().Bg(StripeColor(line)), cells)
            .RowH(RowHeight)
            .BgHover(RowHoverBg)
            .BgFocus(failed ? P.FailedFocusBg : RowFocusBg)
            .BgFocusHover(failed ? P.FailedFocusHoverBg : RowFocusHoverBg)
            .Clickable(new HitResult.ListItemHit(ListId, index), _ => ListCursor.MoveTo(index))
            // Enter, from the list cursor of either surface, opens the flight's page as a double-click does.
            .Activatable(_ =>
            {
                ListCursor.MoveTo(index);
                OpenDetail(line.Code);
            })
            .WithContextMenu(at => OpenMenu(line, index, at))
            // The same brief as the Home chip (#258). A cell cut by its column keeps its own whole-text tooltip, which is the
            // innermost and so wins over the cell; the rest of the row says the brief.
            .WithTooltip(ChipBrief.Text(ChipBrief.Flight(line)))
            .DoubleClickable(_ =>
            {
                ListCursor.MoveTo(index);
                OpenDetail(line.Code);
            });
        // The selection stated as a background too: a terminal paints no focus of its own, and on pixels it is the focus colour.
        row = _dragKey == DragKeyOf(line) ? row.Bg(P.GhostBg)
            : index == Selected ? row.Bg(failed ? P.FailedFocusBg : RowFocusBg) : failed ? row.Bg(P.FailedBg) : (index & 1) == 1 ? row.Bg(RowAltBg) : row;
        // The insertion line of a drag: a border of this row at the gap, so nothing moves.
        return GapEdge(index, _screen.Lines.Count) switch
        {
            1 => row.BorderTop(GapInk(P), GapLineHeight),
            2 => row.BorderBottom(GapInk(P), GapLineHeight),
            _ => row,
        };
    }
}
