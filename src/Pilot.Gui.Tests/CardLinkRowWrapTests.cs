using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using Pilot.Ui;
using Shouldly;
using SharpAstro.Png;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// #1370 (settles #1268): a card's row of commit links and its row of idea links wrap inside the cards panel instead of running
/// past its scroll. Rendered at the 448-wide panel at DPI 1 and 1.5 (the 2880x1814 window of #1268).
/// </summary>
public sealed class CardLinkRowWrapTests
{
    private const int PanelWidth = 448;
    private const int PanelHeight = 1800;

    private static readonly DateTimeOffset At = new(2026, 10, 27, 9, 30, 0, TimeSpan.Zero);

    private static CardRow CommitCard()
    {
        var commits = new Dictionary<string, string>();
        foreach (var sha in new[] { "bc32366a1", "0d4e7f2a9", "a91c33be7", "5f6e0c1d2", "e7b4a8c90", "3c2d1e0f4" })
        {
            commits[sha] = $"https://github.com/SharpAstro/pilot/commit/{sha}";
        }
        return new CardRow
        {
            Id = "c9", Bin = CardBin.ForYou, Kind = "pr-ready", Subject = "flight/PIL1370", Title = "PIL1370 is up to date with main",
            Detail = "six commits landed since the review", Commits = commits, At = At, State = CardState.Open,
        };
    }

    private static CardRow IdeaCard() => new()
    {
        Id = "c8", Bin = CardBin.ForYou, Kind = "note", Subject = "node", Title = "Plan I381, I384, I1829, I1830, I1831 and I1832",
        Detail = "These ideas share one flight: I381 I384 I1829 I1830 I1831 I1832", At = At, State = CardState.Open,
    };

    private static IReadOnlyList<IdeaLink> Ideas(string text) =>
    [
        .. new[] { "I381", "I384", "I1829", "I1830", "I1831", "I1832" }.Where(id => text.Contains(id, StringComparison.Ordinal))
            .Select(id => new IdeaLink($"tianwen {id}", null, $"https://github.com/SharpAstro/tianwen/issues/{id[1..]}")),
    ];

    private static CardsView<RgbaImage> View(RgbaImageRenderer renderer, float dpi) =>
        new(renderer) { FontPath = SessionsCapture.FontPath, DpiScale = dpi, IdeaLinks = Ideas };

    /// <summary>The link texts of the row, the lines they sit on, and whether each box lies inside the scroll's viewport.</summary>
    private static void AssertWraps(CardRow card, Func<string, bool> isLink, float dpi, string where)
    {
        using var renderer = new RgbaImageRenderer(1, 1);
        var view = View(renderer, dpi);
        var arranged = Layout.Engine.Arrange(view.Tree(CardsScreen.From([card])), new Rect<float>(0, 0, PanelWidth, 6000),
            new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, dpi));

        var scroll = arranged.Where(a => a.Node.Scroll is not null).Select(a => a.Bounds).ToList();
        scroll.ShouldNotBeEmpty($"{where}: the panel scrolls");
        var viewport = scroll[0];

        var links = arranged.Where(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text t } && isLink(t.Value)).Select(a => a.Bounds).ToList();
        links.Count.ShouldBeGreaterThanOrEqualTo(6, $"{where}: every link is arranged");
        foreach (var b in links)
        {
            b.X.ShouldBeGreaterThanOrEqualTo(viewport.X - 0.5f, $"{where}: {b} starts inside the scroll {viewport}");
            (b.X + b.Width).ShouldBeLessThanOrEqualTo(viewport.X + viewport.Width + 0.5f, $"{where}: {b} ends inside the scroll {viewport}");
        }
        links.Select(b => MathF.Round(b.Y)).Distinct().Count().ShouldBeGreaterThan(1, $"{where}: the row took more than one line");

        TextOverlap.Faults(arranged).ShouldBeEmpty($"{where}: no text over text or outside the scroll");
    }

    [Theory]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public void SixCommitLinksWrapInsideTheScroll(float dpi) =>
        AssertWraps(CommitCard(), t => t.EndsWith(Followable.Away, StringComparison.Ordinal) && t.Length == 9 + Followable.Away.Length, dpi, $"commits at {dpi}x");

    [Theory]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public void SeveralIdeaLinksWrapInsideTheScroll(float dpi) =>
        AssertWraps(IdeaCard(), t => t.StartsWith("tianwen I", StringComparison.Ordinal) && t.EndsWith(Followable.Away, StringComparison.Ordinal), dpi, $"ideas at {dpi}x");

    /// <summary>R1.2: the Handled list's rows carry the same link rows, so they wrap too.</summary>
    private static CardRow Handled(CardRow card) => card with { Bin = CardBin.Handled, State = CardState.Closed, ClosedAt = At };

    [Theory]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public void HandledCommitLinksWrapInsideTheScroll(float dpi) =>
        AssertWraps(Handled(CommitCard()), t => t.EndsWith(Followable.Away, StringComparison.Ordinal) && t.Length == 9 + Followable.Away.Length, dpi, $"handled commits at {dpi}x");

    [Theory]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public void HandledIdeaLinksWrapInsideTheScroll(float dpi) =>
        AssertWraps(Handled(IdeaCard()), t => t.StartsWith("tianwen I", StringComparison.Ordinal) && t.EndsWith(Followable.Away, StringComparison.Ordinal), dpi, $"handled ideas at {dpi}x");

    /// <summary>R1.3: the fixed 18 high row is gone; a one-line link row is the 11 pt text plus the 1 px padding above and below.</summary>
    [Fact]
    public void ALinkRowIsTheTextHeightPlusTwoNotTheOldFixed18()
    {
        var card = CommitCard() with { Commits = new Dictionary<string, string> { ["bc32366a1"] = "https://github.com/SharpAstro/pilot/commit/bc32366a1" } };
        using var renderer = new RgbaImageRenderer(1, 1);
        var view = View(renderer, 1f);
        var arranged = Layout.Engine.Arrange(view.Tree(CardsScreen.From([card])), new Rect<float>(0, 0, PanelWidth, 6000),
            new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f));
        var link = arranged.Single(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text t } && t.Value.StartsWith("bc32366a1", StringComparison.Ordinal));
        // MeasureText gives the ink height, not the line height the layout uses, so the bound is the 11 pt line (about 14.3) plus the 2 px padding.
        link.Bounds.Height.ShouldBeInRange(14f, 17f);
        link.Bounds.Height.ShouldBeLessThan(18f);
    }

    /// <summary>R1.1: PILOT_TEST_CAPTURE names a file; the panel with wrapped commit, idea and Handled link rows is written beside it at a narrow and a wide size.</summary>
    [Fact]
    public void CapturesOfTheWrappedLinkRowsAtNarrowAndWideWidths()
    {
        if (Environment.GetEnvironmentVariable("PILOT_TEST_CAPTURE") is not { Length: > 0 } capture)
        {
            return;
        }
        var dir = Path.GetDirectoryName(capture) ?? ".";
        foreach (var width in new[] { PanelWidth, 900 })
        {
            const int height = 900;
            using var renderer = new RgbaImageRenderer((uint)width, height);
            var view = View(renderer, 1f);
            view.Render(CardsScreen.From([CommitCard(), IdeaCard(), Handled(CommitCard() with { Id = "c7" }), Handled(IdeaCard() with { Id = "c6" })]), new RectF32(0, 0, width, height));
            File.WriteAllBytes(Path.Combine(dir, $"card-link-rows-{width}.png"), PngWriter.Encode(renderer.Surface.Pixels, width, height));
        }
    }
}
