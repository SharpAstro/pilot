using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using Pilot.Ui;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// PIL261: a worktree's folder on the Repos page is a link that opens it in the file manager (<c>PlaneLink</c>). The capture theory writes the page
/// at 760 and 1600 wide in both palettes, as <c>pil261-repos-{phase}-{palette}-{width}.png</c>, only when PILOT_JOB_ARTIFACTS or PILOT_TEST_CAPTURE
/// names a folder; PILOT_CAPTURE_PHASE (before or after, after by default) names the files.
/// </summary>
public sealed class PlaneLinkTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);

    private const string LongName = "pil261-a-plane-whose-folder-name-is-long-enough-to-be-cut-at-a-narrow-window-and-needs-its-whole-path-on-hover";

    private static WorktreeStatus Worktree(string branch, string name) => new()
    {
        Path = $"/r/orbit/.claude/worktrees/{name}", Branch = branch, Files = 2, Added = 10, Removed = 1,
    };

    private static ReposScreen Screen() => new(RepoLine.Build(
        [
            new RepoStatus
            {
                Name = "orbit", Path = "/r/orbit", GitHub = "example-org/orbit", Tracked = true, DefaultBranch = "main", Branch = "main", UpdatedAt = Now,
                Worktrees = [Worktree("flight/pil1", "pil1"), Worktree("feature/long", LongName)],
            },
        ],
        [], [], [], [], Now), "live", Now);

    private static PilotChrome<RgbaImage> Window(RgbaImageRenderer renderer, List<string> opened)
    {
        var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
        chrome.Autopilot.OnToggle = _ => Task.FromResult<string?>(null);
        chrome.LinkRepos();
        chrome.Repos.OnOpen = opened.Add;
        chrome.Repos.CopyText = _ => { };
        return chrome;
    }

    private static void Draw(PilotChrome<RgbaImage> chrome, ReposScreen screen, float width, float height)
    {
        var bounds = new RectF32(0, 0, width, height);
        chrome.Render(new SessionsScreen([], "test", Now), null, null, null, null, screen, null, bounds);
        chrome.Render(new SessionsScreen([], "test", Now), null, null, null, null, screen, null, bounds);
    }

    [Fact]
    public void CapturesOfTheReposPageWithItsWorktreesNarrowAndWideInBothPalettes()
    {
        var phase = Environment.GetEnvironmentVariable("PILOT_CAPTURE_PHASE") is { Length: > 0 } p ? p : "after";
        var dir = Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS") is { Length: > 0 } a ? a
            : Environment.GetEnvironmentVariable("PILOT_TEST_CAPTURE") is { Length: > 0 } c ? Path.GetDirectoryName(c) : null;
        var was = Palette.Current;
        try
        {
            foreach (var (name, night) in new[] { ("standard", false), ("night", true) })
            {
                foreach (var width in new[] { 760, 1600 })
                {
                    using var renderer = new RgbaImageRenderer((uint)width, 500);
                    var chrome = Window(renderer, []);
                    chrome.Night.On = night;
                    var screen = Screen();
                    chrome.Show(PilotPage.Repos);
                    chrome.Repos.ExpandAll(screen);
                    Draw(chrome, screen, width, 500f);
                    if (dir is not null)
                    {
                        Directory.CreateDirectory(dir);
                        File.WriteAllBytes(Path.Combine(dir, $"pil261-repos-{phase}-{name}-{width}.png"), SharpAstro.Png.PngWriter.Encode(renderer.Surface.Pixels, width, 500));
                    }
                }
            }
        }
        finally
        {
            Palette.Current = was;
        }
    }
}
