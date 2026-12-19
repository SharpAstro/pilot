using System.Diagnostics;
using DIR.Lib;
using Pilot.Contracts;
using Pilot.Ui;
using SharpAstro.Png;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// PIL1896: the Settings page with all of the node's real settings, as the captures and the frame time every leg of the flight compares
/// against. The rows are built from the node's own table (<c>Fixtures/setting-keys.txt</c>, linked from Pilot.Node.Tests, which
/// SettingKeysTests keeps current), so the labels, details, defaults and choices are the real ones. The light Standard follows the desktop (#1745):
/// Standard and Night are drawn. PNGs and the frame time go to PILOT_TEST_CAPTURE_DIR when it is set, else nowhere (a temp folder removed after).
/// </summary>
public sealed class SettingsPageCaptureTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// One row per line of the node's table, each at its default with nothing saved. The columns are the key, live, default, many, label, detail, choices,
    /// group, when and needed (SettingKeysTests writes them); the named ones are asserted, so a column added there fails here instead of shifting the rest.
    /// </summary>
    internal static SettingRow[] RealRows()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "setting-keys.txt");
        var rows = new List<SettingRow>();
        foreach (var line in File.ReadAllLines(path).Where(l => l.Length > 0))
        {
            var parts = line.Split(" | ");
            parts.Length.ShouldBe(10, line);
            parts[7].ShouldStartWith("group=", Case.Sensitive, line);
            parts[8].ShouldStartWith("when=", Case.Sensitive, line);
            parts[9].ShouldStartWith("needed=", Case.Sensitive, line);
            var key = parts[0];
            var made = parts[2]["default=".Length..];
            var choices = parts[6].Length == 0 ? [] : parts[6].Split('/');
            rows.Add(new SettingRow
            {
                Key = key,
                Label = parts[4],
                Detail = parts[5],
                Value = made,
                Source = SettingSources.Default,
                Choices = choices,
                Many = parts[3] == "many=True",
                Group = parts[7]["group=".Length..],
                Condition = ConditionOf(parts[8]["when=".Length..]),
                Needed = parts[9] == "needed=True" ? true : null,
            });
        }
        return [.. rows];
    }

    // The table's short text of a condition, read back: - for none, key=* for any value, key=a|b and key!=a|b.
    private static SettingCondition? ConditionOf(string when)
    {
        if (when == "-")
        {
            return null;
        }
        var not = when.Split("!=");
        if (not.Length == 2)
        {
            return SettingCondition.Not(not[0], not[1].Split('|'));
        }
        var on = when.Split('=');
        on.Length.ShouldBe(2, when);
        return on[1] == "*" ? SettingCondition.Any(on[0]) : SettingCondition.On(on[0], on[1].Split('|'));
    }

    [Fact]
    public void TheRealRowsReadEveryColumnOfTheNodesTable()
    {
        var rows = RealRows().ToDictionary(r => r.Key);
        rows["update-channel"].Choices.ShouldBe(["stable", "beta"]);
        rows["update-channel"].Detail.ShouldEndWith("needs the .NET runtime)");
        (rows["update-channel"].Group, rows["update-channel"].Condition).ShouldBe(("machine", null));
        rows["machine"].Choices.ShouldBeEmpty();
        rows["jobs-per-repo"].Condition.ShouldNotBeNull().IsNot.ShouldBe(["1"]);
        rows["priority-start-limit"].Condition.ShouldNotBeNull().HasValue.ShouldBe(true);
        rows["bench-subscription"].Condition.ShouldNotBeNull().Is.ShouldBe(["on"]);
        rows["bench-subscription"].Needed.ShouldBe(true);
    }

    internal static SettingsPage RealPage(SettingRow[]? rows = null) => new() { File = @"C:\Users\ada\AppData\Local\pilot2\settings.json", Settings = rows ?? RealRows() };

    private static readonly SetupChecks NoChecks = new() { CheckedAt = Live.At, Checks = [] };

    internal static async Task<PilotChrome<RgbaImage>> Loaded(RgbaImageRenderer renderer, SettingsPage page, bool night, int width, int height)
    {
        var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
        chrome.Night.On = night;
        chrome.Settings.Load = _ => Task.FromResult(page);
        chrome.Settings.LoadChecks = (_, _) => Task.FromResult(NoChecks);
        chrome.Show(PilotPage.Settings);
        chrome.Render(new SessionsScreen([], "test", Live.At), new RectF32(0, 0, width, height));
        for (var i = 0; i < 200 && (chrome.Settings.Page is null || chrome.Settings.Checks is null); i++)
        {
            await Task.Delay(25, Ct);
        }
        chrome.Settings.Page.ShouldNotBeNull();
        chrome.Render(new SessionsScreen([], "test", Live.At), new RectF32(0, 0, width, height));
        return chrome;
    }

    internal static string? CaptureDir() =>
        Environment.GetEnvironmentVariable("PILOT_TEST_CAPTURE_DIR") is { Length: > 0 } dir ? Directory.CreateDirectory(dir).FullName : null;

    [Theory]
    [InlineData(760, 9000, false)]
    [InlineData(760, 9000, true)]
    [InlineData(1600, 6000, false)]
    [InlineData(1600, 6000, true)]
    public async Task TheSettingsPageWithAllTheNodesSettingsIsCaptured(int width, int height, bool night)
    {
        using var renderer = new RgbaImageRenderer((uint)width, (uint)height);
        await Loaded(renderer, RealPage(), night, width, height);
        if (CaptureDir() is { } dir)
        {
            File.WriteAllBytes(Path.Combine(dir, $"settings-all-{width}-{(night ? "night" : "standard")}-before.png"), PngWriter.Encode(renderer.Surface.Pixels, width, height));
        }
    }

    [Fact]
    public async Task TheFrameTimeOfTheSettingsPageWithAllRowsIsRecorded()
    {
        using var renderer = new RgbaImageRenderer(1600, 900);
        var chrome = await Loaded(renderer, RealPage(), night: false, 1600, 900);
        var screen = new SessionsScreen([], "test", Live.At);
        for (var i = 0; i < 40; i++)
        {
            chrome.Render(screen, new RectF32(0, 0, 1600, 900));
        }
        // The best frame, not the median: other flights build beside this one and only ever add to a frame's time.
        var best = double.MaxValue;
        for (var i = 0; i < 15; i++)
        {
            var watch = Stopwatch.StartNew();
            chrome.Render(screen, new RectF32(0, 0, 1600, 900));
            best = Math.Min(best, watch.Elapsed.TotalMilliseconds);
        }
        var line = $"settings page, {RealRows().Length} rows, 1600x900: best frame {best:F1} ms";
        TestContext.Current.SendDiagnosticMessage(line);
        if (CaptureDir() is { } dir)
        {
            File.WriteAllText(Path.Combine(dir, "settings-frame-time.txt"), line + Environment.NewLine);
        }
        best.ShouldBeLessThan(AdmissionViewsTests.FrameBudgetMs);
    }
}
