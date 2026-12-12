using DIR.Lib;
using Pilot.Contracts;
using Pilot.Ui;
using SharpAstro.Png;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// PIL1780, the "before": Home's Queue as it is today, one row per flight with its reason on each row. The four scenarios of the issue are
/// rendered at a narrow and a wide size in the Standard palette and with the Night switch (pilot has no light palette: Standard is its day
/// palette, Night its dark one), and the time of a Home frame with 60 queued flights is measured against none queued, so the grouped Queue of
/// the next leg is compared with these. The scenario builders are internal so that leg's tests reuse them. PNGs and the frame-time line go
/// to the job's artifacts folder (PILOT_JOB_ARTIFACTS) or a temp folder, never the plane.
/// </summary>
public sealed class HomeQueueCaptureTests
{
    internal static readonly DateTimeOffset Now = Live.At.AddHours(2);

    internal const string Limit71 = "held, at the latest until 10:50: the 5-hour window is 71 % spent (the limit is 100 %)";
    internal const string Limit98 = "held, at the latest until 10:50: the 5-hour window is 98 % spent (the limit is 100 %)";
    internal const string StartGate = "held at the start gate until 10:50: the 5-hour window is 98 % spent (the limit is 100 %), so no new worker starts before the window resets";
    internal const string OpusSlot = "waiting for an Opus slot: 3 of 3 flying: pil437 admission-views worker, pil461 chat-say-close worker, pil501 fix-waits reviewer on LE1; peers not counted: SE1 did not answer within 3 s";
    internal const string Connected = "waiting for PIL1700 (connected): its package is not on nuget.org yet, so this flight cannot start";

    internal static readonly NodeMark Se1 = new("se1", "se1", "SE1", true);
    internal static readonly NodeMark De1 = new("de1", "de1:7700", "DE1", false);

    internal static FlightRow Flight(int i, string reason, IssuePriority? level = null, bool queuedAt = true) => new()
    {
        Code = $"PIL{1700 + i}", Repo = "pilot", RepoPath = "/r/pilot", Issue = 1700 + i,
        Title = $"Flight {i}: the queue says a hold's reason once for all the flights it holds, not once per flight, whatever the title's length",
        Branch = $"flight/pil{1700 + i}", Worktree = $"/w/pil{1700 + i}", Base = "origin/main", State = FlightState.Flying,
        CreatedAt = Live.At.AddMinutes(i), Queued = reason, QueuedAt = queuedAt ? Now.AddMinutes(-1 - i % 25) : null,
        HasPriorityField = level is not null, IssuePriority = level,
    };

    internal static AdmissionRow Admission() => new()
    {
        OpusCount = 3, OpusCap = 3, OneFlightPerRepo = true, Counted = ["pil437 worker", "pil461 worker", "pil501 reviewer on LE1"],
    };

    private static FlightsScreen Screen(FlightRow[] flights, NodeMark? node = null)
    {
        var admission = Admission();
        var lines = FlightLine.Build(flights, [], Now, [], admission);
        if (node is not null)
        {
            lines = [.. lines.Select(l => l with { Node = node })];
        }
        return new FlightsScreen(lines, "test", Now) { Admission = admission };
    }

    internal static FlightsScreen TwoGroups() =>
        Screen([.. Enumerable.Range(0, 9).Select(i => Flight(i, i < 5 ? Limit71 : Limit98, i == 1 ? IssuePriority.High : null))], Se1);

    internal static FlightsScreen OneGroup() =>
        Screen([.. Enumerable.Range(0, 6).Select(i => Flight(i, Limit98, i == 0 ? IssuePriority.Urgent : null))]);

    internal static FlightsScreen MixedReasons() =>
        Screen([Flight(0, StartGate, IssuePriority.Urgent), Flight(1, OpusSlot), Flight(2, Connected, IssuePriority.Medium), Flight(3, OpusSlot, IssuePriority.High), Flight(4, StartGate, queuedAt: false), Flight(5, Connected)]);

    /// <summary>More queued flights than <see cref="HomeScreen.MaxChips"/>, on a few reasons.</summary>
    internal static FlightsScreen ManyQueued() =>
        Screen([.. Enumerable.Range(0, HomeScreen.MaxChips + 8).Select(i => Flight(i, (i % 4) switch { 0 => Limit71, 1 => OpusSlot, 2 => Limit98, _ => Connected }, i % 7 == 0 ? IssuePriority.High : null))]);

    /// <summary>Sixty queued flights on three or four reasons over two nodes, each line marked with its node.</summary>
    internal static FlightsScreen Sixty(bool queued)
    {
        var reasons = new[] { Limit71, Limit98, OpusSlot, Connected };
        var flights = Enumerable.Range(0, 60).Select(i => Flight(i, reasons[i % reasons.Length], i % 9 == 0 ? IssuePriority.High : null)).ToArray();
        var admission = Admission();
        var lines = FlightLine.Build(flights.Select(f => queued ? f : f with { Queued = null, QueuedAt = null }), [], Now, [], admission);
        return new FlightsScreen([.. lines.Select((l, i) => l with { Node = i % 2 == 0 ? Se1 : De1 })], "test", Now) { Admission = admission };
    }

    private static string Folder() =>
        Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS") is { Length: > 0 } given
            ? Directory.CreateDirectory(given).FullName
            : Directory.CreateTempSubdirectory("pilot-home-queue-").FullName;

    private static bool IsTemp(string folder) => Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS") is not { Length: > 0 };

    public static TheoryData<string> Scenarios => ["two-groups", "one-group", "mixed-reasons", "many-queued"];

    [Theory]
    [MemberData(nameof(Scenarios))]
    public void HomeQueueIsCapturedAtANarrowAndAWideSizeInTheStandardPaletteAndWithTheNightSwitch(string scenario)
    {
        var screen = scenario switch { "two-groups" => TwoGroups(), "one-group" => OneGroup(), "mixed-reasons" => MixedReasons(), _ => ManyQueued() };
        var folder = Folder();
        try
        {
            foreach (var (width, height) in new[] { (760, 640), (1600, 900) })
            {
                foreach (var night in new[] { false, true })
                {
                    using var renderer = new RgbaImageRenderer((uint)width, (uint)height);
                    var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
                    chrome.Play.ShowEverything();
                    chrome.Night.On = night;
                    chrome.Show(PilotPage.Home);
                    chrome.Render(new SessionsScreen([], "test", Now), screen, CardsScreen.Empty, new JobsScreen([], "test", Now), null, null, new RectF32(0, 0, width, height));
                    var png = Path.Combine(folder, $"home-{scenario}-{width}-{(night ? "night" : "standard")}.png");
                    File.WriteAllBytes(png, PngWriter.Encode(renderer.Surface.Pixels, width, height));
                    File.ReadAllBytes(png).Take(4).ShouldBe(new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G' });
                }
            }
        }
        finally
        {
            if (IsTemp(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
    }

    [Fact]
    public void AHomeFrameWithSixtyFlightsQueuedIsRecordedAgainstNoneQueued()
    {
        var (withQueue, without) = FrameTiming.BestFrameMsOf(PilotPage.Home, FlightsViewMode.Canvas, Sixty(queued: true), Sixty(queued: false));
        var line = $"home queue: 60 queued {withQueue:F1} ms, none {without:F1} ms";
        TestContext.Current.SendDiagnosticMessage(line);
        if (Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS") is { Length: > 0 } artifacts)
        {
            File.AppendAllText(Path.Combine(Directory.CreateDirectory(artifacts).FullName, "home-queue-frame-times.txt"), line + Environment.NewLine);
        }

        // The same generous budget as AdmissionViewsTests; the number is for the comparison, not a tighter bound.
        withQueue.ShouldBeLessThan(AdmissionViewsTests.FrameBudgetMs);
    }
}
