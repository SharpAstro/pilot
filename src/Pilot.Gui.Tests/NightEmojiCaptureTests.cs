using DIR.Lib;
using Pilot.Contracts;
using SharpAstro.Png;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// With PILOT_NIGHT_CAPTURES naming a folder, the Flights and Background tasks pages drawn through the chrome at night at 1280x800, as
/// flights-night.png and jobs-night.png: the before and after captures of the colour emoji at night (pilot #1967). The sample holds every count
/// icon, and a running job so the rail's Background tasks tab has its state glyph. Does nothing without the variable.
/// </summary>
public sealed class NightEmojiCaptureTests
{
    private static FlightRow Flight(string code, FlightState state = FlightState.Flying) => new()
    {
        Code = code, Repo = "pilot", RepoPath = "/r/pilot", Issue = 1, Title = $"Flight {code}", Branch = $"flight/{code}",
        Worktree = $"/w/{code}", Base = "origin/main", State = state, CreatedAt = Live.At.AddMinutes(-30),
    };

    private static LegRow Leg(string flight, int order, LegState state) => new()
    {
        Flight = flight, Name = $"leg{order}", Order = order, Goal = "A leg", DoneWhen = "It passes", State = state,
    };

    private static JobRow Job(string id, JobState state, int startedMinutesAgo, int? endedMinutesAgo = null, bool paused = false) => new()
    {
        Id = id, Command = $"dotnet test {id}", Cwd = "/r/orbit", State = state, LogPath = $"/data/jobs/{id}.log", Timeout = TimeSpan.FromHours(1),
        StartedAt = Live.At.AddMinutes(-startedMinutesAgo), EndedAt = endedMinutesAgo is { } ended ? Live.At.AddMinutes(-ended) : null,
        PausedAt = paused ? Live.At.AddMinutes(-2) : null,
    };

    [Fact]
    public void TheFlightsAndBackgroundTasksPagesAtNight()
    {
        if (Environment.GetEnvironmentVariable("PILOT_NIGHT_CAPTURES") is not { Length: > 0 } folder)
        {
            return;
        }
        Directory.CreateDirectory(folder);

        var review = new ReviewRow { State = ReviewState.Reviewing, Reviewer = "de1-rev-review", StartedAt = Live.At.AddMinutes(-5) };
        var fixRound = new PrReviewRow
        {
            Repo = "SharpAstro/pilot", Number = 1000, Title = "A PR", Url = "https://github.com/SharpAstro/pilot/pull/1000", Base = "main", Head = "abc123",
            ClonePath = "/r/pilot", Worktree = "/r/pilot/.claude/worktrees/review-pilot-1000", Reviewer = "de1-review-pilot-1000",
            State = PrReviewState.Reviewed, Fixer = "de1-fix-pilot-1000", FixRound = 1, StartedAt = Live.At,
        };
        var sessions = new[] { Live.Row("s1", "de1-fix-pilot-1000", SessionState.Working) };
        FlightRow[] flights =
        [
            Flight("FLY"), Flight("REV") with { Review = review }, Flight("GAT"), Flight("LAY"), Flight("CIR"),
            Flight("HLD") with { OnHold = new FlightOnHold { Reason = "wait", Since = Live.At, By = "seb" } }, Flight("LND", FlightState.Landed),
        ];
        LegRow[] legs =
        [
            Leg("FLY", 1, LegState.Flying), Leg("REV", 1, LegState.Done), Leg("GAT", 1, LegState.Planned),
            Leg("LAY", 1, LegState.Done), Leg("LAY", 2, LegState.Planned), Leg("CIR", 1, LegState.Done),
        ];
        var flightsScreen = new FlightsScreen(FlightLine.Build(flights, sessions, Live.At, legs), "test", Live.At) { Rounds = PrRoundLine.Build([fixRound], sessions) };
        var jobsScreen = new JobsScreen(JobLine.Build(
        [
            Job("jrun", JobState.Running, 30), Job("jrun2", JobState.Running, 12), Job("jpause", JobState.Running, 20, paused: true), Job("jque", JobState.Queued, 3),
            Job("jold", JobState.Succeeded, 90, 60), Job("jfail", JobState.Failed, 200, 180),
        ], Live.At), "test", Live.At);
        var sessionsScreen = new SessionsScreen(SessionLine.Order([SessionLine.From(Live.Row("aaaa0000", "worker", SessionState.Working), Live.At)]), "test", Live.At);

        foreach (var (page, name) in new[] { (PilotPage.Flights, "flights-night.png"), (PilotPage.Jobs, "jobs-night.png") })
        {
            using var renderer = new RgbaImageRenderer(1280, 800);
            var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
            chrome.Night.On = true;
            chrome.Show(page);
            chrome.Render(sessionsScreen, flightsScreen, CardsScreen.Empty, jobsScreen, new FleetScreen([], Live.At), new ReposScreen([], "test", Live.At), new RectF32(0, 0, 1280, 800));
            Palette.Use(null);
            File.WriteAllBytes(Path.Combine(folder, name), PngWriter.Encode([.. renderer.Surface.Pixels], 1280, 800));
        }
    }
}
