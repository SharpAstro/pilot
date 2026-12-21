using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using Pilot.Ui;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// The whole state of a button made through <see cref="Presses"/>: working (dimmed, no hit), then a brief done or refused mark on the
/// button itself, then rest. Drawn on the Fleet page's Take button, CPU-rendered.
/// </summary>
public sealed class PressesTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// A press records its outcome before it stops being pending: at every moment a draw can look (while the node is asked, at
    /// each Changed the press raises, and after it returns) the press is pending, taken or refused, never none of them (a draw
    /// in that gap showed a switch its old state for a frame). Checked at those moments, not by a reader thread spinning on
    /// the state: no test busy-spins.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APressIsNeverSeenWithNeitherPendingNorItsOutcome(bool refuse)
    {
        var presses = new Presses();
        const string key = "k";
        var seen = new List<string>();
        void Look(string when) =>
            seen.Add($"{when}: pending={presses.PendingOf(key) is not null} taken={presses.IsTaken(key)} refused={presses.RefusedOf(key) is not null}");
        presses.Changed = () => Look("changed");

        await presses.PressAsync(key, "hit", _ =>
        {
            Look("asked");
            presses.PendingOf(key).ShouldBe("hit");
            return Task.FromResult(refuse ? "no" : (string?)null);
        }, Ct);
        Look("after");

        seen.ShouldNotBeEmpty();
        seen.ShouldAllBe(s => !s.EndsWith("pending=False taken=False refused=False"));
        presses.PendingOf(key).ShouldBeNull();
        (refuse ? presses.RefusedOf(key) is not null : presses.IsTaken(key)).ShouldBeTrue(string.Join("\n", seen));
    }

    private static NodeSummary Summary(string stream, string prefix, string name, RoleRangeInfo range) => new()
    {
        Connected = true, Status = "live", Stream = stream, Account = "ada@example.org", LiveSessions = 1,
        Node = new NodeInfo { WireVersion = 6, Version = "2.0.9", MachineName = name, MachinePrefix = prefix, ProcessId = 1, StartedAt = Live.At, DataFolder = "/d", SocketPath = "/s", Stream = stream, Ranges = [range] },
    };

    private static FleetScreen Fleet() => new(
    [
        FleetLine.From("node.sock", true, true, null, Summary("s1", "SE1", "DESKTOP-1", new RoleRangeInfo("worker", "opus-low..opus-low", SettingSources.ThisNode))),
        FleetLine.From("10.0.0.9:47731", false, false, null, Summary("s2", "LE1", "LAPTOP-2", new RoleRangeInfo("worker", "sonnet-low..opus-low", SettingSources.ThisNode))),
    ], Live.At);

    private sealed class Page : IDisposable
    {
        private readonly RgbaImageRenderer _renderer = new(1400, 1500);
        private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _changes;
        public PilotChrome<RgbaImage> Chrome { get; }
        public FakeClock Clock { get; } = new();

        /// <summary>Completes when the press has ended: its second redraw (working, then the outcome) came.</summary>
        public Task Ended => _ended.Task;

        public Page(TimeSpan doneFor, Func<Task<string?>> take)
        {
            Chrome = new(_renderer, new SessionsView<RgbaImage>(_renderer)) { FontPath = SessionsCapture.FontPath };
            Chrome.Show(PilotPage.Fleet);
            Chrome.Fleet.Table.PageWidth = 1400;
            Chrome.Fleet.Presses.DoneFor = doneFor;
            Chrome.Fleet.Presses.Time = Clock;
            var inner = Chrome.Fleet.Presses.Changed;
            Chrome.Fleet.Presses.Changed = () =>
            {
                inner?.Invoke();
                if (Interlocked.Increment(ref _changes) == 2)
                {
                    _ended.TrySetResult();
                }
            };
            Chrome.Fleet.OnTakeRange = (_, _, _, _) => take();
        }

        public (string[] Texts, string[] Faults, bool Hit) Look()
        {
            var tree = Chrome.Fleet.Tree(Fleet());
            var arranged = Layout.Engine.Arrange(tree, new Rect<float>(0, 0, 1400, 2400), new PixelMeasureContext<RgbaImage>(_renderer, SessionsCapture.FontPath, 1f));
            var texts = arranged.Select(a => a.Node).OfType<Layout.Node.Leaf>().Select(l => l.Content).OfType<Layout.Content.Text>().Select(t => t.Value.Trim()).ToArray();
            var faults = TextOverlap.Faults(arranged).Select(f => f.ToString()).ToArray();
            return (texts, faults, HasHit());
        }

        public bool HasHit()
        {
            Chrome.Render(new SessionsScreen([], "test", Live.At), null, null, null, Fleet(), new RectF32(0, 0, 1400, 1500));
            var regions = new List<ClickableRegion>();
            Chrome.Fleet.CollectPaintedRegions(regions);
            return regions.Any(r => r.Result is HitResult.ButtonHit b && b.Action == "fleet:10.0.0.9:47731:take:worker");
        }

        public void Press()
        {
            Chrome.Render(new SessionsScreen([], "test", Live.At), null, null, null, Fleet(), new RectF32(0, 0, 1400, 1500));
            var regions = new List<ClickableRegion>();
            Chrome.Fleet.CollectPaintedRegions(regions);
            regions.First(r => r.Result is HitResult.ButtonHit b && b.Action == "fleet:10.0.0.9:47731:take:worker").OnClick.ShouldNotBeNull().Invoke(InputModifier.None);
        }

        public void Dispose() => _renderer.Dispose();
    }

    [Fact]
    public async Task ATakeIsTakingWithNoHitWhilePendingThenDoneThenTheIdleLabelAfterDoneFor()
    {
        var node = new TaskCompletionSource<string?>();
        using var page = new Page(TimeSpan.FromMilliseconds(300), () => node.Task);

        var rest = page.Look();
        rest.Texts.ShouldContain("Take LE1's");
        rest.Hit.ShouldBeTrue();

        page.Press();
        var pending = page.Look();
        pending.Texts.ShouldContain("taking…");
        pending.Hit.ShouldBeFalse();
        pending.Faults.ShouldBeEmpty();

        node.SetResult(null);
        await page.Ended.WaitAsync(Ct);
        page.Chrome.Fleet.Presses.PendingOf("range:worker").ShouldBeNull();
        var done = page.Look();
        done.Texts.ShouldContain("done");
        done.Texts.ShouldNotContain("Take LE1's");
        done.Hit.ShouldBeFalse();
        done.Faults.ShouldBeEmpty();
        // Not the longer taken mark that pages read.
        page.Chrome.Fleet.Presses.IsTaken("range:worker").ShouldBeTrue();

        page.Clock.Advance(TimeSpan.FromMilliseconds(300));
        page.Chrome.Fleet.Presses.MarkOf("range:worker").ShouldBeNull();
        var after = page.Look();
        after.Texts.ShouldContain("Take LE1's");
        after.Texts.ShouldNotContain("done");
        after.Hit.ShouldBeTrue();
    }

    [Fact]
    public async Task ARefusedTakeShowsTheRefusedStateOnTheButtonAndTheNodesWordsBesideIt()
    {
        using var page = new Page(TimeSpan.FromMinutes(1), () => Task.FromResult<string?>("this node is busy with a flight"));

        page.Press();
        await page.Ended.WaitAsync(Ct);
        page.Chrome.Fleet.Presses.RefusedOf("range:worker").ShouldNotBeNull();

        var look = page.Look();
        look.Texts.ShouldContain("refused");
        look.Texts.ShouldContain(t => t.Contains("busy"), string.Join(" | ", look.Texts));
        look.Hit.ShouldBeFalse();
        look.Faults.ShouldBeEmpty();
    }

    [Fact]
    public async Task TheDoneWindowAsksForOneMoreRedrawWhenItLapses()
    {
        var clock = new FakeClock();
        var redraws = 0;
        var presses = new Presses { Time = clock, DoneFor = TimeSpan.FromMilliseconds(100), Changed = () => Interlocked.Increment(ref redraws) };
        await presses.PressAsync("k", "k:go", _ => Task.FromResult<string?>(null), Ct);
        redraws.ShouldBe(2);
        presses.DoneLine("k", 11f).ShouldNotBeNull();

        clock.Advance(presses.DoneFor - TimeSpan.FromMilliseconds(1));
        redraws.ShouldBe(2);
        presses.DoneLine("k", 11f).ShouldNotBeNull();

        clock.Advance(TimeSpan.FromMilliseconds(1));
        redraws.ShouldBe(3);
        presses.DoneLine("k", 11f).ShouldBeNull();
    }

    private static string Said(Layout.Node node) => node is Layout.Node.Leaf { Content: Layout.Content.Text text } ? text.Value : "?";

    private static Layout.Node Waiting(Presses presses, string state) =>
        presses.WaitingButton("k", "k:go", () => Layout.Builder.Text("idle", 12f, default), pressed => Layout.Builder.Text(pressed ? "working" : "dimmed", 12f, default), state);

    /// <summary>A press whose outcome is a new state of the row keeps its working words while the row still reads the state of the press: never done, until the row differs.</summary>
    [Fact]
    public async Task ATakenPressWaitsForTheRowToDifferAndNeverShowsDone()
    {
        var clock = new FakeClock();
        var presses = new Presses { Time = clock };
        Said(Waiting(presses, "a")).ShouldBe("idle");
        await presses.PressAsync("k", "k:go", _ => Task.FromResult<string?>(null), Ct, stateAtPress: "a");

        Said(Waiting(presses, "a")).ShouldBe("working");
        presses.WaitingOf("k").ShouldBe("k:go");
        clock.Advance(presses.DoneFor + TimeSpan.FromSeconds(1));
        Said(Waiting(presses, "a")).ShouldBe("working");
        clock.Advance(presses.TakenFor - presses.DoneFor - TimeSpan.FromSeconds(2));
        Said(Waiting(presses, "a")).ShouldBe("working");

        // The row differs: the idle button of the new state, and the taken mark is gone.
        Said(Waiting(presses, "b")).ShouldBe("idle");
        presses.IsTaken("k").ShouldBeFalse();
        presses.WaitingOf("k").ShouldBeNull();
        Said(Waiting(presses, "a")).ShouldBe("idle");
    }

    [Fact]
    public async Task ATakenWaitLapsesAfterTakenForSoALostReadLeavesNoDeadButton()
    {
        var clock = new FakeClock();
        var presses = new Presses { Time = clock };
        await presses.PressAsync("k", "k:go", _ => Task.FromResult<string?>(null), Ct, stateAtPress: "a");
        clock.Advance(presses.TakenFor - TimeSpan.FromSeconds(1));
        Said(Waiting(presses, "a")).ShouldBe("working");
        clock.Advance(TimeSpan.FromSeconds(1));
        Said(Waiting(presses, "a")).ShouldBe("idle");
    }

    /// <summary>A wait whose button was not drawn (its outcome removed it) is gone, so the same state coming back inside TakenFor finds the idle button.</summary>
    [Fact]
    public async Task AWaitWhoseButtonVanishedIsDroppedAndDoesNotCaptureALaterButton()
    {
        var clock = new FakeClock();
        var presses = new Presses { Time = clock };
        await presses.PressAsync("k", "k:go", _ => Task.FromResult<string?>(null), Ct, stateAtPress: "a");
        Said(Waiting(presses, "a")).ShouldBe("working");

        presses.KeepWaitFor("k", "k:other");
        presses.WaitingOf("k").ShouldBeNull();
        clock.Advance(TimeSpan.FromSeconds(5));
        Said(Waiting(presses, "a")).ShouldBe("idle");

        // A button of the wait that is drawn keeps it.
        await presses.PressAsync("k", "k:go", _ => Task.FromResult<string?>(null), Ct, stateAtPress: "a");
        presses.KeepWaitFor("k", "k:go");
        presses.WaitingOf("k").ShouldBe("k:go");
    }

    [Fact]
    public async Task ATakenWaitAsksForARedrawWhenTakenForEnds()
    {
        var clock = new FakeClock();
        var redraws = 0;
        var presses = new Presses { Time = clock, Changed = () => Interlocked.Increment(ref redraws) };
        await presses.PressAsync("k", "k:go", _ => Task.FromResult<string?>(null), Ct, stateAtPress: "a");
        var before = redraws;
        clock.Advance(presses.TakenFor - TimeSpan.FromSeconds(1));
        redraws.ShouldBe(before + 1, "the DoneFor lapse only");
        clock.Advance(TimeSpan.FromSeconds(1) + TimeSpan.FromMilliseconds(1));
        redraws.ShouldBe(before + 2);
        Said(Waiting(presses, "a")).ShouldBe("idle");
    }

    /// <summary>The taken lapse timer firing a little before TakenFor ends (#1778's coarse timer queue) waits out the rest, then redraws to the idle button.</summary>
    [Fact]
    public async Task ATakenLapseTimerThatFiresEarlyRedrawsOnceTheWaitHasTrulyLapsed()
    {
        var clock = new FakeClock();
        var redraws = 0;
        var presses = new Presses { Time = clock, DoneFor = TimeSpan.Zero, Changed = () => Interlocked.Increment(ref redraws) };
        await presses.PressAsync("k", "k:go", _ => Task.FromResult<string?>(null), Ct, stateAtPress: "a");
        var before = redraws;
        clock.Armed.ShouldBe(1, "the taken lapse only");

        clock.Advance(presses.TakenFor - TimeSpan.FromMilliseconds(5));
        clock.FireNextEarly();
        redraws.ShouldBe(before, "fired early: the wait still holds, so no redraw yet");
        Said(Waiting(presses, "a")).ShouldBe("working");
        clock.Armed.ShouldBe(1, "re-armed for the rest");

        clock.Advance(TimeSpan.FromMilliseconds(5));
        redraws.ShouldBe(before + 1);
        Said(Waiting(presses, "a")).ShouldBe("idle");
        clock.Armed.ShouldBe(0);
    }

    [Fact]
    public async Task ARefusedPressOfAWaitingButtonIsMarkedRefusedAndWaitsForNothing()
    {
        var presses = new Presses { Time = new FakeClock() };
        await presses.PressAsync("k", "k:go", _ => Task.FromResult<string?>("not yours"), Ct, stateAtPress: "a");
        Said(Waiting(presses, "a")).ShouldBe("refused");
        presses.WaitingOf("k").ShouldBeNull();
        presses.RefusedOf("k").ShouldBe("not yours");
    }

    /// <summary>The timer queue ticks coarsely against the timestamp (#1778): a lapse timer firing early waits out the rest, then redraws.</summary>
    [Fact]
    public async Task ALapseTimerThatFiresEarlyRedrawsOnceTheWindowHasTrulyLapsed()
    {
        var clock = new FakeClock();
        var redraws = 0;
        var presses = new Presses { Time = clock, DoneFor = TimeSpan.FromMilliseconds(100), Changed = () => Interlocked.Increment(ref redraws) };
        await presses.PressAsync("k", "k:go", _ => Task.FromResult<string?>(null), Ct);
        redraws.ShouldBe(2);

        clock.Advance(presses.DoneFor - TimeSpan.FromMilliseconds(5));
        clock.FireNextEarly();
        redraws.ShouldBe(2);
        presses.DoneLine("k", 11f).ShouldNotBeNull();
        clock.Armed.ShouldBe(1);

        clock.Advance(TimeSpan.FromMilliseconds(5));
        redraws.ShouldBe(3);
        presses.DoneLine("k", 11f).ShouldBeNull();
    }
}
