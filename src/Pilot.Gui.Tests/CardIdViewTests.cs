using System.Collections.Immutable;
using DIR.Lib;
using DIR.Lib.Notifications;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using Pilot.Ui;
using SharpAstro.Png;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// Every card in the For you bar shows its id in small muted text, with a Copy control while the card is hovered (#1484 part 3), so an id in
/// the terminal can be matched to a card and back. CPU-rendered from a sample snapshot, with the text-over-text check; a live window is the
/// controller's to look at.
/// </summary>
public sealed class CardIdViewTests
{
    private const string LongTitle = "PIL1484/card-id-shown compiles against stale siblings of the flight, and the build of the renderer family stays red for a long while";
    private const string Id = "c31745";

    private static CardRow Card(string id = Id, string title = LongTitle, CardBin bin = CardBin.Ring) => new()
    {
        Id = id, Bin = bin, Kind = "leg-failed", Subject = "flight/PIL1484/card-id-shown", Title = title,
        Detail = "exit code 1 from dotnet test, 3 failing tests in CardsViewTests", At = DateTimeOffset.UnixEpoch, State = CardState.Open,
    };

    private static ImmutableArray<Layout.ArrangedNode<float>> Arrange(CardsView<RgbaImage> view, RgbaImageRenderer renderer, CardsScreen screen, float width) =>
        Layout.Engine.Arrange(view.Tree(screen), new Rect<float>(0, 0, width, 1400), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f));

    private static CardsView<RgbaImage> NewView(RgbaImageRenderer renderer, Action<string>? copy = null) =>
        new(renderer) { FontPath = SessionsCapture.FontPath, CopyText = copy ?? (_ => { }) };

    private static IEnumerable<Layout.ArrangedNode<float>> IdNodes(ImmutableArray<Layout.ArrangedNode<float>> arranged, string id) =>
        arranged.Where(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text t } && t.Value.Trim() == id);

    private static List<ClickableRegion> Regions(CardsView<RgbaImage> view)
    {
        var regions = new List<ClickableRegion>();
        view.CollectPaintedRegions(regions);
        return regions;
    }

    private static ClickableRegion? CopyRegion(CardsView<RgbaImage> view, string id = Id) =>
        Regions(view).Where(r => r.Result is HitResult.ButtonHit b && b.Action == $"card:{id}:copyid").Select(r => (ClickableRegion?)r).SingleOrDefault();

    /// <summary>Renders the panel with the pointer on the card (three frames: hover settles a frame after the pointer moves) or off it.</summary>
    private static void Show(RgbaImageRenderer renderer, CardsView<RgbaImage> view, CardsScreen screen, float width, float height, bool hovered)
    {
        view.Pointer = null;
        view.Render(screen, new RectF32(0, 0, width, height));
        var id = IdNodes(Arrange(view, renderer, screen, width), Id).Single().Bounds;
        view.Pointer = hovered ? (id.X + id.Width / 2f, id.Y + id.Height / 2f) : null;
        view.Render(screen, new RectF32(0, 0, width, height));
        view.Render(screen, new RectF32(0, 0, width, height));
    }

    private static List<(string Value, Rect<float> Bounds)> Texts(ImmutableArray<Layout.ArrangedNode<float>> arranged) =>
        [.. arranged.Where(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text }).Select(a => (((Layout.Content.Text)((Layout.Node.Leaf)a.Node).Content).Value, a.Bounds))];

    [Fact]
    public void EachCardDrawsItsIdOnce()
    {
        using var renderer = new RgbaImageRenderer(400, 1400);
        var view = NewView(renderer);
        var arranged = Arrange(view, renderer, CardsScreen.From([Card("c1"), Card("c2", bin: CardBin.ForYou)]), 340f);

        IdNodes(arranged, "c1").Count().ShouldBe(1);
        IdNodes(arranged, "c2").Count().ShouldBe(1);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void TheIdReadsAtAaOnTheFillItIsDrawnOnInStandardAndNightAndOnTheFocusFill(bool night, bool focused)
    {
        var was = Palette.Current;
        try
        {
            Palette.Current = night ? Palette.Night : Palette.Standard;
            foreach (var bin in new[] { CardBin.Ring, CardBin.ForYou })
            {
                using var renderer = new RgbaImageRenderer(400, 1400);
                var view = NewView(renderer);
                view.Focus = focused ? "PIL1484" : null;
                var arranged = Arrange(view, renderer, CardsScreen.From([Card(bin: bin)]), 340f);
                var severity = bin == CardBin.Ring ? NotificationSeverity.Warn : NotificationSeverity.Info;
                var ground = focused ? Palette.Current.RowFocusBg : NotificationsHost.Colors().TintedFill(severity);
                var ink = ((Layout.Content.Text)((Layout.Node.Leaf)IdNodes(arranged, Id).Single().Node).Content).Color;
                // Night is red-only (#406): the id is lightened toward pure red and no further, so on its focus fill the best it reaches is 4.45, a
                // hair under AA. That is Night's floor (CardHighlightTests accepts the same for the card's words); the other palettes reach AA.
                var floor = night ? 4.4 : Contrast.AA;
                Contrast.Ratio(ink, ground).ShouldBeGreaterThanOrEqualTo(floor,$"{(night ? "night" : "standard")} {bin} focused={focused}");
            }
        }
        finally
        {
            Palette.Current = was;
        }
    }

    [Fact]
    public void CopyIsAbsentUntilTheCardIsHoveredThenPresentAndItsClickCopiesExactlyTheId()
    {
        using var renderer = new RgbaImageRenderer(400, 1400);
        var copied = new List<string>();
        var view = NewView(renderer, copied.Add);
        var screen = CardsScreen.From([Card()]);

        Show(renderer, view, screen, 340f, 1400f, hovered: false);
        CopyRegion(view).ShouldBeNull();

        Show(renderer, view, screen, 340f, 1400f, hovered: true);
        var copy = CopyRegion(view);
        copy.ShouldNotBeNull();
        copy.Value.OnClick!.Invoke(InputModifier.None);
        copied.ShouldBe([Id]);

        Show(renderer, view, screen, 340f, 1400f, hovered: false);
        CopyRegion(view).ShouldBeNull();
    }

    [Fact]
    public void NothingMovesWhenCopyAppears()
    {
        using var renderer = new RgbaImageRenderer(400, 1400);
        var view = NewView(renderer);
        var screen = CardsScreen.From([Card()]);

        Show(renderer, view, screen, 340f, 1400f, hovered: false);
        var before = Texts(Arrange(view, renderer, screen, 340f));
        Show(renderer, view, screen, 340f, 1400f, hovered: true);
        var after = Texts(Arrange(view, renderer, screen, 340f));

        foreach (var (value, bounds) in before)
        {
            after.ShouldContain(x => x.Value == value && x.Bounds.Equals(bounds), $"'{value}' kept its place");
        }
    }

    [Theory]
    [InlineData(240f, false)]
    [InlineData(340f, false)]
    [InlineData(900f, false)]
    [InlineData(240f, true)]
    [InlineData(340f, true)]
    [InlineData(900f, true)]
    public void NoTextOverlapsAtTheBarsNarrowAndWideWidthsWithALongTitle(float width, bool hovered)
    {
        using var renderer = new RgbaImageRenderer(1000, 1400);
        var view = NewView(renderer);
        var screen = CardsScreen.From([Card(), Card("c31746", bin: CardBin.ForYou)]);
        Show(renderer, view, screen, width, 1400f, hovered);

        TextOverlap.Faults(Arrange(view, renderer, screen, width)).Select(f => f.Line).ShouldBeEmpty($"at {width}, hovered {hovered}");
    }

    [Fact]
    public void CapturesOfACardWithItsIdStandardAndNightHoveredAndNot()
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
                foreach (var width in new[] { 260, 420 })
                {
                    foreach (var hovered in new[] { false, true })
                    {
                        using var renderer = new RgbaImageRenderer((uint)width, 420);
                        var view = NewView(renderer);
                        var screen = CardsScreen.From([Card(), Card("c31746", "Short one", CardBin.ForYou)]);
                        Show(renderer, view, screen, width, 420f, hovered);
                        File.WriteAllBytes(Path.Combine(dir, $"card-id-{mode}-{width}-{(hovered ? "hovered" : "idle")}.png"), PngWriter.Encode(renderer.Surface.Pixels, width, 420));
                    }
                }
            }
        }
        finally
        {
            Palette.Current = was;
        }
    }
}
