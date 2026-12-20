using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>#259: a flight's ETA is the legs left at the pace of the timed done legs, over fixed times and a fixed zone, with no clock and no process.</summary>
public sealed class FlightEtaTests
{
    // Mon 14 Dec 2026, 12:00 UTC is 14:00 in the fixed zone (UTC+2).
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.CreateCustomTimeZone("test", TimeSpan.FromHours(2), "test", "test");

    private static FlightRow Flight(FlightState state = FlightState.Flying) => new()
    {
        Code = "PIL1", Repo = "o/r", RepoPath = "r", Issue = 1, Branch = "flight/pil1", Worktree = "w", Base = "main",
        State = state, CreatedAt = Now.AddHours(-5),
    };

    private static LegRow Done(int order, int minutes, bool started = true) => new()
    {
        Flight = "PIL1", Name = "l" + order, Order = order, Goal = "g", DoneWhen = "d", State = LegState.Done,
        StartedAt = started ? Now.AddHours(-4).AddMinutes(order * 100) : null,
        FinishedAt = Now.AddHours(-4).AddMinutes(order * 100 + minutes),
    };

    private static LegRow Planned(int order) => new() { Flight = "PIL1", Name = "l" + order, Order = order, Goal = "g", DoneWhen = "d", State = LegState.Planned };

    private static LegRow Flying(int order, int flownMinutes) =>
        Planned(order) with { State = LegState.Flying, StartedAt = Now.AddMinutes(-flownMinutes) };

    [Fact]
    public void ThePaceIsTheMeanOfTheTimedDoneLegsAndPlannedLegsAreCountedFromNow()
    {
        var eta = FlightEtas.Of(Flight(), [Done(1, 40), Done(2, 60), Planned(3), Planned(4)], Now).ShouldNotBeNull();

        eta.Pace.ShouldBe(TimeSpan.FromMinutes(50));
        eta.At.ShouldBe(Now.AddMinutes(100));
        (eta.Done, eta.Total, eta.Left).ShouldBe((2, 4, 2));
    }

    [Fact]
    public void TheFlyingLegsElapsedTimeIsTakenOffItsShare()
    {
        var eta = FlightEtas.Of(Flight(), [Done(1, 60), Flying(2, 20), Planned(3)], Now).ShouldNotBeNull();

        eta.At.ShouldBe(Now.AddMinutes(60 + 40));
        eta.Left.ShouldBe(2);
    }

    [Fact]
    public void AFlyingLegPastThePaceAddsNothingAndTheEtaIsNeverBeforeNow()
    {
        FlightEtas.Of(Flight(), [Done(1, 60), Flying(2, 90)], Now).ShouldNotBeNull().At.ShouldBe(Now);
        FlightEtas.Of(Flight(), [Done(1, 60), Flying(2, 90), Planned(3)], Now).ShouldNotBeNull().At.ShouldBe(Now.AddMinutes(60));
    }

    [Fact]
    public void ADoneLegWithoutAStartIsLeftOutOfThePaceButStillCountsAsDone()
    {
        var eta = FlightEtas.Of(Flight(), [Done(1, 10, started: false), Done(2, 60), Planned(3)], Now).ShouldNotBeNull();

        eta.Pace.ShouldBe(TimeSpan.FromMinutes(60));
        eta.Done.ShouldBe(2);
        eta.At.ShouldBe(Now.AddMinutes(60));
    }

    [Fact]
    public void OtherFlightsLegsAreNotRead()
    {
        var other = Done(1, 600) with { Flight = "PIL2" };

        FlightEtas.Of(Flight(), [other, Done(1, 30), Planned(2)], Now).ShouldNotBeNull().Pace.ShouldBe(TimeSpan.FromMinutes(30));
    }

    [Fact]
    public void ALandedFoldedOrMovedFlightHasNoEtaAndNothingToSayWhy()
    {
        LegRow[] legs = [Done(1, 30), Planned(2)];
        foreach (var flight in new[]
        {
            Flight(FlightState.Landed),
            Flight(FlightState.Landed) with { FoldedInto = "PIL9" },
            Flight(FlightState.Landed) with { MovedTo = new FlightMovedTo { To = "DE1", At = Now } },
        })
        {
            FlightEtas.Of(flight, legs, Now).ShouldBeNull();
            FlightEtas.Why(flight, legs, Now).ShouldBeNull();
        }
    }

    [Fact]
    public void AnOnHoldFlightHasNoEtaAndSaysItIsOnHold()
    {
        var flight = Flight() with { OnHold = new FlightOnHold { Reason = "r", Since = Now, By = "seb" } };
        LegRow[] legs = [Done(1, 30), Planned(2)];

        FlightEtas.Of(flight, legs, Now).ShouldBeNull();
        FlightEtas.Why(flight, legs, Now).ShouldBe("on hold");
    }

    [Fact]
    public void AFlightWithAFailedLegHasNoEtaAndSaysALegFailed()
    {
        LegRow[] legs = [Done(1, 30), Planned(2) with { State = LegState.Failed }, Planned(3)];

        FlightEtas.Of(Flight(), legs, Now).ShouldBeNull();
        FlightEtas.Why(Flight(), legs, Now).ShouldBe("a leg failed");
    }

    [Fact]
    public void AFlightWithNoTimedDoneLegHasNoEtaAndSaysNoLegIsDoneYet()
    {
        LegRow[][] cases = [[Planned(1), Planned(2)], [Flying(1, 5), Planned(2)], [Done(1, 30, started: false), Planned(2)]];
        foreach (var legs in cases)
        {
            FlightEtas.Of(Flight(), legs, Now).ShouldBeNull();
            FlightEtas.Why(Flight(), legs, Now).ShouldBe("no leg done yet");
        }
    }

    [Fact]
    public void AFlightWithEveryLegDoneHasNoEtaAndNothingToSayWhy()
    {
        LegRow[] legs = [Done(1, 30), Done(2, 30)];

        FlightEtas.Of(Flight(), legs, Now).ShouldBeNull();
        FlightEtas.Why(Flight(), legs, Now).ShouldBeNull();
    }

    [Fact]
    public void TheLineSaysTheEtaItsBasisAndWhatItLeavesOut()
    {
        var line = FlightEtas.LineOf(Flight(), [Done(1, 48), Done(2, 48), Planned(3), Planned(4)], Now, Zone).ShouldNotBeNull();

        line.ShouldBe("ETA 15:36 · 2 of 4 legs done, about 48 m a leg; legs' own time only, not waits, review or merge");
    }

    [Fact]
    public void ADifferentLocalDayThanNowIsShownWithItsDay()
    {
        // 12:00 UTC + 14 h is 02:00 UTC on the 15th, 04:00 local: another day than now (14:00 on the 14th).
        var line = FlightEtas.LineOf(Flight(), [Done(1, 420), Planned(2), Planned(3)], Now, Zone).ShouldNotBeNull();

        line.ShouldStartWith("ETA Tue 15 Dec 04:00 · ");
        FlightEtas.LegTimes(Done(1, 48) with { StartedAt = Now.AddDays(-1), FinishedAt = Now.AddDays(-1).AddMinutes(48) }, Now, Zone)
            .ShouldBe("started Sun 13 Dec 14:00 · finished Sun 13 Dec 14:48, took 48 m");
    }

    [Fact]
    public void TheOpenedLineAndALegsTimesSayTheMomentsInTheZone()
    {
        FlightEtas.Opened(Flight(), Now, Zone).ShouldBe("opened Mon 14 Dec 09:00");
        var started = Now.AddMinutes(-50);

        FlightEtas.LegTimes(Done(1, 48) with { StartedAt = started, FinishedAt = started.AddMinutes(48) }, Now, Zone).ShouldBe("started 13:10 · finished 13:58, took 48 m");
        FlightEtas.LegTimes(Flying(2, 50), Now, Zone).ShouldBe("started 13:10");
        FlightEtas.LegTimes(Planned(3), Now, Zone).ShouldBeNull();
    }
}
