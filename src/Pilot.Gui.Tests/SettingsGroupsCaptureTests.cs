using DIR.Lib;
using Pilot.Contracts;
using Pilot.Ui;
using SharpAstro.Png;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// PIL1896: the grouped Settings page in the states a person meets, at 760 and 1600 wide in Standard and Night. The PNGs go to
/// PILOT_TEST_CAPTURE_DIR when it is set (the flight copies them to docs/captures/pil1896/), else nowhere. Pilot has no light palette yet (#1745).
/// </summary>
public sealed class SettingsGroupsCaptureTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>PILOT_TEST_CAPTURE_DIR, else the job's artifacts folder: never the plane.</summary>
    private static string? Dir() => SettingsPageCaptureTests.CaptureDir() ?? (Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS") is { Length: > 0 } art ? Directory.CreateDirectory(art).FullName : null);

    private static SettingsPage Page(string cloud, bool complete)
    {
        var page = PageData.SettingsFor("many").ShouldNotBeNull();
        var rows = page.Settings.Select(s => s.Key switch
        {
            "bench-cloud" => s with { Value = cloud, Saved = cloud },
            "bench-subscription" when complete => s with { Value = "0b7c-4e1a-9d52", Saved = "0b7c-4e1a-9d52", Source = SettingSources.File },
            _ => s,
        });
        return page with { Settings = [.. rows] };
    }

    /// <summary>Name, cloud switch, subscription filled, groups open (null = the default fold), search, height.</summary>
    public static TheoryData<string, string, bool, bool?, string, int> Cases() => new()
    {
        { "folded", "on", false, false, "", 900 },
        { "open", "on", false, true, "", 3400 },
        { "searched-hidden", "off", false, false, "subscription", 700 },
        { "keyboard", "on", false, false, "", 900 },
        { "cloud-off", "off", false, null, "", 1100 },
        { "cloud-on-missing", "on", false, null, "", 1100 },
        { "cloud-on-complete", "on", true, null, "", 1100 },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task TheGroupedSettingsPageIsCapturedInEachState(string name, string cloud, bool complete, bool? open, string search, int height)
    {
        foreach (var width in new[] { 760, 1600 })
        {
            foreach (var night in new[] { false, true })
            {
                using var renderer = new RgbaImageRenderer((uint)width, (uint)height);
                var page = Page(cloud, complete);
                var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
                chrome.Night.On = night;
                chrome.Settings.Load = _ => Task.FromResult(page);
                chrome.Settings.LoadChecks = (_, _) => Task.FromResult(new SetupChecks { CheckedAt = Live.At, Checks = [] });
                chrome.Settings.LoadGrants = _ => Task.FromResult<GrantInfo[]>([]);
                chrome.Show(PilotPage.Settings);
                var screen = new SessionsScreen([], "test", Live.At);
                chrome.Render(screen, new RectF32(0, 0, width, height));
                for (var i = 0; i < 200 && (chrome.Settings.Page is null || chrome.Settings.Checks is null); i++)
                {
                    await Task.Delay(25, Ct);
                }
                chrome.Settings.Page.ShouldNotBeNull();
                if (open is { } all)
                {
                    chrome.Settings.RestoreOpenGroups(all ? page.Groups.Select(g => g.Key) : []);
                }
                else
                {
                    // The cloud cases show only the Cloud benches group, open, so the switch and what follows it fill the capture.
                    chrome.Settings.RestoreOpenGroups(["cloud"]);
                }
                if (name == "keyboard")
                {
                    // Two arrows down: the second group's heading is lit.
                    chrome.Render(screen, new RectF32(0, 0, width, height));
                    chrome.Settings.HandleInput(new InputEvent.KeyDown(InputKey.Down)).ShouldBeTrue();
                    chrome.Settings.HandleInput(new InputEvent.KeyDown(InputKey.Down)).ShouldBeTrue();
                }
                chrome.Settings.Search.Text = search;
                chrome.Settings.Search.CursorPos = search.Length;
                chrome.Render(screen, new RectF32(0, 0, width, height));
                chrome.Render(screen, new RectF32(0, 0, width, height));
                if (Dir() is { } dir)
                {
                    File.WriteAllBytes(Path.Combine(dir, $"settings-{name}-{width}-{(night ? "night" : "standard")}.png"), PngWriter.Encode(renderer.Surface.Pixels, width, height));
                }
            }
        }
    }

    /// <summary>
    /// PIL986: the Jobs group open, the node's real rows, before (the fixed numbers and the old hints) and after (auto chosen on Jobs at once and Jobs per repo,
    /// the longer hints and the extra choice), at 760 and 1600 wide in Standard and Night.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheJobsGroupIsCapturedBeforeAndWithAutoChosen(bool auto)
    {
        const string oldJobsAtOnce = "How many background tasks run at once; the rest wait their turn";
        const string oldPerRepo = "The most jobs of one repo that run at once, so two heavy builds or test runs of the same repo never share the machine; jobs of other repos take the other slots beside them. 0 for no limit";
        const string oldMemory = "The least free memory, in GB, a second job waits for: a floor under the measured need of its kind of command, never a cap; 0 for the measured need alone";
        var real = SettingsPageCaptureTests.RealPage();
        var rows = real.Settings.Select(s => s.Key switch
        {
            "max-jobs" when auto => s with { Value = "auto", Chosen = "auto", Saved = "auto", Source = SettingSources.File },
            "jobs-per-repo" when auto => s with { Value = "auto:2", Chosen = "auto:2", Saved = "auto:2", Source = SettingSources.File },
            "max-jobs" => s with { Detail = oldJobsAtOnce, Choices = ["1", "2", "3", "4"] },
            "jobs-per-repo" => s with { Detail = oldPerRepo, Choices = ["1", "2", "3", "0"] },
            "job-memory" when !auto => s with { Detail = oldMemory },
            _ => s,
        }).ToArray();
        var groups = rows.Select(s => s.Group).OfType<string>().Distinct().Select(key => new SettingGroup(key, $"Group {key}", "What the settings of this group decide")).ToArray();
        var page = real with { Groups = groups, Settings = rows };
        foreach (var width in new[] { 760, 1600 })
        {
            foreach (var night in new[] { false, true })
            {
                const int height = 1500;
                using var renderer = new RgbaImageRenderer((uint)width, height);
                var chrome = await SettingsPageCaptureTests.Loaded(renderer, page, night, width, height);
                chrome.Settings.RestoreOpenGroups(["jobs"]);
                var screen = new SessionsScreen([], "test", Live.At);
                chrome.Render(screen, new RectF32(0, 0, width, height));
                chrome.Render(screen, new RectF32(0, 0, width, height));
                if (Dir() is { } dir)
                {
                    File.WriteAllBytes(Path.Combine(dir, $"settings-jobs-{(auto ? "after" : "before")}-{width}-{(night ? "night" : "standard")}.png"), PngWriter.Encode(renderer.Surface.Pixels, width, height));
                }
            }
        }
    }

    [Fact]
    public async Task TheFrameTimeWithEveryGroupOpenAndWithAllFoldedIsRecorded()
    {
        using var renderer = new RgbaImageRenderer(1600, 900);
        // The node's real settings in their real groups, with the conditions taken off so every row is drawn: the most the page can ever draw, and the
        // same rows the ungrouped page's numbers have (docs/measurements/pil1896-settings.md).
        var real = SettingsPageCaptureTests.RealPage();
        var groups = real.Settings.Select(s => s.Group).OfType<string>().Distinct()
            .Select(key => new SettingGroup(key, $"Group {key}", "What the settings of this group decide, in a line as long as the node's own")).ToArray();
        groups.Length.ShouldBeGreaterThan(5);
        var page = real with { Groups = groups, Settings = [.. real.Settings.Select(s => s with { Condition = null })] };
        var chrome = await SettingsPageCaptureTests.Loaded(renderer, page, night: false, 1600, 900);
        var screen = new SessionsScreen([], "test", Live.At);
        var lines = new List<string>();
        foreach (var open in new[] { true, false })
        {
            chrome.Settings.RestoreOpenGroups(open ? page.Groups.Select(g => g.Key) : []);
            for (var i = 0; i < 40; i++)
            {
                chrome.Render(screen, new RectF32(0, 0, 1600, 900));
            }
            var best = double.MaxValue;
            for (var i = 0; i < 15; i++)
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                chrome.Render(screen, new RectF32(0, 0, 1600, 900));
                best = Math.Min(best, watch.Elapsed.TotalMilliseconds);
            }
            lines.Add($"settings page, {page.Settings.Length} rows, {(open ? "every group open" : "all groups folded")}, 1600x900: best frame {best:F1} ms");
            best.ShouldBeLessThan(AdmissionViewsTests.FrameBudgetMs);
        }
        foreach (var line in lines)
        {
            TestContext.Current.SendDiagnosticMessage(line);
        }
        if (Dir() is { } dir)
        {
            File.WriteAllLines(Path.Combine(dir, "settings-groups-frame-time.txt"), lines);
        }
    }
}
