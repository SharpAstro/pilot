using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// #263: a leg's check showed only running, passed or failed. A running test job now counts each test's result line and says done of total,
/// the total being what the last run of the same command counted; an ended one keeps its own summary's total.
/// </summary>
public sealed class TestProgressTests
{
    private static TestProgress Read(params string[] lines)
    {
        var progress = new TestProgress();
        foreach (var line in lines)
        {
            progress.Read(line);
        }
        return progress;
    }

    [Fact]
    public void EachTestsResultLineCountsAndTheSummaryIsTheTotal()
    {
        var progress = Read(
            "[xUnit.net 00:00:02.41]   Starting:    Pilot.Gui.Tests",
            "  Passed Pilot.Gui.Tests.A.One [5 ms]",
            "  Failed Pilot.Gui.Tests.A.Two [60 ms]",
            "  Error Message:",
            "   Shouldly.ShouldAssertException : texts",
            "  Skipped Pilot.Gui.Tests.A.Three [1 ms]",
            "Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 364 ms - Pilot.Gui.Tests.dll (net10.0)");

        progress.Done.ShouldBe(3);
        progress.Total.ShouldBe(1);
    }

    [Fact]
    public void TheTotalTestsLinesOfSeveralAssembliesAddUpAndWinOverTheShortSummary()
    {
        var progress = Read(
            "  Passed A.B.C [1 ms]",
            "Test Run Successful.",
            "Total tests: 107",
            "     Passed: 107",
            "Passed!  - Failed: 0, Passed: 107, Skipped: 0, Total: 107",
            "Test Run Successful.",
            "Total tests: 496",
            "     Passed: 496");

        progress.Total.ShouldBe(603);
        progress.Done.ShouldBe(1, "the summary's Passed: lines are no test's result");
    }

    [Fact]
    public void ARunCutShortHasNoTotal()
    {
        Read("  Passed A.B.C [1 ms]").Total.ShouldBeNull();
    }

    private static JobRow Job(string id, string command, JobState state, int? total, DateTimeOffset? ended) => new()
    {
        Id = id, Command = command, Cwd = "/r", State = state, LogPath = "/r/" + id + ".log", Timeout = TimeSpan.FromMinutes(30),
        StartedAt = DateTimeOffset.UnixEpoch, EndedAt = ended, TestsTotal = total,
    };

    [Fact]
    public void TheExpectedTotalIsTheLastEndedRunOfTheSameCommandThatReadItsSummary()
    {
        const string command = "dotnet test src/Pilot.Node.Tests --no-build --filter Category=Invariant";
        var at = DateTimeOffset.UnixEpoch;
        JobRow[] jobs =
        [
            Job("j1", command, JobState.Succeeded, 480, at.AddHours(1)),
            Job("j2", command, JobState.Failed, 496, at.AddHours(2)),
            Job("j3", command, JobState.Cancelled, null, at.AddHours(3)),
            Job("j4", "dotnet test src/Pilot.Gui.Tests --no-build", JobState.Succeeded, 107, at.AddHours(4)),
            Job("j5", command, JobState.Running, 496, null),
        ];

        TestProgress.Expected(jobs, command).ShouldBe(496);
        TestProgress.Expected(jobs, "dotnet test other").ShouldBeNull();
    }

    [Fact]
    public void ARunningJobSaysDoneOfTotalAndOnlyDonePastItOrWithoutOne()
    {
        var running = Job("j9", "dotnet test", JobState.Running, 496, null);

        (running with { TestsDone = 0 }).ProgressSoFar().ShouldBeNull();
        (running with { TestsDone = 312 }).ProgressSoFar().ShouldBe("312/496 tests");
        (running with { TestsDone = 500 }).ProgressSoFar().ShouldBe("500 tests");
        (running with { TestsDone = 12, TestsTotal = null }).ProgressSoFar().ShouldBe("12 tests");
        (running with { State = JobState.Succeeded, TestsDone = 496 }).ProgressSoFar().ShouldBeNull();
    }
}
