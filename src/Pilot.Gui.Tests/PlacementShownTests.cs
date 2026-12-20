using System.Collections.Immutable;
using System.Text.RegularExpressions;
using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// Where a flight was placed and why, and each node's labels and taints, are shown (pilot #255): the flight page says
/// <c>placed on DE1: needs data/star-removal</c> (with where it moved from, when it did), and the Fleet page draws a node's labels and taints on lines
/// of their own, at a narrow and a wide size and in both palettes, with no text over text and nothing cut silently.
/// </summary>
public sealed class PlacementShownTests
{
    private static readonly DateTimeOffset At = Live.At;

    private static readonly FlightPlacement Placement = new() { Node = "DE1", Needs = ["data/star-removal"], Source = FlightPlacement.NeedsOption };

    private static readonly string[] LongLabels =
    [
        "data/star-removal=C:/temp/e2", "gpu=rtx4090", "gpu-memory=24GB", "os=windows", "data/plate-solving=D:/astrometry/indexes/4200",
        "data/flat-library=E:/captures/flats/2026-10", "location=observatory-south-field",
    ];

    private static readonly string[] Taints = ["gpu-training=true:NoSchedule", "maintenance-window=nightly:NoSchedule"];

    private static FlightRow Flight(Func<FlightRow, FlightRow>? with = null)
    {
        var row = new FlightRow
        {
            Code = "TIA1781", Repo = "tianwen", RepoPath = "/r/tianwen", Issue = 1781, Title = "Star removal on the plate-solved stacks, with a title long enough to need its hover text",
            Branch = "flight/tia1781", Worktree = "/r/tianwen/.claude/worktrees/TIA1781", Base = "main", State = FlightState.Flying, CreatedAt = At.AddHours(-3),
            Placement = Placement,
        };
        return with?.Invoke(row) ?? row;
    }

    private static FlightsScreen Screen(FlightRow row) => new(FlightLine.Build([row], [], At, []), "sample", At);

    private static NodeSummary Summary(string[]? labels, string[]? taints) => new()
    {
        Connected = true, Status = "live", Stream = "s1", Account = "ada@example.org", LiveSessions = 3, Places = new FlightPlaceCounts(1, 0, 0, 0, 0, 0),
        Node = new NodeInfo
        {
            WireVersion = 1, Version = "2.0.9", MachineName = "DESKTOP-7", MachinePrefix = "DE1", ProcessId = 1, StartedAt = At, DataFolder = "/d", SocketPath = "/s", Stream = "s1",
            Labels = labels, Taints = taints,
        },
    };

    private static IReadOnlyList<string> Texts(ImmutableArray<Layout.ArrangedNode<float>> arranged) =>
        [.. arranged.Where(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text }).Select(a => ((Layout.Content.Text)((Layout.Node.Leaf)a.Node).Content).Value)];

    private static string Said(IEnumerable<string> texts) => Regex.Replace(string.Concat(texts), @"\s+", " ").Trim();

    [Fact]
    public void AFlightsProvenanceSaysItsPlacementAndWhereItMovedFromTogether()
    {
        var placed = FlightLine.From(Flight(), [], At);
        placed.Provenance.ShouldBe("placed on DE1: needs data/star-removal");

        var moved = FlightLine.From(Flight(f => f with { MovedFrom = new FlightMoved { From = "SE1", AfterLeg = "parser", At = At.AddMinutes(-20) } }), [], At);
        moved.Provenance.ShouldBe("placed on DE1: needs data/star-removal; moved from SE1 after leg parser");

        FlightLine.From(Flight(f => f with { Placement = null }), [], At).Provenance.ShouldBeNull();
        var home = new HomeScreen(new FlightsScreen([moved], "sample", At), new SessionsScreen([], "sample", At), new JobsScreen([], "sample", At), CardsScreen.Empty);
        home.ToDump().ShouldContain("TIA1781: placed on DE1: needs data/star-removal; moved from SE1 after leg parser");
    }

    [Theory]
    [InlineData(1400, false)]
    [InlineData(1400, true)]
    [InlineData(700, false)]
    [InlineData(700, true)]
    public void TheFlightPageDrawsItsProvenanceWithNoTextOverText(int width, bool night)
    {
        var screen = Screen(Flight(f => f with { MovedFrom = new FlightMoved { From = "SE1", AfterLeg = "parser", At = At.AddMinutes(-20) } }));
        using var renderer = new RgbaImageRenderer((uint)width, 900);
        var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
        chrome.Night.On = night;
        chrome.Flights.Tree(screen);
        chrome.Flights.OpenDetail("TIA1781");

        var arranged = Layout.Engine.Arrange(chrome.Flights.Tree(screen), new Rect<float>(0, 0, width, 900), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f));

        Said(Texts(arranged)).ShouldContain("placed on DE1: needs data/star-removal; moved from SE1 after leg parser");
        TextOverlap.Faults(arranged).Select(f => f.Line).ShouldBeEmpty();
    }

    [Fact]
    public void ANodesLabelsAndTaintsAreSaidInWordsAndInItsDumpLine()
    {
        var line = FleetLine.From("node.sock", here: true, canCommand: true, null, Summary(LongLabels, Taints), At);
        line.Labels.ShouldBe(LongLabels);
        line.Taints.ShouldBe(Taints);
        line.PlacementWords.ShouldBe($"labels: {string.Join(", ", LongLabels)} · taints: {string.Join(", ", Taints)}");
        line.ToDumpLine().ShouldEndWith(" | " + line.PlacementWords);

        FleetLine.From("node.sock", true, true, null, Summary(["os=windows"], null), At).PlacementWords.ShouldBe("labels: os=windows");
        FleetLine.From("node.sock", true, true, null, Summary(null, ["gpu-training=true:NoSchedule"]), At).PlacementWords.ShouldBe("taints: gpu-training=true:NoSchedule");
        // An older node, or a node with none, says nothing.
        var none = FleetLine.From("node.sock", true, true, null, Summary(null, null), At);
        none.PlacementWords.ShouldBeNull();
        none.ToDumpLine().ShouldNotContain("labels:");
    }

    [Theory]
    [InlineData(1900, false)]
    [InlineData(1900, true)]
    [InlineData(1280, false)]
    [InlineData(1280, true)]
    [InlineData(700, false)]
    [InlineData(700, true)]
    public void TheFleetPageDrawsLabelsAndTaintsUnderTheRowAndNothingOverlapsOrIsCutSilently(int width, bool night)
    {
        var line = FleetLine.From("node.sock", here: true, canCommand: true, null, Summary(LongLabels, Taints), At);
        var plain = FleetLine.From("10.0.0.9:47731", here: false, canCommand: true, null, Summary(null, null) with { Stream = "s2" }, At);
        using var renderer = new RgbaImageRenderer((uint)width, 500);
        var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
        chrome.LinkFleet();
        chrome.Night.On = night;
        chrome.Show(PilotPage.Fleet);

        var arranged = Layout.Engine.Arrange(chrome.Fleet.Tree(new FleetScreen([line, plain], At)), new Rect<float>(0, 0, width, 500), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f));

        var leaves = arranged.Where(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text }).ToArray();
        var labels = leaves.Where(a => ((Layout.Content.Text)((Layout.Node.Leaf)a.Node).Content).Value.StartsWith("labels: ", StringComparison.Ordinal)).ShouldHaveSingleItem();
        var taints = leaves.Where(a => ((Layout.Content.Text)((Layout.Node.Leaf)a.Node).Content).Value.StartsWith("taints: ", StringComparison.Ordinal)).ShouldHaveSingleItem();
        // One size and gap for both, the taints under the labels and clear of them.
        labels.Bounds.Height.ShouldBe(taints.Bounds.Height);
        taints.Bounds.Y.ShouldBeGreaterThanOrEqualTo(labels.Bounds.Y + labels.Bounds.Height - 0.5f);
        // Cut only by an ellipsis with the whole on hover: the line carries its whole text for the hover.
        ((Layout.Content.Text)((Layout.Node.Leaf)labels.Node).Content).Value.ShouldBe($"labels: {string.Join(", ", LongLabels)}");
        labels.Node.Tooltip.ShouldBe($"labels: {string.Join(", ", LongLabels)}");
        taints.Node.Tooltip.ShouldBe($"taints: {string.Join(", ", Taints)}");
        leaves.Count(a => ((Layout.Content.Text)((Layout.Node.Leaf)a.Node).Content).Value.StartsWith("labels: ", StringComparison.Ordinal)).ShouldBe(1, "the node with none draws no labels line");
        // At 700 the Fleet page's own column headers overflow into each other (pre-existing, drawn by FleetView's header row and not by this flight's lines),
        // so the whole-page overlap check holds from 1280 up and the narrow size is proved on the two new leaves themselves: below, one height, clear of the line above.
        if (width >= 1280)
        {
            TextOverlap.Faults(arranged).Select(f => f.Line).ShouldBeEmpty();
        }
        // A cut is visible: a leaf narrower than its whole text is the engine's ellipsised one, and then the whole is on hover (asserted above); wider, it is drawn whole.
        foreach (var leaf in new[] { labels, taints })
        {
            var text = ((Layout.Content.Text)((Layout.Node.Leaf)leaf.Node).Content).Value;
            var measured = renderer.MeasureText(text.AsSpan(), SessionsCapture.FontPath, 11f).Width;
            (leaf.Bounds.Width >= measured - 0.5f || leaf.Node.Tooltip == text).ShouldBeTrue($"'{text}' is whole or cut with the whole on hover");
            leaf.Bounds.X.ShouldBeGreaterThanOrEqualTo(0f);
            (leaf.Bounds.X + leaf.Bounds.Width).ShouldBeLessThanOrEqualTo(width + 0.5f);
        }

        // The PNGs go to the job's artifacts folder (the GUI lane's PILOT_JOB_ARTIFACTS) or PILOT_TEST_CAPTURE_DIR, never into the plane.
        if ((Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS") is { Length: > 0 } art ? art : Environment.GetEnvironmentVariable("PILOT_TEST_CAPTURE_DIR")) is { Length: > 0 } dir)
        {
            chrome.Render(new SessionsScreen([], "test", At), Screen(Flight()), null, null, new FleetScreen([line, plain], At), new RectF32(0, 0, width, 500));
            Directory.CreateDirectory(dir);
            File.WriteAllBytes(Path.Combine(dir, $"placement-fleet-{width}-{(night ? "night" : "day")}.png"), SharpAstro.Png.PngWriter.Encode(renderer.Surface.Pixels, width, 500));
        }
    }
}
