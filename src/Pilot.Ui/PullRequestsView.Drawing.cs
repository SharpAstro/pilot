using DIR.Lib;
using DIR.Lib.Layout;
using Pilot.Contracts;

namespace Pilot.Ui;

// The Pull requests page's drawing: the palette, the header, toolbar and columns, and the cells of an org, a repo and a PR row.
internal sealed partial class PullRequestsView<TSurface>
{
    // The colours come from the palette handed to the page, so night repaints the same builders.
    private Palette P => Night?.Palette ?? Palette.Standard;
    private Palette? NightOrNull => ReferenceEquals(P, Palette.Night) ? P : null;

    // The text of a row and of the lines about the list: the palette's body, but at night its bright red, the body red being under 3:1 on black.
    private RGBAColor32 BodyText => NightOrNull is { } night ? night.Bright : P.Body;

    /// <summary>The width, in design units, the page is laid out for when its host does not say: wide enough for every column.</summary>
    internal const float WideEnough = 1400f;

    /// <summary>Puts text on the clipboard: Ctrl+C on selected text. Null where the host has no clipboard, and the page then selects nothing.</summary>
    public Action<string>? CopyText { get; set; }

    internal override Action<string>? SelectionCopy => CopyText;

    protected override RectF32 SelectionViewport => _scroll.Viewport;

    internal override bool SelectionBlocked => base.SelectionBlocked || About is { IsOpen: true };

    private static string FilterName(PullRequestFilter filter) => filter switch
    {
        PullRequestFilter.Mine => "Mine",
        PullRequestFilter.Flights => "Flights",
        _ => "Needs me",
    };

    private static string FilterAction(PullRequestFilter filter) => filter switch
    {
        PullRequestFilter.Mine => "prs:filter:mine",
        PullRequestFilter.Flights => "prs:filter:flights",
        _ => "prs:filter:needs-me",
    };

    private static string FilterTip(PullRequestFilter filter, bool lit) => lit
        ? $"Showing only {FilterName(filter)}; click again to show every pull request"
        : $"Show only {FilterName(filter)}";

    private Layout.Node Header(PullRequestsScreen screen)
    {
        var night = NightOrNull;
        var buttons = new List<Layout.Node>();
        if (OnRefresh is not null)
        {
            // Both labels in one width, so the buttons after it stay where they are while it runs.
            buttons.Add(Layout.Builder.Button(Refreshing ? "Refreshing…" : "Refresh", Layout.ButtonKind.Standard, () => _ = RefreshAsync(), UiThemes.Current, hit: new HitResult.ButtonHit("prs:refresh"), width: RefreshWidth));
        }
        var lines = new List<Layout.Node>();
        if (RefreshError is { } refused)
        {
            lines.Add(Layout.Builder.Text($"refresh refused: {refused}", 12f, P.Held).RowH(20f).WithTooltip(refused));
        }
        if (screen.Row is { } row)
        {
            if (row.Note is { } note)
            {
                lines.Add(Layout.Builder.Text(note, 12f, P.Held).RowH(20f).WithTooltip(note));
            }
        }
        return TopBar.Build(new PageHeader("Pull requests")
        {
            Counts = screen.Counts,
            CountsFit = true,
            Source = screen.SourceText,
            SourceColor = screen.Stale ? P.Held : null,
            Buttons = buttons,
            Lines = lines,
        }, new TopBarParts(Nodes, null, Autopilot, About, Night));
    }

    // The row above the list: the filter bar that narrows it (a segmented choice: one lit), the repo search and how much of the list is shown.
    private Layout.Node Toolbar(int shown, int total, float width)
    {
        var items = new List<Layout.Node>();
        // One of few, one chosen (PIL1728): the header's joined accent bar, drawn by the shared NodeFilter.Bar. Each segment keeps its
        // prs:filter:* hit and tooltip. Clearing is by clicking the chosen segment again (no 'all' segment: a fourth word for "no
        // filter" beside the bar), as the tooltip says; segment widths never change with the choice.
        var options = new List<Layout.ButtonGroupOption<string>>();
        var byKey = new Dictionary<string, PullRequestFilter>(StringComparer.Ordinal);
        foreach (var filter in Enum.GetValues<PullRequestFilter>())
        {
            var key = FilterAction(filter);
            byKey[key] = filter;
            options.Add(new(key, FilterName(filter)) { Hit = new HitResult.ButtonHit(key), Tooltip = FilterTip(filter, Filter == filter) });
        }
        IReadOnlySet<string> chosen = Filter is { } active ? new HashSet<string>(StringComparer.Ordinal) { FilterAction(active) } : new HashSet<string>();
        items.Add(NodeFilter.Bar(options, chosen, (key, _) => { var picked = byKey[key]; Filter = Filter == picked ? null : picked; }, _filterCursor, FilterBarListId, Night?.Palette)
            .WAuto().HClamp(AboutCard.HeaderButton, 0f));
        items.Add(Layout.Builder.TextInput(Search, TextSize, Palette.Input).WStar(1f, SearchFloor, SearchWidth).HFixed(AboutCard.HeaderButton));
        // What the node refused of the last button pressed on a row, in its words, where the count of the list is: a place that is
        // always there, so a refusal moves nothing. Drawn from the slot's left edge, never far-aligned: a run wider than its slot would grow
        // leftwards over the bar. Cut to the room it has with an ellipsis, whole on hover.
        // The search box gives way before the refusal does: a star between a floor and its usual width, beside a slot with a floor of its own.
        // The engine clamps a star slot to zero when the fixed parts take the row, and a text in a zero slot is not cut at all, so the
        // refusal always has RefusalFloor to be cut to (with an ellipsis), whatever the width, and the bar never moves for it.
        if (Refusal() is { } refused)
        {
            // An empty count slot stays, so the row has the same parts and gaps with a refusal as without: the search box, which gives way
            // on a narrow page, is then the same width either way.
            items.Add(Layout.Builder.Text(refused, 12f, P.Held).WithTooltip(refused).WStar(1f, RefusalFloor));
            items.Add(Layout.Builder.Text("", 12f, BodyText, TextAlign.Far).WAuto());
        }
        else
        {
            items.Add(Layout.Builder.Spacer().WStar(1f, RefusalFloor));
            items.Add(Layout.Builder.Text(shown == total ? "" : $"showing {shown} of {total}", 12f, BodyText, TextAlign.Far).WAuto());
        }
        // Not a fixed-height row: the bar wraps onto rows on a narrow page, and a fixed row would clip the second. The row and the bar have
        // the heights they had as a minimum, so a one-line bar moves nothing and a wrapped one grows the row.
        return Layout.Builder.HStack([.. items]).WithGap(8f).HClamp(ToolbarHeight, 0f);
    }

    private readonly ListCursor _filterCursor = new();
    internal const string FilterBarListId = "prs:filter";

    /// <summary>The Refresh button's width, design units: both its labels fit whole, and the library centres them in it.</summary>
    internal const float RefreshWidth = 120f;

    private const float RefusalFloor = 100f;
    private const float SearchFloor = 110f;

    private Layout.Node Main(PullRequestsScreen screen, IReadOnlyList<PullRequestOrgGroup> orgs, float width)
    {
        if (screen.Row is null)
        {
            return Message("The node has not read the pull requests yet. It reads them every minute; Refresh asks it now.");
        }
        // No PR and no org to say so of: the whole page is the one line. An org with none, or whose read failed, is shown as a group instead.
        if (screen.Row.PullRequests.Length == 0 && orgs.Count == 0)
        {
            return Message($"No open pull requests in {screen.Orgs}.");
        }
        var shown = orgs.Sum(o => o.Repos.Sum(g => g.PullRequests.Length));
        var toolbar = Toolbar(shown, screen.Row.PullRequests.Length, width);
        if (orgs.Count == 0)
        {
            var why = Search.Text.Trim() is { Length: > 0 } query ? $"No pull requests match \"{query}\"" : "No pull requests";
            return Layout.Builder.VStack(toolbar, Message(Filter is not { } filter ? $"{why}." : $"{why} under {FilterName(filter)}. Click {FilterName(filter)} again to show every one.").HStar()).Pad(Gutter, 8f).Stretch();
        }
        var shownColumns = Columns(width);
        var columns = shownColumns.Select(c => c.Column).ToList();
        var rows = new List<Layout.Node>();
        for (var index = 0; index < _rows.Count; index++)
        {
            var row = _rows[index];
            if (row.Item.Org is { } org)
            {
                rows.Add(OrgRow(org, index, !row.IsExpanded && row.HasChildren));
                if (!row.IsExpanded)
                {
                    continue;
                }
                if (org.Error is { } error)
                {
                    rows.Add(OrgNote($"Could not read {org.Org}: {error}", P.Held, $"{org.Org} could not be read, so its PRs are the ones read before, or missing: {error}"));
                }
                if (HasNoPr(org))
                {
                    rows.Add(OrgNote("No open pull requests.", BodyText, $"{org.Org} has no open pull request in the repos pilot works in"));
                }
            }
            else if (row.Item.Repo is { } group)
            {
                rows.Add(GroupRow(group, index, !row.IsExpanded));
            }
            else if (row.Item.Pr is { } pr)
            {
                rows.Add(Row(pr, index, shownColumns));
            }
        }
        return Layout.Builder.VStack(
                toolbar,
                Table.Header(columns, Scale, NightOrNull),
                Layout.Builder.VStack([.. rows]).WithScroll(_scroll).Stretch().ListOf(ListCursor, ListId))
            .Pad(Gutter, 8f)
            .Stretch();
    }

    private Layout.Node Message(string text) => Layout.Builder.Text(text, 16f, BodyText, TextAlign.Center).Stretch();

    /// <summary>
    /// The columns every group's rows are laid over, so they line up from one group to the next, each with what draws its cell. Of
    /// the optional ones as many as <paramref name="width"/> holds beside the title's own least are shown, the flight before the
    /// review before the age before the author, so the title is left what they do not take.
    /// </summary>
    private IReadOnlyList<(ListColumn Column, Func<PullRequestRow, Layout.Node> Cell)> Columns(float width)
    {
        var room = width - 2 * Gutter - 2 * ListTable.EndPad - ListTable.StripeWidth - ListTable.ColumnGap;
        // A page too narrow for the state, a title and the buttons loses the buttons (a row's double-click and Enter still open it, and
        // its card has the same Merge) and the title gives up what it needs of its own least, rather than the row running past the page.
        var needed = StateWidth + TitleMin + ActionsWidth + 2 * ListTable.ColumnGap;
        var withActions = needed <= room;
        var titleMin = withActions ? TitleMin : Math.Clamp(room - StateWidth - ListTable.ColumnGap, TitleFloor, TitleMin);
        var used = StateWidth + titleMin + (withActions ? ActionsWidth + 2 * ListTable.ColumnGap : ListTable.ColumnGap);
        var optional = new List<(string Header, float Width, Func<PullRequestRow, Layout.Node> Cell)>
        {
            ("Flight", FlightWidth, FlightCell),
            ("Review", ReviewWidth, ReviewCell),
            ("Updated", UpdatedWidth, UpdatedCell),
            ("Author", AuthorWidth, pr => Plain(pr.Author ?? "", pr.Author)),
        };
        var kept = new HashSet<string>();
        foreach (var (header, columnWidth, _) in optional)
        {
            if (used + ListTable.ColumnGap + columnWidth > room)
            {
                break;
            }
            used += ListTable.ColumnGap + columnWidth;
            kept.Add(header);
        }
        var columns = new List<(ListColumn, Func<PullRequestRow, Layout.Node>)>
        {
            (Sorted(ListColumn.Fixed("State", StateWidth)), StateCell),
            (Sorted(ListColumn.Star("Pull request", titleMin)), TitleCell),
        };
        // In the order they are read: the flight, the author, the review, the age.
        foreach (var header in new[] { "Flight", "Author", "Review", "Updated" })
        {
            if (kept.Contains(header))
            {
                var (_, columnWidth, cell) = optional.First(o => o.Header == header);
                columns.Add((Sorted(ListColumn.Fixed(header, columnWidth), descendingFirst: header == "Updated"), cell));
            }
        }
        // The row's actions go here, untitled: the buttons its state offers, in slots that hold their width when it offers fewer.
        if (withActions)
        {
            columns.Add((ListColumn.Fixed("", ActionsWidth), ActionsCell));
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

    // What each column sorts by: the state by how much it asks of the person, the number as a number, the age as a time.
    private static readonly IReadOnlyDictionary<string, Func<PullRequestRow, object?>> SortKeys = new Dictionary<string, Func<PullRequestRow, object?>>(StringComparer.Ordinal)
    {
        ["State"] = pr => PullRequestShown.Of(pr) is var shown ? (shown.Rank, shown.State) : default,
        ["Pull request"] = pr => pr.Number,
        ["Flight"] = pr => pr.Flight ?? "",
        ["Author"] = pr => pr.Author ?? "",
        ["Review"] = pr => PullRequestShown.Of(pr).Review switch
        {
            PrMark.Passed => 5,
            PrMark.Changes => 4,
            PrMark.Points => 3,
            PrMark.Fixing or PrMark.Addressed => 2,
            PrMark.Reviewing => 1,
            _ => 0,
        },
        ["Updated"] = pr => pr.UpdatedAt ?? pr.CreatedAt,
    };

    // The row's buttons in three slots (the card's Merge or Go around, Review, Open) of fixed widths, each as tall as a chip and in
    // the row's middle; a slot the state does not offer stays empty, so the buttons left do not shift and the columns line up.
    private Layout.Node ActionsCell(PullRequestRow pr)
    {
        var actions = ActionsOf(pr);
        Layout.Node Slot(float width, params PullRequestActionKind[] kinds) =>
            actions.FirstOrDefault(a => kinds.Contains(a.Kind)) is { } action ? ActionButton(pr, action, width) : Layout.Builder.Spacer().WFixed(width);
        // A review the row itself reads as running has no Review to offer; its slot says so, as the one for a press the node took does.
        Layout.Node ReviewSlotNode() =>
            PullRequestShown.Of(pr).Review == PullRequestReview.Reviewing && actions.All(a => a.Kind is not (PullRequestActionKind.Review or PullRequestActionKind.AddressReview))
                ? Said("Reviewing…", $"Pilot is reviewing {pr.Repo}#{pr.Number}", ButtonInk, UiThemes.Neutral(P).Bg, ReviewSlot)
                : PullRequestActions.FlightReviewSaid(pr) is { } flight
                    ? Said(flight.Label, flight.Tooltip, ButtonInk, UiThemes.Neutral(P).Bg, ReviewSlot)
                    : Slot(ReviewSlot, PullRequestActionKind.Review, PullRequestActionKind.AddressReview);
        var slots = Layout.Builder.HStack(
                Slot(CardSlot, PullRequestActionKind.Merge, PullRequestActionKind.GoAround),
                ReviewSlotNode(),
                Slot(OpenSlot, PullRequestActionKind.Open))
            .WithGap(SlotGap);
        return Middle(slots);
    }

    // The words of a row's buttons: Standard's Bright, and Held for a refused press; Night's are the ink of the library's controls (pure red), the one
    // red that reads 4.5:1 on its neutral control fill, where Bright is about 3:1.
    // Static and taking the palette so a test reads the choice the page makes instead of repeating it.
    internal static RGBAColor32 ButtonInkOf(Palette p) => ReferenceEquals(p, Palette.Night) ? UiThemes.For(p).Palette.BodyText : p.Bright;

    internal static RGBAColor32 FailedInkOf(Palette p) => ReferenceEquals(p, Palette.Night) ? UiThemes.For(p).Palette.BodyText : p.Held;

    private RGBAColor32 ButtonInk => ButtonInkOf(P);

    private RGBAColor32 FailedInk => FailedInkOf(P);

    // A button of a row: a word on a pill the slot's width and a chip's height; Merge is green (amber while its checks run, as the
    // card's is) and Go around red, but the word says it first. Night is its dim red on black with the words only.
    private Layout.Node ActionButton(PullRequestRow pr, PullRequestAction action, float width)
    {
        var night = NightOrNull;
        var tint = night is null ? action.Kind switch
        {
            PullRequestActionKind.Merge => CardsView<TSurface>.StatusTint(action.Status ?? ChoiceStatus.Passing),
            PullRequestActionKind.GoAround => CardsView<TSurface>.StatusTint(ChoiceStatus.Failing),
            _ => null,
        } : null;
        var bg = tint?.Bg ?? UiThemes.Neutral(P).Bg;
        var hover = tint?.Hover ?? UiThemes.Neutral(P).Hover;
        // A merge waiting on a leg of the flight is said, not offered: a press would be refused (#918).
        if (action is { Kind: PullRequestActionKind.Merge, Status: ChoiceStatus.WaitsForLegs })
        {
            return Said(action.Label, action.Tooltip, ButtonInk, bg, width);
        }
        // A press the node refused leaves the button saying so, pressable again (which retries); the words are in the tooltip and the bar.
        var prName = $"{pr.Repo}#{pr.Number}";
        var failed = action.Kind switch
        {
            PullRequestActionKind.Review => Presses.RefusedOf(pr.Url) is { } why ? $"The node did not start the review of {prName}: {FailedWhy(why, $"review {prName} refused: ")}. Press to try again" : null,
            PullRequestActionKind.AddressReview when action.Card is null => Presses.RefusedOf(FixKey(pr.Url)) is { } why ? $"The node did not start a fixer on {prName}: {FailedWhy(why, $"review fix {prName} refused: ")}. Press to try again" : null,
            _ => null,
        };
        Layout.Node Idle() => Layout.Builder.Text(failed is null ? action.Label : "Failed", ChipSize, failed is null ? ButtonInk : FailedInk, TextAlign.Center, TextAlign.Center)
            .Bg(bg)
            .BgHover(hover)
            .Follows(new HitResult.ButtonHit($"pr:{pr.Url}:{ActionId(action.Kind)}"), _ => Press(pr, action))
            .WithTooltip(failed ?? action.Tooltip)
            .WFixed(width)
            .HStar();
        var name = $"{pr.Repo}#{pr.Number}";
        if (action.Kind == PullRequestActionKind.Review)
        {
            if (Presses.IsTaken(pr.Url))
            {
                return Said("Reviewing…", $"The node took the review of {name}; the next read of the PRs shows it", ButtonInk, bg, width);
            }
            // Pressed, the node not yet answered: said, and not pressed again.
            return Presses.Button(pr.Url, ReviewHit(pr), Idle, _ => Said("Starting review…", $"Asking the node to review {name}", ButtonInk, bg, width));
        }
        if (action.Kind == PullRequestActionKind.AddressReview && action.Card is null)
        {
            if (IsFixStarted(pr.Url))
            {
                return Said("Addressing…", $"The node took the fixer on {name}'s review findings; the next read of the PRs shows the result", ButtonInk, bg, width);
            }
            return Presses.Button(FixKey(pr.Url), FixHit(pr), Idle, _ => Said("Starting fix…", $"Asking the node to fix {name}'s review findings", ButtonInk, bg, width));
        }
        // Merge and Go around ask through the card, whose own press says the card is with the node.
        return action.Card is { } card
            ? Presses.ButtonOf($"pr:{pr.Url}:{ActionId(action.Kind)}", () => CardWorking?.Invoke(card), Idle,
                _ => Layout.Builder.Text($"{action.Label} …", ChipSize, ButtonInk, TextAlign.Center, TextAlign.Center).Bg(bg).WFixed(width).HStar())
            : Idle();
    }

    // A button that says what the node is doing and takes no press: asking, or taken.
    private static Layout.Node Said(string label, string tooltip, RGBAColor32 color, RGBAColor32 bg, float width) =>
        Layout.Builder.Text(label, ChipSize, color, TextAlign.Center, TextAlign.Center)
            .Bg(bg)
            .WithTooltip(tooltip)
            .WFixed(width)
            .HStar();

    private static string ActionId(PullRequestActionKind kind) => kind switch
    {
        PullRequestActionKind.Merge => "merge",
        PullRequestActionKind.GoAround => "go-around",
        PullRequestActionKind.Review => "start-review",
        PullRequestActionKind.AddressReview => "address-review",
        _ => "open",
    };

    // An org's header: its fold mark, its name and its counts (cut with an ellipsis, whole on hover). A click anywhere on it folds it.
    private Layout.Node OrgRow(PullRequestOrgGroup org, int index, bool folded)
    {
        var header = HeaderOf(Layout.Builder.HStack(
                Layout.Builder.Icon(folded ? Layout.IconKind.CaretRight : Layout.IconKind.CaretDown, 12f, P.Bright).WFixed(16f).HStar(),
                Layout.Builder.Text(org.Org, OrgSize, P.Bright).WAuto().HStar(),
                WrappedProse.OneLine(org.Counts, TextSize, BodyText, vAlign: TextAlign.Center, selectable: false).WithTooltip(org.Counts).HStar())
            .WithGap(8f), OrgPadY)
            // Day: the button blue, set off from a repo's panel grey. Night: its header red, as dark as the rows' so the red ink on
            // it reads as well as theirs (the button red would take it under 3:1).
            // Selected, the header is lit: in day the selection blue (the focus blue is too near the button blue to tell apart), at night
            // the button red, the brightest fill its red ink still reads on at 3:1. Stated, not a BgFocus: the cursor's hit is the row
            // around it, not this button, and a terminal paints no focus of its own.
            .Bg(index == Selected ? OrgSelectedBg : NightOrNull is { } night ? night.HeaderBg : UiThemes.Neutral(P).Bg)
            .BgHover(NightOrNull is { } dark ? dark.RowHoverBg : UiThemes.Neutral(P).Hover)
            .Follows(new HitResult.ButtonHit($"prs:org:{org.Org}"), _ =>
            {
                Select(index);
                ToggleOrg(org.Org);
            })
            .WithTooltip(folded ? $"Show {org.Org}'s repos" : $"Fold {org.Org}'s repos away");
        return AsRow(header, index);
    }

    /// <summary>The fill of an org's header the cursor is on: day's selection blue, night's dark red (FailTint, the one the old button red was).</summary>
    internal RGBAColor32 OrgSelectedBg => NightOrNull is { } night ? night.FailTint : P.SelectionBg;

    // An org's or a repo's header: its one line (HeaderLine) with padY above and below it (OrgPadY, GroupPadY) and 8 units each side.
    // The window draws OrgHeight or GroupHeight; a terminal draws the line alone, one row (pilot #1077).
    private static Layout.Node HeaderOf(Layout.Node line, float padY) =>
        Layout.Builder.HStack(line.RowH(HeaderLine)).Pad(8f, padY);

    // A header is a row of the list as well as a button: the list row is what the arrow keys reach, and the button inside it is the click.
    // As tall as its header (HeaderOf).
    private Layout.Node AsRow(Layout.Node header, int index) =>
        Layout.Builder.HStack(header.WStar())
            .WStar()
            .Clickable(new HitResult.ListItemHit(ListId, index), _ => Select(index))
            // Enter folds or unfolds the header.
            .Activatable(_ =>
            {
                Select(index);
                if (index < _rows.Count && _rows[index].HasChildren)
                {
                    _tree.Toggle(_rows[index].Item);
                }
            });

    // A line in an org's group, under its header: that it has no open PR, or why its read failed. Cut with an ellipsis, whole on hover.
    private Layout.Node OrgNote(string text, RGBAColor32 color, string whole) =>
        Layout.Builder.HStack(Layout.Builder.Spacer().WFixed(NoteIndent), Layout.Builder.Text(text, SecondarySize, color).WithTooltip(whole).WStar().HStar()).RowH(OrgNoteHeight);

    // Who read a repo's PRs when another node than this window's did: "read by DE1 2 min ago", cut with an ellipsis, whole on hover; nothing for a read made here.
    // It shares the count's text, the count first, so a narrow page cuts the stamp and never the count; a read made here is the count alone.
    private Layout.Node CountNode(string repo, int count)
    {
        var prs = $"{count} {(count == 1 ? "PR" : "PRs")}";
        if (_screen is { Row: { } row } screen && row.ReadStamp(repo, screen.Node, _now) is { } words)
        {
            return Layout.Builder.Text($"{prs} · {words}", TextSize, BodyText).WithTooltip(words).WStarUpToContent().HStar();
        }

        return Layout.Builder.Text(prs, TextSize, BodyText).WAuto().HStar();
    }

    // A repo's header: its fold mark, its name as a link to the repo, and how many PRs it lists. A click anywhere on it folds it.
    private Layout.Node GroupRow(PullRequestGroup group, int index, bool folded)
    {
        // The link is the name and its ↗ only, as every link away from the window is; the rest of the header folds the group. With the
        // name taking the whole width the link covered the header and a click almost anywhere opened GitHub (the owner, 2026-10-29).
        var name = Layout.Builder.HStack(
                // Content-capped like the stack: a plain star adds nothing to a stack's natural width, and the name was arranged 0 wide.
                Layout.Builder.Text(group.Repo, TitleSize, P.Link).WStarUpToContent().HStar(),
                Layout.Builder.Text(Followable.Away, TitleSize, P.Link).WAuto().HStar())
            .WithGap(4f)
            // As wide as the name and its ↗, never wider; on a narrow page it gives way and the name ends in an ellipsis.
            .WStarUpToContent()
            .BgHover(P.RowHoverBg)
            .Follows(new HitResult.ButtonHit($"prs:repo:{group.Repo}"), _ => OnOpen?.Invoke($"https://github.com/{group.Repo}"))
            .WithTooltip($"Open {group.Repo} on GitHub");
        var count = group.PullRequests.Length;
        var header = HeaderOf(Layout.Builder.HStack(
                Layout.Builder.Spacer().WFixed(RepoIndent),
                Layout.Builder.Icon(folded ? Layout.IconKind.CaretRight : Layout.IconKind.CaretDown, 12f, BodyText).WFixed(16f).HStar(),
                name.HStar(),
                Layout.Builder.Spacer().WStar(1000f),
                CountNode(group.Repo, count))
            .WithGap(8f), GroupPadY)
            // Selected, lit as a PR's row is: a terminal paints no focus of its own, and the header's own fill hides the row's.
            .Bg(index == Selected ? P.RowFocusBg : P.PanelBg)
            .BgHover(P.RowHoverBg)
            .Follows(new HitResult.ButtonHit($"prs:group:{group.Repo}"), _ =>
            {
                Select(index);
                Toggle(group.Repo);
            })
            .WithTooltip(folded ? $"Show {group.Repo}'s PRs" : $"Fold {group.Repo}'s PRs away");
        return AsRow(header, index);
    }

    private Layout.Node Row(PullRequestRow pr, int index, IReadOnlyList<(ListColumn Column, Func<PullRequestRow, Layout.Node> Cell)> columns)
    {
        // RowLine and the table's padding make RowHeight; no fixed height, so a terminal draws the line as one row (pilot #1077).
        var row = Table.Row([.. columns.Select(c => c.Column)], Layout.Builder.Spacer().Bg(StripeColor(P, PullRequestShown.Of(pr).Kind)), [.. columns.Select(c => c.Cell(pr))], line: RowLine)
            .WStar()
            .BgHover(P.RowHoverBg)
            .BgFocus(P.RowFocusBg)
            .BgFocusHover(P.RowFocusHoverBg)
            .Clickable(new HitResult.ListItemHit(ListId, index), _ => Select(index))
            .Activatable(_ =>
            {
                Select(index);
                OpenRow(pr);
            })
            .DoubleClickable(_ =>
            {
                Select(index);
                OpenRow(pr);
            });
        // The selection stated as a background too: a terminal paints no focus of its own, and on pixels it is the focus colour.
        return index == Selected ? row.Bg(P.RowFocusBg) : (index & 1) == 1 ? row.Bg(P.RowAltBg) : row;
    }

    // The cell a row's text sits in, as tall as the row, its text in the middle of it; carries its whole text on hover.
    private Layout.Node Plain(string text, string? whole, RGBAColor32? color = null)
    {
        var node = Layout.Builder.Text(text, SecondarySize, color ?? BodyText);
        return whole is { Length: > 0 } ? node.WithTooltip(whole) : node;
    }

    private static Layout.Node Middle(Layout.Node content) =>
        Layout.Builder.VStack(Layout.Builder.Spacer().HStar(), content.HFixed(ChipHeight), Layout.Builder.Spacer().HStar());

    // A chip's hover: its words, and for the two conflict kinds what each means for the person.
    internal static string StateTip(PullRequestRow pr) => PullRequestShown.Of(pr) is var shown && shown.Kind switch
    {
        PullRequestKind.RebaseOnly => FlightMap.RebaseOnlyTip,
        PullRequestKind.Conflicts => $"{pr.Label}: it conflicts with the base and needs a fix (go around).",
        _ => null,
    } is { } own ? own : shown.State != pr.Label && PrMark.Waits(pr.Mark) is { } waits ? $"{shown.State}: {waits}" : shown.State;

    // The chip: the Contracts label in the kind's colours, the width of the column so a column of them reads as one; a failed
    // check's chip opens its run.
    private Layout.Node StateCell(PullRequestRow pr)
    {
        var node = Chip(P, pr).WStar();
        if (pr.Kind == PullRequestKind.ChecksFailed && pr.FailedUrl is { } run)
        {
            node = node.Follows(new HitResult.ButtonHit($"pr:{pr.Url}:run"), _ => OnOpen?.Invoke(run)).WithTooltip($"{pr.Label} (opens the run ↗)");
        }
        else
        {
            node = node.WithTooltip(StateTip(pr));
        }
        return Middle(node);
    }

    // #123 Title as a link to the PR, the ↗ always shown, the title cut with an ellipsis and carried whole on hover.
    private Layout.Node TitleCell(PullRequestRow pr)
    {
        var title = $"#{pr.Number} {pr.Title}";
        var whole = pr.Head is { Length: > 0 } head && pr.Base is { Length: > 0 } baseBranch ? $"{title} · {head} → {baseBranch}" : title;
        return Layout.Builder.Text(title + Followable.Away, TitleSize, P.Link)
            .BgHover(P.RowHoverBg)
            .Follows(new HitResult.ButtonHit($"pr:{pr.Url}"), _ => OnOpen?.Invoke(pr.Url))
            .WithTooltip(whole);
    }

    // A flight's PR: its code as a chip, which opens the flight's page; any other PR has none.
    private Layout.Node FlightCell(PullRequestRow pr)
    {
        if (pr.Flight is not { } code)
        {
            return Layout.Builder.Spacer();
        }
        var node = Layout.Builder.Text($"✈ {code}", ChipSize, P.Link, TextAlign.Center, TextAlign.Center).Pad(8f, 0f).WStar()
            .Bg(UiThemes.Neutral(P).Bg)
            .BgHover(UiThemes.Neutral(P).Hover)
            .Follows(new HitResult.ButtonHit($"pr:{pr.Url}:flight"), _ => OnFlight?.Invoke(pr))
            .WithTooltip($"Open flight {code}");
        return Middle(node);
    }

    // Pilot's review of the PR's last commit, a link to its comment where it has one.
    private Layout.Node ReviewCell(PullRequestRow pr)
    {
        // A review the node took is said at once; the read that shows it (or its verdict) takes over from there.
        var review = PullRequestShown.Of(pr).Review;
        if (review is not null)
        {
            Presses.ClearTaken(pr.Url);
        }
        if (review != PullRequestReview.Changes)
        {
            Presses.ClearTaken(FixKey(pr.Url));
        }
        else if (IsFixStarted(pr.Url))
        {
            return Layout.Builder.Text("fixing", SecondarySize, BodyText).WithTooltip("The node has started on the review's findings; the next read of the PRs shows the result");
        }
        if (review is null && IsStarted(pr.Url))
        {
            return Layout.Builder.Text(PullRequestReview.Word(PullRequestReview.Reviewing), SecondarySize, BodyText).WithTooltip("The node has started its review; the next read of the PRs shows it");
        }
        var word = PullRequestReview.Word(review);
        var color = ReviewInk(P, review) ?? BodyText;
        var tip = review is null ? "Pilot has not reviewed this commit"
            : PrMark.Waits(pr.Mark) is { } waits && pr.Mark == review ? $"{word}: {waits}"
            : $"Pilot's review: {word}";
        if (pr.ReviewUrl is not { } url || review is null)
        {
            return Layout.Builder.Text(word, SecondarySize, color).WithTooltip(tip);
        }
        return Layout.Builder.Text(word + Followable.Away, SecondarySize, color)
            .BgHover(P.RowHoverBg)
            .Follows(new HitResult.ButtonHit($"pr:{pr.Url}:review"), _ => OnOpen?.Invoke(url))
            .WithTooltip($"{tip}; opens its comment");
    }

    // The review column's ink, beside its word: green for a pass, the warn colour for what waits on a change, null for the body's.
    internal static RGBAColor32? ReviewInk(Palette palette, string? review) => review switch
    {
        PrMark.Passed => palette.Flying,
        PrMark.Changes or PrMark.Points => palette.Held,
        _ => null,
    };

    private Layout.Node UpdatedCell(PullRequestRow pr)
    {
        var at = pr.UpdatedAt ?? pr.CreatedAt;
        if (at is not { } when)
        {
            return Layout.Builder.Spacer();
        }
        var whole = $"Updated {when.UtcDateTime:yyyy-MM-dd HH:mm} UTC" + (pr.CreatedAt is { } created ? $" · opened {created.UtcDateTime:yyyy-MM-dd HH:mm} UTC" : "");
        return Plain($"updated {PullRequestsRow.Age(when, _now)}", whole);
    }

    // The screen's moment, which a row's age counts from: a capture of a file reads the same each time.
    private DateTimeOffset _now = DateTimeOffset.UtcNow;
    private PullRequestsScreen? _screen;

    /// <summary>
    /// A PR's state chip: the Contracts label on the kind's colours, one look wherever it is drawn (this page, a flight's card and its
    /// page), its width left to the caller. Cut with an ellipsis to the room it is given.
    /// </summary>
    internal static Layout.Node Chip(Palette palette, PullRequestRow pr)
    {
        var shown = PullRequestShown.Of(pr);
        var colors = ChipColors(palette, shown.Kind);
        return Layout.Builder.Text(shown.State, ChipSize, colors.Fg, TextAlign.Center, TextAlign.Center).Pad(8f, 0f).Bg(colors.Bg);
    }

    /// <summary>The chip's background and the text on it, for a PR of <paramref name="kind"/> in <paramref name="palette"/>.</summary>
    internal static (RGBAColor32 Bg, RGBAColor32 Fg) ChipColors(Palette palette, PullRequestKind kind)
    {
        if (ReferenceEquals(palette, Palette.Night))
        {
            // Night is dim red on black and nothing else: the words carry the state, the ones for the person's attention in the brighter red.
            return PullRequestStates.Rank(kind) <= 2 ? (palette.RowFocusBg, palette.Failed) : (palette.PanelBg, palette.Bright);
        }
        if (!palette.IsDark)
        {
            // The light Standard: pale fills of the same hues with the palette's Bright ink (11:1 or better on each), beside the dark set below.
            var pale = kind switch
            {
                PullRequestKind.Ready => new RGBAColor32(0xb8, 0xe6, 0xcc, 0xff),
                PullRequestKind.ChecksRunning or PullRequestKind.AwaitingCheck or PullRequestKind.Armed or PullRequestKind.Unknown => new RGBAColor32(0xf0, 0xd9, 0x9a, 0xff),
                PullRequestKind.ChecksFailed => new RGBAColor32(0xf3, 0xbd, 0xbd, 0xff),
                PullRequestKind.RebaseOnly => new RGBAColor32(0xb5, 0xe3, 0xe0, 0xff),
                PullRequestKind.Conflicts => new RGBAColor32(0xed, 0xbf, 0xdc, 0xff),
                PullRequestKind.ChangesRequested => new RGBAColor32(0xf5, 0xc9, 0xa5, 0xff),
                PullRequestKind.Behind => new RGBAColor32(0xc9, 0xd3, 0xe6, 0xff),
                PullRequestKind.ReviewRequired => new RGBAColor32(0xd5, 0xcb, 0xf0, 0xff),
                PullRequestKind.InMergeQueue => new RGBAColor32(0xb9, 0xd2, 0xf2, 0xff),
                _ => new RGBAColor32(0xd8, 0xdb, 0xe3, 0xff),
            };
            return (pale, palette.Bright);
        }
        var bg = kind switch
        {
            PullRequestKind.Ready => new RGBAColor32(0x1f, 0x6b, 0x45, 0xff),
            PullRequestKind.ChecksRunning or PullRequestKind.AwaitingCheck or PullRequestKind.Armed or PullRequestKind.Unknown => new RGBAColor32(0x6b, 0x52, 0x1c, 0xff),
            PullRequestKind.ChecksFailed => new RGBAColor32(0x7a, 0x28, 0x28, 0xff),
            // Handled: known and harmless, a teal beside Ready's green, never the conflict magenta.
            PullRequestKind.RebaseOnly => new RGBAColor32(0x1f, 0x5f, 0x5a, 0xff),
            PullRequestKind.Conflicts => new RGBAColor32(0x7a, 0x2a, 0x5a, 0xff),
            PullRequestKind.ChangesRequested => new RGBAColor32(0x8a, 0x48, 0x1c, 0xff),
            PullRequestKind.Behind => new RGBAColor32(0x3a, 0x4a, 0x66, 0xff),
            PullRequestKind.ReviewRequired => new RGBAColor32(0x4a, 0x3a, 0x7a, 0xff),
            PullRequestKind.InMergeQueue => new RGBAColor32(0x2f, 0x5a, 0x8c, 0xff),
            _ => new RGBAColor32(0x3a, 0x3d, 0x4a, 0xff),
        };
        return (bg, palette.Bright);
    }

    // The thin stripe at a row's left edge, the chip's colour: a second place the state shows, never the only one.
    private static RGBAColor32 StripeColor(Palette palette, PullRequestKind kind) =>
        ReferenceEquals(palette, Palette.Night) ? palette.Faint : ChipColors(palette, kind).Bg;
}
