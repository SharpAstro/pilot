using System.Threading.Channels;
using Pilot.Contracts;
using Pilot.Ui;

namespace Pilot.Gui;

/// <summary>
/// The pages, built off the render thread (#193): every node's rows merged, filtered and ordered, the Fleet page's summaries, and
/// the five-second look at who is in the fleet (a file read and the LAN). Each frame built them all, under each feed's lock,
/// so a burst of events (181 archived on DE1, 2026-10-24) kept frames at full cost back to back and the window stalled. This is the
/// only place a screen is built: the render thread only picks up <see cref="Latest"/> and <see cref="Built"/>, and
/// <see cref="RenderThread"/> counts any build made on it.
/// Built again when a node's version moves (a burst of deltas is one build, at most one every <see cref="Gap"/>), when the render
/// thread asks (<see cref="Ask"/>: a page switch, a node pick, at once but never closer than <see cref="MinGap"/> to the last), or every
/// second (the "ago" column; on Home only when a clock word it shows turns over).
/// It sleeps until one of those: the feeds' and the fleet's change signals (<see cref="NodeFeed.Changed"/>, <see cref="FleetWatch.Changed"/>),
/// an ask, or its next due time, kept by the <see cref="TimeProvider"/>; the cancellation is every wait's deadline. Nothing polls and nothing locks.
/// </summary>
internal sealed class PageBuilder<TSurface>
{
    /// <summary>The least time between two builds a node's deltas ask for: a burst of events is one build a gap.</summary>
    public static readonly TimeSpan Gap = TimeSpan.FromMilliseconds(100);

    /// <summary>The least time between any two builds, an ask of the render thread's included.</summary>
    public static readonly TimeSpan MinGap = TimeSpan.FromMilliseconds(50);

    /// <summary>How often a build looks at the clock when nothing else asked.</summary>
    public static readonly TimeSpan Look = TimeSpan.FromSeconds(1);

    /// <summary>How often a page that shows no clock word is looked at when nothing else asked: a node event, an ask or the fleet's look wakes it sooner.</summary>
    public static readonly TimeSpan NoClockLook = TimeSpan.FromSeconds(5);

    /// <summary>How often the fleet's makeup is looked at (grants are a file, the LAN a listener).</summary>
    public static readonly TimeSpan FleetLook = TimeSpan.FromSeconds(5);

    private readonly NodeFeed _feed;
    private readonly FleetWatch _fleetWatch;
    private readonly PilotChrome<TSurface> _chrome;
    private readonly FrameWatch _frameWatch;
    private readonly TimeProvider _time;
    private readonly string _nodeWhere;
    private readonly Func<string, string?, bool> _canCommand;
    private readonly Func<IReadOnlyList<HeldGrant>> _held;
    private readonly Action _lookAtFleet;
    private readonly Func<string?> _lightShown;
    private readonly Action<FrameCause> _askFrame;
    private readonly Action<string> _say;
    private readonly CancellationToken _stop;

    // One token at most: a signal while one is waiting is dropped, and the builder reads the versions it wakes for.
    private readonly Channel<bool> _wake = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
    {
        FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true,
    });

    private IReadOnlyDictionary<string, long>? _tokensSeen;

    // How often the clock words of the page last built turn over (null: it shows none), and the turn last declared to the frame schedule.
    private TimeSpan? _turn;
    private bool _turnKnown;

    /// <summary>
    /// Declares how often the shown page's clock words turn over, as the frame schedule's time-driven interval (null: none; pilot #1443). Called on the
    /// builder's thread when the page's turn changes. The schedule stretches it by what a full frame costs.
    /// </summary>
    public Action<TimeSpan?>? DeclareTimeDriven { get; set; }

    /// <summary>
    /// The interval the frame schedule last drew a time-driven frame at, once stretched for cost (null before one was drawn). An idle page is built no
    /// more often than it is drawn, so its look follows this and not the bare second.
    /// </summary>
    public Func<TimeSpan?>? Pace { get; set; }

    private Tuple<FleetPages, FleetScreen>? _built;
    private Tuple<FleetPages, FleetScreen>? _latest;
    private int _wanted;
    private int _asked;
    private long _fleetLookedAt = DateTimeOffset.MinValue.UtcTicks;
    private int _stopped;

    /// <param name="feed">This window's node.</param>
    /// <param name="fleetWatch">The other nodes.</param>
    /// <param name="chrome">What the builder reads of the window: the history it wants, the node pick, the header, the Ideas page's check times; and what it writes: maintenance and autopilot.</param>
    /// <param name="frameWatch">Says whether a build is worth a frame, and counts the builds.</param>
    /// <param name="time">The clock every wait and every reading of "now" goes through.</param>
    /// <param name="nodeWhere">Where this window's node is (socket path or endpoint).</param>
    /// <param name="canCommand">Whether a node (its address and machine name) may be commanded.</param>
    /// <param name="held">The grants held, as the last fleet look read them.</param>
    /// <param name="lookAtFleet">The look at who is in the fleet: refreshes the clients, reads the grants (a file) and tells the fleet watch. Runs on the builder, at most every <see cref="FleetLook"/>.</param>
    /// <param name="lightShown">The release the update light shows, as the render thread last drew the header.</param>
    /// <param name="askFrame">Asks the window for a frame.</param>
    /// <param name="say">A line for the console and the log.</param>
    /// <param name="initialPage">The page shown at first.</param>
    /// <param name="stop">Ends the builder, and ends each of its waits.</param>
    public PageBuilder(NodeFeed feed, FleetWatch fleetWatch, PilotChrome<TSurface> chrome, FrameWatch frameWatch, TimeProvider time, string nodeWhere,
        Func<string, string?, bool> canCommand, Func<IReadOnlyList<HeldGrant>> held, Action lookAtFleet, Func<string?> lightShown, Action<FrameCause> askFrame,
        Action<string> say, PilotPage initialPage, CancellationToken stop)
    {
        _feed = feed;
        _fleetWatch = fleetWatch;
        _chrome = chrome;
        _frameWatch = frameWatch;
        _time = time;
        _nodeWhere = nodeWhere;
        _canCommand = canCommand;
        _held = held;
        _lookAtFleet = lookAtFleet;
        _lightShown = lightShown;
        _askFrame = askFrame;
        _say = say;
        _wanted = (int)initialPage;
        _stop = stop;
    }

    /// <summary>
    /// Raised each time the builder has looked at what was due and settled it, on the builder's thread: true when it built the pages, false when the
    /// once-a-second look found nothing a page draws had turned over. A test awaits it instead of the clock.
    /// </summary>
    public event Action<bool>? Looked;

    /// <summary>The newest build, worth a frame or not: any frame picks it up, so a frame a hover asks reads a chip's brief as it is now.</summary>
    public Tuple<FleetPages, FleetScreen>? Latest => Volatile.Read(ref _latest);

    /// <summary>The last build that was worth a frame (the builder asked for that frame itself).</summary>
    public Tuple<FleetPages, FleetScreen>? Built => Volatile.Read(ref _built);

    /// <summary>
    /// The render thread wants a build at once: the page it shows, or the node pick, changed. Lock-free and cheap; the builder makes it
    /// (never less than <see cref="MinGap"/> after its last).
    /// </summary>
    public void Ask(PilotPage page)
    {
        Volatile.Write(ref _wanted, (int)page);
        Interlocked.Increment(ref _asked);
        Wake();
    }

    /// <summary>
    /// The newest per-flight token counts the spend reads hold (null before the first read). The builder applies them to the flights it builds, so the
    /// render thread no longer remakes every flight line each frame (#193); a new set of counts is a build of its own and a frame.
    /// </summary>
    public Func<IReadOnlyDictionary<string, long>?>? Tokens { get; set; }

    /// <summary>Wakes the builder to look again at what moved. Called by the feeds' change signals and by anything that wants a look.</summary>
    public void Wake() => _wake.Writer.TryWrite(true);

    /// <summary>Makes the next build look at the fleet again at once, not at the next five seconds (a grant forgotten, so its rows turn watch-only).</summary>
    public void LookAgain()
    {
        Volatile.Write(ref _fleetLookedAt, DateTimeOffset.MinValue.UtcTicks);
        Wake();
    }

    /// <summary>Starts the builder on the thread pool; it ends with <c>stop</c>.</summary>
    public Task Start()
    {
        _feed.Changed += Wake;
        _fleetWatch.Changed += Wake;
        return Task.Run(RunAsync);
    }

    private async Task RunAsync()
    {
        var seenVersion = -1L;
        var seenAsk = -1;
        var builtAt = DateTimeOffset.MinValue;
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                try
                {
                    _feed.WantHistory(_chrome.WantsHistory);
                    _fleetWatch.WantHistory(_chrome.WantsHistory);
                    var now = _time.GetUtcNow();
                    var version = _feed.Version + _fleetWatch.Version;
                    var ask = Volatile.Read(ref _asked);
                    var asked = ask != seenAsk;
                    // The spend tokens are read by the feed's own reads; a new reading is a change like a delta, so the wake it raises builds at the gap.
                    var tokens = Tokens?.Invoke();
                    var tokensMoved = !ReferenceEquals(tokens, _tokensSeen);
                    var moved = version != seenVersion || tokensMoved;
                    // What is next due: an ask at the least gap, a delta at the gap, nothing at the once-a-second look.
                    var due = builtAt + (asked ? MinGap : moved ? Gap : IdleWait());
                    if (due > now)
                    {
                        await WaitAsync(due);
                        continue;
                    }
                    seenVersion = version;
                    seenAsk = ask;
                    builtAt = now;
                    // Who is in the fleet, looked at every few seconds: the grants are a file, the LAN a listener.
                    if (now.UtcTicks - Volatile.Read(ref _fleetLookedAt) >= FleetLook.Ticks)
                    {
                        Volatile.Write(ref _fleetLookedAt, now.UtcTicks);
                        _lookAtFleet();
                    }
                    // The once-a-second look at a whole page (Home, Ideas), with no node event and nothing asked: nothing it draws is counted from the
                    // clock when the pages are built but what its fingerprint counts itself (the summaries' "made ago", the tasks
                    // glyph's "failed just now"), so the last pages are fingerprinted at this moment and built again only when that
                    // shows a turn-over. A merge's card lingers by the clock, so while one does, the page builds. Building every page each
                    // second, some 6 MB a build on a node of 491 sessions, was two thirds of an idle Home's builds and a quarter of
                    // what it allocated (DE1, 2026-10-30).
                    var shownPage = (PilotPage)Volatile.Read(ref _wanted);
                    if (!asked && !moved && FrameWatch.Whole(shownPage) && Latest is { } last && last.Item1.Cards.Merged.Count == 0
                        && _frameWatch.Drawn(ask, FrameWatch.Split(last.Item1, last.Item2, now, shownPage, version, Header(), told: _chrome.Ideas.ToldAt()).Whole))
                    {
                        Looked?.Invoke(false);
                        continue;
                    }
                    var buildStarted = _time.GetTimestamp();
                    // Every node's rows on every page, each marked with its node, as the header's node selection picks them.
                    var pages = _fleetWatch.Pages(_nodeWhere, _feed, _chrome.Nodes, now);
                    var hereSummary = _feed.Summary(now);
                    var fleetScreen = _fleetWatch.Screen(_nodeWhere, hereSummary, _canCommand, _held(), now);
                    // This window's node in maintenance: Home and Flights say so (a plain flag, read by the render thread).
                    _chrome.Home.Maintenance = _chrome.Flights.Maintenance = hereSummary is { Connected: true, Node.Maintenance: true };
                    // And the reboot being made ready, as the node's row says it (the band replaces that line).
                    _chrome.Home.Reboot = _chrome.Flights.Reboot = hereSummary is { Connected: true } ? hereSummary.Node?.RebootRequest : null;
                    // And its autopilot, in every header's switch.
                    _chrome.Autopilot.On = hereSummary is { Connected: true, Node.Autopilot: true };
                    // The once-a-second look finds nothing new on an idle page, and a node event often changes nothing on the shown
                    // one: what was built reads as what is drawn, so no frame is asked. A row's own "ago" turning over shows as
                    // different text.
                    _tokensSeen = tokens;
                    if (tokens is not null)
                    {
                        pages = pages with { Flights = pages.Flights.WithTokens(tokens) };
                    }
                    var made = Tuple.Create(pages, fleetScreen);
                    Volatile.Write(ref _latest, made);
                    var wantedPage = (PilotPage)Volatile.Read(ref _wanted);
                    var lan = FrameWatch.LanLine(_chrome.Flights.Lan, now);
                    var told = _chrome.Ideas.ToldAt();
                    var shown = FrameWatch.Split(pages, fleetScreen, now, wantedPage, version, Header(), lan, told);
                    var worth = _frameWatch.Judge(ask, shown,
                        () => FrameWatch.Fingerprint(pages, fleetScreen, now, wantedPage, version, Header(withLight: false), lan, told));
                    if (!_turnKnown || _turn != shown.Turn)
                    {
                        (_turn, _turnKnown) = (shown.Turn, true);
                        DeclareTimeDriven?.Invoke(shown.Turn);
                    }
                    _feed.ClockGrain = IdleLook();
                    _frameWatch.Built(_time.GetElapsedTime(buildStarted));
                    if (worth == FrameWatch.Worth.Frame || tokensMoved)
                    {
                        Volatile.Write(ref _built, made);
                        _askFrame(FrameCause.Build);
                    }
                    else if (worth == FrameWatch.Worth.TimeDriven)
                    {
                        // Only a clock word turned over: the build is Latest, which the next frame draws, and that frame is the schedule's, at the interval its
                        // cost pacing allows (declared above). Built stays, since a new Built owes a frame at once; the ask is counted for the frame line.
                        _askFrame(FrameCause.TimeDriven);
                    }
                    else if (worth == FrameWatch.Worth.LightOnly)
                    {
                        // Only the update light's phase turned over: the frame repaints its glyph and nothing else (it is not a new build, so Built stays).
                        _askFrame(FrameCause.Light);
                    }
                    Looked?.Invoke(true);
                }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    // A build that failed is said and tried again after a second; the window keeps the last pages it had.
                    _frameWatch.Forget();
                    _say($"pilot-gui: the pages could not be built: {ex.Message}");
                    await Task.Delay(Look, _time, _stop);
                }
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
        }
        finally
        {
            if (Interlocked.Exchange(ref _stopped, 1) == 0)
            {
                _feed.Changed -= Wake;
                _fleetWatch.Changed -= Wake;
            }
        }
    }

    // How long an idle builder sleeps between looks: the clock words' pace (IdleLook), but no longer than the fleet look (the grants file and the LAN listener
    // are looked at when a build is due), and no longer than a second while the update light shows, since its phase reaches the screen only through the
    // builder's header read and turns every second.
    private TimeSpan IdleWait()
    {
        var wait = IdleLook();
        if (wait > FleetLook)
        {
            wait = FleetLook;
        }
        return wait > Look && _lightShown() is not null ? Look : wait;
    }

    // How long an idle builder sleeps: the page's clock words turn over at _turn, stretched to the interval the frame schedule draws time-driven frames at,
    // so a page is built no more often than it is drawn; a page with no clock word is looked at every NoClockLook. Before the first build, the bare Look.
    private TimeSpan IdleLook()
    {
        if (!_turnKnown)
        {
            return Look;
        }
        if (_turn is not { } turn)
        {
            return NoClockLook;
        }
        return Pace?.Invoke() is { } paced && paced > turn ? paced : turn;
    }

    private long Header(bool withLight = true) => FrameWatch.Header(_chrome.Home.Maintenance, _chrome.Autopilot.On, _feed.NewerInstalled, _chrome.Nodes, withLight ? FrameWatch.Light(_chrome.About, _lightShown()) : null, _chrome.Home.Reboot);

    // Sleeps until a signal, or the deadline passes on the builder's clock, or the builder ends; the one token a signal leaves is taken.
    private async Task WaitAsync(DateTimeOffset deadline)
    {
        using var due = new CancellationTokenSource(Timeout.InfiniteTimeSpan, _time);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(due.Token, _stop);
        // The timer is armed for what is left on the builder's clock at the moment it is read; if the clock moved between that read and the arming (a fake clock
        // advanced by a test), the timer would be late by what it moved, and a deadline the clock then reaches would never fire it. So the arming is repeated when
        // the clock moved across it (at most three times: a real clock always moves a little, which is a timer late by microseconds and no more), and a deadline
        // already passed returns at once.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var now = _time.GetUtcNow();
            var left = deadline - now;
            if (left <= TimeSpan.Zero)
            {
                return;
            }
            due.CancelAfter(left);
            if (_time.GetUtcNow() == now)
            {
                break;
            }
        }
        if (_time.GetUtcNow() >= deadline)
        {
            return;
        }
        try
        {
            await _wake.Reader.WaitToReadAsync(either.Token);
            _wake.Reader.TryRead(out _);
        }
        catch (OperationCanceledException) when (!_stop.IsCancellationRequested)
        {
            // The time came: look again.
        }
        // A timer's callback or a token's cancellation may run this continuation on the thread that fired it: the build goes back to the pool, so it is
        // never made on a thread that only signalled.
        await Task.Yield();
    }
}
