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
/// PIL1891: every surface says a flight's place from <see cref="FlightPlaces"/>. The world has one flight in each place, the longest admission
/// reason on the waiting ones. The captures (the flight page's header and the Flights list, at 760 and 1600 wide, Standard and Night) go to
/// PILOT_JOB_ARTIFACTS or a temp folder, never the plane.
/// </summary>
public sealed class FlightPlaceViewTests
{
    internal static readonly DateTimeOffset Now = Live.At.AddHours(2);

    internal static FlightRow Flight(string code, FlightState state = FlightState.Flying, string? queued = null, FlightOnHold? hold = null, ReviewRow? review = null, bool pr = false) => new()
    {
        Code = code, Repo = "pilot", RepoPath = "/r/pilot", Issue = 543,
        Title = $"Flight {code}: the place says where it is, whatever the length of this title is, and what it waits for",
        Branch = "flight/" + code.ToLowerInvariant(), Worktree = "/w/" + code.ToLowerInvariant(), Base = "origin/main", State = state,
        CreatedAt = Live.At, Queued = queued, QueuedAt = queued is null ? null : Now.AddMinutes(-4), QueuedSince = queued is null ? null : Live.At.AddHours(1).AddMinutes(55),
        OnHold = hold, Review = review, PullRequest = pr ? 7 : null, PullRequestUrl = pr ? "https://github.com/x/y/pull/7" : null,
    };

    internal static LegRow Leg(string flight, LegState state, int order, string name) => new()
    {
        Flight = flight, Name = name, Order = order, Goal = "g", DoneWhen = "d", State = state,
        StartedAt = state == LegState.Planned ? null : Live.At.AddMinutes(order), FinishedAt = state == LegState.Done ? Live.At.AddMinutes(order + 30) : null,
    };

    /// <summary>One flight in each place; the codes are the place's name.</summary>
    internal static (FlightRow[] Flights, LegRow[] Legs) World()
    {
        var why = HomeQueueCaptureTests.OpusSlot;
        return
        ([
            Flight("FLYING"),
            Flight("INREVIEW", review: FlightMapWorld.Review(ReviewState.Reviewing), pr: true),
            Flight("ATTHEGATE", queued: why),
            Flight("LAYOVER", queued: why),
            Flight("CIRCLING", pr: true),
            Flight("ONHOLD", hold: new FlightOnHold { Reason = "wait for the release", Since = Live.At.AddHours(1), By = "seb" }),
            Flight("LANDED", FlightState.Landed) with { LandedAt = Live.At.AddHours(1) },
        ],
        [
            Leg("FLYING", LegState.Done, 1, "place-words"), Leg("FLYING", LegState.Flying, 2, "status-words"),
            Leg("INREVIEW", LegState.Done, 1, "place-words"),
            Leg("ATTHEGATE", LegState.Planned, 1, "place-words"), Leg("ATTHEGATE", LegState.Planned, 2, "status-words"),
            Leg("LAYOVER", LegState.Done, 1, "place-words"), Leg("LAYOVER", LegState.Planned, 2, "repos-page"),
            Leg("CIRCLING", LegState.Done, 1, "place-words"),
            Leg("ONHOLD", LegState.Done, 1, "place-words"), Leg("ONHOLD", LegState.Planned, 2, "status-words"),
            Leg("LANDED", LegState.Done, 1, "place-words"),
        ]);
    }

    private static FlightsScreen Screen()
    {
        var (flights, legs) = World();
        return new FlightsScreen(FlightLine.Build(flights, [], Now, legs, HomeQueueCaptureTests.Admission()), "test", Now);
    }

    private static string Folder() =>
        Environment.GetEnvironmentVariable("PILOT_TEST_CAPTURE") is { Length: > 0 } capture ? Directory.CreateDirectory(capture).FullName
        : Directory.CreateDirectory(Path.Combine(Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS") is { Length: > 0 } a ? a : Path.GetTempPath(), "pilot-flight-place")).FullName;

    /// <summary>The flight page's header (LAYOVER open) and the Flights list, at 760 and 1600, Standard and Night. Writes only when PILOT_TEST_CAPTURE or PILOT_JOB_ARTIFACTS is set, with PILOT_CAPTURE_TAG naming the series.</summary>
    [Fact]
    public void TheFlightPageAndTheListAreCapturedAtANarrowAndAWideSizeInBothPalettes()
    {
        if (Environment.GetEnvironmentVariable("PILOT_TEST_CAPTURE") is not { Length: > 0 } && Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS") is not { Length: > 0 })
        {
            return;
        }
        var folder = Folder();
        var tag = Environment.GetEnvironmentVariable("PILOT_CAPTURE_TAG") is { Length: > 0 } t ? t : "after";
        var screen = Screen();
        foreach (var (label, open) in new[] { ("page", "LAYOVER"), ("page-gate", "ATTHEGATE"), ("page-hold", "ONHOLD"), ("list", null) })
        {
            foreach (var width in new[] { 760, 1600 })
            {
                foreach (var night in new[] { false, true })
                {
                    var height = 1000;
                    using var renderer = new RgbaImageRenderer((uint)width, (uint)height);
                    var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
                    chrome.Play.ShowEverything();
                    chrome.Night.On = night;
                    chrome.Show(PilotPage.Flights);
                    chrome.Flights.Mode = FlightsViewMode.List;
                    chrome.Render(new SessionsScreen([], "test", Now), screen, CardsScreen.Empty, new JobsScreen([], "test", Now), null, null, new RectF32(0, 0, width, height));
                    if (open is not null)
                    {
                        chrome.Flights.OpenDetail(open);
                        chrome.Render(new SessionsScreen([], "test", Now), screen, CardsScreen.Empty, new JobsScreen([], "test", Now), null, null, new RectF32(0, 0, width, height));
                    }
                    var png = Path.Combine(folder, $"place-{tag}-{label}-{width}-{(night ? "night" : "standard")}.png");
                    File.WriteAllBytes(png, PngWriter.Encode(renderer.Surface.Pixels, width, height));
                }
            }
        }
    }

    public static TheoryData<string, FlightPlace, string> Places => new()
    {
        { "FLYING", FlightPlace.Flying, "Flying" },
        { "INREVIEW", FlightPlace.InReview, "In review" },
        { "ATTHEGATE", FlightPlace.AtTheGate, "At the gate" },
        { "LAYOVER", FlightPlace.Layover, "Layover" },
        { "CIRCLING", FlightPlace.Circling, "Circling" },
        { "ONHOLD", FlightPlace.OnHold, "On hold" },
        { "LANDED", FlightPlace.Landed, "Landed" },
    };

    private static FlightLine LineOf(string code) => Screen().Lines.Single(l => l.Code == code);

    private static List<string> Arranged(FlightsViewMode mode, string? open, int width, out List<string?> tooltips)
    {
        using var vessel = new RgbaImageRenderer((uint)width, 1000);
        var chrome = new PilotChrome<RgbaImage>(vessel, new SessionsView<RgbaImage>(vessel)) { FontPath = SessionsCapture.FontPath };
        chrome.Play.ShowEverything();
        var flights = chrome.Flights;
        flights.Mode = mode;
        var screen = Screen();
        flights.Render(screen, new RectF32(0, 0, width, 1000));
        if (open is not null)
        {
            flights.OpenDetail(open);
        }
        flights.Render(screen, new RectF32(0, 0, width, 1000));
        var arranged = Layout.Engine.Arrange(flights.Tree(screen), new Rect<float>(0, 0, width, 1000), new PixelMeasureContext<RgbaImage>(vessel, SessionsCapture.FontPath, 1f));
        tooltips = [.. arranged.Select(a => a.Node.Tooltip)];
        return [.. arranged.Select(a => a.Node).OfType<Layout.Node.Leaf>().Select(l => l.Content).OfType<Layout.Content.Text>().Select(t => t.Value)];
    }

    [Theory]
    [MemberData(nameof(Places))]
    public void EachPlaceSaysItsWordAndItsMeaningOnTheLineTheBriefAndTheHomeChip(string code, FlightPlace place, string word)
    {
        var line = LineOf(code);

        line.Place.ShouldBe(place);
        line.State.ShouldBe(word);
        line.StateTip.ShouldBe(FlightPlaces.Tooltip(place));
        line.StateHover.ShouldStartWith(FlightPlaces.Tooltip(place));
        line.StateLine.ShouldStartWith(word);
        // "flying" is said only for a flight with a leg flying, in any case.
        line.StateLine.Contains("flying", StringComparison.OrdinalIgnoreCase).ShouldBe(place == FlightPlace.Flying);
        ChipBrief.Flight(line)[1].ShouldStartWith($"{code} · {word}");
        var chip = new HomeScreen(Screen(), new SessionsScreen([], "t", Now), new JobsScreen([], "t", Now), CardsScreen.Empty).FlightChips.SingleOrDefault(c => c.Flight?.Code == code);
        if (place != FlightPlace.Landed)
        {
            chip.ShouldNotBeNull().Label.ShouldBe($"{code} · {word}");
            chip.Tone.ShouldBe(HomeChip.ToneOf(place));
            // The brief is at most four lines: a flight with a PR and a leg line has no room for the meaning, which its page and rows carry.
            if (chip.Brief.Split('\n').Length < ChipBrief.MaxLines)
            {
                chip.Brief.ShouldContain(FlightPlaces.Tooltip(place));
            }
            else
            {
                chip.Brief.ShouldContain(word);
            }
        }
    }

    [Theory]
    [InlineData("ATTHEGATE")]
    [InlineData("LAYOVER")]
    [InlineData("ONHOLD")]
    public void TheMapNoteOfAWaitingFlightIsItsPlaceLineAndTheWordsBetweenLegsAndQueuedAreGone(string code)
    {
        var line = LineOf(code);
        var note = FlightMap.Build([line]).Route(code).ShouldNotBeNull().Note.ShouldNotBeNull();

        note.Text.ShouldBe(line.StateOneLine);
        note.Text.ShouldStartWith(line.State);
        note.Text.ShouldNotContain("between legs");
        note.Text.ShouldNotContain("queued");
        note.Whole.ShouldStartWith(FlightPlaces.Tooltip(line.Place));
        FlightMap.Build([LineOf("FLYING")]).Route("FLYING").ShouldNotBeNull().Note.ShouldBeNull();
    }

    [Fact]
    public void TheListRowsAndTheCardsCarryTheWordWithItsSinceAndItsMeaningOnHover()
    {
        foreach (var mode in new[] { FlightsViewMode.List, FlightsViewMode.Grid })
        {
            var texts = Arranged(mode, null, 1600, out var tooltips);
            foreach (var code in new[] { "FLYING", "INREVIEW", "ATTHEGATE", "LAYOVER", "CIRCLING", "ONHOLD", "LANDED" })
            {
                var line = LineOf(code);
                texts.ShouldContain(t => t.StartsWith(line.State, StringComparison.Ordinal), $"{mode}: {code} says {line.State}");
                tooltips.ShouldContain(t => t != null && t.StartsWith(line.StateTip, StringComparison.Ordinal), $"{mode}: {code}'s hover says what {line.State} means");
            }
            // No row says "flying" except the one whose leg flies, and none says "queued" for a wait.
            texts.Count(t => t.StartsWith("Flying", StringComparison.Ordinal)).ShouldBe(1, mode.ToString());
            texts.ShouldNotContain(t => t.StartsWith("queued:", StringComparison.Ordinal), mode.ToString());
        }
    }

    [Fact]
    public void ACaseReadsLayoverRepoPageIsNextWaitingForPil1856OnSe1SinceTheTimeWithNoOuterBracketsInTheHeader()
    {
        var local = TimeZoneInfo.ConvertTime(Now, TimeZoneInfo.Local);
        var since = new DateTimeOffset(local.Date.AddHours(19).AddMinutes(55), local.Offset);
        var flight = Flight("PIL543", queued: "waiting for PIL1856 on SE1") with { QueuedSince = since };
        var legs = new[] { Leg("PIL543", LegState.Done, 1, "place-words"), Leg("PIL543", LegState.Planned, 2, "repos-page") };
        var line = FlightLine.Build([flight], [], Now, legs).Single();

        line.StateLine.ShouldBe("Layover · repos-page is next, waiting for PIL1856 on SE1 (since 19:55)");
        // The page's header says it whole, in the GUI's cells and in the terminal's.
        using var vessel = new RgbaImageRenderer(1, 1);
        var flights = new PilotChrome<RgbaImage>(vessel, new SessionsView<RgbaImage>(vessel)).Flights;
        var screen = new FlightsScreen([line], "live", Now);
        flights.Tree(screen);
        flights.OpenDetail("PIL543");
        var described = TestText.Flat(CellLayout.Describe(Layout.Engine.Arrange(flights.Tree(screen), new Rect<int>(0, 0, 200, 60), CellMeasureContext.PixelAuthored)));
        described.ShouldContain("Layover · repos-page is next, waiting for PIL1856 on SE1 (since 19:55)");
        described.ShouldNotContain("(Layover");
    }

    [Fact]
    public void EveryPlaceLandsInTerminalCellsWithItsWord()
    {
        using var vessel = new RgbaImageRenderer(1, 1);
        var chrome = new PilotChrome<RgbaImage>(vessel, new SessionsView<RgbaImage>(vessel));
        // Every place is listed, the one At the gate and the landed one included.
        chrome.Play.ShowEverything();
        var flights = chrome.Flights;
        flights.Mode = FlightsViewMode.List;
        var screen = Screen();
        flights.Tree(screen);

        var described = TestText.Flat(CellLayout.Describe(Layout.Engine.Arrange(flights.Tree(screen), new Rect<int>(0, 0, 220, 60), CellMeasureContext.PixelAuthored)));

        foreach (var word in new[] { "Flying", "In review", "At the gate", "Layover", "Circling", "On hold", "Landed" })
        {
            described.ShouldContain(word);
        }
    }

    [Fact]
    public void TheDetailPageOfEachWaitingFlightSaysItsPlaceInTheHeader()
    {
        foreach (var code in new[] { "ATTHEGATE", "LAYOVER", "CIRCLING", "ONHOLD" })
        {
            var line = LineOf(code);
            var texts = Arranged(FlightsViewMode.List, code, 1600, out var tooltips);
            string.Join("", texts).Replace("  ", " ").ShouldContain(line.State, Case.Sensitive);
            tooltips.ShouldContain(t => t != null && t.StartsWith(line.StateTip, StringComparison.Ordinal), code);
        }
    }

    [Fact]
    public void TheFlightPageShowsWhyTheFlightBeforeIsStoppedWholeAtANarrowWidthWithNoTextOverText()
    {
        var before = Flight("PIL5") with { OnHold = new FlightOnHold { Reason = "wait", Since = Live.At.AddHours(1), By = "seb" } };
        var waiting = Flight("PIL6", FlightState.Held) with { Connections = ["PIL5"] };
        var legs = new[] { Leg("PIL5", LegState.Done, 1, "place-words"), Leg("PIL6", LegState.Planned, 1, "place-words") };
        var line = FlightLine.Build([before, waiting], [], Now, legs).Single(l => l.Code == "PIL6");
        const string whole = "waiting for PIL5 to land; PIL5 is on hold";
        line.StateLine.ShouldContain(whole);

        const int width = 520;
        using var vessel = new RgbaImageRenderer(width, 1000);
        var chrome = new PilotChrome<RgbaImage>(vessel, new SessionsView<RgbaImage>(vessel)) { FontPath = SessionsCapture.FontPath };
        chrome.Play.ShowEverything();
        var screen = new FlightsScreen([line], "test", Now);
        chrome.Flights.Mode = FlightsViewMode.List;
        chrome.Flights.Render(screen, new RectF32(0, 0, width, 1000));
        chrome.Flights.OpenDetail("PIL6");
        chrome.Flights.Render(screen, new RectF32(0, 0, width, 1000));
        var arranged = Layout.Engine.Arrange(chrome.Flights.Tree(screen), new Rect<float>(0, 0, width, 1000), new PixelMeasureContext<RgbaImage>(vessel, SessionsCapture.FontPath, 1f));
        var texts = arranged.Where(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text }).ToList();

        var values = texts.Select(a => a.Node).OfType<Layout.Node.Leaf>().Select(l => l.Content).OfType<Layout.Content.Text>().Select(t => t.Value).ToList();
        // The page wraps the line word by word, so the whole line is the words read in order.
        var read = string.Join(" ", values.SelectMany(v => v.Split(' ', StringSplitOptions.RemoveEmptyEntries)));
        read.ShouldContain(whole);
        TextOverlap.Faults(arranged).Select(f => f.Line).ShouldBeEmpty();
    }
}
