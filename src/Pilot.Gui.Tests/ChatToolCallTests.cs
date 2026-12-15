using System.Collections.Immutable;
using System.Diagnostics;
using DIR.Lib;
using Pilot.Contracts;
using Pilot.Ui;
using SharpAstro.Png;
using Shouldly;
using Xunit;
using Layout = DIR.Lib.Layout;

namespace Pilot.Gui.Tests;

/// <summary>
/// PIL1856: each tool call of the watchtower's chat is one line in plain words, its output folded under it; the call running now is marked
/// in words as well as colour with how long it has run, and one a later turn went past is never marked as running. CPU-rendered on the
/// shared sample data and a fake clock, no process; a capture of each state goes to PILOT_JOB_ARTIFACTS (else the test output's captures folder).
/// </summary>
[Collection(GlobalPaletteCollection.Name)]
public sealed class ChatToolCallTests
{
    private static readonly DateTimeOffset Start = new FakeClock().GetUtcNow();

    // A dotnet test command over 200 characters, as the watchtower runs it.
    private const string LongCommand = "dotnet test src/Pilot.Gui.Tests -c Release --no-build --filter \"(FullyQualifiedName~ChatToolCallTests|FullyQualifiedName~TranscriptPaneTests|FullyQualifiedName~ChatRowTests|FullyQualifiedName~StreamingChatTests)|Category=Invariant\" --logger \"console;verbosity=normal\" --blame-hang-timeout 5m --blame-hang-dump-type none";

    // A pilot leg plan call with many arguments: the line says what it runs, the unfolded block lists every one.
    private static readonly string[] PlanArguments =
    [
        "code: PIL1856", "leg: chat-call-line", "title: Each tool call is one live line in plain words",
        "goal: the call running now is marked in words as well as colour, with how long it has run",
        "step 1: read issue 1856 and the previous leg", "step 2: TranscriptEntryView.Call reads ToolCallWords",
        "step 3: Rows takes the running ids", "step 4: ChatView holds ChatPage.Running", "step 5: ChatToolCallTests",
        "check: dotnet test Pilot.Gui.Tests -c Release --no-build --filter FullyQualifiedName~ChatToolCallTests",
    ];

    private static string ArtifactDir()
    {
        var dir = Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS") is { Length: > 0 } given ? given : System.IO.Path.Combine(AppContext.BaseDirectory, "captures");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static TranscriptEntry User(int index) => new() { Index = index, Kind = TranscriptKind.User, At = Start.AddMinutes(-3), Text = "run the tests of the chat and plan the next leg" };

    private static TranscriptEntry Said(int index, string text) => new() { Index = index, Kind = TranscriptKind.Assistant, At = Start.AddSeconds(-120), Text = text };

    private static TranscriptEntry Call(int index, string id, string text, string tool = "Bash", string? full = null, int ago = 95) =>
        new() { Index = index, Kind = TranscriptKind.ToolUse, Tool = tool, Text = text, Full = full, ToolUseId = id, At = Start.AddSeconds(-ago) };

    private static TranscriptEntry Result(int index, string id, string text, int ago = 60) =>
        new() { Index = index, Kind = TranscriptKind.ToolResult, ToolUseId = id, Text = text, At = Start.AddSeconds(-ago) };

    private static ChatPage Page(IEnumerable<TranscriptEntry> entries, string[]? running, bool working = true)
    {
        var list = entries.ToArray();
        return new ChatPage { Entries = list, Total = list.Length, Working = working, Doing = working ? ToolCallWords.Doing("Bash", LongCommand, null) : null, Running = running };
    }

    private static (ChatView<RgbaImage> Chat, FakeClock Clock) Open(RgbaImageRenderer renderer, ChatPage page, bool night)
    {
        var clock = new FakeClock();
        var chat = new ChatView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath, Time = clock, Night = new NightSwitch { On = night } };
        chat.OnSend = _ => Task.FromResult<string?>(null);
        chat.Hold(page);
        return (chat, clock);
    }

    private static ImmutableArray<Layout.ArrangedNode<float>> Arrange(RgbaImageRenderer renderer, ChatView<RgbaImage> chat, int width, int height)
    {
        chat.Render(new RectF32(0, 0, width, height));
        return Layout.Engine.Arrange(chat.Tree(), new Rect<float>(0, 0, width, height), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f));
    }

    private static (string Text, RGBAColor32 Color)[] Texts(ImmutableArray<Layout.ArrangedNode<float>> arranged) =>
        [.. arranged.Select(a => a.Node).OfType<Layout.Node.Leaf>().Select(l => l.Content).OfType<Layout.Content.Text>().Select(t => (t.Value, t.Color))];

    private static string[] Words(ImmutableArray<Layout.ArrangedNode<float>> arranged) => [.. Texts(arranged).Select(t => t.Text.Trim())];

    private static void Capture(RgbaImageRenderer renderer, string name, bool night, int width, int height) =>
        File.WriteAllBytes(System.IO.Path.Combine(ArtifactDir(), $"chat-call-{name}-{(night ? "night" : "day")}-{width}.png"), PngWriter.Encode(renderer.Surface.Pixels, width, height));

    // WCAG 2.x relative luminance and contrast ratio.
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

    // Nothing is drawn over text, and the line's words read on the row as drawn (the page's ground, and the hover's tint): the mark at 3:1,
    // the words at 4.5:1. `said` is the first word of the call's line.
    private static void CheckLook(ImmutableArray<Layout.ArrangedNode<float>> arranged, string said, bool running, string where)
    {
        TextOverlap.Faults(arranged).Where(f => f.Kind == TextFaultKind.Overlap).Select(f => f.Line).ShouldBeEmpty(where);
        var texts = Texts(arranged);
        RGBAColor32[] rows = [TranscriptPane.Ground, TranscriptEntryView.RowHover];
        var line = texts.First(t => t.Text.StartsWith(said, StringComparison.Ordinal) && t.Color == TranscriptEntryView.WordsInk);
        foreach (var row in rows)
        {
            Contrast(line.Color, row).ShouldBeGreaterThanOrEqualTo(4.5, $"{where}: the line's words on {row}");
            if (running)
            {
                var mark = texts.First(t => t.Text.Trim() == "●" && t.Color == TranscriptEntryView.RunningInk);
                Contrast(mark.Color, row).ShouldBeGreaterThanOrEqualTo(3.0, $"{where}: the running mark on {row}");
                var label = texts.First(t => t.Text.StartsWith("running ", StringComparison.Ordinal) && t.Color == TranscriptEntryView.RunningInk);
                Contrast(label.Color, row).ShouldBeGreaterThanOrEqualTo(4.5, $"{where}: the running words on {row}");
            }
            Contrast(TranscriptEntryView.ToolInk, row).ShouldBeGreaterThanOrEqualTo(4.5, $"{where}: the tool's name on {row}");
        }
    }

    private static void Click(ChatView<RgbaImage> chat, string action)
    {
        var regions = new List<ClickableRegion>();
        chat.CollectPaintedRegions(regions);
        regions.Single(r => r.Result is HitResult.ButtonHit b && b.Action == action).OnClick.ShouldNotBeNull().Invoke(InputModifier.None);
    }

    public static TheoryData<bool, int> Looks => new()
    {
        { false, 560 }, { false, 1500 }, { true, 560 }, { true, 1500 },
    };

    [Theory]
    [MemberData(nameof(Looks))]
    public void ARunningCallIsMarkedInWordsFromThePagesRunningIds(bool night, int width)
    {
        LongCommand.Length.ShouldBeGreaterThan(200);
        using var renderer = new RgbaImageRenderer((uint)width, 800);
        var (chat, _) = Open(renderer, Page([User(0), Call(1, "c1", LongCommand)], ["c1"]), night);

        var arranged = Arrange(renderer, chat, width, 800);
        var words = Words(arranged);

        words.ShouldContain("●");
        words.ShouldContain("running 1m 35s", "the call says it runs, and for how long");
        // The foot does not repeat a call the feed marks running: its working line is the plain one.
        words.ShouldContain("working…");
        words.Count(w => w == "running").ShouldBe(0, "no foot line of what it is running");
        CheckLook(arranged, "dotnet", running: true, $"night {night}, {width}");
        Capture(renderer, "running", night, width, 800);
    }

    [Theory]
    [MemberData(nameof(Looks))]
    public void OnAPageWithoutRunningALiveSessionsLastCallIsMarkedByTheFallback(bool night, int width)
    {
        using var renderer = new RgbaImageRenderer((uint)width, 800);
        var (chat, _) = Open(renderer, Page([User(0), Said(1, "Running the tests."), Call(2, "c1", LongCommand)], running: null), night);

        var arranged = Arrange(renderer, chat, width, 800);

        Words(arranged).ShouldContain("running 1m 35s");
        // The feed marks the call, so the foot is the plain working line here too.
        Words(arranged).ShouldContain("working…");
        CheckLook(arranged, "dotnet", running: true, $"night {night}, {width}");
        Capture(renderer, "running-fallback", night, width, 800);
    }

    [Theory]
    [MemberData(nameof(Looks))]
    public void ACallCutOffInAnEarlierTurnIsNotMarkedRunningWhileANewOneRuns(bool night, int width)
    {
        foreach (var running in new string[]?[] { ["c2"], null })
        {
            using var renderer = new RgbaImageRenderer((uint)width, 800);
            // c1 never got its result: the watchtower went on (it spoke, was asked again) and c2 runs now.
            var (chat, _) = Open(renderer, Page([User(0), Call(1, "c1", "git status", ago: 300), Said(2, "That call never came back; trying again."), User(3), Call(4, "c2", LongCommand, ago: 12)], running), night);

            var arranged = Arrange(renderer, chat, width, 800);
            var words = Words(arranged);

            words.Count(w => w.StartsWith("running ", StringComparison.Ordinal)).ShouldBe(1, "only the new call runs");
            words.ShouldContain("running 12s");
            words.ShouldContain("○", "the earlier call is a hollow circle, not the running dot");
            words.Count(w => w == "●").ShouldBe(2, "the running call's dot and the foot's");
            arranged.Select(a => a.Node.Tooltip).OfType<string>().ShouldContain(t => t.StartsWith("no result came", StringComparison.Ordinal), "the cut-off mark says why on hover");
            CheckLook(arranged, "dotnet", running: true, $"night {night}, {width}");
            Capture(renderer, running is null ? "cut-off-fallback" : "cut-off", night, width, 800);
        }
    }

    [Theory]
    [MemberData(nameof(Looks))]
    public void AFinishedCallIsFoldedAndOpensOnItsToggleShowingItsCommandAndOutput(bool night, int width)
    {
        using var renderer = new RgbaImageRenderer((uint)width, 800);
        var output = new[] { "Passed!  - Failed: 0, Passed: 214, Skipped: 0, Total: 214, Duration: 9 s", "Build succeeded in 41.2s" };
        var (chat, _) = Open(renderer, Page([User(0), Call(1, "c1", LongCommand, ago: 95), Result(2, "c1", string.Join('\n', output), 60), Said(3, "All green.")], running: null, working: false), night);

        var folded = Arrange(renderer, chat, width, 800);
        var foldedWords = Words(folded);
        foldedWords.ShouldNotContain(w => w.StartsWith("Passed!", StringComparison.Ordinal), "the output stays folded");
        foldedWords.ShouldContain("✓");
        foldedWords.Count(w => w.StartsWith("running", StringComparison.Ordinal)).ShouldBe(0, "a call with its result is not running");
        CheckLook(folded, "dotnet", running: false, $"folded, night {night}, {width}");
        Capture(renderer, "folded", night, width, 800);

        Click(chat, "transcript:call:1");
        var opened = Arrange(renderer, chat, width, 800);
        var openedTexts = string.Join(' ', Words(opened));
        openedTexts.ShouldContain("Passed!");
        openedTexts.ShouldContain("Build succeeded");
        // The command is in the block under the line: its tooltip (the line's and the block's) holds the whole of it.
        opened.Select(a => a.Node.Tooltip).OfType<string>().Count(t => t == LongCommand).ShouldBeGreaterThanOrEqualTo(2);
        CheckLook(opened, "dotnet", running: false, $"opened, night {night}, {width}");
        Capture(renderer, "opened", night, width, 800);
    }

    [Theory]
    [MemberData(nameof(Looks))]
    public void ALongCommandEndsInAnEllipsisAndItsTooltipHoldsTheWholeCommand(bool night, int width)
    {
        using var renderer = new RgbaImageRenderer((uint)width, 800);
        var (chat, _) = Open(renderer, Page([User(0), Call(1, "c1", LongCommand), Result(2, "c1", "ok")], running: null, working: false), night);

        var arranged = Arrange(renderer, chat, width, 800);

        arranged.Select(a => a.Node.Tooltip).OfType<string>().ShouldContain(LongCommand);
        Words(arranged).ShouldContain(w => w.EndsWith('…'), "the line that does not fit ends in an ellipsis");
        // The words of the line are one capped line, never wrapped onto a second: every word sits on the line's own row.
        var line = arranged.Where(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text t } && t.Value.StartsWith("dotnet", StringComparison.Ordinal) && t.Color == TranscriptEntryView.WordsInk).ToArray();
        line.Length.ShouldBe(1);
        arranged.Where(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text t } && t.Value.Contains("Pilot.Gui.Tests", StringComparison.Ordinal))
            .ShouldAllBe(a => a.Bounds.Y < line[0].Bounds.Y + 4f, "no wrapped second line of the command");
        CheckLook(arranged, "dotnet", running: false, $"night {night}, {width}");
        Capture(renderer, "long-command", night, width, 800);
    }

    [Theory]
    [MemberData(nameof(Looks))]
    public void AnMcpCallIsNamedPilotWholeAndItsUnfoldedBlockListsEveryArgument(bool night, int width)
    {
        using var renderer = new RgbaImageRenderer((uint)width, 800);
        var plan = Call(1, "c1", "PIL1856 chat-call-line", "mcp__pilot__leg_plan", string.Join('\n', PlanArguments));
        var (chat, _) = Open(renderer, Page([User(0), plan, Result(2, "c1", "planned")], running: null, working: false), night);

        var folded = Arrange(renderer, chat, width, 800);
        var foldedWords = Words(folded);
        foldedWords.ShouldContain("pilot", "the tool column holds the server's name, whole");
        foldedWords.ShouldNotContain(w => w.StartsWith("mcp__", StringComparison.Ordinal));
        string.Join(' ', foldedWords).ShouldContain("leg plan");
        folded.Select(a => a.Node.Tooltip).OfType<string>().ShouldContain("mcp__pilot__leg_plan");
        CheckLook(folded, "leg", running: false, $"night {night}, {width}");
        Capture(renderer, "mcp-folded", night, width, 800);

        Click(chat, "transcript:call:1");
        var opened = Arrange(renderer, chat, width, 800);
        var openedWords = string.Join(' ', Words(opened));
        foreach (var argument in PlanArguments)
        {
            // Each argument is a line of the block, whole where it fits and ending in an ellipsis (whole on hover) where it does not.
            var head = argument.Split(' ')[0];
            openedWords.ShouldContain(head, Case.Sensitive, $"the argument {argument}; the words: {openedWords}");
        }
        opened.Select(a => a.Node.Tooltip).OfType<string>().ShouldContain(PlanArguments[^1]);
        CheckLook(opened, "leg", running: false, $"opened, night {night}, {width}");
        Capture(renderer, "mcp-opened", night, width, 800);
    }

    [Theory]
    [MemberData(nameof(Looks))]
    public void AnEmptyRunningListMarksNoCallRunningSoAnUnansweredLastCallIsCutOff(bool night, int width)
    {
        using var renderer = new RgbaImageRenderer((uint)width, 800);
        // The watchtower works (resumed, given a message) and runs nothing; the transcript still ends on a call of the process that died.
        var (chat, _) = Open(renderer, Page([User(0), Call(1, "c1", LongCommand, ago: 11100)], running: []), night);

        var arranged = Arrange(renderer, chat, width, 800);
        var words = Words(arranged);

        words.Count(w => w.StartsWith("running ", StringComparison.Ordinal)).ShouldBe(0, "no call reads as running");
        words.ShouldContain("○");
        CheckLook(arranged, "dotnet", running: false, $"night {night}, {width}");
        Capture(renderer, "cut-off-empty-list", night, width, 800);
    }

    [Fact]
    public void AHelpersWorkStaysInTheFootWhileOnlyTheWatchtowersOwnAgentCallIsMarkedRunning()
    {
        using var renderer = new RgbaImageRenderer(1500, 800);
        var page = Page([User(0), Call(1, "a1", "survey the repo", "Agent")], ["a1"]) with { Doing = "reading Program.cs" };
        var (chat, _) = Open(renderer, page, night: false);

        var words = Words(Arrange(renderer, chat, 1500, 800));

        words.ShouldContain("running 1m 35s");
        // The foot's line is drawn word by word.
        words.ShouldContain("reading", "a helper's step is not the call the feed marks, so the foot keeps it");
        words.ShouldContain("Program.cs");
        words.ShouldNotContain("working…");
    }

    [Fact]
    public void AFileCallWithALongNameHoversWithItsWholePathNotItsName()
    {
        const string path = @"C:\repo\src\Pilot.Node.Tests\StreamChatPermissionRingTests.cs";
        using var renderer = new RgbaImageRenderer(1500, 800);
        var (chat, _) = Open(renderer, Page([User(0), Call(1, "r1", path, "Read"), Result(2, "r1", "x")], running: null, working: false), night: false);

        var arranged = Arrange(renderer, chat, 1500, 800);

        Words(arranged).ShouldContain("StreamChatPermissionRingTests.cs");
        arranged.Select(a => a.Node.Tooltip).OfType<string>().ShouldContain(path);
    }

    [Fact]
    public void InCellsALongLineHasTheWholeCommandOnHover()
    {
        using var renderer = new RgbaImageRenderer(1500, 800);
        var (chat, _) = Open(renderer, Page([User(0), Call(1, "c1", LongCommand), Result(2, "c1", "ok")], running: null, working: false), night: false);
        chat.Cells = true;

        var arranged = Arrange(renderer, chat, 1500, 800);

        arranged.Select(a => a.Node.Tooltip).OfType<string>().ShouldContain(LongCommand, "a plain cells leaf is given the whole text at any length");
    }

    [Fact]
    public void PastAnHourTheRunningRowMovesOnByTheMinuteNotTheSecond()
    {
        using var renderer = new RgbaImageRenderer(1500, 800);
        var (chat, clock) = Open(renderer, Page([User(0), Call(1, "c1", "sleep 7200", ago: 3700)], ["c1"]), night: false);
        var changed = 0;
        chat.Changed = () => changed++;

        Words(Arrange(renderer, chat, 1500, 800)).ShouldContain("running 1h 01m");
        // The call began 3700 s ago: its minutes read 61, and the next minute is 3720 s in, 20 s from now.
        clock.Advance(TimeSpan.FromSeconds(10));
        changed.ShouldBe(0, "the words are in minutes: no redraw each second");
        clock.Advance(TimeSpan.FromSeconds(15));
        changed.ShouldBe(1, "one redraw at the next minute");
    }

    [Theory]
    [InlineData(560)]
    [InlineData(1500)]
    public void TheCallsWordsKeepTheirLeftEdgeWhenItFinishes(int width)
    {
        using var renderer = new RgbaImageRenderer((uint)width, 800);
        var (chat, _) = Open(renderer, Page([User(0), Call(1, "c1", "git status")], ["c1"]), night: false);
        float Edge(ImmutableArray<Layout.ArrangedNode<float>> a) => a.Single(n => n.Node is Layout.Node.Leaf { Content: Layout.Content.Text t } && t.Value.StartsWith("git status", StringComparison.Ordinal)).Bounds.X;

        var running = Edge(Arrange(renderer, chat, width, 800));
        chat.Hold(Page([User(0), Call(1, "c1", "git status"), Result(2, "c1", "ok")], running: null, working: false));
        var done = Edge(Arrange(renderer, chat, width, 800));

        done.ShouldBe(running, 0.5f, "the words do not move when the call finishes");
    }

    public static TheoryData<bool, int, int> NarrowLooks
    {
        get
        {
            var looks = new TheoryData<bool, int, int>();
            foreach (var night in new[] { false, true })
            {
                foreach (var width in new[] { 260, 280, 300, 333, 380, 440 })
                {
                    foreach (var ago in new[] { 12, 95, 3599, 3700, 100 * 3600 })
                    {
                        looks.Add(night, width, ago);
                    }
                }
            }
            return looks;
        }
    }

    // CI's page sweep (a 500 wide transcript at DPI 1.5, about 270 units of page) had a fixed column for the running words: what it left the
    // command was narrower than an ellipsis, which was then drawn over "running 1161h 22m".
    [Theory]
    [MemberData(nameof(NarrowLooks))]
    public void OnANarrowPageTheCallKeepsItsWordsAndHowLongItHasRun(bool night, int width, int ago)
    {
        using var renderer = new RgbaImageRenderer((uint)width, 800);
        var (chat, _) = Open(renderer, Page([User(0), Call(1, "c1", LongCommand, ago: ago)], ["c1"]), night);
        var where = $"night {night}, {width} wide, {ago} s";

        var arranged = Arrange(renderer, chat, width, 800);

        TextOverlap.Faults(arranged).Select(f => f.Line).ShouldBeEmpty(where);
        var time = TranscriptEntryView.Elapsed(ago);
        var label = arranged.Single(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text t } && t.Color == TranscriptEntryView.RunningInk && t.Value.EndsWith(time, StringComparison.Ordinal));
        label.Node.Tooltip.ShouldBe($"running {time}: no result yet for {LongCommand}", where);
        arranged.Count(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text { Value: "●" } t } && t.Color == TranscriptEntryView.RunningInk && a.Node.Tooltip == $"running {time}").ShouldBe(1, where);
        // The words start with the command's and end in an ellipsis, left of the running words.
        var words = arranged.Where(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text t } && t.Color == TranscriptEntryView.WordsInk && Math.Abs(a.Bounds.Y - label.Bounds.Y) < 6f).ToArray();
        words.ShouldContain(a => ((Layout.Content.Text)((Layout.Node.Leaf)a.Node).Content).Value.StartsWith("dotn", StringComparison.Ordinal), where);
        words.ShouldContain(a => ((Layout.Content.Text)((Layout.Node.Leaf)a.Node).Content).Value.EndsWith('…'), where);
        if (ago == 95)
        {
            Capture(renderer, "narrow", night, width, 800);
        }
    }

    [Fact]
    public void ARunningCallsElapsedTimeRedrawsOnTheNextSecondAndBuildsOnlyItsOwnRow()
    {
        // Many finished calls, then one that runs: a tick of the clock rebuilds that one row, never the feed.
        var entries = new List<TranscriptEntry> { User(0) };
        for (var i = 0; i < 400; i++)
        {
            entries.Add(Call(entries.Count, $"k{i}", $"git log -{i + 1}", ago: 600 + i));
            entries.Add(Result(entries.Count, $"k{i}", $"commit {i}", 590 + i));
        }
        entries.Add(Call(entries.Count, "now", LongCommand, ago: 95));
        using var renderer = new RgbaImageRenderer(1500, 900);
        var (chat, clock) = Open(renderer, Page(entries, ["now"]), night: false);
        var changed = 0;
        chat.Changed = () => changed++;

        chat.Render(new RectF32(0, 0, 1500, 900));
        chat.Tree();
        chat.RowsBuilt.ShouldBe(0, "an unchanged frame builds nothing");

        clock.Armed.ShouldBe(1, "one timer, at the next second");
        clock.Advance(TimeSpan.FromMilliseconds(500));
        changed.ShouldBe(0, "no redraw before the second is out");
        clock.Advance(TimeSpan.FromMilliseconds(500));
        changed.ShouldBe(1, "one redraw at the next second");
        chat.Tree();
        chat.RowsBuilt.ShouldBe(1, "a tick builds the running row again and no other");
        Words(Arrange(renderer, chat, 1500, 900)).ShouldContain("running 1m 36s");

        // The frame's time with the running row rebuilt each second, recorded as the chat's frame tests record theirs.
        var times = new List<double>();
        for (var i = 0; i < 9; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            var watch = Stopwatch.StartNew();
            chat.Render(new RectF32(0, 0, 1500, 900));
            times.Add(watch.Elapsed.TotalMilliseconds);
            chat.RowsBuilt.ShouldBeLessThanOrEqualTo(1);
        }
        var line = $"chat frame at 1500x900: {entries.Count} entries (400 calls with results, one running), the running row rebuilt on each tick: best {times.Min():F1} ms";
        TestContext.Current.SendDiagnosticMessage(line);
        if (Environment.GetEnvironmentVariable("PILOT_FRAME_TIMES") is { Length: > 0 } file)
        {
            File.AppendAllLines(file, [line]);
        }
        times.Min().ShouldBeLessThan(250);

        // The call finishes: the timer is gone, and no loop runs.
        chat.Hold(Page([.. entries, Result(entries.Count, "now", "done", 0)], running: null, working: false));
        chat.Tree();
        clock.Armed.ShouldBe(0, "nothing runs, so nothing is armed");
    }
}
