using System.Diagnostics;
using Node.Lib.Processes;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>PIL1494: a check is held through Node.Lib's ContainedProcess; the helper turns a priority into its limits and says what did not hold.</summary>
public sealed class ProcessContainmentTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void BelowNormalAsksForBackgroundAndEveryPriorityDiesWithTheParent()
    {
        var limits = ProcessContainment.LimitsFor(JobPriority.BelowNormal);
        limits.DiesWithParent.ShouldBeTrue();
        limits.Background.ShouldBeTrue();
    }

    [Theory]
    [InlineData(JobPriority.Idle)]
    [InlineData(JobPriority.Normal)]
    public void IdleAndNormalNeverAskForBackgroundSoAnIdleShellIsNotRaised(JobPriority priority)
    {
        var limits = ProcessContainment.LimitsFor(priority);
        limits.DiesWithParent.ShouldBeTrue();
        limits.Background.ShouldBeFalse();
    }

    [Fact]
    public void OnlyTheLimitsThatDidNotHoldAreSaidAndTheNodeLogCarriesThem()
    {
        var report = new ContainmentReport(
            [
                new LimitOutcome(ContainedLimit.DiesWithParent, LimitStatus.Applied, null),
                new LimitOutcome(ContainedLimit.Background, LimitStatus.NotAvailable, "no nice"),
            ], false, false);
        var lines = ProcessContainment.UnheldLines("check x", report);
        lines.Count.ShouldBe(1);
        lines[0].ShouldStartWith("containment: check x: ");
        lines[0].ShouldContain("no nice");

        var log = new StringWriter();
        ProcessContainment.Log(log, "check x", report);
        log.ToString().ShouldContain("no nice");
        ProcessContainment.Log(null, "check x", report);
    }

    private static Process SpawnSleeper()
    {
        var start = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("pwsh") { ArgumentList = { "-NoProfile", "-Command", "Start-Sleep 60" } }
            : new ProcessStartInfo("sleep") { ArgumentList = { "60" } };
        start.UseShellExecute = false;
        start.CreateNoWindow = true;
        return Process.Start(start)!;
    }

    [Fact(Timeout = 240_000)]
    [Trait("Category", "Slow")] // starts a real sleeping process (job object / process table)
    public async Task ADisposedContainmentWithoutTheReleaseStillEndsTheProcess()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "dies-with-parent after Contain is a Windows job object (Linux reports it NotAvailable)");
        using var process = SpawnSleeper();
        try
        {
            // Contain disposes the Process it is given: it gets its own.
            var contained = ContainedProcess.Contain(Process.GetProcessById(process.Id), ProcessContainment.LimitsFor(JobPriority.BelowNormal));
            contained.Report.Of(ContainedLimit.DiesWithParent)!.Status.ShouldBe(LimitStatus.Applied);
            contained.Dispose();
            await process.WaitForExitAsync(Ct).WaitAsync(TimeSpan.FromSeconds(60), Ct);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
    }

    [Fact(Timeout = 240_000)]
    [Trait("Category", "Slow")] // starts a real sleeping process (job object / process table)
    public async Task AReleasedContainmentLetsTheProcessOutliveItsDisposal()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "release after Contain is a Windows job object (Linux reports it NotAvailable)");
        using var process = SpawnSleeper();
        try
        {
            var contained = ContainedProcess.Contain(Process.GetProcessById(process.Id), ProcessContainment.LimitsFor(JobPriority.BelowNormal));
            contained.Release();
            contained.Dispose();
            await Task.Delay(1500, Ct);
            process.HasExited.ShouldBeFalse();
        }
        finally
        {
            process.Kill(entireProcessTree: true);
        }
    }
}
