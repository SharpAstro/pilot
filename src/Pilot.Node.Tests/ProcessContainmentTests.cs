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
    public void OnlyAnAppliedLimitCountsAsHeldAndAnUnheldOneIsSaidWithWhatItWas()
    {
        ProcessContainment.Held(LimitStatus.Applied).ShouldBeTrue();
        ProcessContainment.Held(LimitStatus.NotApplied).ShouldBeFalse();
        ProcessContainment.Held(LimitStatus.NotAvailable).ShouldBeFalse();
        ProcessContainment.Line("check x", "background: not available (no nice)")
            .ShouldBe("containment: check x: background: not available (no nice)");
    }

    private static ContainmentReport Report(params LimitOutcome[] outcomes) => new() { Outcomes = [.. outcomes] };

    private static readonly LimitOutcome Applied = new() { Limit = ContainedLimit.DiesWithParent, Status = LimitStatus.Applied };
    private static readonly LimitOutcome NotApplied = new() { Limit = ContainedLimit.DiesWithParent, Status = LimitStatus.NotApplied, Reason = "refused" };
    private static readonly LimitOutcome NotAvailable = new() { Limit = ContainedLimit.Background, Status = LimitStatus.NotAvailable, Reason = "no nice" };

    [Fact]
    public void AReportGivesOneLinePerUnheldLimitAndNoneForAnAppliedOne()
    {
        var lines = ProcessContainment.UnheldLines("check x", Report(Applied, NotApplied, NotAvailable));
        lines.Count.ShouldBe(2);
        lines.ShouldAllBe(l => l.StartsWith("containment: check x: "));
        lines[0].ShouldBe(ProcessContainment.Line("check x", NotApplied.ToString()));
        lines[1].ShouldBe(ProcessContainment.Line("check x", NotAvailable.ToString()));
    }

    [Fact]
    public void AnAllAppliedReportGivesNoLines()
    {
        ProcessContainment.UnheldLines("check x", Report(Applied)).ShouldBeEmpty();
    }

    [Fact]
    public void LogWritesTheUnheldLinesAndNothingWithoutALog()
    {
        var report = Report(Applied, NotApplied, NotAvailable);
        using var writer = new StringWriter();
        ProcessContainment.Log(writer, "check x", report);
        writer.ToString().Split(writer.NewLine, StringSplitOptions.RemoveEmptyEntries)
            .ShouldBe(ProcessContainment.UnheldLines("check x", report));

        Should.NotThrow(() => ProcessContainment.Log(null, "check x", report));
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
            await process.WaitForExitAsync(Ct).WaitAsync(TimeSpan.FromSeconds(60), Ct); // budget: a real pwsh sleeper ended by the job's kill on a loaded machine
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
