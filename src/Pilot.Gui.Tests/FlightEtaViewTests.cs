using DIR.Lib;
using Pilot.Contracts;
using Pilot.Ui;
using SharpAstro.Png;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>The sample the flight date and ETA tests and captures share (pilot #259): long titles, a flight with two done legs, one with none, a landed one.</summary>
internal static class FlightEtaWorld
{
    internal static readonly DateTimeOffset Now = new(2026, 12, 20, 14, 0, 0, TimeSpan.Zero);

    private const string LongTitle = "Rebase the node follower onto the merged settings and rerun the Release build and the Gui tests of the list, the grid card and the Repos page";

    private static FlightRow Flight(string code, string title, FlightState state, DateTimeOffset opened) => new()
    {
        Code = code, Repo = "orbit", RepoPath = "/r/orbit", Issue = 204, Title = title, Branch = "flight/" + code.ToLowerInvariant(),
        Worktree = "/r/orbit/.claude/worktrees/" + code.ToLowerInvariant(), Base = "origin/main", State = state, Connections = [], CreatedAt = opened,
    };

    private static LegRow Leg(string flight, int order, LegState state, DateTimeOffset? started, DateTimeOffset? finished) => new()
    {
        Flight = flight, Name = $"leg-number-{order}-with-a-long-name", Order = order, Goal = "Do the part " + order, DoneWhen = "It is done", State = state, StartedAt = started, FinishedAt = finished,
    };

    internal static (FlightRow[] Flights, LegRow[] Legs) World()
    {
        var yesterday = Now.AddHours(-27);
        FlightRow[] flights =
        [
            Flight("ETA001", LongTitle, FlightState.Flying, yesterday),
            Flight("ETA002", "A flight with no leg done " + LongTitle, FlightState.Flying, Now.AddHours(-2)),
            Flight("ETA003", "A landed flight", FlightState.Landed, Now.AddDays(-3)) with { LandedAt = Now.AddDays(-2) },
        ];
        LegRow[] legs =
        [
            Leg("ETA001", 1, LegState.Done, yesterday.AddMinutes(5), yesterday.AddMinutes(50)),
            Leg("ETA001", 2, LegState.Done, yesterday.AddMinutes(55), yesterday.AddHours(2)),
            Leg("ETA001", 3, LegState.Flying, Now.AddMinutes(-20), null),
            Leg("ETA001", 4, LegState.Planned, null, null),
            Leg("ETA002", 1, LegState.Flying, Now.AddMinutes(-30), null),
            Leg("ETA003", 1, LegState.Done, Now.AddDays(-3), Now.AddDays(-3).AddHours(1)),
        ];
        return (flights, legs);
    }

    internal static FlightLine[] Lines()
    {
        var (flights, legs) = World();
        return [.. FlightLine.Build(flights, [], Now, legs)];
    }
}

/// <summary>Writes the Flights list and page as PNGs only when PILOT_JOB_ARTIFACTS (or PILOT_ETA_CAPTURES) names a folder; with none it writes nothing.</summary>
public sealed class FlightEtaCaptureTests
{
    private static string? Folder =>
        (Environment.GetEnvironmentVariable("PILOT_ETA_CAPTURES") is { Length: > 0 } named ? named : Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS")) is { Length: > 0 } folder ? folder : null;

    [Theory]
    [InlineData(600, false, "list")]
    [InlineData(1280, false, "list")]
    [InlineData(600, true, "list")]
    [InlineData(1280, true, "list")]
    [InlineData(600, false, "page")]
    [InlineData(1280, false, "page")]
    [InlineData(600, true, "page")]
    [InlineData(1280, true, "page")]
    public void CaptureTheFlightsPages(int width, bool night, string page)
    {
        if (Folder is not { } folder)
        {
            return;
        }
        var height = 760;
        var renderer = new RgbaImageRenderer((uint)width, (uint)height);
        using var _r = renderer;
        var view = new FlightsView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath, EmojiFontPath = FontResolver.ResolveEmojiFont(), Mode = FlightsViewMode.List, Night = new NightSwitch { On = night } };
        var screen = new FlightsScreen(FlightEtaWorld.Lines(), "test", FlightEtaWorld.Now);
        var rect = new RectF32(0, 0, width, height);
        view.Render(screen, rect);
        if (page == "page")
        {
            view.OpenDetail("ETA001");
            view.Render(screen, rect);
        }
        var path = Path.Combine(folder, Environment.GetEnvironmentVariable("PILOT_ETA_PHASE") ?? "after", $"{page}-{(night ? "night" : "standard")}-{width}.png");
        Directory.CreateDirectory(Path.GetDirectoryName(path) ?? ".");
        File.WriteAllBytes(path, PngWriter.Encode([.. renderer.Surface.Pixels], width, height));
        new FileInfo(path).Length.ShouldBeGreaterThan(0);
    }
}
