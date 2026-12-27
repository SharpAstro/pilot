using System.Threading.Channels;
using DIR.Lib;
using Microsoft.Extensions.Logging.Abstractions;
using Pilot.Contracts;
using Pilot.Gui;
using Pilot.Ui;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// The page builder (#193): the only place a screen is built, woken by the feeds' changes, the render thread's asks and the once-a-second look,
/// all on <see cref="FakeClock"/> and two <see cref="FakeNode"/> feeds, in memory. A build is seen through the fleet's <c>canCommand</c> (asked once
/// for the remote node on every build), a settled look through <see cref="PageBuilder{TSurface}.Looked"/>: no test polls or waits on the wall clock,
/// every await has a test timeout.
/// </summary>
public sealed class PageBuilderTests
{
    private const string Remote = "10.0.0.9:47731";
    private static readonly TimeSpan Gap = PageBuilder<RgbaImage>.Gap;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static NodeInfo Info(string prefix, string stream) => new()
    {
        WireVersion = 1, Version = "2.0.9", MachineName = prefix, MachinePrefix = prefix, ProcessId = 1, StartedAt = Live.At,
        DataFolder = "/d", SocketPath = "/s", Stream = stream,
    };

    private sealed class Rig : IAsyncDisposable
    {
        public readonly FakeClock Clock = new();
        public readonly FakeNode Here = new();
        public readonly FakeNode There = new();
        // Set by Open: the properties say so when a test reads one first.
        private NodeFeed? _feed;
        private FleetWatch? _fleet;
        private PilotChrome<RgbaImage>? _chrome;
        private FrameWatch? _frames;
        private PageBuilder<RgbaImage>? _builder;
        public NodeFeed Feed { get => _feed ?? throw NotOpen(nameof(Feed)); private set => _feed = value; }
        public FleetWatch Fleet { get => _fleet ?? throw NotOpen(nameof(Fleet)); private set => _fleet = value; }
        public PilotChrome<RgbaImage> Chrome { get => _chrome ?? throw NotOpen(nameof(Chrome)); private set => _chrome = value; }
        public FrameWatch Frames { get => _frames ?? throw NotOpen(nameof(Frames)); private set => _frames = value; }
        public PageBuilder<RgbaImage> Builder { get => _builder ?? throw NotOpen(nameof(Builder)); private set => _builder = value; }
        private static InvalidOperationException NotOpen(string what) => new($"{what} is not there yet: Open has not run");
        public readonly CancellationTokenSource Stop = new();
        private long _seq = 1;

        // One entry per build: the thread it ran on and the time on the fake clock; and one per settled look.
        public readonly Channel<(int Thread, DateTimeOffset At)> Builds = Channel.CreateUnbounded<(int, DateTimeOffset)>();
        public readonly Channel<bool> Looks = Channel.CreateUnbounded<bool>();
        public readonly List<(int Thread, DateTimeOffset At)> BuildLog = [];

        public async Task Open(PilotPage page = PilotPage.Home)
        {
            Feed = new NodeFeed(Here.Open, "node.sock", TimeSpan.FromMilliseconds(20), nodeInfo: _ => Task.FromResult(Info("SE1", "s-se1")));
            var thereKnown = Task.CompletedTask;
            Fleet = new FleetWatch(_ =>
            {
                var there = new NodeFeed(There.Open, Remote, TimeSpan.FromMilliseconds(20), nodeInfo: _ => Task.FromResult(Info("DE1", "s-de1")));
                thereKnown = FakeNode.Known(there);
                return there;
            });
            var hereKnown = FakeNode.Known(Feed);
            Feed.Start();
            Fleet.Know([(Remote, "DE1")]);
            await Here.Opened(1);
            await There.Opened(1);
            await hereKnown;
            await thereKnown;
            // A job that failed 30 s before the tasks glyph stops saying "failed just now" (PlayFilter.JobsFinished): the one clock word Home draws that turns over.
            var failed = new JobRow
            {
                Id = "se1j1", Command = "dotnet test", Cwd = @"C:\work", State = JobState.Failed, LogPath = "/data/jobs/1.log", Timeout = TimeSpan.FromHours(1),
                StartedAt = Clock.GetUtcNow().AddHours(-1), EndedAt = Clock.GetUtcNow() - PlayFilter.JobsFinished + TimeSpan.FromSeconds(30),
            };
            var row = Live.Row("se1000001", "se1-pil1-worker", SessionState.Working);
            await Here.SendApplied(new SnapshotEvent { Seq = 1, At = Clock.GetUtcNow(), Stream = "s-se1", Notes = [], Sessions = [row], Jobs = [failed] });
            await There.SendApplied(Live.Snapshot(1, "s-de1", Live.Row("de1000001", "de1-pil2-worker", SessionState.Idle)));
            var renderer = new RgbaImageRenderer(800, 600);
            Chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath, Clock = () => Clock.GetUtcNow() };
            Chrome.Show(page);
            Frames = new FrameWatch(NullLogger.Instance);
            Builder = new PageBuilder<RgbaImage>(Feed, Fleet, Chrome, Frames, Clock, "node.sock",
                canCommand: (_, _) =>
                {
                    var made = (Environment.CurrentManagedThreadId, Clock.GetUtcNow());
                    Builds.Writer.TryWrite(made);
                    return true;
                },
                held: () => [], lookAtFleet: () => { }, lightShown: () => null, askFrame: _ => { }, say: line =>
                {
                    // A build that failed is said: the test reading builds or looks gets the message instead of waiting.
                    Builds.Writer.TryComplete(new InvalidOperationException(line));
                    Looks.Writer.TryComplete(new InvalidOperationException(line));
                }, initialPage: page, stop: Stop.Token);
            Builder.Looked += built => Looks.Writer.TryWrite(built);
        }

        public Task Delta()
        {
            _seq++;
            return Here.SendApplied(Live.Changed(_seq, Live.Row("se1000001", "se1-pil1-worker", SessionState.Working) with { ContextTokens = 1000 + (int)_seq }));
        }

        /// <summary>Awaits the next build, failing after a test timeout, and records it.</summary>
        public async Task<(int Thread, DateTimeOffset At)> NextBuild()
        {
            var made = await Builds.Reader.ReadAsync(Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), Ct);
            BuildLog.Add(made);
            return made;
        }

        public Task<bool> NextLook() => Looks.Reader.ReadAsync(Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), Ct);

        public async ValueTask DisposeAsync()
        {
            await Stop.CancelAsync();
            await Feed.DisposeAsync();
            await Fleet.DisposeAsync();
        }
    }

    [Fact]
    public async Task EveryBuildRunsOffTheRenderThreadAndAFramesPickUpAndRenderNoteNone()
    {
        await using var rig = new Rig();
        await rig.Open();
        RenderThread.Reset();
        var task = rig.Builder.Start();
        var first = await rig.NextBuild();
        RenderThread.Reset();
        // The render thread is a thread of its own, started while the builder's pool thread is alive: its id is no builder thread's.
        var (renderThread, noted) = await Task.Factory.StartNew(() =>
        {
            var id = FrameOnMarkedThread(rig, out var count);
            return (id, count);
        }, Ct, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        noted.ShouldBe(0, "a frame's pick-up and chrome.Render note no build on the render thread");
        first.Thread.ShouldNotBe(renderThread, "the page builder's build ran on a pool thread");

        await rig.Delta();
        rig.Clock.Advance(Gap);
        var second = await rig.NextBuild();
        RenderThread.Builds.ShouldBe(0, "no build was made on a marked thread");

        // The guard counts one: a build made on a marked thread is noted (and only on it).
        MarkedBuild(rig).ShouldBeGreaterThan(0, "the guard counts a screen built on the render thread");
        rig.Stop.Cancel();
        await task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
    }

    // A frame as Program's render does it: the pick-up of the newest build, then the chrome's render, all on this marked thread.
    private static int FrameOnMarkedThread(Rig rig, out long noted)
    {
        RenderThread.Mark();
        try
        {
            var pages = rig.Builder.Latest.ShouldNotBeNull();
            rig.Chrome.Flights.Jobs = pages.Item1.JobRows;
            rig.Chrome.Summaries.Shelf = pages.Item1.Summaries ?? SummaryShelf.Empty;
            rig.Chrome.Render(pages.Item1.Sessions, pages.Item1.Flights, pages.Item1.Cards, pages.Item1.Jobs, pages.Item2, pages.Item1.Repos, pages.Item1.PullRequests,
                new RectF32(0, 0, 800, 600), pages.Item1.Machines, pages.Item1.Ideas);
            noted = RenderThread.Builds;
            RenderThread.IsMarked.ShouldBeTrue("the render loop's thread marks itself");
            return Environment.CurrentManagedThreadId;
        }
        finally
        {
            RenderThread.Unmark();
        }
    }

    private static long MarkedBuild(Rig rig)
    {
        RenderThread.Mark();
        try
        {
            _ = rig.Fleet.Pages("node.sock", rig.Feed, rig.Chrome.Nodes, rig.Clock.GetUtcNow());
            return RenderThread.Builds;
        }
        finally
        {
            RenderThread.Unmark();
        }
    }

    [Fact]
    public async Task AThreadNotMarkedNotesNothing()
    {
        await using var rig = new Rig();
        await rig.Open();
        RenderThread.Reset();
        RenderThread.IsMarked.ShouldBeFalse();
        _ = rig.Feed.Screen(rig.Clock.GetUtcNow());
        RenderThread.Builds.ShouldBe(0);
    }

    [Fact]
    public async Task AFirstBuildOnTheRenderThreadIsReportedOnceWithItsStack()
    {
        await using var rig = new Rig();
        await rig.Open();
        RenderThread.Reset();
        var reports = new List<string>();
        void Report(string text) => reports.Add(text);
        RenderThread.FirstBuild += Report;
        try
        {
            MarkedBuild(rig);
            MarkedBuild(rig);
        }
        finally
        {
            RenderThread.FirstBuild -= Report;
        }
        reports.Count.ShouldBe(1, "only the first is reported");
        reports[0].ShouldContain("FleetWatch.Pages");
        reports[0].ShouldContain("MarkedBuild", customMessage: "with its stack");
    }

    [Fact]
    public async Task AFiftyDeltaBurstInsideOneGapMakesOneBuildAndTwoBuildsAreNeverCloserThanTheGap()
    {
        await using var rig = new Rig();
        await rig.Open();
        var task = rig.Builder.Start();
        await rig.NextBuild();
        for (var i = 0; i < 50; i++)
        {
            await rig.Delta();
        }
        // Nothing is built inside the gap, however many deltas came: the next build waits for the gap's end on the fake clock.
        // The builder may arm its timer between the two steps; WaitAsync re-arms for that (#1887), and the arming race itself is
        // proved by TheBuilderIsWokenAtTheDeadlineWhenTheClockMovesWhileItArms.
        rig.Clock.Advance(Gap - TimeSpan.FromMilliseconds(1));
        // (A build runs on the pool after a yield, so it may not be in the channel yet; the build times below are what catch an early one.)
        rig.Clock.Advance(TimeSpan.FromMilliseconds(1));
        await rig.NextBuild();
        rig.BuildLog.Count.ShouldBe(2, "the burst is one build");
        (rig.BuildLog[1].At - rig.BuildLog[0].At).ShouldBeGreaterThanOrEqualTo(Gap, "nothing is built inside the gap, however many deltas came");

        // More deltas straight after: the next build is a full gap after the last.
        await rig.Delta();
        rig.Clock.Advance(Gap);
        await rig.NextBuild();
        rig.BuildLog.Count.ShouldBe(3);
        for (var i = 1; i < rig.BuildLog.Count; i++)
        {
            (rig.BuildLog[i].At - rig.BuildLog[i - 1].At).ShouldBeGreaterThanOrEqualTo(Gap, $"build {i} follows build {i - 1} by at least the gap");
        }
        rig.Stop.Cancel();
        await task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
    }

    [Fact]
    public async Task AnAskBuildsAtOnceButNeverCloserThanTheLeastGap()
    {
        await using var rig = new Rig();
        await rig.Open();
        var task = rig.Builder.Start();
        await rig.NextBuild();
        rig.Builder.Ask(PilotPage.Sessions);
        // The builder may arm its timer between the two steps; WaitAsync re-arms for that (#1887).
        rig.Clock.Advance(PageBuilder<RgbaImage>.MinGap - TimeSpan.FromMilliseconds(1));
        // (A build runs on the pool after a yield, so it may not be in the channel yet; the build times below are what catch an early one.)
        rig.Clock.Advance(TimeSpan.FromMilliseconds(1));
        await rig.NextBuild();
        (rig.BuildLog[1].At - rig.BuildLog[0].At).ShouldBeGreaterThanOrEqualTo(PageBuilder<RgbaImage>.MinGap);
        PageBuilder<RgbaImage>.MinGap.ShouldBeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(50));
        PageBuilder<RgbaImage>.Gap.ShouldBeGreaterThanOrEqualTo(PageBuilder<RgbaImage>.MinGap);
        rig.Stop.Cancel();
        await task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
    }

    // The race of #1887: the builder reads the clock (the whole wait left), the clock moves 1 ms short of the deadline, the builder arms its timer from
    // the moved hand, and the last millisecond must still wake it. The hook moves the clock inside the arming, so no scheduling decides the order.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheBuilderIsWokenAtTheDeadlineWhenTheClockMovesWhileItArms(bool ask)
    {
        await using var rig = new Rig();
        await rig.Open();
        // The builder is parked first: the idle wait after the first build (longer than the gap, and the only timer that long) is let through by a hook
        // that moves nothing, set before the builder starts. Then nothing is pending in the wake channel when the one signal below is sent, so that signal
        // ends the idle wait, the builder reads the clock afresh and arms for the deadline into the real hook, with no scheduling deciding the order.
        var parked = rig.Clock.MoveWhileArming(due => due > Gap, TimeSpan.Zero);
        var task = rig.Builder.Start();
        await rig.NextBuild();
        await parked.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        var wait = ask ? PageBuilder<RgbaImage>.MinGap : Gap;
        var short1 = TimeSpan.FromMilliseconds(1);
        var moved = rig.Clock.MoveWhileArming(wait, wait - short1);
        if (ask)
        {
            rig.Builder.Ask(PilotPage.Sessions);
        }
        else
        {
            // A new set of token counts is a change that builds at the gap, and it raises one wake, no feed signal.
            IReadOnlyDictionary<string, long> counts = new Dictionary<string, long> { ["se1-pil1"] = 1 };
            rig.Builder.Tokens = () => counts;
            rig.Builder.Wake();
        }
        await moved.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        rig.Clock.Advance(short1);
        await rig.NextBuild();
        (rig.BuildLog[1].At - rig.BuildLog[0].At).ShouldBe(wait, "the build came exactly at the deadline");
        rig.Stop.Cancel();
        await task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
    }

    [Fact]
    public async Task WithNoChangeAndNothingAskedNothingIsBuiltAndTheOnceASecondLookBuildsWhenAClockWordTurnsOver()
    {
        await using var rig = new Rig();
        await rig.Open();
        var task = rig.Builder.Start();
        await rig.NextBuild();
        (await rig.NextLook()).ShouldBeTrue();

        // A second at a time for 20 s: no node event, nothing asked, and nothing the Home page draws turns over, so every look finds nothing to build.
        for (var i = 0; i < 20; i++)
        {
            rig.Clock.Advance(PageBuilder<RgbaImage>.Look);
            (await rig.NextLook()).ShouldBeFalse($"look {i}: nothing the page draws turned over");
        }
        rig.Builds.Reader.TryPeek(out _).ShouldBeFalse("no build was made");

        // The failed job's "failed just now" runs out: the next look sees the glyph turn over and builds.
        rig.Clock.Advance(TimeSpan.FromMinutes(1));
        (await rig.NextLook()).ShouldBeTrue("a clock word the shown page draws turned over");
        await rig.NextBuild();
        rig.Stop.Cancel();
        await task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
    }
}
