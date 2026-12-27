using System.Diagnostics;
using DIR.Lib;
using Pilot.Contracts;
using Pilot.Ui;
using SharpAstro.Png;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// #260 (leg planned-drag): a flight dragged by its grip in the banded Planned list. A press on the grip lifts it, a move draws the insertion line and says
/// what a drop does (no row moves), and a release sends one flight-order to the flight's node with the band's level and the nearest flight of its own node.
/// CPU-rendered from a sample snapshot; captures go to PILOT_TEST_CAPTURE or a job's artifacts, never the plane.
/// </summary>
public sealed class PlannedDragTests
{
    private static readonly NodeMark Se1 = HomeQueueCaptureTests.Se1;
    private static readonly NodeMark De1 = HomeQueueCaptureTests.De1;

    // URGENT1 (0) | HIGH1 (1) HIGH2 (2) HIGH3 (3) | MED1 (4)
    private static readonly string[] Order = ["URGENT1", "HIGH1", "HIGH2", "HIGH3", "MED1"];

    private static ClickableRegion RowOf(PlannedOrderTests.Page page, int index) =>
        page.Regions().First(r => r is { Result: HitResult.ListItemHit { ListId: "flights" } hit } && hit.Index == index);

    private static ClickableRegion HeaderOf(PlannedOrderTests.Page page, int firstRow) =>
        page.Regions().First(r => r is { Result: HitResult.ButtonHit hit } && hit.Action == FlightsView<RgbaImage>.BandHit + firstRow);

    private static ClickableRegion? GripOf(PlannedOrderTests.Page page, string code) =>
        page.Regions().Where(r => r is { Result: HitResult.ButtonHit hit } && hit.Action.StartsWith("flights:drag:" + code + "|", StringComparison.Ordinal)).Select(r => (ClickableRegion?)r).FirstOrDefault();

    private static PointerPress PressOn(ClickableRegion grip, MouseButton button = MouseButton.Left) =>
        new(grip.X + grip.Width / 2f, grip.Y + grip.Height / 2f, button, InputModifier.None, 1);

    private static PointerMove At(float x, float y) => new(x, y, MouseButton.Left, InputModifier.None);

    // The x of a pointer inside the list; the y of a row's upper or lower half, or of a header's.
    private const float ListX = 400f;
    private static float Upper(ClickableRegion r) => r.Y + 3f;
    private static float Lower(ClickableRegion r) => r.Y + r.Height - 3f;

    private static DragCapture Lift(PlannedOrderTests.Page page, string code)
    {
        var grip = GripOf(page, code) ?? throw new InvalidOperationException("no grip on " + code);
        return grip.OnPress.ShouldNotBeNull()(PressOn(grip)).ShouldNotBeNull();
    }

    [Fact]
    public void ALeftPressOnTheGripLiftsTheFlightAndOtherButtonsLiftNothing()
    {
        using var page = PlannedOrderTests.Open(PlannedOrderTests.Screen());
        var grip = GripOf(page, "HIGH2").ShouldNotBeNull();
        grip.OnPress.ShouldNotBeNull()(PressOn(grip, MouseButton.Right)).ShouldBeNull();
        page.View.Dragging.ShouldBeNull();

        grip.OnPress.ShouldNotBeNull()(PressOn(grip)).ShouldNotBeNull();
        page.View.Dragging.ShouldBe("HIGH2|");
        page.Sent.ShouldBeEmpty();
    }

    [Fact]
    public void AMoveOverAGapDrawsTheInsertionLineAndSaysWhatADropDoesWhileNoRowMoves()
    {
        using var page = PlannedOrderTests.Open(PlannedOrderTests.Screen());
        var before = Enumerable.Range(0, 5).Select(i => RowOf(page, i).Y).ToArray();
        var capture = Lift(page, "HIGH3");

        capture.Move(At(ListX, Lower(RowOf(page, 1))));
        page.View.Drop.ShouldNotBeNull().Words.ShouldBe("Drop: High, after HIGH1");
        page.Draw();
        page.Texts().Select(t => t.Text).ShouldContain("Drop: High, after HIGH1");
        Enumerable.Range(0, 5).Select(i => RowOf(page, i).Y).ShouldBe(before);
        page.Sent.ShouldBeEmpty();
        // The line is drawn on the edge of the row under the gap, in the ink the contrast test measures.
        Pixel(page, 700, RowOf(page, 2).Y + 1f).ShouldBe(FlightsView<RgbaImage>.GapInk(Palette.Standard));
    }

    private static RGBAColor32 Pixel(PlannedOrderTests.Page page, int x, float y)
    {
        var pixels = page.Renderer.Surface.Pixels;
        var at = ((int)y * (int)page.Width + x) * 4;
        return new RGBAColor32(pixels[at], pixels[at + 1], pixels[at + 2], 0xff);
    }

    public static TheoryData<string, string, string, string[]> Gaps => new()
    {
        // between two rows of a band: after the upper
        { "HIGH3", "lower:1", "none", ["high", "after", "HIGH1"] },
        // just under a band header: before its first row
        { "HIGH3", "upper:1", "none", ["high", "before", "HIGH1"] },
        // just above a header: after the last row of the band above
        { "MED1", "lower:3", "none", ["high", "after", "HIGH3"] },
        { "MED1", "headerUpper:4", "none", ["high", "after", "HIGH3"] },
        { "MED1", "headerLower:1", "none", ["high", "before", "HIGH1"] },
        // a band with none of the flight's node: the level alone
        { "HIGH1", "lower:0", "urgent-de1", ["urgent"] },
        // a merged list: the nearest flight of its own node (HIGH2 is DE1's)
        { "MED1", "lower:1", "merged", ["high", "after", "HIGH1"] },
        { "MED1", "lower:2", "merged", ["high", "before", "HIGH3"] },
    };

    [Theory]
    [MemberData(nameof(Gaps))]
    public void AReleaseSendsOneFlightOrderWithTheBandsLevelAndTheRightNeighbour(string dragged, string gap, string nodes, string[] args)
    {
        var screen = nodes switch
        {
            "urgent-de1" => PlannedOrderTests.Screen(mark: (l, _) => l with { Node = l.Code == "URGENT1" ? De1 : Se1 }),
            "merged" => PlannedOrderTests.Screen(mark: (l, _) => l with { Node = l.Code == "HIGH2" ? De1 : Se1 }),
            _ => PlannedOrderTests.Screen(),
        };
        using var page = PlannedOrderTests.Open(screen);
        var capture = Lift(page, dragged);
        var (kind, index) = (gap.Split(':')[0], int.Parse(gap.Split(':')[1], System.Globalization.CultureInfo.InvariantCulture));
        var y = kind switch
        {
            "upper" => Upper(RowOf(page, index)),
            "lower" => Lower(RowOf(page, index)),
            "headerUpper" => Upper(HeaderOf(page, index)),
            _ => Lower(HeaderOf(page, index)),
        };
        capture.Move(At(ListX, y));
        capture.Release(At(ListX, y));

        var sent = page.Sent.Single();
        (sent.Verb, sent.Target).ShouldBe((Verbs.FlightOrder, Verbs.FlightTarget(dragged)));
        sent.Args.ShouldBe(args);
        if (nodes != "none")
        {
            sent.Node.ShouldBe(Se1);
        }
        page.View.Dragging.ShouldBeNull();
        page.View.Drop.ShouldBeNull();
        page.Draw();
        page.View.Shown.Select(l => l.Code).ShouldBe(Order);
    }

    [Fact]
    public void ADropOnItsOwnPlaceOutsideTheListOrAfterARightPressSendsNothing()
    {
        using var page = PlannedOrderTests.Open(PlannedOrderTests.Screen());
        var row = RowOf(page, 2);
        // Its own place: the gap above it and the gap under it, and the gap under the flight above (the same place).
        foreach (var y in new[] { Upper(row), Lower(row), Lower(RowOf(page, 1)) })
        {
            var capture = Lift(page, "HIGH2");
            capture.Move(At(ListX, y));
            page.View.Drop.ShouldNotBeNull().Stays.ShouldBeTrue();
            page.View.Drop.Words.ShouldBe("Drop: stays where it is");
            capture.Release(At(ListX, y));
        }
        // Outside the list.
        var outside = Lift(page, "HIGH2");
        outside.Move(At(5f, 5f));
        page.View.Drop.ShouldBeNull();
        outside.Release(At(5f, 5f));
        page.Sent.ShouldBeEmpty();
        page.View.Dragging.ShouldBeNull();

        // A right press lifts nothing, so there is no drag to drop.
        var grip = GripOf(page, "HIGH2").ShouldNotBeNull();
        grip.OnPress.ShouldNotBeNull()(PressOn(grip, MouseButton.Right)).ShouldBeNull();
        page.Sent.ShouldBeEmpty();
    }

    [Fact]
    public void EscapeCallsOffTheDragAndSendsNothingAndLettingGoOutsideSendsNothing()
    {
        using var page = PlannedOrderTests.Open(PlannedOrderTests.Screen());
        var router = new InputRouter(page.View.Ui, new BackgroundTaskTracker(), () => { }) { Widgets = () => [page.View] };
        var grip = GripOf(page, "HIGH3").ShouldNotBeNull();
        var gap = Lower(RowOf(page, 1));
        router.Handle(new InputEvent.MouseDown(grip.X + grip.Width / 2f, grip.Y + grip.Height / 2f)).ShouldBeTrue();
        page.View.Dragging.ShouldNotBeNull();
        router.Handle(new InputEvent.MouseMove(ListX, gap)).ShouldBeTrue();
        page.View.Drop.ShouldNotBeNull();

        router.Handle(new InputEvent.KeyDown(InputKey.Escape)).ShouldBeTrue();
        page.View.Dragging.ShouldBeNull();
        page.View.Drop.ShouldBeNull();
        page.Draw();
        page.Texts().Select(t => t.Text).ShouldContain(FlightsView<RgbaImage>.DragHint);
        page.Sent.ShouldBeEmpty();

        // The release of the cancelled button is swallowed: it sends nothing.
        router.Handle(new InputEvent.MouseUp(ListX, gap));
        page.Sent.ShouldBeEmpty();
        page.View.Dragging.ShouldBeNull();

        // Lifted again and let go outside the list sends nothing either.
        var capture = Lift(page, "HIGH3");
        capture.Move(At(ListX, gap));
        capture.Release(At(2f, 2f));
        page.Sent.ShouldBeEmpty();
        page.View.Dragging.ShouldBeNull();
    }

    [Fact]
    public void EscapeCallsOffAPlannedDragEvenWithTheForYouBarOverThePageAndTheReleaseAfterItSendsNothing()
    {
        using var renderer = new RgbaImageRenderer(1280, 900);
        var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
        var sent = new List<FlightAction>();
        chrome.Flights.Mode = FlightsViewMode.List;
        chrome.Flights.CanCommand = true;
        chrome.Flights.OnAction = a => { sent.Add(a); return Task.FromResult<string?>(null); };
        chrome.Play.ShowPlanned();
        chrome.Show(PilotPage.Flights);
        var screen = PlannedOrderTests.Screen();
        chrome.Notifications.State = BarStates.Over;
        var router = new InputRouter(chrome.Flights.Ui, new BackgroundTaskTracker(), () => { }) { Widgets = () => chrome.Widgets };
        // The window's order (Program.cs): the chrome first, then the router.
        bool Window(InputEvent evt) => chrome.HandleInput(evt) || router.Handle(evt);

        List<ClickableRegion> Regions()
        {
            chrome.Render(new SessionsScreen([], "test", FlightPlaceViewTests.Now), screen, null, null, null, new RectF32(0, 0, 1280, 900));
            var regions = new List<ClickableRegion>();
            chrome.Flights.CollectPaintedRegions(regions);
            return regions;
        }

        var painted = Regions();
        var grip = painted.First(r => r is { Result: HitResult.ButtonHit hit } && hit.Action.StartsWith("flights:drag:HIGH3|", StringComparison.Ordinal));
        var above = painted.First(r => r is { Result: HitResult.ListItemHit { ListId: "flights" } hit } && hit.Index == 1);
        var gap = Lower(above);
        Window(new InputEvent.MouseDown(grip.X + grip.Width / 2f, grip.Y + grip.Height / 2f)).ShouldBeTrue();
        chrome.Flights.Dragging.ShouldNotBeNull();
        Window(new InputEvent.MouseMove(ListX, gap)).ShouldBeTrue();
        chrome.Flights.Drop.ShouldNotBeNull();

        Window(new InputEvent.KeyDown(InputKey.Escape)).ShouldBeTrue();
        chrome.Flights.Dragging.ShouldBeNull();
        chrome.Flights.Drop.ShouldBeNull();
        chrome.Notifications.State.ShouldBe(BarStates.Over);
        sent.ShouldBeEmpty();

        // The release of the cancelled button is swallowed: it sends nothing.
        Window(new InputEvent.MouseUp(ListX, gap));
        sent.ShouldBeEmpty();

        // The first Escape was the drag's; a second one is the bar's, which collapses.
        Regions();
        Window(new InputEvent.KeyDown(InputKey.Escape)).ShouldBeTrue();
        chrome.Notifications.State.ShouldNotBe(BarStates.Over);
    }

    [Fact]
    public async Task ARefusalIsSaidTheRowStaysUntilANewSnapshotMovesItAndTheNodesOwnNodeGetsTheVerb()
    {
        using var page = PlannedOrderTests.Open(PlannedOrderTests.Screen(mark: (l, _) => l with { Node = Se1 }));
        page.View.OnAction = a => { page.Sent.Add(a); return Task.FromResult<string?>("HIGH3 is on hold"); };
        var answered = new TaskCompletionSource();
        page.View.Presses.Changed = () => answered.TrySetResult();
        var capture = Lift(page, "HIGH3");
        var y = Upper(RowOf(page, 1));
        capture.Move(At(ListX, y));
        answered = new TaskCompletionSource();
        capture.Release(At(ListX, y));
        await answered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        page.Sent.Single().Node.ShouldBe(Se1);
        var said = page.View.Said.ShouldNotBeNull();
        said.ShouldContain("refused");
        said.ShouldContain("HIGH3 is on hold");
        page.Draw();
        page.View.Shown.Select(l => l.Code).ShouldBe(Order);

        // The node's next read puts it first of High: only then does the row move.
        var moved = PlannedOrderTests.World().Select(f => f.Code == "HIGH3" ? f with { QueuePlace = new QueuePlace(IssuePriority.High, -1) { Given = true } } : f).ToArray();
        page.View.Render(PlannedOrderTests.Screen(moved), new RectF32(0, 0, page.Width, page.Height));
        page.View.Shown.Select(l => l.Code).ShouldBe(["URGENT1", "HIGH3", "HIGH1", "HIGH2", "MED1"]);
    }

    // URGENT1 (0) | HIGH2 (1) DOT390 (2, pulled up from Low) DOT392 (3)
    [Theory]
    [InlineData(1, "after", "HIGH2")]
    [InlineData(2, "before", "DOT392")]
    public void ADropBesideAPulledFlightNamesAFlightOfTheBandsOwnLevel(int rowAbove, string side, string neighbour)
    {
        using var page = PlannedOrderTests.Open(PlannedOrderTests.Screen(PlannedOrderTests.Pulled()));
        var capture = Lift(page, "URGENT1");
        var y = Lower(RowOf(page, rowAbove));
        capture.Move(At(ListX, y));
        capture.Release(At(ListX, y));
        page.Sent.Single().Args.ShouldBe(["high", side, neighbour]);
    }

    [Fact]
    public void ADropPastAFlightThatWaitsForItIsRefusedInWordsAndSendsNothing()
    {
        var screen = PlannedOrderTests.Screen([PlannedOrderTests.Planned("A", IssuePriority.High, 9, false), PlannedOrderTests.Planned("B", IssuePriority.High, 1, false) with { Connections = ["A"] }]);
        using var page = PlannedOrderTests.Open(screen);
        var capture = Lift(page, "A");
        var y = Lower(RowOf(page, 1));
        capture.Move(At(ListX, y));
        page.View.Drop.ShouldNotBeNull().Words.ShouldBe("Drop: refused, B waits for A, directly or through others, so A cannot go after B");
        page.Draw();
        page.Texts().Select(t => t.Text).ShouldContain("Drop: refused, B waits for A, directly or through others, so A cannot go after B");
        capture.Release(At(ListX, y));
        page.Sent.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NoGripUnderInPlayOrEverything(bool everything)
    {
        using var page = PlannedOrderTests.Open(PlannedOrderTests.Screen(), everything ? PlayChoice.Everything : PlayChoice.InPlay);
        GripOf(page, "HIGH3").ShouldBeNull();
        page.Regions().Count(r => r is { Result: HitResult.ButtonHit hit } && hit.Action.StartsWith("flights:drag:", StringComparison.Ordinal)).ShouldBe(0);
    }

    [Fact]
    public void NoGripWithAColumnSortInAReadOnlyWindowOrOnAStaleRowOrAWatchedNode()
    {
        using var sorted = PlannedOrderTests.Open(PlannedOrderTests.Screen());
        GripOf(sorted, "HIGH3").ShouldNotBeNull();
        sorted.View.Table.RestoreSort(new ListTable.SortState("Flight", Descending: false));
        GripOf(sorted, "HIGH3").ShouldBeNull();

        using var watching = PlannedOrderTests.Open(PlannedOrderTests.Screen(), command: false);
        GripOf(watching, "HIGH3").ShouldBeNull();

        using var stale = PlannedOrderTests.Open(PlannedOrderTests.Screen(mark: (l, _) => l.Code == "HIGH3" ? l with { Stale = "SE1 has not answered" } : l));
        GripOf(stale, "HIGH3").ShouldBeNull();
        GripOf(stale, "HIGH2").ShouldNotBeNull();

        using var watched = PlannedOrderTests.Open(PlannedOrderTests.Screen(mark: (l, _) => l with { Node = De1 }), canSteer: false);
        GripOf(watched, "HIGH3").ShouldBeNull();
    }

    [Fact]
    public void ThePointerNearTheListsEdgeScrollsItOnEachMoveAndOnlyThere()
    {
        var flights = Enumerable.Range(0, 60).Select(i => PlannedOrderTests.Planned("F" + i.ToString("00", System.Globalization.CultureInfo.InvariantCulture), IssuePriority.High, 100 - i, false)).ToArray();
        using var page = PlannedOrderTests.Open(PlannedOrderTests.Screen(flights), height: 700);
        var capture = Lift(page, "F00");
        var viewport = page.View.ListViewport;
        var start = page.View.ListOffset;
        capture.Move(At(ListX, viewport.Y + viewport.Height / 2f));
        page.View.ListOffset.ShouldBe(start);
        capture.Move(At(ListX, viewport.Y + viewport.Height - 4f));
        capture.Move(At(ListX, viewport.Y + viewport.Height - 4f));
        var down = page.View.ListOffset;
        down.ShouldBeGreaterThan(start);
        capture.Move(At(ListX, viewport.Y + 4f));
        page.View.ListOffset.ShouldBeLessThan(down);
    }

    [Fact]
    public void TheInsertionLineAndTheWordsHoldTheirContrastOnTheRowsTheyAreDrawnOverInLightAndDark()
    {
        foreach (var p in new[] { Palette.Standard, Palette.Night })
        {
            var ink = FlightsView<RgbaImage>.GapInk(p);
            foreach (var ground in new[] { p.Ground, p.RowAltBg, p.RowFocusBg, p.RowHoverBg, p.HeaderBg })
            {
                Contrast.Ratio(ink, ground).ShouldBeGreaterThanOrEqualTo(3.0);
            }
            Contrast.Ratio(FlightsView<RgbaImage>.BandInk(p), p.HeaderBg).ShouldBeGreaterThanOrEqualTo(4.5);
        }
    }

    private static string Folder(string leaf) =>
        Environment.GetEnvironmentVariable("PILOT_TEST_CAPTURE") is { Length: > 0 } capture ? Directory.CreateDirectory(capture).FullName
        : Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS") is { Length: > 0 } artifacts ? Directory.CreateDirectory(Path.Combine(artifacts, leaf)).FullName
        : PlannedOrderTests.CaptureFolder.Value;

    [Theory]
    [InlineData(760, false)]
    [InlineData(760, true)]
    [InlineData(1280, false)]
    [InlineData(1280, true)]
    public void MidDragDrawsWithNoTextOverTextAndIsCaptured(int width, bool night)
    {
        using var page = PlannedOrderTests.Open(PlannedOrderTests.Screen(), width: width, night: night);
        var capture = Lift(page, "HIGH3");
        capture.Move(At(ListX, Lower(RowOf(page, 1))));
        page.Draw();
        TextOverlap.Faults(page.Arranged()).Select(f => f.Line).ShouldBeEmpty($"at {width} wide");
        page.Texts().Select(t => t.Text).ShouldContain("Drop: High, after HIGH1");

        var path = Path.Combine(Folder("planned-drag"), $"planned-drag-{width}-{(night ? "dark" : "light")}.png");
        File.WriteAllBytes(path, PngWriter.Encode(page.Renderer.Surface.Pixels, width, 900));
        TestContext.Current.SendDiagnosticMessage("capture: " + path);
    }

    [Fact]
    public void FrameTimeWithSixtyPlannedRowsDuringADragIsRecorded()
    {
        var flights = Enumerable.Range(0, 60).Select(i => PlannedOrderTests.Planned("F" + i.ToString("00", System.Globalization.CultureInfo.InvariantCulture),
            i < 20 ? IssuePriority.High : i < 40 ? IssuePriority.Medium : null, 100 - i, false)).ToArray();
        using var page = PlannedOrderTests.Open(PlannedOrderTests.Screen(flights), height: 900);
        var capture = Lift(page, "F05");
        const int frames = 30;
        var watch = Stopwatch.StartNew();
        for (var i = 0; i < frames; i++)
        {
            var row = RowOf(page, 3 + i % 8);
            capture.Move(At(ListX, i % 2 == 0 ? Upper(row) : Lower(row)));
            page.Draw();
        }
        watch.Stop();
        var perFrame = watch.Elapsed.TotalMilliseconds / frames;
        var line = $"planned drag, 60 rows: {perFrame:F1} ms per move and frame over {frames} frames";
        TestContext.Current.SendDiagnosticMessage(line);
        File.WriteAllText(Path.Combine(Folder("planned-drag"), "frame-time.txt"), line);
        // Loose: a CPU render on a loaded machine; the number is what is recorded.
        perFrame.ShouldBeLessThan(500d);
    }

    [Fact]
    public void APulledFlightDroppedInTheBandItStandsInIsRefusedAsItsMenuRefusesIt()
    {
        // URGENT1 (0) | HIGH2 (1) DOT390 (2, Low, pulled by DOT392) DOT392 (3)
        using var page = PlannedOrderTests.Open(PlannedOrderTests.Screen(PlannedOrderTests.Pulled()));
        var capture = Lift(page, "DOT390");

        capture.Move(At(ListX, Upper(RowOf(page, 1))));
        page.View.Drop.ShouldNotBeNull().Words.ShouldBe("Drop: refused, DOT390 goes at High because DOT392 waits for it; a move here would set its priority");
        capture.Release(At(ListX, Upper(RowOf(page, 1))));
        page.Sent.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(760, false)]
    [InlineData(760, true)]
    [InlineData(1280, false)]
    [InlineData(2000, false)]
    public void ALongRefusalDrawsWholeWithNoTextOverTextAndIsCaptured(int width, bool night)
    {
        const string words = "Drop: refused, DOT390 goes at High because DOT392 waits for it; a move here would set its priority";
        using var page = PlannedOrderTests.Open(PlannedOrderTests.Screen(PlannedOrderTests.Pulled()), width: width, night: night);
        var capture = Lift(page, "DOT390");
        capture.Move(At(ListX, Upper(RowOf(page, 1))));
        page.Draw();
        TextOverlap.Faults(page.Arranged()).Select(f => f.Line).ShouldBeEmpty($"at {width} wide");
        page.View.Drop.ShouldNotBeNull().Words.ShouldBe(words);

        var path = Path.Combine(Folder("planned-drag"), $"planned-drag-refused-{width}-{(night ? "dark" : "light")}.png");
        File.WriteAllBytes(path, PngWriter.Encode(page.Renderer.Surface.Pixels, width, 900));
        TestContext.Current.SendDiagnosticMessage("capture: " + path);
    }

    [Fact]
    public void ADropBeforeAFlightThatAnotherHoldsAheadIsRefused()
    {
        // N is brought forward by W, which has the first place: N W A.
        using var page = PlannedOrderTests.Open(PlannedOrderTests.Screen(
        [
            PlannedOrderTests.Planned("N", IssuePriority.High, 9, queues: false),
            PlannedOrderTests.Planned("W", IssuePriority.High, 5, queues: false, place: 0) with { Connections = ["N"] },
            PlannedOrderTests.Planned("A", IssuePriority.High, 1, queues: false),
        ]));
        var capture = Lift(page, "A");

        capture.Move(At(ListX, Upper(RowOf(page, 0))));

        page.View.Drop.ShouldNotBeNull().Words.ShouldBe("Drop: refused, N goes earlier than its place, as W waits for it, so A cannot go before N");
    }

    [Fact]
    public void ADropInABandWithNoFlightOfItsNodeIsRefusedWhenAFlightItWaitsForWouldGoAheadOfItThere()
    {
        // DE1's URGENT1 (0) | SE1's Z (1) F (2, waits for Z)
        using var page = PlannedOrderTests.Open(PlannedOrderTests.Screen(
        [
            PlannedOrderTests.Planned("URGENT1", IssuePriority.Urgent, 4, queues: false),
            PlannedOrderTests.Planned("Z", IssuePriority.High, 9, queues: false),
            PlannedOrderTests.Planned("F", IssuePriority.High, 1, queues: false) with { Connections = ["Z"] },
        ], (l, _) => l with { Node = l.Code == "URGENT1" ? De1 : Se1 }));
        var capture = Lift(page, "F");
        var y = Lower(RowOf(page, 0));

        capture.Move(At(ListX, y));
        page.View.Drop.ShouldNotBeNull().Words.ShouldBe("Drop: refused, F waits for Z, directly or through others, so F cannot go first");
        capture.Release(At(ListX, y));
        page.Sent.ShouldBeEmpty();

        // Z waits for nothing: it is taken, at the level alone.
        capture = Lift(page, "Z");
        capture.Move(At(ListX, y));
        capture.Release(At(ListX, y));
        page.Sent.Single().Args.ShouldBe(["urgent"]);
    }

    // SE1's URGENT1 (0) | SE1's P (1) | DE1's F (2), which waits for P. DE1 has no other flight, so a drop of F names none.
    [Theory]
    [InlineData("lower:0", "urgent")]
    [InlineData("upper:1", "high")]
    [InlineData("lower:1", "high")]
    public void ADropInABandWithNoFlightOfItsNodeIsTakenWhenTheFlightItWaitsForIsAnotherNodes(string gap, string level)
    {
        using var page = PlannedOrderTests.Open(PlannedOrderTests.Screen(
        [
            PlannedOrderTests.Planned("URGENT1", IssuePriority.Urgent, 4, queues: false),
            PlannedOrderTests.Planned("P", IssuePriority.High, 9, queues: false),
            PlannedOrderTests.Planned("F", IssuePriority.Medium, 1, queues: false) with { PeerConnections = [new PeerConnection { Node = "SE1", Code = "P", Since = Live.At }] },
        ], (l, _) => l with { Node = l.Code == "F" ? De1 : Se1 }));
        page.View.Shown.Select(l => l.Code).ShouldBe(["URGENT1", "P", "F"]);
        var row = RowOf(page, int.Parse(gap.Split(':')[1], System.Globalization.CultureInfo.InvariantCulture));
        var y = gap.StartsWith("upper", StringComparison.Ordinal) ? Upper(row) : Lower(row);
        var capture = Lift(page, "F");

        capture.Move(At(ListX, y));
        page.View.Drop.ShouldNotBeNull().Refused.ShouldBeNull();
        capture.Release(At(ListX, y));

        // DE1 holds nothing of P, which waits for none of its flights, so it takes the call (FlightOrderTests has the node's side).
        var sent = page.Sent.Single();
        sent.Node.ShouldBe(De1);
        sent.Args.ShouldBe([level]);
    }

    [Fact]
    public void ADropAheadOfAnotherNodesFlightThatItsNodeHoldsIsRefusedAsTheNodeRefusesIt()
    {
        // DE1's B (0, Low, brought forward by P) SE1's P (1) | DE1's F (2), which waits for P: P waits for DE1's B, so DE1 holds it.
        using var page = PlannedOrderTests.Open(PlannedOrderTests.Screen(
        [
            PlannedOrderTests.Planned("P", IssuePriority.High, 9, queues: false) with { PeerConnections = [new PeerConnection { Node = "DE1", Code = "B", Since = Live.At }] },
            PlannedOrderTests.Planned("F", IssuePriority.Medium, 1, queues: false) with { PeerConnections = [new PeerConnection { Node = "SE1", Code = "P", Since = Live.At }] },
            PlannedOrderTests.Planned("B", IssuePriority.Low, 5, queues: false),
        ], (l, _) => l with { Node = l.Code == "P" ? Se1 : De1 }));
        page.View.Shown.Select(l => l.Code).ShouldBe(["B", "P", "F"]);
        var capture = Lift(page, "F");

        capture.Move(At(ListX, Lower(RowOf(page, 1))));

        page.View.Drop.ShouldNotBeNull().Words.ShouldBe("Drop: refused, F waits for B, directly or through others, so F cannot go first");
        capture.Release(At(ListX, Lower(RowOf(page, 1))));
        page.Sent.ShouldBeEmpty();
    }

    // HIGHA (0) | MED1 (1) | DONE1 (2), landed and kept in Planned by a jump to its page.
    private static PlannedOrderTests.Page WithLandedKept(IssuePriority level)
    {
        var page = PlannedOrderTests.Open(PlannedOrderTests.Screen(
        [
            PlannedOrderTests.Planned("HIGHA", IssuePriority.High, 9, queues: false),
            PlannedOrderTests.Planned("MED1", IssuePriority.Medium, 5, queues: false),
            PlannedOrderTests.Planned("DONE1", level, 7, queues: false) with { State = FlightState.Landed, LandedAt = Live.At },
        ]));
        page.View.OpenDetail("DONE1");
        page.View.CloseDetail();
        page.Draw();
        page.View.Shown.Select(l => l.Code).ShouldBe(["HIGHA", "MED1", "DONE1"]);
        return page;
    }

    [Theory]
    [InlineData(IssuePriority.High)]
    [InlineData(IssuePriority.Medium)]
    public void ALandedRowKeptByAJumpHasNoGripAndNoMoveAndIsNoNeighbourInAMenu(IssuePriority level)
    {
        using var page = WithLandedKept(level);
        GripOf(page, "DONE1").ShouldBeNull();
        GripOf(page, "MED1").ShouldNotBeNull();

        DropdownItem<string>[] Moves(int index)
        {
            page.View.OpenMenu(page.View.Shown[index], index, new PointerPress(100f, 100f, MouseButton.Right, InputModifier.None, 1));
            return [.. page.View.MenuItems.Where(i => i.Label is FlightAction.MoveUp or FlightAction.MoveDown)];
        }
        Moves(2).ShouldBeEmpty();
        // MED1 is alone among the waiting flights of its band, whatever the landed row under it says.
        var moves = Moves(1);
        moves.Length.ShouldBe(2);
        moves.ShouldAllBe(i => !i.IsEnabled && i.Tooltip != null && i.Tooltip.Contains("of its node's flights at Medium"));
    }

    [Theory]
    [InlineData(IssuePriority.High, "MED1", "high", "HIGHA")]
    [InlineData(IssuePriority.Medium, "HIGHA", "medium", "MED1")]
    public void ADropBesideALandedRowKeptByAJumpNamesAWaitingFlight(IssuePriority landedAt, string dragged, string level, string neighbour)
    {
        using var page = WithLandedKept(landedAt);
        foreach (var lower in new[] { false, true })
        {
            page.Sent.Clear();
            var capture = Lift(page, dragged);
            var y = lower ? Lower(RowOf(page, 2)) : Upper(RowOf(page, 2));
            capture.Move(At(ListX, y));
            capture.Release(At(ListX, y));
            page.Sent.Single().Args.ShouldBe([level, "after", neighbour]);
        }
    }
}
