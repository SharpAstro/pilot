using System.CommandLine;
using System.Text;
using Console.Lib;
using DIR.Lib;
using Pilot.Commands;
using Pilot.Contracts;

// pilot-tui: the dashboard in a terminal. The GUI's own pages and panels (Pilot.Ui), their trees arranged in cells by
// Console.Lib rather than painted on pixels: every page of the bar, and the watchtower's panel with its cards, all live from
// this machine's node or one on the LAN. A bar of pages runs along the top, each with its key: the GUI's Ctrl+digit order as
// plain digits, 1 Home, 2 Chat, 3 Sessions, 4 Flights, 5 Repos, 6 Background tasks, 7 Fleet, 8 Settings, 9 Pull requests,
// 0 Ideas, $ Spend, d Designs and n Notifications.
var nodeOption = new Option<string?>("--node") { Description = "A node on the LAN: host:port, or its name (SE1) or host; else PILOT_NODE, else this machine's" };
var socketOption = new Option<string?>("--node-socket") { Description = "This machine's node's socket; else PILOT_NODE_SOCKET, else this user's default" };
var glyphsOption = new Option<string?>("--glyphs") { Description = $"The bar's glyphs: auto (emoji where the terminal draws them two cells wide), emoji or initials; else {TerminalRail.GlyphsVariable}, else auto" };
var root = new RootCommand("pilot's dashboard in a terminal: 1 home, 2 chat, 3 sessions, 4 flights, 5 repos, 6 background tasks, 7 fleet, 8 settings, 9 pull requests, 0 ideas, $ spend, d designs, Alt+Left or Backspace back and Alt+Right forward, Ctrl+T the chat with the watchtower, p a pairing that waits, q quits")
{
    Options = { nodeOption, socketOption, glyphsOption },
};
var parsed = root.Parse(args);
if (parsed.Errors.Count > 0 || parsed.Action is System.CommandLine.Help.HelpAction)
{
    return parsed.Invoke();
}

var glyphsText = parsed.GetValue(glyphsOption) ?? Environment.GetEnvironmentVariable(TerminalRail.GlyphsVariable);
var parsedGlyphs = TerminalRail.Parse(glyphsText);
if (glyphsText is { Length: > 0 } && parsedGlyphs is null)
{
    System.Console.Error.WriteLine($"pilot-tui: --glyphs is auto, emoji or initials, not '{glyphsText}'");
    return 2;
}
var glyphMode = TerminalRail.Resolve(parsedGlyphs ?? GlyphMode.Auto, name => Environment.GetEnvironmentVariable(name));

var nodeTarget = parsed.GetValue(nodeOption) ?? (Environment.GetEnvironmentVariable(NodeTargets.EnvironmentVariable) is { Length: > 0 } env ? env : null);
// A name (DE1) is found on the LAN as the CLI finds it; one no node announces is refused, not taken for this machine.
string? remote = null;
// The same node as it is connected to: with a paired one's name (SE1@host:port), which the address alone would lose.
string? remoteTarget = null;
if (nodeTarget is not null)
{
    var (resolved, _, unknown) = await NodeTargets.ResolveAsync(nodeTarget, CancellationToken.None);
    if (unknown is not null)
    {
        System.Console.Error.WriteLine($"pilot-tui: {unknown}");
        return 2;
    }
    (remote, remoteTarget) = resolved is not null && NodeClient.IsEndpoint(resolved, out var endpoint)
        ? (endpoint, await NodeTargets.NamedAsync(resolved, CancellationToken.None))
        : (null, null);
}
string[] nodeArgs = remoteTarget is not null ? ["--node", remoteTarget] : ["--node-socket", NodeSocket.Resolve(parsed.GetValue(socketOption))];
const string Who = "tui";

// A command for another machine says there who this machine's node saw at this window.
NodeClient.WindowSocket = NodeSocket.Resolve(parsed.GetValue(socketOption));
NodeTargets.Remotely = new OwnNodeWay(NodeClient.WindowSocket);
// What the terminal hears of the nodes on the LAN, once it listens: where its connections to paired machines look for one that has moved.
LanWatch? lanWatch = null;
var heard = LanWatch.Heard(() => Volatile.Read(ref lanWatch));
// No remote is this machine's socket: PILOT_NODE is folded into nodeTarget already, so it is not read again.
using var client = NodeTargets.Connect(remoteTarget, parsed.GetValue(socketOption), here: remoteTarget is null, discover: heard);
await using var feed = NodeFeed.For(client, ClientKinds.Tui);
// The fleet beyond this node: every node paired with or granted to this user, watched on its own stream, its rows merged into
// every page; the Fleet page also has a row for each one heard on the LAN that is not.
var whereabouts = Whereabouts.Of(NodeTargets.Held(), heard);
await using var fleetWatch = new FleetWatch(whereabouts);
var fleetKnownAt = DateTimeOffset.MinValue;
// The grants held, found by a node's machine name (its address only for an old entry), so a node on a new network keeps its grant.
var held = HeldView.None;
bool CanCommand(string where, string? name) => string.Equals(where, remote, StringComparison.OrdinalIgnoreCase) || held.Holds(where, name);
// A row's command goes to the node it came from: this terminal's client for its own, the grant's for another's.
using var clients = new FleetClients(client, where => CanCommand(where, null), grantedByName: CanCommand, whereabouts: whereabouts);
var nodeWhere = remote ?? client.SocketPath;

// The views are the GUI's, generic over the surface; their renderer is never painted with here (the trees are arranged
// in cells), so a one-pixel CPU surface stands in for it.
using var vessel = new RgbaImageRenderer(1, 1);
var sessions = new SessionsView<RgbaImage>(vessel) { CanSay = true };
var chrome = new PilotChrome<RgbaImage>(vessel, sessions);
// Each node streamed from is told when the Pull requests page or Home is shown and when it is left, so its PR watch reads every
// minute, and its machine sampler every 5 s, only meanwhile. The first page is shown with no switch, so it is said here.
chrome.OnPageShown = page =>
{
    feed.SayPage(page);
    fleetWatch.SayPage(page);
};
chrome.OnPageShown(chrome.SaidPage);
// History (PIL1723): the feed starts with what is in play; a jump to a row it lacks asks the node for the rest.
chrome.OnNeedHistory = () =>
{
    feed.NeedHistory();
    fleetWatch.NeedHistory();
};
chrome.HistoryHere = () => feed.HistoryHere && fleetWatch.HistoryHere;
// The node skips the normal desktop toasts while this window shows the cards (its For you bar or the Notifications page is open).
chrome.OnCardsShown = shows =>
{
    feed.SayShowsCards(shows);
    fleetWatch.SayShowsCards(shows);
};
chrome.OnCardsShown(chrome.ClientShowsCards);
var flights = chrome.Flights;
chrome.ForTerminal(); // cells cannot draw an arrow or columns of cards: the terminal keeps the lists, and its choice lists are numbered and have keys
var jobs = chrome.Jobs;
var repos = chrome.Repos;
var pullRequests = chrome.PullRequests;
var home = chrome.Home;
var fleet = chrome.Fleet;
var settings = chrome.Settings;
var cards = chrome.Cards;
var chat = chrome.Chat;
chat.Cells = true;
// No scroll bar is drawn in a terminal, and the engine would reserve 6 columns for each beside an overflowing list.
chrome.WithoutScrollBars();
var focus = sessions.Ui.Focus;
var tracker = new BackgroundTaskTracker();
using var stop = new CancellationTokenSource();
var dirty = true;
void Redraw() => dirty = true;
// Every event goes through DIR.Lib's router on the arranged cell tree (Console.Lib's CellInputSurface declares what the frame painted).
var surface = new CellInputSurface(sessions.Ui);
var input = new TerminalInput<RgbaImage>(chrome, sessions, focus, Redraw, stop.Cancel)
{
    Router = CellInputRouter.Create(surface, tracker, Redraw),
};

// A link, and a file or a folder of this machine's node, opened as the window opens them, off the input's thread.
chrome.LinkAway(ownMachine: remote is null, off: (open, what) => tracker.Run(async () =>
{
    await Task.Run(open);
    Redraw();
}, what), opened: what => flights.Say($"opened {what}"));

// The same wiring as the window's: a verb on the node for each button, and Plan a leg said in the chat.
flights.CanCommand = true;
// The LAN as the dashboard sees it, discovering from the start.
_ = Task.Run(async () =>
{
    try
    {
        flights.Lan = await LanWatch.StartAsync(stop.Token);
        Volatile.Write(ref lanWatch, flights.Lan);
        Redraw();
    }
    catch (Exception ex) when (ex is System.Net.Sockets.SocketException or InvalidOperationException)
    {
        flights.Say($"the LAN cannot be watched: {ex.Message}");
    }
});
flights.Wizard.LoadRepos = async ct => (await client.GetReposAsync(ct)) is { Success: true, Response: { } repos }
    ? repos
    : throw new InvalidOperationException("the node did not list its repos");
flights.Wizard.LoadIssues = async (path, ct) => (await client.GetIssuesAsync(path, ct)) is { Success: true, Response: { } issues }
    ? issues
    : throw new InvalidOperationException("the node could not list the issues");
flights.Wizard.Create = async picks =>
{
    var said = await NewFlights.CreateAsync(client, picks, Who, stop.Token);
    flights.Say(said);
    return said;
};
flights.Wizard.CreateIssue = (path, title, body) => RepoActions.CreateIssueAsync(client, path, title, body, Who, stop.Token);
flights.Wizard.Changed = Redraw;
repos.SyncRepos = async ct =>
{
    return await RepoActions.SyncAsync(client, Who, ct);
};
repos.SetupRepo = (path, ct) => RepoActions.SetupAsync(client, path, Who, ct);
repos.Tracker = tracker;
repos.Changed = Redraw;
// The Pull requests page's Refresh asks the node to read GitHub now; the row comes back on the event stream.
pullRequests.OnRefresh = async ct =>
{
    var result = (await client.SendAsync(new CommandRequest { Verb = Verbs.RefreshPullRequests, Target = Verbs.NodeTarget, Who = Who }, ct)).Response;
    if (result is not { Ok: true })
    {
        throw new InvalidOperationException(result?.Error ?? "the node did not answer");
    }
};
pullRequests.Changed = Redraw;
// A row's Review is `pilot review pr` on this node, and Address review on a PR no flight owns is `pilot review fix` (fix-pr), as in the
// window. The view hides a button whose hook is null, so pilot-tui showed neither until these were wired here too.
pullRequests.OnReview = async (pr, ct) => Refused((await client.SendAsync(DashboardCommands.ReviewPrRequest(pr, Who), ct)));
pullRequests.OnFixReview = async (pr, ct) => Refused((await client.SendAsync(DashboardCommands.FixPrRequest(pr, Who), ct)));
// A press of a button that asks the node answers with the node's refusal in its words, or null when it took it: the page says
// working at once and the outcome where it was pressed.
flights.Changed = Redraw;
sessions.Changed = Redraw;
flights.OnAction = action => Task.Run<string?>(async () =>
    clients.For(action.Node) is { } to ? await DashboardCommands.TryActAsync(to, action, Who, stop.Token, envelope => clients.NoteRefusal(action.Node, envelope)) : FleetClients.WatchOnly(action.Node));
flights.OnReadArchived = (node, offset, count) => Task.Run(async () =>
    clients.For(node, command: false) is { } to ? await DashboardCommands.ReadArchivedAsync(to, offset, count, Who, stop.Token, envelope => clients.NoteRefusal(node, envelope)) : (null, FleetClients.WatchOnly(node)));
sessions.Transcript.Load = async (rowId, agent, after, ct) => (clients.For(sessions.Transcript.Node, command: false) is { } reader ? await reader.GetTranscriptAsync(rowId, after, ct, agent) : null) is { Success: true, Response: { } page }
    ? page
    : throw new InvalidOperationException("the node has no transcript for this session");
sessions.Transcript.Changed = Redraw;
NodeInfo? nodeInfo = null;
chrome.About.Facts = () => AboutFacts.For("pilot-tui", nodeInfo, client.SocketPath);
chrome.About.KeyList = AboutCard.TerminalKeys;
// A terminal can be shorter than the card, which drops its last rows: the keys come first, so a short one keeps them.
chrome.About.KeysFirst = true;
chrome.About.Opening = () => _ = Task.Run(async () =>
{
    try
    {
        nodeInfo = await client.GetNodeAsync(stop.Token);
    }
    catch (Exception ex) when (ex is HttpRequestException or IOException)
    {
    }
    Redraw();
});
sessions.OnAction = action => Task.Run<string?>(async () =>
    clients.For(action.Node) is { } to ? await DashboardCommands.TryActAsync(to, action, Who, stop.Token, envelope => clients.NoteRefusal(action.Node, envelope)) : FleetClients.WatchOnly(action.Node));
Task<string?> SayTo(SessionLine line, string text) => Task.Run<string?>(async () =>
    clients.For(line.Node) is { } to
        ? await DashboardCommands.AskAsync(to, new CommandRequest { Verb = Verbs.Say, Target = Verbs.SessionTarget(line.Row.Id), Args = [text], Who = Who }, stop.Token, envelope => clients.NoteRefusal(line.Node, envelope))
        : FleetClients.WatchOnly(line.Node));
sessions.OnSay = SayTo;
sessions.OnSayAll = SayTo;
async Task CardAsync(string verb, CardRow card, string[] cardArgs, string action)
{
    // One press of a card at a time, as in the window: the button pressed says "…" until the node has answered, and a second press sends nothing (a code typed twice would cost a second try).
    if (cards.WorkingOn(card) is not null)
    {
        if (verb == Verbs.Dismiss)
        {
            cards.NoteNotSent(card);
        }
        return;
    }
    cards.NoteWorking(card, action);
    Redraw();
    try
    {
        await SendCardAsync(verb, card, cardArgs);
    }
    finally
    {
        cards.NoteWorking(card, null);
        Redraw();
    }
}
async Task SendCardAsync(string verb, CardRow card, string[] cardArgs)
{
    // A card raised on another node is answered there. Every outcome is said on the card too, as the GUI does: a Dismiss hides its
    // card from the click, and only a refusal said on it brings a refused one back (PIL853).
    var node = cards.NodeOf(card);
    var to = clients.For(node);
    // A press that joined an answer already underway is said as such (#792).
    string? joined = null;
    var refused = await CardCommands.SendAsync(cards, verb, card, cardArgs, Who, to is null ? null : to.SendAsync, FleetClients.WatchOnly(node),
        stop.Token, envelope =>
        {
            clients.NoteRefusal(node, envelope);
            joined = DashboardCommands.JoinedOf(envelope);
        });
    flights.Say($"{verb} {card.Id}: {refused ?? (joined is null ? "done" : $"joined: {joined}")}");
    Redraw();
}
cards.OnAnswer = (card, number) => _ = CardAsync(Verbs.Answer, card, [number.ToString(System.Globalization.CultureInfo.InvariantCulture)], $"card:{card.Id}:{number}");
// Own words of a list card go the way the window sends them: the choice's number, then the words.
cards.OnAnswerWords = (card, number, words) => _ = CardAsync(Verbs.Answer, card, [number.ToString(System.Globalization.CultureInfo.InvariantCulture), words], $"card:{card.Id}:{number}");
cards.OnDismiss = card => _ = CardAsync(Verbs.Dismiss, card, [], CardsView<RgbaImage>.DismissHit(card));
// A script card unfolded asks its node, a peer's too, what the script's encoded text unpacks to (#2127).
cards.FetchDecoded = (card, node, done) =>
{
    if (clients.For(node, command: false) is not { } from)
    {
        return false;
    }
    tracker.Run(async () =>
    {
        done(await LinkCardFetch.LookUpAsync(from.ShowCardAsync, card.Id, PendingLink.Deadline));
        Redraw();
    }, $"decoded files {card.Id}");
    return true;
};
cards.CanTell = true;
// The Chat page: the node's chat feed with the box that tells the watchtower; the panel's shortcut opens it with the keyboard in the box.
chat.Load = async (after, ct) => (await client.GetChatAsync(after, ct)) is { Success: true, Response: { } page }
    ? page
    : throw new InvalidOperationException("the node did not send the watchtower's chat");
chat.OnSend = async text =>
{
    var refused = await ChatCommands.TellAsync(client, text, Who, stop.Token);
    Redraw();
    return refused;
};
cards.OnCleanUp = async () =>
{
    var refused = await ChatCommands.TellAsync(client, WatchtowerAsks.CleanUp, Who, stop.Token);
    Redraw();
    return refused;
};
chat.OnSendAboutCard = async (card, node, words) =>
{
    var refused = clients.For(node) is { } to
        ? await ChatCommands.TellAboutCardAsync(to, card.Id, words, Who, stop.Token)
        : FleetClients.WatchOnly(node);
    Redraw();
    return refused;
};
chat.LoadOn = async (node, after, ct) => (clients.For(node, command: false) is { } reader ? await reader.GetChatAsync(after, ct) : null) is { Success: true, Response: { } page }
    ? page
    : throw new InvalidOperationException($"{node.Name} did not send its watchtower's chat");
chat.OnSendOn = async (node, text) =>
{
    var refused = clients.For(node) is { } to
        ? await ChatCommands.TellAsync(to, text, Who, stop.Token)
        : FleetClients.WatchOnly(node);
    Redraw();
    return refused;
};
// A card's Chat about this opens the chat of the node the card was raised on where it can be read here, else the fleet chat
// (this node's watchtower's), with the card quoted with its node.
cards.OnChatAbout = card =>
{
    var node = cards.NodeOf(card);
    chrome.Show(PilotPage.Chat);
    chat.SwitchTo(node is { Here: false } && chat.Readable(node) ? node : null);
    chat.Attach(card, node);
};
flights.OnChatAboutCard = card => cards.OnChatAbout?.Invoke(card);
// An idea's or issue's Chat about this opens the same chat, with the words that start it in the box.
chrome.Ideas.OnChatAbout = text =>
{
    chrome.Show(PilotPage.Chat);
    chat.SwitchTo(null);
    chat.Prefill(text);
};
// The Ideas page: every button is an idea verb on this terminal's node; no clipboard or image upload in a terminal.
chrome.Ideas.Send = async (verb, target, args, ct) => await IdeaCommands.SendAsync(client, verb, target, args, Who, ct);
chrome.Ideas.LoadRepos = async ct => (await client.GetReposAsync(ct)) is { Success: true, Response: { } ideaRepos }
    ? ideaRepos
    : throw new InvalidOperationException("the node did not list its repos");
chrome.Ideas.OnAnswer = cards.OnAnswer;
chrome.Ideas.Track = (run, what) => tracker.Run(run, what);
chrome.Ideas.Changed = Redraw;
// The Spend page and a flight's spend: read from the node's spend routes, again once 30 s old (see SpendReads).
var spendReads = new SpendReads(client, Redraw);
chrome.Spend.OnWindow = window => spendReads.Ask(window, feed.Screen(DateTimeOffset.UtcNow).Source, force: true);
// The Designs page: the list and an open design read through the node's designs and design-show commands, as the GUI reads them. Its prototype is played in
// this terminal's own cells (a node of the page's tree), so there are no renders to decode.
// Every node's designs, each read on its own; another node's design opens from files it sends into tui-designs (PIL1164).
var designCache = new DesignFileCache(Path.Combine(NodeSocket.DefaultDataFolder, "tui-designs"));
_ = Task.Run(designCache.Sweep);
var designReads = new DesignReads(client, Who, Redraw) { Filter = chrome.Nodes, Clients = clients, Cache = designCache };
chrome.Designs.OnOpen = id => designReads.AskDesign(id, null, force: true);
chrome.Designs.OnVersion = (id, number) => designReads.AskDesign(id, number, force: true);
// The chat with the designer under the cell view: the open design's chat feed followed while the page is open, what is typed sent as design-say. A terminal has no picture to paste.
designReads.Follow(chrome.Designs, (run, what) => tracker.Run(run, what), Redraw);
chrome.Designs.Chat.Cells = true;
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
chrome.Flights.OnSpend = code => spendReads.AskFlight(code, force: true);
chat.StoppedBySelf = Who;
chat.OnStop = async () =>
{
    var refused = await ChatCommands.StopAsync(client, Who, stop.Token);
    Redraw();
    return refused;
};
chat.OnStopOn = async node =>
{
    var refused = clients.For(node) is { } to
        ? await ChatCommands.StopAsync(to, Who, stop.Token)
        : FleetClients.WatchOnly(node);
    Redraw();
    return refused;
};
chat.OnStopSchedule = async id =>
{
    var refused = await ChatCommands.StopScheduleAsync(client, id, Who, stop.Token);
    Redraw();
    return refused;
};
chat.OnStopScheduleOn = async (node, id) =>
{
    var refused = clients.For(node) is { } to
        ? await ChatCommands.StopScheduleAsync(to, id, Who, stop.Token)
        : FleetClients.WatchOnly(node);
    Redraw();
    return refused;
};
chat.OnAnswerNow = async sendId =>
{
    var refused = await ChatCommands.AnswerNowAsync(client, sendId, Who, stop.Token);
    Redraw();
    return refused;
};
chat.OnAnswerNowOn = async (node, sendId) =>
{
    var refused = clients.For(node) is { } to
        ? await ChatCommands.AnswerNowAsync(to, sendId, Who, stop.Token)
        : FleetClients.WatchOnly(node);
    Redraw();
    return refused;
};
chat.OnSwitchModel = async pair =>
{
    var refused = await ChatCommands.SwitchModelAsync(client, pair, Who, stop.Token);
    Redraw();
    return refused;
};
chat.OnSwitchModelOn = async (node, pair) =>
{
    var refused = clients.For(node) is { } to
        ? await ChatCommands.SwitchModelAsync(to, pair, Who, stop.Token)
        : FleetClients.WatchOnly(node);
    Redraw();
    return refused;
};
chat.OnAnswerAsk = async (requestId, decision, words) =>
{
    var refused = await ChatCommands.AnswerAskAsync(client, requestId, decision, words, Who, stop.Token);
    Redraw();
    return refused;
};
chat.OnAnswerAskOn = async (node, requestId, decision, words) =>
{
    var refused = clients.For(node) is { } to
        ? await ChatCommands.AnswerAskAsync(to, requestId, decision, words, Who, stop.Token)
        : FleetClients.WatchOnly(node);
    Redraw();
    return refused;
};
chat.OnRevokeAllow = async ruleId =>
{
    var refused = await ChatCommands.RevokeAllowAsync(client, ruleId, Who, stop.Token);
    Redraw();
    return refused;
};
chat.OnRevokeAllowOn = async (node, ruleId) =>
{
    var refused = clients.For(node) is { } to
        ? await ChatCommands.RevokeAllowAsync(to, ruleId, Who, stop.Token)
        : FleetClients.WatchOnly(node);
    Redraw();
    return refused;
};
// The node says the chat changed as the watchtower's words stream: read the feed now, not at the page's next look.
feed.ChatChanged = chat.Refresh;
chat.OnRestart = async () =>
{
    var refused = await ChatCommands.RestartWatchtowerAsync(client, Who, stop.Token);
    Redraw();
    return refused;
};
chat.OnStart = async () =>
{
    var refused = await ChatCommands.StartWatchtowerAsync(client, Who, stop.Token);
    Redraw();
    return refused;
};
chat.Changed = Redraw;
// A file the watchtower names opens in an editor at its line, never by the shell; off the render thread, and what did not open is said in a toast (PIL1860).
chat.OpenFileLink = file =>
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
cards.OnChat = () =>
{
    chrome.Show(PilotPage.Chat);
    focus.Focus(chat.Input);
};
// The Background tasks page: a job's log followed while it is selected, Cancel a verb on the node.
jobs.CanCommand = true;
jobs.LoadLog = async (node, id, ct) => (await (clients.For(node, command: false) ?? throw new InvalidOperationException($"no connection to {node?.Name ?? "this node"}")).GetJobLogAsync(id, ct)) is { Success: true, Response: { } log }
    ? log
    : throw new InvalidOperationException($"the node did not send {id}'s log");
jobs.Changed = Redraw;
// Cancel is the selected job's, whose log is followed: its node's.
// The answer is the node's refusal in its words, or null when it took it; the page says working at once and the outcome beside the job's buttons.
Task<string?> JobVerb(JobRow job, string verb, string[] args) => Task.Run<string?>(async () =>
{
    var node = jobs.FollowingNode;
    return clients.For(node) is { } to
        ? await DashboardCommands.AskAsync(to, new CommandRequest { Verb = verb, Target = Verbs.JobTarget(job.Id), Args = args, Who = Who }, stop.Token, envelope => clients.NoteRefusal(node, envelope))
        : FleetClients.WatchOnly(node);
});
jobs.OnCancel = job => JobVerb(job, Verbs.CancelJob, []);
jobs.OnForceCancel = job => JobVerb(job, Verbs.CancelJob, [Verbs.ForceArg]);
jobs.OnPause = job => JobVerb(job, Verbs.PauseJob, []);
jobs.OnResume = job => JobVerb(job, Verbs.ResumeJob, []);
// The Fleet page: Pair pairs this machine with a node, as pilot connect does; the merged lists then show and steer it.
Task<string?> Connect(string where, string machine)
{
    // With the press, on the page it was made on: the pairing then opens here by itself, where its codes are typed.
    var begun = chrome.BeginPairing(machine);
    return Task.Run<string?>(async () =>
    {
        using var _ = begun;
        fleet.Said = FleetCommands.Pairing(machine, where);
        sessions.SayStatus = fleet.Said;
        Redraw();
        var (granted, said) = await DashboardCommands.TryRunAsync($"connect {where}", DashboardCommands.ConnectArgs(NodeSocket.Resolve(parsed.GetValue(socketOption))), Who, stop.Token);
        fleet.Said = FleetCommands.Paired(said);
        sessions.SayStatus = fleet.Said;
        Redraw();
        return granted ? null : fleet.Said;
    });
}
fleet.OnConnect = line => Connect(line.Where, line.Machine);
// Rows on a node this user cannot steer (its grant just went, and its rows go at the next look) have a Pair in place of their actions.
sessions.CanSteer = clients.CanSteer;
jobs.CanSteer = clients.CanSteer;
flights.CanSteer = clients.CanSteer;
cards.CanSteer = clients.CanSteer;
sessions.OnConnect = node => Connect(node.Where, node.Name);
jobs.OnConnect = node => Connect(node.Where, node.Name);
flights.OnConnect = node => Connect(node.Where, node.Name);
cards.OnConnect = node => Connect(node.Where, node.Name);
chrome.Designs.OnConnect = node => Connect(node.Where, node.Name);
// Forget, from the Settings page's held grant or an unreached Fleet row alike: what is held is dropped (a machine of the fleet is
// taken out of it, on every machine) and the fleet stops watching that endpoint (a node still heard on the LAN is known again at
// the next look, as one to pair with). Its rows go on the next draw: what is held is read again at once, not at the 5 s look.
Task<(bool Forgotten, string Said)> ForgetAsync(string key, string? endpoint = null) => Task.Run(async () =>
{
    // The entry goes by its machine name (an old one by its address).
    endpoint ??= held.Entries.FirstOrDefault(e => string.Equals(e.Name, key, StringComparison.OrdinalIgnoreCase))?.Address ?? key;
    var (forgotten, said) = await NodeTargets.ForgetAsync(key, client, Who, stop.Token);
    if (forgotten)
    {
        fleetWatch.Forget(endpoint);
        fleetKnownAt = DateTimeOffset.MinValue;
    }
    fleet.Said = said;
    sessions.SayStatus = said;
    Redraw();
    return (forgotten, said);
});
fleet.OnForget = async line => await ForgetAsync(line.HeldName ?? line.Where, line.Where) is (false, var why) ? why : null;
// Maintenance on / off on a row's node: this window's, or a granted one, through the client its grant gives.
fleet.OnMaintenance = (line, on) => Task.Run<string?>(async () =>
{
    var (refused, said) = await FleetCommands.TrySetMaintenanceAsync(clients, line, on, Who, stop.Token);
    fleet.Said = said.ReplaceLineEndings(" ").Trim();
    sessions.SayStatus = fleet.Said;
    Redraw();
    return refused;
});
// Prepare to reboot, Cancel and Resume on a row's node, and the same Cancel and Resume on the band of Home and Flights (this window's node).
fleet.OnReboot = (line, verb) => Task.Run<string?>(async () =>
{
    var (refused, said) = await FleetCommands.TryRebootAsync(clients, line, verb, Who, stop.Token);
    fleet.Said = said.ReplaceLineEndings(" ").Trim();
    sessions.SayStatus = fleet.Said;
    Redraw();
    return refused;
});
home.OnReboot = flights.OnReboot = verb => Task.Run<string?>(async () =>
{
    var (refused, _) = await FleetCommands.TryRebootAsync(client, verb, Who, stop.Token);
    Redraw();
    return refused;
});
// The Settings page: this machine's node only, as its switches would be refused by another.
if (remote is null)
{
    // Take another node's range for a role, on this window's own node.
    fleet.OnTakeRange = (node, role, range, fleetRange) => Task.Run<string?>(async () =>
    {
        var (refused, said) = await FleetCommands.TakeRangeAndRefreshAsync(client, feed, role, range, fleetRange, Who, stop.Token);
        fleet.Said = said.ReplaceLineEndings(" ").Trim();
        sessions.SayStatus = fleet.Said;
        Redraw();
        return refused;
    });
    settings.Load = async ct => (await client.GetSettingsAsync(ct)) is { Success: true, Response: { } page }
        ? page
        : throw new InvalidOperationException("the node did not send its settings");
    settings.LoadChecks = async (refresh, ct) => (await client.GetSetupChecksAsync(ct, refresh)) is { Success: true, Response: { } checks }
        ? checks
        : throw new InvalidOperationException("the node did not send its setup checks");
    settings.LoadHeldChecks = async ct => (await client.GetHeldSetupChecksAsync(ct)).Response;
    settings.LoadRemote = async (lines, ct) => (await client.GetRemoteAsync(lines, ct)).Response;
    settings.LoadRemoteAudit = async (before, search, only, ct) => await client.GetRemoteAuditAsync(ct, before, SettingsCommands.AuditPart, search, only) is { Success: true, Response: { } part }
        ? part
        : throw new InvalidOperationException("the node did not send its audit log");
    settings.LoadSignIn = async ct => (await client.GetSetupChecksAsync(ct, only: SignInKeys.Check)).Response?.Checks.FirstOrDefault(c => c.Key == SignInKeys.Check);
    settings.LoadRepos = async ct => (await client.GetReposAsync(ct)) is { Success: true, Response: { } repos }
        ? repos
        : throw new InvalidOperationException("the node did not list its repos");
    settings.Send = (verb, args, ct) => SettingsCommands.SendAsync(client, verb, args, Who, ct);
    settings.LoadGrants = async ct => (await client.GrantsAsync(ct)) is { Success: true, Response: { } given }
        ? given
        : throw new InvalidOperationException("the node did not send its grants");
    settings.LoadHeld = () => NodeTargets.Held().Entries;
    settings.Forget = async key => (await ForgetAsync(key)).Said;
    settings.Changed = Redraw;
}
feed.Start();

await using var terminal = new VirtualTerminal();
if (terminal.IsInputRedirected || terminal.IsOutputRedirected)
{
    await System.Console.Error.WriteLineAsync("pilot-tui: needs a terminal for its input and output; for a script, use pilot (pilot status, pilot cards)");
    return 2;
}
await terminal.InitAsync();
// The library's icon buttons (the For you bar's pin and open in page) take the page bar's glyphs: emoji where the bar shows emoji.
terminal.IconStyle = glyphMode == GlyphMode.Emoji ? CellIconStyle.Emoji : CellIconStyle.Plain;
terminal.EnterAlternateScreen();
terminal.EnableCellBuffer();

var page = PilotPage.Home;
// A card about a leg opens its worker's transcript from the moment the card was raised.
FleetPages? merged = null;
chrome.LinkCardTranscripts(() => merged?.Sessions ?? feed.Screen(DateTimeOffset.UtcNow), () => merged?.Flights ?? feed.Flights(DateTimeOffset.UtcNow), shown => page = shown,
    () => merged?.Jobs ?? feed.JobsPage(DateTimeOffset.UtcNow));
chrome.LinkRepos(shown => page = shown);
chrome.LinkPullRequests(shown => page = shown);
// The Fleet page's "N waiting on you" opens those sessions on the Sessions page.
chrome.LinkFleet(shown => page = shown);
// The session menu's New flight in its repo: the Flights page, with the wizard open on it.
sessions.OnNewFlight = repo =>
{
    chrome.Show(PilotPage.Flights);
    flights.Wizard.Open(repo);
};
// The Repos page's New flight: the wizard on that repo's issues.
repos.OnNewFlight = line =>
{
    chrome.Show(PilotPage.Flights);
    flights.Wizard.Open(line.Status.Path, atIssues: true);
};
var railMemory = new TerminalRail.Memory();
var arranged = System.Collections.Immutable.ImmutableArray<Layout.ArrangedNode<int>>.Empty;
var drawnVersion = -1L;
var drawnAt = DateTimeOffset.MinValue;

while (!stop.IsCancellationRequested)
{
    while (terminal.HasInput())
    {
        Handle(terminal.TryReadInput());
    }

    var now = DateTimeOffset.UtcNow;
    feed.WantHistory(chrome.WantsHistory);
    fleetWatch.WantHistory(chrome.WantsHistory);
    if (dirty || input.Router.TooltipNeedsFrame || feed.Version + fleetWatch.Version != drawnVersion || now - drawnAt >= TimeSpan.FromSeconds(1))
    {
        dirty = false;
        drawnVersion = feed.Version + fleetWatch.Version;
        // Who is in the fleet, looked at every few seconds: the grants are a file, the LAN a listener.
        if (now - fleetKnownAt >= TimeSpan.FromSeconds(5))
        {
            fleetKnownAt = now;
            clients.Refresh();
            var store = NodeTargets.Held();
            held = new HeldView(store.Entries);
            var sshNodes = NodeTargets.SshFile.Read();
            fleetWatch.KnowSsh(sshNodes);
            fleetWatch.KnowHeld(held);
            fleetWatch.Know(HeldView.Known(held.Entries, flights.Lan?.Nodes ?? [], sshNodes));
        }
        drawnAt = now;
        var (columns, rows) = terminal.Size;
        // Design units per cell, as CellMeasureContext.PixelAuthored counts them: the trees are the GUI's.
        var width = columns * 8f;
        // Every node's rows on every page, each marked with its node, as the header's node selection picks them.
        var pages = merged = fleetWatch.Pages(nodeWhere, feed, chrome.Nodes, now);
        // This node in maintenance: Home and Flights say so.
        home.Maintenance = flights.Maintenance = feed.Summary(now) is { Connected: true, Node.Maintenance: true };
        // And a reboot being made ready: the band, from the node's row.
        home.Reboot = flights.Reboot = feed.Summary(now) is { Connected: true } rebootSummary ? rebootSummary.Node?.RebootRequest : null;
        if (page == PilotPage.Spend)
        {
            spendReads.Ask(chrome.Spend.Window, pages.Sessions.Source);
        }
        // The list is read on every page, at most every 15 s (DesignReads.Every): the Ideas page's Link a design picks from it, and a version published raises its
        // toast whatever page is shown (#1196 R1.1(i)), as in the window.
        designReads.AskList();
        if (page == PilotPage.Designs)
        {
            if (chrome.Designs.OpenId is { } openDesign)
            {
                designReads.AskDesign(openDesign, designReads.Page is { } shownPage && shownPage.Is(openDesign) ? shownPage.Version : null);
            }
        }
        if (page == PilotPage.Flights && chrome.Flights.OpenCode is { } openCode)
        {
            spendReads.AskFlight(openCode);
        }
        chrome.Flights.Spend = spendReads.Flights;
        // The rows' tokens come from the snapshot at connect; a read repeated every 30 s keeps them current.
        if (page is PilotPage.Flights or PilotPage.Home)
        {
            spendReads.AskTokens();
        }
        if (spendReads.Tokens is { } tokensNow)
        {
            pages = pages with { Flights = pages.Flights.WithTokens(tokensNow) };
        }
        if (page == PilotPage.Home)
        {
            spendReads.AskToday();
        }
        chrome.Home.Today = spendReads.Today;
        // On the Chat page the panel drops its "Chat with the watchtower" foot, as the window's does: the page is that chat.
        cards.OnChatPage = page == PilotPage.Chat;
        // The For you bar (PIL1184) is the window's too: it is collapsed (an edge strip), open over the page's right side, or docked beside the page
        // (the page is the columns less the bar's), as the pin in its header chooses. The rail's Notifications entry is the one bell. Every open card is a notification in its feed.
        var bar = chrome.Notifications;
        // Ahead of the toasts and the page: a pairing that this terminal began opens by itself, and one that is shown goes on.
        chrome.FollowPairings(pages.Cards);
        bar.Sync(pages.Cards.Open, card => cards.NodeOf(card)?.Name, now);
        chrome.Legs = LegBook.For(pages.Flights.Lines, chrome.Legs);
        // A jump to a job the feed did not hold selects it once these pages hold it, or says it is not listed (the window does this in its Render).
        chrome.SettleAwaitedJob(pages.Jobs);
        chrome.ObserveEvents(pages.Jobs, pages.Flights, designReads.Screen(pages.Sessions.Source, now, null), now);
        var cardsOver = bar.Open && (pages.Cards.HasAny || cards.CanTell && !cards.OnChatPage);
        // A list that is drawn neither in the bar nor on the Notifications page holds no keys.
        chrome.ShowLists(page, cardsOver);
        bar.RoomUnits = NotificationsHost.TerminalRoom(columns);
        var dockedBar = bar.DockedNow && cardsOver && page != PilotPage.Notifications;
        chat.CellColumns = TerminalFrame.PageColumnsWithBar(columns, bar.DockedNow, dockedBar);
        // The page's width in design units: the columns less the strip's (unpinned), the bar's (docked and shown), or every column (docked with nothing shown).
        var pageWidth = chat.CellColumns * 8f;
        if (page == PilotPage.Designs)
        {
            // The page's own room, as the Chat page's: a docked bar takes its columns, and the design's chat and cell view are sized to what is left.
            chrome.Designs.Terminal = (chat.CellColumns, rows);
        }
        var pageTree = page switch
        {
            PilotPage.Chat => chat.Tree(),
            PilotPage.Sessions => sessions.Tree(pages.Sessions),
            PilotPage.Flights => flights.WithDesigns(designReads.Screen(pages.Sessions.Source, now, null)?.Rows).Tree(pages.Flights),
            PilotPage.Repos => repos.Tree(pages.Repos ?? new ReposScreen([], pages.Sessions.Source, now)),
            PilotPage.PullRequests => pullRequests.Tree(pages.PullRequests ?? new PullRequestsScreen(null, pages.Sessions.Source, now), pageWidth),
            PilotPage.Jobs => jobs.Tree(pages.Jobs, pageWidth),
            PilotPage.Fleet => fleet.Tree(fleetWatch.Screen(nodeWhere, feed.Summary(now), CanCommand, held.Entries, now)),
            PilotPage.Ideas => chrome.Ideas.WithDesigns(designReads.Screen(pages.Sessions.Source, now, null)?.Rows).Tree(pages.Ideas ?? new IdeasScreen([], [], [], pages.Sessions.Source, now)),
            PilotPage.Spend => chrome.Spend.Tree(spendReads.Screen ?? new SpendScreen(chrome.Spend.Window, null, null, pages.Sessions.Source, now)),
            PilotPage.Designs => chrome.Designs.Tree(PilotChrome<RgbaImage>.WithIdeas(designReads.Screen(pages.Sessions.Source, now, chrome.Designs.OpenId) ?? DesignsScreen.Empty(pages.Sessions.Source, now), pages.Ideas)),
            PilotPage.Notifications => chrome.NotificationsPage.Tree(pages.Sessions.Source, now, pageWidth),
            PilotPage.Settings => settings.Tree(now, pageWidth),
            _ => home.Tree(new HomeScreen(pages.Flights, pages.Sessions, pages.Jobs, pages.Cards, pages.Machines)),
        };
        var railTree = TerminalRail.Tree(page, glyphMode, pages.Jobs, pages.Ideas, now, input.Show, railMemory, columns, input.Chords(), chrome.Notifications.Bell);
        // A glyph that changed was drawn blank for this frame (see TerminalRail.Memory): draw the next at once.
        if (railMemory.Settling)
        {
            Redraw();
        }
        var cardsScreen = pages.Cards;
        // Every frame: the terminal keeps the last title and only writes a changed one.
        terminal.Title = TerminalTitle.Of(page, TerminalTitle.NodeName(page, chat.Node, chrome.Nodes), TerminalTitle.Waiting(cards.Visible(cardsScreen)));
        flights.Jobs = pages.JobRows;
        // The cards panel stands beside the page when there is room beside a usable page, and something to show.
        // Arranged and cropped to the page and panel rects, and cut nodes of a scroll container kept whole (Console.Lib's painter and input surface clip to the viewport); the hit test reads the same tree.
        // No clear: the cell buffer diffs each frame against the last, and the tree's backgrounds cover every cell.
        arranged = TerminalFrame.Build(railTree, pageTree, cardsOver ? cards.Tree(cardsScreen) : null, columns, rows, CellMeasureContext.PixelAuthored, input.Router.Tooltip, (bar, page), chrome.Gallery.Viewer());
        TerminalFrame.Paint(terminal.HideCaret, () => CellLayout.Paint(terminal, arranged, surface));
        input.Painted();
        if (cardsOver && cards.NoteCut(arranged))
        {
            // A card text the arrange cut gets its "more" cue (or one that fits loses it): the next frame draws it.
            Redraw();
        }
        if ((chat.ParkedCaret(page, focus, arranged) ?? (page == PilotPage.Designs ? chrome.Designs.Chat.ParkedCaretEmbedded(focus, arranged) : null)) is var (caretColumn, caretRow))
        {
            // The composer is drawn from the editor's lines (CellLayout paints no text editor), so its caret is placed here.
            terminal.SetCaret(caretColumn, caretRow, CaretStyle.BlinkingBar);
        }
        terminal.Flush();
    }

    await Task.Delay(30);
}
return 0;

// A command the node refused, in its words, thrown as a page's press expects; a command it took returns.
static void Refused(ResponseEnvelope<CommandResult> envelope)
{
    var refused = !envelope.Success ? envelope.Error : envelope.Response is { Ok: false } answer ? answer.Error : null;
    if (refused is not null)
    {
        throw new InvalidOperationException(refused);
    }
}

void Handle(ConsoleInputEvent raw)
{
    input.Arranged = arranged;
    input.Handle(raw.ToCellInputEvent(terminal.CellSize), raw.KeyChar, raw.Modifiers);
}
