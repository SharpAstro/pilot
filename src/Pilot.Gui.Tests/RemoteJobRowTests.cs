using System.Diagnostics;
using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using SharpAstro.Png;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// A job handed to another node (pilot #229) shows where it runs: the mirror row on the Background tasks page and in the flight's details says the
/// node and its id there; a page merging nodes shows the job once, as the running node's row saying whose it is, with the mirror standing in only
/// while that node is not shown or not reachable. CPU-rendered from a sample snapshot, bright and dark, at the narrowest width and a wide one, with no
/// text over text. Captures go to the job's artifacts folder (PILOT_JOB_ARTIFACTS) or the temp folder, never into the plane.
/// </summary>
public sealed class RemoteJobRowTests
{
    private static readonly string OutFolder = Path.Combine(Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS") is { Length: > 0 } artifacts ? artifacts : Path.GetTempPath(), "pilot-remote-job-captures");

    private static readonly NodeMark Se1 = new("se1.sock", "se1.sock", "SE1", Here: true);
    private static readonly NodeMark De1 = new("192.168.1.7:7733", "192.168.1.7:7733", "DE1", Here: false);

    private const string LongCommand = "dotnet test src/TianWen.Lib.Tests -c Release --filter FullyQualifiedName~SomeVeryLongTestNameThatHasNoSpacesAtAllAndWouldRunOutOfTheCell";

    public static TheoryData<bool, uint> Cases()
    {
        var data = new TheoryData<bool, uint>();
        foreach (var dark in new[] { false, true })
        {
            foreach (var width in new[] { 480u, 1280u })
            {
                data.Add(dark, width);
            }
        }
        return data;
    }

    private static JobRow Mirror(string id = "j7", string remote = "j59", string command = "dotnet test src/Pilot.Node.Tests") => new()
    {
        Id = id, Command = command, Cwd = "C:/work/pilot", Owner = "c3d4e5f6", OwnerName = "se1-pil229-remote-show", Flight = "PIL229", Leg = "remote-show",
        State = JobState.Running, LogPath = "", Timeout = TimeSpan.FromHours(1), StartedAt = Live.At.AddMinutes(-4), Node = "DE1", RemoteId = remote, Step = "Passed RemoteJobTests",
    };

    private static JobRow OnDe1(string id = "j59", string command = "dotnet test src/Pilot.Node.Tests") => new()
    {
        Id = id, Command = command, Cwd = "C:/work/pilot", Owner = null, State = JobState.Running, LogPath = "/data/jobs/j59.log",
        Timeout = TimeSpan.FromHours(1), StartedAt = Live.At.AddMinutes(-4), Step = "Passed RemoteJobTests",
    };

    private static JobLine Line(JobRow row, NodeMark? node = null) => JobLine.From(row, Live.At) with { Node = node };

    private static (RgbaImageRenderer Renderer, PilotChrome<RgbaImage> Chrome) Chrome(uint width, uint height, bool dark)
    {
        var renderer = new RgbaImageRenderer(width, height);
        var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
        chrome.Play.ShowEverything();
        chrome.Night.On = dark;
        return (renderer, chrome);
    }

    private static List<string> Texts(IEnumerable<Layout.ArrangedNode<float>> arranged) =>
        [.. arranged.Select(a => a.Node).OfType<Layout.Node.Leaf>().Select(l => l.Content).OfType<Layout.Content.Text>().Select(t => t.Value)];

    private static string Save(string name, RgbaImageRenderer renderer, uint width, uint height)
    {
        Directory.CreateDirectory(OutFolder);
        var path = Path.Combine(OutFolder, name + ".png");
        File.WriteAllBytes(path, PngEncode(renderer, width, height));
        return path;
    }

    private static byte[] PngEncode(RgbaImageRenderer renderer, uint width, uint height) => PngWriter.Encode(renderer.Surface.Pixels, (int)width, (int)height);

    private static (JobsScreen Screen, IReadOnlyList<JobLine> Lines) Merged(bool unreachable = false, bool de1Shown = true)
    {
        var mirror = Line(Mirror(), Se1);
        var own = Line(OnDe1(), De1);
        var other = Line(OnDe1("j12", "dotnet build"), De1);
        var nodes = new List<(NodeMark Mark, IReadOnlyList<JobLine> Lines, IReadOnlyList<JobRow> Rows, bool Unreachable)> { (Se1, [mirror], [mirror.Row], false) };
        if (de1Shown)
        {
            nodes.Add((De1, [own, other], [own.Row, other.Row], unreachable));
        }
        var merged = JobLine.Order(FleetPages.OneRowPerRemoteJob(nodes).SelectMany(l => l));
        return (new JobsScreen(merged, "test · 2 nodes", Live.At), merged);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void TheMirrorRowOnTheBackgroundTasksPageSaysWhereItRunsAndItsIdThere(bool dark, uint width)
    {
        const uint Height = 700;
        var (renderer, chrome) = Chrome(width, Height, dark);
        using var _ = renderer;
        var screen = new JobsScreen(JobLine.Order([Line(Mirror(command: LongCommand)), Line(Mirror("j8", "j60")), Line(OnDe1("j3"))]), "test", Live.At);
        chrome.Jobs.Render(screen, new RectF32(0, 0, width, Height));
        Save($"jobs-mirror-{(dark ? "dark" : "light")}-{width}", renderer, width, Height);

        var arranged = Layout.Engine.Arrange(chrome.Jobs.Tree(screen), new Rect<float>(0, 0, width, Height), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f));
        var texts = Texts(arranged);
        texts.ShouldContain("on DE1 as j59");
        texts.ShouldContain("on DE1 as j60");
        texts.Count(t => t is "on DE1 as j59" or "on DE1 as j60").ShouldBe(2, "a job of this node says nothing of another");
        TextOverlap.Faults(arranged).Select(f => f.Line).ShouldBeEmpty();
        screen.Lines.Single(l => l.Id == "j7").ToDumpLine().ShouldContain("PIL229/remote-show (on DE1 as j59)");
    }

    [Fact]
    public void ASelectedMirrorRowIsNeverFollowedAndItsLogBoxSaysWhereToReadItThere()
    {
        const uint Width = 1280, Height = 700;
        var (renderer, chrome) = Chrome(Width, Height, dark: false);
        using var _ = renderer;
        var asked = 0;
        chrome.Jobs.LoadLog = (_, _, _) =>
        {
            Interlocked.Increment(ref asked);
            return Task.FromResult(new JobLog { Lines = [], Length = 0 });
        };
        var screen = new JobsScreen(JobLine.Order([Line(Mirror())]), "test", Live.At);

        var arranged = Layout.Engine.Arrange(chrome.Jobs.Tree(screen), new Rect<float>(0, 0, Width, Height), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f));

        Volatile.Read(ref asked).ShouldBe(0, "a mirror row has no log on this node to read");
        var said = string.Join("\n", SentenceRuns.Texts(arranged.Select(a => a.Node)));
        said.ShouldContain("pilot job j59 log --node DE1");
        said.ShouldNotContain("could not read the log");
        said.ShouldNotContain("reading");
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void TheFlightsDetailsNameTheNodeAndIdOfItsRemoteJob(bool dark, uint width)
    {
        const uint Height = 900;
        var (renderer, chrome) = Chrome(width, Height, dark);
        using var _ = renderer;
        var flight = new FlightRow
        {
            Code = "PIL229", Repo = "pilot", RepoPath = "/r/pilot", Issue = 229, Title = "A job a worker hands to another node is waited on as its own", Branch = "flight/pil229",
            Worktree = "/r/pilot/.claude/worktrees/pil229", Base = "origin/main", State = FlightState.Flying, CreatedAt = Live.At,
        };
        var leg = new LegRow { Flight = "PIL229", Name = "remote-show", Order = 1, Goal = "Show it.", DoneWhen = "It shows.", State = LegState.Flying };
        var line = FlightLine.Build([flight], [], Live.At.AddHours(1), [leg]).Single();
        chrome.Flights.Jobs = [Mirror(command: LongCommand), OnDe1("j3") with { Flight = "PIL229" }];
        var screen = new FlightsScreen([line], "test", Live.At.AddHours(1));
        var bounds = new RectF32(0, 0, width, Height);
        chrome.Show(PilotPage.Flights);
        // The job lines are the details of the selected row under the table.
        chrome.Flights.ListCursor.Open(FlightsView<RgbaImage>.ListId, 0, 1);
        chrome.Flights.Render(screen, bounds);
        Save($"flight-details-mirror-{(dark ? "dark" : "light")}-{width}", renderer, width, Height);

        var arranged = Layout.Engine.Arrange(chrome.Flights.Tree(screen), new Rect<float>(0, 0, width, Height), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f));
        var said = string.Join("\n", SentenceRuns.Texts(arranged.Select(a => a.Node)));
        said.ShouldContain("job j7 on DE1 as j59 running");
        said.ShouldContain("job j3 running");
        TextOverlap.Faults(arranged).Select(f => f.Line).ShouldBeEmpty();
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void AMergedPageShowsTheJobOnceAsTheRunningNodesRowSayingWhoseItIs(bool dark, uint width)
    {
        const uint Height = 700;
        var (renderer, chrome) = Chrome(width, Height, dark);
        using var _ = renderer;
        var (screen, lines) = Merged();
        lines.Select(l => l.Key).ShouldBe([$"{De1.Key}/j59", $"{De1.Key}/j12"], ignoreOrder: true, "the mirror is dropped: the job is shown once, as DE1's row");
        lines.Single(l => l.Id == "j59").For.ShouldBe("for SE1 · PIL229/remote-show");
        lines.Single(l => l.Id == "j12").For.ShouldBe("a terminal", "a row of DE1 no mirror stands for says nothing of another node");

        chrome.Jobs.Select(screen, lines.Single(l => l.Id == "j59"));
        chrome.Jobs.Render(screen, new RectF32(0, 0, width, Height));
        Save($"jobs-merged-{(dark ? "dark" : "light")}-{width}", renderer, width, Height);
        var arranged = Layout.Engine.Arrange(chrome.Jobs.Tree(screen), new Rect<float>(0, 0, width, Height), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f));
        var texts = Texts(arranged);
        texts.ShouldNotContain("on DE1 as j59", "the running node's own row says whose it is, not where it runs");
        // The For column goes on a narrow page; the details of the selected row say whose the job is at every width.
        // A narrow page wraps the fact between its words, so the line breaks count as spaces.
        var all = System.Text.RegularExpressions.Regex.Replace(string.Join("\n", SentenceRuns.Texts(arranged.Select(a => a.Node))), @"\s+", " ");
        all.ShouldContain("for SE1 · PIL229/remote-show");
        TextOverlap.Faults(arranged).Select(f => f.Line).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false, false, "DE1 is not shown")]
    [InlineData(true, true, "DE1 cannot be reached")]
    public void TheMirrorStandsInWhileTheRunningNodeIsNotShownOrNotReachable(bool de1Shown, bool unreachable, string why)
    {
        var (screen, lines) = Merged(unreachable: unreachable, de1Shown: de1Shown);
        var mirror = lines.SingleOrDefault(l => l.Row.IsMirror);
        mirror.ShouldNotBeNull(why);
        mirror.Row.RunsOn.ShouldBe("on DE1 as j59");
        if (de1Shown)
        {
            // DE1's last known row stays too (stale, as the page marks it); it does not claim to be for SE1.
            lines.Single(l => l.Id == "j59" && !l.Row.IsMirror).For.ShouldBe("a terminal", $"{why}: no row says it is for SE1");
        }
        else
        {
            lines.Count(l => l.Row.RemoteId == "j59").ShouldBe(1, why);
        }
        screen.Lines.Count.ShouldBe(lines.Count);
    }

    [Fact]
    public void AMirrorWhoseIdIsNotAmongTheNodesJobsStaysAsItIs()
    {
        var mirror = Line(Mirror(remote: "j99"), Se1);
        var own = Line(OnDe1(), De1);
        var shown = FleetPages.OneRowPerRemoteJob([(Se1, [mirror], [mirror.Row], false), (De1, [own], [own.Row], false)]);
        shown[0].ShouldBe([mirror]);
        shown[1].Single().For.ShouldBe("a terminal");
    }

    [Fact]
    public void TheFrameTimeWithManyRowsRemoteOnesAmongThemIsRecorded()
    {
        const uint Width = 1280, Height = 800;
        const int Frames = 20;
        var (renderer, chrome) = Chrome(Width, Height, dark: false);
        using var _ = renderer;
        var lines = new List<JobLine>();
        for (var i = 0; i < 600; i++)
        {
            lines.Add(i % 3 == 0
                ? Line(Mirror($"j{i}", $"j{1000 + i}") with { State = i % 6 == 0 ? JobState.Running : JobState.Succeeded, EndedAt = i % 6 == 0 ? null : Live.At.AddMinutes(-i % 50) }, Se1)
                : Line(OnDe1($"j{i}") with { State = JobState.Succeeded, EndedAt = Live.At.AddMinutes(-i % 50) }, De1));
        }
        var screen = new JobsScreen(JobLine.Order(lines), "test", Live.At);
        var bounds = new RectF32(0, 0, Width, Height);
        chrome.Jobs.Render(screen, bounds);
        var watch = Stopwatch.StartNew();
        var cpuFrom = ThreadCpu.Used;
        for (var i = 0; i < Frames; i++)
        {
            chrome.Jobs.Render(screen, bounds);
        }
        var perFrame = watch.Elapsed.TotalMilliseconds / Frames;
        var cpuPerFrame = (ThreadCpu.Used - cpuFrom).TotalMilliseconds / Frames;
        Directory.CreateDirectory(OutFolder);
        File.WriteAllText(Path.Combine(OutFolder, "frame-time.txt"), $"{lines.Count} job rows, {lines.Count(l => l.Row.IsMirror)} remote: {perFrame:0.0} ms per frame (CPU render, {Width}x{Height}, {Frames} frames)\n");
        global::System.Console.WriteLine($"frame time with {lines.Count} rows, {lines.Count(l => l.Row.IsMirror)} remote: {perFrame:0.0} ms");
        // A generous bound that still catches a per-row blocking or quadratic cost; the figure itself is in the artifact.
        // Held against the thread's CPU time, not the clock (ThreadCpu): a busy machine stretches the clock, not the CPU.
        cpuPerFrame.ShouldBeLessThan(250);
    }
}
