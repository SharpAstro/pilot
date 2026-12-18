using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>The CI capacity count (PIL987): what is counted, whose jobs they are, what is free for flights and the words that say it. Fakes and a fake clock only.</summary>
public sealed class CiCapacityTests
{
    internal sealed class FakeTime(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static readonly DateTimeOffset T0 = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);

    private static CiCapacity.Count CountOf(int queue, int flights, int other = 0) => new(T0,
    [
        new CiCapacity.LiveRun("O/r", 1, "gh-readonly-queue/main/pr-1", "a", "merge_group", queue, CiCapacity.Owner.QueueAndMain),
        new CiCapacity.LiveRun("O/r", 2, "flight/X1", "b", "pull_request", flights, CiCapacity.Owner.Flight),
        new CiCapacity.LiveRun("O/r", 3, "someone", "c", "pull_request", other, CiCapacity.Owner.Other),
    ]);

    [Theory]
    [InlineData("merge_group", "gh-readonly-queue/main/pr-3-abc", CiCapacity.Owner.QueueAndMain)]
    [InlineData("push", "main", CiCapacity.Owner.QueueAndMain)]
    [InlineData("pull_request", "main", CiCapacity.Owner.Other)]
    [InlineData("pull_request", "flight/PIL987", CiCapacity.Owner.Flight)]
    [InlineData("push", "flight/PIL987", CiCapacity.Owner.Flight)]
    [InlineData("pull_request", "dependabot/nuget/x", CiCapacity.Owner.Other)]
    public void RunsAreSortedIntoTheQueuesAndMainsAFlightsAndOthers(string @event, string branch, CiCapacity.Owner expected) =>
        CiCapacity.Classify(@event, branch, "main").ShouldBe(expected);

    [Fact]
    public void AliveRunCountsItsLiveJobsOrWhatAPastRunSaysItWillRun()
    {
        CiCapacity.JobsToFinish(3, 0, null).ShouldBe(3);
        // GitHub lists no job before the jobs it needs are done: a past run of 11 jobs, 2 done and 1 live stand for 9.
        CiCapacity.JobsToFinish(1, 2, 11).ShouldBe(9);
        // More live than the past run says: the live ones count.
        CiCapacity.JobsToFinish(8, 6, 11).ShouldBe(8);
    }

    [Fact]
    public void QueueJobsBesideFlightJobsLeaveTheSmallerRoomAndNeverTheQueuesOwn()
    {
        var count = CountOf(queue: 5, flights: 12);
        count.Total.ShouldBe(17);
        // The share leaves 4, the 20 jobs leave 3: 3, whichever is smaller.
        CiCapacity.Free(count, 16, 0).ShouldBe(3);
        CiCapacity.Free(CountOf(0, 12), 16, 0).ShouldBe(4);
        CiCapacity.Free(count, 16, 2).ShouldBe(1);
        CiCapacity.Free(CountOf(20, 0), 16, 0).ShouldBe(0);
    }

    [Fact]
    public void OtherJobsCountOnlyInTheTotal()
    {
        var count = CountOf(queue: 0, flights: 4, other: 14);
        count.Flights.ShouldBe(4);
        CiCapacity.Free(count, 16, 0).ShouldBe(2);
    }

    [Fact]
    public void TheWordsSayTheRoomOrThatItIsFull()
    {
        var now = T0;
        CiCapacity.Judge(2, CountOf(2, 5), now, 16, 0).Words.ShouldBe("CI has 11 of 16 free");
        var full = CiCapacity.Judge(1, CountOf(0, 16), now, 16, 0);
        full.Fits.ShouldBeFalse();
        full.Words.ShouldBe("CI full (16 of 16 in use)");
        CiCapacity.Judge(5, CountOf(5, 12), now, 16, 0).Words.ShouldBe("CI has 3 of 16 free, the run needs 5 jobs");
    }

    [Fact]
    public void FullSaysWhichBoundIsFullTheFlightsShareOrGitHubs()
    {
        CiCapacity.Judge(1, CountOf(0, 12), T0, 16, 4).Words.ShouldBe("CI full (16 of 16 in use)", "the flights' jobs and the reserved fill the share");
        var github = CiCapacity.Judge(1, CountOf(queue: 4, flights: 6, other: 10), T0, 16, 0);
        github.Fits.ShouldBeFalse();
        github.Words.ShouldBe("CI full (20 of 20 jobs in use, 6 of them flights')");
        CiCapacity.Line(CountOf(4, 6, 10), T0, 16, 0).ShouldStartWith("CI full (20 of 20 jobs in use, 6 of them flights'): 6 flight");
    }

    [Fact]
    public void ACountThatIsMissingOrOlderThanTwoMinutesIsNoCount()
    {
        CiCapacity.Judge(1, null, T0, 16, 0).ShouldBe(new CiCapacity.Verdict(false, "the CI count could not be read"));
        CiCapacity.Judge(1, CountOf(0, 0), T0.AddSeconds(119), 16, 0).Fits.ShouldBeTrue();
        CiCapacity.Judge(1, CountOf(0, 0), T0.AddSeconds(121), 16, 0).Words.ShouldBe(CiCapacity.Unreadable);
    }

    [Fact]
    public void ARunNeedingMoreThanTheShareIsLetThroughOnlyWithNoOtherFlightJobLive()
    {
        CiCapacity.Judge(18, CountOf(0, 0), T0, 16, 0).Fits.ShouldBeTrue();
        CiCapacity.Judge(18, CountOf(0, 1), T0, 16, 0).Fits.ShouldBeFalse();
        CiCapacity.Judge(18, CountOf(0, 0), T0, 16, 3).Fits.ShouldBeFalse();
        // Queue and other jobs are no flight jobs.
        CiCapacity.Judge(18, CountOf(3, 0, 2), T0, 16, 0).Fits.ShouldBeTrue();
    }

    [Fact]
    public void TheStatusLineSaysTheRoomTheKindsOfJobsAndTheAge()
    {
        CiCapacity.Line(CountOf(2, 5, 1), T0.AddSeconds(40), 16, 0).ShouldBe("CI has 11 of 16 free: 5 flight, 2 queue and main, 1 other jobs of 20, read 40 s ago");
        CiCapacity.Line(CountOf(2, 5), T0.AddMinutes(5), 16, 0).ShouldStartWith("the CI count could not be read (last read 5 min ago");
    }

    [Fact]
    public void ReposRunsAndJobsAreReadFromTheRecordedAnswers()
    {
        var repos = GhCli.ParseCiRepos(GhRecordingTests.Recording("ci-count", "repos")).ShouldNotBeNull();
        repos[0].ShouldBe(new CiRepo("SharpAstro/pilot", "main", DateTimeOffset.Parse("2026-12-17T22:38:56Z")));
        var runs = GhCli.ParseCiCountRuns(GhRecordingTests.Recording("ci-count", "runs")).ShouldNotBeNull();
        runs.Length.ShouldBe(3);
        runs[1].Event.ShouldBe("merge_group");
        runs[1].Live.ShouldBeFalse();
        runs[0].WorkflowId.ShouldBeGreaterThan(0);
        var jobs = GhCli.ParseCiCountJobs(GhRecordingTests.Recording("ci-count", "jobs")).ShouldNotBeNull();
        jobs.Length.ShouldBe(4);
        jobs.ShouldAllBe(j => !j.SelfHosted && !j.Live);
        GhCli.ParseCiCountJobs("""{"jobs":[{"status":"queued","conclusion":null,"labels":["self-hosted","linux"]}]}""").ShouldHaveSingleItem().SelfHosted.ShouldBeTrue();
        GhCli.ParseCiRepos("not json").ShouldBeNull();
        GhCli.ParseCiCountRuns("{}").ShouldBeNull();
        GhCli.ParseCiCountJobs("[]").ShouldBeNull();
    }

    private static (CiCountReader Reader, FakeGitHub Github, FakeTime Time) Reading()
    {
        var time = new FakeTime(T0);
        var github = new FakeGitHub
        {
            CiRepos = [new CiRepo("O/r", "main", T0.AddHours(-1)), new CiRepo("O/idle", "main", T0.AddDays(-3))],
        };
        return (new CiCountReader(github, time), github, time);
    }

    private static CiCountJob Job(string status, string? conclusion = null, bool self = false) => new(status, conclusion, self);

    [Fact]
    public async Task TheCountSortsLiveRunsAndLeavesOutSelfHostedJobsAndIdleRepos()
    {
        var (reader, github, _) = Reading();
        github.CiRunsByRepo["O/r"] =
        [
            new CiCountRun(10, 1, "merge_group", "gh-readonly-queue/main/pr-1", "h1", "in_progress"),
            new CiCountRun(11, 1, "pull_request", "flight/X1", "h2", "queued"),
            new CiCountRun(12, 1, "push", "main", "h3", "completed"),
        ];
        github.CiJobsByRun[10] = [Job("in_progress"), Job("queued"), Job("completed", "success")];
        github.CiJobsByRun[11] = [Job("queued"), Job("queued"), Job("queued", self: true)];
        var count = (await reader.CountAsync("O", CancellationToken.None)).ShouldNotBeNull();
        count.QueueAndMain.ShouldBe(2);
        count.Flights.ShouldBe(2);
        count.Total.ShouldBe(4);
        // The idle repo (pushed 3 days ago) was never asked for its runs.
        github.CiCalls.ShouldBe(1 + 1 + 2);
    }

    [Fact]
    public async Task ALiveRunCountsWhatAPastRunOfItsWorkflowSaysItWillRun()
    {
        var (reader, github, _) = Reading();
        github.CiRunsByRepo["O/r"] =
        [
            new CiCountRun(20, 7, "pull_request", "flight/X1", "h2", "in_progress"),
            new CiCountRun(19, 7, "pull_request", "flight/X1", "h0", "completed"),
        ];
        // The live run lists 1 live job and 2 done; the past run had 10 jobs of which 1 was skipped.
        github.CiJobsByRun[20] = [Job("in_progress"), Job("completed", "success"), Job("completed", "success")];
        github.CiJobsByRun[19] = [.. Enumerable.Range(0, 9).Select(_ => Job("completed", "success")), Job("completed", "skipped")];
        var count = (await reader.CountAsync("O", CancellationToken.None)).ShouldNotBeNull();
        count.Flights.ShouldBe(9 - 2);
    }

    [Fact]
    public async Task AReadIsMadeOnceInThirtySecondsAndSharedByCallersThatAskTogether()
    {
        var (reader, github, time) = Reading();
        github.CiRunsByRepo["O/r"] = [];
        var both = await Task.WhenAll(reader.CountAsync("O", CancellationToken.None), reader.CountAsync("O", CancellationToken.None));
        both[0].ShouldBeSameAs(both[1]);
        github.CiCalls.ShouldBe(2);
        time.Now = T0.AddSeconds(29);
        (await reader.CountAsync("O", CancellationToken.None)).ShouldBeSameAs(both[0]);
        github.CiCalls.ShouldBe(2);
        time.Now = T0.AddSeconds(31);
        (await reader.CountAsync("O", CancellationToken.None)).ShouldNotBeSameAs(both[0]);
        // The repo list is kept 10 minutes: only the runs were read again.
        github.CiCalls.ShouldBe(3);
    }

    [Fact]
    public async Task AReadGitHubRefusedIsNoCountAndIsNotAskedAgainWithinThirtySeconds()
    {
        var (reader, github, time) = Reading();
        // No runs scripted for O/r: GitHub refused.
        (await reader.CountAsync("O", CancellationToken.None)).ShouldBeNull();
        var calls = github.CiCalls;
        (await reader.CountAsync("O", CancellationToken.None)).ShouldBeNull();
        github.CiCalls.ShouldBe(calls);
        reader.Latest.ShouldBeNull();
        github.CiRunsByRepo["O/r"] = [];
        time.Now = T0.AddSeconds(31);
        (await reader.CountAsync("O", CancellationToken.None)).ShouldNotBeNull();
        reader.Latest.ShouldNotBeNull();
    }
}
