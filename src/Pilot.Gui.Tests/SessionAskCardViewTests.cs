using System.Collections.Immutable;
using Console.Lib;
using DIR.Lib;
using Pilot.Buddy;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using Pilot.Ui;
using SharpAstro.Png;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// The <c>session-ask</c> card (pilot #2243) in the panel, in the terminal's cells and in the cat's card feed: the whole call that its Allow runs, unfolded from the
/// start, its buttons, a question's options and own words, nothing over text at either width, dark or light, and a Dismiss that says it
/// denies. With PILOT_TEST_CAPTURE set, both are written as PNGs for the PR.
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

    public static TheoryData<float, bool> Widths => new() { { 420f, true }, { 420f, false }, { 1280f, true }, { 1280f, false } };

    private static ImmutableArray<Layout.ArrangedNode<float>> Arrange(CardRow card, float width, bool dark)
    {
        using var palette = Palette.StandardForCapture(null, dark);
        using var renderer = new RgbaImageRenderer(1, 1);
        var view = new CardsView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath, OnDismiss = _ => { } };
        return Layout.Engine.Arrange(view.Tree(CardsScreen.From([card])), new Rect<float>(0, 0, width, 4000), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f));
    }

    // The drawn words with the spaces out, as a long command wraps at its separators.
    private static string Drawn(ImmutableArray<Layout.ArrangedNode<float>> arranged) =>
        string.Concat(arranged.Select(a => (a.Node as Layout.Node.Leaf)?.Content is Layout.Content.Text t ? t.Value : "")).Replace(" ", "", StringComparison.Ordinal);

    [Theory]
    [MemberData(nameof(Widths))]
    public void ThePermissionCardDrawsTheWholeCallAndItsButtonsAndSaysWhatDismissDoes(float width, bool dark)
    {
        var arranged = Arrange(Permission, width, dark);

        // Drawn with no press on its fold, the call to its last word.
        Drawn(arranged).ShouldContain("TAILMARKER");
        Drawn(arranged).ShouldContain("Allowonce");
        Drawn(arranged).ShouldContain("Denyit");
        TextOverlap.Faults(arranged).Select(f => f.Line).ShouldBeEmpty();
        arranged.Select(a => a.Node.Tooltip).ShouldContain(CardKinds.SessionAskDismissConsequence);
    }

    [Theory]
    [MemberData(nameof(Widths))]
    public void TheQuestionCardOffersItsOptionsAndOwnWordsWithNothingOverText(float width, bool dark)
    {
        var arranged = Arrange(Question, width, dark);

        foreach (var offered in new[] { "Readitasbefore", "Refuseit", "Answerinyourownwords", "Declinetoanswer", "everyfilethatparsestoday" })
        {
            Drawn(arranged).ShouldContain(offered);
        }
        TextOverlap.Faults(arranged).Select(f => f.Line).ShouldBeEmpty();
    }

    [Fact]
    public void TheTerminalsCellsHoldTheWholeCallAndItsButtons()
    {
        using var renderer = new RgbaImageRenderer(1, 1);
        var view = new CardsView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath, OnDismiss = _ => { } };

        var described = CellLayout.Describe(Layout.Engine.Arrange(view.Tree(CardsScreen.From([Permission])), new Rect<int>(0, 0, 60, 200), CellMeasureContext.PixelAuthored));

        var drawn = string.Concat(System.Text.RegularExpressions.Regex.Matches(described, "Leaf Text \"([^\"]*)\"").Select(m => m.Groups[1].Value)).Replace(" ", "", StringComparison.Ordinal);
        drawn.ShouldContain("TAILMARKER");
        drawn.ShouldContain("Allowonce");
        drawn.ShouldContain("Denyit");
    }

    [Fact]
    public async Task TheCatsRevealedCardHoldsTheWholeCallAndItsButtons()
    {
        var chat = new BuddyChat(new BuddyChatCardIdTests.PageNode(BuddyChatCardIdTests.PageOf("What waits?", "c41 does.")), new BuddyChatCardIdTests.FakeGui(), () => null);
        await chat.RefreshAsync(TestContext.Current.CancellationToken);
        using var renderer = new RgbaImageRenderer(480, 900);

        // The reveal scrolls and lays out only the lines in its window: read it through, a row at a time, to its end.
        var pen = new Pen<RgbaImage>(renderer, SessionsCapture.FontPath, 0, 0, 1f);
        var read = new System.Text.StringBuilder();
        var buttons = new HashSet<string>();
        for (var top = 0; top < 60; top++)
        {
            var card = ChatCard.Build(pen, chat, top, null, null, Permission, false);
            foreach (var line in card.Lines)
            {
                read.Append(line.Text);
            }
            buttons.UnionWith(card.Hits.Where(h => h.Id.StartsWith(ChatCard.ChoicePrefix, StringComparison.Ordinal)).Select(h => h.Id));
        }

        read.ToString().Replace(" ", "", StringComparison.Ordinal).ShouldContain("TAILMARKER");
        buttons.Count.ShouldBe(2);
    }

    [Fact]
    public void ACaptureOfBothCardsAtNarrowAndWideWidths()
    {
        if (Environment.GetEnvironmentVariable("PILOT_TEST_CAPTURE") is not { Length: > 0 } capture)
        {
            return;
        }
        var dir = Path.GetDirectoryName(capture) ?? ".";
        foreach (var (width, dark) in new[] { (420, true), (420, false), (1280, true), (1280, false) })
        {
            const int height = 1080;
            using var palette = Palette.StandardForCapture(null, dark);
            using var renderer = new RgbaImageRenderer((uint)width, height);
            var view = new CardsView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath, OnDismiss = _ => { } };
            renderer.Surface.Clear(Palette.Current.PanelBg);
            view.Render(CardsScreen.From([Permission, Question]), new RectF32(0, 0, width, height));
            File.WriteAllBytes(Path.Combine(dir, $"card-session-ask-{width}-{(dark ? "dark" : "light")}.png"), PngWriter.Encode(renderer.Surface.Pixels, width, height));
        }
    }
}
