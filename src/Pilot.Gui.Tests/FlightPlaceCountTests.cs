using Console.Lib;
using DIR.Lib;
using Pilot.Commands;
using Pilot.Contracts;
using Pilot.Ui;
using SharpAstro.Png;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// PIL1891: the counts say the places. One world with several flights in each place and a stale node's: the Flights header, the Fleet line, Home and
/// the number of <c>pilot status</c> lines per place agree, all from <see cref="FlightPlaceCounts"/>. The captures (Fleet line, Flights header, Home, at
/// 760 and 1600, Standard and Night) go to PILOT_JOB_ARTIFACTS or PILOT_TEST_CAPTURE, never the plane.
/// </summary>
public sealed class FlightPlaceCountTests
{
    private static readonly DateTimeOffset Now = FlightPlaceViewTests.Now;

    // (flying, in review, at the gate, layover, circling, on hold) = (2, 1, 3, 2, 1, 2), plus a landed one and a stale node's two at the gate.
    private static (FlightRow[] Flights, LegRow[] Legs) World()
    {
        var why = HomeQueueCaptureTests.OpusSlot;
        var flights = new List<FlightRow>();
        var legs = new List<LegRow>();
        void Add(string place, int n, Func<string, FlightRow> flight, params (LegState State, string Name)[] own)
        {
            for (var i = 1; i <= n; i++)
            {
                var code = $"{place}{i}";
                flights.Add(flight(code));
                legs.AddRange(own.Select((l, k) => FlightPlaceViewTests.Leg(code, l.State, k + 1, l.Name)));
            }
        }
        Add("FLY", 2, c => FlightPlaceViewTests.Flight(c), (LegState.Done, "a"), (LegState.Flying, "b"));
        Add("REV", 1, c => FlightPlaceViewTests.Flight(c, review: FlightMapWorld.Review(ReviewState.Reviewing), pr: true), (LegState.Done, "a"));
        Add("GATE", 3, c => FlightPlaceViewTests.Flight(c, queued: why), (LegState.Planned, "a"), (LegState.Planned, "b"));
        Add("LAY", 2, c => FlightPlaceViewTests.Flight(c, queued: why), (LegState.Done, "a"), (LegState.Planned, "b"));
        Add("CIRC", 1, c => FlightPlaceViewTests.Flight(c, pr: true), (LegState.Done, "a"));
        Add("HOLD", 2, c => FlightPlaceViewTests.Flight(c, hold: new FlightOnHold { Reason = "wait for the release", Since = Live.At.AddHours(1), By = "seb" }), (LegState.Done, "a"), (LegState.Planned, "b"));
        Add("LAND", 1, c => FlightPlaceViewTests.Flight(c, FlightState.Landed) with { LandedAt = Live.At.AddHours(1) }, (LegState.Done, "a"));
        return ([.. flights], [.. legs]);
    }

    private static readonly FlightPlaceCounts Expected = new(Flying: 2, InReview: 1, AtTheGate: 3, Layover: 2, Circling: 1, OnHold: 2);

    private const string ExpectedText = "2 flying · 1 in review · 3 at the gate · 2 on layover · 1 circling · 2 on hold";

    // A stale node's flights: the last known rows of an unreachable node, in no count.
    private static FlightLine[] Lines(bool withStale)
    {
        var (flights, legs) = World();
        var lines = FlightLine.Build(flights, [], Now, legs, HomeQueueCaptureTests.Admission()).ToList();
        if (withStale)
        {
            lines.AddRange(Enumerable.Range(1, 2).Select(i => FlightLine.Build([FlightPlaceViewTests.Flight($"OLD{i}")], [], Now, [FlightPlaceViewTests.Leg($"OLD{i}", LegState.Flying, 1, "a")], null).Single() with { Stale = "DE9" }));
        }
        return [.. lines];
    }

    private static HomeScreen Home(FlightLine[] lines) =>
        new(new FlightsScreen(lines, "test", Now), new SessionsScreen([], "t", Now), new JobsScreen([], "t", Now), CardsScreen.Empty);

    [Fact]
    public void TheCountByPlaceIsTheWordsWithZeroCountsLeftOut()
    {
        var (flights, legs) = World();

        FlightPlaceCounts.Of(flights, legs).ShouldBe(Expected);
        Expected.Text().ShouldBe(ExpectedText);
        new FlightPlaceCounts(0, 0, 1, 0, 0, 0).Text().ShouldBe("1 at the gate");
        new FlightPlaceCounts(0, 0, 0, 0, 0, 0).Text().ShouldBe("");
    }

    [Fact]
    public void TheHeaderTheFleetLineAndHomeAgreeWithTheRowsAndPilotStatus()
    {
        var (flights, legs) = World();
        var lines = Lines(withStale: false);

        // The Flights header.
        new FlightsScreen(lines, "test", Now).Counts.ShouldBe($"{lines.Length} flights · {ExpectedText}");

        // The Fleet line says the same count (a node that answers).
        var summary = new NodeSummary { Connected = true, Status = "live", Stream = "s", Places = FlightPlaceCounts.Of(flights, legs) };
        FleetLine.From("n:1", here: false, canCommand: false, null, summary, Now).Flights.ShouldBe(ExpectedText);

        // Home: flights flying are those with a leg flying, the other places said beside them, never "held" under what waits on the person.
        var home = Home(lines);
        home.Flying.ShouldStartWith("2 flights flying · 2 legs flying");
        home.Flying.ShouldEndWith("1 in review · 3 at the gate · 2 on layover · 1 circling · 2 on hold");
        home.Waiting.ShouldBe("Nothing waits on you");
        home.Quiet.ShouldBeFalse();

        // pilot status has one line per flight, and the lines per place are the counts.
        var snapshot = new SnapshotEvent { Seq = 1, At = Now, Stream = "s", Sessions = [], Notes = [], Flights = flights, Legs = legs };
        var status = PilotCommand.Status(snapshot).Split('\n').Where(l => l.Length > 0 && char.IsUpper(l[0]) && flights.Any(f => l.StartsWith(f.Code + " ", StringComparison.Ordinal))).ToArray();
        int PerPlace(string word) => status.Count(l => l.Contains($", {word}", StringComparison.Ordinal));
        PerPlace("Flying").ShouldBe(Expected.Flying);
        PerPlace("In review").ShouldBe(Expected.InReview);
        PerPlace("At the gate").ShouldBe(Expected.AtTheGate);
        PerPlace("Layover").ShouldBe(Expected.Layover);
        PerPlace("Circling").ShouldBe(Expected.Circling);
        status.Count(l => l.Contains("on hold", StringComparison.Ordinal)).ShouldBe(Expected.OnHold);
    }

    [Fact]
    public void AStaleNodesFlightsAreInNoCountAndANodeNeverHeardHasADash()
    {
        var home = Home(Lines(withStale: true));

        home.Flying.ShouldStartWith("2 flights flying");
        home.Flying.ShouldEndWith("2 on hold");
        FleetLine.From("n:2", here: false, canCommand: false, null, new NodeSummary { Connected = false, Status = "x", Stream = "s" }, Now).Flights.ShouldBe("—");
        FleetLine.From("n:3", here: false, canCommand: false, null, new NodeSummary { Connected = true, Status = "live", Stream = "s" }, Now).Flights.ShouldBe("none in the air");
    }

    [Fact]
    public void HomeIsNotQuietWhileAFlightWaitsAtTheGateAndAHeldFlightIsNotTheirWait()
    {
        var gate = FlightPlaceViewTests.Flight("GATE1", queued: HomeQueueCaptureTests.OpusSlot);
        var home = Home(FlightLine.Build([gate], [], Now, [FlightPlaceViewTests.Leg("GATE1", LegState.Planned, 1, "a")], HomeQueueCaptureTests.Admission()).ToArray());

        home.Flying.ShouldBe("1 at the gate");
        home.Quiet.ShouldBeFalse();
        // Nothing at all is quiet.
        Home([]).Quiet.ShouldBeTrue();

        // A flight held for a connection is a wait on another flight, not on the person.
        var held = FlightPlaceViewTests.Flight("HELD1", FlightState.Held);
        Home(FlightLine.Build([held], [], Now, [FlightPlaceViewTests.Leg("HELD1", LegState.Planned, 1, "a")], null).ToArray()).Waiting.ShouldBe("Nothing waits on you");
    }

    [Fact]
    public void TheLongestCountLineIsWholeOnHoverOrWrapsAt760()
    {
        var text = new FlightPlaceCounts(12, 11, 13, 14, 15, 16).Text();
        text.ShouldBe("12 flying · 11 in review · 13 at the gate · 14 on layover · 15 circling · 16 on hold");
        var summary = new NodeSummary { Connected = true, Status = "live", Stream = "s", Places = new FlightPlaceCounts(12, 11, 13, 14, 15, 16) };
        var fleet = new FleetScreen([FleetLine.From("n:1", here: true, canCommand: false, null, summary, Now)], Now);

        using var vessel = new RgbaImageRenderer(760, 700);
        var chrome = new PilotChrome<RgbaImage>(vessel, new SessionsView<RgbaImage>(vessel)) { FontPath = SessionsCapture.FontPath };
        chrome.Play.ShowEverything();
        chrome.Show(PilotPage.Fleet);
        chrome.Render(new SessionsScreen([], "test", Now), null, CardsScreen.Empty, new JobsScreen([], "test", Now), fleet, null, new RectF32(0, 0, 760, 700));
        // Whatever the cell shows of the line, it is not cut silently: the whole text is on hover or the line wraps in full.
        FleetLine.From("n:1", here: true, canCommand: false, null, summary, Now).Flights.ShouldBe(text);
    }

    [Fact]
    [Trait("Category", "Invariant")]
    public void TheReadmeHoldsTheTableOfTheThreeWordsOnceAndNoOldCountHelperIsNamed()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Pilot.slnx")))
        {
            dir = dir.Parent;
        }
        var root = dir.ShouldNotBeNull("Pilot.slnx is above the test's folder").FullName;
        var readme = File.ReadAllText(Path.Combine(root, "README.md"));

        readme.Split("| Where the flight is | The word |").Length.ShouldBe(2, "the table of the words stands once");
        foreach (var word in new[] { "| Flying |", "| At the gate |", "| Layover |", "| Circling |" })
        {
            readme.Split(word).Length.ShouldBe(2, $"{word} is in the table once");
        }
        readme.ShouldNotContain("FlightCounts`");
        File.ReadAllText(Path.Combine(root, "Pilot.Contracts", "FlightRow.cs")).ShouldNotContain("record struct FlightCounts");
    }

    /// <summary>The Fleet page, the Flights header (list) and Home, at 760 and 1600, Standard and Night. Writes only when PILOT_TEST_CAPTURE or PILOT_JOB_ARTIFACTS is set.</summary>
    [Fact]
    public void TheFleetLineTheFlightsHeaderAndHomeAreCapturedAtANarrowAndAWideSizeInBothPalettes()
    {
        var capture = Environment.GetEnvironmentVariable("PILOT_TEST_CAPTURE") is { Length: > 0 } c ? c : Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS");
        if (capture is not { Length: > 0 })
        {
            return;
        }
        var folder = Directory.CreateDirectory(capture).FullName;
        var tag = Environment.GetEnvironmentVariable("PILOT_CAPTURE_TAG") is { Length: > 0 } t ? t : "after";
        var (flights, legs) = World();
        var lines = Lines(withStale: true);
        var flightsScreen = new FlightsScreen(lines, "test", Now);
        var summary = new NodeSummary { Connected = true, Status = "live", Stream = "s1", LiveSessions = 3, Places = FlightPlaceCounts.Of(flights, legs) };
        var fleet = new FleetScreen([FleetLine.From("node.sock", here: true, canCommand: true, null, summary, Now), FleetLine.From("10.0.0.9:47731", here: false, canCommand: false, null, summary with { Places = new FlightPlaceCounts(12, 11, 13, 14, 15, 16), Stream = "s2" }, Now)], Now);
        foreach (var (label, page) in new[] { ("fleet", PilotPage.Fleet), ("flights", PilotPage.Flights), ("home", PilotPage.Home) })
        {
            foreach (var width in new[] { 760, 1600 })
            {
                foreach (var night in new[] { false, true })
                {
                    const int height = 900;
                    using var renderer = new RgbaImageRenderer((uint)width, height);
                    var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
                    chrome.Play.ShowEverything();
                    chrome.Night.On = night;
                    chrome.Show(page);
                    if (page == PilotPage.Flights)
                    {
                        chrome.Flights.Mode = FlightsViewMode.List;
                    }
                    chrome.Render(new SessionsScreen([], "test", Now), flightsScreen, CardsScreen.Empty, new JobsScreen([], "test", Now), fleet, null, new RectF32(0, 0, width, height));
                    File.WriteAllBytes(Path.Combine(folder, $"count-{tag}-{label}-{width}-{(night ? "night" : "standard")}.png"), PngWriter.Encode(renderer.Surface.Pixels, width, height));
                }
            }
        }
    }
}
