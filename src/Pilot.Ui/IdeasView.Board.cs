using System.Collections.Immutable;
using System.Globalization;
using DIR.Lib;
using Pilot.Contracts;

namespace Pilot.Ui;

// The board in its List view: Unsorted pinned on top, a handle to resize the split, then No milestone and every milestone with its
// open issues and progress. Every item has Chat about this, Suggest milestone and Ready?, an idea its own Plan, Drop, Edit, Tidy and
// Move to repo as before; an item dragged onto a milestone is moved by the node, and its row moves when the node's read says so.
internal sealed partial class IdeasView<TSurface>
{
    /// <summary>The id of the divider between the pinned section and the rest.</summary>
    internal const string SplitHit = "ideas:split";

    private const float SplitThickness = 6f;
    private const float SplitGrab = 16f;
    private const string SectionHit = "ideas:section:";
    private const float HeadHeight = 24f;
    private const float MarkWidth = 16f;

    private static readonly ViewChoice<IdeasViewMode>[] ViewChoices =
    [
        new(IdeasViewMode.List, "ideas:view:list", "List", Icon: Layout.IconKind.List),
        new(IdeasViewMode.Tree, "ideas:view:tree", "Tree grid", Icon: Layout.IconKind.Grid),
        new(IdeasViewMode.Canvas, "ideas:view:canvas", "Canvas", AsWord: true),
    ];

    private readonly ListScrollController _boardScroll = new() { Mode = ScrollBarMode.Interactive };
    private readonly HashSet<string> _collapsed = [];
    private IdeasBoard _board = IdeasBoard.Empty;
    private float? _splitExtent;
    private float _pageHeight;

    // What the node answered to a verb, kept until its own read of the row says the same; busy verbs are "<verb>:<item or section>".
    private ImmutableHashSet<string> _busy = [];
    private ImmutableDictionary<string, IssueReadiness> _readiness = ImmutableDictionary<string, IssueReadiness>.Empty;
    // Why a milestone press on an item did not end in the node's row holding an answer (a refusal, no reply, a thrown send): the node's own
    // row is the one source for a suggestion, so only what the node never kept is held here, beside the item, until the next press.
    // A failure is held with the answer the item's row held when it failed: a newer answer (from another window) replaces it, so the old failure no longer shows.
    private ImmutableDictionary<string, string> _failed = ImmutableDictionary<string, string>.Empty;
    private ImmutableDictionary<string, DateTimeOffset?> _failedOn = ImmutableDictionary<string, DateTimeOffset?>.Empty;

    private string? FailureOf(BoardItem item) =>
        _failed.TryGetValue(item.Key, out var why) && (!_failedOn.TryGetValue(item.Key, out var on) || on == item.Suggestion?.AnsweredAt) ? why : null;
    private string? _dragging;
    private string? _dropOn;

    /// <summary>The chosen view, kept for the window's life: the list, the default.</summary>
    public IdeasViewMode ViewMode { get; set; } = IdeasViewMode.List;

    /// <summary>
    /// Opens the Chat page about an item, the words that start it in the box for the person to finish: the item's <b>Chat about this</b>.
    /// Null leaves the button off, as a host with no chat has it.
    /// </summary>
    public Action<string>? OnChatAbout { get; set; }

    /// <summary>The label of the button that asks the node whether an item is ready to fly.</summary>
    internal const string ReadyLabel = "Ready?";

    /// <summary>The label of an item's button that asks the node where it belongs.</summary>
    internal const string SuggestLabel = "Suggest milestone";

    /// <summary>The board the last tree was built from.</summary>
    internal IdeasBoard Board => _board;

    /// <summary>The height of the pinned section's pane as the handle left it; null while it has not been dragged (a share of the page).</summary>
    internal float? SplitExtent
    {
        get => _splitExtent;
        set => _splitExtent = value;
    }

    /// <summary>The item being dragged, or null.</summary>
    internal string? Dragging => _dragging;

    private float DefaultSplit => _pageHeight > 0f ? Math.Max(240f, (_pageHeight - TopBar.Height) * 0.5f) : 380f;

    // The item as the page names it: an idea by its id, an issue by its number (with its repo outside the shown one).
    private string Label(BoardItem item) =>
        item.Idea is { } idea ? Name(idea)
        : string.Equals(item.Repo, ShownRepo, StringComparison.OrdinalIgnoreCase) ? $"#{item.Number}" : $"{item.Repo}#{item.Number}";

    // The label of a row as it is drawn: a pinned item is marked, in every view.
    private string Marked(BoardItem item) => item.Pinned ? PinMark + " " + Label(item) : Label(item);

    internal const string PinMark = "★";

    /// <summary>The label of the choice that clears the Priority field.</summary>
    internal const string NoPriorityLabel = PriorityPicker<TSurface>.NoPriorityLabel;

    /// <summary>What a chip for the level says on a row.</summary>
    internal static string PriorityChip(IssuePriority level) => "[" + IssuePriorities.Name(level) + "]";

    private RGBAColor32 PriorityColour(IssuePriority level) => level is IssuePriority.Urgent or IssuePriority.High ? P.Failed : level == IssuePriority.Medium ? P.Body : P.Dim;

    internal const string PinLabel = "Pin";

    internal const string UnpinLabel = "Unpin";

    internal static string ChatAboutText(BoardItem item) => $"About {item.Repo} #{item.Number.ToString(CultureInfo.InvariantCulture)}: {item.Title}\n{item.Url}\n";

    /// <summary>When each readiness answer this view holds itself (a Ready? press) was checked: what a frame watch counts "checked 12s ago" from.</summary>
    internal IReadOnlyList<DateTimeOffset> ToldAt() => [.. _readiness.Values.Select(r => r.CheckedAt)];

    private bool Begin(string busy) => ImmutableInterlocked.Update(ref _busy, set => set.Add(busy));

    private void End(string busy)
    {
        ImmutableInterlocked.Update(ref _busy, set => set.Remove(busy));
        Changed?.Invoke();
    }

    private bool IsBusy(string busy) => _busy.Contains(busy);

    private IssueReadiness? ReadinessOf(BoardItem item) =>
        _readiness.TryGetValue(item.Key, out var told) && (item.Readiness is null || told.CheckedAt >= item.Readiness.CheckedAt) ? told : item.Readiness;

    private static bool Actionable(ItemSuggestion s) => s.Milestone is not null || s.NewMilestone is not null;

    private static bool Actionable(BoardItem item) => item.Suggestion is { } kept && Actionable(kept.Item);

    private static string Where(ItemSuggestion s) => s.Milestone ?? $"new milestone {s.NewMilestone}";

    // ---- Sections ----

    /// <summary>The label of the pill that folds every group, and the one it turns into once they are folded.</summary>
    internal const string CollapseAllLabel = "Collapse all";

    /// <summary>The label of the pill that unfolds every group.</summary>
    internal const string ExpandAllLabel = "Expand all";

    // The sections a fold applies to: those with a mark in the current view (the list pins Unsorted; the canvas folds nothing).
    private List<BoardSection> Collapsible(List<BoardSection> shown) =>
        ViewMode switch
        {
            IdeasViewMode.List => shown,
            IdeasViewMode.Tree => [_board.Unsorted, .. shown],
            _ => [],
        };

    // One pill beside the view switch: Collapse all, which becomes Expand all once every collapsible section is folded.
    private IEnumerable<Layout.Node> FoldAllPill(List<BoardSection> shown)
    {
        var sections = Collapsible(shown);
        if (sections.Count == 0)
        {
            yield break;
        }
        var all = sections.All(s => _collapsed.Contains(s.Key));
        yield return Layout.Builder.Button(all ? ExpandAllLabel : CollapseAllLabel, Layout.ButtonKind.Standard, () =>
        {
            foreach (var section in sections)
            {
                if (all)
                {
                    _collapsed.Remove(section.Key);
                }
                else
                {
                    _collapsed.Add(section.Key);
                }
            }
            Changed?.Invoke();
        }, UiThemes.Current, hit: new HitResult.ButtonHit("ideas:fold-all"));
    }

    // A section's header, then what the node suggested for its items: the new milestones and Accept all. A header that is
    // collapsible shows its mark and folds the section on a press; one that is a target answers a drop (its region is what
    // SectionAt finds). In the list the pinned section is neither; the tree grid has every section both; a canvas column is a
    // target only. Only the list says "Drop to move it into" on a line of its own: a line that comes and goes under the pointer
    // would move the rows below it, so the other views light the header and put an arrow in the mark's place.
    private IEnumerable<Layout.Node> SectionHead(BoardSection section, bool collapsible, bool target, bool hint)
    {
        var dropping = _dropOn == section.Key && _dragging is not null;
        var parts = new List<Layout.Node>();
        var mark = !collapsible ? "" : _collapsed.Contains(section.Key) ? "▸ " : "▾ ";
        var where = section.Kind == BoardSectionKind.Milestone && !string.Equals(section.Repo, ShownRepo, StringComparison.OrdinalIgnoreCase) ? $" · {section.Repo}" : "";
        if (hint)
        {
            parts.Add(Layout.Builder.Text(mark + section.Title, 14f, P.Bright).Selectable().WAuto().HFixed(HeadHeight));
        }
        else
        {
            // Over a section it takes, the mark is an arrow into it and the header is lit. The mark has a slot of its own, of one width
            // whatever it holds: a line of words that came and went, or a mark of another width, would rewrap the header and move the
            // rows under the pointer.
            var slot = dropping && section.Accepts ? "→" : mark.Trim();
            parts.Add(Layout.Builder.Text(slot, 14f, P.Bright, TextAlign.Center).WFixed(MarkWidth).HFixed(HeadHeight));
            parts.Add(Layout.Builder.Text(section.Title, 14f, P.Bright).Selectable().WAuto().HFixed(HeadHeight));
        }
        var facts = new List<string>
        {
            section.Kind switch
            {
                BoardSectionKind.Unsorted => $"{section.Items.Count} noted",
                BoardSectionKind.NoMilestone => $"{section.Items.Count} open",
                _ => $"{section.Open} open · {section.Closed} closed",
            } + where,
        };
        if (section.Milestone?.DueOn is { } due)
        {
            facts.Add("due " + due.ToString("d MMM yyyy", CultureInfo.InvariantCulture));
        }
        parts.Add(Layout.Builder.Text(string.Join(" · ", facts), 12f, P.Dim).Selectable().WAuto().HFixed(HeadHeight));
        if (section.Kind == BoardSectionKind.Milestone && section.Open + section.Closed > 0)
        {
            parts.Add(Layout.Builder.VStack(
                    Layout.Builder.Spacer().HStar(),
                    Layout.Builder.Progress(section.Progress, UiThemes.Neutral(P).Bg, Link).RowH(8f).WithTooltip($"{section.Closed} of {section.Open + section.Closed} closed"),
                    Layout.Builder.Spacer().HStar())
                .WFixed(110f).HFixed(HeadHeight));
        }
        if (Send is not null && section.Kind != BoardSectionKind.Milestone && section.Items.Count > 0)
        {
            var busy = "suggest:" + section.Key;
            parts.Add(IsBusy(busy)
                ? CardsView<TSurface>.Dead("Suggesting…")
                : Layout.Builder.Button("Suggest milestones", Layout.ButtonKind.Standard, () => Run(() => SuggestSectionAsync(section), $"suggest milestones for {section.Title}"), UiThemes.Current, hit: new HitResult.ButtonHit($"ideas:suggest-section:{section.Key}")));
        }
        var head = Layout.Builder.WrapH([.. parts]).WithGap(10f).WithLineGap(4f).WStar().HAuto().Pad(10f, 6f).Bg(dropping ? Lit.Bg : P.PanelBg);
        if (collapsible || target)
        {
            head = head.Clickable(new HitResult.ButtonHit(SectionHit + section.Key), _ =>
            {
                if (!collapsible)
                {
                    return;
                }
                if (!_collapsed.Remove(section.Key))
                {
                    _collapsed.Add(section.Key);
                }
                Changed?.Invoke();
            });
        }
        yield return head;

        if (dropping && section.Accepts && hint)
        {
            yield return WrappedProse.Of($"Drop to move it into {section.Title}", 12f, P.Bright).WStar();
        }
        foreach (var note in SuggestionRows(section))
        {
            yield return note;
        }
    }

    // The new milestones suggested for this section's issues (read from the items' kept suggestions), and Accept all for what is still suggested.
    private IEnumerable<Layout.Node> SuggestionRows(BoardSection section)
    {
        var held = section.Items.Where(Actionable).ToList();
        foreach (var repo in section.Repos)
        {
            var groups = held.Where(i => string.Equals(i.Repo, repo, StringComparison.OrdinalIgnoreCase) && i.Suggestion is { Item.NewMilestone: { Length: > 0 } })
                .GroupBy(i => i.Suggestion?.Item.NewMilestone ?? "", StringComparer.OrdinalIgnoreCase);
            foreach (var group in groups)
            {
                var goal = group.Select(i => i.Suggestion?.NewDescription).FirstOrDefault(d => d is { Length: > 0 });
                var numbers = string.Join(", ", group.Select(i => "#" + i.Number.ToString(CultureInfo.InvariantCulture)));
                yield return WrappedProse.Of($"New milestone “{group.Key}”: {goal} ({numbers})", 12f, P.Body).WStar();
            }
        }
        if (held.Count > 1 && Send is not null)
        {
            var busy = "accept-all:" + section.Key;
            yield return IsBusy(busy)
                ? CardsView<TSurface>.Dead("Accepting…")
                : Layout.Builder.Button($"Accept all ({held.Count})", Layout.ButtonKind.Standard, () => Run(() => AcceptAllAsync(section), $"accept milestones for {section.Title}"), UiThemes.Current, hit: new HitResult.ButtonHit($"ideas:accept-all:{section.Key}"));
        }
    }

    // ---- Items ----

    private Layout.Node BuildItemRow(BoardItem item, BoardSection section, bool compact)
    {
        var idea = item.Idea;
        var parts = new List<Layout.Node> { ItemHead(item, compact) };
        if (idea is not null)
        {
            parts.AddRange(IdeaDesignMark<TSurface>.Links(idea, "ideas:design", P, Link, Tint.Hover, DesignOpener, Send is null ? null : link => Run(() => UnlinkDesignAsync(idea, link.Id), $"unlink {link.Id} from {idea.Id}")));
            parts.AddRange(DesignNotices(idea));
        }
        var meta = string.Join(" · ", new[] { item.Repo.Length > 0 ? item.Repo : null, item.Age.Length > 0 ? $"{item.Age} ago" : null, item.Who.Length > 0 ? $"by {item.Who}" : null }.OfType<string>());
        if (meta.Length > 0)
        {
            parts.Add(Layout.Builder.Text(meta, 11f, P.Dim).Selectable().RowH(16f));
        }
        if (idea is not null && idea.Body.Trim().Length > 0)
        {
            parts.Add(BodyOf(idea).WStar());
        }
        if (idea is not null && idea.Images.Length > 0 && Gallery.Section($"idea:{KeyOf(idea)}", CopiesOf(idea)) is { } images)
        {
            parts.Add(images);
        }
        parts.AddRange(ReadinessRows(item));
        parts.AddRange(SuggestionOf(item));
        parts.Add(Layout.Builder.WrapH([.. Buttons(item, section)]).WithGap(8f).WithLineGap(4f).WStar());
        if (idea is not null && PressLine(idea) is { } pressed)
        {
            parts.Add(pressed);
        }
        if (_open is { } open && (idea ?? (open.Mode == Mode.BreakUp ? RowOf(item) : null)) is { } openOn && open.Key == KeyOf(openOn))
        {
            parts.AddRange(OpenRows(openOn, open.Mode));
        }
        return Layout.Builder.VStack([.. parts]).WithGap(4f).Pad(10f, 8f).Bg(_dragging == item.Key ? P.GhostBg : P.RowAltBg).WStar().HAuto();
    }

    // The handle to drag it by, its id, its title and, once a flight flies it, the flight's code as a link.
    // A compact head (a canvas card, in a column too narrow to share a line with the id) has its title on a line of its own under them.
    private Layout.Node ItemHead(BoardItem item, bool compact = false)
    {
        var parts = new List<Layout.Node>();
        if (Grip(item) is { } grip)
        {
            parts.Add(grip);
        }
        parts.Add(Layout.Builder.Text(Marked(item), 13f, Link).Selectable().WAuto());
        if (item.Priority is { } level)
        {
            parts.Add(Layout.Builder.Text(PriorityChip(level), 12f, PriorityColour(level)).Selectable().WAuto().WithTooltip("The issue's Priority field on GitHub"));
        }
        if (item.Idea is { } marked && IdeaDesignMark<TSurface>.Chip(marked, "ideas:design", P, Link, Tint.Hover, DesignOpener, designs: false) is { } mark)
        {
            parts.Add(mark);
        }
        if (!compact)
        {
            parts.Add(WrappedProse.Of(item.Title, 15f, P.Bright));
        }
        if (FlightCodeOf(item) is { } flight)
        {
            parts.Add(Layout.Builder.Text(flight, 12f, Link).BgHover(Tint.Hover)
                .Follows(new HitResult.ButtonHit($"ideas:flight:{item.Key}"), _ => OnFlight?.Invoke(flight)).Pad(4f, 0f).WAuto().WithTooltip($"Open the flight {flight}"));
        }
        var line = Layout.Builder.HStack([.. parts]).WithGap(10f).WStar().HAuto();
        return compact ? Layout.Builder.VStack(line, WrappedProse.Of(item.Title, 15f, P.Bright)).WithGap(2f).WStar().HAuto() : line;
    }

    // The handle an item is dragged by, in every view; none where nothing can be moved (a read-only window, or no milestone to drop on).
    private bool GripShown => Send is not null && _board.Rest.Any(s => s.Accepts);

    private Layout.Node? Grip(BoardItem item, string hit = "ideas:drag:") =>
        GripShown
            ? Layout.Builder.Text("≡", 15f, P.Dim, TextAlign.Center).Pad(4f, 0f).WAuto().BgHover(Tint.Hover)
                .WithTooltip("Drag onto a milestone to move it there")
                .Pressable(new HitResult.ButtonHit(hit + item.Key), press => BeginDrag(item, press), CursorKind.Move)
            : null;

    // An issue as the row the open actions work on: only Break up is opened on one.
    private static IdeaRow RowOf(BoardItem item) =>
        item.Idea ?? new IdeaRow { Id = IdeaIds.Id(item.Number), Repo = item.Repo, Title = item.Title, Body = item.Body, State = IdeaState.Noted, UpdatedAt = item.UpdatedAt, Url = item.Url };

    private IEnumerable<Layout.Node> Buttons(BoardItem item, BoardSection? section = null)
    {
        var idea = item.Idea;
        var flown = FlightCodeOf(item) is not null;
        var ready = !flown && ReadinessOf(item) is { Ready: true };
        if (OnChatAbout is not null)
        {
            // Read when pressed, not captured: a kept row outlives the delegate the host gave at the frame it was built.
            yield return Layout.Builder.Button(CardsView<TSurface>.ChatAboutLabel, Layout.ButtonKind.Standard, () => OnChatAbout?.Invoke(ChatAboutText(item)), UiThemes.Current, hit: new HitResult.ButtonHit($"ideas:chat:{item.Key}"));
        }
        if (idea is not null)
        {
            if (!flown)
            {
                yield return ActionPill(ready ? "Plan flight" : "Plan", idea, Mode.Plan);
            }
            yield return ActionPill("Drop", idea, Mode.Drop);
            yield return ActionPill("Edit", idea, Mode.Edit);
            yield return ActionPill("Tidy", idea, Mode.Tidy);
            if (!flown)
            {
                yield return ActionPill("Break up", idea, Mode.BreakUp);
            }
        }
        else if (!flown && Send is not null)
        {
            yield return IsBusy("flight:" + item.Key)
                ? CardsView<TSurface>.Dead("Making flight…")
                : Layout.Builder.Button(MakeFlightLabel, Layout.ButtonKind.Standard, () => Run(() => MakeFlightAsync(item), $"make a flight of {Label(item)}"), UiThemes.Current, hit: new HitResult.ButtonHit($"ideas:make-flight:{item.Key}"));
        }
        if (Send is not null)
        {
            // An item already in a real milestone has its place; only an idea or an issue with no milestone is asked about.
            if ((section ?? _board.SectionOf(item.Key)) is not { Kind: BoardSectionKind.Milestone })
            {
                // The node's own mark says Claude is working on it; between the click and that mark, the press's own working state.
                yield return item.Suggesting is not null || IsBusy("suggest:" + item.Key)
                    ? CardsView<TSurface>.Dead("Suggesting…")
                    : Layout.Builder.Button(SuggestLabel, Layout.ButtonKind.Standard, () => Run(() => SuggestAsync(item), $"suggest a milestone for {Label(item)}"), UiThemes.Current, hit: new HitResult.ButtonHit($"ideas:suggest:{item.Key}"));
            }
            yield return IsBusy("pin:" + item.Key)
                ? CardsView<TSurface>.Dead(item.Pinned ? "Unpinning…" : "Pinning…")
                : Layout.Builder.Button(item.Pinned ? UnpinLabel : PinLabel, Layout.ButtonKind.Standard, () => Run(() => PinAsync(item), $"{(item.Pinned ? "unpin" : "pin")} {Label(item)}"), UiThemes.Current, hit: new HitResult.ButtonHit($"ideas:pin:{item.Key}"));
            if (idea is not null)
            {
                yield return ActionPill(LinkedThing.LinkDesignLabel, idea, Mode.LinkDesign);
                yield return IdeaDesignMark<TSurface>.Button(idea, $"ideas:design-mark:{item.Key}", IsBusy("design-mark:" + item.Key), () => Run(() => MarkDesignAsync(item, idea), $"{(idea.NeedsDesign ? "unmark" : "mark")} {Label(item)} for design"), Layout.ButtonKind.Standard);
            }
            foreach (var node in PriorityPicker<TSurface>.Nodes(item.Priority, _priorityOpen.Contains(item.Key), IsBusy("priority:" + item.Key), "ideas", item.Key, () => { TogglePriority(item.Key); },
                chosen => Run(() => PriorityAsync(item, chosen), $"set the priority of {Label(item)}")))
            {
                yield return node;
            }
            if (!flown)
            {
                yield return IsBusy("ready:" + item.Key)
                    ? CardsView<TSurface>.Dead("Checking…")
                    : Layout.Builder.Button(ReadyLabel, Layout.ButtonKind.Standard, () => Run(() => CheckReadyAsync(item), $"check {Label(item)}"), UiThemes.Current, hit: new HitResult.ButtonHit($"ideas:ready:{item.Key}"));
            }
        }
        if (idea is not null)
        {
            yield return ActionPill("Move to repo…", idea, Mode.Move);
            yield return OpenPill(idea);
        }
        else
        {
            if (!flown)
            {
                yield return ActionPill("Break up", RowOf(item), Mode.BreakUp);
            }
            yield return Layout.Builder.Button("Open on GitHub ↗", Layout.ButtonKind.Standard, () => { if (item.Url.Length > 0) { OnOpen?.Invoke(item.Url); } }, UiThemes.Current, hit: new HitResult.ButtonHit($"ideas:open:{item.Key}"));
        }
    }

    // What the node found when it was asked whether the item can fly as a flight: ✓ or ✗ in words, when, and its reasons.
    private IEnumerable<Layout.Node> ReadinessRows(BoardItem item)
    {
        if (IsBusy("ready:" + item.Key))
        {
            yield return Layout.Builder.Text("● checking whether it is ready to fly…", 12f, P.Held).Selectable().RowH(18f);
        }
        if (ReadinessOf(item) is not { } readiness)
        {
            yield break;
        }
        var age = _screen.AsOf == default ? "" : IdeaIds.Age(readiness.CheckedAt, _screen.AsOf);
        yield return Layout.Builder.HStack(
                Layout.Builder.Text(readiness.Ready ? "✓ ready" : "✗ not ready", 12f, readiness.Ready ? P.Flying : P.Failed).Selectable().WAuto(),
                Layout.Builder.Text(age.Length > 0 ? $"checked {age} ago" : "checked", 11f, P.Dim).Selectable().WAuto())
            .WithGap(8f).RowH(18f);
        foreach (var reason in readiness.Reasons)
        {
            yield return WrappedProse.Of("• " + reason, 12f, P.Body).WStar();
        }
    }

    /// <summary>
    /// The tint of the block a suggestion is drawn in and the ink its words are in, from the palette on: the row's colour leaned toward the link
    /// colour, with the body colour on it; where that cannot reach 4.5:1 (the night palette's dim red body ink) the lean is lessened and a brighter
    /// ink of the palette taken, so the words read in both palettes.
    /// </summary>
    internal static (RGBAColor32 Tint, RGBAColor32 Ink) SuggestionColours(Palette p)
    {
        var best = (Tint: p.RowAltBg, Ink: p.Body, Ratio: 0.0);
        foreach (var lean in new[] { 0.16, 0.10, 0.05, 0.02 })
        {
            var tint = Contrast.Mix(p.RowAltBg, p.Link, lean);
            foreach (var ink in new[] { p.Body, p.Bright, p.Held, p.Failed })
            {
                var ratio = Contrast.Ratio(ink, tint);
                if (ratio >= 4.5)
                {
                    return (tint, ink);
                }
                if (ratio > best.Ratio)
                {
                    best = (tint, ink, ratio);
                }
            }
        }
        return (best.Tint, best.Ink);
    }

    /// <summary>What the block says of a kept suggestion: where, why and which node answered, or why there is none.</summary>
    internal static string SuggestionText(IssueSuggestion kept)
    {
        var by = kept.Node is { Length: > 0 } node ? " by " + node : "";
        if (!Actionable(kept.Item))
        {
            return $"No milestone suggested{by}: {(kept.Item.Note is { Length: > 0 } note ? note : "none fits")}";
        }
        return $"Suggested{by}: {Where(kept.Item)}" + (kept.Item.Reason.Length > 0 ? $" ({kept.Item.Reason})" : "");
    }

    // The node's suggestion for the item, from its row: where it would go and why, with Accept and decline, or why it has none (decline
    // dismisses it); or, when no answer was kept, why the press failed. Always in one block of body text on a tinted panel.
    private IEnumerable<Layout.Node> SuggestionOf(BoardItem item)
    {
        if (item.Suggesting is not null)
        {
            yield break;
        }
        if (item.Suggestion is not { } kept)
        {
            if (FailureOf(item) is { } why && !IsBusy("suggest:" + item.Key))
            {
                yield return Block(WrappedProse.Of($"Failed: {why}", 13f, SuggestionColours(P).Ink).WStar());
            }
            yield break;
        }
        var parts = new List<Layout.Node> { WrappedProse.Of(SuggestionText(kept), 13f, SuggestionColours(P).Ink).WStar() };
        if (FailureOf(item) is { } failed && !IsBusy("accept:" + item.Key) && !IsBusy("decline:" + item.Key))
        {
            parts.Add(WrappedProse.Of($"Failed: {failed}", 13f, SuggestionColours(P).Ink).WStar());
        }
        if (Send is not null)
        {
            var buttons = new List<Layout.Node>();
            if (Actionable(kept.Item))
            {
                var accepting = "accept:" + item.Key;
                buttons.Add(IsBusy(accepting)
                    ? CardsView<TSurface>.Dead("Accepting…")
                    : Layout.Builder.Button("Accept", Layout.ButtonKind.Standard, () => Run(() => AcceptAsync(item), $"accept {Where(kept.Item)} for {Label(item)}"), UiThemes.Current, hit: new HitResult.ButtonHit($"ideas:accept:{item.Key}")));
            }
            buttons.Add(IsBusy("decline:" + item.Key)
                ? CardsView<TSurface>.Dead("Declining…")
                : Layout.Builder.Button("✗", Layout.ButtonKind.Standard, () => Run(() => DeclineAsync(item), $"decline the suggestion for {Label(item)}"), UiThemes.Current, hit: new HitResult.ButtonHit($"ideas:reject:{item.Key}")).WithTooltip("Decline this suggestion"));
            parts.Add(Layout.Builder.WrapH([.. buttons]).WithGap(8f).WStar());
        }
        yield return Block([.. parts]);
    }

    private Layout.Node Block(params Layout.Node[] parts) =>
        Layout.Builder.VStack(parts).WithGap(6f).Pad(8f, 6f).Bg(SuggestionColours(P).Tint).WStar().HAuto();

    // ---- Verbs ----

    /// <summary>Asks the node whether the item is ready to fly; its answer is shown on the row, and a press again while it runs sends nothing.</summary>
    internal async Task CheckReadyAsync(BoardItem item)
    {
        var busy = "ready:" + item.Key;
        if (Send is null || !Begin(busy))
        {
            return;
        }
        Changed?.Invoke();
        try
        {
            var reply = await RunAsync(Verbs.CheckReady, item.Target, []);
            if (reply is null)
            {
                return;
            }
            if (!reply.Ok)
            {
                Say($"{Label(item)} not checked: {reply.Error}", refusal: true);
            }
            else if (reply.Readiness is { Readiness: { } readiness })
            {
                ImmutableInterlocked.Update(ref _readiness, told => told.SetItem(item.Key, readiness));
            }
            else
            {
                Say(reply.Readiness?.Note ?? $"{Label(item)} was not checked", refusal: true);
            }
        }
        finally
        {
            End(busy);
        }
    }
}
