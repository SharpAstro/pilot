using Pilot.Ui;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// The For you bar's Edge-style unpinned behaviour (#1421), on the host with a driven clock: no renderer, no window. A pointer resting on the collapsed
/// strip opens the bar over the page after a short delay; once it leaves, the bar collapses after another unless it returns or a hold applies; the
/// chord opens it held; docked ignores the pointer; and hovering never writes gui-settings.json.
/// </summary>
public sealed class NotificationsHoverTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

    private static NotificationsHost Collapsed(BarStates last = BarStates.Over)
    {
        var host = new NotificationsHost { State = last };
        host.State = BarStates.Collapsed;
        return host;
    }

    private static TimeSpan Ms(double ms) => TimeSpan.FromMilliseconds(ms);

    [Fact]
    public void ThePointerOnTheStripOpensItOverAfterTheOpenDelayAndNotBefore()
    {
        var host = Collapsed();
        host.PointerOver(true, T0);
        host.Advance(T0 + NotificationsHost.HoverOpenDelay - Ms(1));
        host.State.ShouldBe(BarStates.Collapsed, "one tick short of the delay opens nothing");
        host.Advance(T0 + NotificationsHost.HoverOpenDelay);
        host.State.ShouldBe(BarStates.Over);
        host.HoverOpened.ShouldBeTrue();

        var left = Collapsed();
        left.PointerOver(true, T0);
        left.PointerOver(false, T0 + Ms(100));
        left.Advance(T0 + Ms(1000));
        left.State.ShouldBe(BarStates.Collapsed, "leaving before the delay opens nothing");
    }

    [Fact]
    public void AHoverOpenedBarCollapsesTheLeaveDelayAfterThePointerLeftAndAReturnKeepsIt()
    {
        var host = Collapsed();
        host.PointerOver(true, T0);
        host.Advance(T0 + NotificationsHost.HoverOpenDelay);
        var left = T0 + Ms(1000);
        host.PointerOver(false, left);
        host.Advance(left + NotificationsHost.LeaveCloseDelay - Ms(1));
        host.State.ShouldBe(BarStates.Over, "not before the delay");
        host.Advance(left + NotificationsHost.LeaveCloseDelay);
        host.State.ShouldBe(BarStates.Collapsed);

        var back = Collapsed();
        back.PointerOver(true, T0);
        back.Advance(T0 + NotificationsHost.HoverOpenDelay);
        back.PointerOver(false, left);
        back.PointerOver(true, left + Ms(200));
        back.Advance(left + Ms(5000));
        back.State.ShouldBe(BarStates.Over, "a return within the delay keeps it open");
    }

    [Fact]
    public void AHoldKeepsItOpenPastTheDelayAndTheDelayStartsWhenTheHoldEnds()
    {
        var held = true;
        var host = Collapsed();
        host.HeldOpen = () => held;
        host.PointerOver(true, T0);
        host.Advance(T0 + NotificationsHost.HoverOpenDelay);
        var left = T0 + Ms(1000);
        host.PointerOver(false, left);
        host.Advance(left + NotificationsHost.LeaveCloseDelay * 3);
        host.State.ShouldBe(BarStates.Over, "held open past the delay");

        var ended = left + Ms(3000);
        held = false;
        host.Advance(ended);
        host.Advance(ended + NotificationsHost.LeaveCloseDelay - Ms(1));
        host.State.ShouldBe(BarStates.Over, "the delay starts when the hold ends, not when the pointer left");
        host.Advance(ended + NotificationsHost.LeaveCloseDelay);
        host.State.ShouldBe(BarStates.Collapsed);
    }

    [Fact]
    public void TheChordOpensItHeldAndOnlyTheChordEscapeOrAPressOutsideCloseIt()
    {
        var host = Collapsed();
        host.Toggle();
        host.State.ShouldBe(BarStates.Over);
        host.HoverOpened.ShouldBeFalse("the chord opens it held");
        host.PointerOver(true, T0);
        host.PointerOver(false, T0 + Ms(100));
        host.Advance(T0 + Ms(10_000));
        host.State.ShouldBe(BarStates.Over, "leaving does not close a held bar");

        host.Toggle();
        host.State.ShouldBe(BarStates.Collapsed, "the chord closes it");

        host.Toggle();
        host.Escape().ShouldBeTrue();
        host.State.ShouldBe(BarStates.Collapsed, "Esc closes it");

        host.Toggle();
        host.State = BarStates.Collapsed;
        host.State.ShouldBe(BarStates.Collapsed, "a press outside sets the state collapsed (OutsideAction)");
        host.Escape().ShouldBeFalse("nothing to close");
    }

    [Fact]
    public void ADockedBarIgnoresThePointerAndEscape()
    {
        var host = new NotificationsHost { State = BarStates.Docked };
        host.PointerOver(true, T0);
        host.PointerOver(false, T0 + Ms(100));
        host.Advance(T0 + Ms(10_000));
        host.State.ShouldBe(BarStates.Docked);
        host.HoverPending.ShouldBeFalse();
        host.Escape().ShouldBeFalse();
        host.State.ShouldBe(BarStates.Docked);
    }

    [Fact]
    public void ThePinDocksAnOverBarAndUnpinningLeavesItOpenAsIfHovered()
    {
        var held = Collapsed();
        held.Toggle();
        held.TogglePin();
        held.State.ShouldBe(BarStates.Docked, "the pin docks an open bar");

        held.TogglePin();
        held.State.ShouldBe(BarStates.Over, "unpinning leaves it open");
        held.HoverOpened.ShouldBeTrue("as if hovered");
        held.Advance(T0 + Ms(10_000));
        held.State.ShouldBe(BarStates.Over, "the pointer is on the pin, so it stays");
        var left = T0 + Ms(20_000);
        held.PointerOver(false, left);
        held.Advance(left + NotificationsHost.LeaveCloseDelay - Ms(1));
        held.State.ShouldBe(BarStates.Over);
        held.Advance(left + NotificationsHost.LeaveCloseDelay);
        held.State.ShouldBe(BarStates.Collapsed, "it closes once the pointer has left");
    }

    [Fact]
    public void TheHostOwesAFrameWhileAHoverDeadlineIsPendingAndNotOtherwise()
    {
        var host = Collapsed();
        host.Animating.ShouldBeFalse();
        host.PointerOver(true, T0);
        host.Animating.ShouldBeTrue("an open is due");
        host.PointerOver(false, T0 + Ms(10));
        host.Animating.ShouldBeFalse("cancelled by leaving");

        host.PointerOver(true, T0 + Ms(20));
        host.Advance(T0 + Ms(20) + NotificationsHost.HoverOpenDelay);
        host.State.ShouldBe(BarStates.Over);
        host.Animating.ShouldBeFalse("open with the pointer on it: nothing due");
        host.PointerOver(false, T0 + Ms(1000));
        host.Animating.ShouldBeTrue("a close is due");
        host.Advance(T0 + Ms(1000) + NotificationsHost.LeaveCloseDelay);
        host.Animating.ShouldBeFalse("collapsed, nothing due");
    }

    [Fact]
    public void AHoverOpenAndCloseLeavesTheFileUnwrittenAndABarLeftOverLoadsAsTheStrip()
    {
        var dir = Path.Combine(Path.GetTempPath(), "pilot-hover-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "gui.json");
            using (var file = GuiSettingsFile.Open(path))
            {
                var host = new NotificationsHost();
                file.Attach(host);
                host.State = BarStates.Collapsed;
                host.Toggle();
                host.State = BarStates.Collapsed;
                host.TogglePin();
                host.State = BarStates.Collapsed;
                // The setup above is a person's choices and may write; the file is now what it is, and hovering must not change it.
                host.State = BarStates.Over;
                host.State = BarStates.Collapsed;
                file.Flush();
                File.Delete(path);

                host.PointerOver(true, T0);
                host.Advance(T0 + NotificationsHost.HoverOpenDelay);
                host.State.ShouldBe(BarStates.Over);
                host.PointerOver(false, T0 + Ms(1000));
                host.Advance(T0 + Ms(1000) + NotificationsHost.LeaveCloseDelay);
                host.State.ShouldBe(BarStates.Collapsed);
                file.Flush();
                File.Exists(path).ShouldBeFalse("a hover open and close is never written");
            }

            File.Delete(path);
            using (var file = GuiSettingsFile.Open(path))
            {
                var host = new NotificationsHost();
                file.Attach(host);
                host.State = BarStates.Over;
                file.Flush();
            }
            using (var again = GuiSettingsFile.Open(path))
            {
                var back = new NotificationsHost();
                again.Attach(back);
                back.State.ShouldBe(BarStates.Collapsed, "a bar left over starts as the strip");
                back.LastOpen.ShouldBe(BarStates.Over);
            }

            File.WriteAllText(path, """{ "notificationsBar": "over" }""");
            using var old = GuiSettingsFile.Open(path);
            var fromOld = new NotificationsHost();
            old.Attach(fromOld);
            fromOld.State.ShouldBe(BarStates.Collapsed, "a file saying over loads collapsed");
            fromOld.LastOpen.ShouldBe(BarStates.Over);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}
