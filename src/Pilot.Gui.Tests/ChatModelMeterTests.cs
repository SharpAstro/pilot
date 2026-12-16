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
        await ReadAsync(chat);
        return chat;
    }

    /// <summary>Reads the page of the node the chat is on now, then stops following it.</summary>
    private static async Task ReadAsync(ChatView<RgbaImage> chat)
    {
        chat.Open();
        for (var i = 0; i < 500 && chat.Entries.Count == 0; i++)
        {
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
        chat.Close();
        chat.Entries.Count.ShouldBeGreaterThan(0, "the page was read");
    }

    /// <summary>The segment of <paramref name="action"/> as the window arranges it.</summary>
    private static Layout.Node Segment(RgbaImageRenderer renderer, ChatView<RgbaImage> chat, string action) =>
        Layout.Engine.Arrange(chat.Tree(), new Rect<float>(0, 0, 1280, 800), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f))
            .Select(a => a.Node).First(n => HeaderBar.Is(n, action));

    private static SegmentedAccentStyle BarStyle(bool night = false) => UiThemes.For(night ? Palette.Night : Palette.Standard).Controls.SegmentedAccentOrDerived;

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

    private static async Task Until(Func<bool> condition, string what)
    {
        for (var i = 0; i < 500 && !condition(); i++)
        {
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
        condition().ShouldBeTrue(what);
    }

    private static TaskCompletionSource<string?> Held() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private const string Opus = "chat:switch:model:opus";
    private const string Sonnet = "chat:switch:model:sonnet";
    private const string Low = "chat:switch:effort:low";
    private const string High = "chat:switch:effort:high";
    private static readonly string[] Segments = [Sonnet, Opus, Low, "chat:switch:effort:medium", High, "chat:switch:effort:xhigh"];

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
        // Working: the pressed segment reads chosen, the node's own does not, and no segment of either bar takes a press, each saying why.
        Segment(renderer, chat, Low).Background.ShouldBe(BarStyle().ChosenFill);
        Segment(renderer, chat, High).Background.ShouldNotBe(BarStyle().ChosenFill);
        foreach (var segment in Segments)
        {
            Segment(renderer, chat, segment).DisabledReason.ShouldBe("Waiting for the node", segment);
        }
        // A second press, of any segment, is not taken while the node has the first: there is nothing to press.
        Segment(renderer, chat, Sonnet).OnClick.ShouldBeNull();
        Segment(renderer, chat, High).OnClick.ShouldBeNull();
        sent.Count.ShouldBe(1);
        hold.SetResult(null);
        await Until(() => Segment(renderer, chat, Low).DisabledReason is null, "the answer to reach the bar");
        // The chosen segment is the page's: the node's page still says opus-high, so the bar does too.
        Segment(renderer, chat, High).Background.ShouldBe(BarStyle().ChosenFill);
        Segment(renderer, chat, Low).Background.ShouldNotBe(BarStyle().ChosenFill);
        foreach (var segment in Segments)
        {
            Segment(renderer, chat, segment).DisabledReason.ShouldBeNull(segment);
        }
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

    /// <summary>A chat on this node's page (opus-high) that can be pointed at DE1's (sonnet-medium).</summary>
    private static Task<ChatView<RgbaImage>> TwoNodesAsync(RgbaImageRenderer renderer, Func<string, Task<string?>> here, Func<NodeMark, string, Task<string?>> there, string? waits = null)
    {
        var other = Page(Row(118_000), "sonnet-medium");
        return OpenAsync(renderer, Page(Row(118_000), "opus-high", waits), here, setup: c =>
        {
            c.LoadOn = (_, after, _) => Task.FromResult(other with { Entries = after < 0 ? other.Entries : [] });
            c.OnSendOn = (_, _) => Task.FromResult<string?>(null);
            c.OnSwitchModelOn = there;
            c.Track = (work, _) => work();
        });
    }

    private static readonly NodeMark De1 = new("de1", "de1", "DE1", false);

    [Fact]
    public async Task ARefusalOfOneNodeIsNotSaidUnderAnothersWatchtowerAndHidesNoWaitThere()
    {
        using var renderer = new RgbaImageRenderer(1280, 800);
        var chat = await TwoNodesAsync(renderer, _ => Task.FromResult<string?>(null), (_, _) => Task.FromResult<string?>("refused: DE1 is in maintenance"), "its turn ends first");
        chat.SwitchTo(De1);
        await ReadAsync(chat);
        Click(chat, Opus);
        Flat(Described(chat)).ShouldContain("refused: DE1 is in maintenance");

        chat.SwitchTo(null);
        await ReadAsync(chat);
        var here = Flat(Described(chat));
        here.ShouldNotContain("refused");
        here.ShouldContain("Switches to Opus at high · its turn ends first");

        // It is DE1's, so it is still under DE1's bars.
        chat.SwitchTo(De1);
        await ReadAsync(chat);
        Flat(Described(chat)).ShouldContain("refused: DE1 is in maintenance");
    }

    [Fact]
    public async Task APressStillWithThisNodeLeavesTheOtherNodesBarOnItsOwnPairAndPressable()
    {
        using var renderer = new RgbaImageRenderer(1280, 800);
        var hold = Held();
        var there = new List<string>();
        var chat = await TwoNodesAsync(renderer, _ => hold.Task, (to, pair) => { there.Add($"{to.Name}:{pair}"); return Task.FromResult<string?>(null); });
        Click(chat, Low);
        Segment(renderer, chat, Low).Background.ShouldBe(BarStyle().ChosenFill);

        chat.SwitchTo(De1);
        await ReadAsync(chat);
        Segment(renderer, chat, "chat:switch:effort:medium").Background.ShouldBe(BarStyle().ChosenFill);
        Segment(renderer, chat, Low).Background.ShouldNotBe(BarStyle().ChosenFill);
        Segment(renderer, chat, Low).DisabledReason.ShouldBeNull();
        Click(chat, Low);
        there.ShouldBe(["DE1:sonnet-low"]);

        // Back here the press is still with this node.
        chat.SwitchTo(null);
        await ReadAsync(chat);
        Segment(renderer, chat, Low).DisabledReason.ShouldBe("Waiting for the node");
        hold.SetResult(null);
        await Until(() => Segment(renderer, chat, Low).DisabledReason is null, "this node's answer");
    }

    [Theory]
    [InlineData(80)]
    [InlineData(120)]
    public async Task InATerminalTheMeterIsTextWithTheSpendAndTheSwitchIsTheCellBar(int columns)
    {
        using var renderer = new RgbaImageRenderer(1, 1);
        var sent = new List<string>();
        var chat = await OpenAsync(renderer, Page(Row(184_000), "opus-high", "its turn ends first"), pair => { sent.Add(pair); return Task.FromResult<string?>(null); }, setup: c =>
        {
            c.Cells = true;
            c.CellColumns = TerminalFrame.PageColumns(columns, false);
            c.Track = (work, _) => work();
        });
        var arranged = Layout.Engine.Arrange(chat.Tree(), new Rect<int>(0, 0, columns, 40), CellMeasureContext.PixelAuthored);
        // Each row of the grid as it reads, its leaves in order.
        var rows = arranged.Where(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text }).GroupBy(a => a.Bounds.Y).OrderBy(g => g.Key)
            .Select(g => Flat(string.Join(' ', g.OrderBy(a => a.Bounds.X).Select(a => ((Layout.Content.Text)((Layout.Node.Leaf)a.Node).Content).Value))).Trim()).ToArray();
        File.WriteAllLines(System.IO.Path.Combine(ArtifactDir(), $"chat-model-meter-cells-{columns}.txt"), rows);

        // The meter: the cell bar and every word of it, the spend too, none cut.
        var all = string.Join(' ', rows);
        all.ShouldContain("[#########-] context 184k of 200k (92%) · near full, compacts at 60% when idle · spend 4.2M over 2 d");
        all.ShouldContain("Switches to Opus at high · its turn ends first");
        rows.ShouldContain(r => r.Contains("Sonnet Opus low medium high xhigh"), "both bars on one row");
        foreach (var leaf in arranged.Where(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text }))
        {
            (leaf.Bounds.X + leaf.Bounds.Width).ShouldBeLessThanOrEqualTo(columns);
        }

        // The segments: one row high, the page's pair on the chosen fill, pressable, and the bars say what they are for.
        ArrangedSegment(Opus).Node.Background.ShouldBe(BarStyle().ChosenFill);
        ArrangedSegment(High).Node.Background.ShouldBe(BarStyle().ChosenFill);
        ArrangedSegment(Low).Node.Background.ShouldBe(BarStyle().TintFill);
        ArrangedSegment(Low).Bounds.Height.ShouldBe(1);
        arranged.ShouldContain(a => a.Node.Tooltip == "The watchtower's model");
        arranged.ShouldContain(a => a.Node.Tooltip == "The watchtower's effort");
        ArrangedSegment(Low).Node.OnClick.ShouldNotBeNull().Invoke(InputModifier.None);
        sent.ShouldBe(["opus-low"]);

        Layout.ArrangedNode<int> ArrangedSegment(string action) => arranged.First(a => HeaderBar.Is(a.Node, action));
    }

    [Fact]
    public async Task TheMetersHoverSaysTheOtherRuleItIsCompactedByWhereThePageDoes()
    {
        using var renderer = new RgbaImageRenderer(1280, 800);
        var tips = async (ChatPage page) =>
        {
            var chat = await OpenAsync(renderer, page, null);
            return Layout.Engine.Arrange(chat.Tree(), new Rect<int>(0, 0, 900, 800), CellMeasureContext.PixelAuthored).Select(a => a.Node.Tooltip).OfType<string>().Where(t => t.StartsWith("context ", StringComparison.Ordinal)).ToArray();
        };
        (await tips(Page(Row(118_000)) with { CompactIdleMinutes = 50, CompactAbove = 100_000 }))
            .ShouldContain("context 118k of 200k (59%) · compacts at 60% when idle · spend 4.2M over 2 d. Also compacted once idle for 50 min with more than 100k of context.");
        (await tips(Page(Row(118_000)))).ShouldContain("context 118k of 200k (59%) · compacts at 60% when idle · spend 4.2M over 2 d");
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

    [Theory]
    [InlineData(false, 24_000, 560)]
    [InlineData(false, 184_000, 1500)]
    [InlineData(true, 24_000, 1500)]
    [InlineData(true, 184_000, 560)]
    public async Task TheMetersBarIsDrawnFilledToTheShareUsedWithAGapBeforeItsWordsAndTheSpanKeptWhole(bool night, long context, int width)
    {
        using var renderer = new RgbaImageRenderer((uint)width, 800);
        var chat = await OpenAsync(renderer, Page(Row(context)), _ => Task.FromResult<string?>(null), night);
        chat.Render(new RectF32(0, 0, width, 800));
        var texts = Layout.Engine.Arrange(chat.Tree(), new Rect<float>(0, 0, width, 800), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f))
            .Where(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text }).Select(a => (((Layout.Content.Text)((Layout.Node.Leaf)a.Node).Content).Value, a.Bounds)).ToArray();
        texts.ShouldContain(t => t.Value.Trim() == "over 2 d");
        var first = texts.First(t => t.Value.Trim() == "context").Bounds;

        // The fill's pixels on the row's middle, left of the words.
        var fill = ChatView<RgbaImage>.MeterFill(night ? Palette.Night : Palette.Standard, near: context > 120_000);
        var y = (int)(first.Y + ChatView<RgbaImage>.MeterRowHeight / 2f);
        var pixels = renderer.Surface.Pixels;
        var filled = Enumerable.Range(0, (int)first.X).Where(x =>
        {
            var i = (y * width + x) * 4;
            return pixels[i] == fill.Red && pixels[i + 1] == fill.Green && pixels[i + 2] == fill.Blue;
        }).ToArray();
        ((double)filled.Length).ShouldBe(ChatView<RgbaImage>.MeterBarWidth * context / 200_000d, 2d, "the bar's fill");
        (first.X - filled[0]).ShouldBe(ChatView<RgbaImage>.MeterBarWidth + ChatView<RgbaImage>.MeterWordsGap, 1.5f, "the bar and the gap before the words");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheBarsEdgesReachThreeOnTheFootsBackground(bool night)
    {
        using var renderer = new RgbaImageRenderer(1280, 800);
        var palette = night ? Palette.Night : Palette.Standard;
        var chat = await OpenAsync(renderer, Page(Row(24_000)), _ => Task.FromResult<string?>(null), night);
        chat.Render(new RectF32(0, 0, 1280, 800));
        var edge = BarStyle(night).Edge;
        // The colour is the one drawn: the first pixel row of a middle segment's bar is its edge.
        foreach (var action in new[] { Opus, Low })
        {
            var regions = new List<ClickableRegion>();
            chat.CollectPaintedRegions(regions);
            var region = regions.Single(r => r.Result is HitResult.ButtonHit b && b.Action == action);
            var x = (int)(region.X + region.Width / 2);
            var seen = Enumerable.Range((int)region.Y - 3, 5).Any(y =>
            {
                var i = (y * 1280 + x) * 4;
                var pixels = renderer.Surface.Pixels;
                return pixels[i] == edge.Red && pixels[i + 1] == edge.Green && pixels[i + 2] == edge.Blue;
            });
            seen.ShouldBeTrue($"the edge is drawn over {action}, night {night}");
        }
        Contrast(edge, palette.RowAltBg).ShouldBeGreaterThanOrEqualTo(3.0, $"the bars' edge, night {night}");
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
