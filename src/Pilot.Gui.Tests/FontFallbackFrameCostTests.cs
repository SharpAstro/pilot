using System.Diagnostics;
using System.Globalization;
using DIR.Lib;
using Pilot.Contracts;
using Pilot.Ui;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// What the emoji fallback adds to a Flights frame (PIL1966), measured so noise cannot pass for cost: one chrome with the window's resolver and one with
/// none, both warmed past tiered JIT, then timed frames alternate with, without, with, without, so a slow moment of the machine lands on both; each
/// keeps its best of 15 and the line says both and their difference. The bound is a generous ratio on the best frames, not a figure.
/// </summary>
public sealed class FontFallbackFrameCostTests
{
    [Fact]
    public void TheFallbackAddsNoMeasurableCostToARepeatFlightsFrame()
    {
        var data = PageData.For("many");
        var bounds = new RectF32(0, 0, 1400, 900);
        var designs = PageTextOverlapTests.DesignsOf(data, "designs");
        using var withRenderer = new RgbaImageRenderer(1400, 900);
        using var withoutRenderer = new RgbaImageRenderer(1400, 900);

        var chromes = new PilotChrome<RgbaImage>[2];

        Action FrameOf(RgbaImageRenderer renderer, bool fallback)
        {
            var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
            chrome.Play.ShowEverything();
            chrome.MeasureFixedWords();
            chrome.Show(PilotPage.Flights);
            // Render applies the resolver again every frame, so the off arm is the chrome's own seam, not a one-off null.
            chrome.FallbackOff = !fallback;
            chromes[fallback ? 0 : 1] = chrome;
            return () => chrome.Render(data.Sessions, data.Flights, data.Cards, data.Jobs, data.Fleet, data.Repos, data.PullRequests, bounds, data.Machines, null, data.Spend, designs);
        }

        var with = FrameOf(withRenderer, true);
        var without = FrameOf(withoutRenderer, false);
        for (var i = 0; i < 40; i++)
        {
            with();
            without();
        }
        // The arms differ after their frames: the "without" chrome holds no resolver on the page and rail, the "with" one holds it (where the machine has an emoji face).
        chromes[1].Flights.FontFallback.ShouldBeNull();
        chromes[1].Rail.FontFallback.ShouldBeNull();
        if (FontResolver.ResolveEmojiFont().Length > 0)
        {
            chromes[0].Flights.FontFallback.ShouldNotBeNull();
            chromes[0].Rail.FontFallback.ShouldNotBeNull();
        }
        double bestWith = double.MaxValue, bestWithout = double.MaxValue;
        for (var i = 0; i < 15; i++)
        {
            var watch = Stopwatch.StartNew();
            with();
            bestWith = Math.Min(bestWith, watch.Elapsed.TotalMilliseconds);
            watch.Restart();
            without();
            bestWithout = Math.Min(bestWithout, watch.Elapsed.TotalMilliseconds);
        }
        var line = string.Create(CultureInfo.InvariantCulture, $"fallback frame cost | Flights | 1400 wide | best of 15 alternating: with {bestWith:F1} ms, without {bestWithout:F1} ms, difference {bestWith - bestWithout:F1} ms");
        TestContext.Current.TestOutputHelper?.WriteLine(line);
        bestWith.ShouldBeLessThan(bestWithout * 2 + 5, line);
    }
}
