using System.Collections.Immutable;
using DIR.Lib;
using Pilot.Commands;

namespace Pilot.Ui;

/// <summary>
/// What the sessions view shows: the rows, already in words and in order, and where they came from.
/// </summary>
/// <param name="Lines">The rows, in drawing order (<see cref="SessionLine.Build"/>).</param>
/// <param name="Source">Where the data comes from, as the header says it: <c>snapshot file snapshot.sample.json</c>.</param>
/// <param name="AsOf">The moment the rows describe, which "3m ago" counts from.</param>
/// <param name="Usage">The account's usage in a line (<see cref="Pilot.Contracts.UsageRow.Line(DateTimeOffset, TimeZoneInfo)"/>); null when the node has none.</param>
/// <param name="Account">Whose usage it is, and whose sessions these are, in a line (<see cref="Pilot.Contracts.AccountRow.Line()"/>); null when the node knows none.</param>
internal sealed record SessionsScreen(IReadOnlyList<SessionLine> Lines, string Source, DateTimeOffset AsOf, string? Usage = null, string? Account = null)
{
    /// <summary>Whether the node's snapshot has come (#518): before it, an empty list is not yet read, and the page says it is loading, not "No …".</summary>
    public bool Read { get; init; } = true;

    /// <summary>What In play left out, named (<c>5 ended hidden</c>); null while nothing is hidden.</summary>
    public string? Hidden { get; init; }

    /// <summary>True while the node is sending the history an in-play snapshot left out, so the page says so in words (no spinner).</summary>
    public bool HistoryComing { get; init; }

    /// <summary>The session a jump opened that In play would have left out, named; null while there is none.</summary>
    public string? Outside { get; init; }

    /// <summary>The count without what is hidden: <c>6 sessions · 4 live · 1 waiting on you</c>.</summary>
    public string Counts
    {
        get
        {
            var live = Lines.Count(l => l.IsLive);
            var waiting = Lines.Count(l => l.Row.State == Pilot.Contracts.SessionState.Waiting);
            var summary = $"{Lines.Count} {(Lines.Count == 1 ? "session" : "sessions")} · {live} live";
            return waiting > 0 ? $"{summary} · {waiting} waiting on you" : summary;
        }
    }

    /// <summary>The header's count, naming what is hidden: <c>6 sessions · 4 live · 5 ended hidden</c>.</summary>
    public string Summary => (Hidden is null ? Counts : $"{Counts} · {Hidden}") + (HistoryComing ? " · ended sessions are coming" : "");

    // While the history is coming the ended rows held are only those the in-play snapshot carried: the hidden count is a count so far, not the
    // whole, and says so rather than read a small number that then jumps (PIL1723 R1.12).
    private string SoFar => HistoryComing ? " so far" : "";

    /// <summary>
    /// The sessions in play: working, waiting and idle. The ended and failed go; an archived row is the archive toggle's to
    /// show or hide, so it is neither kept nor counted here.
    /// </summary>
    /// <param name="keep">The key of a row to show whatever its state (a jump to it), which the page says is outside In play.</param>
    public SessionsScreen InPlay(string? keep = null)
    {
        static bool Moves(SessionLine l) => l.Row.Archived || l.Row.State is Pilot.Contracts.SessionState.Working or Pilot.Contracts.SessionState.Waiting or Pilot.Contracts.SessionState.Idle;
        var kept = Lines.Where(l => Moves(l) || l.Key == keep).ToList();
        var hidden = Lines.Count - kept.Count;
        var outside = keep is null ? null : Lines.FirstOrDefault(l => l.Key == keep && !Moves(l));
        return this with { Lines = kept, Hidden = hidden > 0 ? $"{hidden} ended hidden{SoFar}" : null, Outside = outside is null ? null : $"{outside.Name} is outside In play" };
    }
}

/// <summary>
/// Every session as a row: role and flight, model and effort, context against its window, time since its last
/// response, state and spend. Generic over the surface, so the window (<c>VulkanContext</c>) and the CPU capture
/// (<c>RgbaImage</c>) paint the same tree.
/// </summary>
/// <remarks>
/// The screen is a header over a main area, and the rows live in the main area. The left rail, the flight cards and
/// the watchtower panel come later and take their places around it (#51); the rows do not move when they do.
/// Up and Down move the selection (<see cref="PixelWidgetBase{TSurface}.ListCursor"/>); a click selects a row. The
/// selection follows the session, not the place: a live list reorders as sessions change state, and the row you
/// picked stays picked. With <see cref="CanSay"/>, a bar at the foot takes text for the selected session, and Enter
/// hands it to <see cref="OnSay"/>.
/// </remarks>
internal sealed class SessionsView<TSurface>(Renderer<TSurface> renderer) : PilotWidgetBase<TSurface>(renderer)
{
    public const string ListId = "sessions";

    // Design units; PaintLayout scales them by DpiScale.
    private const float HeaderHeight = TopBar.Height;
    private const float SayBarHeight = 52f;

    /// <summary>Takes the keyboard to the say bar from anywhere, a row or the list: Ctrl beats a focused field, so it always reaches it.</summary>
    public static readonly KeyChord SayShortcut = new(InputKey.S, InputModifier.Ctrl);
    private const float RowHeight = 54f;
    private const float SubagentRowHeight = 28f;
    private const float SubagentIndent = 16f;
    private const float FirstLine = 22f;
    private const float SecondLine = 18f;
    private const float Gutter = 16f;

    // Column widths, as they are before a reader drags a divider. The session column takes what the fixed ones leave,
    // which is a little under 300 at 1280 wide (said with the action column at 84; at 104 it may be up to 20 less). The Model column (190, wide enough for Name version [1m] · effort) is the first optional one to go on a narrower page.
    private const float ModelWidth = 190f;
    private const float ContextWidth = 160f;
    private const float LastWidth = 120f;
    private const float StateWidth = 160f;
    private const float SpendWidth = 130f;
    private const float AgeWidth = 80f;
    private const float RateWidth = 90f;
    // The action column holds Archive or Restore, and "Archive …" or "Restore …" while the node answers. Since DIR.Lib 11.134 a button's label ends in an
    // ellipsis at its room instead of running over the button's edge. In pilot-tui (8 units a column) a one-row button keeps a cell of padding and a cell of
    // ring each side, so the nine-letter working label needs 13 columns, 104 units; at 84 (10 columns) it read "Archi…". In pixels the label and padding
    // need about 70, so the GUI's column only grows.
    private const float ActWidth = 104f;
    private const float NodeWidth = 64f;

    // The room the Session column keeps for a role and a name ("worker · ORB204 / parser"): the optional columns drop
    // before it gives any of it up. On a page too narrow for the table (ListTable.Fit) it keeps less, by its weight most of what there
    // is, and the name then ends in an ellipsis, the row's tooltip having the whole of it, led by the name (ChipBrief.Session does not carry it).
    private const float SessionMin = 200f;
    private const float SessionSqueezedMin = 80f;
    private const float SessionSqueezedWeight = 6f;
    // What a page too narrow for the table leaves the State and Node columns, which cannot be dropped: their words end in an ellipsis.
    private const float StateMin = 64f;
    private const float NodeMin = 40f;

    private static RGBAColor32 Ground => TranscriptPane.Ground;
    private static RGBAColor32 HeaderBg => Palette.Current.HeaderBg;
    private static RGBAColor32 RowAltBg => Palette.Current.RowAltBg;
    private static RGBAColor32 RowHoverBg => Palette.Current.RowHoverBg;
    private static RGBAColor32 RowFocusBg => Palette.Current.RowFocusBg;
    private static RGBAColor32 RowFocusHoverBg => Palette.Current.RowFocusHoverBg;
    private static RGBAColor32 MenuBg => Palette.Current.MenuBg;
    private static RGBAColor32 Bright => Palette.Current.Bright;
    private static RGBAColor32 Body => Palette.Current.Body;
    private static RGBAColor32 Dim => Palette.Current.Dim;
    private static RGBAColor32 Faint => Palette.Current.Faint;
    internal static RGBAColor32 Track => Palette.Current.Track;
    private static RGBAColor32 Working => Palette.Current.Flying;
    private static RGBAColor32 Waiting => Palette.Current.Held;
    private static RGBAColor32 Idle => Palette.Current.Landed;
    private static RGBAColor32 Ended => Palette.Current.Faint;
    private static RGBAColor32 Failed => Palette.Current.Failed;
    private static RGBAColor32 Low => Palette.Current.Low;

    // Model, Last response, Spend, Age, Spend/min and the archive button are the columns a narrow window drops, each as it can no longer
    // have its whole width (Optional), so the Session column keeps its SessionMin for the role and the name. The engine
    // decides, from the room it has; no width is measured here.

    /// <summary>The open session's attachments and the viewer that opens one; the chrome shares one with the Flights page.</summary>
    public AttachmentGallery Gallery { get; set; } = new();

    private readonly ListScrollController _scroll = new() { Mode = ScrollBarMode.Interactive };


    /// <summary>The lists this page scrolls, whose scroll bars <see cref="PilotWidgetBase{TSurface}.WithoutScrollBars"/> takes away.</summary>

    protected override IEnumerable<ListScrollController> PageScrolls => [_scroll];

    /// <summary>The page's table: its columns' widths, which a drag on a title's divider changes and the GUI keeps.</summary>
    public ListTable Table { get; } = new("sessions");
    private IReadOnlyList<SessionLine> _lines = [];
    private Func<SessionLine, bool>? _pendingFirst;

    /// <summary>The rows as the last frame showed them: filtered and in the clicked sort's order, the order <see cref="Selected"/> indexes.</summary>
    internal IReadOnlyList<SessionLine> Shown => _lines;

    /// <summary>The selected row's index into <see cref="SessionsScreen.Lines"/>, or -1 with none.</summary>
    public int Selected => ListCursor.ListId == ListId ? ListCursor.Index : -1;

    /// <summary>The selected session's row id, which the selection follows when the rows reorder.</summary>
    public string? SelectedId { get; private set; }

    /// <summary>Whether the screen has a node to say things through: the say bar shows only then.</summary>
    public bool CanSay { get; set; }

    /// <summary>The say bar's field.</summary>
    public TextInputState SayInput { get; } = new();

    /// <summary>What became of the last thing said, under the field: <c>resumed pil5-say-bg</c>, or the node's refusal.</summary>
    public string? SayStatus { get; set; }

    /// <summary>Whether this user may command a node's rows (its own, or one it holds a grant for); null: every row.</summary>
    public Func<NodeMark?, bool>? CanSteer { get; set; }

    /// <summary>Pairs this machine with a node, as the Fleet page's Pair does: the pill on a watch-only row.</summary>
    public Func<NodeMark, Task<string?>>? OnConnect { get; set; }

    /// <summary>The node of <paramref name="line"/> when this user may not command it, else null: its rows are here for a moment more after its grant went.</summary>
    private NodeMark? WatchOnly(SessionLine? line) => line?.Node is { Here: false } node && CanSteer?.Invoke(node) == false ? node : null;

    /// <summary>What a watch-only node's disabled actions say.</summary>
    public static string SteerHint(NodeMark node) => $"Pair with {node.Name} to steer";

    /// <summary>The flight of the session in front, open as a transcript or else selected: its cards are lit in the panel.</summary>
    public string? FocusFlight =>
        (Transcript.IsOpen ? _lines.FirstOrDefault(l => l.Key == Transcript.Key) : Selected >= 0 && Selected < _lines.Count ? _lines[Selected] : null)?.Row.Flight;

    /// <summary>The selected session's name, which the say bar names as its target.</summary>
    private string? SayTarget => Selected >= 0 && Selected < _lines.Count ? _lines[Selected].Name : null;

    /// <summary>The open session's transcript, shown in place of the table: double-click a row, Enter, or Open transcript.</summary>
    public TranscriptPane Transcript { get; } = new();

    /// <summary>The page's clock, which the transcript counts a running call's seconds by.</summary>
    public TimeProvider Time
    {
        get => Transcript.Time;
        set => Transcript.Time = value;
    }

    // The sessions whose subagents are listed under them, by row id.
    private readonly HashSet<string> _subagentsOpen = new(StringComparer.Ordinal);

    /// <summary>A row's right-click menu: what can be done with that session, each entry its own action.</summary>
    private readonly DropdownMenuState<string> _menu = new();
    private RectF32 _menuAt;

    /// <summary>The header's ? card: which pilot this is and where its things are; null shows no ? (a capture).</summary>
    public AboutCard? About { get; set; }

    /// <summary>The header's Autopilot switch, the same on every page.</summary>
    public AutopilotSwitch? Autopilot { get; set; }
    
    /// <summary>The header's Night switch, the same on every page.</summary>
    public NightSwitch? Night { get; set; }

    /// <summary>The window's node selection, whose pills the header shows while there is more than one node.</summary>
    public NodeFilter? Nodes { get; set; }

    /// <summary>The window's In play / Everything choice, whose pills sit beside the node pills; null shows everything, as a capture does.</summary>
    public PlayFilter? Play { get; set; }

    // The session a jump opened, shown whatever In play says until the selection moves off it.
    private string? _pinned;

    // The rows before In play and the archive toggle left any out: an open transcript still finds its session among them.
    private IReadOnlyList<SessionLine> _whole = [];

    // Whether the rows come from more than one node, and so have a Node column; set by Tree.
    private bool _marked;

    /// <summary>Opens a web page: a link in a transcript, a session's answer in the browser.</summary>
    public Action<string>? OnOpen { get; set; }

    /// <summary>Opens a session's folder in the file manager, the menu's Open its folder. Null in a window on a node of another machine.</summary>
    public Action<OwnPath>? OnOpenPath { get; set; }

    /// <summary>Opens the new-flight wizard with a repo chosen (by its name): the menu's New flight in it.</summary>
    public Action<string>? OnNewFlight { get; set; }

    // The right-click menu of the links that leave the app (Answer in the browser): Copy URL.
    private readonly LinkMenu _links = new();

    /// <summary>Puts text on the clipboard; the menu's Copy entries and the links' Copy URL. Null where the host has no clipboard.</summary>
    public Action<string>? CopyText
    {
        get => _links.CopyText;
        set => _links.CopyText = value;
    }

    /// <summary>Asks the host for a frame, for the links' "Copied" notice that fades; set by the host.</summary>
    public Action? Changed
    {
        get => _links.Changed;
        set
        {
            _links.Changed = value;
            Presses.Changed = value;
        }
    }

    /// <summary>The links' menu: its open items and its notice.</summary>
    internal LinkMenu Links => _links;

    /// <summary>Whether a row's right-click menu is open.</summary>
    public bool MenuOpen => _menu.IsOpen;

    /// <summary>The open menu's entries, in order.</summary>
    public IReadOnlyList<DropdownItem<string>> MenuItems => _menu.Items;

    /// <summary>Whether archived sessions are listed too; off by default, the header's toggle flips it.</summary>
    public bool ShowArchived { get; set; }

    /// <summary>
    /// Runs a button's verb on the node (archive one, archive every ended one, bring one back) and answers with the node's refusal in its
    /// words, or null when it took it. Pressed through <see cref="Presses"/>: working at once, the outcome said beside the say bar.
    /// </summary>
    public Func<FlightAction, Task<string?>>? OnAction { get; set; }

    /// <summary>What a press of a button of this page is doing, by the row's key (the page's own key for the header's): working, taken, or refused.</summary>
    internal Presses Presses { get; } = new() ;

    /// <summary>
    /// Runs <paramref name="actions"/> (one per node, for "Archive ended") through <see cref="Presses"/> as the button <paramref name="hit"/>
    /// of <paramref name="key"/>: the button reads its working label at once and takes no second press, the bar beside the say field says the
    /// outcome, and a refusal in the node's words.
    /// </summary>
    internal Task Run(string key, string hit, string label, params FlightAction[] actions)
    {
        if (OnAction is not { } send || Presses.PendingOf(key) is not null)
        {
            return Task.CompletedTask;
        }
        SayStatus = $"{label}…";
        return PressedAsync();

        async Task PressedAsync()
        {
            var refused = await Presses.PressAsync(key, hit, async _ =>
            {
                string? first = null;
                foreach (var action in actions)
                {
                    first ??= await send(action);
                }
                return first;
            }, say: why => $"refused: {label}: {why}");
            SayStatus = refused ?? $"ok: {label}";
            Presses.Changed?.Invoke();
        }
    }

    /// <summary>Asks <paramref name="node"/> for a grant through <see cref="OnConnect"/>: the button reads "asking…" until the grant answers.</summary>
    internal void AskGrant(NodeMark node, string hit)
    {
        if (OnConnect is { } connect)
        {
            _ = Presses.PressAsync($"connect:{node.Where}", hit, _ => connect(node));
        }
    }

    /// <summary>A node-bound button of a page: a pill showing <paramref name="label"/> while nothing of <paramref name="key"/> is with the node, else a dimmed working label made from it.</summary>
    private Layout.Node NodeButton(string key, string hit, string label, Action onClick, bool header = false) =>
        Presses.Button(key, hit,
            () => header ? Layout.Builder.Button(label, Layout.ButtonKind.Standard, onClick, UiThemes.Current, hit: new HitResult.ButtonHit(hit)) : Layout.Builder.Button(label, Layout.ButtonKind.Standard, onClick, UiThemes.Current, hit: new HitResult.ButtonHit(hit)),
            pressed => CardsView<TSurface>.Dead(pressed ? $"{label} …" : label));

    // What the header says about what is left out, and what Archive ended would put away; set by Tree.
    private int _archivedCount;
    private int _endedCount;
    private IReadOnlyList<SessionLine> _endedLines = [];
    // The ended rows of a watch-only node: shown, but not this window's to archive, so left out of the count (#192).
    private int _endedWatchOnly;

    /// <summary>
    /// Called with the selected session's line and the text when Enter is pressed in the say bar; answers with the node's refusal in its
    /// words, or null when it took the text. The field keeps the text until then. A host that has more to say of a taken one than "said to"
    /// (resumed, relayed) sets <see cref="SayStatus"/> before it answers.
    /// </summary>
    public Func<SessionLine, string, Task<string?>>? OnSay { get; set; }

    /// <summary>
    /// Says the text to one session of "Say to all shown" and answers with the node's refusal in its words, or null when it was delivered.
    /// The view picks the rows, skips watch-only ones and sums up; the host sends, as it does for <see cref="OnSay"/>.
    /// </summary>
    public Func<SessionLine, string, Task<string?>>? OnSayAll { get; set; }

    /// <summary>
    /// The shown rows "Say to all shown" tells: those <c>pilot say-all</c> picks with its defaults (active, no validators,
    /// no watchtower, never an archived one), after the archived toggle and the node pills have left rows out.
    /// </summary>
    private IReadOnlyList<SessionLine> SayAllPicks
    {
        get
        {
            var filter = new SayAllFilter();
            return [.. _lines.Where(l => filter.Matches(l.Row))];
        }
    }

    /// <summary>How many rows "Say to all shown" would tell, which its pill counts; 0 when there is no node to tell them through.</summary>
    public int SayAllCount => CanSay && OnSayAll is not null ? SayAllPicks.Count : 0;

    /// <summary>
    /// Sends the say bar's text to every row <see cref="SayAllCount"/> counts, one after the other, and clears the bar.
    /// A watch-only node's rows are not said to; <see cref="SayStatus"/> sums up: <c>said to 3, 1 refused</c>.
    /// </summary>
    internal async Task SayAllAsync()
    {
        var text = SayInput.Text.Trim();
        var picks = SayAllPicks;
        if (OnSayAll is not { } send || !CanSay || text.Length == 0 || picks.Count == 0 || Presses.PendingOf(SayAllKey) is not null)
        {
            return;
        }

        SayStatus = $"saying to {picks.Count}…";
        await Presses.PressAsync(SayAllKey, SayAllHit, async _ =>
        {
            int said = 0, refused = 0, watched = 0;
            string? firstWhy = null;
            foreach (var line in picks)
            {
                if (WatchOnly(line) is not null)
                {
                    watched++;
                    continue;
                }

                string? why;
                try
                {
                    why = await send(line, text);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    why = ex.Message;
                }
                if (why is null)
                {
                    said++;
                }
                else
                {
                    refused++;
                    firstWhy ??= why;
                }
            }

            // The text goes once the node took it for someone; a refusal for every row leaves it to be sent again.
            if (said > 0 && SayInput.Text.Trim() == text)
            {
                SayInput.Text = "";
                SayInput.CursorPos = 0;
            }
            SayStatus = $"said to {said}{(refused > 0 ? $", {refused} refused" : "")}{(watched > 0 ? $", {watched} not paired" : "")}{(said == 0 && firstWhy is not null ? $": {firstWhy}" : "")}";
            return null;
        });
        Presses.Changed?.Invoke();
    }

    private const string SayAllKey = "say-all";
    private const string SayAllHit = "sessions:say-all";

    /// <summary>
    /// Hands this view's window context to the other pages and panels, so the one input router (built on this view's
    /// <see cref="PixelWidgetBase{TSurface}.Ui"/>) moves the keyboard between all their fields: the Flights page's
    /// why field and the chat's box take text only because of it.
    /// </summary>
    public void ShareWith(params PixelWidgetBase<TSurface>[] others) => ShareUiContext(others);

    internal override Action<string>? SelectionCopy => CopyText;

    internal override LinkMenu? SelectionLinks => Transcript.IsOpen ? Transcript.Links : _links;

    protected override RectF32 SelectionViewport => Transcript.IsOpen ? Transcript.Viewport : _scroll.Viewport;

    internal override bool SelectionBlocked => base.SelectionBlocked || About is { IsOpen: true } || _menu.IsOpen || Transcript.MenuOpen;

    public void Render(SessionsScreen screen, RectF32 bounds)
    {
        UsePalette(Night);
        BeginFrame();
        Table.PageWidth = Scale.ToDesignX(bounds.Width);
        NoteHeight(bounds);
        RenderLayout(Tree(screen), bounds, drawFill: Gallery.DrawFill);
    }

    /// <summary>
    /// The page as a tree: what <see cref="Render"/> paints, and what pilot-tui arranges in cells. Whatever room it gets, the
    /// engine fits it: the optional columns drop as they can no longer be whole.
    /// </summary>
    internal Layout.Node Tree(SessionsScreen screen)
    {
        UsePalette(Night);
        // Archived rows are left out unless asked for: the selection and the count follow what is shown.
        _archivedCount = screen.Lines.Count(l => l.Row.Archived);
        var ended = screen.Lines.Where(l => !l.Row.Archived && l.Row.State is Pilot.Contracts.SessionState.Ended or Pilot.Contracts.SessionState.Failed).ToList();
        _endedLines = [.. ended.Where(l => WatchOnly(l) is null)];
        _endedWatchOnly = ended.Count - _endedLines.Count;
        _endedCount = _endedLines.Count;
        _whole = screen.Lines;
        if (!ShowArchived && _archivedCount > 0)
        {
            screen = screen with { Lines = [.. screen.Lines.Where(l => !l.Row.Archived)] };
        }
        if (_pendingFirst is { } jump && Play is { Choice: not PlayChoice.Everything } && screen.Lines.FirstOrDefault(jump) is { } outside
            && !screen.InPlay().Lines.Any(l => l.Key == outside.Key))
        {
            // A jump to an ended session: shown whatever In play says, named as outside it, as a jump has always been.
            Pin(outside);
        }
        if (_pinned is not null && SelectedId != _pinned)
        {
            _pinned = null;
        }
        // No session is planned, so the bar has no Planned here; with the window's choice on it, this page shows what In play does and In play is lit.
        if (Play is { Choice: not PlayChoice.Everything })
        {
            screen = screen.InPlay(_pinned);
        }
        // A clicked title's order, before the selection is resolved: it follows its session by key, wherever the sort puts it.
        screen = screen with { Lines = Table.Order(screen.Lines, l => l.Node?.Name ?? "", SortKeys) };
        _lines = screen.Lines;
        _marked = screen.Lines.Any(l => l.Node is not null);
        if (_pendingFirst is { } wanted)
        {
            // Asked for from another page: on the screen as filtered now, not as it was when the page was asked for.
            _pendingFirst = screen.HistoryComing ? wanted : null;
            if (screen.Lines.FirstOrDefault(wanted) is { } first)
            {
                _pendingFirst = null;
                SelectedId = first.Key;
                // The rows come in order of state, waiting first: the first of them is at the head of the list, so the
                // top of the list is where it, and the others waiting with it, are on screen.
                _scroll.AtomOffset = 0;
            }
        }
        if (screen.Lines.Count == 0)
        {
            ListCursor.Close();
        }
        else
        {
            var index = SelectedId is { } id ? IndexOf(screen.Lines, id) : -1;
            if (index < 0)
            {
                index = Math.Clamp(Selected, 0, screen.Lines.Count - 1);
            }
            if (!ListCursor.IsOpen || ListCursor.RowCount != screen.Lines.Count)
            {
                ListCursor.Open(ListId, index, screen.Lines.Count);
            }
            else if (ListCursor.Index != index)
            {
                ListCursor.MoveTo(index);
            }
        }
        SelectedId = Selected >= 0 && Selected < screen.Lines.Count ? screen.Lines[Selected].Key : null;

        SayInput.OnCommit = Commit;
        SayInput.Placeholder = SelectedId is null
            ? "No session selected"
            : $"Say to {screen.Lines[Selected].Name} · Enter sends";

        return Build(screen);
    }

    /// <summary>
    /// Selects <paramref name="line"/> and keeps its row on the page whatever In play says (the page names it as outside In
    /// play), until the selection moves off it: a jump to a session that has ended.
    /// </summary>
    public void Pin(SessionLine line)
    {
        _pinned = line.Key;
        SelectedId = line.Key;
    }

    /// <summary>
    /// Selects the first row <paramref name="match"/> finds, and scrolls the list to its head, at the next frame: the
    /// rows are those the page shows then (a node filter set in the meantime applies), and the selection is by key, so
    /// it holds as they reorder. Nothing happens if no row matches.
    /// </summary>
    public void SelectFirst(Func<SessionLine, bool> match) => _pendingFirst = match;

    /// <summary>Whether the last page built held a row <paramref name="match"/> finds, before In play left any out: false says the feed may not have it yet (its history is not here).</summary>
    public bool Holds(Func<SessionLine, bool> match) => _whole.Any(match);

    /// <summary>The cursor stepped onto a row (a key or a click): the session it follows is that row's.</summary>
    protected override void CursorMoved(int index)
    {
        if (index >= 0 && index < _lines.Count)
        {
            SelectedId = _lines[index].Key;
        }
    }

    /// <summary>Moves the selection to the row <paramref name="index"/>, and the session it follows with it.</summary>
    public void Select(int index)
    {
        if (index >= 0 && index < _lines.Count)
        {
            ListCursor.MoveTo(index);
            SelectedId = _lines[index].Key;
        }
    }

    private static int IndexOf(IReadOnlyList<SessionLine> lines, string id)
    {
        for (var i = 0; i < lines.Count; i++)
        {
            if (lines[i].Key == id)
            {
                return i;
            }
        }

        return -1;
    }

    private async Task Commit(string text)
    {
        var line = Selected >= 0 && Selected < _lines.Count ? _lines[Selected] : null;
        if (line is null || string.IsNullOrWhiteSpace(text) || OnSay is not { } say)
        {
            return;
        }
        if (WatchOnly(line) is { } watched)
        {
            SayStatus = SteerHint(watched);
            return;
        }

        // The text stays in the field until the node takes it: a refusal leaves it to be sent again, and says why beside the bar.
        var typed = text.Trim();
        var working = $"saying to {line.Name}…";
        // Says go out in the order sent, and each one is shown as sending; the same words again while they are with the node send nothing.
        var key = $"say:{line.Key}:{typed}";
        if (Presses.PendingOf(key) is not null)
        {
            return;
        }
        SayStatus = working;
        var pending = new PendingSay(line.Row.Id, typed);
        ImmutableInterlocked.Update(ref _pending, p => p.Add(pending));
        string? refused;
        try
        {
            refused = await Presses.PressAsync(key, "sessions:say", _ => say(line, typed), say: why => $"refused: {why}");
        }
        finally
        {
            ImmutableInterlocked.Update(ref _pending, p => p.Remove(pending));
        }
        if (refused is not null)
        {
            SayStatus = refused;
        }
        else
        {
            if (SayInput.Text.Trim() == typed)
            {
                SayInput.Text = "";
                SayInput.CursorPos = 0;
            }
            // A host that said more of it (resumed, relayed) has replaced the working line already.
            if (SayStatus == working)
            {
                SayStatus = $"said to {line.Name}";
            }
        }
        Presses.Changed?.Invoke();
    }

    private sealed record PendingSay(string RowId, string Text);

    private ImmutableList<PendingSay> _pending = [];

    /// <summary>The says to the selected row the node has not answered yet, in the order sent.</summary>
    public IReadOnlyList<string> Sending => Selected >= 0 && Selected < _lines.Count
        ? [.. _pending.Where(p => p.RowId == _lines[Selected].Row.Id).Select(p => p.Text)]
        : [];

    // The status line while a say is out: each one marked, dimmed like the line; the host's words once none is.
    private string? SayLine()
    {
        var sending = Sending;
        return sending.Count == 0 ? SayStatus : string.Join(" · ", sending.Select(t => $"sending… {(t.Length > 60 ? t[..59] + "…" : t)}"));
    }

    public override bool HandleInput(InputEvent evt)
    {
        // A link's menu, and the keys that reach it, ahead of the list's: the transcript's links are painted in this widget too.
        if (evt is InputEvent.KeyDown linkKey && (Transcript.IsOpen ? Transcript.Links : _links).HandleKey(linkKey, this))
        {
            return true;
        }
        // Enter opens the selected session's transcript; Escape goes up to the table.
        if (evt is InputEvent.KeyDown { Key: InputKey.Enter } && !Transcript.IsOpen && Selected >= 0 && Selected < _lines.Count && Transcript.Load is not null)
        {
            Transcript.Open(_lines[Selected]);
            return true;
        }
        if (evt is InputEvent.KeyDown { Key: InputKey.Escape } && Transcript.IsOpen)
        {
            Transcript.GoUp();
            return true;
        }
        // Right lists the selected session's subagents under it, Left puts them away.
        if (evt is InputEvent.KeyDown { Key: InputKey.Right or InputKey.Left } arrow && !Transcript.IsOpen && Selected >= 0 && Selected < _lines.Count
            && _lines[Selected].Row.Subagents is { Length: > 0 })
        {
            var id = _lines[Selected].Key;
            return arrow.Key == InputKey.Right ? _subagentsOpen.Add(id) : _subagentsOpen.Remove(id);
        }
        if (evt is not InputEvent.KeyDown key || !HandleListKey(key.Key, key.Modifiers))
        {
            return false;
        }

        if (Selected >= 0 && Selected < _lines.Count)
        {
            SelectedId = _lines[Selected].Key;
        }
        return true;
    }

    /// <summary>The whole screen as one tree: header, then the main area, then the say bar when there is a node; a row's
    /// menu over it while open.</summary>
    internal Layout.Node Build(SessionsScreen screen)
    {
        var page = WhenShort((CanSay
                ? Layout.Builder.VStack(Header(screen), Page(screen).HStar(), SelectedLegLine(), SayBar())
                : Layout.Builder.VStack(Header(screen), Page(screen).HStar(), SelectedLegLine()))
            .Bg(Ground)
            .Stretch());
        page = About?.Over(page) ?? page;
        // The open transcript's chips that did not fit on a row, as a menu over the page.
        page = Transcript.Over(page, HeaderHeight);
        page = WithPageSelection(page);
        page = _menu.IsOpen
            ? Layout.Builder.Overlay(page, Layout.Builder.Dropdown(_menuAt, _menu, 13f, Bright, MenuBg, RowFocusBg))
            : page;
        return _links.Over(page);
    }

    /// <summary>
    /// Opens <paramref name="line"/>'s menu where it was right-clicked, the row selected: open its transcript, say something
    /// to it, archive or restore it, open its folder, copy its session id. Each entry is only there while it can be done.
    /// </summary>
    public void OpenMenu(SessionLine line, int index, PointerPress at)
    {
        Select(index);
        var row = line.Row;
        var ended = row.State is Pilot.Contracts.SessionState.Ended or Pilot.Contracts.SessionState.Failed;
        var target = Pilot.Contracts.Verbs.SessionTarget(row.Id);
        var items = new List<DropdownItem<string>>();
        if (Transcript.Load is not null)
        {
            items.Add(new DropdownItem<string>("Open transcript", "transcript") { OnChoose = () => Transcript.Open(line) });
        }
        var watched = WatchOnly(line);
        if (watched is not null)
        {
            // Disabled, and why: the one entry that can be chosen asks for the grant.
            items.Add(new DropdownItem<string>(SteerHint(watched), "connect") { OnChoose = () => AskGrant(watched, $"session:{line.Key}:connect") });
        }
        else if (CanSay)
        {
            items.Add(new DropdownItem<string>($"Say to {line.Name}…", "say") { OnChoose = () => Ui.Focus.Focus(SayInput) });
        }
        if (watched is null && OnAction is not null && row.Kind == Pilot.Contracts.SessionKind.Background && !ended)
        {
            items.Add(new DropdownItem<string>("Stop", "stop") { OnChoose = () => _ = Run(line.Key, $"session:{line.Key}:stop", $"stop {line.Name}", new FlightAction($"stop {line.Name}", Pilot.Contracts.Verbs.Stop, target, []) { Node = line.Node }) });
        }
        if (OnNewFlight is { } newFlight && row.Repo is { Length: > 0 } repo)
        {
            items.Add(new DropdownItem<string>($"New flight in {repo}…", "new-flight") { OnChoose = () => newFlight(repo) });
        }
        if (watched is null && OnAction is not null && ended)
        {
            items.Add(row.Archived
                ? new DropdownItem<string>("Restore", "restore") { OnChoose = () => _ = Run(line.Key, $"session:{line.Key}:restore", $"restore {line.Name}", new FlightAction($"restore {line.Name}", Pilot.Contracts.Verbs.Archive, target, ["undo"]) { Node = line.Node }) }
                : new DropdownItem<string>("Archive", "archive") { OnChoose = () => _ = Run(line.Key, $"session:{line.Key}:archive", $"archive {line.Name}", new FlightAction($"archive {line.Name}", Pilot.Contracts.Verbs.Archive, target, []) { Node = line.Node }) });
        }
        if (OnOpenPath is { } open && row.Cwd.Length > 0)
        {
            items.Add(PlaneLink.MenuItem("Open its folder", "folder", row.Cwd, line.Node, open));
        }
        if (CopyText is { } copy)
        {
            items.Add(new DropdownItem<string>("Copy session id", "copy-id") { OnChoose = () => copy(Pilot.Contracts.PlainText.Row(row.SessionId)) });
            items.Add(new DropdownItem<string>("Copy its folder", "copy-folder") { OnChoose = () => copy(Pilot.Contracts.PlainText.Row(row.Cwd)) });
        }
        if (items.Count == 0)
        {
            return;
        }
        _menu.Items = [.. items];
        // Hung where the press was, a point: the menu is as wide as its widest entry, measured, and kept on screen.
        _menuAt = new RectF32(at.X, at.Y, 0f, 0f);
        _menu.IsOpen = true;
    }

    // The terminal's detail line (#954): what the selected session's leg is for, its state and its flight, above the say bar; nothing in the window.
    private Layout.Node SelectedLegLine() =>
        LegName.DetailLine(Selected >= 0 && Selected < _lines.Count ? Legs.Find(_lines[Selected]) : null, Dim);

    // The target sits beside the field, not only in its placeholder: the field holds the keyboard from the first frame,
    // and a focused field hides its placeholder.
    private Layout.Node SayBar() => Selected >= 0 && Selected < _lines.Count && WatchOnly(_lines[Selected]) is { } watched
        ? Layout.Builder.VStack(
                Layout.Builder.HStack([
                        Layout.Builder.Text($"Say to {_lines[Selected].Name}", 14f, Dim).WAuto(),
                        Layout.Builder.Text(SteerHint(watched), 14f, Dim).WStar(),
                        .. (OnConnect is not null
                            // Pair stays a word for want of a glyph: SharpAstro/DIR.Lib#151. It reads "asking…" until the grant answers.
                            ? [Presses.Button($"connect:{watched.Where}", $"sessions:connect:{watched.Where}",
                                () => Layout.Builder.Button("Pair", Layout.ButtonKind.Standard, () => AskGrant(watched, $"sessions:connect:{watched.Where}"), UiThemes.Current, hit: new HitResult.ButtonHit($"sessions:connect:{watched.Where}")),
                                _ => CardsView<TSurface>.Dead("asking…"))]
                            : Array.Empty<Layout.Node>())])
                    .WithGap(12f)
                    .RowH(28f),
                Layout.Builder.Text(SayStatus ?? $"{watched.Name} is not paired with this machine", 11f, Dim).RowH(16f))
            .Pad(Gutter, 4f)
            .Bg(HeaderBg)
            .RowH(SayBarHeight)
        : Layout.Builder.VStack(
                Layout.Builder.HStack(
                        Layout.Builder.Text(SayTarget is { } target ? $"Say to {target}" : "No session selected", 14f, Body).WAuto(),
                        Layout.Builder.TextInput(SayInput, 15f, Palette.Input, focusOnOpen: true)
                            .WithShortcut(SayShortcut)
                            .WStar())
                    .WithGap(12f)
                    .RowH(28f),
                Layout.Builder.Text(SayLine() ?? "Ctrl+S to type here · Enter sends", 11f, Dim).RowH(16f))
            .Pad(Gutter, 4f)
            .Bg(HeaderBg)
            .RowH(SayBarHeight);

    private Layout.Node Header(SessionsScreen screen) =>
        TopBar.Build(new PageHeader("Sessions")
        {
            Counts = screen.Counts + (screen.HistoryComing ? " · ended sessions are coming" : ""),
            Hidden = screen.Hidden,
            HiddenAction = "sessions:play-all",
            Buttons = [.. HeaderButtons()],
            Source = PageHeader.SourceLine(screen.Source, screen.AsOf,
                string.Join(" · ", new[] { screen.Account, screen.Usage is { } usage ? $"usage {usage}" : null, screen.Outside }.Where(p => p is not null))
                    is { Length: > 0 } more ? more : null),
        }, new TopBarParts(Nodes, Play, Autopilot, About, Night));

    // The table, or the open session's transcript in its place.
    private Layout.Node Page(SessionsScreen screen)
    {
        if (!Transcript.IsOpen)
        {
            return Main(screen);
        }
        Transcript.CopyText = CopyText;
        Transcript.OpenLink = OnOpen;
        var open = _whole.FirstOrDefault(l => l.Key == Transcript.Key) ?? screen.Lines.FirstOrDefault(l => l.Key == Transcript.Key);
        var transcript = Transcript.Tree(live: open?.Row.State is not (null or Pilot.Contracts.SessionState.Ended or Pilot.Contracts.SessionState.Failed), open?.Row.Subagents, open, screen.AsOf);
        // The session's details: the node's copies of the images it recorded, over its transcript.
        return open is not null && Gallery.Section($"session:{open.Key}", AttachmentGallery.Of(open.Row.Artifacts, open.Node)) is { } attachments
            ? Layout.Builder.VStack(attachments.Pad(Gutter, 6f), transcript.HStar()).Stretch()
            : transcript;
    }

    // Open the selected session's transcript; say the bar's text to all shown; archive every ended session, and show or hide
    // the archived ones: each only while there is something for it to do.
    private IEnumerable<Layout.Node> HeaderButtons()
    {
        if (!Transcript.IsOpen && Transcript.Load is not null && Selected >= 0 && Selected < _lines.Count)
        {
            var line = _lines[Selected];
            yield return Layout.Builder.Button("Open transcript", Layout.ButtonKind.Standard, () => Transcript.Open(line), UiThemes.Current, hit: new HitResult.ButtonHit("sessions:open-transcript"));
        }
        // The say bar's text to every shown row say-all would pick: only with text in the bar and a row to tell.
        if (!Transcript.IsOpen && !string.IsNullOrWhiteSpace(SayInput.Text) && SayAllCount is > 0 and var sayAll)
        {
            yield return NodeButton(SayAllKey, SayAllHit, $"Say to all shown ({sayAll})", () => _ = SayAllAsync(), header: true);
        }
        if (_endedCount > 0 && OnAction is not null)
        {
            // Each node shown archives its own ended rows: with no node the verb went to this window's node alone, so
            // DE1's 181 stayed counted while SE1's 3 went (2026-10-24).
            var ended = _endedLines;
            const string key = "archive-ended";
            var archive = NodeButton(key, "sessions:archive-ended", $"Archive ended ({_endedCount})", () =>
            {
                _ = Run(key, "sessions:archive-ended", $"archive {ended.Count} ended", [.. ended.GroupBy(l => l.Node).Select(group =>
                    new FlightAction($"archive {group.Count()} ended{(group.Key is { } node ? $" on {node.Name}" : "")}",
                        Pilot.Contracts.Verbs.Archive, Pilot.Contracts.Verbs.SessionsTarget, []) { Node = group.Key })]);
            }, header: true);
            // A watch-only node's ended rows are not this window's to archive: left out of the count, and the button says so (#192).
            yield return _endedWatchOnly > 0
                ? archive.WithTooltip($"{_endedWatchOnly} ended on a node not paired {(_endedWatchOnly == 1 ? "is" : "are")} left out: pair with that node to archive {(_endedWatchOnly == 1 ? "it" : "them")}")
                : archive;
        }
        if (_archivedCount > 0)
        {
            yield return Layout.Builder.Button(ShowArchived ? "Hide archived" : $"Show archived ({_archivedCount})", Layout.ButtonKind.Standard, () => ShowArchived = !ShowArchived, UiThemes.Current, hit: new HitResult.ButtonHit("sessions:show-archived"));
        }
    }

    // Each session row's node, kept across frames while what its build reads stands (DIR.Lib KeptRows): a repeat frame builds and
    // measures only the rows whose key changed. The key holds everything Row reads; the handlers in a row read state when they run.
    private readonly KeptRows<string, RowKey> _kept = new();

    /// <summary>The legs the window knows (<see cref="PilotChrome{TSurface}.Legs"/>): a leg's name on a row says what the leg is for, its state and its flight.</summary>
    public LegBook Legs
    {
        get;
        set
        {
            field = value;
            Transcript.Legs = value;
        }
    } = LegBook.Empty;

    /// <summary>How many session rows were built since the view was made: the observable for "an unchanged row builds nothing".</summary>
    internal int RowBuilds => _kept.Builds;

    /// <summary>How many rows were built with their cells since the view was made (a row out of the built window is a blank, which RowBuilds counts too).</summary>
    internal int RowsWithCells { get; private set; }

    // Known cost, left as is: SessionLine compares its SessionRow's array members (Subagents, EarlierSessionIds, Artifacts) by reference, so a row
    // holding any of them is rebuilt on every new snapshot (a snapshot decodes fresh arrays); rows with none compare equal and are kept.
    private sealed record RowKey(SessionLine Line, int Index, bool Selected, string Columns, Same Palette, Same Theme, bool SubagentsOpen,
        bool WatchOnly, bool CanOpen, bool CanAct, bool CanCopy, string? Pending, (string Hit, bool Refused)? Mark, bool AnswerFocused, LegTip? Leg, bool Built = true);

    // Whether the focused link is this session's answer field ("session:<key>:answer"), compared in place: a string built per row per frame
    // would cost the allocation the keep exists to save.
    private static bool AnswerFocused(string? focused, string key)
    {
        const string Prefix = "session:";
        const string Suffix = ":answer";
        return focused is not null
            && focused.Length == Prefix.Length + key.Length + Suffix.Length
            && focused.StartsWith(Prefix, StringComparison.Ordinal)
            && focused.EndsWith(Suffix, StringComparison.Ordinal)
            && focused.AsSpan(Prefix.Length, key.Length).SequenceEqual(key);
    }

    private string _shape = "";

    // The fitted columns as one string, the same reference while they are unchanged, so each row's key compares it at a pointer's cost.
    private string ColumnsShape(IReadOnlyList<ListColumn> columns)
    {
        // The dragged widths too: Row lays its cells from them.
        var text = string.Join('|', columns.Select(c => $"{c.Header}:{c.Width.Value}:{c.Width.Min}:{c.Slot}"))
            + "#" + string.Join('|', Table.Saved.OrderBy(w => w.Key, StringComparer.Ordinal).Select(w => $"{w.Key}={w.Value}"));
        return text == _shape ? _shape : _shape = text;
    }

    private Layout.Node Main(SessionsScreen screen)
    {
        if (screen.Lines.Count == 0)
        {
            return Layout.Builder.Text(EmptyState.Line(screen.Read, screen.Source, screen.HistoryComing ? "No session in play yet: the ended ones are coming from the node" : screen.Hidden is null ? "No sessions" : "No session in play: Everything, above, shows the ended"), 16f, Dim, TextAlign.Center).Stretch();
        }

        var columns = Table.Fit(Columns());
        var shape = ColumnsShape(columns);
        var palette = new Same(Palette.Current);
        var theme = new Same(UiThemes.Current);
        var rows = new List<Layout.Node>(screen.Lines.Count);
        var focusedLink = _links.Focused;
        var (from, to, selFrom, selTo) = BuiltWindow(screen.Lines.Count);
        for (var i = 0; i < screen.Lines.Count; i++)
        {
            var line = screen.Lines[i];
            var selected = i == Selected;
            var key = new RowKey(line, i, selected, shape, palette, theme, _subagentsOpen.Contains(line.Key),
                WatchOnly(line) is not null, OnOpen is not null, OnAction is not null, CopyText is not null,
                selected ? Presses.PendingOf(line.Key) : null,
                selected && Presses.MarkOf(line.Key) is { } mark ? (mark.Hit, mark.Refused) : null,
                AnswerFocused(focusedLink, line.Key), Legs.Find(line));
            // A row outside the window is a blank of the row's height: its cells are not built, so a first frame fits the text of the rows in or near view
            // only (PIL1443). The window moves with the scroll, and a row entering it is built that frame and kept.
            if ((i < from || i > to) && (i < selFrom || i > selTo))
            {
                key = key with { Built = false, Line = line };
                rows.Add(_kept.Row(line.Key, key, _ => Layout.Builder.Spacer().RowH(RowHeight)));
            }
            else
            {
                rows.Add(_kept.Row(line.Key, key, _ => Row(line, i, columns, key.Leg)));
            }
            // An opened session's subagents under it, one row each: not rows of the list the arrows step through, but
            // each a click from its transcript.
            if (line.Row.Subagents is { Length: > 0 } subagents && _subagentsOpen.Contains(line.Key))
            {
                rows.AddRange(subagents.Select(s => SubagentRow(line, s)));
            }
        }

        _kept.EndFrame();
        return Layout.Builder.VStack(
                Table.Header(columns, Scale),
                Layout.Builder.VStack([.. rows]).WithScroll(_scroll).Stretch().ListOf(ListCursor, ListId))
            .Pad(Gutter, 8f)
            .Stretch();
    }

    /// <summary>
    /// The rows whose cells are built: the ones in view, as many again each side, and the selected row with the same margin. A list
    /// not laid out yet (no viewport) takes a screenful of 24 rows; the scroll offset is in rows, the subagent rows under an opened session being
    /// what the margin absorbs.
    /// </summary>
    private const int UnknownScreenful = 24;

    private (int From, int To, int SelFrom, int SelTo) BuiltWindow(int count)
    {
        // Never fewer than the unknown-viewport screenful: the second frame knows the real viewport, and a window that shrank then would turn
        // built rows back into blanks and build them again (a repeat frame of an unchanged screen builds no row).
        var screenful = _scroll.Viewport.Height > 0f ? Math.Max(UnknownScreenful, (int)MathF.Ceiling(Scale.ToDesignY(_scroll.Viewport.Height) / RowHeight) + 1) : UnknownScreenful;
        var first = Math.Max(0, _scroll.AtomOffset);
        return Selected >= 0 && Selected < count
            ? (first - screenful, first + (2 * screenful), Selected - screenful, Selected + screenful)
            : (first - screenful, first + (2 * screenful), 0, -1);
    }

    /// <summary>The page's columns, header and rows both over them: Node only while the page merges several nodes.</summary>
    private IReadOnlyList<ListColumn> Columns()
    {
        var columns = new List<ListColumn>
        {
            Sorted(ListColumn.Star("Session", SessionMin, SessionSqueezedMin, SessionSqueezedWeight)),
            Sorted(ListColumn.Optional("Model", ModelWidth)),
            Sorted(ListColumn.Fixed("Context", ContextWidth), descendingFirst: true),
            Sorted(ListColumn.Optional("Last response", LastWidth), descendingFirst: true),
            Sorted(ListColumn.Fixed(StateTitle, StateWidth, StateMin)),
            Sorted(ListColumn.Optional("Spend", SpendWidth), descendingFirst: true),
            Sorted(ListColumn.Optional("Age", AgeWidth)),
            Sorted(ListColumn.Optional("Spend/min", RateWidth), descendingFirst: true),
            ListColumn.Optional("", ActWidth),
        };
        if (_marked)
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

    // What each column sorts by, under its title: the figures as numbers, not as the words they are drawn in.
    private static readonly IReadOnlyDictionary<string, Func<SessionLine, object?>> SortKeys = new Dictionary<string, Func<SessionLine, object?>>(StringComparer.Ordinal)
    {
        ["Node"] = l => l.Node?.Name ?? "",
        ["Session"] = l => l.Name,
        ["Model"] = l => (l.Row.Model ?? "", l.Row.Effort ?? ""),
        ["Context"] = l => l.Row.ContextTokens,
        ["Last response"] = l => l.Row.LastResponseAt ?? DateTimeOffset.MinValue,
        [StateTitle] = l => SessionLine.StateOrder(l.Row.State),
        ["Spend"] = l => l.Row.SpendWeighted,
        ["Age"] = l => l.Row.StartedAt,
        // An unknown rate (no known start) sorts below every known one, so it is last in the default, highest-first order.
        ["Spend/min"] = l => l.SpendRate ?? -1d,
    };

    private const string StateTitle = "State";

    private Layout.Node Row(SessionLine line, int index, IReadOnlyList<ListColumn> columns, LegTip? leg)
    {
        RowsWithCells++;
        var live = line.IsLive;
        var text = live ? Bright : Dim;
        var body = live ? Body : Dim;
        var stateColor = StateColor(line);

        var cells = new List<Layout.Node>
        {
            Cell(Layout.Builder.Text(line.Role, 15f, text).WithLegTip(line.ShownName, leg), NameLine(line, leg)),
            Cell(Layout.Builder.Text(line.Model, 14f, body)),
            Metered(line.Context, line.ContextFraction, body),
            Cell(Layout.Builder.Text(line.LastResponse, 14f, body), line.Compacted is { } compacted ? Layout.Builder.Text(compacted, 11f, Dim) : null),
            Cell(Layout.Builder.Text(line.State, 14f, stateColor),
                (line.WaitingFor ?? line.EndedBecause) is { } detail ? Layout.Builder.Text(detail, 11f, Dim) : null),
            Metered(line.Spend, line.SpendFraction, body),
            Cell(Layout.Builder.Text(line.Age, 14f, body)),
            Cell(Layout.Builder.Text(line.SpendPerMinute, 14f, body)),
            Act(line, index),
        };
        if (_marked)
        {
            cells.Insert(0, Cell(Layout.Builder.Text(line.Node?.Name ?? "", 13f, body).Whole(line.Node?.Name)));
        }
        var row = Table.Row(columns, Layout.Builder.Spacer().Bg(stateColor), cells)
            .RowH(RowHeight)
            .BgHover(RowHoverBg)
            .BgFocus(RowFocusBg)
            .BgFocusHover(RowFocusHoverBg)
            .Clickable(new HitResult.ListItemHit(ListId, index), _ => Select(index))
            // Enter, from the list cursor of either surface, opens the transcript as a double-click does.
            .Activatable(_ =>
            {
                Select(index);
                if (Transcript.Load is not null)
                {
                    Transcript.Open(line);
                }
            })
            .WithContextMenu(at => OpenMenu(line, index, at))
            // The same brief as the Home chip (#258), under the session's whole name: the Session column may cut it with an ellipsis.
            .WithTooltip(ChipBrief.SessionRow(line))
            .DoubleClickable(_ =>
            {
                Select(index);
                if (Transcript.Load is not null)
                {
                    Transcript.Open(line);
                }
            });

        // The selection stated as a background too: a terminal paints no focus of its own, and on pixels it is the focus colour.
        return index == Selected ? row.Bg(RowFocusBg) : (index & 1) == 1 ? row.Bg(RowAltBg) : row;
    }

    // A session's name; for one that started subagents how many, as the toggle that lists them under it; and for one
    // waiting on you that can be answered in the browser, the link that opens it there.
    private Layout.Node NameLine(SessionLine line, LegTip? leg)
    {
        var name = Layout.Builder.Text(line.ShownName, 12f, Dim).WithLegTip(line.ShownName, leg);
        var answer = line.AnswerUrl is { } url && OnOpen is { } open
            ? _links.OnLink(Layout.Builder.Button("Answer in the browser" + Followable.Away, Layout.ButtonKind.Standard, () => open(url), UiThemes.Current, hit: new HitResult.ButtonHit($"session:{line.Key}:answer")).WAuto(), url)
            : null;
        if (line.Row.Subagents is not { Length: > 0 } subagents)
        {
            return answer is null ? name : Layout.Builder.HStack(name.WAuto(), answer, Layout.Builder.Spacer().WStar()).WithGap(8f);
        }
        var toggled = _subagentsOpen.Contains(line.Key);
        var working = subagents.Count(s => s.Working);
        var label = $"{subagents.Length} {(subagents.Length == 1 ? "subagent" : "subagents")}{(working > 0 ? $", {working} working" : "")}";
        var colour = working > 0 ? Working : Dim;
        var toggle = Layout.Builder.HStack(
                Layout.Builder.Icon(toggled ? Layout.IconKind.CaretDown : Layout.IconKind.CaretRight, color: colour),
                Layout.Builder.Text(label, 12f, colour).WAuto())
            .WithGap(4f).WAuto().BgHover(RowHoverBg)
            .Follows(new HitResult.ButtonHit($"session:{line.Key}:subagents"), _ => ToggleSubagents(line.Key));
        return Layout.Builder.HStack([name.WAuto(), toggle, .. (answer is null ? [] : new[] { answer }), Layout.Builder.Spacer().WStar()]).WithGap(8f);
    }

    // One of a session's subagents, under its row: what it is, what it was asked, and whether it is at it; a click opens
    // its transcript.
    private Layout.Node SubagentRow(SessionLine line, Pilot.Contracts.SubagentRow subagent) =>
        Layout.Builder.HStack(
                Layout.Builder.Spacer().WFixed(ListTable.StripeWidth),
                Layout.Builder.Spacer().WFixed(SubagentIndent),
                Layout.Builder.Text($"↳ {subagent.Type ?? "subagent"}", 13f, Body).WAuto(),
                Layout.Builder.Text(subagent.Description ?? "", 12f, Dim).WStar(),
                Layout.Builder.Text(subagent.Working ? "working" : "done", 12f, subagent.Working ? Working : Ended).WFixed(Table.WidthOf(StateTitle, StateWidth)))
            .WithGap(ListTable.ColumnGap)
            .Pad(8f, 2f)
            .RowH(SubagentRowHeight)
            .BgHover(RowHoverBg)
            .Follows(new HitResult.ButtonHit($"session:{line.Row.Id}:agent:{subagent.Id}"), _ =>
            {
                if (Transcript.Load is not null)
                {
                    Transcript.Open(line, agent: subagent.Id);
                }
            });

    internal void ToggleSubagents(string rowId)
    {
        if (!_subagentsOpen.Remove(rowId))
        {
            _subagentsOpen.Add(rowId);
        }
    }

    /// <summary>The selected ended session's button: Archive it, or Restore one archived; nothing on any other row.</summary>
    private Layout.Node Act(SessionLine line, int index)
    {
        if (index != Selected || OnAction is null || WatchOnly(line) is not null
            || line.Row.State is not (Pilot.Contracts.SessionState.Ended or Pilot.Contracts.SessionState.Failed))
        {
            return Layout.Builder.Spacer();
        }
        var target = Pilot.Contracts.Verbs.SessionTarget(line.Row.Id);
        return Cell(line.Row.Archived
            ? NodeButton(line.Key, $"session:{line.Key}:restore", "Restore", () => _ = Run(line.Key, $"session:{line.Key}:restore", $"restore {line.Name}", new FlightAction($"restore {line.Name}", Pilot.Contracts.Verbs.Archive, target, ["undo"]) { Node = line.Node }))
            : NodeButton(line.Key, $"session:{line.Key}:archive", "Archive", () => _ = Run(line.Key, $"session:{line.Key}:archive", $"archive {line.Name}", new FlightAction($"archive {line.Name}", Pilot.Contracts.Verbs.Archive, target, []) { Node = line.Node })));
    }

    /// <summary>
    /// A column's cell: a first line and an optional second, each on a line of its own height, so every column's
    /// first line sits on the same line however many lines the cell has.
    /// </summary>
    private static Layout.Node Cell(Layout.Node first, Layout.Node? second = null) =>
        second is null
            ? Layout.Builder.VStack(first.RowH(FirstLine), Layout.Builder.Spacer().HStar()).HStar()
            : Layout.Builder.VStack(first.RowH(FirstLine), second.RowH(SecondLine), Layout.Builder.Spacer().HStar()).HStar();

    /// <summary>A figure with a bar under it for the share it states; no bar when there is no share (spend without a budget).</summary>
    private static Layout.Node Metered(string figure, float? fraction, RGBAColor32 color)
    {
        var label = Layout.Builder.Text(figure, 13f, color);
        if (fraction is not { } f)
        {
            return Cell(label);
        }

        return Cell(label, Layout.Builder.VStack(Layout.Builder.Spacer().RowH(7f), Bar(f).RowH(4f)));
    }

    /// <summary>
    /// A bar filled to <paramref name="fraction"/> (0 to 1) over its track, in the meter colour for how full it is. Its height is the
    /// caller's: the session rows' share, and Home's machine gauges, draw the same bar.
    /// </summary>
    internal static Layout.Node Bar(float fraction)
    {
        var filled = Math.Clamp(fraction, 0f, 1f);
        return filled switch
        {
            <= 0f => Layout.Builder.Spacer().Bg(Track),
            >= 1f => Layout.Builder.Spacer().Bg(MeterColor(filled)),
            _ => Layout.Builder.HStack(
                    Layout.Builder.Spacer().Bg(MeterColor(filled)).WStar(filled).HStar(),
                    Layout.Builder.Spacer().WStar(1f - filled).HStar())
                .Bg(Track),
        };
    }

    internal static RGBAColor32 MeterColor(float fraction) => fraction switch
    {
        >= 0.9f => Failed,
        >= 0.7f => Waiting,
        _ => Low,
    };

    private static RGBAColor32 StateColor(SessionLine line) => SessionLine.IsStopped(line.Row) ? Failed : line.Row.State switch
    {
        Pilot.Contracts.SessionState.Working => Working,
        Pilot.Contracts.SessionState.Waiting => Waiting,
        Pilot.Contracts.SessionState.Idle => Idle,
        Pilot.Contracts.SessionState.Failed => Failed,
        _ => Ended,
    };
}
