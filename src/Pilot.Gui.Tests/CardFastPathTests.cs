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
    public void TheCardAToastsClickOpenedShowsUnderThePointerThatClickedIt()
    {
        // SE1, 2026-12-17: the toast sits at the bottom right, so the click left the pointer over the panel; the panel held still under it, and the card
        // stood as a dot beside "1 ringing" for about 10 s while the log said it was shown.
        using var renderer = new RgbaImageRenderer(1280, 700);
        var chrome = Chrome(renderer);
        chrome.Notifications.State = BarStates.Docked;
        var before = CardsScreen.From([Card("h1") with { Bin = CardBin.Handled, State = CardState.Closed }]);
        Draw(chrome, before, 1280);
        var bar = chrome.CardsBounds.ShouldNotBeNull();
        var over = (X: bar.X + bar.Width / 2f, Y: bar.Y + bar.Height - 60f);
        // As the window's router hands it: the panel reads the pointer itself.
        chrome.Cards.Pointer = over;
        Draw(chrome, before, 1280);

        var raised = CardsScreen.From([Card("h1") with { Bin = CardBin.Handled, State = CardState.Closed }, Card("c7")]);
        Draw(chrome, raised, 1280);
        chrome.ShowsLinkedCard("c7").ShouldBeFalse("a card nobody asked for waits while the pointer is over the panel");

        chrome.OpenLink(Link(PilotLink.ForCard("c7"))).ShouldBeNull();
        chrome.ShowsLinkedCard("c7").ShouldBeFalse("opened, and no frame has drawn it yet");
        // The hand still on the mouse: a pixel's move ends the highlight before the next frame, and the card shows all the same.
        chrome.Cards.Pointer = (over.X + 1f, over.Y);
        chrome.HandleInput(new InputEvent.MouseMove(over.X + 1f, over.Y));
        chrome.Cards.HighlightedCard.ShouldBeNull();
        Draw(chrome, raised, 1280);
        chrome.ShowsLinkedCard("c7").ShouldBeTrue();
    }

    [Fact]
    public void ACardTheFeedHeldThenClosedLeavesThePanelAndNeedYou()
    {
        // SE1, 2026-12-14: PDF613c14, opened by its link, answered at 07:53 and closed, stood open on the panel until 09:42: a closed Ring card is in
        // none of the feed's lists, so the fetched copy, read open at 07:33, was added back every frame, and every press on it was refused.
        var clock = new StepClock();
        var fetch = new LinkCardFetch(Link(PilotLink.ForCard("c7")), clock);
        using var renderer = new RgbaImageRenderer(900, 700);
        var chrome = Chrome(renderer);
        fetch.Complete(new CardLookup(Card("c7"), null));
        Draw(chrome, fetch.Merge(null));
        chrome.Notifications.Feed.NeedsYou.Count.ShouldBe(1);

        var open = CardsScreen.From([Card("c7"), Card("c8")]);
        fetch.Merge(open).ShouldBeSameAs(open);

        // Answered a second later: the node closed it, and the feed's view holds it nowhere.
        clock.Advance(TimeSpan.FromSeconds(1));
        var closed = CardsScreen.From([Card("c7") with { State = CardState.Closed }, Card("c8")]);
        closed.Open.Select(c => c.Id).ShouldBe(["c8"]);
        closed.Handled.ShouldBeEmpty("a closed Ring card is no Handled line");
        var drawn = fetch.Merge(closed).ShouldNotBeNull();
        drawn.ShouldBeSameAs(closed, "the feed held the card: its close is the card's, the copy is not added back");
        Draw(chrome, drawn);
        chrome.Notifications.Feed.NeedsYou.Select(n => n.Title).ShouldBe(["A card"], "c8 alone");

        // Handed over for good, well inside the stand-in bound: no view the feed sends brings the copy back, not even none at all.
        fetch.Merge(null).ShouldBeNull();
        fetch.Merge(CardsScreen.Empty).ShouldBeSameAs(CardsScreen.Empty);
    }

    [Fact]
    public void ACopyReadClosedStaysAmongTheHandledLinesPastTheBound()
    {
        // A link to a card closed already: the copy says what became of it, which stays true, so the bound does not take it away while it is read.
        var clock = new StepClock();
        var fetch = new LinkCardFetch(Link(PilotLink.ForCard("c2")), clock);
        fetch.Complete(new CardLookup(Card("c2") with { State = CardState.Closed }, null));
        clock.Advance(LinkCardFetch.StandIn + TimeSpan.FromMinutes(5));
        fetch.Merge(CardsScreen.From([Card("c1")])).ShouldNotBeNull().Handled.Select(c => c.Id).ShouldBe(["c2"]);
    }

    [Fact]
    public void AFetchedCardTheFeedNeverHoldsStandsInNoLongerThanItsBound()
    {
        // The card closed before the first snapshot (or is on a node the window does not show): the copy stands in while the feed may still be
        // filling, then goes, for good.
        var clock = new StepClock();
        var fetch = new LinkCardFetch(Link(PilotLink.ForCard("c7")), clock);
        fetch.Complete(new CardLookup(Card("c7"), null));
        var without = CardsScreen.From([Card("c8")]);

        fetch.Merge(without).ShouldNotBeNull().Open.Select(c => c.Id).ShouldBe(["c7", "c8"]);
        clock.Advance(LinkCardFetch.StandIn);
        fetch.Merge(without).ShouldNotBeNull().Open.Select(c => c.Id).ShouldBe(["c7", "c8"], "at the bound it still stands in");
        clock.Advance(TimeSpan.FromSeconds(1));
        fetch.Merge(without).ShouldBeSameAs(without);
        fetch.Merge(null).ShouldBeNull("the copy is not shown again, not even with no view at all");
    }

    [Fact]
    public void AMergedCardInTheFeedIsHeldByIt()
    {
        // A card whose PR merged lingers in the feed's Merged list for a few seconds: that is the feed holding it, and the copy steps aside.
        var fetch = new LinkCardFetch(Link(PilotLink.ForCard("c7")), new StepClock());
        fetch.Complete(new CardLookup(Card("c7"), null));
        var lingering = new CardsScreen([Card("c8")], []) { Merged = [Card("c7") with { State = CardState.Closed }] };
        fetch.Merge(lingering).ShouldBeSameAs(lingering);
        fetch.Merge(CardsScreen.Empty).ShouldBeSameAs(CardsScreen.Empty, "handed over");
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
        fetch.Complete(new CardLookup(null, "card c99 is not on this node (try --node <name>)", true));

        fetch.Refusal.ShouldNotBeNull();
        var said = chrome.SayCardRefused("c99");
        Draw(chrome, null);
        said.ShouldContain("does not hold card c99");
        said.ShouldNotContain("--node", Case.Insensitive, "a window has no such flag");
        said.ShouldContain("Handled");
        chrome.Notifications.History.Select(n => n.Title).ShouldContain("That card is not here");
        fetch.Merge(null).ShouldBeNull();
    }

    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    // A fake node per name: the send records that it was asked and answers as told.
    private sealed class FakeNodes
    {
        public readonly List<string> Asked = [];
        public readonly Dictionary<string, Func<string, Task<CardLookup>>> Known = [];

        public LinkCardFetch.Send? For(string? node)
        {
            var key = node ?? "own";
            return Known.TryGetValue(key, out var answer)
                ? (id, _) =>
                {
                    Asked.Add($"{key}:{id}");
                    return answer(id);
                }
                : null;
        }
    }

    [Fact]
    public async Task AnOwnNodeLinkAsksThisWindowsClientAndNoOther()
    {
        var nodes = new FakeNodes();
        nodes.Known["own"] = id => Task.FromResult(new CardLookup(Card(id), null));
        nodes.Known["DE1"] = id => Task.FromResult(new CardLookup(Card(id), null));
        var fetch = new LinkCardFetch(Link(PilotLink.ForCard("c7")), new StepClock());
        await fetch.TryAsk(nodes.For, Deadline).ShouldNotBeNull();
        nodes.Asked.ShouldBe(["own:c7"]);
        fetch.Answer.ShouldNotBeNull().Card.ShouldNotBeNull().Id.ShouldBe("c7");
        fetch.TryAsk(nodes.For, Deadline).ShouldBeNull("asked once");
    }

    [Fact]
    public async Task ANodeLinkAsksThatNodesClientNeverThisWindows()
    {
        var nodes = new FakeNodes();
        nodes.Known["own"] = id => Task.FromResult(new CardLookup(null, "wrong node", true));
        nodes.Known["DE1"] = id => Task.FromResult(new CardLookup(Card(id), null));
        var fetch = new LinkCardFetch(Link(PilotLink.ForCard("c7") + "?node=DE1"), new StepClock());
        await fetch.TryAsk(nodes.For, Deadline).ShouldNotBeNull();
        nodes.Asked.ShouldBe(["DE1:c7"]);
        fetch.Refusal.ShouldBeNull();
        fetch.Merge(null).ShouldNotBeNull().Open.Select(c => c.Id).ShouldBe(["c7"]);
    }

    [Fact]
    public async Task AnUnknownPeerFallsBackToTheSnapshotWaitAndIsAskedOnceItIsKnown()
    {
        var nodes = new FakeNodes();
        var clock = new StepClock();
        var link = Link(PilotLink.ForCard("c7") + "?node=DE1");
        var fetch = new LinkCardFetch(link, clock);
        var pending = new PendingLink(link, clock);

        fetch.TryAsk(nodes.For, Deadline).ShouldBeNull("DE1 is not known yet: nothing is asked");
        fetch.Asked.ShouldBeFalse();
        fetch.Refusal.ShouldBeNull();
        pending.IsDue(null).ShouldBeFalse("the link keeps waiting for the snapshot");

        nodes.Known["DE1"] = id => Task.FromResult(new CardLookup(Card(id), null));
        await fetch.TryAsk(nodes.For, Deadline).ShouldNotBeNull();
        nodes.Asked.ShouldBe(["DE1:c7"]);
        pending.IsDue(fetch.Merge(null)).ShouldBeTrue();
    }

    [Fact]
    public async Task AnUnreachableNodeAndAGrantRefusalLeaveTheLinkToTheSnapshotWait()
    {
        var link = Link(PilotLink.ForCard("c7"));

        // The node is down (the window started while it is still starting): the connection is refused.
        var down = new FakeNodes();
        down.Known["own"] = _ => throw new HttpRequestException("connection refused");
        var fetchDown = new LinkCardFetch(link, new StepClock());
        await fetchDown.TryAsk(down.For, Deadline).ShouldNotBeNull();
        fetchDown.Answer.ShouldNotBeNull().Card.ShouldBeNull();
        fetchDown.Refusal.ShouldBeNull("could not ask is not a no");

        // A peer this user holds no grant on answers 403: not the node's answer about the card.
        var peer = new FakeNodes();
        peer.Known["own"] = _ => Task.FromResult(new CardLookup(null, "a command from the LAN needs a grant", false));
        var fetchPeer = new LinkCardFetch(link, new StepClock());
        await fetchPeer.TryAsk(peer.For, Deadline).ShouldNotBeNull();
        fetchPeer.Refusal.ShouldBeNull();

        // Neither drops the link: it waits for the snapshot, which holds the card.
        var pending = new PendingLink(link, new StepClock());
        pending.IsDue(fetchDown.Merge(null)).ShouldBeFalse();
        pending.IsDue(fetchPeer.Merge(new CardsScreen([Card("c1")], []))).ShouldBeFalse();
        pending.IsDue(new CardsScreen([Card("c7"), Card("c1")], [])).ShouldBeTrue();
    }

    [Fact]
    public async Task AnUnknownCardIsSaidOnceAndTheLinkIsDropped()
    {
        var nodes = new FakeNodes();
        nodes.Known["own"] = id => Task.FromResult(new CardLookup(null, $"card {id} is not on this node", true));
        var link = Link(PilotLink.ForCard("c99"));
        var fetch = new LinkCardFetch(link, new StepClock());
        await fetch.TryAsk(nodes.For, Deadline).ShouldNotBeNull();
        fetch.Refusal.ShouldNotBeNull();
        fetch.RefusalSaid.ShouldBeFalse();

        using var renderer = new RgbaImageRenderer(900, 700);
        var chrome = Chrome(renderer);
        // The window's frame says it once, then marks it said, so the next frame does not say it again.
        if (fetch is { Refusal: not null, RefusalSaid: false })
        {
            fetch.RefusalSaid = true;
            chrome.SayCardRefused("c99");
        }
        fetch.RefusalSaid.ShouldBeTrue();
        chrome.Notifications.History.Count(n => n.Title == "That card is not here").ShouldBe(1);
    }

    [Fact]
    public void TheShownTimeCountsFromTheStartTheCallerNames()
    {
        var clock = new StepClock();
        clock.Advance(TimeSpan.FromSeconds(5));
        var fetch = new LinkCardFetch(Link(PilotLink.ForCard("c7")), clock, "start", startedAt: 0);
        fetch.Complete(new CardLookup(Card("c7"), null));
        fetch.ShownLine().ShouldBe("link card c7 shown 5000 ms after start");
    }

    [Fact]
    public void AFrameIsAwaitedFromTheLinksOpeningUntilItShowsTheCardOrTheTimeIsUp()
    {
        var clock = new StepClock();
        var shown = new LinkCardFetch(Link(PilotLink.ForCard("c7")), clock);
        shown.AwaitsShown.ShouldBeFalse("the link has not opened");
        shown.NoteOpened();
        shown.AwaitsShown.ShouldBeTrue();
        shown.ShownLine().ShouldNotBeNull();
        shown.AwaitsShown.ShouldBeFalse("said once");

        // A window too narrow for the panel draws no card; made wider minutes later, it must not log those minutes as the click's.
        var never = new LinkCardFetch(Link(PilotLink.ForCard("c7")), clock);
        never.NoteOpened();
        clock.Advance(LinkCardFetch.ShownWithin);
        never.AwaitsShown.ShouldBeTrue();
        clock.Advance(TimeSpan.FromMilliseconds(1));
        never.AwaitsShown.ShouldBeFalse();
    }

    [Fact]
    public void TheSnapshotTakesTheCardOverWithTheHighlightKeptWhereverItsRowFalls()
    {
        var fetch = new LinkCardFetch(Link(PilotLink.ForCard("c7")), new StepClock());
        using var renderer = new RgbaImageRenderer(900, 700);
        var chrome = Chrome(renderer);
        fetch.Complete(new CardLookup(Card("c7"), null));
        Draw(chrome, fetch.Merge(null));
        chrome.OpenLink(Link(PilotLink.ForCard("c7"))).ShouldBeNull();
        chrome.Cards.HighlightedCard.ShouldBe("c7");

        // The snapshot holds newer cards ahead of c7, so its row is not first; the highlight (and so the scroll) follows the card, which is not
        // opened a second time and shown twice.
        var snapshot = CardsScreen.From([Card("c8") with { At = Now.AddMinutes(5) }, Card("c9") with { At = Now.AddMinutes(4) }, Card("c7")]);
        var drawn = fetch.Merge(snapshot).ShouldNotBeNull();
        drawn.ShouldBeSameAs(snapshot);
        drawn.Open.Count(c => c.Id == "c7").ShouldBe(1);
        Draw(chrome, drawn);
        chrome.Cards.HighlightedCard.ShouldBe("c7");
    }

    [Fact]
    public void CapturesOfTheFetchedCardAndARefusalAtNarrowAndWideWindowsInStandardAndNight()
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

                    // The node's own "not on this node", said in the panel at once (R2.1).
                    using var refusedRenderer = new RgbaImageRenderer((uint)width, 700);
                    var refusedChrome = Chrome(refusedRenderer);
                    refusedChrome.SayCardRefused("c9999");
                    Draw(refusedChrome, null, width);
                    File.WriteAllBytes(Path.Combine(dir, $"card-refused-{mode}-{width}.png"), PngWriter.Encode(refusedRenderer.Surface.Pixels, width, 700));
                }
            }
        }
        finally
        {
            Palette.Current = was;
        }
    }
}
