using Console.Lib;
using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using Pilot.Ui;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// PIL1232/PIL1163: captures of the Designs page's frame toolbar (narrow and wide, standard and night palette) and the page's frame time, written only when
/// PILOT_JOB_ARTIFACTS or PILOT_TEST_CAPTURE names a folder; PILOT_CAPTURE_PHASE (before or after, after by default) names the files
/// <c>pil1163-design-{phase}-{palette}-{width}.png</c>. Without a folder it only checks the frame time stays far under a frame budget.
/// </summary>
public sealed class DesignToolbarCaptureTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 16, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void TheDesignsPageToolbarIsCapturedAndItsFrameTimeStaysUnderABudget()
    {
        PageTime.Zone = TimeZoneInfo.Utc;
        var phase = Environment.GetEnvironmentVariable("PILOT_CAPTURE_PHASE") is { Length: > 0 } p ? p : "after";
        var dir = Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS") is { Length: > 0 } a ? a
            : Environment.GetEnvironmentVariable("PILOT_TEST_CAPTURE") is { Length: > 0 } c ? Path.GetDirectoryName(c) : null;
        var was = Palette.Current;
        try
        {
            foreach (var (name, palette) in new[] { ("standard", Palette.Standard), ("night", Palette.Night) })
            {
                // The narrow window is tall enough that the page's first frame and its toolbar both show (the chat sits under the document there).
                foreach (var (width, height, barOpen) in new[] { (700, 1700, false), (1920, 1080, false), (1920, 1080, true), (2880, 1814, false) })
                {
                    Palette.Current = palette;
                    using var renderer = new RgbaImageRenderer((uint)width, (uint)height);
                    var screen = PageData.DesignsFor("sample", Now);
                    var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
                    chrome.Autopilot.OnToggle = _ => Task.FromResult<string?>(null);
                    // The chrome sets the palette from its own Night switch at each render, so the switch is what picks the palette.
                    chrome.Night.On = ReferenceEquals(palette, Palette.Night);
                    chrome.Show(PilotPage.Designs);
                    chrome.Designs.Open("DSN-1");
                    var data = PageData.For("sample");
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    chrome.Render(data.Sessions, data.Flights, barOpen ? data.Cards : null, data.Jobs, data.Fleet, data.Repos, data.PullRequests, new RectF32(0, 0, width, height), data.Machines, null, data.Spend, screen);
                    var first = watch.Elapsed.TotalMilliseconds;
                    var ctx = new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f);
                    var (times, cpu) = (new double[3], new double[3]);
                    for (var i = 0; i < times.Length; i++)
                    {
                        (times[i], cpu[i]) = ThreadCpu.Time(() => Layout.Engine.Arrange(chrome.Designs.Tree(screen), new Rect<float>(0, 0, width, height), ctx));
                    }
                    var line = $"designs page | sample | {name} | {width} wide\tsetup+first frame {first:F1} ms\tarrange {times[0]:F1} / {times[1]:F1} / {times[2]:F1} ms";
                    TestContext.Current.TestOutputHelper?.WriteLine(line);
                    if (dir is not null)
                    {
                        Directory.CreateDirectory(dir);
                        File.WriteAllBytes(Path.Combine(dir, $"pil1163-design-{phase}-{name}-{width}{(barOpen ? "-bar" : "")}.png"), SharpAstro.Png.PngWriter.Encode(renderer.Surface.Pixels, width, height));
                        File.AppendAllLines(Path.Combine(dir, $"pil1163-design-{phase}-frame-times.txt"), [line]);
                    }
                    cpu.Skip(1).Max().ShouldBeLessThan(1000d, line);
                }
            }
        }
        finally
        {
            Palette.Current = was;
        }
    }

    /// <summary>
    /// The same page in pilot-tui at 160 x 44: the toolbar in the terminal's cell form. With a folder it writes the cells as text
    /// (<c>pil1163-design-{phase}-pilot-tui-160x44.txt</c>) and as a picture of them (<c>.png</c>); either way the toolbar's
    /// controls are on the screen.
    /// </summary>
    [Fact]
    public void TheDesignsPageToolbarIsCapturedInPilotTui()
    {
        PageTime.Zone = TimeZoneInfo.Utc;
        const int columns = 160, rows = 44;
        var phase = Environment.GetEnvironmentVariable("PILOT_CAPTURE_PHASE") is { Length: > 0 } p ? p : "after";
        var dir = Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS") is { Length: > 0 } a ? a
            : Environment.GetEnvironmentVariable("PILOT_TEST_CAPTURE") is { Length: > 0 } c ? Path.GetDirectoryName(c) : null;
        // One cell with two short terminals, the second wider than its well, so both toolbars show within 44 rows (a phone is too tall for them).
        var sample = PageData.DesignsFor("sample", Now);
        var cell = new DesignCell("Home", "Shows the home screen as a terminal and as a wider one.", [new DesignFrame("home", "60x14"), new DesignFrame("home", "120x14")], "Each frame keeps its own size.");
        var screen = sample with { Open = sample.Open.ShouldNotBeNull() with { Doc = sample.Open.Doc.ShouldNotBeNull() with { Cells = [cell] } } };
        using var vessel = new RgbaImageRenderer(1, 1);
        var chrome = new PilotChrome<RgbaImage>(vessel, new SessionsView<RgbaImage>(vessel)) { FontPath = SessionsCapture.FontPath };
        chrome.WithoutScrollBars();
        chrome.Show(PilotPage.Designs);
        chrome.Designs.Terminal = (columns, rows);
        chrome.Designs.Open("DSN-1");
        var rail = TerminalRail.Tree(PilotPage.Designs, GlyphMode.Emoji, null, null, Now, _ => { }, null, columns);
        var arranged = TerminalFrame.Build(rail, chrome.Designs.Tree(screen), null, columns, rows, CellMeasureContext.PixelAuthored);
        var buffer = new CellBuffer { ColorMode = ColorMode.TrueColor };
        TerminalWireframeSweepTests.Record(arranged, columns, rows, buffer);
        var lines = Enumerable.Range(0, rows).Select(y => string.Concat(Enumerable.Range(0, columns).Select(x => buffer.BackAt(x, y).Glyph))).ToArray();
        if (dir is not null)
        {
            Directory.CreateDirectory(dir);
            File.WriteAllLines(Path.Combine(dir, $"pil1163-design-{phase}-pilot-tui-{columns}x{rows}.txt"), lines);
            File.WriteAllBytes(Path.Combine(dir, $"pil1163-design-{phase}-pilot-tui-{columns}x{rows}.png"), DesignsWaitingIdeasTests.Png(lines));
        }
        arranged.Select(n => n.Node.Hit).OfType<HitResult.ButtonHit>().ShouldContain(h => h.Action.StartsWith("designs:frame-point:", StringComparison.Ordinal), "the frame toolbar is on the screen");
    }
}
