using System.Globalization;
using DIR.Lib;
using Pilot.Contracts;

namespace Pilot.Ui;

// The Ideas page's layout: the list, its rows and header, the selection copy and the keys.
internal sealed partial class IdeasView<TSurface>
{
    /// <summary>
    /// An idea sent to be noted whose answer has not come back: in the list at once, at the top, its words as typed and "ideating…"
    /// where an id goes, until the node has chosen its repo and filed it, when the read brings its real row (the owner, 2026-10-29).
    /// </summary>
    private Layout.Node Ideating(string text)
    {
        var lines = text.ReplaceLineEndings("\n").Split('\n', 2);
        var parts = new List<Layout.Node>
        {
            Layout.Builder.HStack(
                Layout.Builder.Text("ideating…", 13f, P.Held).Selectable().WithTooltip("Claude is choosing its repo and the node is filing it in that repo's Ideas milestone").WAuto(),
                WrappedProse.Of(lines[0], 14f, P.Bright).WStar()).WithGap(10f).WStar(),
        };
        if (lines.Length > 1 && lines[1].Trim().Length > 0)
        {
            parts.Add(WrappedProse.Of(lines[1].Trim(), 13f, P.Dim).WStar());
        }
        return Layout.Builder.VStack([.. parts]).WithGap(4f).Pad(10f, 8f).Bg(P.RowAltBg).WStar().HAuto();
    }

    /// <summary>Puts text on the clipboard: Ctrl+C on selected text. Null where the host has no clipboard, and the page then selects nothing.</summary>
    public Action<string>? CopyText { get; set; }

    internal override Action<string>? SelectionCopy => CopyText;

    protected override RectF32 SelectionViewport => _scroll.Viewport;

    internal override bool SelectionBlocked => base.SelectionBlocked || About is { IsOpen: true };

    public void Render(IdeasScreen screen, RectF32 bounds)
    {
        UsePalette(Night);
        BeginFrame();
        _pageHeight = bounds.Height;
        PageWidth = Scale.ToDesignX(bounds.Width);
        var start = System.Diagnostics.Stopwatch.GetTimestamp();
        // Only the List view fills panes: a stale ask from it must not outlive a switch to another view.
        _upperFill.Pending = _lowerFill.Pending = false;
        DeferRows = FillFirstFrame;
        if (ViewMode != IdeasViewMode.List)
        {
            // The kept List rows are let go in another view (EndFrame), so a return is a first frame: build to the reach, not every row at once.
            ResetFill();
        }
        Layout.Node tree;
        try
        {
            tree = Tree(screen);
        }
        finally
        {
            DeferRows = false;
        }
        var built = System.Diagnostics.Stopwatch.GetTimestamp();
        RenderLayout(tree, bounds, drawFill: Gallery.DrawFill);
        LastTreeBuild = System.Diagnostics.Stopwatch.GetElapsedTime(start, built);
        LastLayout = System.Diagnostics.Stopwatch.GetElapsedTime(built);
        // A pane with nodes left asks for one more frame to build another batch; with none left, nothing is asked.
        if (FillPending)
        {
            Changed?.Invoke();
        }
    }

    /// <summary>What the last <see cref="Render"/> spent building the tree, and then on laying it out and drawing it (the timing test splits a frame by them, #1406).</summary>
    internal TimeSpan LastTreeBuild { get; private set; }

    internal TimeSpan LastLayout { get; private set; }

    // The ordered ideas and the board are a function of the screen alone, and the tree is built on every frame (a hover, a scroll): kept for the
    // screen they were built from, by reference, so a frame of the same screen reads them back instead of ordering and grouping 300 issues again (#1406).
    private IdeasScreen? _builtFrom;
    private List<IdeaRow> _builtIdeas = [];
    private IdeasBoard _builtBoard = IdeasBoard.Empty;

    /// <summary>How many times the board was built from a screen: a frame of the screen already built does not add one.</summary>
    internal int BoardBuilds { get; private set; }

    private (List<IdeaRow> Ideas, IdeasBoard Board) BoardOf(IdeasScreen screen)
    {
        if (!ReferenceEquals(_builtFrom, screen))
        {
            var start = System.Diagnostics.Stopwatch.GetTimestamp();
            _builtIdeas = [.. IdeaIds.Order(screen.Ideas)];
            _builtBoard = IdeasBoard.Build(screen);
            _builtFrom = screen;
            BoardBuilds++;
            LastBoardBuild = System.Diagnostics.Stopwatch.GetElapsedTime(start);
        }
        return (_builtIdeas, _builtBoard);
    }

    /// <summary>The page as a tree: what <see cref="Render"/> paints, and what a test arranges.</summary>
    internal Layout.Node Tree(IdeasScreen screen)
    {
        screen = WithHeld(screen);
        _screen = screen;
        var marked = false;
        while (System.Collections.Immutable.ImmutableInterlocked.TryDequeue(ref _markers, out var marker))
        {
            marker.Editor.InsertText(marker.Marker);
            marked = true;
        }
        if (marked)
        {
            Changed?.Invoke();
        }
        NoteInput.OnCommit = _ => NoteAsync();
        NoteInput.Placeholder = "Note an idea: the first line is its title";
        EditInput.OnCommit = text => CommitEditAsync(text);
        EditInput.OnCancel = Close;
        NoteInput.OnKeyOverride = key => key == TextInputKey.Paste && PasteImage(NoteInput);
        EditInput.OnKeyOverride = key => key == TextInputKey.Paste && PasteImage(EditInput);
        RowInput.OnCommit = text => CommitRowAsync(text);
        RowInput.OnCancel = Close;
        // A page switched away from while an action was open leaves nothing behind it, and a gone idea closes its action.
        if (_open is { } open && !screen.Ideas.Any(i => KeyOf(i) == open.Key))
        {
            _open = null;
            _proposal = null;
            _choices = null;
        }

        var (ideas, board) = BoardOf(screen);
        _board = board;
        if (_showIdea is { } wanted)
        {
            _showIdea = null;
            _selected = board.Sections.SelectMany(s => s.Items).FirstOrDefault(i => i.Idea?.Qualified == wanted)?.Key;
        }
        // The selected row is one the board still holds: one the node's read moved away or closed is no longer selected.
        if (_selected is { } picked && board.Find(picked) is null)
        {
            _selected = null;
        }
        var noted = board.Unsorted.Items;
        var folded = ideas.Where(i => i.State != IdeaState.Noted).ToList();
        var planned = folded.Count(i => i.State == IdeaState.Planned);
        var dropped = folded.Count - planned;
        var counts = $"{noted.Count} noted · {planned} planned · {dropped} dropped";
        var shown = board.Rest.Where(s => s.Kind != BoardSectionKind.NoMilestone || s.Items.Count > 0 || board.Rest.Count() > 1).ToList();
        if (OnlyNeedsDesign || OnlyHasDesign)
        {
            // The filters leave the ideas marked as needing a design, or those that have one, in the pinned section, and nothing else.
            board = _board = OnlyNeedsDesign ? board.OnlyNeedingDesign() : board.OnlyWithDesign();
            noted = board.Unsorted.Items;
            shown = [];
            folded = [];
        }
        // Ideas are this window's node's own, so no node pills: one would only leave the page on this node.
        var top = TopBar.Build(new PageHeader(TopBar.ThisNodeTitle(Nodes, "ideas"))
        {
            Counts = counts,
            Buttons = [DesignFilterPill(), HasDesignFilterPill(), .. FoldAllPill(shown), ViewSwitch.Build(ViewChoices, ViewMode, mode =>
            {
                ViewMode = mode;
                Changed?.Invoke();
            }, P)],
            Source = Send is null ? "not live" : screen.AsOf == default ? screen.Source : PageHeader.SourceLine(screen.Source, screen.AsOf),
        }, new TopBarParts(null, null, Autopilot, About, Night));

        // What every view starts with: the box that notes an idea, what was said, the questions the node asked.
        var head = new List<Layout.Node>();
        if (Send is not null)
        {
            head.Add(Layout.Builder.TextEditor(NoteInput, 14f, colors: InputColors, focusOnOpen: true).WStar());
            // The box takes the next idea while one is noted: each goes on its own, and shows in the list below until the node files it.
            var working = Working && _noting.IsEmpty;
            var hint = Hint(NoteInput, working ? "● working…" : "Ctrl+Enter notes it · Enter starts a line · Claude picks the repo" + (Upload is null ? "" : " · Ctrl+V pastes an image"), out var hintColor);
            head.Add(Layout.Builder.Text(hint, 11f, working && hintColor == P.Dim ? P.Held : hintColor).Selectable().RowH(16f));
        }
        if (_said.Length > 0)
        {
            head.Add(WrappedProse.Of(_said, 13f, _saidRefusal ? P.Failed : P.Body).Pad(0f, 2f));
        }
        foreach (var ask in screen.Asks.Where(IdeasScreen.IsAsk))
        {
            head.Add(Ask(ask));
        }
        var ideating = Volatile.Read(ref _noting);
        var empty = OnlyHasDesign && noted.Count == 0 ? WrappedProse.Of("No idea has a design. Link one with Link a design.", 13f, P.Dim).Pad(0f, 8f)
            : OnlyNeedsDesign && noted.Count == 0 ? WrappedProse.Of("No idea needs a design. Mark one with Mark for design.", 13f, P.Dim).Pad(0f, 8f)
            // Before the node's snapshot no idea is read yet, not none (#518).
            : !screen.Read && noted.Count == 0 && ideating.IsEmpty ? WrappedProse.Of(EmptyState.Line(false, screen.Source, ""), 13f, P.Dim).Pad(0f, 8f)
            : UnsortedEmpty(ideas.Count, noted.Count, !ideating.IsEmpty);

        Layout.Node body;
        switch (ViewMode)
        {
            case IdeasViewMode.Canvas:
                body = CanvasBody(head, ideating, empty, shown, folded);
                break;
            case IdeasViewMode.Tree:
                body = TreeBody(head, ideating, empty, shown, folded);
                break;
            default:
                body = ListBody(head, ideating, empty, shown, folded);
                break;
        }
        var whole = Layout.Builder.VStack(top, body.HStar()).Bg(P.Ground).Stretch();
        whole = WithPageSelection(whole);
        // Once a frame, whichever view built it: a row not asked for in it is let go.
        _keptItems.EndFrame();
        _keptTree.EndFrame();
        return About?.Over(whole, NightOrNull) ?? whole;
    }

    // The filter beside the view switch: a click shows only the ideas marked as needing a design, and a click again shows all.
    private Layout.Node DesignFilterPill() =>
        Layout.Builder.Chip(IdeaDesignMark<TSurface>.FilterLabel, OnlyNeedsDesign, _ =>
        {
            OnlyNeedsDesign = !OnlyNeedsDesign;
            OnlyHasDesign = false;
            Changed?.Invoke();
        }, UiThemes.Current, hit: new HitResult.ButtonHit("ideas:filter-design"));

    // Beside it, the filter of #1185: only the ideas that have a design. One filter at a time, so a pressed pill is always what is shown.
    private Layout.Node HasDesignFilterPill() =>
        Layout.Builder.Chip(LinkedThing.HasDesignFilterLabel, OnlyHasDesign, _ =>
        {
            OnlyHasDesign = !OnlyHasDesign;
            OnlyNeedsDesign = false;
            Changed?.Invoke();
        }, UiThemes.Current, hit: new HitResult.ButtonHit("ideas:filter-has-design"));

    // What the pinned section says while it holds nothing, or null once it holds something.
    private Layout.Node? UnsortedEmpty(int ideas, int noted, bool ideating) =>
        noted > 0 || ideating
            ? null
            : WrappedProse.Of(ideas == 0
                ? "No ideas yet. Note one above: an idea is an issue in its repo's Ideas milestone, with an id like I381."
                : "Nothing is waiting: every idea is planned or dropped.", 13f, P.Dim).Pad(0f, 8f);

    private Layout.Node FoldedPill(int count) =>
        Layout.Builder.Button($"{(ShowFolded ? "▾" : "▸")} Planned and dropped ({count})", Layout.ButtonKind.Standard, () =>
        {
            ShowFolded = !ShowFolded;
            Changed?.Invoke();
        }, UiThemes.Current, hit: new HitResult.ButtonHit("ideas:folded"));

    // The planned and dropped ideas, folded below every view: the pill that opens them, and them once it has.
    private IEnumerable<Layout.Node> FoldedRows(List<IdeaRow> folded)
    {
        if (folded.Count == 0)
        {
            yield break;
        }
        yield return FoldedPill(folded.Count);
        if (ShowFolded)
        {
            foreach (var idea in folded)
            {
                yield return Folded(idea);
            }
        }
    }

    // The list: the pinned section over a handle, under it No milestone and every milestone, then the planned and dropped.
    private Layout.Node ListBody(List<Layout.Node> head, System.Collections.Immutable.ImmutableList<string> ideating, Layout.Node? empty, List<BoardSection> shown, List<IdeaRow> folded)
    {
        var board = _board;
        var lead = new List<Layout.Node>(head);
        lead.AddRange(SectionHead(board.Unsorted, collapsible: false, target: false, hint: true));
        lead.AddRange(ideating.Reverse().Select(Ideating));
        if (empty is not null)
        {
            lead.Add(empty);
        }
        var above = board.Unsorted.Items.Select(item => (Func<IEnumerable<Layout.Node>>)(() => [ItemRow(item, board.Unsorted, ListRows)])).ToList();

        // Under the handle: No milestone, then every milestone, then the planned and dropped.
        var under = new List<Func<IEnumerable<Layout.Node>>>();
        foreach (var section in shown)
        {
            under.Add(() => SectionHead(section, collapsible: true, target: true, hint: true));
            if (!_collapsed.Contains(section.Key))
            {
                under.AddRange(section.Items.Select(item => (Func<IEnumerable<Layout.Node>>)(() => [ItemRow(item, section, ListRows)])));
            }
        }
        if (folded.Count > 0)
        {
            // The pill that opens the planned and dropped, then each of them once it has: a unit each, like an item row.
            under.Add(() => [FoldedPill(folded.Count)]);
            if (ShowFolded)
            {
                under.AddRange(folded.Select(idea => (Func<IEnumerable<Layout.Node>>)(() => [Folded(idea)])));
            }
        }
        var rows = Fill(lead, above, _upperFill, _scroll);
        var below = Fill([], under, _lowerFill, _boardScroll);

        var first = Pane(rows, _scroll);
        var second = below.Count == 0 ? null : Pane(below, _boardScroll);
        LastPanes = (first, second);
        return second is null
            ? first
            : Layout.Builder.Split(first, second, resize =>
            {
                _splitExtent = resize.FirstExtent;
                Changed?.Invoke();
            }, Layout.Axis.Vertical, _splitExtent ?? DefaultSplit, SplitThickness, SplitGrab, new HitResult.ButtonHit(SplitHit), P.Faint).Stretch();
    }

    // One of the two panes: its rows, scrolled by its own controller, inside the page's gutters. The gutters are the scrolled stack's own
    // padding (as in the flight page), so the scrollbar column the stack reserves is already padding and the rows keep the width they were
    // measured at. The scrollbar sits at the page's edge.
    private Layout.Node Pane(List<Layout.Node> rows, ListScrollController scroll) =>
        Layout.Builder.VStack(Layout.Builder.VStack([.. rows]).WithGap(RowGap).WithScroll(scroll).Pad(Gutter, 0f).Stretch().HStar()).Pad(0f, 8f).Stretch();

    private async Task CommitRowAsync(string text)
    {
        if (_open is not { } open || _screen.Ideas.FirstOrDefault(i => KeyOf(i) == open.Key) is not { } idea)
        {
            return;
        }
        switch (open.Mode)
        {
            case Mode.Plan:
                await PlanChosenAsync(idea);
                break;
            case Mode.Drop:
                await DropAsync(idea, text);
                break;
        }
    }

    private async Task CommitEditAsync(string text)
    {
        if (_open is not { Mode: Mode.Edit } open || _screen.Ideas.FirstOrDefault(i => KeyOf(i) == open.Key) is not { } idea)
        {
            return;
        }
        var lines = text.ReplaceLineEndings("\n").Split('\n', 2);
        var body = lines.Length > 1 ? lines[1].Trim('\n') : "";
        await EditAsync(idea, lines[0], body, _editFrom is { } from ? DateTimeOffset.Parse(from, CultureInfo.InvariantCulture) : null);
    }

    private readonly ChoiceList _askLists = new();

    /// <summary>Whether the page is drawn in a terminal's cells, where its question's rows have no edge (<see cref="ChoiceList.Cells"/>).</summary>
    public bool Cells { get => _askLists.Cells; set => _askLists.Cells = value; }

    // A question the node asked, with its choices as buttons: the first is the node's default, lit.
    private Layout.Node Ask(CardRow card)
    {
        var parts = new List<Layout.Node>
        {
            Layout.Builder.Text(card.Kind == CardKinds.IdeaRepo ? "Where does it belong?" : "Two versions of an idea", 11f, P.Dim).Selectable().WStar(),
            WrappedProse.Of(card.Title, 14f, P.Bright),
        };
        if (!string.IsNullOrWhiteSpace(card.Detail))
        {
            // Both versions, as the node wrote them, one paragraph each line, whole.
            parts.Add(Layout.Builder.VStack([.. card.Detail.ReplaceLineEndings("\n").Split('\n').Select(l => l.Length == 0 ? Layout.Builder.Spacer().RowH(6f) : WrappedProse.Of(l, 12f, P.Body))]).WithGap(2f).WStar());
        }
        if (ChoiceListRule.IsList(card))
        {
            // The shared choice list (no second copy of a radio row): a click picks, the one action sends.
            var keys = ChoiceList.KeysOf(card);
            _askLists.Changed = () => Changed?.Invoke();
            var rows = card.Choices.Select((c, i) => new ListRow(keys[i], c.Label, ChoiceListRule.ExplanationOf(c) is { Length: > 0 } says ? says : null, null, c.Recommended || i == 0, ListRowKind.Option));
            parts.Add(_askLists.Build(new ChoiceListSpec(card.Id, $"ideas:ask:{card.Id}", [new ListGroup("c", null, ChoiceList.Ordered(rows))])
            {
                Ground = P.PanelBg,
                Button = (picks, label, press) => Layout.Builder.Button(label, Layout.ButtonKind.Standard, press, UiThemes.Current, hit: new HitResult.ButtonHit($"ideas:ask:{card.Id}:{Array.IndexOf(keys, picks[0].Key) + 1}")),
                Send = picks => OnAnswer?.Invoke(card, Array.IndexOf(keys, picks[0].Key) + 1),
            }));
        }
        else
        {
            // Each with what it does under it, on a row of its own, as on the cards panel.
            parts.Add(Layout.Builder.VStack([.. card.Choices.Select((choice, i) => ChoiceList.Explained(
                    Layout.Builder.Button(choice.Label, Layout.ButtonKind.Standard, () => OnAnswer?.Invoke(card, i + 1), UiThemes.Current, hit: new HitResult.ButtonHit($"ideas:ask:{card.Id}:{i + 1}")), choice, P.PanelBg))])
                .WithGap(8f).WStar());
        }
        return Layout.Builder.HStack(
                Layout.Builder.Spacer().Bg(P.Held).WFixed(3f).HStar(),
                Layout.Builder.VStack([.. parts]).WithGap(6f).WStar())
            .WithGap(8f).Pad(8f, 6f).Bg(P.PanelBg).WStar().HAuto();
    }

    private Layout.Node Header(IdeaRow idea) =>
        Layout.Builder.HStack(
                Layout.Builder.Text(Name(idea), 13f, Link).Selectable().WAuto(),
                WrappedProse.Of(idea.Title, 15f, P.Bright))
            .WithGap(10f).WStar().HAuto();

    private string Meta(IdeaRow idea)
    {
        // The repo first, always: the id alone does not say where the idea was filed (the owner, 2026-10-29).
        var parts = new[] { idea.Repo.Length > 0 ? idea.Repo : null, idea.Age.Length > 0 ? $"{idea.Age} ago" : null, idea.Origin.Length > 0 ? $"by {idea.Origin}" : null };
        return string.Join(" · ", parts.OfType<string>());
    }

    // The idea's body as Markdown, parsed once for what it says and the colours it is drawn in: the tree is rebuilt every frame.
    private Layout.Node BodyOf(IdeaRow idea)
    {
        var key = (KeyOf(idea), idea.Body, Palette.GenerationOf(Palette.Current));
        if (!_markdown.TryGetValue(key, out var document))
        {
            var start = System.Diagnostics.Stopwatch.GetTimestamp();
            _markdown[key] = document = SelectableTree.Of(Layout.Builder.Markdown(Soften(WithoutImages(idea.Body)), Style with { OnLink = OnOpen is null ? null : (url => OnOpen(url)) }), breakLongWords: true);
            BodyParses++;
            BodyParseTime += System.Diagnostics.Stopwatch.GetElapsedTime(start);
        }
        return document;
    }

    // The images are shown as thumbnails under the body, so their Markdown is not shown as text as well.
    private static string WithoutImages(string body)
    {
        var spans = IdeaImages.Spans(body);
        if (spans.Length == 0)
        {
            return body;
        }
        var text = new System.Text.StringBuilder(body);
        foreach (var span in spans.OrderByDescending(s => s.At))
        {
            text.Remove(span.At, span.Length);
        }
        return text.ToString().Trim();
    }

    // The idea's images as the gallery shows them: the copy the node serves by id, or, for a link out, only its extension.
    private static IReadOnlyList<AttachmentRef> CopiesOf(IdeaRow idea) =>
    [
        .. idea.Images.Select(image =>
        {
            var title = image.Alt.Length > 0 ? image.Alt : "image";
            if (IdeaImages.CopyOf(image.Url) is { } copy)
            {
                // A picture attached on GitHub: its link names no extension.
                return new AttachmentRef(copy.Id, title, copy.Ext.Length > 0 ? copy.Ext : "img", null);
            }
            var ext = Path.GetExtension(image.Url.Split('?', '#')[0]).TrimStart('.').ToLowerInvariant();
            return new AttachmentRef("", title, ext.Length > 0 ? ext : "img", null);
        }),
    ];

    // A word this long may not fit a narrow line and Markdown does not break one (a bare URL, a path): it is broken after its
    // separators (and a piece with none at its humps) with a space, as WrappedProse breaks the other pages' long words. Code (fenced or in backticks) and links are left whole,
    // and no space goes beside a ~, so a struck-through run (~~word~~) keeps its markup; a table row's cells still break after their |.
    // Chinese and Japanese are left whole too, since a space would show in them: Markdown breaks those itself, and the tree's own cut what else is left whole here.
    private const int LongWord = 24;

    internal static string Soften(string markdown)
    {
        var fenced = false;
        return string.Join("\n", markdown.ReplaceLineEndings("\n").Split('\n').Select(line =>
        {
            if (line.TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                fenced = !fenced;
                return line;
            }
            return fenced ? line : string.Join(' ', line.Split(' ').Select(Break));
        }));

        static string Break(string word)
        {
            if (word.Length < LongWord || UnspacedText.In(word) || word.Contains('`') || word.Contains("](", StringComparison.Ordinal) || word.StartsWith('<')
                || word.All(c => c is '-' or '=' or '_' or '*'))
            {
                return word;
            }
            // After its separators, and a piece still past a line (an identifier with none) at its humps, as WrappedProse breaks it. A space
            // beside a ~ would part a strikethrough's ~~ from its text, which ends the strikethrough, so the pieces either side of one run on.
            var pieces = WrappedProse.Break(word).ToArray();
            return string.Concat(pieces.Select((piece, i) => i > 0 && !pieces[i - 1].EndsWith('~') && !piece.StartsWith('~') ? " " + piece : piece));
        }
    }

    private Layout.Node ActionPill(string label, IdeaRow idea, Mode mode) =>
        Layout.Builder.Chip(label, _open is { } o && o.Key == KeyOf(idea) && o.Mode == mode, _ => OpenOn(idea, mode), UiThemes.Current, hit: new HitResult.ButtonHit($"ideas:{mode.ToString().ToLowerInvariant()}:{KeyOf(idea)}"));

    // A button that asks the node, through the press helper: its working word while any press of the idea is with the node (the others
    // dimmed, no hit). <paramref name="kind"/> is the hit's tail after "ideas:" and the idea's key, unless <paramref name="idOf"/> is false (then all of it).
    private Layout.Node NodeButton(IdeaRow idea, string label, string kind, string word, Action onClick, Layout.ButtonKind look, bool idOf = true)
    {
        var hit = idOf ? $"ideas:{kind}:{KeyOf(idea)}" : $"ideas:{kind}";
        return Presses.Button(KeyOf(idea), hit, () => Layout.Builder.Button(label, look, onClick, UiThemes.Current, hit: new HitResult.ButtonHit(hit)), pressed => CardsView<TSurface>.Dead(pressed ? word + "…" : label));
    }

    // What the node is doing with an idea, or refused it, under its buttons.
    private Layout.Node? PressLine(IdeaRow idea)
    {
        var key = KeyOf(idea);
        if (Presses.PendingOf(key) is not null)
        {
            return Layout.Builder.Text($"● {_doing.GetValueOrDefault(key, "working")}…", 12f, P.Held).RowH(18f);
        }
        return Presses.RefusalLine(key, 12f, P.Failed, 3);
    }

    private Layout.Node OpenPill(IdeaRow idea) =>
        Layout.Builder.Button("Open on GitHub ↗", Layout.ButtonKind.Standard, () => { if (idea.Url.Length > 0) { OnOpen?.Invoke(idea.Url); } }, UiThemes.Current, hit: new HitResult.ButtonHit($"ideas:open:{KeyOf(idea)}"));

    // A planned or dropped idea: one line, still found by its id, its page one click away.
    private Layout.Node Folded(IdeaRow idea) =>
        Layout.Builder.HStack(
                Layout.Builder.Text(Name(idea), 12f, Link).Selectable().WAuto(),
                Layout.Builder.Text(idea.State == IdeaState.Planned ? "planned" : "dropped", 11f, P.Dim).Selectable().WAuto(),
                idea.State == IdeaState.Planned && IdeaIds.FlightOf(_screen.Flights, _screen.Moves, idea.Repo, idea.Number) is { } flight
                    ? Layout.Builder.Text(flight, 12f, Link).BgHover(Tint.Hover)
                        .Follows(new HitResult.ButtonHit($"ideas:flight:{KeyOf(idea)}"), _ => OnFlight?.Invoke(flight)).Pad(4f, 0f).WAuto()
                    : Layout.Builder.Text("", 1f, P.Dim).WAuto(),
                WrappedProse.Of(idea.Title, 13f, P.Body, 2),
                Layout.Builder.Button("Open on GitHub ↗", Layout.ButtonKind.Standard, () => { if (idea.Url.Length > 0) { OnOpen?.Invoke(idea.Url); } }, UiThemes.Current, hit: new HitResult.ButtonHit($"ideas:open:{KeyOf(idea)}")))
            .WithGap(10f).Pad(10f, 4f).Bg(P.GhostBg).WStar().HAuto();

    public override bool HandleInput(InputEvent evt)
    {
        if (evt is InputEvent.KeyDown { Key: InputKey.Escape } && _open is not null)
        {
            Close();
            return true;
        }
        return false;
    }
}
