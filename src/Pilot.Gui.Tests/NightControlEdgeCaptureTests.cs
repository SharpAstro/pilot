using Console.Lib;
using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using Pilot.Ui;
using SharpAstro.Png;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// #1848 changed night's control edge for every standard button, not only Stop: from the panel mixed 0.6 of the way to Bright (1.9:1 on
/// black) to Bright itself (3.4:1, the 3:1 an edge needs). These captures show that wider change: the night Pull requests page with its
/// Refresh button as it is drawn now, and a strip of standard buttons on each night ground, before and now, written to PILOT_JOB_ARTIFACTS
/// (else beside the test binaries). The edge ratios are asserted, so the strip's two rows cannot pass as the same.
/// </summary>
public sealed class NightControlEdgeCaptureTests
{
    // The night edge on origin/main before #1848: the panel 0.6 of the way to Bright.
    private static RGBAColor32 EdgeBefore => RGBAColor32.Mix(Palette.Night.PanelBg, Palette.Night.Bright, 0.6f);

    private static string ArtifactDir()
    {
        var dir = Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS") is { Length: > 0 } given ? given : Path.Combine(AppContext.BaseDirectory, "captures");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private sealed class StripWidget(Renderer<RgbaImage> renderer) : PixelWidgetBase<RgbaImage>(renderer)
    {
        public Layout.Node Tree { get; set; } = Layout.Builder.Box(0, 0);

        public void Paint(float width, float height)
        {
            BeginFrame();
            RenderLayout(Tree, new RectF32(0, 0, width, height), FontPath, DesignScale.One);
        }
    }

    [Fact]
    public void TheNightEdgeNowMeetsThreeToOneOnEveryGroundAndTheOldOneDidNot()
    {
        var now = UiThemes.For(Palette.Night).Controls.Standard.Edge.ShouldNotBeNull();
        now.ShouldBe(Palette.Night.Bright);
        foreach (var ground in new[] { Palette.Night.Ground, Palette.Night.PanelBg, Palette.Night.RowAltBg })
        {
            Contrast.Ratio(now, ground).ShouldBeGreaterThanOrEqualTo(3.0);
            Contrast.Ratio(EdgeBefore, ground).ShouldBeLessThan(3.0);
        }
    }

    [Theory]
    [InlineData(560)]
    [InlineData(1500)]
    public void TheStripOfStandardButtonsBeforeAndNowIsWritten(int width)
    {
        const int height = 320;
        var p = Palette.Night;
        var theme = UiThemes.For(p);
        // The theme as it was: the same controls with the old edge (night sets Controls itself, so the edge is replaced on the style).
        var before = theme with { Controls = theme.Controls with { Standard = theme.Controls.Standard with { Edge = EdgeBefore } } };
        Layout.Node Row(string label, UiTheme t, RGBAColor32 ground, string groundName) => Layout.Builder.HStack(
                Layout.Builder.Text($"{label} on {groundName}", 13f, p.Bright).WFixed(200f),
                Layout.Builder.Button("Refresh", Layout.ButtonKind.Standard, static () => { }, t),
                Layout.Builder.Button("Merge", Layout.ButtonKind.Standard, static () => { }, t),
                Layout.Builder.Button("Stop", Layout.ButtonKind.Standard, static () => { }, t))
            .WithGap(12f).Pad(12f, 8f).Bg(ground).WStar().HAuto();
        var rows = new List<Layout.Node>();
        foreach (var (ground, name) in new[] { (p.Ground, "Ground"), (p.PanelBg, "PanelBg"), (p.RowAltBg, "RowAltBg") })
        {
            rows.Add(Row("before", before, ground, name));
            rows.Add(Row("now", theme, ground, name));
        }
        using var renderer = new RgbaImageRenderer((uint)width, height);
        var widget = new StripWidget(renderer) { FontPath = SessionsCapture.FontPath, Tree = Layout.Builder.VStack([.. rows]).Bg(p.Ground).Stretch() };
        widget.Paint(width, height);
        File.WriteAllBytes(Path.Combine(ArtifactDir(), $"night-edge-strip-{width}.png"), PngWriter.Encode([.. renderer.Surface.Pixels], width, height));
    }

    [Theory]
    [InlineData(720)]
    [InlineData(1600)]
    public void TheNightPullRequestsPageWithItsRefreshButtonIsWritten(int width)
    {
        PageTime.Zone = TimeZoneInfo.Utc;
        const int height = 260;
        var data = PageData.For("sample");
        using var renderer = new RgbaImageRenderer((uint)width, height);
        var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
        chrome.Cards.Clock = () => Live.At.AddHours(3);
        chrome.Night.On = true;
        chrome.PullRequests.OnRefresh = _ => Task.CompletedTask;
        chrome.Show(PilotPage.PullRequests);
        chrome.Render(data.Sessions, data.Flights, null, data.Jobs, data.Fleet, data.Repos, data.PullRequests, new RectF32(0, 0, width, height));
        File.WriteAllBytes(Path.Combine(ArtifactDir(), $"night-edge-prs-{width}.png"), PngWriter.Encode([.. renderer.Surface.Pixels], width, height));
    }
}
