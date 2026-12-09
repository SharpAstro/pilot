using DIR.Lib;
using SharpAstro.AppShell;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// Pilot's mapping of the desktop accent. The ramp parse and the registry read are AppShell's (its own tests cover them), so these
/// check only what pilot adds: the dark-chrome pick, the opaque colour and the gui.log words. No test reads the real registry.
/// </summary>
public sealed class DesktopAccentTests
{
    // Entry i is (10i+1, 10i+2, 10i+3, 0): Light3, Light2, Light1, Base, Dark1, Dark2, Dark3, extra.
    private static byte[] Ramp()
    {
        var b = new byte[AccentRamp.PaletteLength];
        for (var i = 0; i < 8; i++)
        {
            b[i * 4] = (byte)(10 * i + 1);
            b[i * 4 + 1] = (byte)(10 * i + 2);
            b[i * 4 + 2] = (byte)(10 * i + 3);
        }
        return b;
    }

    [Fact]
    public void DarkChromeMapsLight2OpaqueAndLightChromeDark1()
    {
        var ramp = AccentRamp.Parse(Ramp()).ShouldNotBeNull();
        SystemAccent.Map(ramp.Pick(true)).ShouldBe(new RGBAColor32(11, 12, 13, 0xff));
        SystemAccent.Map(ramp.Pick(false)).ShouldBe(new RGBAColor32(41, 42, 43, 0xff));
    }

    [Fact]
    public void NoAccentMapsToNull()
    {
        SystemAccent.Map(null).ShouldBeNull();
    }

    [Fact]
    public void TheStartupLineKeepsItsWordsAndSaysWhy()
    {
        SystemAccent.NoAccentLine("the desktop publishes no accent colour here (not Windows)")
            .ShouldBe("pilot-gui: no desktop accent colour: the desktop publishes no accent colour here (not Windows)");
    }
}
