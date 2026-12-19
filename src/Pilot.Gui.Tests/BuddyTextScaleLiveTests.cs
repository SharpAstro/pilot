using DIR.Lib;
using Pilot.Buddy;
using Pilot.Ui;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// #1746: a Windows Text size change made while the cat runs is followed without a restart. The compare-and-refit (<see cref="BuddyTextFollow"/>) and the stage's
/// resize run on a fake surface with a fake factor and display, as <see cref="BuddyReturnOrderTests"/> does (no SDL, no GPU, no real time). The live
/// WM_SETTINGCHANGE path and the real window resize are the controller's to see on the desktop.
/// </summary>
public sealed class BuddyTextScaleLiveTests
{
    private static string Font => SessionsCapture.FontPath;

    private static readonly float LargestCat = BuddySettings.SizeScales.Max();

    private sealed class Clock : TimeProvider
    {
        private readonly DateTimeOffset _now = new(2026, 12, 19, 9, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;
    }

    /// <summary>Records each call in order with the window's size at that moment; a resize makes the window the design size at scale 1.</summary>
    private sealed class FakeSurface(int width, int height) : IBuddySurface
    {
        public int Width { get; private set; } = width;

        public int Height { get; private set; } = height;

        public List<string> Calls { get; } = [];

        /// <summary>Each frame presented with the window's size when it was (null frame is the empty one).</summary>
        public List<(BuddyFrame? Frame, int Width, int Height)> Frames { get; } = [];

        /// <summary>Each shape set with the size of the window when it was set, and the size of the mask.</summary>
        public List<(int WindowWidth, int WindowHeight, int MaskPixels)> Shapes { get; } = [];

        public int Resizes { get; private set; }

        public bool AtlasDirty => false;

        public void SetPosition(int x, int y) => Calls.Add($"SetPosition({x},{y})");

        public bool SetShape(RgbaImage mask)
        {
            Calls.Add("SetShape");
            Shapes.Add((Width, Height, mask.Pixels.Length));
            return true;
        }

        public void SetClickThrough(bool through) => Calls.Add($"SetClickThrough({through})");

        public void Present(BuddyFrame? frame)
        {
            Calls.Add(frame is null ? "Present(empty)" : $"Present(text {frame.TextScale:0.##})");
            Frames.Add((frame, Width, Height));
        }

        public BuddyWindowMetrics Resize(float designWidth, float designHeight)
        {
            Resizes++;
            Width = (int)MathF.Ceiling(designWidth);
            Height = (int)MathF.Ceiling(designHeight);
            Calls.Add($"Resize({Width}x{Height})");
            return new BuddyWindowMetrics(Width, Height, Width, Height, 1f);
        }
    }

    /// <summary>The host's refit wiring without SDL: a fake factor and display feed the follow, an answer resizes the stage, then the turn draws.</summary>
    private sealed class Rig
    {
        public Rig(float factor, int displayHeight)
        {
            Factor = factor;
            DisplayHeight = displayHeight;
            var settings = new BuddySettings();
            var model = new BuddyModel(new Clock());
            var palette = BuddyTheme.PaletteFor(new BuddyTheme.Reading(false, null, null));
            var policy = new BuddyFramePolicy(model, () => 0, () => string.Empty, () => null, new Clock());
            var first = BuddyTextScale.Fit(Font, factor, Area(), 1f, LargestCat);
            Follow = new BuddyTextFollow(Font, LargestCat, first.Scale);
            var (w, h) = BuddyWindowSize.Measure(Font, LargestCat, first.Scale);
            Surface = new FakeSurface((int)MathF.Ceiling(w), (int)MathF.Ceiling(h));
            var cs = settings.SizeScale;
            var cat = new BuddyPlacement.CatBox((int)MathF.Round((GrumpCat.Width + 4) * cs), (int)MathF.Round((GrumpCat.CushionY + GrumpCat.CushionHeight) * cs), (int)MathF.Round(BuddyScene.Margin));
            Stage = new BuddyStage(Surface, model, policy, () => settings, () => palette, () => [Area()], () => cat, () => null, _ => { },
                Font, Surface.Width, Surface.Height, Surface.Width, Surface.Height, 1f, textScale: first.Scale);
            Stage.Place();
            Stage.Turn();
        }

        public float Factor { get; set; }

        public int DisplayHeight { get; set; }

        public FakeSurface Surface { get; }

        public BuddyStage Stage { get; }

        public BuddyTextFollow Follow { get; }

        public List<string> Log { get; } = [];

        private DisplayArea Area() => new("D", 0, 0, 2560, DisplayHeight);

        /// <summary>One desktop change or display event: refit, resize on an answer, then the turn that draws.</summary>
        public void DesktopChanged()
        {
            if (Follow.Refit(Factor, Area(), 1f) is { } refit)
            {
                Stage.Resize(refit.DesignWidth, refit.DesignHeight, refit.Fit.Scale);
                Log.Add(refit.Line());
            }
            Stage.Turn();
        }
    }

    [Fact]
    public void OneToTwoAndAQuarterResizesOnceAndTheNextFrameIsDrawnAtTheNewScaleInTheNewSize()
    {
        var rig = new Rig(1f, 2160);
        var (oldW, oldH) = (rig.Surface.Width, rig.Surface.Height);
        rig.Surface.Calls.Clear();
        rig.Surface.Frames.Clear();
        rig.Surface.Shapes.Clear();

        rig.Factor = 2.25f;
        rig.DesktopChanged();

        rig.Surface.Resizes.ShouldBe(1);
        var (newW, newH) = BuddyWindowSize.Measure(Font, LargestCat, 2.25f);
        rig.Surface.Width.ShouldBe((int)MathF.Ceiling(newW));
        rig.Surface.Height.ShouldBe((int)MathF.Ceiling(newH));
        rig.Surface.Height.ShouldBeGreaterThan(oldH);
        rig.Surface.Width.ShouldBeGreaterThan(oldW);
        var calls = rig.Surface.Calls;
        calls.IndexOf("Present(empty)").ShouldBeLessThan(calls.FindIndex(c => c.StartsWith("Resize", StringComparison.Ordinal)), "an empty frame is presented before the resize: " + string.Join(", ", calls));
        calls.FindIndex(c => c.StartsWith("Resize", StringComparison.Ordinal)).ShouldBeLessThan(calls.FindIndex(c => c.StartsWith("Present(text", StringComparison.Ordinal)), string.Join(", ", calls));
        // The frame after the resize is at the new card scale, drawn in the new size.
        var drawn = rig.Surface.Frames.Last(f => f.Frame is not null);
        drawn.Frame.ShouldNotBeNull().TextScale.ShouldBe(2.25f);
        (drawn.Width, drawn.Height).ShouldBe((rig.Surface.Width, rig.Surface.Height));
        drawn.Frame.Changed.ShouldBeNull("the first frame at a new size is a full one");
        // The shape is never set from an old-size frame: every shape set after the change was cut for the new window.
        rig.Surface.Shapes.ShouldNotBeEmpty();
        rig.Surface.Shapes.ShouldAllBe(s => s.WindowWidth == rig.Surface.Width && s.WindowHeight == rig.Surface.Height && s.MaskPixels == rig.Surface.Width * rig.Surface.Height * 4);
        var firstShape = calls.IndexOf("SetShape");
        firstShape.ShouldBeGreaterThan(calls.FindIndex(c => c.StartsWith("Resize", StringComparison.Ordinal)));
        rig.Log.Count.ShouldBe(1);
        rig.Log[0].ShouldContain("2.25");
    }

    [Fact]
    public void NothingIsPresentedBetweenTheResizeAndTheFrameAtTheNewScaleButTheEmptyOne()
    {
        var rig = new Rig(1f, 2160);
        rig.Surface.Frames.Clear();
        rig.Factor = 2.25f;
        rig.DesktopChanged();

        // Every frame presented after the change is the empty one or one at the new scale: none is an old-size or old-scale frame.
        rig.Surface.Frames.ShouldAllBe(f => f.Frame == null || f.Frame.TextScale == 2.25f);
        rig.Surface.Frames.Where(f => f.Frame is null).ShouldAllBe(f => f.Width < rig.Surface.Width, "the empty frame is the one before the resize");
    }

    [Fact]
    public void TheSameFactorAgainNeitherResizesNorDraws()
    {
        var rig = new Rig(2.25f, 2160);
        rig.Surface.Calls.Clear();

        rig.DesktopChanged();
        rig.DesktopChanged();

        rig.Surface.Resizes.ShouldBe(0);
        rig.Surface.Calls.ShouldBeEmpty("no resize, no frame, no shape: " + string.Join(", ", rig.Surface.Calls));
        rig.Log.ShouldBeEmpty();
    }

    [Fact]
    public void ANewFactorWhoseFittedScaleIsUnchangedDoesNotResize()
    {
        // A display too short for any scale above 1: 2.25 and 1.5 are both drawn at 1, so a change between them changes nothing on screen.
        var rig = new Rig(2.25f, 680);
        rig.Follow.Drawn.ShouldBe(1f);
        rig.Surface.Calls.Clear();

        rig.Factor = 1.5f;
        rig.DesktopChanged();

        rig.Surface.Resizes.ShouldBe(0);
        rig.Surface.Calls.ShouldBeEmpty(string.Join(", ", rig.Surface.Calls));
        rig.Log.ShouldBeEmpty();
    }

    [Fact]
    public void TwoAndAQuarterBackToOneShrinksTheWindow()
    {
        var rig = new Rig(2.25f, 2160);
        var tall = rig.Surface.Height;
        rig.Surface.Calls.Clear();
        rig.Surface.Frames.Clear();

        rig.Factor = 1f;
        rig.DesktopChanged();

        rig.Surface.Resizes.ShouldBe(1);
        rig.Surface.Height.ShouldBeLessThan(tall);
        rig.Surface.Frames.Last(f => f.Frame is not null).Frame.ShouldNotBeNull().TextScale.ShouldBe(1f);
        rig.Log.Count.ShouldBe(1);
    }

    [Fact]
    public void ADisplayWithLessRoomRefitsTheSameFactorAndALaterRoomRestoresIt()
    {
        // The cat's display changed (an event feeds the same refit): the room the fit uses is the new display's.
        var rig = new Rig(2.25f, 2160);
        rig.Follow.Drawn.ShouldBe(2.25f);

        rig.DisplayHeight = 1040;
        rig.DesktopChanged();
        rig.Surface.Resizes.ShouldBe(1);
        rig.Follow.Drawn.ShouldBeLessThan(2.25f);
        rig.Log.Last().ShouldContain("cut to fit");
        BuddyWindowSize.Measure(Font, LargestCat, rig.Follow.Drawn).Height.ShouldBeLessThanOrEqualTo(1040);

        rig.DisplayHeight = 2160;
        rig.DesktopChanged();
        rig.Surface.Resizes.ShouldBe(2);
        rig.Follow.Drawn.ShouldBe(2.25f);
    }

    [Fact]
    public void ANoDisplayKeepsTheFactor()
    {
        var follow = new BuddyTextFollow(Font, LargestCat, 1f);
        follow.Refit(2f, null, 1f).ShouldNotBeNull().Fit.Scale.ShouldBe(2f);
        follow.Refit(2f, null, 1f).ShouldBeNull();
    }
}
