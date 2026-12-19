using DIR.Lib;
using Pilot.Contracts;
using Pilot.Ui;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// What a page's first frame fits (PIL1443), counted and not timed: the text of the rows in or near view only, and none of the chrome's fixed
/// words (the rail's glyphs, the header's switches, the panel's heading), which the host fits before the first frame (MeasureFixedWords).
/// </summary>
public sealed class FirstFrameCostTests
{
    private static PilotChrome<RgbaImage> Chrome(RenderCostTests.CountingRenderer renderer) =>
        new(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };

    private static readonly string[] FixedWords = ["Night @12", "Autopilot @12", "In play @12", "Everything @12", "Nothing waits on you @16"];

    [Fact]
    public void TheChromesFixedWordsAreFittedBeforeTheFirstFrame()
    {
        using var renderer = new RenderCostTests.CountingRenderer(1400, 900);
        var chrome = Chrome(renderer);
        chrome.MeasureFixedWords();
        renderer.Fitted.ShouldBeGreaterThan(PilotChrome<RgbaImage>.Pages.Count, "the rail's glyphs and the words are fitted by the warm-up");
        renderer.Reset();

        chrome.Show(PilotPage.Home);
        chrome.Render(new SessionsScreen([], "test", Live.At), null, CardsScreen.From([]), new RectF32(0, 0, 1400, 900));

        var fitted = renderer.FittedTexts;
        foreach (var word in FixedWords)
        {
            fitted.ShouldNotContain(word, "the first frame fits none of the chrome's fixed words");
        }
        foreach (var page in PilotChrome<RgbaImage>.Pages)
        {
            fitted.ShouldNotContain(f => f.StartsWith(page.Icon, StringComparison.Ordinal), $"the rail's {page.Label} glyph is fitted before the first frame");
        }
    }

    [Fact]
    public void AFirstFrameOfTwoThousandSessionsFitsTheRowsInViewOnly()
    {
        var rows = Enumerable.Range(0, 2000).Select(i => PageData.Row($"s{i:00000}00", $"de1-pil{380 + i % 77}-worker-{i}", (SessionState)(i % 3)) with
        {
            Repo = "pilot", Role = (SessionRole)(i % 6), Flight = $"PIL{380 + i % 77}", Leg = "overlap-check", Model = "claude-opus-5-5",
        }).ToList();
        var screen = new SessionsScreen(SessionLine.Build(rows, PageData.Now), "test", PageData.Now);
        using var renderer = new RenderCostTests.CountingRenderer(1400, 900);
        var chrome = Chrome(renderer);
        chrome.MeasureFixedWords();
        chrome.Show(PilotPage.Sessions);
        renderer.Reset();

        chrome.Render(screen, null, CardsScreen.Empty, new RectF32(0, 0, 1400, 900));

        // A screenful is 14 rows at 54 high; the window is three of them, each row 9 cells of one to three texts.
        chrome.Sessions.RowsWithCells.ShouldBeLessThanOrEqualTo(60, "only the rows in or near view are built");
        renderer.Fitted.ShouldBeLessThan(60 * 12, "the rest of the 2,000 rows' text is not fitted");
        // The rows scrolled into view are built then, and kept.
        // Counted by RowBuilds, which a blank row raises too: a window that shrank on the second frame would turn built rows into blanks.
        var before = chrome.Sessions.RowBuilds;
        var cells = chrome.Sessions.RowsWithCells;
        chrome.Render(screen, null, CardsScreen.Empty, new RectF32(0, 0, 1400, 900));
        chrome.Sessions.RowBuilds.ShouldBe(before, "a repeat frame builds no row, blank or built");
        chrome.Sessions.RowsWithCells.ShouldBe(cells, "a repeat frame builds no cells");
    }

    [Fact]
    public void AFirstFrameOfThreeHundredCardsFitsTheCardsInViewOnly()
    {
        CardRow Card(int i) => new()
        {
            Id = $"c{i}", Bin = CardBin.ForYou, Kind = "leg-failed", Subject = $"flight/PIL{i}/leg", Title = $"PIL{i}/leg failed", Summary = $"The leg {i} failed: " + RenderCostTests.Prose(80),
            At = DateTimeOffset.UnixEpoch, State = CardState.Open,
        };
        var cards = CardsScreen.From([.. Enumerable.Range(0, 300).Select(Card)]);
        using var renderer = new RenderCostTests.CountingRenderer(1400, 900);
        var chrome = Chrome(renderer);
        chrome.MeasureFixedWords();
        chrome.Show(PilotPage.Home);
        renderer.Reset();

        chrome.Render(new SessionsScreen([], "test", Live.At), null, cards, new RectF32(0, 0, 1400, 900));

        chrome.ShowsCards.ShouldBeTrue();
        TestContext.Current.TestOutputHelper?.WriteLine($"{renderer.Fitted} fitted, {renderer.Asked} asked");
        // Each card costs some tens of texts when fitted; 300 of them would be thousands.
        renderer.Fitted.ShouldBeLessThan(1500, "the panel fits the text of the cards in or near view, not of all 300");
    }
}
