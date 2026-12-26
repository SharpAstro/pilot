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
public sealed class UnspacedTextTests
{
    private const string Sentence = "请检查一下今天早上合并队列里失败的那几个拉取请求，看看是不是同一个原因造成的（如果是的话，就把修复放在一个分支里）。";

    // What no line may begin and end with, of the marks the texts here hold.
    private const string Closing = "，。）！？」、ーっ", Opening = "（「";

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
