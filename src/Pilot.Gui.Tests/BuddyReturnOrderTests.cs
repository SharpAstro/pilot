using DIR.Lib;
using Pilot.Buddy;
using Pilot.Ui;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// #1870: no window frame flash when the cat comes back from away in Free placement. The host's per-turn window steps run in <see cref="BuddyStage"/>
/// on a fake surface that records its calls in order, a fake clock and the CPU pass (no SDL, no GPU, nothing waits).
/// <para>
/// The cause, proved here: in Free placement the badge does not show while walking, and the first Returning frame (progress 0, the cat out of the window)
/// draws nothing, so its silhouette is empty. SDL builds a SetWindowRgn region from the pixels whose alpha is not 0 and, given none, calls it with no
/// region, which restores the whole rectangle: the frame SDL's borderless window keeps outside the region shows until the next frame sets a shape. A second
/// fault: Place moved the window to the screen edge or back before that frame was drawn, so the previous phase's frame (the paw badge) showed at the new
/// place. The window never resizes (<see cref="BuddyWindowSize"/>), so the swapchain is not a cause.
/// </para>
/// <para>
/// Gone to Returning, before the fix: SetPosition@Present(drawn), SetShape(empty), Present(empty) (the move first, with the badge on screen, then an empty shape).
/// After: Present(empty), SetPosition@Present(empty) (the empty first Returning frame is drawn, the shape kept, then the move).
/// Leaving to Gone, before: SetPosition@Present(drawn), SetShape(drawn), Present(drawn) (the last Leaving frame showing at the edge during the move).
/// After: Present(blank), SetPosition@Present(blank), SetShape(drawn), Present(drawn).
/// </para>
/// </summary>
public sealed class BuddyReturnOrderTests
{
    private static readonly TimeSpan LongSleep = TimeSpan.FromMinutes(30);

    private static string Font => SessionsCapture.FontPath;

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 15, 9, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    /// <summary>Records each call in order; a frame is judged by rendering it on the CPU, so "empty" means the screen shows nothing.</summary>
    private sealed class FakeSurface(Func<BuddyFrame, bool> drawsSomething) : IBuddySurface
    {
        public List<string> Calls { get; } = [];

        /// <summary>Every frame presented, in order (null for the blank one).</summary>
        public List<BuddyFrame?> Frames { get; } = [];

        public bool AtlasDirty => false;

        /// <summary>What the window shows now: the last frame presented, which stays on screen until the next one (a move shows it at the new place).</summary>
        public string Screen { get; private set; } = "none";

        public void SetPosition(int x, int y) => Calls.Add($"SetPosition({x},{y})@{Screen}");

        public bool SetShape(RgbaImage mask)
        {
            Calls.Add(mask.Pixels.Where((_, i) => i % 4 == 3).Any(a => a != 0) ? "SetShape(drawn)" : "SetShape(empty)");
            return true;
        }

        public void SetClickThrough(bool through) => Calls.Add($"SetClickThrough({through})");

        public BuddyWindowMetrics Resize(float designWidth, float designHeight) => throw new InvalidOperationException("the window never resizes in these tests");

        public void Present(BuddyFrame? frame)
        {
            Screen = frame is null ? "Present(blank)" : drawsSomething(frame) ? "Present(drawn)" : "Present(empty)";
            Calls.Add(Screen);
            Frames.Add(frame);
        }
    }

    private sealed class Rig
    {
        public Clock Clock { get; } = new();
        public BuddyModel Model { get; }
        public FakeSurface Surface { get; }
        public BuddyStage Stage { get; }

        public Rig(BuddySettings settings)
        {
            Model = new BuddyModel(Clock) { LongSleep = LongSleep };
            var (designW, designH) = BuddyWindowSize.Measure(Font, BuddySettings.SizeScales.Max());
            var (w, h) = ((int)MathF.Ceiling(designW), (int)MathF.Ceiling(designH));
            var palette = BuddyTheme.PaletteFor(new BuddyTheme.Reading(false, null, null));
            Surface = new FakeSurface(frame =>
            {
                using var cpu = new RgbaImageRenderer((uint)w, (uint)h);
                BuddyScene.Draw(cpu, Font, frame.Palette, frame.View, 1f, false, frame.Corner, null, frame.CatSize);
                return cpu.Surface.Pixels.Where((_, i) => i % 4 == 3).Any(a => a != 0);
            });
            var policy = new BuddyFramePolicy(Model, () => 0, () => string.Empty, () => null, Clock);
            var cs = settings.SizeScale;
            var cat = new BuddyPlacement.CatBox((int)MathF.Round((GrumpCat.Width + 4) * cs), (int)MathF.Round((GrumpCat.CushionY + GrumpCat.CushionHeight) * cs), (int)MathF.Round(BuddyScene.Margin));
            Stage = new BuddyStage(Surface, Model, policy, () => settings, () => palette, () => [new DisplayArea("D", 0, 0, 1920, 1080)], () => cat, () => null, _ => { },
                Font, w, h, w, h, 1f);
            Stage.Place();
            Stage.Turn();
        }

        /// <summary>Plays the clock forward in animation steps, one turn each, until <paramref name="phase"/> is reached (and drawn once).</summary>
        public void RunUntil(AwayPhase phase)
        {
            for (var i = 0; i < 100 && Model.Phase != phase; i++)
            {
                Clock.Advance(BuddyModel.AnimStep);
                Stage.Turn();
            }
            Model.Phase.ShouldBe(phase);
            Stage.Turn();
        }

        public void Go(Action step)
        {
            Surface.Calls.Clear();
            step();
        }
    }

    [Fact]
    public void ABreathOnlyFrameStatesTheCatsBoxAndTheFirstFrameStatesNone()
    {
        // SDL244 (pilot #1443): the first frame is full; the frame the breath owes repaints the cat's box alone, and that box holds the cat.
        var rig = new Rig(new BuddySettings());
        rig.Surface.Frames.Single().ShouldNotBeNull().Changed.ShouldBeNull("nothing was drawn before it");

        rig.Clock.Advance(TimeSpan.FromSeconds(3));
        rig.Stage.Turn();

        rig.Surface.Frames.Count.ShouldBe(2);
        var box = rig.Surface.Frames[1].ShouldNotBeNull().Changed.ShouldNotBeNull("a breath alone is the cat's");
        var catSize = rig.Surface.Frames[1].ShouldNotBeNull().CatSize;
        var cat = new RectF32(0, 0, (GrumpCat.Width + 4) * catSize, (GrumpCat.CushionY + GrumpCat.CushionHeight) * catSize);
        box.Width.ShouldBeGreaterThanOrEqualTo(cat.Width, "the box is as wide as the cat");
        box.Height.ShouldBeGreaterThanOrEqualTo(cat.Height, "and as tall as the cat down to its cushion");
        box.X.ShouldBeGreaterThanOrEqualTo(0f);
        box.Y.ShouldBeGreaterThanOrEqualTo(0f);
    }

    private static BuddySettings Free => new BuddySettings { Placement = 1 }.WithFreeAt("D", 0.4, 0.5);

    private static Rig FreeRig(AwayPhase to)
    {
        var rig = new Rig(Free);
        rig.Clock.Advance(LongSleep + TimeSpan.FromSeconds(1));
        rig.Stage.Turn();
        if (to == AwayPhase.Gone)
        {
            rig.RunUntil(AwayPhase.Gone);
        }
        return rig;
    }

    private static int Index(List<string> calls, Func<string, bool> match) => calls.FindIndex(c => match(c));

    [Fact]
    public void GoneToReturningDrawsTheEmptyFirstFrameBeforeAnythingMovesOrIsRestyled()
    {
        var rig = FreeRig(AwayPhase.Gone);
        rig.Go(() =>
        {
            rig.Model.Return();
            rig.Stage.Turn();
        });
        var calls = rig.Surface.Calls;
        rig.Model.Phase.ShouldBe(AwayPhase.Returning);

        var present = Index(calls, c => c.StartsWith("Present", StringComparison.Ordinal));
        var move = Index(calls, c => c.StartsWith("SetPosition", StringComparison.Ordinal));
        present.ShouldBeGreaterThanOrEqualTo(0, string.Join(", ", calls));
        move.ShouldBeGreaterThanOrEqualTo(0, "the window goes back to the dropped place: " + string.Join(", ", calls));
        calls[present].ShouldBe("Present(empty)", "the first Returning frame draws nothing in Free placement");
        present.ShouldBeLessThan(move, "nothing moves before the Returning frame is ready: " + string.Join(", ", calls));
        calls.ShouldNotContain("SetShape(empty)", "an empty silhouette makes SDL drop the region and the whole window rectangle shows");
        var restyle = Index(calls, c => c.StartsWith("SetClickThrough", StringComparison.Ordinal));
        if (restyle >= 0)
        {
            restyle.ShouldBeGreaterThan(present, "the style changes once the new frame is ready: " + string.Join(", ", calls));
        }
    }

    [Fact]
    public void LeavingToGoneShowsNothingWhileTheWindowMovesToTheEdge()
    {
        var rig = FreeRig(AwayPhase.Leaving);
        // Leaving frames are drawn on the way (the cat walks off); the last one before the move may still show the cat.
        for (var i = 0; i < 3; i++)
        {
            rig.Clock.Advance(BuddyModel.AnimStep);
            rig.Stage.Turn();
        }
        rig.Go(() =>
        {
            rig.Clock.Advance(BuddyModel.LeaveFor);
            rig.Stage.Turn();
        });
        var calls = rig.Surface.Calls;
        rig.Model.Phase.ShouldBe(AwayPhase.Gone);

        var move = Index(calls, c => c.StartsWith("SetPosition", StringComparison.Ordinal));
        move.ShouldBeGreaterThanOrEqualTo(0, string.Join(", ", calls));
        calls[move].ShouldNotEndWith("Present(drawn)", "the frame on screen during the move is empty: " + string.Join(", ", calls));
        calls.ShouldNotContain("SetShape(empty)");
        calls.Last(c => c.StartsWith("Present", StringComparison.Ordinal)).ShouldBe("Present(drawn)", "the paw badge is drawn after the move: " + string.Join(", ", calls));
    }

    [Fact]
    public void ReturningToPresentNeverShowsAStaleFrameWhileTheWindowMoves()
    {
        var rig = FreeRig(AwayPhase.Gone);
        rig.Model.Return();
        rig.Stage.Turn();
        var moves = 0;
        for (var i = 0; i < 20 && rig.Model.Phase == AwayPhase.Returning; i++)
        {
            rig.Clock.Advance(BuddyModel.AnimStep);
            rig.Surface.Calls.Clear();
            rig.Stage.Turn();
            var calls = rig.Surface.Calls;
            if (Index(calls, c => c.StartsWith("SetPosition", StringComparison.Ordinal)) is var move and >= 0)
            {
                moves++;
                calls[move].ShouldNotEndWith("Present(drawn)", string.Join(", ", calls));
            }
            calls.ShouldNotContain("SetShape(empty)");
        }
        rig.Model.Phase.ShouldBe(AwayPhase.Present, "the walk back ended");
        moves.ShouldBeGreaterThan(0, "the window moved at least once while returning, so the assertion above was exercised");
    }

    [Fact]
    public void ASilhouetteIsEmptyOnlyWhenNoPixelHasAlpha()
    {
        BuddySilhouette.IsEmpty(new RgbaImage(4, 4)).ShouldBeTrue();
        var rgbOnly = new RgbaImage(4, 4);
        rgbOnly.Pixels[0] = rgbOnly.Pixels[1] = rgbOnly.Pixels[2] = 255;
        BuddySilhouette.IsEmpty(rgbOnly).ShouldBeTrue("colour without alpha draws nothing");
        var last = new RgbaImage(4, 4);
        last.Pixels[^1] = 1;
        BuddySilhouette.IsEmpty(last).ShouldBeFalse("one faint pixel in the last place is a shape");
    }

    [Fact]
    public void CornerPlacementNeverMovesAndNeverHasAnEmptyMask()
    {
        var rig = new Rig(new BuddySettings());
        rig.Clock.Advance(LongSleep + TimeSpan.FromSeconds(1));
        rig.Surface.Calls.Clear();
        rig.RunUntil(AwayPhase.Gone);
        rig.Model.Return();
        rig.Stage.Turn();
        rig.RunUntil(AwayPhase.Present);
        var calls = rig.Surface.Calls;
        calls.ShouldNotContain(c => c.StartsWith("SetPosition", StringComparison.Ordinal), string.Join(", ", calls));
        calls.ShouldNotContain("SetShape(empty)");
        calls.ShouldNotContain("Present(empty)", "the badge shows while walking in Corner placement, so no frame is empty");
    }
}
