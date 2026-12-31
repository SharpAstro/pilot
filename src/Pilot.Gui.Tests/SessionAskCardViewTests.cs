using System.Collections.Immutable;
using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using Pilot.Ui;
using SharpAstro.Png;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// The <c>session-ask</c> card (pilot #2243) in the panel: the whole call that its Allow runs, a question's lists, nothing over text,
/// and a Dismiss that says it denies. With PILOT_TEST_CAPTURE set, both are written as PNGs for the PR.
/// </summary>
public sealed class SessionAskCardViewTests
{
    private const string Command =
        """{"command":"find ./build -name '*.tmp' -newer ./stamp -print0 | xargs -0 rm -f $TARGETS; dotnet test src/Widget.Tests -c Release --filter FullyQualifiedName~WidgetTests","description":"Remove the temporary files of the last build and run the widget tests again TAILMARKER"}""";

    private static readonly CardRow Permission = new()
    {
        Id = "c41", Bin = CardBin.Ring, Kind = CardKinds.SessionAsk, Subject = "session/a1b2c3d4/ask/0f1e2d3c4b5a",
        Title = "de1-pil1-parser (PIL1/parser) asks leave to run: find ./build -name '*.tmp' -newer ./stamp -print0 | xargs -0 rm... (Bash)",
        Summary = "A session is held at a permission prompt or a question. The buttons answer it, and dismissing the card denies it; the card closes when the ask ends.",
        Detail = "Session de1-pil1-parser, flight PIL1, leg parser is held until this is answered.\n\nIf it is Claude Code's own safety check, it ends by itself at 09:02 and the session works another way: an answer is sure to count until then.\n\n" + Command,
        At = Live.At, State = CardState.Open,
        Choices =
        [
            new CardChoice { Label = "Allow once", Verb = Verbs.AnswerAsk, Target = "session/a1b2c3d4", Args = ["0f", "allow"] },
            new CardChoice { Label = "Deny it", Verb = Verbs.AnswerAsk, Target = "session/a1b2c3d4", Args = ["0f", "deny"] },
        ],
    };

    private static readonly CardRow Question = Permission with
    {
        Id = "c42", Title = "de1-pil1-review (PIL1) asks you: Which of the two ways should the parser read an ephemeris with no header line?",
        Detail = "Session de1-pil1-review, flight PIL1 is held until this is answered.\n\nWhich of the two ways should the parser read an ephemeris with no header line?\n- Read it as before: every file that parses today still parses\n- Refuse it: a file with no header is named in the error",
        Choices =
        [
            new CardChoice { Label = "Read it as before", Verb = Verbs.AnswerAsk, Target = "session/a1b2c3d4", Args = ["0f", "answer", "{}"] },
            new CardChoice { Label = "Refuse it", Verb = Verbs.AnswerAsk, Target = "session/a1b2c3d4", Args = ["0f", "answer", "{}"] },
            new CardChoice { Label = "Answer in your words", Verb = Verbs.AnswerAsk, Target = "session/a1b2c3d4", Args = ["0f", "words"], AsksFor = "Your answer" },
            new CardChoice { Label = "Decline to answer", Verb = Verbs.AnswerAsk, Target = "session/a1b2c3d4", Args = ["0f", "deny"] },
        ],
    };

    private static ImmutableArray<Layout.ArrangedNode<float>> Arrange(CardRow card, float width)
    {
        using var renderer = new RgbaImageRenderer(1, 1);
        var view = new CardsView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath, OnDismiss = _ => { } };
        view.ToggleDetail(card.Id);
        return Layout.Engine.Arrange(view.Tree(CardsScreen.From([card])), new Rect<float>(0, 0, width, 4000), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f));
    }

    // The drawn words with the spaces out, as a long command wraps at its separators.
    private static string Drawn(ImmutableArray<Layout.ArrangedNode<float>> arranged) =>
        string.Concat(arranged.Select(a => (a.Node as Layout.Node.Leaf)?.Content is Layout.Content.Text t ? t.Value : "")).Replace(" ", "", StringComparison.Ordinal);

    [Theory]
    [InlineData(420f)]
    [InlineData(1300f)]
    public void ThePermissionCardDrawsTheWholeCallAndSaysWhatDismissDoes(float width)
    {
        var arranged = Arrange(Permission, width);

        Drawn(arranged).ShouldContain("TAILMARKER");
        TextOverlap.Faults(arranged).Select(f => f.Line).ShouldBeEmpty();
        arranged.Select(a => a.Node.Tooltip).ShouldContain(CardKinds.SessionAskDismissConsequence);
    }

    [Theory]
    [InlineData(420f)]
    [InlineData(1300f)]
    public void TheQuestionCardOffersAButtonPerOptionWithNothingOverText(float width)
    {
        var arranged = Arrange(Question, width);

        Drawn(arranged).ShouldContain("Declinetoanswer");
        TextOverlap.Faults(arranged).Select(f => f.Line).ShouldBeEmpty();
    }

    [Fact]
    public void ACaptureOfBothCardsAtNarrowAndWideWidths()
    {
        if (Environment.GetEnvironmentVariable("PILOT_TEST_CAPTURE") is not { Length: > 0 } capture)
        {
            return;
        }
        var dir = Path.GetDirectoryName(capture) ?? ".";
        foreach (var width in new[] { 420, 1300 })
        {
            const int height = 900;
            using var renderer = new RgbaImageRenderer((uint)width, height);
            var view = new CardsView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath, OnDismiss = _ => { } };
            view.ToggleDetail(Permission.Id);
            view.Render(CardsScreen.From([Permission, Question]), new RectF32(0, 0, width, height));
            File.WriteAllBytes(Path.Combine(dir, $"card-session-ask-{width}.png"), PngWriter.Encode(renderer.Surface.Pixels, width, height));
        }
    }
}
