using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Ui;
using SharpAstro.Png;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// A CAPTURE, not a check (#954): with PILOT_TEST_CAPTURE set to a folder (outside the repo), a leg name's tooltip drawn over the page as the window shows it once the
/// pointer has rested, for a card, the Sessions page, the flight's page, the map and the chat, at a narrow and a wide window, with the long goal, in the standard palette and in
/// Night (the window follows the desktop light mode). Asserts that the page painted a region with the leg's own tip (its three lines, <see cref="LegTip.Text"/>, not a row's brief): a tooltip's box staying inside the window is read off the PNG.
/// </summary>
public sealed class LegTipCaptureTests
{
    private static readonly string[] Pages = ["cards panel", "sessions", "flight page", "flights canvas", "chat"];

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
                    using var prepared = await PageTextOverlapTests.Prepare(page, "long", width, 1f, c =>
                    {
                        c.Night.On = night;
                        // Too narrow to dock, the panel is opened over the page, as its handle does.
                        if (page == "cards panel" && width < 1000)
                        {
                            c.Notifications.State = BarStates.Over;
                        }
                    }, height);
                    var chrome = prepared.Chrome;
                    var data = prepared.Data;
                    var window = new RectF32(0, 0, width, height);
                    var regions = new List<ClickableRegion>();
                    var tips = data.Flights.Lines.Select(l => l.TipOf("overlap-check-with-a-leg-name-that-is-long")?.Text).OfType<string>().ToList();
                    // Draws the window and finds a region in view whose tooltip holds a leg's own three lines, which a row's brief does not.
                    int Find()
                    {
                        chrome.Render(data.Sessions, data.Flights, PageTextOverlapTests.CardsOf(data, page), data.Jobs, data.Fleet, data.Repos, data.PullRequests, window, data.Machines, null, data.Spend, PageTextOverlapTests.DesignsOf(data, page));
                        regions.Clear();
                        if (page == "cards panel")
                        {
                            // A card's own link to its leg: the page beside the panel, and the panel's watchtower line, name the same legs.
                            chrome.Cards.CollectPaintedRegions(regions);
                            regions.RemoveAll(r => r.Result is not HitResult.ButtonHit { Action: var action } || !action.StartsWith("card:", StringComparison.Ordinal));
                        }
                        else
                        {
                            chrome.PageWidget.CollectPaintedRegions(regions);
                        }
                        return regions.FindIndex(r => r.Tooltip is { } tip && tips.Any(t => tip.Contains(t, StringComparison.Ordinal)) && r.Width > 0 && r.Y >= 0 && r.Y < height - 40);
                    }

                    var at = Find();
                    // The chat opens at its end: turned up, a notch at a time and at most to its start, until a message that names a leg is in view.
                    for (var notch = 0; notch < 200 && at < 0 && page == "chat"; notch++)
                    {
                        var (x, y) = (width / 4f, height / 2f);
                        chrome.Chat.ScrollTargetAt(x, y).ShouldNotBeNull("the chat's list scrolls under the pointer").HandleInput(new InputEvent.Scroll(1f, x, y));
                        at = Find();
                    }
                    at.ShouldBeGreaterThanOrEqualTo(0, $"{page} at {width} wide paints no region with a leg's tip");
                    var region = regions[at];
                    chrome.Tooltips.Render(new TooltipRequest(region.Tooltip ?? "", new RectF32(region.X, region.Y, region.Width, region.Height)) { Side = region.TooltipSide ?? Layout.DockSide.Bottom }, window);
                    File.WriteAllBytes(Path.Combine(capture, $"leg-tip-{page.Replace(' ', '-')}-{width}-{(night ? "night" : "standard")}.png"),
                        PngWriter.Encode(prepared.Renderer.Surface.Pixels, width, height));
                }
            }
        }
    }
}
