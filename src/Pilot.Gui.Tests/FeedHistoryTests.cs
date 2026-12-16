using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using Pilot.Ui;
using SharpAstro.Png;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// The in-play feed (PIL1723): the first view comes from the in-play snapshot, and the node is asked for the history once per connection, only
/// when a view wants it or a jump names a row the feed lacks. Against a fake node; the page reads of the feed are the real ones. Every wait is on
/// the fake node's signals (an open, an ask, an event applied), never on the wall clock: "no second ask" is proven by sending one more event and
/// reading the asks once it has been applied.
/// </summary>
public sealed class FeedHistoryTests : IAsyncDisposable
{
    private readonly FakeNode _node = new();
    private readonly List<NodeFeed> _feeds = [];

    public async ValueTask DisposeAsync()
    {
        foreach (var feed in _feeds)
        {
            await feed.DisposeAsync();
        }
    }

    /// <summary>
    /// A feed on <paramref name="node"/> (this test's own by default). With no <paramref name="wire"/> the feed asks no node info and is of the
    /// current wire at once; with one, the opening task learns it, and a feed that says its page lets the test await the end of that task.
    /// </summary>
    private NodeFeed Feed(FakeNode? node = null, int? wire = null)
    {
        Func<CancellationToken, Task<NodeInfo>>? info = wire is { } w ? _ => Task.FromResult(Info(w)) : null;
        var feed = new NodeFeed((node ?? _node).Open, "node.sock", TimeSpan.Zero, nodeInfo: info, inPlay: true);
        _feeds.Add(feed);
        return feed;
    }

    private static NodeInfo Info(int wire) => new()
    {
        WireVersion = wire, Version = "2.0.9", MachineName = "DESKTOP-7", MachinePrefix = "SE1", ProcessId = 1, StartedAt = Live.At,
        DataFolder = "/d", SocketPath = "/s", Stream = "s-1",
    };

    private static SnapshotHistoryEvent History(long seq, bool last, params SessionRow[] sessions) =>
        new() { Seq = seq, At = Live.At, Page = 0, Last = last, Sessions = sessions };

    private static SnapshotHistoryEvent JobHistory(long seq, params JobRow[] jobs) =>
        new() { Seq = seq, At = Live.At, Page = 0, Last = true, Jobs = jobs };

    private static JobRow Job(string id, JobState state) => new()
    {
        Id = id, Command = "dotnet test", Cwd = "/repo", State = state, LogPath = $"/logs/{id}.log", Timeout = TimeSpan.FromMinutes(30),
        StartedAt = Live.At.AddHours(-3), EndedAt = state is JobState.Running ? null : Live.At.AddHours(-2),
    };

    /// <summary>A started feed of <paramref name="wire"/>, once its opening task has learned the wire (it says the page after its own history ask).</summary>
    private async Task<NodeFeed> Connected(int wire = NodeWire.Version)
    {
        var feed = Feed(wire: wire);
        feed.SayPage(ClientPages.Home);
        feed.Start();
        await _node.Opened(1);
        await _node.SaidPage(1);
        return feed;
    }

    [Fact]
    public async Task TheFirstViewIsDrawnFromTheInPlaySnapshotAndNothingIsAskedUntilAViewWantsHistory()
    {
        var feed = await Connected();
        await _node.SendApplied(Live.Snapshot(1, "s-1", Live.Row("a", "alpha", SessionState.Working)));
        feed.Screen(Live.At).Lines.Count.ShouldBe(1);

        feed.WantHistory(false);
        await _node.SendApplied(Live.Changed(2, Live.Row("a", "alpha", SessionState.Idle)));
        _node.HistoryAsks.ShouldBeEmpty();
        feed.HistoryComing.ShouldBeFalse();
        feed.Screen(Live.At).HistoryComing.ShouldBeFalse();
    }

    [Fact]
    public async Task ChoosingEverythingAsksOnceAndThePageFillsWhenTheHistoryArrives()
    {
        var feed = await Connected();
        await _node.SendApplied(Live.Snapshot(1, "s-1", Live.Row("a", "alpha", SessionState.Working)));

        feed.WantHistory(true);
        feed.WantHistory(true);
        feed.WantHistory(true);
        await _node.Asked(1);
        await _node.SendApplied(Live.Changed(2, Live.Row("a", "alpha", SessionState.Working)));
        _node.HistoryAsks.ToArray().ShouldBe([1], "asked once, over the first stream");
        feed.HistoryComing.ShouldBeTrue();
        var waiting = feed.Screen(Live.At);
        waiting.HistoryComing.ShouldBeTrue();
        waiting.Summary.ShouldContain("coming");
        waiting.Lines.Count.ShouldBe(1);

        await _node.SendApplied(History(2, last: false, Live.Row("e1", "old one", SessionState.Ended)));
        feed.Screen(Live.At).Lines.Count.ShouldBe(2);
        feed.HistoryComing.ShouldBeTrue("the last page is not in");
        await _node.SendApplied(History(2, last: true, Live.Row("e2", "old two", SessionState.Ended)));
        feed.HistoryComing.ShouldBeFalse();
        var filled = feed.Screen(Live.At);
        filled.HistoryComing.ShouldBeFalse();
        filled.Lines.Select(l => l.Name).ShouldBe(["alpha", "old one", "old two"], ignoreOrder: true);
        feed.HistoryHere.ShouldBeTrue();
    }

    [Fact]
    public async Task AViewThatWantsHistoryBeforeTheFirstSnapshotIsAnsweredWithOneAskNotTwo()
    {
        var feed = Feed();
        feed.WantHistory(true);
        feed.Start();
        await _node.Asked(1);
        await _node.SendApplied(Live.Snapshot(1, "s-1", Live.Row("a", "alpha", SessionState.Working)));
        await _node.SendApplied(Live.Changed(2, Live.Row("a", "alpha", SessionState.Idle)));

        feed.Screen(Live.At).Lines.Count.ShouldBe(1);
        _node.HistoryAsks.ToArray().ShouldBe([1], "the snapshot's arrival did not clear the ask made before it");
    }

    [Fact]
    public async Task TheFeedsOfTheOtherNodesAskTheirHistoryToo()
    {
        await using var fleet = new FleetWatch(_ => Feed());
        fleet.Know([("10.0.0.2:7000", "DE1")]);
        await _node.Opened(1);
        await _node.SendApplied(Live.Snapshot(1, "s-1", Live.Row("a", "alpha", SessionState.Working)));
        fleet.HistoryHere.ShouldBeFalse("a reachable node's history is not in yet");

        fleet.WantHistory(true);
        await _node.Asked(1);
        await _node.SendApplied(History(1, last: true, Live.Row("gone", "ended on the other node", SessionState.Ended)));

        var feeds = fleet.Feeds("here", Feed(new FakeNode()), Live.At);
        feeds.Any(f => f.Feed.Screen(Live.At).Lines.Any(l => l.Row.Id == "gone")).ShouldBeTrue();
        fleet.HistoryHere.ShouldBeTrue();
    }

    [Fact]
    public async Task AJumpToAnEndedSessionTheFeedLacksAsksAndThenHoldsIt()
    {
        var feed = await Connected();
        await _node.SendApplied(Live.Snapshot(1, "s-1", Live.Row("a", "alpha", SessionState.Working)));

        feed.WantHistory(false);
        feed.NeedHistory();
        await _node.Asked(1);
        feed.HistoryComing.ShouldBeTrue();
        feed.Screen(Live.At).Lines.Any(l => l.Row.Id == "gone").ShouldBeFalse();

        await _node.SendApplied(History(1, last: true, Live.Row("gone", "finished long ago", SessionState.Ended)));
        feed.Screen(Live.At).Lines.Any(l => l.Row.Id == "gone").ShouldBeTrue();
        feed.HistoryComing.ShouldBeFalse("a jump's need ends with the history");
    }

    [Fact]
    public async Task AReconnectThatResumesDoesNotAskAgainAndOneThatGetsASnapshotAsksWhileAViewStillWantsIt()
    {
        var feed = Feed();
        feed.Start();
        await _node.Opened(1);
        await _node.SendApplied(Live.Snapshot(1, "s-1", Live.Row("a", "alpha", SessionState.Working)));
        feed.WantHistory(true);
        await _node.Asked(1);
        await _node.SendApplied(History(1, last: true, Live.Row("e", "ended", SessionState.Ended)));
        feed.HistoryComing.ShouldBeFalse();

        // The stream drops and resumes with since: the mirror holds the history, so nothing is asked.
        _node.Close();
        await _node.Opened(2);
        _node.Opens[1].Since.ShouldBe(1);
        await _node.SendApplied(Live.Changed(2, Live.Row("a", "alpha", SessionState.Idle)));
        feed.Screen(Live.At).Lines.ShouldContain(l => l.Row.State == SessionState.Idle);
        feed.WantHistory(true);
        await _node.SendApplied(Live.Changed(3, Live.Row("a", "alpha", SessionState.Working)));
        _node.HistoryAsks.Count.ShouldBe(1);

        // A snapshot on the next reconnect is in play only again: the feed asks, as a view still wants it.
        _node.Close();
        await _node.Opened(3);
        await _node.SendApplied(Live.Snapshot(9, "s-2", Live.Row("a", "alpha", SessionState.Working)));
        await _node.Asked(2);
        _node.HistoryAsks.ToArray().ShouldBe([1, 3]);
    }

    /// <summary>
    /// The Sessions page in Everything before and after the history arrives, bright and dark, narrow and wide: the page says in words that the
    /// ended sessions are coming and then holds them, with no text over text. The frame time of each is measured with SE1's counts of history
    /// rows (3330 sessions); it asserts no time (TheEverythingFrameFollowsTheRowsOnScreenNotTheHistory does). PILOT_TEST_CAPTURE (or a job's PILOT_JOB_ARTIFACTS) names a folder for the PNGs and the frame times; without it nothing is written.
    /// </summary>
    [Theory]
    [InlineData(700, 1.5f, 700)]
    [InlineData(1600, 1f, 900)]
    public void TheSessionsPageInEverythingSaysTheHistoryIsComingThenHoldsItWithoutOverlap(int width, float dpi, int height)
    {
        var now = Live.At;
        var live = Enumerable.Range(0, 30).Select(i => SessionLine.From(Live.Row($"l{i}", $"working session {i} with a name of some length", i % 3 == 0 ? SessionState.Working : SessionState.Idle), now)).ToList();
        var ended = Enumerable.Range(0, 3330).Select(i => SessionLine.From(Live.Row($"e{i}", $"finished session {i} from long ago with a name of some length", SessionState.Ended), now));
        var cases = new[]
        {
            ("before", new SessionsScreen(live, "live from the node", now) { HistoryComing = true }),
            ("after", new SessionsScreen([.. live, .. ended], "live from the node", now)),
        };
        var capture = (Environment.GetEnvironmentVariable("PILOT_TEST_CAPTURE") ?? Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS")) is { Length: > 0 } dir ? dir : null;
        if (capture is not null)
        {
            Directory.CreateDirectory(capture);
        }
        foreach (var (night, palette) in new[] { (false, "bright"), (true, "dark") })
        {
            foreach (var (name, screen) in cases)
            {
                using var renderer = new RgbaImageRenderer((uint)width, (uint)height);
                var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath, DpiScale = dpi };
                chrome.Play.ShowEverything();
                chrome.Night.On = night;
                chrome.Show(PilotPage.Sessions);
                var area = new RectF32(0, 0, width, height);
                chrome.Render(screen, area);
                var shown = chrome.PageBounds.ShouldNotBeNull();
                chrome.Sessions.Table.PageWidth = shown.Width / dpi;
                var watch = System.Diagnostics.Stopwatch.StartNew();
                var frames = new double[3];
                for (var i = 0; i < frames.Length; i++)
                {
                    watch.Restart();
                    chrome.Render(screen, area);
                    frames[i] = watch.Elapsed.TotalMilliseconds;
                }
                var ctx = new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, dpi);
                var faults = TextOverlap.Faults(Layout.Engine.Arrange(chrome.Sessions.Tree(screen), new Rect<float>(shown.X, shown.Y, shown.Width, shown.Height), ctx));
                var line = $"sessions page, Everything, {name}, {screen.Lines.Count} rows, {palette}, {width} wide\tframe {frames[0]:F1} / {frames[1]:F1} / {frames[2]:F1} ms";
                TestContext.Current.TestOutputHelper?.WriteLine(line);
                if ((Environment.GetEnvironmentVariable("PILOT_FRAME_TIMES") ?? (capture is null ? null : Path.Combine(capture, "frame-times.txt"))) is { Length: > 0 } file)
                {
                    File.AppendAllLines(file, [line]);
                }
                if (capture is not null)
                {
                    File.WriteAllBytes(Path.Combine(capture, $"sessions-everything-{name}-{palette}-{width}.png"), PngWriter.Encode(renderer.Surface.Pixels, width, height));
                }
                faults.Select(f => f.Line).ShouldBeEmpty(line);
            }
        }
    }

    // The bound the Everything page's frame is held to: its frame follows the rows on screen, not the length of the history (#1752).
    // Measured on DE1 (best of 15 alternated frames, rows kept): 1600x900 at DPI 1, 30 rows 2.8 ms and 3360 rows 4.4 ms; 700x700 at DPI 1.5,
    // 1.1 ms and 3.4 ms. With the keep forgotten each frame the same test read 3.2 / 256.1 ms and 1.3 / 108.1 ms and failed. Before the keep
    // the first frame after a change cost 630 to 1050 ms. The multiple and floor give 36 ms and 25 ms of room over DE1's 30-row frames
    // (3x its worst ratio); the budget is 100 ms, 20x the 3360-row frame here and a tenth of the old 1000 ms bound.
    private const double HistoryMultiple = 4;
    private const double HistoryFloor = 20;
    private const double HistoryBudgetMs = 100;

    /// <summary>
    /// The Everything page with 30 rows and with 3360 rows, timed as ChatFrameTests times its pages: warmed, then alternated, each keeping its best
    /// frame, so a runner sharing its CPU does not push either over. The rows are kept across frames (KeptRows), so a repeat frame builds and
    /// measures none of them; forgetting the keep each frame puts the 3360-row frame at 630 to 1050 ms.
    /// </summary>
    [Theory]
    [InlineData(700, 1.5f, 700)]
    [InlineData(1600, 1f, 900)]
    public void TheEverythingFrameFollowsTheRowsOnScreenNotTheHistory(int width, float dpi, int height)
    {
        var now = Live.At;
        var live = Enumerable.Range(0, 30).Select(i => SessionLine.From(Live.Row($"l{i}", $"working session {i} with a name of some length", i % 3 == 0 ? SessionState.Working : SessionState.Idle), now)).ToList();
        var ended = Enumerable.Range(0, 3330).Select(i => SessionLine.From(Live.Row($"e{i}", $"finished session {i} from long ago with a name of some length", SessionState.Ended), now));
        var few = new SessionsScreen(live, "live from the node", now);
        var many = new SessionsScreen([.. live, .. ended], "live from the node", now);
        using var rendererA = new RgbaImageRenderer((uint)width, (uint)height);
        using var rendererB = new RgbaImageRenderer((uint)width, (uint)height);
        var small = EverythingChrome(rendererA, dpi);
        var big = EverythingChrome(rendererB, dpi);
        var area = new RectF32(0, 0, width, height);
        for (var i = 0; i < 40; i++)
        {
            small.Render(few, area);
            big.Render(many, area);
        }
        double bestFew = double.MaxValue, bestMany = double.MaxValue;
        for (var i = 0; i < 15; i++)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            small.Render(few, area);
            bestFew = Math.Min(bestFew, watch.Elapsed.TotalMilliseconds);
            watch.Restart();
            big.Render(many, area);
            bestMany = Math.Min(bestMany, watch.Elapsed.TotalMilliseconds);
        }
        var line = $"sessions page, Everything bound, {width} wide\t30 rows {bestFew:F1} ms, 3360 rows {bestMany:F1} ms";
        TestContext.Current.TestOutputHelper?.WriteLine(line);
        if (Environment.GetEnvironmentVariable("PILOT_FRAME_TIMES") is { Length: > 0 } file)
        {
            File.AppendAllLines(file, [line]);
        }
        bestMany.ShouldBeLessThan(HistoryBudgetMs, line);
        bestMany.ShouldBeLessThan(bestFew * HistoryMultiple + HistoryFloor, line);
    }

    private static PilotChrome<RgbaImage> EverythingChrome(RgbaImageRenderer renderer, float dpi)
    {
        var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath, DpiScale = dpi };
        chrome.Play.ShowEverything();
        chrome.Show(PilotPage.Sessions);
        return chrome;
    }

    [Fact]
    public async Task AnOlderNodeIsNeverAskedAndItsWholeSnapshotIsTheViewAsToday()
    {
        var feed = await Connected(wire: 34);
        await _node.SendApplied(Live.Snapshot(1, "s-1", Live.Row("a", "alpha", SessionState.Working), Live.Row("e", "ended", SessionState.Ended)));
        feed.Screen(Live.At).Lines.Count.ShouldBe(2);

        feed.WantHistory(true);
        feed.NeedHistory();
        await _node.SendApplied(Live.Changed(2, Live.Row("a", "alpha", SessionState.Idle)));
        _node.HistoryAsks.ShouldBeEmpty();
        feed.HistoryComing.ShouldBeFalse();
        feed.HistoryHere.ShouldBeTrue();
        feed.Screen(Live.At).HistoryComing.ShouldBeFalse();
    }

    // The jumps, through the chrome (R1.1, R1.6): a link or a Home chip to a row the feed lacks asks the history, and selects the row once it is in.

    /// <summary>A window over <c>here</c> and the other nodes of a <see cref="FleetWatch"/>, wired as Program wires the GUI's: its pages are the fleet's merged pages.</summary>
    private sealed class Window : IDisposable
    {
        private readonly RgbaImageRenderer _renderer = new(900, 700);
        private readonly NodeFeed _here;
        private readonly FleetWatch _fleet;

        public Window(NodeFeed here, FleetWatch fleet)
        {
            _here = here;
            _fleet = fleet;
            Chrome = new PilotChrome<RgbaImage>(_renderer, new SessionsView<RgbaImage>(_renderer)) { FontPath = SessionsCapture.FontPath, Clock = () => Live.At };
            Chrome.LinkCardTranscripts(() => Pages.Sessions, () => Pages.Flights, jobs: () => Pages.Jobs);
            Chrome.OnNeedHistory = () =>
            {
                Needs++;
                here.NeedHistory();
                fleet.NeedHistory();
            };
            Chrome.HistoryHere = () => here.HistoryHere && fleet.HistoryHere;
            Chrome.Show(PilotPage.Home);
        }

        public PilotChrome<RgbaImage> Chrome { get; }

        public int Needs { get; private set; }

        public FleetPages Pages => _fleet.Pages("here", _here, Chrome.Nodes, Live.At);

        /// <summary>Two frames: the first lays the page out, the second takes what a jump left pending.</summary>
        public void Draw()
        {
            for (var i = 0; i < 2; i++)
            {
                var pages = Pages;
                Chrome.Render(pages.Sessions, pages.Flights, pages.Cards, pages.Jobs, new RectF32(0, 0, 900, 700));
            }
        }

        public string? SelectedJob => Chrome.Jobs.Selected is var i and >= 0 && i < Chrome.Jobs.Shown.Count ? Chrome.Jobs.Shown[i] : null;

        public void Dispose() => _renderer.Dispose();
    }

    private static PilotLink Link(string text)
    {
        PilotLink.TryParse(text, out var link).ShouldBeTrue();
        return link;
    }

    private static FleetWatch NoOtherNode() => new(_ => throw new InvalidOperationException("no other node in this test"));

    [Fact]
    public async Task ALinkToAPeersEndedSessionSelectsItOnceThePeersHistoryArrivesNotWhenThisNodesDoes()
    {
        var peer = new FakeNode();
        await using var fleet = new FleetWatch(_ => Feed(peer));
        var here = Feed();
        here.Start();
        fleet.Know([("10.0.0.2:7000", "DE1")]);
        await _node.Opened(1);
        await peer.Opened(1);
        await _node.SendApplied(Live.Snapshot(1, "s-1", Live.Row("a", "alpha", SessionState.Working)));
        await peer.SendApplied(Live.Snapshot(1, "s-2", Live.Row("b", "beta", SessionState.Working)));
        using var window = new Window(here, fleet);
        window.Draw();

        window.Chrome.OpenLink(Link("pilot://session/gone")).ShouldBeNull();
        window.Needs.ShouldBe(1);
        await _node.Asked(1);
        await peer.Asked(1);
        window.Draw();
        window.Chrome.Page.ShouldBe(PilotPage.Sessions);

        // This node's history lands first, without the row: the jump keeps waiting, as the peer's pages are still coming.
        await _node.SendApplied(History(1, last: true));
        window.Pages.Sessions.HistoryComing.ShouldBeTrue("the peer's history has not arrived");
        window.Chrome.HistoryHere.ShouldNotBeNull()().ShouldBeFalse();
        window.Draw();
        (window.Chrome.Sessions.SelectedId?.EndsWith("gone", StringComparison.Ordinal) ?? false).ShouldBeFalse();

        await peer.SendApplied(History(1, last: true, Live.Row("gone", "ended on DE1", SessionState.Ended)));
        window.Draw();
        var gone = window.Pages.Sessions.Lines.Single(l => l.Row.Id == "gone");
        window.Chrome.Sessions.SelectedId.ShouldBe(gone.Key);
        window.Pages.Sessions.HistoryComing.ShouldBeFalse();
    }

    [Fact]
    public async Task ALinkToAnEndedSessionAsksTheHistoryAndSelectsItWhenItArrives()
    {
        await using var fleet = NoOtherNode();
        var here = await Connected();
        await _node.SendApplied(Live.Snapshot(1, "s-1", Live.Row("a", "alpha", SessionState.Working)));
        using var window = new Window(here, fleet);
        window.Draw();

        window.Chrome.OpenLink(Link("pilot://session/gone")).ShouldBeNull();
        window.Needs.ShouldBe(1);
        await _node.Asked(1);
        window.Draw();
        window.Chrome.Sessions.SelectedId.ShouldNotBe("gone");

        await _node.SendApplied(History(1, last: true, Live.Row("gone", "finished long ago", SessionState.Ended)));
        window.Draw();
        window.Chrome.Sessions.SelectedId.ShouldBe("gone");
    }

    [Fact]
    public async Task ALinkToASessionAnOlderNodeLacksDoesNotWaitForAHistoryThatNeverComes()
    {
        await using var fleet = NoOtherNode();
        var here = await Connected(wire: 34);
        await _node.SendApplied(Live.Snapshot(1, "s-1", Live.Row("a", "alpha", SessionState.Working)));
        using var window = new Window(here, fleet);
        window.Draw();

        window.Chrome.OpenLink(Link("pilot://session/late")).ShouldBeNull();
        window.Draw();
        _node.HistoryAsks.ShouldBeEmpty();

        // The row turns up later as an ordinary delta: a wait left pending would select it now, under the person's hand.
        await _node.SendApplied(Live.Added(2, Live.Row("late", "started since", SessionState.Working)));
        window.Draw();
        window.Chrome.Sessions.SelectedId.ShouldNotBe("late");
    }

    [Fact]
    public async Task AJumpToAnOldJobAsksTheHistoryAndSelectsItWhenItArrives()
    {
        await using var fleet = NoOtherNode();
        var here = await Connected();
        await _node.SendApplied(Live.Snapshot(1, "s-1", Live.Row("a", "alpha", SessionState.Working)) with { Jobs = [Job("j-run", JobState.Running)] });
        using var window = new Window(here, fleet);
        window.Draw();

        var old = Job("j-old", JobState.Succeeded);
        window.Chrome.Home.OnJob.ShouldNotBeNull()(JobLine.Build([old], Live.At)[0]);
        window.Needs.ShouldBe(1);
        window.Chrome.Page.ShouldBe(PilotPage.Jobs);
        await _node.Asked(1);
        window.Draw();
        window.SelectedJob.ShouldNotBe("j-old");

        await _node.SendApplied(JobHistory(1, old));
        window.Draw();
        window.SelectedJob.ShouldBe("j-old");
    }

    [Fact]
    public async Task AJumpToAJobAnOlderNodeLacksDoesNotWaitForAHistoryThatNeverComes()
    {
        await using var fleet = NoOtherNode();
        var here = await Connected(wire: 34);
        await _node.SendApplied(Live.Snapshot(1, "s-1", Live.Row("a", "alpha", SessionState.Working)) with { Jobs = [Job("j-run", JobState.Running)] });
        using var window = new Window(here, fleet);
        window.Draw();

        var late = Job("j-late", JobState.Running);
        window.Chrome.Home.OnJob.ShouldNotBeNull()(JobLine.Build([late], Live.At)[0]);
        window.Needs.ShouldBe(1);
        window.Draw();
        _node.HistoryAsks.ShouldBeEmpty();

        await _node.SendApplied(new JobAddedEvent { Seq = 2, At = Live.At, Job = late });
        window.Draw();
        window.SelectedJob.ShouldNotBe("j-late");
    }

    // A landed flight's sessions are history (R1.2): Everything on the Flights page, or a landed flight's page, asks for them, and its row says they are coming meanwhile.

    private static FlightRow Landed(string code) => new()
    {
        Code = code, Repo = "pilot", RepoPath = "/r/pilot", Issue = 9, Title = "Landed one", Branch = $"flight/{code.ToLowerInvariant()}",
        Worktree = $"/r/pilot/.claude/worktrees/{code.ToLowerInvariant()}", Base = "origin/main", State = FlightState.Landed, CreatedAt = Live.At.AddDays(-2),
        LandedAt = Live.At.AddDays(-1),
    };

    private static SessionRow WorkerOf(string flight, string id) => Live.Row(id, $"{flight.ToLowerInvariant()}-worker", SessionState.Ended) with { Flight = flight, EndedAt = Live.At.AddDays(-1) };

    [Fact]
    public async Task ALandedFlightsRowSaysItsSessionsAreComingThenCountsThemWhenTheHistoryArrives()
    {
        var feed = await Connected();
        await _node.SendApplied(Live.Snapshot(1, "s-1", Live.Row("a", "alpha", SessionState.Working)) with { Flights = [Landed("PIL9")] });
        feed.Flights(Live.At).Lines.Single().Sessions.ShouldBe("no session", "nothing asked: the in-play view, as before");

        feed.WantHistory(true);
        await _node.Asked(1);
        var waiting = feed.Flights(Live.At);
        waiting.HistoryComing.ShouldBeTrue();
        waiting.Lines.Single().Sessions.ShouldBe(FlightLine.SessionsComing);
        waiting.Summary.ShouldContain("landed flights' sessions are coming");

        await _node.SendApplied(History(1, last: true, WorkerOf("PIL9", "w1"), WorkerOf("PIL9", "w2")));
        var filled = feed.Flights(Live.At);
        filled.HistoryComing.ShouldBeFalse();
        filled.Lines.Single().Sessions.ShouldBe("2 sessions · 0 live");
        filled.Lines.Single().AllSessions.Select(s => s.Id).ShouldBe(["w1", "w2"], ignoreOrder: true);
        filled.Summary.ShouldNotContain("coming");
    }

    [Fact]
    public void TheFlightsPageWantsHistoryInEverythingAndOnALandedFlightsPageButNotInPlay()
    {
        using var renderer = new RgbaImageRenderer(900, 700);
        var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath, Clock = () => Live.At };
        var flights = new FlightsScreen(FlightLine.Build([Landed("PIL9")], [], Live.At), "test", Live.At);
        var sessions = new SessionsScreen([], "test", Live.At);
        chrome.Show(PilotPage.Flights);
        chrome.Flights.Mode = FlightsViewMode.List;
        chrome.Render(sessions, flights, new RectF32(0, 0, 900, 700));
        chrome.Play.InPlay.ShouldBeTrue();
        chrome.WantsHistory.ShouldBeFalse("In play lists no landed flight");

        chrome.Play.ShowEverything();
        chrome.WantsHistory.ShouldBeTrue("Everything lists the landed flights, whose rows count their sessions");

        chrome.Play.ShowInPlay();
        chrome.Flights.OpenDetail("PIL9");
        chrome.Render(sessions, flights, new RectF32(0, 0, 900, 700));
        chrome.WantsHistory.ShouldBeTrue("a landed flight's page lists its sessions");
    }

    // The hidden count while the history is coming (R1.12): it counts only the ended rows the in-play snapshot carried, so it says it is a count so far.

    [Fact]
    public void TheHiddenCountSaysItIsSoFarWhileTheHistoryIsComing()
    {
        var lines = new[] { Live.Row("a", "alpha", SessionState.Working), Live.Row("e", "ended", SessionState.Ended) }.Select(r => SessionLine.From(r, Live.At)).ToList();
        var coming = new SessionsScreen(lines, "test", Live.At) { HistoryComing = true }.InPlay();
        coming.Hidden.ShouldBe("1 ended hidden so far");
        coming.Summary.ShouldContain("1 ended hidden so far · ended sessions are coming");
        new SessionsScreen(lines, "test", Live.At).InPlay().Hidden.ShouldBe("1 ended hidden");

        var jobs = JobLine.Build([Job("j-run", JobState.Running), Job("j-old", JobState.Succeeded)], Live.At);
        new JobsScreen(jobs, "test", Live.At) { HistoryComing = true }.InPlay().Hidden.ShouldBe("1 finished hidden so far");
        new JobsScreen(jobs, "test", Live.At).InPlay().Hidden.ShouldBe("1 finished hidden");
    }
}
