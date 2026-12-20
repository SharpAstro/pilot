using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using Pilot.Ui;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// PIL261: a flight's page and its row's panel show its plane as the same <c>PlaneLink</c> the Repos page uses. The capture theory writes the flight's page
/// at 760 and 1600 wide in both palettes, as <c>pil261-flight-{phase}-{palette}-{width}.png</c>, only when PILOT_JOB_ARTIFACTS or PILOT_TEST_CAPTURE
/// names a folder; PILOT_CAPTURE_PHASE (before or after, after by default) names the files.
/// </summary>
public sealed class FlightPlaneLinkTests
{
    private static readonly DateTimeOffset Now = Live.At.AddHours(2);

    private const string LongName = "tia1611-a-plane-whose-folder-name-is-long-enough-to-be-cut-at-a-narrow-window-and-needs-its-whole-path-on-hover";

    private static FlightRow Flight(string name = LongName, FlightState state = FlightState.Flying) => new()
    {
        Code = "TIA1611",
        Repo = "tianwen",
        RepoPath = "/r/tianwen",
        Issue = 1611,
        Title = "Planets on the GPU",
        Branch = "flight/tia1611",
        Worktree = $"/r/tianwen/.claude/worktrees/{name}",
        Base = "origin/main",
        State = state,
        CreatedAt = Live.At,
    };

    private static LegRow[] Legs() =>
    [
        new()
        {
            Flight = "TIA1611", Name = "render", Order = 1, Goal = "Draw the planets from the GPU buffer.", DoneWhen = "The capture shows all eight.",
            State = LegState.Flying, Checklist = [new CheckItem { Text = "buffer", Done = true }, new CheckItem { Text = "shader" }],
        },
    ];

    private static FlightsScreen Screen(FlightRow flight, NodeMark? node = null)
    {
        var line = FlightLine.Build([flight], [], Now, Legs()).Single();
        return new FlightsScreen([node is null ? line : line with { Node = node }], "test", Now);
    }

    private static string? CaptureDir() =>
        Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS") is { Length: > 0 } a ? a
        : Environment.GetEnvironmentVariable("PILOT_TEST_CAPTURE") is { Length: > 0 } c ? Path.GetDirectoryName(c) : null;

    [Fact]
    public void CapturesOfAFlightsPageWithALongPlaneNameNarrowAndWideInBothPalettes()
    {
        var phase = Environment.GetEnvironmentVariable("PILOT_CAPTURE_PHASE") is { Length: > 0 } p ? p : "after";
        var dir = CaptureDir();
        var was = Palette.Current;
        try
        {
            foreach (var (name, night) in new[] { ("standard", false), ("night", true) })
            {
                foreach (var width in new[] { 760, 1600 })
                {
                    using var renderer = new RgbaImageRenderer((uint)width, 700);
                    var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
                    chrome.Night.On = night;
                    chrome.Flights.OnOpen = _ => { };
                    chrome.Flights.CopyText = _ => { };
                    var screen = Screen(Flight());
                    chrome.Show(PilotPage.Flights);
                    chrome.Flights.OpenDetail("TIA1611");
                    var bounds = new RectF32(0, 0, width, 700);
                    chrome.Render(new SessionsScreen([], "test", Now), screen, bounds);
                    chrome.Render(new SessionsScreen([], "test", Now), screen, bounds);
                    if (dir is not null)
                    {
                        Directory.CreateDirectory(dir);
                        File.WriteAllBytes(Path.Combine(dir, $"pil261-flight-{phase}-{name}-{width}.png"), SharpAstro.Png.PngWriter.Encode(renderer.Surface.Pixels, width, 700));
                    }
                }
            }
        }
        finally
        {
            Palette.Current = was;
        }
    }
}
