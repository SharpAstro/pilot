using System.Numerics;
using DIR.Lib;
using DIR.Lib.Notifications;
using Pilot.Contracts;

namespace Pilot.Ui;

/// <summary>
/// The For you side bar, one per window (PIL1184), on DIR.Lib's notifications component: the toasts are the library's
/// (<see cref="NotificationsLayout"/>); the bell is the rail's Notifications entry (PIL1205) and the bar opens and collapses from an edge strip. What pilot
/// adds is the model (every open card is one staying notification in the <see cref="Feed"/>), the three states (collapsed, over the page, docked beside it,
/// switched by the pin in the header) and what the open bar holds: the cards panel. One declaration for the GUI and for the terminal: no branch on which.
/// </summary>
internal sealed class NotificationsHost
{
    // The library's own state is kept shut: its list is not what pilot's open bar shows, so the bell and the shortcut toggle this
    // one and the host folds the toggle into Open on the next frame (Fold).
    private readonly NotificationsState _lib = new();
    private readonly Dictionary<(string? Node, string Id), long> _ids = [];
    private BarStates _state = BarStates.Over, _lastOpen = BarStates.Over;

    /// <summary>The ids' notifications, one per open card.</summary>
    public NotificationFeed Feed { get; } = new() { KeepFor = DefaultKeepFor };

    /// <summary>How many notifications the page row being built stands for (the N of a fold marked ×N); the page sets it round each row it builds.</summary>
    internal int PageRepeats { get; set; } = 1;

    /// <summary>Whether the page being built draws its notifications as cards in columns (the Grid view); the page sets it while it builds.</summary>
    internal bool PageGrid { get; set; }

    /// <summary>The width, in design units, of the page being built; a row stacks its right-hand cluster under its body below <see cref="NotificationToast.NarrowPage"/>.</summary>
    internal float PageWidth { get; set; } = float.MaxValue;

    // What stands over the page as a toast, apart from the list (Feed): a card toasts only when it rings and opened after this window's first
    // look, and every event toasts. A window that started with 37 open cards toasted every one of them, a For you card (a follow-up with no
    // flight, a digest) as loudly as a ring, three at a time, the next popping up as each was dismissed (the owner, 2026-11-21: "bombarded
    // with messages even though there's just one flight on"). Dismissing a toast closes it here only: the card stays on the bar and the list.
    private readonly NotificationFeed _toasts = new();
    private readonly Dictionary<(string? Node, string Id), long> _toastIds = [];

    // The window's first look (the first Sync's time), and every card that has toasted. A ring toasts when it was raised after the first look, so a node
    // whose cards arrive after an empty first frame (a remote node, a slow start) toasts none of the rings it already had; and once, so a node that drops
    // out and comes back toasts none again (#1254 N1.1: the first look was the window's first frame, and a reconnect made every card new).
    private DateTimeOffset? _firstLook;
    private readonly HashSet<(string? Node, string Id)> _toasted = [];

    /// <summary>The toasts over the page: the ringing cards opened since the window's first look, and the events.</summary>
    internal NotificationFeed Toasts => _toasts;

    /// <summary>How long a toast that left and a card that was handled are kept in the history, until the setting for it is passed in.</summary>
    public static readonly TimeSpan DefaultKeepFor = TimeSpan.FromHours(24);

    /// <summary>The history, newest first: every toast that left and every card handled or gone, with severity, time and node (<see cref="Notification.Source"/>).</summary>
    public IReadOnlyList<Notification> History => Feed.History;

    /// <summary>How long the history keeps a line: the setting on the Settings page (24 h until one is chosen).</summary>
    public TimeSpan KeepFor
    {
        get => Feed.KeepFor;
        set
        {
            if (Feed.KeepFor != value)
            {
                Feed.KeepFor = value;
                KeepChanged?.Invoke(value);
            }
        }
    }

    /// <summary>Raised when the keep time is changed, so the window can keep the choice.</summary>
    public event Action<TimeSpan>? KeepChanged;

    /// <summary>The keep times the Settings page offers, shortest first.</summary>
    public static readonly (string Label, TimeSpan Keep)[] KeepChoices =
    [
        ("1 hour", TimeSpan.FromHours(1)),
        ("6 hours", TimeSpan.FromHours(6)),
        ("24 hours", DefaultKeepFor),
        ("3 days", TimeSpan.FromDays(3)),
        ("7 days", TimeSpan.FromDays(7)),
    ];

    /// <summary>Empties the history (Clear on the page); the cards that need you stay.</summary>
    public void Clear() => Feed.Clear();

    /// <summary>Opens the Notifications page; set by the chrome. What the open bar's "All" button does.</summary>
    public Action? OpenPage { get; set; }

    // The page's own library state, always open, so its list scrolls on its own and the bar's is untouched.
    private readonly NotificationsState _page = new() { Open = true };

    /// <summary>The page's list scroll, which a terminal takes the scroll bar away from.</summary>
    internal ListScrollController PageScroll => _page.ListScroll;

    /// <summary>Whether the card is one of the feed's open ones (it needs the person), as of the last <see cref="Sync"/>.</summary>
    internal bool IsOpen(CardRow card, string? node) => _ids.ContainsKey((node, card.Id));

    /// <summary>
    /// A feed notification with no card (a pilot event) drawn by the one card component from its title, text, node and time; set by the chrome.
    /// </summary>
    public Func<string, string, string?, DateTimeOffset, string, string, NotificationSeverity, Layout.Node>? EventCard { get; set; }

    /// <summary>Called once a page frame after its rows were asked for, so the rows the card component kept and the frame did not ask for are let go (PIL1443); set by the chrome.</summary>
    public Action? EndRows { get; set; }

    /// <summary>
    /// Whether toasts stand over the page: false while the Notifications page is shown, which lists everything itself (a toast there would cover
    /// its header and repeat a row). <see cref="Frame"/> sets it from the page it is given, so the window, the terminal and a test that builds
    /// the frame all get the same rule.
    /// </summary>
    public bool ToastsOnPage { get; private set; } = true;

    /// <summary>Whether a fading toast is on screen, so the window draws a frame each tick for its countdown.</summary>
    public bool Animating => HoverPending || ToastFading;

    /// <summary>Whether a fading toast stands over the page: its countdown draws a frame each tick, narrowed to the toasts' own box (<see cref="PaintedBoxes.Toasts"/>).</summary>
    public bool ToastFading => !Open && ToastsOnPage && _toasts.Toasts.Any(t => t.Notification.Kind == NotificationKind.Fading);

    /// <summary>
    /// The buttons a staying card's toast carries, as the card's own panel answers them (null for a card with none); set by the chrome,
    /// which owns the answer path. The row replaces the toast's body, so the card keeps its look.
    /// </summary>
    public Func<CardRow, string?, Func<Layout.Node>?>? CardBody { get; set; }

    /// <summary>The choices a staying card's toast carries in Dismiss's row (library buttons, DIR.Lib 11.91); null for a card with none. Set by the chrome with <see cref="CardBody"/>.</summary>
    public Func<CardRow, string?, Func<IReadOnlyList<Layout.Node>>?>? CardButtons { get; set; }

    /// <summary>
    /// Whether what a card is about is open on the page that is shown (a pairing, in its own view): no toast then says it over that page. The card's row on the bar and on the Notifications page stays. Set by the chrome.
    /// </summary>
    public Func<CardRow, bool>? OnScreen { get; set; }

    /// <summary>
    /// The whole card as the Notifications page lists it (the card, then the node's name), every choice and its whole detail; set by the chrome.
    /// The page is where a card a toast cut short is read in full, so its row is never the toast's short body (the owner, 2026-11-22).
    /// </summary>
    public Func<CardRow, string?, Func<Layout.Node>>? CardPage { get; set; }

    /// <summary>What the rail's Notifications entry shows: the count of what needs the person and whether a card rings.</summary>
    public BellState Bell => new(Feed.BellCount, Ringing);

    /// <summary>Whether a card in the Ring bin is open, as of the last <see cref="Sync"/>.</summary>
    public bool Ringing { get; private set; }

    /// <summary>The key that toggles the bar: the library's.</summary>
    public static KeyChord ToggleKey => Style.ToggleKey;

    /// <summary>The library's sizes; the open bar is as wide as the cards panel.</summary>
    public static NotificationsStyle Style { get; } = new() { BarWidth = CardsView<RgbaImage>.Width };

    /// <summary>
    /// The bar's state (PIL1205): collapsed (the strip only, toasts arrive), open over the page, or docked beside it so the page is laid out in
    /// the width that is left. Setting an open state also makes it the one the strip and the key return to.
    /// </summary>
    public BarStates State
    {
        get => _state;
        set => SetState(value, hovered: false, keepLast: false);
    }

    private void SetState(BarStates value, bool hovered, bool keepLast)
    {
        if (value != BarStates.Collapsed && !keepLast)
        {
            _lastOpen = value;
        }
        // Any change of state clears what hover had pending; the next Advance or PointerOver plans again from the new state.
        _openAt = _closeAt = null;
        _awaitEntry = false;
        _hovered = hovered && value == BarStates.Over;
        if (value == BarStates.Collapsed && _state != BarStates.Collapsed && !hovered)
        {
            // A close that is not the pointer leaving (Esc, the chord, a press outside) must not reopen the bar under a pointer that has not
            // moved: hover opens again only on a fresh PointerOver(true).
            _pointerOver = false;
        }
        if (_state == value)
        {
            return;
        }
        var wasOpen = Open;
        _state = value;
        _seenPosted = _posted;
        StateChanged?.Invoke(value);
        if (wasOpen != Open)
        {
            OpenChanged?.Invoke(Open);
        }
    }

    /// <summary>How long the pointer rests on the collapsed strip before the bar opens over the page.</summary>
    public static readonly TimeSpan HoverOpenDelay = TimeSpan.FromMilliseconds(150);

    /// <summary>How long a hover-opened bar waits, with the pointer away and nothing holding it, before it collapses.</summary>
    public static readonly TimeSpan LeaveCloseDelay = TimeSpan.FromMilliseconds(400);

    // Edge's unpinned behaviour (#1421): a pointer resting on the strip opens the bar over the page (a hover open), and once it leaves, the bar
    // collapses after a delay unless it comes back or a hold applies. An Over bar opened any other way (the chord, a press on the strip) is held.
    private bool _hovered, _pointerOver, _awaitEntry;

    /// <summary>
    /// Opens the bar for a card link (#1484): a docked or already open bar stays as it is; a collapsed one opens as the overlay and stays open until
    /// the pointer has been in it and has left (the leave delay applies only then), so a link opened from a terminal does not vanish before the
    /// person has looked. Esc and a press outside still close it. A bar the person pinned and then closed (its last open state Docked) opens docked
    /// again, as the strip and the key open it: the link does not unpin it.
    /// </summary>
    public void OpenForLink()
    {
        if (_state != BarStates.Collapsed)
        {
            return;
        }
        if (_lastOpen == BarStates.Docked)
        {
            State = BarStates.Docked;
            return;
        }
        SetState(BarStates.Over, hovered: true, keepLast: true);
        _pointerOver = false;
        _awaitEntry = true;
    }
    private DateTimeOffset? _openAt, _closeAt;

    /// <summary>Whether the open Over bar was opened by hover (it closes when the pointer leaves) and not held (chord, press on the strip).</summary>
    public bool HoverOpened => _hovered && _state == BarStates.Over;

    /// <summary>Whether something holds a hover-opened bar open: a field of the bar has the keyboard, a menu the bar opened is up. Set by the chrome.</summary>
    public Func<bool>? HeldOpen { get; set; }

    /// <summary>Whether a hover deadline (an open or a close) is pending, so the window owes a frame to apply it.</summary>
    public bool HoverPending => _openAt is not null || _closeAt is not null;

    /// <summary>
    /// What the state is as the file keeps it across a restart: docked, or collapsed with the state the key returns to. An Over bar is the strip
    /// at the next start, so hovering never changes what is written.
    /// </summary>
    internal (BarStates State, BarStates LastOpen) Persisted => _state == BarStates.Docked ? (BarStates.Docked, BarStates.Docked) : (BarStates.Collapsed, _lastOpen);

    /// <summary>
    /// The pointer is over the strip or the open bar (<paramref name="over"/>), or not (false also once it left the window). It starts or cancels the
    /// hover deadlines; a docked bar ignores it.
    /// </summary>
    public void PointerOver(bool over, DateTimeOffset now)
    {
        Advance(now);
        _pointerOver = over;
        if (over)
        {
            _awaitEntry = false;
        }
        Plan(now);
    }

    /// <summary>Applies a hover open or close that is due at <paramref name="now"/>; <see cref="Sync"/> calls it each frame.</summary>
    public void Advance(DateTimeOffset now)
    {
        Plan(now);
        if (_state == BarStates.Collapsed && _openAt is { } open && now >= open)
        {
            SetState(BarStates.Over, hovered: true, keepLast: true);
            Plan(now);
        }
        if (HoverOpened && _closeAt is { } close && now >= close)
        {
            SetState(BarStates.Collapsed, hovered: false, keepLast: false);
        }
    }

    private void Plan(DateTimeOffset now)
    {
        if (_state == BarStates.Collapsed && ToastsOnPage && _pointerOver)
        {
            _openAt ??= now + HoverOpenDelay;
        }
        else
        {
            _openAt = null;
        }
        if (HoverOpened && !_pointerOver && !_awaitEntry && HeldOpen?.Invoke() != true)
        {
            _closeAt ??= now + LeaveCloseDelay;
        }
        else
        {
            _closeAt = null;
        }
    }

    /// <summary>Esc: collapses an Over bar and returns true; a docked or collapsed bar is left and it returns false.</summary>
    public bool Escape()
    {
        if (_state != BarStates.Over)
        {
            return false;
        }
        State = BarStates.Collapsed;
        return true;
    }

    /// <summary>The open state the bar was last in, which the strip and the key open it in again (over until one is chosen).</summary>
    public BarStates LastOpen => _lastOpen;

    /// <summary>Whether the bar is open, over the page or docked; true opens it in <see cref="LastOpen"/>.</summary>
    public bool Open
    {
        get => _state != BarStates.Collapsed;
        set => State = value ? _lastOpen : BarStates.Collapsed;
    }

    /// <summary>Whether the bar is set to dock beside the page (its state; <see cref="DockedNow"/> is whether the window has room for it).</summary>
    public bool Docked => _state == BarStates.Docked;

    /// <summary>The least width, in design units, a docked bar leaves the page: the pages stand (the page-wide sweeps pass) from about 480, so a narrower window opens the bar over the page instead.</summary>
    public const float MinPageUnits = 500f;

    /// <summary>The design-unit width of the area beside the rail, which the page and a docked bar share; null (unknown) lets a docked bar dock.</summary>
    public float? RoomUnits { get; set; }

    /// <summary>Whether the bar is docked in the window as drawn: set to dock and leaving the page <see cref="MinPageUnits"/>; a narrower window draws it over the page.</summary>
    public bool DockedNow => Docked && (RoomUnits is not { } room || room >= NeededRoom);

    /// <summary>The room in design units a terminal of <paramref name="columns"/> gives the bar and the page: the bar takes whole columns, so the part of a column it does not use is not room.</summary>
    public static float TerminalRoom(int columns) => columns * 8f - (MathF.Ceiling(Style.BarWidth / 8f) * 8f - Style.BarWidth);

    private float NeededRoom => Style.BarWidth + MinPageUnits;

    /// <summary>Sets <see cref="RoomUnits"/> from the window's size in pixels, the window's scale and the rail's width in design units.</summary>
    public void SetRoom(float widthPixels, float scale, float railUnits) => RoomUnits = widthPixels / scale - railUnits;

    /// <summary>Raised when the bar is opened or collapsed, so the window can redraw.</summary>
    public event Action<bool>? OpenChanged;

    /// <summary>Raised when the state changes, so the window can keep the choice.</summary>
    public event Action<BarStates>? StateChanged;

    /// <summary>Switches an open bar between over the page and docked; what the header's pin does.</summary>
    public void TogglePin()
    {
        if (_state == BarStates.Docked)
        {
            // Unpinned, it stays open as if hovered (the pointer is on the pin), so it closes once the pointer leaves.
            _pointerOver = true;
            SetState(BarStates.Over, hovered: true, keepLast: false);
        }
        else
        {
            State = BarStates.Docked;
        }
    }

    /// <summary>Where the pointer is, in the space the tree is arranged in (it moves the toasts out from under it); null when unknown.</summary>
    public Vector2? Pointer { get; set; }

    /// <summary>The page's rect as last arranged, for the toasts' placement rule.</summary>
    public RectF32 PageRect { get; set; }

    /// <summary>The colours, from the palette in use.</summary>
    public static NotificationsColors Colors()
    {
        var p = Palette.Current;
        return new NotificationsColors
        {
            // An information card is tinted from this colour: Bright on the dark palette (a pale grey tint), the accent link on the light one (a pale blue tint, not a grey).
            Info = p.IsDark ? p.Bright : p.Link,
            Warn = p.Held,
            Error = p.Failed,
            Success = p.Ok,
            // The night palette's only ink that reads at AA (Failed's red, 4.7:1) does so on its black ground and on nothing lighter.
            Surface = ReferenceEquals(p, Palette.Night) ? p.Ground : p.HeaderBg,
            Card = ReferenceEquals(p, Palette.Night) ? p.Ground : p.PanelBg,
            Text = p.Bright,
            Dim = p.Dim,
            Separator = p.RailSeparator,
            Track = p.RailSeparator,
        };
    }

    /// <summary>Toggles the bar; what the bell, the collapse button and the key all do.</summary>
    public void Toggle() => State = Open ? BarStates.Collapsed : _lastOpen;

    private readonly HashSet<(string?, string)> _seen = [];

    /// <summary>
    /// Keeps the feed to the open cards: a card new to the panel is posted (a ringing one as a warning, any other as information),
    /// a card gone from it is closed into the history. The feed's clock moves to <paramref name="now"/>.
    /// </summary>
    public void Sync(IReadOnlyList<CardRow> open, Func<CardRow, string?> nodeOf, DateTimeOffset now)
    {
        Fold();
        Advance(now);
        var firstLook = _firstLook ??= now;
        // Runs every frame on the UI thread: the set is kept and cleared, not made anew (the review of #1194).
        var seen = _seen;
        seen.Clear();
        Ringing = open.Any(c => c.Bin == CardBin.Ring);
        foreach (var card in open)
        {
            var key = (nodeOf(card), card.Id);
            seen.Add(key);
            if (!_ids.ContainsKey(key))
            {
                Posted();
                var toast = new Notification
                {
                    Title = card.Title,
                    Text = card.Summary ?? "",
                    Severity = card.Bin == CardBin.Ring ? NotificationSeverity.Warn : NotificationSeverity.Info,
                    // A staying toast stays until pressed or dismissed, by #1184's design: dismissing the toast closes the notification
                    // only, and the card stays open on the bar until it is answered (the review of #1194).
                    Kind = NotificationKind.Staying,
                    Source = key.Item1,
                    Row = CardBody?.Invoke(card, key.Item1),
                    Buttons = CardButtons?.Invoke(card, key.Item1),
                };
                // The page's row is the whole card; the toast over the page keeps its short body, which says when it is cut and links here.
                // It carries none of the toast's choice Buttons: the whole card lists every choice itself, and a buttons row there does not wrap
                // and ran Dismiss past the scroll at 500 wide and DPI 1.5 (#1259). Only the toast keeps them.
                var notification = CardPage is { } page ? toast with { Row = page(card, key.Item1), Buttons = null } : toast with { Buttons = null };
                _ids[key] = Feed.Post(notification, now).Id;
                // Only a ring raised while the window looks stands over the page: what was open at the first look is not news, and a For you
                // card waits on the bar (the strip tints, the bell counts it) without a toast. A ring raised while the bar is open is shown by the
                // bar, and does not toast when it is collapsed later (#1254 N1.2).
                if (card.Bin == CardBin.Ring && !Open && card.At > firstLook && _toasted.Add(key) && OnScreen?.Invoke(card) != true)
                {
                    _toastIds[key] = _toasts.Post(toast, now).Id;
                }
            }
            else if (_toastIds.TryGetValue(key, out var standing) && OnScreen?.Invoke(card) == true)
            {
                _toastIds.Remove(key);
                _toasts.Dismiss(standing);
            }
        }

        // Every key seen is in _ids by now, so a card has gone only when _ids holds more: most frames allocate nothing here.
        foreach (var gone in _ids.Count > seen.Count ? _ids.Keys.Where(k => !seen.Contains(k)).ToArray() : [])
        {
            // A card gone from the panel (answered, or handled elsewhere) is closed into the history, and its toast with it.
            Feed.Dismiss(_ids[gone]);
            _ids.Remove(gone);
            if (_toastIds.Remove(gone, out var toast))
            {
                _toasts.Dismiss(toast);
            }
        }
        Feed.Advance(now);
        _toasts.Advance(now);
    }

    /// <summary>
    /// Posts a pilot event as a fading toast whose click runs <paramref name="open"/>. While the bar is open nothing toasts: the event goes
    /// straight into the history, so the list still has it.
    /// </summary>
    public void PostEvent(PilotEvent e, Action? open, DateTimeOffset now)
    {
        Posted();
        var notification = new Notification
        {
            Title = e.Title,
            Text = e.Text,
            Severity = e.Severity,
            Kind = NotificationKind.Fading,
            Source = e.Node,
            Action = open,
        };
        // The history has the line at once (#1254 N1.3): the feed's own countdown ran only while the event was among its three newest, so open cards that
        // came after it kept it out of the history until they were answered. The toast stack alone carries the toast.
        Feed.Dismiss(Feed.Post(notification, now).Id);
        if (!Open)
        {
            _toasts.Post(notification, now);
        }
    }

    /// <summary>The toast under the pointer, from the layer's hit test: its countdown stops while the pointer rests on it.</summary>
    public void Hover(HitResult? hit) => _toasts.PointerOver(NotificationsLayout.ToastIdOf(hit));

    /// <summary>A press on a fading toast opens what it is about and closes it as handled; false when the hit is not one.</summary>
    public bool Press(HitResult? hit)
    {
        if (NotificationsLayout.ToastIdOf(hit) is not { } id)
        {
            return false;
        }
        _toasts.Handle(id);
        return true;
    }

    /// <summary>
    /// The window's frame: <paramref name="page"/> and the toasts beside the edge strip, and, while the bar is open, <paramref name="panel"/> under a
    /// header row. Unpinned (collapsed, or open over the page) the strip's column is reserved, so the page is the window's width less
    /// <see cref="StripWidth"/> whether the bar is collapsed or open, and a hover-opened bar reflows nothing: it is laid over the page's right side and
    /// the strip. Docked, the bar stands beside the page (the page is what is left) and there is no strip. A null <paramref name="panel"/> (nothing to
    /// show) leaves the page and the strip. <paramref name="shown"/> is the page on screen: the Notifications page is the whole
    /// list, so it gets neither the open bar (it would repeat the list and cover its header) nor toasts.
    /// </summary>
    public Layout.Node Frame(Layout.Node page, Layout.Node? panel, PilotPage shown)
    {
        Fold();
        var onList = shown == PilotPage.Notifications;
        ToastsOnPage = !onList;
        var openPanel = Open && !onList ? panel : null;
        var barOpen = openPanel is not null;
        var colors = Colors();
        // The page's side carries no strip of its own (a strip of no width) and the toasts, none while the open bar holds every card (the stack
        // is wider than the bar and would peek out past its edge) or on the list itself.
        var pageStyle = Style with { StripWidth = 0f, MaxToasts = barOpen || onList ? 0 : Style.MaxToasts };
        var body = NotificationsLayout.Build(page, _toasts, _lib, colors, pageStyle, Pointer, PageRect);
        // The library docks a strip of no width beside what it builds and lays its bell and count past the edge; the rail's entry is the one
        // bell, so only the fill (the page and its toasts) is kept.
        body = body is Layout.Node.Dock { Fill: var fill } ? fill : body;
        if (openPanel is not null && DockedNow)
        {
            // Docked: the page and the bar side by side, the page a star and the bar its fixed width, so the page is arranged in what is left.
            // The toggle key is declared on the bar, as the strip declares it where there is one.
            return Layout.Builder.HStack(body.WStar().HStar(), OpenBar(openPanel, colors).WithShortcut(Style.ToggleKey)).Stretch();
        }
        if (DockedNow)
        {
            // Docked with no bar to show (the Notifications page, or nothing to put in it): no strip, the page keeps the whole width.
            return body.WStar().HStar().WithShortcut(Style.ToggleKey);
        }
        // A window too narrow to leave the page its least (the floor that also refuses the dock) keeps the page its whole width and draws the strip over its right edge.
        var beside = StripReserved
            ? Layout.Builder.HStack(body.WStar().HStar(), Strip(barOpen)).Stretch()
            : Layout.Builder.Overlay(body.WStar().HStar(), Layout.Builder.HStack(Layout.Builder.Spacer().WStar().HStar(), Strip(barOpen)).Stretch()).Stretch();
        if (openPanel is null)
        {
            return beside;
        }
        // Over: a press outside the bar collapses it; the layer sits under the bar so a press on the bar is not one.
        var outside = Layout.Builder.Box(0f, 0f)
            .Clickable(new HitResult.ButtonHit(OutsideAction), _ => State = BarStates.Collapsed);
        return Layout.Builder.Overlay(Layout.Builder.Overlay(beside, outside), Layout.Builder.HStack(Layout.Builder.Spacer().WStar().HStar(), OpenBar(openPanel, colors)).Stretch()).Stretch();
    }

    /// <summary>
    /// The edge strip (#1421, Edge's vertical tabs): a thin column the page's full height at the window's right edge whose width is reserved,
    /// whenever the bar is not docked. Its left edge is <see cref="StripEdge"/> units in the tint's colour, and at its top is the count of what needs
    /// the person (9+ past nine), or a bell where nothing does. It is one declaration for the window and the terminal, whose cell host measures its
    /// design units as columns and rows (<see cref="StripWidth"/> is two columns). Scroll bar rule: the strip is beside the page, so the page's scroll
    /// bar is never under it.
    /// </summary>
    private Layout.Node Strip(bool barOpen)
    {
        var p = Palette.Current;
        var (edge, ink) = HandleColors(p, HandleTint);
        var count = Feed.BellCount;
        var mark = count > 0 ? count > 9 ? "9+" : count.ToString() : BellGlyph;
        var top = Layout.Builder.Text(mark, 10f, ink, TextAlign.Center).WStar().HAuto().Pad(0f, 6f);
        var strip = Layout.Builder.HStack(
                Layout.Builder.Box(StripEdge, 0f).Bg(edge).HStar(),
                Layout.Builder.VStack(top, Layout.Builder.Spacer().HStar()).WStar().HStar())
            .Bg(p.HeaderBg)
            .Clickable(new HitResult.ButtonHit(HandleAction), _ => Toggle(), CursorKind.Pointer)
            .WithShortcut(Style.ToggleKey)
            .WithTooltip($"{(barOpen ? "Collapse" : "Open")} the For you bar ({ChordText()})", Layout.DockSide.Left);
        return strip.WFixed(StripWidth).HStar();
    }

    /// <summary>The strip's width in design units (two terminal columns) and the width of its tinted edge.</summary>
    public const float StripWidth = 16f, StripEdge = 3f;

    /// <summary>Whether the strip's column is reserved beside the page: unpinned, in a window that leaves the page at least <see cref="MinPageUnits"/>; a narrower one draws the strip over the page's edge.</summary>
    public bool StripReserved => !DockedNow && (RoomUnits is not { } room || room >= MinPageUnits);

    /// <summary>What the strip shows at its top where nothing needs the person: a bell, a character the terminal shows in one cell.</summary>
    public const string BellGlyph = "\u266a";

    /// <summary>The hit of a press outside the open bar while it is over the page.</summary>
    public const string OutsideAction = "notifications:outside";

    /// <summary>The hit of the header's pin button.</summary>
    public const string PinAction = "notifications:pin";

    /// <summary>The hit of the edge strip, apart from the rail's bell so a press on it toggles the bar and does not open the page.</summary>
    public const string HandleAction = "notifications:handle";

    /// <summary>How the strip is tinted: amber while a card rings or needs the person, the accent when something arrived since the bar was last open, neutral otherwise.</summary>
    public HandleTints HandleTint => Ringing || Feed.BellCount > 0 ? HandleTints.NeedsYou : !Open && _posted != _seenPosted ? HandleTints.New : HandleTints.Neutral;

    /// <summary>
    /// The strip's edge colour for <paramref name="tint"/> and the ink of its count or bell, from the palette: the held amber for needs-you, the rail's
    /// accent for new, the separator for neutral. The three are three different colours in both palettes (the night palette's are three reds, 0x32, 0x6e
    /// and 0xe0), so the edge tells them apart there as well. The ink is whichever of the palette's bright, ground, black and selection bar reads
    /// best on the strip's ground, the header's.
    /// </summary>
    internal static (RGBAColor32 Edge, RGBAColor32 Ink) HandleColors(Palette p, HandleTints tint)
    {
        var black = new RGBAColor32(0, 0, 0, 0xff);
        var ink = new[] { p.Bright, p.Ground, black, p.SelectionBg }.MaxBy(c => Contrast.Ratio(c, p.HeaderBg));
        var edge = tint switch { HandleTints.NeedsYou => p.Held, HandleTints.New => p.RailAccent, _ => p.RailSeparator };
        return (edge, ink);
    }

    private long _posted, _seenPosted;

    private void Posted()
    {
        _posted++;
        if (Open)
        {
            _seenPosted = _posted;
        }
    }

    private Layout.Node OpenBar(Layout.Node panel, NotificationsColors colors)
    {
        // The library's icon controls (PIL1232), drawn from pilot's palette through the one theme: the pin's pressed look and its filled
        // glyph follow Docked (the bar's state), never the click; the hit ids and the words are the buttons' they replace.
        var theme = UiThemes.Current;
        var pinned = Docked;
        var pin = Layout.Builder.IconToggle(Layout.IconKind.Pin, pinned, _ => TogglePin(), theme,
                words: pinned
                    ? DockedNow ? "Pinned beside the page: press to let the bar open over it" : "Pinned, but this window has no room beside the page, so the bar opens over it: press to unpin"
                    : "Open over the page: press to pin the bar beside it",
                hit: new HitResult.ButtonHit(PinAction))
            .WithCursor(CursorKind.Pointer);
        var all = Layout.Builder.IconAction(Layout.IconKind.OpenInPage, () => OpenPage?.Invoke(), theme,
                words: "Open the Notifications page: everything that needs you and everything that happened",
                hit: new HitResult.ButtonHit("notifications:all"))
            .WithCursor(CursorKind.Pointer);
        var collapse = Layout.Builder.HStack(
                Layout.Builder.Text("For you", 12f, colors.Dim).WStar(),
                pin,
                all)
            .WithGap(6f).CrossCenter().Pad(6f, 2f).WStar();
        return Layout.Builder.VStack(collapse, panel.HStar())
            .Bg(colors.Surface).BorderLeft(colors.Separator).WithCursor(CursorKind.Default).WFixed(Style.BarWidth).HStar();
    }

    /// <summary>The toggle key as a person reads it, for a tooltip.</summary>
    public static string ChordText() => "Ctrl+N";

    /// <summary>
    /// What <see cref="Frame"/> reads, as a value (PIL1443): the chrome keeps the arranged frame while it holds. The toasts and the feed by their versions (every
    /// change a view could show, a fade step included), the bar's state and room, the strip's tint and count, and the library's own open flag, which
    /// <see cref="Frame"/> folds into the bar's state (so a toggle by the bell or the key is a different key and builds), and <paramref name="cardState"/>: what the toasts' card bodies read from the cards panel (the refusals, the dismissed cards), which the chrome hands in.
    /// </summary>
    internal NotificationsKey KeyFor(PilotPage page, bool hasPanel, object? cardState)
    {
        // Also set by Frame: a frame that keeps the tree skips Frame, and the frame schedule reads this.
        ToastsOnPage = page != PilotPage.Notifications;
        return new NotificationsKey(page, hasPanel, _state, Open, DockedNow, StripReserved, RoomUnits, _lib.Open, HandleTint, Feed.BellCount, Ringing, Feed.Version, _toasts.Version, cardState);
    }

    // The bell and the key toggled the library's state: that is a toggle of the bar, whichever way the library's state now reads.
    private void Fold()
    {
        if (_lib.Open)
        {
            _lib.Open = false;
            Toggle();
        }
    }
}

/// <summary>The For you bar's three states.</summary>
internal enum BarStates { Collapsed, Over, Docked }

/// <summary>The edge strip's tint.</summary>
internal enum HandleTints { Neutral, New, NeedsYou }

/// <summary>The rail bell's state: <paramref name="Count"/> is what needs the person, <paramref name="Ringing"/> a card in the Ring bin.</summary>
internal readonly record struct BellState(int Count, bool Ringing);

/// <summary>What <see cref="NotificationsHost.Frame"/> reads (see <see cref="NotificationsHost.KeyFor"/>).</summary>
internal readonly record struct NotificationsKey(PilotPage Page, bool HasPanel, BarStates State, bool Open, bool DockedNow, bool StripReserved, float? RoomUnits,
    bool LibOpen, HandleTints Tint, int BellCount, bool Ringing, long FeedVersion, long ToastsVersion, object? CardState);
