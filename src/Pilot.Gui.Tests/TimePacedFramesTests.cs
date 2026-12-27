using System.Threading.Channels;
using DIR.Lib;
using Microsoft.Extensions.Logging.Abstractions;
using Pilot.Contracts;
using Pilot.Gui;
using Pilot.Ui;
using SdlVulkan.Renderer;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// Time-driven frames (pilot #1443): a build owed only because a clock word turned over is declared to SdlVulkan's frame schedule, which draws it at the
/// page's interval stretched until such frames take no more than 1/20 of a core; a node event is still drawn at once. All of it on <see cref="FakeClock"/>,
/// a fake processor-time reading and a node's feed in memory: no wall clock, no window, no waiting.
/// </summary>
public sealed class TimePacedFramesTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);

    private static NodeInfo Info() => new()
    {
        WireVersion = 1, Version = "2.0.9", MachineName = "SE1", MachinePrefix = "SE1", ProcessId = 1, StartedAt = Live.At,
        DataFolder = "/d", SocketPath = "/s", Stream = "s-se1",
    };

    // The builder, the frame schedule and the frame watch wired as Program wires them, on one fake clock and one fake processor time.
    private sealed class Rig : IAsyncDisposable
    {
        public readonly FakeClock Clock = new();
        public readonly FakeNode Here = new();
        public readonly CancellationTokenSource Stop = new();
        public readonly Channel<bool> Looks = Channel.CreateUnbounded<bool>();
        public readonly List<FrameCause> Asked = [];
        public TimeSpan Cpu = TimeSpan.FromSeconds(10);
        public readonly FrameSchedule Schedule;
        public TimeSpan? Declared;
        public int Declarations;
        public int FleetLooks;
        // The update light's text while it shows (null while it does not); the builder reads it on each look.
        public volatile string? Light;
        private NodeFeed? _feed;
        private FleetWatch? _fleet;
        private PageBuilder<RgbaImage>? _builder;
        private PilotChrome<RgbaImage>? _chrome;
        private Task? _running;
        private long _seq = 1;

        public Rig()
        {
            Schedule = new FrameSchedule(Clock, () => Cpu);
        }

        public PageBuilder<RgbaImage> Builder => _builder ?? throw new InvalidOperationException("Open has not run");

        // A full frame measured at `cost` of processor: the schedule reads it once its window has run out.
        public void MeasureFullFrame(TimeSpan cost)
        {
            Schedule.Full();
            Schedule.BeginFrame().Count.ShouldBe(0);
            Cpu += cost;
            Clock.Advance(FrameSchedule.CostWindow);
            Schedule.IsFrameOwed();
        }

        // `heardAgo` is how long ago the row was last heard from (5 s, a word that turns by the second, unless a test says otherwise).
        // `builderPace` replaces the pace the builder reads (set before it starts), for a test where it disagrees with the schedule's.
        public async Task Open(PilotPage page, bool withRow = true, TimeSpan? cost = null, TimeSpan? heardAgo = null, Func<TimeSpan?>? builderPace = null)
        {
            _feed = new NodeFeed(Here.Open, "node.sock", TimeSpan.FromMilliseconds(20), nodeInfo: _ => Task.FromResult(Info()));
            _fleet = new FleetWatch(_ => throw new InvalidOperationException("no other node is known to this test"));
            var known = FakeNode.Known(_feed);
            _feed.Start();
            _fleet.Know(Array.Empty<(string Endpoint, string? Name)>());
            await Here.Opened(1);
            await known;
            var rows = withRow
                ? new[] { Live.Row("se1000001", "se1-pil1-worker", SessionState.Working) with { LastResponseAt = Clock.GetUtcNow() - (heardAgo ?? TimeSpan.FromSeconds(5)), StartedAt = Clock.GetUtcNow() - TimeSpan.FromHours(1) } }
                : [];
            await Here.SendApplied(new SnapshotEvent { Seq = 1, At = Clock.GetUtcNow(), Stream = "s-se1", Notes = [], Sessions = rows });
            var renderer = new RgbaImageRenderer(800, 600);
            _chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath, Clock = () => Clock.GetUtcNow() };
            _chrome.Show(page);
            MeasureFullFrame(cost ?? TimeSpan.FromMilliseconds(100));
            _builder = new PageBuilder<RgbaImage>(_feed, _fleet, _chrome, new FrameWatch(NullLogger.Instance), Clock, "node.sock",
                canCommand: (_, _) => true, held: () => [], lookAtFleet: () => Interlocked.Increment(ref FleetLooks), lightShown: () => Light, askFrame: cause =>
                {
                    lock (Asked)
                    {
                        Asked.Add(cause);
                    }
                }, say: line => Looks.Writer.TryComplete(new InvalidOperationException(line)), initialPage: page, stop: Stop.Token)
            {
                // As Program wires them: the turn is the schedule's time-driven interval, and the pace is what it last drew one at.
                DeclareTimeDriven = turn =>
                {
                    Declared = turn;
                    Declarations++;
                    Schedule.TimeDrivenInterval = turn;
                },
                Pace = builderPace ?? (() => Schedule.TimeDrivenInterval is { } turn ? Schedule.PacedForCost(turn) : null),
            };
            _builder.Looked += built => Looks.Writer.TryWrite(built);
            _running = _builder.Start();
        }

        // The clock's time at the last look the test took: the test is the only thread that moves the clock, so it is the builder's look time.
        public DateTimeOffset LastLook { get; private set; }

        public async Task<bool> NextLook()
        {
            var built = await Looks.Reader.ReadAsync(Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), Ct);
            LastLook = Clock.GetUtcNow();
            return built;
        }

        // One step of the builder's pace, read from the builder and not computed on this thread: waits until the builder has armed its timer, checks that
        // timer's due against the interval the test expects, moves the clock to 1 ms short of it (no look), then 1 ms (a look). The step moves the clock once the
        // builder has armed its timer, not once it has parked: the builder may still be in its moved-hand check (PageBuilder.WaitAsync re-reads the clock
        // after arming) when the first move is made, and a builder woken by a look may arm again during the second move. The fence in FakeClock.Advance
        // and FakeTimer.Arm covers both moves. A disagreement of the two paces fails here by name.
        public async Task<bool> Step(TimeSpan expected)
        {
            DateTimeOffset due;
            try
            {
                due = await Clock.NextArmedAsync().WaitAsync(TimeSpan.FromSeconds(10), Ct);
            }
            catch (TimeoutException)
            {
                throw new TimeoutException($"the builder never parked after its look at {LastLook:HH:mm:ss.fff}; clock {Clock.GetUtcNow():HH:mm:ss.fff}, armed {Clock.Armed}");
            }
            var armedFor = due - LastLook;
            armedFor.TotalMilliseconds.ShouldBe(expected.TotalMilliseconds,
                $"the builder parked for {armedFor.TotalMilliseconds:0} ms after its look at {LastLook:HH:mm:ss.fff} but the test expects {expected.TotalMilliseconds:0} ms");
            Clock.Advance(due - Clock.GetUtcNow() - TimeSpan.FromMilliseconds(1));
            NoLookYet().ShouldBeTrue($"nothing is looked at before {expected.TotalMilliseconds:0} ms have passed since the last look");
            Clock.Advance(TimeSpan.FromMilliseconds(1));
            try
            {
                return await NextLook();
            }
            catch (TimeoutException)
            {
                throw new TimeoutException($"no look at {Clock.GetUtcNow():HH:mm:ss.fff} (the builder's armed due {due:HH:mm:ss.fff}, armed {Clock.Armed}) after a step of {expected.TotalMilliseconds:0} ms");
            }
        }

        // Nothing was looked at: the builder is asleep until its next due time, which the fake clock has not reached.
        public bool NoLookYet() => !Looks.Reader.TryPeek(out _);

        public int Count(FrameCause cause)
        {
            lock (Asked)
            {
                return Asked.Count(c => c == cause);
            }
        }

        public Task Delta()
        {
            _seq++;
            return Here.SendApplied(Live.Changed(_seq, Live.Row("se1000001", "se1-pil1-worker", SessionState.Working) with
            {
                ContextTokens = 1000 + (int)_seq, LastResponseAt = Clock.GetUtcNow() - TimeSpan.FromSeconds(5), StartedAt = Live.At,
            }));
        }

        public async ValueTask DisposeAsync()
        {
            await Stop.CancelAsync();
            if (_running is { } running)
            {
                await running.WaitAsync(TimeSpan.FromSeconds(10), Ct);
            }
            if (_feed is { } feed)
            {
                await feed.DisposeAsync();
            }
            if (_fleet is { } fleet)
            {
                await fleet.DisposeAsync();
            }
        }
    }

    // The interval the builder looks at now: the page's declared turn, stretched for cost, or the look of a page with no clock word. A row's "ago" that has
    // run past a minute shows minutes only, so the turn (and with it this interval) grows during the minute, as the builder's does.
    // Capped as PageBuilder.IdleWait caps it: at the fleet look, and at a second while the update light shows.
    private static TimeSpan LookEvery(Rig rig)
    {
        var wait = rig.Declared is { } turn ? rig.Schedule.PacedForCost(turn) : PageBuilder<RgbaImage>.NoClockLook;
        if (wait > PageBuilder<RgbaImage>.FleetLook)
        {
            wait = PageBuilder<RgbaImage>.FleetLook;
        }
        return wait > PageBuilder<RgbaImage>.Look && rig.Light is not null ? PageBuilder<RgbaImage>.Look : wait;
    }

    // Steps the fake clock by one look at a time, up to a minute, awaiting each look the builder makes at its due time; returns the looks and builds made,
    // and the shortest interval between looks.
    private static async Task<(int Looks, int Builds, TimeSpan Shortest)> IdleMinute(Rig rig)
    {
        var looks = 0;
        var builds = 0;
        var elapsed = TimeSpan.Zero;
        var shortest = TimeSpan.MaxValue;
        while (elapsed + LookEvery(rig) <= TimeSpan.FromMinutes(1))
        {
            var every = LookEvery(rig);
            shortest = every < shortest ? every : shortest;
            looks++;
            if (await rig.Step(every))
            {
                builds++;
            }
            elapsed += every;
        }
        return (looks, builds, shortest);
    }

    [Theory]
    [InlineData(100, 2.0)]
    [InlineData(5, 1.0)]
    public void A_time_driven_frame_is_drawn_at_the_pages_turn_stretched_by_what_a_full_frame_costs(int costMs, double seconds)
    {
        var clock = new FakeClock();
        var cpu = TimeSpan.FromSeconds(10);
        var schedule = new FrameSchedule(clock, () => cpu);
        schedule.BeginFrame().Count.ShouldBe(0);
        schedule.Full();
        schedule.BeginFrame().Count.ShouldBe(0);
        // The interval is counted from the full frame, whose cost is read a window later.
        var drawn = clock.GetTimestamp();
        cpu += TimeSpan.FromMilliseconds(costMs);
        clock.Advance(FrameSchedule.CostWindow);
        schedule.IsFrameOwed();

        // The youngest "ago" of the page turns every second.
        schedule.TimeDrivenInterval = Second;

        schedule.PacedForCost(Second).ShouldBe(TimeSpan.FromSeconds(seconds), "the frames take no more than 1/20 of a core");
        var before = drawn;
        var owedAfter = TimeSpan.Zero;
        for (var step = 0; step < 200 && !schedule.IsFrameOwed(); step++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(50));
            owedAfter = clock.GetElapsedTime(before);
        }
        owedAfter.ShouldBeGreaterThanOrEqualTo(TimeSpan.FromSeconds(seconds) - TimeSpan.FromMilliseconds(50));
        owedAfter.ShouldBeLessThanOrEqualTo(TimeSpan.FromSeconds(seconds) + TimeSpan.FromMilliseconds(50));
    }

    [Theory]
    [InlineData(100, 2)]
    [InlineData(5, 1)]
    public async Task A_page_whose_youngest_ago_turns_every_second_builds_and_asks_a_time_driven_frame_at_the_paced_interval(int costMs, int seconds)
    {
        await using var rig = new Rig();
        await rig.Open(PilotPage.Sessions, cost: TimeSpan.FromMilliseconds(costMs));
        (await rig.NextLook()).ShouldBeTrue("the first build");
        rig.Declared.ShouldBe(Second, "the row's last response is shown in seconds");

        var (looks, builds, shortest) = await IdleMinute(rig);

        shortest.ShouldBe(TimeSpan.FromSeconds(seconds));
        builds.ShouldBe(looks, "every look finds an 'ago' turned over on Sessions");
        looks.ShouldBeInRange(50 / seconds, 60 / seconds);
        rig.Count(FrameCause.TimeDriven).ShouldBe(builds, "each of those builds asks a time-driven frame, and no other frame");
        rig.Count(FrameCause.Build).ShouldBe(1, "the first build is the only one drawn at once");
    }

    [Fact]
    public async Task A_data_change_in_the_middle_of_an_interval_is_drawn_at_once_not_at_the_next_time_driven_frame()
    {
        await using var rig = new Rig();
        await rig.Open(PilotPage.Sessions);
        (await rig.NextLook()).ShouldBeTrue();
        rig.Count(FrameCause.Build).ShouldBe(1);

        // Half way into the 2 s interval a row's context moves.
        rig.Clock.Advance(Second);
        rig.NoLookYet().ShouldBeTrue();
        await rig.Delta();
        rig.Clock.Advance(PageBuilder<RgbaImage>.Gap);
        (await rig.NextLook()).ShouldBeTrue();

        rig.Count(FrameCause.Build).ShouldBe(2, "a change asks its frame at once, as it did before");
        rig.Count(FrameCause.TimeDriven).ShouldBe(0, "and is not a time-driven frame");
    }

    [Fact]
    public async Task While_the_update_light_shows_a_paced_page_is_looked_at_every_second_so_the_light_blinks()
    {
        await using var rig = new Rig();
        rig.Light = "A newer version is installed";
        // A 100 ms full frame: the page's 2 s pace would hold one phase of the light for two looks.
        await rig.Open(PilotPage.Sessions, cost: TimeSpan.FromMilliseconds(100));
        (await rig.NextLook()).ShouldBeTrue("the first build");
        for (var i = 0; i < 4; i++)
        {
            await rig.Step(LookEvery(rig));
        }
        LookEvery(rig).ShouldBe(Second, "the light caps the 2 s pace at a second");
    }

    [Fact]
    public async Task A_builder_pace_that_disagrees_with_the_schedules_fails_the_idle_minute_at_once_naming_both()
    {
        await using var rig = new Rig();
        // The builder keeps 3 s while the schedule (a 100 ms full frame, a 1 s turn) paces 2 s.
        await rig.Open(PilotPage.Sessions, cost: TimeSpan.FromMilliseconds(100), builderPace: () => TimeSpan.FromSeconds(3));
        (await rig.NextLook()).ShouldBeTrue("the first build");

        // Caught by hand: Shouldly's own Throw helpers pass a ShouldAssertException on instead of returning it.
        ShouldAssertException? failure = null;
        try
        {
            await IdleMinute(rig);
        }
        catch (ShouldAssertException e)
        {
            failure = e;
        }

        failure.ShouldNotBeNull("the idle minute fails at once on the disagreeing paces, not with a timeout");
        failure.Message.ShouldContain("3000 ms", Case.Sensitive, "the builder's interval");
        failure.Message.ShouldContain("2000 ms", Case.Sensitive, "the test's interval");
    }

    [Fact]
    public async Task The_fleet_is_looked_at_every_five_seconds_on_a_page_whose_clock_turns_by_the_minute()
    {
        await using var rig = new Rig();
        // A row last heard from ten minutes ago shows minutes, so the clock turn is a minute and the paced look alone would be a minute: only the cap at
        // the fleet look brings the builder back every five seconds.
        await rig.Open(PilotPage.Sessions, heardAgo: TimeSpan.FromMinutes(10));
        (await rig.NextLook()).ShouldBeTrue();
        rig.Declared.ShouldBe(TimeSpan.FromMinutes(1), "the page's clock words turn by the minute");
        var before = rig.FleetLooks;
        for (var i = 0; i < 4; i++)
        {
            (await rig.Step(LookEvery(rig))).ShouldBeTrue($"look {i + 1} comes at the fleet look, not at the minute");
            (rig.FleetLooks - before).ShouldBe(i + 1, "each look past the fleet look looks at the fleet");
        }
    }

    [Fact]
    public async Task A_page_showing_no_clock_word_owes_no_time_driven_frame_and_declares_none()
    {
        await using var rig = new Rig();
        await rig.Open(PilotPage.Chat, withRow: false);
        (await rig.NextLook()).ShouldBeTrue();
        rig.Declarations.ShouldBe(1);
        rig.Declared.ShouldBeNull("nothing shown turns over by the clock");
        rig.Schedule.TimeDrivenInterval.ShouldBeNull();

        await IdleMinute(rig);
        rig.Count(FrameCause.TimeDriven).ShouldBe(0);
        rig.Count(FrameCause.Build).ShouldBe(1, "only the first build was worth a frame");
        rig.Declarations.ShouldBe(1, "the turn is declared when it changes, not again each build");
    }

    [Theory]
    [InlineData("Home")]
    [InlineData("Ideas")]
    [InlineData("Sessions")]
    [InlineData("Chat")]
    public async Task An_idle_minute_asks_no_more_builds_and_frames_than_the_paced_interval_allows(string pageName)
    {
        var page = Enum.Parse<PilotPage>(pageName);
        await using var rig = new Rig();
        await rig.Open(page);
        (await rig.NextLook()).ShouldBeTrue("the first build");

        var (looks, builds, shortest) = await IdleMinute(rig);

        shortest = shortest == TimeSpan.MaxValue ? TimeSpan.FromMinutes(1) : shortest;
        var allowed = (int)(TimeSpan.FromMinutes(1) / shortest);
        looks.ShouldBeLessThanOrEqualTo(allowed);
        builds.ShouldBeLessThanOrEqualTo(allowed);
        var frames = rig.Count(FrameCause.TimeDriven) + rig.Count(FrameCause.Build) - 1;
        frames.ShouldBeLessThanOrEqualTo(allowed, $"{pageName}: the frames asked by an idle page");
    }
}
