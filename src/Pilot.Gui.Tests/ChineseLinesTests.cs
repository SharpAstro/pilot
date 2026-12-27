using DIR.Lib;
using Pilot.Buddy;
using Shouldly;
using Xunit;
using Layout = DIR.Lib.Layout;

namespace Pilot.Gui.Tests;

/// <summary>
/// Chinese and Japanese put no space between words, and every view here wraps at spaces: a sentence was one word, cut every 24 characters, so its lines were half
/// empty and some began with a comma. The rule where such a line may break (<see cref="UnspacedText"/>), and each view that wraps by it.
/// </summary>
public sealed class ChineseLinesTests
{
    private const string Sentence = "请检查一下今天早上合并队列里失败的那几个拉取请求，看看是不是同一个原因造成的（如果是的话，就把修复放在一个分支里）。";

    // What no line may begin and end with, of the marks the texts here hold.
    private const string Closing = "，。）！？」、ーっ", Opening = "（「";

    // The answer and the question of ChatOtherScriptsTests, line by line: the window's Markdown at the body's width on the Chat page 500 and 1400 wide,
    // and the buddy's at its card's text width and at a wider one. What these lines are is what a person reads, so a change to the rule shows here.
    [Fact]
    public void TheLinesOfAnAnswerAndAQuestionAreThese()
    {
        WindowLines(ChatOtherScriptsTests.Answer, 290).ShouldBe(
        [
            "你好！三个失败的拉取请求都是同一个原因，",
            "测试在 Windows 上比 Linux ",
            "慢十一倍。修复在 src/Pilot.Ui/",
            "WindowFonts.cs，分支 ",
            "chinese-glyphs。 ",
            "•第一步：先把字体的回退顺序改好，让中文、",
            "日文和韩文都能显示出来（以前是空白的）。 ",
            "•第二步：输入法的候选窗口跟着光标走。 ",
            "日本語もテストしました。한국어도 ",
            "확인했습니다. A symbol a ",
            "tool prints: ⎿ ",
        ]);
        WindowLines(ChatOtherScriptsTests.Answer, 980).ShouldBe(
        [
            "你好！三个失败的拉取请求都是同一个原因，测试在 Windows 上比 Linux 慢十一倍。修复在 src/Pilot.Ui/WindowFonts.",
            "cs，分支 chinese-glyphs。 ",
            "•第一步：先把字体的回退顺序改好，让中文、日文和韩文都能显示出来（以前是空白的）。 ",
            "•第二步：输入法的候选窗口跟着光标走。 ",
            "日本語もテストしました。한국어도 확인했습니다. A symbol a tool prints: ⎿ ",
        ]);
        BuddyLines(ChatOtherScriptsTests.Answer, 303).ShouldBe(
        [
            "你好！三个失败的拉取请求都是同一个原因，测试在",
            "Windows 上比 Linux 慢十一倍。",
            "修复在",
            "src/Pilot.Ui/WindowFont",
            "s.cs，分支chinese-glyphs。",
            "•第一步：先把字体的回退顺序改好，让中文、",
            "日文和韩文都能显示出来（以前是空白的）。",
            "•第二步：输入法的候选窗口跟着光标走。",
            "日本語もテストしました。한국어도",
            "확인했습니다. A symbol a tool",
            "prints: ⎿",
        ]);
        BuddyLines(ChatOtherScriptsTests.Answer, 700).ShouldBe(
        [
            "你好！三个失败的拉取请求都是同一个原因，测试在 Windows 上比 Linux 慢十一倍。修复在",
            "src/Pilot.Ui/WindowFonts.cs，分支chinese-glyphs。",
            "•第一步：先把字体的回退顺序改好，让中文、日文和韩文都能显示出来（以前是空白的）。",
            "•第二步：输入法的候选窗口跟着光标走。",
            "日本語もテストしました。한국어도 확인했습니다. A symbol a tool prints: ⎿",
        ]);
        WindowLines(ChatOtherScriptsTests.Question, 290).ShouldBe(
        [
            "请检查一下今天早上合并队列里失败的那几个",
            "拉取请求，看看是不是同一个原因造成的，",
            "如果是的话就把修复放在一个分支里，然后把结",
            "果告诉我。 ",
        ]);
        WindowLines(ChatOtherScriptsTests.Question, 980).ShouldBe(
        [
            "请检查一下今天早上合并队列里失败的那几个拉取请求，看看是不是同一个原因造成的，如果是的话就把修复放在一个分支里，然后把结果告诉我。 ",
        ]);
        BuddyLines(ChatOtherScriptsTests.Question, 303).ShouldBe(
        [
            "请检查一下今天早上合并队列里失败的那几个",
            "拉取请求，看看是不是同一个原因造成的，如果是的",
            "话就把修复放在一个分支里，然后把结果告诉我。",
        ]);
        BuddyLines(ChatOtherScriptsTests.Question, 700).ShouldBe(
        [
            "请检查一下今天早上合并队列里失败的那几个拉取请求，看看是不是同一个原因造成的，如果是的话就把修复放在一",
            "个分支里，然后把结果告诉我。",
        ]);
    }

    // The window's Markdown, with the text selectable as the Chat page has it.
    private static List<string> WindowLines(string text, int width)
    {
        var tree = SelectableTree.Of(Layout.Builder.Markdown(text, TranscriptEntryView.Prose), breakLongWords: true);
        return Lines(Layout.Engine.Arrange(tree, new Rect<float>(0, 0, width, 4000), new WideMeasure()));
    }

    private static List<string> BuddyLines(string text, int width)
    {
        using var renderer = new ChatOtherScriptsTests.WideRenderer();
        var pen = new Pen<RgbaImage>(renderer, SessionsCapture.FontPath, 0, 0, 1f);
        var md = ChatMarkdown.Layout(pen, text, 0, 0, width, 13f, 18f, int.MaxValue);
        return [.. md.Lines.GroupBy(l => l.Y).OrderBy(g => g.Key).Select(g => string.Concat(g.OrderBy(l => l.X).Select(l => l.Text)))];
    }

    [Theory]
    [InlineData(Sentence)]
    [InlineData("コンピューターでテストしました。「ちょっと待って」と言った。")]
    [InlineData("修复在src/Pilot.Ui/WindowFonts.cs里，版本2.2.1已经发布了！")]
    public void ThePiecesJoinedAreTheWordAndNoneBeginsWithAClosingMarkOrEndsWithAnOpeningOne(string word)
    {
        var pieces = UnspacedText.Pieces(word).ToArray();

        string.Concat(pieces).ShouldBe(word);
        pieces.Where(p => UnspacedText.In(p)).ShouldAllBe(p => p.Length <= 7, "it breaks all along");
        pieces.ShouldAllBe(p => MayStandAlone(p));
    }

    [Fact]
    public void AnotherScriptInItStaysWhole()
    {
        UnspacedText.Pieces("测试在Windows上慢11倍").ShouldBe(["测试在", "Windows", "上慢", "11", "倍"]);
        UnspacedText.Pieces("WindowFonts").ShouldBe(["WindowFonts"]);
        // Korean puts spaces between its words: a word of it is one, as in English.
        UnspacedText.In("확인했습니다").ShouldBeFalse();
        UnspacedText.Pieces("확인했습니다").ShouldBe(["확인했습니다"]);
    }

    [Fact]
    public void ACharacterOfTwoCodeUnitsAndAnAccentAreNeverCutFromWhatTheyBelongTo()
    {
        // 𠮷 and 𡨸 are outside the basic plane, か with a combining voiced mark, 葛 with a variation selector.
        var word = "𠮷𡨸𠮷か\u3099葛\U000E0100々木";

        var pieces = UnspacedText.Pieces(word).ToArray();

        string.Concat(pieces).ShouldBe(word);
        pieces.ShouldAllBe(p => !char.IsLowSurrogate(p[0]) && p[0] != '\u3099' && p[0] != '々' && !p.StartsWith("\U000E0100", StringComparison.Ordinal));
    }

    [Fact]
    public void ASpaceAfterItStaysWithTheLastPiece()
    {
        // Markdown's words end in their space: a piece of its own could begin a line.
        UnspacedText.Pieces("把结果告诉我。 ").ShouldBe(["把结果告", "诉我。 "]);
    }

    [Fact]
    public void ProseBreaksASentenceOfAnyLengthAndALongPathInItAtItsSeparators()
    {
        WrappedProse.Break("你好，今天").ShouldBe(["你好，", "今天"]);
        WrappedProse.Break("修复在src/Pilot.Ui/WindowFonts.cs里").ShouldBe(["修复在", "src/", "Pilot.", "Ui/", "WindowFonts.", "cs", "里"]);
    }

    [Fact]
    public void AnIdeaKeepsItWholeForTheTreeToBreakSinceASpaceWouldShow()
        => IdeasView<RgbaImage>.Soften(Sentence).ShouldBe(Sentence);

    // Every width a column can have, so a mark that would begin a line does so at some of them.
    [Fact]
    public void NoLineOfAMarkdownParagraphBeginsWithAClosingMarkAfterACodeSpanEither()
    {
        var text = "修复在 `src/x.cs`，分支 `glyphs`（**今天早上**）。" + Sentence;
        var tree = SelectableTree.Of(Layout.Builder.Markdown(text, TranscriptEntryView.Prose), breakLongWords: true);

        for (var width = 90; width <= 700; width += 7)
        {
            var lines = Lines(Layout.Engine.Arrange(tree, new Rect<float>(0, 0, width, 4000), new WideMeasure()));

            string.Concat(lines).Replace(" ", "").ShouldBe(text.Replace(" ", "").Replace("`", "").Replace("*", ""), $"at {width}");
            lines.ShouldAllBe(l => MayStandAlone(l), $"at {width}");
            lines.Count.ShouldBeGreaterThan(1, $"at {width}");
        }
    }

    [Fact]
    public void ATooltipsLinesFitAndNoneBeginsWithAClosingMark()
    {
        // 12 units a character, as a Chinese one is at the tooltip's size: 35 fill a line.
        var lines = TooltipLayer<RgbaImage>.Lines(Sentence, Wide).ToArray();

        string.Concat(lines).ShouldBe(Sentence);
        lines.ShouldAllBe(l => Wide(l) <= TooltipLayer<RgbaImage>.MaxWidth && MayStandAlone(l));
        Wide(lines[0]).ShouldBeGreaterThan(TooltipLayer<RgbaImage>.MaxWidth * 0.85f, "the first line is full");
    }

    [Fact]
    public void TheBuddysLinesFitAndGoOnAfterAShortWord()
    {
        var wrapped = TextWrap.Lines(Wide, "看 " + Sentence, 240f, 20);

        wrapped.Truncated.ShouldBeFalse();
        string.Concat(wrapped.Lines).Replace(" ", "").ShouldBe("看" + Sentence);
        wrapped.Lines.ShouldAllBe(l => Wide(l) <= 240f && MayStandAlone(l));
        wrapped.Lines[0].Length.ShouldBeGreaterThan(15, "the sentence begins on the line of the word before it");
    }

    // The Summary card of Home and a flight's page is a Markdown view too, with and without the walk for the legs it names.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheSummaryCardsSentenceStaysInTheCard(bool namesALeg)
    {
        var flight = new Pilot.Contracts.FlightRow
        {
            Code = "PIL1", Repo = "pilot", RepoPath = "/r/pilot", Issue = 1, Title = "Fix it", Branch = "flight/PIL1",
            Worktree = "/r/pilot/w", Base = "main", State = Pilot.Contracts.FlightState.Flying, CreatedAt = Live.At,
        };
        var leg = new Pilot.Contracts.LegRow { Flight = "PIL1", Name = "parser", Order = 1, Goal = "g", DoneWhen = "d", State = Pilot.Contracts.LegState.Flying };
        var legs = namesALeg ? LegBook.For([FlightLine.Build([flight], [], Live.At, [leg]).Single()], null) : null;
        var card = new SummaryCard();

        var tree = card.Parsed((namesALeg ? "PIL1/parser " : "") + Sentence, Palette.Standard, legs);
        var leaves = Layout.Engine.Arrange(tree, new Rect<float>(0, 0, 400, 4000), new WideMeasure())
            .Where(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text })
            .ToList();

        card.Walks.ShouldBe(namesALeg ? 1 : 0);
        leaves.Count.ShouldBeGreaterThan(1);
        leaves.ShouldAllBe(a => a.Bounds.X >= 0 && a.Bounds.X + a.Bounds.Width <= 400);
    }

    // A space the text does not have never shows in a cut one, between the pieces of a sentence or of a word broken by character.
    [Theory]
    [InlineData(Sentence)]
    [InlineData("看看aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa然后")]
    public void TheBuddysCutTextHasNoSpaceTheTextDoesNot(string text)
    {
        var cut = 0;
        for (var width = 60; width <= 300; width += 12)
        {
            for (var lines = 1; lines <= 3; lines++)
            {
                var wrapped = TextWrap.Lines(Wide, text, width, lines);
                if (wrapped.Truncated)
                {
                    cut++;
                    // The last line begins partway through the text.
                    text.ShouldContain(wrapped.Lines[^1][..^TextWrap.Ellipsis.Length].Trim(), Case.Sensitive, $"at {width}, {lines}");
                    wrapped.Lines[^1].ShouldNotContain(" ", Case.Sensitive, $"at {width}, {lines}");
                }
            }
        }
        cut.ShouldBeGreaterThan(10);
    }

    private static float Wide(string text) => text.Length * 12f;

    // Every character as wide as a Chinese one, so the lines are the same on a machine with no face for them.
    private sealed class WideMeasure : Layout.IMeasureContext<float>
    {
        public Layout.Size<float> MeasureText(ReadOnlySpan<char> text, float fontSize) => new(text.Length * fontSize, fontSize * 1.3f);

        public float ToSurface(float designUnits) => designUnits;
    }

    private static bool MayStandAlone(string line) => !Closing.Contains(line.TrimStart()[0]) && !Opening.Contains(line.TrimEnd()[^1]);

    // The text of each line of an arranged tree: its text leaves by their top, then from left to right.
    private static List<string> Lines(System.Collections.Immutable.ImmutableArray<Layout.ArrangedNode<float>> arranged) =>
        [.. arranged
            .Select(a => (Words: (a.Node as Layout.Node.Leaf)?.Content as Layout.Content.Text, a.Bounds))
            .Where(a => a.Words is not null)
            .GroupBy(a => MathF.Round(a.Bounds.Y))
            .OrderBy(g => g.Key)
            .Select(g => string.Concat(g.OrderBy(a => a.Bounds.X).Select(a => a.Words?.Value)))];
}
