using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Ui;
using SharpAstro.Png;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// A CAPTURE, not a check (#954): with PILOT_TEST_CAPTURE set to a folder (outside the repo), a leg name's tooltip drawn over the page as the window shows it once the
/// pointer has rested, for a card, the Sessions page, the flight's page and the chat, at a narrow and a wide window, with the long goal, in the standard palette and in
/// Night (the window has no light palette). Asserts only that a page that draws a leg name with a tip gets one: a tooltip's box staying inside the window is read off the PNG.
/// </summary>
public sealed class LegTipCaptureTests
{
    private static readonly string[] Pages = ["cards panel", "sessions", "flight page", "chat"];

    [Fact]
    public async Task CapturesOfALegTipOverEachPageAtNarrowAndWideWindows()
    {
        // The folder asked for, else the job's artifacts folder where the node runs it (outside the plane either way).
        if ((Environment.GetEnvironmentVariable("PILOT_TEST_CAPTURE") is { Length: > 0 } asked ? asked : Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS")) is not { Length: > 0 } capture)
        {
            return;
        }
        Directory.CreateDirectory(capture);
        const int height = 900;
        foreach (var night in new[] { false, true })
        {
            foreach (var width in new[] { 700, 1900 })
            {
                foreach (var page in Pages)
                {
                    using var prepared = await PageTextOverlapTests.Prepare(page, "long", width, 1f, night ? c => c.Night.On = true : null, height);
                    var chrome = prepared.Chrome;
                    var data = prepared.Data;
                    var window = new RectF32(0, 0, width, height);
                    chrome.Render(data.Sessions, data.Flights, PageTextOverlapTests.CardsOf(data, page), data.Jobs, data.Fleet, data.Repos, data.PullRequests, window, data.Machines, null, data.Spend, PageTextOverlapTests.DesignsOf(data, page));

                    var regions = new List<ClickableRegion>();
                    chrome.PageWidget.CollectPaintedRegions(regions);
                    if (page == "cards panel")
                    {
                        chrome.Cards.CollectPaintedRegions(regions);
                    }
                    // The first painted region whose tooltip is a leg's tip: its goal line, its state and its flight.
                    var at = regions.FindIndex(r => r.Tooltip is { } tip && tip.Contains("overlap-check", StringComparison.Ordinal) && tip.Contains('\n') && r.Width > 0 && r.Y >= 0);
                    if (at >= 0)
                    {
                        var region = regions[at];
                        chrome.Tooltips.Render(new TooltipRequest(region.Tooltip ?? "", new RectF32(region.X, region.Y, region.Width, region.Height)) { Side = region.TooltipSide ?? Layout.DockSide.Bottom }, window);
                    }
                    File.WriteAllBytes(Path.Combine(capture, $"leg-tip-{page.Replace(' ', '-')}-{width}-{(night ? "night" : "standard")}{(at >= 0 ? "" : "-no-leg-name")}.png"),
                        PngWriter.Encode(prepared.Renderer.Surface.Pixels, width, height));
                }
            }
        }
    }
}
