using Microsoft.Extensions.Logging;
using Pilot.Contracts;
using Pilot.Gui;
using Pilot.Ui;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

public partial class FrameWatchTests
{
    private sealed class Capture : ILogger
    {
        public List<(LogLevel Level, string Message)> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Lines.Add((logLevel, formatter(state, exception)));
    }

    private static readonly DateTimeOffset T0 = new(2026, 10, 28, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void The_frame_line_says_what_asked_for_frames_and_counts_afresh_after_it()
    {
        // What keeps a page drawing is read from gui.log: the caret blink drew ten of twelve frames of an idle Ideas page, and
        // nothing pilot asked for said so (pilot #1443).
        var log = new Capture();
        var watch = new FrameWatch(log, lineEvery: TimeSpan.Zero);
        watch.Asked(FrameCause.Build);
        watch.Asked(FrameCause.Build);
        watch.Asked(FrameCause.Glyphs);

        watch.Frame(TimeSpan.FromMilliseconds(12), PilotPage.Ideas, () => "x");
        watch.Frame(TimeSpan.FromMilliseconds(12), PilotPage.Ideas, () => "x");

        log.Lines[0].Message.ShouldContain("asked by build 2, glyphs 1");
        log.Lines[1].Message.ShouldContain("asked by nothing");
    }

    [Fact]
    public void The_frame_line_says_how_many_frames_were_narrowed_and_what_share_of_the_window_they_repainted()
    {
        // 9 narrowed frames of 20,000 pixels each against a 2,000,000 pixel window: each repainted 1% of it.
        var log = new Capture();
        var watch = new FrameWatch(log, lineEvery: TimeSpan.Zero) { Narrowing = () => new NarrowedFrames(3, 9, 9 * 20_000, 2_000_000) };
        watch.Asked(FrameCause.Tooltip);
        watch.Asked(FrameCause.Light);
        watch.Frame(TimeSpan.FromMilliseconds(2), PilotPage.Home, () => "x");

        var line = log.Lines.Single().Message;
        line.ShouldContain("frames full 3, narrowed 9 (each repainted 1% of the window)");
        line.ShouldContain("asked by tooltip 1, light 1");
        line.IndexOf("frames full", StringComparison.Ordinal).ShouldBeLessThan(line.IndexOf("asked by", StringComparison.Ordinal), "the counts stand beside the asks, before them");
    }

    [Fact]
    public void The_frame_line_says_only_full_frames_when_none_was_narrowed_and_nothing_when_none_was_drawn()
    {
        new NarrowedFrames(5, 0, 0, 2_000_000).Say().ShouldBe("frames full 5, narrowed 0");
        new NarrowedFrames(0, 0, 0, 2_000_000).Say().ShouldBeNull();
        new NarrowedFrames(0, 2, 100, 0).Say().ShouldBe("frames full 0, narrowed 2", "a window of no size has no share to say");

        var log = new Capture();
        var watch = new FrameWatch(log, lineEvery: TimeSpan.Zero);
        watch.Frame(TimeSpan.FromMilliseconds(2), PilotPage.Home, () => "x");
        log.Lines.Single().Message.ShouldNotContain("frames full");
    }

    [Fact]
    public void A_build_that_moves_only_the_update_light_is_light_only_and_any_other_is_a_frame()
    {
        var watch = new FrameWatch(new Capture());
        watch.Judge(1, 100, () => 7).ShouldBe(FrameWatch.Worth.Frame, "the first build");
        watch.Judge(1, 100, () => 7).ShouldBe(FrameWatch.Worth.Nothing, "the same again");
        watch.Judge(1, 101, () => 7).ShouldBe(FrameWatch.Worth.LightOnly, "the phase turned over, the rest as drawn");
        watch.Judge(1, 102, () => 8).ShouldBe(FrameWatch.Worth.Frame, "something else moved with it");
        watch.Judge(2, 103, () => 8).ShouldBe(FrameWatch.Worth.Frame, "another page ask is never the light alone");
        watch.Forget();
        watch.Judge(2, 104, () => 8).ShouldBe(FrameWatch.Worth.Frame, "nothing is known to have been drawn");
    }

    [Fact]
    public void The_frame_line_states_the_95th_percentile_beside_the_median_and_90th()
    {
        var log = new Capture();
        var watch = new FrameWatch(log, slowFrame: TimeSpan.FromSeconds(10), lineEvery: TimeSpan.FromDays(1));
        // Twenty frames of 1 to 20 ms: the median is the 11th (11), the 90th the 19th (19), the 95th the 20th (20).
        for (var i = 1; i <= 20; i++)
        {
            watch.Frame(TimeSpan.FromMilliseconds(i), PilotPage.Sessions, () => "x");
        }
        watch.WriteLineNow(PilotPage.Sessions);

        log.Lines.Single().Message.ShouldContain("paint median 11 ms, 90th 19 ms, 95th 20 ms, most 20 ms");
    }

    [Fact]
    public void The_frame_line_gives_each_stages_median_and_95th_from_the_durations_it_was_given()
    {
        var log = new Capture();
        var watch = new FrameWatch(log, slowFrame: TimeSpan.FromSeconds(10), lineEvery: TimeSpan.FromDays(1));
        var stages = new FrameStages();
        // Twenty frames: the page's tree is 1 to 20 ms, its arrange 2 ms, its paint 4 ms, the pick-up 0.5 ms, the cards panel 3 ms in the last frame only.
        for (var i = 1; i <= 20; i++)
        {
            stages.Record(FrameStage.Pickup, TimeSpan.FromMilliseconds(0.5));
            stages.Record(FrameStage.Rail, TimeSpan.FromMilliseconds(1));
            stages.Record(FrameStage.Tree, TimeSpan.FromMilliseconds(i));
            stages.Record(FrameStage.Arrange, TimeSpan.FromMilliseconds(2));
            stages.Record(FrameStage.Paint, TimeSpan.FromMilliseconds(4));
            stages.Record(FrameStage.Page, TimeSpan.FromMilliseconds(i + 6));
            stages.Record(FrameStage.Layer, TimeSpan.FromMilliseconds(0.25));
            if (i == 20)
            {
                stages.Record(FrameStage.Cards, TimeSpan.FromMilliseconds(3));
            }
            watch.Frame(TimeSpan.FromMilliseconds(i + 8), PilotPage.Home, () => "x", stages);
            stages.Took(FrameStage.Tree).ShouldBe(TimeSpan.Zero, "Frame clears the recorder for the next frame");
        }
        watch.WriteLineNow(PilotPage.Home);

        log.Lines.Single().Message.ShouldContain(
            "; stages (median/95th ms): pickup 0.5/0.5, rail 1/1, page 17/26, tree 11/20, arrange 2/2, paint 4/4, layer 0.25/0.25, cards 0/3");
    }

    [Fact]
    public void A_frame_given_no_stages_writes_the_line_without_them()
    {
        var log = new Capture();
        var watch = new FrameWatch(log, lineEvery: TimeSpan.Zero);

        watch.Frame(TimeSpan.FromMilliseconds(5), PilotPage.Home, () => "x");

        log.Lines.Single().Message.ShouldNotContain("stages");
    }

    [Fact]
    public void A_page_is_split_into_its_tree_arrange_and_paint()
    {
        var stages = new FrameStages();
        stages.StartPage();
        stages.Layout(TimeSpan.FromMilliseconds(2), TimeSpan.FromMilliseconds(3));
        stages.Layout(TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(1));
        stages.EndPage(TimeSpan.FromMilliseconds(10));

        stages.Took(FrameStage.Page).ShouldBe(TimeSpan.FromMilliseconds(10));
        stages.Took(FrameStage.Arrange).ShouldBe(TimeSpan.FromMilliseconds(3));
        stages.Took(FrameStage.Paint).ShouldBe(TimeSpan.FromMilliseconds(4));
        stages.Took(FrameStage.Tree).ShouldBe(TimeSpan.FromMilliseconds(3), "the page's time less its arrange and paint");
    }

    [Fact]
    public void Unchanged_build_asks_no_frame()
    {
        var watch = new FrameWatch(new Capture());

        watch.WorthAFrame(1, 7).ShouldBeTrue();
        watch.WorthAFrame(1, 7).ShouldBeFalse("the once-a-second look found the same text");
        watch.WorthAFrame(1, 7).ShouldBeFalse();
    }

    [Fact]
    public void Changed_build_asks_a_frame()
    {
        var watch = new FrameWatch(new Capture());
        watch.WorthAFrame(1, 7);

        watch.WorthAFrame(2, 7).ShouldBeTrue("a page switch asked for a build");
        watch.WorthAFrame(2, 8).ShouldBeTrue("the text changed");
        watch.Forget();
        watch.WorthAFrame(2, 8).ShouldBeTrue("a failed build is tried again");
    }

    private static long Text(DateTimeOffset at, DateTimeOffset now)
    {
        var row = new SessionRow
        {
            Id = "00000000", SessionId = "00000000-0000-0000-0000-000000000000", Name = "n", Kind = SessionKind.Background, Cwd = "/x",
            Role = SessionRole.Worker, ContextTokens = 0, ContextWindow = 0, State = SessionState.Idle, SpendWeighted = 0, Budget = 1,
            StartedAt = at, LastResponseAt = at,
        };
        var hash = new HashCode();
        hash.Add(SessionLine.From(row, now).ToDumpLine(), StringComparer.Ordinal);
        return hash.ToHashCode();
    }

    [Fact]
    public void An_ago_that_is_not_on_the_minute_is_redrawn_when_it_turns_over()
    {
        // An event at :30 past the minute: "1m ago" shows from 12:01:30, "2m ago" from 12:02:30, not at :00.
        var at = T0.AddSeconds(30);
        var watch = new FrameWatch(new Capture());
        bool Frame(int secondsAfter) => watch.WorthAFrame(1, Text(at, at.AddSeconds(secondsAfter)));

        Frame(61).ShouldBeTrue();
        Frame(100).ShouldBeFalse("still 1m ago");
        Frame(119).ShouldBeFalse();
        Frame(120).ShouldBeTrue("2m ago at 12:02:30");
        Frame(150).ShouldBeFalse();
        Frame(180).ShouldBeTrue("3m ago at 12:03:30");
    }

    [Fact]
    public void Slow_frame_is_logged_once_with_page_and_summary()
    {
        var log = new Capture();
        var watch = new FrameWatch(log);

        watch.Frame(TimeSpan.FromMilliseconds(120), PilotPage.Flights, () => "3 sessions, 2 flights").ShouldBeTrue();

        var line = log.Lines.ShouldHaveSingleItem();
        line.Level.ShouldBe(LogLevel.Warning);
        line.Message.ShouldContain("120");
        line.Message.ShouldContain("Flights");
        line.Message.ShouldContain("3 sessions, 2 flights");
    }

    [Fact]
    public void Fast_frame_is_silent()
    {
        var log = new Capture();
        var watch = new FrameWatch(log);

        watch.Frame(TimeSpan.FromMilliseconds(10), PilotPage.Flights, () => "x").ShouldBeFalse();

        log.Lines.ShouldBeEmpty();
    }

    private static FleetPages PagesWith(DateTimeOffset waitingSince, DateTimeOffset asOf)
    {
        var row = new SessionRow
        {
            Id = "a1b2c3d4", SessionId = "a1b2c3d4-0000-4000-8000-000000000000", Name = "push-it", Kind = SessionKind.Interactive, Cwd = "/r/pilot",
            Role = SessionRole.AdHoc, State = SessionState.Waiting, WaitingFor = "permission to use Bash", WaitingSince = waitingSince, StartedAt = waitingSince, ContextTokens = 0, ContextWindow = 200_000, SpendWeighted = 0,
        };
        return new FleetPages(new SessionsScreen(SessionLine.Build([row], asOf), "test", asOf), new FlightsScreen([], "test", asOf), new JobsScreen([], "test", asOf), [], CardsScreen.From([]));
    }

    [Fact]
    public void A_waiting_banner_turning_over_from_1m_to_2m_asks_for_a_frame()
    {
        var watch = new FrameWatch(new Capture());
        var since = T0;
        var fleet = new FleetScreen([], T0);
        var at = (TimeSpan span) => FrameWatch.Fingerprint(PagesWith(since, T0 + span), fleet, T0 + span, PilotPage.Sessions);

        watch.WorthAFrame(0, at(TimeSpan.FromSeconds(61))).ShouldBeTrue();
        // The rest of that minute (and its seconds of ago) is the same banner: no frame.
        watch.WorthAFrame(0, at(TimeSpan.FromSeconds(61))).ShouldBeFalse();
        // The banner reads "since 2 m" now: a frame.
        watch.WorthAFrame(0, at(TimeSpan.FromSeconds(121))).ShouldBeTrue();
    }

    [Fact]
    public void A_last_response_turning_over_asks_a_frame_on_Sessions_but_not_on_Home()
    {
        var fleet = new FleetScreen([], T0);
        FleetPages Pages(DateTimeOffset now)
        {
            var row = new SessionRow
            {
                Id = "a1b2c3d4", SessionId = "a1b2c3d4-0000-4000-8000-000000000000", Name = "push-it", Kind = SessionKind.Interactive, Cwd = "/r/pilot",
                Role = SessionRole.AdHoc, State = SessionState.Working, StartedAt = T0 - TimeSpan.FromHours(1), LastResponseAt = T0 - TimeSpan.FromSeconds(5), ContextTokens = 0, ContextWindow = 200_000, SpendWeighted = 0,
            };
            return new FleetPages(new SessionsScreen(SessionLine.Build([row], now), "test", now), new FlightsScreen([], "test", now), new JobsScreen([], "test", now), [], CardsScreen.From([]));
        }
        long At(PilotPage page, int seconds) => FrameWatch.Fingerprint(Pages(T0 + TimeSpan.FromSeconds(seconds)), fleet, T0 + TimeSpan.FromSeconds(seconds), page);

        At(PilotPage.Home, 0).ShouldBe(At(PilotPage.Home, 1));
        At(PilotPage.Sessions, 0).ShouldNotBe(At(PilotPage.Sessions, 1));
    }

    [Fact]
    public void A_build_whose_only_change_is_a_clock_word_is_time_driven_and_a_data_change_is_a_frame()
    {
        var watch = new FrameWatch(new Capture());
        var fleet = new FleetScreen([], T0);
        FleetPages Pages(DateTimeOffset now, int tokens = 0)
        {
            var row = new SessionRow
            {
                Id = "a1b2c3d4", SessionId = "a1b2c3d4-0000-4000-8000-000000000000", Name = "push-it", Kind = SessionKind.Interactive, Cwd = "/r/pilot",
                Role = SessionRole.AdHoc, State = SessionState.Working, StartedAt = T0 - TimeSpan.FromHours(1), LastResponseAt = T0 - TimeSpan.FromSeconds(5), ContextTokens = tokens, ContextWindow = 200_000, SpendWeighted = 0,
            };
            return new FleetPages(new SessionsScreen(SessionLine.Build([row], now), "test", now), new FlightsScreen([], "test", now), new JobsScreen([], "test", now), [], CardsScreen.From([]));
        }
        Fingerprints At(int seconds, int tokens = 0) => FrameWatch.Split(Pages(T0 + TimeSpan.FromSeconds(seconds), tokens), fleet, T0 + TimeSpan.FromSeconds(seconds), PilotPage.Sessions);

        var first = At(0);
        first.Turn.ShouldBe(TimeSpan.FromSeconds(1), "the last response is shown in seconds");
        watch.Judge(1, first, () => 7).ShouldBe(FrameWatch.Worth.Frame);
        watch.Judge(1, At(1), () => 7).ShouldBe(FrameWatch.Worth.TimeDriven, "only the 'ago' turned over");
        At(1).Data.ShouldBe(At(2).Data);
        At(1).Clock.ShouldNotBe(At(2).Clock);
        watch.Judge(1, At(2, tokens: 500), () => 8).ShouldBe(FrameWatch.Worth.Frame, "the data moved with the clock: drawn at once");
        watch.Judge(2, At(3, tokens: 500), () => 8).ShouldBe(FrameWatch.Worth.Frame, "another page ask is never time-driven");
    }

    [Fact]
    public void A_page_showing_no_clock_word_has_no_turn_and_the_whole_fingerprint_is_the_old_one()
    {
        var fleet = new FleetScreen([], T0);
        var pages = new FleetPages(new SessionsScreen(SessionLine.Build([], T0), "test", T0), new FlightsScreen([], "test", T0), new JobsScreen([], "test", T0), [], CardsScreen.From([]));
        var split = FrameWatch.Split(pages, fleet, T0, PilotPage.Chat);
        split.Turn.ShouldBeNull();
        split.Whole.ShouldBe(FrameWatch.Fingerprint(pages, fleet, T0, PilotPage.Chat));
    }

    [Fact]
    public void The_frame_line_says_the_time_driven_frames_and_the_interval_cost_stretched_them_to()
    {
        new NarrowedFrames(3, 0, 0, 2_000_000, 12, TimeSpan.FromSeconds(2)).Say().ShouldBe("frames full 3, narrowed 0, time-driven 12 at 2 s");
        new NarrowedFrames(3, 0, 0, 2_000_000).Say().ShouldBe("frames full 3, narrowed 0", "none time-driven, nothing said of them");
    }

    private static FleetPages Busy(DateTimeOffset lastResponse, params CardRow[] cards)
    {
        var row = new SessionRow
        {
            Id = "a1b2c3d4", SessionId = "a1b2c3d4-0000-4000-8000-000000000000", Name = "push-it", Kind = SessionKind.Background, Cwd = "/r/pilot",
            Role = SessionRole.Worker, State = SessionState.Working, StartedAt = T0 - TimeSpan.FromHours(1), LastResponseAt = lastResponse, ContextTokens = 0, ContextWindow = 200_000, SpendWeighted = 0,
        };
        return new FleetPages(new SessionsScreen(SessionLine.Build([row], T0), "test", T0), new FlightsScreen([], "test", T0), new JobsScreen([], "test", T0), [], CardsScreen.From(cards));
    }

    [Fact]
    public void A_node_event_that_changes_nothing_Home_draws_asks_no_frame_on_Home()
    {
        // A busy node: each response of a worker moves the feeds' version, and Home draws none of it (DE1, 2026-10-30: 588
        // sessions, Home redrawn 1.3 times a second while nothing on it changed).
        var watch = new FrameWatch(new Capture());
        var fleet = new FleetScreen([], T0);
        long Home(long version, FleetPages pages) => FrameWatch.Fingerprint(pages, fleet, T0, PilotPage.Home, version);
        var card = new CardRow { Id = "c1", Bin = CardBin.ForYou, Kind = "landed", Subject = "flight:PIL1", Title = "PIL1 landed", At = T0, State = CardState.Open };

        watch.WorthAFrame(0, Home(1, Busy(T0 - TimeSpan.FromSeconds(5)))).ShouldBeTrue();
        watch.WorthAFrame(0, Home(2, Busy(T0 - TimeSpan.FromSeconds(1)))).ShouldBeFalse("the version moved for a last response Home does not show");
        watch.WorthAFrame(0, Home(3, Busy(T0))).ShouldBeFalse();
        watch.WorthAFrame(0, Home(4, Busy(T0, card))).ShouldBeTrue("a card was raised, and the panel shows it");
        watch.WorthAFrame(0, Home(5, Busy(T0, card with { Detail = "the PR merged" }))).ShouldBeTrue("the card's words changed");

        // The Sessions page's fingerprint is not whole, so the version is part of it: the same event redraws it.
        var same = Busy(T0);
        FrameWatch.Fingerprint(same, fleet, T0, PilotPage.Sessions, 1).ShouldNotBe(FrameWatch.Fingerprint(same, fleet, T0, PilotPage.Sessions, 2));
    }

    [Fact]
    public void A_busy_node_s_events_draw_no_frame_of_an_open_chat_while_the_panel_stays_as_it_was()
    {
        // The chat draws nothing from the pages but the header, the rail and the cards panel: its conversation asks for its own
        // frames. Every node event used to redraw it in full, through the version and every session row (129 to 738 ms a frame
        // on DE1, 2026-11-28, pilot #1443).
        var watch = new FrameWatch(new Capture());
        var fleet = new FleetScreen([], T0);
        long Chat(long version, FleetPages pages) => FrameWatch.Fingerprint(pages, fleet, T0, PilotPage.Chat, version);
        var card = new CardRow { Id = "c1", Bin = CardBin.ForYou, Kind = "landed", Subject = "flight:PIL1", Title = "PIL1 landed", At = T0, State = CardState.Open };

        watch.WorthAFrame(0, Chat(1, Busy(T0 - TimeSpan.FromSeconds(5)))).ShouldBeTrue();
        watch.WorthAFrame(0, Chat(2, Busy(T0 - TimeSpan.FromSeconds(1)))).ShouldBeFalse("a worker's last response moved the version and a session row; the chat shows neither");
        watch.WorthAFrame(0, Chat(3, Busy(T0, card))).ShouldBeTrue("a card was raised, and the panel beside the chat shows it");
    }

    [Fact]
    public void Home_s_last_pages_fingerprinted_later_move_only_when_a_clock_word_turns_over()
    {
        // The once-a-second look at Home fingerprints the last pages at the moment, without building them again.
        var fleet = new FleetScreen([], T0);
        var summary = new SummaryRow { Scope = SummaryRow.FleetScope, Markdown = "All calm.", MadeAt = T0 - TimeSpan.FromSeconds(200), Tokens = 10 };
        var pages = Busy(T0) with { Summaries = new SummaryShelf([], new Dictionary<(string Node, string Scope), SummaryRow> { [("", SummaryRow.FleetScope)] = summary }) };
        long At(int seconds) => FrameWatch.Fingerprint(pages, fleet, T0 + TimeSpan.FromSeconds(seconds), PilotPage.Home);

        At(1).ShouldBe(At(0), "the worker's last response is in the build, not counted again");
        At(30).ShouldBe(At(0), "made 3m ago still");
        At(40).ShouldNotBe(At(0), "made 4m ago from 240 s on");
    }

    [Fact]
    public void The_header_switches_and_node_pills_move_the_fingerprint()
    {
        var nodes = new NodeFilter();
        var off = FrameWatch.Header(false, false, null, nodes);

        FrameWatch.Header(false, false, null, nodes).ShouldBe(off);
        FrameWatch.Header(false, true, null, nodes).ShouldNotBe(off, "the autopilot switched on");
        FrameWatch.Header(true, false, null, nodes).ShouldNotBe(off, "the node went into maintenance");
        FrameWatch.Header(false, false, "2.4.1", nodes).ShouldNotBe(off, "the update light came on");
        nodes.Choices = [new NodeMark("here", "here", "DE1", true), new NodeMark("se1:7313", "se1:7313", "SE1", false)];
        var two = FrameWatch.Header(false, false, null, nodes);
        two.ShouldNotBe(off, "a second node's pill");
        nodes.Down = new Dictionary<string, DateTimeOffset?> { ["se1:7313"] = T0 };
        FrameWatch.Header(false, false, null, nodes).ShouldNotBe(two, "SE1 went down: its pill says when it was last heard");
    }

    [Fact]
    public void The_update_light_s_phase_moves_the_header_each_second_only_while_it_shows()
    {
        var nodes = new NodeFilter();
        var ms = 0L;
        var about = new AboutCard { Clock = () => ms };
        long At(long clock, string? shown)
        {
            ms = clock;
            return FrameWatch.Header(false, false, "2.4.1", nodes, FrameWatch.Light(about, shown));
        }

        At(0, "2.4.1").ShouldNotBe(At(1000, "2.4.1"), "lit, then unlit a second later");
        At(1000, "2.4.1").ShouldNotBe(At(2000, "2.4.1"));
        At(0, "2.4.1").ShouldBe(At(500, "2.4.1"), "the same phase within its second");
        At(0, null).ShouldBe(At(1000, null), "no light shows (a window run from a plane): nothing pulses, no frame");
    }

    [Fact]
    public void The_LAN_row_s_seconds_move_the_Flights_page_and_nothing_else()
    {
        var pages = Busy(T0);
        var fleet = new FleetScreen([], T0);
        var lan = LanWatch.Over(() => [], T0);
        long At(PilotPage page, int seconds) =>
            FrameWatch.Fingerprint(pages, fleet, T0 + TimeSpan.FromSeconds(seconds), page, lan: FrameWatch.LanLine(lan, T0 + TimeSpan.FromSeconds(seconds)));

        At(PilotPage.Flights, 3).ShouldNotBe(At(PilotPage.Flights, 4), "LAN: discovering (3 s), then (4 s)");
        At(PilotPage.Jobs, 3).ShouldBe(At(PilotPage.Jobs, 4));
        // Once a node is heard and no ask waits, the row is not drawn.
        FrameWatch.LanLine(LanWatch.Over(() => [new LanNode("10.0.0.9:7313", "SE1")], T0), T0 + TimeSpan.FromSeconds(3)).ShouldBeNull();
    }

    private static long OnIdeas(IdeasScreen ideas, DateTimeOffset now, long version = 1, IReadOnlyList<DateTimeOffset>? told = null) =>
        FrameWatch.Fingerprint(Busy(T0) with { Ideas = ideas }, new FleetScreen([], T0), now, PilotPage.Ideas, version, told: told);

    private static IdeasScreen Sample(TimeSpan? @checked = null) => PageData.FingerprintIdeas(PageData.Now, @checked);

    [Fact]
    public void Whole_pages_are_Home_and_Ideas()
    {
        FrameWatch.Whole(PilotPage.Home).ShouldBeTrue();
        FrameWatch.Whole(PilotPage.Ideas).ShouldBeTrue();
        FrameWatch.Whole(PilotPage.Sessions).ShouldBeFalse();
    }

    [Fact]
    public void The_same_Ideas_page_a_second_and_a_minute_later_has_the_same_fingerprint()
    {
        var days = Sample(TimeSpan.FromDays(3));
        var at = PageData.Now;
        OnIdeas(days, at).ShouldBe(OnIdeas(days, at + TimeSpan.FromSeconds(1)));
        OnIdeas(days, at).ShouldBe(OnIdeas(days, at + TimeSpan.FromMinutes(1)));
        // No readiness shown at all.
        var none = days with { Issues = [] };
        OnIdeas(none, at).ShouldBe(OnIdeas(none, at + TimeSpan.FromMinutes(1)));
    }

    [Fact]
    public void A_session_only_change_with_the_feeds_version_moved_leaves_the_Ideas_fingerprint_alone()
    {
        // A fresh read of the same feed: equal by value, new arrays and lists, a higher version.
        OnIdeas(Sample(TimeSpan.FromDays(3)), PageData.Now, version: 1).ShouldBe(OnIdeas(Sample(TimeSpan.FromDays(3)), PageData.Now, version: 2));
        // And with a session's state moved as well: the version moves with it, the Ideas page draws nothing from a session.
        var one = Busy(T0) with { Ideas = Sample(TimeSpan.FromDays(3)) };
        var other = Busy(T0 + TimeSpan.FromSeconds(5)) with { Ideas = Sample(TimeSpan.FromDays(3)) };
        other.Sessions.Lines.ShouldNotBe(one.Sessions.Lines);
        FrameWatch.Fingerprint(one, new FleetScreen([], T0), PageData.Now, PilotPage.Ideas, 1)
            .ShouldBe(FrameWatch.Fingerprint(other, new FleetScreen([], T0), PageData.Now, PilotPage.Ideas, 2));
        // The other pages still take the version.
        long Sessions(long version) => FrameWatch.Fingerprint(Busy(T0), new FleetScreen([], T0), T0, PilotPage.Sessions, version);
        Sessions(1).ShouldNotBe(Sessions(2));
    }

    [Fact]
    public void What_the_Ideas_page_draws_moves_its_fingerprint()
    {
        var days = TimeSpan.FromDays(3);
        long Of(IdeasScreen s) => OnIdeas(s, PageData.Now);
        var baseline = Of(PageData.FingerprintIdeas(PageData.Now, days));
        Of(PageData.FingerprintIdeas(PageData.Now, days, title: "Renamed")).ShouldNotBe(baseline, "an idea's title");
        Of(PageData.FingerprintIdeas(PageData.Now, days, state: IdeaState.Planned)).ShouldNotBe(baseline, "an idea's state");
        Of(PageData.FingerprintIdeas(PageData.Now, days, milestone: "Ideas")).ShouldNotBe(baseline, "an issue's milestone");
        Of(PageData.FingerprintIdeas(PageData.Now, TimeSpan.FromDays(4))).ShouldNotBe(baseline, "an issue's readiness");
        Of(PageData.FingerprintIdeas(PageData.Now, days, ask: "Where to?")).ShouldNotBe(baseline, "an ask card");
        Of(PageData.FingerprintIdeas(PageData.Now, days, open: 3)).ShouldNotBe(baseline, "a milestone");
        Of(PageData.FingerprintIdeas(PageData.Now, days, flightIdea: "I382")).ShouldNotBe(baseline, "a flight's FromIdea");
        Of(PageData.FingerprintIdeas(PageData.Now, days, flight: FlightState.Landed)).ShouldNotBe(baseline, "a flight's state");
        var sample = PageData.FingerprintIdeas(PageData.Now, days);
        sample.Ideas.ShouldNotBeEmpty();
        sample.Issues.ShouldNotBeEmpty();
        var later = TimeSpan.FromMinutes(7);
        Of(sample with { Ideas = [.. sample.Ideas.Select(i => i with { UpdatedAt = i.UpdatedAt + later })] }).ShouldNotBe(baseline, "an idea's UpdatedAt (the Age sort, a stale suggestion)");
        Of(sample with { Issues = [.. sample.Issues.Select(i => i with { UpdatedAt = i.UpdatedAt + later })] }).ShouldNotBe(baseline, "an issue's UpdatedAt (the Age sort, a stale suggestion)");
        Of(PageData.FingerprintIdeas(PageData.Now + TimeSpan.FromHours(5), days)).ShouldBe(baseline, "the source's as of is the frame's own");
    }

    [Fact]
    public void A_readiness_checked_30_s_ago_turns_over_each_second_and_one_checked_5_min_ago_each_minute()
    {
        var at = PageData.Now;
        var fresh = Sample(TimeSpan.FromSeconds(30));
        OnIdeas(fresh, at).ShouldNotBe(OnIdeas(fresh, at + TimeSpan.FromSeconds(1)));
        var minutes = Sample(TimeSpan.FromMinutes(5));
        OnIdeas(minutes, at).ShouldBe(OnIdeas(minutes, at + TimeSpan.FromSeconds(1)));
        OnIdeas(minutes, at).ShouldBe(OnIdeas(minutes, at + TimeSpan.FromSeconds(59)));
        OnIdeas(minutes, at).ShouldNotBe(OnIdeas(minutes, at + TimeSpan.FromSeconds(60)));
        // A readiness the view holds itself counts the same way.
        var told = new[] { at - TimeSpan.FromSeconds(30) };
        var days = Sample(TimeSpan.FromDays(3));
        OnIdeas(days, at, told: told).ShouldNotBe(OnIdeas(days, at + TimeSpan.FromSeconds(1), told: told));
    }

    [Fact]
    public void Settings_turns_over_each_second()
    {
        var pages = Busy(T0);
        var fleet = new FleetScreen([], T0);
        long At(PilotPage page, int seconds) => FrameWatch.Fingerprint(pages, fleet, T0 + TimeSpan.FromSeconds(seconds), page);

        At(PilotPage.Settings, 0).ShouldNotBe(At(PilotPage.Settings, 1));
        At(PilotPage.Repos, 0).ShouldBe(At(PilotPage.Repos, 1), "a page with no clock text of its own stays as it was");
    }

    /// <summary>Every text the chrome draws, in order; nothing is painted.</summary>
    private sealed class DrawnText(uint width, uint height) : DIR.Lib.RgbaImageRenderer(width, height)
    {
        public List<string> Texts { get; } = [];

        public override void DrawText(ReadOnlySpan<char> text, string fontFamily, float fontSize, RGBAColor32 fontColor, in DIR.Lib.RectInt layout,
            DIR.Lib.TextAlign horizAlignment = DIR.Lib.TextAlign.Center, DIR.Lib.TextAlign vertAlignment = DIR.Lib.TextAlign.Near) => Texts.Add(text.ToString());
    }

    public static TheoryData<string> Pages() =>
    [
        .. Enum.GetValues<PilotPage>().Select(p => p.ToString()),
        "flight page",
        "Flights with the LAN row",
    ];

    // The moments the same rows are drawn at: a second on; across the summaries' minute (made 200 s before PageData.Now, so their
    // "made 3m ago" turns at +40 s, where nothing else does); across the rows' minute (they sit on whole minutes of PageData.Now);
    // a minute and a second on; and an hour on.
    private static readonly int[] Moments = [0, 1, 39, 40, 41, 59, 60, 61, 119, 120, 3600];

    /// <summary>
    /// Builds publish only when the fingerprint moves, so every text a page draws that turns over with the clock alone (the
    /// rows unchanged, the feeds' version the same) has to move its page's fingerprint, or the window shows it frozen. Each page
    /// is drawn by the chrome, as the window draws it, from the same rows at moments a second, a minute and an hour apart; where
    /// what it draws differs, so must the fingerprint. The "as of" in a page's source line is left out: it says when the shown
    /// pages were built, and an idle page is not built again for it.
    /// </summary>
    [Theory]
    [MemberData(nameof(Pages))]
    public void Every_text_a_page_draws_from_the_clock_moves_its_fingerprint(string page)
    {
        var shown = page is "flight page" or "Flights with the LAN row" ? PilotPage.Flights : Enum.Parse<PilotPage>(page);
        // The LAN row turns over each second for its first ten, which would hide any other text's turn on the Flights page.
        var drawn = Moments.Select(s => Draw(page, shown, PageData.Now + TimeSpan.FromSeconds(s), lan: page == "Flights with the LAN row")).ToList();
        drawn.ShouldAllBe(d => d.Text.Length > 0, $"{page} draws no text");
        for (var i = 1; i < drawn.Count; i++)
        {
            if (drawn[i].Text != drawn[i - 1].Text)
            {
                drawn[i].Fingerprint.ShouldNotBe(drawn[i - 1].Fingerprint,
                    $"{page} from +{Moments[i - 1]} s to +{Moments[i]} s draws {Differ(drawn[i - 1].Text, drawn[i].Text)} with the same fingerprint");
            }
        }
    }

    [Fact]
    public void The_clock_alone_changes_what_some_pages_draw()
    {
        // The table above is not empty: a session's "3m ago", a running job's seconds, the LAN row's and a summary's "made" do turn over.
        string At(PilotPage page, int seconds) => Draw(page.ToString(), page, PageData.Now + TimeSpan.FromSeconds(seconds)).Text;

        At(PilotPage.Sessions, 59).ShouldNotBe(At(PilotPage.Sessions, 60));
        At(PilotPage.Jobs, 0).ShouldNotBe(At(PilotPage.Jobs, 1));
        Draw("LAN", PilotPage.Flights, PageData.Now, lan: true).Text.ShouldNotBe(Draw("LAN", PilotPage.Flights, PageData.Now + TimeSpan.FromSeconds(1), lan: true).Text);
        // The summary card's "made 3m ago" turns at +40 s, on Home and on a flight's page.
        At(PilotPage.Home, 39).ShouldNotBe(At(PilotPage.Home, 40));
        // An issue's readiness checked 30 s before Now: "checked 30s ago" turns over each second on Ideas.
        At(PilotPage.Ideas, 0).ShouldNotBe(At(PilotPage.Ideas, 1));
        Draw("flight page", PilotPage.Flights, PageData.Now + TimeSpan.FromSeconds(39)).Text.ShouldNotBe(Draw("flight page", PilotPage.Flights, PageData.Now + TimeSpan.FromSeconds(40)).Text);
    }

    private static string Differ(string a, string b)
    {
        var from = 0;
        while (from < a.Length && from < b.Length && a[from] == b[from]) from++;
        string Around(string s) => s.Substring(Math.Max(0, from - 40), Math.Min(s.Length - Math.Max(0, from - 40), 100)).ReplaceLineEndings(" | ");
        return $"'{Around(a)}' then '{Around(b)}'";
    }

    private static (string Text, long Fingerprint) Draw(string page, PilotPage shown, DateTimeOffset at, bool lan = false)
    {
        var data = PageData.At(at);
        var here = data.Nodes[0];
        // The summary card on Home (every node's, as two nodes are shown) and on the first flight's page, made 200 s before Now.
        var made = PageData.Now - TimeSpan.FromSeconds(200);
        var summaries = new SummaryShelf(data.Nodes, new Dictionary<(string Node, string Scope), SummaryRow>
        {
            [(here.Key, SummaryRow.AllNodesScope)] = new() { Scope = SummaryRow.AllNodesScope, Markdown = "All calm.", MadeAt = made, Tokens = 10 },
            [(here.Key, data.Flights.Lines[0].Code)] = new() { Scope = data.Flights.Lines[0].Code, Markdown = "On its way.", MadeAt = made, Tokens = 10 },
        });
        var ideas = PageData.FingerprintIdeas(at);
        var pages = new FleetPages(data.Sessions, data.Flights, data.Jobs, [.. data.Jobs.Lines.Select(l => l.Row)], data.Cards, data.Repos, summaries, data.Machines, data.PullRequests, ideas);

        using var renderer = new DrawnText(1600, 900);
        var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
        chrome.Play.ShowEverything();
        chrome.Nodes.Choices = data.Nodes;
        chrome.Summaries.Shelf = summaries;
        chrome.Flights.Jobs = pages.JobRows;
        // Discovering since Now: "LAN: discovering (N s)" for ten seconds, then still listening. Without it, a node is heard and
        // the row is not drawn.
        chrome.Flights.Lan = lan ? LanWatch.Over(() => [], PageData.Now) : LanWatch.Over(() => [new LanNode("10.0.0.9:47731", "LE1")], PageData.Now);
        // A card's "stale 9 d 13 h" is counted from this clock, not the wall's: left alone it turned at the real minute the run was at.
        chrome.Cards.Clock = () => at;
        chrome.Show(shown);
        if (page == "flight page")
        {
            chrome.Flights.OpenDetail(data.Flights.Lines[0].Code);
        }
        chrome.Render(data.Sessions, data.Flights, data.Cards, data.Jobs, data.Fleet, data.Repos, data.PullRequests, new DIR.Lib.RectF32(0, 0, 1600, 900), data.Machines, ideas);

        var text = AsOf().Replace(string.Join("\n", renderer.Texts), "as of");
        var header = FrameWatch.Header(false, false, null, chrome.Nodes);
        return (text, FrameWatch.Fingerprint(pages, data.Fleet, at, shown, version: 1, header, FrameWatch.LanLine(chrome.Flights.Lan, at)));
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"as of\s+\d{4}-\d\d-\d\d\s+\d\d:\d\d:\d\d")]
    private static partial System.Text.RegularExpressions.Regex AsOf();
}
