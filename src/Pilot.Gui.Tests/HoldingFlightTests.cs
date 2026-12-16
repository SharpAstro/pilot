using Console.Lib;
using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using Pilot.Ui;
using SharpAstro.Png;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>A flight in a holding pattern is shown as holding, with its reason, not as ready to merge.</summary>
public sealed class HoldingFlightTests
{
    private const string Reason = "the watchtower is making the review's small fixes";

    private static FlightRow Flight(bool holding) => new()
    {
        Code = "TIA1611",
        Repo = "tianwen",
        RepoPath = "/r/tianwen",
        Issue = 1,
        Title = "Holding",
        Branch = "flight/tia1611",
        Worktree = "/r/tianwen/.claude/worktrees/tia1611",
        Base = "origin/main",
        State = FlightState.Flying,
        CreatedAt = Live.At.AddMinutes(-5),
        Holding = holding ? new FlightHolding { Reason = Reason, Since = Live.At.AddMinutes(-1), By = "node" } : null,
    };

    [Fact]
    public void AHoldingFlightSaysHoldingAheadOfTheMergeQueueWordingAndAClearedOneDoesNot()
    {
        var line = FlightLine.Build([Flight(true) with { MergeQueue = "merges once its checks pass" }], [], Live.At).Single();

        (line.State, line.StateDetail).ShouldBe(("At the gate", "its plan is next, holding: " + Reason));
        FlightLine.Build([Flight(false)], [], Live.At).Single().StateDetail.ShouldBe("its plan is next");
    }

    [Fact]
    public void AnArmedFlightOnAMergeQueueBaseShowsTheLongerNoteWholeAndAHoldingTextStillComesFirst()
    {
        const string note = "merges once its checks pass: the merge queue builds it on the latest main";

        // Not holding: the note is the detail, whole.
        FlightLine.Build([Flight(false) with { MergeQueue = note }], [], Live.At).Single().StateDetail.ShouldBe("its plan is next, " + note);
        // Holding: the holding text first, as with the short note.
        FlightLine.Build([Flight(true) with { MergeQueue = note }], [], Live.At).Single().StateDetail.ShouldBe("its plan is next, holding: " + Reason);
    }

    [Theory]
    [InlineData(1400, false)]
    [InlineData(700, false)]
    [InlineData(1400, true)]
    public void TheFlightsPageAndDetailShowTheHoldingReasonWithoutOverlap(int width, bool detail)
    {
        var line = FlightLine.Build([Flight(true)], [], Live.At).Single();
        using var vessel = new RgbaImageRenderer((uint)width, 900);
        var chrome = new PilotChrome<RgbaImage>(vessel, new SessionsView<RgbaImage>(vessel)) { FontPath = SessionsCapture.FontPath };
        chrome.Play.ShowEverything();
        var flights = chrome.Flights;
        flights.Mode = FlightsViewMode.List;
        var screen = new FlightsScreen([line], "test", Live.At);
        var bounds = new RectF32(0, 0, width, 900);
        flights.Render(screen, bounds);
        if (detail)
        {
            flights.OpenDetail("TIA1611");
            flights.Render(screen, bounds);
        }
        var arranged = Layout.Engine.Arrange(flights.Tree(screen), new Rect<float>(0, 0, width, 900), new PixelMeasureContext<RgbaImage>(vessel, SessionsCapture.FontPath, 1f));
        var text = arranged.Select(a => a.Node).OfType<Layout.Node.Leaf>().Select(l => l.Content).OfType<Layout.Content.Text>().Select(t => t.Value).ToList();

        // A narrow grid row may cut the reason short with an ellipsis, so the head of the words is what is looked for there.
        if (!detail)
        {
            text.ShouldContain(t => t.Contains("holding: the watchtower", StringComparison.Ordinal), string.Join(" / ", text));
        }
        if (detail)
        {
            string.Join(" ", text).Replace("  ", " ").ShouldContain("holding: " + Reason);
        }
        TextOverlap.Faults(arranged).Select(f => f.Line).ShouldBeEmpty();
    }

    private const string Looking = "PIL1699's worker is idle: its session sat idle 40 m with the leg unfinished and a long path C:/r/pilot/.claude/worktrees/pil1699/src/Pilot.Node/Flights/Investigator.cs";

    [Fact]
    public void AnInvestigatorHoldIsTheFlightsStatusInTheRowAndOnItsPage()
    {
        var held = Flight(false) with { InvestigatorHold = Looking };
        var line = FlightLine.Build([held], [], Live.At).Single();
        (line.State, line.StateDetail).ShouldBe(("At the gate", "its plan is next, held: an investigator is looking at " + Looking));
        var seen = new Dictionary<string, string>();
        foreach (var (mood, night) in new[] { ("night", true), ("standard", false) })
        foreach (var width in new[] { 700, 1400 })
        {
            // Both palettes are captured (designed light and dark together); the file name carries the palette it holds.
            using var vessel = new RgbaImageRenderer((uint)width, 900);
            var chrome = new PilotChrome<RgbaImage>(vessel, new SessionsView<RgbaImage>(vessel)) { FontPath = SessionsCapture.FontPath };
            chrome.Play.ShowEverything();
            // The flights view calls Palette.Use(Night) from the chrome switch, so this is what makes the pass night.
            chrome.Night.On = night;
            var flights = chrome.Flights;
            flights.Mode = FlightsViewMode.List;
            var screen = new FlightsScreen([line], "test", Live.At);
            var bounds = new RectF32(0, 0, width, 900);
            flights.Render(screen, bounds);
            // A job started by `pilot run` has no PILOT_TEST_CAPTURE, but is given a folder for its artifacts.
            var folder = Environment.GetEnvironmentVariable("PILOT_TEST_CAPTURE") is { Length: > 0 } capture ? Path.GetDirectoryName(capture) ?? "." : Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS");
            // The list row first, with the hold on it, then the flight's page.
            var listed = Layout.Engine.Arrange(flights.Tree(screen), new Rect<float>(0, 0, width, 900), new PixelMeasureContext<RgbaImage>(vessel, SessionsCapture.FontPath, 1f));
            TextOverlap.Faults(listed).Select(f => f.Line).ShouldBeEmpty();
            seen[$"row-{mood}-{width}"] = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(PngWriter.Encode(vessel.Surface.Pixels, width, 900)));
            if (folder is { Length: > 0 })
            {
                File.WriteAllBytes(Path.Combine(folder, $"investigator-hold-row-{mood}-{width}.png"), PngWriter.Encode(vessel.Surface.Pixels, width, 900));
            }
            flights.OpenDetail("TIA1611");
            flights.Render(screen, bounds);
            var arranged = Layout.Engine.Arrange(flights.Tree(screen), new Rect<float>(0, 0, width, 900), new PixelMeasureContext<RgbaImage>(vessel, SessionsCapture.FontPath, 1f));
            TextOverlap.Faults(arranged).Select(f => f.Line).ShouldBeEmpty();
            seen[$"page-{mood}-{width}"] = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(PngWriter.Encode(vessel.Surface.Pixels, width, 900)));
            if (folder is { Length: > 0 })
            {
                File.WriteAllBytes(Path.Combine(folder, $"investigator-hold-{mood}-{width}.png"), PngWriter.Encode(vessel.Surface.Pixels, width, 900));
            }
        }
        // A render that ignores the palette would give two identical images and pass everything above.
        foreach (var width in new[] { 700, 1400 })
        foreach (var kind in new[] { "row", "page" })
        {
            seen[$"{kind}-night-{width}"].ShouldNotBe(seen[$"{kind}-standard-{width}"], $"{kind} at {width} is drawn the same in night and standard");
        }
    }
}
