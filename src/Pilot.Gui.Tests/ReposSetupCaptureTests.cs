using DIR.Lib;
using Pilot.Contracts;
using SharpAstro.Png;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// The Repos page with All repos on and repos that have no PILOT.md (PIL543), drawn by the CPU renderer at a narrow and a wide size in the light and
/// the dark palette, once at rest and once after a Set up with a long outcome list. PNGs are written only where PILOT_TEST_CAPTURE names a folder, as
/// pil543-repos-&lt;phase&gt;-&lt;rest|setup&gt;-&lt;width&gt;-&lt;light|dark&gt;.png, the phase from PIL543_PHASE (after by default).
/// </summary>
public sealed class ReposSetupCaptureTests
{
    private static readonly DateTimeOffset At = Live.At;

    internal static ReposScreen Sample()
    {
        var (se, _) = TwoNodeRepos.Statuses(many: true);
        // Every other long-named repo has no PILOT.md and is not tracked yet; one of them has a flight's worth of nothing. Tracked ones have it.
        var statuses = se.Select((r, i) => r.GitHub is null ? r : i % 2 == 0
            ? r with { Tracked = false, HasPilotMd = false, Flights = 0, Worktrees = [], PullRequests = [] }
            : r with { HasPilotMd = true }).ToArray();
        return new ReposScreen(RepoLine.Build(statuses, [], [], [], [], At), "sample", At) { ReadAt = At };
    }

    private static string? Folder => Environment.GetEnvironmentVariable("PILOT_TEST_CAPTURE") is { Length: > 0 } f ? f : null;

    [Theory]
    [InlineData(760, false)]
    [InlineData(760, true)]
    [InlineData(1600, false)]
    [InlineData(1600, true)]
    public void TheReposPageWithUntrackedReposIsCapturedAtRest(int width, bool dark)
    {
        Capture(width, dark, "rest", _ => { });
    }

    internal static void Capture(int width, bool dark, string shot, Action<PilotChrome<RgbaImage>> arrange)
    {
        const int height = 1400;
        using var scope = Palette.StandardForCapture(null);
        using var renderer = new RgbaImageRenderer((uint)width, (uint)height);
        var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
        chrome.Play.ShowEverything();
        chrome.Night.On = dark;
        chrome.Show(PilotPage.Repos);
        chrome.Repos.ShowAll = true;
        arrange(chrome);
        chrome.Render(new SessionsScreen([], "sample", Live.At), null, null, null, null, Sample(), new RectF32(0, 0, width, height));

        var png = PngWriter.Encode(renderer.Surface.Pixels, width, height);
        png.Take(4).ShouldBe(new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G' });
        if (Folder is { } folder)
        {
            var phase = Environment.GetEnvironmentVariable("PIL543_PHASE") is { Length: > 0 } p ? p : "after";
            File.WriteAllBytes(Path.Combine(Directory.CreateDirectory(folder).FullName, $"pil543-repos-{phase}-{shot}-{width}-{(dark ? "dark" : "light")}.png"), png);
        }
    }
}
