using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using Pilot.Ui;
using SharpAstro.Png;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// PIL1749: the GUI says a queued reason in the words <c>pilot status</c> does, with the '(as of HH:mm)' time and 'not asked since', from the one
/// <see cref="FlightPhases.WithAsOf"/>: <see cref="FlightLine.Queued"/>, Home's queued list and the flight map's note. Captures of the Flights
/// table and Home (the default palette and the Night switch, 1280 px; pilot has no light palette) go under the job's artifacts folder or the temp folder, never the plane.
/// </summary>
public sealed class QueuedAsOfViewTests
{
    private const string Why = "waiting for memory: 4.2 GB available, 6 GB needed";

    private static readonly DateTimeOffset Now = Live.At.AddHours(2);

    private static FlightRow Flight(string code, DateTimeOffset? askedAt) => new()
    {
        Code = code, Repo = "pilot", RepoPath = "/r/pilot", Issue = 1749, Title = "A queued flight's memory figure is refreshed on every ask",
        Branch = $"flight/{code.ToLowerInvariant()}", Worktree = $"/w/{code.ToLowerInvariant()}", Base = "origin/main", State = FlightState.Flying,
        CreatedAt = Live.At, Queued = Why, QueuedAt = askedAt,
    };

    private static FlightRow[] Flights() =>
        [Flight("PIL1", Now.AddMinutes(-1)), Flight("PIL2", Now.AddMinutes(-20)), Flight("PIL3", null)];

    private static FlightsScreen Screen(FlightRow[] flights)
    {
        var lines = FlightLine.Build(flights, [], Now, [], null);
        return new FlightsScreen(lines, "test", Now);
    }

    [Theory]
    [InlineData("PIL1")]
    [InlineData("PIL2")]
    [InlineData("PIL3")]
    public void TheLineHomeAndTheMapSayTheHelpersWords(string code)
    {
        var flights = Flights();
        var flight = flights.Single(f => f.Code == code);
        var expected = FlightPhases.WithAsOf(Why, flight.QueuedAt, TimeZoneInfo.Local, Now);
        var screen = Screen(flights);
        var line = screen.Lines.Single(l => l.Code == code);

        line.Queued.ShouldBe(expected);
        // Home says the reason once for the group the flight is in, with the newest as-of among its members (PIL1780).
        var group = new HomeScreen(screen, new SessionsScreen([], "t", Now), new JobsScreen([], "t", Now), CardsScreen.Empty)
            .QueueGroups.Single(g => g.Members.Any(m => m.Code == code));
        group.Why.ShouldBe(Why);
        group.WhyAsOf(TimeZoneInfo.Local, Now).ShouldBe(FlightPhases.WithAsOf(Why, flights.Max(f => f.QueuedAt), TimeZoneInfo.Local, Now));
        var note = FlightMap.Build([line]).Route(code).ShouldNotBeNull().Note.ShouldNotBeNull();
        note.Text.ShouldStartWith("At the gate · ");
        note.Whole.ShouldContain(expected);
    }

    [Fact]
    public void TheTablesDetailCellOpensWithTheTimeSoTheCutAtItsWidthNeverHidesIt()
    {
        var line = Screen(Flights()).Lines.Single(l => l.Code == "PIL1");
        // The word with its since is the cell's first line, so a cut of the second never hides the time; the whole reason with its as-of is the hover (#1891).
        line.StateHead.ShouldStartWith("At the gate · since ");
        line.RowDetail.ShouldNotBeNull().ShouldContain(Why);
        line.StateHover.ShouldContain("(as of ");
        line.StateHover.ShouldEndWith(")");
        Screen(Flights()).Lines.Single(l => l.Code == "PIL3").StateHover.ShouldContain(Why);
        Screen(Flights()).Lines.Single(l => l.Code == "PIL3").StateHover.ShouldNotContain("as of");
        Screen(Flights()).Lines.Single(l => l.Code == "PIL2").StateHover.ShouldContain("not asked since");
    }

    [Fact]
    public void FreshStaleAndMissingTimesReadAsTheirOwnWords()
    {
        var lines = Screen(Flights()).Lines;

        lines.Single(l => l.Code == "PIL1").Queued.ShouldNotBeNull().ShouldContain("(as of ");
        lines.Single(l => l.Code == "PIL1").Queued.ShouldNotBeNull().ShouldNotContain("not asked since");
        lines.Single(l => l.Code == "PIL2").Queued.ShouldNotBeNull().ShouldEndWith(", not asked since)");
        lines.Single(l => l.Code == "PIL3").Queued.ShouldBe(Why);
    }

    [Fact]
    public void TheFlightsTableAndHomeAreCapturedDefaultAndNightAt1280()
    {
        var folder = Environment.GetEnvironmentVariable("PILOT_TEST_CAPTURE") is { Length: > 0 } capture ? capture : Path.Combine(Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS") is { Length: > 0 } artifacts ? artifacts : Path.GetTempPath(), "pilot-queued-as-of");
        Directory.CreateDirectory(folder);
        var screen = Screen(Flights());
        foreach (var night in new[] { false, true })
        {
            foreach (var (label, page, mode) in new[] { ("flights", PilotPage.Flights, FlightsViewMode.List), ("home", PilotPage.Home, FlightsViewMode.Canvas) })
            {
                using var renderer = new RgbaImageRenderer(1280, 720);
                var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
                chrome.Play.ShowEverything();
                chrome.Flights.Mode = mode;
                chrome.Night.On = night;
                chrome.Show(page);
                chrome.Render(new SessionsScreen([], "test", Now), screen, CardsScreen.Empty, new JobsScreen([], "test", Now), null, null, new RectF32(0, 0, 1280, 720));
                var png = Path.Combine(folder, $"queued-as-of-{label}-{(night ? "night" : "default")}-1280.png");
                File.WriteAllBytes(png, PngWriter.Encode(renderer.Surface.Pixels, 1280, 720));
                new FileInfo(png).Length.ShouldBeGreaterThan(1000);
            }
        }
    }
}
