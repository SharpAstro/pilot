using DIR.Lib;
using DIR.Lib.Notifications;
using Pilot.Contracts;

namespace Pilot.Ui;

/// <summary>
/// A node the window cannot reach, as the panel holds it in place of its cards: its last-known open cards are left off the
/// panel (they may be long answered, and a click on one would command a node that is not there), and one line says how many it
/// held, until the node answers again and its cards come back from what it reports.
/// </summary>
/// <param name="Node">The node, as its cards were marked.</param>
/// <param name="Since">When its stream went down.</param>
/// <param name="Rings">How many of its last-known open cards ring.</param>
/// <param name="ForYou">How many of its last-known open cards are for you.</param>
/// <param name="Now">The moment the panel was merged, which says whether <paramref name="Since"/> is today.</param>
internal sealed record HeldNode(NodeMark Node, DateTimeOffset Since, int Rings, int ForYou, DateTimeOffset Now)
{
    /// <summary>The node's last-known open cards, counted from <paramref name="lastKnown"/>.</summary>
    public static HeldNode Of(NodeMark node, DateTimeOffset since, CardsScreen lastKnown, DateTimeOffset now) =>
        new(node, since, lastKnown.Open.Count(c => c.Bin == CardBin.Ring), lastKnown.Open.Count(c => c.Bin == CardBin.ForYou), now);

    /// <summary>The longest a node's name is in the line before it ends in an ellipsis (the line has the whole of it on hover).</summary>
    internal const int NameFits = 16;

    /// <summary>The most the line says before it ends in an ellipsis; its two lines in the panel hold about this much.</summary>
    internal const int LineFits = 84;

    /// <summary>When it went down in the reader's own time: the clock alone today, with the day before it on another.</summary>
    public string When => LocalWhen.Of(Since, Now);

    /// <summary>What it held, <c>3 ringing, 2 for you held</c>; empty when it held nothing.</summary>
    public string Counts
    {
        get
        {
            var parts = new[] { Rings > 0 ? $"{Rings} ringing" : null, ForYou > 0 ? $"{ForYou} for you" : null }.Where(s => s is not null).ToList();
            return parts.Count == 0 ? "" : string.Join(", ", parts) + " held";
        }
    }

    /// <summary>The whole line: <c>DE1 is unreachable since 10:31 · 3 ringing, 2 for you held</c>.</summary>
    public string Line => Say(Node.Name);

    /// <summary>The line as the panel shows it: a long name, then a long line, ended in an ellipsis, so the counts stay in sight.</summary>
    public string Shown => CardsView<RgbaImage>.Ellipsize(Say(CardsView<RgbaImage>.Ellipsize(Node.Name, NameFits)), LineFits);

    private string Say(string name) => $"{name} is unreachable since {When}{(Counts.Length > 0 ? " · " + Counts : "")}";

    /// <summary>Whether <see cref="Shown"/> is less than <see cref="Line"/>: the whole line is then the hover text.</summary>
    public bool Cut => Shown != Line;
}

/// <summary>
/// What the right panel shows: the watchtower (its state and Remote Control link, when the node keeps one), the open
/// cards, rings first, and the latest handled lines.
/// </summary>
internal sealed record CardsScreen(IReadOnlyList<CardRow> Open, IReadOnlyList<CardRow> Handled, SessionRow? Watchtower = null)
{
    public static readonly CardsScreen Empty = new([], []);

    /// <summary>True while the node is sending the history an in-play snapshot left out, so the page says so in words (no spinner).</summary>
    public bool HistoryComing { get; init; }

    /// <summary>
    /// How this window's node says its watchtower stands while it does not run (<see cref="WatchtowerHealth.Down"/>, #2301); null
    /// while it runs, and from a node that says none.
    /// </summary>
    public WatchtowerDown? Down { get; init; }

    /// <summary>How long a card whose PR merged stays on the panel reading Merged, after the node closed it.</summary>
    public static readonly TimeSpan MergedLinger = TimeSpan.FromSeconds(6);

    /// <summary>
    /// The cards that merged within <see cref="MergedLinger"/>: closed by the node, each carrying Merged on its Merge. They are
    /// shown after the open cards, never counted in the summary, and go once the time is up.
    /// </summary>
    public IReadOnlyList<CardRow> Merged { get; init; } = [];

    /// <summary>Whether <paramref name="card"/> is a merge that finished at most <see cref="MergedLinger"/> before <paramref name="now"/>.</summary>
    public static bool IsLingering(CardRow card, DateTimeOffset now) =>
        ReadsMerged(card) && card.ClosedAt is { } at && now - at <= MergedLinger;

    /// <summary>Whether <paramref name="card"/> closed because its PR merged: closed, not a Handled line, its Merge reading Merged.</summary>
    internal static bool ReadsMerged(CardRow card) =>
        card is { State: CardState.Closed } && card.Bin != CardBin.Handled && card.Choices.Any(c => c.Verb == Verbs.Merge && c.Status == ChoiceStatus.Merged);

    // Each card's node, by the card itself (two nodes' cards may share an id); none on a panel of one node.
    private IReadOnlyDictionary<CardRow, NodeMark> _nodes = new Dictionary<CardRow, NodeMark>(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// The nodes the window cannot reach, each in place of its cards: after the open cards, one line each. Never counted in the
    /// summary, which reads the nodes that answer.
    /// </summary>
    public IReadOnlyList<HeldNode> Held { get; init; } = [];

    /// <summary>
    /// The cards of this window's node that are about a pairing (<see cref="CardRow.Pairing"/>), the newest first: what the Fleet page's line and the pairing's view (<see cref="PairingView{TSurface}"/>) are drawn from. The
    /// closed ones are among them, as a closed one says how its pairing ended. They do not follow the node selection: the machine that asks waits for this one, whatever rows are shown. Null while that node does not
    /// answer, which says nothing of its pairings.
    /// </summary>
    public IReadOnlyList<CardRow>? Pairings { get; init; } = [];

    /// <summary>The node <paramref name="card"/> was raised on, when the panel merges several; null for this window's alone.</summary>
    public NodeMark? NodeOf(CardRow card) => _nodes.GetValueOrDefault(card);

    /// <summary>Each card of another node on this panel, with its node.</summary>
    internal IEnumerable<KeyValuePair<CardRow, NodeMark>> Nodes => _nodes;

    /// <summary>
    /// Several nodes' panels as one: every open card, rings first and newest first, each with its node; the five latest
    /// handled lines of them all; and <paramref name="watchtower"/>, this window's node's, whose box tells it things.
    /// <paramref name="held"/> are the nodes left out for being out of reach, whose panels are not among <paramref name="panels"/>.
    /// </summary>
    public static CardsScreen Merge(IEnumerable<(NodeMark? Node, CardsScreen Screen)> panels, SessionRow? watchtower, IEnumerable<HeldNode>? held = null)
    {
        var nodes = new Dictionary<CardRow, NodeMark>(ReferenceEqualityComparer.Instance);
        var open = new List<CardRow>();
        var handled = new List<CardRow>();
        var merged = new List<CardRow>();
        foreach (var (node, screen) in panels)
        {
            foreach (var card in screen.Open.Concat(screen.Handled).Concat(screen.Merged))
            {
                if (node is not null)
                {
                    nodes[card] = node;
                }
            }
            open.AddRange(screen.Open);
            handled.AddRange(screen.Handled);
            merged.AddRange(screen.Merged);
        }
        return new CardsScreen([.. open.OrderBy(c => c.Bin).ThenByDescending(c => c.RungAt)], [.. handled.OrderByDescending(c => c.At).Take(5)], watchtower)
        {
            _nodes = nodes,
            Merged = [.. merged.OrderByDescending(c => c.ClosedAt)],
            Held = [.. held ?? []],
        };
    }

    /// <summary>The open cards rings first, newest first within each; the five latest handled lines; the watchtower's row, if any.</summary>
    public static CardsScreen From(IEnumerable<CardRow> cards, IEnumerable<SessionRow>? sessions = null, DateTimeOffset? now = null)
    {
        var all = cards.ToList();
        var at = now ?? DateTimeOffset.UtcNow;
        // The node's own (a background session; an interactive one named so is someone's terminal), live first.
        var watchtower = (sessions ?? [])
            .Where(s => s.Role == SessionRole.Watchtower && s.Kind == SessionKind.Background)
            .OrderByDescending(s => s.State is SessionState.Working or SessionState.Waiting or SessionState.Idle)
            .ThenByDescending(s => s.StartedAt)
            .FirstOrDefault();
        return new CardsScreen(
            // An open card in Handled is a hold for an investigator (PIL1699): silent, so it is no For-you card, notification or count.
            [.. all.Where(c => c.State == CardState.Open && c.Bin != CardBin.Handled).OrderBy(c => c.Bin).ThenByDescending(c => c.RungAt)],
            // A held card (#2220) is not said yet, or was closed unshown and has its own line: it is in no list.
            [.. all.Where(c => c.Bin == CardBin.Handled && c.Held is null).OrderByDescending(c => c.At).Take(5)],
            watchtower)
        {
            Merged = [.. all.Where(c => IsLingering(c, at)).OrderByDescending(c => c.ClosedAt)],
            Pairings = [.. all.Where(c => c.Pairing is not null).OrderByDescending(c => c.RungAt)],
        };
    }

    /// <summary>
    /// This panel held to <paramref name="held"/>'s order, as while the pointer is over it, so nothing moves under it: each
    /// card <paramref name="held"/> showed keeps its place, as it reads now, or as it last read when it has closed since;
    /// the cards raised since wait, never pushed in above. The summary and the handled lines are this panel's own.
    /// A held card that closed because its PR merged reads Merged in its place, as this panel's <see cref="Merged"/> row, and
    /// is not drawn again among the merged ones below (#1801: CON134c11 showed twice, closed above and merged below). It reads
    /// Merged for the rest of the hold, past <see cref="MergedLinger"/>: <paramref name="held"/> as <see cref="CardsView{TSurface}.Steady"/>
    /// carries it holds the merged row from then on.
    /// </summary>
    internal (CardsScreen Screen, IReadOnlyList<CardRow> Waiting, IReadOnlySet<CardRow> Closed) HeldTo(CardsScreen held)
    {
        var now = new Dictionary<(string?, string), CardRow>();
        foreach (var card in Open)
        {
            now[KeyOf(card)] = card;
        }
        var mergedNow = new Dictionary<(string?, string), CardRow>();
        foreach (var card in Merged)
        {
            mergedNow[KeyOf(card)] = card;
        }
        var nodes = new Dictionary<CardRow, NodeMark>(ReferenceEqualityComparer.Instance);
        var open = new List<CardRow>();
        var closed = new HashSet<CardRow>(ReferenceEqualityComparer.Instance);
        var mergedHere = new HashSet<CardRow>(ReferenceEqualityComparer.Instance);
        foreach (var card in held.Open)
        {
            var node = held.NodeOf(card);
            var key = Key(node, card);
            // Merged now (one of the lingering merged cards), or merged earlier in this hold: the held row is then the merged one, which
            // Steady carries from frame to frame, so the card keeps reading Merged after the linger ends (never back to a dead Merge).
            var mergedInPlace = now.ContainsKey(key) ? null : mergedNow.Remove(key, out var merged) ? merged : ReadsMerged(card) ? card : null;
            var shown = now.Remove(key, out var current) ? current : mergedInPlace ?? card;
            if (mergedInPlace is not null)
            {
                // Closed like any card closed meanwhile (nothing on it can be pressed), and drawn as the merge it is.
                closed.Add(shown);
                mergedHere.Add(shown);
            }
            else if (shown == card && !Open.Contains(card))
            {
                closed.Add(card);
            }
            open.Add(shown);
            // The card's mark as it is now, where this panel holds it (its node may be marked only since a second one connected).
            if ((NodeOf(shown) ?? node) is { } mark)
            {
                nodes[shown] = mark;
            }
        }
        var waiting = Open.Where(c => now.ContainsKey(KeyOf(c))).ToList();
        foreach (var card in waiting.Concat(Handled))
        {
            if (NodeOf(card) is { } node)
            {
                nodes[card] = node;
            }
        }
        foreach (var card in Merged)
        {
            if (NodeOf(card) is { } node)
            {
                nodes[card] = node;
            }
        }
        // A merged card held in its place is drawn there, so the merged ones below are the rest.
        return (new CardsScreen(open, Handled, Watchtower)
        {
            _nodes = nodes, _summary = Summary, Merged = [.. Merged.Where(c => !mergedHere.Contains(c))], MergedHere = mergedHere, Held = Held, Hidden = Hidden, Pairings = Pairings,
            // The words of a watchtower that does not run change the head's height, so they are held with the order.
            Down = held.Down,
        }, waiting, closed);
    }

    /// <summary>
    /// The merged cards a held panel keeps in their places among <see cref="Open"/> (<see cref="HeldTo"/>): each is drawn as a merge, where it
    /// stood, and not again among <see cref="Merged"/>. Empty for a panel that is not held.
    /// </summary>
    public IReadOnlySet<CardRow> MergedHere { get; init; } = new HashSet<CardRow>(ReferenceEqualityComparer.Instance);

    // A held panel's summary: the cards as they are, not as held.
    private string? _summary;

    /// <summary>
    /// The open cards <see cref="Without"/> took off this panel, each by its node and id (two nodes' cards may share an id): they are not
    /// closed, only hidden, so a read of this screen must not take their absence for a close.
    /// </summary>
    internal IReadOnlySet<(string? Node, string Id)> Hidden { get; private init; } = new HashSet<(string?, string)>();

    /// <summary>
    /// The key a card is known by on any panel: its node's name and its id, the name null for this window's own node whether that node is marked or
    /// not. Its cards carry no mark while it is the only node and its mark once a second one connects: keyed by the mark's name, every held card then
    /// read closed, its buttons dead, with a dot for its own new row, and a card just dismissed came back.
    /// </summary>
    internal static (string? Node, string Id) Key(NodeMark? node, CardRow card) => (node is { Here: false } other ? other.Name : null, card.Id);

    /// <summary>The <see cref="Key"/> of <paramref name="card"/>, a card of this panel.</summary>
    internal (string? Node, string Id) KeyOf(CardRow card) => Key(NodeOf(card), card);

    /// <summary>
    /// This panel without the open cards of <paramref name="keys"/> (cards a person dismissed that the node has not yet closed, by node
    /// and id, <see cref="KeyOf"/>): the rest as they are, in their order, with their nodes. A held panel's summary stays as it was held;
    /// otherwise it counts what is left.
    /// </summary>
    internal CardsScreen Without(IReadOnlySet<(string? Node, string Id)> keys)
    {
        if (keys.Count == 0 || !Open.Any(c => keys.Contains(KeyOf(c))))
        {
            return this;
        }
        return new CardsScreen([.. Open.Where(c => !keys.Contains(KeyOf(c)))], Handled, Watchtower)
        {
            _nodes = _nodes, _summary = _summary, Merged = Merged, MergedHere = MergedHere, Held = Held, Pairings = Pairings, Down = Down,
            Hidden = new HashSet<(string?, string)>(Hidden.Concat(Open.Where(c => keys.Contains(KeyOf(c))).Select(KeyOf))),
        };
    }

    /// <summary>Whether the panel has anything to show: the watchtower, an open card or a handled line. Empty, it takes no room.</summary>
    public bool HasAny => Watchtower is not null || Down is not null || Open.Count > 0 || Handled.Count > 0 || Merged.Count > 0 || Held.Count > 0;

    /// <summary>The panel's head: <c>2 ringing · 1 for you</c>, or <c>Nothing waits on you</c>.</summary>
    public string Summary
    {
        get
        {
            if (_summary is { } held)
            {
                return held;
            }
            var rings = Open.Count(c => c.Bin == CardBin.Ring);
            var forYou = Open.Count(c => c.Bin == CardBin.ForYou);
            return rings + forYou == 0 ? "Nothing waits on you"
                : string.Join(" · ", new[] { rings > 0 ? $"{rings} ringing" : null, forYou > 0 ? $"{forYou} for you" : null }.Where(s => s is not null));
        }
    }
}

/// <summary>Where a card is drawn: the one component (<c>CardsView.Card</c>) lays out the same parts in the same order for each.</summary>
internal enum CardFit
{
    /// <summary>The toast's body: summary cut to three lines, a cut-short link, no buttons (the library's row carries them).</summary>
    Toast,
    /// <summary>The For you panel's card, with its own buttons.</summary>
    Panel,
    /// <summary>The Notifications page's row, with its own buttons.</summary>
    Page,
}

/// <summary>
/// The cards panel down the window's right side, as the design's home screen has the watchtower's: what waits on the
/// controller on top, each card with its buttons (its choices, and Dismiss), then what was handled, a line each. A
/// button runs through <see cref="OnAnswer"/> or <see cref="OnDismiss"/>; the node closes the card and the stream says so.
/// </summary>
internal sealed class CardsView<TSurface>(Renderer<TSurface> renderer) : PilotWidgetBase<TSurface>(renderer)
{
    /// <summary>Design units, scaled by DpiScale.</summary>
    public const float Width = 300f;

    /// <summary>
    /// The share of the room beside the rail the panel takes at most, so a narrow window keeps room for its page: the chrome gives the
    /// panel this share of it, up to <see cref="Width"/>, and the page the rest (PIL380).
    /// </summary>
    public const float Share = 0.4f;

    private const float Gutter = 14f;

    /// <summary>The colour of every declared border of the panel: a card's frame, the head's rule and the panel's left edge.</summary>
    private static RGBAColor32 Edge => Palette.Current.CardBorder;

    /// <summary>The width of a declared border, in design units (a cell paints one glyph row or column).</summary>
    private const float EdgeWidth = 1f;

    private static RGBAColor32 PanelBg => Palette.Current.RowAltBg;
    private static RGBAColor32 CardBg => Palette.Current.MenuBg;
    private static RGBAColor32 Bright => Palette.Current.Bright;
    private static RGBAColor32 Body => Palette.Current.Body;
    private static RGBAColor32 Dim => Palette.Current.Dim;
    private static RGBAColor32 Ring => Palette.Current.Held;
    private static RGBAColor32 ForYou => Palette.Current.Link;
    private static RGBAColor32 Link => Palette.Current.Link;
    private static RGBAColor32 CardHover => Palette.Current.CardHover;

    private readonly ListScrollController _scroll = new() { Mode = ScrollBarMode.Interactive };


    /// <summary>The lists this page scrolls, whose scroll bars <see cref="PilotWidgetBase{TSurface}.WithoutScrollBars"/> takes away.</summary>

    protected override IEnumerable<ListScrollController> PageScrolls => [_scroll];

    /// <summary>How far the panel's list is scrolled, for a test that the wheel over it scrolls it.</summary>
    internal float ScrollOffset
    {
        get => _scroll.Offset;
        // A scroll set by code, as a scroll-bar drag that left the panel does: the kept arrangement is painted at the new offset.
        set => _scroll.AtomOffset = (int)MathF.Round(value);
    }

    /// <summary>Called with the card and the choice's number from 1 when its button is clicked.</summary>
    public Action<CardRow, int>? OnAnswer { get; set; }

    /// <summary>Called with the card, the choice's number and the words typed when a choice that asks for words (<see cref="CardChoice.AsksFor"/>) is clicked.</summary>
    public Action<CardRow, int, string>? OnAnswerWords { get; set; }

    /// <summary>Opens the pairing that a card is about (<see cref="CardRow.Pairing"/>): what Open does, the one button of such a card beside Dismiss. The codes are typed in the pairing's own view. Set by the chrome.</summary>
    public Action<CardRow>? OnPairing { get; set; }

    private readonly Dictionary<string, TextInputState> _words = [];

    /// <summary>The text field of a card's choice that asks for words, one per card, kept across frames.</summary>
    internal TextInputState WordsOf(CardRow card, CardChoice choice)
    {
        if (!_words.TryGetValue(card.Id, out var input))
        {
            _words[card.Id] = input = new TextInputState { Placeholder = choice.AsksFor ?? "" };
        }
        return input;
    }

    /// <summary>Whether <paramref name="field"/> is one of the panel's answer fields, so the bar stays open while it has the keyboard.</summary>
    internal bool HoldsField(object field) => _words.Values.Any(w => ReferenceEquals(w, field)) || _lists.HoldsField(field);

    // The choice lists of the open cards: each card's pick and own-words box, kept across frames.
    private readonly ChoiceList _lists = new();

    /// <summary>
    /// Whether each row of a choice list says its number, the one <c>pilot answer</c> takes (a question's option: its tag, <c>1A</c>): pilot-tui sets it,
    /// where the list is chosen by keys and a person may answer from another terminal. The window draws no numbers and has no list keys, so it draws no cursor.
    /// The lists are then drawn for a terminal's cells too (<see cref="ChoiceList.Cells"/>).
    /// </summary>
    public bool NumberRows { get => _lists.HasKeys; set => _lists.HasKeys = _lists.Cells = value; }

    /// <summary>The choice list of the panel: a test picks a row and types in its box through it.</summary>
    internal ChoiceList Lists => _lists;

    // The card's choices as a choice list: one list per question where the card asks questions, else one list of its choices.
    private Layout.Node ChoiceListOf(CardRow card, bool closed, CardAnswering? answering, string pressKey, RGBAColor32 fill, IReadOnlyList<Layout.Node> beside)
    {
        _lists.Changed = () => Changed?.Invoke();
        var keys = ChoiceList.KeysOf(card);
        var wordsAt = Array.FindIndex(card.Choices, c => c.AsksFor is not null);
        string? Numbered(string number) => NumberRows ? number : null;
        ListRow? WordsRow() => wordsAt < 0 ? null : new ListRow(keys[wordsAt], ChoiceList.WordsLabel, card.Choices[wordsAt].Consequence, card.Choices[wordsAt].Cost, false, ListRowKind.Words, card.Choices[wordsAt].Label) { Number = Numbered((wordsAt + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)) };
        var questions = card.Questions is { Length: > 0 } asked && wordsAt >= 0 ? asked : null;
        var groups = new List<ListGroup>();
        if (questions is not null)
        {
            for (var q = 0; q < questions.Length; q++)
            {
                var rows = questions[q].Options.Select(o =>
                {
                    var made = card.Choices.FirstOrDefault(c => c.Args.Length > 0 && c.Args[0] == o.Answer && c.AsksFor is null);
                    return new ListRow($"tag:{o.Tag}", o.Label, o.Explanation is { Length: > 0 } ? o.Explanation : made?.Consequence, made?.Cost ?? card.Choices[wordsAt].Cost, o.Recommended, ListRowKind.Option) { Number = Numbered(o.Tag) };
                }).Append(WordsRow()).OfType<ListRow>();
                groups.Add(new ListGroup($"q{q}", questions.Length > 1 ? $"{q + 1}. {questions[q].Text}" : null, ChoiceList.Ordered(rows)));
            }
        }
        else
        {
            var rows = card.Choices.Select((c, i) => (IsChip(c.Status) || c.Status == ChoiceStatus.Unavailable
                    ? new ListRow(keys[i], StatusLabel(c, card.Detail, WrappedNoteFits), c.Status == ChoiceStatus.Unavailable ? c.Note : null, null, false, ListRowKind.State)
                    : c.AsksFor is not null
                        ? new ListRow(keys[i], ChoiceList.WordsLabel, c.Consequence, c.Cost, false, ListRowKind.Words, c.Label)
                        : new ListRow(keys[i], StatusLabel(c, card.Detail, WrappedNoteFits),
                            string.Join(' ', new[] { c.Hint is { Length: > 0 } hint && hint != c.Label ? hint : null, c.Consequence }.Where(t => !string.IsNullOrWhiteSpace(t))), c.Cost, c.Recommended, ListRowKind.Option))
                with { Number = Numbered((i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)) });
            groups.Add(new ListGroup("c", null, ChoiceList.Ordered(rows)));
        }
        if (answering is null && Presses.RefusedOf(pressKey) is { Length: > 0 })
        {
            _lists.NotSent(pressKey);
        }
        // What was answered, by the answer underway or by the outcome the card closed with: the choice of that label, or none.
        var answered = Array.FindIndex(card.Choices, c => c.Label == (answering?.Choice ?? card.Outcome));
        string? AnsweredRow(ListGroup group)
        {
            if (answered < 0 || questions is null)
            {
                return answered < 0 ? null : keys[answered];
            }
            if (answered == wordsAt)
            {
                // A composed answer goes through the own-words choice, whatever was picked: the picks are known only where they were sent from here.
                return _lists.WasSent(pressKey) ? _lists.Selected(pressKey, group) : null;
            }
            // A button of another client that answers some or all of the questions: each option whose words it sends.
            var said = (card.Choices[answered].Args.FirstOrDefault() ?? "").Split('\n');
            return questions.SelectMany(q => q.Options).Where(o => said.Contains(o.Answer, StringComparer.Ordinal)).Select(o => $"tag:{o.Tag}").FirstOrDefault(key => group.Rows.Any(r => r.Key == key));
        }
        // Kept by the press key, which names the card's node: two nodes' cards may share an id.
        var spec = new ChoiceListSpec(pressKey, $"card:{card.Id}", groups)
        {
            ActionLabel = questions is null ? null : card.QuestionsAction,
            Dead = closed || answering is not null,
            DeadPick = AnsweredRow,
            Beside = beside,
            Ground = fill,
            Button = (picks, label, press) =>
            {
                var hit = $"card:{card.Id}:{(questions is not null ? wordsAt : Array.IndexOf(keys, picks[0].Key)) + 1}";
                return Presses.Button(pressKey, hit, () => Layout.Builder.Button(Ellipsize(label, ButtonFits), Layout.ButtonKind.Standard, press, UiThemes.Current, hit: new HitResult.ButtonHit(hit)),
                    pressed => Dead(pressed ? $"{label} …" : label));
            },
            Send = picks =>
            {
                if (questions is not null)
                {
                    var composed = CardAnswers.Compose(questions, [.. picks.Select(p => (CardPick?)(p.Kind == ListRowKind.Words ? CardPick.Own(p.Words ?? "") : CardPick.Option(p.Key["tag:".Length..])))]);
                    if (composed is not null)
                    {
                        OnAnswerWords?.Invoke(card, wordsAt + 1, composed);
                    }
                    return;
                }
                var number = Array.IndexOf(keys, picks[0].Key) + 1;
                if (number == 0)
                {
                    return;
                }
                if (picks[0].Kind == ListRowKind.Words)
                {
                    OnAnswerWords?.Invoke(card, number, picks[0].Words ?? "");
                }
                else
                {
                    OnAnswer?.Invoke(card, number);
                }
            },
        };
        return _lists.Build(spec);
    }

    /// <summary>Called with the card when its Dismiss is clicked.</summary>
    public Action<CardRow>? OnDismiss { get; set; }

    /// <summary>
    /// Whether the watchtower can be told things from here: live, with a node. The panel then ends in a shortcut to the Chat page
    /// (<see cref="OnChat"/>), where the conversation with it is; there is no box here to type in.
    /// </summary>
    public bool CanTell { get; set; }

    /// <summary>Opens the Chat page: what the panel's foot, the watchtower's shortcut, does.</summary>
    public Action? OnChat { get; set; }

    /// <summary>
    /// What the foot's <b>Clean up</b> does: tells the watchtower the standard tidy-up message (<see cref="WatchtowerAsks.CleanUp"/>)
    /// through the node's tell. Answers null once the node took it, else its refusal in words (no watchtower included).
    /// </summary>
    public Func<Task<string?>>? OnCleanUp { get; set; }

    /// <summary>How long an open card may ring before its row says its age in words (#736); the node's default for its card bound, 2 h.</summary>
    public TimeSpan StaleCardAfter { get; set; } = DefaultStaleCardAfter;

    /// <summary>The default of <see cref="StaleCardAfter"/>, which the window's frame fingerprint reads too.</summary>
    internal static readonly TimeSpan DefaultStaleCardAfter = TimeSpan.FromHours(2);

    /// <summary>The moment a card's age is read against; a test sets it.</summary>
    public Func<DateTimeOffset> Clock { get; set; } = () => DateTimeOffset.UtcNow;

    /// <summary><c>stale 5 h</c> for an open card older than <see cref="StaleCardAfter"/>, else null.</summary>
    internal string? StaleMark(CardRow card) => StaleMark(card, Clock(), StaleCardAfter);

    /// <summary>The mark of <see cref="StaleMark(CardRow)"/> at <paramref name="now"/>, so the frame fingerprint counts it from the clock it is given.</summary>
    internal static string? StaleMark(CardRow card, DateTimeOffset now, TimeSpan after) =>
        card.State == CardState.Open && card.Bin != CardBin.Handled && now - card.At is var age && age >= after ? $"stale {Waited.Say(age)}" : null;

    /// <summary>The key of the foot's Clean up press, for a test or a dump.</summary>
    internal const string CleanUpKey = "cards:cleanup";

    /// <summary>The node's refusal of the last Clean up, as it stands; null when none.</summary>
    public string? CleanUpRefused => Presses.RefusedOf(CleanUpKey);

    /// <summary>Whether a Clean up is with the node now.</summary>
    public bool CleanUpPending => Presses.PendingOf(CleanUpKey) is not null;

    /// <summary>
    /// Opens the Chat page about a card: the card's <b>Chat about this</b>. Null leaves the button off, as a host with no chat has it.
    /// </summary>
    public Action<CardRow>? OnChatAbout { get; set; }

    /// <summary>The words of every card's chat button, the same on the panel and the flight page.</summary>
    internal const string ChatAboutLabel = "Chat about this";

    /// <summary>Whether the Chat page is the one shown: the shortcut to it is then left off the panel, and a panel with no card is not drawn.</summary>
    public bool OnChatPage { get; set; }

    /// <summary>Whether this user may command a node's cards (its own, or one it holds a grant for); null: every card.</summary>
    public Func<NodeMark?, bool>? CanSteer { get; set; }

    /// <summary>
    /// Pairs this machine with a node, as the Fleet page's Pair does: the pill on a watch-only card. Answers null once the grant is given,
    /// else what the node said, which the card shows under its buttons.
    /// </summary>
    public Func<NodeMark, Task<string?>>? OnConnect { get; set; }

    /// <summary>Opens the Fleet page on the node's row: what a click on its held line (a node out of reach) does.</summary>
    public Action<NodeMark>? OnFleet { get; set; }

    /// <summary>
    /// Opens the Pull requests page on the PR a card is about (a title link of a card of <see cref="PullRequestLinks"/>'s kinds): the
    /// window's one route to a PR's row. Null where the host has no such page, as pilot-tui's cards have none.
    /// </summary>
    public Action<CardRow, PrRef>? OnPullRequest { get; set; }

    /// <summary>The open PRs the node read, set by the host each frame: a card's PR the node does not list has no row to open, so its title is the browser link.</summary>
    public PullRequestsRow? PullRequests { get; set; }

    /// <summary>Called with the flight code and the leg name when a card's leg link is clicked: the window opens the flight's page at that leg.</summary>
    public Action<string, string>? OnLeg { get; set; }

    /// <summary>
    /// Opens the Background tasks page on the job a card is about (<see cref="JobLinks"/>), its title then the link: the window's one route to
    /// a job's row. Null where the host has no such page.
    /// </summary>
    public Action<CardRow, string>? OnJob { get; set; }

    /// <summary>Opens the watchtower's Remote Control link.</summary>
    public Action<string>? OnOpen { get; set; }

    /// <summary>Opens a card's in-app link (<see cref="InAppLinks"/>, <c>pilot:fleet</c>): the host shows that page.</summary>
    public Action<string>? OnGoTo { get; set; }

    /// <summary>The session a card is about, whose transcript its <b>Its transcript</b> opens; null for a card about none.</summary>
    public Func<CardRow, SessionLine?>? TranscriptOf { get; set; }

    /// <summary>Opens the session's transcript at the moment the card was raised.</summary>
    public Action<CardRow, SessionLine>? OnTranscript { get; set; }

    /// <summary>Shows the session itself on the Sessions page (<b>Open</b>): offered on a waiting session's card when the session is an interactive one.</summary>
    public Action<CardRow, SessionLine>? OnOpenSession { get; set; }

    /// <summary>The flight the page in front is about (open, or selected): its cards are lit in the panel. Null lights none.</summary>
    public string? Focus { get; set; }

    private static RGBAColor32 FocusBg => Palette.Current.RowFocusBg;

    /// <summary>How long a card a link opened stays lit when the pointer does not move (#1484).</summary>
    public static readonly TimeSpan HighlightFor = TimeSpan.FromSeconds(4);

    /// <summary>The one card a link opened, lit alone (apart from <see cref="Focus"/>, which a page sets for a whole flight); null when none.</summary>
    public string? HighlightedCard { get; private set; }

    /// <summary>
    /// The card a link just opened (a toast's click), by its <see cref="CardsScreen.KeyOf"/>. It does not wait behind the hold (<see cref="Steady"/>):
    /// it is what the person came for, and a desktop toast sits at the bottom right, so the click leaves the pointer over this panel as the window
    /// comes up (SE1, 2026-12-17: the card stood as a dot for about 10 s, until the pointer left). The whole panel catches up with it, the other
    /// cards raised by then too: the click was on the toast, so no card here is being aimed at. The next frame's panel takes it (null again), so
    /// nothing raised later passes the hold by it.
    /// </summary>
    internal (string? Node, string Id)? Linked { get; set; }

    /// <summary>Whether the panel as last drawn holds <paramref name="id"/> as a card of its own: not waiting as a dot, not only in the counts.</summary>
    public bool Shows(string id) => _shown.Open.Any(c => c.Id == id) || _shown.Handled.Any(c => c.Id == id);

    private DateTimeOffset _highlightUntil;
    private (float X, float Y)? _highlightPointer;
    private bool _reveal;

    /// <summary>Lights <paramref name="id"/> alone and scrolls it into view, until the pointer next moves or <see cref="HighlightFor"/> passes.</summary>
    public void Highlight(string id, DateTimeOffset now)
    {
        HighlightedCard = id;
        _highlightUntil = now + HighlightFor;
        _highlightPointer = Pointer is { } p ? (p.X, p.Y) : null;
        _reveal = true;
    }

    /// <summary>
    /// The pointer moved over the window: a highlight ends (a move to where it already was, which a window sends on a layout change, does not end it).
    /// When the window did not know where the pointer was as the card was lit, the first move only says where it is: a window raised by the link
    /// sends one for the pointer resting where it was, and that is not the person moving.
    /// </summary>
    public void PointerMoved(float x, float y)
    {
        if (HighlightedCard is not null && _highlightPointer is null)
        {
            _highlightPointer = (x, y);
            return;
        }
        if (HighlightedCard is not null && _highlightPointer != (x, y))
        {
            HighlightedCard = null;
            _reveal = false;
        }
    }

    /// <summary>How long until a lit card's time runs out (zero or less once it has), or null when no card is lit.</summary>
    public TimeSpan? HighlightRemaining(DateTimeOffset now) => HighlightedCard is null ? null : _highlightUntil - now;

    /// <summary>Ends a highlight that has run its time; read from the chrome's clock on the frames already drawn, so nothing polls.</summary>
    public void ExpireHighlight(DateTimeOffset now)
    {
        if (HighlightedCard is not null && now >= _highlightUntil)
        {
            HighlightedCard = null;
            _reveal = false;
        }
    }

    // The fill a lit card is drawn on: the one highlighted card in the selection fill (stronger than the focus fill, so it stands out from the
    // flight's other cards on a page that sets Focus), a card of the focused flight in the focus fill, else null.
    private RGBAColor32? Lit(CardRow card) =>
        HighlightedCard == card.Id ? HighlightFill : Focused(card) ? FocusBg : null;

    /// <summary>
    /// The fill of the highlighted card. Standard: the selection fill. Night is red on black and its selection fill is a solid bright red that
    /// its own words (Bright, also red) cannot be read on, so there the card takes a 40% mix of Bright into Ground: stronger than the focus fill,
    /// and the words keep the contrast they have on Night's other row fills.
    /// </summary>
    public static RGBAColor32 HighlightFill => ReferenceEquals(Palette.Current, Palette.Night)
        ? Contrast.Mix(Palette.Current.Ground, Palette.Current.Bright, 0.4)
        : Palette.Current.SelectionBg;

    // Scrolls the highlighted card into view from the arrangement just made; true when the offset moved and the panel wants painting again.
    // The layout arranges only what lies near the view, so a card far down has no arranged frame: step a view toward it and paint again.
    private bool RevealHighlight(System.Collections.Immutable.ImmutableArray<Layout.ArrangedNode<float>> arranged)
    {
        if (!_reveal || HighlightedCard is not { } id || _shown is null)
        {
            return false;
        }
        foreach (var a in arranged)
        {
            if (_frames.TryGetValue(a.Node, out var frameId) && frameId == id)
            {
                _reveal = false;
                var before = _scroll.AtomOffset;
                var (start, end) = _scroll.ContentExtentOf(new RectF32(a.Bounds.X, a.Bounds.Y, a.Bounds.Width, a.Bounds.Height));
                _scroll.RevealExtent(start, end);
                return _scroll.AtomOffset != before;
            }
        }
        var order = _shown.Open.Select(c => c.Id).ToList();
        var wanted = order.IndexOf(id);
        var seen = arranged.Select(a => _frames.TryGetValue(a.Node, out var f) ? order.IndexOf(f) : -1).Where(i => i >= 0).ToList();
        if (wanted < 0 || seen.Count == 0)
        {
            _reveal = false;
            return false;
        }
        var offset = _scroll.AtomOffset;
        _scroll.AtomOffset = (int)MathF.Round(_scroll.Offset + (seen.Min() > wanted ? -1f : 1f) * MathF.Max(1f, _scroll.Viewport.Height));
        if (_scroll.AtomOffset == offset)
        {
            _reveal = false;
            return false;
        }
        return true;
    }

    // A card about the focused flight: about the flight itself, or one of its legs.
    private bool Focused(CardRow card) =>
        Focus is { } code && (card.Subject == Verbs.FlightTarget(code) || card.Subject.StartsWith(Verbs.FlightTarget(code) + "/", StringComparison.Ordinal));

    /// <summary>The window's In play / Everything choice: In play folds the Handled list to one line; null lists it, as a capture does.</summary>
    public PlayFilter? Play { get; set; }

    /// <summary>The ideas and flights a text names by id (<c>I381</c>), as links; null finds none.</summary>
    public Func<string, IReadOnlyList<IdeaLink>>? IdeaLinks { get; set; }

    /// <summary>Follows an idea link: a planned idea's goes to its flight, the others open the idea's issue.</summary>
    public Action<IdeaLink>? OnIdeaLink { get; set; }

    /// <summary>The links in <paramref name="text"/> as a row of small links, or null when it names no idea; <paramref name="key"/> keeps their hits apart.</summary>
    private Layout.Node? IdeaLinkRow(string text, string key)
    {
        if (IdeaLinks?.Invoke(text) is not { Count: > 0 } found)
        {
            return null;
        }
        return Layout.Builder.WrapH([.. found.Select(link => Layout.Builder.Text(link.FlightCode is { } code ? $"{link.Text} → {code}" : link.Text + Followable.Away, 11f, Link)
                .BgHover(CardHover).Follows(new HitResult.ButtonHit($"{key}:idea:{link.Text}"), _ => OnIdeaLink?.Invoke(link)).Pad(0f, 1f).WAuto())]).WithGap(10f).WithLineGap(4f).WStar();
    }

    /// <summary>The commits a card's text names (<see cref="CardRow.Commits"/>) as a row of links, each opening its commit page (Copy URL on the right-click menu); null when it names none.</summary>
    private Layout.Node? CommitLinkRow(CardRow card, string key)
    {
        if (card.Commits.Count == 0)
        {
            return null;
        }
        return Layout.Builder.WrapH([.. card.Commits.Select(commit => _links.OnLink(
                Layout.Builder.Text(commit.Key + Followable.Away, 11f, Link).BgHover(CardHover)
                    .Follows(new HitResult.ButtonHit($"{key}:commit:{commit.Key}"), _ => OnOpen?.Invoke(commit.Value)).Pad(0f, 1f).WAuto(), commit.Value))]).WithGap(10f).WithLineGap(4f).WStar();
    }

    /// <summary>Whether the Handled list is open under In play; a click on its line flips it.</summary>
    public bool HandledOpen { get; set; }

    private static RGBAColor32 Live => Palette.Current.Flying;

    // The right-click menu of the links that leave the app: Copy URL.
    private readonly LinkMenu _links = new();

    /// <summary>Puts text on the clipboard: the links' Copy URL. Null where the host has no clipboard, and the links have no menu.</summary>
    public Action<string>? CopyText
    {
        get => _links.CopyText;
        set => _links.CopyText = value;
    }

    /// <summary>Asks the host for a frame, for the "Copied" notice that fades; set by the host.</summary>
    public Action? Changed
    {
        get => _links.Changed;
        set => _links.Changed = value;
    }

    /// <summary>The links' menu: its open items and its notice.</summary>
    internal LinkMenu Links => _links;

    // The panel as last drawn, whose cards a button answers.
    private CardsScreen _shown = CardsScreen.Empty;

    /// <summary>
    /// The node a card shown was raised on, whom its buttons command; null is this window's. A card the panel no longer holds as that instance
    /// is known by its id and the time it was raised (#1417): a toast keeps the card it was posted with, every feed update makes a new
    /// instance of it, and the shown panel's table, kept by instance, then said null, so the toast's press went to this window's node,
    /// which refused it ("There is no card c31745") or, where it had a card of the same id, answered that one.
    /// </summary>
    public NodeMark? NodeOf(CardRow card) => _shown.NodeOf(card) ?? _known.GetValueOrDefault((card.Id, card.At));

    // Every other node's card this view has shown, by its id and raise time, with its node: kept past the card's own panel (a toast outlives
    // it), and let go of whole once it holds more than KnownCards, as a toast older than that many cards is long gone.
    private readonly Dictionary<(string Id, DateTimeOffset At), NodeMark> _known = [];
    private const int KnownCards = 2000;

    /// <summary>
    /// The key a card's press state (working, refused) is kept under: its node and id, as the dismissed set's (#922: by id alone, a
    /// press on one node's card showed on another node's card of the same id in a merged panel). The one source for that key.
    /// </summary>
    internal static string PressKeyOf(string? node, string cardId) => node is null ? cardId : $"{node}/{cardId}";

    /// <summary><see cref="PressKeyOf"/> for <paramref name="card"/>, on the node it was raised on.</summary>
    internal string PressKey(CardRow card) => PressKeyOf(NodeOf(card)?.Name, card.Id);

    /// <summary>The least the panel is given: a window that would give it less shows the page alone (the panel is dropped, as an optional column is).</summary>
    public const float MinWidth = 240f;

    internal override Action<string>? SelectionCopy => CopyText;

    internal override LinkMenu? SelectionLinks => _links;

    protected override RectF32 SelectionViewport => _scroll.Viewport;

    public void Render(CardsScreen screen, RectF32 bounds)
    {
        BeginFrame();
        var over = Pointer is { } p && p.X >= bounds.X && p.X < bounds.X + bounds.Width && p.Y >= bounds.Y && p.Y < bounds.Y + bounds.Height;
        var steady = Steady(screen, over);
        // Kept between frames while the panel is quiet (PIL1443): the tree is built, settled and arranged again only when what it reads moves. A pointer over the panel
        // (a press, a hover, a scroll change what it shows) or a press, a lit card, a link menu or a notice in flight (timers) builds every frame, as before.
        var keepable = !over && Presses.Quiet && HighlightedCard is null && !_links.NoticeShown && _links.MenuItems.Count == 0 && !_lists.HasKeys;
        var key = new PanelKey(screen, KeyContext, Play?.Choice, OnChatPage, CanTell, Focus, PullRequests, HandledOpen, IdeaLinks, Clock().UtcTicks / TimeSpan.TicksPerMinute,
            Volatile.Read(ref _dismissed), Presses.RefusedState, StaleCardAfter, Legs, PageRepeats?.Invoke() ?? 1, PageNarrow?.Invoke() ?? false, PageGrid?.Invoke() ?? false,
            _lists.StateDigest() + WordsDigest(), _scroll.Offset);
        // A cut that changed on this arrangement rebuilds the tree with its cue before anything is painted: the cue shows in the frame
        // the text does (a card never grows under the pointer a frame late), and a single render, as a capture's, holds it.
        var arranged = RenderKept(_kept, key, keepable, bounds, () => Tree(steady), first => NoteCut(first) ? Tree(steady) : null, Gallery.DrawFill);
        if (RevealHighlight(arranged))
        {
            Render(screen, bounds);
            return;
        }
        NoteHover(Changed);
        NoteHoveredCard(arranged);
        // The lit card's frame, for the frame its highlight ends in: that frame repaints this rectangle alone (null when none is lit or it lies out of view).
        Boxes?.NoteCard(HighlightedCard is { } lit ? FrameOf(arranged, lit) : null);
        if (NoteCut(arranged))
        {
            // The rebuilt tree cut another text (the cue's row brought the scroll bar in, say): asked of the next frame, not arranged
            // over and over in this one, and never painted twice.
            _kept.Forget();
            Changed?.Invoke();
        }
    }

    // The panel's arranged tree, kept between frames while its key stands (PIL1443): see Render.
    private readonly KeptPart<PanelKey> _kept = new(KeptPartName.Panel);

    /// <summary>How many times the panel's tree was built, for the tests of the kept chrome.</summary>
    internal int Builds => _kept.Builds;

    /// <summary>What the panel's build reads that the chrome knows and the panel does not (the sessions and the flights a card's transcript and leg are found in); set by the chrome each frame, compared by value.</summary>
    internal PanelContext KeyContext { get; set; }

    // The card answer boxes' text and focus, as a number: the Send button and the box are built from it.
    private int WordsDigest()
    {
        var digest = 0;
        foreach (var (id, input) in _words)
        {
            digest += HashCode.Combine(id, input.Text, input.IsActive);
        }
        return digest;
    }

    // The rectangle of the frame of card <id> in this arrangement, or null when none was arranged.
    private RectF32? FrameOf(System.Collections.Immutable.ImmutableArray<Layout.ArrangedNode<float>> arranged, string id)
    {
        RectF32? box = null;
        foreach (var a in arranged)
        {
            if (_frames.TryGetValue(a.Node, out var frameId) && frameId == id)
            {
                box = PaintedBoxes.Union(box, new RectF32(a.Bounds.X, a.Bounds.Y, a.Bounds.Width, a.Bounds.Height));
            }
        }
        return box;
    }

    // The card the pointer is over as the last paint found it (its frame's rectangle holds the pointer, whatever is under it), which the
    // next frame is built with: its Copy ID control shows only then. The frames of the tree last built, by reference.
    private string? _hoverCard;
    private readonly Dictionary<Layout.Node, string> _frames = new(ReferenceEqualityComparer.Instance);

    private void NoteHoveredCard(System.Collections.Immutable.ImmutableArray<Layout.ArrangedNode<float>> arranged)
    {
        string? now = null;
        if (Pointer is { } p)
        {
            foreach (var a in arranged)
            {
                if (_frames.TryGetValue(a.Node, out var id) && p.X >= a.Bounds.X && p.X < a.Bounds.X + a.Bounds.Width && p.Y >= a.Bounds.Y && p.Y < a.Bounds.Y + a.Bounds.Height)
                {
                    now = id;
                    break;
                }
            }
        }
        if (now != _hoverCard)
        {
            _hoverCard = now;
            Changed?.Invoke();
        }
    }

    /// <summary>The width reserved at the head line's right for the Copy ID control, so it appears under the pointer without moving a word.</summary>
    internal const float CopyIdWidth = 34f;

    /// <summary>
    /// The card's id in small muted text (so an id seen in the terminal matches a card and back, #1484) and, while the card is hovered, a Copy
    /// control that puts exactly the id on the clipboard. The control's room is always reserved. The ink is the palette's muted one where it
    /// reads at AA on the card's fill (and on the focus fill, which a focused card is drawn on), else a step toward the bright ink.
    /// </summary>
    private Layout.Node IdTag(CardRow card, RGBAColor32 fill)
    {
        var ground = Lit(card) ?? fill;
        var muted = Contrast.Readable(Dim, ground, Bright);
        // A palette whose muted ink does not reach AA on this fill (Night: its warn tint) takes whichever of the palette's inks reads best on it for the id: legible beats dim.
        var pal = Palette.Current;
        var night = ReferenceEquals(pal, Palette.Night);
        var ink = Contrast.Ratio(muted, ground) >= Contrast.AA ? muted
            : (night ? new[] { Bright, pal.Failed } : new[] { Bright, pal.Failed, pal.Ground, new RGBAColor32(0, 0, 0, 0xff) }).MaxBy(c => Contrast.Ratio(c, ground));
        // Night has no ink that reaches AA on a tinted or focus fill: the best one is lightened as little as it takes, toward pure red there (Night
        // is red-only, #406, so an id never gets green or blue), toward white elsewhere. Contrast.Readable is the one lightening loop.
        ink = Contrast.Readable(ink, ground, night ? new RGBAColor32(0xff, 0, 0, 0xff) : new RGBAColor32(0xff, 0xff, 0xff, 0xff));
        var id = Layout.Builder.Text(card.Id, 10f, ink).Selectable().WithTooltip(card.Id, Layout.DockSide.Left).WAuto();
        Layout.Node copy = _hoverCard == card.Id && CopyText is { } put
            ? Layout.Builder.Text("Copy", 10f, Contrast.Readable(Link, ground, Bright), TextAlign.Center).BgHover(CardHover)
                .Follows(new HitResult.ButtonHit($"card:{card.Id}:copyid"), _ => put(card.Id)).WithTooltip("Copy the card id", Layout.DockSide.Left)
            : Layout.Builder.Spacer();
        return Layout.Builder.HStack(id, copy.WFixed(CopyIdWidth)).WithGap(4f).CrossCenter().WAuto();
    }

    // The panel as it stood when the pointer came over it, which it keeps to until the pointer leaves; null while it is
    // elsewhere. A card raised meanwhile would push the cards under the pointer down, so the next click lands on another
    // card's button (SE1, 2026-10-25): it waits as a dot on the summary line instead, and a card closed meanwhile stays
    // where it was, its buttons dead. A link's card (Linked) is the one exception: the panel catches up for it, once.
    private CardsScreen? _held;
    private IReadOnlyList<CardRow> _waiting = [];
    private IReadOnlySet<CardRow> _closed = new HashSet<CardRow>();

    /// <summary><paramref name="screen"/>, or, with the pointer <paramref name="over"/> the panel, the panel held as it stood when the pointer came.</summary>
    internal CardsScreen Steady(CardsScreen screen, bool over)
    {
        // A card dismissed here is off the panel before the hold reads it: it is then a card closed meanwhile, which Tree takes off the held row.
        screen = Visible(screen);
        var linked = Linked;
        Linked = null;
        if (!over)
        {
            (_held, _waiting, _closed) = (null, [], new HashSet<CardRow>());
            return screen;
        }
        _held ??= _shown;
        (var held, _waiting, _closed) = screen.HeldTo(_held);
        if (linked is { } asked && _waiting.Any(c => screen.KeyOf(c) == asked))
        {
            // The panel as it is now, and held to that from here on.
            (_held, _waiting, _closed) = (screen, [], new HashSet<CardRow>());
            return screen;
        }
        // Carried to the next frame: the same order and nodes, each card as it reads now or last read, so a card that read Merged in its
        // place keeps its merged row once the linger ends (#1801, R1.1) instead of falling back to the open row it had when the pointer came.
        _held = held;
        // The held panel may still carry the dismissed card's row (it was shown when the pointer came): the clicked row may go, the others keep their place.
        return Visible(held);
    }

    /// <summary>The panel as a tree: what <see cref="Render"/> paints, and what pilot-tui arranges in cells.</summary>
    internal Layout.Node Tree(CardsScreen screen)
    {
        // Also after the hold: a held panel keeps the dismissed card's row in its place, which a person who asked for it gone does not want kept.
        screen = Visible(screen);
        _shown = screen;
        _lists.BeginFrame();
        _lists.Keep(screen.Open.Concat(screen.Handled).Concat(screen.Merged).Select(PressKey));
        _frames.Clear();
        _cutWraps.Clear();
        if (_known.Count > KnownCards)
        {
            _known.Clear();
        }
        foreach (var (card, node) in screen.Nodes)
        {
            _known[(card.Id, card.At)] = node;
        }
        return Build(screen);
    }

    /// <summary>One line of words in a wrap capped at one line: it ends in an ellipsis where the panel is narrower than the text (even by a cell), whole on hover.</summary>
    /// <remarks>A session's name in it that is a leg's worker carries the leg's tip (#954), as the same name does on the Sessions page.</remarks>
    private Layout.Node NameLine(string text) => WrappedProse.Of(text, 11f, Dim, maxLines: 1, legs: new LegText(Legs, null, Layout.DockSide.Left)).WithTooltip(text, Layout.DockSide.Left);

    /// <summary>The watchtower's block: who it is, how it is, and its Remote Control link.</summary>
    private List<Layout.Node> Watchtower(SessionRow row)
    {
        var (said, colour) = WatchtowerState(row);
        var blocks = new List<Layout.Node>
        {
            Layout.Builder.HStack(
                    Layout.Builder.Text("Watchtower", 18f, Bright).WAuto().Selectable(),
                    Layout.Builder.Spacer().WStar(),
                    Layout.Builder.Text(said, 12f, colour, TextAlign.Far).Selectable().WAuto())
                .RowH(30f),
            // One line that ends in an ellipsis, whole on hover, where the panel is narrower than the name: a plain text leaf is cut by the clip (wireframe sweep).
            NameLine($"{row.Name}{(row.ContextWindow > 0 ? $" · context {100.0 * row.ContextTokens / row.ContextWindow:0}%" : "")}").RowH(18f),
        };
        // The link's row is kept whether there is a link or not: the block is always as tall, so the cards under it never
        // move when the watchtower gains or loses its Remote Control, or a fresh one starts (SE1, 2026-10-24). A refusal
        // takes the link's place, in one line that ends in an ellipsis and is whole on hover (#2242).
        blocks.Add(row.RemoteControlUrl is { } url
            ? _links.OnLink(Layout.Builder.Text("Remote Control: open in the browser" + Followable.Away, 12f, ForYou).BgHover(CardHover)
                .Follows(new HitResult.ButtonHit("watchtower:rc"), _ => OnOpen?.Invoke(url))
                .RowH(20f), url)
            : row.RemoteControlRefused is { } refused
                ? RefusedLine(refused).RowH(20f)
                : Layout.Builder.Spacer().RowH(20f));
        blocks.Add(Layout.Builder.Spacer().RowH(10f));
        return blocks;
    }

    private Layout.Node RefusedLine(string reason)
    {
        var said = $"⚠ Remote Control refused: {reason.ReplaceLineEndings(" ")}";
        return WrappedProse.Of(said, 12f, Ring, maxLines: 1).WithTooltip(said, Layout.DockSide.Left);
    }

    /// <summary>
    /// How the watchtower is, said beside its name, and the colour that says it. A watchtower ends after each turn and the node
    /// wakes it for the next card: that is resting, not down. Said in the Ring colour as "ended", it read as dead (SE1,
    /// 2026-10-27); only an API error or a failure is trouble.
    /// </summary>
    private static (string Said, RGBAColor32 Colour) WatchtowerState(SessionRow row)
    {
        var state = row.State.ToString().ToLowerInvariant();
        return row switch
        {
            { State: SessionState.Working or SessionState.Waiting or SessionState.Idle } => (state, Live),
            { ApiError: { } error } => ($"{state}: {error}", Ring),
            { State: SessionState.Ended } => ("resting", Dim),
            _ => (state, Ring),
        };
    }

    /// <summary>
    /// The watchtower's block while none runs: as tall as a running one's, so the cards stay where they are. A node that says how it
    /// stands (<paramref name="said"/>, #2301) has its words under the name, wrapped whole, in place of "not running"; the block grows
    /// only where they need more than its two lines.
    /// </summary>
    private static List<Layout.Node> NoWatchtower(string? said)
    {
        var name = Layout.Builder.Text("Watchtower", 18f, Dim).Selectable().WAuto();
        if (said is null)
        {
            return
            [
                Layout.Builder.HStack(
                        name,
                        Layout.Builder.Spacer().WStar(),
                        Layout.Builder.Text("not running", 12f, Dim, TextAlign.Far).WStarUpToContent().Whole("not running"))
                    .RowH(30f),
                Layout.Builder.Spacer().RowH(18f),
                Layout.Builder.Spacer().RowH(20f),
                Layout.Builder.Spacer().RowH(10f),
            ];
        }
        return
        [
            Layout.Builder.HStack(name, Layout.Builder.Spacer().WStar()).RowH(30f),
            // As tall as the name line and the link's row of a running one, or as tall as the words where they are longer.
            Layout.Builder.HStack(WrappedProse.Of(said, 12f, Palette.Current.Bright), Layout.Builder.Spacer().WFixed(0f).HFixed(38f)).WStar().HAuto(),
            Layout.Builder.Spacer().RowH(10f),
        ];
    }

    // The node's words for a watchtower that does not run, the chat's own; null while it runs and from a node that says none.
    private string? DownSaid(CardsScreen screen) =>
        screen.Down is { } down ? Pilot.Commands.WatchtowerWords.Sentence(down, Clock(), PageTime.Zone) : null;

    // What a button's press is doing, by card id: working with the node, refused in its words. One helper for every button that asks the node.
    // Known gap (pilot#922): the key is the card id alone, so with two nodes that share an id a refusal or a working press on one shows on
    // the other. The dismissed set below is keyed by node and id; the press state still is not.
    internal Presses Presses { get; } = new();

    // The cards whose Dismiss was clicked and the node has not yet closed, by node and id (a merged panel's nodes may share an id, so an
    // id alone hid another node's card the person never dismissed). The row leaves the panel on the click: a snapshot taken before the
    // node's close still lists the card open, and would bring it back for a moment (PIL853). Swapped whole, as the presses are.
    // The key is CardsScreen.Key's, the same whether one node is shown or several, so a node joining or leaving keeps a pending dismiss hidden.
    private System.Collections.Immutable.ImmutableHashSet<(string? Node, string Id)> _dismissed = System.Collections.Immutable.ImmutableHashSet<(string? Node, string Id)>.Empty;

    /// <summary>Whether card <paramref name="cardId"/> of node <paramref name="node"/> (null: this window's) was dismissed here and is hidden until the node closes it or refuses, for a test or a dump.</summary>
    public bool DismissedPending(string cardId, string? node = null) => DismissedPending((node, cardId));

    /// <summary>The dismissed cards as a value that is the same for as long as they are (the set is swapped whole), for a kept part's key.</summary>
    internal object DismissedState => Volatile.Read(ref _dismissed);

    /// <summary><see cref="DismissedPending(string, string?)"/> by the card's <see cref="CardsScreen.KeyOf"/>.</summary>
    internal bool DismissedPending((string? Node, string Id) key) => Volatile.Read(ref _dismissed).Contains(key);

    /// <summary>
    /// Hides <paramref name="card"/> from the click of its Dismiss, until the node's close of it is read or <see cref="NoteRefused(string, string?, string?)"/>
    /// brings it back. The host sends every outcome of the dismiss back through that (<see cref="CardCommands.SendAsync"/>), or the card stays hidden.
    /// </summary>
    public void NoteDismissed(CardRow card)
    {
        var key = _shown.KeyOf(card);
        System.Collections.Immutable.ImmutableInterlocked.Update(ref _dismissed, d => d.Add(key));
        Changed?.Invoke();
    }

    /// <summary>
    /// A Dismiss of <paramref name="card"/> the host did not send (another press on the card was still with the node): its row comes back,
    /// unless a Dismiss of it is the press still working, whose answer will settle it.
    /// </summary>
    public void NoteNotSent(CardRow card)
    {
        if (WorkingOn(card) == DismissHit(card))
        {
            return;
        }
        var key = _shown.KeyOf(card);
        System.Collections.Immutable.ImmutableInterlocked.Update(ref _dismissed, d => d.Remove(key));
        Changed?.Invoke();
    }

    /// <summary>The hit id of <paramref name="card"/>'s Dismiss button, as the host names the press working.</summary>
    public static string DismissHit(CardRow card) => $"card:{card.Id}:dismiss";

    /// <summary>
    /// <paramref name="screen"/> as the panel and the flight page show it: without the cards dismissed here (<see cref="NoteDismissed"/>).
    /// A card the screen no longer lists open is closed, so its mark is dropped (the node's close arrived). Cheap and idempotent: the panel and
    /// the flight page both call it, whatever the other has done.
    /// </summary>
    internal CardsScreen Visible(CardsScreen screen)
    {
        var marked = Volatile.Read(ref _dismissed);
        if (marked.IsEmpty)
        {
            return screen;
        }
        var listed = screen.Open.Select(screen.KeyOf).Concat(screen.Hidden).ToHashSet();
        if (marked.Any(key => !listed.Contains(key)))
        {
            System.Collections.Immutable.ImmutableInterlocked.Update(ref _dismissed, d => d.Intersect(listed));
            marked = Volatile.Read(ref _dismissed);
        }
        return screen.Without(marked);
    }

    /// <summary>
    /// What node <paramref name="node"/> (null: this window's) said when it refused a button on its card <paramref name="cardId"/>, shown
    /// on the card in red until the card changes or closes; null clears it (the next press that went through). A refused Dismiss brings
    /// back this card alone (<see cref="NoteDismissed"/>), not another node's card of the same id, with the reason on it.
    /// The node is read when the press is sent (<see cref="NodeOf"/>), since the panel drawn by the time the answer comes holds other rows.
    /// </summary>
    public void NoteRefused(string cardId, string? node, string? why) => NoteRefused(PressKeyOf(node, cardId), (node, cardId), why);

    /// <summary><see cref="NoteRefused(string, string?, string?)"/> for <paramref name="card"/> of <paramref name="node"/> as it was marked when the press was sent.</summary>
    internal void NoteRefused(CardRow card, NodeMark? node, string? why) => NoteRefused(PressKeyOf(node?.Name, card.Id), CardsScreen.Key(node, card), why);

    private void NoteRefused(string pressKey, (string? Node, string Id) key, string? why)
    {
        Presses.NoteRefused(pressKey, why);
        if (why is not null)
        {
            System.Collections.Immutable.ImmutableInterlocked.Update(ref _dismissed, d => d.Remove(key));
        }
    }

    /// <summary>
    /// Marks the button <paramref name="action"/> (its hit id, <c>card:c9:1</c>) of card <paramref name="cardId"/> as with the
    /// node: it reads "…" and the card's buttons take no press until it is cleared (null), when the node has answered.
    /// </summary>
    public void NoteWorking(string cardId, string? action, string? node = null) => Presses.NotePending(PressKeyOf(node, cardId), action);

    /// <summary><see cref="NoteWorking(string, string?, string?)"/> for <paramref name="card"/>, under its node's key.</summary>
    public void NoteWorking(CardRow card, string? action) => Presses.NotePending(PressKey(card), action);

    // Cards whose detail fold is open, by id: swapped whole, as the presses are.
    private System.Collections.Immutable.ImmutableHashSet<string> _detailOpen = System.Collections.Immutable.ImmutableHashSet<string>.Empty;

    // The details written as markdown, as trees (#1441); their links open through this view's opener.
    private CardMarkdown.Cache? _markdownCache;
    private CardMarkdown.Cache _markdown => _markdownCache ??= new CardMarkdown.Cache(() => OnOpen);

    // Cards whose cut title or capped detail the person unfolded in place, by "<part>:<card id>": swapped whole, pruned with the cards.
    private System.Collections.Immutable.ImmutableHashSet<string> _textOpen = System.Collections.Immutable.ImmutableHashSet<string>.Empty;

    internal void ToggleText(string cardId, string part) =>
        System.Collections.Immutable.ImmutableInterlocked.Update(ref _textOpen, open => open.Contains($"{part}:{cardId}") ? open.Remove($"{part}:{cardId}") : open.Add($"{part}:{cardId}"));

    private bool TextOpenOn(string cardId, string part) => Volatile.Read(ref _textOpen).Contains($"{part}:{cardId}");

    /// <summary>A cut text a click unfolds whole and a second click folds: its own hit id (<c>card:id:titletext</c>, <c>card:id:detailtext</c>) and the hover background.</summary>
    private Layout.Node Unfoldable(Layout.Node node, string cardId, string part) =>
        node.BgHover(CardHover).Follows(new HitResult.ButtonHit($"card:{cardId}:{part}text"), _ => ToggleText(cardId, part));

    /// <summary>The cue under a cut text that it unfolds (the TUI has no hover, so nothing else says a click reads the rest): the fold's own ▸ and Dim ink.</summary>
    internal const string MoreCue = "▸ more";

    // The folded texts the last arrange really cut ("<part>:<card id>"): a length can only guess, as a title that may pass three lines at the
    // narrowest width fits at a wider one, so the cue follows the engine's own answer (a capped wrap's Truncated). Swapped whole.
    private System.Collections.Immutable.ImmutableHashSet<string> _cutTexts = System.Collections.Immutable.ImmutableHashSet<string>.Empty;

    // The capped wraps of the folded texts in the tree last built, by reference, to their key; cleared with the tree, as the frames are.
    private readonly Dictionary<Layout.Node, string> _cutWraps = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// A cut text in its folded form: the text, then <see cref="MoreCue"/> when the last arrange cut it (or <paramref name="dropped"/> says a
    /// part is left out whatever the width), the two one click target. The unfolded form has no cue.
    /// </summary>
    private Layout.Node Folded(Layout.Node node, string cardId, string part, bool dropped = false)
    {
        var key = $"{part}:{cardId}";
        WatchCut(node, key);
        // Always a child of the stack: the hover and the hit copy the node they are set on, and the cut is read off the watched reference.
        return Unfoldable(Layout.Builder.VStack(dropped || Volatile.Read(ref _cutTexts).Contains(key)
            ? [node, Layout.Builder.Text(MoreCue, 11f, Dim).RowH(16f)]
            : [node]).WStar().HAuto(), cardId, part);
    }

    private void WatchCut(Layout.Node node, string key)
    {
        switch (node)
        {
            case Layout.Node.Wrap wrap:
                _cutWraps[wrap] = key;
                // A card kept between frames skips this build: the cuts it declared are put back with it (KeptCard).
                _cutSink?.Add((wrap, key));
                break;
            case Layout.Node.Stack stack:
                foreach (var child in stack.Children)
                {
                    WatchCut(child, key);
                }
                break;
        }
    }

    /// <summary>
    /// Reads which folded texts the arrange cut: true when that changed, so the caller builds the tree again, which carries the cue where it
    /// belongs (the cue sits under the text, so the wrap and its cut are the same on that build and it settles there). The window rebuilds
    /// and arranges again before it paints (<see cref="Render"/>); the terminal, which arranges and paints the tree itself, redraws.
    /// </summary>
    internal bool NoteCut<T>(System.Collections.Immutable.ImmutableArray<Layout.ArrangedNode<T>> arranged) where T : struct, System.Numerics.INumber<T>
    {
        var cut = System.Collections.Immutable.ImmutableHashSet.CreateRange(arranged.Where(a => a.Truncated && _cutWraps.ContainsKey(a.Node)).Select(a => _cutWraps[a.Node]));
        // Only the texts of this tree are judged: a text unfolded or gone keeps no entry, and one folded again is judged on its next paint.
        if (cut.SetEquals(Volatile.Read(ref _cutTexts)))
        {
            return false;
        }
        Volatile.Write(ref _cutTexts, cut);
        return true;
    }

    // A session's ask starts with its detail unfolded (#2243): it holds the whole call that Allow once runs, so the fold is the person's to shut.
    private bool DetailIsOpen(CardRow card) => Volatile.Read(ref _detailOpen).Contains(card.Id) != (card.Kind == CardKinds.SessionAsk);

    internal void ToggleDetail(string cardId)
    {
        System.Collections.Immutable.ImmutableInterlocked.Update(ref _detailOpen, open => open.Contains(cardId) ? open.Remove(cardId) : open.Add(cardId));
        // Folding a card whose decoded files could not be read asks for them again when it is next unfolded.
        if (!Volatile.Read(ref _detailOpen).Contains(cardId))
        {
            System.Collections.Immutable.ImmutableInterlocked.Update(ref _decoded, asked =>
                asked.RemoveRange(asked.Where(a => a.Value.Answer is { } answer && FailureOf(answer) is not null && a.Key.EndsWith(PressKeyOf(null, cardId), StringComparison.Ordinal)).Select(a => a.Key)));
        }
    }

    /// <summary>
    /// Asks a card's node for the card with the files its script's encoded text unpacks to (<c>card-show</c>, #2127); the window and the terminal
    /// each wire it, hand the answer to the callback and then redraw. False, or no delegate, when there is no node to ask.
    /// </summary>
    public Func<CardRow, NodeMark?, Action<CardLookup>, bool>? FetchDecoded { get; set; }

    // One ask of a card's decoded files: the answer is set from the pool and read on the render thread.
    private sealed class DecodedAsk
    {
        private CardLookup? _answer;

        public CardLookup? Answer => Volatile.Read(ref _answer);

        public void Complete(CardLookup answer) => Volatile.Write(ref _answer, answer);
    }

    /// <summary>The most cards whose decoded files are kept; past it they are all let go, and an unfolded one asks again.</summary>
    private const int DecodedKept = 32;

    // The asks by press key (node and card id), and the decoded folds opened by "<card id>:<part>".
    private System.Collections.Immutable.ImmutableDictionary<string, DecodedAsk> _decoded = System.Collections.Immutable.ImmutableDictionary.Create<string, DecodedAsk>(StringComparer.Ordinal);
    private System.Collections.Immutable.ImmutableHashSet<string> _decodedOpen = System.Collections.Immutable.ImmutableHashSet<string>.Empty;

    private static string? FailureOf(CardLookup answer) => answer.Card is null ? answer.Refusal ?? "the node did not answer" : null;

    private void ToggleDecoded(string cardId, string part) =>
        System.Collections.Immutable.ImmutableInterlocked.Update(ref _decodedOpen, open => open.Contains($"{cardId}:{part}") ? open.Remove($"{cardId}:{part}") : open.Add($"{cardId}:{part}"));

    // The decoded files of an unfolded script card: asked for once, then drawn from the answer. Null when there is nothing to say: a script with
    // nothing encoded, an older node that sends none, or no node to ask.
    private Layout.Node? DecodedOf(CardRow card, NodeMark? node, ScriptCardDetail script)
    {
        var key = PressKeyOf(node?.Name, card.Id);
        if (!Volatile.Read(ref _decoded).TryGetValue(key, out var asked))
        {
            var ask = new DecodedAsk();
            if (FetchDecoded?.Invoke(card, node, ask.Complete) is not true)
            {
                return null;
            }
            asked = ask;
            System.Collections.Immutable.ImmutableInterlocked.Update(ref _decoded, all => (all.Count >= DecodedKept ? all.Clear() : all).SetItem(key, ask));
        }
        // A wait or a failure is said only where there is something to decode, so a plain script's card stays as it is.
        var encoded = script.DecodedRun.Count > 0 || script.DecodedOther.Count > 0 || script.NotRead.Count > 0
            || !string.Equals(ScriptText.Collapse(script.Script), script.Script, StringComparison.Ordinal);
        if (asked.Answer is not { } answer)
        {
            return encoded ? ScriptCodeView.Status("Reading the decoded files…", Palette.Current) : null;
        }
        if (FailureOf(answer) is { } failed)
        {
            return encoded ? ScriptCodeView.Status($"{ScriptCodeView.Warning} The decoded files could not be read: {ScriptText.CutLine(failed)}", Palette.Current) : null;
        }
        return answer.Card?.Decoded is { } decoded
            ? ScriptCodeView.Decoded(decoded, Palette.Current, card.Id,
                part => Volatile.Read(ref _decodedOpen).Contains($"{card.Id}:{part}"), part => ToggleDecoded(card.Id, part))
            : null;
    }

    /// <summary>Whether card <paramref name="cardId"/>'s detail fold is open, for a test or a dump.</summary>
    public bool DetailOpenOn(string cardId) => Volatile.Read(ref _detailOpen).Contains(cardId);

    /// <summary>The button of card <paramref name="cardId"/> whose press is with the node now, or null: the flight page reads it too.</summary>
    public string? WorkingOn(string cardId, string? node = null) => Presses.PendingOf(PressKeyOf(node, cardId));

    /// <summary><see cref="WorkingOn(string, string?)"/> for <paramref name="card"/>, under its node's key.</summary>
    public string? WorkingOn(CardRow card) => Presses.PendingOf(PressKey(card));

    /// <summary>The card's refusal as it stands, for a test or a dump; null when none.</summary>
    public string? RefusedOn(string cardId, string? node = null) => Presses.RefusedOf(PressKeyOf(node, cardId));

    /// <summary><see cref="RefusedOn(string, string?)"/> for <paramref name="card"/>, under its node's key.</summary>
    public string? RefusedOn(CardRow card) => Presses.RefusedOf(PressKey(card));

    // Where each card stood the last time the panel was built, by its press key: open, with an answer underway, or closed (gone from the open cards, or
    // held closed under the pointer). A card never seen has no entry. Read and written on the render thread only.
    private enum CardPhase { Open, Answering, Closed }

    private Dictionary<string, CardPhase> _phases = new(StringComparer.Ordinal);

    // The refusal text drawn on each card the last time it was, by its press key (node and card id). Render thread only.
    private readonly Dictionary<string, string> _refusalDrawn = new(StringComparer.Ordinal);

    /// <summary>How many cards' last phase <see cref="DropStaleRefusals"/> remembers, closed ones included (so a reopened card is known); past it the closed ones are forgotten.</summary>
    private const int PhasesKept = 512;

    /// <summary>
    /// Drops the kept refusal of a card the stream shows has moved on, so none outlives the state it was about (#792: a Merge refused while
    /// another answer was underway kept "was refused" on a card that then read answered or underway). It is the change that drops it, as
    /// the panel is built: a card that closed (gone from the open cards, or held closed under the pointer) or took an answer underway loses
    /// its refusal; so does one that comes back open after being closed, if the refusal was drawn. A refusal not yet drawn is the
    /// outcome of the press whose answer closed the card and reopened it (the node reopens a card whose choice it refused, and the press's
    /// answer may land before or after that event), so it is kept to be drawn. Nothing is dropped when an answer ends without closing the
    /// card (refused, cut off): what the node said then is the refusal. A refusal that lands while the card still reads answering is kept
    /// too, as the stream may not have shown the answer's end yet; the card does not draw it until it does (see <see cref="Card"/>).
    /// </summary>
    private void DropStaleRefusals(CardsScreen screen)
    {
        var now = new Dictionary<string, CardPhase>(StringComparer.Ordinal);
        foreach (var card in screen.Open)
        {
            now[PressKeyOf(screen.NodeOf(card)?.Name, card.Id)] = _closed.Contains(card) ? CardPhase.Closed : card.Answering is not null ? CardPhase.Answering : CardPhase.Open;
        }
        foreach (var card in screen.Merged)
        {
            now.TryAdd(PressKeyOf(screen.NodeOf(card)?.Name, card.Id), CardPhase.Closed);
        }
        foreach (var id in _phases.Keys)
        {
            now.TryAdd(id, CardPhase.Closed);
        }
        foreach (var (id, phase) in now)
        {
            if (Presses.RefusedOf(id) is not { } refusal)
            {
                _refusalDrawn.Remove(id);
                continue;
            }
            if (!_phases.TryGetValue(id, out var before) || before == phase)
            {
                continue;
            }
            var moved = phase switch
            {
                CardPhase.Closed or CardPhase.Answering => true,
                CardPhase.Open => before == CardPhase.Closed && _refusalDrawn.TryGetValue(id, out var drawn) && drawn == refusal,
                _ => false,
            };
            if (moved)
            {
                Presses.NoteRefused(id, null);
                _refusalDrawn.Remove(id);
            }
        }
        if (now.Count > PhasesKept)
        {
            foreach (var id in now.Where(p => p.Value == CardPhase.Closed).Select(p => p.Key).ToList())
            {
                now.Remove(id);
            }
        }
        _phases = now;
    }

    /// <summary>The panel's foot, which stays in view while the cards above scroll: the way into the chat with the watchtower.</summary>
    private Layout.Node Foot(CardsScreen screen)
    {
        var rows = new List<Layout.Node> { Layout.Builder.Spacer().RowH(6f) };
        if (DownSaid(screen) is { } said)
        {
            rows.Add(WrappedProse.Of(said, 11f, Ring));
        }
        else if (screen.Watchtower is null)
        {
            rows.Add(Layout.Builder.Text("no watchtower is running; a message starts one", 10f, Ring).Selectable().RowH(16f));
        }
        rows.Add(Layout.Builder.Text("Tasks", 18f, Bright).Selectable().RowH(30f));
        var cleanUp = Presses.Button(CleanUpKey, CleanUpKey,
            () => Layout.Builder.Button("Clean up", Layout.ButtonKind.Standard, () =>
            {
                if (OnCleanUp is { } send)
                {
                    _ = Presses.PressAsync(CleanUpKey, CleanUpKey, _ => send());
                }
            }, UiThemes.Current, hit: new HitResult.ButtonHit(CleanUpKey)),
            _ => Dead("Sent to the watchtower…"));
        rows.Add(Layout.Builder.WrapH(
                Layout.Builder.Button("Chat with the watchtower", Layout.ButtonKind.Standard, () => OnChat?.Invoke(), UiThemes.Current, hit: new HitResult.ButtonHit("cards:chat")).WStarUpToContent().WithTooltip("Chat with the watchtower"),
                cleanUp.WStarUpToContent().WithTooltip(WatchtowerAsks.CleanUp))
            .WithGap(8f).WithLineGap(4f).WStar());
        if (Presses.RefusalLine(CleanUpKey, 11f, Ring, DetailLines) is { } refusal)
        {
            rows.Add(refusal);
        }
        rows.Add(Layout.Builder.Spacer().RowH(6f));
        return Layout.Builder.VStack([.. rows]).Pad(Gutter, 4f).Bg(CardBg).WStar().HAuto();
    }

    public override bool HandleInput(InputEvent evt) => evt is InputEvent.KeyDown key && _links.HandleKey(key, this);

    /// <summary>The window's gallery: the picture of a card's image is fetched, decoded and painted through it, as a flight's attachments are.</summary>
    public AttachmentGallery Gallery { get; set; } = new();

    /// <summary>What a card's image is called under its thumbnail and in the viewer.</summary>
    internal const string ImageTitle = "Screenshot";

    // Each card's node, kept across frames while what its build reads stands (DIR.Lib KeptRows, as SessionsView; PIL1443): a repeat frame builds only the
    // cards whose key changed. One set for the panel's cards and one for the Notifications page's rows, each given its EndFrame once a frame so a card that
    // is gone is let go. A handler inside a card reads its state when it runs (the card it holds is part of the key, so a changed card is a new build).
    private readonly KeptRows<string, CardKey> _keptPanel = new();
    private readonly KeptRows<string, CardKey> _keptPage = new();
    private List<(Layout.Node Wrap, string Key)>? _cutSink;
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<Layout.Node, List<(Layout.Node Wrap, string Key)>> _keptCuts = new();

    /// <summary>How many cards of the panel were built since the view was made: the observable for "an unchanged card builds nothing".</summary>
    internal int PanelCardBuilds => _keptPanel.Builds;

    /// <summary>How many rows of the Notifications page were built since the view was made.</summary>
    internal int PageCardBuilds => _keptPage.Builds;

    /// <summary>Called once a frame after the Notifications page built its rows: a row that was not asked for is let go.</summary>
    internal void EndPageRows() => EndRows(_keptPage);

    private readonly HashSet<(object Rows, string Slot)> _slotsAsked = [];

    private void EndRows(KeptRows<string, CardKey> rows)
    {
        rows.EndFrame();
        // A frame builds the panel or the page, not both: one frame's slots are cleared whole.
        _slotsAsked.Clear();
    }

    /// <summary>Everything a card's build reads: the card and its node, how it is drawn, what the panel keeps for it, and what is read of the window.</summary>
    private sealed record CardKey(string Slot, CardRow? Card, NodeMark? Node, string Mode, CardLocal Local, bool? Steer, object? Session,
        PlayChoice? Play, bool OnChatPage, bool CanTell, string? Focus, PullRequestsRow? PullRequests,
        Func<string, IReadOnlyList<IdeaLink>>? IdeaLinks, long ClockMinute, object Dismissed, object Refused, TimeSpan StaleAfter, LegBook Legs,
        int Repeats, bool Narrow, bool Grid, Same CutTexts, Same Palette, Same Theme);

    /// <summary>What the view keeps for one card.</summary>
    private readonly record struct CardLocal(bool Hover, bool TitleHover, bool Detail, bool TitleText, bool DetailText, string? Words, bool WordsActive, string? Pending, string? Refused, bool Lit, bool Focused, object? Asked, bool Answered, object DecodedOpen);

    private CardLocal LocalOf(CardRow card, string pressKey)
    {
        var words = _words.TryGetValue(card.Id, out var input) ? input : null;
        var asked = Volatile.Read(ref _decoded).GetValueOrDefault(pressKey);
        return new CardLocal(_hoverCard == card.Id, IsHovered(new HitResult.ButtonHit($"card:{card.Id}:title")), Volatile.Read(ref _detailOpen).Contains(card.Id),
            TextOpenOn(card.Id, "title"), TextOpenOn(card.Id, "detail"), words?.Text, words?.IsActive ?? false, Presses.PendingOf(pressKey), Presses.RefusedOf(pressKey),
            HighlightedCard == card.Id, Focused(card), asked, asked?.Answer is not null, Volatile.Read(ref _decodedOpen));
    }

    // Whether the card may be kept: a press with the node, a taken or done mark (each lapses on a timer), a choice list (its keys are declared as it builds), a thumbnail
    // (it loads on its own) and the numbered rows are built every frame, as before.
    private bool Keepable(CardRow card, string pressKey) =>
        !_lists.HasKeys && !ChoiceListRule.IsList(card) && card.Attachment is not { Length: > 0 }
        && Presses.PendingOf(pressKey) is null && Presses.MarkOf(pressKey) is null && !Presses.IsTaken(pressKey);

    // closedRow: the Notifications page's quiet line of a closed card (ClosedRow), which reads none of what a card's buttons, hover, folds and links read (the hover of a job's
    // title apart), so its key holds none of it and a long history costs a comparison a row.
    private Layout.Node KeptCard(KeptRows<string, CardKey> rows, string slot, CardRow card, NodeMark? node, string mode, bool panel, bool closedRow, Func<Layout.Node> build, bool byMode = false)
    {
        var pressKey = PressKeyOf(node?.Name, card.Id);
        // A slot asked for twice in one frame (the same card listed twice) is the second time built and not kept: one node is never two places of a tree.
        if (!Keepable(card, pressKey) || !_slotsAsked.Add((rows, slot)))
        {
            return build();
        }
        // A closed row about a job has its title as a link, lit on hover: the one thing of the window it reads.
        var local = !closedRow ? LocalOf(card, pressKey)
            : JobLinks.Of(card) is null ? default : default(CardLocal) with { TitleHover = IsHovered(new HitResult.ButtonHit($"card:{card.Id}:title")) };
        var key = new CardKey(slot, byMode ? null : card, node, mode, local,
            !closedRow && node is { Here: false } ? CanSteer?.Invoke(node) : null, closedRow ? null : TranscriptOf?.Invoke(card),
            // The sessions and flights a card's transcript and leg are found in are in the key as what was found (the session above, and the legs), not as the screens.
            Play?.Choice, OnChatPage, CanTell, Focus, PullRequests, IdeaLinks, closedRow ? 0 : Clock().UtcTicks / TimeSpan.TicksPerMinute, Volatile.Read(ref _dismissed), Presses.RefusedState,
            StaleCardAfter, Legs, PageRepeats?.Invoke() ?? 1, PageNarrow?.Invoke() ?? false, PageGrid?.Invoke() ?? false,
            new Same(Volatile.Read(ref _cutTexts)), new Same(Palette.Current), new Same(UiThemes.Current));
        var node2 = rows.Row(slot, key, _ =>
        {
            var sink = new List<(Layout.Node Wrap, string Key)>();
            var outer = _cutSink;
            _cutSink = sink;
            try
            {
                var built = build();
                _keptCuts.AddOrUpdate(built, sink);
                return built;
            }
            finally
            {
                _cutSink = outer;
            }
        });
        // Put back what the build declared into the tables cleared with each tree: the frame of a panel card, and the cuts of its folded texts.
        if (panel)
        {
            _frames[node2] = card.Id;
        }
        if (_keptCuts.TryGetValue(node2, out var cuts))
        {
            foreach (var (wrap, cutKey) in cuts)
            {
                _cutWraps[wrap] = cutKey;
            }
        }
        return node2;
    }

    internal Layout.Node Build(CardsScreen screen)
    {
        // Drop the fold state of cards that are gone.
        var here = screen.Open.Concat(screen.Merged).Select(c => c.Id).ToHashSet();
        System.Collections.Immutable.ImmutableInterlocked.Update(ref _detailOpen, open => open.Any(id => !here.Contains(id)) ? open.Intersect(here) : open);
        System.Collections.Immutable.ImmutableInterlocked.Update(ref _textOpen, open => open.Any(k => !here.Contains(k[(k.IndexOf(':') + 1)..])) ? open.Except(open.Where(k => !here.Contains(k[(k.IndexOf(':') + 1)..]))) : open);
        DropStaleRefusals(screen);
        // One that has ended says nothing about what comes: the node's words take its block.
        var down = DownSaid(screen);
        var blocks = down is null && screen.Watchtower is { } tower ? Watchtower(tower) : NoWatchtower(down);
        blocks.Add(Layout.Builder.Text("For you", 18f, Bright).Selectable().RowH(30f));
        blocks.Add(_waiting.Count == 0
            ? Layout.Builder.Text(screen.Summary, 12f, Dim).Selectable().RowH(20f)
            // The summary takes what the dots leave, and the dots are a few with "+N" past them: with the summary at its own width
            // and a dot per card, a long summary or many waiting cards pushed the dots past the panel's edge (DE1, c11514).
            : Layout.Builder.HStack([
                    Layout.Builder.Text(screen.Summary, 12f, Dim).Selectable().WStar(),
                    .. _waiting.Take(WaitingDots).Select(Waiting),
                    .. _waiting.Count > WaitingDots
                        ? [Layout.Builder.Text($"+{_waiting.Count - WaitingDots}", 12f, Dim, TextAlign.Center).Pad(2f, 0f).WAuto()
                            .WithTooltip(string.Join("\n", _waiting.Skip(WaitingDots).Select(c => $"new: {Titled(c)}")), Layout.DockSide.Left)]
                        : Array.Empty<Layout.Node>()])
                .RowH(20f));
        // The head (watchtower, For you, the summary) declares no border: cards sit with no gap between them, so the space a rule would
        // keep from the first card is zero, and a rule there lands on the card's own top edge and reads as a stray line on it (PIL1094).
        // The first card's frame already separates the head from the cards, in units and in cells alike. The panel's left border keeps off
        // the frames by the Gutter pad, and the foot below the scroll area declares only a fill, so neither needed a change.
        blocks = [Layout.Builder.VStack([.. blocks]).WStar().HAuto()];
        // No gap between cards: each card's own border separates it from the next, in units and in cells alike (a gap of a few
        // units is under one cell row and vanishes in the terminal).
        foreach (var card in screen.Open)
        {
            // A card that merged while the panel was held reads Merged where it stood (#1801), not closed there and merged again below.
            var at = screen.NodeOf(card);
            blocks.Add(screen.MergedHere.Contains(card)
                ? KeptCard(_keptPanel, $"m:{at?.Name}/{card.Id}", card, at, "merged", panel: true, closedRow: false, () => Card(card, at, closed: true, merged: true))
                : _closed.Contains(card)
                    ? KeptCard(_keptPanel, $"o:{at?.Name}/{card.Id}", card, at, "closed", panel: true, closedRow: false, () => Card(card, at, closed: true))
                    : KeptCard(_keptPanel, $"o:{at?.Name}/{card.Id}", card, at, "open", panel: true, closedRow: false, () => Card(card, at, closed: false)));
        }
        // A merge that finished a moment ago reads Merged where it was, then goes: closed, so nothing on it can be pressed.
        foreach (var card in screen.Merged)
        {
            var at = screen.NodeOf(card);
            blocks.Add(KeptCard(_keptPanel, $"m:{at?.Name}/{card.Id}", card, at, "merged", panel: true, closedRow: false, () => Card(card, at, closed: true, merged: true)));
        }
        EndRows(_keptPanel);
        // A node out of reach leaves the panel, one dim line each at the foot of For you: a click opens its row on the Fleet page.
        foreach (var held in screen.Held)
        {
            blocks.Add(Layout.Builder.Spacer().RowH(8f));
            blocks.Add(HeldLine(held));
        }
        if (screen.Handled.Count > 0)
        {
            blocks.Add(Layout.Builder.Spacer().RowH(16f));
            // In play, what is handled is out of the way: one line with its count, a click opens the list (and shuts it again).
            var folds = Play is { Choice: not PlayChoice.Everything };
            if (folds)
            {
                blocks.Add(Layout.Builder.Text($"{(HandledOpen ? "▾" : "▸")} Handled · {screen.Handled.Count}", 13f, Dim)
                    .BgHover(CardHover)
                    .Follows(new HitResult.ButtonHit("cards:handled"), _ => HandledOpen = !HandledOpen)
                    .RowH(22f));
            }
            else
            {
                blocks.Add(Layout.Builder.Text("Handled", 13f, Dim).Selectable().RowH(22f));
            }
            if (screen.HistoryComing && (!folds || HandledOpen))
            {
                blocks.Add(Layout.Builder.Text("Older handled cards are coming from the node", 12f, Dim).Selectable().RowH(20f));
            }
            foreach (var card in folds && !HandledOpen ? Enumerable.Empty<CardRow>() : screen.Handled)
            {
                var said = screen.NodeOf(card) is { } node ? $"{node.Name} · {Titled(card)}" : Titled(card);
                // A stray the node ended is a Handled line: the job it names is a link there too, the line wrapped so the id is never cut off it.
                var line = NamedJob(card) is { } job && said.Split(' ').Any(word => JobLinks.Is(word, job))
                    ? WrappedProse.Of(said, 12f, Dim, link: word => JobLinks.Is(word, job) ? JobLink(card, job, word + " ", 12f, CardBg).WAuto() : null).HAuto()
                    : Layout.Builder.Text(said, 12f, Dim).Selectable().RowH(20f);
                blocks.Add(line);
                if (CommitLinkRow(card, $"handled:{card.Id}") is { } handledCommits)
                {
                    blocks.Add(handledCommits);
                }
                if (IdeaLinkRow($"{card.Title}\n{card.Detail}", $"handled:{card.Id}") is { } handledLinks)
                {
                    blocks.Add(handledLinks);
                }
            }
        }
        var stack = Layout.Builder.VStack([.. blocks]).WithScroll(_scroll).Pad(Gutter, 10f).Stretch();
        // A card's image opens full size over the panel (the page beside it does not draw a second viewer for it).
        return _links.Over(WithPageSelection(Layout.Builder.VStack(CanTell && !OnChatPage ? [stack, Foot(screen)] : [stack]).Bg(PanelBg).BorderLeft(Edge, EdgeWidth).Stretch()));
    }

    /// <summary>The panel's line for a node out of reach: dim, two lines at most, the whole text on hover once it is cut.</summary>
    private Layout.Node HeldLine(HeldNode held)
    {
        // Not selectable: the whole row is a press (it opens the node on the Fleet page) and a drag would fight it.
        var line = WrappedProse.Of(held.Shown, 11f, HeldText, HeldLines, selectable: false)
            .BgHover(CardHover)
            .Follows(new HitResult.ButtonHit($"cards:node:{held.Node.Key}"), _ => OnFleet?.Invoke(held.Node));
        // Also on hover when it is not cut: the click's way, which the dim line alone does not say.
        return line.WithTooltip(held.Cut ? held.Line : $"{held.Line}. Open {held.Node.Name} on the Fleet page.", Layout.DockSide.Left);
    }

    /// <summary>
    /// The held line's words: dim, but a step up from <see cref="Dim"/>, whose 3.9:1 on <see cref="CardHover"/> is short of 4.5:1 where the
    /// line, a click, is lit under the pointer. 6.6:1 on the panel and 5.1:1 on the hover.
    /// </summary>
    private static RGBAColor32 HeldText => Palette.Current.HeldText;

    /// <summary>How many lines a node's held line may take: its counts are what it is for, so it wraps rather than hides them.</summary>
    internal const int HeldLines = 2;

    /// <summary>How many lines a card's summary may take: none cut. It is the card's body, and the part that says what each choice does is its end.</summary>
    internal const int SummaryLines = 0;

    /// <summary>How many lines a card's detail may take before it is cut.</summary>
    internal const int DetailLines = 3;

    /// <summary>
    /// How many a merge card's detail may take: what an armed merge says (who waits, how to switch on auto-merge) and why a
    /// disarmed one failed (which check, what to do) run past three lines in the panel, and are what the person reads it for.
    /// </summary>
    internal const int MergeDetailLines = 8;

    /// <summary>How many lines of its summary a toast shows.</summary>
    internal const int ToastSummaryLines = 3;


    /// <summary>How many lines a card's title may take: it says what happened and to what (an overlap's names both flights, the shared files and the choice), which one clipped row loses (pilot#677).</summary>
    // Known gap (pilot#923): a title cut by this cap shows no ellipsis in a capture (the whole text is on hover in the live window only).
    internal const int TitleLines = 3;

    /// <summary>The cap on a card's detail: more for a card that offers a merge, and for an overlap's, which says what each of its choices does.</summary>
    internal static int DetailLinesOf(CardRow card) =>
        card.Choices.Any(c => c.Verb == Verbs.Merge) || card.Kind is "pr-ready" or "merge-failed" or CardKinds.Overlap ? MergeDetailLines : DetailLines;

    // Past these a card's title or detail may well be cut in the panel (a title is three lines, a detail three), so it carries
    // its whole text as hover text, opening to the left, into the window rather than off its edge. DIR.Lib's capped wrap
    // drops the words past its last line with no "…" (SharpAstro/DIR.Lib#155), so the hover text is the only way to read
    // the rest (TIA1818's ring, SE1 2026-10-25).
    // A title of about 26 characters to the line, three lines, at the panel's narrowest; judged short of that, so a cut is never without it.
    private const int TitleFits = 60;
    private const int DetailFits = 120;

    /// <summary>
    /// What a line of a card's text is judged to hold when its words are made: generous for the panel (about sixty characters at
    /// 11pt, 340 wide), so a capped text is cut only well past what its lines could show, and a frame fits a bounded few leaves.
    /// </summary>
    internal const int LineChars = 75;

    /// <summary>
    /// The longest summary made into leaves (it has no line cap): the node's own ceiling on a summary (<c>CardSummaries.MaxLength</c>), so
    /// every summary the node keeps is drawn whole, and only a longer text from elsewhere is cut, its whole text on hover. A bound all the
    /// same, so a frame fits a bounded few leaves however long the text.
    /// </summary>
    internal const int SummaryChars = 600;

    private static Layout.Node Whole(Layout.Node node, string text, bool cut) => cut ? node.WithTooltip(text, Layout.DockSide.Left) : node;

    /// <summary>The legs the window knows (<see cref="PilotChrome{TSurface}.Legs"/>): a leg named in a card's text says what the leg is for, its state and its flight.</summary>
    public LegBook Legs { get; set; } = LegBook.Empty;

    private Layout.Node LegLink(CardRow card, CardLeg leg, string text, float size) =>
        LegName.WithLegTip(Layout.Builder.Text(text, size, Link)
            .BgHover(CardHover)
            .Follows(new HitResult.ButtonHit($"card:{card.Id}:leg"), _ => OnLeg?.Invoke(leg.Code, leg.Leg)), null, Legs.Tip(leg.Code, leg.Leg), Layout.DockSide.Left);

    /// <summary>
    /// What a card's words are built with: the legs its text names with their tips, the link the first mention of its own leg becomes, and the
    /// link the first mention of the job a stray card names becomes (null where the card names none).
    /// </summary>
    private sealed record CardLinks(LegText Legs, Func<float, Func<string, LegNamed, Layout.Node?>> Link, Func<float, Func<string, Layout.Node?>?> Job);

    /// <summary>The job id a stray card names (<see cref="JobLinks.Named"/>), as a link to it: a place of the app, so with no ↗.</summary>
    private Layout.Node JobLink(CardRow card, string job, string text, float size, RGBAColor32 fill) =>
        Layout.Builder.Text(text, size, LinkInk(fill))
            .BgHover(CardHover)
            .Follows(new HitResult.ButtonHit($"card:{card.Id}:job"), _ => OnJob?.Invoke(card, job));

    // A link ink that reads on fill and lit too; Night is red-only (#406), so it lightens toward pure red there.
    private static RGBAColor32 LinkInk(RGBAColor32 fill)
    {
        var reach = ReferenceEquals(Palette.Current, Palette.Night) ? Palette.NightPureRed : Bright;
        return Contrast.Readable(Contrast.Readable(Link, fill, reach), CardHover, reach);
    }

    // The job a stray card names, where the host has a page to open it on.
    private string? NamedJob(CardRow card) => OnJob is null ? null : JobLinks.Named(card);

    /// <summary>The card's title as shown: a landed flight's starts with 🛬. The node's title is left as it raised it.</summary>
    internal static string Titled(CardRow card) => card.Kind == "landed" ? $"🛬 {card.Title}" : card.Title;

    /// <summary>How far a closed card's fill, edge and an event's head are toned toward the plain raised ground and the dim ink: History reads as past, its hue kept.</summary>
    internal const double ClosedTone = 0.5;

    /// <summary>The most waiting cards drawn as dots; the rest are one "+N" with their titles on hover.</summary>
    internal const int WaitingDots = 3;

    /// <summary>A card raised while the panel is held: a dot in its bin's colour, its title on hover, until the pointer leaves.</summary>
    private static Layout.Node Waiting(CardRow card) =>
        Layout.Builder.Text("●", 12f, card.Bin == CardBin.Ring ? Ring : ForYou, TextAlign.Center).Pad(2f, 0f).WAuto()
            .WithTooltip($"new: {Titled(card)}", Layout.DockSide.Left);

    /// <param name="closed">Closed while the panel was held: drawn where and as it was, marked closed, its buttons dead.</param>
    /// <param name="merged">A merge that finished a moment ago (<see cref="CardsScreen.Merged"/>): in the live green, marked merged, with only its Merged chip.</param>
    /// <param name="fit">Where the card is drawn (<see cref="CardFit"/>): the one component lays out the same parts in the same order for each; only the width it
    /// is given and the fit differ. A toast draws no frame and no buttons of its own (the library's toast frame and button row carry them); the panel's and the
    /// page's frame come from the toast's tokens.</param>
    /// <param name="nodeName">The node's name where the caller has no <see cref="NodeMark"/> (a toast knows it by name).</param>
    /// <param name="cutShort">A toast's card whose parts the toast leaves out ends in a link to the Notifications page.</param>
    /// <param name="toPage">What that link, and the fold of the detail a toast never shows, open.</param>
    private Layout.Node Card(CardRow card, NodeMark? node, bool closed = false, bool merged = false, CardFit fit = CardFit.Panel,
        string? nodeName = null, bool cutShort = false, Action? toPage = null, string? kindWord = null, string? when = null, NotificationSeverity? severityOf = null, bool isEvent = false)
    {
        var toast = fit == CardFit.Toast;
        var full = fit == CardFit.Page;
        var nodeLabel = node?.Name ?? nodeName;
        // The frame's tokens: the toast's fill and edge for the card's severity, toned toward the plain raised ground on a closed card (the
        // history), so it reads as past while an event keeps its severity's hue.
        var tokens = NotificationsHost.Colors();
        var severity = severityOf ?? (card.Bin == CardBin.Ring ? NotificationSeverity.Warn : NotificationSeverity.Info);
        var fill = closed ? Contrast.Mix(tokens.TintedFill(severity), tokens.Raised, ClosedTone) : tokens.TintedFill(severity);
        // The dim ink a closed card's words are drawn in: Dim as it is where it reads at AA on the toned fill, else a step toward Bright (Dim is 4.49:1 on the success tone).
        // A palette with no ink that reaches AA on the fill (Night: red on black) keeps Dim, so a closed card stays dimmer than an open one.
        var closedInk = Contrast.Ratio(Bright, fill) < Contrast.AA ? Dim : Contrast.Readable(Dim, fill, Bright);
        // A closed card's head, title and summary are dim; an event's head keeps its severity's hue, toned toward the dim ink but still read at AA on its fill.
        var accent = merged ? Live
            : closed ? severityOf is { } closedSev ? Contrast.Readable(Contrast.Mix(SeverityInk(closedSev), Dim, ClosedTone), fill, closedInk) : closedInk
            : severityOf is { } sev ? SeverityInk(sev) : card.Bin == CardBin.Ring ? Ring : ForYou;
        var leg = CardLeg.Of(card);
        // The first place the leg's name is in the title or the summary is the link; a later one is plain, so one card has one link to its leg.
        var linked = false;
        // The job a stray card names, linked the same way: once, where it is first named in the title or the summary.
        var named = NamedJob(card);
        var jobLinked = false;
        var legs = new LegText(Legs, leg?.Code, Layout.DockSide.Left, leg is { } own ? new CardLegLookup(Legs, own) : null);
        var linker = new CardLinks(legs, size => (word, hit) =>
        {
            if (linked || leg is not { } about || hit.Code != about.Code || hit.Leg != about.Leg)
            {
                return null;
            }
            linked = true;
            // Always read as code/leg: a bare leg name in the node's sentence ("Redo leg parser ...") is shown with its flight, as the TUI has no hover to say which.
            var shown = word.TrimEnd();
            var bare = LegWords.Bare(shown);
            var at = shown.IndexOf(bare, StringComparison.Ordinal);
            return LegLink(card, about, shown[..at] + about + shown[(at + bare.Length)..] + " ", size).WAuto();
        }, size => named is not { } job ? null : word =>
        {
            if (jobLinked || !JobLinks.Is(word, job))
            {
                return null;
            }
            jobLinked = true;
            return JobLink(card, job, word + " ", size, Lit(card) ?? fill).WAuto();
        });
        // The page's row is the toast's frame (NotificationToast): its own text sizes, the node and time at its right, and no kind line.
        var titleSize = !full ? 14f : closed ? NotificationToast.ClosedTitleSize : NotificationToast.OpenTitleSize;
        var summarySize = full ? NotificationToast.SummarySize : 12f;
        var grid = full && (PageGrid?.Invoke() ?? false);
        var repeats = full ? Math.Max(1, PageRepeats?.Invoke() ?? 1) : 1;
        var whenText = when ?? card.At.ToLocalTime().ToString("HH:mm");
        var meta = string.Join(" · ", new[] { nodeLabel, whenText, StaleMark(card), repeats > 1 ? $"×{repeats}" : null }.Where(s => !string.IsNullOrEmpty(s)));
        if (full && closed && !merged)
        {
            return ClosedRow(card, node, severity, fill, closedInk, linker, titleSize, summarySize, meta, tokens, grid ? GridMeta(null, nodeLabel, whenText, repeats, closedMark: true) : null, () => jobLinked);
        }
        var head = Layout.Builder.Text($"{(merged ? "merged" : kindWord ?? (card.Bin == CardBin.Ring ? "RING" : "for you"))}{(nodeLabel is null ? "" : $" · {nodeLabel}")}{(when is null ? "" : $" · {when}")}{(closed && !merged ? " · closed" : "")}", 10f, accent).Selectable();
        // lines[0] is the page row's empty head (a zero-height spacer); the narrow branch skips it and the grid branch reads lines[1] and on, so insert nothing before it.
        var lines = new List<Layout.Node>
        {
            // The stale age (#736) is a word of its own beside the head, so the head says the same whatever the clock reads.
            full ? Layout.Builder.Spacer().RowH(0f)
            // The head, its stale age and the id wrap onto a second line where the panel is narrow, never over one another.
            : Layout.Builder.WrapH(
                    [head.WAuto(),
                     .. StaleMark(card) is { } staleMark ? new[] { Layout.Builder.Text($"· {staleMark}", 10f, accent).Selectable().WAuto() } : [],
                     IdTag(card, fill)]).WithGap(6f).WithLineGap(2f).WStar(),
            // A card about a page (its PR) has its title as the link to it, as a hyperlink reads: where the eye goes first.
            // Marked as a link to elsewhere, so it reads as "open the page", never as an action of its own. A waiting
            // session's link is its button, Answer in the browser, so its title is no second one.
            Title(card, linker, closed && !merged ? closedInk : Bright, titleSize),
        };
        // A title of several lines is set off from the detail under it.
        lines.Add(Layout.Builder.Spacer().RowH(4f));
        // The summary is the card's body; the raw detail is folded under it. A card from an old node has no summary and shows its detail as before.
        var summary = card.Summary is { Length: > 0 } said ? said : null;
        if (summary is not null)
        {
            // Drawn whole, each of its lines a paragraph (CardSummaryLines): a design card's question, each option by its tag and why it
            // rings read as a list, never run together and never cut with the rest only on hover (the owner, 2026-11-22).
            // A pairing's is whole on the toast too, and no dimmer than on the panel: it says what a person has to know of the machine that asks.
            lines.Add(toast
                ? card.Pairing is null ? WrappedProse.Of(summary, 12f, Dim, ToastSummaryLines, selectable: false, legs: linker.Legs) : WrappedProse.Of(summary, 12f, Contrast.Readable(Body, fill, Bright), selectable: false)
                : Whole(WrappedProse.Lines(CardSummaryLines.Of(WrappedProse.Bound(summary, SummaryChars)), summarySize, closed && !merged ? closedInk : Body, link: linker.Job(summarySize), legs: linker.Legs, legLink: linker.Link(summarySize)), summary, summary.Length > SummaryChars));
        }
        // The leg's name was not in the words above: a small link row of its own, so the leg is one click away all the same.
        if (leg is { } ofLeg && !linked)
        {
            lines.Add(LegLink(card, ofLeg, ofLeg.ToString(), 12f).RowH(20f));
        }
        // The same for a job that only the detail names.
        if (named is { } unsaid && !jobLinked)
        {
            lines.Add(Layout.Builder.HStack(JobLink(card, unsaid, $"job {unsaid}", 12f, Lit(card) ?? fill).WAuto()).RowH(20f));
        }
        // The page draws no detail line the summary already says (the stray card's Reason line repeated its summary): a detail of nothing else has no fold.
        Layout.Node? detailLink = null;
        var shownDetail = card.Detail is { Length: > 0 } rawDetail && full && summary is not null
            ? string.Join('\n', rawDetail.Split('\n').Where(l => !string.IsNullOrWhiteSpace(l) && !summary.Split('\n').Any(x => x.Trim() == l.Trim())))
            : card.Detail;
        // What a pairing lets in is said where the codes are typed, and not on its card.
        if (card.Pairing is null && shownDetail is { Length: > 0 } detail && detail != summary)
        {
            // A toast never shows the detail: its fold is shut and opens the page, which lists the card.
            var unfolded = !toast && (summary is null || DetailIsOpen(card));
            if (summary is not null)
            {
                var fold = Layout.Builder.Text($"{(unfolded ? "▾" : "▸")} Detail", full ? NotificationToast.MetaSize : 11f, grid ? Contrast.Readable(Link, fill, Bright) : Dim).BgHover(CardHover);
                var foldNode = (toast
                    ? fold.Follows(new HitResult.ButtonHit($"toast:{card.Id}:detail"), _ => toPage?.Invoke())
                    : fold.Follows(new HitResult.ButtonHit($"card:{card.Id}:detail"), _ => ToggleDetail(card.Id)))
                    .RowH(20f);
                if (grid && !closed)
                {
                    detailLink = foldNode; // the grid card's Detail sits at the right of its buttons
                }
                else
                {
                    lines.Add(foldNode);
                }
            }
            if (unfolded)
            {
                // Wraps within the panel, three lines at most (eight on a merge's); an explicit newline stays a break.
                var cap = DetailLinesOf(card);
                if (card.Kind is CardKinds.ScriptRefused or CardKinds.ScriptUnreviewed && ScriptReviewWords.ParseCard(card.Detail) is { } script)
                {
                    // The refused or unreviewed script (#224): what was found, then the script as code, the refused line marked in the gutter and tinted.
                    var found = new List<string>();
                    foreach (var one in script.Refused)
                    {
                        // Cut here too, so a card stored before the node cut it (the whole line in its detail) reads the same (#2127).
                        found.Add($"Refused line {one.Line}: {ScriptText.CutLine(one.LineText)}");
                        if (one.Reason is { Length: > 0 } why)
                        {
                            found.Add($"Reason: {ScriptText.Collapse(why)}");
                        }
                    }
                    if (script.RefusedMore > 0)
                    {
                        found.Add(ScriptReviewWords.MoreRefused(script.RefusedMore));
                    }
                    if (script.Refused.Count == 0 && script.Reason is { Length: > 0 } reason)
                    {
                        found.Add($"Not reviewed: {ScriptText.Collapse(reason)}");
                    }
                    if (script.Command is { Length: > 0 } command)
                    {
                        // The command that runs the file the code is read from (#2128); a long one says that it was cut.
                        found.Add($"Command: {ScriptText.CutLine(command)}");
                    }
                    found.Add($"Handed over by: {script.HandedBy}");
                    lines.Add(WrappedProse.Lines(found, 11f, Body, legs: legs));
                    lines.Add(Layout.Builder.Spacer().RowH(4f));
                    lines.Add(ScriptCodeView.Of(script, Palette.Current));
                    if (DecodedOf(card, node, script) is { } unpacked)
                    {
                        lines.Add(Layout.Builder.Spacer().RowH(4f));
                        lines.Add(unpacked);
                    }
                }
                else if (card.Kind is not (CardKinds.WatchtowerAsk or CardKinds.SessionAsk) && (full || summary is not null) && CardMarkdown.Has(detail))
                {
                    // Written as markdown (a review's headings, tables and code), drawn as markdown, not flattened (#1441). Only behind a fold the
                    // person opened, or on the full card: a card with no summary shows its detail at once, and that stays capped prose.
                    lines.Add(_markdown.Of(detail, legs));
                }
                else if (card.Kind is CardKinds.WatchtowerAsk or CardKinds.SessionAsk || full)
                {
                    // An ask's detail is the whole call its Allow runs: drawn whole, uncapped, so the tail of a long command is seen (PIL855).
                    // The full card draws any detail so, each of its lines a paragraph, as the panel's fold would cut it.
                    // A session's ask keeps its lines in the panel too, so its call starts on a line of its own (#2243).
                    lines.Add(full ? WrappedProse.Lines(detail.Split('\n'), NotificationToast.SummarySize, Body, legs: legs)
                        : card.Kind == CardKinds.SessionAsk ? WrappedProse.Lines(detail.Split('\n'), 11f, Body, legs: legs)
                        : WrappedProse.Of(detail, 11f, Body, legs: legs));
                }
                else
                {
                    // The whole text is on hover wherever it could pass the cap: a narrow panel wraps a detail of a few hundred characters
                    // past eight lines, and a later paragraph gets one line, so the length is judged at the narrowest width (DetailFits per
                    // DetailLines), never scaled up by the cap, and a second paragraph is a cut of its own.
                    var cutDetail = detail.Length > DetailFits || detail.Split('\n').Count(l => !string.IsNullOrWhiteSpace(l)) > 1;
                    if (summary is not null)
                    {
                        // The person opened the Detail fold to read it: the whole detail at once, a merge card's too (bounded in characters).
                        lines.Add(Whole(WrappedProse.Lines(WrappedProse.Bound(detail, SummaryChars).Split('\n'), 11f, Body, legs: legs), detail, detail.Length > SummaryChars));
                    }
                    else if (!cutDetail)
                    {
                        lines.Add(WrappedProse.Paragraphs(detail, 11f, Body, cap, LineChars, legs));
                    }
                    else if (TextOpenOn(card.Id, "detail"))
                    {
                        lines.Add(Unfoldable(Whole(WrappedProse.Lines(WrappedProse.Bound(detail, SummaryChars).Split('\n'), 11f, Body, legs: legs), detail, detail.Length > SummaryChars), card.Id, "detail"));
                    }
                    else
                    {
                        lines.Add(Folded(Whole(WrappedProse.Paragraphs(detail, 11f, Body, cap, LineChars, legs), detail, true), card.Id, "detail",
                            dropped: detail.Split('\n').Count(l => !string.IsNullOrWhiteSpace(l)) > cap));
                    }
                }
            }
        }
        if (grid && !closed && !merged && detailLink is null && card.Pairing is null)
        {
            // Every open grid card has its Detail link; one with nothing past its summary unfolds what the card is (its kind and id).
            var detailShown = Volatile.Read(ref _detailOpen).Contains(card.Id);
            detailLink = Layout.Builder.Text($"{(detailShown ? "▾" : "▸")} Detail", NotificationToast.MetaSize, Contrast.Readable(Link, fill, Bright)).BgHover(CardHover)
                .Follows(new HitResult.ButtonHit($"card:{card.Id}:detail"), _ => ToggleDetail(card.Id)).RowH(20f);
            if (detailShown)
            {
                lines.Add(WrappedProse.Of($"{card.Kind} · {card.Id}", NotificationToast.MetaSize, Dim));
            }
        }
        // The one image the node keeps for the card (an overlap's screenshot): a thumbnail under the detail, a click opens it full size.
        if (!toast && card.Attachment is { Length: > 0 } image && card.AttachmentExt is { Length: > 0 } imageExt)
        {
            lines.Add(Layout.Builder.Spacer().RowH(4f));
            lines.Add(Gallery.Single($"card:{card.Id}", new AttachmentRef(image, ImageTitle, imageExt, node),
                words => WrappedProse.Of(words, 11f, Dim, DetailLines, lineChars: LineChars / 2).WStar()));
        }
        if (CommitLinkRow(card, $"card:{card.Id}") is { } commitLinks)
        {
            lines.Add(commitLinks);
        }
        if (IdeaLinkRow($"{card.Title}\n{card.Detail}", $"card:{card.Id}") is { } ideaLinks)
        {
            lines.Add(ideaLinks);
        }
        // What the node said to the last button pressed here, when it refused: on the card, never only in a log.
        var pressKey = PressKeyOf(nodeLabel, card.Id);
        var working = Presses.PendingOf(pressKey);
        // An answer to this card that is underway (#792): said where the buttons are, whoever pressed it, and its buttons are dead.
        var answering = closed || merged ? null : card.Answering;
        // Not drawn while an answer is underway: the line below says what is going on, and a refusal that landed before the stream showed
        // the answer's end is drawn once it does.
        if (answering is null && toast)
        {
            // On the card's own ground (the toast's fill is that ground tinted by the severity, which no red of the night palette reads on at AA),
            // its ink measured against that ground; three lines, with an ellipsis and the whole text on hover.
            var colors = NotificationsHost.Colors();
            if (Presses.RefusalLine(pressKey, 12f, Contrast.Readable(Palette.Current.Held, colors.Card, Palette.Current.Failed), 3) is { } toastRefusal)
            {
                var line = toastRefusal.Pad(6f, 3f).Bg(colors.Card);
                lines.Add(Presses.RefusedOf(pressKey) is { Length: > 0 } why ? line.WithTooltip(why) : line);
            }
        }
        else if (answering is null && Presses.RefusalLine(pressKey, 11f, Ring, DetailLines, LineChars) is { } refusal)
        {
            lines.Add(refusal);
            // Drawn once: from now on a card that moves on (closed, answered) takes it with it (see DropStaleRefusals).
            _refusalDrawn[pressKey] = Presses.RefusedOf(pressKey) ?? "";
        }
        if (answering is not null)
        {
            var underway = answering.Line();
            lines.Add(Whole(WrappedProse.Paragraphs(underway, 11f, Body, DetailLines, LineChars), underway, underway.Length > DetailFits));
        }

        if (toast)
        {
            if (cutShort)
            {
                lines.Add(WrappedProse.Of(PilotChrome<TSurface>.ToastCutLabel, 11f, Link, selectable: false)
                    .Follows(new HitResult.ButtonHit($"toast:{card.Id}:whole"), _ => toPage?.Invoke()));
            }
            return Layout.Builder.VStack([.. lines]).WStar();
        }

        // The buttons in order, each with whether its label is long enough to be wrapped inside a button of the panel's width, which then has a row of its own.
        var buttons = new List<(Layout.Node Node, bool Full)>();
        void Put(Layout.Node button, string? label = null, bool full = false) => buttons.Add((button, full || (label is not null && Wraps(label))));
        // One or two short choices keep their buttons, each with what it does and costs in a line under it (#955); the line is never cut.
        Layout.Node Under(Layout.Node button, CardChoice choice) =>
            IsChip(choice.Status) ? button : ChoiceList.Explained(button, choice, fill);
        bool Explained(CardChoice choice) => ChoiceListRule.ExplanationOf(choice).Length > 0 && !IsChip(choice.Status);
        // A choice's button as it is dead (the card closed, or a press with the node), the size of the live one: the one pressed says "…".
        static Layout.Node DeadChoice(string label, bool pressed) => ChoicePill(label, pressed, null, null, null, Dim, wrap: true, bg: CardBg);
        // While a press is with the node, the card says so on the button pressed and takes no second press: a Merge on a
        // merge-queue repo is several GitHub calls, seconds in which the button looked dead and was pressed again (SE1,
        // 2026-10-25).
        Layout.Node Button(string label, string action, Action onClick, Layout.ButtonKind kind = Layout.ButtonKind.Standard) =>
            closed ? Dead(label, "This card is closed") : working is not null ? Dead(action == working ? $"{label} …" : label, "Waiting for the node") : Layout.Builder.Button(label, kind, onClick, UiThemes.Current, hit: new HitResult.ButtonHit(action));
        // A button that asks the node goes through the shared helper, which says it is working and takes no second press.
        // Dead too while an answer to the card is underway: pressing again would only be joined (or refused), and the line above says why.
        Layout.Node NodeButton(string label, string action, Action onClick) =>
            closed || answering is not null ? Dead(label) : Presses.Button(pressKey, action, () => Layout.Builder.Button(label, Layout.ButtonKind.Standard, onClick, UiThemes.Current, hit: new HitResult.ButtonHit(action)), pressed => Dead(pressed ? $"{label} …" : label));
        var watched = node is { Here: false } && CanSteer?.Invoke(node) == false ? node : null;
        if (watched is not null)
        {
            // Answering and dismissing are commands: replaced by why not, and the ask for the grant.
            lines.Add(Layout.Builder.Text(SessionsView<TSurface>.SteerHint(watched), 11f, Dim).Selectable().RowH(18f));
            // Pair stays a word for want of a glyph: SharpAstro/DIR.Lib#151.
            // A grant asks the node like any other press: working at once, and a refusal on the card.
            var connectHit = $"card:{card.Id}:connect";
            Put(NodeButton("Pair", connectHit, () =>
            {
                if (OnConnect is { } connect)
                {
                    _ = Presses.PressAsync(PressKey(card), connectHit, _ => connect(watched));
                }
            }));
        }
        // Several or long choices are a choice list with one action (ChoiceListRule), drawn once the buttons beside its action are known.
        var asList = watched is null && !merged && ChoiceListRule.IsList(card);
        if (card.Pairing is not null)
        {
            // A pairing's card only leads to it: its choices, and the field for the code, are in the pairing's own view (PairingView). Opening it asks the node nothing, so it waits for no press.
            Put(closed ? Dead(ChoiceListRule.OpenLabel, "This card is closed")
                : Layout.Builder.Button(ChoiceListRule.OpenLabel, Layout.ButtonKind.Standard, () => OnPairing?.Invoke(card), UiThemes.Current, hit: new HitResult.ButtonHit($"card:{card.Id}:pairing")));
        }
        for (var i = 0; watched is null && !asList && card.Pairing is null && i < card.Choices.Length; i++)
        {
            var number = i + 1;
            var choice = card.Choices[i];
            if (merged)
            {
                // A merge that finished: only what it came to, as the chip it was; nothing else on it is pressed.
                if (IsChip(choice.Status))
                {
                    Put(ChoiceControl(choice, card.Detail, $"card:{card.Id}:{number}", () => { }, wrap: true), StatusLabel(choice, card.Detail, WrappedNoteFits));
                }
                continue;
            }
            var action = $"card:{card.Id}:{number}";
            // A choice shown as a chip stays one while a press is with the node; a button is dead, and says "…" if it is the one pressed.
            // The same words the wrapping control shows, so its row and its dead twin are the size of the live one (review of #939).
            var label = StatusLabel(choice, card.Detail, WrappedNoteFits);
            // A choice the node would refuse right now (its flight held, its session gone): dead, with the reason beside it, so nobody
            // presses it to be told "refused" (#792). A field the choice asks for is not drawn either: there is nothing to send it to.
            if (choice.Status == ChoiceStatus.Unavailable)
            {
                buttons.Add((UnavailableChoice(label, choice.Note), true));
                continue;
            }
            if (choice.AsksFor is not null)
            {
                var words = WordsOf(card, choice);
                lines.Add(Layout.Builder.TextInput(words, 14f, Palette.Input).RowH(28f));
                Put(Under(closed
                    ? DeadChoice(label, false)
                    : answering is not null
                        ? DeadChoice(label, answering.Choice == choice.Label)
                    : Presses.Button(pressKey, action, () =>
                    {
                        var shown = Ellipsize(label, ButtonFits);
                        var button = Layout.Builder.Button(shown, Layout.ButtonKind.Standard, () =>
                        {
                            var typed = words.Text.Trim();
                            if (typed.Length > 0)
                            {
                                OnAnswerWords?.Invoke(card, number, typed);
                            }
                        }, UiThemes.Current, hit: new HitResult.ButtonHit(action));
                        return shown == label ? button : button.WithTooltip(label);
                    }, pressed => DeadChoice(label, pressed)), choice), label, full: Explained(choice));
                continue;
            }
            var plainButton = closed
                ? DeadChoice(label, false)
                : IsChip(choice.Status)
                    ? ChoiceControl(choice, card.Detail, action, () => { }, wrap: true)
                    : answering is not null
                        ? DeadChoice(label, answering.Choice == choice.Label)
                    : Presses.Button(pressKey, action, () => ChoiceControl(choice, card.Detail, action, () => OnAnswer?.Invoke(card, number), wrap: true), pressed => DeadChoice(label, pressed));
            Put(Under(plainButton, choice), label, full: Explained(choice));
        }
        // A card about a leg's worker reads best beside what the worker was doing when it was raised.
        var session = merged ? null : TranscriptOf?.Invoke(card);
        // A person's own waiting session is answered where its Remote Control has it: the card's link, one click away. One the node started is
        // answered here (#2243), also on a card from a node that still gives it a link.
        if (card.Kind == CardKinds.SessionWaiting && card.Link is { } answerUrl && session?.Row.NodeStarted != true)
        {
            Put(_links.OnLink(Button("Answer in the browser" + Followable.Away, $"card:{card.Id}:answer", () => OnOpen?.Invoke(answerUrl)), answerUrl));
        }
        if (OnTranscript is { } open && session is not null)
        {
            Put(Button("Its transcript", $"card:{card.Id}:transcript", () => open(card, session)));
        }
        // An interactive session is someone's terminal: shown on the Sessions page, where its row is.
        if (OnOpenSession is { } show && card.Kind == CardKinds.SessionWaiting && session is { Row.Kind: SessionKind.Interactive })
        {
            Put(Button("Open", $"card:{card.Id}:open", () => show(card, session)));
        }
        // An event is not a card: it has nothing to chat about. Nor is there a chat about a card that is shown on this machine only: every machine shows the chat, so the node takes none into it.
        if (watched is null && !merged && !isEvent && !card.ThisMachineOnly && OnChatAbout is { } about)
        {
            Put(Button(ChatAboutLabel, $"card:{card.Id}:chat", () => about(card)));
        }
        // A closed card (the history) has nothing left to dismiss: its choices stay as dead buttons, and the one Dismiss a card has is the open card's.
        void DismissCard()
        {
            // The row leaves on the click, not when the node's close reaches the stream. Not while another press on the card is
            // with the node: the host sends no second press then (CardCommandAsync), so nothing would bring the row back.
            if (OnDismiss is { } dismiss)
            {
                if (WorkingOn(card) is null)
                {
                    NoteDismissed(card);
                }
                dismiss(card);
            }
        }
        // Dismissing a session's ask denies it, which the button says on hover (#2243).
        Layout.Node SaysWhatItDoes(Layout.Node button) =>
            card.Kind == CardKinds.SessionAsk ? button.WithTooltip(CardKinds.SessionAskDismissConsequence) : button;
        Layout.Node? closeCross = null;
        if (watched is null && !merged && full)
        {
            // The page's open row closes by the toast's Close cross, which presses the same Dismiss.
            var crossInk = Contrast.Readable(Dim, fill, Bright);
            closeCross = answering is not null
                ? NotificationToast.Close(crossInk, null, null)
                : SaysWhatItDoes(Presses.Button(pressKey, DismissHit(card), () => NotificationToast.Close(crossInk, DismissHit(card), DismissCard), _ => NotificationToast.Close(crossInk, null, null)));
        }
        else if (watched is null && !merged)
        {
            // Dismiss (a close x) stays a word for want of a glyph: SharpAstro/DIR.Lib#151.
            Put(SaysWhatItDoes(NodeButton("Dismiss", DismissHit(card), DismissCard)));
        }
        if (asList)
        {
            // The list owns the action; what else the card has (Chat about this, Dismiss, its links) stands beside it.
            lines.Add(Layout.Builder.Spacer().RowH(6f));
            lines.Add(ChoiceListOf(card, closed, answering, pressKey, fill, [.. buttons.Select(b => b.Node)]));
            buttons.Clear();
        }
        if (full)
        {
            return OpenRow(severity, fill, tokens, lines, buttons, closeCross, meta, Lit(card), PageNarrow?.Invoke() ?? false,
                grid ? GridMeta(kindWord ?? (card.Bin == CardBin.Ring ? "RING" : "for you"), nodeLabel, whenText, repeats, stale: StaleMark(card)) : null, detailLink);
        }
        lines.Add(Layout.Builder.Spacer().RowH(6f));
        // Wrapping: a waiting session's card has up to four buttons, more than one line of the panel holds.
        lines.Add(ButtonRows(buttons));
        // The frame is the toast's: its fill, edge, radius and padding come from the library's tokens (NotificationsHost.Colors and Style), so a
        // value changes in one place. A grid, not a stack with the content padded: a stack measures each child against its whole width, taking off
        // neither a sibling's width nor a padding, so a card whose last button wrapped came out a line short, the button poking out of its
        // bottom edge (DIR.Lib: Engine.MeasureStack). A grid measures its cells at the width their column is given.
        // The one inset the frame leaves: the toast's padding, less the border the engine reserves outside the cells.
        var inset = NotificationsHost.Style.Padding - EdgeWidth;
        var frame = Layout.Builder.Grid(3,
                Layout.Builder.Spacer(),
                Layout.Builder.VStack([.. lines]).Pad(0f, inset).WStar(),
                Layout.Builder.Spacer())
            // The frame's width comes out of the inner spacing (the engine reserves a border outside the cells), so the content keeps the
            // width it had unframed and a row of buttons that fit before still fits (Chat about this beside Dismiss at MinWidth).
            .WithColumns(Layout.Sizing.Fixed(inset), Layout.Sizing.Star(), Layout.Sizing.Fixed(inset))
            .WithAutoRows()
            .Bg(!closed && Lit(card) is { } lit ? lit : fill)
            .Border(closed ? Contrast.Mix(tokens.TintedEdge(severity), tokens.Raised, ClosedTone) : tokens.TintedEdge(severity), EdgeWidth, tokens.CornerRadius)
            .WStar()
            .HAuto();
        _frames[frame] = card.Id;
        return frame;
    }

    /// <summary>The Notifications page's open row: the toast's frame (<see cref="NotificationToast"/>) round the severity icon, the card's parts, and at the right the meta, the Close cross and the buttons, which wrap within their column.</summary>
    private static Layout.Node OpenRow(NotificationSeverity severity, RGBAColor32 fill, NotificationsColors tokens, List<Layout.Node> lines,
        List<(Layout.Node Node, bool Full)> buttons, Layout.Node? closeCross, string meta, RGBAColor32? lit, bool narrow, string? gridMeta = null, Layout.Node? detailLink = null)
    {
        var metaInk = Contrast.Readable(Dim, fill, Bright);
        if (gridMeta is not null)
        {
            // The grid card (DSN-5 v1): the title with the Close cross at its right, the meta line under it, the summary, then the buttons with Detail at their right.
            var head = Layout.Builder.HStack(lines[1].WStar(), closeCross ?? Layout.Builder.Spacer().WFixed(0f)).WithGap(8f).WStar();
            var bottom = detailLink is null
                ? ButtonRows(buttons)
                : Layout.Builder.HStack(ButtonRows(buttons).WStar(), detailLink.WAuto()).WithGap(8f).WStar();
            var body = new List<Layout.Node> { head, WrappedProse.Of(gridMeta, NotificationToast.MetaSize, metaInk) };
            body.AddRange(lines.Skip(3));
            body.Add(bottom);
            return NotificationToast.Frame(lit ?? fill, tokens.TintedEdge(severity), shadow: true,
                [NotificationToast.IconColumn, Layout.Sizing.Star()],
                NotificationToast.Icon(severity, tokens.Of(severity), NotificationToast.OpenTitleSize), Layout.Builder.VStack([.. body]).WithGap(NotificationsHost.Style.Gap).WStar());
        }
        var topRight = new List<Layout.Node> { WrappedProse.Of(meta, NotificationToast.MetaSize, metaInk).WStar() };
        if (closeCross is not null)
        {
            topRight.Add(closeCross);
        }
        var actions = Layout.Builder.VStack(
                Layout.Builder.HStack([.. topRight]).WithGap(8f).CrossCenter().WStar(),
                ButtonRows(buttons))
            .WithGap(NotificationsHost.Style.Gap).WStar();
        if (narrow)
        {
            // A narrow page has no room for a column of actions: they stack under the body, inside the same frame. The page row's leading empty line (lines[0], a zero-height
            // spacer) is left out: the stack's gap after it pushed the title a Gap below the icon's line.
            return NotificationToast.Frame(lit ?? fill, tokens.TintedEdge(severity), shadow: true,
                [NotificationToast.IconColumn, Layout.Sizing.Star()],
                NotificationToast.Icon(severity, tokens.Of(severity), NotificationToast.OpenTitleSize), Layout.Builder.VStack([.. lines.Skip(1), actions]).WithGap(NotificationsHost.Style.Gap).WStar());
        }
        return NotificationToast.Frame(lit ?? fill, tokens.TintedEdge(severity), shadow: true,
            [NotificationToast.IconColumn, Layout.Sizing.Star(2f), Layout.Sizing.Star(1f, 0f, NotificationToast.ActionsWidth)],
            NotificationToast.Icon(severity, tokens.Of(severity), NotificationToast.OpenTitleSize), Layout.Builder.VStack([.. lines]).WStar(), actions);
    }

    /// <summary>The Notifications page's closed row: one quiet line in the toast's frame toned toward the plain ground (icon, title, the summary in the middle, node and time at the right), with no buttons and no Close.</summary>
    private Layout.Node ClosedRow(CardRow card, NodeMark? node, NotificationSeverity severity, RGBAColor32 fill, RGBAColor32 ink, CardLinks linker,
        float titleSize, float summarySize, string meta, NotificationsColors tokens, string? gridMeta, Func<bool> jobLinked)
    {
        // A card about a job keeps its title as the link to it once closed, in a link ink that reads on the row's toned fill, lit too.
        var title = JobTitle(card, titleSize, LinkInk(fill), 0)
            ?? WrappedProse.Of(Titled(card), titleSize, ink, 0, link: linker.Job(titleSize), legs: linker.Legs, legLink: linker.Link(titleSize));
        var said = string.Join(' ', CardSummaryLines.Of(WrappedProse.Bound(card.Summary ?? "", SummaryChars)));
        Layout.Node summary = said.Length > 0 ? WrappedProse.Of(said, summarySize, ink, link: linker.Job(summarySize), legs: linker.Legs, legLink: linker.Link(summarySize)) : Layout.Builder.Spacer();
        // A job that neither the title nor the summary names has its link under them.
        if (NamedJob(card) is { } unsaid && !jobLinked())
        {
            summary = Layout.Builder.VStack(summary, Layout.Builder.HStack(JobLink(card, unsaid, $"job {unsaid}", summarySize, fill).WAuto()).RowH(20f)).WStar();
        }
        // The one image the node keeps for a card (an overlap's screenshot) stays reachable once the card is closed: its thumbnail under the summary.
        if (card.Attachment is { Length: > 0 } image && card.AttachmentExt is { Length: > 0 } imageExt)
        {
            summary = Layout.Builder.VStack(summary,
                Gallery.Single($"card:{card.Id}", new AttachmentRef(image, ImageTitle, imageExt, node), words => WrappedProse.Of(words, 11f, Dim, DetailLines, lineChars: LineChars / 2).WStar())).WStar();
        }
        var edge = Contrast.Mix(tokens.TintedEdge(severity), tokens.Raised, ClosedTone);
        var iconInk = Contrast.Readable(Contrast.Mix(SeverityInk(severity), Dim, ClosedTone), fill, ink);
        if (gridMeta is not null || (PageNarrow?.Invoke() ?? false))
        {
            // A narrow page and a grid card stack the line's parts: title, summary, then the node and time.
            return NotificationToast.Frame(fill, edge, shadow: false,
                [NotificationToast.IconColumn, Layout.Sizing.Star()],
                NotificationToast.Icon(severity, iconInk, titleSize), Layout.Builder.VStack(title, summary, WrappedProse.Of(gridMeta ?? meta, NotificationToast.MetaSize, ink)).WStar());
        }
        return NotificationToast.Frame(fill, edge, shadow: false,
            [NotificationToast.IconColumn, Layout.Sizing.Star(1.2f), Layout.Sizing.Star(1.6f), Layout.Sizing.Star(0.7f, 0f, 260f)],
            NotificationToast.Icon(severity, iconInk, titleSize), title, summary,
            WrappedProse.Of(meta, NotificationToast.MetaSize, ink));
    }

    /// <summary>How many notifications the row being built stands for (one, or the N of a fold marked ×N); set by the page while it builds its rows.</summary>
    internal Func<int>? PageRepeats { get; set; }

    /// <summary>Whether the page being built is narrower than <see cref="NotificationToast.NarrowPage"/>: its rows then stack their parts.</summary>
    internal Func<bool>? PageNarrow { get; set; }

    /// <summary>Whether the page being built draws cards in columns (the Grid view): its rows are then the grid card, with the meta line under the title.</summary>
    internal Func<bool>? PageGrid { get; set; }

    /// <summary>The grid card's meta line: <c>for you · SE1 · 21:11 · ×2</c>, a closed card's ending in <c>closed</c>.</summary>
    private static string GridMeta(string? kind, string? node, string when, int repeats, bool closedMark = false, string? stale = null) =>
        string.Join(" · ", new[] { kind, node, when, stale, repeats > 1 ? $"×{repeats}" : null, closedMark ? "closed" : null }.Where(x => !string.IsNullOrEmpty(x)));

    /// <summary>A toast's card body (<see cref="CardFit.Toast"/>): the same parts as the panel's and the page's, without buttons, which the library's row carries.</summary>
    internal Layout.Node ToastCard(CardRow card, string? nodeName, bool cutShort, Action toPage) =>
        Card(card, null, fit: CardFit.Toast, nodeName: nodeName, cutShort: cutShort, toPage: toPage);

    /// <summary>
    /// The whole of a card for the Notifications page's row, every choice live; <paramref name="closed"/> for a card no longer open (the
    /// history), drawn as it was with its buttons dead.
    /// </summary>
    internal Layout.Node FullCard(CardRow card, NodeMark? node, bool closed)
    {
        var shut = closed || _closed.Contains(card);
        return KeptCard(_keptPage, $"p:{node?.Name}/{card.Id}:{(shut ? "closed" : "open")}", card, node, shut ? "page-closed" : "page-open", panel: false, closedRow: shut,
            () => Card(card, node, shut, fit: CardFit.Page));
    }

    /// <summary>
    /// A feed notification with no card (a pilot event: a job ended, a flight landed) drawn by the same component, from its title, text, node and time,
    /// closed and dimmed like any history card.
    /// </summary>
    internal Layout.Node EventCard(string title, string text, string? nodeName, DateTimeOffset at, string when, string id, NotificationSeverity severity)
    {
        var card = new CardRow { Id = "event" + id, Bin = CardBin.ForYou, Kind = "event", Subject = "event", Title = title, Summary = text.Length > 0 ? text : null, At = at, State = CardState.Closed };
        // The card is made afresh each time and a CardRow holds a dictionary (compared by reference), so its key is what it is made from, written in the mode.
        return KeptCard(_keptPage, $"e:{id}", card, null, $"event|{nodeName}|{when}|{severity}|{at.UtcTicks}|{title}|{text}", panel: false, closedRow: true,
            () => Card(card, null, closed: true, fit: CardFit.Page, nodeName: nodeName, kindWord: "event", when: when, severityOf: severity, isEvent: true), byMode: true);
    }

    private static RGBAColor32 SeverityInk(NotificationSeverity severity) => severity switch
    {
        NotificationSeverity.Error => Ring,
        NotificationSeverity.Warn => Ring,
        NotificationSeverity.Success => Live,
        _ => ForYou,
    };

    /// <summary>The panel's card (<see cref="CardFit.Panel"/>): the one place the panel builds it, and what the tests build.</summary>
    internal Layout.Node PanelCard(CardRow card, NodeMark? node, bool closed = false) => Card(card, node, closed, fit: CardFit.Panel);

    /// <summary>The card's title, wrapped to <see cref="TitleLines"/> lines, with the whole text on hover where the cap could cut it.</summary>
    private Layout.Node Title(CardRow card, CardLinks linker, RGBAColor32 ink, float size = 14f)
    {
        // The whole title is on hover where the cap (three lines) could cut it.
        var cut = card.Title.Length > TitleFits;
        // A card about a page (its PR) has its title as the link to it, as a hyperlink reads: where the eye goes first.
        // Marked as a link to elsewhere, so it reads as "open the page", never as an action of its own. A waiting
        // session's link is its button, Answer in the browser, so its title is no second one.
        if (PullRequestTitle(card, size) is { } pullRequest)
        {
            return pullRequest;
        }
        if (JobTitle(card, size, Link, TitleLines) is { } job)
        {
            return Whole(job, card.Title, cut);
        }
        if (card.Link is { } titleLink && card.Kind != CardKinds.SessionWaiting)
        {
            var inApp = InAppLinks.Is(titleLink);
            // Wraps like the plain one, every word the link: the same hit, hover and menu, and the ↗ on the last word.
            return Whole(WrappedProse.Linked(Titled(card), size, Link, TitleLines,
                word => _links.OnLink(word.BgHover(CardHover)
                    .Follows(new HitResult.ButtonHit($"card:{card.Id}:title"), _ => (inApp ? OnGoTo : OnOpen)?.Invoke(titleLink)), titleLink),
                inApp ? "" : Followable.Away, LineChars, IsHovered(new HitResult.ButtonHit($"card:{card.Id}:title")) ? CardHover : null), card.Title, cut);
        }
        if (!cut)
        {
            return WrappedProse.Of(Titled(card), size, ink, TitleLines, link: linker.Job(size), legs: linker.Legs, legLink: linker.Link(size), lineChars: LineChars);
        }
        // A cut plain title is read whole in place by a click (the TUI has no hover), and folds again by a second; bounded in characters.
        return TextOpenOn(card.Id, "title")
            ? Unfoldable(WrappedProse.Of(WrappedProse.Bound(Titled(card), SummaryChars), size, ink, 0, link: linker.Job(size), legs: linker.Legs, legLink: linker.Link(size)), card.Id, "title")
            : Folded(Whole(WrappedProse.Of(Titled(card), size, ink, TitleLines, link: linker.Job(size), legs: linker.Legs, legLink: linker.Link(size), lineChars: LineChars), card.Title, cut), card.Id, "title");
    }

    /// <summary>
    /// The title of a card about a job (<see cref="JobLinks.Of"/>): a link that opens the Background tasks page on that job's row, a place of the
    /// app and so with no ↗, every word the one hit and lit together. Null for any other card, or where the host has no such page (<see cref="OnJob"/> unset).
    /// </summary>
    private Layout.Node? JobTitle(CardRow card, float size, RGBAColor32 ink, int maxLines)
    {
        if (OnJob is not { } open || JobLinks.Of(card) is not { } job)
        {
            return null;
        }
        var hit = new HitResult.ButtonHit($"card:{card.Id}:title");
        return WrappedProse.Linked(Titled(card), size, ink, maxLines, word => word.BgHover(CardHover).Follows(hit, _ => open(card, job)),
            "", maxLines > 0 ? LineChars : 0, IsHovered(hit) ? CardHover : null);
    }

    /// <summary>
    /// The title of a card about an open PR (<see cref="PullRequestLinks.Of(CardRow)"/>): a link that opens the Pull requests page on that
    /// PR's row, which is a place of the app and so carries no ↗; and, smaller and beside it, a ↗ that opens GitHub. Null for any other
    /// card, a PR the node does not list (merged or closed by now), or where the host has no such page to open (<see cref="OnPullRequest"/> unset): its title is then the browser link as before.
    /// </summary>
    private Layout.Node? PullRequestTitle(CardRow card, float size = 14f)
    {
        if (OnPullRequest is not { } route || PullRequestLinks.Of(card) is not { } pr || !PullRequestLinks.Lists(PullRequests, pr))
        {
            return null;
        }
        return PullRequestLink.Of(_links, $"card:{card.Id}:title", Titled(card), pr.ToString(), PullRequestLinks.Url(pr), OnOpen, () => route(card, pr),
                "the Pull requests page", Link, CardHover, card.Title.Length > TitleFits, fill: true, size: size, tipSide: Layout.DockSide.Left,
            browserAction: $"card:{card.Id}:browser", wrapLines: TitleLines, lit: IsHovered(new HitResult.ButtonHit($"card:{card.Id}:title")));
    }

    /// <summary>The buttons of a card in rows: the short ones side by side, wrapping onto further rows, each long one (see <see cref="Wraps"/>) a row of its own, in order.</summary>
    private static Layout.Node ButtonRows(List<(Layout.Node Node, bool Full)> buttons)
    {
        var rows = new List<Layout.Node>();
        var run = new List<Layout.Node>();
        void Flush()
        {
            if (run.Count > 0)
            {
                rows.Add(Layout.Builder.WrapH([.. run]).WithGap(8f).WithLineGap(4f).WStar());
                run.Clear();
            }
        }
        foreach (var (node, full) in buttons)
        {
            if (full)
            {
                Flush();
                rows.Add(node);
            }
            else
            {
                run.Add(node);
            }
        }
        Flush();
        return rows.Count switch
        {
            0 => Layout.Builder.WrapH().WithGap(8f).WithLineGap(4f).WStar(),
            1 => rows[0],
            _ => Layout.Builder.VStack([.. rows]).WithGap(4f).WStar().HAuto(),
        };
    }

    /// <summary>Labels up to this long stay one pill in a row of buttons; a longer one is wrapped inside a pill of the panel's width (pilot#677).</summary>
    internal const int ButtonInline = 24;

    /// <summary>How many lines a button's label may take before it is cut, the whole label then on hover.</summary>
    internal const int ButtonLines = 2;

    // What two lines of a button hold at the panel's narrowest: a label past this is cut, so it carries its whole text on hover.
    private const int ButtonFits = 44;

    // The width reserved at a wrapped button's right edge for its "…", so a press that says "…" wraps its label at the same width as the live one.
    private const float WorkingSlot = 22f;

    /// <summary>Whether a choice's label is wrapped inside its button, which takes a row of its own, rather than set on one line.</summary>
    internal static bool Wraps(string label) => label.Length > ButtonInline;

    /// <summary>
    /// A choice's button, or its dead twin (<paramref name="action"/> null) or its state chip: one line in a pill as wide as its words for a
    /// short <paramref name="label"/>, else, where <paramref name="wrap"/> allows it, the label wrapped in a pill the width of the panel, up to
    /// <see cref="ButtonLines"/> lines, the whole label on hover past that. The live, the dead and the working form of a button are the same
    /// size: a press that says "…" puts it in a slot of its own, so the label wraps as it did and nothing under the pointer moves.
    /// </summary>
    internal static Layout.Node ChoicePill(string label, bool working, string? action, Action? onClick, (RGBAColor32 Bg, RGBAColor32 Hover)? tint, RGBAColor32 textColor,
        string? tooltip = null, Layout.DockSide? tipSide = null, bool wrap = false, RGBAColor32? bg = null)
    {
        var fill = bg ?? tint?.Bg ?? UiThemes.NeutralNow.Bg;
        Layout.Node pill;
        if (wrap && Wraps(label))
        {
            var slot = working ? Layout.Builder.Text("…", 12f, textColor, TextAlign.Center) : Layout.Builder.Spacer();
            // A grid, not a stack with padding: a stack measures its words against the whole width, taking off no padding (DIR.Lib: Engine.MeasureStack).
            pill = Layout.Builder.Grid(3, Layout.Builder.Spacer(), WrappedProse.Of(label, 12f, textColor, ButtonLines, selectable: false), slot)
                .WithColumns(Layout.Sizing.Fixed(10f), Layout.Sizing.Star(), Layout.Sizing.Fixed(WorkingSlot))
                .WithAutoRows()
                .Pad(0f, 4f)
                .WStar()
                .Bg(fill);
            tooltip ??= label.Length > ButtonFits ? label : null;
        }
        else
        {
            // The library's button height (AboutCard.HeaderButton), so a tinted pill stands in a row with the library's buttons at one height.
            pill = Layout.Builder.Text(working ? $"{label} …" : label, 12f, textColor, TextAlign.Center, TextAlign.Center).Pad(10f, 0f).WAuto().HFixed(AboutCard.HeaderButton).Bg(fill);
        }
        if (action is not null)
        {
            // In Night the pass fill is darker than the card, so a pressable pill takes the edge of the library buttons beside it; a chip has none.
            if (ReferenceEquals(Palette.Current, Palette.Night) && UiThemes.Current.Controls.Standard.Edge is { } edge)
            {
                pill = pill.Border(edge, EdgeWidth, 0f);
            }
            pill = pill.BgHover(tint?.Hover ?? UiThemes.NeutralNow.Hover).Follows(new HitResult.ButtonHit(action), _ => onClick?.Invoke());
        }
        return tooltip is null ? pill : tipSide is { } side ? pill.WithTooltip(tooltip, side) : pill.WithTooltip(tooltip);
    }

    /// <summary>
    /// A choice the node would refuse now (<see cref="ChoiceStatus.Unavailable"/>): its button dead, answering nothing, and the reason
    /// (<paramref name="note"/>: <c>PIL501 is held: waiting for PIL500</c>) beside it; under it for a long label, which takes a row of its own.
    /// </summary>
    internal static Layout.Node UnavailableChoice(string label, string? note)
    {
        var pill = ChoicePill(label, false, null, null, null, Dim, wrap: true, bg: CardBg);
        if (note is not { Length: > 0 })
        {
            return pill;
        }
        var why = Whole(WrappedProse.Of(note, 11f, Dim, DetailLines, lineChars: LineChars / 2).WStar(), note, note.Length > DetailFits / 2);
        return Wraps(label)
            ? Layout.Builder.VStack(pill, why).WithGap(2f).WStar().HAuto()
            : Layout.Builder.HStack(pill, why).WithGap(8f).WStar().HAuto();
    }

    /// <summary>A button that answers nothing now (a closed card, a press the node has): DIR.Lib's disabled <c>Layout.Builder.Button</c>, its <paramref name="reason"/> the tooltip.</summary>
    internal static Layout.Node Dead(string label, string reason = DeadReason) =>
        Layout.Builder.Button(label, Layout.ButtonKind.Standard, static () => { }, UiThemes.Current, disabledReason: reason);

    /// <summary>The tooltip of a button that takes no press: its press is with the node, or its card is closed.</summary>
    internal const string DeadReason = "Not available now";

    /// <summary>The side of an icon button's mark, design units: the font size of the pill beside it.</summary>
    internal const float IconSize = 12f;

    /// <summary>
    /// A choice's label with what its checks say: <c>Merge</c>, <c>Merge · checks running</c>, <c>Merge · checks failed</c>; an
    /// armed merge says what it does and how far its checks are (<paramref name="detail"/>, the card's, holds the count):
    /// <c>Merging when checks pass · 6 of 7</c>.
    /// </summary>
    /// <param name="fits">The longest note the label carries before an ellipsis: <see cref="NoteFits"/> for a one-line chip (the PR row's), <see cref="WrappedNoteFits"/> for a card's button that wraps.</param>
    internal static string StatusLabel(CardChoice choice, string? detail = null, int fits = NoteFits) =>
        Labelled(choice.Note is { } said && Restates(said, choice.Status) ? choice with { Note = null } : choice, detail, fits);

    /// <summary>
    /// Whether <paramref name="note"/> only says its status's own word again: a node before #1802 sent "merging" with Merging, which read
    /// "Merging… merging". Such a note adds nothing, so the label stands alone.
    /// </summary>
    internal static bool Restates(string note, string? status) =>
        status is not null && string.Equals(note.Trim().TrimEnd('…', '.'), status, StringComparison.OrdinalIgnoreCase);

    private static string Labelled(CardChoice choice, string? detail, int fits) => choice.Status switch
    {
        ChoiceStatus.Pending => choice.Note is { Length: > 0 } running ? $"{choice.Label} · checks running · {running}" : $"{choice.Label} · checks running",
        ChoiceStatus.Failing => $"{choice.Label} · checks failed",
        ChoiceStatus.Conflicting => $"{choice.Label} · conflicts with main",
        ChoiceStatus.Armed => (choice.Note is { Length: > 0 } note ? note : ArmedProgress.Read(detail)) is { } progress ? $"{ArmedLabel} · {progress}" : ArmedLabel,
        ChoiceStatus.Queued => choice.Note is { Length: > 0 } place ? $"{QueuedLabel} · {place}" : QueuedLabel,
        ChoiceStatus.Behind => BehindLabel,
        ChoiceStatus.Blocked => choice.Note is { Length: > 0 } why ? $"{BlockedLabel} · {Ellipsize(why, fits)}" : BlockedLabel,
        ChoiceStatus.ChangesRequested => ChangesRequestedLabel,
        ChoiceStatus.WaitsForLegs => choice.Note is { Length: > 0 } legs ? $"Waits for {Ellipsize(legs, fits)}" : "Waits for its legs",
        ChoiceStatus.Merged => MergedLabel,
        ChoiceStatus.Merging => choice.Note is { Length: > 0 } doing ? $"{MergingLabel} {doing}" : MergingLabel,
        _ => choice.Label,
    };

    /// <summary>What each state of GitHub's merge says in place of the Merge verb, where the button is not one.</summary>
    internal const string QueuedLabel = "In the merge queue";
    internal const string BehindLabel = "Behind main";
    internal const string BlockedLabel = "Blocked";
    internal const string ChangesRequestedLabel = "Changes requested";
    internal const string MergedLabel = "Merged";
    internal const string MergingLabel = "Merging…";

    /// <summary>How much of a note (a failed check's name) a chip shows before it ends in an ellipsis; its tooltip has the whole of it.</summary>
    internal const int NoteFits = 16;

    /// <summary>
    /// The note a card's wrapping button carries (#918: "Waits for review-notes-3 (check rerunning)"): its two lines end in an ellipsis
    /// of their own past that, with the whole of it on hover, so the label says what it waits for wherever there is room.
    /// </summary>
    internal const int WrappedNoteFits = 64;

    internal static string Ellipsize(string text, int fits) => text.Length <= fits ? text : text[..(fits - 1)].TrimEnd() + "…";

    /// <summary>
    /// The statuses a Merge is not pressed for: it is waited on (armed, queued), blocked by something a press cannot move (a
    /// failed check, requested changes), or done (merged). Drawn as a chip in the button's size and place, with no hover or click.
    /// </summary>
    internal static bool IsChip(string? status) => ChoiceStatus.IsChip(status);

    // What a chip says when hovered: what is going on, and that there is nothing to press; the whole note, uncut.
    private static string ChipTooltip(CardChoice choice) => choice.Status switch
    {
        ChoiceStatus.Armed => "Merges by itself once its checks pass: nothing to press.",
        ChoiceStatus.Queued => $"In the merge queue{(choice.Note is { Length: > 0 } place ? $", {place}" : "")}: the queue merges it once its checks pass. Nothing to press.",
        ChoiceStatus.Blocked => $"GitHub blocks the merge{(choice.Note is { Length: > 0 } why ? $": {why}" : "")}. Merging it now would be refused.",
        ChoiceStatus.ChangesRequested => "A review on GitHub asks for changes. Merging it now would be refused.",
        ChoiceStatus.WaitsForLegs => $"Merges once {(choice.Note is { Length: > 0 } legs ? legs : "its legs")} {(choice.Note?.Contains(',') == true ? "are" : "is")} done: a leg of the flight makes the review's fixes first. Nothing to press.",
        ChoiceStatus.Merging => "The node is merging this PR now: nothing to press.",
        _ => "Merged: this card goes in a moment.",
    };

    /// <summary>What an armed Merge says in place of its verb: it is not pressed again, it is waited on.</summary>
    internal const string ArmedLabel = "Merging when checks pass";

    /// <summary>The armed merge's fill, a violet no other status uses (green passes, amber runs, red fails, blue is a plain button). Its words are 4.5:1 or more on it in both palettes.</summary>
    internal static RGBAColor32 ArmedBg => Palette.Current.ArmedBg;

    internal static RGBAColor32 ArmedText => Palette.Current.ArmedText;

    /// <summary>The button's colours for a choice's status: green when its checks pass, amber while they run, red when one failed, violet once armed.</summary>
    /// <remarks>Which status takes which tone is the contract's one table (<see cref="ChoiceStatus.Rows"/>, #937); this maps a tone to the palette.</remarks>
    internal static (RGBAColor32 Bg, RGBAColor32 Hover)? StatusTint(string? status) => ChoiceStatus.ToneOf(status) switch
    {
        ChoiceTone.Pass => (Palette.Current.PassTint, Palette.Current.PassTintHover),
        ChoiceTone.Pending => (Palette.Current.PendTint, Palette.Current.PendTintHover),
        ChoiceTone.Fail => (Palette.Current.FailTint, Palette.Current.FailTintHover),
        ChoiceTone.OnItsWay => (ArmedBg, ArmedBg),
        _ => null,
    };

    /// <summary>
    /// The ink of a choice's pill, the one place that says it: black on the armed fill, else the ink of the library's controls beside it
    /// (Bright in Standard, pure red in Night), also for a choice with no tone, whose fill is the neutral control fill.
    /// </summary>
    internal static RGBAColor32 StatusInk(string? status) =>
        ChoiceStatus.ToneOf(status) == ChoiceTone.OnItsWay ? ArmedText : UiThemes.Current.Palette.BodyText;

    /// <summary>
    /// A card's choice as a control: a button for what can be pressed, tinted by its status; an armed merge, which is waited
    /// on and not pressed (a second press would only arm it again), a state chip in the same size and place with no hover and
    /// no click. The one place a Merge is drawn, so the card and the flight's page cannot disagree about it.
    /// </summary>
    internal static Layout.Node ChoiceControl(CardChoice choice, string? detail, string action, Action onClick, bool wrap = false) =>
        IsChip(choice.Status)
            ? ChoicePill(StatusLabel(choice, detail, wrap ? WrappedNoteFits : NoteFits), false, null, null, null, StatusInk(choice.Status), ChipTooltip(choice), Layout.DockSide.Left, wrap, StatusTint(choice.Status)?.Bg)
            : ChoicePill(StatusLabel(choice, detail, wrap ? WrappedNoteFits : NoteFits), false, action, onClick, StatusTint(choice.Status), StatusInk(choice.Status), choice.Hint, wrap: wrap);
}

/// <summary>What the chrome hands the panel's key: the screens its cards' transcripts and legs are looked up in, by reference.</summary>
internal readonly record struct PanelContext(object? Sessions, object? Flights);

/// <summary>Everything the cards panel's build reads (see <see cref="CardsView{TSurface}.Render"/>); the bounds, the scale, the font and the palette are the kept layout's own.</summary>
internal readonly record struct PanelKey(CardsScreen Screen, PanelContext Context, PlayChoice? Play, bool OnChatPage, bool CanTell, string? Focus, PullRequestsRow? PullRequests,
    bool HandledOpen, Func<string, IReadOnlyList<IdeaLink>>? IdeaLinks, long ClockMinute, object Dismissed, object Refused, TimeSpan StaleAfter, LegBook Legs,
    int PageRepeats, bool PageNarrow, bool PageGrid, int State, float ScrollOffset);
