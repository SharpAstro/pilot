using System.Collections.Immutable;
using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using Pilot.Ui;
using Shouldly;
using SharpAstro.Png;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// #1441 item 2: review findings are markdown (headings, <c>| Point | Answer |</c> tables, code spans) and the cards drew them flattened, as raw
/// text (c32413 carried a 10-row table so). Behind the Detail fold the person opens, such a detail is drawn by the flight page's markdown
/// renderer: the table is cells, not pipes. A plain detail stays prose. With PILOT_TEST_CAPTURE set, the opened card is written as PNGs for the PR.
/// </summary>
public sealed class CardMarkdownTests
{
    private const string Table = """
        Not posted by the node: GitHub refused the post.

        ## Earlier points

        | Point | Answer | Where |
        |---|---|---|
        | PIL892:R1.1 | addressed | `Planes.cs:40` |
        | PIL892:R1.2 | addressed | `PlaneBaseFetchTests.cs:12` |
        | PIL892:R1.3 | not work | a question |
        """;

    private static CardRow Card(string detail) => new()
    {
        Id = "c32413", Bin = CardBin.ForYou, Kind = "pr-review-ready", Subject = "pr/SharpAstro/pilot#1637", Title = "SharpAstro/pilot#1637: review ready, approve",
        Summary = "The review of #1637 is ready and approves it. Post puts it on the PR.", Detail = detail, At = Live.At, State = CardState.Open,
        Choices = [new CardChoice { Label = "Post", Verb = Verbs.PostReview, Target = "pr/SharpAstro/pilot#1637" }],
    };

    private static ImmutableArray<Layout.ArrangedNode<float>> Arrange(CardRow card, float width, bool open)
    {
        using var renderer = new RgbaImageRenderer(1, 1);
        var view = new CardsView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath };
        if (open)
        {
            view.ToggleDetail(card.Id);
        }
        return Layout.Engine.Arrange(view.Tree(CardsScreen.From([card])), new Rect<float>(0, 0, width, 4000), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f));
    }

    // Each drawn text, trimmed: a selectable tree draws a run word by word, each with its trailing space.
    private static string[] Texts(ImmutableArray<Layout.ArrangedNode<float>> arranged) =>
        [.. arranged.Select(a => (a.Node as Layout.Node.Leaf)?.Content is Layout.Content.Text t ? t.Value.Trim() : null).OfType<string>()];

    [Theory]
    [InlineData(420f)]
    [InlineData(1300f)]
    public void AnOpenedDetailWithATableIsDrawnAsATableNotAsPipes(float width)
    {
        var arranged = Arrange(Card(Table), width, open: true);
        var texts = Texts(arranged);

        // The header's cells are words of their own, the rows' too, and the heading is its words without its hashes.
        texts.ShouldContain("Point");
        texts.ShouldContain("Answer");
        texts.ShouldContain("Where");
        texts.ShouldContain("PIL892:R1.2");
        string.Join(' ', texts).ShouldContain("Earlier points Point Answer Where PIL892:R1.1");
        texts.ShouldNotContain(t => t.Contains('|') || t.Contains("---", StringComparison.Ordinal) || t.StartsWith("##", StringComparison.Ordinal));
        // Nothing runs past the card: a file:line in the last column is cut at its separators and humps to fit its cell.
        arranged.Where(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text }).ShouldAllBe(a => a.Bounds.X + a.Bounds.Width <= width + 0.5f);
        TextOverlap.Faults(arranged).Select(f => f.Line).ShouldBeEmpty();
    }

    [Fact]
    public void AFoldedDetailShowsNoneOfIt()
    {
        Texts(Arrange(Card(Table), 420f, open: false)).ShouldNotContain(t => t.Contains("PIL892:R1.2", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("A plain detail with snake_case_names and a * star, written as a sentence.", false)]
    [InlineData("One line.\n- a single item", false)]
    [InlineData("## Findings\nA heading.", true)]
    [InlineData("| a | b |\n|---|---|\n| 1 | 2 |", true)]
    [InlineData("Run it:\n```\ndotnet test\n```", true)]
    [InlineData("- one\n- two", true)]
    public void OnlyADetailWithMarkdownsStructureIsDrawnAsMarkdown(string detail, bool markdown)
    {
        CardMarkdown.Has(detail).ShouldBe(markdown);
    }

    [Fact]
    public void ACaptureOfTheOpenedCardAtNarrowAndWideWidths()
    {
        if (Environment.GetEnvironmentVariable("PILOT_TEST_CAPTURE") is not { Length: > 0 } capture)
        {
            return;
        }
        var dir = Path.GetDirectoryName(capture) ?? ".";
        foreach (var width in new[] { 420, 1300 })
        {
            const int height = 420;
            using var renderer = new RgbaImageRenderer((uint)width, height);
            var view = new CardsView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath };
            view.ToggleDetail("c32413");
            view.Render(CardsScreen.From([Card(Table)]), new RectF32(0, 0, width, height));
            File.WriteAllBytes(Path.Combine(dir, $"card-markdown-{Environment.GetEnvironmentVariable("PILOT_TEST_CAPTURE_TAG") ?? "after"}-{width}.png"), PngWriter.Encode(renderer.Surface.Pixels, width, height));
        }
    }
}
