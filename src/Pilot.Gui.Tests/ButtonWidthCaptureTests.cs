using System.Collections.Immutable;
using System.Diagnostics;
using Console.Lib;
using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using Pilot.Ui;
using SharpAstro.Png;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// PIL1807: the buttons whose label sits at the left of a width the layout gave them (the Summary card's Refresh, the Pull requests page's
/// Refresh, the header's About "?", Home's process-owner chips), captured so the same test, rerun with another PILOT_BUTTON_CAPTURE_TAG,
/// writes the "after" set beside the "before". It writes nothing unless a folder is named: PILOT_BUTTON_CAPTURES, or PILOT_TEST_CAPTURE
/// with PILOT_JOB_ARTIFACTS. Every file name ends in the tag (default <c>before</c>). Next to each PNG is a pilot-tui text dump of the same
/// rows (<c>CellLayout.Describe</c> over <c>CellMeasureContext.PixelAuthored</c>), one .txt for each surface and width.
/// </summary>
public sealed class ButtonWidthCaptureTests
{
    private static readonly DateTimeOffset Now = Live.At.AddHours(3);
    private static readonly NodeMark Here = new("a", "a", "SE1", true);
    private static readonly NodeMark Other = new("b", "b", "LE1", false);

    private const string Kept = "## Needs you\n- Card c12: PR #7 waits for your merge.\n\n## Where it is\nTIA1611 landed its parser leg; the render leg is flying.";

    private static string? CaptureFolder()
    {
        var folder = Environment.GetEnvironmentVariable("PILOT_BUTTON_CAPTURES");
        if (string.IsNullOrEmpty(folder) && Environment.GetEnvironmentVariable("PILOT_TEST_CAPTURE") is { Length: > 0 }
            && Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS") is { Length: > 0 } artifacts)
        {
            folder = Path.Combine(artifacts, "captures");
        }
        if (string.IsNullOrEmpty(folder))
        {
            return null;
        }
        Directory.CreateDirectory(folder);
        return folder;
    }

    private static string Tag => Environment.GetEnvironmentVariable("PILOT_BUTTON_CAPTURE_TAG") is { Length: > 0 } t ? t : "before";

    private static SummaryRow Row(long tokens = 8213, double? cost = 0.0041, string? notFollowing = null) =>
        new() { Scope = SummaryRow.FleetScope, Markdown = Kept, MadeAt = Now.AddMinutes(-12), Tokens = tokens, Cost = cost, NotFollowing = notFollowing };

    private static SummaryShelf Shelf(NodeMark[] marks, NodeMark node, SummaryRow row) =>
        new(marks, new Dictionary<(string, string), SummaryRow> { [(node.Key, row.Scope)] = row });

    private static PilotChrome<RgbaImage> NewChrome(RgbaImageRenderer renderer, bool night)
    {
        var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
        chrome.Cards.Clock = () => Now;
        chrome.Night.On = night;
        chrome.Autopilot.OnToggle = _ => Task.FromResult<string?>(null);
        chrome.PullRequests.OnRefresh = _ => Task.CompletedTask;
        return chrome;
    }

    private static void Save(string folder, string surface, int width, bool night, RgbaImageRenderer renderer, int height, string dump)
    {
        var name = $"{surface}-{width}-{(night ? "night" : "standard")}-{Tag}";
        File.WriteAllBytes(Path.Combine(folder, name + ".png"), PngWriter.Encode([.. renderer.Surface.Pixels], width, height));
        if (night)
        {
            return;
        }
        // The terminal's cells do not depend on the palette: one dump for each surface and width.
        File.WriteAllText(Path.Combine(folder, $"{surface}-{width}-{Tag}.txt"), dump);
    }

    private static string Cells(Layout.Node tree, int width)
    {
        var columns = Math.Max(20, width / 8);
        var arranged = Layout.Engine.Arrange(tree, new Rect<int>(0, 0, columns, 40), CellMeasureContext.PixelAuthored);
        return $"{columns} columns\n{CellLayout.Describe(arranged)}\n";
    }

    private static HomeScreen HomeOf(PageData data, IReadOnlyList<MachineLine>? machines = null) =>
        new(data.Flights, data.Sessions, data.Jobs, data.Cards, machines);

    /// <summary>The summary card on Home in each state of its button.</summary>
    [Fact]
    public void TheSummaryRefreshCapturesAreWritten()
    {
        PageTime.Zone = TimeZoneInfo.Utc;
        if (CaptureFolder() is not { } folder)
        {
            return;
        }
        var data = PageData.For("sample");
        string[] states = ["up", "cost", "tokens", "call", "running", "watchonly"];
        foreach (var night in new[] { false, true })
        foreach (var width in new[] { 720, 1600 })
        foreach (var state in states)
        {
            const int height = 360;
            using var renderer = new RgbaImageRenderer((uint)width, (uint)height);
            var chrome = NewChrome(renderer, night);
            TaskCompletionSource<string?>? pending = null;
            chrome.Summaries.Send = _ => (pending = new TaskCompletionSource<string?>()).Task;
            chrome.Summaries.Track = (run, why) => _ = run();
            var down = "the watchtower is down (no running process)";
            var node = Here;
            chrome.Summaries.Shelf = state switch
            {
                "up" or "running" => Shelf([Here], Here, Row()),
                "cost" => Shelf([Here], Here, Row(notFollowing: down)),
                "tokens" => Shelf([Here], Here, Row(cost: null, notFollowing: down)),
                "call" => Shelf([Here], Here, Row(tokens: 0, cost: null, notFollowing: down)),
                _ => Shelf([Here, Other], node = Other, Row()),
            };
            if (state == "watchonly")
            {
                chrome.Summaries.CanSteer = n => n?.Here ?? true;
                chrome.Nodes.Choices = chrome.Summaries.Shelf.Marks;
                chrome.Nodes.Pick(Other.Key, InputModifier.None);
            }
            chrome.Show(PilotPage.Home);
            RectF32 bounds = new(0, 0, width, height);
            chrome.Render(data.Sessions, data.Flights, data.Cards, data.Jobs, null, null, null, bounds);
            if (state == "running")
            {
                var regions = new List<ClickableRegion>();
                chrome.Home.CollectPaintedRegions(regions);
                regions.Single(r => r.Result is HitResult.ButtonHit b && b.Action.StartsWith("summary:", StringComparison.Ordinal)).OnClick!.Invoke(InputModifier.None);
                chrome.Render(data.Sessions, data.Flights, data.Cards, data.Jobs, null, null, null, bounds);
            }
            Save(folder, $"summary-{state}", width, night, renderer, height, Cells(chrome.Home.Tree(HomeOf(data)), width));
            pending?.TrySetResult(null);
        }
    }

    /// <summary>The Pull requests page header with Refresh and with Refreshing…, and the header row holding the About "?".</summary>
    [Fact]
    public void ThePullRequestsRefreshAndTheAboutQuestionMarkCapturesAreWritten()
    {
        PageTime.Zone = TimeZoneInfo.Utc;
        if (CaptureFolder() is not { } folder)
        {
            return;
        }
        var data = PageData.For("sample");
        foreach (var night in new[] { false, true })
        foreach (var width in new[] { 720, 1600 })
        foreach (var running in new[] { false, true })
        {
            const int height = 260;
            using var renderer = new RgbaImageRenderer((uint)width, (uint)height);
            var chrome = NewChrome(renderer, night);
            var pending = new TaskCompletionSource();
            chrome.PullRequests.OnRefresh = _ => pending.Task;
            chrome.Show(PilotPage.PullRequests);
            var bounds = new RectF32(0, 0, width, height);
            if (running)
            {
                _ = chrome.PullRequests.RefreshAsync();
            }
            chrome.Render(data.Sessions, data.Flights, data.Cards, data.Jobs, data.Fleet, data.Repos, data.PullRequests, bounds);
            var dump = Cells(chrome.PullRequests.Tree(data.PullRequests!, width), width);
            Save(folder, running ? "prs-refreshing" : "prs-refresh", width, night, renderer, height, dump);
            pending.TrySetResult();
        }
        foreach (var night in new[] { false, true })
        foreach (var width in new[] { 720, 1600 })
        {
            const int height = 120;
            using var renderer = new RgbaImageRenderer((uint)width, (uint)height);
            var chrome = NewChrome(renderer, night);
            chrome.Show(PilotPage.Home);
            chrome.Render(data.Sessions, data.Flights, data.Cards, data.Jobs, null, null, null, new RectF32(0, 0, width, height));
            Save(folder, "about-header", width, night, renderer, height, Cells(chrome.Home.Tree(HomeOf(data)), width));
        }
    }

    private static MachineRow Machine(string? shortOwner, string? longOwner, string? job) => new()
    {
        SampledAt = Live.At, CpuPercent = 34, Cores = 16, MemoryUsed = 21L << 30, MemoryTotal = 32L << 30,
        Processes =
        [
            new() { Pid = 4012, Name = "claude", CpuPercent = 11.4, MemoryBytes = 1_500_000_000, Owner = shortOwner },
            new() { Pid = 4013, Name = "claude", CpuPercent = 9.1, MemoryBytes = 1_200_000_000, Owner = longOwner },
            new() { Pid = 5120, Name = "dotnet", CpuPercent = 8.2, MemoryBytes = 900L << 20, Owner = job },
            new() { Pid = 912, Name = "chrome", CpuPercent = 0.9, MemoryBytes = 2L << 30 },
        ],
    };

    private static (HomeScreen Home, JobsScreen Jobs) HomeWithOwners(PageData data)
    {
        var live = data.Sessions.Lines.Where(l => l.IsLive).OrderBy(l => l.Row.Name.Length).ToList();
        var job = data.Jobs.Lines.FirstOrDefault(l => l.Live);
        var machine = Machine(live.First().Row.Name, live.Last().Row.Name, job?.Id);
        return (HomeOf(data, [new MachineLine(null, machine)]), data.Jobs);
    }

    /// <summary>Home's machine table: a short and a long session owner chip and a job owner chip.</summary>
    [Fact]
    public void TheOwnerChipCapturesAreWritten()
    {
        PageTime.Zone = TimeZoneInfo.Utc;
        if (CaptureFolder() is not { } folder)
        {
            return;
        }
        var data = PageData.For("sample");
        var (home, _) = HomeWithOwners(data);
        foreach (var night in new[] { false, true })
        foreach (var width in new[] { 720, 1600 })
        {
            const int height = 1500;
            using var renderer = new RgbaImageRenderer((uint)width, (uint)height);
            var chrome = NewChrome(renderer, night);
            chrome.Show(PilotPage.Home);
            chrome.Render(data.Sessions, data.Flights, data.Cards, data.Jobs, null, null, null, new RectF32(0, 0, width, height), home.Machines);
            Save(folder, "owner-chips", width, night, renderer, height, Cells(chrome.Home.Tree(home), width));
        }
    }

    /// <summary>
    /// The before frame times (FrameTiming's way: warm, alternate, best of 15) at 1600x900: Home with the Summary card and many machine
    /// rows with owner chips, against the Pull requests page with many PRs. Writes one line to the job's artifacts folder when it is set.
    /// </summary>
    [Fact]
    public void TheFrameTimesAreRecorded()
    {
        if (CaptureFolder() is null)
        {
            return;
        }
        PageTime.Zone = TimeZoneInfo.Utc;
        var data = PageData.For("sample");
        var live = data.Sessions.Lines.Where(l => l.IsLive).ToList();
        var processes = Enumerable.Range(0, 60).Select(i => new MachineProcess
        {
            Pid = 100 + i, Name = "claude", CpuPercent = 1 + i % 7, MemoryBytes = 500L << 20, Owner = live[i % live.Count].Row.Name,
        }).ToArray();
        var machines = new[] { new MachineLine(null, Machine(null, null, null) with { Processes = processes }) };
        var prs = data.PullRequests!;
        var many = prs with { Row = prs.Row! with { PullRequests = [.. Enumerable.Range(0, 20).SelectMany(_ => prs.Row.PullRequests)] } };

        using var rendererA = new RgbaImageRenderer(1600, 900);
        using var rendererB = new RgbaImageRenderer(1600, 900);
        var chromeA = NewChrome(rendererA, false);
        chromeA.Summaries.Shelf = Shelf([Here], Here, Row());
        chromeA.Show(PilotPage.Home);
        var chromeB = NewChrome(rendererB, false);
        chromeB.Show(PilotPage.PullRequests);
        var bounds = new RectF32(0, 0, 1600, 900);
        Action home = () => chromeA.Render(data.Sessions, data.Flights, data.Cards, data.Jobs, null, null, null, bounds, machines);
        Action pullRequests = () => chromeB.Render(data.Sessions, data.Flights, data.Cards, data.Jobs, data.Fleet, data.Repos, many, bounds);
        for (var i = 0; i < 40; i++)
        {
            home();
            pullRequests();
        }
        double bestHome = double.MaxValue, bestPrs = double.MaxValue;
        for (var i = 0; i < 15; i++)
        {
            var watch = Stopwatch.StartNew();
            home();
            bestHome = Math.Min(bestHome, watch.Elapsed.TotalMilliseconds);
            watch.Restart();
            pullRequests();
            bestPrs = Math.Min(bestPrs, watch.Elapsed.TotalMilliseconds);
        }
        var line = $"{Tag}: home with summary and 60 owned processes {bestHome:F1} ms, pull requests with {many.Row!.PullRequests.Count()} PRs {bestPrs:F1} ms";
        TestContext.Current.SendDiagnosticMessage(line);
        if (Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS") is { Length: > 0 } artifacts)
        {
            File.AppendAllText(Path.Combine(Directory.CreateDirectory(artifacts).FullName, "button-frame-times.txt"), line + Environment.NewLine);
        }
    }
}
