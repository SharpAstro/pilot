using DIR.Lib;
using Pilot.Contracts;
using Pilot.Ui;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// #1716: a card link held by a fresh or handed-off window opens only once its card is in the window's cards, or its 10 s deadline has passed; a
/// part-filled first view holding other cards does not open it. In memory, on a fake clock.
/// </summary>
public sealed class PendingLinkTests
{
    private static readonly DateTimeOffset Now = Live.At.AddHours(2);

    /// <summary>A clock that moves only when told to.</summary>
    private sealed class StepClock : TimeProvider
    {
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _ticks;

        public void Advance(TimeSpan by) => _ticks += by.Ticks;
    }

    private static CardRow Card(string id, CardState state = CardState.Open) => new()
    {
        Id = id, Bin = CardBin.Ring, Kind = "pr-ready", Subject = Verbs.FlightTarget("PIL900"), Title = "A card", At = Now, State = state,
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

    private static void Draw(PilotChrome<RgbaImage> chrome, CardsScreen cards) =>
        chrome.Render(new SessionsScreen([], "test", Now), null, cards, new RectF32(0, 0, 900, 700));

    [Fact]
    public void ACardLinkWaitsPastAFirstViewHoldingOtherCardsAndOpensOnTheViewHoldingIt()
    {
        var clock = new StepClock();
        var pending = new PendingLink(Link(PilotLink.ForCard("c7")), clock);
        using var renderer = new RgbaImageRenderer(900, 700);
        var chrome = Chrome(renderer);
        var first = new CardsScreen([Card("c1")], [Card("c2", CardState.Closed)]);
        var second = new CardsScreen([Card("c1"), Card("c7")], [Card("c2", CardState.Closed)]);

        pending.IsDue(null).ShouldBeFalse();
        clock.Advance(TimeSpan.FromSeconds(1));
        pending.IsDue(first).ShouldBeFalse("a part-filled first view is not the card");
        clock.Advance(TimeSpan.FromSeconds(1));
        pending.IsDue(second).ShouldBeTrue();

        Draw(chrome, second);
        chrome.OpenLink(pending.Link).ShouldBeNull();
        chrome.Notifications.History.ShouldBeEmpty("no 'does not know' toast was posted");
    }

    [Fact]
    public void ACardInTheHandledCardsAlsoOpensTheLink()
    {
        var pending = new PendingLink(Link(PilotLink.ForCard("c2")), new StepClock());
        pending.IsDue(new CardsScreen([Card("c1")], [Card("c2", CardState.Closed)])).ShouldBeTrue();
    }

    [Fact]
    public void ACardThatNeverComesIsSaidMissedOnceTheDeadlinePasses()
    {
        var clock = new StepClock();
        var pending = new PendingLink(Link(PilotLink.ForCard("c99")), clock);
        var cards = new CardsScreen([Card("c1")], []);

        clock.Advance(PendingLink.Deadline - TimeSpan.FromMilliseconds(1));
        pending.IsDue(cards).ShouldBeFalse();
        clock.Advance(TimeSpan.FromMilliseconds(2));
        pending.IsDue(cards).ShouldBeTrue();

        using var renderer = new RgbaImageRenderer(900, 700);
        var chrome = Chrome(renderer);
        Draw(chrome, cards);
        chrome.OpenLink(pending.Link).ShouldNotBeNull().ShouldContain("does not know");
        chrome.Notifications.History.Select(n => n.Title).ShouldContain("That card is not here");
    }

    [Fact]
    public void AHandedOffLinkRestartsTheDeadline()
    {
        var clock = new StepClock();
        var pending = new PendingLink(Link(PilotLink.ForCard("c1")), clock);
        clock.Advance(TimeSpan.FromSeconds(9));
        pending.Replace(Link(PilotLink.ForCard("c2")));
        clock.Advance(TimeSpan.FromSeconds(9));
        pending.IsDue(null).ShouldBeFalse();
        clock.Advance(TimeSpan.FromSeconds(2));
        pending.IsDue(null).ShouldBeTrue();
    }

    [Fact]
    public void ALinkThatNeedsNoCardsOpensAtOnce()
    {
        var clock = new StepClock();
        new PendingLink(Link(PilotLink.ForFlight("TIA1611")), clock).IsDue(null).ShouldBeTrue();
        new PendingLink(Link(PilotLink.ForSession("aaaa0001")), clock).IsDue(null).ShouldBeTrue();
    }
}
