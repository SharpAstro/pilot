using DIR.Lib;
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
}
