using System.Collections.Immutable;
using Console.Lib;
using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using Pilot.Ui;
using SharpAstro.Png;
using Shouldly;
using Xunit;
using static Pilot.Gui.Tests.PageButtonFeedbackTests;

namespace Pilot.Gui.Tests;

/// <summary>
/// The Fleet page at each stage of a maintenance press (issue 2068), drawn in the light and dark Standard palette at a narrow and a wide
/// width: idle, pressed, taken with the row not yet updated (at once and past the done window), the row updated, and refused. Both
/// directions (Put into maintenance, then Take out of maintenance) are drawn. The clock is a <see cref="FakeClock"/>, so nothing waits
/// on the wall clock. The captures are the evidence of what the button says at each stage; the assertions hold only what must stay true
/// whatever the button says.
/// </summary>
public sealed class FleetPressStageTests
{
    private const string Peer = "10.0.0.9:47731";
    private const string Hit = $"fleet:{Peer}:maintenance";
    private const int Height = 760;
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);
    private static readonly Rect<int> Grid = new(0, 0, 300, 240);

    private static NodeSummary Summary(string stream, string prefix, string name, bool maintenance) => new()
    {
        Connected = true, Status = "live", Stream = stream, Account = "ada@example.org", LiveSessions = 3,
        Node = new NodeInfo { WireVersion = 1, Version = "2.0.9", MachineName = name, MachinePrefix = prefix, ProcessId = 1, StartedAt = Live.At, DataFolder = "/d", SocketPath = "/s", Stream = stream, Maintenance = maintenance },
    };

    private static FleetScreen Screen(bool peerInMaintenance) => new(
    [
        FleetLine.From("node.sock", here: true, canCommand: true, null, Summary("s1", "SE1", "DESKTOP-7", false)),
        FleetLine.From(Peer, here: false, canCommand: true, null, Summary("s2", "DE1", "LAPTOP-2", peerInMaintenance)),
    ], Live.At);

    private static ImmutableArray<Layout.ArrangedNode<int>> Cells(Layout.Node tree) => Layout.Engine.Arrange(tree, Grid, CellMeasureContext.PixelAuthored);

    private static void Press(Layout.Node tree)
    {
        var arranged = Cells(tree);
        var button = arranged.FirstOrDefault(a => a.Node.Hit is HitResult.ButtonHit b && b.Action == Hit);
        button.Node.ShouldNotBeNull($"no button {Hit} on the page: it is not there to press");
        CellLayout.HitTest(arranged, button.Bounds.X + 1, button.Bounds.Y);
    }

    private static bool HasHit(Layout.Node tree) => Cells(tree).Any(a => a.Node.Hit is HitResult.ButtonHit b && b.Action == Hit);

    [Theory]
    [InlineData(900, false)]
    [InlineData(900, true)]
    [InlineData(1800, false)]
    [InlineData(1800, true)]
    public async Task TheMaintenancePressIsCapturedAtEachStage(int width, bool dark)
    {
        var token = TestContext.Current.CancellationToken;
        using var scope = Palette.StandardForCapture(null, dark);
        using var renderer = new RgbaImageRenderer((uint)width, Height);
        var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
        chrome.Show(PilotPage.Fleet);
        var fleet = chrome.Fleet;
        var clock = new FakeClock();
        fleet.Presses.Time = clock;
        var node = new LateNode();
        fleet.OnMaintenance = (line, on) => node.Ask($"maintenance {(on ? "on" : "off")} {line.Where}");

        // Each redraw the press asks for completes the task that was waiting for it.
        var redraw = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inner = fleet.Presses.Changed;
        fleet.Presses.Changed = () =>
        {
            inner?.Invoke();
            Volatile.Read(ref redraw).TrySetResult();
        };
        Task NextRedraw()
        {
            var next = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref redraw, next);
            return next.Task;
        }

        var folders = new List<string> { Path.Combine(AppContext.BaseDirectory, "fleet-press-stages") };
        foreach (var variable in new[] { "PILOT_TEST_CAPTURE_DIR", "PILOT_JOB_ARTIFACTS" })
        {
            if (Environment.GetEnvironmentVariable(variable) is { Length: > 0 } dir)
            {
                folders.Add(Path.Combine(dir, "fleet-press-stages"));
            }
        }
        var palette = dark ? "dark" : "light";
        var screen = Screen(false);
        var log = new List<string>();

        string[] Texts() => [.. Layout.Engine.Arrange(fleet.Tree(screen), new Rect<float>(0, 0, width, 2400), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f))
            .Select(a => a.Node).OfType<Layout.Node.Leaf>().Select(l => l.Content).OfType<Layout.Content.Text>().Select(t => t.Value.Trim())];

        void Capture(string stage)
        {
            chrome.Render(new SessionsScreen([], "test", Live.At), null, null, null, screen, new RectF32(0, 0, width, Height));
            var tree = fleet.Tree(screen);
            var arranged = Layout.Engine.Arrange(tree, new Rect<float>(0, 0, width, 2400), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f));
            TextOverlap.Faults(arranged).Select(f => f.ToString()).ShouldBeEmpty($"{stage} {width} {palette}");
            var words = Texts().Where(t => t.Contains("maintenance", StringComparison.OrdinalIgnoreCase) || t is "done" || t.EndsWith('…') || t.Contains("refus", StringComparison.OrdinalIgnoreCase) || t.Contains("already", StringComparison.OrdinalIgnoreCase));
            log.Add($"{stage}-{width}-{palette}: hit={HasHit(tree)} words=[{string.Join(" | ", words)}]");
            foreach (var folder in folders)
            {
                Directory.CreateDirectory(folder);
                File.WriteAllBytes(Path.Combine(folder, $"{stage}-{width}-{palette}.png"), PngWriter.Encode(renderer.Surface.Pixels, width, Height));
            }
        }

        async Task Taken()
        {
            var ended = NextRedraw();
            node.Answer(null);
            await ended.WaitAsync(Deadline, token);
            fleet.Presses.PendingOf(Peer).ShouldBeNull();
        }

        async Task Refused()
        {
            var ended = NextRedraw();
            node.Answer("DE1 is flying two flights; ask again when they land");
            await ended.WaitAsync(Deadline, token);
        }

        const string PutLabel = "Put into maintenance";
        const string TakeLabel = "Take out of maintenance";
        const string PutWorking = "Putting into maintenance…";
        const string TakeWorking = "Taking out of maintenance…";

        // What the button reads and whether it has its hit; no text leaf says done at any stage.
        void Expect(string stage, string label, bool hit)
        {
            var tree = fleet.Tree(screen);
            var texts = Texts();
            texts.ShouldNotContain("done", $"{stage} {width} {palette}");
            // The first row (this window's node) always offers its own button; the peer row, the last on the page, is the one pressed.
            string[] words = [PutLabel, TakeLabel, PutWorking, TakeWorking];
            texts.Where(words.Contains).Last().ShouldBe(label, $"{stage} {width} {palette}: the peer row's button");
            HasHit(tree).ShouldBe(hit, $"{stage} {width} {palette}: hit of {label}");
        }

        async Task RunDirection(string prefix, int asked, string idle, string working)
        {
            Press(fleet.Tree(screen));
            node.Asked.Count.ShouldBe(asked);
            Expect(prefix + "pressed", working, false);
            Capture(prefix + "pressed");

            await Taken();
            Expect(prefix + "taken-0s", working, false);
            Capture(prefix + "taken-0s");
            clock.Advance(TimeSpan.FromSeconds(4));
            Expect(prefix + "taken-4s", working, false);
            Capture(prefix + "taken-4s");
            clock.Advance(TimeSpan.FromSeconds(114));
            Expect(prefix + "taken-118s", working, false);
            Capture(prefix + "taken-118s");

            // Past TakenFor with the row never updated: the idle label is back, so a lost read leaves no dead button.
            clock.Advance(TimeSpan.FromSeconds(4));
            Expect(prefix + "lapsed", idle, true);
            Capture(prefix + "lapsed");

            // The same press again, the row still behind: the node refuses in its words, then the old label.
            Press(fleet.Tree(screen));
            node.Asked.Count.ShouldBe(asked + 1);
            await Refused();
            string.Join(" ", Texts()).ShouldContain("flying two flights");
            var refusedTexts = Texts();
            refusedTexts.ShouldContain("refused", $"{prefix}refused {width} {palette}: the refused mark");
            refusedTexts.ShouldNotContain("done");
            HasHit(fleet.Tree(screen)).ShouldBeFalse("the refused mark is not a button");
            Capture(prefix + "refused");
            clock.Advance(TimeSpan.FromSeconds(4));
            Expect(prefix + "refused-after", idle, true);

            // A third press the node takes, then the row says so: the other label, with its hit.
            Press(fleet.Tree(screen));
            node.Asked.Count.ShouldBe(asked + 2);
            await Taken();
            clock.Advance(TimeSpan.FromSeconds(4));
            Expect(prefix + "waiting", working, false);
        }

        Capture("idle");
        Expect("idle", PutLabel, true);
        await RunDirection("", 1, PutLabel, PutWorking);

        // The row says so at last: the screen is rebuilt from a summary with Maintenance true.
        screen = Screen(true);
        Expect("updated", TakeLabel, true);
        Capture("updated");
        await RunDirection("leave-", 4, TakeLabel, TakeWorking);
        screen = Screen(false);
        Expect("leave-updated", PutLabel, true);
        Capture("leave-updated");

        File.WriteAllLines(Path.Combine(folders[0], $"stages-{width}-{palette}.txt"), log);
    }
}
