using System.Collections.Immutable;
using Pilot.Contracts;

namespace Pilot.Ui;

/// <summary>One connection's events, in order; null once the node closed it.</summary>
internal interface INodeEvents : IAsyncDisposable
{
    ValueTask<NodeEvent?> ReadAsync(CancellationToken cancellationToken);

    /// <summary>Tells the node which page this client shows (<see cref="ClientPages"/>); a stream that cannot say it ignores it.</summary>
    ValueTask SayPageAsync(string? page, CancellationToken cancellationToken, bool? showsCards = null) => ValueTask.CompletedTask;

    /// <summary>Asks the node for the history an in-play snapshot left out (NodeWire 35); a stream that cannot ask ignores it.</summary>
    ValueTask AskHistoryAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

    /// <summary>Whether the node is reached through the relay (<see cref="NodeClient.IsThroughRelay"/>), and so shows only what is open remotely.</summary>
    bool ThroughRelay => false;
}

/// <summary>
/// The window's copy of the node: a <see cref="NodeMirror"/> fed from the event stream on a background task, which
/// reconnects with <c>since</c> after a drop and waits for a node that is not running yet. The render loop reads it
/// through <see cref="Screen"/>, and redraws when <see cref="Version"/> moves.
/// </summary>
internal sealed class NodeFeed : IAsyncDisposable
{
    /// <summary>How long to wait before trying a node again after it went or never answered.</summary>
    public static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(2);

    /// <summary>
    /// How often a feed asks a node on another machine whether it is still there. With no answer by the next time the connection is over, and the node is looked for again: a machine that leaves the network does not say so, and may have
    /// another address by now.
    /// </summary>
    public static readonly TimeSpan KeepAlive = TimeSpan.FromSeconds(15);

    private readonly Func<long?, string?, CancellationToken, Task<INodeEvents>> _open;
    private readonly Func<string> _at;
    private readonly TimeSpan _retry;
    // The mirror is the feed thread's alone (RunAsync applies every event to it). What everyone else reads is the View it
    // last published: one immutable record swapped whole, so a reader (the page builder, a test, the TUI's loop) never waits
    // on the feed and the feed never waits on a reader. They used to share one lock, and a page built under it held up every
    // event behind it (a burst of 181 archived sessions, SE1 2026-10-24).
    private NodeMirror _mirror = new();
    private View _view;
    private readonly CancellationTokenSource _stop = new();
    private Task? _run;
    private long _version;
    private System.Collections.Immutable.ImmutableList<Action> _changed = System.Collections.Immutable.ImmutableList<Action>.Empty;

    /// <summary>
    /// Raised, on whatever thread made the change, each time <see cref="Version"/> moves (an applied event, a status, the node's version
    /// answer, a history want, a refresh). The page builder wakes on it instead of polling; a handler only signals and never builds.
    /// Added and removed lock-free (a compare-and-swap on the delegate).
    /// </summary>
    public event Action? Changed
    {
        add
        {
            if (value is { } handler)
            {
                System.Collections.Immutable.ImmutableInterlocked.Update(ref _changed, list => list.Add(handler));
            }
        }
        remove
        {
            if (value is { } handler)
            {
                System.Collections.Immutable.ImmutableInterlocked.Update(ref _changed, list => list.Remove(handler));
            }
        }
    }

    private void Bump()
    {
        Interlocked.Increment(ref _version);
        foreach (var handler in Volatile.Read(ref _changed))
        {
            handler();
        }
    }
    private DecisionRow? _lastDecision;

    /// <summary>The newest decision the stream carried, for a page showing decisions to read again; null before the first.</summary>
    public DecisionRow? LastDecision => Volatile.Read(ref _lastDecision);
    private bool _everConnected;
    private readonly Func<CancellationToken, Task<string?>>? _nodeVersion;
    private readonly Func<CancellationToken, Task<NodeInfo>>? _nodeInfo;
    // What stamps DownSince: the wall clock, a test's own where it says when a node went down.
    private readonly Func<DateTimeOffset> _clock;

    /// <summary>
    /// The node as this feed last saw it: its rows, its usage, how the connection stands, what the node said it is
    /// (<paramref name="Node"/>, its machine and account, for the fleet; <paramref name="NodeVersion"/>, as of the last
    /// connection: an update restarts the node under this window), its repos and when its stream went down
    /// (<paramref name="DownSince"/>: its first failed open, or its drop after being live; null while it is up, and before the first try failed).
    /// </summary>
    private sealed record View(
        SessionRow[] Sessions, FlightRow[] Flights, LegRow[] Legs, CardRow[] Cards, JobRow[] Jobs, UsageRow? Usage, string? Stream,
        string Status, bool Connected, NodeInfo? Node, string? NodeVersion, ReposRow? Repos, SummaryRow[] Summaries, DateTimeOffset? DownSince = null, MachineRow? Machine = null, PullRequestsRow? PullRequests = null,
        IdeaRow[]? Ideas = null, IdeaMoveRow[]? IdeaMoves = null, MilestoneRow[]? Milestones = null, IssueRow[]? Issues = null, NodeRow? Said = null, AdmissionRow? Admission = null, PrReviewRow[]? PrReviews = null,
        bool Read = false, string? Refused = null, bool ThroughRelay = false, string? NotRemotely = null);

    // The pages built from the view, each kept until a list it reads changes or (for one that counts from the clock) the second
    // turns over. The page builder asks for the same page several times a look (the Flights page four times, the sessions twice)
    // and up to ten looks a second through a node's burst, while a list changes only with the events that touch it (pilot #1443).
    private readonly Kept<SessionsScreen> _keptScreen = new();
    private readonly Kept<JobsScreen> _keptJobs = new();
    private readonly Kept<CardsScreen> _keptCards = new();
    private readonly Kept<FlightsScreen> _keptFlights = new();
    private readonly Kept<ReposScreen> _keptRepos = new();
    private readonly Kept<IdeasScreen> _keptIdeas = new();
    private readonly Kept<IReadOnlyList<SessionLine>> _keptMarkedSessions = new();
    private readonly Kept<IReadOnlyList<JobLine>> _keptMarkedJobs = new();

    /// <summary>
    /// How long a page that counts from the clock is kept before its clock words are counted again, a second by default. The GUI's page builder sets it to the
    /// interval its frames are paced at (pilot #1443): an idle page builds no more often than it draws, and a list an event changed is still built at once.
    /// </summary>
    public TimeSpan ClockGrain
    {
        get => _keptScreen.Grain;
        set
        {
            _keptScreen.Grain = _keptJobs.Grain = _keptCards.Grain = _keptFlights.Grain = _keptRepos.Grain = _keptIdeas.Grain = value;
            _keptMarkedSessions.Grain = _keptMarkedJobs.Grain = value;
        }
    }

    /// <summary>
    /// The sessions page's lines marked with <paramref name="mark"/>, for a window of several nodes, kept while the page and the
    /// mark stand: every look marked every line again, thousands of copies (pilot #1443). In <see cref="SessionLine.Order"/>.
    /// </summary>
    public IReadOnlyList<SessionLine> MarkedSessions(NodeMark? mark, DateTimeOffset now)
    {
        RenderThread.NoteBuild("NodeFeed.MarkedSessions");
        var screen = Screen(now);
        return _keptMarkedSessions.Get(null, [screen, mark], () => [.. screen.Lines.Select(l => l with { Node = mark })]);
    }

    /// <summary>The jobs page's lines marked with <paramref name="mark"/>, kept as <see cref="MarkedSessions"/> are. In <see cref="JobLine.Order"/>.</summary>
    public IReadOnlyList<JobLine> MarkedJobs(NodeMark? mark, DateTimeOffset now)
    {
        RenderThread.NoteBuild("NodeFeed.MarkedJobs");
        var page = JobsPage(now);
        return _keptMarkedJobs.Get(null, [page, mark], () => [.. page.Lines.Select(l => l with { Node = mark })]);
    }

    /// <summary>This window's version, without the commit: what the node's is held against.</summary>
    public static string ClientVersion { get; } = Plain(
        typeof(NodeFeed).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            is [System.Reflection.AssemblyInformationalVersionAttribute info, ..] ? info.InformationalVersion : "0.0.0");

    /// <param name="open">Opens the event stream, resuming after <c>since</c> on <c>stream</c> when given.</param>
    /// <param name="socketPath">The node's socket, as the header names the source.</param>
    /// <param name="nodeVersion">Asks the node its version, on each connection (null: never asked).</param>
    /// <param name="nodeInfo">Asks the node what it is, on each connection, its version included (null: never asked).</param>
    /// <param name="owned">What goes with the feed: disposed after its last connection.</param>
    /// <param name="at">Where the node is, for one that can move while it is watched; null for <paramref name="socketPath"/>.</param>
    public NodeFeed(Func<long?, string?, CancellationToken, Task<INodeEvents>> open, string socketPath, TimeSpan? retry = null,
        Func<CancellationToken, Task<string?>>? nodeVersion = null, Func<CancellationToken, Task<NodeInfo>>? nodeInfo = null,
        Func<DateTimeOffset>? clock = null, bool inPlay = false, IDisposable? owned = null, Func<string>? at = null)
    {
        _inPlay = inPlay;
        _owned = owned;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _open = open;
        _nodeVersion = nodeVersion;
        _nodeInfo = nodeInfo;
        _at = at ?? (() => socketPath);
        _retry = retry ?? RetryDelay;
        _view = Nothing($"connecting to the node on {socketPath}");
    }

    // A view with nothing of the node in it yet, or any more.
    private static View Nothing(string status) => new([], [], [], [], [], null, null, status, false, null, null, null, []);

    /// <summary>
    /// A feed on the node's own client, of the in-play scope: its first snapshot holds what is in play, and the history comes when a view
    /// asks for it (<see cref="WantHistory"/>, <see cref="NeedHistory"/>). <paramref name="kind"/> is the client kind the node names in its log.
    /// With <paramref name="ownsClient"/> the client is the feed's, and is disposed with it.
    /// </summary>
    /// <param name="keepAlive">A test's own <see cref="KeepAlive"/>.</param>
    public static NodeFeed For(NodeClient client, string kind = ClientKinds.Gui, bool ownsClient = false, TimeSpan? keepAlive = null) =>
        new(async (since, stream, ct) => new ClientEvents(await client.OpenEventsAsync(since, stream, ct, client.IsRemote ? keepAlive ?? KeepAlive : null, SnapshotScopes.InPlay, kind).ConfigureAwait(false), client.IsThroughRelay), client.SocketPath,
            nodeInfo: client.GetNodeAsync, inPlay: true, owned: ownsClient ? client : null, at: () => client.SocketPath);

    private readonly IDisposable? _owned;

    // Which way what the mirror holds came. The feed thread's alone, and read by what it starts.
    private volatile bool _throughRelay;

    // History (NodeWire 35). Only a feed of the in-play scope has any to ask for. _wanted is what the views say now (WantHistory) and
    // _needed a jump's (NeedHistory, kept until the history arrives); _asked and _arrived are this connection's, and a fresh snapshot
    // clears them, so a reconnect that gets one asks again only while a view still wants it. _wire: 0 not known yet, 1 a node at 35 or
    // newer, -1 an older node, which sent the whole snapshot and is never asked.
    private readonly bool _inPlay;
    private int _wanted;
    private int _needed;
    private int _asked;
    private int _arrived;
    private int _wire;

    /// <summary>True while history has been wanted (<see cref="WantHistory"/> or <see cref="NeedHistory"/>) and has not arrived: the pages say it is coming.</summary>
    public bool HistoryComing => _inPlay && Volatile.Read(ref _wire) >= 0 && Volatile.Read(ref _arrived) == 0 && (Volatile.Read(ref _wanted) == 1 || Volatile.Read(ref _needed) == 1);

    /// <summary>Whether the history has arrived on this connection (or there is none to ask for: an older node sent it whole).</summary>
    public bool HistoryHere => !_inPlay || Volatile.Read(ref _wire) < 0 || Volatile.Read(ref _arrived) == 1;

    /// <summary>
    /// Says whether a view shows history now (Everything on a page that lists it, an unfolded Handled list). True asks the node, once per
    /// connection, from the thread pool; it is safe to say every frame. False lets a reconnect skip the ask.
    /// </summary>
    public void WantHistory(bool wanted)
    {
        var was = Interlocked.Exchange(ref _wanted, wanted ? 1 : 0);
        if (wanted && was == 0)
        {
            Bump();
        }
        if (wanted)
        {
            TryAskHistory();
        }
    }

    /// <summary>A jump to a row the feed does not hold (a toast, a link, a search): asks the history now, whatever the views want, until it arrives.</summary>
    public void NeedHistory()
    {
        if (Interlocked.Exchange(ref _needed, 1) == 0)
        {
            Bump();
        }
        TryAskHistory();
    }

    private void TryAskHistory()
    {
        if (!_inPlay || Volatile.Read(ref _wire) < 1 || Volatile.Read(ref _live) is not { } live
            || Volatile.Read(ref _wanted) == 0 && Volatile.Read(ref _needed) == 0 || Volatile.Read(ref _arrived) == 1)
        {
            return;
        }
        if (Interlocked.Exchange(ref _asked, 1) == 1)
        {
            return;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                Log?.Invoke("pilot-gui: asking the node for the history");
                await live.AskHistoryAsync(_stop.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or InvalidOperationException or System.Net.WebSockets.WebSocketException or IOException)
            {
                // The stream went first; the next snapshot clears the ask and a view that still wants history asks again.
                Interlocked.CompareExchange(ref _asked, 0, 1);
            }
        });
    }

    /// <summary>How many landed flights the node has archived, from its node row; 0 from an older node or before the row is in.</summary>
    public int ArchivedFlights => Volatile.Read(ref _view).Said?.ArchivedFlights ?? 0;

    /// <summary>The node's machine as it last sampled it (as <see cref="View.Usage"/> is carried); null from a node that sends none, and until its snapshot is in.</summary>
    public MachineRow? Machine => Volatile.Read(ref _view).Machine;

    /// <summary>
    /// What the node says it is: the fixed fields (version, process, folders) as of its last connection, and what changes
    /// (maintenance, autopilot, fleet flights, account, watchtower) as the stream last carried it; null until it has said.
    /// </summary>
    public NodeInfo? Node => NodeOf(Volatile.Read(ref _view));

    // The changing fields come from the stream's node row, over the fixed ones asked once per connection.
    private static NodeInfo? NodeOf(View view) =>
        view.Node is { } info && view.Said is { } said
            ? info with { Maintenance = said.Maintenance, Autopilot = said.Autopilot, AcceptsFleetFlights = said.AcceptsFleetFlights, Labels = said.Labels ?? info.Labels, Taints = said.Taints ?? info.Taints, Account = said.Account, Watchtower = said.Watchtower, RebootRequest = said.Reboot }
            : view.Node;

    /// <summary>Where the node is: the socket, or for one on another machine where it was proved last (<see cref="NodeClient.SocketPath"/>).</summary>
    private string At => _at();

    /// <summary>The node in a few counts, as the Fleet page shows each one.</summary>
    public NodeSummary Summary(DateTimeOffset now)
    {
        var view = Volatile.Read(ref _view);
        var usage = view.Usage;
        var places = FlightPlaceCounts.Of(view.Flights, view.Legs);
        return new NodeSummary
        {
            Connected = view.Connected,
            At = At,
            DownSince = view.DownSince,
            RetryEvery = _retry,
            Status = view.Status,
            Refused = view.Refused,
            ThroughRelay = view.ThroughRelay,
            NotRemotely = view.NotRemotely,
            Node = NodeOf(view),
            Stream = view.Stream,
            Account = usage?.Account?.Line(),
            Usage = usage is { HasFigures: true } ? usage.Line(now, TimeZoneInfo.Local) : null,
            LiveSessions = view.Sessions.Count(s => s.State is SessionState.Working or SessionState.Waiting or SessionState.Idle),
            WaitingOnYou = view.Sessions.Count(s => s.State == SessionState.Waiting),
            Places = places,
            JobsRunning = view.Jobs.Count(j => j.State == JobState.Running),
            JobsQueued = view.Jobs.Count(j => j.State == JobState.Queued),
            JobHolder = JobQueue.HolderLine(view.Jobs, now),
            JobFailing = view.Jobs.Where(j => j.State == JobState.Running && j.FailuresSoFar() is not null).OrderBy(j => j.StartedAt)
                .Select(j => $"{j.Id} running · {j.FailuresSoFar()}").FirstOrDefault(),
            LegWait = view.Legs.Select(l => l.State == LegState.Flying && l.Wait is { } wait ? FlightWaiting.WaitText(wait) : null).OfType<string>().FirstOrDefault(),
            Rings = view.Cards.Count(c => c.State == CardState.Open && c.Bin == CardBin.Ring),
        };
    }

    /// <summary>
    /// What the header adds when the node runs a newer release than this window (it updated itself, and this window
    /// runs on from its old binary): restart to use it. Empty otherwise.
    /// </summary>
    public string UpdateNote => UpdateNoteOf(Volatile.Read(ref _view));

    /// <summary>The release the node runs when it is newer than this window's (<c>2.0.4-beta.297</c>), else null: what the update light offers.</summary>
    public string? NewerInstalled => NewerOf(Volatile.Read(ref _view));

    /// <summary>Moves on every applied event and every change of connection, so the loop knows to draw again.</summary>
    public long Version => Interlocked.Read(ref _version);

    /// <summary>Whether a stream is open and has delivered its snapshot.</summary>
    public bool Connected => Volatile.Read(ref _view).Connected;

    /// <summary>
    /// Whether the stream is up and when it went down, from one read of the view, so the two agree: the merged panel holds a
    /// node's cards back while it is not <c>Connected</c>, and names it with the time it has been out of reach.
    /// </summary>
    public (bool Connected, DateTimeOffset? DownSince) Reach
    {
        get
        {
            var view = Volatile.Read(ref _view);
            return (view.Connected, view.DownSince);
        }
    }

    /// <summary>Why there is no node, when the GUI could not start one: the header says it while it retries.</summary>
    public string? Problem { get; set; }

    /// <summary>Where the feed says its connection changes (connected, dropped, resyncing, retrying); null says nothing.</summary>
    public Action<string>? Log { get; set; }

    /// <summary>
    /// Called, on the feed thread, when the node says the watchtower's chat changed (a <see cref="ChatChangedEvent"/>: words as they
    /// stream, a tool, a queue move, a turn's end): the Chat page reads its feed at once instead of at its next look (PIL855).
    /// </summary>
    public Action? ChatChanged { get; set; }

    public void Start() => _run ??= Task.Run(() => RunAsync(_stop.Token));

    // The page this window shows (ClientPages) and the stream it is said over now, if one is open: the node forgets a page when
    // its stream closes, so every new stream is told it again.
    private string? _page;
    private bool _showsCards;
    private INodeEvents? _live;

    /// <summary>Tells the node which page this window shows, or none with null: now over the open stream, and again on every reconnect.</summary>
    public void SayPage(string? page)
    {
        Volatile.Write(ref _page, page);
        if (Volatile.Read(ref _live) is { } live)
        {
            _ = SayAsync(live, page, Volatile.Read(ref _showsCards), _stop.Token);
        }
    }

    /// <summary>Tells the node whether this window shows the cards (its For you bar or Notifications page is open), so it skips the normal desktop toasts meanwhile (#1356); said again on every reconnect.</summary>
    public void SayShowsCards(bool shows)
    {
        Volatile.Write(ref _showsCards, shows);
        if (Volatile.Read(ref _live) is { } live)
        {
            _ = SayAsync(live, Volatile.Read(ref _page), shows, _stop.Token);
        }
    }

    private async Task SayAsync(INodeEvents events, string? page, bool showsCards, CancellationToken cancellationToken)
    {
        try
        {
            await events.SayPageAsync(page, cancellationToken, showsCards).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or InvalidOperationException or System.Net.WebSockets.WebSocketException or IOException)
        {
            // The stream went first; the next one is told the page when it opens.
        }
    }

    /// <summary>The node's jobs.</summary>
    public IReadOnlyList<JobRow> Jobs() => Volatile.Read(ref _view).Jobs;

    /// <summary>The Background tasks page: the node's jobs as of <paramref name="now"/>.</summary>
    public JobsScreen JobsPage(DateTimeOffset now)
    {
        RenderThread.NoteBuild("NodeFeed.JobsPage");
        var view = Volatile.Read(ref _view);
        var status = view.Status + UpdateNoteOf(view);
        var coming = HistoryComing;
        return _keptJobs.Get(now, [view.Jobs, view.Legs, status, view.Read, coming], () => new JobsScreen(JobLine.Build(view.Jobs, now, view.Legs), status, now) { Read = view.Read, HistoryComing = coming });
    }

    /// <summary>The summaries the node has kept, one per scope (<see cref="SummaryRow.Scope"/>).</summary>
    public IReadOnlyList<SummaryRow> Summaries() => Volatile.Read(ref _view).Summaries;

    /// <summary>
    /// The PRs the node last read, which it streams as a row, so the Pull requests page needs no read of its own; null until
    /// the node has read them (or when its clones have no org to read).
    /// </summary>
    public PullRequestsRow? PullRequests() => Volatile.Read(ref _view).PullRequests;

    /// <summary>The cards panel: the open cards and the latest handled lines.</summary>
    public CardsScreen Cards()
    {
        RenderThread.NoteBuild("NodeFeed.Cards");
        var view = Volatile.Read(ref _view);
        var coming = HistoryComing;
        var down = NodeOf(view)?.Watchtower?.Down;
        return _keptCards.Get(null, [view.Cards, view.Sessions, coming, down], () => CardsScreen.From(view.Cards, view.Sessions) with { HistoryComing = coming, Down = down });
    }

    /// <summary>The flights as of <paramref name="now"/>, with how many sessions each has.</summary>
    public FlightsScreen Flights(DateTimeOffset now)
    {
        RenderThread.NoteBuild("NodeFeed.Flights");
        var view = Volatile.Read(ref _view);
        var status = view.Status + UpdateNoteOf(view);
        var archivedCount = view.Said?.ArchivedFlights ?? 0;
        var coming = HistoryComing;
        return _keptFlights.Get(now, [view.Flights, view.Sessions, view.Legs, view.Admission, view.PrReviews, archivedCount, status, view.Read, coming], () =>
            new FlightsScreen(FlightLine.Build(view.Flights, view.Sessions, now, view.Legs, view.Admission), status, now) { Admission = view.Admission, Rounds = PrRoundLine.Build(view.PrReviews ?? [], view.Sessions), Archived = archivedCount > 0 ? [new ArchivedNode(null, archivedCount)] : [], Read = view.Read }.Coming(coming));
    }

    /// <summary>
    /// The Repos page as of <paramref name="now"/>: the repos the node streams as a row, joined with the flights, sessions, legs and
    /// cards this feed holds. Before the node's first read the repos are the seeded ones, marked unread.
    /// </summary>
    public ReposScreen Repos(DateTimeOffset now)
    {
        RenderThread.NoteBuild("NodeFeed.Repos");
        var view = Volatile.Read(ref _view);
        var row = view.Repos;
        var status = view.Status + UpdateNoteOf(view);
        return _keptRepos.Get(now, [row, view.Flights, view.Sessions, view.Cards, view.Legs, status], () => new ReposScreen(RepoLine.Build(row?.Repos ?? [], view.Flights, view.Sessions, view.Cards, view.Legs, now), status, now)
        {
            ReadAt = row?.ReadAt,
            Since = row?.Since,
            Unread = row is null || row.ReadAt is null,
        });
    }

    /// <summary>
    /// The Ideas page: the ideas the node reads, the open cards that ask about them, and the repos an idea can move to (the
    /// tracked ones of the repos row).
    /// </summary>
    public IdeasScreen Ideas(DateTimeOffset now)
    {
        RenderThread.NoteBuild("NodeFeed.Ideas");
        var repos = Repos(now);
        var view = Volatile.Read(ref _view);
        var status = view.Status + UpdateNoteOf(view);
        // Read once the snapshot is in and the node has read its repos' ideas (an older node says nothing of that, and counts as read).
        var read = view.Read && view.Said?.IdeasRead != false;
        return _keptIdeas.Get(now, [repos, view.Ideas, view.Cards, view.Flights, view.IdeaMoves, view.Milestones, view.Issues, status, read], () =>
            new IdeasScreen(view.Ideas ?? [], [.. view.Cards.Where(IdeasScreen.IsAsk)],
                [.. repos.Lines.Where(l => l.Status.Tracked).Select(l => l.Status.Name).Distinct(StringComparer.OrdinalIgnoreCase)], status, now)
            {
                Read = read,
                Flights = view.Flights,
                Moves = view.IdeaMoves ?? [],
                Milestones = view.Milestones ?? [],
                Issues = view.Issues ?? [],
            });
    }

    /// <summary>How many ideas wait to be planned, for the rail.</summary>
    public int NotedIdeas => Volatile.Read(ref _view).Ideas?.Count(i => i.State == IdeaState.Noted) ?? 0;

    /// <summary>The rows as of <paramref name="now"/>, and where they come from, for the header.</summary>
    public SessionsScreen Screen(DateTimeOffset now)
    {
        RenderThread.NoteBuild("NodeFeed.Screen");
        var view = Volatile.Read(ref _view);
        var usage = view.Usage;
        var code = view.Node?.MachinePrefix is { Length: > 0 } prefix ? prefix : null;
        var status = view.Status + UpdateNoteOf(view);
        var coming = HistoryComing;
        return _keptScreen.Get(now, [view.Sessions, code, usage, status, view.Read, coming], () =>
        {
            var lines = SessionLine.Build(view.Sessions, now);
            return new SessionsScreen(code is null ? lines : [.. lines.Select(l => l with { NodeCode = code })], status, now,
                usage is { HasFigures: true } ? usage.Line(now, TimeZoneInfo.Local) : null, usage?.Account?.Line()) { Read = view.Read, HistoryComing = coming };
        });
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            // The mirror is this thread's: no one else reads it.
            long? since = _mirror.Stream is null ? null : _mirror.Seq;
            var stream = _mirror.Stream;

            try
            {
                var connecting = System.Diagnostics.Stopwatch.StartNew();
                await using var events = await _open(since, stream, cancellationToken).ConfigureAwait(false);
                if (since is not null && events.ThroughRelay != _throughRelay)
                {
                    // What is held came the other way, which shows more, or less, than this one: what changed since says nothing of the rest, so it starts anew.
                    _mirror = new NodeMirror();
                    continue;
                }
                _throughRelay = events.ThroughRelay;
                var openedMs = connecting.ElapsedMilliseconds;
                Volatile.Write(ref _live, events);
                // What the node is (its version and role ranges) and the page this window shows are asked beside the read of the first snapshot,
                // not before it: the node already holds the snapshot for this client, and on a cold process these are HTTP calls that each pay
                // their own first-use cost (connection, JIT) in front of a read that was ready (pilot #1716). The answers bump Version when
                // they arrive, so the pages are built again with them.
                if (_inPlay && _nodeInfo is null)
                {
                    // Nothing to ask the node's wire of (a test's stream): an in-play feed was opened for the current wire.
                    Volatile.Write(ref _wire, 1);
                }
                if (since is null)
                {
                    // A snapshot is what comes first: the history of the last connection is gone, and an ask made from here on (the opening task's,
                    // after the node says its wire) belongs to this connection, so the snapshot's arrival must not clear it and have it asked twice.
                    Volatile.Write(ref _asked, 0);
                    Volatile.Write(ref _arrived, 0);
                }
                else if (Volatile.Read(ref _asked) == 1 && Volatile.Read(ref _arrived) == 0)
                {
                    // A resume in the middle of an answer: the rest of it is lost, so it is asked again.
                    Volatile.Write(ref _asked, 0);
                }
                var opening = Task.Run(async () =>
                {
                    // Only an answer bumps Version: a bump with nothing new would wake a reader waiting for the snapshot before it is applied.
                    if (await AskVersionAsync(cancellationToken).ConfigureAwait(false))
                    {
                        Bump();
                    }
                    TryAskHistory();
                    if (Volatile.Read(ref _page) is not null || Volatile.Read(ref _showsCards))
                    {
                        await SayAsync(events, Volatile.Read(ref _page), Volatile.Read(ref _showsCards), cancellationToken).ConfigureAwait(false);
                    }
                }, CancellationToken.None);
                try
                {
                    var firstEvent = true;
                    var readFrom = connecting.ElapsedMilliseconds;
                    while (await events.ReadAsync(cancellationToken).ConfigureAwait(false) is { } next)
                    {
                        if (firstEvent)
                        {
                            // The first event of a connection is its snapshot (or a delta on a resume): the stages of a window's start,
                            // for the controller to read after a real start (pilot #1716). Read covers the node's build and send and our deserialise.
                            firstEvent = false;
                            var readMs = connecting.ElapsedMilliseconds - readFrom;
                            var applying = System.Diagnostics.Stopwatch.StartNew();
                            Apply(next, firstOfNewConnection: since is null);
                            Log?.Invoke($"pilot-gui: first connection: open {openedMs} ms, first {next.GetType().Name} read {readMs} ms, applied {applying.ElapsedMilliseconds} ms, {connecting.ElapsedMilliseconds} ms in all, scope {(_inPlay ? SnapshotScopes.InPlay : SnapshotScopes.Full)}, {SizeOf(next)}");
                            TryAskHistory();
                            continue;
                        }
                        Apply(next);
                        if (next is SnapshotEvent)
                        {
                            TryAskHistory();
                        }
                    }
                }
                finally
                {
                    Interlocked.CompareExchange(ref _live, null, events);
                    // The opening asks end with the connection (they carry its token); none of them throws past its own catch, but one cancelled
                    // or failed is no reason to keep this connection's disposal waiting.
                    try
                    {
                        await opening.ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or InvalidOperationException)
                    {
                    }
                }

                SetStatus($"the node on {At} closed the stream; reconnecting", connected: false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (InvalidOperationException ex)
            {
                // The mirror refused a delta out of order: start again from a snapshot rather than show a state the
                // node never had.
                _mirror = new NodeMirror();
                SetStatus($"resyncing with the node on {At}: {ex.Message}", connected: false);
                continue;
            }
            // Cancelled by nobody here is a connection that KeepAlive has ended.
            catch (Exception ex) when (ex is HttpRequestException or System.Net.WebSockets.WebSocketException or System.Net.Sockets.SocketException or IOException or System.Text.Json.JsonException or OperationCanceledException)
            {
                var unpaired = NotPairedException.In(ex);
                if (unpaired is not null)
                {
                    _mirror = new NodeMirror();
                }
                var refused = (SealedRefusedException.In(ex) ?? (Exception?)unpaired)?.Message;
                var notRemotely = RemoteWayException.In(ex) is { } no ? $"not on this network, and not reached remotely: {no.Remotely}" : null;
                // What a node showed that shows this machine nothing any more is on no page, not even as its last word.
                SetStatus((refused ?? notRemotely ?? Problem) is { } problem
                    ? $"no node on {At}: {problem}; retrying every {_retry.TotalSeconds:0}s"
                    : $"waiting for the node on {At}; retrying every {_retry.TotalSeconds:0}s", connected: false, refused, forget: unpaired is not null, notRemotely);
            }

            try
            {
                await Task.Delay(_retry, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    // Once per connection: the node's version for UpdateNote and the fixed fields of what it is; what changes comes down the stream (NodeRow).
    // A node that does not say leaves the last answer. True when an answer came and the view took it.
    private async Task<bool> AskVersionAsync(CancellationToken cancellationToken)
    {
        if (_nodeVersion is null && _nodeInfo is null)
        {
            return false;
        }
        try
        {
            var info = _nodeInfo is null ? null : await _nodeInfo(cancellationToken).ConfigureAwait(false);
            if (info is { Unpaired: true })
            {
                // It let this machine in and does no more: the stream says so next, and nothing is learnt from an answer that says only who it is.
                return false;
            }
            if (info is not null)
            {
                // Remotely there is no history to ask for, so none is waited for.
                Volatile.Write(ref _wire, info.WireVersion >= 35 && !_throughRelay ? 1 : -1);
            }
            var version = info?.Version ?? (_nodeVersion is null ? null : await _nodeVersion(cancellationToken).ConfigureAwait(false));
            ImmutableInterlocked.Update(ref _view, view => view with { NodeVersion = version ?? view.NodeVersion, Node = info ?? view.Node });
            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or System.Net.Sockets.SocketException or System.Text.Json.JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// Asks the node what it is again now, so what changed since the connection (its role ranges, after a Take) shows at once, and asks
    /// a redraw through <see cref="Version"/>. A node that does not answer leaves the last answer.
    /// </summary>
    public async Task RefreshNodeAsync(CancellationToken cancellationToken)
    {
        if (_nodeInfo is null)
        {
            return;
        }
        try
        {
            var info = await _nodeInfo(cancellationToken).ConfigureAwait(false);
            if (info.Unpaired == true)
            {
                return;
            }
            ImmutableInterlocked.Update(ref _view, view => view with { NodeVersion = info.Version ?? view.NodeVersion, Node = info });
            Bump();
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or System.Net.Sockets.SocketException or System.Text.Json.JsonException)
        {
        }
    }

    private static string UpdateNoteOf(View view) =>
        NewerOf(view) is { } newer ? $" · pilot {newer} is installed: restart to use it" : "";

    private static string? NewerOf(View view) =>
        view.NodeVersion is { } node && IsNewer(ClientVersion, Plain(node)) ? Plain(node) : null;

    // A version as people read it: no commit after it (2.0.12+3969354…).
    private static string Plain(string version) => version.Split('+')[0].Trim();

    /// <summary>
    /// Whether <paramref name="latest"/> is a newer release than <paramref name="current"/>: by major.minor.patch, then a
    /// release above its own betas and a beta by its number. Betas share their patch (2.0.4-beta.296, 2.0.4-beta.297), and
    /// compared by the patch alone a beta never saw the next one, so a beta window never said one was installed.
    /// </summary>
    internal static bool IsNewer(string current, string latest)
    {
        var (have, haveBeta) = Release(current);
        var (offered, offeredBeta) = Release(latest);
        if (have is null || offered is null)
        {
            return false;
        }
        if (offered != have)
        {
            return offered > have;
        }
        return (haveBeta, offeredBeta) switch
        {
            (not null, null) => true,
            ({ } h, { } o) => o > h,
            _ => false,
        };
    }

    // 2.0.4-beta.297+abc as (2.0.4, 297), 2.0.4 as (2.0.4, null); a prerelease with no number counts as 0.
    private static (System.Version? Core, int? Beta) Release(string version)
    {
        var plain = Plain(version);
        var dash = plain.IndexOf('-');
        var core = System.Version.TryParse(dash < 0 ? plain : plain[..dash], out var parsed) ? parsed : null;
        if (dash < 0)
        {
            return (core, null);
        }
        var tail = plain[(dash + 1)..];
        var dot = tail.LastIndexOf('.');
        return (core, dot >= 0 && int.TryParse(tail[(dot + 1)..], System.Globalization.CultureInfo.InvariantCulture, out var number) ? number : 0);
    }

    // On the feed thread: the event goes into the mirror, and the mirror out as the next View.
    private static string SizeOf(NodeEvent next) => next is SnapshotEvent s
        ? $"{s.Sessions?.Length ?? 0} sessions, {s.Flights?.Length ?? 0} flights, {s.Cards?.Length ?? 0} cards, {s.Jobs?.Length ?? 0} jobs read"
        : $"a {next.GetType().Name}";

    private void Apply(NodeEvent next, bool firstOfNewConnection = false)
    {
        RenderThread.NoteBuild("NodeFeed.Apply");
        if (next is SnapshotEvent && !firstOfNewConnection)
        {
            // A fresh snapshot is only what the node held in play: the history of the last connection is gone with it.
            Volatile.Write(ref _asked, 0);
            Volatile.Write(ref _arrived, 0);
        }
        _mirror.Apply(next);
        if (next is ChatChangedEvent)
        {
            ChatChanged?.Invoke();
        }
        if (next is DecisionEvent decided)
        {
            Volatile.Write(ref _lastDecision, decided.Decision);
        }
        var snapshot = next is SnapshotEvent;
        // Only what the event changed is copied out of the mirror; every other list stays the array the last view had. Every
        // list was copied at every event: on DE1 (5,441 sessions, 8,574 jobs, every card) a busy node's stream was hundreds of
        // megabytes a minute of copies, and no reader could tell an unchanged list from a changed one (pilot #1443).
        SessionRow[]? sessions = snapshot || next is SessionAddedEvent or SessionChangedEvent or SessionRemovedEvent or SnapshotHistoryEvent ? [.. _mirror.Sessions.Values] : null;
        FlightRow[]? flights = snapshot || next is FlightAddedEvent or FlightChangedEvent or FlightArchivedEvent or FlightWithdrawnEvent ? [.. _mirror.Flights.Values] : null;
        LegRow[]? legs = snapshot || next is LegAddedEvent or LegChangedEvent or LegRemovedEvent or FlightArchivedEvent or FlightWithdrawnEvent ? [.. _mirror.Legs.Values] : null;
        CardRow[]? cards = snapshot || next is SnapshotHistoryEvent or CardAddedEvent or CardChangedEvent or CardsRemovedEvent or FlightArchivedEvent or FlightWithdrawnEvent ? [.. _mirror.Cards.Values] : null;
        JobRow[]? jobs = snapshot || next is SnapshotHistoryEvent or JobAddedEvent or JobChangedEvent or JobsRemovedEvent ? [.. _mirror.Jobs.Values] : null;
        SummaryRow[]? summaries = snapshot || next is SummaryChangedEvent ? [.. _mirror.Summaries.Values] : null;
        var usage = _mirror.Usage;
        var machine = _mirror.Machine;
        var admission = _mirror.Admission;
        var stream = _mirror.Stream;
        var wasDown = !Volatile.Read(ref _view).Connected;
        if (wasDown)
        {
            Log?.Invoke($"pilot-gui: connected to the node on {At}{(_everConnected ? " (reconnected)" : "")}");
            _everConnected = true;
        }
        var pullRequests = _mirror.PullRequests;
        var repos = _mirror.Repos;
        var said = _mirror.Node;
        var ideas = snapshot || next is IdeasChangedEvent ? _mirror.Ideas.ToArray() : null;
        var ideaMoves = snapshot || next is IdeaMovedEvent ? _mirror.IdeaMoves.ToArray() : null;
        var milestones = snapshot || next is MilestonesChangedEvent ? _mirror.Milestones.ToArray() : null;
        var issues = snapshot || next is IssuesChangedEvent ? _mirror.Issues.ToArray() : null;
        PrReviewRow[]? prReviews = snapshot || next is PrReviewAddedEvent or PrReviewChangedEvent or PrReviewsRemovedEvent ? [.. _mirror.PrReviews.Values] : null;
        ImmutableInterlocked.Update(ref _view, view => view with
        {
            PullRequests = pullRequests,
            Repos = repos,
            Said = said,
            Ideas = ideas ?? view.Ideas,
            IdeaMoves = ideaMoves ?? view.IdeaMoves,
            Milestones = milestones ?? view.Milestones,
            Issues = issues ?? view.Issues,
            PrReviews = prReviews ?? view.PrReviews,
            Sessions = sessions ?? view.Sessions,
            Flights = flights ?? view.Flights,
            Legs = legs ?? view.Legs,
            Cards = cards ?? view.Cards,
            Jobs = jobs ?? view.Jobs,
            Summaries = summaries ?? view.Summaries,
            Usage = usage,
            Machine = machine,
            Admission = admission,
            Stream = stream,
            Status = snapshot || !view.Connected ? $"live from the node on {At}" : view.Status,
            Connected = true,
            Refused = null,
            ThroughRelay = _throughRelay,
            NotRemotely = null,
            // Read once the first snapshot is in, and kept through an outage: what the lists hold then is the last read, not nothing read (#518).
            Read = view.Read || snapshot,
            DownSince = null,
        });
        if (next is SnapshotHistoryEvent { Last: true })
        {
            // After the view holds the pages: a reader that sees the history as here must find its rows.
            Volatile.Write(ref _arrived, 1);
            Volatile.Write(ref _needed, 0);
            Log?.Invoke("pilot-gui: the history arrived");
        }
        Bump();
    }

    /// <param name="forget">Whether what the node showed goes with it: in the one step, as whoever looks in between would see a node that shows nothing and does not say why.</param>
    private void SetStatus(string status, bool connected, string? refused = null, bool forget = false, string? notRemotely = null)
    {
        // The first moment it is seen down: a node that stays down keeps the time it went, each retry only restates why.
        var at = _clock();
        // Said once per outage, on the first failure: each retry only restates why.
        if (!connected && Volatile.Read(ref _view).DownSince is null)
        {
            Log?.Invoke($"pilot-gui: no node: {status}");
        }
        ImmutableInterlocked.Update(ref _view, view => (forget ? Nothing(status) : view) with { Status = status, Connected = connected, DownSince = connected ? null : view.DownSince ?? at, Refused = refused, NotRemotely = notRemotely });
        Bump();
    }

    private int _disposed;

    public async ValueTask DisposeAsync()
    {
        // A feed a fleet owns is disposed by it and may be again by whoever made it: the second is nothing.
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }
        await _stop.CancelAsync().ConfigureAwait(false);
        if (_run is { } run)
        {
            try
            {
                await run.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }
        _stop.Dispose();
        _owned?.Dispose();
    }

    private sealed class ClientEvents(NodeEventStream stream, bool throughRelay) : INodeEvents
    {
        public bool ThroughRelay => throughRelay;

        public ValueTask<NodeEvent?> ReadAsync(CancellationToken cancellationToken) => stream.ReadAsync(cancellationToken);

        public ValueTask SayPageAsync(string? page, CancellationToken cancellationToken, bool? showsCards = null) => stream.SayPageAsync(page, cancellationToken, showsCards);

        public ValueTask AskHistoryAsync(CancellationToken cancellationToken) => stream.AskHistoryAsync(cancellationToken);

        public ValueTask DisposeAsync() => stream.DisposeAsync();
    }
}
