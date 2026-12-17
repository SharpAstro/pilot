using DIR.Lib;
using Pilot.Contracts;
using Pilot.Ui;
using SharpAstro.Png;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// Writes the pages that show a flight's doing line (pilot #1854) as PNGs, only when a folder is named by PILOT_DOING_CAPTURES (or a pilot run job's
/// PILOT_JOB_ARTIFACTS), as <see cref="FlightMapCaptureTests"/> does: with none the tests write nothing. "before" captures have no line on any flight.
/// </summary>
public sealed class FlightDoingCaptureTests
{
    private static string? Folder =>
        (Environment.GetEnvironmentVariable("PILOT_DOING_CAPTURES") is { Length: > 0 } named ? named : Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS")) is { Length: > 0 } folder ? folder : null;

    private static void Save(RgbaImageRenderer renderer, string name, int width, int height)
    {
        var path = Path.Combine(Folder ?? throw new InvalidOperationException("no folder"), name);
        Directory.CreateDirectory(Path.GetDirectoryName(path) ?? ".");
        File.WriteAllBytes(path, PngWriter.Encode([.. renderer.Surface.Pixels], width, height));
        new FileInfo(path).Length.ShouldBeGreaterThan(0);
    }

    [Theory]
    [InlineData(600, 520, false, "list", false)]
    [InlineData(1280, 520, false, "list", false)]
    [InlineData(600, 520, true, "list", false)]
    [InlineData(1280, 520, true, "list", false)]
    [InlineData(600, 520, false, "list", true)]
    [InlineData(1280, 520, false, "list", true)]
    [InlineData(600, 700, false, "grid", false)]
    [InlineData(1280, 520, true, "grid", false)]
    [InlineData(600, 700, false, "grid", true)]
    [InlineData(600, 600, false, "page", false)]
    [InlineData(1280, 600, true, "page", false)]
    public void CaptureTheFlightsPages(int width, int height, bool night, string page, bool before)
    {
        if (Folder is null)
        {
            return;
        }
        var lines = FlightDoingWorld.Three();
        if (before)
        {
            lines = [.. lines.Select(l => FlightDoingWorld.Line(l.Row with { Doing = null }))];
        }
        var renderer = new RgbaImageRenderer((uint)width, (uint)height);
        using var _r = renderer;
        var view = new FlightsView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath, EmojiFontPath = night ? null : FontResolver.ResolveEmojiFont(), Mode = page == "grid" ? FlightsViewMode.Grid : FlightsViewMode.List, Night = new NightSwitch { On = night } };
        var screen = new FlightsScreen(lines, "test", FlightDoingWorld.Now);
        var rect = new RectF32(0, 0, width, height);
        view.Render(screen, rect);
        if (page == "page")
        {
            view.OpenDetail("DNG002");
            view.Render(screen, rect);
        }
        Save(renderer, $"{(before ? "before" : "after")}/{page}-{(night ? "night" : "standard")}-{width}.png", width, height);
    }

    [Theory]
    [InlineData(1280, false)]
    [InlineData(600, true)]
    public void CaptureTheReposWorktreeRow(int width, bool night)
    {
        if (Folder is null)
        {
            return;
        }
        var height = 700;
        var renderer = new RgbaImageRenderer((uint)width, (uint)height);
        using var _r = renderer;
        var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
        chrome.Night.On = night;
        chrome.Repos.Tracker = new BackgroundTaskTracker();
        var screen = new ReposScreen(RepoLine.Build(SessionsCapture.LoadRepos(SessionsCapture.ReposSamplePath),
            [FlightDoingWorld.Flight("ORB204", FlightDoingWorld.Long), FlightDoingWorld.Flight("ORB190", FlightDoingWorld.Short)], [], [], [], Live.At), "live", Live.At);
        chrome.Repos.ExpandAll(screen);
        chrome.Show(PilotPage.Repos);
        chrome.Render(new SessionsScreen([], "sample", Live.At), null, null, null, null, screen, new RectF32(0, 0, width, height));
        Save(renderer, $"after/repos-{(night ? "night" : "standard")}-{width}.png", width, height);
    }
}
