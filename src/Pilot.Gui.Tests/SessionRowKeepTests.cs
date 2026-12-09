using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using Pilot.Ui;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// The Sessions page keeps each row's node across frames (DIR.Lib KeptRows), so a frame costs what its changed rows cost. Proved by the
/// keep's build count, never the clock, and by what the next frame draws.
/// </summary>
public sealed class SessionRowKeepTests
{
    private sealed class Page : IDisposable
    {
        private readonly RgbaImageRenderer _renderer;
        private readonly RectF32 _area;
        private readonly float _dpi;

        /// <summary>The page sizes FeedHistoryTests times the same page at.</summary>
        private static int Height(int width) => width >= 1600 ? 900 : 700;

        public Page(int width, float dpi)
        {
            _dpi = dpi;
            _renderer = new RgbaImageRenderer((uint)width, (uint)Height(width));
            Chrome = new PilotChrome<RgbaImage>(_renderer, new SessionsView<RgbaImage>(_renderer)) { FontPath = SessionsCapture.FontPath, DpiScale = dpi };
            Chrome.Play.ShowEverything();
            Chrome.Show(PilotPage.Sessions);
            _area = new RectF32(0, 0, width, Height(width));
        }

        public PilotChrome<RgbaImage> Chrome { get; }

        public SessionsView<RgbaImage> View => Chrome.Sessions;

        /// <summary>Renders a frame and says how many rows it built.</summary>
        public int Frame(SessionsScreen screen)
        {
            var before = View.RowBuilds;
            Chrome.Render(screen, _area);
            return View.RowBuilds - before;
        }

        /// <summary>Every text the page draws, and the actions of its painted buttons.</summary>
        public (List<string> Texts, List<string> Buttons) Drawn(SessionsScreen screen)
        {
            var bounds = Chrome.PageBounds.ShouldNotBeNull();
            var ctx = new PixelMeasureContext<RgbaImage>(_renderer, SessionsCapture.FontPath, _dpi);
            var arranged = Layout.Engine.Arrange(View.Tree(screen), new Rect<float>(bounds.X, bounds.Y, bounds.Width, bounds.Height), ctx);
            var texts = arranged.Select(a => a.Node).OfType<Layout.Node.Leaf>().Select(l => l.Content).OfType<Layout.Content.Text>().Select(t => t.Value).ToList();
            Chrome.Render(screen, _area);
            var regions = new List<ClickableRegion>();
            View.CollectPaintedRegions(regions);
            return (texts, [.. regions.Select(r => r.Result).OfType<HitResult.ButtonHit>().Select(b => b.Action)]);
        }

        /// <summary>
        /// The split of a warm repeat frame in ms: the tree, an arrange of it, and a whole frame. The measure context is built over the page's own
        /// renderer (as <see cref="Drawn"/> does), because the measure memo is keyed by the renderer: a second renderer would run both cold.
        /// </summary>
        public (double Build, double Arrange, double Render) Split(SessionsScreen screen)
        {
            var bounds = Chrome.PageBounds.ShouldNotBeNull();
            var ctx = new PixelMeasureContext<RgbaImage>(_renderer, SessionsCapture.FontPath, _dpi);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var tree = View.Tree(screen);
            var build = watch.Elapsed.TotalMilliseconds;
            watch.Restart();
            Layout.Engine.Arrange(tree, new Rect<float>(bounds.X, bounds.Y, bounds.Width, bounds.Height), ctx);
            var arrange = watch.Elapsed.TotalMilliseconds;
            watch.Restart();
            Chrome.Render(screen, _area);
            return (build, arrange, watch.Elapsed.TotalMilliseconds);
        }

        /// <summary>The page as painted, hashed: what a frame draws, for a test that a change reached the pixels and not only a count.</summary>
        public string Painted(SessionsScreen screen)
        {
            Chrome.Render(screen, _area);
            return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(_renderer.Surface.Pixels));
        }

        /// <summary>Presses on the first column divider and moves <paramref name="by"/> to the right, as the window's router does: the real drag.</summary>
        public void DragFirstDivider(SessionsScreen screen, float by)
        {
            Chrome.Render(screen, _area);
            var regions = new List<ClickableRegion>();
            View.CollectPaintedRegions(regions);
            var divider = regions.First(r => r.Result is HitResult.ButtonHit b && b.Action.StartsWith("sessions:table:divider:", StringComparison.Ordinal));
            var x = divider.X + (divider.Width / 2f);
            var y = divider.Y + (divider.Height / 2f);
            var router = new InputRouter(View.Ui, new BackgroundTaskTracker(), () => { }) { Widgets = () => [View] };
            router.Handle(new InputEvent.MouseDown(x, y));
            router.Handle(new InputEvent.MouseMove(x + (by / 2f), y));
            router.Handle(new InputEvent.MouseMove(x + by, y));
            router.Handle(new InputEvent.MouseUp(x + by, y));
        }

        public void Dispose() => _renderer.Dispose();
    }

    private static SessionsScreen Screen(int count)
    {
        var lines = Enumerable.Range(0, count).Select(i => SessionLine.From(Live.Row($"e{i}", $"finished session {i} with a name of some length", SessionState.Ended), Live.At));
        return new SessionsScreen([.. lines], "live from the node", Live.At);
    }

    /// <summary>The Everything page FeedHistoryTests times: 30 live sessions over 3330 ended ones.</summary>
    private static SessionsScreen EverythingScreen()
    {
        var live = Enumerable.Range(0, 30).Select(i => SessionLine.From(Live.Row($"l{i}", $"working session {i} with a name of some length", i % 3 == 0 ? SessionState.Working : SessionState.Idle), Live.At));
        var ended = Enumerable.Range(0, 3330).Select(i => SessionLine.From(Live.Row($"e{i}", $"finished session {i} from long ago with a name of some length", SessionState.Ended), Live.At));
        return new SessionsScreen([.. live, .. ended], "live from the node", Live.At);
    }

    [Theory]
    [InlineData(1600, 1f)]
    [InlineData(700, 1.5f)]
    public void ARepeatFrameBuildsNoRowAndAChangedSessionBuildsItsOwn(int width, float dpi)
    {
        using var page = new Page(width, dpi);
        var screen = EverythingScreen();
        page.Frame(screen).ShouldBe(3360, "the first frame builds every row");
        page.Frame(screen).ShouldBe(0, "a repeat frame builds none");
        // Where a repeat frame's time goes, split as the keep-rows leg was asked to: row build (the tree), arrange, paint (a whole render, which
        // builds, arranges and paints). Printed, never asserted: the clock is not what this test proves.
        // Warmed as FeedHistoryTests warms (40 frames), then each part's best of 15, so a cold memo or a runner sharing its CPU does not read as the cost.
        for (var n = 0; n < 40; n++)
        {
            page.Frame(screen);
        }

        // The whole frame first, alone, so the tree and the arrange timed after it cannot disturb what it reuses.
        double build = double.MaxValue, arrange = double.MaxValue, render = double.MaxValue;
        for (var n = 0; n < 15; n++)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            page.Frame(screen);
            render = Math.Min(render, watch.Elapsed.TotalMilliseconds);
        }

        for (var n = 0; n < 15; n++)
        {
            var split = page.Split(screen);
            build = Math.Min(build, split.Build);
            arrange = Math.Min(arrange, split.Arrange);
        }

        TestContext.Current.TestOutputHelper?.WriteLine($"repeat frame of 3360 rows at {width} wide, best of 15 warm: row build {build:F1} ms, arrange {arrange:F1} ms, whole render {render:F1} ms");

        page.Frame(EverythingScreen()).ShouldBe(0, "the same rows read afresh are the same rows");

        var changed = Live.Row("l7", "renamed so the row reads differently", SessionState.Working);
        var edited = screen with { Lines = [.. screen.Lines.Select((l, i) => i == 7 ? SessionLine.From(changed, Live.At) : l)] };
        page.Frame(edited).ShouldBe(1);
        page.Drawn(edited).Texts.ShouldContain(t => t.Contains("renamed so the row", StringComparison.Ordinal));
        page.Frame(edited).ShouldBe(0);
    }

    [Theory]
    [InlineData(1600, 1f)]
    [InlineData(700, 1.5f)]
    public void AMoveOfTheSelectionRebuildsTheRowsItTouchesAndTheNewOneShowsArchive(int width, float dpi)
    {
        using var page = new Page(width, dpi);
        page.View.OnAction = _ => Task.FromResult<string?>(null);
        var screen = Screen(60);
        page.Frame(screen);
        page.View.Select(3);
        page.Frame(screen).ShouldBe(2, "the row left (the first, selected at the start) and the row taken");
        // The action column drops on a narrow page; the keep is proved by the counts there.
        if (width >= 1600)
        {
            page.Drawn(screen).Buttons.ShouldContain($"session:{screen.Lines[3].Key}:archive");
        }

        page.View.Select(4);
        page.Frame(screen).ShouldBe(2, "the row left and the row taken");
        if (width >= 1600)
        {
            var drawn = page.Drawn(screen).Buttons;
            drawn.ShouldContain($"session:{screen.Lines[4].Key}:archive");
            drawn.ShouldNotContain($"session:{screen.Lines[3].Key}:archive");
        }
    }

    [Theory]
    [InlineData(1600, 1f)]
    [InlineData(700, 1.5f)]
    public async Task AnArchivePressRebuildsOnlyItsRowAndItsWorkingLabelIsDrawn(int width, float dpi)
    {
        using var page = new Page(width, dpi);
        var release = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        page.View.OnAction = _ => release.Task;
        var screen = Screen(60);
        page.Frame(screen);
        page.View.Select(2);
        page.Frame(screen);
        var key = screen.Lines[2].Key;

        var press = page.View.Run(key, $"session:{key}:archive", "archive", new FlightAction("archive", Verbs.Archive, Verbs.SessionTarget(screen.Lines[2].Row.Id), []));
        page.Frame(screen).ShouldBe(1);
        if (width >= 1600)
        {
            var working = page.Drawn(screen);
            working.Texts.ShouldContain("Archive …");
            working.Buttons.ShouldNotContain($"session:{key}:archive");
        }

        release.SetResult(null);
        await press;
        page.Frame(screen).ShouldBe(1, "the row drops its working label");
        page.Frame(screen).ShouldBe(0);
    }

    [Theory]
    [InlineData(1600, 1f)]
    [InlineData(700, 1.5f)]
    public void ANightSwitchADraggedColumnAndASubagentToggleEachRebuildWhatTheyChange(int width, float dpi)
    {
        using var page = new Page(width, dpi);
        var withAgents = Live.Row("e1", "has subagents", SessionState.Ended) with { Subagents = [new SubagentRow { Id = "a1", Type = "Explore", Description = "look", Working = true }] };
        var lines = Enumerable.Range(0, 40).Select(i => SessionLine.From(i == 1 ? withAgents : Live.Row($"e{i}", $"finished session {i}", SessionState.Ended), Live.At)).ToList();
        var screen = new SessionsScreen(lines, "live from the node", Live.At);
        page.Frame(screen);

        var day = page.Painted(screen);
        page.Chrome.Night.On = true;
        page.Frame(screen).ShouldBe(40, "a night switch recolours every row");
        var night = page.Painted(screen);
        night.ShouldNotBe(day, "and the next frame draws it in night colours");
        page.Frame(screen).ShouldBe(0);
        page.Chrome.Night.On = false;
        page.Frame(screen).ShouldBe(40);
        page.Painted(screen).ShouldBe(day, "back to day, the page draws as it did");

        // A real drag on the first divider, not a restore: the widths are what the router left in Table.Saved.
        var beforeDrag = page.Painted(screen);
        page.DragFirstDivider(screen, 40f);
        page.View.Table.Saved.ShouldNotBeEmpty("the drag saved the widths");
        page.Frame(screen).ShouldBe(40, "a dragged column width is read by every row's layout");
        page.Painted(screen).ShouldNotBe(beforeDrag, "and the next frame draws the new widths");
        page.Frame(screen).ShouldBe(0);
        var widths = new Dictionary<string, float>(page.View.Table.Saved);
        widths[widths.Keys.First()] += 30f;
        page.View.Table.Restore(widths);
        page.Frame(screen).ShouldBe(40, "and so is a restored width");
        page.Frame(screen).ShouldBe(0);

        page.Drawn(screen).Texts.ShouldNotContain(t => t.Contains("Explore", StringComparison.Ordinal));
        page.View.ToggleSubagents(lines[1].Key);
        page.Frame(screen).ShouldBe(1, "only the session whose subagents opened");
        page.Drawn(screen).Texts.ShouldContain(t => t.Contains("Explore", StringComparison.Ordinal));
    }
}
