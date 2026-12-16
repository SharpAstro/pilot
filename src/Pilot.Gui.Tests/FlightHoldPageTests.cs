using Console.Lib;
using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using Pilot.Ui;
using SharpAstro.Png;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>PIL771: a flight on the owner's hold is shown as on hold with its why, offers Release and no step the node would refuse, and a flight not held offers Hold.</summary>
public sealed class FlightHoldPageTests
{
    private const string Why = "waiting for the release";

    private const string LongWhy = "waiting for the release train to leave and for the vendor to answer the question about the signing key, which will not be before the next planning meeting on Thursday";

    private static FlightRow Flight(bool held, string why = Why, string code = "PIL771") => new()
    {
        Code = code,
        Repo = "pilot",
        RepoPath = "/r/pilot",
        Issue = 771,
        // Not a word a button says, so the page's text tells the title from the Hold and Release buttons.
        Title = "Parse the ephemeris",
        Branch = "flight/pil771",
        Worktree = "/r/pilot/.claude/worktrees/pil771",
        Base = "origin/main",
        State = FlightState.Flying,
        CreatedAt = Live.At.AddMinutes(-5),
        OnHold = held ? new FlightOnHold { Reason = why, Since = Live.At.AddMinutes(-1), By = "seb" } : null,
    };

    private static LegRow Leg(LegState state, int order) => new()
    {
        Flight = "PIL771", Name = $"leg{order}", Order = order, State = state, Goal = "g", DoneWhen = "d",
    };

    [Fact]
    public void AHeldFlightSaysOnHoldWithItsWhyAndOffersReleaseOnly()
    {
        var line = FlightLine.Build([Flight(true)], [], Live.At, [Leg(LegState.Done, 1), Leg(LegState.Planned, 2)]).Single();

        // The state says on hold (not flying), and the detail who and why, without saying it twice.
        (line.State, line.StateDetail).ShouldBe(("On hold", $"by seb: {Why}"));
        var actions = FlightAction.For(line);
        actions.Select(a => a.Label).ShouldContain("Release");
        actions.Single(a => a.Label == "Release").Verb.ShouldBe(Verbs.Unground);
        var verbs = actions.Select(a => a.Verb).ToList();
        foreach (var refused in new[] { Verbs.StartLeg, Verbs.OpenPr, Verbs.Merge, Verbs.GoAround, Verbs.StartReview, Verbs.Ground })
        {
            verbs.ShouldNotContain(refused);
        }
    }

    [Fact]
    public void AHeldFlightIsNotShownAsFlyingAndALandedOneNeverAsHeld()
    {
        FlightLine.From(Flight(true), [], Live.At).State.ShouldBe("On hold");
        FlightLine.From(Flight(false), [], Live.At).State.ShouldBe("At the gate");
        FlightLine.From(Flight(true) with { State = FlightState.Landed }, [], Live.At).State.ShouldBe("Landed");
    }

    [Theory]
    [InlineData(700)]
    [InlineData(1400)]
    public void ALongWhyOnTheListRowEndsInAnEllipsisWithTheWholeTextOnHoverNeverSilentlyCut(int width)
    {
        var line = FlightLine.Build([Flight(true, LongWhy)], [], Live.At, [Leg(LegState.Planned, 1)]).Single();
        using var vessel = new RgbaImageRenderer((uint)width, 900);
        var chrome = new PilotChrome<RgbaImage>(vessel, new SessionsView<RgbaImage>(vessel)) { FontPath = SessionsCapture.FontPath };
        chrome.Play.ShowEverything();
        var flights = chrome.Flights;
        flights.Mode = FlightsViewMode.List;
        flights.CanCommand = true;
        flights.OnAction = _ => Task.FromResult<string?>(null);
        var screen = new FlightsScreen([line], "test", Live.At);
        flights.Render(screen, new RectF32(0, 0, width, 900));
        var arranged = Layout.Engine.Arrange(flights.Tree(screen), new Rect<float>(0, 0, width, 900), new PixelMeasureContext<RgbaImage>(vessel, SessionsCapture.FontPath, 1f));

        var detail = $"by seb: {LongWhy}";
        arranged.Select(a => a.Node).OfType<Layout.Node.Leaf>().Select(l => l.Content).OfType<Layout.Content.Text>().Select(t => t.Value)
            .ShouldContain(t => t.Contains("on hold", StringComparison.OrdinalIgnoreCase));
        arranged.Select(a => a.Node).ShouldContain(n => n.Tooltip != null && n.Tooltip.StartsWith(FlightPlaces.Tooltip(FlightPlace.OnHold), StringComparison.Ordinal) && n.Tooltip.Contains(detail, StringComparison.Ordinal));
        TextOverlap.Faults(arranged).Select(f => f.Line).ShouldBeEmpty();
    }

    /// <summary>Captures of the list at a narrow and a wide window with a flying row, a held one and one held with a long why (set PILOT_TEST_CAPTURE to a file in the folder they go to).</summary>
    [Fact]
    public void CapturesOfTheFlightsListWithAHeldFlightAtNarrowAndWideWindows()
    {
        if (Environment.GetEnvironmentVariable("PILOT_TEST_CAPTURE") is not { Length: > 0 } capture)
        {
            return;
        }
        var dir = Path.GetDirectoryName(capture) ?? ".";
        var tag = Path.GetFileNameWithoutExtension(capture);
        foreach (var width in new[] { 700, 1400 })
        {
            var lines = FlightLine.Build([Flight(false, code: "PIL770"), Flight(true), Flight(true, LongWhy, "PIL772")], [], Live.At, [Leg(LegState.Planned, 1)]);
            using var vessel = new RgbaImageRenderer((uint)width, 420);
            var chrome = new PilotChrome<RgbaImage>(vessel, new SessionsView<RgbaImage>(vessel)) { FontPath = SessionsCapture.FontPath };
            chrome.Play.ShowEverything();
            chrome.Flights.Mode = FlightsViewMode.List;
            chrome.Flights.CanCommand = true;
            chrome.Flights.OnAction = _ => Task.FromResult<string?>(null);
            chrome.Flights.Render(new FlightsScreen([.. lines], "test", Live.At), new RectF32(0, 0, width, 420));
            File.WriteAllBytes(Path.Combine(dir, $"{tag}-{width}.png"), PngWriter.Encode(vessel.Surface.Pixels, width, 420));

            // The detail page of a held flight with no legs: the hold said, Release offered, no Plan it.
            var detailLines = FlightLine.Build([Flight(true)], [], Live.At);
            var detailScreen = new FlightsScreen([.. detailLines], "test", Live.At);
            using var page = new RgbaImageRenderer((uint)width, 520);
            var detailChrome = new PilotChrome<RgbaImage>(page, new SessionsView<RgbaImage>(page)) { FontPath = SessionsCapture.FontPath };
            detailChrome.Play.ShowEverything();
            detailChrome.Flights.Mode = FlightsViewMode.List;
            detailChrome.Flights.CanCommand = true;
            detailChrome.Flights.OnAction = _ => Task.FromResult<string?>(null);
            detailChrome.Flights.Render(detailScreen, new RectF32(0, 0, width, 520));
            detailChrome.Flights.OpenDetail("PIL771");
            detailChrome.Flights.Render(detailScreen, new RectF32(0, 0, width, 520));
            File.WriteAllBytes(Path.Combine(dir, $"{tag}-detail-{width}.png"), PngWriter.Encode(page.Surface.Pixels, width, 520));
        }
    }

    [Fact]
    public void TheHeaderCountsAFlightOnHoldAsOnHoldAndNotAsFlyingAndHomeAndFleetAndTheDigestAgree()
    {
        var lines = FlightLine.Build([Flight(false, code: "PIL770"), Flight(true), Flight(true, LongWhy, "PIL772")], [], Live.At, [Leg(LegState.Planned, 1)]);
        var screen = new FlightsScreen([.. lines], "test", Live.At);

        // The two rows that say "on hold" are not in the flying count above them.
        screen.Counts.ShouldBe("3 flights · 1 at the gate · 2 on hold");
        screen.Summary.ShouldBe("3 flights · 1 at the gate · 2 on hold");
        // A landed flight on hold is landed, not on hold; a flight on hold and Held (waiting on a connection) is counted once, as on hold.
        var rows = new[] { Flight(true) with { State = FlightState.Landed }, Flight(true, code: "PIL773") with { State = FlightState.Held }, Flight(false, code: "PIL774") with { State = FlightState.Held }, Flight(false, code: "PIL775") };
        FlightPlaceCounts.Of(rows, []).ShouldBe(new FlightPlaceCounts(Flying: 0, InReview: 0, AtTheGate: 2, Layover: 0, Circling: 0, OnHold: 1));
        // The count Home says for flights flying is the same one.
        var home = new HomeScreen(screen, new SessionsScreen([], "test", Live.At), new JobsScreen([], "test", Live.At), CardsScreen.Empty);
        home.Flying.ShouldBe("1 at the gate · 2 on hold");
        // Home's chip of a flight on hold is amber like its row, not the green of a flying one.
        var chip = home.FlightChips.Single(c => c.Flight.ShouldNotBeNull().Code == "PIL771");
        chip.Tone.ShouldBe("on hold");
        HomeView<RgbaImage>.TintOf(chip.Tone).ShouldBe(HomeView<RgbaImage>.TintOf("held"));
        HomeView<RgbaImage>.TintOf(chip.Tone).ShouldNotBe(HomeView<RgbaImage>.TintOf("flying"));
        // What waits on you counts a flight on hold and also Held (waiting on a connection) once, with the header: not as a held flight.
        var both = new FlightsScreen([.. FlightLine.Build([Flight(true, code: "PIL776") with { State = FlightState.Held }], [], Live.At)], "test", Live.At);
        new HomeScreen(both, new SessionsScreen([], "test", Live.At), new JobsScreen([], "test", Live.At), CardsScreen.Empty).Waiting.ShouldNotContain("held");
    }

    [Fact]
    public void AHeldFlightWithNoLegsSaysItIsOnHoldAndOffersNoPlanIt()
    {
        var line = FlightLine.Build([Flight(true)], [], Live.At).Single();
        using var vessel = new RgbaImageRenderer(1000, 900);
        var chrome = new PilotChrome<RgbaImage>(vessel, new SessionsView<RgbaImage>(vessel)) { FontPath = SessionsCapture.FontPath };
        chrome.Play.ShowEverything();
        var flights = chrome.Flights;
        flights.Mode = FlightsViewMode.List;
        flights.CanCommand = true;
        flights.OnAction = _ => Task.FromResult<string?>(null);
        var screen = new FlightsScreen([line], "test", Live.At);
        flights.Render(screen, new RectF32(0, 0, 1000, 900));
        flights.OpenDetail("PIL771");
        flights.Render(screen, new RectF32(0, 0, 1000, 900));
        var arranged = Layout.Engine.Arrange(flights.Tree(screen), new Rect<float>(0, 0, 1000, 900), new PixelMeasureContext<RgbaImage>(vessel, SessionsCapture.FontPath, 1f));
        var text = arranged.Select(a => a.Node).OfType<Layout.Node.Leaf>().Select(l => l.Content).OfType<Layout.Content.Text>().Select(t => t.Value).ToList();

        var said = string.Join(" / ", text);
        string.Join(" ", text).Replace("  ", " ").ShouldContain($"On hold · by seb: {Why}");
        text.ShouldContain(t => t.Contains("Release", StringComparison.Ordinal), said);
        // The node refuses a plan while the hold stands (PlanFlight is not let through), and the page said "not planned yet: no planner is running".
        text.ShouldNotContain(t => t.Contains("Plan it", StringComparison.Ordinal) || t.Contains("Plan a leg", StringComparison.Ordinal) || t.Contains("not planned yet", StringComparison.Ordinal), said);
        TextOverlap.Faults(arranged).Select(f => f.Line).ShouldBeEmpty();
    }

    [Fact]
    public void AFlightNotHeldOffersHoldAskingWhy()
    {
        var line = FlightLine.Build([Flight(false)], [], Live.At).Single();

        var hold = FlightAction.For(line).Single(a => a.Verb == Verbs.Ground);
        (hold.Label, hold.WhyPrompt).ShouldBe(("Hold", "why hold PIL771?"));
        FlightAction.For(line).ShouldNotContain(a => a.Verb == Verbs.Unground);
    }

    [Theory]
    [InlineData(1400, false, true)]
    [InlineData(700, false, true)]
    [InlineData(1400, true, true)]
    [InlineData(1400, false, false)]
    [InlineData(1400, true, false)]
    public void TheFlightsPageAndDetailShowTheHoldAndItsButtonWithoutOverlap(int width, bool detail, bool held)
    {
        var line = FlightLine.Build([Flight(held)], [], Live.At, [Leg(LegState.Planned, 1)]).Single();
        using var vessel = new RgbaImageRenderer((uint)width, 900);
        var chrome = new PilotChrome<RgbaImage>(vessel, new SessionsView<RgbaImage>(vessel)) { FontPath = SessionsCapture.FontPath };
        chrome.Play.ShowEverything();
        var flights = chrome.Flights;
        flights.Mode = FlightsViewMode.List;
        flights.CanCommand = true;
        flights.OnAction = _ => Task.FromResult<string?>(null);
        var screen = new FlightsScreen([line], "test", Live.At);
        var bounds = new RectF32(0, 0, width, 900);
        flights.Render(screen, bounds);
        if (detail)
        {
            flights.OpenDetail("PIL771");
            flights.Render(screen, bounds);
        }
        var arranged = Layout.Engine.Arrange(flights.Tree(screen), new Rect<float>(0, 0, width, 900), new PixelMeasureContext<RgbaImage>(vessel, SessionsCapture.FontPath, 1f));
        var text = arranged.Select(a => a.Node).OfType<Layout.Node.Leaf>().Select(l => l.Content).OfType<Layout.Content.Text>().Select(t => t.Value).ToList();

        var said = string.Join(" / ", text);
        if (!held)
        {
            // A flight not held offers Hold, on the row's panel and in the detail alike, and no Release.
            text.ShouldContain(t => t.Trim() == "Hold", said);
            text.ShouldNotContain(t => t.Contains("Release", StringComparison.Ordinal) || t.Contains("on hold", StringComparison.OrdinalIgnoreCase), said);
        }
        else
        {
            if (detail)
            {
                string.Join(" ", text).Replace("  ", " ").ShouldContain($"On hold · by seb: {Why}");
            }
            else
            {
                text.ShouldContain(t => t.Contains("on hold", StringComparison.OrdinalIgnoreCase), said);
            }
            // The row's panel and the detail offer Release, and no step the node would refuse.
            text.ShouldContain(t => t.Contains("Release", StringComparison.Ordinal), said);
            text.ShouldNotContain(t => t.Trim() == "Hold", said);
            text.ShouldNotContain(t => t.Contains("Open PR", StringComparison.Ordinal) || t.Contains("Merge", StringComparison.Ordinal) || t.Contains("Redo", StringComparison.Ordinal) || t.StartsWith("Start ", StringComparison.Ordinal), said);
        }
        TextOverlap.Faults(arranged).Select(f => f.Line).ShouldBeEmpty();
    }
}
