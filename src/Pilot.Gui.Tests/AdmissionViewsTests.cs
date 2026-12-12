using System.Diagnostics;
using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Commands;
using Pilot.Contracts;
using Pilot.Ui;
using SharpAstro.Png;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// The queue and the Opus count where the person looks (PIL437): <c>pilot status</c> says <c>Opus n/cap</c> and each queued flight with its
/// why, the Flights row and the flight's page carry the queued reason and a priority mark, and Home says the count and links the queue.
/// Rendered at a narrow and a wide size with long content (captures), with no text over text, the colours held to the contrast floor on the
/// palette, and the time of a frame measured with many flights queued.
/// </summary>
public sealed class AdmissionViewsTests
{
    private const string LongWhy = "waiting for an Opus slot: 3 of 3 flying: pil437 admission-views worker, pil461 chat-say-close worker, pil501 fix-waits reviewer on LE1; peers not counted: SE1 did not answer within 3 s";

    private static readonly DateTimeOffset Now = Live.At.AddHours(2);

    private static FlightRow Flight(int i, string? queued = null, bool priority = false) => new()
    {
        Code = $"PIL{900 + i}", Repo = "pilot", RepoPath = "/r/pilot", Issue = 900 + i,
        Title = $"Flight {i}: admission decides whether a worker may start, and says why it waits when it may not",
        Branch = $"flight/pil{900 + i}", Worktree = $"/w/pil{900 + i}", Base = "origin/main", State = FlightState.Flying,
        CreatedAt = Live.At.AddMinutes(i), Queued = queued, GitHubLabel = priority ? "pilot: priority" : null,
    };

    private static LegRow Leg(string flight, string? queued = null, LegState state = LegState.Planned) => new()
    {
        Flight = flight, Name = "admission-views", Order = 1, Goal = "g", DoneWhen = "d", State = state, Queued = queued,
    };

    private static AdmissionRow Admission(string? peers = null, params string[] priority) => new()
    {
        OpusCount = 3, OpusCap = 3, OneFlightPerRepo = true, Counted = ["pil437 worker", "pil461 worker", "pil501 reviewer on LE1"],
        Priority = priority, PeersNotCounted = peers,
    };

    private static SnapshotEvent Snapshot(FlightRow[] flights, LegRow[] legs, AdmissionRow? admission) => new()
    {
        Seq = 1, At = Now, Stream = "s", Sessions = [], Notes = [], Flights = flights, Legs = legs, Admission = admission,
    };

    /// <summary>A node with <paramref name="queued"/> flights waiting on top of two flying, the first of them a priority one.</summary>
    private static (FlightRow[] Flights, LegRow[] Legs, AdmissionRow Admission) Queue(int queued, bool longWhy = true, bool newestPriority = false)
    {
        var flights = new List<FlightRow> { Flight(0, priority: true), Flight(1) };
        var legs = new List<LegRow>();
        for (var i = 0; i < queued; i++)
        {
            var flight = Flight(i + 2, priority: i == 0 || newestPriority && i == queued - 1);
            flights.Add(flight);
            legs.Add(Leg(flight.Code, longWhy ? LongWhy : "waiting for an Opus slot: 3 of 3 flying"));
        }
        return ([.. flights], [.. legs], Admission(longWhy ? "peers not counted: LE1 unreachable" : null, newestPriority ? ["PIL900", "PIL902", $"PIL{900 + queued + 1}"] : ["PIL900", "PIL902"]));
    }

    [Fact]
    public void StatusPrintsTheOpusLineAndEachQueuedFlightWithItsWhy()
    {
        var (flights, legs, admission) = Queue(2);
        var text = PilotCommand.Status(Snapshot(flights, legs, admission)).Replace("\r\n", "\n");

        text.ShouldContain("Opus 3/3, peers not counted: pil437 worker, pil461 worker, pil501 reviewer on LE1; one flight per repo");
        text.ShouldContain($"queued (2): {LongWhy}");
        text.ShouldContain($"\n  PIL902 [priority]  {flights[2].Title}\n");
        text.ShouldContain($"\n  PIL903  {flights[3].Title}\n");
        PilotCommand.AdmissionLines(Snapshot(flights, legs, admission)).Count(l => l.Contains(LongWhy)).ShouldBe(1, "the reason is said once");
        text.IndexOf("[priority]", StringComparison.Ordinal).ShouldBeLessThan(text.IndexOf("PIL903  ", StringComparison.Ordinal), "the priority flight is first in the queue");
    }

    [Fact]
    public void NineFlightsOnTwoReasonsPrintTwoGroupLinesEachReasonOnceWithTheFlightsUnderIt()
    {
        const string A = "held, at the latest until 10:50: the 5-hour window is 71 % spent (the limit is 100 %)";
        const string B = "held, at the latest until 10:50: the 5-hour window is 98 % spent (the limit is 100 %)";
        var flights = new List<FlightRow>();
        var legs = new List<LegRow>();
        for (var i = 0; i < 9; i++)
        {
            var f = Flight(i);
            flights.Add(f);
            legs.Add(Leg(f.Code, i < 5 ? A : B));
        }
        var lines = PilotCommand.AdmissionLines(Snapshot([.. flights], [.. legs], null)).ToArray();

        lines.Count(l => l.StartsWith("queued (")).ShouldBe(2);
        lines.ShouldContain($"queued (5): {A}");
        lines.ShouldContain($"queued (4): {B}");
        lines.Count(l => l.Contains("(the limit is 100 %)")).ShouldBe(2);
        lines.Select(l => l.Trim().Split(' ')[0]).Where(c => c.StartsWith("PIL9")).ShouldBe(["PIL900", "PIL901", "PIL902", "PIL903", "PIL904", "PIL905", "PIL906", "PIL907", "PIL908"]);
        var markdown = StatusMarkdown.Build(Snapshot([.. flights], [.. legs], null));
        markdown.ShouldContain($"**queued (5)** ");
        markdown.ShouldContain("\n  - PIL900 ");
    }

    [Fact]
    public void StatusSaysNothingOfTheOpusCountFromANodeThatSaidNone()
    {
        var text = PilotCommand.Status(Snapshot([Flight(0)], [], null));

        text.ShouldNotContain("Opus");
        text.ShouldNotContain("queued  ");
    }

    [Fact]
    public void StatusWithNoCapSaysSoAndWithPeersReadSaysNothingOfThem()
    {
        var text = PilotCommand.Status(Snapshot([Flight(0)], [], new AdmissionRow { OpusCount = 1, OpusCap = 0 }));

        text.ShouldContain("Opus 1 (no cap)");
        text.ShouldNotContain("peers not counted");
    }

    [Fact]
    public void TheMarkdownStatusSaysTheCountAndTheQueueToo()
    {
        var (flights, legs, admission) = Queue(1);
        var text = StatusMarkdown.Build(Snapshot(flights, legs, admission));

        text.ShouldContain("**Opus 3/3, peers not counted**");
        text.ShouldContain("**queued** PIL902 (priority)");
        text.ShouldContain("waiting for an Opus slot");
    }

    [Fact]
    public void ALegsWaitIsTheFlightsQueuedReasonAndItsOwnWaitComesFirst()
    {
        var flight = Flight(0);
        var legs = new[] { Leg(flight.Code, "second", LegState.Planned) with { Order = 2 }, Leg(flight.Code, "first") };
        QueuedFlight.Of([flight], legs, null).Single().Why.ShouldBe("first");
        QueuedFlight.Of([flight with { Queued = "its own" }], legs, null).Single().Why.ShouldBe("its own");
        QueuedFlight.Of([flight], [Leg(flight.Code, "flying now", LegState.Flying)], null).ShouldBeEmpty();
        QueuedFlight.Of([flight with { State = FlightState.Landed, Queued = "x" }], [], null).ShouldBeEmpty();
    }

    [Fact]
    public void TheFlightsRowAndPageSayWhyItWaitsAndMarkAPriorityFlight()
    {
        var (flights, legs, admission) = Queue(2);
        var lines = FlightLine.Build(flights, [], Now, legs, admission);

        var waiting = lines.Single(l => l.Code == "PIL903");
        waiting.Queued.ShouldBe(LongWhy);
        waiting.StateDetail.ShouldBe("queued: " + LongWhy);
        waiting.PriorityMark.ShouldBeNull();
        waiting.ToDumpLine().ShouldContain("queued: waiting for an Opus slot");

        var priority = lines.Single(l => l.Code == "PIL902");
        priority.PriorityMark.ShouldBe(FlightMarks.PriorityMark);
        // The mark comes from the node's set and from the PR's own label, so either says it.
        lines.Single(l => l.Code == "PIL900").PriorityMark.ShouldBe(FlightMarks.PriorityMark);
        lines.Single(l => l.Code == "PIL901").PriorityMark.ShouldBeNull();
        FlightMarks.IsPriority(Flight(7), Admission(null, "PIL907")).ShouldBeTrue();
    }

    [Fact]
    public void HomeSaysTheCountAndListsTheQueueWithPriorityFirst()
    {
        var (flights, legs, admission) = Queue(3);
        var screen = Screens(flights, legs, admission);
        var home = new HomeScreen(screen, new SessionsScreen([], "t", Now), new JobsScreen([], "t", Now), CardsScreen.Empty);

        home.OpusLine.ShouldBe("Opus 3/3, peers not counted");
        home.QueueLines.Select(q => q.Line.Code).ShouldBe(["PIL902", "PIL903", "PIL904"]);
        home.QueueLines[0].Line.PriorityMark.ShouldNotBeNull();
        new HomeScreen(Screens([Flight(0)], [], null), new SessionsScreen([], "t", Now), new JobsScreen([], "t", Now), CardsScreen.Empty).OpusLine.ShouldBeNull();
    }

    /// <summary>An away peer is said once in the Opus line's hover text, after the line, and the line itself stays as it was (PIL1312).</summary>
    [Fact]
    public void TheOpusTooltipCarriesEachAwayPeerOnALineOfItsOwn()
    {
        const string away = "LE1 away since 2026-11-23 14:02 UTC: skipped until it answers";
        var (flights, legs, _) = Queue(2);
        var admission = Admission() with { PeersAway = [away] };
        var home = new HomeScreen(Screens(flights, legs, admission), new SessionsScreen([], "t", Now), new JobsScreen([], "t", Now), CardsScreen.Empty);

        home.OpusLine.ShouldBe("Opus 3/3");
        home.OpusTooltip.ShouldBe($"Opus 3/3\n{away}");
        new HomeScreen(Screens(flights, legs, Admission()), new SessionsScreen([], "t", Now), new JobsScreen([], "t", Now), CardsScreen.Empty).OpusTooltip.ShouldBe("Opus 3/3");

        // The drawn Opus line carries it on hover.
        using var renderer = new RgbaImageRenderer(1, 1);
        var view = new HomeView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath };
        var arranged = Layout.Engine.Arrange(view.Tree(home), new Rect<float>(0, 0, 1600, 2000), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f));
        arranged.Select(a => a.Node.Tooltip).OfType<string>().ShouldContain($"Opus 3/3\n{away}");
    }

    private static FlightsScreen Screens(FlightRow[] flights, LegRow[] legs, AdmissionRow? admission) =>
        new(FlightLine.Build(flights, [], Now, legs, admission), "test", Now) { Admission = admission };

    [Fact]
    public void TheMarksAndTheQueuedWordsKeepTheContrastFloorOnEveryBackgroundTheyAreDrawnOn()
    {
        foreach (var (paletteName, palette) in new[] { ("Standard", Palette.Standard), ("Night", Palette.Night) })
        {
            // Every colour the new text is drawn in: the priority mark on a row, card, page and Home (Held); the queued reason on a row
            // and Home (Body); the queued state word on a row, card and page (Held, as StateColor gives a queued flight).
            // Standard holds WCAG's 4.5. Night is dim reds on black, where no red reads at 4.5 on a lit row (the palette's own notes say so):
            // Held, the brightest ink it has for words, holds 3:1 everywhere, and Body (the colour of every other word on a night row)
            // is held to its own floor of 2:1, so the queued words are never harder to read than the row's other words.
            foreach (var (name, fg, floor) in new[] { ("Held", palette.Held, night(3.0)), ("Body", palette.Body, night(2.0)) })
            {
                foreach (var (bgName, bg) in new[] { ("Well", palette.Well), ("Ground", palette.Ground), ("PanelBg", palette.PanelBg), ("RowHoverBg", palette.RowHoverBg), ("RowFocusBg", palette.RowFocusBg), ("RowAltBg", palette.RowAltBg) })
                {
                    Contrast(fg, bg).ShouldBeGreaterThanOrEqualTo(floor, $"{paletteName}: {name} on {bgName}");
                }
            }

            double night(double floor) => paletteName == "Night" ? floor : 4.5;
        }
    }

    // WCAG 2.x relative luminance and contrast ratio.
    private static double Luminance(RGBAColor32 c)
    {
        static double Linear(byte v)
        {
            var s = v / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Linear(c.Red) + 0.7152 * Linear(c.Green) + 0.0722 * Linear(c.Blue);
    }

    private static double Contrast(RGBAColor32 a, RGBAColor32 b)
    {
        var (hi, lo) = (Math.Max(Luminance(a), Luminance(b)), Math.Min(Luminance(a), Luminance(b)));
        return (hi + 0.05) / (lo + 0.05);
    }

    [Theory]
    [InlineData("home")]
    [InlineData("flights table")]
    [InlineData("flights canvas")]
    [InlineData("flight page")]
    public async Task TheQueueIsInThePageDataTheOverlapCheckRunsOverAtNarrowAndWideSizes(string page)
    {
        var data = PageData.For("long");
        data.Flights.Admission.ShouldNotBeNull();
        data.Flights.Lines.ShouldContain(l => l.Queued != null && l.Queued.Length > 100);
        data.Flights.Lines.ShouldContain(l => l.PriorityMark != null);
        foreach (var width in new[] { 700, 1900 })
        {
            var faults = await PageTextOverlapTests.FaultsOf(page, "long", width, 1f);
            faults.Select(f => f.Line).ShouldBeEmpty($"{page} at {width}");
        }
    }

    [Fact]
    public void EachChangedPageIsCapturedAtANarrowAndAWideSizeWithLongContent()
    {
        // The newest flight is a priority one too, so a mark is on the first row of the list capture and first card of the grid capture (the canvas draws the map, not cards).
        var (flights, legs, admission) = Queue(8, newestPriority: true);
        var screen = Screens(flights, legs, admission);
        // Where the captures go (docs/captures, for the PR) when a person asks for them; else a folder that goes with the test.
        var given = Environment.GetEnvironmentVariable("PILOT_ADMISSION_CAPTURES");
        var folder = given is { Length: > 0 } ? Directory.CreateDirectory(given) : Directory.CreateTempSubdirectory("pilot-admission-");
        try
        {
            foreach (var (size, width, height) in new[] { ("narrow", 760, 640), ("wide", 1600, 900) })
            {
                foreach (var (label, page, mode, open) in new (string, PilotPage, FlightsViewMode, string?)[]
                {
                    ("home", PilotPage.Home, FlightsViewMode.Canvas, null),
                    ("flights-list", PilotPage.Flights, FlightsViewMode.List, null),
                    ("flights-grid", PilotPage.Flights, FlightsViewMode.Grid, null),
                    ("flights-canvas", PilotPage.Flights, FlightsViewMode.Canvas, null),
                    ("flight-page", PilotPage.Flights, FlightsViewMode.Canvas, "PIL902"),
                })
                {
                    using var renderer = new RgbaImageRenderer((uint)width, (uint)height);
                    var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
                    chrome.Play.ShowEverything();
                    chrome.Flights.CanCommand = true;
                    chrome.Flights.Mode = mode;
                    chrome.Show(page);
                    if (open is not null)
                    {
                        chrome.Flights.OpenDetail(open);
                    }
                    chrome.Render(new SessionsScreen([], "test", Now), screen, CardsScreen.Empty, new JobsScreen([], "test", Now), null, null, new RectF32(0, 0, width, height));
                    var png = Path.Combine(folder.FullName, $"admission-{label}-{size}.png");
                    File.WriteAllBytes(png, PngWriter.Encode(renderer.Surface.Pixels, width, height));
                    File.ReadAllBytes(png).Take(4).ShouldBe(new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G' });
                }
            }
        }
        finally
        {
            if (given is not { Length: > 0 })
            {
                folder.Delete(recursive: true);
            }
        }
    }

    private static FlightRow Leveled(int i, IssuePriority? level, string? queued = "waiting for an Opus slot") =>
        Flight(i, queued) with { HasPriorityField = true, IssuePriority = level };

    [Fact]
    public void ARowSaysItsLevelAndOnlyUrgentAndHighAreAPriorityFlight()
    {
        var lines = FlightLine.Build([Leveled(1, IssuePriority.Urgent), Leveled(2, IssuePriority.High), Leveled(3, IssuePriority.Medium), Leveled(4, IssuePriority.Low), Leveled(5, null)], [], Now, [], null);

        lines.Single(l => l.Code == "PIL901").LevelMark.ShouldBe("urgent");
        lines.Single(l => l.Code == "PIL902").LevelMark.ShouldBe("high");
        lines.Single(l => l.Code == "PIL903").LevelMark.ShouldBe("medium");
        lines.Single(l => l.Code == "PIL904").LevelMark.ShouldBe("low");
        lines.Single(l => l.Code == "PIL905").ShouldSatisfyAllConditions(l => l.LevelMark.ShouldBeNull(), l => l.ShownPriority.ShouldBeNull());
        lines.Where(l => l.PriorityMark is not null).Select(l => l.Code).Order().ShouldBe(["PIL901", "PIL902"]);
        lines.Single(l => l.Code == "PIL903").ShownPriority.ShouldBe("medium");
    }

    [Fact]
    public void TheQueueGoesUrgentHighMediumUnsetLowInPilotStatusAndOnHome()
    {
        FlightRow[] flights = [Leveled(1, IssuePriority.Low), Leveled(2, null), Leveled(3, IssuePriority.Medium), Leveled(4, IssuePriority.High), Leveled(5, IssuePriority.Urgent)];
        var queue = QueuedFlight.Of(flights, [], null);
        queue.Select(q => q.Code).ShouldBe(["PIL905", "PIL904", "PIL903", "PIL902", "PIL901"]);

        var snapshot = Snapshot(flights, [], null);
        var status = string.Join('\n', PilotCommand.AdmissionLines(snapshot));
        status.ShouldContain("PIL905 [urgent]");
        status.ShouldContain("PIL903 [medium]");
        status.ShouldContain("PIL901 [low]");
        status.IndexOf("PIL905", StringComparison.Ordinal).ShouldBeLessThan(status.IndexOf("PIL904", StringComparison.Ordinal));
        status.IndexOf("PIL902", StringComparison.Ordinal).ShouldBeLessThan(status.IndexOf("PIL901", StringComparison.Ordinal));

        var home = new HomeScreen(Screens(flights, [], null), new SessionsScreen([], "t", Now), new JobsScreen([], "t", Now), CardsScreen.Empty);
        home.QueueLines.Select(q => q.Line.Code).ShouldBe(["PIL905", "PIL904", "PIL903", "PIL902", "PIL901"]);
    }

    [Fact]
    public void PilotStatusSaysWhichIdleSessionsWaitingOnAPersonAreNotCounted()
    {
        var admission = new AdmissionRow { OpusCount = 1, OpusCap = 3, WaitingOnPerson = ["TIA1991 worker (idle, card c12 open)", "TIA7 planner (idle, card c3 open)", "TIA8 worker (idle, job j9 running)"] };
        var lines = PilotCommand.AdmissionLines(Snapshot([], [], admission)).ToArray();
        lines.ShouldContain("not counted: 3 idle, waiting on a person or a job: TIA1991 worker (idle, card c12 open), TIA7 planner (idle, card c3 open), TIA8 worker (idle, job j9 running)");
        PilotCommand.AdmissionLines(Snapshot([], [], new AdmissionRow { OpusCount = 1, OpusCap = 3 })).ShouldNotContain(l => l.StartsWith("not counted"));
    }

    [Fact]
    public void TheFlightPageOffersOnePriorityPillWithFiveChoicesOnlyWhereTheRepoHasTheField()
    {
        var withField = FlightLine.Build([Leveled(1, IssuePriority.High, null)], [], Now, [], null).Single();
        // No per-level buttons any more: the page draws the shared PriorityPicker from these choices, the current one lit and marked.
        FlightAction.For(withField).ShouldNotContain(a => a.Verb == Verbs.FlightPriority);
        var choices = FlightAction.PriorityChoices(withField);
        choices.Select(c => c.Action.Args[0]).ShouldBe(["urgent", "high", "medium", "low", "none"]);
        choices.Select(c => c.Action.Key).Distinct().Count().ShouldBe(5);

        var without = FlightLine.Build([Flight(2, null)], [], Now, [], null).Single();
        FlightAction.For(without).ShouldNotContain(a => a.Verb == Verbs.FlightPriority);
        FlightAction.PriorityChoices(without).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("flights table")]
    [InlineData("flight page")]
    [InlineData("home")]
    public async Task ALevelOnARowTheQueueAndThePageDrawsWithoutTextOverText(string page)
    {
        var data = PageData.For("long");
        data.Flights.Lines.ShouldContain(l => l.LevelMark == "medium");
        data.Flights.Lines.ShouldContain(l => l.LevelMark == "low");
        foreach (var width in new[] { 700, 1900 })
        {
            var faults = await PageTextOverlapTests.FaultsOf(page, "long", width, 1f);
            faults.Select(f => f.Line).ShouldBeEmpty($"{page} at {width}");
        }
    }

    /// <summary>The longest a frame of a page with many flights queued takes to lay out and draw (the best of the frames), in milliseconds.</summary>
    private const double FrameBudgetMs = 250;

    [Theory]
    [InlineData("home")]
    [InlineData("list")]
    [InlineData("canvas")]
    public void AFrameWithFiftyFlightsQueuedIsWithinTheBudgetAndNoSlowerThanOneWithNoneQueued(string which)
    {
        var (page, mode) = which switch { "home" => (PilotPage.Home, FlightsViewMode.Canvas), "list" => (PilotPage.Flights, FlightsViewMode.List), _ => (PilotPage.Flights, FlightsViewMode.Canvas) };
        var (flights, legs, admission) = Queue(60);
        var queued = Screens(flights, legs, admission);
        var none = Screens([.. flights.Select(f => f with { Queued = null })], [], null);

        var (withQueue, without) = BestFrameMsOf(page, mode, queued, none);
        TestContext.Current.SendDiagnosticMessage($"{which}: 60 queued {withQueue:F1} ms, none queued {without:F1} ms");

        withQueue.ShouldBeLessThan(FrameBudgetMs);
        // The queue costs a row of text and a mark a flight, not a new order of work: well inside twice the page without it.
        withQueue.ShouldBeLessThan(without * 2 + 30);
    }

    /// <summary>
    /// The best frame of each of two screens, measured so that neither is advantaged by going first (#1273: the queued list frame read 52 ms
    /// against 6.5 ms for none queued on CI, where measured in the other order it matched). Both chromes are built and each is warmed with
    /// enough frames that tiered JIT and the first GCs settle; the timed frames then alternate A, B, A, B, so a slow moment of the machine
    /// lands on both, and each screen keeps its best.
    /// </summary>
    private static (double A, double B) BestFrameMsOf(PilotPage page, FlightsViewMode mode, FlightsScreen a, FlightsScreen b)
    {
        using var rendererA = new RgbaImageRenderer(1600, 900);
        using var rendererB = new RgbaImageRenderer(1600, 900);
        var frameA = FrameOf(rendererA, page, mode, a);
        var frameB = FrameOf(rendererB, page, mode, b);
        // Tier-0 code is promoted after 30 calls plus a background delay, so a handful of frames leave the first screen timed on slow code.
        for (var i = 0; i < 40; i++)
        {
            frameA();
            frameB();
        }
        double bestA = double.MaxValue, bestB = double.MaxValue;
        // The best frame, not the median: a loaded machine (other flights build and test beside this one) only ever adds to a frame's
        // time, so the fastest of several is the page's own cost.
        for (var i = 0; i < 15; i++)
        {
            var watch = Stopwatch.StartNew();
            frameA();
            bestA = Math.Min(bestA, watch.Elapsed.TotalMilliseconds);
            watch.Restart();
            frameB();
            bestB = Math.Min(bestB, watch.Elapsed.TotalMilliseconds);
        }
        return (bestA, bestB);
    }

    private static Action FrameOf(RgbaImageRenderer renderer, PilotPage page, FlightsViewMode mode, FlightsScreen screen)
    {
        var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
        chrome.Play.ShowEverything();
        chrome.Flights.Mode = mode;
        chrome.Show(page);
        return () => chrome.Render(new SessionsScreen([], "test", Now), screen, CardsScreen.Empty, new JobsScreen([], "test", Now), null, null, new RectF32(0, 0, 1600, 900));
    }
}
