using Pilot.Contracts;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>The rounds a leg flew are kept by <see cref="NodeState.PutLeg"/>, whoever changes the leg (#2172).</summary>
public sealed class LegRoundsTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

    private readonly ManualTime _time = new(Start);
    private readonly InMemoryJournal _journal = new();
    private readonly NodeState _state;

    public LegRoundsTests()
    {
        _state = new NodeState(_journal, _time);
        _state.PutLeg(new LegRow { Flight = "TIA1", Name = "parser", Order = 1, Goal = "g", DoneWhen = "d", State = LegState.Flying, StartedAt = Start });
    }

    private LegRow Leg => _state.Legs("TIA1").Single();

    private DateTimeOffset Now => _time.GetUtcNow();

    private void Hour() => _time.Advance(TimeSpan.FromHours(1));

    private static LegRound Round(int from, int to) => new() { From = Start.AddHours(from), To = Start.AddHours(to) };

    private void Land() => _state.PutLeg(Leg with { State = LegState.Done, FinishedAt = Now });

    private void Fly() => _state.PutLeg(Leg with { State = LegState.Flying, StartedAt = Now, FinishedAt = null });

    [Fact]
    public void ALegDoneAndStartedAgainKeepsTheFirstRound()
    {
        Hour();
        Land();
        Hour();
        Fly();

        Leg.Rounds.ShouldBe([Round(0, 1)]);
    }

    [Fact]
    public void AFlyingLegStartedAgainEndsItsRoundThen()
    {
        Hour();
        Fly();

        Leg.Rounds.ShouldBe([Round(0, 1)]);
    }

    [Fact]
    public void ARoundEndsAtTheFinishWhenThatLiesInTheRound()
    {
        Hour();
        Hour();
        _state.PutLeg(Leg with { State = LegState.Done, FinishedAt = Start.AddHours(1) });

        Leg.Rounds.ShouldBe([Round(0, 1)]);
    }

    [Fact]
    public void AHoldThatPutsTheLegBackToPlannedEndsItsRound()
    {
        Hour();
        _state.PutLeg(Leg with { State = LegState.Planned });
        Hour();
        Fly();

        Leg.Rounds.ShouldBe([Round(0, 1)]);
    }

    [Fact]
    public void ALegPutBackAsFlyingWithTheSameStartGoesOnWithThatRound()
    {
        var flying = Leg;
        Hour();
        _state.PutLeg(flying with { State = LegState.Done, FinishedAt = Now });
        _state.PutLeg(flying);

        Leg.Rounds.ShouldBeEmpty();
    }

    [Fact]
    public void APutFromAnOlderCopyLosesNoRound()
    {
        var older = Leg;
        Hour();
        Land();
        Hour();
        _state.PutLeg(older with { State = LegState.Done, FinishedAt = Now, Report = "late" });

        Leg.Rounds.ShouldBe([Round(0, 1)]);
        Leg.Report.ShouldBe("late");
    }

    [Fact]
    public void ALegPlannedAgainStartsWithNoRounds()
    {
        Hour();
        Land();
        _state.PutLeg(new LegRow { Flight = "TIA1", Name = "parser", Order = 1, Goal = "g2", DoneWhen = "d", State = LegState.Planned });

        Leg.Rounds.ShouldBeEmpty();
    }

    [Fact]
    public void ARowHoldingMoreRoundsIsTaken()
    {
        _state.PutLeg(Leg with { Rounds = [Round(-2, -1)] });

        Leg.Rounds.ShouldBe([Round(-2, -1)]);
    }

    [Fact]
    public void AnUnchangedPutMakesNoEvent()
    {
        var older = Leg;
        Hour();
        Fly();
        var seq = _state.Snapshot().Seq;

        _state.PutLeg(Leg);
        _state.PutLeg(Leg with { Rounds = older.Rounds });

        _state.Snapshot().Seq.ShouldBe(seq);
    }

    [Fact]
    public void TheRoundsAreReadBackFromTheJournal()
    {
        Hour();
        Land();
        Hour();
        Fly();

        var again = new NodeState(_journal, _time);

        again.Legs("TIA1").Single().Rounds.ShouldBe([Round(0, 1)]);
    }
}
