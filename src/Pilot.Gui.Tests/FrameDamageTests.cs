using DIR.Lib;
using Pilot.Gui;
using SdlVulkan.Renderer;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// What each cause that owes pilot-gui a frame says it changed (pilot #1443, SDL244): in memory, on a fake clock, no window. The asks
/// <see cref="FrameDamage"/> makes are told to the frame schedule of SdlVulkan.Renderer 9.2 as the loop tells it, which narrows a frame only when
/// every cause since the last frame stated a rectangle.
/// </summary>
public sealed class FrameDamageTests
{
    private sealed class Clock : TimeProvider
    {
        private long _ticks = 1000;

        public override long GetTimestamp() => _ticks;

        public override long TimestampFrequency => 1000;

        public void Advance(TimeSpan by) => _ticks += (long)(by.TotalMilliseconds);
    }

    private static readonly RectF32 Tip = new(100, 80, 200, 40);
    private static readonly RectF32 Bar = new(900, 0, 320, 800);
    private static readonly RectF32 Toasts = new(850, 20, 360, 120);
    private static readonly RectF32 Card = new(930, 300, 280, 90);
    private static readonly RectF32 Light = new(700, 8, 90, 28);

    private static readonly FrameBoxes Boxes = new(Tip, Bar, Toasts, Card, Light);

    // A window that has drawn its first frame.
    private static FrameDamage Drawn()
    {
        var damage = new FrameDamage(new Clock());
        damage.Drawn();
        return damage;
    }

    // What the frame schedule makes of the asks: the rectangles a narrowed frame repaints, or null for a full frame.
    private static IReadOnlyList<RectF32>? Frame(IEnumerable<FrameAsk> asks)
    {
        var schedule = new FrameSchedule(TimeProvider.System, () => TimeSpan.Zero);
        // The window's first frame is full, and from then on its schedule owns the damage.
        schedule.Narrow(new RectF32(0, 0, 1, 1));
        schedule.BeginFrame(null, null, false);
        foreach (var ask in asks)
        {
            if (ask.Changed is { } changed)
            {
                schedule.Narrow(changed);
            }
            else
            {
                schedule.Full();
            }
        }
        return schedule.BeginFrame(null, null, false) is { Count: > 0 } rects ? rects : null;
    }

    public static TheoryData<string> Causes => new() { "tooltip", "hover", "fade", "highlight", "light" };

    private static FrameOwes Owes(string cause) => new(false, cause == "tooltip", cause == "hover", cause == "fade", cause == "highlight");

    private static (IReadOnlyList<FrameAsk> Asks, RectF32 Box) Poll(FrameDamage damage, string cause)
    {
        if (cause == "light")
        {
            damage.LightPulsed();
        }
        var asks = damage.Poll(Owes(cause), Boxes);
        return (asks, cause switch { "tooltip" => Tip, "hover" => Bar, "fade" => Toasts, "highlight" => Card, _ => Light });
    }

    [Theory]
    [MemberData(nameof(Causes))]
    public void A_narrow_cause_alone_gives_a_frame_narrowed_to_its_rectangle(string cause)
    {
        var (asks, box) = Poll(Drawn(), cause);

        asks.Count.ShouldBe(1);
        asks[0].Changed.ShouldBe(box);
        var frame = Frame(asks).ShouldNotBeNull($"{cause} alone is a narrowed frame");
        frame.ShouldContain(box);
    }

    [Theory]
    [MemberData(nameof(Causes))]
    public void The_same_cause_beside_an_unstated_one_gives_a_full_frame(string cause)
    {
        // A page build, a Change through Redraw, a hand-off: each asks in full where it happens, which the schedule takes as a cause with no rectangle.
        var (asks, _) = Poll(Drawn(), cause);

        Frame([.. asks, new FrameAsk(FrameCause.Build, null)]).ShouldBeNull("a page build beside it");
        Frame([.. asks, new FrameAsk(FrameCause.Change, null)]).ShouldBeNull("a Change beside it");
        Frame([.. asks, new FrameAsk(FrameCause.Handoff, null)]).ShouldBeNull("a hand-off beside it");
    }

    [Fact]
    public void Glyphs_filling_ask_in_full_even_beside_a_narrow_cause()
    {
        var damage = Drawn();
        var asks = damage.Poll(new FrameOwes(true, true, false, false, false), Boxes);

        asks.Single(a => a.Cause == FrameCause.Glyphs).Changed.ShouldBeNull("the atlas filling can change any text");
        asks.Single(a => a.Cause == FrameCause.Tooltip).Changed.ShouldBe(Tip);
        Frame(asks).ShouldBeNull();
    }

    [Theory]
    [MemberData(nameof(Causes))]
    public void The_first_frame_is_full_whatever_asked_for_it(string cause)
    {
        var (asks, _) = Poll(new FrameDamage(new Clock()), cause);

        asks.ShouldAllBe(a => a.Changed == null, "nothing has been drawn yet, so no rectangle is of anything");
        Frame(asks).ShouldBeNull();
    }

    [Theory]
    [MemberData(nameof(Causes))]
    public void A_resize_makes_the_asks_until_the_next_frame_full(string cause)
    {
        var damage = Drawn();
        damage.Resized();

        var (asks, _) = Poll(damage, cause);
        asks.ShouldAllBe(a => a.Changed == null, "the boxes are of the old size");
        Frame(asks).ShouldBeNull();

        damage.Drawn();
        var (after, box) = Poll(damage, cause);
        after.Single().Changed.ShouldBe(box, "the frame after the resize is drawn, and the boxes are the new size's");
    }

    [Theory]
    [MemberData(nameof(Causes))]
    public void A_box_that_is_not_known_is_a_full_frame(string cause)
    {
        var damage = Drawn();
        if (cause == "light")
        {
            damage.LightPulsed();
        }
        var asks = damage.Poll(Owes(cause), new FrameBoxes(null, null, null, null, null));

        asks.Single().Changed.ShouldBeNull();
        Frame(asks).ShouldBeNull();
    }

    [Fact]
    public void Two_narrow_causes_repaint_both_rectangles_and_nothing_owed_asks_nothing()
    {
        var damage = Drawn();
        damage.Poll(new FrameOwes(false, false, false, false, false), Boxes).ShouldBeEmpty();

        var asks = damage.Poll(new FrameOwes(false, true, false, true, false), Boxes);
        var frame = Frame(asks).ShouldNotBeNull();
        frame.ShouldContain(Tip);
        frame.ShouldContain(Toasts);
    }

    [Fact]
    public void The_light_pulse_is_taken_once_from_any_thread()
    {
        var damage = Drawn();
        damage.LightPulsed();

        damage.Poll(new FrameOwes(false, false, false, false, false), Boxes).Single().Cause.ShouldBe(FrameCause.Light);
        damage.Poll(new FrameOwes(false, false, false, false, false), Boxes).ShouldBeEmpty("the pulse was taken by the frame it asked");
    }

    [Fact]
    public void The_check_rests_a_quarter_second_and_wakes_sooner_for_a_tooltip_and_a_lit_card()
    {
        var clock = new Clock();
        var damage = new FrameDamage(clock);
        var delay = TimeSpan.FromMilliseconds(600);

        damage.Idle(delay, null).ShouldBe(FrameDamage.IdleWhileNothingOwed, "no pointer has moved and no card is lit");

        damage.PointerMoved();
        clock.Advance(TimeSpan.FromMilliseconds(500));
        damage.Idle(delay, null).ShouldBe(TimeSpan.FromMilliseconds(110), "the tooltip falls due in 100 ms, a hair later is read");

        clock.Advance(TimeSpan.FromMilliseconds(200));
        damage.Idle(delay, null).ShouldBe(FrameDamage.IdleWhileNothingOwed, "the delay is past: the tooltip is the router's to say");

        damage.Idle(delay, TimeSpan.FromMilliseconds(40)).ShouldBe(TimeSpan.FromMilliseconds(50), "a lit card runs out in 40 ms");
        damage.Idle(delay, TimeSpan.FromSeconds(3)).ShouldBe(FrameDamage.IdleWhileNothingOwed, "later than the quarter second does not lengthen it");
    }
}
