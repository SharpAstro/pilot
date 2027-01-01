using Console.Lib;
using DIR.Lib;
using Pilot.Contracts;
using Pilot.Ui;
using SharpAstro.Png;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// A go-around that waits on its leg (pilot #1993): the screens say the leg goes round again, not that it failed. The captures (the flight's page and
/// the Flights list, at 760 and 1600 wide, Standard and Night) go to PILOT_TEST_CAPTURE, never the plane.
/// </summary>
public sealed class PendingRoundViewTests
{
    private static FlightsScreen Screen()
    {
        var held = FlightPlaceViewTests.Flight("AGAIN", FlightState.Held) with { Connections = ["FIRST"] };
        LegRow[] legs =
        [
            FlightPlaceViewTests.Leg("AGAIN", LegState.Done, 1, "place-words"),
            FlightPlaceViewTests.Leg("AGAIN", LegState.Failed, 2, "a-leg-with-a-rather-long-name-for-a-narrow-window") with
            {
                PendingRound = new PendingRound { Args = ["do it again"], Who = "cli", Since = Live.At },
            },
            FlightPlaceViewTests.Leg("FIRST", LegState.Flying, 1, "encoder"),
        ];
        return new FlightsScreen(FlightLine.Build([held, FlightPlaceViewTests.Flight("FIRST")], [], FlightPlaceViewTests.Now, legs), "test", FlightPlaceViewTests.Now);
    }

    [Fact]
    public void ALegWithAWaitingRoundSaysItGoesRoundAgainNotThatItFailed()
    {
        var line = Screen().Lines.Single(l => l.Code == "AGAIN");
        var said = ChipBrief.Flight(line);

        string.Join('\n', said).ShouldContain("goes round again");
        string.Join('\n', said).ShouldNotContain("failed");
        line.StateLine.ShouldNotContain("failed");
        line.StateLine.ShouldNotContain("is next");
        var leg = FlightDetail.From(line, FlightPlaceViewTests.Now, flights: [line]).Legs.Last();
        leg.State.ShouldBe("goes round again");
    }

    [Fact]
    public void TheFlightPageAndTheListAreCaptured()
    {
        if (Environment.GetEnvironmentVariable("PILOT_TEST_CAPTURE") is not { Length: > 0 } folder)
        {
            return;
        }
        Directory.CreateDirectory(folder);
        var screen = Screen();
        foreach (var (label, open) in new[] { ("page", "AGAIN"), ("list", (string?)null) })
        {
            foreach (var width in new[] { 760, 1600 })
            {
                foreach (var night in new[] { false, true })
                {
                    const int Height = 900;
                    using var renderer = new RgbaImageRenderer((uint)width, Height);
                    var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
                    chrome.Play.ShowEverything();
                    chrome.Night.On = night;
                    chrome.Show(PilotPage.Flights);
                    chrome.Flights.Mode = FlightsViewMode.List;
                    var area = new RectF32(0, 0, width, Height);
                    chrome.Render(new SessionsScreen([], "test", FlightPlaceViewTests.Now), screen, CardsScreen.Empty, new JobsScreen([], "test", FlightPlaceViewTests.Now), null, null, area);
                    if (open is not null)
                    {
                        chrome.Flights.OpenDetail(open);
                        chrome.Render(new SessionsScreen([], "test", FlightPlaceViewTests.Now), screen, CardsScreen.Empty, new JobsScreen([], "test", FlightPlaceViewTests.Now), null, null, area);
                    }
                    File.WriteAllBytes(Path.Combine(folder, $"round-{label}-{width}-{(night ? "night" : "standard")}.png"), PngWriter.Encode(renderer.Surface.Pixels, width, Height));
                }
            }
        }
    }
}
