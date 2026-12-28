using Pilot.Commands;
using Pilot.Contracts;
using Pilot.Ui;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// Pilot #1699: a card held for an investigator is filed open in Handled and is silent in every client until the investigator rings it: no For-you
/// card, no bell count, no notification, no toast, and no "open card" in <c>pilot status</c>.
/// </summary>
public sealed class HeldCardSilentGuiTests
{
    private static CardRow Held() => new()
    {
        Id = "h1", Bin = CardBin.Handled, Kind = "worker-idle", Subject = "flight/PIL1/node", Title = "PIL1's worker is idle", Summary = "Held for an investigator.",
        At = Live.At, State = CardState.Open,
    };

    private static CardRow Ringing() => Held() with { Id = "r1", Bin = CardBin.Ring, Title = "PIL2's PR is red" };

    [Fact]
    public void AnOpenHeldCardIsNoOpenCardNoBellCountAndNoNotification()
    {
        var screen = CardsScreen.From([Held()]);
        screen.Open.ShouldBeEmpty();

        var host = new NotificationsHost();
        host.Sync(screen.Open, _ => null, Live.At);

        host.Feed.BellCount.ShouldBe(0);
        host.History.ShouldBeEmpty();
        host.Bell.Count.ShouldBe(0);
        host.HandleTint.ShouldBe(HandleTints.Neutral);

        var merged = CardsScreen.Merge([(null, screen)], null);
        merged.Open.ShouldBeEmpty();
    }

    [Fact]
    public void ARungCardNextToAHeldOneIsTheOnlyOneCounted()
    {
        var screen = CardsScreen.From([Held(), Ringing()]);

        screen.Open.ShouldHaveSingleItem().Id.ShouldBe("r1");
        var host = new NotificationsHost();
        host.Sync(screen.Open, _ => null, Live.At);
        host.Feed.BellCount.ShouldBe(1);
    }

    [Fact]
    public void ACardHeldForARetryIsInNoHandledListOpenOrClosed()
    {
        var retry = Held() with { Held = new CardHeld { Bin = CardBin.ForYou, By = CardHeld.Retry, Why = "a fixer works on the PR" } };
        var closed = retry with { Id = "h2", State = CardState.Closed };
        var said = Held() with { Id = "h3", State = CardState.Closed, Kind = "card-resolved" };

        CardsScreen.From([retry, closed, said]).Handled.ShouldHaveSingleItem().Id.ShouldBe("h3");

        var snapshot = new SnapshotEvent { Seq = 1, At = Live.At, Stream = "s", Sessions = [], Notes = [], Flights = [], Legs = [], Cards = [retry, closed, said] };
        PilotCommand.Cards(snapshot, all: true).ShouldNotContain("h1");
        CardsMarkdown.Build(snapshot, all: true).ShouldNotContain("h2");
    }

    [Fact]
    public void PilotStatusCountsNoOpenCardForAHeldOne()
    {
        var held = new SnapshotEvent { Seq = 1, At = Live.At, Stream = "s", Sessions = [], Notes = [], Flights = [], Legs = [], Cards = [Held()] };
        PilotCommand.Status(held).ShouldNotContain("open card");
        StatusMarkdown.Build(held).ShouldNotContain("open card");

        var rung = held with { Cards = [Held(), Ringing()] };
        PilotCommand.Status(rung).ShouldContain("1 open card (1 ringing)");
    }
}
