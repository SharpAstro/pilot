using DIR.Lib;
using Microsoft.Extensions.Logging;
using Pilot.Contracts;
using Pilot.Gui;
using SdlVulkan.Renderer;
using SharpAstro.AppShell;
using SharpAstro.Png;
using static SDL3.SDL;

// pilot's GUI: every session on the machine as a row, live from the node, and a bar to say something to the
// selected one. --snapshot shows a file instead (the bundled sample is the contract's); --say says one thing and
// exits.
ConsoleOutput.AttachToParent();
// gui.log (pilot #416): the window writes nothing to stderr; everything it would say is kept in
// %LOCALAPPDATA%\pilot2\logs\gui.log, rolling at 4 MB. The --capture and --say one-shots log there too, and keep only their
// result lines on stdout.
var guiLog = new RollingLog("gui");
// The one stderr use left: a line the log cannot take (RollingLog.Write says false when the file cannot be opened or
// written), so a catastrophic error is never lost with the log it would have gone to.
void LogLine(string line)
{
    if (!guiLog.Write(line))
    {
        System.Console.Error.WriteLine(line);
    }
}
// What the window says (a press and its answer, a restart, its start and close): kept in gui.log, and on stdout too when it
// was started from a terminal, so whoever started it sees it.
void Note(string line)
{
    LogLine(line);
    System.Console.WriteLine(line);
}

AppDomain.CurrentDomain.UnhandledException += (_, e) => LogLine($"pilot-gui: unhandled exception: {e.ExceptionObject}");

// A toast's click starts the GUI with its link as the one argument (AppShell's pilot:card%2F<id> or pilot:cards, or the older pilot://card/<id> and pilot://cards; registered per user by the node, #1356, #1384): taken
// out here, so the options never see it.
var linkArgument = args.FirstOrDefault(a => a.StartsWith(Pilot.Ui.PilotLink.Scheme + ":", StringComparison.OrdinalIgnoreCase));
if (linkArgument is not null)
{
    args = [.. args.Where(a => !ReferenceEquals(a, linkArgument))];
}

// Whatever started the window keeps its number while it runs (#2299).
StarterNumber.KeepOwnParent();

if (GuiOptions.Parse(args, out var error, out var isHelp) is not { } options)
{
    if (isHelp)
    {
        // Help is a result, not an error: it goes to stdout.
        System.Console.Out.Write(error);
        return 0;
    }

    LogLine(error ?? "the arguments could not be read");
    return 2;
}

var socketPath = NodeSocket.Resolve(options.NodeSocket);
// A node on the LAN (--node, else PILOT_NODE) is only connected to, with the grant pilot connect saved for it; this
// machine's node is started when none runs, as before.
var nodeTarget = options.Node ?? (Environment.GetEnvironmentVariable(Pilot.Commands.NodeTargets.EnvironmentVariable) is { Length: > 0 } fromEnv ? fromEnv : null);
// A name (DE1) is found on the LAN as the CLI finds it; one no node announces is refused, not taken for this machine.
string? remoteEndpoint = null;
// The same node as it is connected to: with a paired one's name (SE1@host:port), which the address alone would lose.
string? remoteTarget = null;
if (nodeTarget is not null)
{
    var (resolved, _, unknown) = await Pilot.Commands.NodeTargets.ResolveAsync(nodeTarget, CancellationToken.None);
    if (unknown is not null)
    {
        LogLine($"pilot-gui: {unknown}");
        return 2;
    }
    (remoteEndpoint, remoteTarget) = resolved is not null && NodeClient.IsEndpoint(resolved, out var endpoint)
        ? (endpoint, await Pilot.Commands.NodeTargets.NamedAsync(resolved, CancellationToken.None))
        : (null, null);
}
// A command for another machine says there who this machine's node saw at this window.
NodeClient.WindowSocket = NodeSocket.Resolve(options.NodeSocket);
// What the window hears of the nodes on the LAN, once it listens: where its connections to paired machines look for one that has moved.
LanWatch? lanWatch = null;
var heard = LanWatch.Heard(() => Volatile.Read(ref lanWatch));
// No remote is this machine's socket: PILOT_NODE is folded into nodeTarget already, so it is not read again.
NodeClient NewClient() => Pilot.Commands.NodeTargets.Connect(remoteTarget, options.NodeSocket, here: remoteTarget is null, discover: heard);
var nodeWhere = remoteEndpoint ?? socketPath;
// A socket the user named is only connected to; the default one gets a node started on it when none runs.
var namedSocket = options.NodeSocket is not null || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(NodeSocket.EnvironmentVariable));

async Task EnsureNodeAsync()
{
    if (remoteEndpoint is not null)
    {
        return;
    }
    var (outcome, message) = await NodeLauncher.FindOrStartAsync(socketPath, namedSocket, CancellationToken.None);
    if (outcome != NodeLaunch.Found)
    {
        LogLine($"pilot-gui: {message}");
    }
}

if (options.SayTo is { } sayTo)
{
    await EnsureNodeAsync();
    using var oneShot = NewClient();
    return await GuiSay.RunAsync(oneShot, sayTo, options.SayText ?? "", System.Console.Out, LogLine, CancellationToken.None);
}

string? capturedNodeCode = null;

// A capture of several nodes: this node's flights marked with its name, then each --peer's, as the window's page merges them.
async Task<FlightsScreen> WithPeersAsync(FlightsScreen here, SessionsScreen shown)
{
    var hereName = options.HereName ?? (capturedNodeCode is { Length: > 0 } code ? code : "DE1");
    var lines = here.Lines.Select(l => l with { Node = new NodeMark(hereName.ToLowerInvariant(), hereName, hereName, Here: true) }).ToList();
    foreach (var spec in options.Peers)
    {
        FlightLine[] peerLines;
        string name;
        if (spec.IndexOf('=') is > 0 and var eq && File.Exists(spec[(eq + 1)..]))
        {
            name = spec[..eq];
            var snap = SessionsCapture.LoadSnapshot(Path.GetFullPath(spec[(eq + 1)..]));
            peerLines = [.. FlightLine.Build(snap.Flights, snap.Sessions, snap.At, snap.Legs)];
        }
        else
        {
            var (resolved, _, unknown) = await Pilot.Commands.NodeTargets.ResolveAsync(spec, CancellationToken.None);
            if (unknown is not null || resolved is null || !NodeClient.IsEndpoint(resolved, out var peerEndpoint))
            {
                throw new InvalidDataException($"--peer {spec}: {unknown ?? "not a node on the LAN"}");
            }
            using var client = await Pilot.Commands.NodeTargets.ConnectAsync(resolved, null, CancellationToken.None);
            name = (await client.GetNodeAsync(CancellationToken.None)).MachinePrefix is { Length: > 0 } prefix ? prefix : peerEndpoint;
            await using var events = await client.OpenEventsAsync(since: null, stream: null, CancellationToken.None);
            if (await events.ReadAsync(CancellationToken.None) is not SnapshotEvent snap)
            {
                throw new InvalidDataException($"--peer {spec}: no snapshot");
            }
            peerLines = [.. FlightLine.Build(snap.Flights, snap.Sessions, here.AsOf, snap.Legs)];
        }
        var mark = new NodeMark(name.ToLowerInvariant(), name, name, Here: false);
        lines.AddRange(peerLines.Select(l => l with { Node = mark }));
    }
    return here with { Lines = FlightLine.Order(lines), Source = $"{shown.Source} · {options.Peers.Length + 1} nodes" };
}

SessionsScreen screen;
SnapshotEvent? snapshot = null;
FlightsScreen? capturedFlights = null;
CardsScreen? capturedCards = null;
JobsScreen? capturedJobs = null;
ReposScreen? capturedRepos = null;
MachineRow? capturedMachine = null;
PullRequestsScreen? capturedPullRequests = null;
DesignsScreen? capturedDesigns = null;
ChatPage? capturedDesignChat = null;
if (options.Snapshot is { } snapshotFile)
{
    var snapshotPath = Path.GetFullPath(snapshotFile);
    try
    {
        snapshot = SessionsCapture.LoadSnapshot(snapshotPath);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidDataException)
    {
        LogLine($"pilot-gui: cannot read the snapshot {snapshotPath}: {ex.Message}");
        return 1;
    }

    screen = SessionsCapture.ScreenFor(snapshot, $"snapshot file {Path.GetFileName(snapshotPath)}");
}
else if (options.Capture is not null)
{
    // A capture of the live node is the rows as of now.
    await EnsureNodeAsync();
    using var oneShot = NewClient();
    try
    {
        var rows = await oneShot.GetSessionsAsync(CancellationToken.None);
        var now = DateTimeOffset.UtcNow;
        var code = (await oneShot.GetNodeAsync(CancellationToken.None)).MachinePrefix is { Length: > 0 } prefix ? prefix : null;
        capturedNodeCode = code;
        screen = new SessionsScreen([.. SessionLine.Build(rows, now).Select(l => l with { NodeCode = code })], $"live from the node on {nodeWhere}", now);
        // The flights and the cards are on the stream's snapshot, which a capture reads once.
        await using (var events = await oneShot.OpenEventsAsync(since: null, stream: null, CancellationToken.None))
        {
            if (await events.ReadAsync(CancellationToken.None) is SnapshotEvent live)
            {
                capturedFlights = new FlightsScreen(FlightLine.Build(live.Flights, live.Sessions, now, live.Legs, live.Admission), screen.Source, now) { Admission = live.Admission, Rounds = PrRoundLine.Build(live.PrReviews, live.Sessions) };
                capturedCards = CardsScreen.From(live.Cards);
                capturedMachine = live.Machine;
                capturedJobs = new JobsScreen(JobLine.Build(live.Jobs, now), screen.Source, now);
                capturedPullRequests = new PullRequestsScreen(live.PullRequests, screen.Source, now);
                if (await oneShot.GetRepoStatusAsync(CancellationToken.None) is { Success: true, Response: { } read })
                {
                    capturedRepos = new ReposScreen(RepoLine.Build(read,live.Flights, live.Sessions, live.Cards, live.Legs, now), screen.Source, now);
                }
            }
        }
        if (options.Page == PilotPage.Designs)
        {
            // The designs and an open design's show and chat, read once as the window reads them.
            var designReader = new DesignReads(oneShot, "gui", () => { });
            if (await designReader.ListAsync(CancellationToken.None) is { } designRows)
            {
                var openPage = options.Design is { } openId ? await designReader.PageAsync(openId, null, CancellationToken.None) : null;
                capturedDesigns = new DesignsScreen(designRows, screen.Source, now, openPage);
                if (options.Design is { } chatOf && openPage is not null)
                {
                    capturedDesignChat = await designReader.ChatAsync(chatOf, -1, CancellationToken.None);
                }
            }
        }
    }
    catch (Exception ex) when (ex is HttpRequestException or System.Net.Sockets.SocketException or IOException)
    {
        LogLine($"pilot-gui: no node answers on {socketPath} ({ex.Message}); start pilot-node, or pass --snapshot <file>");
        return 1;
    }
}
else
{
    screen = new SessionsScreen([], $"connecting to the node on {nodeWhere}", DateTimeOffset.UtcNow);
}

if (options.Capture is { } capturePath)
{
    capturedFlights ??= snapshot is null ? null : new FlightsScreen(FlightLine.Build(snapshot.Flights, snapshot.Sessions, snapshot.At, snapshot.Legs, snapshot.Admission), screen.Source, snapshot.At) { Admission = snapshot.Admission, Rounds = PrRoundLine.Build(snapshot.PrReviews, snapshot.Sessions) };
    capturedCards ??= snapshot is null ? null : CardsScreen.From(snapshot.Cards);
    capturedMachine ??= snapshot?.Machine;
    capturedJobs ??= snapshot is null ? null : new JobsScreen(JobLine.Build(snapshot.Jobs, snapshot.At), screen.Source, snapshot.At);
    capturedPullRequests ??= snapshot is null ? null : new PullRequestsScreen(snapshot.PullRequests, screen.Source, snapshot.At);
    if (capturedRepos is null && snapshot is not null && File.Exists(SessionsCapture.ReposSamplePath))
    {
        capturedRepos = SessionsCapture.ReposScreenFor(snapshot, SessionsCapture.LoadRepos(SessionsCapture.ReposSamplePath), screen.Source);
    }
    if (options.Peers.Length > 0 && capturedFlights is not null)
    {
        capturedFlights = await WithPeersAsync(capturedFlights, screen);
    }
    var rowsPath = SessionsCapture.Write(screen, capturePath, options.Width, options.Height, canSay: snapshot is null, flights: capturedFlights, page: options.Page, cards: capturedCards,
        jobs: capturedJobs, openFlight: options.Flight, repos: capturedRepos, machines: capturedMachine is null ? null : [new MachineLine(null, capturedMachine)],
        hover: options.Hover, flightsView: options.View, select: options.Select, pullRequests: capturedPullRequests, layers: options.Layers, night: options.Night, fold: options.Fold, spend: snapshot?.Spend, summaries: snapshot?.Summaries, accent: options.Accent, light: options.Light,
        designs: capturedDesigns ?? (options.Page == PilotPage.Designs ? DesignsScreen.Empty(screen.Source, screen.AsOf) : null), openDesign: options.Design, designChat: capturedDesignChat);
    System.Console.WriteLine($"pilot-gui: rendered {screen.Summary} at {options.Width}x{options.Height} ({screen.Source})");
    System.Console.WriteLine($"pilot-gui: wrote {Path.GetFullPath(capturePath)} and {Path.GetFullPath(rowsPath)}");
    return 0;
}

// One window per user and node: a second launch on the same node raises the first one and leaves; a window on another
// node (--node) is a window of its own, saying whose it is. The Fleet page opens none.
// Set by the update light: the window closes, then starts again on the binary the node installed.
var restarting = false;
var gateChannel = InstanceGate.ChannelFor("pilot-v2-gui", remoteEndpoint?.ToLowerInvariant() ?? "");
using var gate = InstanceGate.TryClaim(gateChannel);
if (gate is null)
{
    if (InstanceGate.TryHandOff(gateChannel, linkArgument ?? string.Empty, TimeSpan.FromSeconds(5)))
    {
        Note("pilot-gui: pilot's window is already open; raised it instead of opening another.");
        return 0;
    }

    Note("pilot-gui: another pilot window holds the gate but did not answer; opening one anyway.");
}

var Title = remoteEndpoint is null ? "pilot" : $"pilot · {remoteEndpoint}";
// Who the app is, for the taskbar grouping, the process name and a power-inhibit reason. The version is the GUI assembly's
// informational version, read by reflection and passed whole with its "+<sha>" source-revision suffix (null lets SDL fill it
// from the entry assembly). clickThroughOnFocus (true) and keepDisplayAwake
// (false) are left at their defaults: the first click on an unfocused window presses what it lands on, and an idle GUI
// lets the display sleep.
var appVersion = typeof(GuiOptions).Assembly
    .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
    .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
    .FirstOrDefault()?.InformationalVersion;
// The faces for Chinese, other scripts and symbols are looked for while the window is made, so the chrome below has them without waiting.
_ = Task.Run(WindowFonts.Find);
using var window = SdlVulkanWindow.Create(Title, 1280, 800,
    appMetadata: new SdlAppMetadata(Name: "pilot", Version: appVersion, Identifier: "com.sharpastro.pilot"));
// The window's icon (the exe's is the ApplicationIcon): a missing file or one the decoder rejects leaves the platform's
// default. The decoded array is adopted by the RgbaImage, not copied.
var iconPath = Path.Combine(AppContext.BaseDirectory, "Resources", "pilot-256.png");
if (File.Exists(iconPath) && PngImageDecoder.TryDecodeRgba8(File.ReadAllBytes(iconPath), out var iconRgba, out var iconWidth, out var iconHeight))
{
    window.SetIcon(new RgbaImage(iconWidth, iconHeight, iconRgba));
}
window.GetSizeInPixels(out var width, out var height);
using var context = VulkanContext.Create(window.Instance, window.Surface, (uint)width, (uint)height);
using var renderer = new VkRenderer(context, (uint)width, (uint)height);
var view = new SessionsView<VulkanContext>(renderer);
// The In play / Everything choice is kept in the user's GUI file, so a restart opens as the window was left.
var chrome = new PilotChrome<VulkanContext>(renderer, view, PlayFilter.DefaultFile) { FontPath = SessionsCapture.FontPath, DpiScale = window.DisplayScale };
// The chrome's fixed words are fitted before the first frame (PIL1443), so no page's first frame carries them.
chrome.MeasureFixedWords();

using var cts = new CancellationTokenSource();
// Logging as tianwen's GUI does it: a logger of its own, and the renderer's pointed at the same factory, so its lines get
// the same timestamps and routing. All of it goes to gui.log, beside the GUI's own pilot-gui: lines.
using var loggerFactory = LoggerFactory.Create(logging => logging
    .AddProvider(new FileLoggerProvider(guiLog)));
var logger = loggerFactory.CreateLogger("Pilot.Gui");
SdlVulkanLog.Logger = loggerFactory.CreateLogger("SdlVulkan.Renderer");
var tracker = new BackgroundTaskTracker();
LogLine($"pilot-gui: start, version {NodeFeed.ClientVersion}, args [{string.Join(' ', args)}], node {nodeWhere}");
LogLine($"pilot-gui: {WindowFonts.Find()}");
// The desktop accent is read once (SystemAccent's static initialiser); say here why there is none.
SystemAccent.LogOnce(LogLine);
// The Standard palette is built from it before the first frame (null keeps the built-in blue), and again whenever the desktop's
// accent changes (PIL1743): the watcher below only marks the change, and the frame applies it on the UI thread from AppShell's snapshot.
var desktopFollow = new Pilot.Ui.DesktopFollow();
Pilot.Ui.DesktopLook DesktopLookNow()
{
    // The mode first, then the accent step matched to that chrome (Light2 on dark, Dark1 on light).
    var dark = DesktopAppearance.IsDark;
    return new(SystemAccent.For(dark), dark, (float)DesktopTextScale.Factor);
}
desktopFollow.Apply(DesktopLookNow());
// Windows Accessibility > Text size, entered once on the chrome (PIL1743): at start here, live in the frame's apply step below.
DesktopTextScale.LogOnce(LogLine);
chrome.TextScale = (desktopFollow.Applied ?? throw new InvalidOperationException("the desktop look was not applied")).TextScale;
int desktopChanged = 0;
string WhatRendered()
{
    var what = chrome.Page.ToString();
    if (chrome.Page == PilotPage.Flights && chrome.Flights.OpenCode is { } flight)
    {
        what += $", flight {flight}";
    }
    if (chrome.Sessions.Transcript.Line is { } transcript)
    {
        what += $", transcript {transcript.Row.Id}";
    }
    return what;
}
var loop = new SdlEventLoop(window, renderer)
{
    // The applied Standard's Ground (set again on each desktop look change), so a resize or the first frame shows the page's own ground.
    BackgroundColor = Pilot.Ui.Palette.Standard.Ground,
    // A collection that is nearly due is taken after a presented frame, where the frame has its interval to spare, and not at an
    // allocation inside the next paint (BetweenFramesCollector, as tianwen's GUI does).
    BetweenFrames = new BetweenFramesCollector(),
};
// Every change asks for its frame here. The loop rests between redraw checks while nothing is owed (IdleCheckInterval, set in
// the check below), so a raise from another thread (a node event, a read come back, a press answered) also wakes it; on the
// loop's own thread the wake is one spare pass. Before, the check was asked every display refresh whatever was due: sixty
// passes a second of an idle window, each locking the font atlas's three queues to ask whether it was dirty (pilot #1443).
// The frame watch, before any change can ask for a frame: it counts every ask (the frame line in gui.log).
var frameWatch = new FrameWatch(logger);
// What owes a frame and what each cause changed (FrameDamage): the redraw check asks it, and the loop's frame schedule narrows a frame to the
// rectangles stated (SdlVulkan.Renderer 9.2, pilot #1443). The frame line says how many frames were narrowed, from the loop's own counts.
var damage = new FrameDamage(TimeProvider.System);
// The interval the frame schedule draws time-driven frames at once stretched for cost, as the last frame line read it (ticks; 0 before one was drawn): the page
// builder's idle look follows it, so a page is built no more often than it is drawn. And the clock-word turn the builder declared, for the loop's own thread to apply.
long pacedTicks = 0;
long declaredTurnTicks = 0;
frameWatch.Narrowing = () =>
{
    var counts = loop.TakeFrameScheduleCounts();
    Volatile.Write(ref pacedTicks, counts.TimeDrivenIntervalUsed.Ticks);
    return new NarrowedFrames(counts.FullFrames, counts.NarrowedFrames, counts.NarrowedAreaPixels, (double)width * height, counts.TimeDrivenFrames, counts.TimeDrivenIntervalUsed);
};
// A page built on the render thread is a bug: the builder makes them all. The first is said once, with its stack.
RenderThread.FirstBuild += text => LogLine($"pilot-gui: {text}");
void Redraw() => Ask(FrameCause.Change);
// An ask for a frame, counted by cause for gui.log's frame line, which says what keeps a page drawing.
void Ask(FrameCause cause)
{
    if (cause == FrameCause.Light)
    {
        // The update light's pulse (asked on the builder's thread): the loop's own check states where the glyph is, on the loop's thread, which the
        // frame schedule needs for a narrow cause; it is counted there.
        damage.LightPulsed();
        loop.Wake();
        return;
    }
    frameWatch.Asked(cause);
    if (cause == FrameCause.TimeDriven)
    {
        // Counted only: the loop arms the time-driven frame itself, at the interval declared to it, paced by what a full frame costs.
        return;
    }
    loop.RequestRedraw();
    loop.Wake();
}
// AppShell's hidden settings window follows Windows accent and light/dark changes live (WM_SETTINGCHANGE). Changed is raised on its own
// thread: it only sets a flag and wakes the loop, never reads the registry and never disposes the watcher (that would join its own thread).
// The watcher is disposed at exit, by the using.
using var desktopWatcher = DesktopSettings.StartWatching();
DesktopSettings.Changed += (_, _) =>
{
    Volatile.Write(ref desktopChanged, 1);
    Ask(FrameCause.Change);
};
LogLine(desktopWatcher.Reason is { } watchReason
    ? $"pilot-gui: desktop settings not watched: {watchReason}"
    : "pilot-gui: watching the desktop accent and light/dark mode");
// The list pages' column widths a drag on a title's divider set: read from the GUI's own settings file, written back a
// moment after the pointer is still (and when the window closes), and a drag asks for a frame.
using var guiSettings = GuiSettingsFile.Open();
chrome.KeepColumnWidths(guiSettings, Redraw);
// The For you bar's open or collapsed choice is the window's: kept in its settings file, and a change repaints.
guiSettings.Attach(chrome.Notifications);
// The toasts count down on the wall clock: the pages are built only when something changed, so their time can stand still.
chrome.Clock = () => DateTimeOffset.UtcNow;
chrome.Notifications.OpenChanged += _ => Redraw();
// The Flights page asks for frames of its own: the map's layer menu while it fades, and the links' "Copied" notice.
chrome.Flights.Changed = Redraw;
// The Desktop cat section reads buddy-settings.json through the shared watcher, so a change on the cat's own card shows with no page restart.
using var catSettings = new BuddySettingsSource { Changed = Redraw };
chrome.Settings.Buddy = catSettings;
// The Running row asks the cat's gate without claiming it, and Start launches the pilot-buddy beside this window.
chrome.Settings.CatDesk = new GuiCatDesk();
// The caret blinks through the loop: it owns the phase on the window's shared settings and wakes at each change while a
// field has the keyboard (SharpAstro/.github#13), so no widget and no redraw check here knows of it.
loop.Ui = view.Ui;
var router = new InputRouter(view.Ui, tracker, Redraw)
{
    Widgets = () => chrome.Widgets,
    // A key nothing painted took goes to the page shown, as a tab's own HandleInput does in tianwen.
    Unhandled = evt => chrome.PageWidget.HandleInput(evt),
    // The system clipboard, for the text fields' copy and paste and the menus' Copy entries.
    GetClipboardText = GetClipboardText,
    SetClipboardText = text => SetClipboardText(text),
    // The new-flight wizard's search boxes take Up and Down while they have the keyboard.
    ActiveSearch = () => chrome.Page == PilotPage.Flights ? chrome.Flights.ActiveSearch : null,
};

// The platform's text input follows the field that has the keyboard, as tianwen's GUI binds it: once, here.
view.Ui.Focus.FocusChanged += (_, next) =>
{
    if (next is null)
    {
        StopTextInput(window.Handle);
    }
    else
    {
        StartTextInput(window.Handle);
    }
    Redraw();
};

// Live: the node's stream feeds the rows, and the say bar talks through the same node.
using var client = snapshot is null ? NewClient() : null;
// Not `await using`: Main is async (--say and --capture await), and an await here would resume the rest of Main,
// the SDL window's teardown included, on a thread-pool thread, where closing the window hung. The feed is drained
// with the loop pumping instead (ShutdownDrain), so the teardown stays on this thread.
var feed = client is null ? null : NodeFeed.For(client);
SpendReads? spendReads = null;
DesignReads? designReads = null;
DecisionReads? decisionReads = null;
if (feed is not null)
{
    feed.Log = LogLine;
}
// The fleet beyond this window's node: every node paired with or granted to this user, watched on its own stream, its rows merged into
// every page; the Fleet page also has a row for each one heard on the LAN that is not. Disposed in the shutdown drain with the feed, never by an await here (see the feed's note).
var whereabouts = Pilot.Commands.Whereabouts.Of(Pilot.Commands.NodeTargets.Held(), heard);
var fleetWatch = new FleetWatch(whereabouts);
// Each node streamed from is told when the Pull requests page or Home is shown and when it is left, so its PR watch reads every
// minute, and its machine sampler every 5 s, only meanwhile. The first page is shown with no switch, so it is said here.
chrome.OnPageShown = page =>
{
    feed?.SayPage(page);
    fleetWatch.SayPage(page);
};
chrome.OnPageShown(chrome.SaidPage);
// The node skips the normal desktop toasts while this window shows the cards (its For you bar or the Notifications page is open).
chrome.OnCardsShown = shows =>
{
    feed?.SayShowsCards(shows);
    fleetWatch.SayShowsCards(shows);
};
chrome.OnCardsShown(chrome.ClientShowsCards);
// The grants held, found by a node's machine name (its address only for an old entry), so a node on a new network keeps its grant.
var held = HeldView.None;
// The page builder (PageBuilder.cs), made once the window's pages exist; null with no node feed.
PageBuilder<VulkanContext>? builder = null;
bool CanCommand(string where, string? name) => string.Equals(where, remoteEndpoint, StringComparison.OrdinalIgnoreCase) || Volatile.Read(ref held).Holds(where, name);
// A row's command goes to the node it came from: this window's client for its own, the grant's for another's. A node that
// refuses the grant is commanded no more until a new one is saved (the fleet tick looks).
using var clients = client is null ? null : new FleetClients(client, where => CanCommand(where, null), grantedByName: CanCommand, whereabouts: whereabouts);
bool CanSteer(NodeMark? node) => clients?.CanSteer(node) ?? true;
// A link, and a file or a folder of this machine's node, opened the platform's way. That can take seconds (a browser starting, a network
// path), so never on the render thread.
chrome.LinkAway(ownMachine: client is not null && remoteEndpoint is null, off: (open, what) => tracker.Run(async () =>
{
    await Task.Run(open);
    Redraw();
}, what));
// A press of a button that asks the node: the work runs through the tracker (drained at shutdown, a fault logged), and its answer, the
// node's refusal in its words or null when it took it, goes back to the view, which says it where the button was pressed. A fault the
// work did not expect is the refusal too, in its message, and still reaches the tracker.
Task<string?> Tracked(Func<Task<string?>> work, string what)
{
    var answer = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
    tracker.Run(async () =>
    {
        try
        {
            answer.TrySetResult(await work());
        }
        catch (Exception ex)
        {
            answer.TrySetResult(ex.Message);
            throw;
        }
    }, what);
    return answer.Task;
}
// The release the update light shows, as the render thread last drew the header (null while none shows): the page builder
// asks a frame each second while it is lit and unlit in turn, and none while there is no light.
string? lightShown = null;
if (feed is not null && client is not null && clients is not null)
{
    view.CanSay = true;
    view.OnSay = (line, text) => Tracked(async () =>
    {
        if (clients.For(line.Node) is not { } to)
        {
            return FleetClients.WatchOnly(line.Node);
        }
        var (delivered, result) = await GuiSay.SayAsync(to, line.Row.Id, text, cts.Token, envelope => clients.NoteRefusal(line.Node, envelope));
        Note($"pilot-gui: say to {line.Name}: {result}");
        if (delivered)
        {
            // How it went in; the view says "said to" only when the host has not said more.
            view.SayStatus = result;
            return null;
        }
        return Plain(result);
    }, $"say to {line.Name}");
    // "Say to all shown": each picked row through its own node's say, one line per session in the console.
    view.OnSayAll = (line, text) => Tracked(async () =>
    {
        if (clients.For(line.Node) is not { } to)
        {
            return FleetClients.WatchOnly(line.Node);
        }
        var (delivered, result) = await GuiSay.SayAsync(to, line.Row.Id, text, cts.Token, envelope => clients.NoteRefusal(line.Node, envelope));
        Note($"pilot-gui: say to {line.Name}: {result}");
        return delivered ? null : Plain(result);
    }, $"say to {line.Name}");
    // The Sessions page's transcript pane reads the node's transcript route, and follows it while open.
    view.Transcript.Load = async (rowId, agent, after, ct) =>
    {
        // Read from the node the open session runs on, with the grant saved for it.
        var reader = clients.For(view.Transcript.Node, command: false) ?? throw new InvalidOperationException("no client reads the node this session runs on");
        var envelope = await reader.GetTranscriptAsync(rowId, after, ct, agent);
        return envelope is { Success: true, Response: { } page } ? page : throw new InvalidOperationException(envelope.Error);
    };
    view.Transcript.Changed = Redraw;
    // The attachments the pages show: each copy fetched from the node its flight or session is on (reading needs no grant
    // on this machine, and a remote node's takes the one saved for it), decoded once, drawn as a texture.
    var attachmentPictures = new AttachmentPictures(async (copy, ct) =>
    {
        if (clients.For(copy.Node, command: false) is not { } reader)
        {
            return null;
        }
        var (status, _, bytes) = await reader.GetAttachmentAsync(copy.Id, ct);
        return status == System.Net.HttpStatusCode.OK ? bytes : null;
    }, Redraw);
    chrome.Gallery.Lookup = attachmentPictures.Lookup;
    chrome.Gallery.Failed = attachmentPictures.Failed;
    chrome.Gallery.Draw = attachmentPictures.PaintOn(renderer);
    chrome.Flights.CopyText = text => SetClipboardText(text);
    // The ? card: this window and the node it talks to, asked again each time it opens.
    NodeInfo? nodeInfo = null;
    chrome.About.Facts = () => AboutFacts.For("pilot-gui", nodeInfo, nodeWhere);
    chrome.About.Opening = () => tracker.Run(async () =>
    {
        nodeInfo = await client.GetNodeAsync(cts.Token);
        Redraw();
    }, "the ? card's node");
    // The update light: this machine's node runs a newer pilot than this window, which it installed beside it. A window on
    // another node (--node) is told nothing: that node's install is not this machine's. Nor is a window run from anywhere but
    // the node's own folder (a build in a plane): its restart starts that same build again, which offers the light again.
    if (remoteEndpoint is null)
    {
        (int Pid, bool Beside) nodeFolder = (0, false);
        string? lightSaid = null;
        chrome.About.Newer = () =>
        {
            if (feed.Node is not { } node)
            {
                return null;
            }
            if (nodeFolder.Pid != node.ProcessId)
            {
                nodeFolder = (node.ProcessId, InstallFolder.RunsBeside(node.ProcessId));
            }
            var newer = feed.NewerInstalled;
            // Said once for each release the node runs that is newer than this window, shown or not, in gui.log.
            if (newer is not null && newer != lightSaid)
            {
                lightSaid = newer;
                Note(nodeFolder.Beside
                    ? $"pilot-gui: update light on: the node (pid {node.ProcessId}) runs pilot {newer}, this window {NodeFeed.ClientVersion} from {AppContext.BaseDirectory}"
                    : $"pilot-gui: no update light: the node (pid {node.ProcessId}) runs pilot {newer}, but this window ({NodeFeed.ClientVersion}) runs from {AppContext.BaseDirectory}, not the node's folder, so a restart would not pick it up");
            }
            var shown = nodeFolder.Beside ? newer : null;
            Volatile.Write(ref lightShown, shown);
            return shown;
        };
        chrome.About.Restart = () =>
        {
            Note($"pilot-gui: update light pressed: closing this window ({NodeFeed.ClientVersion}) to start {Environment.ProcessPath} again on pilot {feed.NewerInstalled}");
            restarting = true;
            // Cancelling runs the loop's own wind-down, off this thread: the window closes as it would, then starts again below.
            _ = cts.CancelAsync();
        };
    }
    view.OnNewFlight = repo =>
    {
        chrome.Show(PilotPage.Flights);
        chrome.Flights.Wizard.Open(repo);
    };
    view.CopyText = text => SetClipboardText(text);
    view.Changed = Redraw;
    // The Sessions page's archive buttons: a verb on the node, its answer under the say bar.
    view.OnAction = action => Tracked(async () =>
    {
        var refused = clients.For(action.Node) is { } to ? await DashboardCommands.TryActAsync(to, action, GuiSay.Who, cts.Token, envelope => clients.NoteRefusal(action.Node, envelope)) : FleetClients.WatchOnly(action.Node);
        Note($"pilot-gui: {action.Label}: {refused ?? "done"}");
        return refused;
    }, "a Sessions action");
    // A card's button is a command on the node, as a click anywhere else is; the stream closes the card.
    async Task CardCommandAsync(string verb, CardRow card, string[] args, string action)
    {
        // One press of a card at a time, from the panel or the flight page: a second would clear the first's working state.
        if (chrome.Cards.WorkingOn(card) is not null)
        {
            // A Dismiss not sent must not leave its card hidden: nothing would bring it back (PIL853).
            if (verb == Verbs.Dismiss)
            {
                chrome.Cards.NoteNotSent(card);
                Redraw();
            }
            return;
        }
        // Said on the button at once, cleared when the node has answered, whatever it said.
        chrome.Cards.NoteWorking(card, action);
        Redraw();
        try
        {
            await SendCardCommandAsync(verb, card, args);
        }
        finally
        {
            chrome.Cards.NoteWorking(card, null);
            Redraw();
        }
    }
    async Task SendCardCommandAsync(string verb, CardRow card, string[] args)
    {
        // A card raised on another node is answered there. A refusal is said on the card the button is on, never only here: a Merge
        // pressed again and again on a PR GitHub would not merge showed nothing (SE1, 2026-10-24). The helper does so for every
        // outcome, which is what brings a refused Dismiss's card back (PIL853).
        var node = chrome.Cards.NodeOf(card);
        var to = clients.For(node);
        // An ok answer that joined an answer already underway (or already given) is logged as such, so the log does not read as a second
        // run: the card itself says who pressed what (#792).
        string? joined = null;
        var refused = await CardCommands.SendAsync(chrome.Cards, verb, card, args, GuiSay.Who, to is null ? null : to.SendAsync, FleetClients.WatchOnly(node),
            cts.Token, result =>
            {
                clients.NoteRefusal(node, result);
                joined = DashboardCommands.JoinedOf(result);
            });
        Note($"pilot-gui: {verb} {card.Id} ({card.Title}): {refused ?? (joined is null ? "done" : $"joined: {joined}")}");
        Redraw();
    }
    // Every task a click starts goes through the tracker, never `_ =`: it is drained at shutdown and a fault it did not
    // expect is logged (ProcessCompletions, each frame) rather than lost with an unobserved task.
    chrome.Cards.OnAnswer = (card, number) => tracker.Run(
        () => CardCommandAsync(Verbs.Answer, card, [number.ToString(System.Globalization.CultureInfo.InvariantCulture)], $"card:{card.Id}:{number}"), $"answer {card.Id}");
    chrome.Cards.OnAnswerWords = (card, number, words) => tracker.Run(
        () => CardCommandAsync(Verbs.Answer, card, [number.ToString(System.Globalization.CultureInfo.InvariantCulture), words], $"card:{card.Id}:{number}"), $"answer {card.Id}");
    // A script card unfolded asks its node, a peer's too, what the script's encoded text unpacks to (#2127).
    chrome.Cards.FetchDecoded = (card, node, done) =>
    {
        if (clients.For(node, command: false) is not { } from)
        {
            return false;
        }
        tracker.Run(async () =>
        {
            done(await Pilot.Ui.LinkCardFetch.LookUpAsync(from.ShowCardAsync, card.Id, Pilot.Ui.PendingLink.Deadline));
            Redraw();
        }, $"decoded files {card.Id}");
        return true;
    };
    chrome.Cards.OnDismiss = card => tracker.Run(() => CardCommandAsync(Verbs.Dismiss, card, [], CardsView<VulkanContext>.DismissHit(card)), $"dismiss {card.Id}");

    // A page that draws text over text raises one for-you card on this window's node (the check's own once-per-page rule): through
    // the tracker, as a click's command goes, never on the render thread that found it.
    chrome.TextCheck.Who = GuiSay.Who;
    // The card carries the page as drawn (#423): drawn again on the CPU from the arranged nodes the check read, uploaded first, then
    // named as the raise's attachment. A failed upload still raises the card, with no picture.
    chrome.TextCheck.Capture = (nodes, dpi) => PageCapture.Of(nodes, chrome.FontPath, dpi, Pilot.Ui.Palette.Current.Ground);
    chrome.TextCheck.Send = (request, image) => tracker.Run(async () =>
    {
        if (image is not null)
        {
            var uploaded = await client.UploadAttachmentAsync(PngWriter.Encode(image.Rgba, image.Width, image.Height), "png", cts.Token);
            if (uploaded is { Success: true, Response: { Length: > 0 } id })
            {
                request = request with { Attachment = $"{id}.png" };
            }
            else
            {
                System.Console.WriteLine($"pilot-gui: could not upload the capture for '{request.Args?[1]}': {uploaded.Error}; the card goes without it");
            }
        }
        var result = await client.SendAsync(request, cts.Token);
        System.Console.WriteLine($"pilot-gui: raised '{request.Args?[1]}': {(!result.Success ? result.Error : result.Response is { Ok: false } answer ? answer.Error : "done")}");
    }, "raise a text-overlap card");

    // The watchtower, from its panel: its Remote Control link one click away, and a shortcut to the Chat page.
    chrome.Cards.CanTell = true;
    chrome.Cards.CopyText = text => SetClipboardText(text);
    // The pages with no menu of their own copy a text selection all the same.
    chrome.Home.CopyText = text => SetClipboardText(text);
    chrome.Ideas.CopyText = text => SetClipboardText(text);
    chrome.Fleet.CopyText = text => SetClipboardText(text);
    chrome.PullRequests.CopyText = text => SetClipboardText(text);
    chrome.Cards.Changed = Redraw;
    chrome.Cards.OnGoTo = link => { if (link == InAppLinks.Fleet) { chrome.Show(PilotPage.Fleet); } };
    // The Chat page reads the node's chat feed while it is open; what is typed in its box and a choice button go through the
    // node's tell, a refusal said in the chat itself.
    chrome.Chat.Load = async (after, ct) => (await client.GetChatAsync(after, ct)) is { Success: true, Response: { } chat }
        ? chat
        : throw new InvalidOperationException("the node did not send the watchtower's chat");
    chrome.Chat.OnSend = async text =>
    {
        var refused = await ChatCommands.TellAsync(client, text, GuiSay.Who, cts.Token);
        Note($"pilot-gui: tell watchtower: {refused ?? "told"}");
        return refused;
    };
    // The panel's Clean up: the standard tidy-up message, told as a person's request through the same tell; the panel says what came of it.
    chrome.Cards.OnCleanUp = async () =>
    {
        var refused = await ChatCommands.TellAsync(client, WatchtowerAsks.CleanUp, GuiSay.Who, cts.Token);
        Note($"pilot-gui: tell watchtower (clean up): {refused ?? "told"}");
        return refused;
    };
    // The chat with another node's watchtower (a card raised there was chatted about): its feed is read through its own
    // client, and what is typed is told through it too, a refusal said in the chat.
    chrome.Chat.LoadOn = async (node, after, ct) => (clients.For(node, command: false) is { } reader ? await reader.GetChatAsync(after, ct) : null) is { Success: true, Response: { } chat }
        ? chat
        : throw new InvalidOperationException($"{node.Name} did not send its watchtower's chat");
    chrome.Chat.CanRead = node => clients.For(node, command: false) is not null;
    chrome.Chat.OnSendOn = async (node, text) =>
    {
        if (clients.For(node) is not { } to)
        {
            return FleetClients.WatchOnly(node);
        }
        var refused = await ChatCommands.TellAsync(to, text, GuiSay.Who, cts.Token);
        Note($"pilot-gui: tell {node.Name}'s watchtower: {refused ?? "told"}");
        return refused;
    };
    // A card's Chat about this: the words go to the node the card was raised on, as its tell card/<id>.
    chrome.Chat.OnSendAboutCard = async (card, node, words) =>
    {
        if (clients.For(node) is not { } to)
        {
            return FleetClients.WatchOnly(node);
        }
        var refused = await ChatCommands.TellAboutCardAsync(to, card.Id, words, GuiSay.Who, cts.Token);
        Note($"pilot-gui: tell card {card.Id}: {refused ?? "told"}");
        return refused;
    };
    // A picture pasted into the box (Ctrl+V) goes with the words to the node whose watchtower is told, uploaded to that node.
    chrome.Chat.GetClipboardImage = ClipboardImage.Read;
    chrome.Chat.GetClipboardText = GetClipboardText;
    chrome.Chat.OnSendWithPicture = async (text, picture) =>
    {
        var refused = picture is { } held
            ? await ChatCommands.TellWithPictureAsync(client, text, held, GuiSay.Who, cts.Token)
            : await ChatCommands.TellAsync(client, text, GuiSay.Who, cts.Token);
        Note($"pilot-gui: tell watchtower (picture): {refused ?? "told"}");
        return refused;
    };
    chrome.Chat.OnSendOnWithPicture = async (node, text, picture) =>
    {
        if (clients.For(node) is not { } to)
        {
            return FleetClients.WatchOnly(node);
        }
        var refused = picture is { } held
            ? await ChatCommands.TellWithPictureAsync(to, text, held, GuiSay.Who, cts.Token)
            : await ChatCommands.TellAsync(to, text, GuiSay.Who, cts.Token);
        Note($"pilot-gui: tell {node.Name}'s watchtower (picture): {refused ?? "told"}");
        return refused;
    };
    chrome.Chat.OnSendAboutCardWithPicture = async (card, node, words, picture) =>
    {
        if (clients.For(node) is not { } to)
        {
            return FleetClients.WatchOnly(node);
        }
        var refused = picture is { } held
            ? await ChatCommands.TellAboutCardWithPictureAsync(to, card.Id, words, held, GuiSay.Who, cts.Token)
            : await ChatCommands.TellAboutCardAsync(to, card.Id, words, GuiSay.Who, cts.Token);
        Note($"pilot-gui: tell card {card.Id} (picture): {refused ?? "told"}");
        return refused;
    };
    chrome.Chat.StoppedBySelf = GuiSay.Who;
    chrome.Chat.OnStop = async () =>
    {
        var refused = await ChatCommands.StopAsync(client, GuiSay.Who, cts.Token);
        Note($"pilot-gui: stop the turn: {refused ?? "stopping"}");
        return refused;
    };
    chrome.Chat.OnStopOn = async node =>
    {
        if (clients.For(node) is not { } to)
        {
            return FleetClients.WatchOnly(node);
        }
        var refused = await ChatCommands.StopAsync(to, GuiSay.Who, cts.Token);
        Note($"pilot-gui: stop the turn on {node.Name}: {refused ?? "stopping"}");
        return refused;
    };
    chrome.Chat.OnStopSchedule = async id =>
    {
        var refused = await ChatCommands.StopScheduleAsync(client, id, GuiSay.Who, cts.Token);
        Note($"pilot-gui: stop standing job {id}: {refused ?? "stopped"}");
        return refused;
    };
    chrome.Chat.OnStopScheduleOn = async (node, id) =>
    {
        if (clients.For(node) is not { } to)
        {
            return FleetClients.WatchOnly(node);
        }
        var refused = await ChatCommands.StopScheduleAsync(to, id, GuiSay.Who, cts.Token);
        Note($"pilot-gui: stop standing job {id} on {node.Name}: {refused ?? "stopped"}");
        return refused;
    };
    chrome.Chat.OnAnswerNow = async sendId =>
    {
        var refused = await ChatCommands.AnswerNowAsync(client, sendId, GuiSay.Who, cts.Token);
        Note($"pilot-gui: answer now {sendId}: {refused ?? "cancelled the turn"}");
        return refused;
    };
    chrome.Chat.OnAnswerNowOn = async (node, sendId) =>
    {
        if (clients.For(node) is not { } to)
        {
            return FleetClients.WatchOnly(node);
        }
        var refused = await ChatCommands.AnswerNowAsync(to, sendId, GuiSay.Who, cts.Token);
        Note($"pilot-gui: answer now {sendId} on {node.Name}: {refused ?? "cancelled the turn"}");
        return refused;
    };
    chrome.Chat.OnSwitchModel = async pair =>
    {
        var refused = await ChatCommands.SwitchModelAsync(client, pair, GuiSay.Who, cts.Token);
        Note($"pilot-gui: watchtower model {pair}: {refused ?? "taken"}");
        return refused;
    };
    chrome.Chat.OnSwitchModelOn = async (node, pair) =>
    {
        if (clients.For(node) is not { } to)
        {
            return FleetClients.WatchOnly(node);
        }
        var refused = await ChatCommands.SwitchModelAsync(to, pair, GuiSay.Who, cts.Token);
        Note($"pilot-gui: watchtower model {pair} on {node.Name}: {refused ?? "taken"}");
        return refused;
    };
    chrome.Chat.OnAnswerAsk = async (requestId, decision, words) =>
    {
        var refused = await ChatCommands.AnswerAskAsync(client, requestId, decision, words, GuiSay.Who, cts.Token);
        Note($"pilot-gui: answer ask {requestId} ({decision}): {refused ?? "answered"}");
        return refused;
    };
    chrome.Chat.OnAnswerAskOn = async (node, requestId, decision, words) =>
    {
        if (clients.For(node) is not { } to)
        {
            return FleetClients.WatchOnly(node);
        }
        var refused = await ChatCommands.AnswerAskAsync(to, requestId, decision, words, GuiSay.Who, cts.Token);
        Note($"pilot-gui: answer ask {requestId} ({decision}) on {node.Name}: {refused ?? "answered"}");
        return refused;
    };
    chrome.Chat.OnRevokeAllow = async ruleId =>
    {
        var refused = await ChatCommands.RevokeAllowAsync(client, ruleId, GuiSay.Who, cts.Token);
        Note($"pilot-gui: revoke allow {ruleId}: {refused ?? "revoked"}");
        return refused;
    };
    chrome.Chat.OnRevokeAllowOn = async (node, ruleId) =>
    {
        if (clients.For(node) is not { } to)
        {
            return FleetClients.WatchOnly(node);
        }
        var refused = await ChatCommands.RevokeAllowAsync(to, ruleId, GuiSay.Who, cts.Token);
        Note($"pilot-gui: revoke allow {ruleId} on {node.Name}: {refused ?? "revoked"}");
        return refused;
    };
    // The node says the chat changed as the watchtower's words stream: read the feed now, not at the page's next look.
    feed.ChatChanged = chrome.Chat.Refresh;
    // History (PIL1723): the feed starts with what is in play; a view that lists more, or a jump to a row it lacks, asks the node for the rest.
    chrome.OnNeedHistory = () =>
    {
        feed.NeedHistory();
        fleetWatch.NeedHistory();
    };
    chrome.HistoryHere = () => feed.HistoryHere && fleetWatch.HistoryHere;
    chrome.Chat.OnRestart = async () =>
    {
        var refused = await ChatCommands.RestartWatchtowerAsync(client, GuiSay.Who, cts.Token);
        Note($"pilot-gui: restart watchtower: {refused ?? "restarted"}");
        return refused;
    };
    chrome.Chat.OnStart = async () =>
    {
        var refused = await ChatCommands.StartWatchtowerAsync(client, GuiSay.Who, cts.Token);
        Note($"pilot-gui: start watchtower: {refused ?? "started"}");
        return refused;
    };
    chrome.Chat.Track = (run, what) => tracker.Run(run, what);
    // The Ideas page: every button is an idea verb on this window's node; a question about an idea (which repo, which version) is
    // answered through the card's own answer, as the panel's buttons are.
    chrome.Ideas.Send = async (verb, target, args, ct) =>
    {
        var reply = await IdeaCommands.SendAsync(client, verb, target, args, GuiSay.Who, ct);
        System.Console.WriteLine($"pilot-gui: {verb} {target}: {(reply.Ok ? reply.Way ?? "done" : reply.Error)}");
        return reply;
    };
    chrome.Ideas.LoadRepos = async ct => (await client.GetReposAsync(ct)) is { Success: true, Response: { } repos }
        ? repos
        : throw new InvalidOperationException("the node did not list its repos");
    chrome.Ideas.OnAnswer = chrome.Cards.OnAnswer;
    chrome.Ideas.Track = (run, what) => tracker.Run(run, what);
    chrome.Ideas.Changed = Redraw;
    // An idea's images: Ctrl+V of a screenshot and a dropped image file go to this window's node, the box keeps the marker.
    chrome.Ideas.GetClipboardImage = ClipboardImage.Read;
    chrome.Ideas.GetClipboardText = GetClipboardText;
    chrome.Ideas.Upload = async (bytes, ext, ct) =>
    {
        var envelope = await client.UploadAttachmentAsync(bytes, ext, ct);
        return envelope is { Success: true, Response: { Length: > 0 } id } ? (id, null) : (null, envelope.Error);
    };
    loop.OnDropFile = path =>
    {
        if (chrome.Page == PilotPage.Ideas)
        {
            chrome.Ideas.DropFile(path);
        }
    };
    chrome.Chat.Changed = Redraw;
    // A file the watchtower names opens in an editor at its line, never by the shell: the disk and the editor's start are off the render thread, and a
    // file that is missing, foreign or in several checkouts is said in a toast (PIL1860).
    chrome.Chat.OpenFileLink = file =>
    {
        var request = chrome.FileRequest(file);
        tracker.Run(async () =>
        {
            if (await Task.Run(() => FileOpening.Open(request)) is { } said)
            {
                chrome.SayFile(said);
                Redraw();
            }
        }, $"open {file.Path}");
    };
    chrome.Chat.CopyText = text => SetClipboardText(text);

    // The Flights page flies a flight from here alone: its buttons are verbs on the node, and Plan a leg is said in the chat.
    chrome.Flights.CanCommand = true;
    // The LAN as the dashboard sees it, discovering from the start: a node that cannot listen still shows why. Tracked,
    // so shutdown waits for it before it disposes the watch it started.
    tracker.Run(async () =>
    {
        try
        {
            chrome.Flights.Lan = await LanWatch.StartAsync(cts.Token);
            Volatile.Write(ref lanWatch, chrome.Flights.Lan);
            Redraw();
        }
        catch (Exception ex) when (ex is System.Net.Sockets.SocketException or InvalidOperationException)
        {
            LogLine($"pilot-gui: the LAN cannot be watched: {ex.Message}");
        }
    }, "watch the LAN");
    // The new-flight wizard reads the node's repos and issues, and its Create makes the flights through the node.
    var wizard = chrome.Flights.Wizard;
    wizard.LoadRepos = async ct => (await client.GetReposAsync(ct)) is { Success: true, Response: { } repos }
        ? repos
        : throw new InvalidOperationException("the node did not list its repos");
    wizard.LoadIssues = async (path, ct) => (await client.GetIssuesAsync(path, ct)) is { Success: true, Response: { } issues }
        ? issues
        : throw new InvalidOperationException("the node could not list the issues");
    wizard.Create = async picks =>
    {
        var said = await NewFlights.CreateAsync(client, picks, GuiSay.Who, cts.Token);
        chrome.Flights.Say(said);
        Note($"pilot-gui: new flight: {said}");
        return said;
    };
    wizard.CreateIssue = (path, title, body) => RepoActions.CreateIssueAsync(client, path, title, body, GuiSay.Who, cts.Token);
    wizard.Changed = Redraw;
    // The Repos page's Sync runs on this window's node; its New flight opens the wizard at that repo's issues.
    chrome.Repos.SyncRepos = async ct =>
    {
        return await RepoActions.SyncAsync(client, GuiSay.Who, ct);
    };
    chrome.Repos.SetupRepo = (path, ct) => RepoActions.SetupAsync(client, path, GuiSay.Who, ct);
    chrome.Repos.Tracker = tracker;
    chrome.Repos.Changed = Redraw;
    chrome.Repos.CopyText = text => SetClipboardText(text);
    // The Pull requests page's Refresh asks this window's node to read GitHub now; the row comes back on the event stream.
    chrome.PullRequests.OnRefresh = async ct =>
    {
        var result = (await client.SendAsync(new CommandRequest { Verb = Verbs.RefreshPullRequests, Target = Verbs.NodeTarget, Who = GuiSay.Who }, ct)).Response;
        if (result is not { Ok: true })
        {
            throw new InvalidOperationException(result?.Error ?? "the node did not answer");
        }
    };
    chrome.PullRequests.Changed = Redraw;
    // A row's Review is `pilot review pr` on this window's node; Merge and Go around are the flight's card's own buttons (chrome wires them).
    chrome.PullRequests.OnReview = async (pr, ct) =>
    {
        var envelope = await client.SendAsync(DashboardCommands.ReviewPrRequest(pr, GuiSay.Who), ct);
        var refused = !envelope.Success ? envelope.Error : envelope.Response is { Ok: false } answer ? answer.Error : null;
        Note($"pilot-gui: review {pr.Repo}#{pr.Number}: {refused ?? "started"}");
        if (refused is not null)
        {
            throw new InvalidOperationException(refused);
        }
    };
    // Address review on a PR no flight owns is `pilot review fix` (fix-pr); a flight's presses its card's go-around (chrome wires it).
    chrome.PullRequests.OnFixReview = async (pr, ct) =>
    {
        var envelope = await client.SendAsync(DashboardCommands.FixPrRequest(pr, GuiSay.Who), ct);
        var refused = !envelope.Success ? envelope.Error : envelope.Response is { Ok: false } answer ? answer.Error : null;
        Note($"pilot-gui: review fix {pr.Repo}#{pr.Number}: {refused ?? "started"}");
        if (refused is not null)
        {
            throw new InvalidOperationException(refused);
        }
    };
    chrome.Repos.OnNewFlight = line =>
    {
        chrome.Show(PilotPage.Flights);
        wizard.Open(line.Status.Path, atIssues: true);
    };
    chrome.Flights.OnAction = action => Tracked(async () =>
    {
        var refused = clients.For(action.Node) is { } to ? await DashboardCommands.TryActAsync(to, action, GuiSay.Who, cts.Token, envelope => clients.NoteRefusal(action.Node, envelope)) : FleetClients.WatchOnly(action.Node);
        Note($"pilot-gui: {action.Label}: {refused ?? "done"}");
        return refused;
    }, "a Flights action");
    // The archived list reads each node's archive through its own client (PIL1083).
    chrome.Flights.OnReadArchived = async (node, offset, count) =>
        clients.For(node, command: false) is { } to ? await DashboardCommands.ReadArchivedAsync(to, offset, count, GuiSay.Who, cts.Token, envelope => clients.NoteRefusal(node, envelope)) : (null, FleetClients.WatchOnly(node));
    // A stale flight's Ask the watchtower (#736): the flight, its stale summary and why it is not moving, told as the person's request.
    chrome.Flights.OnAskWatchtower = async (code, summary) =>
    {
        var refused = await ChatCommands.TellAsync(client, WatchtowerAsks.WhyNotMoving(code, summary), GuiSay.Who, cts.Token);
        Note($"pilot-gui: tell watchtower (why is {code} not moving): {refused ?? "told"}");
        return refused;
    };
    // The Summary cards on Home and on a flight's page: Refresh sends the Summarise verb to the node the summary is of, and the card shows
    // it running until the node answers. The row it then shows is the node's own, from the stream, never this answer's.
    chrome.Summaries.Track = (run, what) => tracker.Run(run, what);
    chrome.Summaries.Changed = Redraw;
    chrome.Summaries.CanSteer = CanSteer;
    chrome.Summaries.Send = async ask =>
    {
        if (clients.For(ask.Node) is not { } to)
        {
            return FleetClients.WatchOnly(ask.Node);
        }
        try
        {
            var envelope = await to.SendAsync(ask.Request(GuiSay.Who), cts.Token);
            clients.NoteRefusal(ask.Node, envelope);
            var refused = !envelope.Success ? envelope.Error : envelope.Response is { Ok: false } answer ? answer.Error : null;
            Note($"pilot-gui: summarise {ask.Scope} on {ask.Node.Name}: {refused ?? "done"}");
            return refused;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or System.Text.Json.JsonException)
        {
            return $"the node could not be reached ({ex.Message})";
        }
        catch (TaskCanceledException) when (!cts.IsCancellationRequested)
        {
            // The client gives up on a call after 100 s, a summary may take longer: the node keeps it all the same.
            return "the node did not answer in time, and a summary it made late still shows here";
        }
    };
    // The Spend page and a flight's spend: read from the node's spend routes, again once 30 s old (see SpendReads).
    spendReads = new SpendReads(client, () => { Redraw(); builder?.Wake(); });
    chrome.Spend.OnWindow = window => spendReads.Ask(window, screen.Source, force: true);
    chrome.Flights.OnSpend = code => spendReads.AskFlight(code, force: true);
    // The Designs page: the list and an open design read through the node's designs and design-show commands, a version's files from the paths it gives.
    // Every node's designs, each read on its own; another node's design opens from files it sends into gui-designs beside gui-settings.json (PIL1164).
    var designCache = new DesignFileCache(Path.Combine(NodeSocket.DefaultDataFolder, "gui-designs"));
    _ = Task.Run(designCache.Sweep);
    designReads = new DesignReads(client, "gui", Redraw) { Filter = chrome.Nodes, Clients = clients, Cache = designCache };
    chrome.Designs.OnOpen = id => designReads.AskDesign(id, null, force: true);
    chrome.Designs.OnVersion = (id, number) => designReads.AskDesign(id, number, force: true);
    // The chat with the designer beside the prototype: the open design's chat feed followed while the page is open, what is typed (and a pasted picture) sent as design-say.
    designReads.Follow(chrome.Designs, (run, what) => tracker.Run(run, what), Redraw);
    chrome.Designs.Chat.GetClipboardImage = ClipboardImage.Read;
    chrome.Designs.Chat.GetClipboardText = GetClipboardText;
    chrome.Designs.Chat.CopyText = text => SetClipboardText(text);
    chrome.Designs.OnStart = (brief, node) => _ = Task.Run(async () =>
    {
        // What pilot design new does on the node the page reads; the made design's page opens.
        var (id, error) = await designReads.StartAsync(brief, CancellationToken.None);
        if (id is not null)
        {
            chrome.Designs.Started(id);
        }
        else
        {
            chrome.Designs.StartFailed(error ?? "the node refused");
        }
        Redraw();
    });
    decisionReads = new DecisionReads(client, Redraw);
    // The Background tasks page: a job's log followed while it is selected, Cancel a verb on the node.
    chrome.Jobs.CanCommand = true;
    chrome.Jobs.LoadLog = async (node, id, ct) => (await (clients.For(node, command: false) ?? throw new InvalidOperationException($"no connection to {node?.Name ?? "this node"}")).GetJobLogAsync(id, ct)) is { Success: true, Response: { } log }
        ? log
        : throw new InvalidOperationException($"the node did not send {id}'s log");
    chrome.Jobs.Changed = Redraw;
    // Cancel is the selected job's, whose log is followed: its node's. The answer is the node's refusal, or null when it took it.
    Task<string?> JobVerb(JobRow job, string verb, string word, string[] args) => Tracked(async () =>
    {
        var node = chrome.Jobs.FollowingNode;
        if (clients.For(node) is not { } to)
        {
            var watchOnly = FleetClients.WatchOnly(node);
            Note($"pilot-gui: {word} {job.Id}: {watchOnly}");
            return watchOnly;
        }
        var refused = await DashboardCommands.AskAsync(to, new CommandRequest { Verb = verb, Target = Verbs.JobTarget(job.Id), Args = args, Who = GuiSay.Who }, cts.Token, envelope => clients.NoteRefusal(node, envelope));
        Note($"pilot-gui: {word} {job.Id}: {refused ?? "done"}");
        return refused;
    }, $"{word} {job.Id}");
    chrome.Jobs.OnCancel = job => JobVerb(job, Verbs.CancelJob, "cancel", []);
    chrome.Jobs.OnForceCancel = job => JobVerb(job, Verbs.CancelJob, "force cancel", [Verbs.ForceArg]);
    chrome.Jobs.OnPause = job => JobVerb(job, Verbs.PauseJob, "pause", []);
    chrome.Jobs.OnResume = job => JobVerb(job, Verbs.ResumeJob, "resume", []);
    chrome.Jobs.CopyText = text => SetClipboardText(text);
    // Rows on a node this user cannot steer (its grant just went, and its rows go at the next look) say "Pair with <node> to steer" in place of
    // their actions, and a Pair pill (the Fleet page's, the same ask) stands in for them. There is no second window per node: the lists steer them all.
    view.CanSteer = CanSteer;
    chrome.Jobs.CanSteer = CanSteer;
    chrome.Flights.CanSteer = CanSteer;
    chrome.Cards.CanSteer = CanSteer;
    // Pairs this machine with a node, as pilot connect does: the answer is null once the two are paired, and what was said when they were not.
    Task<string?> Connect(string where, string machine)
    {
        // With the press, on the page it was made on: the pairing then opens in this window by itself, where its codes are typed.
        var begun = chrome.BeginPairing(machine);
        return Tracked(async () =>
        {
            using var _ = begun;
            chrome.Fleet.Said = FleetCommands.Pairing(machine, where);
            view.SayStatus = chrome.Fleet.Said;
            chrome.Flights.Lan?.Asking(where, DateTimeOffset.UtcNow);
            Redraw();
            var (granted, said) = await DashboardCommands.TryRunAsync($"connect {where}", DashboardCommands.ConnectArgs(socketPath), GuiSay.Who, cts.Token);
            // What was just saved is read now, so the rows steer, and the node is watched encrypted, at once rather than at the next 5 s look.
            clients.Refresh();
            builder?.LookAgain();
            chrome.Flights.Lan?.Answered(where);
            chrome.Fleet.Said = FleetCommands.Paired(said);
            view.SayStatus = chrome.Fleet.Said;
            Note($"pilot-gui: connect {where}: {chrome.Fleet.Said}");
            Redraw();
            return granted ? null : chrome.Fleet.Said;
        }, $"connect {where}");
    }
    chrome.Fleet.OnConnect = line => Connect(line.Where, line.Machine);
    view.OnConnect = node => Connect(node.Where, node.Name);
    chrome.Jobs.OnConnect = node => Connect(node.Where, node.Name);
    chrome.Flights.OnConnect = node => Connect(node.Where, node.Name);
    chrome.Cards.OnConnect = node => Connect(node.Where, node.Name);
    chrome.Designs.OnConnect = node => Connect(node.Where, node.Name);
    // Forget, from the Settings page's held grant or an unreached Fleet row alike: what is held is dropped (a machine of the fleet is
    // taken out of it, on every machine) and the fleet stops watching that endpoint (a node still heard on the LAN is known again at
    // the next look, as one to pair with). Its rows go on the next draw: what is held is read again at once, not at the 5 s look.
    Task<string?> ForgetAsync(string key, string? endpoint = null) => Tracked(() => Task.Run<string?>(async () =>
    {
        // File reads, a write and a move: off the render thread. The entry goes by its machine name (an old one by its address).
        endpoint ??= Volatile.Read(ref held).Entries.FirstOrDefault(e => string.Equals(e.Name, key, StringComparison.OrdinalIgnoreCase))?.Address ?? key;
        var (forgotten, said) = await Pilot.Commands.NodeTargets.ForgetAsync(key, client, GuiSay.Who, cts.Token);
        if (forgotten)
        {
            fleetWatch.Forget(endpoint);
            builder?.LookAgain();
        }
        chrome.Fleet.Said = said;
        view.SayStatus = said;
        Note($"pilot-gui: forget {key}: {said}");
        Redraw();
        return forgotten ? null : said;
    }), $"forget {key}");
    chrome.Fleet.OnForget = line => ForgetAsync(line.HeldName ?? line.Where, line.Where);
    // Maintenance on / off on a row's node: this window's, or a granted one, through the client its grant gives.
    chrome.Fleet.OnMaintenance = (line, on) => Tracked(async () =>
    {
        var (refused, said) = await FleetCommands.TrySetMaintenanceAsync(clients, line, on, GuiSay.Who, cts.Token);
        chrome.Fleet.Said = said.ReplaceLineEndings(" ").Trim();
        view.SayStatus = chrome.Fleet.Said;
        Note($"pilot-gui: maintenance {(on ? "on" : "off")} on {line.Where}: {chrome.Fleet.Said}");
        Redraw();
        return refused;
    }, $"maintenance {(on ? "on" : "off")} on {line.Where}");
    // Prepare to reboot, Cancel and Resume on a row's node, and the same Cancel and Resume on the band of Home and Flights (this window's node).
    chrome.Fleet.OnReboot = (line, verb) => Tracked(async () =>
    {
        var (refused, said) = await FleetCommands.TryRebootAsync(clients, line, verb, GuiSay.Who, cts.Token);
        chrome.Fleet.Said = said.ReplaceLineEndings(" ").Trim();
        view.SayStatus = chrome.Fleet.Said;
        Note($"pilot-gui: reboot {verb} on {line.Where}: {chrome.Fleet.Said}");
        Redraw();
        return refused;
    }, "reboot on a node");
    chrome.Home.OnReboot = chrome.Flights.OnReboot = verb => Tracked(async () =>
    {
        var (refused, said) = await FleetCommands.TryRebootAsync(client, verb, GuiSay.Who, cts.Token);
        Note($"pilot-gui: reboot {verb}: {said.ReplaceLineEndings(" ").Trim()}");
        Redraw();
        return refused;
    }, "reboot on this node");
    // Take another node's range for a role: this window's own node only, as the Settings page is gated.
    if (remoteEndpoint is null)
    {
        chrome.Fleet.OnTakeRange = (node, role, range, fleetRange) => Tracked(async () =>
        {
            var (refused, said) = await FleetCommands.TakeRangeAndRefreshAsync(client, feed, role, range, fleetRange, GuiSay.Who, cts.Token);
            chrome.Fleet.Said = said.ReplaceLineEndings(" ").Trim();
            view.SayStatus = chrome.Fleet.Said;
            Note($"pilot-gui: took {node.Machine}'s {role}-range {range}{(fleetRange ? " for the fleet" : "")}: {chrome.Fleet.Said}");
            Redraw();
            return refused;
        }, $"take {role}-range from {node.Where}");
    }
    // The header's Autopilot switch: this window's node, set as the person (only the person may; the node refuses anyone else).
    // The switch follows the node's own answer on the next look, never the click, so a refusal leaves it as it was. On a remote node
    // it shows the state and does not click: the node takes the setting from its own machine only, as it does every switch of the Settings page.
    if (remoteEndpoint is null)
    {
        chrome.Autopilot.OnToggle = on => Tracked(async () =>
        {
            var (refused, said) = await AutopilotCommands.TrySetAsync(client, on, GuiSay.Who, cts.Token);
            view.SayStatus = said;
            Note($"pilot-gui: {said}");
            Redraw();
            return refused;
        }, $"autopilot {(on ? "on" : "off")}");
        chrome.Autopilot.Changed = Redraw;
    }
    // The Settings page: this machine's node only, as its switches would be refused by a node on the LAN.
    if (remoteEndpoint is null)
    {
        chrome.Settings.Load = async ct => (await client.GetSettingsAsync(ct)) is { Success: true, Response: { } page }
            ? page
            : throw new InvalidOperationException("the node did not send its settings");
        chrome.Settings.LoadChecks = async (refresh, ct) => (await client.GetSetupChecksAsync(ct, refresh)) is { Success: true, Response: { } checks }
            ? checks
            : throw new InvalidOperationException("the node did not send its setup checks");
        chrome.Settings.LoadHeldChecks = async ct => (await client.GetHeldSetupChecksAsync(ct)).Response;
        chrome.Settings.LoadRemote = async (lines, ct) => (await client.GetRemoteAsync(lines, ct)).Response;
        chrome.Settings.LoadRemoteAudit = async (before, search, only, ct) => await client.GetRemoteAuditAsync(ct, before, SettingsCommands.AuditPart, search, only) is { Success: true, Response: { } part }
            ? part
            : throw new InvalidOperationException("the node did not send its audit log");
        chrome.Settings.LoadSignIn = async ct => (await client.GetSetupChecksAsync(ct, only: SignInKeys.Check)).Response?.Checks.FirstOrDefault(c => c.Key == SignInKeys.Check);
        chrome.Settings.CopyText = text => SetClipboardText(text);
        chrome.Settings.LoadRepos = async ct => (await client.GetReposAsync(ct)) is { Success: true, Response: { } repos }
            ? repos
            : throw new InvalidOperationException("the node did not list its repos");
        chrome.Settings.Send = (verb, args, ct) => SettingsCommands.SendAsync(client, verb, args, GuiSay.Who, ct);
        chrome.Settings.LoadGrants = async ct => (await client.GrantsAsync(ct)) is { Success: true, Response: { } given }
            ? given
            : throw new InvalidOperationException("the node did not send its grants");
        chrome.Settings.LoadHeld = () => Pilot.Commands.NodeTargets.Held().Entries;
        chrome.Settings.Forget = async key => await ForgetAsync(key) ?? chrome.Fleet.Said ?? "";
        chrome.Settings.Changed = Redraw;
    }
    feed.Start();

    // The window opens at once and the feed connects when the node answers; a node is started meanwhile if none runs.
    if (remoteEndpoint is null)
    {
        tracker.Run(async () =>
        {
            var (outcome, message) = await NodeLauncher.FindOrStartAsync(socketPath, namedSocket, CancellationToken.None);
            if (outcome != NodeLaunch.Found)
            {
                LogLine($"pilot-gui: {message}");
            }
            if (outcome is NodeLaunch.NamedSocketSilent or NodeLaunch.NoNodeBinary or NodeLaunch.DidNotStart)
            {
                feed.Problem = message;
            }
        }, "find or start the node");
    }
}

var announced = (string?)null;
// The pages as the builder last made them worth a frame (its Built), and its newest build either way (its Latest), which any frame
// picks up, so a frame a hover asks reads a chip's brief as it is now; here: what the render thread last drew, and the last
// built it saw; what it wanted built.
Tuple<FleetPages, FleetScreen>? drawnBuilt = null;
Tuple<FleetPages, FleetScreen>? seenBuilt = null;
(PilotPage, int) drawnWanted = default;
bool drawnWantsHistory = false;
// Console lines from the render thread go through one writer task: a console write blocks (a parent console in
// selection mode holds it), and nothing on the render thread may.
var console = System.Threading.Channels.Channel.CreateUnbounded<string>(new System.Threading.Channels.UnboundedChannelOptions { SingleReader = true });
_ = Task.Run(async () =>
{
    await foreach (var line in console.Reader.ReadAllAsync())
    {
        Note(line);
    }
});
void Say(string line) => console.Writer.TryWrite(line);
// Every fault the live text check finds is a console line, a card or not (with no node connected it is all there is).
chrome.TextCheck.Log = line => Say($"pilot-gui: {line}");
CardsScreen? cards = snapshot is null ? null : CardsScreen.From(snapshot.Cards);
// The link this window was started with, or a running one was handed, until it has opened.
Pilot.Ui.PendingLink? pendingLink = Pilot.Ui.PilotLink.TryParse(linkArgument, out var startLink) ? new Pilot.Ui.PendingLink(startLink, TimeProvider.System) : null;
// The card a start or handed link names, asked of its node at once with card-show, so the panel shows it before the first snapshot (PIL1716).
Pilot.Ui.LinkCardFetch? linkFetch = null;
// What a link's fetch asks: this window's own node for a link with no ?node=, else the node the name picks among the nodes the window knows (null
// while it knows none such: the fetch tries again each frame, and the link's own wait for the snapshot covers the time).
Pilot.Ui.LinkCardFetch.Send? CardSendFor(string? node)
{
    var to = client;
    if (node is not null)
    {
        var found = chrome.Nodes.Choices.FirstOrDefault(c => c.Name.Equals(node, StringComparison.OrdinalIgnoreCase) || c.Key.Equals(node, StringComparison.OrdinalIgnoreCase) || (c.HeldName?.Equals(node, StringComparison.OrdinalIgnoreCase) ?? false));
        to = found is null ? null : clients?.For(found, command: false);
    }
    return to is null ? null : to.ShowCardAsync;
}
void AskLinkCard()
{
    if (linkFetch?.TryAsk(CardSendFor, Pilot.Ui.PendingLink.Deadline) is { } asking)
    {
        tracker.Run(async () =>
        {
            await asking;
            Redraw();
        }, "card link fetch");
    }
}
void FetchLinkCard(Pilot.Ui.PilotLink link, string how, long? startedAt = null)
{
    // A card link is fetched; any other link taken now ends the fetch of an earlier card link, so its late answer says nothing about this one.
    linkFetch = link.Kind == Pilot.Ui.PilotLinkKind.Card && link.CardId is not null ? new Pilot.Ui.LinkCardFetch(link, TimeProvider.System, how, startedAt) : null;
    AskLinkCard();
}
if (pendingLink is { } startPending)
{
    // The click-to-card time counts from the process start, not from here (the window and renderer come up first).
    var sinceProcessStart = System.DateTime.Now -System.Diagnostics.Process.GetCurrentProcess().StartTime;
    FetchLinkCard(startPending.Link, "start", TimeProvider.System.GetTimestamp() - (long)(sinceProcessStart.TotalSeconds * TimeProvider.System.TimestampFrequency));
}
JobsScreen? jobs = snapshot is null ? null : new JobsScreen(JobLine.Build(snapshot.Jobs, snapshot.At), screen.Source, snapshot.At);
FleetScreen? fleet = null;
ReposScreen? repos = null;
IdeasScreen? ideas = snapshot is null ? null : new IdeasScreen(snapshot.Ideas, [.. snapshot.Cards.Where(IdeasScreen.IsAsk)], [], screen.Source, snapshot.At) { Flights = snapshot.Flights, Milestones = snapshot.Milestones, Issues = snapshot.Issues };
IReadOnlyList<MachineLine>? machines = null;
PullRequestsScreen? pullRequests = null;
// A snapshot file's spend, if it holds any: what the page shows without a node.
SpendScreen? fileSpend = snapshot?.Spend is { } fileData ? SpendScreen.From(fileData, "today", screen.Source, snapshot.At) : null;
if (fileSpend is not null && snapshot?.Spend is { } snapshotSpend)
{
    chrome.Spend.OnWindow = window => fileSpend = SpendScreen.From(snapshotSpend, window, screen.Source, snapshot.At);
    chrome.Flights.Spend = snapshotSpend.Flights;
    chrome.Home.Today = snapshotSpend.Reports.FirstOrDefault(r => r.Window == "today");
}
FlightsScreen? flights = snapshot is null ? null : new FlightsScreen(FlightLine.Build(snapshot.Flights, snapshot.Sessions, snapshot.At, snapshot.Legs, snapshot.Admission), screen.Source, snapshot.At) { Admission = snapshot.Admission, Rounds = PrRoundLine.Build(snapshot.PrReviews, snapshot.Sessions) };
// A card about a leg opens its worker's transcript from the moment the card was raised.
chrome.LinkCardTranscripts(() => screen, () => flights ?? new FlightsScreen([], screen.Source, screen.AsOf), jobs: () => jobs ?? new JobsScreen([], screen.Source, screen.AsOf));
chrome.LinkRepos();
chrome.LinkPullRequests();
// The Fleet page's "N waiting on you" opens those sessions on the Sessions page.
chrome.LinkFleet();
// The pages, built off the render thread: every node's rows merged, filtered and ordered, the Fleet page's summaries, and
// the five-second look at who is in the fleet (a file read and the LAN). Each frame built them all, under each feed's lock,
// so a burst of events (181 archived on DE1, 2026-10-24) kept frames at full cost back to back and the window stalled. Built
// again when a node's version moves (at most every 100 ms through a burst), when the render thread asks (a page switch, a
// node pick: at once), or every second (the "ago" column; on Home only when a clock word it shows turns over); the render
// thread only picks up the last one made.
if (feed is not null)
{
    // Starts the builder (PageBuilder.cs): it wakes on the feeds' changes, the render thread's asks and its own once-a-second look.
    builder = new PageBuilder<VulkanContext>(feed, fleetWatch, chrome, frameWatch, TimeProvider.System, nodeWhere, CanCommand, () => Volatile.Read(ref held).Entries,
        lookAtFleet: () =>
        {
            clients?.Refresh();
            var store = Pilot.Commands.NodeTargets.Held();
            Volatile.Write(ref held, new HeldView(store.Entries));
            // The ssh-nodes.json entries are read with the grants, here off the render thread.
            var sshNodes = Pilot.Commands.NodeTargets.SshFile.Read();
            fleetWatch.KnowSsh(sshNodes);
            fleetWatch.KnowHeld(held);
            fleetWatch.Know(HeldView.Known(held.Entries, chrome.Flights.Lan?.Nodes ?? [], sshNodes));
        },
        () => Volatile.Read(ref lightShown), Ask, Say, chrome.Page, cts.Token);
    builder.Tokens = () => spendReads?.Tokens;
    builder.DeclareTimeDriven = turn =>
    {
        Volatile.Write(ref declaredTurnTicks, turn?.Ticks ?? 0);
        loop.Wake();
    };
    builder.Pace = () => Volatile.Read(ref pacedTicks) is > 0 and var ticks ? TimeSpan.FromTicks(ticks) : null;
    _ = builder.Start();
}
loop.OnResize = (w, h) =>
{
    // Every box known is of the old size: the next frame and the asks before it are full.
    damage.Resized();
    width = (int)w;
    height = (int)h;
    chrome.DpiScale = window.DisplayScale;
};
loop.OnRender = () =>
{
    // This thread is the render thread: a screen built on it is counted (RenderThread), and the first is logged with its stack.
    RenderThread.Mark();
    // The one slow-frame reporter: the whole of the frame is timed, the build pickup included.
    var started = System.Diagnostics.Stopwatch.GetTimestamp();
    // The render thread's own stage recorder (#193): the chrome and its widgets record into it, FrameWatch.Frame reads and clears it.
    var stages = FrameStages.Current ??= new FrameStages();
    try
    {
        RenderFrame();
    }
    finally
    {
        damage.Drawn();
        frameWatch.Frame(System.Diagnostics.Stopwatch.GetElapsedTime(started), chrome.Page, () => $"{WhatRendered()}: {screen.Lines.Count} sessions, {flights?.Lines.Count ?? 0} flights, {cards?.Open.Count ?? 0} open cards", stages);
    }
};
void RenderFrame()
{
    var frameStarted = System.Diagnostics.Stopwatch.GetTimestamp();
    // A desktop accent or mode change since the last frame: applied here on the UI thread from AppShell's in-memory snapshot (no registry read).
    if (Interlocked.Exchange(ref desktopChanged, 0) == 1)
    {
        var look = DesktopLookNow();
        if (desktopFollow.Apply(look) is { } change)
        {
            LogLine(change.Describe(look));
            loop.BackgroundColor = Pilot.Ui.Palette.Standard.Ground;
            if (change.TextScale)
            {
                // The layout scale changed: every view re-lays out on this frame (the same invalidation a DPI change makes).
                chrome.TextScale = look.TextScale;
            }
            Redraw();
        }
    }
    // The background work clicks started: a fault it did not expect is logged here, once, instead of vanishing.
    if (tracker.ProcessCompletions(logger))
    {
        Redraw();
    }
    if (builder is not null)
    {
        // The pages are the builder's (above), made off this thread: here they are only picked up. A page switch or a node
        // pick asks for a build at once rather than at the builder's next look; so does a view that now wants history.
        var wanted = (chrome.Page, chrome.Nodes.Revision);
        var wantsHistory = chrome.WantsHistory;
        if (wanted != drawnWanted || wantsHistory != drawnWantsHistory)
        {
            drawnWanted = wanted;
            drawnWantsHistory = wantsHistory;
            builder.Ask(wanted.Page);
        }
        // The newest build, worth a frame or not: the one that asked for this frame, or a newer one.
        seenBuilt = builder.Built;
        if (builder.Latest is { } made && !ReferenceEquals(made, drawnBuilt))
        {
            drawnBuilt = made;
            var pages = made.Item1;
            screen = pages.Sessions;
            flights = pages.Flights;
            cards = pages.Cards;
            chrome.Flights.Jobs = pages.JobRows;
            jobs = pages.Jobs;
            repos = pages.Repos;
            chrome.Summaries.Shelf = pages.Summaries ?? SummaryShelf.Empty;
            machines = pages.Machines;
            ideas = pages.Ideas;
            pullRequests = pages.PullRequests;
            fleet = made.Item2;
        }
    }

    view.Ui.FrameId++;
    if (designReads is not null)
    {
        // The list is read on every page, at most every 15 s (DesignReads.Every): the Flights page's notice and the Ideas page's Link a design read it, and a
        // version published raises its toast whatever page is shown (#1196 R1.1(i)), as a landed flight's does.
        designReads.AskList();
    }
    if (designReads is not null && chrome.Page == PilotPage.Designs)
    {
        if (chrome.Designs.OpenId is { } openDesign)
        {
            designReads.AskDesign(openDesign, designReads.Page is { } shownPage && shownPage.Is(openDesign) ? shownPage.Version : null);
        }
    }
    // With the pull requests: without them the page said "not read yet" whatever the node had read, Refresh included (SE1, 2026-10-28).
    if (spendReads is not null)
    {
        // The pages ask again once their read is 30 s old, only while they are the ones shown.
        if (chrome.Page == PilotPage.Spend)
        {
            spendReads.Ask(chrome.Spend.Window, screen.Source);
        }
        if (chrome.Page == PilotPage.Flights && chrome.Flights.OpenCode is { } openCode)
        {
            spendReads.AskFlight(openCode);
        }
        chrome.Flights.Spend = spendReads.Flights;
        // The rows' tokens come from the snapshot at connect; a read repeated every 30 s keeps them current and fills a flight added since.
        if (chrome.Page is PilotPage.Flights or PilotPage.Home)
        {
            spendReads.AskTokens();
        }
        if (chrome.Page == PilotPage.Home)
        {
            spendReads.AskToday();
        }
        chrome.Home.Today = spendReads.Today;
    }
    if (decisionReads is not null)
    {
        var shown = chrome.Page == PilotPage.Flights ? chrome.Flights.OpenCode : null;
        if (shown is not null)
        {
            decisionReads.AskFlight(shown);
        }
        decisionReads.Saw(feed?.LastDecision, shown);
        chrome.Flights.Decisions = decisionReads.Flights;
    }
    // A fetched link card shows ahead of the snapshot, until the feed's view holds its id.
    var drawn = linkFetch?.Merge(cards) ?? cards;
    // The pick-up and derivations so far are the frame's first stage; the chrome records the rest.
    FrameStages.Current?.Record(FrameStage.Pickup, FrameStages.Since(frameStarted));
    chrome.Render(screen, flights, drawn, jobs, fleet, repos, pullRequests, new RectF32(0, 0, width, height), machines, ideas, spendReads?.Screen ?? fileSpend, designReads?.Screen(screen.Source, screen.AsOf, chrome.Designs.OpenId));
    // A link from a toast's click, once the chrome has the cards: a card link waits for the card itself to be in the window's cards (a part-filled
    // first snapshot is not enough), up to 10 s (#1716).
    AskLinkCard();
    if (linkFetch is { Refusal: not null, CardId: { } refusedId, RefusalSaid: false } refused && pendingLink is { } waiting && waiting.Link == refused.Link && cards?.Open.Any(c => c.Id == refusedId) != true)
    {
        // The node does not know the card, or could not be asked: said in the panel at once, with what to do.
        refused.RefusalSaid = true;
        pendingLink = null;
        Say($"pilot-gui: {chrome.SayCardRefused(refusedId)}");
        Redraw();
    }
    else if (pendingLink is { } due && due.IsDue(drawn))
    {
        pendingLink = null;
        if (chrome.OpenLink(due.Link) is { } said)
        {
            Say($"pilot-gui: {said}");
        }
        else if (linkFetch is { } opened && opened.Link == due.Link)
        {
            opened.NoteOpened();
        }
        Redraw();
    }
    // Said on the frame that drew the card, not when the link opened: the panel can hold still under the pointer, and the log then claimed a card
    // shown that stood as a dot for 10 s more (SE1, 2026-12-17).
    if (linkFetch is { AwaitsShown: true, CardId: { } awaitedId } awaited && chrome.ShowsLinkedCard(awaitedId) && awaited.ShownLine() is { } shownLine)
    {
        Say($"pilot-gui: {shownLine}");
    }
    // The hover text the router says is due, last, over everything.
    chrome.Tooltips.Render(router.Tooltip, new RectF32(0, 0, width, height));
    router.AfterPaint();

    // Say which session is selected whenever it changes, so stdout follows what the window shows.
    if (view.SelectedId != announced && view.Selected >= 0 && view.Selected < screen.Lines.Count)
    {
        announced = view.SelectedId;
        Say($"pilot-gui: selected {screen.Lines[view.Selected].ToDumpLine()}");
    }
}
TimeSpan? appliedTurn = null;
loop.CheckNeedsRedraw = () =>
{
    // The shown page's clock words turn over at the interval the builder declared (the frame schedule is told from this thread only).
    var declared = Volatile.Read(ref declaredTurnTicks) is var turnTicks and > 0 ? TimeSpan.FromTicks(turnTicks) : null as TimeSpan?;
    if (declared != appliedTurn)
    {
        appliedTurn = declared;
        loop.TimeDrivenInterval = declared;
    }
    // Asked again after FrameDamage.IdleWhileNothingOwed while nothing below is owed, and at the next refresh while something is (a glyph
    // still being rasterised, a toast fading, a tooltip due). What changes on another thread wakes the loop itself (Redraw), so
    // this bounds only what is polled here: a second launch's hand-off and a font atlas filling, each seen within a quarter
    // second. A resting pointer is looked at again when its tooltip would fall due, so a tooltip is not late by the rest, and a card a link
    // lit ends on its deadline, which no event says: the check is asked again just past it, and the frame that ends it is owed then.
    var lit = chrome.HighlightOwes();
    loop.IdleCheckInterval = damage.Idle(router.TooltipDelay, lit is { Due: false } waiting ? waiting.Wait : null);
    while (gate?.TryDequeue(out var handed) == true)
    {
        window.Activate();
        // The second launch's link (a toast's click): opened on the next frame, with the cards that window already holds.
        if (Pilot.Ui.PilotLink.TryParse(handed.Payload, out var handedLink))
        {
            pendingLink = new Pilot.Ui.PendingLink(handedLink, TimeProvider.System);
            FetchLinkCard(handedLink, "hand-off");
        }
        Say("pilot-gui: another launch asked for this window; raised it.");
        frameWatch.Asked(FrameCause.Handoff);
        return true;
    }

    // New pages from the builder worth a frame (it also asks for the frame itself).
    if (builder is not null && !ReferenceEquals(builder.Built, seenBuilt))
    {
        return true;
    }

    // What is owed here, each with the rectangle it changed (FrameDamage): a narrow one is stated to the loop and the check answers false for it; any
    // that cannot say what it changed (glyphs filling, a box not known, the first frame, a resize) makes the check answer true, and the frame is full.
    var windowRect = new RectF32(0, 0, width, height);
    var tooltipOwed = router.TooltipNeedsFrame;
    var owes = new FrameOwes(renderer.FontAtlasDirty, tooltipOwed, chrome.Notifications.HoverPending, chrome.Notifications.ToastFading, lit is { Due: true });
    var boxes = new FrameBoxes(
        tooltipOwed ? chrome.Tooltips.Changed(router.Tooltip, windowRect) : null,
        chrome.Boxes.Hover(NotificationsHost.Style.BarWidth * chrome.LayoutScale),
        chrome.Boxes.Toasts, chrome.Boxes.Card, chrome.Boxes.Light);
    var asks = damage.Poll(owes, boxes);
    var full = false;
    foreach (var ask in asks)
    {
        frameWatch.Asked(ask.Cause);
        if (ask.Changed is { } changed)
        {
            loop.RequestRedraw(changed);
        }
        else
        {
            full = true;
        }
    }
    if (asks.Count > 0)
    {
        loop.IdleCheckInterval = TimeSpan.Zero;
    }
    return full;
};
#if PILOT_DEBUG_INSPECTOR
// The live UI inspector (every Debug build: sibling source or the .Debug twin packages): an agent finds this window, reads its regions
// and screenshots the real swapchain, which the CPU --capture never shows.
using var inspector = DebugInspector.Attach(loop, new DebugInspectorOptions
{
    AppName = "pilot",
    WindowTitle = () => Title,
    GetRegions = () =>
    {
        var regions = new List<ClickableRegion>();
        foreach (var widget in chrome.Widgets)
        {
            widget.CollectPaintedRegions(regions);
        }
        return regions;
    },
    // The text faults of the page shown, found by the one TextOverlap check (PageFaults), as flat values: faults is a JSON array a tool parses.
    AppState = state =>
    {
        var shown = chrome.Faults();
        state.Set("page", shown.Page);
        state.Set("pages", string.Join(", ", Pilot.Ui.PilotPageNames.Names));
        state.Set("window", shown.WindowText);
        // So a tool that sizes the window can put it back (pilot gui overlaps): maximised again, or its own size.
        state.Set("maximized", window.IsMaximized);
        state.Set("pageSize", shown.PageSizeText);
        state.Set("dpi", shown.Dpi);
        state.Set("faultCount", shown.Count);
        state.Set("faults", shown.FaultsJson());
    },
    // The arranged nodes of everything the window painted: the rail, the page and the panel beside it.
    GetLayout = () =>
    {
        var nodes = new List<DIR.Lib.Layout.ArrangedNode<float>>();
        foreach (var widget in chrome.Widgets)
        {
            widget.CollectPaintedNodes(nodes);
        }
        return nodes;
    },
    // "page" takes the window to a page by name ({"page":"settings"}); an unknown name is refused with the names that exist.
    SignalFactories = new Dictionary<string, Action<System.Text.Json.JsonElement>>
    {
        ["page"] = args =>
        {
            if (!chrome.TryShow(args.OptString("page") ?? args.OptString("name"), out var refusal))
            {
                throw new ArgumentException(refusal);
            }
        },
    },
});
#endif

// The window's own Back and Forward (Alt+Left, Alt+Right, the mouse's back and forward buttons) come ahead of the router, so
// they work whatever is painted under the pointer or has the keyboard. SDL's X1 and X2 buttons arrive as MouseButton.Back and Forward.
loop.OnKeyDown = key => chrome.HandleInput(key) || router.Handle(key);
// A key's release and a pinch go to the chrome too: Space held moves the Flights map, and a pinch zooms it.
loop.OnKeyUp = key => chrome.HandleInput(key);
loop.OnPinch = (scale, x, y, source) => chrome.HandleInput(new InputEvent.Pinch(scale, x, y) { Source = source });
loop.OnTextInput = text => router.Handle(new InputEvent.TextInput(text));
// The cursor is the regions' (a button or a link says the hand), asked on every move rather than after a paint: a move
// over inert chrome draws no frame. Cached so a move within one region costs no SDL call. As FC.SDK.Viewer does.
var shownCursor = CursorKind.Default;
loop.OnPointerInput = evt =>
{
    if (evt is InputEvent.MouseMove move)
    {
        chrome.Pointer = (move.X, move.Y);
        damage.PointerMoved();
    }
    var handled = chrome.HandleInput(evt) || router.Handle(evt);
    if (evt is InputEvent.MouseMove moved)
    {
        var cursor = router.CursorAt(moved.X, moved.Y) ?? CursorKind.Default;
        if (cursor != shownCursor)
        {
            shownCursor = cursor;
            window.SetSystemCursor(cursor.ToSystemCursor);
        }
    }
    return handled;
};

Note($"pilot-gui {NodeFeed.ClientVersion}: window \"{Title}\" open (pid {Environment.ProcessId}, from {AppContext.BaseDirectory}), {width}x{height} px at scale {window.DisplayScale:0.##}");
Note(snapshot is null
    ? $"pilot-gui: live from the node on {nodeWhere}"
    : $"pilot-gui: showing {screen.Summary} from {screen.Source}, as of {snapshot.At.UtcDateTime:yyyy-MM-dd HH:mm:ss} UTC");
Note(snapshot is null
    ? "pilot-gui: Up/Down or a click select a session; type in the bar at the foot and Enter says it; close the window to quit."
    : "pilot-gui: Up/Down select a row; close the window to quit.");
// --page opens the window on that page: how a frame or idle measurement of one page starts, the same way every time (pilot #1443).
if (options.PageGiven)
{
    chrome.Show(options.Page);
}
if (options.ExitAfter is { } after)
{
    Note($"pilot-gui: closing by itself after {after.TotalSeconds:0.##}s (--exit-after)");
    cts.CancelAfter(after);
}

loop.Run(cts.Token);
// The renderer's drain (SdlVulkan.Renderer 7.106), the one every app on it shares; its lines go to gui.log through the logger (#1213).
SdlVulkan.Renderer.ShutdownDrain.PumpUntilComplete(loop, ShutDownAsync(), TimeProvider.System, logger);
if (restarting && Environment.ProcessPath is { } self)
{
    // The gate first: held, the new window would hand off to this one and leave. The binary at this path is the new one,
    // the node's update having moved the running one aside.
    gate?.Dispose();
    // This window ends at once, so only its own start can keep its number for the new one (#2299).
    using var successor = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(self, args) { UseShellExecute = false });
    StarterNumber.KeepIn(successor);
    Note($"pilot-gui: window closed; started again on {self}.");
    return 0;
}
Note((cts.IsCancellationRequested ? "pilot-gui: --exit-after reached; window closed." : "pilot-gui: window closed.") + $" {frameWatch.Frames} frames drawn; {frameWatch.Builds.Count} page builds, {frameWatch.Builds.Took.TotalSeconds:0.##} s building;"
    + $" GC {GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)} (gen 0/1/2), {GC.GetTotalAllocatedBytes() >> 20} MB allocated, {GC.GetTotalPauseDuration().TotalSeconds:0.##} s paused.");
return 0;

// Shutdown, with the loop pumping (ShutdownDrain): the tracked work first, so nothing is still starting what is about to
// be disposed; then the LAN watch it started, then the fleet's feeds and the window's own.
async Task ShutDownAsync()
{
    await cts.CancelAsync();
    try
    {
        await tracker.DrainAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }
    catch (TimeoutException)
    {
        LogLine($"pilot-gui: {tracker.PendingCount} background task(s) still running after 5 s; closing anyway");
    }
    if (chrome.Flights.Lan is { } lan)
    {
        await lan.DisposeAsync();
    }
    await fleetWatch.DisposeAsync();
    if (feed is not null)
    {
        await feed.DisposeAsync();
    }
}
