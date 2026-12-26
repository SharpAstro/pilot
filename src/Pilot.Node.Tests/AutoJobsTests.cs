using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// PIL986: with the auto switches on, the next job starts when what its kind needs (from the rows of its past runs) fits the free memory and the
/// cores left after the margin. Rows are the history, a MachineRow is the sample, and the jobs start on the fake launcher: no real process, no wall clock.
/// </summary>
[Collection(JobsCollection.Name)]
public sealed class AutoJobsTests : JobTestsBase
{
    private const long Gb = 1L << 30;
    private const string Test = "dotnet test Pilot.Node.Tests -c Release --no-build --filter FullyQualifiedName~JobTests";
    private const string Build = "dotnet build Pilot.slnx -c Release";

    private double _outside;

    public AutoJobsTests() : base(fakeLauncher: true)
    {
    }

    private string Repo(string name)
    {
        var path = Path.Combine(_root, name);
        Directory.CreateDirectory(Path.Combine(path, ".git"));
        return path;
    }

    private (JobRunner Jobs, Func<string, Task> Gone) Auto(long free, int cores = 16, bool perRepo = true, int maxRunning = 4, int jobsPerRepo = 3, bool machine = true, bool hook = true)
    {
        var (jobs, _, _, gone) = Idle(outsideCpu: hook ? () => _outside : null, freeMemory: () => free);
        jobs.MaxRunning = maxRunning;
        jobs.JobsPerRepo = jobsPerRepo;
        jobs.SiblingsOf = _ => [];
        jobs.AutoJobs = true;
        jobs.AutoJobsPerRepo = perRepo;
        if (machine)
        {
            _state.PutMachine(new MachineRow { SampledAt = DateTimeOffset.UtcNow, CpuPercent = 10, Cores = cores, MemoryUsed = 4 * Gb, MemoryTotal = 32 * Gb });
        }
        return (jobs, gone);
    }

    private string HandIn(JobRunner jobs, string cwd, string command)
    {
        var id = jobs.Run(new CommandRequest { Verb = Verbs.Run, Target = "session/a1b2c3d4", Args = [cwd, "0", command], Who = "se1-tia1-parser" }).Made.ShouldNotBeNull();
        jobs.Dispatch(new JobRunner.HandedOver(_state.Jobs().Single(j => j.Id == id)));
        return id;
    }

    private static int _n;

    /// <summary>A finished run of a kind in a repo: the memory it took and the cores it averaged.</summary>
    private void History(string repo, string command, long bytes, double cores)
    {
        var id = $"h{Interlocked.Increment(ref _n)}";
        _state.PutJob(new JobRow
        {
            Id = id, Command = command, Cwd = repo, State = JobState.Succeeded, ExitCode = 0, LogPath = Path.Combine(_root, id + ".log"),
            Timeout = JobRunner.DefaultTimeout, StartedAt = DateTimeOffset.UtcNow.AddHours(-2), EndedAt = DateTimeOffset.UtcNow.AddHours(-1), Told = true,
            MemoryKey = JobKey.Of(command, repo).ToString(), MemoryMedian = bytes, MemoryPeak = bytes, CoresAverage = cores, CoresPeak = cores,
        });
    }

    private JobRow Row(string id) => _state.Jobs().Single(j => j.Id == id);

    [Fact]
    public async Task TwoHeaviesOfOneRepoWithHistoryRunTogetherAndTheThirdWaitsSayingWhatIsFree()
    {
        var repo = Repo("pilot");
        var (jobs, gone) = Auto(free: 40 * Gb);
        History(repo, Test, 3 * Gb + Gb / 2, 6);

        var first = HandIn(jobs, repo, Test);
        var second = HandIn(jobs, repo, Test);
        var third = HandIn(jobs, repo, Test);

        await Until(first, j => j.State == JobState.Running);
        await Until(second, j => j.State == JobState.Running);
        Row(third).State.ShouldBe(JobState.Queued);
        Row(third).Step.ShouldNotBeNull().ShouldContain("needs ~3.5 GB and ~6 cores, 2 cores free");

        await gone(first);
        await gone(second);
    }

    [Fact]
    public async Task AKindWithNoHistoryTakesTheFloorAndOneHeavyJobPerRepo()
    {
        var repo = Repo("pilot");
        var (jobs, gone) = Auto(free: 40 * Gb);
        History(repo, Test, 3 * Gb, 6);

        var first = HandIn(jobs, repo, Build);
        var second = HandIn(jobs, repo, Build);

        await Until(first, j => j.State == JobState.Running);
        Row(second).State.ShouldBe(JobState.Queued);
        Row(second).Step.ShouldNotBeNull().ShouldContain("one heavy job of a repo at a time");

        await gone(first);
    }

    [Fact]
    public async Task AFilteredRunOfAnotherTargetIsNoHistoryForAWholeSuite()
    {
        var repo = Repo("pilot");
        var (jobs, gone) = Auto(free: 9 * Gb);
        History(repo, "dotnet test Pilot.Gui.Tests -c Release --no-build --filter FullyQualifiedName~JobTests", Gb, 1);

        var first = HandIn(jobs, repo, "tool-a run");
        var second = HandIn(jobs, repo, Test);

        await Until(first, j => j.State == JobState.Running);
        Row(second).State.ShouldBe(JobState.Queued);
        Row(second).Step.ShouldNotBeNull().ShouldContain("no CPU history yet, needs the floor of ~8.0 GB");

        await gone(first);
    }

    [Fact]
    public async Task OutsideLoadHoldsTheSecondJobAndLetsItGoWhenItFalls()
    {
        var repo = Repo("pilot");
        var (jobs, gone) = Auto(free: 40 * Gb);
        History(repo, Test, 3 * Gb, 6);
        _outside = 56.25; // 9 of 16 cores

        var first = HandIn(jobs, repo, Test);
        var second = HandIn(jobs, repo, Test);

        await Until(first, j => j.State == JobState.Running);
        Row(second).State.ShouldBe(JobState.Queued);
        Row(second).Step.ShouldNotBeNull().ShouldContain("outside pilot");

        _outside = 0;
        jobs.Dispatch(JobRunner.LookAgain.Instance);

        await Until(second, j => j.State == JobState.Running);
        await gone(first);
        await gone(second);
    }

    /// <summary>A sample with 9 of 16 cores used outside pilot, so much of it at each lower priority (percent of the machine).</summary>
    private void Outside(double? idle, double? belowNormal) => _state.PutMachine(new MachineRow
    {
        SampledAt = DateTimeOffset.UtcNow, CpuPercent = 56.25, OwnedCpuPercent = 0, Cores = 16, MemoryUsed = 4 * Gb, MemoryTotal = 32 * Gb,
        OutsideIdleCpuPercent = idle, OutsideBelowNormalCpuPercent = belowNormal,
    });

    [Theory]
    [InlineData(JobPriority.Normal, 56.25, 0.0, true)]
    [InlineData(JobPriority.Normal, 0.0, 56.25, true)]
    [InlineData(JobPriority.Normal, 0.0, 0.0, false)]
    [InlineData(JobPriority.BelowNormal, 56.25, 0.0, true)]
    [InlineData(JobPriority.BelowNormal, 0.0, 56.25, false)]
    [InlineData(JobPriority.Idle, 56.25, 0.0, false)]
    // A row without the shares: an older node's, or Linux.
    [InlineData(JobPriority.Normal, null, null, false)]
    public async Task OutsideLoadAtALowerPriorityThanTheJobRunsAtHoldsNothingBack(JobPriority priority, double? idle, double? belowNormal, bool starts)
    {
        var repo = Repo("pilot");
        var (jobs, gone) = Auto(free: 40 * Gb, hook: false);
        jobs.Priority = priority;
        History(repo, Test, 3 * Gb, 6);
        Outside(idle, belowNormal);

        var first = HandIn(jobs, repo, Test);
        var second = HandIn(jobs, repo, Test);

        await Until(first, j => j.State == JobState.Running);
        if (starts)
        {
            await Until(second, j => j.State == JobState.Running);
            await gone(second);
        }
        else
        {
            Row(second).State.ShouldBe(JobState.Queued);
            Row(second).Step.ShouldNotBeNull().ShouldContain("work outside pilot uses ~9 cores");
        }
        await gone(first);
    }

    [Fact]
    public async Task AGuiJobIsJudgedAtNormalWhateverJobPrioritySays()
    {
        var repo = Repo("pilot");
        var (jobs, gone) = Auto(free: 40 * Gb, hook: false);
        jobs.Priority = JobPriority.Idle;
        jobs.GuiSlots = 1;
        jobs.DesktopProbe = () => null;
        History(repo, Test, 3 * Gb, 6);
        Outside(idle: 56.25, belowNormal: 0);

        var first = HandIn(jobs, repo, Test);
        var gui = jobs.Run(new CommandRequest { Verb = Verbs.Run, Target = "session/a1b2c3d4", Args = [Verbs.GuiArg, repo, "0", Test], Who = "se1-tia1-parser" }).Made.ShouldNotBeNull();
        jobs.Dispatch(new JobRunner.HandedOver(Row(gui)));

        await Until(first, j => j.State == JobState.Running);
        await Until(gui, j => j.State == JobState.Running);
        await gone(gui);
        await gone(first);
    }

    [Fact]
    public async Task AJobShortOfMemoryStillWaitsBesideIdleLoad()
    {
        var repo = Repo("pilot");
        var (jobs, gone) = Auto(free: 5 * Gb, hook: false);
        jobs.Priority = JobPriority.Normal;
        History(repo, Test, 3 * Gb, 6);
        Outside(idle: 56.25, belowNormal: 0);

        var first = HandIn(jobs, repo, Test);
        var second = HandIn(jobs, repo, Test);

        await Until(first, j => j.State == JobState.Running);
        Row(second).State.ShouldBe(JobState.Queued);
        Row(second).Step.ShouldNotBeNull().ShouldContain("GB free");

        await gone(first);
    }

    [Fact]
    public async Task TwoJobsHandedOverTogetherDoNotShareTheSameFreeMemory()
    {
        var repo = Repo("pilot");
        var (jobs, gone) = Auto(free: 10 * Gb);
        History(repo, "tool-a run", 6 * Gb, 1);
        History(repo, "tool-b run", 6 * Gb, 1);

        var first = HandIn(jobs, repo, "tool-a run");
        var second = HandIn(jobs, repo, "tool-b run");

        await Until(first, j => j.State == JobState.Running);
        Row(second).State.ShouldBe(JobState.Queued);
        Row(second).Step.ShouldNotBeNull().ShouldContain("needs ~6.0 GB");

        await gone(first);
    }

    [Fact]
    public async Task TheCeilingsHoldWhateverFits()
    {
        var repo = Repo("pilot");
        var (jobs, gone) = Auto(free: 200 * Gb, maxRunning: 2, jobsPerRepo: 2);
        History(repo, "tool-a run", Gb, 1);

        var first = HandIn(jobs, repo, "tool-a run");
        var second = HandIn(jobs, repo, "tool-a run");
        var third = HandIn(jobs, Repo("other"), "tool-a run");

        await Until(first, j => j.State == JobState.Running);
        await Until(second, j => j.State == JobState.Running);
        Row(third).State.ShouldBe(JobState.Queued);
        Row(third).Step.ShouldNotBeNull().ShouldContain("2 at a time");

        var perRepo = HandIn(jobs, repo, "tool-a run");
        Row(perRepo).State.ShouldBe(JobState.Queued);

        await gone(first);
        await gone(second);
    }

    [Fact]
    public async Task ARunningKeptJobsAverageCoresCountAsUsed()
    {
        var repo = Repo("pilot");
        var (jobs, gone) = Auto(free: 100 * Gb);
        History(repo, "tool-a run", Gb, 1);
        History(repo, "tool-b run", Gb, 6);

        var counted = HandIn(jobs, repo, "tool-a run");
        var kept = HandIn(jobs, repo, "tool-c run");
        await Until(counted, j => j.State == JobState.Running);
        await Until(kept, j => j.State == JobState.Running);
        _state.PutJob(Row(kept) with { Kept = new KeptJob() });
        jobs.LoadRead = id => id == kept ? new JobRunner.JobLoad(10, 0) : null;

        // 16 cores, 2 of margin, 1 claimed by the counted job, 10 used by the kept one: 3 are left for a job that wants 6.
        var next = HandIn(jobs, repo, "tool-b run");

        Row(next).State.ShouldBe(JobState.Queued);
        Row(next).Step.ShouldNotBeNull().ShouldContain("3 cores free");

        await gone(counted);
        await gone(kept);
    }

    [Fact]
    public async Task ARunningJobMeasuredBelowItsHistoryFreesTheCoresAndOneThatGetsBusyAgainIsBookedUpAgain()
    {
        var repo = Repo("pilot");
        var (jobs, gone) = Auto(free: 100 * Gb, cores: 12);
        History(repo, Test, Gb, 6);
        var recent = new Dictionary<string, double>();
        jobs.LoadRead = id => new JobRunner.JobLoad(1.6, 0, recent.TryGetValue(id, out var cores) ? cores : null);

        var first = HandIn(jobs, repo, Test);
        await Until(first, j => j.State == JobState.Running);

        // Just started, or measured only on a full CPU: no recent figure, so its history holds 6 of the 10 cores.
        var second = HandIn(jobs, repo, Test);
        Row(second).State.ShouldBe(JobState.Queued);
        Row(second).Step.ShouldNotBeNull().ShouldContain("4 cores free");

        recent[first] = 1.6;
        jobs.Dispatch(JobRunner.LookAgain.Instance);
        await Until(second, j => j.State == JobState.Running);

        recent[second] = 1.6;
        recent[first] = 6;
        var third = HandIn(jobs, repo, Test);
        Row(third).State.ShouldBe(JobState.Queued);
        Row(third).Step.ShouldNotBeNull().ShouldContain("2.4 cores free");

        await gone(first);
        await gone(second);
    }

    [Fact]
    public async Task WithTheSwitchesOffTheFixedNumbersDecide()
    {
        var repo = Repo("pilot");
        var (jobs, gone) = Auto(free: 40 * Gb);
        jobs.AutoJobs = false;
        jobs.AutoJobsPerRepo = false;
        History(repo, Test, 3 * Gb, 6);

        var first = HandIn(jobs, repo, Test);
        var second = HandIn(jobs, repo, Test);

        await Until(first, j => j.State == JobState.Running);
        Row(second).State.ShouldBe(JobState.Queued);
        Row(second).Step.ShouldNotBeNull().ShouldContain("one heavy job of a repo at a time");

        await gone(first);
    }

    private const string TestThatBuilds = "dotnet test Pilot.Gui.Tests -c Release --filter FullyQualifiedName~JobTests";

    private string Plane(string repo, string code)
    {
        var path = Path.Combine(repo, ".claude", "worktrees", code);
        Directory.CreateDirectory(Path.Combine(path, ".git"));
        return path;
    }

    [Fact]
    public async Task TwoBuildingJobsOfOneCheckoutDoNotRunTogetherWhateverFits()
    {
        var repo = Repo("pilot");
        var (jobs, gone) = Auto(free: 100 * Gb);
        History(repo, TestThatBuilds, 3 * Gb, 4);

        var first = HandIn(jobs, repo, TestThatBuilds);
        var second = HandIn(jobs, repo, TestThatBuilds);

        await Until(first, j => j.State == JobState.Running);
        Row(second).State.ShouldBe(JobState.Queued);
        Row(second).Step.ShouldNotBeNull().ShouldContain("one heavy job of a plane at a time");

        await gone(first);
    }

    [Fact]
    public async Task ABuildWaitsBehindARunningNoBuildTestOfItsCheckout()
    {
        var repo = Repo("pilot");
        var (jobs, gone) = Auto(free: 100 * Gb);
        History(repo, Test, 3 * Gb, 4);
        History(repo, Build, 2 * Gb, 4);

        var test = HandIn(jobs, repo, Test);
        var build = HandIn(jobs, repo, Build);

        await Until(test, j => j.State == JobState.Running);
        Row(build).State.ShouldBe(JobState.Queued);
        Row(build).Step.ShouldNotBeNull().ShouldContain("one heavy job of a plane at a time");

        await gone(test);
    }

    [Fact]
    public async Task TwoBuildingJobsOfTwoPlanesOfOneRepoRunTogether()
    {
        var repo = Repo("pilot");
        var (jobs, gone) = Auto(free: 100 * Gb);
        var plane1 = Plane(repo, "pil1");
        var plane2 = Plane(repo, "pil2");
        History(plane1, TestThatBuilds, 3 * Gb, 4);
        History(plane2, TestThatBuilds, 3 * Gb, 4);

        var first = HandIn(jobs, plane1, TestThatBuilds);
        var second = HandIn(jobs, plane2, TestThatBuilds);

        await Until(first, j => j.State == JobState.Running);
        await Until(second, j => j.State == JobState.Running);

        await gone(first);
        await gone(second);
    }

    [Fact]
    public void TheSlotsLineUnderAutoNamesTheCeilingAndNoIdleSlots()
    {
        var since = new DateTimeOffset(2026, 12, 18, 9, 0, 0, TimeSpan.Zero);
        JobRow Make(string id, JobState state, bool? sibling = null) => new()
        {
            Id = id, Command = Test, Cwd = _root, State = state, LogPath = Path.Combine(_root, id + ".log"), Timeout = TimeSpan.FromMinutes(30), StartedAt = since,
            Slots = state == JobState.Queued ? 8 : null, SlotsAuto = state == JobState.Queued ? true : null, WaitsOnSibling = sibling, HoldIdleSince = state == JobState.Queued ? since : null,
        };

        JobQueue.SlotsLine([Make("j1", JobState.Running), Make("j2", JobState.Running), Make("j3", JobState.Queued)]).ShouldBe("2 running, auto, at most 8");
        JobQueue.SlotsLine([Make("j1", JobState.Running), Make("j3", JobState.Queued, true)]).ShouldBe("1 running, auto, at most 8, 1 waiting on a sibling hold");
    }
}
