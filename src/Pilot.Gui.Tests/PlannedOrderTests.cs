using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using Pilot.Ui;
using SharpAstro.Png;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// #260 (leg planned-bands): Planned lists the flights in the order admission takes them, banded by level with a header per level present, and a
/// row's menu moves a flight up or down inside its band by sending flight-order to the flight's own node. CPU-rendered from a sample snapshot, narrow
/// and wide, light and dark, with no text over text; the captures go to PILOT_TEST_CAPTURE or a job's artifacts, never the plane.
/// </summary>
public sealed class PlannedOrderTests
{
    private static readonly DateTimeOffset Now = FlightPlaceViewTests.Now;
    private static readonly NodeMark Se1 = HomeQueueCaptureTests.Se1;
    private static readonly NodeMark De1 = HomeQueueCaptureTests.De1;

    internal static FlightRow Planned(string code, IssuePriority? level, int age, bool queues, int? place = null) =>
        FlightPlaceViewTests.Flight(code, queued: queues ? HomeQueueCaptureTests.OpusSlot : null) with
        {
            HasPriorityField = true, IssuePriority = level, CreatedAt = Live.At.AddHours(-age),
            QueuePlace = place is { } rank ? new QueuePlace(level, rank) { Given = true } : null,
        };

    // Three levels: Urgent (one), High (HIGH1 placed, HIGH2 unplaced and old, HIGH3 unplaced, younger and queued: the list's order), Medium (one).
    internal static FlightRow[] World() =>
    [
        Planned("MED1", IssuePriority.Medium, 1, queues: false),
        Planned("HIGH2", IssuePriority.High, 50, queues: false),
        Planned("HIGH1", IssuePriority.High, 2, queues: false, place: 0),
        Planned("HIGH3", IssuePriority.High, 3, queues: true),
        Planned("URGENT1", IssuePriority.Urgent, 4, queues: true),
        FlightPlaceViewTests.Flight("FLYING"),
    ];

    private static LegRow[] Legs(IEnumerable<FlightRow> flights) =>
        [.. flights.Select(f => FlightPlaceViewTests.Leg(f.Code, f.Code == "FLYING" ? LegState.Flying : LegState.Planned, 1, "a"))];

    internal static FlightsScreen Screen(FlightRow[]? flights = null, Func<FlightLine, int, FlightLine>? mark = null)
    {
        flights ??= World();
        var admission = HomeQueueCaptureTests.Admission();
        var lines = FlightLine.Build(flights, [], Now, Legs(flights), admission);
        return new FlightsScreen(mark is null ? lines : [.. lines.Select(mark)], "test", Now) { Admission = admission };
    }

    private static string[] Codes(FlightsScreen screen) => [.. screen.Lines.Select(l => l.Code)];

    internal sealed record Page(RgbaImageRenderer Renderer, FlightsView<RgbaImage> View, FlightsScreen Screen, List<FlightAction> Sent, float Width, float Height) : IDisposable
    {
        public void Dispose() => Renderer.Dispose();

        public void Draw() => View.Render(Screen, new RectF32(0, 0, Width, Height));

        public List<ClickableRegion> Regions()
        {
            Draw();
            var regions = new List<ClickableRegion>();
            View.CollectPaintedRegions(regions);
            return regions;
        }

        public System.Collections.Immutable.ImmutableArray<Layout.ArrangedNode<float>> Arranged() =>
            Layout.Engine.Arrange(View.Tree(Screen), new Rect<float>(0, 0, Width, Height), new PixelMeasureContext<RgbaImage>(Renderer, SessionsCapture.FontPath, 1f));

        public List<(string Text, RectF32 Bounds)> Texts() =>
            [.. Arranged().Where(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text })
                .Select(a => (((Layout.Content.Text)((Layout.Node.Leaf)a.Node).Content).Value, new RectF32(a.Bounds.X, a.Bounds.Y, a.Bounds.Width, a.Bounds.Height)))];

        public List<string> Headers() => [.. Texts().Where(t => t.Text.Contains(" · ", StringComparison.Ordinal) && BandWords.Any(w => t.Text.StartsWith(w, StringComparison.Ordinal))).OrderBy(t => t.Bounds.Y).Select(t => t.Text)];

        public List<string> MenuLabels(int index)
        {
            View.OpenMenu(Screen.For(PlayChoice.Planned).Lines[index], index, new PointerPress(100f, 100f, MouseButton.Right, InputModifier.None, 1));
            return [.. View.MenuItems.Select(i => i.Label)];
        }
    }

    // Outside a job the captures go to one temp folder, as HomeQueueCaptureTests does, never the plane.
    internal static readonly Lazy<string> CaptureFolder = new(() => Directory.CreateTempSubdirectory("pilot-planned-bands-").FullName);

    private static readonly string[] BandWords = ["Urgent", "High", "Medium", "Low", "No priority"];

    private static string TempFile() => Path.Combine(Path.GetTempPath(), "pilot-planned-" + Guid.NewGuid().ToString("N"), "gui.json");

    internal static Page Open(FlightsScreen screen, PlayChoice choice = PlayChoice.Planned, float width = 1280, float height = 900, bool night = false, bool command = true,
        bool canSteer = true)
    {
        var file = TempFile();
        Directory.CreateDirectory(Path.GetDirectoryName(file) ?? throw new InvalidOperationException("The temp file has no folder: " + file));
        var play = new PlayFilter(file);
        switch (choice)
        {
            case PlayChoice.Planned: play.ShowPlanned(); break;
            case PlayChoice.Everything: play.ShowEverything(); break;
        }
        var renderer = new RgbaImageRenderer((uint)width, (uint)height);
        var sent = new List<FlightAction>();
        var view = new FlightsView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath, Mode = FlightsViewMode.List, CanCommand = command, Night = new NightSwitch { On = night }, Play = play, CanSteer = _ => canSteer };
        view.OnAction = a => { sent.Add(a); return Task.FromResult<string?>(null); };
        var page = new Page(renderer, view, screen, sent, width, height);
        page.Draw();
        return page;
    }

    [Fact]
    public void PlannedDrawsABandPerLevelInAdmissionOrderAPlacedFlightBeforeAnOlderUnplacedOneAndAQueuedOneByItsPlace()
    {
        var screen = Screen();
        // Level first (Urgent, High, Medium), then inside High the placed flight, then the unplaced ones by age (queued or not).
        Codes(screen.Planned()).ShouldBe(["URGENT1", "HIGH1", "HIGH2", "HIGH3", "MED1"]);
        using var page = Open(screen);
        page.Headers().ShouldBe(["Urgent · 1", "High · 3", "Medium · 1"]);
    }

    [Fact]
    public void AReviewNextFlightGoesAheadOfOlderUnplacedOnesAndAfterAPlacedOneInOneOrderWithTheNode()
    {
        // HIGHRN has all its legs done and an open PR: the node's order for a level (QueueOrder.Of) puts it before the older unplaced HIGH2.
        var flights = World().Append(Planned("HIGHRN", IssuePriority.High, 1, queues: false) with { PullRequest = 9, PullRequestUrl = "https://github.com/SharpAstro/pilot/pull/9" }).ToArray();
        var legs = Legs(flights).Where(l => l.Flight != "HIGHRN").Append(FlightPlaceViewTests.Leg("HIGHRN", LegState.Done, 1, "a")).ToArray();
        var admission = HomeQueueCaptureTests.Admission();
        var lines = FlightLine.Build(flights, [], Now, legs, admission);
        var shown = PlayRule.AdmissionOrder(lines, [], l => l.Level == IssuePriority.High).Select(l => l.Code).ToArray();
        shown.ShouldBe(["HIGH1", "HIGHRN", "HIGH2", "HIGH3"]);
        QueueOrder.Of(flights.Where(f => f.IssuePriority == IssuePriority.High).Select(f => QueueOrder.ItemOf("", f, legs.Where(l => l.Flight == f.Code), IssuePriority.High)))
            .Select(s => s.Code).ShouldBe(shown);
    }

    [Fact]
    public void WithTwoReposThePlannedListTheQueueListAndTheOrderKeepTheGivenFlightsPlaceInItsReposLine()
    {
        // Three older flights of dir numbered ahead of the given PIL1; PIL2, numbered behind it, has a dependent.
        static FlightRow Numbered(string code, int age, int rank) =>
            Planned(code, IssuePriority.High, age, queues: true) with { QueuePlace = new QueuePlace(IssuePriority.High, rank) };
        FlightRow[] flights =
        [
            Numbered("DIR1", 90, 0) with { Repo = "dir" }, Numbered("DIR2", 89, 1) with { Repo = "dir" }, Numbered("DIR3", 88, 2) with { Repo = "dir" },
            Planned("PIL1", IssuePriority.High, 3, queues: true, place: 3), Numbered("PIL2", 2, 4), Numbered("PIL3", 1, 5) with { Connections = ["PIL2"] },
        ];
        var legs = Legs(flights);
        var admission = HomeQueueCaptureTests.Admission();

        var planned = Codes(Screen(flights).Planned());

        planned.Where(c => c.StartsWith("PIL", StringComparison.Ordinal)).ShouldBe(["PIL1", "PIL2", "PIL3"]);
        QueueOrder.Of(flights.Select(f => QueueOrder.ItemOf("", f, legs.Where(l => l.Flight == f.Code), IssuePriority.High))).Select(s => s.Code).ShouldBe(planned);
        QueuedFlight.Of(flights, legs, admission).Select(q => q.Code).Where(planned.Contains).ShouldBe(planned);
    }

    [Fact]
    public void TheNoPriorityBandSitsBetweenMediumAndLowAndTheLevelOfALabelOnlyFlightIsHigh()
    {
        var flights = new[]
        {
            Planned("LOW1", IssuePriority.Low, 1, false), Planned("NONE1", null, 1, false), Planned("MED1", IssuePriority.Medium, 1, false),
            FlightPlaceViewTests.Flight("LABEL") with { HasPriorityField = false, Queued = null },
        };
        var screen = Screen(flights);
        var admission = HomeQueueCaptureTests.Admission();
        admission = admission with { Priority = ["LABEL"] };
        var lines = FlightLine.Build(flights, [], Now, Legs(flights), admission);
        var withLabel = new FlightsScreen(lines, "test", Now) { Admission = admission };
        Codes(withLabel.Planned()).ShouldBe(["LABEL", "MED1", "NONE1", "LOW1"]);
        withLabel.Lines.Single(l => l.Code == "LABEL").Level.ShouldBe(IssuePriority.High);
        using var page = Open(withLabel);
        page.Headers().ShouldBe(["High · 1", "Medium · 1", "No priority · 1", "Low · 1"]);
        screen.Lines.Count.ShouldBe(4);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InPlayAndEverythingShowNoBand(bool everything)
    {
        using var page = Open(Screen(), everything ? PlayChoice.Everything : PlayChoice.InPlay);
        page.Headers().ShouldBeEmpty();
        page.View.Banded.ShouldBeFalse();
    }

    [Fact]
    public void PlannedWithAColumnSortShowsTheSortedListWithNoBand()
    {
        using var page = Open(Screen());
        page.View.Banded.ShouldBeTrue();
        page.View.Table.RestoreSort(new ListTable.SortState("Flight", Descending: false));
        page.Draw();
        page.View.Banded.ShouldBeFalse();
        page.Headers().ShouldBeEmpty();
        page.View.Shown.Select(l => l.Code).ShouldBe(["HIGH1", "HIGH2", "HIGH3", "MED1", "URGENT1"]);
    }

    [Fact]
    public void TheKeyboardListCursorSkipsTheBandHeaders()
    {
        using var page = Open(Screen());
        var items = page.Regions().Select(r => r.Result).OfType<HitResult.ListItemHit>().Select(h => h.Index).Distinct().Order().ToList();
        // One list item per flight, numbered with no gap for the three headers between them.
        items.ShouldBe([0, 1, 2, 3, 4]);
        page.View.Shown.Count.ShouldBe(5);
    }

    [Fact]
    public void MoveUpAndMoveDownSendOneFlightOrderWithTheBandsLevelAndTheNeighbour()
    {
        using var page = Open(Screen());
        // HIGH2 is the middle of the High band (index 2).
        var labels = page.MenuLabels(2);
        labels.ShouldContain(FlightAction.MoveUp);
        labels.ShouldContain(FlightAction.MoveDown);

        page.View.MenuItems.Single(i => i.Label == FlightAction.MoveUp).OnChoose.ShouldNotBeNull()();
        var up = page.Sent.Single();
        (up.Verb, up.Target).ShouldBe((Verbs.FlightOrder, Verbs.FlightTarget("HIGH2")));
        up.Args.ShouldBe(["high", "before", "HIGH1"]);

        page.MenuLabels(2);
        page.View.MenuItems.Single(i => i.Label == FlightAction.MoveDown).OnChoose.ShouldNotBeNull()();
        var down = page.Sent[^1];
        page.Sent.Count.ShouldBe(2);
        down.Verb.ShouldBe(Verbs.FlightOrder);
        down.Args.ShouldBe(["high", "after", "HIGH3"]);
        // The list keeps the node's order: a send moves no row.
        page.View.Shown.Select(l => l.Code).ShouldBe(["URGENT1", "HIGH1", "HIGH2", "HIGH3", "MED1"]);
    }

    [Fact]
    public void AMergedListNamesTheNeighbourOnTheFlightsOwnNodeAndSendsToThatNode()
    {
        // The list reads URGENT1 SE1, HIGH1 SE1, HIGH2 DE1, HIGH3 SE1, MED1 DE1: HIGH1's next on SE1 is HIGH3, past DE1's row.
        var screen = Screen(mark: (l, _) => l with { Node = l.Code is "HIGH2" or "MED1" ? De1 : Se1 });
        using var page = Open(screen);
        page.MenuLabels(1);
        page.View.MenuItems.Single(i => i.Label == FlightAction.MoveUp).IsEnabled.ShouldBeFalse();
        page.View.MenuItems.Single(i => i.Label == FlightAction.MoveDown).OnChoose.ShouldNotBeNull()();
        var sent = page.Sent.Single();
        sent.Node.ShouldBe(Se1);
        sent.Args.ShouldBe(["high", "after", "HIGH3"]);

        // HIGH2 is the only High flight of DE1: nothing to move past on its node.
        page.MenuLabels(2);
        page.View.MenuItems.Where(i => i.Label is FlightAction.MoveUp or FlightAction.MoveDown).ShouldAllBe(i => !i.IsEnabled);
        page.Sent.Count.ShouldBe(1);
    }

    [Fact]
    public void TheEndOfABandForItsNodeIsDeadWithTheReason()
    {
        using var page = Open(Screen());
        // URGENT1 is alone in its band: both dead. HIGH1 is first of High; HIGH3 is last.
        page.MenuLabels(0);
        page.View.MenuItems.Where(i => i.Label is FlightAction.MoveUp or FlightAction.MoveDown).ShouldAllBe(i => !i.IsEnabled && i.Tooltip != null && i.Tooltip.Contains("Urgent"));

        page.MenuLabels(1);
        var first = page.View.MenuItems.Single(i => i.Label == FlightAction.MoveUp);
        first.IsEnabled.ShouldBeFalse();
        first.Tooltip.ShouldNotBeNull().ShouldContain("first");
        page.View.MenuItems.Single(i => i.Label == FlightAction.MoveDown).IsEnabled.ShouldBeTrue();

        page.MenuLabels(3);
        var last = page.View.MenuItems.Single(i => i.Label == FlightAction.MoveDown);
        last.IsEnabled.ShouldBeFalse();
        last.Tooltip.ShouldNotBeNull().ShouldContain("last");
        page.Sent.ShouldBeEmpty();
    }

    [Fact]
    public void AStaleRowIsDeadWithTheStaleReasonAndAWindowThatCannotCommandHasNoEntry()
    {
        using var stale = Open(Screen(mark: (l, _) => l with { Stale = "SE1 has not answered for 4 minutes" }));
        stale.MenuLabels(2);
        stale.View.MenuItems.Single(i => i.Label == FlightAction.MoveUp).IsEnabled.ShouldBeFalse();
        stale.View.MenuItems.Single(i => i.Label == FlightAction.MoveDown).Tooltip.ShouldNotBeNull().ShouldContain("SE1");

        using var watching = Open(Screen(), command: false);
        watching.MenuLabels(2).ShouldNotContain(FlightAction.MoveUp);
        watching.View.MenuItems.Select(i => i.Label).ShouldNotContain(FlightAction.MoveDown);
    }

    [Fact]
    public async Task WhileOneMoveIsPendingTheEntriesAreDeadAndTheNodesRefusalIsSaidWithTheRowStayingPut()
    {
        using var page = Open(Screen());
        var release = new TaskCompletionSource<string?>();
        page.View.OnAction = a => { page.Sent.Add(a); return release.Task; };
        page.MenuLabels(2);
        page.View.MenuItems.Single(i => i.Label == FlightAction.MoveUp).OnChoose.ShouldNotBeNull()();

        page.MenuLabels(2);
        page.View.MenuItems.Single(i => i.Label == FlightAction.MoveUp).IsEnabled.ShouldBeFalse();
        page.View.MenuItems.Single(i => i.Label == FlightAction.MoveDown).Tooltip.ShouldNotBeNull().ShouldContain("pending");
        page.Sent.Count.ShouldBe(1);

        var answered = new TaskCompletionSource();
        page.View.Presses.Changed = () => answered.TrySetResult();
        release.SetResult("HIGH2 is on hold");
        await answered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        page.View.Said.ShouldNotBeNull().ShouldContain("HIGH2 is on hold");
        page.Draw();
        page.View.Shown.Select(l => l.Code).ShouldBe(["URGENT1", "HIGH1", "HIGH2", "HIGH3", "MED1"]);
    }

    // DOT390 is Low and DOT392, High, waits for it, so DOT390 goes just ahead of DOT392, in the High band.
    internal static FlightRow[] Pulled() =>
    [
        Planned("URGENT1", IssuePriority.Urgent, 4, queues: true),
        Planned("HIGH2", IssuePriority.High, 50, queues: false),
        Planned("DOT392", IssuePriority.High, 5, queues: false) with { Connections = ["DOT390"] },
        Planned("DOT390", IssuePriority.Low, 1, queues: false),
    ];

    private const string Why = "goes before DOT392, which waits for it";

    [Fact]
    public void AFlightOthersWaitForStandsInTheirBandAndSaysWhy()
    {
        var screen = Screen(Pulled());
        var planned = screen.Planned();
        Codes(planned).ShouldBe(["URGENT1", "HIGH2", "DOT390", "DOT392"]);
        var pulled = planned.Lines.Single(l => l.Code == "DOT390");
        (pulled.Level, pulled.Band, pulled.PulledBy).ShouldBe((IssuePriority.Low, IssuePriority.High, "DOT392"));
        pulled.PulledWords.ShouldBe(Why);
        using var page = Open(screen);
        page.Headers().ShouldBe(["Urgent · 1", "High · 3"]);
        page.Texts().Select(t => t.Text).ShouldContain(Why);

        var home = new HomeScreen(screen, new SessionsScreen([], "test", Now), new JobsScreen([], "test", Now), CardsScreen.Empty, []) { Choice = PlayChoice.Planned };
        home.FlightChips.Select(c => c.Flight?.Code).ShouldBe(Codes(planned));
    }

    [Fact]
    public void APulledFlightHasNoMoveAndANeighbourIsAFlightOfTheBandsOwnLevel()
    {
        using var page = Open(Screen(Pulled()));
        page.MenuLabels(2);
        page.View.MenuItems.Where(i => i.Label is FlightAction.MoveUp or FlightAction.MoveDown)
            .ShouldAllBe(i => !i.IsEnabled && i.Tooltip != null && i.Tooltip.Contains("DOT392 waits for it") && i.Tooltip.Contains("priority"));

        // HIGH2's move down skips the pulled DOT390, which the node would refuse as a neighbour (it is Low).
        page.MenuLabels(1);
        page.View.MenuItems.Single(i => i.Label == FlightAction.MoveDown).OnChoose.ShouldNotBeNull()();
        page.Sent.Single().Args.ShouldBe(["high", "after", "DOT392"]);
    }

    [Fact]
    public void AMovePastAFlightThatWaitsForItIsDeadWithTheReason()
    {
        var screen = Screen([Planned("A", IssuePriority.High, 9, false), Planned("B", IssuePriority.High, 1, false) with { Connections = ["A"] }]);
        using var page = Open(screen);
        page.MenuLabels(0);
        var down = page.View.MenuItems.Single(i => i.Label == FlightAction.MoveDown);
        down.IsEnabled.ShouldBeFalse();
        down.Tooltip.ShouldNotBeNull().ShouldContain("B waits for A");
        page.MenuLabels(1);
        var up = page.View.MenuItems.Single(i => i.Label == FlightAction.MoveUp);
        up.IsEnabled.ShouldBeFalse();
        up.Tooltip.ShouldNotBeNull().ShouldContain("B waits for A");
    }

    // SE1 flies DOT390, DE1 flies DOT392, which waits for it; SE1's admission lists DOT392 too, as a node that reached DE1 does.
    private static FlightsScreen Merged(bool theirsShown)
    {
        var flights = Pulled().Select(f => f.Code == "DOT392" ? f with { Connections = [], PeerConnections = [new PeerConnection { Node = "SE1", Code = "DOT390", Since = Now }] } : f).ToArray();
        var screen = Screen(flights, (l, _) => l with { Node = l.Code == "DOT392" ? De1 : Se1 });
        var listed = new QueueItem("DE1", "DOT392", IssuePriority.High, null, false, false, Live.At.AddHours(-5), [("SE1", "DOT390")]);
        return screen with { Lines = [.. screen.Lines.Where(l => theirsShown || l.Code != "DOT392")], Waiters = [listed] };
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AMergedListOfTwoNodesTakesTheOrderAcrossThemAndAddsAPeersWaitingFlightOnlyWhenNoLineIsIt(bool theirsShown)
    {
        var planned = Merged(theirsShown).Planned();
        Codes(planned).ShouldBe(theirsShown ? ["URGENT1", "HIGH2", "DOT390", "DOT392"] : ["URGENT1", "HIGH2", "DOT390"]);
        var pulled = planned.Lines.Single(l => l.Code == "DOT390");
        (pulled.Band, pulled.PulledBy).ShouldBe((IssuePriority.High, "DOT392 on DE1"));
        planned.Queue.Count(i => i.Code == "DOT392").ShouldBe(1);
    }

    [Theory]
    [InlineData(760, false)]
    [InlineData(760, true)]
    [InlineData(1280, false)]
    [InlineData(1280, true)]
    public void APulledFlightDrawsItsWordsWithNoTextOverText(int width, bool night)
    {
        foreach (var (name, screen) in new[] { ("pulled", Screen(Pulled())), ("pulled-merged", Merged(theirsShown: true)) })
        {
            using var page = Open(screen, width: width, night: night);
            TextOverlap.Faults(page.Arranged()).Select(f => f.Line).ShouldBeEmpty($"{name} at {width} wide");
            page.Texts().Select(t => t.Text).ShouldContain(t => t.StartsWith("goes before DOT392", StringComparison.Ordinal));
            Capture(page, $"planned-{name}-{width}-{(night ? "dark" : "light")}.png", width);
        }
    }

    private static void Capture(Page page, string file, int width)
    {
        var folder = Environment.GetEnvironmentVariable("PILOT_TEST_CAPTURE") is { Length: > 0 } capture ? Directory.CreateDirectory(capture).FullName
            : Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS") is { Length: > 0 } artifacts ? Directory.CreateDirectory(Path.Combine(artifacts, "planned-bands")).FullName
            : CaptureFolder.Value;
        var path = Path.Combine(folder, file);
        File.WriteAllBytes(path, PngWriter.Encode(page.Renderer.Surface.Pixels, width, 900));
        TestContext.Current.SendDiagnosticMessage("capture: " + path);
    }

    [Fact]
    public void BandHeaderWordsHoldFourPointFiveToOneOnTheHeaderGroundInLightAndDark()
    {
        foreach (var palette in new[] { Palette.Standard, Palette.Night })
        {
            Contrast.Ratio(FlightsView<RgbaImage>.BandInk(palette), palette.HeaderBg).ShouldBeGreaterThanOrEqualTo(4.5);
        }
    }

    [Theory]
    [InlineData(760, false)]
    [InlineData(760, true)]
    [InlineData(1280, false)]
    [InlineData(1280, true)]
    public void PlannedWithBandsDrawsWithNoTextOverTextHeadersOnOneHeightAndRowsOnTheirs(int width, bool night)
    {
        using var page = Open(Screen(), width: width, night: night);
        TextOverlap.Faults(page.Arranged()).Select(f => f.Line).ShouldBeEmpty($"at {width} wide");

        var headers = page.Texts().Where(t => BandWords.Any(w => t.Text.StartsWith(w, StringComparison.Ordinal)) && t.Text.Contains(" · ", StringComparison.Ordinal)).ToList();
        headers.Count.ShouldBe(3);
        headers.Select(h => h.Bounds.Height).Distinct().Count().ShouldBe(1);
        var codes = page.Texts().Where(t => t.Text is "URGENT1" or "HIGH1" or "HIGH2" or "HIGH3" or "MED1").OrderBy(t => t.Bounds.Y).ToList();
        codes.Count.ShouldBe(5);
        // Rows share one pitch inside a band (the header sits between bands only).
        (codes[2].Bounds.Y - codes[1].Bounds.Y).ShouldBe(codes[3].Bounds.Y - codes[2].Bounds.Y, 0.5f);

        Capture(page, $"planned-bands-{width}-{(night ? "dark" : "light")}.png", width);
    }
}
