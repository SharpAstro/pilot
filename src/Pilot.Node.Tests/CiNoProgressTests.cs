using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>PIL987: the no-progress rule of <see cref="CiBudgets"/>, in memory: N red runs in a row whose failures never got fixed stop a flight.</summary>
public sealed class CiNoProgressTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    // Newest first, as RedStreak gives them: run ids count up with time.
    private static CiRun Red(long id, string workflow = "CI") =>
        GhAnswers.CiRun(id, 1, "failure", workflow, started: Now.AddHours(-3), completedAt: Now.AddMinutes(-60 + id));

    private static List<CiRun> Runs(params long[] ids) => [.. ids.Select(i => Red(i))];

    private static Dictionary<long, IReadOnlySet<string>> Failures(params (long Run, string[] Tests)[] rows) =>
        rows.ToDictionary(r => r.Run, r => (IReadOnlySet<string>)r.Tests.ToHashSet(StringComparer.Ordinal));

    [Fact]
    public void NRunsWithTheSameFailuresStopTheFlightAndNameTheRunsAndTheFailures()
    {
        var stop = CiBudgets.NoProgress(Runs(3, 2, 1), 3, Failures((1, ["A", "B"]), (2, ["A", "B"]), (3, ["A", "B"]))).ShouldNotBeNull();

        stop.Runs.Select(r => r.Id).ShouldBe([3L, 2, 1]);
        stop.Failures.ShouldBe(["A", "B"]);
        var why = CiBudgets.NoProgressWhy(stop);
        why.ShouldContain("run 1, 2, 3");
        why.ShouldContain("A; B");
    }

    [Fact]
    public void ALaterRunMayFailMoreAsLongAsEveryFailureOfTheOldestIsStillThere()
    {
        CiBudgets.NoProgress(Runs(3, 2, 1), 3, Failures((1, ["A"]), (2, ["A", "C"]), (3, ["A", "B", "C"]))).ShouldNotBeNull();
    }

    [Fact]
    public void FailuresThatDifferBecauseAnEarlierOneWasFixedDoNotStopIt()
    {
        CiBudgets.NoProgress(Runs(3, 2, 1), 3, Failures((1, ["A", "B"]), (2, ["A", "B"]), (3, ["B"]))).ShouldBeNull();
        CiBudgets.NoProgress(Runs(3, 2, 1), 3, Failures((1, ["A"]), (2, ["B"]), (3, ["C"]))).ShouldBeNull();
    }

    [Fact]
    public void OnlyTheNewestNRunsCountSoAnOlderFixedFailureDoesNotHideTheStop()
    {
        // Run 1 had X, which run 2 fixed; runs 2 to 4 all fail A: three in a row.
        var stop = CiBudgets.NoProgress(Runs(4, 3, 2, 1), 3, Failures((1, ["X"]), (2, ["A"]), (3, ["A"]), (4, ["A"]))).ShouldNotBeNull();
        stop.Runs.Select(r => r.Id).ShouldBe([4L, 3, 2]);
    }

    [Fact]
    public void ARunWithNoKnownFailuresNeverCountsTowardTheN()
    {
        // Run 2's log could not be read: it is skipped, and two known runs are fewer than three.
        CiBudgets.NoProgress(Runs(3, 2, 1), 3, Failures((1, ["A"]), (3, ["A"]))).ShouldBeNull();
        CiBudgets.NoProgress(Runs(3, 2, 1), 3, Failures((1, ["A"]), (2, []), (3, ["A"]))).ShouldBeNull();
        // With a fourth run known it is three known ones.
        CiBudgets.NoProgress(Runs(4, 3, 2, 1), 3, Failures((1, ["A"]), (3, ["A"]), (4, ["A"]))).ShouldNotBeNull();
    }

    [Fact]
    public void FewerThanNRunsStopNothing()
    {
        CiBudgets.NoProgress(Runs(2, 1), 3, Failures((1, ["A"]), (2, ["A"]))).ShouldBeNull();
        CiBudgets.NoProgress(Runs(2, 1), 2, Failures((1, ["A"]), (2, ["A"]))).ShouldNotBeNull();
    }

    [Fact]
    public void TheCountedRedRunsLeaveOutNoModelRunsAndRunsFinishedBeforeTheLastContinue()
    {
        CiRun[] runs = [Red(4), Red(3), Red(2), Red(1)];

        CiBudgets.CountedRedRuns(runs, new HashSet<long> { 3 }, null).Select(r => r.Id).ShouldBe([4L, 2, 1]);
        CiBudgets.CountedRedRuns(runs, null, Now.AddMinutes(-60 + 2)).Select(r => r.Id).ShouldBe([4L, 3]);
    }

    [Fact]
    public void AnotherWorkflowsRunsAreNotMixedIn()
    {
        var redRuns = CiBudgets.CountedRedRuns([Red(3), Red(2, "Lint"), Red(1)], null, null);
        redRuns.Select(r => r.Id).ShouldBe([3L, 1], "the caller groups by workflow; Lint is its own group, so the two CI runs are all it passes");
        redRuns.Count.ShouldBe(2);
    }

    [Fact]
    public void FailureNamesComeFromTestsThenCompilerErrorsAndNumbersAndPathsAreTakenOut()
    {
        var log = "build\\tBuild\\t2026-12-01T10:00:00.0000000Z src/Foo.cs(12,5): error CS0103: The name 'x' does not exist in the current context [/home/r/Foo.csproj]\\n"
            .Replace("\\t", "\t").Replace("\\n", "\n");
        var again = log.Replace("(12,5)", "(40,9)", StringComparison.Ordinal);

        FailureSignature.BuildErrors(log).ShouldBe(FailureSignature.BuildErrors(again));
        FailureSignature.BuildErrors(log).ShouldHaveSingleItem().ShouldStartWith("error CS");
        FailureSignature.BuildErrors("all fine").ShouldBeEmpty();
    }
}
