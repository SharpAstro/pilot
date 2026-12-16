using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using Pilot.Ui;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>A card shows its summary as its body; its raw detail is folded under a toggle, closed until it is clicked, per card.</summary>
public sealed class CardDetailFoldTests
{
    private const string Said = "The leg failed its check; redo it or dismiss the card.";
    private const string Raw = "exit code 1 from dotnet test, 3 failing tests in WidgetTests";

    private static CardRow Card(string id, string? summary, string? detail) => new()
    {
        Id = id, Bin = CardBin.Ring, Kind = "leg-failed", Subject = "flight/PIL1/leg", Title = "PIL1/leg failed", Summary = summary, Detail = detail,
        At = DateTimeOffset.UnixEpoch, State = CardState.Open,
    };

    private static CardsView<RgbaImage> NewView(RgbaImageRenderer renderer) => new(renderer) { FontPath = SessionsCapture.FontPath };

    private static string Words(CardsView<RgbaImage> view, RgbaImageRenderer renderer, CardsScreen screen) =>
        string.Join(" ", Layout.Engine.Arrange(view.Tree(screen), new Rect<float>(0, 0, 400, 1200), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f))
            .Select(a => a.Node).OfType<Layout.Node.Leaf>().Select(l => l.Content).OfType<Layout.Content.Text>().Select(t => t.Value.Trim()));

    private static List<ClickableRegion> Regions(CardsView<RgbaImage> view, CardsScreen screen)
    {
        view.Render(screen, new RectF32(0, 0, 400, 1200));
        var regions = new List<ClickableRegion>();
        view.CollectPaintedRegions(regions);
        return regions;
    }

    private static bool HasToggle(CardsView<RgbaImage> view, CardsScreen screen, string id) =>
        Regions(view, screen).Any(r => r.Result is HitResult.ButtonHit b && b.Action == $"card:{id}:detail");

    private static void Toggle(CardsView<RgbaImage> view, CardsScreen screen, string id) =>
        Regions(view, screen).Single(r => r.Result is HitResult.ButtonHit b && b.Action == $"card:{id}:detail").OnClick.ShouldNotBeNull().Invoke(InputModifier.None);

    [Fact]
    public void ASummaryShowsBeforeTheToggleAndTheDetailWaitsForTheClickThenOpensAndShutsAgain()
    {
        using var renderer = new RgbaImageRenderer(1280, 1200);
        var view = NewView(renderer);
        var screen = CardsScreen.From([Card("c1", Said, Raw)]);

        var closed = Words(view, renderer, screen);
        closed.ShouldContain("redo it or dismiss");
        closed.ShouldNotContain("failing tests in WidgetTests");
        closed.IndexOf("redo it or dismiss", StringComparison.Ordinal).ShouldBeLessThan(closed.IndexOf("Detail", StringComparison.Ordinal));

        Toggle(view, screen, "c1");
        view.DetailOpenOn("c1").ShouldBeTrue();
        Words(view, renderer, screen).ShouldContain("failing tests in WidgetTests");

        Toggle(view, screen, "c1");
        Words(view, renderer, screen).ShouldNotContain("failing tests in WidgetTests");
    }

    /// <summary>
    /// The card of a watchtower's permission prompt draws its whole command, past any line cap: Allow from the card runs the whole call,
    /// and this card is the one that rings the phone when the ask has waited (PIL855's review).
    /// </summary>
    [Fact]
    public void AnAskCardDrawsTheWholeCommandItAllows()
    {
        using var renderer = new RgbaImageRenderer(1280, 1200);
        var view = NewView(renderer);
        var command = "{\"command\":\"echo " + string.Join(" ", Enumerable.Range(0, 120).Select(i => $"word{i}")) + " TAILMARKER\"}";
        var screen = CardsScreen.From([Card("c1", "The watchtower asks leave to run a long echo.", command) with { Kind = CardKinds.WatchtowerAsk }]);

        Toggle(view, screen, "c1");

        Words(view, renderer, screen).ShouldContain("TAILMARKER");
    }

    [Fact]
    public void TheFoldIsPerCard()
    {
        using var renderer = new RgbaImageRenderer(1280, 1200);
        var view = NewView(renderer);
        var screen = CardsScreen.From([Card("c1", Said, Raw), Card("c2", Said, Raw)]);

        Toggle(view, screen, "c1");

        view.DetailOpenOn("c1").ShouldBeTrue();
        view.DetailOpenOn("c2").ShouldBeFalse();
    }

    [Fact]
    public void ACardWithNoDetailHasNoToggle()
    {
        using var renderer = new RgbaImageRenderer(1280, 1200);
        var view = NewView(renderer);

        var screen = CardsScreen.From([Card("c1", Said, null)]);

        HasToggle(view, screen, "c1").ShouldBeFalse();
        Words(view, renderer, screen).ShouldContain("redo it or dismiss");
    }

    [Fact]
    public void ACardFromAnOldNodeWithNoSummaryShowsItsDetailAsBefore()
    {
        using var renderer = new RgbaImageRenderer(1280, 1200);
        var view = NewView(renderer);

        var screen = CardsScreen.From([Card("c1", null, Raw)]);

        HasToggle(view, screen, "c1").ShouldBeFalse();
        Words(view, renderer, screen).ShouldContain("failing tests in WidgetTests");
    }

    // The issue's ring (PIL191): a 150-character plain title and a 600-character detail ending in Workspace not trusted, a long path in it.
    private static CardRow Ring(string id) => CardTitleWrapTests.IssueRing() with { Id = id };

    private static string WordsAt(CardsView<RgbaImage> view, RgbaImageRenderer renderer, CardsScreen screen, float width) =>
        string.Join(" ", Layout.Engine.Arrange(view.Tree(screen), new Rect<float>(0, 0, width, 6000), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f))
            .Select(a => a.Node).OfType<Layout.Node.Leaf>().Select(l => l.Content).OfType<Layout.Content.Text>().Select(t => t.Value.Trim()));

    private static void Click(CardsView<RgbaImage> view, CardsScreen screen, float width, string action)
    {
        view.Render(screen, new RectF32(0, 0, width, 6000));
        var regions = new List<ClickableRegion>();
        view.CollectPaintedRegions(regions);
        regions.Single(r => r.Result is HitResult.ButtonHit b && b.Action == action).OnClick.ShouldNotBeNull().Invoke(InputModifier.None);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(340)]
    public void ACutTitleAndDetailUnfoldWholeByAClickAndFoldAgainPerCard(int wide)
    {
        var width = wide == 0 ? CardsView<RgbaImage>.MinWidth : wide;
        using var renderer = new RgbaImageRenderer(1, 1);
        var view = NewView(renderer);
        var screen = CardsScreen.From([Ring("r1"), Ring("r2")]);
        CardTitleWrapTests.IssueRing().Detail.ShouldNotBeNull().Length.ShouldBeInRange(400, 600);
        const string titleTail = "stopped at all";
        const string detailTail = "Workspace not trusted";

        var folded = WordsAt(view, renderer, screen, width);
        folded.ShouldNotContain(titleTail);
        folded.ShouldNotContain(detailTail);

        Click(view, screen, width, "card:r1:titletext");
        Click(view, screen, width, "card:r1:detailtext");
        var open = WordsAt(view, renderer, screen, width);
        // Every word of the title and the detail is drawn; a path may wrap at its separators, so the drawn text is read with its spaces out.
        var drawn = string.Concat(open.Where(c => !char.IsWhiteSpace(c)));
        foreach (var word in $"{CardTitleWrapTests.IssueRing().Title} {CardTitleWrapTests.IssueRing().Detail}".Split((char[])[' ', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            drawn.ShouldContain(word, Case.Sensitive, $"the unfolded card at {width} draws every word");
        }
        // Per card: the second card stays cut, so the tail appears once.
        open.Split("trusted").Length.ShouldBe(2);

        Click(view, screen, width, "card:r1:titletext");
        Click(view, screen, width, "card:r1:detailtext");
        var again = WordsAt(view, renderer, screen, width);
        again.ShouldNotContain(titleTail);
        again.ShouldNotContain(detailTail);
    }

    // The cue follows what the last paint cut, so the view paints at the width first, as the window does.
    private static Layout.ArrangedNode<float>[] Cues(CardsView<RgbaImage> view, RgbaImageRenderer renderer, CardsScreen screen, float width)
    {
        view.Render(screen, new RectF32(0, 0, width, 6000));
        return [.. Layout.Engine.Arrange(view.Tree(screen), new Rect<float>(0, 0, width, 6000), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f))
            .Where(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text t } && t.Value.Trim() == CardsView<RgbaImage>.MoreCue)];
    }

    /// <summary>A cut title or capped detail says it unfolds (the TUI has no hover): a cue under each cut part, inside the panel, gone once unfolded; a short card has none.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(340)]
    public void ACutTextShowsAMoreCueThatGoesOnceUnfoldedAndAShortCardShowsNone(int wide)
    {
        var width = wide == 0 ? CardsView<RgbaImage>.MinWidth : wide;
        using var renderer = new RgbaImageRenderer(1, 1);
        var view = NewView(renderer);
        var screen = CardsScreen.From([Ring("r1")]);

        var folded = Cues(view, renderer, screen, width);
        folded.Length.ShouldBe(2, "one cue under the cut title, one under the capped detail");
        foreach (var cue in folded)
        {
            (cue.Bounds.X + cue.Bounds.Width).ShouldBeLessThanOrEqualTo(width, "the cue is not clipped at the panel's edge");
        }
        // The cue is part of the click target: it sits inside the region that unfolds the text.
        view.Render(screen, new RectF32(0, 0, width, 6000));
        var regions = new List<ClickableRegion>();
        view.CollectPaintedRegions(regions);
        foreach (var part in new[] { "titletext", "detailtext" })
        {
            regions.Any(r => r.Result is HitResult.ButtonHit b && b.Action == $"card:r1:{part}").ShouldBeTrue(part);
        }

        Click(view, screen, width, "card:r1:titletext");
        Cues(view, renderer, screen, width).Length.ShouldBe(1);
        Click(view, screen, width, "card:r1:detailtext");
        Cues(view, renderer, screen, width).ShouldBeEmpty();

        var shortCard = CardsScreen.From([Card("s1", null, "A short detail.") with { Title = "PIL1/leg failed" }]);
        Cues(NewView(renderer), renderer, shortCard, width).ShouldBeEmpty();
    }

    /// <summary>
    /// The first render paints the cue: the view reads the engine's cut before it paints, so no frame shows a cut text without its cue (the
    /// card would grow a frame late, under the pointer), nothing asks for a frame to fix it, and a single render, as a capture's, holds it.
    /// </summary>
    [Fact]
    public void TheFirstRenderPaintsTheCueAndAsksNoFurtherFrame()
    {
        using var renderer = new RgbaImageRenderer(1, 1);
        var view = NewView(renderer);
        var painted = System.Collections.Immutable.ImmutableArray<Layout.ArrangedNode<float>>.Empty;
        var asked = 0;
        view.Arranged = arranged => painted = arranged;
        view.Changed = () => asked++;

        view.Render(CardsScreen.From([Ring("r1")]), new RectF32(0, 0, CardsView<RgbaImage>.MinWidth, 6000));

        painted.Count(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text t } && t.Value.Trim() == CardsView<RgbaImage>.MoreCue)
            .ShouldBe(2, "one cue under the cut title, one under the capped detail, on the first paint");
        asked.ShouldBe(0);
    }

    /// <summary>The cue says what the panel did, not what a length guesses: a title past the guess that fits in three lines at a wide panel has none, and gets one where it is cut.</summary>
    [Fact]
    public void ATitleThatFitsAtAWidePanelHasNoCueAndGetsOneWhereANarrowPanelCutsIt()
    {
        using var renderer = new RgbaImageRenderer(1, 1);
        var card = Card("t1", null, null) with { Title = "COD54's PR #59 merged on GitHub but the node refused to land it, and it says so here" };
        var screen = CardsScreen.From([card]);

        Cues(NewView(renderer), renderer, screen, 520).ShouldBeEmpty();

        var narrow = NewView(renderer);
        var cues = Cues(narrow, renderer, screen, CardsView<RgbaImage>.MinWidth);
        cues.ShouldHaveSingleItem();
        // And a wider paint after it takes the cue away again.
        Cues(narrow, renderer, screen, 900).ShouldBeEmpty();
    }

    [Fact]
    public void OpeningTheDetailFoldShowsTheWholeDetailEvenOnAMergeCard()
    {
        using var renderer = new RgbaImageRenderer(1, 1);
        var view = NewView(renderer);
        var detail = string.Join('\n', Enumerable.Range(0, 20).Select(i => $"line{i} of the detail"));
        var merge = Card("m1", Said, detail) with { Kind = "merge-failed" };
        var screen = CardsScreen.From([merge]);

        Click(view, screen, 340, "card:m1:detail");

        WordsAt(view, renderer, screen, 340).ShouldContain("line19 of the detail");
    }

    [Fact]
    public void FortyUnfoldedCardsDrawInABoundedFrame()
    {
        using var renderer = new RgbaImageRenderer(1, 1);
        var view = NewView(renderer);
        var cards = Enumerable.Range(0, 40).Select(i => Ring($"u{i}")).ToArray();
        var screen = CardsScreen.From(cards);
        foreach (var c in cards)
        {
            // Straight to the toggle: only the cards in the viewport are painted, so a click by region reaches the first few.
            view.ToggleText(c.Id, "title");
            view.ToggleText(c.Id, "detail");
        }

        var arranged = Layout.Engine.Arrange(view.Tree(screen), new Rect<float>(0, 0, 340, 60000), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f));

        // Each card is bounded in characters (SummaryChars per text), so the leaves stay a bounded few per card.
        arranged.Length.ShouldBeLessThan(40 * 400);
    }
}
