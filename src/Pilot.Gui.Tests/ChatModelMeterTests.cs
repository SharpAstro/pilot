using Console.Lib;
using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using Pilot.Ui;
using SharpAstro.Png;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// The watchtower chat's model and effort switch and its context and spend meter (PIL1859): what the page's pair and choices show, a press sent to the
/// node and working until it answers, a waiting switch said in a reserved row, the meter at low and near-full use, neither with no session on the page,
/// no overlap or silent cut at 520 and 1500 wide with long content, the contrast figures on the foot's background and captures written to
/// PILOT_JOB_ARTIFACTS. CPU-rendered, no node, no real process.
/// </summary>
public sealed class ChatModelMeterTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 14, 9, 40, 12, TimeSpan.Zero);
    private static readonly string[] Pairs = ["sonnet-low", "sonnet-medium", "sonnet-high", "sonnet-xhigh", "opus-low", "opus-medium", "opus-high", "opus-xhigh"];

    private static SessionRow Row(long context, long window = 200_000, long spend = 4_200_000) => new()
    {
        Id = "w1", SessionId = "w1", Name = "watchtower", Kind = SessionKind.Background, Cwd = "C:\\x", Role = SessionRole.Watchtower, ContextTokens = context, ContextWindow = window,
        State = SessionState.Working, SpendWeighted = spend, StartedAt = new DateTimeOffset(2026, 11, 13, 9, 0, 0, TimeSpan.Zero).AddDays(-2), Model = "opus", Effort = "high",
    };

    private static ChatPage Page(SessionRow? row, string setting = "opus-high", string? waits = null, double share = 60, string? long_ = null) => new()
    {
        Entries = [new TranscriptEntry { Index = 0, Kind = TranscriptKind.User, At = At, Text = long_ ?? "check the flights" }],
        Total = 1,
        WatchtowerRow = row,
        WatchtowerSetting = row is null ? null : setting,
        WatchtowerChoices = row is null ? null : Pairs,
        SwitchWaits = waits,
        CompactShare = row is null ? null : share,
    };

    private static async Task<ChatView<RgbaImage>> OpenAsync(RgbaImageRenderer renderer, ChatPage page, Func<string, Task<string?>>? send, bool night = false, bool embedded = false, Action<ChatView<RgbaImage>>? setup = null)
    {
        var chat = new ChatView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath, Time = new FakeClock(), Embedded = embedded };
        chat.Night = new NightSwitch { On = night };
        chat.Load = (after, _) => Task.FromResult(page with { Entries = after < 0 ? page.Entries : [] });
        chat.OnSend = _ => Task.FromResult<string?>(null);
        chat.OnSwitchModel = send;
        setup?.Invoke(chat);
        chat.Open();
        for (var i = 0; i < 500 && chat.Entries.Count == 0; i++)
        {
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
        chat.Close();
        return chat;
    }

    private static string Described(ChatView<RgbaImage> chat, int width = 900) =>
        string.Join(' ', Layout.Engine.Arrange(chat.Tree(), new Rect<int>(0, 0, width, 800), CellMeasureContext.PixelAuthored)
            .Select(a => a.Node).OfType<Layout.Node.Leaf>().Select(l => l.Content).OfType<Layout.Content.Text>().Select(t => t.Value.Trim()));

    private static string Flat(string text) => System.Text.RegularExpressions.Regex.Replace(text, @"\s+", " ");

    private static List<string> Actions(ChatView<RgbaImage> chat)
    {
        chat.Render(new RectF32(0, 0, 1280, 800));
        var regions = new List<ClickableRegion>();
        chat.CollectPaintedRegions(regions);
        return [.. regions.Select(r => r.Result).OfType<HitResult.ButtonHit>().Select(b => b.Action)];
    }

    private static void Click(ChatView<RgbaImage> chat, string action)
    {
        chat.Render(new RectF32(0, 0, 1280, 800));
        var regions = new List<ClickableRegion>();
        chat.CollectPaintedRegions(regions);
        regions.Single(r => r.Result is HitResult.ButtonHit b && b.Action == action).OnClick.ShouldNotBeNull().Invoke(InputModifier.None);
    }

    private static TaskCompletionSource<string?> Held() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private const string Opus = "chat:switch:model:opus";
    private const string Sonnet = "chat:switch:model:sonnet";
    private const string Low = "chat:switch:effort:low";

    [Fact]
    public async Task TheSwitchOffersThePagesModelsAndEffortsAndNothingElse()
    {
        using var renderer = new RgbaImageRenderer(1280, 800);
        var chat = await OpenAsync(renderer, Page(Row(118_000)), _ => Task.FromResult<string?>(null));
        var actions = Actions(chat);
        actions.Where(a => a.StartsWith("chat:switch:model:")).ShouldBe([Sonnet, Opus], ignoreOrder: true);
        actions.Where(a => a.StartsWith("chat:switch:effort:")).Count().ShouldBe(4);
        var words = Flat(Described(chat));
        words.ShouldContain("Sonnet");
        words.ShouldContain("Opus");
        words.ShouldContain("xhigh");
    }

    [Fact]
    public async Task APressSendsThePairToThisNodeOnceAndTheSegmentIsWorkingUntilTheAnswer()
    {
        using var renderer = new RgbaImageRenderer(1280, 800);
        var hold = Held();
        var sent = new List<string>();
        var chat = await OpenAsync(renderer, Page(Row(118_000)), pair => { sent.Add(pair); return hold.Task; });
        chat.Track = (work, _) => work();
        Click(chat, Low);
        sent.ShouldBe(["opus-low"]);
        // A second press, of any segment, is not taken while the node has the first.
        Click(chat, Sonnet);
        sent.Count.ShouldBe(1);
        hold.SetResult(null);
        // The chosen segment is the page's: the node's page still says opus-high, so the bar does too.
        Flat(Described(chat)).ShouldContain("high");
    }

    [Fact]
    public async Task AModelPressKeepsTheEffortAndARefusalIsSaidUnderTheBars()
    {
        using var renderer = new RgbaImageRenderer(1280, 800);
        var sent = new List<string>();
        var chat = await OpenAsync(renderer, Page(Row(118_000), "opus-xhigh"), pair => { sent.Add(pair); return Task.FromResult<string?>("refused: the start gate holds sonnet"); });
        chat.Track = (work, _) => work();
        Click(chat, Sonnet);
        sent.ShouldBe(["sonnet-xhigh"]);
        Flat(Described(chat)).ShouldContain("refused: the start gate holds sonnet");
    }

    [Fact]
    public async Task ASwitchForAnotherNodeIsSentThereAndOnlyWhereTheChatHasTheCommand()
    {
        using var renderer = new RgbaImageRenderer(1280, 800);
        var page = Page(Row(118_000));
        var node = new NodeMark("de1", "de1", "DE1", false);
        var sent = new List<string>();
        var chat = await OpenAsync(renderer, page, _ => throw new InvalidOperationException("this node's command must not be used"), setup: c =>
        {
            c.LoadOn = (_, after, _) => Task.FromResult(page with { Entries = after < 0 ? page.Entries : [] });
            c.OnSendOn = (_, _) => Task.FromResult<string?>(null);
            c.SwitchTo(node);
            c.OnSwitchModelOn = (to, pair) => { sent.Add($"{to.Name}:{pair}"); return Task.FromResult<string?>(null); };
        });
        chat.Track = (work, _) => work();
        Click(chat, Sonnet);
        sent.ShouldBe(["DE1:sonnet-high"]);

        var without = await OpenAsync(renderer, page, null, setup: c =>
        {
            c.LoadOn = (_, after, _) => Task.FromResult(page with { Entries = after < 0 ? page.Entries : [] });
            c.OnSendOn = (_, _) => Task.FromResult<string?>(null);
            c.SwitchTo(node);
        });
        Actions(without).ShouldNotContain(a => a.StartsWith("chat:switch:"));
        Flat(Described(without)).ShouldContain("context");
    }

    [Fact]
    public async Task AWaitingSwitchSaysWhyInARowKeptForItSoNothingMoves()
    {
        using var renderer = new RgbaImageRenderer(1280, 800);
        var send = (Func<string, Task<string?>>)(_ => Task.FromResult<string?>(null));
        var quiet = await OpenAsync(renderer, Page(Row(118_000)), send);
        var waiting = await OpenAsync(renderer, Page(Row(118_000), "opus-high", "its turn ends first"), send);
        Flat(Described(waiting)).ShouldContain("Switches to Opus at high · its turn ends first");
        Flat(Described(quiet)).ShouldNotContain("Switches to");
        float Top(ChatView<RgbaImage> c, string text) => Layout.Engine.Arrange(c.Tree(), new Rect<float>(0, 0, 900, 800), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f))
            .Where(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text t } && t.Value.Trim().StartsWith(text, StringComparison.Ordinal)).Select(a => a.Bounds.Y).First();
        Top(waiting, "context").ShouldBe(Top(quiet, "context"), 0.01f);
        Top(waiting, "Opus").ShouldBe(Top(quiet, "Opus"), 0.01f);
    }

    [Fact]
    public async Task TheMeterSaysTheContextWhereItCompactsAndTheSpendInTheSessionsPagesWords()
    {
        using var renderer = new RgbaImageRenderer(1280, 800);
        var low = Flat(Described(await OpenAsync(renderer, Page(Row(24_000)), null)));
        low[low.IndexOf("context", StringComparison.Ordinal)..].ShouldStartWith("context 24k of 200k (12%) · compacts at 60% when idle · spend 4.2M over 2 d");
        low.ShouldNotContain("near full");
        var full = Flat(Described(await OpenAsync(renderer, Page(Row(184_000)), null)));
        full[full.IndexOf("context", StringComparison.Ordinal)..].ShouldStartWith("context 184k of 200k (92%) · near full, compacts at 60% when idle · spend 4.2M over 2 d");
        // At the share exactly, it is near full too.
        Flat(Described(await OpenAsync(renderer, Page(Row(120_000)), null))).ShouldContain("near full");
        Flat(Described(await OpenAsync(renderer, Page(Row(119_000)), null))).ShouldNotContain("near full");
    }

    [Fact]
    public async Task NeitherShowsWithNoSessionOnThePageOrInADesignsChatAndTheMeterAloneShowsWithoutTheCommand()
    {
        using var renderer = new RgbaImageRenderer(1280, 800);
        var send = (Func<string, Task<string?>>)(_ => Task.FromResult<string?>(null));
        var none = await OpenAsync(renderer, Page(null), send);
        Actions(none).ShouldNotContain(a => a.StartsWith("chat:switch:"));
        Flat(Described(none)).ShouldNotContain("context");
        var design = await OpenAsync(renderer, Page(Row(118_000)), send, embedded: true);
        Actions(design).ShouldNotContain(a => a.StartsWith("chat:switch:"));
        Flat(Described(design)).ShouldNotContain("context 118k");
        var meterOnly = await OpenAsync(renderer, Page(Row(118_000)), null);
        Actions(meterOnly).ShouldNotContain(a => a.StartsWith("chat:switch:"));
        Flat(Described(meterOnly)).ShouldContain("context 118k of 200k (59%)");
    }

    private static string LongWords => string.Join(' ', Enumerable.Repeat("a very long message about C:\\Users\\SebastianGodelet\\source\\repos\\sharpastro\\pilot\\.claude\\worktrees\\pil1859\\src", 6));

    [Theory]
    [InlineData(false, 520)]
    [InlineData(false, 1500)]
    [InlineData(true, 520)]
    [InlineData(true, 1500)]
    public async Task NothingOverlapsOrIsCutSilentlyWithLongContent(bool night, int width)
    {
        using var renderer = new RgbaImageRenderer((uint)width, 800);
        var send = (Func<string, Task<string?>>)(_ => Task.FromResult<string?>(null));
        foreach (var page in new[] { Page(Row(24_000), long_: LongWords), Page(Row(184_000, spend: 1_234_567_890), "sonnet-xhigh", "held by the start gate: opus is over its limit until 22:00 UTC, so it waits for the next idle look", 60, LongWords) })
        {
            var chat = await OpenAsync(renderer, page, send, night);
            var arranged = Layout.Engine.Arrange(chat.Tree(), new Rect<float>(0, 0, width, 800), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f));
            TextOverlap.Faults(arranged).Select(f => f.Line).ShouldBeEmpty();
        }
    }

    private static double Luminance(RGBAColor32 c)
    {
        static double Linear(byte v)
        {
            var s = v / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Linear(c.Red) + 0.7152 * Linear(c.Green) + 0.0722 * Linear(c.Blue);
    }

    private static double Contrast(RGBAColor32 a, RGBAColor32 b)
    {
        var (hi, lo) = (Math.Max(Luminance(a), Luminance(b)), Math.Min(Luminance(a), Luminance(b)));
        return (hi + 0.05) / (lo + 0.05);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheWordsReachFourPointFiveAndTheFillThreeOnTheFootsBackground(bool night)
    {
        using var renderer = new RgbaImageRenderer(1280, 800);
        var palette = night ? Palette.Night : Palette.Standard;
        foreach (var context in new long[] { 24_000, 184_000 })
        {
            var chat = await OpenAsync(renderer, Page(Row(context), "opus-high", "its turn ends first"), _ => Task.FromResult<string?>(null), night);
            var texts = Layout.Engine.Arrange(chat.Tree(), new Rect<int>(0, 0, 1280, 800), CellMeasureContext.PixelAuthored)
                .Select(a => a.Node).OfType<Layout.Node.Leaf>().Select(l => l.Content).OfType<Layout.Content.Text>().ToArray();
            foreach (var word in new[] { "context", "compacts", "spend", "Switches" })
            {
                Contrast(texts.First(t => t.Value.Trim() == word).Color, palette.RowAltBg).ShouldBeGreaterThanOrEqualTo(4.5, $"{word} at {context}, night {night}");
            }
        }
        Contrast(ChatView<RgbaImage>.MeterFill(palette, near: false), palette.RowAltBg).ShouldBeGreaterThanOrEqualTo(3.0, "the meter's fill");
        Contrast(ChatView<RgbaImage>.MeterFill(palette, near: true), palette.RowAltBg).ShouldBeGreaterThanOrEqualTo(3.0, "the near-full fill");
    }

    private static string ArtifactDir()
    {
        var dir = Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS") is { Length: > 0 } given ? given : System.IO.Path.Combine(AppContext.BaseDirectory, "captures");
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Theory]
    [InlineData(false, false, 560, 700)]
    [InlineData(false, false, 1500, 800)]
    [InlineData(true, false, 560, 700)]
    [InlineData(true, false, 1500, 800)]
    [InlineData(false, true, 560, 700)]
    [InlineData(false, true, 1500, 800)]
    [InlineData(true, true, 560, 700)]
    [InlineData(true, true, 1500, 800)]
    public async Task CapturesOfTheLowAndNearFullStates(bool night, bool full, int width, int height)
    {
        using var renderer = new RgbaImageRenderer((uint)width, (uint)height);
        var page = full ? Page(Row(184_000), "sonnet-xhigh", "its turn ends first") : Page(Row(24_000));
        var chat = await OpenAsync(renderer, page, _ => Task.FromResult<string?>(null), night);
        chat.Render(new RectF32(0, 0, width, height));
        File.WriteAllBytes(System.IO.Path.Combine(ArtifactDir(), $"chat-model-meter-{(full ? "full" : "low")}-{(night ? "night" : "day")}-{width}.png"), PngWriter.Encode(renderer.Surface.Pixels, width, height));
    }
}
