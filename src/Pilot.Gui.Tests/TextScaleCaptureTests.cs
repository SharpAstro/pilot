using DIR.Lib;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// Windows Accessibility > Text size (PIL1743): every page the overlap sweep draws, with the long sample content, at text scale 1.0 and 2.25,
/// at a narrow (900) and a wide (1600) window, Standard and Night. The text grows with the factor, so no text may be drawn over other text
/// and no row may be cut (<see cref="TextOverlap"/>, the check PageTextOverlapTests runs). Each case writes its PNG, named
/// page-scale-width-palette, under the text-overlap capture folder, for the PR.
/// A window opens with the For you bar docked, and at 2.25 even a 1600 px window is only about 711 design units wide, so the bar opens over
/// the page. Each page is therefore also drawn at 2.25 with the bar collapsed (the captures ending in <c>-bar</c>): the header, the
/// right-hand columns and the lower rows the open bar would hide are checked and shown too.
/// </summary>
public sealed class TextScaleCaptureTests
{
    private const int Height = 900;
    private const float LargestScale = 2.25f;
    private static readonly float[] Scales = [1f, LargestScale];
    private static readonly int[] Widths = [900, 1600];

    internal static readonly string OutFolder = Path.Combine(AppContext.BaseDirectory, "text-overlap", "text-scale");

    public static IEnumerable<TheoryDataRow<string, float, int, bool, bool>> Cases() =>
        from page in PageTextOverlapTests.SweptPages
        from scale in Scales
        from width in Widths
        from night in new[] { false, true }
        from collapsed in scale == LargestScale ? new[] { false, true } : [false]
        select new TheoryDataRow<string, float, int, bool, bool>(page, scale, width, night, collapsed) { TestDisplayName = Name(page, scale, width, night, collapsed) };

    internal static string Name(string page, float scale, int width, bool night, bool collapsed = false) =>
        string.Concat($"{page}-{scale.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)}-{width}-{(night ? "night" : "standard")}{(collapsed ? "-bar" : "")}".Select(c => char.IsLetterOrDigit(c) || c is '.' or '-' ? c : '_'));

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task NoTextOverlapsOrIsCutAtTheTextScale(string page, float scale, int width, bool night, bool collapsed)
    {
        var name = Name(page, scale, width, night, collapsed);
        var key = PageTextOverlapTests.Key(page, "long", width, 1f, Height) + $" | text scale {scale:0.##}" + (night ? " | night" : "") + (collapsed ? " | bar collapsed" : "");
        // The sweep opens the window with the For you bar docked; the collapsed case shows the page the open bar would cover.
        Action<PilotChrome<RgbaImage>>? setup = collapsed ? c => c.Notifications.State = BarStates.Collapsed : null;
        var faults = await PageTextOverlapTests.FaultsOf(page, "long", width, 1f, Height, scale, night, setup);
        // The capture is the PR's evidence: written for every case, passing or not.
        var capture = await PageTextOverlapTests.CaptureOf(page, "long", width, 1f, Height, name, OutFolder, scale, night, setup);
        var failing = PageTextOverlapTests.Failures(key, faults, TextOverlapAllowList.Covers);
        if (failing.Count > 0)
        {
            Assert.Fail(PageTextOverlapTests.Message(key, failing, capture));
        }
    }
}
