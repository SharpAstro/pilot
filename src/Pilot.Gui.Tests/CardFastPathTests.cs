using DIR.Lib;
using Pilot.Contracts;
using Pilot.Ui;
using SharpAstro.Png;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// PIL1716: a window started with a card link shows the card from the node's card-show answer before any snapshot, takes the snapshot's row over in
/// place, opens the link once, and says a refusal in the panel at once. CPU-rendered, in memory, on a fake clock.
/// </summary>
public sealed class CardFastPathTests
{
    private static readonly DateTimeOffset Now = Live.At.AddHours(2);

    private sealed class StepClock : TimeProvider
    {
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _ticks;

        public void Advance(TimeSpan by) => _ticks += by.Ticks;
    }

    private static CardRow Card(string id, string title = "A card") => new()
    {
        Id = id, Bin = CardBin.Ring, Kind = "pr-ready", Subject = Verbs.FlightTarget("PIL900"), Title = title, At = Now, State = CardState.Open,
    };

    private static PilotLink Link(string text)
    {
        PilotLink.TryParse(text, out var link).ShouldBeTrue();
        return link;
    }

    private static PilotChrome<RgbaImage> Chrome(RgbaImageRenderer renderer)
    {
        var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath, Clock = () => Now };
        chrome.Show(PilotPage.Home);
        return chrome;
    }

    private static void Draw(PilotChrome<RgbaImage> chrome, CardsScreen? cards, float width = 900, float height = 700) =>
        chrome.Render(new SessionsScreen([], "test", Now), null, cards, new RectF32(0, 0, width, height));

    [Fact]
    public void TheFetchedCardShowsBeforeAnySnapshotThenTheSnapshotTakesItOverInPlaceAndTheLinkOpensOnce()
    {
        var clock = new StepClock();
        var link = Link(PilotLink.ForCard("c7"));
        var pending = new PendingLink(link, clock);
        var fetch = new LinkCardFetch(link, clock);
        using var renderer = new RgbaImageRenderer(900, 700);
        var chrome = Chrome(renderer);

        // No snapshot yet and no answer: nothing to show, the link waits.
        fetch.Merge(null).ShouldBeNull();
        pending.IsDue(fetch.Merge(null)).ShouldBeFalse();

        clock.Advance(TimeSpan.FromMilliseconds(180));
        fetch.Complete(new CardLookup(Card("c7"), null));
        var first = fetch.Merge(null).ShouldNotBeNull();
        first.Open.Select(c => c.Id).ShouldBe(["c7"]);
        pending.IsDue(first).ShouldBeTrue();
        Draw(chrome, first);
        chrome.OpenLink(pending.Link).ShouldBeNull();
        fetch.ShownLine().ShouldBe("link card c7 shown 180 ms after start");
        fetch.ShownLine().ShouldBeNull("said once");
        chrome.Cards.HighlightedCard.ShouldBe("c7");

        // The snapshot arrives holding the card: the merge steps aside, the same card stays first, nothing is opened again.
        var snapshot = new CardsScreen([Card("c7"), Card("c8")], []);
        var drawn = fetch.Merge(snapshot).ShouldNotBeNull();
        drawn.ShouldBeSameAs(snapshot);
        Draw(chrome, drawn);
        drawn.Open[0].Id.ShouldBe("c7");
        chrome.Cards.HighlightedCard.ShouldBe("c7");
        chrome.Notifications.History.ShouldBeEmpty("no CardLinkMissed toast was posted");
    }

    [Fact]
    public void AClosedFetchedCardJoinsTheHandledCards()
    {
        var link = Link(PilotLink.ForCard("c2"));
        var fetch = new LinkCardFetch(link, new StepClock(), "hand-off");
        fetch.Complete(new CardLookup(Card("c2") with { State = CardState.Closed }, null));
        var merged = fetch.Merge(new CardsScreen([Card("c1")], [])).ShouldNotBeNull();
        merged.Handled.Select(c => c.Id).ShouldBe(["c2"]);
        fetch.ShownLine().ShouldBe("link card c2 shown 0 ms after hand-off");
    }

    [Fact]
    public void ARefusalIsSaidInThePanelAtOnceInWordsThatSayWhatToDo()
    {
        var link = Link(PilotLink.ForCard("c99"));
        var fetch = new LinkCardFetch(link, new StepClock());
        using var renderer = new RgbaImageRenderer(900, 700);
        var chrome = Chrome(renderer);
        fetch.Refusal.ShouldBeNull();
        fetch.Complete(new CardLookup(null, "The node does not know card c99; it may be on another node. Open the link on that node's window."));

        var said = chrome.SayCardRefused("c99", fetch.Refusal.ShouldNotBeNull());
        Draw(chrome, null);
        said.ShouldContain("does not know card c99");
        chrome.Notifications.History.Select(n => n.Title).ShouldContain("That card is not here");
        fetch.Merge(null).ShouldBeNull();
    }

    [Fact]
    public void ANodeLinkNamesTheNodeItsFetchAsks()
    {
        Link(PilotLink.ForCard("c7") + "?node=DE1").Node.ShouldBe("DE1");
    }

    [Fact]
    public void CapturesOfTheFetchedCardWithALongTitleAtNarrowAndWideWindowsInStandardAndNight()
    {
        if (Environment.GetEnvironmentVariable("PILOT_TEST_CAPTURE") is not { Length: > 0 } capture)
        {
            return;
        }
        var dir = Path.GetDirectoryName(capture) ?? ".";
        var was = Palette.Current;
        try
        {
            foreach (var (mode, palette) in new[] { ("standard", Palette.Standard), ("night", Palette.Night) })
            {
                Palette.Current = palette;
                foreach (var width in new[] { 420, 1400 })
                {
                    using var renderer = new RgbaImageRenderer((uint)width, 700);
                    var chrome = Chrome(renderer);
                    var link = Link(PilotLink.ForCard("c7"));
                    var fetch = new LinkCardFetch(link, new StepClock());
                    fetch.Complete(new CardLookup(Card("c7", "PIL1716 is ready to merge: a toast's click on a closed GUI opens its card in under a second, from the card-show answer and not the first snapshot"), null));
                    Draw(chrome, fetch.Merge(null), width);
                    chrome.OpenLink(link).ShouldBeNull();
                    Draw(chrome, fetch.Merge(null), width);
                    File.WriteAllBytes(Path.Combine(dir, $"card-fast-path-{mode}-{width}.png"), PngWriter.Encode(renderer.Surface.Pixels, width, 700));
                }
            }
        }
        finally
        {
            Palette.Current = was;
        }
    }
}
