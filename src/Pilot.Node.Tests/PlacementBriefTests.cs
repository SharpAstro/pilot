using Pilot.Commands;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A placed flight's worker, validator and planner are told which node it was placed on, what it needs and the values of the labels those needs read on
/// this machine, so a path a need names is looked for here (TIA1781's validator looked for C:/temp/e2 on the wrong node, pilot #255); an unplaced flight
/// is told nothing of it, and <c>pilot status</c> says the placement on the flight's line.
/// </summary>
public class PlacementBriefTests
{
    private static readonly FlightRow Placed = new()
    {
        Code = "TIA1781", Repo = "tianwen", RepoPath = "/r/tianwen", Issue = 1781, Branch = "flight/tia1781", Worktree = "/w/TIA1781", Base = "origin/main",
        State = FlightState.Flying, CreatedAt = DateTimeOffset.UnixEpoch, Title = "Star removal",
        Placement = new FlightPlacement { Node = "DE1", Needs = ["data/star-removal"], Source = FlightPlacement.NeedsOption },
    };

    private static readonly LegRow Leg = new() { Flight = "TIA1781", Name = "one", Order = 1, Goal = "g", DoneWhen = "d", State = LegState.Planned };

    private static readonly Dictionary<string, string> Labels = new() { ["data/star-removal"] = "C:/temp/e2", ["gpu"] = "rtx4090", ["os"] = "windows" };

    private const string Told = "This flight was placed on DE1 because it needs data/star-removal.";
    private const string Values = "On this machine data/star-removal=C:/temp/e2: look for the paths its needs name here, never on another node, and never reach another node with `pilot run --node` for them.";

    private static string[] Briefs3(FlightRow flight, IReadOnlyDictionary<string, string>? labels) =>
    [
        Briefs.For(flight, Leg, [Leg], nodeLabels: labels),
        Briefs.Validate(flight, Leg, [Leg], "pilot", nodeLabels: labels),
        Briefs.Plan(flight, [Leg], "pilot", nodeLabels: labels),
    ];

    [Fact]
    public void TheWorkerValidatorAndPlannerOfAPlacedFlightAreToldItsNodeItsNeedsAndThisMachinesValues()
    {
        foreach (var brief in Briefs3(Placed, Labels))
        {
            brief.ShouldContain(Told);
            brief.ShouldContain(Values);
            // Only the labels its needs read: the other labels of the node are not its business.
            brief.ShouldNotContain("rtx4090");
        }
    }

    [Fact]
    public void AnUnplacedFlightIsToldNothingOfPlacement()
    {
        foreach (var brief in Briefs3(Placed with { Placement = null }, Labels))
        {
            brief.ShouldNotContain("was placed on");
            brief.ShouldNotContain("Where this flight was placed");
        }
    }

    [Fact]
    public void ANeedWithNoLabelHereIsStillToldToBeLookedForOnThisMachine()
    {
        foreach (var brief in Briefs3(Placed, new Dictionary<string, string> { ["os"] = "windows" }))
        {
            brief.ShouldContain(Told);
            brief.ShouldContain("Look for the paths its needs name on this machine, never on another node");
            brief.ShouldNotContain("On this machine data/star-removal=");
        }
    }

    [Fact]
    public void AFlightPlacedByOnAloneIsToldTheNodeAndWhatPlacedIt()
    {
        var onOnly = Placed with { Placement = new FlightPlacement { Node = "DE1", Source = FlightPlacement.OnOption } };
        foreach (var brief in Briefs3(onOnly, Labels))
        {
            brief.ShouldContain("This flight was placed on DE1 (--on).");
        }
    }

    [Fact]
    public void PilotStatusSaysThePlacementOnTheFlightsLineAndNothingForAnUnplacedOne()
    {
        var snapshot = new SnapshotEvent
        {
            Seq = 1, At = DateTimeOffset.UnixEpoch, Stream = "s", Notes = [], Sessions = [], Flights = [Placed],
        };

        var lines = StatusMarkdown.Build(snapshot).Split('\n');

        lines.Where(l => l.Contains("plane `/w/TIA1781`", StringComparison.Ordinal)).ShouldHaveSingleItem()
            .ShouldContain("placed on DE1: needs data/star-removal");
        StatusMarkdown.Build(snapshot with { Flights = [Placed with { Placement = null }] }).ShouldNotContain("placed on");
    }

    [Fact]
    public void PlainPilotStatusSaysThePlacementUnderTheFlightsLineAndNothingForAnUnplacedOne()
    {
        var snapshot = new SnapshotEvent
        {
            Seq = 1, At = DateTimeOffset.UnixEpoch, Stream = "s", Notes = [], Sessions = [], Flights = [Placed],
        };

        PilotCommand.Status(snapshot).ShouldContain("placed on DE1: needs data/star-removal");
        PilotCommand.Status(snapshot with { Flights = [Placed with { Placement = null }] }).ShouldNotContain("placed on");
    }
}
