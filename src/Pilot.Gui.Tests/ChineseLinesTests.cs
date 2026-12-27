using DIR.Lib;
using Pilot.Buddy;
using Shouldly;
using Xunit;
using Layout = DIR.Lib.Layout;

namespace Pilot.Gui.Tests;

/// <summary>
/// Chinese and Japanese put no space between words, and every view here wraps at spaces: a sentence was one word, cut every 24 characters, so its lines were half
/// empty and some began with a comma. Where such a line may break is DIR.Lib's rule (<see cref="UnspacedText"/>, tested there); these are the views that wrap by it.
/// </summary>
public sealed class ChineseLinesTests
{
    private const string Sentence = "请检查一下今天早上合并队列里失败的那几个拉取请求，看看是不是同一个原因造成的（如果是的话，就把修复放在一个分支里）。";

    // What no line may begin and end with, of the marks the texts here hold: the wide ones, those Chinese shares with other scripts, and ASCII's.
    private const string Closing = "，。）！？」、ーっ" + "”’…" + ",.:;!?)", Opening = "（「" + "“‘" + "(";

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

    [Fact]
    public void ProseBreaksASentenceOfAnyLengthAndALongPathInItAtItsSeparators()
    {
        WrappedProse.Break("你好，今天").ShouldBe(["你好，", "今天"]);
        WrappedProse.Break("修复在src/Pilot.Ui/WindowFonts.cs里").ShouldBe(["修复在", "src/", "Pilot.", "Ui/", "WindowFonts.", "cs", "里"]);
        // Two ASCII marks side by side are a path's own, and are parted as they are in a path alone.
        WrappedProse.Break("修复在src/.github/workflows/dotnet.yml里").ShouldBe(["修复在", "src/", ".", "github/", "workflows/", "dotnet.", "yml", "里"]);
    }

    [Fact]
    public void AnIdeaKeepsItWholeForTheTreeToBreakSinceASpaceWouldShow()
        => IdeasView<RgbaImage>.Soften(Sentence).ShouldBe(Sentence);

    // A name or path is cut after its separators and by length, which looked at nothing that follows: a comma after one could begin a line.
    [Theory]
    [InlineData("docs/aaaaaaaaaaaaaaaaaaaaaaaa/，")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaa，然后")]
    [InlineData("修复在docs/aaaaaaaaaaaaaaaaaaaaaaaa，")]
    [InlineData("他说“aaaaaaaaaaaaaaaaaaaaaaaa”然后")]
    [InlineData("他说“docs/aaaaaaaaaaaaaaaaaaaaaaaa/”然后")]
    [InlineData("修复在docs/aaaaaaaaaaaaaaaaaaaaaaaa……然后")]
    [InlineData("docs/aaaaaaaaaaaaaaaaaaaaaaaa/”")]
    [InlineData("修复在docs/aaaaaaaaaaaaaaaaaaaaaaaa,然后")]
    public void ProseLeavesOutACutThatWouldBeginALineWithAClosingMark(string word)
    {
        var pieces = WrappedProse.Break(word).ToArray();

        string.Concat(pieces).ShouldBe(word);
        pieces.ShouldAllBe(p => MayStandAlone(p) && p.Length <= WrappedProse.LongWord);
        pieces.Length.ShouldBeGreaterThan(1);
    }

    private const string Thai = "การทดสอบนี้ล้มเหลวเพราะเครื่องช้าเกินไปและคิวงานยาวมากจึงต้องรอให้งานก่อนหน้าทำเสร็จก่อนแล้วจึงเริ่มใหม่อีกครั้งในวันพรุ่งนี้เช้าที่สำนักงาน";
    private const string Faces = "x😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀";

    // Thai puts no space between words either, and many of its characters are accents: a cut the marks refuse moves to the character before, and is not left out.
    // From every start, since where the cuts by length fall is what decides whether one is refused.
    [Theory]
    [InlineData(Thai, 24)]
    [InlineData(Thai, 12)]
    [InlineData(Faces, 24)]
    [InlineData(Faces, 12)]
    [InlineData("ẹ̀ẹ̀ẹ̀ẹ̀ẹ̀ẹ̀ẹ̀ẹ̀ẹ̀ẹ̀ẹ̀ẹ̀ẹ̀ẹ̀ẹ̀ẹ̀ẹ̀ẹ̀ẹ̀ẹ̀ẹ̀ẹ̀ẹ̀ẹ̀", 24)]
    [InlineData("他说“" + Thai + "”然后", 24)]
    public void ALongWordFullOfRefusedCutsIsStillInPiecesOfItsLength(string text, int longWord)
    {
        for (var start = 0; start < text.Length - longWord; start++)
        {
            if (char.IsLowSurrogate(text[start]))
            {
                continue;
            }
            var word = text[start..];
            var pieces = WrappedProse.Break(word, longWord).ToArray();

            string.Concat(pieces).ShouldBe(word, $"from {start}");
            pieces.ShouldAllBe(p => p.Length <= longWord, $"from {start}");
            pieces.Skip(1).ShouldAllBe(p => !IsAccent(p[0]) && !char.IsLowSurrogate(p[0]), $"from {start}");
            // Moved by a few characters, so the pieces are as few as they can be.
            pieces.Length.ShouldBeLessThanOrEqualTo(word.Length / (longWord - 4) + 3, $"from {start}");
        }
    }

    // The dots of a table of contents: no cut among them keeps one off a line's start, and one piece of them runs past the page.
    [Fact]
    public void ARunOfMarksLongerThanALineIsCutByItsLength()
    {
        var word = "第一章" + new string('…', 60) + "12";

        var pieces = WrappedProse.Break(word).ToArray();

        string.Concat(pieces).ShouldBe(word);
        pieces.ShouldAllBe(p => p.Length <= WrappedProse.LongWord);
        TooltipLayer<RgbaImage>.Lines(word, Wide).ShouldAllBe(l => Wide(l) <= TooltipLayer<RgbaImage>.MaxWidth);
    }

    [Theory]
    [InlineData(Thai)]
    [InlineData(Faces)]
    public void ALongWordInAnotherScriptStaysInItsColumnAndIsShownWhole(string word)
    {
        var measure = new GlyphMeasure();
        foreach (var width in new[] { 290, 420 })
        {
            var page = Layout.Engine.Arrange(SelectableTree.Of(Layout.Builder.Markdown(word, TranscriptEntryView.Prose), breakLongWords: true), new Rect<float>(0, 0, width, 4000), measure);
            var prose = Layout.Engine.Arrange(WrappedProse.Of(word, 13f, default, maxLines: 6), new Rect<float>(0, 0, width, 4000), measure);

            foreach (var arranged in new[] { page, prose })
            {
                arranged.Where(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text }).ShouldAllBe(a => a.Bounds.X + a.Bounds.Width <= width, $"at {width}");
                string.Concat(Lines(arranged)).Trim().ShouldBe(word, $"at {width}");
            }
        }
        // A table's cell in a card, where a word is long at 12 characters.
        var cell = Layout.Engine.Arrange(SelectableTree.Of(Layout.Builder.Markdown(word, TranscriptEntryView.Prose), breakLongWords: true, longWord: 12), new Rect<float>(0, 0, 110, 4000), measure);
        cell.Where(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text }).ShouldAllBe(a => a.Bounds.X + a.Bounds.Width <= 110);

        var tip = TooltipLayer<RgbaImage>.Lines(word, text => measure.MeasureText(text, 12f).Width).ToArray();
        string.Concat(tip).ShouldBe(word);
        tip.ShouldAllBe(l => l.Length > 0 && !IsAccent(l[0]) && !char.IsLowSurrogate(l[0]) && measure.MeasureText(l, 12f).Width <= TooltipLayer<RgbaImage>.MaxWidth);
    }

    // A name that is a word of its own, its comma ASCII's: it holds nothing Chinese, and the sentence it is in does.
    [Fact]
    public void NoLineOfProseBeginsWithTheCommaOfANameThatIsAWordOfItsOwn()
    {
        const string Text = "修复在 docs/aaaaaaaaaaaaaaaaaaaaaaaa, 然后告诉我结果。";
        for (var width = 90; width <= 700; width += 7)
        {
            var lines = Lines(Layout.Engine.Arrange(WrappedProse.Of(Text, 13f, default), new Rect<float>(0, 0, width, 4000), new WideMeasure()));

            string.Concat(lines).TrimEnd().ShouldBe(Text, $"at {width}");
            lines.ShouldAllBe(l => MayStandAlone(l), $"at {width}");
        }
    }

    // Every width a column can have, so a mark that would begin a line does so at some of them.
    [Theory]
    [InlineData("修复在 `src/x.cs`，分支 `glyphs`（**今天早上**）。")]
    [InlineData("他说“`src/Pilot.Ui/WindowFonts.cs`”然后")]
    [InlineData("修复在 `src/Pilot.Ui/WindowFonts.cs`……然后")]
    [InlineData("把分支命名为“**chinese-glyphs-and-a-long-name**”然后推送。")]
    [InlineData("他说“docs/aaaaaaaaaaaaaaaaaaaaaaaa/”然后")]
    [InlineData("修复在 `src/Pilot.Ui/WindowFonts.cs`,分支 docs/aaaaaaaaaaaaaaaaaaaaaaaa, 然后(`src/Pilot.Ui/WindowFonts.cs`)")]
    public void NoLineOfAMarkdownParagraphBeginsWithAClosingMarkAfterACodeSpanEither(string start)
    {
        var text = start + Sentence;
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

    // Each of these holds a name or path wider than the narrow lines here, so it is cut by width, right before the mark after it at some of them.
    [Theory]
    [InlineData("修复在src/Pilot.Ui/WindowFonts.cs，分支已经推送，然后告诉我结果。")]
    [InlineData("修复在src/Pilot.Ui/WindowFonts.cs。")]
    [InlineData("修复在 `src/Pilot.Ui/WindowFonts.cs`，分支 `chinese-glyphs`。")]
    [InlineData("他说“src/Pilot.Ui/WindowFonts.cs”。然后")]
    [InlineData("**修复在src/Pilot.Ui/WindowFonts.cs**）。然后")]
    [InlineData("**aaaaaaaaaaaaaaaaaaaaaaaaaaaaaa**，然后（`docs/aaaaaaaaaaaaaaaaaaaaaaaa`）。")]
    [InlineData("看[src/Pilot.Ui/WindowFonts.cs](https://example.com/a)，然后")]
    [InlineData("```\nvar path = aaaaaaaaaaaaaaaaaaaaaaaaaaaa，然后。\n```")]
    [InlineData("他说“src/Pilot.Ui/WindowFonts.cs”然后")]
    [InlineData("他说“`src/Pilot.Ui/WindowFonts.cs`”然后")]
    [InlineData("修复在 `src/Pilot.Ui/WindowFonts.cs`……然后")]
    [InlineData("把分支命名为“**chinese-glyphs**”然后推送。")]
    [InlineData("```\n// 他说“src/Pilot.Ui/WindowFonts.cs”……然后\n```")]
    [InlineData("修复在src/Pilot.Ui/WindowFonts.cs,分支(`chinese-glyphs`)已经推送.")]
    [InlineData("看`docs/aaaaaaaaaaaaaaaaaaaaaaaa.md`:github.com/SharpAstro/pilot/blob/main/src/Pilot.Ui/WindowFonts.cs然后")]
    [InlineData("看`docs/aaaaaaaaaaaaaaaaaaaaaaaaaa/`……chinese-glyphs然后")]
    public void NoLineOfTheBuddysBeginsWithAClosingMarkAfterALongName(string markdown)
    {
        var text = markdown.Replace("```\n", "").Replace("\n```", "").Replace("`", "").Replace("*", "").Replace("[", "").Replace("](https://example.com/a)", "");
        for (var width = 60; width <= 730; width++)
        {
            var chat = BuddyLines(markdown, width);
            string.Concat(chat).Replace(" ", "").ShouldBe(text.Replace(" ", ""), $"chat at {width}");
            chat.ShouldAllBe(l => MayStandAlone(l) && l.Length * 13f <= width, $"chat at {width}");

            var bubble = TextWrap.Lines(Wide, text, width, 100).Lines;
            string.Concat(bubble).Replace(" ", "").ShouldBe(text.Replace(" ", ""), $"bubble at {width}");
            bubble.ShouldAllBe(l => MayStandAlone(l) && Wide(l) <= width, $"bubble at {width}");
        }
    }

    // A curly quote and an ellipsis are no script's own, so they stay with the name in a text with nothing Chinese in it too; the dots and slashes of its path do not.
    [Fact]
    public void AQuoteAndAnEllipsisStayWithANameInAnyText()
    {
        for (var width = 60; width <= 500; width++)
        {
            var chat = BuddyLines("see “`src/Pilot.Ui/WindowFonts.cs`”… then", width);
            var bubble = TextWrap.Lines(Wide, "see “src/Pilot.Ui/WindowFonts.cs”… then", width, 100).Lines;

            chat.Concat(bubble).ShouldAllBe(l => !l.StartsWith('”') && !l.StartsWith('…') && !l.EndsWith('“'), $"at {width}");
        }
        TextWrap.Lines(Wide, "src/Pilot.Ui/WindowFonts.cs", 288, 9).Lines.ShouldBe(["src/Pilot.Ui/WindowFonts", ".cs"]);
    }

    [Fact]
    public void TheEndOfANameThatFillsTheLineGoesWithTheMarkAfterIt()
    {
        BuddyLines("分支 `chinese-glyphs`。", 184).ShouldBe(["分支", "chinese-glyph", "s。"]);
        TextWrap.Lines(Wide, "分支chinese-glyphs。", 168, 9).Lines.ShouldBe(["分支", "chinese-glyph", "s。"]);
        // Text without these scripts is cut at the last character that fits, as before.
        TextWrap.Lines(Wide, "chinese-glyphs.", 168, 9).Lines.ShouldBe(["chinese-glyphs", "."]);
    }

    // The tooltip cuts at its own length, 40 characters; each narrow enough here that nothing is halved.
    [Theory]
    [InlineData("docs/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa/，看看")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa，看看")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa”看看")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa……看看")]
    public void ATooltipLeavesOutSuchACutToo(string word)
    {
        var lines = TooltipLayer<RgbaImage>.Lines(word, text => text.Length * 8f).ToArray();

        string.Concat(lines).ShouldBe(word);
        lines.ShouldAllBe(l => MayStandAlone(l));
    }

    [Fact]
    public void ALegNamedInsideAChineseSentenceHasItsTip()
    {
        var walk = new LegText(Legs());

        var tree = walk.Walk(Layout.Builder.Markdown("请看PIL1/parser，然后把PIL1/parser的结果告诉我。", TranscriptEntryView.Prose));
        var tipped = Layout.Engine.Arrange(tree, new Rect<float>(0, 0, 2000, 4000), new WideMeasure())
            .Where(a => a.Node.Tooltip is not null)
            .Select(a => ((Layout.Content.Text)((Layout.Node.Leaf)a.Node).Content).Value)
            .ToList();

        tipped.Count.ShouldBe(2);
        tipped.ShouldAllBe(t => t.Contains("PIL1/parser"));
    }

    // DIR.Lib's Markdown cuts the sentence, so the page's own cut of long words adds no leaf to it.
    [Fact]
    public void TheTreeOfAChineseParagraphHasTheLeavesMarkdownMadeAndNoMore()
    {
        var parsed = Layout.Builder.Markdown(Sentence, TranscriptEntryView.Prose);

        var made = Texts(parsed);
        Texts(SelectableTree.Of(parsed, breakLongWords: true)).ShouldBe(made);

        made.Count.ShouldBeGreaterThan(10);
    }

    private static List<string> Texts(Layout.Node tree) =>
        [.. Layout.Engine.Arrange(tree, new Rect<float>(0, 0, 200, 4000), new WideMeasure())
            .Select(a => ((a.Node as Layout.Node.Leaf)?.Content as Layout.Content.Text)?.Value)
            .OfType<string>()];

    // The Summary card of Home and a flight's page is a Markdown view too, with and without the walk for the legs it names.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheSummaryCardsSentenceStaysInTheCard(bool namesALeg)
    {
        var legs = namesALeg ? Legs() : null;
        var card = new SummaryCard();

        var tree = card.Parsed((namesALeg ? "PIL1/parser " : "") + Sentence, Palette.Standard, legs);
        var leaves = Layout.Engine.Arrange(tree, new Rect<float>(0, 0, 400, 4000), new WideMeasure())
            .Where(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text })
            .ToList();

        card.Walks.ShouldBe(namesALeg ? 1 : 0);
        leaves.Count.ShouldBeGreaterThan(1);
        leaves.ShouldAllBe(a => a.Bounds.X >= 0 && a.Bounds.X + a.Bounds.Width <= 400);
    }

    private static LegBook Legs()
    {
        var flight = new Pilot.Contracts.FlightRow
        {
            Code = "PIL1", Repo = "pilot", RepoPath = "/r/pilot", Issue = 1, Title = "Fix it", Branch = "flight/PIL1",
            Worktree = "/r/pilot/w", Base = "main", State = Pilot.Contracts.FlightState.Flying, CreatedAt = Live.At,
        };
        var leg = new Pilot.Contracts.LegRow { Flight = "PIL1", Name = "parser", Order = 1, Goal = "g", DoneWhen = "d", State = Pilot.Contracts.LegState.Flying };
        return LegBook.For([FlightLine.Build([flight], [], Live.At, [leg]).Single()], null);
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

    // Half its size a character and none for an accent or the second half of a pair, about as a font draws Thai.
    private sealed class GlyphMeasure : Layout.IMeasureContext<float>
    {
        public Layout.Size<float> MeasureText(ReadOnlySpan<char> text, float fontSize)
        {
            var width = 0f;
            foreach (var c in text)
            {
                width += IsAccent(c) || char.IsLowSurrogate(c) ? 0f : char.IsHighSurrogate(c) ? fontSize : fontSize * 0.55f;
            }
            return new(width, fontSize * 1.3f);
        }

        public float ToSurface(float designUnits) => designUnits;
    }

    private static bool IsAccent(char c) => char.GetUnicodeCategory(c) is System.Globalization.UnicodeCategory.NonSpacingMark or System.Globalization.UnicodeCategory.SpacingCombiningMark;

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
