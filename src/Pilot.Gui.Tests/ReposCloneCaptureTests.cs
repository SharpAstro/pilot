using DIR.Lib;
using Pilot.Contracts;
using SharpAstro.Png;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// The Repos page over the two-node sample with many repos and long names (PIL1849), drawn by the CPU renderer with the worktrees listed, at a
/// narrow and a wide size in the light and the dark palette. PNGs are written only where PIL1849_SHOTS names a folder, as
/// pil1849-repos-&lt;phase&gt;-&lt;width&gt;-&lt;light|dark&gt;.png, the phase from PIL1849_PHASE (after by default).
/// </summary>
public sealed class ReposCloneCaptureTests
{
    private static ReposScreen Merged()
    {
        var screens = TwoNodeRepos.Screens(many: true);
        var lines = RepoLine.Order(screens.SelectMany(s => s.Screen.Lines.Select(l => l.Marked(s.Mark))));
        return new ReposScreen(lines, "sample", Live.At) { ReadAt = Live.At };
    }

    [Theory]
    [InlineData(760, false)]
    [InlineData(760, true)]
    [InlineData(1600, false)]
    [InlineData(1600, true)]
    public void TheReposPageIsCapturedNarrowAndWideInLightAndDark(int width, bool dark)
    {
        var folder = Environment.GetEnvironmentVariable("PIL1849_SHOTS");
        var phase = Environment.GetEnvironmentVariable("PIL1849_PHASE") is { Length: > 0 } p ? p : "after";
        const int height = 2600;
        using var scope = Palette.StandardForCapture(null);
        using var renderer = new RgbaImageRenderer((uint)width, (uint)height);
        var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
        chrome.Repos.Tracker = new BackgroundTaskTracker();
        chrome.Play.ShowEverything();
        chrome.Night.On = dark;
        chrome.Show(PilotPage.Repos);
        var screen = Merged();
        chrome.Repos.ExpandAll(screen);

        chrome.Render(new SessionsScreen([], "sample", Live.At), null, null, null, null, screen, new RectF32(0, 0, width, height));

        var png = PngWriter.Encode(renderer.Surface.Pixels, width, height);
        png.Take(4).ShouldBe(new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G' });
        if (folder is { Length: > 0 })
        {
            File.WriteAllBytes(Path.Combine(Directory.CreateDirectory(folder).FullName, $"pil1849-repos-{phase}-{width}-{(dark ? "dark" : "light")}.png"), png);
        }
    }
}
