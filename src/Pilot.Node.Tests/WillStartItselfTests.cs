using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>Whether the sweep will start a planned leg itself (#1691): in memory, on the fake git, no process.</summary>
public sealed class WillStartItselfTests : LegCommanderTestsBase
{
    private static readonly DateTimeOffset At = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    public WillStartItselfTests() => _legs.Models = new RoleModels(null);

    private void Fly(FlightState state = FlightState.Flying, FlightOnHold? hold = null, OverlapRow[]? overlaps = null)
        => _state.PutFlight(new FlightRow
        {
            Code = "PIL9", Repo = "pilot", RepoPath = @"C:\r", Issue = 9, Branch = "flight/pil9", Worktree = @"C:\r", Base = "main",
            State = state, CreatedAt = At, OnHold = hold, Overlaps = overlaps ?? [],
        });

    private void Legs(LegValidation validation = LegValidation.None)
    {
        _state.PutLeg(new LegRow { Flight = "PIL9", Name = "leg1", Order = 1, Goal = "g", DoneWhen = "d", State = LegState.Planned, Validation = validation });
        _state.PutLeg(new LegRow { Flight = "PIL9", Name = "leg2", Order = 2, Goal = "g", DoneWhen = "d", State = LegState.Planned });
    }

    [Fact]
    public void AFlyingFlightsFirstPlannedLegIsStartedByTheNode()
    {
        Fly();
        Legs();

        _legs.WillStartItself("PIL9", "leg1").ShouldBeTrue();
    }

    [Fact]
    public void ALaterLegIsNotTheOneTheNodeStartsNow()
    {
        Fly();
        Legs();

        _legs.WillStartItself("PIL9", "leg2").ShouldBeFalse();
    }

    [Fact]
    public void AnUnknownFlightIsNotStarted()
    {
        _legs.WillStartItself("PIL404", "leg1").ShouldBeFalse();
    }

    [Fact]
    public void AHeldFlightIsNotStartedByTheNode()
    {
        Fly(hold: new FlightOnHold { Reason = "owner", Since = At, By = "owner" });
        Legs();

        _legs.WillStartItself("PIL9", "leg1").ShouldBeFalse();
    }

    [Fact]
    public void AFlightThatIsNotFlyingIsNotStartedByTheNode()
    {
        Fly(FlightState.Held);
        Legs();

        _legs.WillStartItself("PIL9", "leg1").ShouldBeFalse();
    }

    [Theory]
    [InlineData(LegValidation.Pending)]
    [InlineData(LegValidation.NoGo)]
    public void ALegWhoseValidatorIsReadingItOrSaidNoGoIsNotStartedByTheNode(LegValidation validation)
    {
        Fly();
        Legs(validation);

        _legs.WillStartItself("PIL9", "leg1").ShouldBeFalse();
    }

    [Fact]
    public void AFlightWhoseMoveIsNotSettledIsNotStartedByTheNode()
    {
        // The sweep asks about the move and starts nothing (AdvanceAsync's SettleMoveAsync branch).
        Fly();
        Legs();
        _state.PutFlight(_state.Flights().Single(f => f.Code == "PIL9") with { MoveUnknown = new FlightMoveUnknown { To = "DE1", Endpoint = "de1:7000", Since = At } });

        _legs.WillStartItself("PIL9", "leg1").ShouldBeFalse();
    }

    [Fact]
    public void ANodeInMaintenanceStartsNoLegItself()
    {
        // In maintenance the sweep moves a flight or holds its next leg (InMaintenanceAsync), and starts none.
        _legs.Models = new RoleModels(NodeSettings.With(new NodeSettings(), NodeSettings.MaintenanceKey, ["on"]).Settings.ShouldNotBeNull());
        Fly();
        Legs();

        _legs.WillStartItself("PIL9", "leg1").ShouldBeFalse();
    }

    [Fact]
    public void APendingOverlapAnswerKeepsTheNodeFromStartingTheLeg()
    {
        Fly(overlaps: [new OverlapRow { Other = "PIL2", Pick = Verbs.OverlapPickFold, Why = "same goal", Answer = OverlapAnswer.Pending, At = At }]);
        Legs();

        _legs.WillStartItself("PIL9", "leg1").ShouldBeFalse();
    }
}
