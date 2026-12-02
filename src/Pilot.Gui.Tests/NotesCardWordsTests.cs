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
/// #1435: the notes-unmade card read "PIL1406 has review notes nobody has made", pilot's internal word for a note acted on, which says the
/// opposite to a reader. The card as the node raised it before and as it raises it now (LegCommander.ReviewHold's PlanOrRingForNotesCoreAsync),
/// laid out in the cards panel: the new title wraps whole and nothing is drawn over text. With PILOT_TEST_CAPTURE set, both are written as PNGs
/// for the PR.
/// </summary>
public sealed class NotesCardWordsTests
{
    private const string Detail = "no review-notes leg could be planned. Notes not done: R1.1 rename `x` to `count`; R1.2 the doc comment of Parse still says it throws. The flight does not merge with them: plan a review-notes leg by hand (plan-leg), or give the owner's word with a reason (flight clear PIL1406 <why>).";

    private static CardRow Card(string title, string summary, string detail, string clear) => new()
    {
        Id = "c32402", Bin = CardBin.Ring, Kind = "notes-unmade", Subject = "flight/PIL1406", Title = title, Summary = summary, Detail = detail,
        At = Live.At, State = CardState.Open,
        Choices =
        [
            new CardChoice { Label = clear, Verb = Verbs.Clear, Target = "flight/PIL1406", Args = ["the owner's word, given on the notes-unmade card"] },
            new CardChoice { Label = "Keep waiting", Verb = Verbs.Dismiss, Target = "card/c32402", Args = ["waiting for the review-notes leg"] },
        ],
    };

    // As the node raised it before #1435 (c32402, 2026-11-28).
    private static CardRow Before() => Card(
        "PIL1406 has review notes nobody has made",
        "PIL1406 holds 2 review notes nobody is making, and a merge is refused until each is made, not work, the node's own or deferred with a reason. Your word with a reason clears it.",
        Detail.Replace("Notes not done:", "Notes without an end:", StringComparison.Ordinal),
        "Clear the hold, notes unmade");

    // As the node raises it now.
    private static CardRow After() => Card(
        "PIL1406's review notes are not done, and no leg is doing them",
        "The review of PIL1406 passed with 2 notes, and no review-notes leg is doing them. It does not merge until each note is done, needs no change, is pilot's to do, or is put off with a reason. Your word, with a reason, lets it land with the notes not done.",
        Detail,
        "Land it without the notes");

    private static ImmutableArray<Layout.ArrangedNode<float>> Arrange(CardRow card, float width)
    {
        using var renderer = new RgbaImageRenderer(1, 1);
        var view = new CardsView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath };
        return Layout.Engine.Arrange(view.Tree(CardsScreen.From([card])), new Rect<float>(0, 0, width, 4000), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f));
    }

    [Theory]
    [InlineData(420f)]
    [InlineData(1300f)]
    public void TheCardInItsNewWordsWrapsWithinThePanelAndNothingIsDrawnOverText(float width)
    {
        var arranged = Arrange(After(), width);

        TextOverlap.Faults(arranged).Select(f => f.Line).ShouldBeEmpty();
        arranged.Where(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text }).ShouldAllBe(a => a.Bounds.X + a.Bounds.Width <= width + 0.5f);
    }

    // pilot #1628: the space before a w is as wide as the space before any other word. Fonts.Lib's hinter applied the x part of DejaVu
    // Sans's diagonal hints, which FreeType's v40 hinting drops, and moved its w a pixel left of its advance at 12 and 13 px: "Land it
    // without the notes" on the card's first button drew a 2 px gap before "without" where its other gaps were 4 to 6. Drawn as the pill
    // draws its label (12 px) and as body text (13 px), the ink gap after "it" is no narrower than the space's advance less a pixel.
    [Theory]
    [InlineData(12f)]
    [InlineData(13f)]
    public void TheSpaceBeforeAWKeepsItsWidth(float size)
    {
        using var renderer = new RgbaImageRenderer(240, 40);
        renderer.DrawText("it without", SessionsCapture.FontPath, size, new RGBAColor32(0xff, 0xff, 0xff, 0xff),
            new RectInt(new PointInt(240, 40), new PointInt(0, 0)), TextAlign.Near, TextAlign.Center);
        var (image, it, space) = (renderer.Surface, renderer.MeasureText("it", SessionsCapture.FontPath, size).Width,
            renderer.MeasureText("it ", SessionsCapture.FontPath, size).Width - renderer.MeasureText("it", SessionsCapture.FontPath, size).Width);

        bool Inked(int x) => Enumerable.Range(0, 40).Any(y => image.Pixels[(y * 240 + x) * 4 + 3] > 40);
        var lastOfT = Enumerable.Range(0, (int)it + 1).Last(Inked);
        var firstOfW = Enumerable.Range((int)it + 1, 60).First(Inked);

        (firstOfW - lastOfT - 1).ShouldBeGreaterThanOrEqualTo((int)Math.Round(space) - 1,
            $"the space after \"it\" is {space:0.00} px wide at {size} px; its ink gap before the w is {firstOfW - lastOfT - 1} px");
    }

    [Fact]
    public void CapturesOfTheCardBeforeAndAfterAtNarrowAndWideWidths()
    {
        if (Environment.GetEnvironmentVariable("PILOT_TEST_CAPTURE") is not { Length: > 0 } capture)
        {
            return;
        }
        var dir = Path.GetDirectoryName(capture) ?? ".";
        foreach (var width in new[] { 420, 1300 })
        {
            foreach (var (name, card) in new[] { ("before", Before()), ("after", After()) })
            {
                using var renderer = new RgbaImageRenderer((uint)width, 520);
                var view = new CardsView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath };
                view.Render(CardsScreen.From([card]), new RectF32(0, 0, width, 520));
                File.WriteAllBytes(Path.Combine(dir, $"notes-card-{name}-{width}.png"), PngWriter.Encode(renderer.Surface.Pixels, width, 520));
            }
        }
    }
}
