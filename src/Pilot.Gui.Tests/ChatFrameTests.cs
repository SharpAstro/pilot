using System.Diagnostics;
using DIR.Lib;
using Pilot.Contracts;
using Pilot.Ui;
using Shouldly;
using Xunit;
using Layout = DIR.Lib.Layout;

namespace Pilot.Gui.Tests;

/// <summary>
/// PIL907: the Chat page lays out only the rows in view, so a frame's cost does not grow with the watchtower's transcript. The page keeps
/// one row node an entry across frames (DIR.Lib's measure memo and scroll cull key on the node's reference), so a transcript of two
/// thousand entries is drawn as fast as one of twenty. The frames are CPU-rendered at 1600x900, the best of several after a warm-up as the
/// flight pages' budget test takes them; nothing here waits on the clock (the feed is read on a nudge and awaited by the page's own change
/// signal) and no process runs.
/// </summary>
public sealed partial class ChatFrameTests
{
    /// <summary>The longest a frame of the Chat page may take (the best of the frames), in milliseconds: the GUI frame budget of the admission views' test.</summary>
    private const double FrameBudgetMs = 250;

    private static readonly DateTimeOffset At = new(2026, 11, 9, 8, 0, 0, TimeSpan.Zero);

    private const string LongLine = "C:\\Users\\SebastianGodelet\\source\\repos\\sharpastro\\pilot\\.claude\\worktrees\\pil907\\src\\Pilot.Ui\\TranscriptEntryView.cs:228 and a path that is far past a column";

    // A transcript of `count` entries in a repeating run of eight: the person's prompt, Claude's Markdown (a list, a code span, a word with no
    // break in it), two tool calls with what they gave back (one of them thirty lines of output), a short reply and a long one. The feed's
    // indices are the positions, as the node numbers them.
    private static List<TranscriptEntry> Transcript(int count)
    {
        var feed = new List<TranscriptEntry>(count);
        for (var i = 0; feed.Count < count; i++)
        {
            var at = At.AddSeconds(feed.Count * 7);
            TranscriptEntry[] run =
            [
                new() { Index = 0, Kind = TranscriptKind.User, At = at, Text = $"Please look at flight {i}: why did its last leg fail on the node, and what would you change? {LongLine}" },
                new() { Index = 0, Kind = TranscriptKind.Assistant, At = at, Text = $"The leg {i} failed on a restore.\n\n- **Cause:** the package pin is `DIR.Lib 11.46.*`, not 11.54.\n- **Where:** {LongLine}\n- **Next:** pin it and run the check again.\n\nI will start with the pin." },
                new() { Index = 0, Kind = TranscriptKind.ToolUse, At = at, Tool = "Bash", Text = "dotnet build", Description = $"Build the solution ({i})", ToolUseId = $"call-{i}-a" },
                new() { Index = 0, Kind = TranscriptKind.ToolResult, At = at, Text = string.Join('\n', Enumerable.Range(0, 30).Select(l => $"  line {l} of the build output for {i}: {LongLine}")), ToolUseId = $"call-{i}-a" },
                new() { Index = 0, Kind = TranscriptKind.ToolUse, At = at, Tool = "Read", Text = "src/Pilot.Ui/ChatView.cs", ToolUseId = $"call-{i}-b" },
                new() { Index = 0, Kind = TranscriptKind.ToolResult, At = at, Text = "namespace Pilot.Ui;\n\ninternal sealed class ChatView", ToolUseId = $"call-{i}-b" },
                new() { Index = 0, Kind = TranscriptKind.Assistant, At = at, Text = "Pinned." },
                new() { Index = 0, Kind = TranscriptKind.Assistant, At = at, Text = string.Join("\n\n", Enumerable.Range(0, 6).Select(p => $"Paragraph {p} of the report on flight {i}: the build is green, the tests pass and nothing is left on the plane. {LongLine}")) },
            ];
            foreach (var entry in run)
            {
                if (feed.Count < count)
                {
                    feed.Add(entry with { Index = feed.Count });
                }
            }
        }
        return feed;
    }

    // A Chat page holding the feed, read through its own follow: the feed's reads are awaited on the page's change signal (and a deadline), never on a clock.
    // Tail is what the node says beside the entries (the reply in progress, the lines queued behind it); a test sets it and reads again.
    private sealed class Held(RgbaImageRenderer renderer, List<TranscriptEntry> feed) : IDisposable
    {
        public ChatView<RgbaImage> Chat { get; } = new(renderer) { FontPath = SessionsCapture.FontPath };
        public ChatPage Tail { get; set; } = new() { Entries = [], Total = 0 };
        public List<TranscriptEntry> Feed => feed;
        private TaskCompletionSource _changed = NewSignal();
        private Func<bool> _arrived = () => true;

        private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task OpenAsync()
        {
            Chat.Load = (after, _) => Task.FromResult(Tail with { Entries = [.. feed.Where(e => e.Index > after)], Total = feed.Count });
            Chat.OnSend = _ => Task.FromResult<string?>(null);
            Chat.OnAnswerNow = _ => Task.FromResult<string?>(null);
            Chat.Changed = () =>
            {
                if (_arrived())
                {
                    _changed.TrySetResult();
                }
            };
            var want = feed.Count;
            await ReadAsync(() => Chat.Entries.Count >= want);
        }

        // Has the page read the node again, and waits for the change signal that says `arrived`. The follow stays open between reads, as the
        // window's does: opening the page scrolls it to its end, which is not what a read while it is open does.
        public async Task ReadAsync(Func<bool> arrived)
        {
            _changed = NewSignal();
            _arrived = arrived;
            if (Chat.IsOpen)
            {
                Chat.Refresh();
            }
            else
            {
                Chat.Open();
            }
            await _changed.Task.WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
        }

        public void Dispose() => Chat.Close();

        // Adds an entry to the feed and has the page read it now.
        public Task AppendAsync(TranscriptEntry entry)
        {
            feed.Add(entry with { Index = feed.Count });
            var want = feed.Count;
            return ReadAsync(() => Chat.Entries.Count >= want);
        }
    }

    private static readonly RectF32 Bounds = new(0, 0, 1600, 900);

    private static double BestFrameMs(ChatView<RgbaImage> chat)
    {
        // The first frames load the font and fill the caches; the page's steady state is what a person waits on.
        chat.Render(Bounds);
        chat.Render(Bounds);
        var times = new List<double>();
        // The best frame, not the median: a loaded machine only ever adds to a frame's time (as AdmissionViewsTests takes it).
        for (var i = 0; i < 9; i++)
        {
            var watch = Stopwatch.StartNew();
            chat.Render(Bounds);
            times.Add(watch.Elapsed.TotalMilliseconds);
        }
        return times.Min();
    }

    // The best frame of each of two pages, neither advantaged by going first (#1273): both warmed with enough frames that tiered JIT settles,
    // then the timed frames alternate A, B, A, B and each keeps its best.
    private static (double A, double B) BestFrameMsOf(ChatView<RgbaImage> a, ChatView<RgbaImage> b)
    {
        for (var i = 0; i < 40; i++)
        {
            a.Render(Bounds);
            b.Render(Bounds);
        }
        double bestA = double.MaxValue, bestB = double.MaxValue;
        for (var i = 0; i < 15; i++)
        {
            var watch = Stopwatch.StartNew();
            a.Render(Bounds);
            bestA = Math.Min(bestA, watch.Elapsed.TotalMilliseconds);
            watch.Restart();
            b.Render(Bounds);
            bestB = Math.Min(bestB, watch.Elapsed.TotalMilliseconds);
        }
        return (bestA, bestB);
    }

    [Fact]
    public async Task AFrameOfTwoThousandEntriesIsWithinTheBudgetAndNearOneOfTwenty()
    {
        using var renderer = new RgbaImageRenderer(1600, 900);
        using var small = new Held(renderer, Transcript(20));
        await small.OpenAsync();
        using var big = new Held(renderer, Transcript(2000));
        await big.OpenAsync();

        var (few, many) = BestFrameMsOf(small.Chat, big.Chat);
        var line = $"chat frame at 1600x900: 20 entries {few:F1} ms, 2000 entries {many:F1} ms";
        TestContext.Current.SendDiagnosticMessage(line);
        // With PILOT_FRAME_TIMES set to a file the line goes there too, as PageFrameTimeTests writes its cases (what the measurement note quotes).
        if (Environment.GetEnvironmentVariable("PILOT_FRAME_TIMES") is { Length: > 0 } file)
        {
            File.AppendAllLines(file, [line]);
        }

        many.ShouldBeLessThan(FrameBudgetMs);
        // The rows in view are drawn either way; what the long transcript adds is the stack's walk of its row references, not their layout.
        many.ShouldBeLessThan(few * Multiple + Floor);
    }

    // PIL1010: a transcript of long card messages (cut to the transcript's limit) and long replies, with lines waiting behind a running turn.
    // The first waiting line is the one whose Answer now pill shows once it has waited; the frame is the same either way.
    [Fact]
    public async Task AFrameOfManyLongCardMessagesAndRepliesWithWaitingLinesIsWithinTheBudget()
    {
        var card = new CardRow
        {
            Id = "c7", Bin = CardBin.Ring, Kind = "k", Subject = "flight/X", Title = "A long card", At = At, State = CardState.Open,
            Detail = string.Join('\n', Enumerable.Range(1, 300).Select(i => $"line {i} of a long detail about why the flight landed: {LongLine}")),
        };
        var feed = new List<TranscriptEntry>();
        for (var i = 0; i < 150; i++)
        {
            var words = $"why did flight {i} land, and what would you change? {LongLine}";
            feed.Add(new TranscriptEntry { Index = feed.Count, Kind = TranscriptKind.User, At = At, SendId = $"sent-{i}", Text = CardContext.Clip(CardContext.Compose(card, "DE1", null, words), TranscriptPage.TextLimit).ShouldNotBeNull() });
            feed.Add(new TranscriptEntry { Index = feed.Count, Kind = TranscriptKind.Assistant, At = At, Text = string.Join("\n\n", Enumerable.Range(0, 8).Select(p => $"Paragraph {p} of the long reply {i}: the build is green and the tests pass. {LongLine}")) });
        }
        using var renderer = new RgbaImageRenderer(1600, 900);
        using var held = new Held(renderer, feed)
        {
            Tail = new ChatPage
            {
                Entries = [], Total = 0, Working = true, Doing = "running pilot status",
                Queued = [.. Enumerable.Range(0, 4).Select(i => $"waiting line {i}: {LongLine}")],
                QueuedIds = ["w0", "w1", "w2", "w3"],
                QueuedBehind = [.. Enumerable.Repeat("queued behind running pilot status", 4)],
            },
        };
        await held.OpenAsync();

        var ms = BestFrameMs(held.Chat);
        var line = $"chat frame at 1600x900: {feed.Count} entries (150 long card messages, 150 long replies), 4 waiting lines {ms:F1} ms";
        TestContext.Current.SendDiagnosticMessage(line);
        if (Environment.GetEnvironmentVariable("PILOT_FRAME_TIMES") is { Length: > 0 } file)
        {
            File.AppendAllLines(file, [line]);
        }
        ms.ShouldBeLessThan(FrameBudgetMs);
    }

    [Fact]
    public async Task AFrameWithTheStopButtonShownAtManyLongRowsIsWithinTheBudget()
    {
        var feed = new List<TranscriptEntry>();
        for (var i = 0; i < 150; i++)
        {
            feed.Add(new TranscriptEntry { Index = feed.Count, Kind = TranscriptKind.User, At = At, SendId = $"sent-{i}", Text = $"why did flight {i} land, and what would you change? {LongLine}" });
            feed.Add(new TranscriptEntry { Index = feed.Count, Kind = TranscriptKind.Assistant, At = At, Text = string.Join("\n\n", Enumerable.Range(0, 8).Select(p => $"Paragraph {p} of the long reply {i}: the build is green and the tests pass. {LongLine}")) });
        }
        using var renderer = new RgbaImageRenderer(1600, 900);
        using var held = new Held(renderer, feed)
        {
            Tail = new ChatPage
            {
                Entries = [], Total = 0, Working = true, Doing = "running pilot status",
                Queued = [.. Enumerable.Range(0, 4).Select(i => $"waiting line {i}: {LongLine}")],
                QueuedIds = ["w0", "w1", "w2", "w3"],
                QueuedBehind = [.. Enumerable.Repeat("queued behind running pilot status", 4)],
            },
        };
        held.Chat.OnStop = () => Task.FromResult<string?>(null);
        await held.OpenAsync();

        var ms = BestFrameMs(held.Chat);
        var line = $"chat frame with the Stop button at 1600x900: {feed.Count} entries (150 long messages, 150 long replies), 4 waiting lines {ms:F1} ms";
        TestContext.Current.SendDiagnosticMessage(line);
        if (Environment.GetEnvironmentVariable("PILOT_FRAME_TIMES") is { Length: > 0 } file)
        {
            File.AppendAllLines(file, [line]);
        }
        ms.ShouldBeLessThan(FrameBudgetMs);
    }

    // PIL2209: Chinese has no space to wrap at, so how its lines are cut decides how many words a frame measures and draws.
    [Fact]
    public async Task AFrameOfAPageFullOfChineseIsWithinTheBudget()
    {
        var reply = "三个失败的拉取请求都是**同一个原因**：测试在 Windows 上比 Linux 慢十一倍，合并队列等不到结果就超时了。修复在 `src/Pilot.Ui/WindowFonts.cs`，分支 `chinese-glyphs`。\n\n"
            + "- 第一步：先把字体的回退顺序改好，让中文、日文和韩文都能显示出来（以前是空白的）。\n- 第二步：输入法的候选窗口跟着光标走，不再停在左上角。\n\n"
            + "然后我把每一条结果都写在这里：构建是绿色的，测试全部通过，没有任何东西留在工作目录里，也没有需要你手动处理的事情。";
        var feed = new List<TranscriptEntry>();
        for (var i = 0; i < 200; i++)
        {
            feed.Add(new TranscriptEntry { Index = feed.Count, Kind = TranscriptKind.User, At = At, SendId = $"sent-{i}", Text = $"第{i}次：{ChatOtherScriptsTests.Question}" });
            feed.Add(new TranscriptEntry { Index = feed.Count, Kind = TranscriptKind.Assistant, At = At, Text = reply });
        }
        using var renderer = new RgbaImageRenderer(1600, 900);
        using var held = new Held(renderer, feed);
        await held.OpenAsync();

        var ms = BestFrameMs(held.Chat);
        var leaves = 0;
        held.Chat.Arranged = nodes => leaves = nodes.Count(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text });
        held.Chat.Render(Bounds);
        var line = $"chat frame at 1600x900: {feed.Count} entries of Chinese {ms:F1} ms, {leaves} text leaves";
        TestContext.Current.SendDiagnosticMessage(line);
        if (Environment.GetEnvironmentVariable("PILOT_FRAME_TIMES") is { Length: > 0 } file)
        {
            File.AppendAllLines(file, [line]);
        }
        // Beside the captures of Chinese, so the time a picture's page took is kept with it.
        File.AppendAllLines(Path.Combine(ChatOtherScriptsTests.ArtifactDir(), "chat-frame-chinese.txt"), [line]);
        leaves.ShouldBeGreaterThan(0);
        ms.ShouldBeLessThan(FrameBudgetMs);
    }

    /// <summary>PIL1857: a long permission prompt, forty always-allow rules with their panel open and the last eight answers in a long feed.</summary>
    [Fact]
    public async Task AFrameWithALongPromptManyRulesAndTheLastAnswersIsWithinTheBudget()
    {
        using var renderer = new RgbaImageRenderer(1600, 900);
        using var held = new Held(renderer, Transcript(2000))
        {
            Tail = new ChatPage
            {
                Entries = [], Total = 0, Working = true, Asks = [AllowRuleWords.Ask("long", "p1", At)], AllowedKeptIn = "kept by this node, for its watchtower only, in C:\\pilot2\\watchtower-allowed.json",
                Allowed = [.. Enumerable.Range(0, 40).Select(i => AllowRuleWords.Rule(i % 2 == 0 ? "long" : "mcp", $"r{i}", At))],
                Answered = [.. Enumerable.Range(0, 8).Select(i => new ChatAnswer { Id = $"a{i}", Summary = "run: git push origin main (Bash)", Outcome = "allowed", At = At, AfterEntry = 1900 + i * 12 })],
            },
        };
        await held.OpenAsync();
        var closed = Settled(held.Chat);
        // Both frames of the pair are this page's: taken so for its warm-up, after which the JIT has settled.
        static double Settled(ChatView<RgbaImage> chat) => BestFrameMsOf(chat, chat) is var (one, other) ? Math.Min(one, other) : 0;
        // The same page with each part alone, so a slow one is named by the line.
        var whole = held.Tail;
        async Task<double> With(ChatPage tail)
        {
            held.Tail = tail;
            await held.AppendAsync(new TranscriptEntry { Index = 0, Kind = TranscriptKind.Assistant, At = At, Text = "Noted." });
            return Settled(held.Chat);
        }
        var without = await With(whole with { Asks = null, Answered = null, Allowed = null, AllowedKeptIn = null });
        var answers = await With(whole with { Asks = null });
        var prompt = await With(whole with { Answered = null });
        await With(whole);
        var regions = new List<ClickableRegion>();
        held.Chat.CollectPaintedRegions(regions);
        regions.Single(r => r.Result is HitResult.ButtonHit { Action: "chat:allowed" }).OnClick.ShouldNotBeNull().Invoke(InputModifier.None);

        var open = Settled(held.Chat);
        var line = $"chat frame at 1600x900: 2000 entries while it works {without:F1} ms, with the rules' button and 8 answers {answers:F1} ms, with a long prompt {prompt:F1} ms, with both {closed:F1} ms; with 40 long rules listed {open:F1} ms";
        TestContext.Current.SendDiagnosticMessage(line);
        if (Environment.GetEnvironmentVariable("PILOT_FRAME_TIMES") is { Length: > 0 } file)
        {
            File.AppendAllLines(file, [line]);
        }
        open.ShouldBeLessThan(FrameBudgetMs);
    }

    // Chosen from the measured frames (see the commit): well above what a loaded CI runner adds to the two frames, far below the 100x of laying every row out.
    private const double Multiple = 4;
    private const double Floor = 25;

    [Fact]
    public async Task AnUnchangedEntrysRowIsTheSameNodeAcrossFramesAndAnAppendBuildsOnlyItsOwnRow()
    {
        using var renderer = new RgbaImageRenderer(1600, 900);
        using var held = new Held(renderer, Transcript(2000));
        await held.OpenAsync();
        var chat = held.Chat;

        var first = Rows(chat.Tree());
        chat.RowsBuilt.ShouldBeGreaterThan(1000, "the first frame builds the rows");
        var second = Rows(chat.Tree());
        chat.RowsBuilt.ShouldBe(0, "an unchanged transcript builds nothing");
        second.Length.ShouldBe(first.Length);
        for (var i = 0; i < first.Length; i++)
        {
            second[i].ShouldBeSameAs(first[i], $"row {i}");
        }

        await held.AppendAsync(new TranscriptEntry { Index = 0, Kind = TranscriptKind.Assistant, At = At, Text = "One more thing: the flight landed." });
        var third = Rows(chat.Tree());
        chat.RowsBuilt.ShouldBe(1, "the appended entry's row is the only one built");
        third.Length.ShouldBe(first.Length + 1);
        for (var i = 0; i < first.Length; i++)
        {
            third[i].ShouldBeSameAs(first[i], $"row {i} after the append");
        }
    }

    // The page's feed: the stack with the most children, which is the list of rows (the head and foot stacks hold a handful).
    private static Layout.Node[] Rows(Layout.Node page)
    {
        Layout.Node.Stack? widest = null;
        void Walk(Layout.Node node)
        {
            switch (node)
            {
                case Layout.Node.Stack stack:
                    if (widest is null || stack.Children.Length > widest.Children.Length)
                    {
                        widest = stack;
                    }
                    foreach (var child in stack.Children)
                    {
                        Walk(child);
                    }
                    break;
                case Layout.Node.Overlay overlay:
                    Walk(overlay.Base);
                    Walk(overlay.Top);
                    break;
                case Layout.Node.Anchored anchored:
                    Walk(anchored.Child);
                    break;
            }
        }
        Walk(page);
        return [.. widest.ShouldNotBeNull().Children];
    }

    private static TranscriptEntry Call(int index, string id, string tool = "Bash") =>
        new() { Index = index, Kind = TranscriptKind.ToolUse, Tool = tool, Text = "run it", ToolUseId = id, At = At };

    private static TranscriptEntry Result(int index, string id, TranscriptKind kind = TranscriptKind.ToolResult) =>
        new() { Index = index, Kind = kind, Text = "done", ToolUseId = id, At = At };

    [Fact]
    public void ARowIsBuiltAgainOnlyForWhatChangedItAndResetDropsThemAll()
    {
        var view = new TranscriptEntryView();
        List<TranscriptEntry> entries =
        [
            new() { Index = 0, Kind = TranscriptKind.User, Text = "go", At = At },
            Call(1, "a"),
            new() { Index = 2, Kind = TranscriptKind.Assistant, Text = "Working on **it**.", At = At },
            Result(3, "a"),
            Call(4, "b"),
        ];
        var rows = view.Rows(entries, live: false);
        rows.Count.ShouldBe(4, "the first call's result is shown under it");
        view.RowsBuilt.ShouldBe(4);

        // Nothing changed: every row is the node it was.
        var again = view.Rows(entries, live: false);
        view.RowsBuilt.ShouldBe(0);
        for (var i = 0; i < rows.Count; i++)
        {
            again[i].ShouldBeSameAs(rows[i]);
        }

        // The result of the open call arrives: its call's row is built again, and the result takes no row of its own.
        entries.Add(Result(5, "b"));
        var arrived = view.Rows(entries, live: false);
        view.RowsBuilt.ShouldBe(1);
        arrived.Count.ShouldBe(4);
        arrived.Where((n, i) => !ReferenceEquals(n, rows[i])).Count().ShouldBe(1);
        arrived[3].ShouldNotBeSameAs(rows[3]);

        // A failed result is another row for its call, then the same again.
        entries[5] = Result(5, "b", TranscriptKind.Error);
        view.Rows(entries, live: false);
        view.RowsBuilt.ShouldBe(1);

        // A call's fold: toggled, its row alone changes; toggled back it is built again (the cache holds the one state).
        var before = view.Rows(entries, live: false);
        view.Toggle(1);
        var opened = view.Rows(entries, live: false);
        view.RowsBuilt.ShouldBe(1);
        opened[1].ShouldNotBeSameAs(before[1]);
        view.Toggle(1);
        view.Rows(entries, live: false);
        view.RowsBuilt.ShouldBe(1);

        // Live or finished counts for a call with nothing back yet only: here none is open, so no row changes.
        view.Rows(entries, live: true);
        view.RowsBuilt.ShouldBe(0);
        entries.Add(Call(6, "c"));
        view.Rows(entries, live: true);
        view.RowsBuilt.ShouldBe(1);
        view.Rows(entries, live: true);
        view.RowsBuilt.ShouldBe(0);
        view.Rows(entries, live: false);
        view.RowsBuilt.ShouldBe(1, "the running call stops running");

        // A subagent the call started: its row changes, the others do not.
        view.Subagents = [new SubagentRow { Id = "x", Type = "Explore", ToolUseId = "c" }];
        view.Rows(entries, live: false);
        view.RowsBuilt.ShouldBe(1);
        view.Rows(entries, live: false);
        view.RowsBuilt.ShouldBe(0);

        // The list ends sooner: the rows past its end go, and come back built when the entries do.
        entries.RemoveAt(entries.Count - 1);
        view.Rows(entries, live: false);
        view.RowsBuilt.ShouldBe(0);
        entries.Add(Call(6, "c"));
        view.Rows(entries, live: false);
        view.RowsBuilt.ShouldBe(1);

        // Reset (a new epoch) drops every row.
        view.Reset();
        view.Rows(entries, live: false);
        view.RowsBuilt.ShouldBe(5);
    }

    [Fact]
    public void APaletteSwitchBuildsEveryRowAgain()
    {
        var view = new TranscriptEntryView();
        List<TranscriptEntry> entries = [new() { Index = 0, Kind = TranscriptKind.User, Text = "go", At = At }, Call(1, "a")];
        var was = Palette.Current;
        try
        {
            Palette.Current = Palette.Standard;
            var day = view.Rows(entries, live: false);
            Palette.Current = Palette.Night;
            var night = view.Rows(entries, live: false);
            view.RowsBuilt.ShouldBe(2);
            night[0].ShouldNotBeSameAs(day[0]);
            view.Rows(entries, live: false);
            view.RowsBuilt.ShouldBe(0);
        }
        finally
        {
            Palette.Current = was;
        }
    }
}
