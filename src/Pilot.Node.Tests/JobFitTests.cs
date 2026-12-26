using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>PIL986: the pure judgement of whether a job fits beside the running ones, with no state, clock or process.</summary>
public sealed class JobFitTests
{
    private const long Gb = 1L << 30;

    private static JobFit.Need Heavy => new(3 * Gb + Gb / 2, 6, true);

    [Fact]
    public void AJobFitsAnEmptyMachineWithTheMarginLeft()
    {
        // 16 cores less the 2 of margin leave 14; 20 GB less the 1.5 GB margin leave 18.5.
        JobFit.Judge(Heavy, [], 20 * Gb, 16, 0).Fits.ShouldBeTrue();
    }

    [Fact]
    public void TheClaimsOfRunningJobsAreTakenOffTheFreeMemoryAndTheCores()
    {
        JobFit.Claim[] claims = [new(3 * Gb + Gb / 2, 6), new(3 * Gb + Gb / 2, 6)];

        var verdict = JobFit.Judge(Heavy, claims, 20 * Gb, 16, 0);

        verdict.Fits.ShouldBeFalse();
        verdict.Why.ShouldBe("needs ~3.5 GB and ~6 cores, 2 cores free");
    }

    [Fact]
    public void ShortMemoryIsNamedWithTheMemoryThatIsLeft()
    {
        var verdict = JobFit.Judge(Heavy, [], 4 * Gb, 16, 0);

        verdict.Fits.ShouldBeFalse();
        verdict.Why.ShouldBe("needs ~3.5 GB and ~6 cores, 2.5 GB free");
    }

    [Fact]
    public void MemoryTheJobsHaveYetToTakeIsNotFreeForAnother()
    {
        // 10 GB free, but a running job still claims 6 GB: 10 - 6 - 1.5 = 2.5 GB is all there is.
        JobFit.Judge(new JobFit.Need(4 * Gb, 1, true), [new JobFit.Claim(6 * Gb, 1)], 10 * Gb, 16, 0).Fits.ShouldBeFalse();
        JobFit.Judge(new JobFit.Need(2 * Gb, 1, true), [new JobFit.Claim(6 * Gb, 1)], 10 * Gb, 16, 0).Fits.ShouldBeTrue();
    }

    [Fact]
    public void WorkOutsidePilotThatIsTheCauseIsNamed()
    {
        var verdict = JobFit.Judge(Heavy, [new JobFit.Claim(Gb, 6)], 40 * Gb, 16, 9);

        verdict.Fits.ShouldBeFalse();
        verdict.Why.ShouldNotBeNull().ShouldContain("outside pilot");
    }

    [Fact]
    public void WorkOutsidePilotIsNotNamedWhenTheJobsOfPilotAloneTakeTheCores()
    {
        var verdict = JobFit.Judge(Heavy, [new JobFit.Claim(Gb, 12)], 40 * Gb, 16, 1);

        verdict.Fits.ShouldBeFalse();
        verdict.Why.ShouldNotBeNull().ShouldNotContain("outside pilot");
    }

    [Fact]
    public void ACoreMarginIsKeptFree()
    {
        JobFit.Judge(new JobFit.Need(Gb, 14, true), [], 40 * Gb, 16, 0).Fits.ShouldBeTrue();
        JobFit.Judge(new JobFit.Need(Gb, 15, true), [], 40 * Gb, 16, 0).Fits.ShouldBeFalse();
    }

    [Fact]
    public void AKindWithNoHistoryIsJudgedOnMemoryAloneAndSaysItHasNotRunBefore()
    {
        var floor = new JobFit.Need(8 * Gb, null, false);

        JobFit.Judge(floor, [], 20 * Gb, 4, 3).Fits.ShouldBeTrue();
        var verdict = JobFit.Judge(floor, [], 9 * Gb, 4, 0);
        verdict.Fits.ShouldBeFalse();
        verdict.Why.ShouldNotBeNull().ShouldStartWith("no CPU history yet, needs the floor of ~8.0 GB");
    }

    [Theory]
    [InlineData(1.6, 6.0, 4.6, 1.6)]    // measured: what it used lately, below the history
    [InlineData(9.0, 6.0, 2.0, 9.0)]    // and above it
    [InlineData(null, 6.0, 4.6, 6.0)]   // not measured: the history
    [InlineData(null, 6.0, 7.0, 7.0)]   // or the average when that is more
    [InlineData(null, null, 3.0, 3.0)]  // no history: the average
    [InlineData(null, null, null, 0.0)]
    public void ARunningJobIsBookedAtWhatItUsedLatelyOnceThatIsMeasured(double? recent, double? history, double? average, double booked)
    {
        JobFit.BookedCores(recent, history, average).ShouldBe(booked);
    }

    // PIL2120: which running jobs hold a job that does not fit.
    private static JobFit.Need Waiter => new(Gb, 5.2, true);

    private static JobFit.Claim[] Booked(params double[] cores) => [.. cores.Select(c => new JobFit.Claim(0, c))];

    [Fact]
    public void ShortOfMemoryEveryRunningJobIsAHolder()
    {
        JobFit.Holders(Waiter, Booked(1, 12), 1, 16, 12.6).ShouldBe([0, 1]);
    }

    [Fact]
    public void ShortOfCoresOnlyTheJobWhoseCoresWouldLetTheWaiterInIsAHolder()
    {
        JobFit.Holders(Waiter, Booked(1, 12), 40 * Gb, 16, 0).ShouldBe([1]);
    }

    [Fact]
    public void ACoreShortfallThatLoadOutsidePilotCausesHasNoHolder()
    {
        JobFit.Holders(Waiter, Booked(1), 40 * Gb, 16, 12.6).ShouldBeEmpty();
    }

    [Fact]
    public void JobsThatHoldTheWaiterOnlyTogetherAreNoHolders()
    {
        JobFit.Holders(new JobFit.Need(Gb, 10, true), Booked(5, 5), 40 * Gb, 16, 0).ShouldBeEmpty();
    }

    [Fact]
    public void AJobThatFitsHasNoHolder()
    {
        JobFit.Holders(Waiter, Booked(1), 40 * Gb, 16, 0).ShouldBeEmpty();
    }

    [Fact]
    public void TheVerdictSaysTheCoresOutsidePilotOnlyWhenTheyArePartOfTheShortfall()
    {
        var part = JobFit.Judge(Waiter, Booked(6), 40 * Gb, 16, 5);
        part.OutsideCores.ShouldBe(5);
        JobFit.Holders(Waiter, Booked(6), 40 * Gb, 16, 5).ShouldBe([0]);

        JobFit.Judge(Waiter, Booked(12), 40 * Gb, 16, 0).OutsideCores.ShouldBeNull();
    }

    [Theory]
    [InlineData(JobPriority.Normal, 50)]
    [InlineData(JobPriority.BelowNormal, 60)]
    [InlineData(JobPriority.Idle, 90)]
    public void OnlyOutsideLoadAtTheJobsPriorityOrHigherCounts(JobPriority priority, double counted)
    {
        var row = new Pilot.Contracts.MachineRow
        {
            SampledAt = DateTimeOffset.UnixEpoch, CpuPercent = 100, OwnedCpuPercent = 10, Cores = 16, MemoryUsed = 1, MemoryTotal = 2,
            OutsideIdleCpuPercent = 30, OutsideBelowNormalCpuPercent = 10,
        };

        JobFit.OutsidePercent(row, priority).ShouldBe(counted);
        // A row without the shares (an older node's, Linux) counts whole, one without pilot's own says nothing.
        JobFit.OutsidePercent(row with { OutsideIdleCpuPercent = null, OutsideBelowNormalCpuPercent = null }, priority).ShouldBe(90);
        JobFit.OutsidePercent(row with { OwnedCpuPercent = null }, priority).ShouldBeNull();
        // The shares are read apart from the total, so they may come to more than it.
        JobFit.OutsidePercent(row with { OutsideIdleCpuPercent = 100 }, JobPriority.Normal).ShouldBe(0);
    }

    [Fact]
    public void WhatCannotBeReadHoldsNothingBack()
    {
        JobFit.Judge(Heavy, [new JobFit.Claim(Gb, 6)], null, null, 0).Fits.ShouldBeTrue();
    }
}
