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
/// when a view wants it or a jump names a row the feed lacks. Against a fake node; the page reads of the feed are the real ones.
/// </summary>
public sealed class FeedHistoryTests : IAsyncDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly FakeNode _node = new();
    private readonly List<NodeFeed> _feeds = [];

    public async ValueTask DisposeAsync()
    {
        foreach (var feed in _feeds)
        {
            await feed.DisposeAsync();
        }
    }

    private NodeFeed Feed(int wire = NodeWire.Version)
    {
        var feed = new NodeFeed(_node.Open, "node.sock", TimeSpan.FromMilliseconds(20), nodeInfo: _ => Task.FromResult(Info(wire)), inPlay: true);
        _feeds.Add(feed);
        return feed;
    }

    private static NodeInfo Info(int wire) => new()
    {
        WireVersion = wire, Version = "2.0.9", MachineName = "DESKTOP-7", MachinePrefix = "SE1", ProcessId = 1, StartedAt = Live.At,
        DataFolder = "/d", SocketPath = "/s", Stream = "s-1",
    };

    private static async Task Until(Func<bool> condition)
    {
        for (var i = 0; i < 500 && !condition(); i++)
        {
            await Task.Delay(10, Ct);
        }
        condition().ShouldBeTrue();
    }

    private static SnapshotHistoryEvent History(long seq, bool last, params SessionRow[] sessions) =>
        new() { Seq = seq, At = Live.At, Page = 0, Last = last, Sessions = sessions };

    private async Task Connect(NodeFeed feed, int open = 1)
    {
        feed.Start();
        await Until(() => _node.OpenCount == open);
    }

    [Fact]
    public async Task TheFirstViewIsDrawnFromTheInPlaySnapshotAndNothingIsAskedUntilAViewWantsHistory()
    {
        var feed = Feed();
        await Connect(feed);
        _node.Send(Live.Snapshot(1, "s-1", Live.Row("a", "alpha", SessionState.Working)));
        await Until(() => feed.Node is not null && feed.Screen(Live.At).Lines.Count == 1);

        feed.WantHistory(false);
        await Task.Delay(50, Ct);
        _node.HistoryAsks.ShouldBeEmpty();
        feed.HistoryComing.ShouldBeFalse();
        feed.Screen(Live.At).HistoryComing.ShouldBeFalse();
    }

    [Fact]
    public async Task ChoosingEverythingAsksOnceAndThePageFillsWhenTheHistoryArrives()
    {
        var feed = Feed();
        await Connect(feed);
        _node.Send(Live.Snapshot(1, "s-1", Live.Row("a", "alpha", SessionState.Working)));
        await Until(() => feed.Node is not null && feed.Screen(Live.At).Lines.Count == 1);

        feed.WantHistory(true);
        feed.WantHistory(true);
        feed.WantHistory(true);
        await Until(() => !_node.HistoryAsks.IsEmpty);
        await Task.Delay(50, Ct);
        _node.HistoryAsks.ToArray().ShouldBe([1], "asked once, over the first stream");
        feed.HistoryComing.ShouldBeTrue();
        var waiting = feed.Screen(Live.At);
        waiting.HistoryComing.ShouldBeTrue();
        waiting.Summary.ShouldContain("coming");
        waiting.Lines.Count.ShouldBe(1);

        _node.Send(History(1, last: false, Live.Row("e1", "old one", SessionState.Ended)));
        await Until(() => feed.Screen(Live.At).Lines.Count == 2);
        feed.HistoryComing.ShouldBeTrue("the last page is not in");
        _node.Send(History(1, last: true, Live.Row("e2", "old two", SessionState.Ended)));
        await Until(() => !feed.HistoryComing);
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
        await Connect(feed);
        await Until(() => !_node.HistoryAsks.IsEmpty);
        _node.Send(Live.Snapshot(1, "s-1", Live.Row("a", "alpha", SessionState.Working)));
        await Until(() => feed.Node is not null && feed.Screen(Live.At).Lines.Count == 1);
        await Task.Delay(50, Ct);

        _node.HistoryAsks.ToArray().ShouldBe([1], "the snapshot's arrival did not clear the ask made before it");
    }

    [Fact]
    public async Task TheFeedsOfTheOtherNodesAskTheirHistoryToo()
    {
        await using var fleet = new FleetWatch(_ => Feed());
        fleet.Know([("10.0.0.2:7000", "DE1")]);
        await Until(() => _node.OpenCount == 1);
        _node.Send(Live.Snapshot(1, "s-1", Live.Row("a", "alpha", SessionState.Working)));

        fleet.WantHistory(true);
        await Until(() => !_node.HistoryAsks.IsEmpty);
        _node.Send(History(1, last: true, Live.Row("gone", "ended on the other node", SessionState.Ended)));

        var feeds = fleet.Feeds("here", Feed(), Live.At);
        await Until(() => feeds.Any(f => f.Feed.Screen(Live.At).Lines.Any(l => l.Row.Id == "gone")));
    }

    [Fact]
    public async Task AJumpToAnEndedSessionTheFeedLacksAsksAndThenHoldsIt()
    {
        var feed = Feed();
        await Connect(feed);
        _node.Send(Live.Snapshot(1, "s-1", Live.Row("a", "alpha", SessionState.Working)));
        await Until(() => feed.Node is not null && feed.Screen(Live.At).Lines.Count == 1);

        feed.WantHistory(false);
        feed.NeedHistory();
        await Until(() => !_node.HistoryAsks.IsEmpty);
        feed.HistoryComing.ShouldBeTrue();
        feed.Screen(Live.At).Lines.Any(l => l.Row.Id == "gone").ShouldBeFalse();

        _node.Send(History(1, last: true, Live.Row("gone", "finished long ago", SessionState.Ended)));
        await Until(() => feed.Screen(Live.At).Lines.Any(l => l.Row.Id == "gone"));
        feed.HistoryComing.ShouldBeFalse("a jump's need ends with the history");
    }

    [Fact]
    public async Task AReconnectThatResumesDoesNotAskAgainAndOneThatGetsASnapshotAsksWhileAViewStillWantsIt()
    {
        var feed = Feed();
        await Connect(feed);
        _node.Send(Live.Snapshot(1, "s-1", Live.Row("a", "alpha", SessionState.Working)));
        await Until(() => feed.Node is not null && feed.Screen(Live.At).Lines.Count == 1);
        feed.WantHistory(true);
        await Until(() => !_node.HistoryAsks.IsEmpty);
        _node.Send(History(1, last: true, Live.Row("e", "ended", SessionState.Ended)));
        await Until(() => !feed.HistoryComing);

        // The stream drops and resumes with since: the mirror holds the history, so nothing is asked.
        _node.Close();
        await Until(() => _node.OpenCount == 2);
        _node.Opens[1].Since.ShouldBe(1);
        _node.Send(Live.Changed(2, Live.Row("a", "alpha", SessionState.Idle)));
        await Until(() => feed.Screen(Live.At).Lines.Any(l => l.Row.State == SessionState.Idle));
        feed.WantHistory(true);
        await Task.Delay(50, Ct);
        _node.HistoryAsks.Count.ShouldBe(1);

        // A snapshot on the next reconnect is in play only again: the feed asks, as a view still wants it.
        _node.Close();
        await Until(() => _node.OpenCount == 3);
        _node.Send(Live.Snapshot(9, "s-2", Live.Row("a", "alpha", SessionState.Working)));
        await Until(() => _node.HistoryAsks.Count == 2);
        _node.HistoryAsks.ToArray().ShouldBe([1, 3]);
    }

    /// <summary>
    /// The Sessions page in Everything before and after the history arrives, bright and dark, narrow and wide: the page says in words that the
    /// ended sessions are coming and then holds them, with no text over text. The frame time of each is measured with SE1's counts of history
    /// rows (3330 sessions). PILOT_TEST_CAPTURE (or a job's PILOT_JOB_ARTIFACTS) names a folder for the PNGs and the frame times; without it nothing is written.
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
                frames.Skip(1).Max().ShouldBeLessThan(1000d, line);
            }
        }
    }

    [Fact]
    public async Task AnOlderNodeIsNeverAskedAndItsWholeSnapshotIsTheViewAsToday()
    {
        var feed = Feed(wire: 34);
        await Connect(feed);
        _node.Send(Live.Snapshot(1, "s-1", Live.Row("a", "alpha", SessionState.Working), Live.Row("e", "ended", SessionState.Ended)));
        await Until(() => feed.Node is not null && feed.Screen(Live.At).Lines.Count == 2);

        feed.WantHistory(true);
        feed.NeedHistory();
        await Task.Delay(50, Ct);
        _node.HistoryAsks.ShouldBeEmpty();
        feed.HistoryComing.ShouldBeFalse();
        feed.HistoryHere.ShouldBeTrue();
        feed.Screen(Live.At).HistoryComing.ShouldBeFalse();
    }
}
