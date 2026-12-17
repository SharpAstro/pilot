using System.Diagnostics;
using System.Globalization;
using Console.Lib;
using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using Pilot.Ui;
using SharpAstro.Png;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// #1894 (PIL1891, leg play-filter): the window's choice is In play | Planned | Everything. One flight in each place says which choice lists it
/// (each is under exactly one of In play and Planned, or neither once done); the saved choice reads an old file's bool; the bar carries Planned's
/// count, and Sessions offers no Planned segment at all (only In play and Everything); Jobs, Sessions, Cards and Home follow; the empty states say what is true and link to the other
/// choice. The captures and the frame times (200 flights, each choice) go to PILOT_JOB_ARTIFACTS or PILOT_TEST_CAPTURE, never the plane.
/// </summary>
public sealed class PlayChoiceTests
{
    private static readonly DateTimeOffset Now = FlightPlaceViewTests.Now;

    private static FlightRow Flight(string code, FlightState state = FlightState.Flying, string? queued = null) => FlightPlaceViewTests.Flight(code, state, queued);

    private static SessionRow Planner(string flight, SessionState state) =>
        Live.Row("pppp0001", "planner-" + flight, state) with { Flight = flight, Role = SessionRole.Planner };

    // One flight in each place, as FlightPlaceViewTests has them, plus a planned one whose planner works, a moved one, and a second and third at the gate.
    private static (FlightRow[] Flights, LegRow[] Legs, SessionRow[] Sessions) World()
    {
        var (flights, legs) = FlightPlaceViewTests.World();
        var why = HomeQueueCaptureTests.OpusSlot;
        return
        ([
            .. flights,
            Flight("PLANNING"),
            Flight("GATE2", queued: why),
            Flight("GATE3", queued: why),
            Flight("MOVED", FlightState.Landed) with { LandedAt = Live.At.AddHours(1), MovedTo = new FlightMovedTo { To = "DE1", AfterLeg = "a", At = Live.At.AddHours(1) } },
        ],
        [.. legs, FlightPlaceViewTests.Leg("GATE2", LegState.Planned, 1, "a"), FlightPlaceViewTests.Leg("GATE3", LegState.Planned, 1, "a")],
        [Planner("PLANNING", SessionState.Working)]);
    }

    private static FlightsScreen Screen(SessionRow[]? sessions = null)
    {
        var (flights, legs, planners) = World();
        return new FlightsScreen(FlightLine.Build(flights, sessions ?? planners, Now, legs, HomeQueueCaptureTests.Admission()), "test", Now);
    }

    private static string[] Codes(FlightsScreen screen) => [.. screen.Lines.Select(l => l.Code)];

    private static RgbaImageRenderer NewRenderer(int width = 1280, int height = 900) => new((uint)width, (uint)height);

    private static string Describe(Layout.Node tree) => CellLayout.Describe(Layout.Engine.Arrange(tree, new Rect<int>(0, 0, 160, 50), CellMeasureContext.PixelAuthored));

    private sealed class BarWidget(Renderer<RgbaImage> renderer) : PixelWidgetBase<RgbaImage>(renderer)
    {
        public RgbaImage Surface => ((RgbaImageRenderer)Renderer).Surface;
        public Layout.Node Tree { get; set; } = Layout.Builder.Box(0, 0);

        public void Paint(float width, float height)
        {
            BeginFrame();
            RenderLayout(Tree, new RectF32(0, 0, width, height), FontPath, DesignScale.One);
        }
    }

    // Paints the bar the Sessions page builds (no Planned) and reports whether In play carries the chosen fill and Everything does not.
    private static bool InPlayIsTheChosenFill(PlayFilter play)
    {
        const int w = 900, h = 80;
        var style = UiThemes.For(Palette.Standard).Controls.SegmentedAccentOrDerived;
        using var bar = new RgbaImageRenderer(w, h);
        var widget = new BarWidget(bar) { FontPath = SessionsCapture.FontPath };
        widget.Tree = play.Pills(null, null).Single().Pad(8f, 8f);
        widget.Surface.Clear(Palette.Standard.HeaderBg);
        widget.Paint(w, h);
        var arranged = Layout.Engine.Arrange(widget.Tree, new Rect<float>(0, 0, w, h), new PixelMeasureContext<RgbaImage>(bar, SessionsCapture.FontPath, 1f));
        bool Seen(string action)
        {
            var r = arranged.Single(a => HeaderBar.Is(a.Node, action)).Bounds;
            var px = bar.Surface.Pixels;
            for (var y = (int)r.Y; y < (int)(r.Y + r.Height); y++)
                for (var x = (int)r.X; x < (int)(r.X + r.Width); x++)
                {
                    var i = (y * w + x) * 4;
                    if (px[i] == style.ChosenFill.Red && px[i + 1] == style.ChosenFill.Green && px[i + 2] == style.ChosenFill.Blue) return true;
                }
            return false;
        }
        return Seen("play:in-play") && !Seen("play:everything");
    }

    private static void Click(Layout.Node tree, string action)
    {
        var arranged = Layout.Engine.Arrange(tree, new Rect<int>(0, 0, 160, 50), CellMeasureContext.PixelAuthored);
        var target = arranged.First(a => HeaderBar.Is(a.Node, action));
        CellLayout.HitTest(arranged, target.Bounds.X + 1, target.Bounds.Y);
    }

    // Rule

    [Fact]
    public void EachFlightIsListedUnderExactlyOneOfInPlayAndPlannedOrNeitherOnceDone()
    {
        var screen = Screen();
        var inPlay = Codes(screen.InPlay());
        var planned = Codes(screen.Planned());

        inPlay.ShouldBe(["FLYING", "INREVIEW", "LAYOVER", "CIRCLING", "ONHOLD", "PLANNING"], ignoreOrder: true);
        planned.ShouldBe(["ATTHEGATE", "GATE2", "GATE3"], ignoreOrder: true);
        inPlay.Intersect(planned).ShouldBeEmpty();
        Codes(screen).Except(inPlay).Except(planned).ShouldBe(["LANDED", "MOVED"], ignoreOrder: true);
        Codes(screen.For(PlayChoice.Everything)).Length.ShouldBe(screen.Lines.Count);
    }

    [Theory]
    [InlineData("FLYING", FlightPlace.Flying, true)]
    [InlineData("INREVIEW", FlightPlace.InReview, true)]
    [InlineData("ATTHEGATE", FlightPlace.AtTheGate, false)]
    [InlineData("LAYOVER", FlightPlace.Layover, true)]
    [InlineData("CIRCLING", FlightPlace.Circling, true)]
    [InlineData("ONHOLD", FlightPlace.OnHold, true)]
    [InlineData("PLANNING", FlightPlace.AtTheGate, true)]
    public void TheRuleReadsThePlaceFromFlightPlacesAndASessionWorkingTakesAFlightOffTheGate(string code, FlightPlace place, bool inPlay)
    {
        var line = Screen().Lines.Single(l => l.Code == code);

        line.Place.ShouldBe(place);
        PlayRule.IsInPlay(line).ShouldBe(inPlay);
        PlayRule.IsPlanned(line).ShouldBe(!inPlay);
        PlayRule.IsDone(line).ShouldBeFalse();
    }

    [Theory]
    [InlineData(SessionState.Working, false)]
    [InlineData(SessionState.Waiting, false)]
    [InlineData(SessionState.Idle, true)]
    [InlineData(SessionState.Ended, true)]
    public void OnlyAPlannerWorkingOrWaitingTakesAFlightOutOfPlanned(SessionState state, bool planned)
    {
        var screen = Screen([Planner("PLANNING", state)]);

        screen.Planned().Lines.Any(l => l.Code == "PLANNING").ShouldBe(planned);
        screen.InPlay().Lines.Any(l => l.Code == "PLANNING").ShouldBe(!planned);
    }

    [Fact]
    public void TheLandedAndTheMovedAreInNeitherAndLandedIsCountedHiddenUnderInPlay()
    {
        var screen = Screen();

        PlayRule.IsDone(screen.Lines.Single(l => l.Code == "LANDED")).ShouldBeTrue();
        PlayRule.IsDone(screen.Lines.Single(l => l.Code == "MOVED")).ShouldBeTrue();
        screen.InPlay().Hidden.ShouldBe("2 landed hidden");
        screen.Planned().Hidden.ShouldBeNull();
    }

    [Fact]
    public void PlannedIsInTheOrderAdmissionLetsFlightsGoAndTheCountIsTheCountByPlace()
    {
        var (flights, legs, planners) = World();
        var line = FlightLine.Build(flights, planners, Now, legs, HomeQueueCaptureTests.Admission());
        var expected = QueuedFlight.Of(flights, legs, HomeQueueCaptureTests.Admission()).Select(q => q.Code)
            .Where(code => new[] { "ATTHEGATE", "GATE2", "GATE3" }.Contains(code)).ToArray();

        Codes(new FlightsScreen(line, "test", Now).Planned()).ShouldBe(expected);
        var screen = new FlightsScreen(line, "test", Now);
        screen.PlannedCount.ShouldBe(3);
        screen.PlannedCount.ShouldBe(FlightPlaceCounts.Of(flights.Where(f => expected.Contains(f.Code)), legs).AtTheGate);
        // The filtered pages carry the whole page's number, so the bar's count does not move with the choice.
        screen.InPlay().PlannedCount.ShouldBe(3);
        screen.Planned().PlannedCount.ShouldBe(3);
    }

    [Fact]
    public void AJumpToAFlightOutsideTheChoiceShowsItAndSaysSo()
    {
        var screen = Screen();

        screen.Planned("FLYING").Outside.ShouldBe("FLYING is outside Planned");
        Codes(screen.Planned("FLYING")).ShouldContain("FLYING");
        screen.InPlay("GATE2").Outside.ShouldBe("GATE2 is outside In play");
        Codes(screen.InPlay("LANDED")).ShouldContain("LANDED");
    }

    // The saved choice

    private static string TempFile() => Path.Combine(Path.GetTempPath(), "pilot-play-" + Guid.NewGuid().ToString("N"), "gui.json");

    [Fact]
    public void TheChoiceIsKeptAsAWordAndAnOldFilesBoolReadsAsInPlayOrEverythingAndAnUnknownValueAsInPlay()
    {
        var file = TempFile();
        Directory.CreateDirectory(Path.GetDirectoryName(file) ?? throw new InvalidOperationException("The temp file has no folder: " + file));
        try
        {
            var play = new PlayFilter(file);
            play.Choice.ShouldBe(PlayChoice.InPlay);
            play.ShowPlanned();
            File.ReadAllText(file).ShouldContain("\"play\": \"planned\"");
            new PlayFilter(file).Choice.ShouldBe(PlayChoice.Planned);
            play.ShowEverything();
            new PlayFilter(file).Choice.ShouldBe(PlayChoice.Everything);

            foreach (var (content, choice) in new[]
            {
                ("{ \"inPlay\": true }", PlayChoice.InPlay), ("{ \"inPlay\": false }", PlayChoice.Everything),
                ("{ \"play\": \"everything\", \"inPlay\": true }", PlayChoice.Everything),
                ("{ \"play\": \"sideways\" }", PlayChoice.InPlay), ("{ \"play\": 2 }", PlayChoice.InPlay), ("{ \"inPlay\": \"no\" }", PlayChoice.InPlay),
                ("not json", PlayChoice.InPlay), ("", PlayChoice.InPlay),
            })
            {
                File.WriteAllText(file, content);
                new PlayFilter(file).Choice.ShouldBe(choice, content);
            }
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(file) ?? throw new InvalidOperationException("The temp file has no folder: " + file), recursive: true);
        }
    }

    // The bar

    [Fact]
    public void TheBarOffersThreeChoicesAndPlannedCarriesItsCount()
    {
        using var renderer = NewRenderer();
        var play = new PlayFilter();
        var view = new FlightsView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath, Mode = FlightsViewMode.List, Play = play };

        var text = Describe(view.Tree(Screen()));

        text.ShouldContain("In play");
        text.ShouldContain("Planned 3");
        text.ShouldContain("Everything");
        play.Line(new PlannedSegment(3)).ShouldBe("[In play] Planned 3 Everything");
        foreach (var action in new[] { "play:in-play", "play:planned", "play:everything" })
        {
            Click(view.Tree(Screen()), action);
        }
        play.Choice.ShouldBe(PlayChoice.Everything);
        Click(view.Tree(Screen()), "play:planned");
        play.Choice.ShouldBe(PlayChoice.Planned);
        play.Line(new PlannedSegment(3)).ShouldBe("In play [Planned 3] Everything");
    }

    [Fact]
    public void TheFlightsPageListsByTheChoiceAndPlannedHasNoHiddenClause()
    {
        using var renderer = NewRenderer();
        var play = new PlayFilter();
        var view = new FlightsView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath, Mode = FlightsViewMode.List, Play = play };

        var inPlay = Describe(view.Tree(Screen()));
        inPlay.ShouldContain("FLYING");
        inPlay.ShouldContain("PLANNING");
        inPlay.ShouldNotContain("ATTHEGATE");
        Layout.Engine.Arrange(view.Tree(Screen()), new Rect<int>(0, 0, 160, 50), CellMeasureContext.PixelAuthored).Any(a => HeaderBar.Is(a.Node, "flights:play-all")).ShouldBeTrue();

        play.ShowPlanned();
        var planned = Describe(view.Tree(Screen()));
        planned.ShouldContain("ATTHEGATE");
        planned.ShouldContain("GATE3");
        planned.ShouldNotContain("FLYING");
        Layout.Engine.Arrange(view.Tree(Screen()), new Rect<int>(0, 0, 160, 50), CellMeasureContext.PixelAuthored).Any(a => HeaderBar.Is(a.Node, "flights:play-all")).ShouldBeFalse();

        play.ShowEverything();
        var everything = Describe(view.Tree(Screen()));
        everything.ShouldContain("LANDED");
        everything.ShouldContain("ATTHEGATE");
    }

    [Fact]
    public void TheMapListsByTheChoiceToo()
    {
        using var renderer = NewRenderer();
        var play = new PlayFilter();
        var view = new FlightsView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath, Mode = FlightsViewMode.Canvas, Play = play };

        view.Render(Screen(), new RectF32(0, 0, 1280, 800));
        view.Map.Routes.Select(r => r.Flight).ShouldNotContain("ATTHEGATE");
        view.Map.Routes.Select(r => r.Flight).ShouldContain("FLYING");

        play.ShowPlanned();
        view.Render(Screen(), new RectF32(0, 0, 1280, 800));
        view.Map.Routes.Select(r => r.Flight).ShouldBe(["ATTHEGATE", "GATE2", "GATE3"], ignoreOrder: true);
    }

    // Jobs, Sessions and Cards

    private static JobRow Job(string id, JobState state, int startedMinutesAgo, int? endedMinutesAgo = null) => new()
    {
        Id = id, Command = $"dotnet test {id}", Cwd = "/r", State = state, LogPath = $"/data/jobs/{id}.log", Timeout = TimeSpan.FromHours(1),
        StartedAt = Live.At.AddMinutes(-startedMinutesAgo), EndedAt = endedMinutesAgo is { } m ? Live.At.AddMinutes(-m) : null,
    };

    private static JobsScreen Jobs(params JobRow[] rows) => new(JobLine.Build(rows, Live.At), "test", Live.At);

    [Fact]
    public void JobsPlannedIsTheQueuedOnesAndInPlayIsTheRunningAndTheRecentlyFinished()
    {
        var screen = Jobs(Job("jrun", JobState.Running, 30), Job("jque", JobState.Queued, 3), Job("jque2", JobState.Queued, 2), Job("jnew", JobState.Succeeded, 20, 4), Job("jold", JobState.Succeeded, 40, 11));

        screen.PlannedCount.ShouldBe(2);
        screen.InPlay().Lines.Select(l => l.Id).ShouldBe(["jrun", "jnew"], ignoreOrder: true);
        screen.InPlay().Hidden.ShouldBe("1 finished hidden");
        screen.Planned().Lines.Select(l => l.Id).ShouldBe(["jque", "jque2"], ignoreOrder: true);
        screen.Planned().Hidden.ShouldBeNull();

        using var renderer = NewRenderer();
        var play = new PlayFilter();
        var view = new JobsView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath, Play = play };
        Describe(view.Tree(screen)).ShouldContain("Planned 2");
        play.ShowPlanned();
        var planned = Describe(view.Tree(screen));
        planned.ShouldContain("jque");
        planned.ShouldNotContain("jrun");
    }

    [Fact]
    public void SessionsAndCardsShowWhatInPlayShowsUnderPlannedAndSessionsOffersNoPlanned()
    {
        using var renderer = NewRenderer();
        var play = new PlayFilter();
        var sessions = new SessionsView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath, Play = play };
        var screen = new SessionsScreen(SessionLine.Build([Live.Row("aaaa0001", "s-working", SessionState.Working), Live.Row("aaaa0004", "s-ended", SessionState.Ended)], Live.At), "test", Live.At);

        var inPlay = Describe(sessions.Tree(screen));
        play.ShowPlanned();
        var planned = Describe(sessions.Tree(screen));

        inPlay.ShouldContain("s-working");
        planned.ShouldContain("s-working");
        planned.ShouldNotContain("s-ended");
        planned.ShouldContain("1 ended hidden");
        foreach (var text in new[] { inPlay, planned })
        {
            text.ShouldContain("Everything");
            text.Contains("Planned", StringComparison.Ordinal).ShouldBeFalse("no session is ever planned, so the bar offers no Planned here");
        }
        // In play is lit while the window's choice is Planned, as it is what the page shows; the choice stands for the pages that have a Planned.
        InPlayIsTheChosenFill(play).ShouldBeTrue("the drawn bar lights In play, not Everything, while the choice is Planned");
        play.Line(null).ShouldBe("[In play] Everything");
        play.Line(new PlannedSegment(3)).ShouldBe("In play [Planned 3] Everything");
        play.Choice.ShouldBe(PlayChoice.Planned);
        Click(sessions.Tree(screen), "play:everything");
        play.Choice.ShouldBe(PlayChoice.Everything);
        Describe(sessions.Tree(screen)).ShouldContain("s-ended");

        var cards = new CardsView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath, Play = play };
        var panel = CardsScreen.From([
            new CardRow { Id = "c1", Bin = CardBin.ForYou, Kind = "landed", Subject = "flight/GATE2", Title = "card c1", At = Live.At, State = CardState.Open },
            new CardRow { Id = "h1", Bin = CardBin.Handled, Kind = "landed", Subject = "flight/X", Title = "card h1", At = Live.At, State = CardState.Closed },
        ]);
        // A planned flight's open card stays on the Cards page under every choice; what is handled folds as under In play.
        foreach (var choice in new[] { PlayChoice.InPlay, PlayChoice.Planned, PlayChoice.Everything })
        {
            play.Show(choice);
            ArrangedText.Spoken(Describe(cards.Tree(panel))).ShouldContain("card c1");
        }
        play.ShowPlanned();
        Describe(cards.Tree(panel)).ShouldContain("Handled · 1");
    }

    // Empty states

    [Fact]
    public void AnEmptyInPlayPageSaysHowManyArePlannedAndLinksToPlanned()
    {
        using var renderer = NewRenderer();
        var play = new PlayFilter();
        var view = new FlightsView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath, Mode = FlightsViewMode.List, Play = play };
        var (flights, legs, _) = World();
        var gate = flights.Where(f => f.Code is "ATTHEGATE" or "GATE2" or "GATE3").ToArray();
        var screen = new FlightsScreen(FlightLine.Build(gate, [], Now, legs, HomeQueueCaptureTests.Admission()), "test", Now);

        var text = Describe(view.Tree(screen));
        text.ShouldContain("Nothing is in play; 3 flights are planned");
        text.ShouldContain("Show Planned");
        Click(view.Tree(screen), "flights:show-planned");

        play.Choice.ShouldBe(PlayChoice.Planned);
        Describe(view.Tree(screen)).ShouldContain("GATE2");
    }

    [Fact]
    public void AnEmptyPlannedPageSaysHowManyAreInPlayAndLinksBack()
    {
        using var renderer = NewRenderer();
        var play = new PlayFilter();
        play.ShowPlanned();
        var view = new FlightsView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath, Mode = FlightsViewMode.List, Play = play };
        var (flights, legs, _) = World();
        var flying = flights.Where(f => f.Code is "FLYING" or "LAYOVER").ToArray();
        var screen = new FlightsScreen(FlightLine.Build(flying, [], Now, legs, HomeQueueCaptureTests.Admission()), "test", Now);

        Describe(view.Tree(screen)).ShouldContain("Nothing is planned; 2 flights are in play");
        Click(view.Tree(screen), "flights:show-in-play");

        play.Choice.ShouldBe(PlayChoice.InPlay);
    }

    [Fact]
    public void AnEmptyJobsPageSaysHowManyAreQueuedAndLinksToPlanned()
    {
        using var renderer = NewRenderer();
        var play = new PlayFilter();
        var view = new JobsView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath, Play = play };
        var screen = Jobs(Job("jque", JobState.Queued, 3));

        Describe(view.Tree(screen)).ShouldContain("Nothing is in play; 1 job is planned");
        Click(view.Tree(screen), "jobs:show-planned");

        play.Choice.ShouldBe(PlayChoice.Planned);
    }

    // Home

    [Fact]
    public void HomesFlightsFollowTheChoiceAndItsEmptyStateLinks()
    {
        var screen = Screen();
        var home = new HomeScreen(screen, new SessionsScreen([], "test", Now), new JobsScreen([], "test", Now), CardsScreen.Empty);

        (home with { Choice = PlayChoice.InPlay }).FlightChips.Select(c => c.Flight?.Code).ShouldBe(["FLYING", "INREVIEW", "LAYOVER", "CIRCLING", "ONHOLD", "PLANNING"], ignoreOrder: true);
        (home with { Choice = PlayChoice.Planned }).FlightChips.Select(c => c.Flight?.Code).ShouldBe(["ATTHEGATE", "GATE2", "GATE3"], ignoreOrder: true);
        (home with { Choice = PlayChoice.Everything }).FlightChips.Count.ShouldBe(9);

        using var renderer = NewRenderer();
        var play = new PlayFilter();
        var view = new HomeView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath, Play = play };
        Describe(view.Tree(home)).ShouldContain("Planned 3");
        var gateOnly = home with { Flights = new FlightsScreen([.. screen.Lines.Where(PlayRule.IsPlanned)], "test", Now) };
        Describe(view.Tree(gateOnly)).ShouldContain("Nothing is in play; 3 flights are planned");
        Click(view.Tree(gateOnly), "home:show-planned");
        play.Choice.ShouldBe(PlayChoice.Planned);
    }

    // The node's in-play snapshot is Pilot.Node.Tests' (InPlaySnapshotTests.EveryFlightNotLandedAndEveryQueuedJobIsInTheInPlaySnapshotSoPlannedShowsThemAtOnce).

    // Captures and frame times

    private static string? Folder() =>
        Environment.GetEnvironmentVariable("PILOT_TEST_CAPTURE") is { Length: > 0 } capture ? Directory.CreateDirectory(capture).FullName
        : Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS") is { Length: > 0 } art ? Directory.CreateDirectory(Path.Combine(art, "play-choice")).FullName
        : null;

    /// <summary>The Flights list and Home under each choice, at 760 and 1600, Standard and Night, and the Sessions page, which has no Planned. Writes only when a folder is named.</summary>
    [Fact]
    public void EachChoiceIsCapturedAtANarrowAndAWideSizeInBothPalettes()
    {
        if (Folder() is not { } folder)
        {
            return;
        }
        var screen = BigScreen(40);
        foreach (var choice in new[] { PlayChoice.InPlay, PlayChoice.Planned, PlayChoice.Everything })
        {
            foreach (var width in new[] { 760, 1600 })
            {
                foreach (var night in new[] { false, true })
                {
                    foreach (var page in new[] { PilotPage.Flights, PilotPage.Home, PilotPage.Sessions, PilotPage.Jobs })
                    {
                        using var renderer = new RgbaImageRenderer((uint)width, 900);
                        var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
                        chrome.Play.Show(choice);
                        chrome.Night.On = night;
                        chrome.Show(page);
                        chrome.Flights.Mode = FlightsViewMode.List;
                        var jobs = Jobs(Job("jrun", JobState.Running, 30), Job("jque", JobState.Queued, 3), Job("jque2", JobState.Queued, 2), Job("jnew", JobState.Succeeded, 20, 4));
                        var sessions = new SessionsScreen(SessionLine.Build([Live.Row("aaaa0001", "s-working", SessionState.Working), Live.Row("aaaa0004", "s-ended", SessionState.Ended)], Now), "test", Now);
                        chrome.Render(sessions, screen, CardsScreen.Empty, jobs, null, null, new RectF32(0, 0, width, 900));
                        File.WriteAllBytes(Path.Combine(folder, $"play-{page.ToString().ToLowerInvariant()}-{PlayChoices.Key(choice)}-{width}-{(night ? "night" : "standard")}.png"), PngWriter.Encode(renderer.Surface.Pixels, width, 900));
                    }
                }
            }
        }
    }

    // 200 flights: a tenth flying, a tenth each in review, layover, circling, on hold, half at the gate with a planner on a few, and some landed.
    private static FlightsScreen BigScreen(int count)
    {
        var flights = new List<FlightRow>();
        var legs = new List<LegRow>();
        var planners = new List<SessionRow>();
        var why = HomeQueueCaptureTests.OpusSlot;
        for (var i = 0; i < count; i++)
        {
            var code = $"PIL{1000 + i}";
            switch (i % 10)
            {
                case 0:
                    flights.Add(Flight(code));
                    legs.Add(FlightPlaceViewTests.Leg(code, LegState.Flying, 1, "frame-time"));
                    break;
                case 1:
                    flights.Add(Flight(code, queued: why));
                    legs.Add(FlightPlaceViewTests.Leg(code, LegState.Done, 1, "place-words"));
                    legs.Add(FlightPlaceViewTests.Leg(code, LegState.Planned, 2, "status-words"));
                    break;
                case 2:
                    flights.Add(Flight(code, FlightState.Landed) with { LandedAt = Live.At.AddHours(1) });
                    legs.Add(FlightPlaceViewTests.Leg(code, LegState.Done, 1, "place-words"));
                    break;
                case 3:
                    flights.Add(Flight(code));
                    break;
                default:
                    flights.Add(Flight(code, queued: why));
                    legs.Add(FlightPlaceViewTests.Leg(code, LegState.Planned, 1, "place-words"));
                    if (i % 10 == 9)
                    {
                        planners.Add(Planner(code, SessionState.Working) with { Id = $"pl{i:0000}", SessionId = $"pl{i:0000}-0000-4000-8000-000000000000" });
                    }
                    break;
            }
        }
        return new FlightsScreen(FlightLine.Build(flights, planners, Now, legs, HomeQueueCaptureTests.Admission()), "test", Now);
    }

    /// <summary>Frame time with 200 flights for each choice, on the Flights list and on Home. Writes play-frame-times.txt only when a folder is named.</summary>
    [Fact]
    public void FrameTimeWithTwoHundredFlightsIsRecordedForEachChoice()
    {
        if (Folder() is not { } folder)
        {
            return;
        }
        var screen = BigScreen(200);
        var lines = new List<string> { $"flights {screen.Lines.Count}, planned {screen.PlannedCount}, in play {screen.InPlay().Lines.Count}" };
        foreach (var page in new[] { PilotPage.Flights, PilotPage.Home })
        {
            foreach (var choice in new[] { PlayChoice.InPlay, PlayChoice.Planned, PlayChoice.Everything })
            {
                using var renderer = new RgbaImageRenderer(1600, 900);
                var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
                chrome.Play.Show(choice);
                chrome.Flights.Mode = FlightsViewMode.List;
                chrome.Show(page);
                void Frame() => chrome.Render(new SessionsScreen([], "test", Now), screen, CardsScreen.Empty, new JobsScreen([], "test", Now), null, null, new RectF32(0, 0, 1600, 900));
                for (var i = 0; i < 40; i++)
                {
                    Frame();
                }
                var best = double.MaxValue;
                for (var i = 0; i < 15; i++)
                {
                    var watch = Stopwatch.StartNew();
                    Frame();
                    best = Math.Min(best, watch.Elapsed.TotalMilliseconds);
                }
                lines.Add($"{page} {PlayChoices.Label(choice)}: best frame {best.ToString("0.0", CultureInfo.InvariantCulture)} ms");
            }
        }
        File.WriteAllLines(Path.Combine(folder, "play-frame-times.txt"), lines);
    }
}
