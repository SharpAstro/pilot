using DIR.Lib;
using Pilot.Contracts;
using Pilot.Ui;
using SharpAstro.Png;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// #1417: the owner pressed "Allow twice as many today" on the toast of DE1's ring card c31745 in another node's window, and the toast read
/// "There is no card c31745". The toast keeps the card it was posted with; the next feed update made a new instance of it, the panel's node
/// table is kept by instance, and so the press went to the window's own node. A card's node is known by its id and raise time too.
/// </summary>
public sealed class ToastNodeTests
{
    private static readonly DateTimeOffset At = new(2026, 11, 27, 23, 20, 0, TimeSpan.Zero);

    private static CardRow Ring(DateTimeOffset at, string title) => new()
    {
        Id = "c31745", Bin = CardBin.Ring, Kind = "investigator-bound", Subject = "node", Title = title, At = at, State = CardState.Open,
        Choices = [new CardChoice { Label = "Allow twice as many today", Verb = Verbs.Answer, Target = "card/c31745" }],
    };

    [Fact]
    public void AnotherNodesCardIsAnsweredOnItsNodeAfterAFeedUpdateAndAfterItLeavesThePanel()
    {
        using var renderer = new RgbaImageRenderer(1, 1);
        var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
        var cards = chrome.Cards;
        var de1 = new NodeMark("192.168.0.79:47731", "192.168.0.79:47731", "DE1", Here: false);
        // DE1's card, and one of this window's own node with the same id: card ids are per node.
        var theirs = Ring(At, "The investigator bound of 16 runs a day is reached");
        var ours = Ring(At.AddMinutes(-3), "A card of this window's node with the same id");
        CardsScreen Panel(params (NodeMark? Node, CardRow Card)[] shown) =>
            CardsScreen.Merge([.. shown.Select(s => (s.Node, CardsScreen.From([s.Card], [], At)))], null);

        cards.Tree(Panel((null, ours), (de1, theirs)));
        cards.NodeOf(theirs).ShouldBe(de1);

        // The next feed update makes new instances of both; the toast still holds the first.
        cards.Tree(Panel((null, ours with { }), (de1, theirs with { })));
        cards.NodeOf(theirs).ShouldBe(de1);
        cards.NodeOf(ours).ShouldBeNull("this window's own card is answered here");

        // DE1's card closed and left the panel: its toast's press still goes to DE1, never to this window's card of the same id.
        cards.Tree(Panel((null, ours with { })));
        cards.NodeOf(theirs).ShouldBe(de1);
    }
}
