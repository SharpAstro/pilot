using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using Pilot.Ui;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// The cards panel holds still while the pointer is over it: a card raised meanwhile would push the card under the pointer
/// down, and the click meant for it would land on another's button (SE1, 2026-10-25). The new card waits as a dot on the
/// summary line, a card closed meanwhile stays where it was with its buttons dead, and the panel catches up once the
/// pointer leaves.
/// </summary>
public sealed class CardsHoldTests
{
    private static CardRow Card(string id, CardBin bin, string title, int minute) => new()
    {
        Id = id, Bin = bin, Kind = "leg-failed", Subject = "flight/TIA1818/web-header", Title = title,
        At = DateTimeOffset.UnixEpoch.AddMinutes(minute), State = CardState.Open,
        Choices = [new CardChoice { Label = "Start web-header", Verb = Verbs.StartLeg, Target = "flight/TIA1818/web-header" }],
    };

    private static readonly CardRow Older = Card("c1", CardBin.ForYou, "TIA1818 compiles against stale siblings", 1);
    private static readonly CardRow Ringing = Card("c2", CardBin.Ring, "TIA1818 could not start web-header", 2);
    private static readonly CardRow Raised = Card("c3", CardBin.Ring, "PIL222 could not open its PR", 3);

    [Fact]
    public void ACardRaisedUnderThePointerWaitsAsADotAndTheCardsStayPut()
    {
        using var renderer = new RgbaImageRenderer(400, 800);
        var view = new CardsView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath };
        view.Tree(view.Steady(CardsScreen.From([Older, Ringing]), over: false));

        var held = view.Steady(CardsScreen.From([Older, Ringing, Raised]), over: true);

        held.Open.Select(c => c.Id).ShouldBe(["c2", "c1"]);
        held.Summary.ShouldBe("2 ringing · 1 for you");
        Tooltips(view, held).ShouldContain("new: PIL222 could not open its PR");

        // The pointer leaves: the new card takes its place, the newest ring first.
        view.Steady(CardsScreen.From([Older, Ringing, Raised]), over: false).Open.Select(c => c.Id).ShouldBe(["c3", "c2", "c1"]);
    }

    [Fact]
    public void ACardClosedUnderThePointerStaysWhereItWasWithItsButtonsDead()
    {
        using var renderer = new RgbaImageRenderer(400, 800);
        var view = new CardsView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath };
        view.Tree(view.Steady(CardsScreen.From([Older, Ringing]), over: false));

        var held = view.Steady(CardsScreen.From([Older]), over: true);

        held.Open.Select(c => c.Id).ShouldBe(["c2", "c1"]);
        held.Summary.ShouldBe("1 for you");
        var arranged = Arrange(view, held);
        Texts(arranged).ShouldContain("RING · closed");
        Hits(arranged).ShouldNotContain("card:c2:1");
        Hits(arranged).ShouldNotContain("card:c2:dismiss");
        Hits(arranged).ShouldContain("card:c1:1");

        view.Steady(CardsScreen.From([Older]), over: false).Open.Select(c => c.Id).ShouldBe(["c1"]);
    }

    [Fact]
    public void TheCardALinkOpenedIsShownUnderThePointerAndThePanelHoldsFromThere()
    {
        using var renderer = new RgbaImageRenderer(400, 800);
        var view = new CardsView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath };
        view.Tree(view.Steady(CardsScreen.From([Older, Ringing]), over: false));
        var beside = Card("c5", CardBin.Ring, "PIL444 waits on you", 3);
        var raised = CardsScreen.From([Older, Ringing, Raised, beside]);
        view.Tree(view.Steady(raised, over: true));
        view.Shows("c3").ShouldBeFalse("it waits as a dot");

        // The click was on the toast, not on a card here: the whole panel catches up, the other card raised by then too.
        view.Linked = raised.KeyOf(Raised);
        var caughtUp = view.Steady(raised, over: true);
        Tooltips(view, caughtUp).ShouldNotContain(t => t.StartsWith("new: ", StringComparison.Ordinal));
        view.Shows("c3").ShouldBeTrue();
        caughtUp.Open.Select(c => c.Id).ShouldBe(raised.Open.Select(c => c.Id));

        // The hold goes on from what is shown now: the next card waits, and the link's card keeps its live buttons.
        var next = Card("c4", CardBin.Ring, "PIL333 could not start", 4);
        var held = view.Steady(CardsScreen.From([Older, Ringing, Raised, beside, next]), over: true);
        held.Open.Select(c => c.Id).ShouldBe(raised.Open.Select(c => c.Id));
        Tooltips(view, held).ShouldContain("new: PIL333 could not start");
        Hits(Arrange(view, held)).ShouldContain("card:c3:1");
    }

    [Fact]
    public void ALinkLetsItsCardPastTheHoldOnceAndNoLaterCardWithTheSameId()
    {
        var se1 = new NodeMark("node.sock", "node.sock", "SE1", true);
        var de1 = new NodeMark("10.0.0.2:47731", "10.0.0.2:47731", "DE1", false);
        var others = Card("c2", CardBin.Ring, "TIA99 could not start on DE1", 5);
        using var renderer = new RgbaImageRenderer(400, 800);
        var view = new CardsView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath };
        CardsScreen Both(params CardRow[] onDe1) => CardsScreen.Merge([(se1, CardsScreen.From([Older, Ringing])), (de1, CardsScreen.From(onDe1))], null);

        // The link's card is on the panel already when the pointer comes: the link has done its work.
        view.Linked = Both().KeyOf(Ringing);
        view.Tree(view.Steady(Both(), over: false));
        view.Linked.ShouldBeNull();

        // DE1's c2 has the id the link named. It waits, as any card raised under the pointer does.
        var held = view.Steady(Both(others), over: true);
        held.Open.Select(c => c.Title).ShouldBe([Ringing.Title, Older.Title]);
        Tooltips(view, held).ShouldContain("new: TIA99 could not start on DE1");

        // And a link that names SE1's c2 while DE1's waits does not let DE1's through.
        view.Linked = Both(others).KeyOf(Ringing);
        view.Steady(Both(others), over: true).Open.Select(c => c.Title).ShouldBe([Ringing.Title, Older.Title]);
    }

    [Fact]
    public void TheWindowsOwnCardsStayLiveUnderThePointerAsASecondNodeConnects()
    {
        // With one node its cards carry no mark; once DE1 is there too they carry SE1's. They are the same cards.
        var se1 = new NodeMark("node.sock", "node.sock", "SE1", true);
        var de1 = new NodeMark("10.0.0.2:47731", "10.0.0.2:47731", "DE1", false);
        var others = Card("c2", CardBin.Ring, "TIA99 could not start on DE1", 5);
        using var renderer = new RgbaImageRenderer(400, 800);
        var view = new CardsView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath };
        view.Tree(view.Steady(CardsScreen.Merge([(null, CardsScreen.From([Older, Ringing]))], null), over: false));

        var held = view.Steady(CardsScreen.Merge([(se1, CardsScreen.From([Older, Ringing])), (de1, CardsScreen.From([others]))], null), over: true);

        held.Open.Select(c => c.Title).ShouldBe([Ringing.Title, Older.Title]);
        held.Open.Select(c => held.NodeOf(c)?.Name).ShouldBe(["SE1", "SE1"]);
        var arranged = Arrange(view, held);
        Texts(arranged).ShouldNotContain(t => t.Contains("closed", StringComparison.Ordinal));
        Hits(arranged).ShouldContain("card:c2:1");
        // DE1's card of the same id is another card: it alone waits.
        Texts(arranged).Count(t => t == "●").ShouldBe(1);
    }

    private static readonly DateTimeOffset MergedAt = DateTimeOffset.UnixEpoch.AddMinutes(10);

    private static readonly CardRow Ready = Card("c5", CardBin.ForYou, "CON134's PR #135 is ready to merge", 4) with
    {
        Kind = "pr-ready", Subject = "flight/CON134",
        Choices = [new CardChoice { Label = "Merge", Verb = Verbs.Merge, Target = "flight/CON134", Args = ["c39574434"], Status = ChoiceStatus.Passing }],
    };

    // The same card once its PR merged: closed, its Merge reading Merged, lingering on the panel (CardsScreen.MergedLinger).
    private static readonly CardRow Landed = Ready with
    {
        State = CardState.Closed, ClosedAt = MergedAt, Choices = [Ready.Choices[0] with { Status = ChoiceStatus.Merged }],
    };

    [Fact]
    public void AMergeThatLandsUnderThePointerReadsMergedInItsPlaceAndIsNotDrawnTwice()
    {
        // #1801: CON134c11 from DE1 showed twice while the pointer was over the panel: "for you · DE1 · closed" in its place, and "merged" below.
        using var renderer = new RgbaImageRenderer(400, 800);
        var view = new CardsView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath };
        var de1 = new NodeMark("10.0.0.9:47731", "10.0.0.9:47731", "DE1", Here: false);
        view.Tree(view.Steady(CardsScreen.Merge([(de1, CardsScreen.From([Older, Ready]))], null), over: false));

        var held = view.Steady(CardsScreen.Merge([(de1, CardsScreen.From([Older, Landed], now: MergedAt.AddSeconds(1)))], null), over: true);

        held.Open.Select(c => c.Id).ShouldBe(["c5", "c1"]);
        held.Merged.ShouldBeEmpty();
        var arranged = Arrange(view, held);
        Texts(arranged).Count(t => t.StartsWith("merged", StringComparison.Ordinal)).ShouldBe(1);
        Texts(arranged).ShouldContain("merged · DE1");
        Texts(arranged).ShouldNotContain(t => t.Contains("closed", StringComparison.Ordinal));
        Hits(arranged).ShouldNotContain("card:c5:1");
        Hits(arranged).ShouldNotContain("card:c5:dismiss");
        Hits(arranged).ShouldContain("card:c1:1");

        // The pointer leaves: the merge lingers below the open cards, once, with its node, as it does on a panel never held.
        var after = view.Steady(CardsScreen.Merge([(de1, CardsScreen.From([Older, Landed], now: MergedAt.AddSeconds(2)))], null), over: false);
        after.Open.Select(c => c.Id).ShouldBe(["c1"]);
        after.Merged.ShouldHaveSingleItem().Id.ShouldBe("c5");
        Texts(Arrange(view, after)).Count(t => t.StartsWith("merged", StringComparison.Ordinal)).ShouldBe(1);
    }

    [Fact]
    public void AMergeHeldUnderThePointerKeepsReadingMergedAfterTheLingerEndsUntilThePointerLeaves()
    {
        // The owner's #1801 case: Merge pressed and the pointer left resting on the card. Past MergedLinger the card is no longer one of the
        // panel's merged cards, and it must not fall back to "for you · DE1 · closed" with a dead Merge under the pointer (review R1.1).
        using var renderer = new RgbaImageRenderer(400, 800);
        var view = new CardsView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath };
        var de1 = new NodeMark("10.0.0.9:47731", "10.0.0.9:47731", "DE1", Here: false);
        CardsScreen At(TimeSpan after) => CardsScreen.Merge([(de1, CardsScreen.From([Older, Landed], now: MergedAt + after))], null);
        view.Tree(view.Steady(CardsScreen.Merge([(de1, CardsScreen.From([Older, Ready]))], null), over: false));
        view.Tree(view.Steady(At(TimeSpan.FromSeconds(1)), over: true));

        var past = view.Steady(At(CardsScreen.MergedLinger + TimeSpan.FromSeconds(1)), over: true);

        past.Open.Select(c => c.Id).ShouldBe(["c5", "c1"]);
        past.Merged.ShouldBeEmpty();
        past.MergedHere.ShouldHaveSingleItem().Id.ShouldBe("c5");
        var arranged = Arrange(view, past);
        Texts(arranged).ShouldContain("merged · DE1");
        Texts(arranged).ShouldNotContain(t => t.Contains("closed", StringComparison.Ordinal));
        Hits(arranged).ShouldNotContain("card:c5:1");
        Hits(arranged).ShouldNotContain("card:c5:dismiss");

        // The pointer leaves: the linger is over, so the card goes and the panel catches up.
        var after = view.Steady(At(CardsScreen.MergedLinger + TimeSpan.FromSeconds(2)), over: false);
        after.Open.Select(c => c.Id).ShouldBe(["c1"]);
        after.Merged.ShouldBeEmpty();
    }

    [Fact]
    public void AMergedCardAlreadyBelowWhenThePointerCameKeepsItsNodeWhileHeld()
    {
        // HeldTo kept no node for the merged cards, so one held below read "merged" without its "· DE1" (#1801's capture).
        using var renderer = new RgbaImageRenderer(400, 800);
        var view = new CardsView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath };
        var de1 = new NodeMark("10.0.0.9:47731", "10.0.0.9:47731", "DE1", Here: false);
        var screen = CardsScreen.Merge([(de1, CardsScreen.From([Older, Landed], now: MergedAt.AddSeconds(1)))], null);
        view.Tree(view.Steady(screen, over: false));

        var held = view.Steady(screen, over: true);

        held.Merged.ShouldHaveSingleItem().Id.ShouldBe("c5");
        Texts(Arrange(view, held)).ShouldContain("merged · DE1");
    }

    [Fact]
    public void TheFocusedFlightsCardsAndOnlyTheyArePaintedLit()
    {
        using var renderer = new RgbaImageRenderer(400, 800);
        var view = new CardsView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath, Focus = "TIA1818" };
        var other = Raised with { Subject = "flight/PIL222" };

        var lit = Arrange(view, CardsScreen.From([Older, other])).Count(a => a.Node.Background is { } bg && bg == FocusBg);

        // Older is about TIA1818's leg (flight/TIA1818/web-header): lit; PIL222's card is not.
        lit.ShouldBe(1);
        view.Focus = null;
        Arrange(view, CardsScreen.From([Older, other])).Count(a => a.Node.Background is { } bg && bg == FocusBg).ShouldBe(0);
    }

    [Fact]
    public void APressedButtonSaysItIsWorkingAndTheCardTakesNoSecondPressUntilTheNodeAnswers()
    {
        // A Merge on a merge-queue repo is several GitHub calls: seconds in which the button looked dead (SE1, 2026-10-25).
        using var renderer = new RgbaImageRenderer(400, 800);
        var view = new CardsView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath };
        var screen = CardsScreen.From([Ringing]);

        view.NoteWorking("c2", "card:c2:1");
        var working = Arrange(view, screen);
        Texts(working).ShouldContain("Start web-header …");
        Hits(working).ShouldNotContain("card:c2:1");
        Hits(working).ShouldNotContain("card:c2:dismiss");

        view.NoteWorking("c2", null);
        Hits(Arrange(view, screen)).ShouldContain("card:c2:1");
    }

    [Fact]
    public void TheSessionsPageFocusesTheFlightOfItsOpenTranscriptElseOfItsSelectedRow()
    {
        using var renderer = new RgbaImageRenderer(1280, 400);
        var view = new SessionsView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath };
        var screen = new SessionsScreen(SessionLine.Build(
        [
            Live.Row("a1", "se1-tia1818-web-header", SessionState.Working) with { Flight = "TIA1818", Role = SessionRole.Worker },
            Live.Row("b2", "pilot-33", SessionState.Idle),
        ], Live.At), "test", Live.At);
        view.Render(screen, new RectF32(0, 0, 1280, 400));

        foreach (var i in Enumerable.Range(0, screen.Lines.Count))
        {
            while (view.Selected != i)
            {
                view.HandleInput(new InputEvent.KeyDown(view.Selected < i ? InputKey.Down : InputKey.Up, InputModifier.None)).ShouldBeTrue();
            }
            view.FocusFlight.ShouldBe(screen.Lines[i].Row.Flight);
        }
    }

    /// <summary>
    /// A card per waiting dot would run past the panel: the dots are a few with a "+N" past them, so every dot stays inside the
    /// panel however many cards are waiting (DE1, c11514: '●' (2869.1,177 21.7x23.4) reached past its scroll, 2430 + 450). Twelve
    /// waiting cards already trip main's layout at 450 px; fifteen leave margin.
    /// </summary>
    [Fact]
    public void ManyWaitingCardsKeepTheirDotsInsideThePanel()
    {
        using var renderer = new RgbaImageRenderer(450, 800);
        var view = new CardsView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath };
        var shown = Enumerable.Range(1, 9).Select(i => Card($"c{i}", i % 2 == 0 ? CardBin.Ring : CardBin.ForYou, $"TIA18{i} could not start", i)).ToArray();
        view.Tree(view.Steady(CardsScreen.From(shown), over: false));
        const int Waiting = 15;
        var raised = Enumerable.Range(20, Waiting).Select(i => Card($"c{i}", CardBin.Ring, $"PIL{i} could not open its PR", i));

        var held = view.Steady(CardsScreen.From([.. shown, .. raised]), over: true);
        var arranged = Layout.Engine.Arrange(view.Tree(held), new Rect<float>(0, 0, 450, 800), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1.5f));

        TextOverlap.Faults(arranged).Where(f => f.Kind == TextFaultKind.Outside).Select(f => f.Line).ShouldBeEmpty();
        Texts([.. arranged]).Count(t => t == "●").ShouldBe(CardsView<RgbaImage>.WaitingDots);
        Texts([.. arranged]).ShouldContain($"+{Waiting - CardsView<RgbaImage>.WaitingDots}");
    }

    private static readonly RGBAColor32 FocusBg = new(0x26, 0x33, 0x4a, 0xff);

    private static Layout.ArrangedNode<float>[] Arrange(CardsView<RgbaImage> view, CardsScreen screen)
    {
        var renderer = new RgbaImageRenderer(1, 1);
        return [.. Layout.Engine.Arrange(view.Tree(screen), new Rect<float>(0, 0, 300, 800), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f))];
    }

    private static string[] Tooltips(CardsView<RgbaImage> view, CardsScreen screen) =>
        [.. Arrange(view, screen).Select(a => a.Node.Tooltip).OfType<string>()];

    private static string[] Texts(Layout.ArrangedNode<float>[] arranged) =>
        [.. arranged.Select(a => a.Node).OfType<Layout.Node.Leaf>().Select(l => l.Content).OfType<Layout.Content.Text>().Select(t => t.Value)];

    private static string[] Hits(Layout.ArrangedNode<float>[] arranged) =>
        [.. arranged.Select(a => a.Node.Hit).OfType<HitResult.ButtonHit>().Select(h => h.Action)];
}
