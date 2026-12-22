using DIR.Lib;
using Pilot.Contracts;
using SharpAstro.Png;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// The Repos page with All repos on and repos that have no PILOT.md (PIL543), drawn by the CPU renderer at a narrow and a wide size in the Standard
/// palette and with the Night switch, once at rest and once after a Set up with a long outcome list. PNGs are written only where PILOT_TEST_CAPTURE
/// names a folder, as pil543-repos-&lt;phase&gt;-&lt;rest|setup&gt;-&lt;width&gt;-&lt;light|dark&gt;.png, the phase from PIL543_PHASE (after by default);
/// light in a name is the light Standard (the desktop in light mode) and dark is Night.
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
            : r with { HasPilotMd = true }).Append(Unreadable()).ToArray();
        return new ReposScreen(RepoLine.Build(statuses, [], [], [], [], At), "sample", At) { ReadAt = At };
    }

    // A repo whose first read threw (#2090): no branch or status, "not read" for its checkout and the reason under it.
    private static RepoStatus Unreadable() => new()
    {
        Name = "a-repository-that-could-not-be-read", Path = "/home/ada/src/example-org/a-repository-that-could-not-be-read",
        GitHub = "example-org/a-repository-that-could-not-be-read", Tracked = true, Unread = true, UpdatedAt = At,
        Errors = ["not read: Could not find a part of the path '/home/ada/src/example-org/a-repository-that-could-not-be-read/.git/config'."],
    };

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

    private static readonly RepoSetupOutcome[] LongOutcomes =
    [
        new() { Item = "PILOT.md", Status = RepoSetupStatus.Made, Detail = "wrote a starter to /home/ada/src/example-org/a-repository-with-a-rather-long-name-number-2/PILOT.md, not committed: fill in its TODO lines and commit it through a PR; briefs quote PILOT.md only from the default branch" },
        new() { Item = "label pilot: hold", Status = RepoSetupStatus.Present, Detail = "the repo has it" },
        new() { Item = "label pilot: sibling source", Status = RepoSetupStatus.Made, Detail = "made in the repo" },
        new() { Item = "Priority field", Status = RepoSetupStatus.Failed, Detail = "gh: the token lacks the project scope; run gh auth refresh -s project and set up again" },
        new() { Item = "Ideas milestone", Status = RepoSetupStatus.Present, Detail = "the repo has it" },
        new() { Item = "check hooks", Status = RepoSetupStatus.Skipped, Detail = "not changed: Claude Code's settings are held by the owner, run pilot settings setup hooks" },
    ];

    [Theory]
    [InlineData(760, false)]
    [InlineData(760, true)]
    [InlineData(1600, false)]
    [InlineData(1600, true)]
    public void TheReposPageAfterASetUpWithALongOutcomeListIsCaptured(int width, bool dark)
    {
        Capture(width, dark, "setup", chrome =>
        {
            chrome.Repos.Tree(Sample());
            chrome.Repos.SetupAsync(chrome.Repos.Lines.First(chrome.Repos.Offers)).GetAwaiter().GetResult();
            chrome.Repos.Presses.DoneFor = TimeSpan.Zero;
        });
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
        chrome.Repos.SetupRepo = (_, _) => Task.FromResult(LongOutcomes);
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
