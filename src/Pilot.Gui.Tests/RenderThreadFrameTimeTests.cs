using System.Diagnostics;
using System.Globalization;
using DIR.Lib;
using Pilot.Contracts;
using Pilot.Ui;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// What the render thread does in a frame (#193's first step), measured headless and before anything is changed: two nodes' feeds
/// (<see cref="FakeNode"/>, about 120 and 80 sessions with flights, legs, jobs and cards) in a <see cref="FleetWatch"/>, the pages built on
/// another thread as Program's builder does, then 60 frames of each page at 1400x900 DPI 1 and 500x900 DPI 1.5 timed on the test thread, with a
/// renderer that paints nothing and answers <c>MeasureText</c> from a table as the window's VkRenderer does. The frames alternate one after a
/// fresh build (a delta applied first) with one of the same build (what a hover asks). p50, p95 and max of the frame and of each stage go to
/// PILOT_FRAME_TIMES, else PILOT_JOB_ARTIFACTS/frame-times.txt. Only Stopwatch reads: nothing here waits on the clock. The bound is held against the
/// CPU time of each frame (<see cref="ThreadCpu"/>), not the clock's.
/// </summary>
public sealed class RenderThreadFrameTimeTests
{
    private const string Remote = "10.0.0.9:47731";
    private const int Warmup = 40;
    private const int Frames = 60;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// The window's renderer in what it costs the layout: nothing is painted, and a text measured once is answered from a table by font, size and
    /// text (VkRenderer's own), the first time at a cost proportional to its length, as a fit is.
    /// </summary>
    private sealed class PaintNothingRenderer(uint width, uint height) : Renderer<RgbaImage>(new RgbaImage(1, 1))
    {
        private readonly Dictionary<(string Font, float Size, string Text), (float, float)> _table = [];

        public override uint Width => width;
        public override uint Height => height;
        public override void Resize(uint w, uint h) { width = w; height = h; }
        public override void DrawRectangle(in RectInt rect, RGBAColor32 strokeColor, int strokeWidth) { }
        public override void FillRectangle(in RectInt rect, RGBAColor32 fillColor) { }
        public override void FillEllipse(in RectInt rect, RGBAColor32 fillColor) { }
        public override void Dispose() { }

        public override void DrawText(ReadOnlySpan<char> text, string fontFamily, float fontSize, RGBAColor32 fontColor, in RectInt layout,
            TextAlign horizontalAlign = TextAlign.Near, TextAlign verticalAlign = TextAlign.Near)
        {
        }

        public override (float Width, float Height) MeasureText(ReadOnlySpan<char> text, string fontFamily, float fontSize)
        {
            var key = (fontFamily, fontSize, text.ToString());
            if (!_table.TryGetValue(key, out var size))
            {
                _table[key] = size = (text.Length * fontSize * 0.55f, fontSize * 1.25f);
            }
            return size;
        }
    }

    private static NodeInfo Info(string prefix, string stream) => new()
    {
        WireVersion = 1, Version = "2.0.9", MachineName = prefix == "SE1" ? "DESKTOP-7" : "LAPTOP-3", MachinePrefix = prefix, ProcessId = 1, StartedAt = Live.At,
        DataFolder = "/d", SocketPath = "/s", Stream = stream,
    };

    private static readonly SessionState[] States = [SessionState.Working, SessionState.Idle, SessionState.Waiting, SessionState.Idle, SessionState.Ended];

    private static SessionRow Session(string prefix, int i) =>
        Live.Row($"{prefix}{i:x6}", $"{prefix}-pil{i % 25}-{(i % 3 == 0 ? "leg-parser-and-renderer-with-a-long-name" : "worker")}", States[i % States.Length]) with
        {
            Cwd = $@"C:\work\repo{i % 9}\.claude\worktrees\pil{i % 25}",
            ContextTokens = 20_000 + i * 700 % 150_000,
            LastResponseAt = Live.At.AddMinutes(i % 47),
        };

    /// <summary>One node's snapshot: <paramref name="sessions"/> sessions, with its flights (three legs each), jobs and cards.</summary>
    private static SnapshotEvent Snapshot(string prefix, string stream, int sessions, int flights, int jobs, int cards)
    {
        var flightRows = Enumerable.Range(0, flights).Select(i => new FlightRow
        {
            Code = $"{prefix}{i}", Repo = $"repo{i % 9}", RepoPath = $@"C:\work\repo{i % 9}", Issue = 100 + i, Branch = $"flight/{prefix.ToLowerInvariant()}{i}",
            Worktree = $@"C:\work\repo{i % 9}\.claude\worktrees\{prefix.ToLowerInvariant()}{i}", Base = "origin/main",
            State = i % 4 == 3 ? FlightState.Landed : i % 4 == 2 ? FlightState.Held : FlightState.Flying, Connections = [], CreatedAt = Live.At.AddHours(i % 30),
        }).ToArray();
        var legRows = flightRows.SelectMany(f => Enumerable.Range(1, 3).Select(n => new LegRow
        {
            Flight = f.Code, Name = $"leg-{n}", Order = n, Goal = $"Do the part {n} of {f.Code}: a goal that runs to a sentence or two so the row wraps at a narrow width.",
            DoneWhen = "The build and the named tests pass.", State = n == 1 ? LegState.Done : n == 2 ? LegState.Flying : LegState.Planned,
        })).ToArray();
        var jobRows = Enumerable.Range(0, jobs).Select(i => new JobRow
        {
            Id = $"{prefix}j{i}", Command = $"dotnet test Pilot.Gui.Tests -c Release --filter FullyQualifiedName~Class{i}", Cwd = $@"C:\work\repo{i % 9}",
            State = i % 5 == 0 ? JobState.Running : i % 5 == 1 ? JobState.Failed : JobState.Succeeded, LogPath = $"/data/jobs/{i}.log", Timeout = TimeSpan.FromHours(1),
            StartedAt = Live.At.AddMinutes(i),
        }).ToArray();
        var cardRows = Enumerable.Range(0, cards).Select(i => new CardRow
        {
            Id = $"{prefix}c{i}", Bin = CardBin.ForYou, Kind = "leg-failed", Subject = $"flight/{prefix}{i}/leg-1", Title = $"{prefix}{i}/leg-1 failed",
            Summary = "The check failed on a test the leg did not touch; the node filed it.", Detail = string.Join(' ', Enumerable.Repeat("detail words that go on", 12)),
            At = Live.At.AddMinutes(i), State = CardState.Open,
        }).ToArray();
        return new SnapshotEvent
        {
            Seq = 1, At = Live.At, Stream = stream, Notes = [], Sessions = [.. Enumerable.Range(0, sessions).Select(i => Session(prefix, i))],
            Flights = flightRows, Legs = legRows, Jobs = jobRows, Cards = cardRows,
        };
    }

    private static double At(List<double> sorted, double share) => sorted[Math.Min(sorted.Count - 1, (int)(share * sorted.Count))];

    private sealed record Case(string Name, PilotPage Page, FlightsViewMode Mode);

    private static readonly Case[] Pages =
    [
        new("home", PilotPage.Home, FlightsViewMode.List),
        new("sessions", PilotPage.Sessions, FlightsViewMode.List),
        new("flights table", PilotPage.Flights, FlightsViewMode.List),
        new("jobs", PilotPage.Jobs, FlightsViewMode.List),
        new("repos", PilotPage.Repos, FlightsViewMode.List),
        new("fleet", PilotPage.Fleet, FlightsViewMode.List),
    ];

    [Fact]
    public async Task TheRenderThreadsFramesAreTimedByStageOverTwoNodesAndAboutTwoHundredSessions()
    {
        var se1 = new FakeNode();
        var de1 = new FakeNode();
        await using var here = new NodeFeed(se1.Open, "node.sock", TimeSpan.FromMilliseconds(20), nodeInfo: _ => Task.FromResult(Info("SE1", "s-se1")));
        await using var fleet = new FleetWatch(_ => new NodeFeed(de1.Open, Remote, TimeSpan.FromMilliseconds(20), nodeInfo: _ => Task.FromResult(Info("DE1", "s-de1"))));
        here.Start();
        fleet.Know([(Remote, "DE1")]);
        await se1.Opened(1);
        await de1.Opened(1);
        await se1.SendApplied(Snapshot("se1", "s-se1", 120, 20, 30, 10));
        await de1.SendApplied(Snapshot("de1", "s-de1", 80, 14, 20, 6));

        // The builder's work, by the page builder itself (PageBuilder.cs) on its own thread, as Program runs it: asked for, then awaited on a fake clock.
        var clock = new FakeClock();
        var builderRenderer = new PaintNothingRenderer(1400, 900);
        var builderChrome = new PilotChrome<RgbaImage>(builderRenderer, new SessionsView<RgbaImage>(builderRenderer)) { FontPath = SessionsCapture.FontPath, Clock = () => Live.At };
        using var stop = new CancellationTokenSource();
        System.Threading.Channels.Channel<bool>? built = null;
        var builderFrames = new FrameWatch(Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        var builder = new PageBuilder<RgbaImage>(here, fleet, builderChrome, builderFrames, clock, "node.sock",
            canCommand: (_, _) => true, held: () => [], lookAtFleet: () => { }, lightShown: () => null, askFrame: _ => { }, say: line => built.ShouldNotBeNull().Writer.TryComplete(new InvalidOperationException(line)),
            initialPage: PilotPage.Home, stop: stop.Token);
        built = System.Threading.Channels.Channel.CreateUnbounded<bool>();
        builder.Looked += made => built.Writer.TryWrite(made);
        var seq = 1L;

        async Task<(FleetPages Pages, FleetScreen Screen)> Build()
        {
            // Settled looks before this ask are forgotten; the ask is made at once and the fake clock moves past the builder's gap.
            while (built.ShouldNotBeNull().Reader.TryRead(out _))
            {
            }
            builder.Ask(PilotPage.Home);
            // The fake clock moves past the builder's gap until a build settles: a timer the builder arms while the clock is moving is armed from the
            // moment the hand is at, so it may be due a gap later still. Each wait has a deadline.
            for (var attempt = 0; ; attempt++)
            {
                clock.Advance(PageBuilder<RgbaImage>.Gap);
                var settled = false;
                try
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Ct);
                    deadline.CancelAfter(TimeSpan.FromSeconds(3));
                    // A wait that is cancelled takes nothing off the channel, unlike a read abandoned half way.
                    while (!settled && await built.ShouldNotBeNull().Reader.WaitToReadAsync(deadline.Token))
                    {
                        settled = built.Reader.TryRead(out var made) && made;
                    }
                }
                catch (OperationCanceledException) when (!Ct.IsCancellationRequested)
                {
                }
                if (settled)
                {
                    break;
                }
                if (attempt == 9)
                {
                    throw new TimeoutException($"the builder settled nothing after an ask: fake clock {clock.GetUtcNow():O}, {clock.Armed} timers armed, builds counted {builderFrames.Builds.Count}");
                }
            }
            var latest = builder.Latest.ShouldNotBeNull();
            return (latest.Item1, latest.Item2);
        }
        // One delta applied, so the next build is of a changed fleet.
        async Task<(FleetPages Pages, FleetScreen Screen)> Fresh()
        {
            seq++;
            await se1.SendApplied(Live.Changed(seq, Session("se1", (int)seq % 120) with { LastResponseAt = Live.At.AddMinutes(seq) }));
            return await Build();
        }

        var startTask = builder.Start();
        var first = await Build();
        first.Pages.Sessions.Lines.Count.ShouldBe(200, "both nodes' sessions are in the pages");
        first.Pages.Flights.Lines.Count.ShouldBeGreaterThan(30);

        var file = Environment.GetEnvironmentVariable("PILOT_FRAME_TIMES") is { Length: > 0 } given ? given
            : Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS") is { Length: > 0 } dir ? Path.Combine(dir, "frame-times.txt")
            : null;
        var lines = new List<string> { $"# render thread frames: 2 nodes, {first.Pages.Sessions.Lines.Count} sessions, {first.Pages.Flights.Lines.Count} flights, {first.Pages.Jobs.Lines.Count} jobs, {Frames} frames a case after {Warmup} warm-up; ms as p50 / p95 / max" };
        var worst = 0d;

        foreach (var (width, height, dpi) in new[] { (1400, 900, 1f), (500, 900, 1.5f) })
        {
            foreach (var (name, page, mode) in Pages)
            {
                var renderer = new PaintNothingRenderer((uint)width, (uint)height);
                var sessionsView = new SessionsView<RgbaImage>(renderer);
                var chrome = new PilotChrome<RgbaImage>(renderer, sessionsView) { FontPath = SessionsCapture.FontPath, DpiScale = dpi, Clock = () => Live.At };
                chrome.Flights.Mode = mode;
                chrome.Show(page);
                var freshBuilds = new List<int>();
                var stages = new FrameStages();
                var total = new List<double>(Frames);
                var cpu = 0d;
                var perStage = Enumerable.Range(0, FrameStages.Count).Select(_ => new List<double>(Frames)).ToArray();
                var pages = first;

                // The recorder is the thread's, and an await may move the test to another thread: each frame sets it on the thread that draws.
                double Frame(bool record)
                {
                    FrameStages.Current = stages;
                    try
                    {
                        stages.Clear();
                        var cpuFrom = ThreadCpu.Used;
                        var started = Stopwatch.GetTimestamp();
                        // Program's pick-up of the newest build.
                        chrome.Flights.Jobs = pages.Pages.JobRows;
                        chrome.Summaries.Shelf = pages.Pages.Summaries ?? SummaryShelf.Empty;
                        stages.Record(FrameStage.Pickup, FrameStages.Since(started));
                        chrome.Render(pages.Pages.Sessions, pages.Pages.Flights, pages.Pages.Cards, pages.Pages.Jobs, pages.Screen, pages.Pages.Repos, pages.Pages.PullRequests,
                            new RectF32(0, 0, width, height), pages.Pages.Machines, pages.Pages.Ideas);
                        var took = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                        if (record)
                        {
                            total.Add(took);
                            cpu = Math.Max(cpu, (ThreadCpu.Used - cpuFrom).TotalMilliseconds);
                            for (var i = 0; i < perStage.Length; i++)
                            {
                                perStage[i].Add(stages.Took((FrameStage)i).TotalMilliseconds);
                            }
                        }
                        return took;
                    }
                    finally
                    {
                        FrameStages.Current = null;
                    }
                }

                // Tiered JIT promotes code after 30 calls and a background delay, so the first frames are not the steady ones.
                for (var i = 0; i < Warmup; i++)
                {
                    Frame(record: false);
                }
                for (var i = 0; i < Frames; i++)
                {
                    var fresh = i % 2 == 0;
                    if (fresh)
                    {
                        pages = await Fresh();
                    }
                    var buildsBefore = sessionsView.RowBuilds;
                    Frame(record: true);
                    if (fresh)
                    {
                        freshBuilds.Add(sessionsView.RowBuilds - buildsBefore);
                    }
                }

                // A short CPU-raster run as a reference: the same pages through the CPU renderer, which paints.
                using var raster = new RgbaImageRenderer((uint)width, (uint)height);
                var rasterChrome = new PilotChrome<RgbaImage>(raster, new SessionsView<RgbaImage>(raster)) { FontPath = SessionsCapture.FontPath, DpiScale = dpi, Clock = () => Live.At };
                rasterChrome.Flights.Mode = mode;
                rasterChrome.Show(page);
                var rasterMs = new List<double>();
                for (var i = 0; i < 8; i++)
                {
                    var started = Stopwatch.GetTimestamp();
                    rasterChrome.Render(first.Pages.Sessions, first.Pages.Flights, first.Pages.Cards, first.Pages.Jobs, first.Screen, first.Pages.Repos, first.Pages.PullRequests,
                        new RectF32(0, 0, width, height), first.Pages.Machines, first.Pages.Ideas);
                    if (i >= 3)
                    {
                        rasterMs.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                    }
                }
                rasterMs.Sort();

                total.Sort();
                string Say(List<double> ms)
                {
                    ms.Sort();
                    return string.Create(CultureInfo.InvariantCulture, $"{At(ms, 0.5):0.##} / {At(ms, 0.95):0.##} / {ms[^1]:0.##}");
                }
                var stageText = string.Join("; ", Enumerable.Range(0, perStage.Length).Select(i => $"{(FrameStage)i} {Say(perStage[i])}"));
                var line = string.Create(CultureInfo.InvariantCulture,
                    $"{name} | {width}x{height} | DPI {dpi}\tframe {At(total, 0.5):0.##} / {At(total, 0.95):0.##} / {total[^1]:0.##} ms, max cpu {cpu:0} ms\t{stageText}\tcpu-raster p50 {At(rasterMs, 0.5):0.#} ms\tsessions rows built on a fresh frame, max {(freshBuilds.Count == 0 ? 0 : freshBuilds.Max())}, mean {(freshBuilds.Count == 0 ? 0 : freshBuilds.Average()):0.#}, build time {clock.GetUtcNow():O}");
                lines.Add(line);
                TestContext.Current.TestOutputHelper?.WriteLine(line);
                worst = Math.Max(worst, cpu);
            }
        }

        await stop.CancelAsync();
        await startTask.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        if (file is not null)
        {
            File.AppendAllLines(file, lines);
        }
        // Generous, as PageFrameTimeTests': this catches a frame that turned quadratic, not a budget for the window.
        worst.ShouldBeLessThan(1000d, string.Join('\n', lines));
    }
}
