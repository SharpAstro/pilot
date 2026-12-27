using System.Collections.Immutable;
using DIR.Lib;
using Pilot.Buddy;
using Pilot.Contracts;
using SharpAstro.Png;
using Shouldly;
using Xunit;
using Layout = DIR.Lib.Layout;

namespace Pilot.Gui.Tests;

/// <summary>
/// Chinese, Japanese and Korean in the chat, on the Chat page and in the buddy's card: what is said, what is typed and what an input method composes is
/// drawn (it was blank: no face the window asked had it), and long lines wrap inside the page. A capture of each is written to PILOT_JOB_ARTIFACTS for the PR.
/// </summary>
public sealed class ChatOtherScriptsTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 27, 8, 48, 0, TimeSpan.Zero);

    internal const string Question = "请检查一下今天早上合并队列里失败的那几个拉取请求，看看是不是同一个原因造成的，如果是的话就把修复放在一个分支里，然后把结果告诉我。";

    internal const string Answer =
        "你好！三个失败的拉取请求都是**同一个原因**，测试在 Windows 上比 Linux 慢十一倍。修复在 `src/Pilot.Ui/WindowFonts.cs`，分支 `chinese-glyphs`。\n\n"
        + "- 第一步：先把字体的回退顺序改好，让中文、日文和韩文都能显示出来（以前是空白的）。\n- 第二步：输入法的候选窗口跟着光标走。\n\n"
        + "日本語もテストしました。한국어도 확인했습니다. A symbol a tool prints: ⎿";

    internal static string ArtifactDir()
    {
        var dir = Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS") is { Length: > 0 } given ? given : Path.Combine(AppContext.BaseDirectory, "captures");
        Directory.CreateDirectory(dir);
        return dir;
    }

    // Whether this machine has a face for them, as Windows does and a bare Linux runner does not: without one there is nothing to see.
    private static bool HasFaces => WindowFonts.For(SessionsCapture.FontPath) is { } fonts && fonts.CanRender("你好の한");

    [Theory]
    [InlineData("dark", 1400, 800)]
    [InlineData("dark", 500, 900)]
    [InlineData("light", 1400, 800)]
    [InlineData("light", 500, 900)]
    [InlineData("night", 500, 900)]
    public async Task TheChatPageDrawsWhatIsSaidTypedAndComposed(string palette, int width, int height)
    {
        if (!HasFaces)
        {
            return;
        }

        using var scope = palette == "light" ? Palette.StandardForCapture(null, dark: false) : null;
        using var renderer = new RgbaImageRenderer((uint)width, (uint)height);
        var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath, Clock = () => At };
        chrome.Night.On = palette == "night";
        TranscriptEntry[] feed =
        [
            new() { Index = 0, Kind = TranscriptKind.User, Text = "你好", At = At },
            new() { Index = 1, Kind = TranscriptKind.Assistant, Text = Answer, At = At },
            new() { Index = 2, Kind = TranscriptKind.User, Text = Question, At = At },
        ];
        chrome.Chat.Load = (after, _) => Task.FromResult(after < 0 ? new ChatPage { Entries = feed, Total = feed.Length } : new ChatPage { Entries = [], Total = feed.Length });
        chrome.Chat.OnSend = _ => Task.FromResult<string?>(null);
        chrome.Show(PilotPage.Chat);
        ImmutableArray<Layout.ArrangedNode<float>> painted = [];
        var data = PageData.For("empty");
        void Frame()
        {
            // The chrome puts its own look at the arranged nodes on the page: this one stands beside it for the frame.
            var look = chrome.Chat.Arranged;
            chrome.Chat.Arranged = nodes => { look?.Invoke(nodes); painted = nodes; };
            chrome.Render(data.Sessions, data.Flights, null, data.Jobs, data.Fleet, data.Repos, new RectF32(0, 0, width, height), data.Machines);
            chrome.Chat.Arranged = look;
        }
        for (var i = 0; i < 100 && chrome.Chat.Entries.Count < feed.Length; i++)
        {
            Frame();
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
        chrome.Chat.Entries.Count.ShouldBe(feed.Length, "the page did not finish loading");

        chrome.Chat.Ui.Focus.Focus(chrome.Chat.Input);
        chrome.Chat.Input.InsertText("你好，今天");
        Frame();
        var before = chrome.Chat.Ui.CaretRect;
        before.Width.ShouldBeGreaterThan(0, "the box has the keyboard, so its caret is painted");
        chrome.Chat.Input.SetComposition("ni'hao", 6, 0);
        Frame();

        // The pinyin stands in the box, after what is typed: the caret is past it.
        (chrome.Chat.Ui.CaretRect.UpperLeft.X - before.UpperLeft.X).ShouldBeGreaterThan(20);
        var said = painted.Select(a => (Text: ((a.Node as Layout.Node.Leaf)?.Content as Layout.Content.Text)?.Value ?? "", a.Bounds)).Where(a => UnspacedText.In(a.Text)).ToList();
        said.Sum(a => a.Text.Length).ShouldBeGreaterThan(180, "all three messages are on the page");
        said.ShouldAllBe(a => a.Bounds.X >= 0 && a.Bounds.X + a.Bounds.Width <= width);
        said.ShouldAllBe(a => HasInk(renderer.Surface, a.Bounds));

        File.WriteAllBytes(Path.Combine(ArtifactDir(), $"chat-other-scripts-{palette}-{width}.png"), PngWriter.Encode(renderer.Surface.Pixels, width, height));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheBuddysCardDrawsThemAndNoLineBeginsWithAComma(bool dark)
    {
        var page = new ChatPage
        {
            Total = 2,
            Entries = [new TranscriptEntry { Index = 1, Kind = TranscriptKind.User, Text = Question }, new TranscriptEntry { Index = 2, Kind = TranscriptKind.Assistant, Text = Answer }],
        };
        var chat = new BuddyChat(new PageNode(page), new NoGui(), () => null);
        await chat.RefreshAsync(CancellationToken.None);
        chat.Type("好的，");
        chat.Compose("xie'xie", -1);
        const int width = 420, height = 760;
        using var renderer = new RgbaImageRenderer(width, height);

        var layout = BuddyScene.Draw(renderer, SessionsCapture.FontPath, BuddyPalette.For(dark), BuddyScene.ViewOf(new BuddyModel(TimeProvider.System)), 1f, true, 0, pen => ChatCard.Build(pen, chat));

        var lines = layout.Card.ShouldNotBeNull().Lines;
        // A line is one or more runs of a tone: the leftmost of each begins it.
        var first = lines.GroupBy(l => MathF.Round(l.Y)).Select(g => g.MinBy(l => l.X).ShouldNotBeNull().Text).ToList();
        first.ShouldAllBe(text => !text.StartsWith('，') && !text.StartsWith('。') && !text.StartsWith('）'));
        if (!HasFaces)
        {
            return;
        }
        lines.Where(l => UnspacedText.In(l.Text)).ShouldAllBe(l => HasInk(renderer.Surface,
            new Rect<float>(layout.CardX + l.X * layout.CardScale, layout.CardY + l.Y * layout.CardScale, l.Width * layout.CardScale, l.Height * layout.CardScale)));

        File.WriteAllBytes(Path.Combine(ArtifactDir(), $"buddy-other-scripts-{(dark ? "dark" : "light")}.png"), PngWriter.Encode(renderer.Surface.Pixels, width, height));
    }

    // As the window's: the words a mark stays with go to the next line with it, after a code span or a bold run too.
    [Fact]
    public void NoLineOfTheBuddysMarkdownBeginsWithAClosingMarkAfterACodeSpanEither()
    {
        var text = "修复在 `src/x.cs`，分支 `glyphs`（**今天早上**）。" + Question;
        using var renderer = new WideRenderer();
        var pen = new Pen<RgbaImage>(renderer, SessionsCapture.FontPath, 0, 0, 1f);

        // From 9 characters a line: in less, a name and its mark may not fit on one.
        for (var width = 120; width <= 500; width += 3)
        {
            var md = ChatMarkdown.Layout(pen, text, 0, 0, width, 13f, 18f, int.MaxValue);
            var lines = md.Lines.GroupBy(l => l.Y).Select(g => string.Concat(g.OrderBy(l => l.X).Select(l => l.Text))).ToList();

            lines.ShouldAllBe(l => MayStandAlone(l), $"at {width}");
            lines.Count.ShouldBeGreaterThan(1, $"at {width}");
        }
    }

    // What no line may begin and end with, of the marks the text holds.
    private static bool MayStandAlone(string line) => !"，。）！？」、".Contains(line.TrimStart()[0]) && !"（「".Contains(line.TrimEnd()[^1]);

    // Every character as wide as the font size, so the buddy's lines are the same on a machine with no face for them.
    internal sealed class WideRenderer() : RgbaImageRenderer(16, 16)
    {
        public override (float Width, float Height) MeasureText(ReadOnlySpan<char> text, string fontFamily, float fontSize) => (text.Length * fontSize, fontSize * 1.3f);
    }

    // Whether anything is drawn in the rectangle: a few pixels of it differ from its first one, as few as a full stop's in the night reds.
    private static bool HasInk(RgbaImage image, Rect<float> at)
    {
        int left = Math.Max(0, (int)at.X), top = Math.Max(0, (int)at.Y), right = Math.Min(image.Width, (int)(at.X + at.Width)), bottom = Math.Min(image.Height, (int)(at.Y + at.Height));
        int Sum(int x, int y) => image.Pixels[(y * image.Width + x) * 4] + image.Pixels[(y * image.Width + x) * 4 + 1] + image.Pixels[(y * image.Width + x) * 4 + 2];
        var inked = 0;
        for (var y = top; y < bottom; y++)
        {
            for (var x = left; x < right; x++)
            {
                inked += Math.Abs(Sum(x, y) - Sum(left, top)) > 30 ? 1 : 0;
            }
        }
        return inked > 3;
    }

    private sealed class PageNode(ChatPage page) : IBuddyNode
    {
        public Task<string?> SayAsync(string text, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

        public Task<string?> AskAsync(string question, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

        public Task<string?> ChatNowAsync(string sendId, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

        public Task<string?> AnswerAskAsync(string requestId, string decision, string? words, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

        public Task<ChatPage?> GetChatAsync(int after, CancellationToken cancellationToken) => Task.FromResult<ChatPage?>(page);
    }

    private sealed class NoGui : IGuiHandOff
    {
        public bool Open(string link) => false;
    }
}
