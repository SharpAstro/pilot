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
/// The chat's standing jobs (#1858): a strip between the header and the feed with a row a job and its Stop, and a standing run folded into one dim
/// line. CPU-rendered from a sample ChatPage; no display, no GPU, no wall-clock wait.
/// </summary>
public sealed class ChatSchedulesTests
{
    // The FakeClock's now, so "next" and "ran" read in the same day.
    private static readonly DateTimeOffset Now = new(2026, 11, 13, 9, 0, 0, TimeSpan.Zero);
    // A time of day as the chat shows it: this machine's, minutes from the fake clock's now.
    private static string Local(int minutes) => PageTime.Text(Now.AddMinutes(minutes), "HH:mm");

    private const string LongJob = "sweep every flight, card and pull request and tell me only what needs me, with the path C:\\Users\\SebastianGodelet\\source\\repos\\sharpastro\\pilot\\.claude\\worktrees\\pil1858\\src";

    private static ChatSchedule[] Jobs(bool lengthen = false) =>
    [
        new ChatSchedule { Id = "sj1", Every = "1h", Text = lengthen ? LongJob : "sweep the flights", NextAt = Now.AddMinutes(37), LastAt = Now.AddMinutes(-23), LastOutcome = "nothing new" },
        new ChatSchedule { Id = "sj2", Every = "30m", Text = "check the merge queue", NextAt = Now.AddMinutes(7), LastAt = Now.AddMinutes(-23), LastOutcome = "reported" },
        new ChatSchedule { Id = "sj3", Every = "1d", Text = "summarise the day's spend", NextAt = Now.AddHours(9) },
    ];

    private static TranscriptEntry User(int i) => new() { Index = i, Kind = TranscriptKind.User, At = Now.AddHours(-1), Text = "check the flights" };

    private static TranscriptEntry[] QuietRun(int start) =>
    [
        new() { Index = start, Kind = TranscriptKind.User, Note = true, Job = "sj1", Text = "sweep the flights", At = Now.AddMinutes(-23) },
        new() { Index = start + 1, Kind = TranscriptKind.ToolUse, Job = "sj1", Tool = "Bash", Text = "pilot status --secret-sweep", ToolUseId = "jt1", At = Now.AddMinutes(-23) },
        new() { Index = start + 2, Kind = TranscriptKind.ToolResult, Job = "sj1", Text = "all quiet", ToolUseId = "jt1" },
        new() { Index = start + 3, Kind = TranscriptKind.Assistant, Job = "sj1", Quiet = true, Text = "", At = Now.AddMinutes(-23) },
    ];

    private static TranscriptEntry[] ReportedRun(int start) =>
    [
        new() { Index = start, Kind = TranscriptKind.User, Note = true, Job = "sj2", Text = "check the merge queue", At = Now.AddMinutes(-23) },
        new() { Index = start + 1, Kind = TranscriptKind.Assistant, Job = "sj2", Text = "PR 1858 left the queue red: the Windows leg failed.", At = Now.AddMinutes(-23) },
    ];

    private static ChatPage Page(TranscriptEntry[] entries, ChatSchedule[]? jobs, bool working = false) =>
        new() { Entries = entries, Total = entries.Length, Working = working, Schedules = jobs };

    private static ChatView<RgbaImage> Open(RgbaImageRenderer renderer, ChatPage page, bool night = false, Func<string, Task<string?>>? stop = null)
    {
        var chat = new ChatView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath, Time = new FakeClock(), Night = new NightSwitch { On = night } };
        chat.OnSend = _ => Task.FromResult<string?>(null);
        chat.OnStopSchedule = stop;
        chat.Track = (work, _) => work();
        chat.Hold(page);
        return chat;
    }

    private static ImmutableArray<Layout.ArrangedNode<float>> Arrange(RgbaImageRenderer renderer, ChatView<RgbaImage> chat, int width = 900, int height = 800)
    {
        chat.Render(new RectF32(0, 0, width, height));
        return Layout.Engine.Arrange(chat.Tree(), new Rect<float>(0, 0, width, height), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f));
    }

    private static string Described(RgbaImageRenderer renderer, ChatView<RgbaImage> chat, int width = 900) =>
        string.Join(' ', Arrange(renderer, chat, width).Select(a => a.Node).OfType<Layout.Node.Leaf>().Select(l => l.Content).OfType<Layout.Content.Text>().Select(t => t.Value.Trim()));

    private static List<string> Actions(ChatView<RgbaImage> chat)
    {
        chat.Render(new RectF32(0, 0, 900, 800));
        var regions = new List<ClickableRegion>();
        chat.CollectPaintedRegions(regions);
        return [.. regions.Select(r => r.Result).OfType<HitResult.ButtonHit>().Select(b => b.Action)];
    }

    private static void Click(ChatView<RgbaImage> chat, string action)
    {
        chat.Render(new RectF32(0, 0, 900, 800));
        var regions = new List<ClickableRegion>();
        chat.CollectPaintedRegions(regions);
        regions.Single(r => r.Result is HitResult.ButtonHit b && b.Action == action).OnClick.ShouldNotBeNull().Invoke(InputModifier.None);
    }

    [Fact]
    public void AStripHoldsARowAJobWithItsWordsTimesAndStop()
    {
        using var renderer = new RgbaImageRenderer(900, 800);
        var chat = Open(renderer, Page([User(0)], Jobs()), stop: _ => Task.FromResult<string?>(null));
        var said = Described(renderer, chat);
        foreach (var words in new[] { "sj1 · every 1h", "sweep the flights", "check the merge queue", "summarise the day's spend", "sj3 · every 1d" })
        {
            said.ShouldContain(words);
        }
        said.ShouldContain($"last {Local(-23)}: nothing new");
        said.ShouldContain($"last {Local(-23)}: reported");
        said.ShouldContain($"next {Local(37)}");
        Actions(chat).Where(a => a.StartsWith("chat:sched-stop:", StringComparison.Ordinal)).ShouldBe(["chat:sched-stop:sj1", "chat:sched-stop:sj2", "chat:sched-stop:sj3"]);
    }

    [Fact]
    public void WithNoJobsThereIsNoStripAndNothingIsReserved()
    {
        using var renderer = new RgbaImageRenderer(900, 800);
        var none = Open(renderer, Page([User(0)], null), stop: _ => Task.FromResult<string?>(null));
        Described(renderer, none).ShouldNotContain("every");
        Actions(none).ShouldNotContain(a => a.StartsWith("chat:sched-stop:", StringComparison.Ordinal));
        var empty = Open(renderer, Page([User(0)], []), stop: _ => Task.FromResult<string?>(null));
        Described(renderer, empty).ShouldNotContain("every");
    }

    [Fact]
    public void ARowsPartsShareOneHeightAndOneMiddle()
    {
        using var renderer = new RgbaImageRenderer(1500, 800);
        var chat = Open(renderer, Page([User(0)], Jobs(lengthen: true)), stop: _ => Task.FromResult<string?>(null));
        var arranged = Arrange(renderer, chat, 1500);
        var leaves = arranged.Where(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text }).ToList();
        string Of(Layout.ArrangedNode<float> a) => ((Layout.Content.Text)((Layout.Node.Leaf)a.Node).Content).Value.Trim();
        var heads = leaves.Where(a => Of(a).StartsWith("sj", StringComparison.Ordinal) && Of(a).Contains("· every", StringComparison.Ordinal)).ToList();
        var stops = leaves.Where(a => Of(a) == "Stop").ToList();
        heads.Count.ShouldBe(3);
        stops.Count.ShouldBe(3);
        for (var i = 0; i < 3; i++)
        {
            var head = heads[i].Bounds;
            var middle = head.Y + head.Height / 2;
            var stop = stops[i].Bounds;
            (stop.Y + stop.Height / 2).ShouldBe(middle, 1.5f, "Stop shares the row's middle");
            var texts = leaves.Where(a => a.Bounds.Y < middle && a.Bounds.Y + a.Bounds.Height > middle && a.Bounds.Height < ChatView<RgbaImage>.ScheduleRowHeight + 1).ToList();
            foreach (var part in texts.Where(t => Of(t).StartsWith("next ", StringComparison.Ordinal)))
            {
                (part.Bounds.Y + part.Bounds.Height / 2).ShouldBe(middle, 1.5f);
            }
        }
        // The rows are one height apart: a row's words changing moves nothing.
        (heads[1].Bounds.Y - heads[0].Bounds.Y).ShouldBe(heads[2].Bounds.Y - heads[1].Bounds.Y, 0.5f);
    }

    [Theory]
    [InlineData(560)]
    [InlineData(1500)]
    public void AShortTextIsDrawnWholeAndALongOneEndsInAnEllipsisWithTheWholeOnHover(int width)
    {
        using var renderer = new RgbaImageRenderer((uint)width, 800);
        var arranged = Arrange(renderer, Open(renderer, Page([User(0)], Jobs(lengthen: true)), stop: _ => Task.FromResult<string?>(null)), width);
        // What is painted, not what the leaf holds: the painter ends a text its rect is too narrow for in an ellipsis.
        string Drawn(Layout.ArrangedNode<float> a)
        {
            var text = (Layout.Content.Text)((Layout.Node.Leaf)a.Node).Content;
            return TextFit.ForWidth(renderer, text.Value, SessionsCapture.FontPath, null, text.FontSize, a.Bounds.Width, text.Trim).Text;
        }
        var painted = arranged.Where(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text } && a.Bounds.Width > 0).Select(Drawn).ToList();
        foreach (var whole in new[] { "sj1 · every 1h", "sj2 · every 30m", "check the merge queue", "summarise the day's spend", $"next {PageTime.Text(Now.AddHours(9), PageTime.Local(Now.AddHours(9)).Date == PageTime.Local(Now).Date ? "HH:mm" : "d MMM HH:mm")}" })
        {
            painted.ShouldContain(whole);
        }
        painted.Count(t => t.StartsWith("next ", StringComparison.Ordinal) && !t.EndsWith('…')).ShouldBe(3);
        var cut = arranged.Single(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text t } && t.Value.StartsWith("sweep every", StringComparison.Ordinal));
        var drawn = Drawn(cut);
        drawn.ShouldEndWith("…");
        LongJob.ShouldStartWith(drawn[..^1].TrimEnd());
        cut.Node.Tooltip.ShouldNotBeNull().ShouldContain(LongJob);
        // The texts start on one line down the strip, right after the ids and not a third of the row away.
        var starts = arranged.Where(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text t } && (ReferenceEquals(a.Node, cut.Node) || t.Value is "check the merge queue" or "summarise the day's spend")).Select(a => a.Bounds.X).ToList();
        starts.Count.ShouldBe(3);
        starts.ShouldAllBe(x => Math.Abs(x - starts[0]) < 0.5f);
        starts[0].ShouldBeLessThan(160f);
    }

    [Fact]
    public void ALongTextStaysInsideItsRowAndThePageDoesNotGrowWithIt()
    {
        using var renderer = new RgbaImageRenderer(560, 800);
        var shortRows = Arrange(renderer, Open(renderer, Page([User(0)], Jobs()), stop: _ => Task.FromResult<string?>(null)), 560, 800);
        var longRows = Arrange(renderer, Open(renderer, Page([User(0)], Jobs(lengthen: true)), stop: _ => Task.FromResult<string?>(null)), 560, 800);
        foreach (var a in longRows.Where(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text }))
        {
            (a.Bounds.X + a.Bounds.Width).ShouldBeLessThanOrEqualTo(560.5f, "no text runs off the page");
        }
        longRows.Max(a => a.Bounds.Y + a.Bounds.Height).ShouldBe(shortRows.Max(a => a.Bounds.Y + a.Bounds.Height), 0.5f);
    }

    [Fact]
    public async Task StopSendsTheJobsIdAndTheRowGoesOnlyWhenTheNextPageDropsIt()
    {
        using var renderer = new RgbaImageRenderer(900, 800);
        var asked = new List<string>();
        var chat = Open(renderer, Page([User(0)], Jobs()), stop: id => { asked.Add(id); return Task.FromResult<string?>(null); });
        Click(chat, "chat:sched-stop:sj2");
        await Task.Yield();
        asked.ShouldBe(["sj2"]);
        // The node took it, but its page still carries the job: the row stays and its button says Stopping.
        var said = Described(renderer, chat);
        said.ShouldContain("check the merge queue");
        said.ShouldContain("Stopping…");
        Actions(chat).ShouldNotContain("chat:sched-stop:sj2");
        // The next page drops it.
        chat.Hold(Page([User(0)], [.. Jobs().Where(j => j.Id != "sj2")]));
        var after = Described(renderer, chat);
        after.ShouldNotContain("check the merge queue");
        after.ShouldNotContain("Stopping…");
        Actions(chat).ShouldContain("chat:sched-stop:sj1");
    }

    [Fact]
    public async Task ARefusedStopIsSaidInTheChatAndNeverReadsAsStopping()
    {
        using var renderer = new RgbaImageRenderer(900, 800);
        var chat = Open(renderer, Page([User(0)], Jobs()), stop: _ => Task.FromResult<string?>("refused: No standing job sj1 stands"));
        Task? stopping = null;
        chat.Track = (work, _) => stopping = work();
        Click(chat, "chat:sched-stop:sj1");
        await stopping.ShouldNotBeNull();
        Described(renderer, chat).ShouldContain("refused: No standing job sj1 stands · stop sj1");
        // The button is marked as refused for a while (as every press is) and never reads Stopping: the row was not taken.
        Described(renderer, chat).ShouldNotContain("Stopping…");
    }

    [Fact]
    public async Task AStopThatEndsAfterASwitchOfNodeNeverMarksTheOtherNodesJobOfTheSameId()
    {
        using var renderer = new RgbaImageRenderer(900, 800);
        var answer = new TaskCompletionSource<string?>();
        var chat = Open(renderer, Page([User(0)], Jobs()), stop: _ => answer.Task);
        chat.OnStopScheduleOn = (_, _) => Task.FromResult<string?>(null);
        chat.OnSendOn = (_, _) => Task.FromResult<string?>(null);
        Task? stopping = null;
        chat.Track = (work, _) => stopping = work();
        Click(chat, "chat:sched-stop:sj1");

        chat.SwitchTo(new NodeMark("de1", "de1:47731", "DE1", false));
        chat.Hold(Page([User(0)], Jobs()));
        Actions(chat).ShouldContain("chat:sched-stop:sj1");
        answer.SetResult(null);
        await stopping.ShouldNotBeNull();
        Described(renderer, chat).ShouldNotContain("Stopping…");
        Actions(chat).ShouldContain("chat:sched-stop:sj1");

        // Back on the first node, whose page still carries the job, the stop is still under way.
        chat.SwitchTo(null);
        chat.Hold(Page([User(0)], Jobs()));
        Described(renderer, chat).ShouldContain("Stopping…");
    }

    [Fact]
    public void AClickOnARunsLineShowsItsToolCallsAndAnotherFoldsThem()
    {
        using var renderer = new RgbaImageRenderer(900, 800);
        var chat = Open(renderer, Page([User(0), .. QuietRun(1)], Jobs()));
        Click(chat, "transcript:job:1");
        Actions(chat).ShouldContain("transcript:call:2");
        Click(chat, "transcript:job:1");
        Actions(chat).ShouldNotContain("transcript:call:2");
    }

    [Fact]
    public void ARunThatSpokeAndWorksOnStillSaysItIsRunning()
    {
        using var renderer = new RgbaImageRenderer(900, 800);
        TranscriptEntry[] run =
        [
            QuietRun(1)[0],
            new() { Index = 2, Kind = TranscriptKind.Assistant, Job = "sj1", Text = "Let me check the flights.", At = Now.AddMinutes(-23) },
            QuietRun(1)[1] with { Index = 3 },
        ];
        Described(renderer, Open(renderer, Page([User(0), .. run], Jobs(), working: true))).ShouldContain("· running · 1 tool call");
        // Once it ends on the marker its words still win: they are shown as a reply, so the line does not say nothing new.
        TranscriptEntry[] ended = [.. run, QuietRun(1)[3] with { Index = 4 }];
        var said = Described(renderer, Open(renderer, Page([User(0), .. ended], Jobs())));
        said.ShouldContain("· reported · 1 tool call");
        said.ShouldContain("Let me check the flights.");
    }

    [Fact]
    public void ARunWithNoReplyStaysSoWhenAPersonsMessageIsWorkedOn()
    {
        using var renderer = new RgbaImageRenderer(900, 800);
        var said = Described(renderer, Open(renderer, Page([User(0), .. QuietRun(1)[..3], User(4)], Jobs(), working: true)));
        said.ShouldContain("· no reply · 1 tool call");
        said.ShouldNotContain("· running ·");
    }

    [Fact]
    public void AQuietRunIsOneDimLineWithItsToolCallsFoldedAndNothingElse()
    {
        using var renderer = new RgbaImageRenderer(900, 800);
        var chat = Open(renderer, Page([User(0), .. QuietRun(1)], Jobs()));
        var said = Described(renderer, chat);
        said.ShouldContain($"↻ sj1 every 1h · ran {Local(-23)} · nothing new · 1 tool call");
        said.ShouldNotContain("secret-sweep");
        said.ShouldNotContain("all quiet");
        said.ShouldNotContain("[quiet]");
        var line = Arrange(renderer, chat).Select(a => a.Node).OfType<Layout.Node.Leaf>().Where(l => l.Content is Layout.Content.Text t && t.Value.StartsWith("↻ sj1", StringComparison.Ordinal)).Select(l => (Layout.Content.Text)l.Content).Single();
        line.Color.ShouldBe(Palette.Current.Dim);
    }

    [Fact]
    public void ARunThatReportedIsItsLineThenTheReportAsAnOrdinaryReply()
    {
        using var renderer = new RgbaImageRenderer(900, 800);
        var said = Described(renderer, Open(renderer, Page([User(0), .. ReportedRun(1)], Jobs())));
        var line = said.IndexOf($"↻ sj2 every 30m · ran {Local(-23)} · reported", StringComparison.Ordinal);
        var report = said.IndexOf("PR 1858 left the queue red", StringComparison.Ordinal);
        line.ShouldBeGreaterThanOrEqualTo(0);
        report.ShouldBeGreaterThan(line);
    }

    [Fact]
    public void ARunStillWorkingSaysItIsRunning()
    {
        using var renderer = new RgbaImageRenderer(900, 800);
        var run = QuietRun(1)[..2];
        var said = Described(renderer, Open(renderer, Page([User(0), .. run], Jobs(), working: true)));
        said.ShouldContain($"↻ sj1 every 1h · ran {Local(-23)} · running · 1 tool call");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheStripsAndTheLinesTextMeetsContrastOnTheirGround(bool night)
    {
        var palette = night ? Palette.Night : Palette.Standard;
        var was = Palette.Current;
        Palette.Current = palette;
        try
        {
            var ground = TranscriptPane.Ground;
            Contrast.Ratio(TranscriptEntryView.StandingInk, ground).ShouldBeGreaterThanOrEqualTo(4.5, "status and run line");
            Contrast.Ratio(TranscriptEntryView.WordsInk, ground).ShouldBeGreaterThanOrEqualTo(4.5, "job id and text");
            var style = UiThemes.For(palette).Controls.Standard;
            Contrast.Ratio(style.Ink, style.RestFill ?? ground).ShouldBeGreaterThanOrEqualTo(4.5, "Stop label");
            if (style.Edge is { } edge)
            {
                Contrast.Ratio(edge, ground).ShouldBeGreaterThanOrEqualTo(3.0, "Stop edge");
            }
        }
        finally
        {
            Palette.Current = was;
        }
    }

    private static string ArtifactDir()
    {
        var dir = Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS") is { Length: > 0 } given ? given : System.IO.Path.Combine(AppContext.BaseDirectory, "captures");
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Theory]
    [InlineData(false, 560, 700)]
    [InlineData(false, 1500, 800)]
    [InlineData(true, 560, 700)]
    [InlineData(true, 1500, 800)]
    public void TheChatWithThreeJobsAndTwoRunsIsCaptured(bool night, int width, int height)
    {
        using var renderer = new RgbaImageRenderer((uint)width, (uint)height);
        var chat = Open(renderer, Page([User(0), .. QuietRun(1), .. ReportedRun(5)], Jobs(lengthen: true)), night, _ => Task.FromResult<string?>(null));
        chat.Render(new RectF32(0, 0, width, height));
        File.WriteAllBytes(System.IO.Path.Combine(ArtifactDir(), $"chat-schedules-{(night ? "night" : "day")}-{width}.png"), PngWriter.Encode(renderer.Surface.Pixels, width, height));
    }
}
