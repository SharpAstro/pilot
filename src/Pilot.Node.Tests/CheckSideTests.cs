using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>PIL987: which side a leg's check runs on, as one pure choice over numbers and words.</summary>
public sealed class CheckSideTests
{
    private static readonly CiCapacity.Verdict Room = new(true, "CI has 9 of 16 free");
    private static readonly CiCapacity.Verdict Full = new(false, "CI full (16 of 16 in use)");

    private static CheckSide.Inputs Auto(TimeSpan? slowest = null, string? waits = null, string? notCovered = null) => new(true, slowest, waits, notCovered);

    [Fact]
    public void ALongCheckGoesToCiWhenTheReservationIsGiven()
    {
        var inputs = Auto(slowest: TimeSpan.FromMinutes(12));
        CheckSide.WantsCi(inputs).ShouldBeTrue();
        var choice = CheckSide.Decide(inputs, Room);
        choice.OnCi.ShouldBeTrue();
        choice.Words.ShouldBe("on CI: CI has 9 of 16 free (its slowest pass took 12 min)");
    }

    [Fact]
    public void ACheckThatWouldWaitHereGoesToCiWhenTheReservationIsGiven()
    {
        var inputs = Auto(slowest: TimeSpan.FromMinutes(2), waits: "needs ~3.5 GB, 1.2 GB free");
        CheckSide.WantsCi(inputs).ShouldBeTrue();
        CheckSide.Decide(inputs, Room).Words.ShouldBe("on CI: CI has 9 of 16 free (it would wait here (needs ~3.5 GB, 1.2 GB free))");
    }

    [Fact]
    public void ALongCheckRunsHereWhenCiIsFull()
    {
        var choice = CheckSide.Decide(Auto(slowest: TimeSpan.FromMinutes(10)), Full);
        choice.OnCi.ShouldBeFalse();
        choice.Words.ShouldBe("here: CI full (16 of 16 in use), run here (its slowest pass took 10 min)");
    }

    [Fact]
    public void AShortCheckThatStartsAtOnceRunsHereAndAsksForNothing()
    {
        var inputs = Auto(slowest: TimeSpan.FromMinutes(3));
        CheckSide.WantsCi(inputs).ShouldBeFalse();
        CheckSide.Decide(inputs, null).Words.ShouldBe("here: its slowest pass took 3 min, under 10 min, and it starts at once");
    }

    [Fact]
    public void NoHistoryIsNotLong()
    {
        CheckSide.IsLong(null).ShouldBeFalse();
        CheckSide.WantsCi(Auto()).ShouldBeFalse();
        CheckSide.Decide(Auto(), null).Words.ShouldStartWith("here: it has no passes yet");
    }

    [Fact]
    public void AFixedMaxJobsNeverAsksForARoomAndRunsHere()
    {
        var inputs = new CheckSide.Inputs(false, TimeSpan.FromHours(1), "busy", null);
        CheckSide.WantsCi(inputs).ShouldBeFalse();
        CheckSide.Decide(inputs, Room).OnCi.ShouldBeFalse();
    }

    [Fact]
    public void ACheckCiCannotRunStaysHereWhateverTheRoom()
    {
        var inputs = Auto(slowest: TimeSpan.FromHours(1), notCovered: "no PR is open and dotnet.yml has no workflow_dispatch");
        CheckSide.WantsCi(inputs).ShouldBeFalse();
        var choice = CheckSide.Decide(inputs, Room);
        choice.OnCi.ShouldBeFalse();
        choice.Words.ShouldBe("here: no PR is open and dotnet.yml has no workflow_dispatch");
    }

    [Fact]
    public void ALongCheckWithNoAnswerFromTheKeeperRunsHere() =>
        CheckSide.Decide(Auto(slowest: TimeSpan.FromMinutes(30)), null).OnCi.ShouldBeFalse();
}
