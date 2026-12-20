using Pilot.Commands;
using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>#259: both status outputs print when a flight was opened, each leg's times and the ETA with its basis, in the zone given.</summary>
public sealed class StatusFlightDatesTests
{
    // Mon 14 Dec 2026, 12:00 UTC is 14:00 in the fixed zone (UTC+2).
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.CreateCustomTimeZone("test", TimeSpan.FromHours(2), "test", "test");

    private static FlightRow Flight(FlightState state = FlightState.Flying) => new()
    {
        Code = "PIL1", Repo = "o/r", RepoPath = "r", Issue = 1, Branch = "flight/pil1", Worktree = "w", Base = "main",
        State = state, CreatedAt = Now.AddHours(-5),
    };

    private static LegRow Leg(int order, LegState state, DateTimeOffset? started = null, DateTimeOffset? finished = null) => new()
    {
        Flight = "PIL1", Name = "leg" + order, Order = order, Goal = "g", DoneWhen = "d", State = state, StartedAt = started, FinishedAt = finished,
    };

    private static SnapshotEvent Snapshot(FlightRow flight, params LegRow[] legs) => new()
    {
        Seq = 1, At = Now, Stream = "s", Notes = [], Cards = [], Sessions = [], Flights = [flight], Legs = legs,
    };

    private static string[] Texts(SnapshotEvent snapshot) =>
        [PilotCommand.Status(snapshot, zone: Zone, now: Now), StatusMarkdown.Build(snapshot, zone: Zone, now: Now)];

    private static readonly LegRow[] OneDoneOneFlyingOnePlanned =
    [
        Leg(1, LegState.Done, Now.AddHours(-3), Now.AddHours(-3).AddMinutes(48)),
        Leg(2, LegState.Flying, Now.AddMinutes(-10)),
        Leg(3, LegState.Planned),
    ];

    [Fact]
    public void BothOutputsPrintTheOpenedMomentInTheZone()
    {
        foreach (var text in Texts(Snapshot(Flight(), OneDoneOneFlyingOnePlanned)))
        {
            text.ShouldContain("opened Mon 14 Dec 09:00");
        }
    }

    [Fact]
    public void BothOutputsPrintADoneLegsStartAndFinishAndAFlyingLegsStart()
    {
        var snapshot = Snapshot(Flight(), OneDoneOneFlyingOnePlanned);

        var text = PilotCommand.Status(snapshot, zone: Zone, now: Now);
        text.ShouldContain("started 11:00 · finished 11:48, took 48 m");
        text.ShouldContain("started 13:50");

        var table = StatusMarkdown.Build(snapshot, zone: Zone, now: Now).Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
        table.ShouldContain(l => l.Contains("| Started | Finished |"));
        table.Single(l => l.StartsWith("| 1 |")).ShouldEndWith("| 11:00 | 11:48, took 48 m |");
        table.Single(l => l.StartsWith("| 2 |")).ShouldEndWith("| 13:50 |  |");
        table.Single(l => l.StartsWith("| 3 |")).ShouldEndWith("|  |  |");
    }

    [Fact]
    public void ADoneLegWithNoStartFillsOnlyTheFinishedCellAndTheTextSaysOnlyWhenItFinished()
    {
        // Both outputs read FlightEtas.LegTimeParts, so they agree on a done leg the node never saw start.
        var snapshot = Snapshot(Flight(), Leg(1, LegState.Done, finished: Now.AddHours(-3).AddMinutes(48)), Leg(2, LegState.Planned));

        var text = PilotCommand.Status(snapshot, zone: Zone, now: Now);
        text.ShouldContain("finished 11:48");
        text.ShouldNotContain("started");
        text.ShouldNotContain("took");

        var table = StatusMarkdown.Build(snapshot, zone: Zone, now: Now).Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
        table.Single(l => l.StartsWith("| 1 |")).ShouldEndWith("|  | 11:48 |");
    }

    [Fact]
    public void BothOutputsPrintTheEtaWithItsBasisForAFlightWithATimedDoneLegAndLegsLeft()
    {
        // Pace 48 m; one flying for 10 m (38 m to go) and one planned: 14:00 local + 38 m + 48 m = 15:26.
        foreach (var text in Texts(Snapshot(Flight(), OneDoneOneFlyingOnePlanned)))
        {
            text.ShouldContain("ETA 15:26 · 1 of 3 legs done, about 48 m a leg");
            text.ShouldContain("not waits, review or merge");
        }
    }

    [Fact]
    public void TheEtaLineIsOnALineOfItsOwnUnderThePlaneLineInTheTextOutput()
    {
        var lines = PilotCommand.Status(Snapshot(Flight(), OneDoneOneFlyingOnePlanned), zone: Zone, now: Now).Split('\n').Select(l => l.TrimEnd('\r')).ToList();

        var plane = lines.FindIndex(l => l.StartsWith("  plane "));
        // Placement and doing lines, when a flight has them, come first; this flight has neither.
        lines[plane + 1].ShouldStartWith("  opened ");
        lines[plane + 2].ShouldStartWith("  ETA ");
    }

    [Fact]
    public void NoEtaLineForAFlightWithNoLegDoneOrALandedOne()
    {
        foreach (var snapshot in new[]
        {
            Snapshot(Flight(), Leg(1, LegState.Flying, Now.AddMinutes(-5)), Leg(2, LegState.Planned)),
            Snapshot(Flight(FlightState.Landed), Leg(1, LegState.Done, Now.AddHours(-3), Now.AddHours(-2)), Leg(2, LegState.Planned)),
        })
        {
            foreach (var text in new[] { PilotCommand.Status(snapshot, all: true, zone: Zone, now: Now), StatusMarkdown.Build(snapshot, all: true, zone: Zone, now: Now) })
            {
                text.ShouldContain("opened Mon 14 Dec 09:00");
                text.ShouldNotContain("ETA");
            }
        }
    }
}
