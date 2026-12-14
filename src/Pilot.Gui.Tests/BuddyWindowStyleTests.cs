using Pilot.Buddy;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>The cat window's style changes on a fake: each write is followed by the frame-changed call, an unchanged style writes nothing, hwnd 0 calls nothing.</summary>
public sealed class BuddyWindowStyleTests
{
    private const nint Hwnd = 42;
    private const uint Flags = 0x37;

    private sealed class FakeApi(nint style) : IWindowStyleApi
    {
        public List<string> Calls { get; } = [];

        public nint Style { get; private set; } = style;

        public nint GetExStyle(nint hwnd)
        {
            Calls.Add("Get");
            return Style;
        }

        public void SetExStyle(nint hwnd, nint value)
        {
            Calls.Add($"Set({value:X})");
            Style = value;
        }

        public void SetOpaqueLayer(nint hwnd) => Calls.Add("Layer");

        public void FrameChanged(nint hwnd, uint flags) => Calls.Add($"Frame({flags:X})");
    }

    [Fact]
    public void FlagsAreTheFiveFrameChangedFlagsTogether() => WindowStyle.FrameChangedFlags.ShouldBe(Flags);

    [Fact]
    public void ClickThroughOnWritesTheStyleThenTheOpaqueLayerThenFrameChanged()
    {
        var api = new FakeApi(0x100);
        new WindowStyle(api).SetClickThrough(Hwnd, true);
        api.Calls.ShouldBe(["Get", "Set(80120)", "Layer", "Frame(37)"]);
    }

    [Fact]
    public void ClickThroughOffWritesTheStyleThenFrameChanged()
    {
        var api = new FakeApi(0x80120);
        new WindowStyle(api).SetClickThrough(Hwnd, false);
        api.Calls.ShouldBe(["Get", "Set(80100)", "Frame(37)"]);
    }

    [Fact]
    public void AnUnchangedStyleWritesNothingAndMakesNoFrameCall()
    {
        var on = new FakeApi(0x80120);
        new WindowStyle(on).SetClickThrough(Hwnd, true);
        on.Calls.ShouldBe(["Get"]);

        var off = new FakeApi(0x100);
        new WindowStyle(off).SetClickThrough(Hwnd, false);
        off.Calls.ShouldBe(["Get"]);

        var tool = new FakeApi(0x80);
        new WindowStyle(tool).HideFromTaskbar(Hwnd);
        tool.Calls.ShouldBe(["Get"]);
    }

    [Fact]
    public void HideFromTaskbarSetsToolWindowClearsAppWindowThenFrameChanged()
    {
        var api = new FakeApi(0x40000);
        new WindowStyle(api).HideFromTaskbar(Hwnd);
        api.Calls.ShouldBe(["Get", "Set(80)", "Frame(37)"]);
    }

    [Fact]
    public void HwndZeroCallsNothing()
    {
        var api = new FakeApi(0);
        var style = new WindowStyle(api);
        style.SetClickThrough(0, true);
        style.SetClickThrough(0, false);
        style.HideFromTaskbar(0);
        api.Calls.ShouldBeEmpty();
    }
}
