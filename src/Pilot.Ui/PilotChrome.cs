using DIR.Lib;
using DIR.Lib.Notifications;
using Pilot.Contracts;

namespace Pilot.Ui;

/// <summary>The pages the rail leads to, top to bottom.</summary>
internal enum PilotPage
{
    Home,
    Sessions,
    Flights,
    Jobs,
    Fleet,
    Settings,

    /// <summary>Last in the enum so every other page keeps its number key; the rail lists it after Flights.</summary>
    Repos,

    /// <summary>The conversation with the node's watchtower; last in the enum for the same reason, the rail lists it after Home.</summary>
    Chat,

    /// <summary>Last in the enum for the same reason; the rail lists it between Repos and Background tasks.</summary>
    PullRequests,

    /// <summary>Last in the enum for the same reason; the rail lists it after Settings.</summary>
    Ideas,

    /// <summary>Last in the enum for the same reason; the rail lists it after Ideas.</summary>
    Spend,

    /// <summary>Last in the enum for the same reason; the rail lists it after Spend.</summary>
    Designs,

    /// <summary>The full list of what happened and what needs you (PIL1184); last in the enum for the same reason, the rail lists it after Designs.</summary>
    Notifications,
}

/// <summary>
/// The window's chrome: the navigation rail down the left, as tianwen's GUI has it (a DIR.Lib <see cref="TabBar{TSurface}"/>
/// set up as a strip of icon cells), and the page beside it. Generic over the surface, so the window and the CPU
/// capture paint the same.
/// </summary>
/// <remarks>
/// Home, Sessions, Flights, Background tasks, Fleet and Settings are pages. A page can still be put on the rail locked, its
/// tooltip saying why, until the leg that brings it.
/// </remarks>
internal sealed class PilotChrome<TSurface>
{
    // Design units, as tianwen's rail (BaseSidebarWidth 52); the engine maps them to pixels.
    private const float RailWidth = 52f;

    // The rail's glyph, larger than a label's, as the rail holds a mark and nothing else.
    private const float RailIconSize = 19.5f;

    private const string RailKey = "rail";
    private const string PageKey = "page";
    private const string CardsKey = "cards";

    private static RGBAColor32 RailBg => Palette.Current.RowAltBg;
    private static RGBAColor32 RailHover => Palette.Current.RowHoverBg;
    private static RGBAColor32 RailActive => Palette.Current.RowFocusBg;

    /// <summary>
    /// What each page is on the rail, top to bottom: its glyph, its name, the chord that reaches it, and why it is locked, if
    /// it is. The chords count down the rail, Ctrl+1 at the top: numbered by the enum, Chat and Repos (added later) sat at 8
    /// and 7 between 1 and 2, and the tooltip said a third number, the enum's (SE1, 2026-10-27).
    /// </summary>
    internal static readonly IReadOnlyList<(PilotPage Page, string Icon, string Label, KeyChord Shortcut, string? Locked)> Pages =
    [
        (PilotPage.Home, "\U0001F3E0", "Home", new KeyChord(InputKey.D1, InputModifier.Ctrl), null),
        (PilotPage.Chat, "\U0001F5FC", "Chat", new KeyChord(InputKey.D2, InputModifier.Ctrl), null),
        (PilotPage.Sessions, "\U0001F4AC", "Sessions", new KeyChord(InputKey.D3, InputModifier.Ctrl), null),
        (PilotPage.Flights, "✈", "Flights", new KeyChord(InputKey.D4, InputModifier.Ctrl), null),
        (PilotPage.Repos, "📁", "Repos", new KeyChord(InputKey.D5, InputModifier.Ctrl), null),
        (PilotPage.PullRequests, "🔀", "Pull requests", new KeyChord(InputKey.D9, InputModifier.Ctrl), null),
        (PilotPage.Jobs, "📋", "Background tasks", new KeyChord(InputKey.D6, InputModifier.Ctrl), null),
        (PilotPage.Fleet, "\U0001F310", "Fleet", new KeyChord(InputKey.D7, InputModifier.Ctrl), null),
        (PilotPage.Settings, "⚙", "Settings", new KeyChord(InputKey.D8, InputModifier.Ctrl), null),
        (PilotPage.Ideas, "\U0001F4A1", "Ideas", new KeyChord(InputKey.D0,InputModifier.Ctrl), null),
        // The digits are all taken, so Spend has Ctrl+Shift+S (Ctrl+S alone is Say).
        (PilotPage.Spend, "\U0001FA99", "Spend", new KeyChord(InputKey.S, InputModifier.Ctrl | InputModifier.Shift), null),
        // Every digit, Ctrl+S and Ctrl+Shift+S are taken; Ctrl+Shift+D is free. pilot-tui's bar reaches it by the plain key d.
        (PilotPage.Designs, "🎨", "Designs", new KeyChord(InputKey.D, InputModifier.Ctrl | InputModifier.Shift), null),
        // Ctrl+N is the For you bar's own toggle, so the page has Ctrl+Shift+N; pilot-tui's bar reaches it by the plain key n.
        (PilotPage.Notifications, "🔔", "Notifications", new KeyChord(InputKey.N, InputModifier.Ctrl | InputModifier.Shift), null),
    ];

    /// <summary>A rail entry's chord as its tooltip says it: <c>Ctrl+4</c>, <c>Ctrl+Shift+S</c>.</summary>
    internal static string ChordText(KeyChord chord) =>
        $"Ctrl{((chord.Modifiers & InputModifier.Shift) != 0 ? "+Shift" : "")}+{(chord.Key is >= InputKey.D0 and <= InputKey.D9 ? (chord.Key - InputKey.D0).ToString() : chord.Key.ToString())}";

    /// <summary>The Background tasks tab's glyph while a job failed in play.</summary>
    internal const string JobFailedGlyph = "🔴";

    /// <summary>
    /// The Background tasks page's glyph on the rail, and what it says on hover: a job that failed in play (the last
    /// <see cref="PlayFilter.JobsFinished"/>) is a red dot, one running the arrows going round, one only waiting its turn
    /// a clock, and none of those the clipboard. The rail showed the same hammer and pick whatever its jobs did (SE1,
    /// 2026-10-25). Each glyph is one the rail's emoji face draws: an hourglass, a stopwatch and a red exclamation drew
    /// nothing. A badge on the glyph itself waits for DIR.Lib's tab items to carry one.
    /// </summary>
    internal static (string Glyph, string? Said) JobsGlyph(JobsScreen? jobs, DateTimeOffset now)
    {
        var rows = jobs?.Lines.Select(l => l.Row).ToList() ?? [];
        var running = rows.Count(r => r.State == JobState.Running);
        var waiting = rows.Count(r => r.State == JobState.Queued);
        var failed = rows.Count(r => r.State == JobState.Failed && r.EndedAt is { } ended && now - ended <= PlayFilter.JobsFinished);
        var parts = new[] { running > 0 ? $"{running} running" : null, waiting > 0 ? $"{waiting} waiting" : null, failed > 0 ? $"{failed} failed just now" : null }
            .OfType<string>().ToList();
        // Running and waiting are the Background tasks header's own icons (CountIcon), so the tab and the header say a job's state the same way.
        var glyph = failed > 0 ? JobFailedGlyph : running > 0 ? CountIcon.Running.Emoji : waiting > 0 ? CountIcon.Queued.Emoji : "📋";
        return (glyph, parts.Count == 0 ? null : string.Join(", ", parts));
    }

    /// <summary>
    /// The Ideas page's glyph on the rail, and what it says on hover: the light bulb, with the count of noted ideas after it
    /// (the rail's cells have no badge, so the count is a digit beside the glyph). Nothing noted is the bulb alone.
    /// </summary>
    internal static (string Glyph, string? Said) IdeasGlyph(IdeasScreen? ideas)
    {
        var noted = ideas?.Noted ?? 0;
        // The cell holds two digits; past that the glyph says 99+ and the tooltip the count.
        return noted == 0 ? ("\U0001F4A1", null) : ($"\U0001F4A1{(noted > 99 ? "99+" : noted)}", $"{noted} noted");
    }

    /// <summary>
    /// The Notifications page's glyph on the rail, and what it says on hover: the bell with the count of what needs the person after it
    /// (99+ past two digits). A ringing card (one in the Ring bin) changes the glyph to the alarm and is named in the tooltip. The rail's
    /// cells have no colour of their own, so the amber a ringing bell should carry on the cell itself is a DIR.Lib change (TabItem has no
    /// colour), left to that repo.
    /// </summary>
    internal static (string Glyph, string? Said) NotificationsGlyph(BellState? bell)
    {
        var (count, ringing) = bell is { } b ? (b.Count, b.Ringing) : (0, false);
        var icon = ringing ? "🚨" : "🔔";
        var said = new[] { count > 0 ? $"{count} need you" : null, ringing ? "a card is ringing" : null }.OfType<string>().ToList();
        return (count == 0 ? icon : $"{icon}{(count > 99 ? "99+" : count)}", said.Count == 0 ? null : string.Join(", ", said));
    }

    private readonly List<TabItem<PilotPage>> _items = [];

    /// <summary>The rail entries as the last frame built them (for tests that read what the rail drew).</summary>
    internal IReadOnlyList<TabItem<PilotPage>> RailItems => _items;
    private Action<PilotPage>? _select;

    // The window's moves, and how deep in one the chrome is (its own restore and its links open things without a record each).
    private readonly NavigationHistory<NavPlace> _history = new();
    private int _moving;

    // The host's own page switch, as the links were given it: where Back puts the page when the host keeps it.
    private Action<PilotPage>? _show;

    // The Background tasks page as it is now, for a jump to a job (OpenJob); set by LinkCardTranscripts.
    private Func<JobsScreen>? _jobs;

    private readonly Renderer<TSurface> _renderer;

    /// <summary>The feed's clock of the frame being drawn (or last drawn): <see cref="Clock"/>, else the screen's AsOf. Null before the first frame.</summary>
    private DateTimeOffset? _frameNow;

    /// <param name="playFile">Where the In play / Everything choice is kept across a restart (<see cref="PlayFilter.DefaultFile"/>); null keeps it in memory.</param>
    public PilotChrome(Renderer<TSurface> renderer, SessionsView<TSurface> sessions, string? playFile = null)
    {
        _renderer = renderer;
        Play = new PlayFilter(playFile);
        Sessions = sessions;
        Flights = new FlightsView<TSurface>(renderer) { Gallery = sessions.Gallery };
        Jobs = new JobsView<TSurface>(renderer);
        Fleet = new FleetView<TSurface>(renderer);
        Settings = new SettingsView<TSurface>(renderer) { OnPairDevice = () => Show(PilotPage.Fleet) };
        Repos = new ReposView<TSurface>(renderer);
        Ideas = new IdeasView<TSurface>(renderer) { Gallery = sessions.Gallery };
        PullRequests = new PullRequestsView<TSurface>(renderer);
        Spend = new SpendView<TSurface>(renderer);
        Designs = new DesignsView<TSurface>(renderer);
        Cards = new CardsView<TSurface>(renderer) { Gallery = sessions.Gallery };
        // The cards panel reads the frame's clock, not the wall clock (#1876): its stale mark turns on the hour, so two paints of one
        // page straddling a turn differed by a glyph. Live, Pilot.Gui sets Clock to the wall clock, so the window reads as before; a
        // frame in a test reads Clock, else the AsOf of the screen it is drawn from. CardsView.Clock stays an override a test may set.
        Cards.Clock = () => Clock?.Invoke() ?? _frameNow ?? DateTimeOffset.UtcNow;
        Fleet.Pairing = Pairing = new PairingView<TSurface>(Cards);
        Cards.OnPairing = OpenPairing;
        Chat = new ChatView<TSurface>(renderer) { Gallery = sessions.Gallery };
        // A card's in-app link (the watchtower card's Fleet link) opens that page, in either host.
        Cards.OnGoTo = link => { if (link == InAppLinks.Fleet) { Show(PilotPage.Fleet); } };
        Cards.OnIdeaLink = link =>
        {
            if (link.FlightCode is { } code)
            {
                Show(PilotPage.Flights);
                Flights.OpenDetail(code);
            }
            else if (link.Url is { } url)
            {
                Cards.OnOpen?.Invoke(url);
            }
        };
        Ideas.OnFlight = code =>
        {
            Show(PilotPage.Flights);
            Flights.OpenDetail(code);
        };
        Ideas.OnDesign = id =>
        {
            Show(PilotPage.Designs);
            Designs.Open(id);
        };
        Designs.OnFlight = code =>
        {
            Show(PilotPage.Flights);
            Flights.OpenDetail(code);
        };
        Designs.OnUrl = url => Cards.OnOpen?.Invoke(url);
        Designs.OnIdea = idea =>
        {
            Show(PilotPage.Ideas);
            Ideas.ShowIdea(idea);
        };
        // Where the window paints what repaints alone (the update light, the toasts, the strip, a lit card): every page and the layers report to it.
        foreach (PilotWidgetBase<TSurface> painter in new PilotWidgetBase<TSurface>[] { Sessions, Flights, Jobs, Fleet, Settings, Repos, PullRequests, Chat, Cards, Ideas, Spend, Designs })
        {
            painter.Boxes = Boxes;
        }
        // Every page reports the nodes it arranged to the one text check, under the name of what it shows now.
        Sessions.Arranged = nodes => TextCheck.Observe(Sessions.Transcript.Line is null ? "sessions" : "transcript", nodes, LayoutScale);
        Flights.Arranged = nodes => TextCheck.Observe(
            Flights.Wizard.IsOpen ? "new flight wizard" : Flights.OpenCode is not null ? "flight page" : Flights.Mode == FlightsViewMode.Canvas ? "flights canvas" : "flights table",
            nodes, LayoutScale);
        Jobs.Arranged = nodes => TextCheck.Observe("jobs", nodes, LayoutScale);
        Fleet.Arranged = nodes => TextCheck.Observe(Pairing.IsOpen ? "pairing" : "fleet", nodes, LayoutScale);
        Settings.Arranged = nodes => TextCheck.Observe("settings", nodes, LayoutScale);
        Repos.Arranged = nodes => TextCheck.Observe("repos", nodes, LayoutScale);
        PullRequests.Arranged = nodes => TextCheck.Observe("pull requests", nodes, LayoutScale);
        Chat.Arranged = nodes => TextCheck.Observe("chat", nodes, LayoutScale);
        Cards.Arranged = nodes => TextCheck.Observe("cards panel", nodes, LayoutScale);
        Ideas.Arranged = nodes => TextCheck.Observe("ideas", nodes, LayoutScale);
        Spend.Arranged = nodes => TextCheck.Observe("spend", nodes, LayoutScale);
        Designs.Arranged = nodes => TextCheck.Observe(Designs.OpenId is null ? "designs" : "design page", nodes, LayoutScale);
        Notifications.OpenPage = () => Show(PilotPage.Notifications);
        NotificationsPage = new NotificationsView<TSurface>(renderer) { Host = Notifications, Gallery = sessions.Gallery };
        NotificationsPage.Boxes = Boxes;
        NotificationsPage.Arranged = nodes => TextCheck.Observe("notifications", nodes, LayoutScale);
        Tooltips = new TooltipLayer<TSurface>(renderer);
        NotificationsLayer = new NotificationsLayer<TSurface>(renderer);
        NotificationsLayer.Boxes = Boxes;
        NotificationsLayer.Arranged = nodes => TextCheck.Observe("toast", nodes, LayoutScale);
        More = new RailMoreMenu<TSurface>(renderer);
        Viewer = new AttachmentViewer<TSurface>(renderer, sessions.Gallery);
        Notifications.CardBody = ToastBody;
        Notifications.CardButtons = ToastButtons;
        Notifications.CardPage = (card, node) => () => WholeCard(card, node);
        Notifications.OnScreen = card => card.Pairing is not null && Page == PilotPage.Fleet && Pairing.Shown?.Id == card.Id;
        Notifications.EventCard = Cards.EventCard;
        Notifications.EndRows = Cards.EndPageRows;
        NotificationsPage.Drawing = Cards.Lists.BeginFrame;
        Cards.PageRepeats = () => Notifications.PageRepeats;
        Cards.PageGrid = () => Notifications.PageGrid;
        Cards.PageNarrow = () => Notifications.PageWidth < NotificationToast.NarrowPage;
        // A flight page's Merge is its card's own choice, run as the panel runs it.
        Flights.CoveredAt = DrawnAfterPage;
        Flights.OnAnswerCard = (card, number) => Cards.OnAnswer?.Invoke(card, number);
        // The pages read a card's press state by the card, so its node is part of the key, as in the panel (#922).
        Flights.CardWorking = card => Cards.WorkingOn(card);
        // So is a PR row's Merge or Go around: the same card button, so the node is told what the card's button tells it.
        PullRequests.OnAnswer = (card, number) => Cards.OnAnswer?.Invoke(card, number);
        PullRequests.RefusedOf = card => Cards.RefusedOn(card);
        PullRequests.CardWorking = card => Cards.WorkingOn(card);
        // One route to a PR's row: a card's title, a flight's PR link and chip, and the Repos page's open-PRs line all take it.
        Cards.OnPullRequest = (_, pr) => OpenPullRequest(pr.Repo, pr.Number);
        Flights.OnPullRequest = OpenPullRequest;
        Repos.OnPullRequest = OpenPullRequest;
        Repos.OnPullRequests = OpenRepoPullRequests;
        Home = new HomeView<TSurface>(renderer);
        Home.Boxes = Boxes;
        Home.Arranged = nodes => TextCheck.Observe("home", nodes, LayoutScale);
        // The Designs page's fields (the brief box, the chat with the designer) take text through the same router, as the chat's box does.
        sessions.ShareWith(Flights, Repos, PullRequests, Jobs, Fleet, Settings, Cards, Chat, Designs, Designs.Chat, More, Ideas);
        // PrototypeCellGrid is not shared: its cells are painted through CellLayout and edited by the grid's own handlers, not by a TextInputField the router would focus, and it is built per played frame.
        // The panel's watchtower foot is the way into the chat.
        Cards.OnChat = () => Show(PilotPage.Chat);
        // A card's Chat about this, on the panel or the flight page: the Chat page with the card quoted above the box, in the
        // chat of the node the card was raised on (its watchtower, not this node's) where this window can read it, so the answer
        // shows where it was asked; else the fleet chat, whose watchtower passes it on.
        Cards.OnChatAbout = card =>
        {
            var node = Cards.NodeOf(card);
            var chat = node is { Here: false } && Chat.Readable(node) ? node : null;
            Navigate(() =>
            {
                Chat.SwitchTo(chat);
                Switch(PilotPage.Chat, _show);
            });
            Chat.Attach(card, node);
        };
        // An idea's or issue's Chat about this, on the Ideas page: this node's chat with the words that start it in the box (an idea
        // has no card to quote), for the person to finish.
        Ideas.OnChatAbout = text =>
        {
            Navigate(() =>
            {
                Chat.SwitchTo(null);
                Switch(PilotPage.Chat, _show);
            });
            Chat.Prefill(text);
        };
        // A reached node's own watchtower, from its row on the Fleet page; this node's row opens the fleet chat.
        Fleet.OnChat = line =>
        {
            NodeMark? node = line.Here ? null : Nodes.Choices.FirstOrDefault(n => n.Key == line.Where)
                ?? new NodeMark(line.Where, line.Where, line.Machine.Split(" · ")[0].Split(' ')[0], Here: false);
            Navigate(() =>
            {
                Chat.SwitchTo(node);
                Switch(PilotPage.Chat, _show);
            });
        };
        Flights.OnChatAboutCard = card => Cards.OnChatAbout?.Invoke(card);
        // Plan a leg says its start in the chat, whose plan card comes back to confirm: the box has it, the keyboard in it.
        Flights.OnChat = text =>
        {
            Show(PilotPage.Chat);
            Chat.Prefill(text);
        };
        sessions.About = About;
        Flights.About = About;
        Repos.About = About;
        PullRequests.About = About;
        Jobs.About = About;
        Fleet.About = About;
        // One node selection for the window: every page shows the nodes it picks, and a page switch keeps it.
        sessions.Nodes = Nodes;
        Flights.Nodes = Nodes;
        Repos.Nodes = Nodes;
        PullRequests.Nodes = Nodes;
        Jobs.Nodes = Nodes;
        Fleet.Nodes = Nodes;
        // And one In play / Planned / Everything choice, on the pages that list what is done and on the cards panel; Home follows it for its flights, and Repos shows it all.
        sessions.Play = Play;
        Flights.Play = Play;
        Jobs.Play = Play;
        Cards.Play = Play;
        Home.Play = Play;
        Settings.About = About;
        Home.About = About;
        Settings.Nodes = Nodes;
        Home.Nodes = Nodes;
        Home.Summary = Summaries;
        Flights.Summary = Summaries;
        Legs = LegBook.Empty;
        Chat.About = About;
        Chat.Nodes = Nodes;
        // A card (or flight, or session) link in the watchtower's words opens as every other pilot: link does; a node this window does not know is
        // said in a toast by OpenLink itself. Set here, not by the host, so the window and the terminal both have it (PIL1860).
        Chat.OpenPilotLink = link => OpenChatLink(link);
        Ideas.About = About;
        Ideas.Nodes = Nodes;
        Spend.About = About;
        NotificationsPage.About = About;
        Spend.Nodes = Nodes;
        NotificationsPage.Nodes = Nodes;
        Designs.About = About;
        Designs.Nodes = Nodes;
        // The Autopilot switch, in every page's header, for the node the window shows.
        sessions.Autopilot = Autopilot;
        Flights.Autopilot = Autopilot;
        Repos.Autopilot = Autopilot;
        PullRequests.Autopilot = Autopilot;
        Jobs.Autopilot = Autopilot;
        Fleet.Autopilot = Autopilot;
        Settings.Autopilot = Autopilot;
        Home.Autopilot = Autopilot;
        Chat.Autopilot = Autopilot;
        Ideas.Autopilot = Autopilot;
        Spend.Autopilot = Autopilot;
        NotificationsPage.Autopilot = Autopilot;
        Designs.Autopilot = Autopilot;
        // And the Night switch beside it, one state every page reads.
        sessions.Night = Flights.Night = Repos.Night = Jobs.Night = Fleet.Night = Settings.Night = Home.Night = Chat.Night = PullRequests.Night = Ideas.Night = Spend.Night = Designs.Night = NotificationsPage.Night = Night;
        Settings.Notifications = Notifications;
        Notifications.OpenChanged += _ => SayCardsIfChanged();
        // A transcript or a flight's page opened from inside a page (Enter, a click on a row) is a move too.
        sessions.Transcript.Opening = RecordOpening;
        sessions.Transcript.CardOf = CardOfWaiting;
        Flights.Opening = RecordOpening;
        // A transcript goes up, not back: to the Sessions page as it was left, with its session selected. A move, so the rail's back returns here.
        sessions.Transcript.OnUp = () => Navigate(() =>
        {
            var line = sessions.Transcript.Line;
            Switch(PilotPage.Sessions, _show);
            sessions.Transcript.Close();
            if (line is not null)
            {
                sessions.Pin(line);
            }
        });
        // The flight's page goes up, not back: to the Flights page as it was left, with the flight selected. A move, so the rail's back returns here.
        Flights.OnUp = () => Navigate(() =>
        {
            Switch(PilotPage.Flights, _show);
            Flights.CloseDetail();
        });
        Nav = new NavControls<TSurface>(renderer)
        {
            CanGoBack = () => CanGoBack,
            CanGoForward = () => CanGoForward,
            OnBack = () => Back(),
            OnForward = () => Forward(),
        };
        Rail = new TabBar<TSurface>(renderer)
        {
            Side = TabStripSide.Left,
            Sizing = TabSizing.Uniform,
            CanCloseTabs = false,
            CanReorderTabs = false,
        };
    }

    public TabBar<TSurface> Rail { get; }

    /// <summary>The menu of the pages the rail had no room for, behind its "..." cell; it paints only while open.</summary>
    internal RailMoreMenu<TSurface> More { get; }

    /// <summary>The window's attachment viewer, painted last over the whole window.</summary>
    internal AttachmentViewer<TSurface> Viewer { get; }

    /// <summary>The text check the pages report their arranged nodes to: the host gives it where to send the card it raises, and a line for the console.</summary>
    public LiveTextCheck TextCheck { get; } = new();

    /// <summary>The Back and Forward at the top of the rail.</summary>
    internal NavControls<TSurface> Nav { get; }

    /// <summary>The header's ? card, the same on every page.</summary>
    public AboutCard About { get; } = new();

    /// <summary>The header's Autopilot switch, the same on every page: the host sets <see cref="AutopilotSwitch.On"/> from the node in view and <see cref="AutopilotSwitch.OnToggle"/> to flip it.</summary>
    public AutopilotSwitch Autopilot { get; } = new();

    /// <summary>The header's Night switch, the same on every page: the window's one night state, kept across a restart by <see cref="KeepColumnWidths"/>'s file.</summary>
    public NightSwitch Night { get; } = new();

    /// <summary>Which nodes the window shows (<see cref="FleetPages.Merge"/>): all by default, kept across pages for the window's life.</summary>
    public NodeFilter Nodes { get; } = new();

    /// <summary>Whether the pages show only what is in play (the default) or everything: kept across pages for the window's life, and across a restart when the chrome was given a file.</summary>
    public PlayFilter Play { get; }

    /// <summary>
    /// The window's summaries, which Home's card and each flight's page read and press through: the host sets its
    /// <see cref="SummaryBoard.Shelf"/> with every build of the pages, and its <see cref="SummaryBoard.Send"/> to ask a node.
    /// </summary>
    public SummaryBoard Summaries { get; } = new();

    /// <summary>
    /// The legs the window knows, which the Sessions and Background tasks pages read to say what a leg name is for (#954). Set once per change of the
    /// flights: <see cref="Render(SessionsScreen, FlightsScreen?, CardsScreen?, JobsScreen?, FleetScreen?, ReposScreen?, PullRequestsScreen?, RectF32, IReadOnlyList{MachineLine}?, IdeasScreen?, SpendScreen?, DesignsScreen?)"/>
    /// does it from the screen it is given, and a host that builds the trees without Render (the terminal) sets it itself.
    /// </summary>
    public LegBook Legs
    {
        get;
        set
        {
            field = value;
            Sessions.Legs = value;
            Jobs.Legs = value;
            Repos.Legs = value;
            Spend.Legs = value;
            Home.Legs = value;
            Cards.Legs = value;
            Chat.Legs = value;
            Flights.Legs = value;
        }
    } = LegBook.Empty;

    /// <summary>The Home page: what flies, what waits on the controller, and a chip for each thing.</summary>
    public HomeView<TSurface> Home { get; }

    public SessionsView<TSurface> Sessions { get; }

    public FlightsView<TSurface> Flights { get; }

    /// <summary>The attachments the Flights and Sessions pages show: the host gives it a lookup that fetches and decodes, and a painter.</summary>
    public AttachmentGallery Gallery => Sessions.Gallery;

    /// <summary>The Repos page: every tracked repo with its worktrees and PRs.</summary>
    public ReposView<TSurface> Repos { get; }

    /// <summary>The Ideas page: the ideas of every repo, noted from a multi-line box.</summary>
    public IdeasView<TSurface> Ideas { get; }

    /// <summary>The Spend page: the token ledger over a window, by flight and role, and the waste.</summary>
    public SpendView<TSurface> Spend { get; }

    /// <summary>The Designs page: the prototypes the node keeps in versions, played in DIR.Lib's prototype player.</summary>
    public DesignsView<TSurface> Designs { get; }

    /// <summary>The Pull requests page: every open PR of the repos pilot works in, grouped by repo.</summary>
    public PullRequestsView<TSurface> PullRequests { get; }

    /// <summary>The Background tasks page: the node's jobs.</summary>
    public JobsView<TSurface> Jobs { get; }

    /// <summary>The Fleet page: every node at once.</summary>
    public FleetView<TSurface> Fleet { get; }

    /// <summary>The pairing of two machines, which the Fleet page shows in place of the fleet while it is open.</summary>
    internal PairingView<TSurface> Pairing { get; }

    /// <summary>The Settings page: the setup checklist and the node's settings.</summary>
    public SettingsView<TSurface> Settings { get; }

    /// <summary>The cards panel down the right, on every page.</summary>
    public CardsView<TSurface> Cards { get; }

    /// <summary>The Chat page: the conversation with the node's watchtower, with the box that tells it things.</summary>
    public ChatView<TSurface> Chat { get; }

    /// <summary>The hover text the router says is due, painted over the window after everything else (<see cref="TooltipLayer{TSurface}"/>).</summary>
    /// <summary>Takes the scroll bars from every page, for a host that draws none (a terminal); see <see cref="PilotWidgetBase{TSurface}.WithoutScrollBars"/>.</summary>
    public void WithoutScrollBars()
    {
        Home.WithoutScrollBars();
        Sessions.WithoutScrollBars();
        Flights.WithoutScrollBars();
        Repos.WithoutScrollBars();
        Ideas.WithoutScrollBars();
        Spend.WithoutScrollBars();
        NotificationsPage.WithoutScrollBars();
        Designs.WithoutScrollBars();
        PullRequests.WithoutScrollBars();
        Jobs.WithoutScrollBars();
        Fleet.WithoutScrollBars();
        Settings.WithoutScrollBars();
        Cards.WithoutScrollBars();
    }

    public TooltipLayer<TSurface> Tooltips { get; }

    /// <summary>
    /// Called with <see cref="ClientPages.PullRequests"/> when the Pull requests page comes to be shown, <see cref="ClientPages.Home"/>
    /// for Home (where the machine is drawn), and null when neither is, by whatever way the page changed: the host says it to each
    /// node it streams from (<c>NodeFeed.SayPage</c>), which also says it again after a reconnect. The host says <see cref="SaidPage"/>
    /// once when it starts, as the first page is shown with no switch.
    /// </summary>
    public Action<string?>? OnPageShown { get; set; }

    /// <summary>What the page shown now says to the nodes (<see cref="OnPageShown"/>).</summary>
    public string? SaidPage => SaidOf(Page);

    /// <summary>
    /// Whether what is shown now lists history an in-play feed starts without (PIL1723): Everything on the Sessions, Background tasks, Cards or
    /// Flights page (Everything there lists the landed flights, whose rows count their ended sessions), an unfolded Handled list, or a landed
    /// flight's page (its sessions and artifacts). The host says it to its feed every frame (<c>NodeFeed.WantHistory</c>); it asks the node once.
    /// </summary>
    public bool WantsHistory => Page is PilotPage.Sessions or PilotPage.Jobs or PilotPage.Notifications or PilotPage.Flights && Play is { Choice: PlayChoice.Everything }
        || (Page == PilotPage.Notifications || Notifications.Open) && Cards.HandledOpen
        || Page == PilotPage.Flights && Flights.OpenIsLanded;

    /// <summary>Called when a jump names a row the feed does not hold (a session, a card): the host asks its feed for the history (<c>NodeFeed.NeedHistory</c>).</summary>
    public Action? OnNeedHistory { get; set; }

    /// <summary>Whether the feed holds its history (or has none to ask for); null says it does, as a capture's feed does.</summary>
    public Func<bool>? HistoryHere { get; set; }

    // A card link waiting for the history to bring its card; opened the frame the card is held, said missed once the history is here and it is not.
    private PilotLink? _awaitingCard;

    // A jump to a job the feed does not hold, waiting for the history (SettleAwaitedJob).
    private AwaitedJob? _awaitingJob;

    private sealed record AwaitedJob(string Id, NodeMark? Node, DateTimeOffset Since);

    /// <summary>
    /// Whether this window shows the cards now: its For you bar is open or the Notifications page is. The node skips the normal desktop toasts
    /// while any client does (#1356).
    /// </summary>
    public bool ClientShowsCards => Notifications.Open || Page == PilotPage.Notifications;

    /// <summary>Called with <see cref="ClientShowsCards"/> whenever it changes; the host says it to each node it streams from (<c>NodeFeed.SayShowsCards</c>), and once when it starts.</summary>
    public Action<bool>? OnCardsShown
    {
        get;
        set
        {
            field = value;
            // The host says the first value itself when it starts, so a change is judged against that.
            _saidCards = ClientShowsCards;
        }
    }

    private bool _saidCards;

    private void SayCardsIfChanged()
    {
        var shows = ClientShowsCards;
        if (shows == _saidCards)
        {
            return;
        }
        _saidCards = shows;
        OnCardsShown?.Invoke(shows);
    }

    private static string? SaidOf(PilotPage page) => page switch
    {
        PilotPage.PullRequests => ClientPages.PullRequests,
        PilotPage.Home => ClientPages.Home,
        _ => null,
    };

    /// <summary>The page shown beside the rail.</summary>
    public PilotPage Page { get; private set; } = PilotPage.Home;

    /// <summary>The widgets this chrome paints, back to front: what the router asks about input.</summary>
    public IReadOnlyList<IPixelWidget> Widgets => Page == PilotPage.Designs ? [.. PageWidgets, More, Viewer] : (_widgetsOf.Page == Page && _widgetsOf.List is { } kept ? kept : Keep(Page));

    // The widget lists of the page shown, made once a page (#1236 R2.4): every MouseMove asked for them, and each ask built two arrays. The Designs page
    // is made at each ask, as its frames' widgets come and go with the design open.
    private (PilotPage Page, IReadOnlyList<IPixelWidget>? Pages, IReadOnlyList<IPixelWidget>? List) _widgetsOf = (PilotPage.Home, null, null);

    private IReadOnlyList<IPixelWidget> Keep(PilotPage page)
    {
        var pages = MakePageWidgets();
        IReadOnlyList<IPixelWidget> all = [.. pages, More, Viewer];
        _widgetsOf = (page, pages, all);
        return all;
    }

    private IReadOnlyList<IPixelWidget> PageWidgets
    {
        get
        {
            if (Page == PilotPage.Designs)
            {
                return MakePageWidgets();
            }
            if (_widgetsOf.Page != Page || _widgetsOf.Pages is null)
            {
                Keep(Page);
            }
            return _widgetsOf.Pages ?? throw new InvalidOperationException("the page's widgets were not kept");
        }
    }

    private IReadOnlyList<IPixelWidget> MakePageWidgets() => Page switch
    {
        PilotPage.Chat => [Nav, Rail, Chat, NotificationsLayer, Cards],
        PilotPage.Ideas => [Nav, Rail, Ideas, NotificationsLayer, Cards],
        PilotPage.Spend => [Nav, Rail, Spend, NotificationsLayer, Cards],
        // The player is a widget of its own, over the page, so a click in it is the prototype's: the page's own controls lie outside its rectangle.
        PilotPage.Designs => [Nav, Rail, Designs, .. Designs.FrameWidgets(), NotificationsLayer, Cards],
        PilotPage.Notifications => [Nav, Rail, NotificationsPage, NotificationsLayer, Cards],
        PilotPage.Sessions => [Nav, Rail, Sessions, NotificationsLayer, Cards],
        PilotPage.Flights => [Nav, Rail, Flights, NotificationsLayer, Cards],
        PilotPage.Repos => [Nav, Rail, Repos, NotificationsLayer, Cards],
        PilotPage.PullRequests => [Nav, Rail, PullRequests, NotificationsLayer, Cards],
        PilotPage.Jobs => [Nav, Rail, Jobs, NotificationsLayer, Cards],
        PilotPage.Fleet => [Nav, Rail, Fleet, NotificationsLayer, Cards],
        PilotPage.Settings => [Nav, Rail, Settings, NotificationsLayer, Cards],
        _ => [Nav, Rail, Home, NotificationsLayer, Cards],
    };

    /// <summary>The page shown, as a widget: what takes the keys nothing else did.</summary>
    public IPixelWidget PageWidget => PageViewOf(Page);

    // The widget a page is drawn by, which hosts the page's text selection.
    private PilotWidgetBase<TSurface> PageViewOf(PilotPage page) => page switch { PilotPage.Chat => Chat, PilotPage.Ideas => Ideas, PilotPage.Spend => Spend, PilotPage.Designs => Designs, PilotPage.Notifications => NotificationsPage, PilotPage.Sessions => Sessions, PilotPage.Flights => Flights, PilotPage.Repos => Repos, PilotPage.PullRequests => PullRequests, PilotPage.Jobs => Jobs, PilotPage.Fleet => Fleet, PilotPage.Settings => Settings, _ => Home };

    /// <summary>Whether the last frame drew the cards panel: the For you bar is open and has something to show.</summary>
    public bool ShowsCards { get; private set; }

    /// <summary>Where the last frame painted the toasts, the strip, the update light and a lit card: the rectangles the frame schedule narrows to (pilot #1443).</summary>
    public PaintedBoxes Boxes { get; } = new();

    /// <summary>The Notifications page: the library's list frame over the bar's feed.</summary>
    public NotificationsView<TSurface> NotificationsPage { get; }

    /// <summary>The For you side bar: collapsed to an edge strip, open over the page's right side, or docked beside the page (PIL1184, PIL1205). One per window.</summary>
    public NotificationsHost Notifications { get; } = new();

    /// <summary>The wall clock the toasts count down on; null reads the snapshot's time (what tests step). The window sets it.</summary>
    public Func<DateTimeOffset>? Clock { get; set; }

    /// <summary>
    /// What a lit card (#1484) owes the window's loop, which draws a frame only when something is owed: <c>Due</c> once its time has run out (the
    /// frame that ends it), else <c>Wait</c>, the time left, for the loop to ask again then (a timed wake, never a spin); null when no card is lit.
    /// </summary>
    public (bool Due, TimeSpan Wait)? HighlightOwes()
    {
        if (Cards.HighlightRemaining(Clock?.Invoke() ?? DateTimeOffset.UtcNow) is not { } left)
        {
            return null;
        }
        return left <= TimeSpan.Zero ? (true, TimeSpan.Zero) : (false, left);
    }

    private readonly PilotEventWatch _events = new();
    private JobsScreen? _observedJobs;
    private FlightsScreen? _observedFlights;
    private DesignsScreen? _observedDesigns;

    // The Home page's screen, kept by the screens it is made of: the same builds give the same reference, so Home can keep what it made from it.
    private HomeScreen? _homeScreen;
    private (FlightsScreen? Flights, SessionsScreen Sessions, JobsScreen? Jobs, CardsScreen? Cards, IReadOnlyList<MachineLine>? Machines) _homeFrom;

    // The panel's cards as the Flights page shows them (without the ones dismissed here), kept by the screen they were made from and which of its open
    // cards are marked dismissed: an unchanged frame is a reference compare and a few set lookups, not a new set and a new screen per frame (#193).
    // CardsView stays as it is (PIL191 flies there), so the marks are read through DismissedPending.
    private CardsScreen? _visibleFrom;
    private CardsScreen? _visibleMade;
    private List<bool> _visibleMarks = [];
    private List<bool> _visibleScratch = [];

    private CardsScreen VisibleCards(CardsScreen cards)
    {
        _visibleScratch.Clear();
        foreach (var card in cards.Open)
        {
            _visibleScratch.Add(Cards.DismissedPending(cards.KeyOf(card)));
        }
        if (ReferenceEquals(cards, _visibleFrom) && _visibleMade is { } kept && _visibleScratch.SequenceEqual(_visibleMarks))
        {
            return kept;
        }
        (_visibleMarks, _visibleScratch) = (_visibleScratch, _visibleMarks);
        _visibleFrom = cards;
        return _visibleMade = Cards.Visible(cards);
    }

    /// <summary>Posts the events the pages' changes since the last call make (a null page is skipped); the terminal's frame calls it as the window's does.</summary>
    public void ObserveEvents(JobsScreen? jobs, FlightsScreen? flights, DesignsScreen? designs, DateTimeOffset now)
    {
        PostMissed(now);
        _flightsNow = flights ?? _flightsNow;
        if (flights is not null)
        {
            Legs = LegBook.For(flights.Lines, Legs);
        }
        // Kept by the screens it reads: an unchanged build is three reference compares, not a walk over every line (#193).
        if (ReferenceEquals(jobs, _observedJobs) && ReferenceEquals(flights, _observedFlights) && ReferenceEquals(designs, _observedDesigns))
        {
            return;
        }
        (_observedJobs, _observedFlights, _observedDesigns) = (jobs, flights, designs);
        foreach (var e in _events.Observe(jobs, flights, designs))
        {
            Notifications.PostEvent(e, OpenerOf(e), now);
        }
    }

    // What a click on an event's toast opens: the flight, the job's page, the design. A design's subject is its line's key (the node's key and the id, bare for this
    // window's node), so a click opens the design of the node the toast names, not a DSN-1 of another.
    private Action OpenerOf(PilotEvent e) => e.Kind switch
    {
        PilotEventKind.FlightLanded => () => { Show(PilotPage.Flights); Flights.OpenDetail(e.Subject); },
        PilotEventKind.DesignPublished => () => { Show(PilotPage.Designs); Designs.Open(e.Subject); },
        _ => () => Show(PilotPage.Jobs),
    };

    // The cards as the last frame was given them, whether or not the bar drew them: the Notifications page's rows are drawn from it.
    private CardsScreen _cardsNow = CardsScreen.Empty;

    // The page's row for a card: the card as it is open now (its id, on its node where two nodes share an id), else as it was, closed.
    private Layout.Node WholeCard(CardRow card, string? node)
    {
        var now = _cardsNow;
        var same = now.Open.Where(c => c.Id == card.Id).ToList();
        var open = same.FirstOrDefault(c => now.NodeOf(c)?.Name == node) ?? (same.Count == 1 ? same[0] : null);
        // Whether the card is open is the feed's word (it is what Needs you lists), not the last frame's screen: a frame a test or the terminal
        // synced without a screen would otherwise draw every open card closed.
        return Notifications.IsOpen(card, node) ? Cards.FullCard(open ?? card, open is null ? null : now.NodeOf(open), closed: false) : Cards.FullCard(card, null, closed: true);
    }

    /// <summary>What a toast's summary shows whole, three lines of a 320-wide toast at 12pt; past it the toast says it is cut.</summary>
    internal const int ToastSummaryFits = 120;

    /// <summary>The line a toast that does not show the whole card ends with: a link to the Notifications page, which does.</summary>
    internal const string ToastCutLabel = "Cut short here: see the whole card in Notifications";

    /// <summary>
    /// Whether a card's toast leaves part of it out: a summary past what its three lines show, a detail it never shows, or a choice past the
    /// two plain ones it carries (one that asks for words, Chat about this and Dismiss are the panel's).
    /// </summary>
    internal static bool ToastCuts(CardRow card, int shownChoices) =>
        card.Summary is { Length: > ToastSummaryFits }
        || (card.Detail is { Length: > 0 } detail && detail != card.Summary)
        || card.Attachment is { Length: > 0 }
        || card.Choices.Count(c => c.Status != ChoiceStatus.Unavailable && !ChoiceStatus.IsChip(c.Status)) > shownChoices;

    // A staying card's toast keeps its words and carries the card's own plain choices, answered as the panel answers them (Cards.OnAnswer).
    /// <summary>
    /// Says where this frame draws the cards' choice lists: in the bar (<paramref name="cardsOver"/>), or on the Notifications <paramref name="page"/>, which draws the
    /// same cards with the bar collapsed. A list that is drawn in neither holds no keys. pilot-tui calls it every frame.
    /// </summary>
    internal void ShowLists(PilotPage page, bool cardsOver) => Cards.Lists.Shown = cardsOver || page == PilotPage.Notifications;

    // A toast is a glance: where it leaves part of the card out it says so, with a link to the Notifications page, which lists the whole card
    // (the owner, 2026-11-22: "when in the toaster it should say that some parts are cropped off and provide a link").
    private Func<Layout.Node>? ToastBody(CardRow card, string? node)
    {
        if (card.Pairing is not null)
        {
            // Nothing of it is cut, and what it leaves out is where its one button leads.
            return () => Cards.ToastCard(card, node, cutShort: false, () => Show(PilotPage.Notifications));
        }
        // A list card shows no choice in a toast: they are in the card the toast leads to (ChoiceListRule).
        var plain = ChoiceListRule.IsList(card) ? [] : card.Choices.Select((choice, i) => (choice, number: i + 1))
            .Where(c => c.choice.AsksFor is null && c.choice.Status != ChoiceStatus.Unavailable && !ChoiceStatus.IsChip(c.choice.Status)).Take(2).ToArray();
        var cut = ToastCuts(card, plain.Length);
        if (plain.Length == 0 && !cut)
        {
            return null;
        }
        // The toast's body is the one card component at toast fit (CardsView.Card): the same parts as the panel's and the page's.
        return () => Cards.ToastCard(card, node, cut, () => Show(PilotPage.Notifications));
    }

    // The same choices as the toast's library buttons, in Dismiss's row (DIR.Lib 11.91, Notification.Buttons). They go through the card's Presses
    // under its press key, as the panel's do: while the node works they are dead and the one pressed reads "<label> …"; the refusal is the body's.
    // The toast's hit ids stay distinct from the panel's (toast:), while the pending hit Program notes is the panel's (card:<id>:<n>), so the
    // pressed choice is told by its number. The label is the choice's whole one: the library's button row wraps when the buttons do not fit (DIR.Lib 11.94).
    private Func<IReadOnlyList<Layout.Node>>? ToastButtons(CardRow card, string? node)
    {
        if (card.Pairing is not null || ChoiceListRule.IsList(card))
        {
            // One button, which opens the pairing, or the card where its list is: a stray click on a toast never sends a choice of either.
            var (label, part, open) = card.Pairing is not null
                ? (ChoiceListRule.OpenLabel, "pairing", (Action)(() => Cards.OnPairing?.Invoke(card)))
                : (ChoiceListRule.ChooseLabel, "choose", () => Show(PilotPage.Notifications));
            return () => [NotificationsLayout.PrimaryButton(label,
                card.Bin == CardBin.Ring ? NotificationSeverity.Warn : NotificationSeverity.Info, NotificationsHost.Colors(), NotificationsHost.Style,
                new HitResult.ButtonHit($"toast:{card.Id}:{part}"), open)];
        }
        var plain = card.Choices.Select((choice, i) => (choice, number: i + 1))
            .Where(c => c.choice.AsksFor is null && c.choice.Status != ChoiceStatus.Unavailable && !ChoiceStatus.IsChip(c.choice.Status)).Take(2).ToArray();
        if (plain.Length == 0)
        {
            return null;
        }
        return () =>
        {
            var pressKey = CardsView<TSurface>.PressKeyOf(node, card.Id);
            var colors = NotificationsHost.Colors();
            var severity = card.Bin == CardBin.Ring ? NotificationSeverity.Warn : NotificationSeverity.Info;
            var pending = Cards.Presses.PendingOf(pressKey);
            var buttons = new List<Layout.Node>();
            foreach (var (choice, number) in plain)
            {
                var hit = $"toast:{card.Id}:{number}";
                var shown = choice.Label;
                var first = number == plain[0].number;
                buttons.Add(Cards.Presses.Button(pressKey, hit, () =>
                {
                    Action press = () => Cards.OnAnswer?.Invoke(card, number);
                    var button = first
                        ? NotificationsLayout.PrimaryButton(shown, severity, colors, NotificationsHost.Style, new HitResult.ButtonHit(hit), press)
                        : NotificationsLayout.PlainButton(shown, colors, NotificationsHost.Style, new HitResult.ButtonHit(hit), press);
                    return button;
                }, _ =>
                {
                    var text = pending == $"card:{card.Id}:{number}" ? $"{shown} …" : shown;
                    // The library's buttons take a real hit; the dead one is the same node with its hit and its press taken off, so it looks the
                    // same and answers nothing.
                    var dead = first
                        ? NotificationsLayout.PrimaryButton(text, severity, colors, NotificationsHost.Style, new HitResult.ButtonHit(hit), () => { })
                        : NotificationsLayout.PlainButton(text, colors, NotificationsHost.Style, new HitResult.ButtonHit(hit), () => { });
                    return dead with { Hit = null, OnClick = null };
                }));
            }
            return buttons;
        };
    }

    /// <summary>
    /// A left press on <paramref name="hit"/> as the For you bar's frame answers it, the same for the window and the terminal: a toast opens
    /// what it is about (the bell is the rail's Notifications entry). False when the hit is neither (the collapse and expand buttons are plain
    /// clickables the router runs).
    /// </summary>
    public bool PressNotification(HitResult? hit)
    {
        return Notifications.Press(hit);
    }

    /// <summary>The toasts, the edge strip and the open bar's header, painted over the page.</summary>
    public NotificationsLayer<TSurface> NotificationsLayer { get; }

    // The window's own arrangement, kept between frames (PIL1443): see Render.
    private readonly KeptPart<(NotificationsKey Frame, float Rail)> _windowKept = new(KeptPartName.Window);

    /// <summary>How many times the window's arrangement was built, for the tests of the kept chrome.</summary>
    internal int WindowBuilds => _windowKept.Builds;

    /// <summary>Where the last frame put the page (in surface pixels), as the chrome's own layout arranged it; null before a frame or where the cards panel stands in its place.</summary>
    internal RectF32? PageBounds { get; private set; }

    /// <summary>Where the last frame put the cards panel (beside the page, or in its place when the rail's cue opened it); null where it is not drawn.</summary>
    internal RectF32? CardsBounds { get; private set; }

    /// <summary>
    /// The page shown, by the chord or a click on the rail; a locked page is never shown. A move to another page is recorded for
    /// <see cref="Back"/>. Where the host keeps the page itself (the show of a Link call), it is told as well.
    /// </summary>
    public void Show(PilotPage page) => Navigate(() =>
    {
        // The rail's Chat, its chord and the panel's foot open this node's chat; a card's Chat about this picks its own node.
        if (page == PilotPage.Chat)
        {
            Chat.SwitchTo(null);
        }
        Switch(page, _show);
    });

    /// <summary>
    /// Shows the page called <paramref name="name"/> (<see cref="PilotPageNames"/>), as <see cref="Show"/> does. False, with
    /// <paramref name="refusal"/> saying what was asked and the names that exist, for a name no page has; nothing is shown then.
    /// What a tool outside the process sends to take the window to a page.
    /// </summary>
    public bool TryShow(string? name, out string? refusal)
    {
        if (!PilotPageNames.TryParse(name, out var page))
        {
            refusal = PilotPageNames.Refusal(name);
            return false;
        }

        Show(page);
        refusal = null;
        return true;
    }

    /// <summary>
    /// The text faults of the page shown, from the nodes its widget painted in the last frame (<see cref="PageFaults"/>, which runs the
    /// one <see cref="TextOverlap"/>): its name, the window's size, the page's and the DPI beside them.
    /// </summary>
    public PageFaults Faults() => PageFaults.Of(PilotPageNames.Of(Page), TextCheck.Window, [.. PageViewOf(Page).GetCapturedLayout()], LayoutScale);

    // The page shown without a record: where the host keeps the page itself, the host's say, and the chrome's own page follows.
    private void Switch(PilotPage page, Action<PilotPage>? show)
    {
        if (!Pages.Any(p => p.Page == page && p.Locked is null))
        {
            return;
        }
        show?.Invoke(page);
        // The page the person was on is what an idea they note is about; coming back to Ideas from itself keeps it.
        if (page == PilotPage.Ideas && Page != PilotPage.Ideas)
        {
            Ideas.Context = ContextOf(Page);
        }
        if (page != Page)
        {
            // Text selected on the flight's page stays on it: leaving the page lets it go.
            PageViewOf(Page).CancelSelection();
        }
        var before = Page;
        Page = page;
        // The node reads the pull requests every minute, and the machine every 5 s, only while a page shows them, so it is told
        // when one of those pages is shown and when it stops.
        if (SaidOf(before) != SaidOf(page))
        {
            OnPageShown?.Invoke(SaidOf(page));
        }
        SayCardsIfChanged();
        // The chat follows its feed while its page is the one shown, and only then.
        if (page == PilotPage.Chat)
        {
            Chat.Open();
        }
        else
        {
            Chat.Close();
        }
        // So does a design's chat with its designer, while its page is the one shown.
        if (page == PilotPage.Designs)
        {
            Designs.Resume();
        }
        else
        {
            Designs.Pause();
        }
    }

    // Where the person was, in words Claude can place an idea by: the page, and the flight when its page is open.
    private string ContextOf(PilotPage page)
    {
        var name = Pages.First(p => p.Page == page).Label;
        return page == PilotPage.Flights && Flights.OpenCode is { } code ? $"the {name} page, flight {code}" : $"the {name} page";
    }

    /// <summary>
    /// Opens the Pull requests page on <paramref name="repo"/>'s PR <paramref name="number"/> (<c>owner/name</c>): the row selected, scrolled
    /// into view and its group unfolded (<see cref="PullRequestsView{TSurface}.Reveal"/>). A move like any other, so <see cref="Back"/> returns to
    /// where the jump came from.
    /// </summary>
    public void OpenPullRequest(string repo, int number) => Navigate(() =>
    {
        Switch(PilotPage.PullRequests, _show);
        PullRequests.Reveal(repo, number);
    });

    /// <summary>Opens the Pull requests page listing only <paramref name="repo"/>'s PRs (<c>owner/name</c>): what the Repos page's open-PRs line does.</summary>
    public void OpenRepoPullRequests(string repo) => Navigate(() =>
    {
        Switch(PilotPage.PullRequests, _show);
        PullRequests.ShowRepo(repo);
    });

    /// <summary>
    /// Opens the pairing that <paramref name="card"/> is about, on the Fleet page: what Open does on each of its cards, and a link to one. A move like any other, so <see cref="Back"/> returns to where it was pressed.
    /// </summary>
    public void OpenPairing(CardRow card) => Navigate(() =>
    {
        Switch(PilotPage.Fleet, _show);
        Pairing.Open(card);
        if (!Notifications.DockedNow)
        {
            // Open over the page, the bar would hide what was asked for.
            Notifications.Open = false;
        }
    });

    /// <summary>Opens the newest pairing that waits, or shows the one that a person is at already: pilot-tui's key. Nothing without one.</summary>
    internal void OpenWaitingPairing()
    {
        if ((Pairing.Waiting.FirstOrDefault() ?? Pairing.Shown) is { } card)
        {
            OpenPairing(card);
        }
    }

    // A press of Pair in this window: the machine it was for, and the page it was made on.
    private sealed class BegunPairing(PilotChrome<TSurface> chrome, string machine, PilotPage from) : IDisposable
    {
        public string Machine => machine;

        public PilotPage From => from;

        public void Dispose() => Interlocked.CompareExchange(ref chrome._begun, null, this);
    }

    private BegunPairing? _begun;

    /// <summary>
    /// Pair was pressed in this window for <paramref name="machine"/> (its name, or what its row calls it): the pairing opens by itself once the node has begun it (<see cref="FollowPairings"/>). Called with the press, as the
    /// page follows only while the person is still on the one they pressed it on; disposed of when the ask is over, whatever came of it.
    /// </summary>
    public IDisposable BeginPairing(string machine)
    {
        var begun = new BegunPairing(this, FleetLine.NameIn(machine), Page);
        Volatile.Write(ref _begun, begun);
        return begun;
    }

    /// <summary>
    /// Gives the Fleet page what this window's node says of its pairings, once a frame in either host and before the toasts and the page are made: the line of each that waits, and the one that is shown
    /// (<see cref="PairingView{TSurface}.Follow"/>). The one that this window began opens by itself, though not over another that a person is at.
    /// </summary>
    internal void FollowPairings(CardsScreen cards)
    {
        Pairing.Follow(cards.Pairings);
        if (Volatile.Read(ref _begun) is not { } begun
            || cards.Pairings?.FirstOrDefault(c => c is { Kind: CardKinds.PairCode, State: CardState.Open } && PairingView<TSurface>.Is(c, begun.Machine)) is not { } card)
        {
            return;
        }
        begun.Dispose();
        if (Pairing.Busy)
        {
            return;
        }
        if (Page == begun.From)
        {
            OpenPairing(card);
        }
        else
        {
            Pairing.Open(card);
        }
    }

    /// <summary>
    /// Opens the Background tasks page on job <paramref name="id"/> of <paramref name="node"/> (null: this window's), its row selected and in view:
    /// what a Home chip and the title of a card about a job do. A move like any other, so <see cref="Back"/> returns. A job the feed does not hold is
    /// asked from the history (<see cref="SettleAwaitedJob"/>).
    /// </summary>
    public void OpenJob(string id, NodeMark? node) => Navigate(() =>
    {
        Switch(PilotPage.Jobs, _show);
        if (!Nodes.Shows(node))
        {
            // A pick of other nodes would hide the row.
            Nodes.ShowAll();
        }
        if (!Notifications.DockedNow)
        {
            // Open over the page, the bar would hide what was asked for.
            Notifications.Open = false;
        }
        _awaitingJob = null;
        if (_jobs?.Invoke() is not { } screen)
        {
            return;
        }
        var key = JobLine.KeyOf(node, id);
        if (screen.Lines.FirstOrDefault(l => l.Is(key)) is { } line)
        {
            Jobs.Select(screen, line);
        }
        else if (HistoryHere is null)
        {
            SayJobMissed(id, node);
        }
        else
        {
            // A job the feed does not hold is in the history an in-play feed starts without: ask for it, and select it the frame it is here.
            _awaitingJob = new AwaitedJob(id, node, Clock?.Invoke() ?? DateTimeOffset.UtcNow);
            OnNeedHistory?.Invoke();
        }
    });

    /// <summary>
    /// Ends the wait of a jump to a job the feed did not hold, with the pages as they are now: the row selected once <paramref name="jobs"/> holds it;
    /// said missed once a page built since the click has no history coming and does not hold it (an older build would say it of a row not read
    /// yet). Each host calls it every frame: <c>Render</c> in the window, the loop of pilot-tui.
    /// </summary>
    internal void SettleAwaitedJob(JobsScreen jobs)
    {
        if (_awaitingJob is not { } waiting)
        {
            return;
        }
        var key = JobLine.KeyOf(waiting.Node, waiting.Id);
        if (jobs.Lines.FirstOrDefault(l => l.Is(key)) is { } line)
        {
            _awaitingJob = null;
            Jobs.Select(jobs, line);
        }
        else if (jobs.AsOf >= waiting.Since && !jobs.HistoryComing)
        {
            _awaitingJob = null;
            SayJobMissed(waiting.Id, waiting.Node);
        }
    }

    private void SayJobMissed(string id, NodeMark? node) =>
        LinkMissed(Verbs.JobTarget(id), $"Job {id} is not listed",
            // A node that cannot be reached was never asked, so nothing is said of what it keeps.
            node is { Here: false } && Nodes.Down.ContainsKey(node.Key)
                ? $"{node.Name} cannot be reached, so job {id} could not be looked up there."
                : $"{(node is null or { Here: true } ? "The node" : node.Name)} no longer lists job {id}: ended jobs leave its list after a while (the node's setting forget-ended-after).");

    /// <summary>
    /// Opens what <paramref name="card"/> is about: a card about an open PR (<see cref="PullRequestLinks"/>)
    /// opens the Pull requests page on its row, and one about a pairing opens that (<see cref="OpenPairing"/>). The one entry for anything that brings a card to the person from outside the panel, a
    /// desktop toast's click among them (the node raises one per Ring card, #1356; <see cref="OpenCardLink"/> is its entry, by id). False
    /// for any other card, which the caller opens by its own link: a card about a job among them, which so opens in the For you bar with its buttons, though its title leads to the job's row.
    /// </summary>
    public bool OpenCard(CardRow card)
    {
        if (card.Pairing is not null)
        {
            OpenPairing(card);
            return true;
        }
        if (PullRequestLinks.Of(card) is not { } pr || !PullRequestLinks.Lists(Cards.PullRequests, pr))
        {
            return false;
        }
        OpenPullRequest(pr.Repo, pr.Number);
        return true;
    }

    /// <summary>
    /// Opens what a toast's <see cref="PilotLink"/> names: a PR card on its Pull requests row, a pairing's in the pairing's view, any other open card in the For you bar (lit by its
    /// flight), the bare cards link the bar alone. Null when it opened; otherwise the sentence to say, for a card that is closed or that this
    /// window does not know.
    /// </summary>
    public string? OpenCardLink(PilotLink link)
    {
        if (link.CardId is not { } id)
        {
            Notifications.Open = true;
            return null;
        }
        var now = _cardsNow;
        // A pairing opens whatever nodes are picked, and when that card of it is closed: the view goes on to the next one, or says how it ended.
        if ((now.Open.FirstOrDefault(c => c.Id == id) ?? (link.Node is null ? now.Pairings?.FirstOrDefault(c => c.Id == id) : null)) is { } card)
        {
            Cards.Linked = now.KeyOf(card);
            if (!OpenCard(card))
            {
                // The one card is lit, not its flight (#1484): the flight's focus is what a page sets. A collapsed bar opens as the overlay.
                ShowCard(card);
            }
            return null;
        }
        var closed = now.Handled.Any(c => c.Id == id);
        if (!closed && HistoryHere?.Invoke() == false)
        {
            // An older card is in the history an in-play feed starts without: ask for it, and open the card the frame it is here.
            _awaitingCard = link;
            OnNeedHistory?.Invoke();
            return $"Looking for card {id}: the older cards are coming from the node.";
        }
        var said = closed
            ? $"Card {id} is closed already; nothing is left to do on it."
            : $"This window does not know card {id}; it may be on another node, or older than the cards it holds.";
        // Said where the person looks, in the window (a line on the console is seen by nobody): a fading toast, which the collapsed bar draws and
        // the history keeps. A click on a stale toast raised the window, so it must also say why nothing opened.
        Notifications.Open = false;
        Notifications.PostEvent(
            new PilotEvent(PilotEventKind.CardLinkMissed, id, closed ? "That card is closed" : "That card is not here", said, NotificationSeverity.Warn, null),
            null, Clock?.Invoke() ?? DateTimeOffset.UtcNow);
        return said;
    }

    /// <summary>
    /// Whether the card a link opened is on screen in the frame last drawn: in the For you panel, by its row on the Pull requests page it opened, or as the pairing it is about.
    /// A link is opened after a frame is drawn, and the panel may hold still under the pointer, so "opened" is not yet "shown".
    /// </summary>
    public bool ShowsLinkedCard(string id) => Page == PilotPage.PullRequests || Cards.Shows(id) || Page == PilotPage.Fleet && Pairing.IsOpen && _cardsNow.Pairings?.Any(c => c.Id == id) == true;

    /// <summary>
    /// Opens what any <see cref="PilotLink"/> names (#1381 section 8): a card as <see cref="OpenCardLink"/> does; a flight on the Flights page, its page
    /// open and the leg's line in view when one is given; a session on the Sessions page, selected. A link with <c>?node=</c> first shows that node (a
    /// node this window does not know is said in a toast and nothing opens). Null when it opened, else the sentence said.
    /// </summary>
    public string? OpenLink(PilotLink link)
    {
        NodeMark? node = null;
        if (link.Node is { Length: > 0 } wanted)
        {
            node = Nodes.Choices.FirstOrDefault(c => c.Name.Equals(wanted, StringComparison.OrdinalIgnoreCase)
                || c.Key.Equals(wanted, StringComparison.OrdinalIgnoreCase)
                || (c.HeldName?.Equals(wanted, StringComparison.OrdinalIgnoreCase) ?? false));
            if (node is null)
            {
                return LinkMissed(wanted, "That node is not here", $"This window does not know the node {wanted}; it may be off, or not added to this window.");
            }
        }
        switch (link.Kind)
        {
            case PilotLinkKind.Flight when link.FlightCode is { } code:
                Navigate(() =>
                {
                    Switch(PilotPage.Flights, _show);
                    ShowOnly(node);
                    if (link.Leg is { } leg)
                    {
                        Flights.OpenDetail(code, leg);
                    }
                    else
                    {
                        Flights.OpenDetail(code);
                    }
                });
                return null;
            case PilotLinkKind.Session when link.SessionId is { } id:
                Navigate(() =>
                {
                    Switch(PilotPage.Sessions, _show);
                    ShowOnly(node);
                    Sessions.Transcript.Close();
                    if (!Sessions.Holds(l => l.Row.Id == id))
                    {
                        // An ended session is in the history an in-play feed starts without: ask for it; the pending selection waits for it.
                        OnNeedHistory?.Invoke();
                    }
                    Sessions.SelectFirst(l => l.Row.Id == id && (node is null || l.Node?.Key == node.Key || (l.Node is null && node.Here)));
                });
                return null;
            default:
                if (node is not null)
                {
                    ShowOnly(node);
                }
                return OpenCardLink(link);
        }
    }

    // A link's node, shown on its own; none leaves the window's pick as it is.
    private void ShowOnly(NodeMark? node)
    {
        if (node is not null)
        {
            Nodes.ShowAll();
            Nodes.Toggle(node.Key);
        }
    }

    /// <summary>
    /// What the render thread hands the off-thread part of a file link's click (PIL1860, <see cref="FileOpening"/>): the file, the node whose chat it was
    /// read in when that node is on another machine, and the distinct repo checkouts of this window's own node's flights (the nodes' flights this window
    /// shows with no other node's mark), which a relative path is looked for in.
    /// </summary>
    internal FileRequest FileRequest(FileRef file) => new(file, Chat.Node is { Here: false } other ? other.Name : _ownMachine ? null : Nodes.Choices.FirstOrDefault(c => c.Here)?.Name ?? "another node",
        [.. (_flightsNow?.Lines ?? []).Where(l => l.Node is null || l.Node.Here).Select(l => l.Row.RepoPath).Where(p => p.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)]);

    // The flights as the last frame (or the events' look) was given them, whatever page is shown: a click in the chat does not wait for a visit to Flights.
    private FlightsScreen? _flightsNow;

    /// <summary>
    /// Opens a card link read in the chat: a link naming no node is the chat's own node's card, so in another node's chat it is opened with that node's
    /// name (card ids are counted per node). Any other link is as <see cref="OpenLink"/>.
    /// </summary>
    internal string? OpenChatLink(PilotLink link) =>
        link is { Node: null, Kind: PilotLinkKind.Card, CardId: not null } && Chat.Node is { Here: false } other ? OpenLink(link with { Node = other.Name }) : OpenLink(link);

    // Whether the window's own node runs on this machine, as LinkAway was told: the paths it names are here then.
    private bool _ownMachine = true;

    /// <summary>
    /// Gives every page its ways out of the app, the same ones in the window and in the terminal: a link opens in the browser when it is a web address, and a file or a folder in the program it belongs to
    /// when the window's own node names it (<see cref="SystemOpen"/>). What did not open is said in a toast.
    /// </summary>
    /// <param name="ownMachine">Whether the window's own node runs on this machine. In a window on one that does not (<c>--node</c>) every path is on the other machine, so none is offered.</param>
    /// <param name="off">Runs the opening off the render thread, as a browser can take seconds to start, and draws a frame after it; the text says what it is.</param>
    /// <param name="opened">Told what the Flights page opened: the terminal says it there, as what opened may stand behind it.</param>
    /// <param name="start">As in <see cref="SystemOpen.Link"/>.</param>
    public void LinkAway(bool ownMachine, Action<Action, string> off, Action<string>? opened = null, Func<string, bool>? start = null)
    {
        void Open(Func<OpenMissed?> open, string what, Action<string>? done) => off(() =>
        {
            if (open() is { } missed)
            {
                _missed.Enqueue(missed);
            }
            else
            {
                done?.Invoke(what);
            }
        }, $"open {what}");
        Action<string> Link(Action<string>? done) => link => Open(() => SystemOpen.Link(link, start), link, done);
        Action<OwnPath>? Path(Action<string>? done) => ownMachine ? path => Open(() => SystemOpen.Path(path, start), path.Path, done) : null;

        _ownMachine = ownMachine;
        Cards.OnOpen = Ideas.OnOpen = PullRequests.OnOpen = Sessions.OnOpen = Jobs.OnOpen = Repos.OnOpen = Settings.OnOpen = Chat.OpenLink = Designs.Chat.OpenLink = Link(null);
        Sessions.OnOpenPath = Jobs.OnOpenPath = Repos.OnOpenPath = Settings.OnOpenPath = Path(null);
        (Flights.OnOpen, Flights.OnOpenPath) = (Link(opened), Path(opened));
    }

    // What did not open, said by the work off the render thread, to be posted as a toast on it at the next frame's look (the toasts are not thread-safe).
    private readonly System.Collections.Concurrent.ConcurrentQueue<OpenMissed> _missed = new();

    /// <summary>Says <paramref name="said"/> of a file in a toast, as a missed link is said; callable from any thread, posted at the next <see cref="ObserveEvents"/>.</summary>
    internal void SayFile(string said) => _missed.Enqueue(new OpenMissed(FileOpening.Title, said));

    private void PostMissed(DateTimeOffset now)
    {
        while (_missed.TryDequeue(out var missed))
        {
            Notifications.Open = false;
            Notifications.PostEvent(new PilotEvent(PilotEventKind.FileLinkMissed, "file", missed.Title, missed.Said, NotificationSeverity.Warn, null), null, now);
        }
    }

    /// <summary>
    /// Says in the panel, at once, that the node a card link names does not hold its card (PIL1716). The node's own words are CLI advice (flags this window
    /// has none of), so the window says what happened and what to do in its own.
    /// </summary>
    public string SayCardRefused(string id) =>
        LinkMissed(id, "That card is not here", $"The node does not hold card {id}. It may be on another node: open the link in that node's window, or look under Handled.");

    private string LinkMissed(string id, string title, string said)
    {
        Notifications.Open = false;
        Notifications.PostEvent(new PilotEvent(PilotEventKind.CardLinkMissed, id, title, said, NotificationSeverity.Warn, null), null, Clock?.Invoke() ?? DateTimeOffset.UtcNow);
        return said;
    }

    /// <summary>Whether <see cref="Back"/> has a place to return to.</summary>
    public bool CanGoBack => _history.CanGoBack;

    /// <summary>Whether <see cref="Forward"/> has a place to return to.</summary>
    public bool CanGoForward => _history.CanGoForward;

    /// <summary>
    /// Returns to the place before the last move: its page (through the host's own switch where it keeps the page), the nodes
    /// it showed, its selection, and its open transcript or flight page. False, and nothing done, with no place before.
    /// </summary>
    public bool Back()
    {
        if (!_history.Back(Capture(), out var place))
        {
            return false;
        }
        Restore(place);
        return true;
    }

    /// <summary>Returns to the place <see cref="Back"/> left, until a new move forgets it.</summary>
    public bool Forward()
    {
        if (!_history.Forward(Capture(), out var place))
        {
            return false;
        }
        Restore(place);
        return true;
    }

    /// <summary>The Settings page's Enter or Space on the heading its arrows lit, ahead of the router in the window and in pilot-tui alike; false on every other page.</summary>
    internal bool HandleSettingsGroupKey(InputEvent evt) => Page == PilotPage.Settings && Settings.HandleGroupKey(evt, overlayOpen: More.Menu.IsOpen);

    /// <summary>
    /// The window's own keys and buttons, ahead of what is painted and of a focused field: Alt+Left and the mouse's back
    /// button go <see cref="Back"/>, Alt+Right and its forward button go <see cref="Forward"/>. The button acts as it goes down;
    /// its release is taken with it. False for anything else.
    /// </summary>
    public bool HandleInput(InputEvent evt)
    {
        // A drag in flight takes Escape first: the router calls it off. The chrome's own Escape takers (the attachment viewer, the Settings search,
        // the chat's Stop, the For you bar's collapse) would otherwise see the key before it, and the pointer crossing the bar's strip mid-drag can open the bar.
        // Known limit: a held Escape repeats after the cancel, and once the drag is cleared this guard stands aside, so the repeat can reach a chrome taker
        // (the bar's collapse) before the router could swallow it. A tap is fine.
        if (evt is InputEvent.KeyDown { Key: InputKey.Escape } && (Flights.Dragging is not null || Ideas.Dragging is not null))
        {
            return false;
        }

        // A press on the rail's bell opens the Notifications page, and a press on a toast opens what it is about, ahead of the page beneath.
        if (evt is InputEvent.MouseDown { Button: MouseButton.Left } down && Gallery.Viewing is null && PressNotification(NotificationsLayer.HitTest(down.X, down.Y)))
        {
            return true;
        }

        // The open attachment viewer is shut by Escape wherever the page is, ahead of the page's own keys.
        if (evt is InputEvent.KeyDown { Key: InputKey.Escape } && Gallery.HandleKey(InputKey.Escape))
        {
            return true;
        }

        // The For you bar's hover (#1421): the pointer on the strip or the open bar is told to the host, which opens and closes the bar on its delays.
        if (evt is InputEvent.MouseMove hover)
        {
            Cards.PointerMoved(hover.X, hover.Y);
            Notifications.PointerOver(OverBarOrStrip(hover.X, hover.Y), Clock?.Invoke() ?? DateTimeOffset.UtcNow);
        }
        else if (evt is InputEvent.PointerLeft)
        {
            Pointer = null;
            Notifications.Pointer = null;
            Notifications.PointerOver(false, Clock?.Invoke() ?? DateTimeOffset.UtcNow);
        }

        // The Settings search box: Ctrl+F focuses it, Escape clears it while it has the keyboard (which the router would not hand to the page), or while
        // nothing else would take the Escape: another field being edited, or the rail's open More menu, keeps it.
        if (Page == PilotPage.Settings && Settings.HandleSearchKey(evt, overlayOpen: More.Menu.IsOpen))
        {
            return true;
        }

        if (HandleSettingsGroupKey(evt))
        {
            return true;
        }

        // Esc in the chat's box while a turn runs stops the turn, ahead of the bar's Esc (#1848); with no turn running it is not taken.
        if (evt is InputEvent.KeyDown { Key: InputKey.Escape } && Chat.HandleStop(evt))
        {
            return true;
        }

        // Esc collapses a bar standing over the page when nothing else takes it: no field of the bar holds the keyboard, no menu it opened is up.
        // A docked or collapsed bar leaves the key to the page. The page comes first: a layer it has open (the Sessions transcript, a detail) is
        // closed by Esc before the bar is, and only an Esc the page does not take collapses the bar.
        if (evt is InputEvent.KeyDown { Key: InputKey.Escape } && Notifications.State == BarStates.Over && Cards.Ui.Focus.Current is null && !BarHeld() && !More.Menu.IsOpen)
        {
            if (PageWidget.HandleInput(evt))
            {
                return true;
            }
            if (Notifications.Escape())
            {
                return true;
            }
        }

        // Shift+Enter in the chat's box is a new line: ahead of the router, which would take the Enter as a send.
        if (evt is InputEvent.KeyDown { Key: InputKey.Enter } && Chat.HandleNewLine(evt))
        {
            return true;
        }

        // The wheel over the Flights map pans it ahead of the router (#747): a window shorter than the page's floor lays the page out in a scroll,
        // and the router would give that scroll the wheel, so the map never panned there. Anything painted after the page keeps its wheel.
        if (Page == PilotPage.Flights && evt is InputEvent.Scroll wheel && !DrawnAfterPage(wheel.X, wheel.Y) && Flights.TakesMapWheel(wheel))
        {
            return true;
        }

        // The map's layer menu notes where the pointer is (over it, it holds itself opaque); the move goes on to the router.
        if (evt is InputEvent.MouseMove move && Page == PilotPage.Flights)
        {
            // A point covered by something painted after the page (a toast, the bar) is not over the map: its menu and rows see the pointer leave.
            if (DrawnAfterPage(move.X, move.Y))
            {
                Flights.NotePointer(float.NegativeInfinity, float.NegativeInfinity);
            }
            else
            {
                Flights.NotePointer(move.X, move.Y);
            }
        }

        // The Flights map's own zoom and pan: a pinch, a middle or Space drag, and Ctrl+0 / Ctrl+1 (the Ideas and Home chords,
        // which the map has only while it is shown), ahead of the router and of the page chords.
        // A press on anything painted after the page (the For you bar's strip, a toast, the open bar, the rail's open More menu) belongs to it,
        // not to the map beneath: one rule, CoveredAfterPage, so a new overlay needs no new line. A pan already in flight still gets its moves and release.
        // A plain left press also counts the open bar's press-outside layer (the router collapses the bar with it); a middle or Space press looks through it, so a pan still starts.
        var covered = evt is InputEvent.MouseDown down2
            && (down2.Button == MouseButton.Left && !Flights.SpaceHeld ? CoveredAfterPage(down2.X, down2.Y) : DrawnAfterPage(down2.X, down2.Y));
        if (Page == PilotPage.Flights
            && !covered
            && (Flights.HandleMapPointer(evt) || evt is InputEvent.KeyDown { Key: InputKey.D0 or InputKey.D1, Modifiers: InputModifier.Ctrl } chord && Flights.HandleMapKey(chord)))
        {
            return true;
        }

        // Back and Forward are DIR.Lib's one rule: Alt+Left/Right, the mouse buttons, and the release a button's press already answered.
        switch (NavigationInput.Classify(evt))
        {
            case NavigationCommand.Back:
                Back();
                return true;
            case NavigationCommand.Forward:
                Forward();
                return true;
            case NavigationCommand.Swallow:
                return true;
            default:
                // The text selection of the page or the cards panel (a drag over its text, Ctrl+C, a right-click on it), ahead of the router.
                return HandleSelection(evt);
        }
    }

    // The window as last rendered, so the open bar's column can be told from the page.
    private RectF32 _window;

    /// <summary>Whether the pointer at a point is over the edge strip or the open bar (its column at the window's right edge, header included); never while the attachment viewer is open.</summary>
    private bool OverBarOrStrip(float x, float y)
    {
        if (Gallery.Viewing is not null)
        {
            return false;
        }
        if (NotificationsLayer.HitTest(x, y) is HitResult.ButtonHit { Action: NotificationsHost.HandleAction })
        {
            return true;
        }
        return ShowsCards && CardsBounds is { } bar && x >= bar.X && x < _window.X + _window.Width && y >= _window.Y && y < _window.Y + _window.Height;
    }

    /// <summary>Whether something of the bar holds it: a field of the cards panel has the keyboard, or a menu the bar opened is up.</summary>
    private bool BarHeld() => Cards.Links.MenuItems.Count > 0 || Cards.Ui.Focus.Current is { } field && Cards.HoldsField(field);

    /// <summary>
    /// Whether a point is covered by a widget painted after the page (every widget of <see cref="PageWidgets"/> listed after it, and the rail's More
    /// while its menu is open), read from the regions each registered. Every region counts, the open bar's press-outside layer
    /// (<see cref="NotificationsHost.OutsideAction"/>, which spans the page) included; <see cref="DrawnAfterPage"/> leaves that layer out.
    /// </summary>
    internal bool CoveredAfterPage(float x, float y) => CoveredAfter(PageViewOf(Page), x, y);

    /// <summary>As <see cref="CoveredAfterPage"/>, but the open bar's press-outside layer, which spans the page, is looked through: only what is drawn counts.</summary>
    internal bool DrawnAfterPage(float x, float y) => CoveredAfter(PageViewOf(Page), x, y, includeOutsideLayer: false);

    // Reused by every CoveredAfter call (a MouseMove asks each frame); the input thread is the only caller.
    private readonly List<ClickableRegion> _coverRegions = [];

    /// <summary>Whether a point is covered by a widget painted after <paramref name="target"/> (the page, or the cards panel, which is itself above the page).</summary>
    private bool CoveredAfter(IPixelWidget target, float x, float y, bool includeOutsideLayer = true)
    {
        // Plain loops over the page's list, no LINQ iterators: a MouseMove asks this every frame.
        var widgets = PageWidgets;
        var start = widgets.Count;
        for (var i = 0; i < widgets.Count; i++)
        {
            if (ReferenceEquals(widgets[i], target))
            {
                start = i + 1;
                break;
            }
        }
        for (var i = start; i < widgets.Count; i++)
        {
            if (Covers(widgets[i], x, y, includeOutsideLayer))
            {
                return true;
            }
        }
        return More.Menu.IsOpen && Covers(More, x, y, includeOutsideLayer) || Gallery.Viewing is not null && Covers(Viewer, x, y, includeOutsideLayer);
    }

    // Whether one widget's painted regions hold the point; the open bar's press-outside layer counts only with includeOutsideLayer.
    private bool Covers(IPixelWidget widget, float x, float y, bool includeOutsideLayer)
    {
        var regions = _coverRegions;
        regions.Clear();
        widget.CollectPaintedRegions(regions);
        foreach (var r in regions)
        {
            if ((includeOutsideLayer || r is not { Result: HitResult.ButtonHit { Action: NotificationsHost.OutsideAction } }) && x >= r.X && x < r.X + r.Width && y >= r.Y && y < r.Y + r.Height)
            {
                return true;
            }
        }
        return false;
    }

    // The selection input goes to the widget under the pointer: the page or the cards panel beside it. A drag stays with the widget
    // it began in, and a key goes to the one that holds a selection. The widget a press lands in is the only one that keeps its
    // selection through it.
    private bool HandleSelection(InputEvent evt)
    {
        var page = PageViewOf(Page);
        PilotWidgetBase<TSurface>? panel = ShowsCards && CardsBounds is not null ? Cards : null;
        if (panel is null)
        {
            // The panel is gone (closed, or no room): its text is not there to keep selected.
            Cards.CancelSelection();
        }
        PilotWidgetBase<TSurface> target = page;
        if (panel is not null)
        {
            if (page.Selection.Dragging || page.Selection.Pending)
            {
                target = page;
            }
            else if (panel.Selection.Dragging || panel.Selection.Pending)
            {
                target = panel;
            }
            else if (PointerOf(evt) is var (px, py))
            {
                target = CardsBounds is { } cardsBounds && Over(cardsBounds, px, py) ? panel : page;
            }
            else if (!page.Selection.HasSelection && panel.Selection.HasSelection)
            {
                target = panel;
            }
        }
        // A press on a point covered by a widget painted after the target (a toast, the edge strip, the open bar over the page) is that widget's,
        // not a selection's: none begins and the router gives it the press. A drag or release of a selection already begun is unchanged.
        if (evt is InputEvent.MouseDown { Button: MouseButton.Left } pressed && CoveredAfter(target, pressed.X, pressed.Y, includeOutsideLayer: false))
        {
            return false;
        }
        if (evt is InputEvent.MouseDown { Button: MouseButton.Left })
        {
            // A press in one lets go of the other's selection: only one thing on the screen is selected.
            (target == page ? panel : page)?.ClearSelection();
        }
        return target.HandleSelection(evt);

        static (float, float)? PointerOf(InputEvent e) => e switch
        {
            InputEvent.MouseMove m => (m.X, m.Y),
            InputEvent.MouseDown d => (d.X, d.Y),
            InputEvent.MouseUp u => (u.X, u.Y),
            _ => null,
        };

        static bool Over(RectF32 r, float x, float y) => x >= r.X && x < r.X + r.Width && y >= r.Y && y < r.Y + r.Height;
    }

    // Runs a move and records the place it left, unless it led nowhere new. Moves nest (a link's page switch is one too): the outer one records.
    private void Navigate(Action move)
    {
        if (_moving > 0)
        {
            move();
            return;
        }
        var before = Capture();
        _moving++;
        try
        {
            move();
        }
        finally
        {
            _moving--;
        }
        if (!before.SameAs(Capture()))
        {
            _history.Push(before);
        }
    }

    // A view is about to open something from inside its page: the place being left, unless the chrome is the one opening it.
    private void RecordOpening()
    {
        if (_moving == 0)
        {
            _history.Push(Capture());
        }
    }

    private NavPlace Capture()
    {
        SelectionPlace? selection = Page switch
        {
            PilotPage.Sessions => new(SessionsView<TSurface>.ListId, Sessions.Selected, Sessions.ListCursor.RowCount, Sessions.SelectedId),
            PilotPage.Flights => Selection(FlightsView<TSurface>.ListId, Flights),
            PilotPage.Jobs => Selection(JobsView<TSurface>.ListId, Jobs),
            PilotPage.Fleet => Selection(FleetView<TSurface>.ListId, Fleet),
            PilotPage.Repos => Selection(ReposView<TSurface>.ListId, Repos),
            PilotPage.PullRequests => Selection(PullRequestsView<TSurface>.ListId, PullRequests),
            _ => null,
        };
        var transcript = Sessions.Transcript;
        return new NavPlace(Page, [.. Nodes.Picked.Order(StringComparer.Ordinal)], selection,
            transcript.Line is { } line ? new TranscriptPlace(line, transcript.At, transcript.Agent) : null, Flights.OpenCode);

        static SelectionPlace Selection(string listId, PixelWidgetBase<TSurface> view) => new(listId, view.ListCursor.Index, view.ListCursor.RowCount, null);
    }

    // Puts the window back as the place had it, without a record of its own.
    private void Restore(NavPlace place)
    {
        _moving++;
        try
        {
            Nodes.Restore(place.Picked);
            Switch(place.Page, _show);
            if (place.Transcript is { } transcript)
            {
                Sessions.Transcript.Open(transcript.Line, transcript.At, transcript.Agent);
            }
            else
            {
                Sessions.Transcript.Close();
            }
            if (place.FlightCode is { } code)
            {
                Flights.OpenDetail(code);
            }
            else
            {
                Flights.CloseDetail();
            }
            if (place.Selection is { } selection)
            {
                if (selection.Key is { } key)
                {
                    Sessions.SelectFirst(l => l.Key == key);
                }
                else
                {
                    ViewOf(place.Page)?.ListCursor.Open(selection.ListId, selection.Index, selection.Rows ?? 0);
                }
            }
        }
        finally
        {
            _moving--;
        }
    }

    private PixelWidgetBase<TSurface>? ViewOf(PilotPage page) => page switch
    {
        PilotPage.Flights => Flights,
        PilotPage.Jobs => Jobs,
        PilotPage.Fleet => Fleet,
        PilotPage.Repos => Repos,
        PilotPage.PullRequests => PullRequests,
        _ => null,
    };

    /// <summary>
    /// Gives a card about a leg <b>Its transcript</b>: the leg's worker's transcript on the Sessions page, from the
    /// moment the card was raised. The host says what the node shows now (<paramref name="sessions"/>,
    /// <paramref name="flights"/>) and, where it keeps the page itself, how to show one (<paramref name="show"/>).
    /// </summary>
    public void LinkCardTranscripts(Func<SessionsScreen> sessions, Func<FlightsScreen> flights, Action<PilotPage>? show = null, Func<JobsScreen>? jobs = null)
    {
        _show = show ?? _show;
        Cards.TranscriptOf = card => WorkerOf(card, flights(), sessions()) ?? WaitingOf(card, sessions(), Cards.NodeOf(card));
        Cards.OnTranscript = (card, line) => Navigate(() =>
        {
            Switch(PilotPage.Sessions, show);
            OpenTranscript(line, card.At);
        });
        // A card about a leg: its name opens the flight's page, scrolled to that leg.
        Cards.OnLeg = (code, leg) => Navigate(() =>
        {
            Switch(PilotPage.Flights, show);
            Flights.OpenDetail(code, leg);
        });
        // A waiting session's card: Open shows its row on the Sessions page, selected, with no transcript over it.
        Cards.OnOpenSession = (_, line) => Navigate(() =>
        {
            Switch(PilotPage.Sessions, show);
            Sessions.Transcript.Close();
            Sessions.SelectFirst(l => l.Row.Id == line.Row.Id && Equals(l.Node, line.Node));
        });
        // Home's chips open the thing's own page: a flight its page, a session its transcript, a job its row.
        Home.OnFlight = flight => Navigate(() =>
        {
            Switch(PilotPage.Flights, show);
            Flights.OpenDetail(flight.Code);
        });
        // A failed move's Retry move is the Flights page's action, run by the same handler and said in the same line, whichever page it is pressed on.
        Home.OnAction = action => Flights.OnAction?.Invoke(action) ?? Task.FromResult<string?>("this window has no node to ask");
        Home.Presses = Flights.Presses;
        Home.Say = Flights.Say;
        Home.CanSteer = node => Flights.CanCommand && (Flights.CanSteer?.Invoke(node) ?? true);
        Home.Said = () => Flights.Said;
        Home.OnSession = line => Navigate(() =>
        {
            Switch(PilotPage.Sessions, show);
            OpenTranscript(line, line.Row.StartedAt);
        });
        // A flight page's Its transcript: the session working on it, on its own node.
        Flights.OnSession = (row, node) =>
        {
            if (sessions().Lines.FirstOrDefault(l => l.Row.Id == row.Id && l.Node?.Key == node?.Key) is { } line)
            {
                Navigate(() =>
                {
                    Switch(PilotPage.Sessions, show);
                    OpenTranscript(line, line.Row.StartedAt);
                });
            }
        };
        _jobs = jobs;
        Home.OnJob = job => OpenJob(job.Id, job.Node);
        Cards.OnJob = (card, id) => OpenJob(id, Cards.NodeOf(card));
        // A job's Its session: the transcript of the session it wakes, from the moment it was handed over.
        Jobs.OnSession = job =>
        {
            if (sessions().Lines.FirstOrDefault(l => l.Row.Id == job.Owner) is { } line)
            {
                Navigate(() =>
                {
                    Switch(PilotPage.Sessions, show);
                    OpenTranscript(line, job.QueuedAt ?? job.StartedAt);
                });
            }
        };
    }

    /// <summary>
    /// Gives the Repos page its links: a worktree's flight opens on the Flights page, its session's transcript on the Sessions
    /// page. <paramref name="show"/> switches the page where the host keeps it itself.
    /// </summary>
    public void LinkRepos(Action<PilotPage>? show = null)
    {
        _show = show ?? _show;
        Repos.OnFlight = worktree => Navigate(() =>
        {
            Switch(PilotPage.Flights, show);
            if (worktree.FlightCode is { } code)
            {
                Flights.OpenDetail(code);
            }
        });
        Repos.OnFlightCode = code => Navigate(() =>
        {
            Switch(PilotPage.Flights, show);
            Flights.OpenDetail(code);
        });
        Repos.OnSession = line => Navigate(() =>
        {
            Switch(PilotPage.Sessions, show);
            OpenTranscript(line, null);
        });
    }

    /// <summary>
    /// Gives the Pull requests page its link: a flight's chip opens the flight's page on the Flights page.
    /// <paramref name="show"/> switches the page where the host keeps it itself.
    /// </summary>
    public void LinkPullRequests(Action<PilotPage>? show = null)
    {
        _show = show ?? _show;
        PullRequests.OnFlight = pr => Navigate(() =>
        {
            Switch(PilotPage.Flights, show);
            if (pr.Flight is { } code)
            {
                Flights.OpenDetail(code);
            }
        });
    }

    // The one card is lit, not its flight (#1484): the flight's focus is what a page sets. A collapsed bar opens as the overlay.
    private void ShowCard(CardRow card)
    {
        Cards.Linked = _cardsNow.KeyOf(card);
        Notifications.OpenForLink();
        Cards.Highlight(card.Id, Clock?.Invoke() ?? DateTimeOffset.UtcNow);
    }

    // The press to the card a waiting session is answered on (#2243): its ask's, else its waiting card or its leg's; null while it has none.
    private Action? CardOfWaiting(SessionLine line)
    {
        var asks = $"{Verbs.SessionTargetPrefix}{line.Row.Id}/ask/";
        var card = _cardsNow.Open.FirstOrDefault(c => c.Kind == CardKinds.SessionAsk && c.Subject.StartsWith(asks, StringComparison.Ordinal) && Equals(Cards.NodeOf(c), line.Node))
            ?? _cardsNow.Open.FirstOrDefault(c => c.Kind is CardKinds.SessionWaiting or WorkerWaitingKind
                && Cards.TranscriptOf?.Invoke(c) is { } about && about.Row.Id == line.Row.Id && Equals(about.Node, line.Node));
        return card is null ? null : () => ShowCard(card);
    }

    // The node's kind for a leg's worker that waits (LegWatch.Waiting).
    private const string WorkerWaitingKind = "worker-waiting";

    // A jump to a session shows its row whatever In play says, the page naming it as outside In play, until the user moves off it.
    private void OpenTranscript(SessionLine line, DateTimeOffset? at)
    {
        Sessions.Pin(line);
        Sessions.Transcript.Open(line, at);
    }

    /// <summary>
    /// Gives the Fleet page's "N waiting on you" its link: the Sessions page, filtered to that node alone, the first session
    /// waiting on you selected and at the head of the list. Also gives the panel's line for a node out of reach (<see cref="CardsView{TSurface}.OnFleet"/>)
    /// its link: that node's row on this page, selected. <paramref name="show"/> switches the page where the host keeps it itself.
    /// </summary>
    public void LinkFleet(Action<PilotPage>? show = null)
    {
        _show = show ?? _show;
        Fleet.OnWaiting = line => Navigate(() =>
        {
            Switch(PilotPage.Sessions, show);
            Nodes.ShowAll();
            Nodes.Toggle(line.Where);
            Sessions.Transcript.Close();
            // A node's rows are unmarked while it is the only one there is; otherwise marked with the key the pick is.
            Sessions.SelectFirst(l => l.Row.State == SessionState.Waiting && (l.Node is null ? line.Here : l.Node.Key == line.Where));
        });
        // The panel's line for a node out of reach: its row on this page, selected, among all the nodes (a pick of others would hide it).
        Cards.OnFleet = node => Navigate(() =>
        {
            Switch(PilotPage.Fleet, show);
            // A row was asked for, and a pairing that is open stands in the rows' place: it goes on, with its line above them.
            Pairing.Close();
            Nodes.ShowAll();
            Fleet.SelectNode(node.Where);
        });
    }

    /// <summary>The session of the worker of the leg <paramref name="card"/> is about (its subject <c>flight/&lt;code&gt;/&lt;leg&gt;</c>), or null.</summary>
    internal static SessionLine? WorkerOf(CardRow card, FlightsScreen flights, SessionsScreen sessions)
    {
        if (!card.Subject.StartsWith(Verbs.FlightTargetPrefix, StringComparison.Ordinal)
            || card.Subject[Verbs.FlightTargetPrefix.Length..].Split('/') is not [var code, var leg])
        {
            return null;
        }
        var worker = flights.Lines.FirstOrDefault(f => f.Code == code)?.LegRows.FirstOrDefault(l => l.Name == leg)?.Worker;
        return worker is null ? null : sessions.Lines.FirstOrDefault(l => string.Equals(l.Name, worker, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Keeps the widths the user drags the list pages' columns to, the Night switch and the Pull requests page's folds, in <paramref name="file"/>: the pages
    /// start from what it holds, and <paramref name="redraw"/> is asked for a frame as a drag moves a divider.
    /// </summary>
    public void KeepColumnWidths(GuiSettingsFile file, Action redraw)
    {
        // Each under its own page's name: that is the key the file keeps its widths by.
        foreach (var table in new[] { Sessions.Table, Jobs.Table, Flights.Table, Fleet.Table, Repos.Table, PullRequests.Table })
        {
            file.Attach(table);
            table.Changed += redraw;
        }
        file.Attach(PullRequests);
        file.Attach(Settings);
        file.Attach(Designs);
        Designs.TargetChanged += redraw;
        file.Attach(Night);
        Night.Changed += _ => redraw();
        // The map's layers, kept in the same file and asking for a frame when one is toggled.
        file.Attach(Flights.MapLayers);
        Flights.MapLayers.Changed += redraw;
    }

    /// <summary>The session a waiting-session <paramref name="card"/> (subject <c>session/&lt;id&gt;</c>) is about on <paramref name="node"/>, whose ids are its own, or null.</summary>
    internal static SessionLine? WaitingOf(CardRow card, SessionsScreen sessions, NodeMark? node) =>
        card.Kind == CardKinds.SessionWaiting && card.Subject.StartsWith(Verbs.SessionTargetPrefix, StringComparison.Ordinal)
            ? sessions.Lines.FirstOrDefault(l => l.Row.Id == card.Subject[Verbs.SessionTargetPrefix.Length..] && Equals(l.Node, node))
            : null;

    private float _displayScale = 1f;
    private float _textScale = 1f;

    /// <summary>The display's own scale (what the window reports). The views lay out with <see cref="LayoutScale"/>, which folds in <see cref="TextScale"/>.</summary>
    public float DpiScale
    {
        get => _displayScale;
        set
        {
            _displayScale = value;
            ApplyLayoutScale();
        }
    }

    /// <summary>
    /// Windows Accessibility > Text size as a factor (1 = 100%, clamped 1 to 2.25), entered here once (PIL1743). It is folded into
    /// <see cref="LayoutScale"/>, so every font size, row height and button height grows with the text in one step and cannot clip;
    /// nothing else multiplies by it, so it is never applied twice with <see cref="DpiScale"/>.
    /// </summary>
    public float TextScale
    {
        get => _textScale;
        set
        {
            _textScale = float.IsFinite(value) ? Math.Clamp(value, MinTextScale, MaxTextScale) : 1f;
            ApplyLayoutScale();
        }
    }

    public const float MinTextScale = 1f, MaxTextScale = 2.25f;

    /// <summary>The scale every view lays out with: the display scale times the text scale.</summary>
    public float LayoutScale => _displayScale * _textScale;

    private void ApplyLayoutScale()
    {
        var value = LayoutScale;
        {
            Sessions.DpiScale = value;
            Home.DpiScale = value;
            Flights.DpiScale = value;
            Repos.DpiScale = value;
            PullRequests.DpiScale = value;
            Jobs.DpiScale = value;
            Fleet.DpiScale = value;
            Settings.DpiScale = value;
            Cards.DpiScale = value;
            Chat.DpiScale = value;
            Ideas.DpiScale = value;
            Spend.DpiScale = value;
            NotificationsPage.DpiScale = value;
            Designs.DpiScale = value;
            Tooltips.DpiScale = value;
            NotificationsLayer.DpiScale = value;
            Rail.DpiScale = value;
            More.DpiScale = value;
            Viewer.DpiScale = value;
            Nav.DpiScale = value;
        }
    }

    public string FontPath
    {
        get => Sessions.FontPath;
        set
        {
            Sessions.FontPath = value;
            Home.FontPath = value;
            Flights.FontPath = value;
            Repos.FontPath = value;
            PullRequests.FontPath = value;
            Jobs.FontPath = value;
            Fleet.FontPath = value;
            Settings.FontPath = value;
            Cards.FontPath = value;
            Chat.FontPath = value;
            Ideas.FontPath = value;
            Spend.FontPath = value;
            NotificationsPage.FontPath = value;
            Designs.FontPath = value;
            Tooltips.FontPath = value;
            NotificationsLayer.FontPath = value;
            Rail.FontPath = value;
            More.FontPath = value;
            Viewer.FontPath = value;
            Nav.FontPath = value;
            // The rail's glyphs are emoji, which the UI face lacks: the platform's colour emoji face draws them
            // (Segoe UI Emoji, Noto Color Emoji), or none, and the rail falls back to the UI face.
            var emoji = FontResolver.ResolveEmojiFont();
            _emojiFont = emoji.Length > 0 ? emoji : null;
            ApplyEmojiFont();
        }
    }

    private string? _emojiFont;

    /// <summary>
    /// Fits the chrome's fixed words, which every page's first frame would otherwise fit as part of the rail's 30 ms (PIL1443): the rail's glyphs in the
    /// emoji face, the header's switches, the play choices and the panel's heading. The renderer keeps what it measured by face, size and text, so the first
    /// frame finds each one. Called by the host once the font and the scale are set, before the first frame, on the thread that draws (a measure waits on
    /// nothing); a word that changes with the data (a count, a page's name) is not here.
    /// </summary>
    public void MeasureFixedWords()
    {
        var glyphSize = Rail.Scale.ToSurface(RailIconSize);
        var emoji = _emojiFont ?? FontPath;
        foreach (var (_, icon, _, _, _) in Pages)
        {
            _renderer.MeasureText(icon, emoji, glyphSize);
            // A glyph with a text presentation (the aeroplane) is drawn in the UI face, not the emoji one.
            _renderer.MeasureText(icon, FontPath, glyphSize);
        }
        foreach (var glyph in new[] { JobFailedGlyph, "\U0001F4A1" })
        {
            _renderer.MeasureText(glyph, emoji, glyphSize);
        }
        var small = Rail.Scale.ToSurface(12f);
        foreach (var word in new[] { NightSwitch.Label, AutopilotSwitch.Label, "?", PlayChoices.Label(PlayChoice.InPlay), PlayChoices.Label(PlayChoice.Planned), PlayChoices.Label(PlayChoice.Everything), "Planned 0" })
        {
            _renderer.MeasureText(word, FontPath, small);
        }
        _renderer.MeasureText("Nothing waits on you", FontPath, Rail.Scale.ToSurface(16f));
    }

    /// <summary>
    /// The colour emoji face for every view the chrome holds: the rail's glyphs, the count icons of the Flights and Background tasks headers, a landed
    /// card's 🛬, a node's 🔧 and the ? card's marks. It is the same in both palettes: a colour glyph is recoloured at night into the night reds
    /// (the night UiPalette's <see cref="UiPalette.ColorGlyphTint"/>, handed to the renderer by <see cref="Palette.Use{T}(NightSwitch?, Renderer{T})"/>), not left out.
    /// </summary>
    private void ApplyEmojiFont()
    {
        var emoji = _emojiFont;
        Rail.EmojiFontPath = emoji;
        Tooltips.EmojiFontPath = NotificationsLayer.EmojiFontPath = Viewer.EmojiFontPath = Nav.EmojiFontPath = emoji;
        Cards.EmojiFontPath = emoji;
        Sessions.EmojiFontPath = Home.EmojiFontPath = Flights.EmojiFontPath = Repos.EmojiFontPath = PullRequests.EmojiFontPath = emoji;
        Jobs.EmojiFontPath = Fleet.EmojiFontPath = Settings.EmojiFontPath = Chat.EmojiFontPath = Ideas.EmojiFontPath = emoji;
        Spend.EmojiFontPath = NotificationsPage.EmojiFontPath = Designs.EmojiFontPath = More.EmojiFontPath = emoji;
        // Every widget but the rail derives from PilotWidgetBase, whose FontPath and EmojiFontPath setters keep the one fallback resolver (PIL1966);
        // the rail is DIR.Lib's TabBar, which has no such setters, so it takes the same resolver here.
        Rail.FontFallback = WindowFonts.Resolver(FontPath, emoji);
        if (FallbackOff)
        {
            Rail.FontFallback = null;
            Flights.FontFallback = null;
        }
    }

    /// <summary>
    /// A seam for the frame cost test (PIL1966): leaves the fallback resolver off the rail and the Flights page on every frame, since each
    /// <c>Render</c> applies it again, so a chrome can be timed without it. The window never sets it.
    /// </summary>
    internal bool FallbackOff { get; set; }

    /// <summary>The pointer, so the rail resolves its own hover.</summary>
    public (float X, float Y)? Pointer { get; set; }

    /// <summary>The Designs screen with the snapshot's ideas (PIL1152), so the page lists the ones waiting for a design; one that already carries its ideas is kept.</summary>
    internal static DesignsScreen WithIdeas(DesignsScreen designs, IdeasScreen? ideas) =>
        designs.Ideas is null && ideas is not null
            ? designs with { Ideas = [.. ideas.Ideas], Flights = designs.Flights ?? ideas.Flights, Milestones = designs.Milestones ?? ideas.Milestones, Repos = designs.Repos ?? ideas.Repos }
            : designs;

    public void Render(SessionsScreen screen, RectF32 bounds) => Render(screen, null, bounds);

    public void Render(SessionsScreen screen, FlightsScreen? flights, RectF32 bounds) => Render(screen, flights, null, bounds);

    /// <param name="flights">The Flights page's screen; null shows it empty, as a snapshot file without flights is.</param>
    /// <param name="cards">The cards panel's screen; null draws it empty.</param>
    public void Render(SessionsScreen screen, FlightsScreen? flights, CardsScreen? cards, RectF32 bounds) => Render(screen, flights, cards, null, bounds);

    public void Render(SessionsScreen screen, FlightsScreen? flights, CardsScreen? cards, JobsScreen? jobs, RectF32 bounds) => Render(screen, flights, cards, jobs, null, bounds);

    /// <param name="jobs">The Background tasks page's screen; null shows it empty, as a snapshot file without jobs is.</param>
    /// <param name="fleet">The Fleet page's screen; null shows it empty, as a snapshot file has no fleet.</param>
    public void Render(SessionsScreen screen, FlightsScreen? flights, CardsScreen? cards, JobsScreen? jobs, FleetScreen? fleet, RectF32 bounds) =>
        Render(screen, flights, cards, jobs, fleet, null, bounds);

    /// <param name="repos">The Repos page's screen; null shows it empty, as a snapshot file has no repos.</param>
    /// <param name="machines">Each shown node's machine, for the Home page's blocks; null shows none, as a snapshot file from an older node has none.</param>
    /// <param name="ideas">The Ideas page's screen, and the count on its rail entry; null shows it empty, as a snapshot file without ideas is.</param>
    public void Render(SessionsScreen screen, FlightsScreen? flights, CardsScreen? cards, JobsScreen? jobs, FleetScreen? fleet, ReposScreen? repos, RectF32 bounds, IReadOnlyList<MachineLine>? machines = null, IdeasScreen? ideas = null) =>
        Render(screen, flights, cards, jobs, fleet, repos, null, bounds, machines, ideas);

    /// <param name="pullRequests">The Pull requests page's screen; null shows it as before the node's first read, as a snapshot file without one does.</param>
    /// <param name="spend">The Spend page's screen; null shows it as before the node's first answer, as a snapshot file without spend does.</param>
    public void Render(SessionsScreen screen, FlightsScreen? flights, CardsScreen? cards, JobsScreen? jobs, FleetScreen? fleet, ReposScreen? repos, PullRequestsScreen? pullRequests, RectF32 bounds, IReadOnlyList<MachineLine>? machines = null, IdeasScreen? ideas = null, SpendScreen? spend = null, DesignsScreen? designs = null)
    {
        Palette.Use(Night, _renderer);
        ApplyEmojiFont();
        _window = bounds;
        _flightsNow = flights ?? _flightsNow;
        TextCheck.Window = ((int)MathF.Round(bounds.Width), (int)MathF.Round(bounds.Height));
        _items.Clear();
        // What this frame paints is noted again as it paints (PaintedBoxes): a box not painted now is not one a cause may name.
        Boxes.BeginFrame();
        // The feed's clock: the window's own when one is set (the pages are built only when something changed, so their AsOf can stand still
        // while a toast counts down), else the snapshot's.
        var feedNow = Clock?.Invoke() ?? screen.AsOf;
        _frameNow = feedNow;
        // The feed is brought up to date before the rail is built, so the rail's bell shows this frame's count and ringing state.
        // Every open card is a notification in the bar's feed; its bell counts them and goes amber while one rings.
        Notifications.HeldOpen = BarHeld;
        Cards.ExpireHighlight(feedNow);
        if (jobs is not null)
        {
            SettleAwaitedJob(jobs);
        }
        if (cards is not null)
        {
            _cardsNow = cards;
            FollowPairings(cards);
            if (_awaitingCard is { } awaiting && awaiting.CardId is { } wanted)
            {
                if (cards.Open.Any(c => c.Id == wanted) || cards.Handled.Any(c => c.Id == wanted) || HistoryHere?.Invoke() != false)
                {
                    _awaitingCard = null;
                    OpenCardLink(awaiting);
                }
            }
            Notifications.Sync(cards.Open, c => Cards.NodeOf(c)?.Name, feedNow);
        }
        else
        {
            // No cards screen this frame: a hover deadline still falls due.
            Notifications.Advance(feedNow);
        }
        var tasks = JobsGlyph(jobs, screen.AsOf);
        foreach (var (page, icon, label, shortcut, locked) in Pages)
        {
            var (glyph, said) = page == PilotPage.Jobs ? tasks : page == PilotPage.Ideas ? IdeasGlyph(ideas) : page == PilotPage.Notifications ? NotificationsGlyph(Notifications.Bell) : (icon, null);
            // The rail shows each page's glyph in both palettes; at night the emoji face is recoloured by the frame's tint.
            _items.Add(new TabItem<PilotPage>(label, page)
            {
                Icon = glyph,
                IsEnabled = locked is null,
                // The rail has room for a glyph only, so the name, the chord, what the page's things are doing and a locked
                // page's reason are the tooltip's.
                Tooltip = locked is null ? $"{label}{(said is null ? "" : $": {said}")} ({ChordText(shortcut)})" : $"{label} — {locked}",
                Shortcut = shortcut,
                OnSelect = _select ??= Show,
            });
        }

        if (Pointer is { } pointer)
        {
            Rail.Pointer = pointer;
            Nav.Pointer = pointer;
        }
        Rail.Colors = new TabBarColors
        {
            BarBackground = RailBg,
            InactiveBackground = RailBg,
            HoverBackground = RailHover,
            ActiveBackground = RailActive,
            Separator = Palette.Current.RailSeparator,
            ActiveAccent = Palette.Current.RailAccent,
            ActiveText = Palette.Current.RailActiveText,
            InactiveText = Palette.Current.RailInactiveText,
            CloseMark = Palette.Current.RailClose,
            DisabledText = Palette.Current.RailDisabled,
        };
        // The tab bar takes its icon in pixels; its own scale maps the design size.
        Rail.IconSize = Rail.Scale.ToSurface(RailIconSize);

        // The window as a tree: the rail, the page, and the cards panel, which takes room only when it has something
        // (the sessions table needs the width more than an empty "nothing waits on you"). The engine places them at the
        // window's scale; each is painted into its own leaf.
        Cards.OnChatPage = Page == PilotPage.Chat;
        // An idea's id in a card or a Handled line leads to the idea, or to its flight once planned.
        Cards.IdeaLinks = (ideas ?? IdeasScreen.Empty).LinksIn;
        Cards.KeyContext = new PanelContext(screen, _flightsNow);
        // The bar has a panel when there is something to show (the sessions table needs the width more than an empty "nothing waits on you"),
        // and shows it while it is open; collapsed, the edge strip is all there is.
        // The Notifications page is the whole list, so the open bar over its right side would only repeat it and cover its header.
        var hasPanel = Page != PilotPage.Notifications && (cards is { HasAny: true } || (cards is not null && Cards.CanTell && !Cards.OnChatPage));
        ShowsCards = hasPanel && Notifications.Open;
        // An open design's page stands left of the open bar, so the 420-unit chat is not under it.
        // The open bar covers the strip's column as well as the page's right side, so the page has the bar's width less the strip's to clear.
        Designs.ClearRight = ShowsCards && !Notifications.DockedNow ? CardsView<TSurface>.Width - (Notifications.StripReserved ? NotificationsHost.StripWidth : 0f) : 0f;
        // The page's flight lights its cards in the panel, and the flight's own page offers the merge its card does.
        Flights.Cards = cards is null ? null : VisibleCards(cards);
        // A flight with a PR says where it stands in the chip the Pull requests page has, and a click on it opens that row.
        Flights.PullRequests = pullRequests?.Row;
        Cards.PullRequests = pullRequests?.Row;
        Repos.PullRequests = pullRequests?.Row;
        Cards.Focus = Page switch
        {
            PilotPage.Flights => Flights.FocusCode,
            PilotPage.Sessions => Sessions.FocusFlight,
            PilotPage.PullRequests => PullRequests.FocusFlight,
            _ => null,
        };
        // Events from the pages' changes: while the bar is open they go to the history, collapsed they are fading toasts.
        ObserveEvents(jobs, flights, designs, feedNow);
        if (Pointer is { } over)
        {
            Notifications.Pointer = new System.Numerics.Vector2(over.X, over.Y);
        }
        Notifications.PageRect = PageBounds ?? default;
        Notifications.SetRoom(bounds.Width, LayoutScale, RailWidth);
        // The page is laid out over the whole content; an open bar is laid over its right side, or docked beside it (the page then has what is left), so the
        // page is the same size collapsed and over. A docked bar a narrow window cannot afford opens over the page; the frame takes the toast rule from the page.
        Layout.Node Frame() => Notifications.Frame(Layout.Builder.Fill(key: PageKey).Stretch(), hasPanel ? Layout.Builder.Fill(key: CardsKey).Stretch() : null, Page);
        // Kept between frames (PIL1443): the window's arrangement is built again only when what Frame reads moves (the bar's key), the rail's width, the bounds,
        // the scale or the palette. While a card's press is with the node (its marks lapse on timers) or a card is lit, a toast's body can change with no key
        // moving, so the frame is built and nothing is kept.
        var frameKey = Notifications.KeyFor(Page, hasPanel, (Cards.Presses.RefusedState, Cards.DismissedState));
        var quiet = Cards.Presses.Quiet && Cards.HighlightedCard is null && !Cards.Links.NoticeShown;
        var arranged = _windowKept.Get((frameKey, RailWidth), quiet, bounds, new DesignScale(LayoutScale), FontPath, () =>
        {
            var tree = Layout.Builder.HStack(Layout.Builder.Fill(key: RailKey).ColW(RailWidth), Frame().Stretch());
            var measure = new PixelMeasureContext<TSurface>(_renderer, FontPath, LayoutScale);
            return Layout.Engine.Arrange(tree.Stretch(), new Rect<float>(bounds.X, bounds.Y, bounds.Width, bounds.Height), measure);
        });
        var stages = FrameStages.Current;
        PageBounds = CardsBounds = null;
        RectF32? cardsRect = null;
        foreach (var leaf in arranged)
        {
            if (leaf.Node is not Layout.Node.Leaf { Content: Layout.Content.Fill { Key: { } key } })
            {
                continue;
            }
            var rect = new RectF32(leaf.Bounds.X, leaf.Bounds.Y, leaf.Bounds.Width, leaf.Bounds.Height);
            if (key == PageKey)
            {
                PageBounds = rect;
            }
            else if (key == CardsKey)
            {
                CardsBounds = rect;
            }
            var leafStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            stages?.StartPage();
            switch (key)
            {
                case RailKey:
                    // Back and Forward over the tabs, the tabs in what is left of the rail.
                    var navHeight = Nav.Scale.ToSurface(NavControls<TSurface>.Height);
                    Nav.Render(new RectF32(rect.X, rect.Y, rect.Width, navHeight));
                    RenderRail(new RectF32(rect.X, rect.Y + navHeight, rect.Width, rect.Height - navHeight), Page);
                    break;
                case CardsKey:
                    // Painted last, over the layer's toasts: the open bar covers them.
                    cardsRect = rect;
                    break;
                case PageKey when Page == PilotPage.Chat:
                    Chat.Render(rect);
                    break;
                case PageKey when Page == PilotPage.Ideas:
                    // This window's node's rows only (PIL1164): the ideas and Link a design are this node's, and design-link goes to the node that holds the design.
                    Ideas.Designs = designs?.Rows ?? [];
                    Ideas.Render(ideas ?? IdeasScreen.Empty, rect);
                    break;
                case PageKey when Page == PilotPage.Spend:
                    Spend.Render(spend ?? new SpendScreen(Spend.Window, null, null, screen.Source, screen.AsOf), rect);
                    break;
                case PageKey when Page == PilotPage.Designs:
                    Designs.Render(WithIdeas(designs ?? DesignsScreen.Empty(screen.Source, screen.AsOf), ideas), rect);
                    break;
                case PageKey when Page == PilotPage.Notifications:
                    NotificationsPage.Render(rect, screen.Source, screen.AsOf);
                    break;
                case PageKey when Page == PilotPage.Settings:
                    // feedNow is Clock, else the screen's AsOf (#1876): live, Pilot.Gui sets Clock to the wall clock, so the page reads as before;
                    // a frame with no Clock reads the snapshot's own time (the buddy's snooze is judged against it) rather than the wall clock.
                    Settings.Render(feedNow, rect);
                    break;
                case PageKey when Page == PilotPage.Fleet:
                    Fleet.Render(fleet ?? new FleetScreen([], screen.AsOf), rect);
                    break;
                case PageKey when Page == PilotPage.Jobs:
                    Jobs.Render(jobs ?? new JobsScreen([], screen.Source, screen.AsOf), rect);
                    break;
                case PageKey when Page == PilotPage.Repos:
                    Repos.Render(repos ?? new ReposScreen([], screen.Source, screen.AsOf), rect);
                    break;
                case PageKey when Page == PilotPage.PullRequests:
                    // The open cards go with it: a row's Merge and Go around are its flight's card's own choices.
                    PullRequests.Render((pullRequests ?? new PullRequestsScreen(null, screen.Source, screen.AsOf)) with { OpenCards = cards?.Open ?? [] }, rect);
                    break;
                case PageKey when Page == PilotPage.Flights:
                    Flights.DesignLines = designs?.Lines ?? [];
                    Flights.Render(flights ?? new FlightsScreen([], screen.Source, screen.AsOf), rect);
                    break;
                case PageKey when Page == PilotPage.Sessions:
                    Sessions.Render(screen, rect);
                    break;
                case PageKey:
                    var homeFrom = (flights, screen, jobs, cards, machines);
                    if (_homeScreen is null || !ReferenceEquals(_homeFrom.Flights, flights) || !ReferenceEquals(_homeFrom.Sessions, screen) || !ReferenceEquals(_homeFrom.Jobs, jobs)
                        || !ReferenceEquals(_homeFrom.Cards, cards) || !ReferenceEquals(_homeFrom.Machines, machines))
                    {
                        _homeFrom = homeFrom;
                        _homeScreen = new HomeScreen(flights ?? new FlightsScreen([], screen.Source, screen.AsOf), screen,
                            jobs ?? new JobsScreen([], screen.Source, screen.AsOf), cards ?? CardsScreen.Empty, machines);
                    }
                    Home.Render(_homeScreen, rect);
                    break;
            }
            if (stages is not null)
            {
                if (key == RailKey)
                {
                    stages.Record(FrameStage.Rail, FrameStages.Since(leafStarted));
                }
                else if (key == PageKey)
                {
                    stages.EndPage(FrameStages.Since(leafStarted));
                }
            }
        }
        // The toasts and the edge strip over the page; the open bar's panel over them, so it covers a toast.
        var side = PageBounds is { } pageRect ? new RectF32(pageRect.X, bounds.Y, bounds.X + bounds.Width - pageRect.X, bounds.Height) : default;
        if (side.Width > 0f)
        {
            var layerStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            NotificationsLayer.Render(frameKey, quiet, Frame, side);
            stages?.Record(FrameStage.Layer, FrameStages.Since(layerStarted));
            // The pointer on a fading toast stops its countdown (the library's rule; the layer has just registered the toasts).
            Notifications.Hover(Pointer is { } at && Gallery.Viewing is null ? NotificationsLayer.HitTest(at.X, at.Y) : null);
        }
        if (ShowsCards && cardsRect is { } panelRect && cards is not null)
        {
            var cardsStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            Cards.Render(cards, panelRect);
            stages?.Record(FrameStage.Cards, FrameStages.Since(cardsStarted));
        }
        CardsBounds = ShowsCards ? cardsRect : null;
        // Over everything the window painted: the menu of the pages the rail had no room for.
        More.Render(bounds);
        // Over everything, the menu included: an attachment open full size.
        Viewer.Render(bounds);
    }

    private void ChooseHidden(TabItem<PilotPage> item)
    {
        Show(item.Value);
    }

    /// <summary>
    /// The rail's cells in <paramref name="area"/>: all of them when they fit, else the whole cells that fit less one and a "..."
    /// cell that opens the menu of the rest (<see cref="RailOverflow"/>), so no cell is ever cropped.
    /// </summary>
    private void RenderRail(RectF32 area, PilotPage active)
    {
        // Uniform cells are as tall as the rail is wide.
        var plan = RailOverflow.Of(_items.Count, RailOverflow.Capacity(area.Height, area.Width),
            i => _items[i].Value == active);
        if (!plan.Overflows)
        {
            More.Menu.IsOpen = false;
            More.Chords = [];
            Rail.Render(area, _items, active);
            return;
        }

        var cells = plan.Visible.Select(i => _items[i]).ToList();
        var hidden = plan.Hidden.Select(i => _items[i]).ToList();
        cells.Add(new TabItem<PilotPage>("More", RailOverflow.MoreValue)
        {
            Icon = Night.On ? "..." : "⋯",
            Tooltip = $"More pages: {string.Join(", ", hidden.Select(h => h.Label))}",
            OnSelect = _ => More.Menu.IsOpen = !More.Menu.IsOpen,
        });
        More.Menu.Items = [.. hidden.Select(h => new DropdownItem<PilotPage>(
            $"{h.Icon}  {h.Label}{(h.Shortcut is { } chord ? $"  ({ChordText(chord)})" : "")}", h.Value)
        {
            IsEnabled = h.IsEnabled,
            OnChoose = () => ChooseHidden(h),
        })];
        More.Chords = [.. hidden.Where(h => h.IsEnabled).Select(h => h.Shortcut is { } shortcut ? (shortcut, (Action)(() => ChooseHidden(h))) : ((KeyChord, Action)?)null).OfType<(KeyChord, Action)>()];
        // A zero-width anchor at the cell's right edge: the menu hangs to the right at its natural width, not the cell's.
        More.Anchor = new RectF32(area.X + area.Width, area.Y + (cells.Count - 1) * area.Width, 0f, area.Width);
        Rail.Render(area, cells, active);
    }

    /// <summary>What a terminal cannot draw is turned off: the Flights arrow canvas and the Notifications columns of cards, so both keep their lists. The
    /// choice lists say the number of each row, as <c>pilot answer</c> counts them, are chosen by keys, and draw no edge round a row. A pairing says its keys. One place for pilot-tui and the terminal sweep.</summary>
    internal void ForTerminal()
    {
        Flights.CanvasAvailable = false;
        NotificationsPage.GridAvailable = false;
        Cards.NumberRows = true;
        Ideas.Cells = true;
        Pairing.Terminal = true;
    }
}
