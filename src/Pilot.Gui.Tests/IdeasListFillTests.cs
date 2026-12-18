using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using Pilot.Ui;
using SharpAstro.Png;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// The Ideas List view's first frame builds what each pane can reach, and fills the rest a batch a frame (#1428), on IdeasFrameCostTests.DeSized() at
/// 1400x900 DPI 1 and 500x900 DPI 1.5. Counted (rows built, frames asked for), never timed.
/// </summary>
public sealed class IdeasListFillTests
{
    public static TheoryData<int, float> Sizes => new() { { 1400, 1f }, { 500, 1.5f } };

    private const int Height = 900;

    private sealed class Page : IDisposable
    {
        private readonly RgbaImageRenderer _renderer;
        private readonly RectF32 _area;
        private readonly SessionsScreen _sessions = new([], "test", PageData.Now);

        public Page(int width, float dpi)
        {
            Width = width;
            Dpi = dpi;
            _renderer = new RgbaImageRenderer((uint)width, Height);
            _area = new RectF32(0, 0, width, Height);
            Chrome = new PilotChrome<RgbaImage>(_renderer, new SessionsView<RgbaImage>(_renderer)) { FontPath = SessionsCapture.FontPath, DpiScale = dpi };
            Chrome.Ideas.Changed = () => Asks++;
            Chrome.Show(PilotPage.Ideas);
        }

        public int Width { get; }

        public float Dpi { get; }

        public PilotChrome<RgbaImage> Chrome { get; }

        public IdeasView<RgbaImage> View => Chrome.Ideas;

        /// <summary>How many times the view asked for a frame since the page was made.</summary>
        public int Asks { get; private set; }

        /// <summary>One painted frame: the rows it built.</summary>
        public int Frame(IdeasScreen screen)
        {
            var before = View.RowBuilds;
            Chrome.Render(_sessions, null, null, null, null, null, null, _area, null, screen);
            return View.RowBuilds - before;
        }

        public int Settle(IdeasScreen screen)
        {
            var frames = 0;
            while (frames < 300)
            {
                Frame(screen);
                frames++;
                if (!View.FillPending)
                {
                    break;
                }
            }
            return frames;
        }

        /// <summary>The page's pixels over the upper pane, less the scrollbar's column: what a fill must not move.</summary>
        public byte[] UpperPane()
        {
            var pixels = _renderer.Surface.Pixels;
            var keep = (Width - (int)(24 * Dpi)) * 4;
            var rows = (int)(Height * 0.4f);
            var copy = new byte[keep * rows];
            for (var y = 0; y < rows; y++)
            {
                Array.Copy(pixels, y * Width * 4, copy, y * keep, keep);
            }
            return copy;
        }

        public string Spoken(IdeasScreen screen)
        {
            View.SplitExtent = 40000f;
            var arranged = Layout.Engine.Arrange(View.Tree(screen), new Rect<float>(0, 0, Width, 60000), new PixelMeasureContext<RgbaImage>(_renderer, SessionsCapture.FontPath, Dpi));
            return string.Concat(arranged.Select(a => a.Node).OfType<Layout.Node.Leaf>().Select(l => l.Content).OfType<Layout.Content.Text>().Select(t => t.Value));
        }

        public void WritePng(string path) => File.WriteAllBytes(path, PngWriter.Encode(_renderer.Surface.Pixels, Width, Height));

        public void Dispose() => _renderer.Dispose();
    }

    [Theory]
    [MemberData(nameof(Sizes))]
    public void AFreshPagesFirstFrameBuildsOnlyWhatIsInReach(int width, float dpi)
    {
        var screen = IdeasFrameCostTests.DeSized();
        using var whole = new Page(width, dpi);
        whole.Settle(screen);
        using var page = new Page(width, dpi);
        var first = page.Frame(screen);
        var total = whole.View.RowBuilds;
        first.ShouldBeGreaterThan(0);
        first.ShouldBeLessThan(total / 3, $"the first frame built {first} of {total} rows");
        page.View.FillPending.ShouldBeTrue();
    }

    [Theory]
    [MemberData(nameof(Sizes))]
    public void FollowingFramesAddABatchAndAskOneMoreUntilEveryRowIsBuilt(int width, float dpi)
    {
        var screen = IdeasFrameCostTests.DeSized();
        using var page = new Page(width, dpi);
        page.Frame(screen);
        var frames = 0;
        while (page.View.FillPending)
        {
            var (upper, lower, asks) = (page.View.UpperBuilt, page.View.LowerBuilt, page.Asks);
            page.Frame(screen);
            frames++;
            (page.View.UpperBuilt - upper).ShouldBeLessThanOrEqualTo(60);
            (page.View.LowerBuilt - lower).ShouldBeLessThanOrEqualTo(60);
            (page.View.UpperBuilt + page.View.LowerBuilt).ShouldBeGreaterThan(upper + lower, "a fill frame adds nodes");
            (page.Asks - asks).ShouldBe(page.View.FillPending ? 1 : 0, "one more frame is asked while nodes are left, and none after the last");
            frames.ShouldBeLessThan(300);
        }
        frames.ShouldBeGreaterThan(1);
        var asked = page.Asks;
        page.Frame(screen).ShouldBe(0);
        page.Frame(screen).ShouldBe(0);
        page.Asks.ShouldBe(asked, "a filled page asks for no frame");
    }

    [Theory]
    [MemberData(nameof(Sizes))]
    public void TheRowsOnScreenKeepTheirPlaceInEveryFillFrame(int width, float dpi)
    {
        var screen = IdeasFrameCostTests.DeSized();
        using var page = new Page(width, dpi);
        page.Frame(screen);
        var shown = page.UpperPane();
        var fills = 0;
        while (page.View.FillPending && fills < 300)
        {
            page.Frame(screen);
            fills++;
            page.UpperPane().ShouldBe(shown, $"fill frame {fills} moved something in view");
        }
        fills.ShouldBeGreaterThan(0);
    }

    [Theory]
    [MemberData(nameof(Sizes))]
    public void AFrameScrolledToTheEndOfAPaneBuildsDownToIt(int width, float dpi)
    {
        var screen = IdeasFrameCostTests.DeSized();
        using var whole = new Page(width, dpi);
        whole.Settle(screen);
        using var page = new Page(width, dpi);
        page.Frame(screen);
        page.View.UpperBuilt.ShouldBeLessThan(whole.View.UpperBuilt);
        // The first frame only guesses how tall a row is, so the end of the pane it laid out is an estimate: the jump goes to that end, and the frame
        // builds every node down to the window there (nothing but built rows in view), then the fill goes on to the real end.
        var builtBefore = page.View.UpperBuilt;
        page.View.UpperScroll.AtomOffset = int.MaxValue;
        var jumpedTo = page.View.UpperScroll.Offset;
        page.Frame(screen);
        var window = jumpedTo + page.View.UpperScroll.Viewport.Height;
        (page.View.UpperBuiltExtent * dpi).ShouldBeGreaterThanOrEqualTo(window - 2f, "the rows in view at the end of the pane are built, not the spacer");
        page.View.UpperBuilt.ShouldBeGreaterThan(builtBefore);
        page.Settle(screen);
        page.View.UpperBuilt.ShouldBe(whole.View.UpperBuilt);
        page.View.UpperScroll.Offset.ShouldBeGreaterThanOrEqualTo(jumpedTo, "the fill below a window does not move it");

        var lowerBefore = page.View.LowerBuilt;
        using var other = new Page(width, dpi);
        other.Frame(screen);
        var lowerFirst = other.View.LowerBuilt;
        other.View.LowerScroll.AtomOffset = int.MaxValue;
        var lowerJump = other.View.LowerScroll.Offset;
        other.Frame(screen);
        // A jump into the spacer counts the nodes to build by the shortest a node can be, so the very frame after it builds down to the window (R1.2).
        (other.View.LowerBuiltExtent * dpi).ShouldBeGreaterThanOrEqualTo(other.View.LowerScroll.Offset + other.View.LowerScroll.Viewport.Height - 2f, "the frame right after the jump shows built rows, not the spacer");
        // An estimate taller than the rows turn out to be: the layout clamps the offset to the real end, so the window is read from where it stayed.
        lowerJump.ShouldBeGreaterThan(0f);
        (other.View.LowerBuiltExtent * dpi).ShouldBeGreaterThanOrEqualTo(other.View.LowerScroll.Offset + other.View.LowerScroll.Viewport.Height - 2f, "the lower pane's window at its end is built");
        other.View.LowerBuilt.ShouldBeGreaterThanOrEqualTo(lowerFirst);
        other.Settle(screen);
        other.View.LowerBuilt.ShouldBe(whole.View.LowerBuilt);
        lowerBefore.ShouldBe(whole.View.LowerBuilt);
    }

    [Theory]
    [MemberData(nameof(Sizes))]
    public void TheNightSwitchWhileScrolledDownLeavesTheRowsWhereTheyWere(int width, float dpi)
    {
        var screen = IdeasFrameCostTests.DeSized();
        using var page = new Page(width, dpi);
        page.Settle(screen);
        page.View.UpperScroll.AtomOffset = (int)(600 * dpi);
        page.Frame(screen);
        var (offset, upper, lower) = (page.View.UpperScroll.Offset, page.View.UpperBuilt, page.View.LowerBuilt);
        offset.ShouldBeGreaterThan(0f);
        page.Chrome.Night.On = true;
        page.Settle(screen);
        page.View.UpperScroll.Offset.ShouldBe(offset);
        page.View.UpperBuilt.ShouldBe(upper);
        page.View.LowerBuilt.ShouldBe(lower);
        page.View.FillPending.ShouldBeFalse();
    }

    [Theory]
    [MemberData(nameof(Sizes))]
    public void TheNightSwitchDuringAFillShowsTheNightRowsWhereTheyAre(int width, float dpi)
    {
        var screen = IdeasFrameCostTests.DeSized();
        using var page = new Page(width, dpi);
        page.Frame(screen);
        page.Frame(screen);
        page.View.FillPending.ShouldBeTrue("the switch is made while the page is still filling");
        page.View.UpperScroll.AtomOffset = (int)(300 * dpi);
        page.Frame(screen);
        var offset = page.View.UpperScroll.Offset;
        page.Chrome.Night.On = true;
        var frames = 0;
        do
        {
            page.Frame(screen);
            frames++;
            (page.View.UpperBuiltExtent * dpi).ShouldBeGreaterThanOrEqualTo(page.View.UpperScroll.Offset + page.View.UpperScroll.Viewport.Height - 2f, $"frame {frames} after the switch shows the spacer");
        }
        while (page.View.FillPending && frames < 300);
        page.View.UpperScroll.Offset.ShouldBe(offset);
        page.View.FillPending.ShouldBeFalse();

        // What it shows is what a page that was night from its first frame shows at the same place.
        using var reference = new Page(width, dpi);
        reference.Chrome.Night.On = true;
        reference.Settle(screen);
        reference.View.UpperScroll.AtomOffset = (int)(300 * dpi);
        reference.Frame(screen);
        reference.View.UpperScroll.Offset.ShouldBe(offset);
        reference.UpperPane().ShouldBe(page.UpperPane(), "the night rows are the same ones");
    }

    [Theory]
    [MemberData(nameof(Sizes))]
    public void ANightSwitchBuildsDownToTheReachPlusABatchAndFillsTheRest(int width, float dpi)
    {
        var screen = IdeasFrameCostTests.DeSized();
        using var page = new Page(width, dpi);
        page.Settle(screen);
        var total = page.View.RowBuilds;
        page.Chrome.Night.On = true;
        var built = page.Frame(screen);
        built.ShouldBeGreaterThan(0);
        built.ShouldBeLessThan(total / 2, $"the frame after the switch rebuilt {built} of {total} rows");
        page.View.FillPending.ShouldBeTrue();
        page.Settle(screen);
        page.View.FillPending.ShouldBeFalse();
    }

    [Theory]
    [MemberData(nameof(Sizes))]
    public void ComingBackToTheListFromAnotherViewBuildsAFirstFrameNotEveryRow(int width, float dpi)
    {
        var screen = IdeasFrameCostTests.DeSized();
        using var page = new Page(width, dpi);
        page.Settle(screen);
        var total = page.View.RowBuilds;
        foreach (var mode in new[] { IdeasViewMode.Tree, IdeasViewMode.Canvas })
        {
            page.View.ViewMode = mode;
            page.Frame(screen);
            page.View.ViewMode = IdeasViewMode.List;
            var before = page.View.RowBuilds;
            page.Frame(screen);
            var built = page.View.RowBuilds - before;
            built.ShouldBeGreaterThan(0);
            built.ShouldBeLessThan(total / 2, $"back from {mode}, the first List frame built {built} of {total} rows");
            page.View.FillPending.ShouldBeTrue();
            page.Settle(screen);
        }
    }

    [Theory]
    [MemberData(nameof(Sizes))]
    public void TheTreeTheTerminalAndTheTestsArrangeStillHoldsEveryRow(int width, float dpi)
    {
        var screen = IdeasFrameCostTests.DeSized();
        using var page = new Page(width, dpi);
        page.Frame(screen);
        page.View.FillPending.ShouldBeTrue();
        // A scrolled stack arranges only what is in its reach, so the text of the arranged tree cannot show every row: count the builds of Tree() instead.
        using var whole = new Page(width, dpi);
        whole.Settle(screen);
        var before = page.View.RowBuilds;
        page.View.Tree(screen);
        (page.View.RowBuilds - before).ShouldBeGreaterThan(0);
        page.View.RowBuilds.ShouldBe(whole.View.RowBuilds, "Tree() builds every row the filled page holds");
        page.View.FillPending.ShouldBeFalse();
    }

    /// <summary>Captures of the first frame and the filled page, day and night, at both sizes: written when PILOT_TEST_CAPTURE (its folder) or PILOT_JOB_ARTIFACTS is set.</summary>
    [Fact]
    public void CapturesOfTheFirstFrameAndTheFilledPage()
    {
        var dir = Environment.GetEnvironmentVariable("PILOT_TEST_CAPTURE") is { Length: > 0 } capture ? Path.GetDirectoryName(capture) ?? "."
            : Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS") is { Length: > 0 } artifacts ? artifacts
            : null;
        if (dir is null)
        {
            return;
        }
        var screen = IdeasFrameCostTests.DeSized();
        foreach (var (width, dpi) in new[] { (1400, 1f), (500, 1.5f) })
        {
            foreach (var night in new[] { false, true })
            {
                using var page = new Page(width, dpi);
                page.Chrome.Night.On = night;
                var tag = $"ideas-fill-{width}-{(night ? "night" : "day")}";
                page.Frame(screen);
                page.WritePng(Path.Combine(dir, tag + "-first.png"));
                page.Settle(screen);
                page.WritePng(Path.Combine(dir, tag + "-filled.png"));
            }
        }
    }
}
