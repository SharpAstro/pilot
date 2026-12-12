using System.Diagnostics;
using DIR.Lib;
using Pilot.Contracts;
using Pilot.Ui;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>The frame-time measure the admission and Home queue tests share: one implementation, so their numbers are comparable.</summary>
internal static class FrameTiming
{
    private static readonly DateTimeOffset Now = Live.At.AddHours(2);

    /// <summary>
    /// The best frame of each of two screens, measured so that neither is advantaged by going first (#1273: the queued list frame read 52 ms
    /// against 6.5 ms for none queued on CI, where measured in the other order it matched). Both chromes are built and each is warmed with
    /// enough frames that tiered JIT and the first GCs settle; the timed frames then alternate A, B, A, B, so a slow moment of the machine
    /// lands on both, and each screen keeps its best.
    /// </summary>
    internal static (double A, double B) BestFrameMsOf(PilotPage page, FlightsViewMode mode, FlightsScreen a, FlightsScreen b)
    {
        using var rendererA = new RgbaImageRenderer(1600, 900);
        using var rendererB = new RgbaImageRenderer(1600, 900);
        var frameA = FrameOf(rendererA, page, mode, a);
        var frameB = FrameOf(rendererB, page, mode, b);
        // Tier-0 code is promoted after 30 calls plus a background delay, so a handful of frames leave the first screen timed on slow code.
        for (var i = 0; i < 40; i++)
        {
            frameA();
            frameB();
        }
        double bestA = double.MaxValue, bestB = double.MaxValue;
        // The best frame, not the median: a loaded machine (other flights build and test beside this one) only ever adds to a frame's
        // time, so the fastest of several is the page's own cost.
        for (var i = 0; i < 15; i++)
        {
            var watch = Stopwatch.StartNew();
            frameA();
            bestA = Math.Min(bestA, watch.Elapsed.TotalMilliseconds);
            watch.Restart();
            frameB();
            bestB = Math.Min(bestB, watch.Elapsed.TotalMilliseconds);
        }
        return (bestA, bestB);
    }

    internal static Action FrameOf(RgbaImageRenderer renderer, PilotPage page, FlightsViewMode mode, FlightsScreen screen)
    {
        var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
        chrome.Play.ShowEverything();
        chrome.Flights.Mode = mode;
        chrome.Show(page);
        return () => chrome.Render(new SessionsScreen([], "test", Now), screen, CardsScreen.Empty, new JobsScreen([], "test", Now), null, null, new RectF32(0, 0, 1600, 900));
    }
}
