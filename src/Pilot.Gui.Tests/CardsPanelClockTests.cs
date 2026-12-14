using DIR.Lib;
using Pilot.Contracts;
using Pilot.Ui;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// #1876: the cards panel's stale mark ("stale 47 d 19 h") read the wall clock, so two paints of one page straddling an hour turn of an
/// open card's age differed by a glyph or two in the panel (DesignPlayerClipTests (Tablet) failed on it). The chrome now hands the panel
/// its own clock: <see cref="PilotChrome{TSurface}.Clock"/>, else the AsOf of the screen the frame is drawn from.
/// </summary>
public sealed class CardsPanelClockTests
{
    private const int W = 1400, H = 900;
    private static readonly DateTimeOffset Now = new(2026, 11, 16, 9, 0, 0, TimeSpan.Zero);

    // The sample's open cards are rung at PageData.Now and one minute before it (03:00 and 02:59 UTC), so the stale mark turns at :59 and :00 of every hour.
    private static readonly DateTimeOffset HourTurn = new(2026, 12, 14, 23, 0, 0, TimeSpan.Zero);

    private static byte[] Paint(Func<DateTimeOffset> clock, bool viaCardsView = false)
    {
        using var renderer = new RgbaImageRenderer(W, H);
        var screen = PageData.WideDesigns(Now, blank: false);
        var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
        if (viaCardsView)
        {
            chrome.Cards.Clock = clock;
        }
        else
        {
            chrome.Clock = clock;
        }
        chrome.Autopilot.OnToggle = _ => Task.FromResult<string?>(null);
        chrome.Show(PilotPage.Designs);
        chrome.Designs.Open("DSN-7");
        chrome.Designs.PickTarget("Tablet").ShouldBeTrue();
        var data = PageData.For("sample");
        chrome.Render(data.Sessions, data.Flights, data.Cards, data.Jobs, data.Fleet, data.Repos, data.PullRequests, new RectF32(0, 0, W, H), data.Machines, null, data.Spend, screen);
        return [.. renderer.Surface.Pixels];
    }

    private static (int Count, (int X, int Y)? First, int MinX) Diff(byte[] a, byte[] b)
    {
        var count = 0;
        (int X, int Y)? first = null;
        var minX = int.MaxValue;
        for (var y = 0; y < H; y++)
        {
            for (var x = 0; x < W; x++)
            {
                var i = (y * W + x) * 4;
                if (a[i] != b[i] || a[i + 1] != b[i + 1] || a[i + 2] != b[i + 2] || a[i + 3] != b[i + 3])
                {
                    count++;
                    first ??= (x, y);
                    minX = Math.Min(minX, x);
                }
            }
        }
        return (count, first, minX);
    }

    private static string PanelWords(Func<DateTimeOffset>? chromeClock, CardRow card, DateTimeOffset asOf)
    {
        var data = PageData.For("sample");
        using var big = new RgbaImageRenderer(W, H);
        var chrome2 = new PilotChrome<RgbaImage>(big, new SessionsView<RgbaImage>(big)) { FontPath = SessionsCapture.FontPath, Clock = chromeClock };
        var sessions = data.Sessions with { AsOf = asOf };
        chrome2.Render(sessions, data.Flights, data.Cards, data.Jobs, data.Fleet, data.Repos, data.PullRequests, new RectF32(0, 0, W, H), data.Machines, null, data.Spend, null);
        return PageButtonFeedbackTests.Words(chrome2.Cards.Tree(CardsScreen.From([card], [])));
    }

    private static CardRow Card() => new() { Id = "c1", Bin = CardBin.ForYou, Kind = "landed", Subject = "flight/X", Title = "title of c1", At = PageData.Now, State = CardState.Open };

    [Fact]
    public void ThePanelsStaleMarkFollowsTheChromesClock()
    {
        var card = Card();
        PanelWords(() => card.At.AddHours(1), card, PageData.Now).ShouldNotContain("stale");
        PanelWords(() => card.At.AddHours(5), card, PageData.Now).ShouldContain("stale 5 h 0 m");
    }

    [Fact]
    public void WithNoClockTheMarkCountsFromTheScreensAsOf()
    {
        var card = Card();
        PanelWords(null, card, card.At.AddHours(1)).ShouldNotContain("stale");
        PanelWords(null, card, card.At.AddHours(5)).ShouldContain("stale 5 h 0 m");
    }

    [Fact]
    public void TwoPaintsAtOneClockAreIdentical()
    {
        Diff(Paint(() => HourTurn), Paint(() => HourTurn)).Count.ShouldBe(0);
    }

    [Fact]
    public void PaintsEitherSideOfAnHourTurnOfTheChromesClockDifferOnlyInTheCardsPanel()
    {
        var before = Paint(() => HourTurn.AddMilliseconds(-1));
        var at = Paint(() => HourTurn);
        var (count, first, minX) = Diff(before, at);
        count.ShouldBeGreaterThan(0, "the stale mark turns from 19 h to 20 h at the turn, so the panel differs");
        // The cards panel is CardsView.Width (300) at the window's right edge.
        minX.ShouldBeGreaterThanOrEqualTo(W - 300, $"{count} pixels differ, the first at {first}");
    }

    [Fact]
    public void TheOldPathReadingAnOverriddenCardsClockStillDiffersAtTheTurn()
    {
        // The reproduction of #1876: the panel's own clock 1 ms either side of the turn.
        var (count, first, minX) = Diff(Paint(() => HourTurn.AddMilliseconds(-1), viaCardsView: true), Paint(() => HourTurn, viaCardsView: true));
        count.ShouldBeGreaterThan(0);
        minX.ShouldBeGreaterThanOrEqualTo(W - 300, $"{count} pixels differ, the first at {first}");
    }
}
