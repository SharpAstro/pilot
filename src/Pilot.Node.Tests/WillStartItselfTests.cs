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

    private void DoneLegs(LegState second = LegState.Done, PackageWait? hold = null)
    {
        _state.PutLeg(new LegRow { Flight = "PIL9", Name = "leg1", Order = 1, Goal = "g", DoneWhen = "d", State = LegState.Done });
        _state.PutLeg(new LegRow { Flight = "PIL9", Name = "leg2", Order = 2, Goal = "g", DoneWhen = "d", State = second, Hold = hold });
    }

    [Fact]
    public void TheNodeOpensThePrOfAFlightWithEveryLegDoneAndNoPr()
    {
        Fly();
        DoneLegs();

        _legs.OpensPrItself("PIL9").ShouldBeTrue();
    }

    [Theory]
    [InlineData(LegState.Planned)]
    [InlineData(LegState.Flying)]
    [InlineData(LegState.Failed)]
    public void ALegNotDoneKeepsTheNodeFromOpeningThePr(LegState second)
    {
        Fly();
        DoneLegs(second);

        _legs.OpensPrItself("PIL9").ShouldBeFalse();
    }

    [Fact]
    public void ALegHeldForAPackageKeepsTheNodeFromOpeningThePr()
    {
        Fly();
        DoneLegs(hold: new PackageWait { Id = "Some.Pkg", Line = "1.0", Producer = "SharpAstro/Other#1", Since = At });

        _legs.OpensPrItself("PIL9").ShouldBeFalse();
    }

    [Fact]
    public void AFlightWithNoLegsIsNotOpenedByTheNode()
    {
        Fly();

        _legs.OpensPrItself("PIL9").ShouldBeFalse();
        _legs.OpensPrItself("PIL404").ShouldBeFalse();
    }

    [Fact]
    public void AFlightWithAPrOpenIsNotOpenedAgain()
    {
        Fly();
        DoneLegs();
        _state.PutFlight(_state.Flights().Single(f => f.Code == "PIL9") with { PullRequest = 5 });

        _legs.OpensPrItself("PIL9").ShouldBeFalse();
    }

    [Fact]
    public void AHeldOrMovingFlightOrANodeInMaintenanceOpensNoPr()
    {
        Fly(hold: new FlightOnHold { Reason = "owner", Since = At, By = "owner" });
        DoneLegs();
        _legs.OpensPrItself("PIL9").ShouldBeFalse();

        _state.PutFlight(_state.Flights().Single(f => f.Code == "PIL9") with { OnHold = null, MoveUnknown = new FlightMoveUnknown { To = "DE1", Endpoint = "de1:7000", Since = At } });
        _legs.OpensPrItself("PIL9").ShouldBeFalse();

        _state.PutFlight(_state.Flights().Single(f => f.Code == "PIL9") with { MoveUnknown = null });
        _legs.OpensPrItself("PIL9").ShouldBeTrue();
        _legs.Models = new RoleModels(NodeSettings.With(new NodeSettings(), NodeSettings.MaintenanceKey, ["on"]).Settings.ShouldNotBeNull());
        _legs.OpensPrItself("PIL9").ShouldBeFalse();
    }

    [Fact]
    public void APendingOverlapAnswerOrAReadyToLayCardKeepsTheNodeFromOpeningThePr()
    {
        Fly(overlaps: [new OverlapRow { Other = "PIL2", Pick = Verbs.OverlapPickFold, Why = "same goal", Answer = OverlapAnswer.Pending, At = At }]);
        DoneLegs();
        _legs.OpensPrItself("PIL9").ShouldBeFalse();

        _state.PutFlight(_state.Flights().Single(f => f.Code == "PIL9") with { Overlaps = [] });
        _legs.OpensPrItself("PIL9").ShouldBeTrue();
        _state.RaiseCard(CardBin.ForYou, LegCommander.ReadyToLayKind, Verbs.FlightTarget("PIL9"), "PIL9 is ready to lay", "removed", []);
        _legs.OpensPrItself("PIL9").ShouldBeFalse();
    }
}
