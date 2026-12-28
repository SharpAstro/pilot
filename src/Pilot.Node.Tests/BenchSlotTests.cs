using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>An exclusive (bench) job has the node to itself: it waits for no other job and a quiet CPU, and nothing else starts beside it (PIL675).</summary>
[Collection(JobsCollection.Name)]
public sealed class BenchSlotTests : JobTestsBase
{
    public BenchSlotTests() : base(fakeLauncher: true)
    {
    }

    private double? _cpu = 5;

    private string HandBench(JobRunner jobs, string command)
    {
        var id = jobs.Run(new CommandRequest { Verb = Verbs.Run, Target = "session/a1b2c3d4", Args = [Verbs.AloneArg, _root, "0", command], Who = "se1-tia1-parser" }).Made.ShouldNotBeNull();
        jobs.Dispatch(new JobRunner.HandedOver(_state.Jobs().Single(j => j.Id == id)));
        return id;
    }

    private string HandKept(JobRunner jobs, string command)
    {
        var id = jobs.Run(new CommandRequest { Verb = Verbs.Run, Target = Verbs.NodeTarget, Args = [Verbs.KeepArg, _root, "0", command], Who = "owner" }).Made.ShouldNotBeNull();
        jobs.Dispatch(new JobRunner.HandedOver(_state.Jobs().Single(j => j.Id == id)));
        return id;
    }

    /// <summary>
    /// Marks a running job paused, as <see cref="JobRunner.Pause"/> marks it, stamped on the runner's clock (#2050). A fake job has no process
    /// to suspend, so the product's pause would refuse it, and the row is put here. The stamp was the wall clock once: the test's clock sits weeks
    /// before it, so the paused span read as minus several weeks, the job's timeout had run out, and its watch killed it at its next look
    /// (<see cref="JobRunner.FollowEvery"/> on, which a slow runner reached before the test read the row) and its ended row dropped PausedAt.
    /// </summary>
    private void Freeze(Clock clock, string id) => _state.PutJob(Row(id) with { PausedAt = clock.GetUtcNow(), Step = "paused" });

    /// <summary>The runner of <see cref="JobTestsBase.Idle"/>, four slots, its watches' looks (<see cref="JobTestsBase.NoteLook"/>) and its jobs' ends told to <see cref="JobTestsBase.LookAgain"/>.</summary>
    private (JobRunner Jobs, Clock Clock, Func<string, Task> Gone) Watched()
    {
        var (jobs, clock, _, gone) = Idle(() => _cpu, cpuRead: NoteLook);
        jobs.BeforeEndedRow = row => NoteEnded(row.Id, clock.GetUtcNow());
        jobs.MaxRunning = 4;
        return (jobs, clock, gone);
    }

    private static void Look(JobRunner jobs) => jobs.Dispatch(JobRunner.LookAgain.Instance);

    private static readonly TimeSpan Step = TimeSpan.FromSeconds(15);

    // Moves the clock on in the dispatcher's 15 s steps with a look at each, as the pump does, so the load is read in every sample of the span
    // (PIL2136). sample puts the machine row a look then reads, where the hooks are not set.
    private static void Pass(JobRunner jobs, Clock clock, TimeSpan span, Action? sample = null)
    {
        for (var passed = TimeSpan.Zero; passed < span; passed += Step)
        {
            clock.Advance(Step);
            sample?.Invoke();
            Look(jobs);
        }
    }

    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);

    private JobRow Row(string id) => _state.Jobs().Single(j => j.Id == id);

    [Fact]
    public async Task ABenchJobBehindARunningJobStartsOnlyAfterItEndsAndTheCpuIsQuiet()
    {
        var (jobs, _, _, gone) = Idle(() => _cpu);
        var first = Hand(jobs, Sleep(30));
        await Until(first, j => j.State == JobState.Running);
        var bench = HandBench(jobs, Echo("bench"));

        var row = Row(bench);
        row.Kind.ShouldBe(JobKind.Bench);
        row.State.ShouldBe(JobState.Queued);
        row.Step.ShouldNotBeNull().ShouldContain($"job {first} is running");

        await gone(first);
        _cpu = 60;
        Look(jobs);
        Row(bench).State.ShouldBe(JobState.Queued);
        Row(bench).Step.ShouldNotBeNull().ShouldContain("quiet CPU");

        _cpu = 5;
        Look(jobs);
        (await Until(bench, j => j.State is JobState.Running or JobState.Succeeded)).Kind.ShouldBe(JobKind.Bench);
    }

    [Fact]
    public async Task ARunAndACheckHandedOverWhileABenchRunsStayQueuedNamingItAndStartAfter()
    {
        var (jobs, _, _, gone) = Idle(() => _cpu);
        jobs.MaxRunning = 4;
        var bench = HandBench(jobs, Sleep(30));
        await Until(bench, j => j.State == JobState.Running);

        var run = Hand(jobs, Sleep(30));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var check = jobs.RunCheckAsync("TIA1", "parser", Sleep(30), _root, TimeSpan.FromMinutes(5), cts.Token);
        var checkRow = _state.Jobs().Single(j => j.Kind == JobKind.Check);
        jobs.Dispatch(new JobRunner.HandedOver(checkRow));

        Row(run).State.ShouldBe(JobState.Queued);
        Row(run).Step.ShouldNotBeNull().ShouldContain($"a benchmark ({bench}) holds the node");
        Row(checkRow.Id).State.ShouldBe(JobState.Queued);
        Row(checkRow.Id).Step.ShouldNotBeNull().ShouldContain($"a benchmark ({bench}) holds the node");

        await gone(bench);
        Look(jobs);
        await Until(run, j => j.State == JobState.Running);
        await Until(checkRow.Id, j => j.State == JobState.Running);

        await gone(run);
        cts.Cancel();
        await Should.ThrowAsync<OperationCanceledException>(() => check);
    }

    [Fact]
    public async Task OnlyOneBenchJobRunsAtATimeAndItGoesAheadOfOtherQueuedJobs()
    {
        var (jobs, _, _, gone) = Idle(() => _cpu);
        jobs.MaxRunning = 4;
        var first = HandBench(jobs, Sleep(30));
        await Until(first, j => j.State == JobState.Running);
        var plain = Hand(jobs, Echo("plain"));
        var second = HandBench(jobs, Echo("second"));

        // The second bench waits even with the machine idle, and heads the queue ahead of the plain run.
        Row(second).State.ShouldBe(JobState.Queued);
        // It names the benchmark it waits for, not the CPU or "another job" (PIL759's review, #762).
        Row(second).Step.ShouldNotBeNull().ShouldContain($"a benchmark runs alone: benchmark {first} is running");
        Row(plain).State.ShouldBe(JobState.Queued);
        Row(plain).Step.ShouldNotBeNull().ShouldContain("queued, 1 ahead");

        await gone(first);
        Look(jobs);
        await Until(second, j => j.State is JobState.Running or JobState.Succeeded);
    }

    [Fact]
    public async Task ABenchWaitingOnOutsideLoadLetsAnOrdinaryJobBehindItStart()
    {
        double? outside = 90;
        _cpu = 95;
        var (jobs, clock, _, gone) = Idle(() => _cpu, () => outside);
        jobs.MaxRunning = 4;
        var first = Hand(jobs, Sleep(30));
        await Until(first, j => j.State == JobState.Running);
        var bench = HandBench(jobs, Echo("bench"));

        Row(bench).State.ShouldBe(JobState.Queued);
        // Until the load has lasted the bench holds the node, and its step says it waits for the running job.
        Row(bench).Step.ShouldNotBeNull().ShouldContain($"job {first} is running");
        Row(bench).Step.ShouldNotBeNull().ShouldNotContain("other jobs run meanwhile");

        Pass(jobs, clock, Minute);
        Row(bench).Step.ShouldNotBeNull().ShouldContain("waits for a quiet CPU (95% now, 90% outside pilot");
        Row(bench).Step.ShouldNotBeNull().ShouldContain("other jobs run meanwhile");

        var run = Hand(jobs, Sleep(30));
        await Until(run, j => j.State == JobState.Running);
        Row(bench).State.ShouldBe(JobState.Queued);

        await gone(run);
        await gone(first);
        Row(bench).State.ShouldBe(JobState.Queued);
    }

    [Fact]
    public async Task ABenchHoldsNewJobsOnceOutsideLoadDropsAndStartsWhenNothingRunsAndTheCpuIsQuiet()
    {
        double? outside = 90;
        _cpu = 95;
        var (jobs, _, _, gone) = Idle(() => _cpu, () => outside);
        jobs.MaxRunning = 4;
        var first = Hand(jobs, Sleep(30));
        await Until(first, j => j.State == JobState.Running);
        var bench = HandBench(jobs, Echo("bench"));
        Row(bench).State.ShouldBe(JobState.Queued);

        outside = 2;
        _cpu = 40;
        var later = Hand(jobs, Echo("later"));
        Row(later).State.ShouldBe(JobState.Queued);
        Row(later).Step.ShouldNotBeNull().ShouldContain($"a benchmark ({bench}) holds the node");

        await gone(first);
        _cpu = 5;
        Look(jobs);
        (await Until(bench, j => j.State is JobState.Running or JobState.Succeeded)).Kind.ShouldBe(JobKind.Bench);
    }

    [Fact]
    public async Task ABenchBehindARunningKeptJobNamesItYieldsToOrdinaryJobsAndStartsOnceItEnds()
    {
        var (jobs, _, _, gone) = Idle(() => _cpu);
        jobs.MaxRunning = 4;
        var kept = HandKept(jobs, Sleep(30));
        await Until(kept, j => j.State == JobState.Running);
        var bench = HandBench(jobs, Echo("bench"));

        Row(bench).State.ShouldBe(JobState.Queued);
        var step = Row(bench).Step.ShouldNotBeNull();
        step.ShouldContain($"kept job {kept} is running, may run");
        step.ShouldContain("other jobs run meanwhile");

        var run = Hand(jobs, Sleep(30));
        await Until(run, j => j.State == JobState.Running);
        Row(bench).State.ShouldBe(JobState.Queued);

        await gone(run);
        await gone(kept);
        Look(jobs);
        (await Until(bench, j => j.State is JobState.Running or JobState.Succeeded)).Kind.ShouldBe(JobKind.Bench);
    }

    [Fact]
    public async Task APausedKeptJobAndAPausedOrdinaryJobHoldNoBench()
    {
        var (jobs, clock, gone) = Watched();
        var kept = HandKept(jobs, Sleep(30));
        await Until(kept, j => j.State == JobState.Running);
        Freeze(clock, kept);
        var bench = HandBench(jobs, Sleep(30));
        await Until(bench, j => j.State == JobState.Running);
        // Started beside the paused job, which runs on paused: not after it ended.
        Row(kept).ShouldSatisfyAllConditions(r => r.State.ShouldBe(JobState.Running), r => r.PausedAt.ShouldNotBeNull());
        await gone(bench);

        var plain = Hand(jobs, Sleep(30));
        await Until(plain, j => j.State == JobState.Running);
        Freeze(clock, plain);
        var second = HandBench(jobs, Sleep(30));
        await Until(second, j => j.State == JobState.Running);
        Row(plain).ShouldSatisfyAllConditions(r => r.State.ShouldBe(JobState.Running), r => r.PausedAt.ShouldNotBeNull());

        await gone(second);
        await gone(plain);
        await gone(kept);
    }

    [Fact]
    public async Task ResumingAJobIsRefusedWhileABenchRunsAndAllowedOnceItEnded()
    {
        var (jobs, clock, gone) = Watched();
        var plain = Hand(jobs, Sleep(30));
        await Until(plain, j => j.State == JobState.Running);
        Freeze(clock, plain);
        var bench = HandBench(jobs, Sleep(30));
        await Until(bench, j => j.State == JobState.Running);

        // #2050: the paused job's watch comes round twice, so its timeout has been checked against the pause at least once. A pause stamped
        // off the runner's clock failed here every time: the first turn timed the job out and its ended row dropped PausedAt.
        (await LookAgain(jobs, clock, plain)).ShouldBeTrue($"job {plain} ended before its watch looked at it paused: {Row(plain).State}, {Row(plain).Error}");
        (await LookAgain(jobs, clock, plain)).ShouldBeTrue($"job {plain}'s watch ended it after looking at it paused: {Row(plain).State}, {Row(plain).Error}");

        var refused = jobs.Resume(new CommandRequest { Verb = Verbs.ResumeJob, Target = Verbs.JobTarget(plain), Who = "controller" });
        refused.Error.ShouldNotBeNull().ShouldContain($"benchmark {bench} runs alone: resume job {plain} once it ends");
        Row(plain).ShouldSatisfyAllConditions(r => r.State.ShouldBe(JobState.Running), r => r.PausedAt.ShouldNotBeNull());

        await gone(bench);
        var allowed = jobs.Resume(new CommandRequest { Verb = Verbs.ResumeJob, Target = Verbs.JobTarget(plain), Who = "controller" });
        (allowed.Error ?? "").ShouldNotContain("runs alone");
        await gone(plain);
    }

    [Fact]
    public async Task ABenchWaitingForABusyCpuWithNoOrdinaryJobRunningLetsAJobBehindItStart()
    {
        double? outside = 10;
        _cpu = 60;
        var (jobs, clock, _, gone) = Idle(() => _cpu, () => outside);
        jobs.MaxRunning = 4;
        var bench = HandBench(jobs, Echo("bench"));
        Row(bench).State.ShouldBe(JobState.Queued);
        Row(bench).Step.ShouldNotBeNull().ShouldContain("quiet CPU");

        Pass(jobs, clock, Minute);
        var later = Hand(jobs, Sleep(30));
        await Until(later, j => j.State == JobState.Running);
        Row(bench).State.ShouldBe(JobState.Queued);

        await gone(later);
    }

    [Fact]
    public async Task ABenchWaitingPastTheBoundForABusyCpuRingsOnceNamingTheProcessAndClosesWhenItStarts()
    {
        double? outside = 90;
        _cpu = 95;
        var (jobs, clock, _, _) = Idle(() => _cpu, () => outside);
        var said = new List<CommandRequest>();
        jobs.Say = (request, _) =>
        {
            said.Add(request);
            return Task.FromResult(new CommandResult { Seq = 0, Verb = request.Verb, Target = request.Target, Who = request.Who, Ok = true });
        };
        _state.PutMachine(new MachineRow
        {
            SampledAt = clock.GetUtcNow(), CpuPercent = 95, Cores = 16, MemoryUsed = 1, MemoryTotal = 2, OwnedCpuPercent = 5,
            Processes = [new MachineProcess { Pid = 4242, Name = "TianWen.Lib.Tests", CpuPercent = 80, MemoryBytes = 1, WorkingDirectory = @"C:\repos\tianwen\grade-sky-trend" }],
        });
        var bench = HandBench(jobs, Echo("bench"));
        CardRow[] Busy() => [.. _state.Cards(openOnly: true).Where(c => c.Kind == JobRunner.BenchBusyKind)];

        Look(jobs);
        Busy().ShouldBeEmpty();
        clock.Advance(TimeSpan.FromMinutes(29));
        Look(jobs);
        Busy().ShouldBeEmpty();
        said.ShouldBeEmpty();

        clock.Advance(TimeSpan.FromMinutes(2));
        Look(jobs);
        Look(jobs);
        var card = Busy().ShouldHaveSingleItem();
        (card.Bin, card.Subject).ShouldBe((CardBin.Ring, Verbs.JobTarget(bench)));
        var say = said.ShouldHaveSingleItem();
        say.Args[0].ShouldContain("TianWen.Lib.Tests in grade-sky-trend");
        say.Args[0].ShouldContain("95%");
        say.Args[0].ShouldContain("90% of it is outside pilot");
        say.Args[0].ShouldContain($"pilot job cancel {bench}");
        Row(bench).State.ShouldBe(JobState.Queued);

        outside = 2;
        _cpu = 5;
        Look(jobs);
        (await Until(bench, j => j.State is JobState.Running or JobState.Succeeded)).Kind.ShouldBe(JobKind.Bench);
        Busy().ShouldBeEmpty();
        // The bench's own end is told to its owner too, which on a fast runner can land before this look: only the ring says anything of the wait.
        said.Count(r => r.Args[0].Contains($"pilot job cancel {bench}", StringComparison.Ordinal)).ShouldBe(1);
    }

    // A bench queued under load outside pilot that does not end, so jobs behind it start; told keeps what its owner's session was sent.
    private (JobRunner Jobs, Clock Clock, List<string> Told, Func<string, Task> Gone) Overtaken()
    {
        _cpu = 95;
        var (jobs, clock, _, gone) = Idle(() => _cpu, () => 90);
        jobs.MaxRunning = 8;
        var told = new List<string>();
        jobs.Say = (request, _) =>
        {
            // A job's own end is told too: only the bench's tellings name its cancel.
            if (request.Args[0].StartsWith("Your benchmark", StringComparison.Ordinal))
            {
                told.Add(request.Args[0]);
            }
            return Task.FromResult(new CommandResult { Seq = 0, Verb = request.Verb, Target = request.Target, Who = request.Who, Ok = true });
        };
        return (jobs, clock, told, gone);
    }

    private async Task<string> StartAhead(JobRunner jobs)
    {
        var id = Hand(jobs, Sleep(30));
        await Until(id, j => j.State == JobState.Running);
        return id;
    }

    private CardRow[] BenchCards() => [.. _state.Cards(openOnly: true).Where(c => c.Kind == JobRunner.BenchBusyKind)];

    [Fact]
    public async Task ABenchOwnerIsToldAgainAfterHalfAnHourWithTheNewCountOfJobsStartedAhead()
    {
        var (jobs, clock, told, gone) = Overtaken();
        var bench = HandBench(jobs, Echo("bench"));
        Pass(jobs, clock, Minute);
        var ahead = new List<string>();
        for (var i = 0; i < 4; i++)
        {
            ahead.Add(await StartAhead(jobs));
        }

        Pass(jobs, clock, TimeSpan.FromMinutes(30));
        var card = BenchCards().ShouldHaveSingleItem();
        card.RungAgainAt.ShouldBeNull();
        var first = $"4 jobs started ahead of it, the last three {ahead[1]}, {ahead[2]} and {ahead[3]}.";
        card.Detail.ShouldNotBeNull().ShouldContain(first);
        told.ShouldHaveSingleItem().ShouldContain(first);

        ahead.Add(await StartAhead(jobs));
        Pass(jobs, clock, TimeSpan.FromMinutes(29));
        told.Count.ShouldBe(1);

        Pass(jobs, clock, TimeSpan.FromMinutes(2));
        var second = $"5 jobs started ahead of it, the last three {ahead[2]}, {ahead[3]} and {ahead[4]}.";
        told.Count.ShouldBe(2);
        told[1].ShouldContain(second);
        var again = BenchCards().ShouldHaveSingleItem();
        again.Id.ShouldBe(card.Id);
        again.Detail.ShouldNotBeNull().ShouldContain(second);
        again.RungAgainAt.ShouldNotBeNull();
        again.Title.ShouldNotBe(card.Title);

        // No further job: no third telling, however long it waits.
        Pass(jobs, clock, TimeSpan.FromHours(2));
        told.Count.ShouldBe(2);
        BenchCards().ShouldHaveSingleItem().RungAgainAt.ShouldBe(again.RungAgainAt);
        Row(bench).State.ShouldBe(JobState.Queued);

        foreach (var id in ahead)
        {
            await gone(id);
        }
    }

    [Fact]
    public async Task ADismissedBenchCardIsNotRaisedAgainWhileTheSessionIsStillTold()
    {
        var (jobs, clock, told, gone) = Overtaken();
        HandBench(jobs, Echo("bench"));
        Pass(jobs, clock, TimeSpan.FromMinutes(31));
        told.ShouldHaveSingleItem().ShouldContain("No job has started ahead of it.");
        _state.CloseCard(BenchCards().ShouldHaveSingleItem().Id, "dismissed", "owner").ShouldBeTrue();

        var run = await StartAhead(jobs);
        Pass(jobs, clock, TimeSpan.FromMinutes(31));
        told.Count.ShouldBe(2);
        told[1].ShouldContain($"1 job started ahead of it: {run}.");
        BenchCards().ShouldBeEmpty();

        await gone(run);
    }

    [Fact]
    public async Task ABenchCardStillOpenFromBeforeARestartIsNotToldAgainAtOnce()
    {
        var (jobs, clock, told, _) = Overtaken();
        var bench = HandBench(jobs, Echo("bench"));
        Pass(jobs, clock, TimeSpan.FromMinutes(29));
        _state.RaiseCard(CardBin.Ring, JobRunner.BenchBusyKind, Verbs.JobTarget(bench), "benchmark has waited", cause: bench);

        Pass(jobs, clock, TimeSpan.FromMinutes(3));
        told.ShouldBeEmpty();
    }

    [Fact]
    public async Task ABenchPastTheBoundBehindARunningKeptJobOnAQuietCpuRingsOnceNamingItAndClosesWhenItStarts()
    {
        _cpu = 5;
        var (jobs, clock, _, gone) = Idle(() => _cpu);
        jobs.MaxRunning = 4;
        var said = new List<CommandRequest>();
        jobs.Say = (request, _) =>
        {
            said.Add(request);
            return Task.FromResult(new CommandResult { Seq = 0, Verb = request.Verb, Target = request.Target, Who = request.Who, Ok = true });
        };
        var kept = HandKept(jobs, Sleep(30));
        await Until(kept, j => j.State == JobState.Running);
        var bench = HandBench(jobs, Echo("bench"));
        CardRow[] Busy() => [.. _state.Cards(openOnly: true).Where(c => c.Kind == JobRunner.BenchBusyKind)];

        clock.Advance(TimeSpan.FromMinutes(29));
        Look(jobs);
        Busy().ShouldBeEmpty();
        clock.Advance(TimeSpan.FromMinutes(2));
        Look(jobs);
        Look(jobs);
        var card = Busy().ShouldHaveSingleItem();
        (card.Bin, card.Subject).ShouldBe((CardBin.Ring, Verbs.JobTarget(bench)));
        card.Title.ShouldContain($"kept job {kept}");
        card.Title.ShouldContain("may run");
        var say = said.ShouldHaveSingleItem();
        say.Args[0].ShouldContain($"kept job {kept}");
        say.Args[0].ShouldContain("may run");
        say.Args[0].ShouldContain("Other jobs run meanwhile");
        say.Args[0].ShouldNotContain("quiet CPU");

        await gone(kept);
        Look(jobs);
        (await Until(bench, j => j.State is JobState.Running or JobState.Succeeded)).Kind.ShouldBe(JobKind.Bench);
        Busy().ShouldBeEmpty();
    }

    [Fact]
    public async Task ABenchPastTheBoundWaitingOnlyOnAnOrdinaryRunningJobRaisesNoBusyCard()
    {
        _cpu = 40;
        var (jobs, clock, _, gone) = Idle(() => _cpu);
        jobs.MaxRunning = 4;
        var plain = Hand(jobs, Sleep(30));
        await Until(plain, j => j.State == JobState.Running);
        var bench = HandBench(jobs, Echo("bench"));

        clock.Advance(TimeSpan.FromMinutes(45));
        Look(jobs);
        Look(jobs);
        _state.Cards(openOnly: true).Where(c => c.Kind == JobRunner.BenchBusyKind).ShouldBeEmpty();
        Row(bench).State.ShouldBe(JobState.Queued);

        await gone(plain);
    }

    [Fact]
    public async Task ARunningKeptJobDoesNotHideABusyCpuFromTheBenchRing()
    {
        _cpu = 95;
        var (jobs, clock, _, gone) = Idle(() => _cpu);
        jobs.MaxRunning = 4;
        var kept = HandKept(jobs, Sleep(30));
        await Until(kept, j => j.State == JobState.Running);
        _state.PutMachine(new MachineRow
        {
            SampledAt = clock.GetUtcNow(), CpuPercent = 95, Cores = 16, MemoryUsed = 1, MemoryTotal = 2, OwnedCpuPercent = 5,
            Processes = [new MachineProcess { Pid = 4242, Name = "TianWen.Lib.Tests", CpuPercent = 80, MemoryBytes = 1 }],
        });
        HandBench(jobs, Echo("bench"));

        clock.Advance(TimeSpan.FromMinutes(31));
        Look(jobs);
        var card = _state.Cards(openOnly: true).Single(c => c.Kind == JobRunner.BenchBusyKind);
        card.Title.ShouldContain("95%");
        card.Title.ShouldContain($"kept job {kept}");

        await gone(kept);
    }

    [Fact]
    public async Task ABenchRingStaysOpenWhileJobsRunBehindItAndOutsideLoadStaysHighAndClosesWhenItDrops()
    {
        double? outside = 90;
        _cpu = 95;
        var (jobs, clock, _, gone) = Idle(() => _cpu, () => outside);
        jobs.MaxRunning = 4;
        var said = new List<CommandRequest>();
        jobs.Say = (request, _) =>
        {
            said.Add(request);
            return Task.FromResult(new CommandResult { Seq = 0, Verb = request.Verb, Target = request.Target, Who = request.Who, Ok = true });
        };
        _state.PutMachine(new MachineRow
        {
            SampledAt = clock.GetUtcNow(), CpuPercent = 95, Cores = 16, MemoryUsed = 1, MemoryTotal = 2, OwnedCpuPercent = 5,
            Processes = [new MachineProcess { Pid = 4242, Name = "TianWen.Lib.Tests", CpuPercent = 80, MemoryBytes = 1, WorkingDirectory = @"C:\repos\tianwen\grade-sky-trend" }],
        });
        var first = Hand(jobs, Sleep(30));
        await Until(first, j => j.State == JobState.Running);
        var bench = HandBench(jobs, Echo("bench"));
        CardRow[] Busy() => [.. _state.Cards(openOnly: true).Where(c => c.Kind == JobRunner.BenchBusyKind)];

        Pass(jobs, clock, TimeSpan.FromMinutes(31));
        Busy().ShouldHaveSingleItem();
        said.ShouldHaveSingleItem();

        var run = Hand(jobs, Sleep(30));
        await Until(run, j => j.State == JobState.Running);
        Look(jobs);
        Busy().ShouldHaveSingleItem();
        said.Count.ShouldBe(1);

        outside = 2;
        _cpu = 40;
        Look(jobs);
        Busy().ShouldBeEmpty();
        Row(bench).State.ShouldBe(JobState.Queued);
        said.Count.ShouldBe(1);

        await gone(run);
        await gone(first);
    }

    [Fact]
    public async Task ALegWorkerAndReviewerAreAdmittedWhileABenchIsQueuedAndWhileItRunsButAJobStillWaits()
    {
        var (jobs, _, _, gone) = Idle(() => _cpu);
        var roomy = new RoleModels(NodeSettings.With(new NodeSettings(), "opus-cap", ["5"]).Settings.ShouldNotBeNull());
        var gate = new AdmissionGate(_state, () => roomy, "DE1");

        var first = Hand(jobs, Sleep(30));
        await Until(first, j => j.State == JobState.Running);
        var bench = HandBench(jobs, Sleep(30));
        Row(bench).State.ShouldBe(JobState.Queued);
        gate.Ask(AdmissionRole.Worker, null, null).ShouldBeOfType<AdmissionDecision.Admit>();
        gate.Ask(AdmissionRole.Reviewer, null, null).ShouldBeOfType<AdmissionDecision.Admit>();

        await gone(first);
        Look(jobs);
        await Until(bench, j => j.State == JobState.Running);
        gate.Ask(AdmissionRole.Worker, null, null).ShouldBeOfType<AdmissionDecision.Admit>();
        gate.Ask(AdmissionRole.Reviewer, null, null).ShouldBeOfType<AdmissionDecision.Admit>();

        var later = Hand(jobs, Echo("later"));
        Row(later).State.ShouldBe(JobState.Queued);
        Row(later).Step.ShouldNotBeNull().ShouldContain($"a benchmark ({bench}) holds the node");

        await gone(bench);
    }

    // PIL762: a step never names a job that holds nothing. A benchmark yielding to outside load is passed by the walk with its clones
    // free, so a later job sharing a clone with it waits for the slot, not for the benchmark.
    [Fact]
    public async Task AJobBehindAYieldingBenchmarkThatSharesACloneDoesNotNameTheBenchmark()
    {
        double? outside = 90;
        _cpu = 95;
        var (jobs, clock, _, gone) = Idle(() => _cpu, () => outside);
        jobs.MaxRunning = 1;
        var dirLib = Path.Combine(Path.GetTempPath(), "org-fake", "DIR.Lib");
        jobs.SiblingsOf = job => job.Command.Contains("shared") ? [dirLib] : [];
        var first = Hand(jobs, Sleep(30));
        await Until(first, j => j.State == JobState.Running);
        var bench = HandBench(jobs, "echo 'shared'; sleep 30");
        Pass(jobs, clock, Minute);
        Row(bench).Step.ShouldNotBeNull().ShouldContain("waits for a quiet CPU");

        var later = Hand(jobs, "echo 'shared'; sleep 30");

        Row(later).State.ShouldBe(JobState.Queued);
        Row(later).Step.ShouldNotBeNull().ShouldNotContain($"waits behind job {bench}");
        await gone(first);
    }

    [Fact]
    public async Task ABenchGivesWayToOutsideLoadOnlyOnceItHasLastedAMinuteInEverySample()
    {
        double? outside = 2;
        _cpu = 40;
        var (jobs, clock, _, gone) = Idle(() => _cpu, () => outside);
        jobs.MaxRunning = 4;
        var first = Hand(jobs, Sleep(30));
        await Until(first, j => j.State == JobState.Running);
        var bench = HandBench(jobs, Echo("bench"));

        // One sample over the limit starts nothing behind it, nor do 45 s of them.
        outside = 90;
        _cpu = 95;
        var later = Hand(jobs, Sleep(30));
        Row(later).State.ShouldBe(JobState.Queued);
        Pass(jobs, clock, TimeSpan.FromSeconds(45));
        Row(later).State.ShouldBe(JobState.Queued);
        Row(bench).Step.ShouldNotBeNull().ShouldNotContain("other jobs run meanwhile");

        // One sample at the limit begins the minute again.
        outside = 15;
        Pass(jobs, clock, Step);
        outside = 90;
        Pass(jobs, clock, Minute);
        Row(later).State.ShouldBe(JobState.Queued);

        Pass(jobs, clock, Step);
        await Until(later, j => j.State == JobState.Running);
        Row(bench).State.ShouldBe(JobState.Queued);
        Row(bench).Step.ShouldNotBeNull().ShouldContain("other jobs run meanwhile");

        await gone(later);
        await gone(first);
    }

    [Fact]
    public async Task ABenchQueuedPastTheBoundGivesWayOnlyToLoadThatHasLastedFiveMinutes()
    {
        double? outside = 2;
        _cpu = 40;
        var (jobs, clock, _, gone) = Idle(() => _cpu, () => outside);
        jobs.MaxRunning = 4;
        var first = Hand(jobs, Sleep(30));
        await Until(first, j => j.State == JobState.Running);
        var bench = HandBench(jobs, Echo("bench"));
        clock.Advance(TimeSpan.FromMinutes(31));
        Look(jobs);

        outside = 90;
        _cpu = 95;
        var later = Hand(jobs, Sleep(30));
        Pass(jobs, clock, TimeSpan.FromMinutes(2));
        Row(later).State.ShouldBe(JobState.Queued);
        Pass(jobs, clock, TimeSpan.FromMinutes(3) - Step);
        Row(later).State.ShouldBe(JobState.Queued);

        Pass(jobs, clock, Step);
        await Until(later, j => j.State == JobState.Running);
        Row(bench).State.ShouldBe(JobState.Queued);

        await gone(later);
        await gone(first);
    }

    [Fact]
    public async Task ABenchWhoseLastRunningJobEndsOnAStillBusyCpuStartsAtTheFirstQuietSample()
    {
        double? outside = 2;
        _cpu = 80;
        var (jobs, clock, _, gone) = Idle(() => _cpu, () => outside);
        jobs.MaxRunning = 4;
        var first = Hand(jobs, Sleep(30));
        await Until(first, j => j.State == JobState.Running);
        var bench = HandBench(jobs, Echo("bench"));
        Pass(jobs, clock, TimeSpan.FromMinutes(10));
        var later = Hand(jobs, Sleep(30));

        // The 80% was the running job's own: the time it has lasted is counted only from when that job ended.
        await gone(first);
        Look(jobs);
        Pass(jobs, clock, TimeSpan.FromSeconds(30));
        Row(later).State.ShouldBe(JobState.Queued);
        Row(bench).State.ShouldBe(JobState.Queued);

        _cpu = 5;
        Look(jobs);
        await Until(bench, j => j.State == JobState.Succeeded);
        Look(jobs);
        await Until(later, j => j.State == JobState.Running);
        await gone(later);
    }

    [Fact]
    public async Task ScannerLoadBesideARunningJobStartsNothingAndWithNoPilotJobRunningABusyCpuDoes()
    {
        var (jobs, clock, _, gone) = Idle();
        jobs.MaxRunning = 4;
        double total = 60, owned = 40, serving = 20;
        void Sample() => _state.PutMachine(new MachineRow
        {
            SampledAt = clock.GetUtcNow(), CpuPercent = total, OwnedCpuPercent = owned, ServingCpuPercent = serving,
            Cores = 16, MemoryUsed = 1, MemoryTotal = 2, Processes = [],
        });
        Sample();
        var first = Hand(jobs, Sleep(30));
        await Until(first, j => j.State == JobState.Running);
        var bench = HandBench(jobs, Echo("bench"));
        var later = Hand(jobs, Sleep(30));

        // All the load outside pilot is a scanner's, beside the job it scans for.
        Pass(jobs, clock, TimeSpan.FromMinutes(10), Sample);
        Row(later).State.ShouldBe(JobState.Queued);

        // With no pilot job running the whole CPU counts, the scanner's share with it.
        (total, owned, serving) = (40, 0, 40);
        await gone(first);
        Pass(jobs, clock, TimeSpan.FromSeconds(45), Sample);
        Row(later).State.ShouldBe(JobState.Queued);

        Pass(jobs, clock, TimeSpan.FromSeconds(75), Sample);
        await Until(later, j => j.State == JobState.Running);
        Row(bench).State.ShouldBe(JobState.Queued);
        await gone(later);
    }

    // A sample where all the CPU outside pilot is the System process's, its serving share worked out as the sampler works it out.
    private void PutSystem(Clock clock, double system, double owned = 0)
    {
        // 16 cores over 15 s offer 240 s of CPU time, so System used this much of them.
        var wall = TimeSpan.FromSeconds(15);
        List<MachineSampler.ProcessSample> processes = [new(4, "System", TimeSpan.FromSeconds(system * 2.4), 1)];
        var serving = MachineSampler.ServingPercent(processes, new Dictionary<int, TimeSpan> { [4] = TimeSpan.Zero }, wall, 16,
            new Dictionary<int, int>(), new Dictionary<int, string>());
        _state.PutMachine(new MachineRow
        {
            SampledAt = clock.GetUtcNow(), CpuPercent = owned + system, OwnedCpuPercent = owned, ServingCpuPercent = serving,
            Cores = 16, MemoryUsed = 8L << 30, MemoryTotal = 32L << 30, Processes = [],
        });
    }

    [Fact]
    public async Task SystemLoadBesideARunningJobStartsNothingBehindTheBenchmark()
    {
        var (jobs, clock, _, gone) = Idle();
        jobs.MaxRunning = 4;
        void Sample() => PutSystem(clock, 20, owned: 40);
        Sample();
        var first = Hand(jobs, Sleep(30));
        await Until(first, j => j.State == JobState.Running);
        var bench = HandBench(jobs, Echo("bench"));
        var later = Hand(jobs, Sleep(30));

        Pass(jobs, clock, TimeSpan.FromMinutes(10), Sample);

        Row(later).State.ShouldBe(JobState.Queued);
        Row(bench).State.ShouldBe(JobState.Queued);
        Row(bench).Step.ShouldNotBeNull().ShouldContain($"job {first} is running");
        await gone(first);
    }

    [Fact]
    public async Task SystemLoadWithNoPilotJobRunningStartsOneJobBehindTheBenchmarkAtATime()
    {
        var (jobs, clock, _, gone) = Idle();
        jobs.MaxRunning = 4;
        var system = 20d;
        void Sample() => PutSystem(clock, system);
        Sample();
        // The bench is queued on a busy CPU with nothing running, so what is queued after it waits behind it.
        var bench = HandBench(jobs, Echo("bench"));
        var one = Hand(jobs, Sleep(30));
        // Another command: the same one queued again would drop the first (PIL1396).
        var two = Hand(jobs, Sleep(31));

        Pass(jobs, clock, TimeSpan.FromSeconds(45), Sample);
        Row(one).State.ShouldBe(JobState.Queued);
        Pass(jobs, clock, TimeSpan.FromSeconds(30), Sample);
        await Until(one, j => j.State == JobState.Running);
        Pass(jobs, clock, TimeSpan.FromMinutes(5), Sample);
        Row(two).State.ShouldBe(JobState.Queued);

        await gone(one);
        Pass(jobs, clock, TimeSpan.FromSeconds(45), Sample);
        Row(two).State.ShouldBe(JobState.Queued);
        Pass(jobs, clock, TimeSpan.FromSeconds(30), Sample);
        await Until(two, j => j.State == JobState.Running);
        await gone(two);

        system = 2;
        Sample();
        Look(jobs);
        (await Until(bench, j => j.State is JobState.Running or JobState.Succeeded)).Kind.ShouldBe(JobKind.Bench);
    }

    [Fact]
    public async Task ABenchPastTheBoundRingsForSystemLoadOnlyOnceNoOrdinaryJobRuns()
    {
        var (jobs, clock, _, gone) = Idle();
        jobs.MaxRunning = 4;
        void Sample() => PutSystem(clock, 20, owned: 40);
        Sample();
        var first = Hand(jobs, Sleep(30));
        await Until(first, j => j.State == JobState.Running);
        var bench = HandBench(jobs, Echo("bench"));

        Pass(jobs, clock, TimeSpan.FromMinutes(31), Sample);
        BenchCards().ShouldBeEmpty();

        await gone(first);
        // The look at the job's end comes before a new sample: the held one was taken while the job ran, so it raises nothing.
        clock.Advance(TimeSpan.FromSeconds(1));
        Look(jobs);
        BenchCards().ShouldBeEmpty();

        // The first sample after it spans the job's last seconds, which read as load outside pilot, so it raises nothing either.
        Pass(jobs, clock, Step, () => PutSystem(clock, 20));
        BenchCards().ShouldBeEmpty();

        Pass(jobs, clock, Step, () => PutSystem(clock, 20));

        BenchCards().ShouldHaveSingleItem().Subject.ShouldBe(Verbs.JobTarget(bench));
    }

    [Fact]
    public async Task ABenchPastTheBoundRingsNothingForTheEndedJobsShareInTheFirstSampleAfterIt()
    {
        var (jobs, clock, _, gone) = Idle();
        jobs.MaxRunning = 4;
        PutCpu(clock, 62, owned: 60);
        var first = Hand(jobs, Sleep(30));
        await Until(first, j => j.State == JobState.Running);
        var bench = HandBench(jobs, Echo("bench"));
        Pass(jobs, clock, TimeSpan.FromMinutes(31), () => PutCpu(clock, 62, owned: 60));

        await gone(first);
        Pass(jobs, clock, Step, () => PutCpu(clock, 40));
        Row(bench).State.ShouldBe(JobState.Queued);
        BenchCards().ShouldBeEmpty();

        Pass(jobs, clock, Step, () => PutCpu(clock, 2));

        BenchCards().ShouldBeEmpty();
        await Until(bench, j => j.State != JobState.Queued);
    }

    [Fact]
    public void ABenchStillWaitsWhenTheOnlyOutsideLoadRunsAtIdle()
    {
        var (jobs, clock, _, _) = Idle();
        jobs.MaxRunning = 4;
        jobs.Priority = JobPriority.Normal;
        _state.PutMachine(new MachineRow
        {
            SampledAt = clock.GetUtcNow(), CpuPercent = 40, OwnedCpuPercent = 0, OutsideIdleCpuPercent = 40, OutsideBelowNormalCpuPercent = 0,
            Cores = 16, MemoryUsed = 8L << 30, MemoryTotal = 32L << 30, Processes = [],
        });

        var bench = HandBench(jobs, Echo("bench"));

        Row(bench).State.ShouldBe(JobState.Queued);
        Row(bench).Step.ShouldNotBeNull().ShouldContain("a benchmark waits for a quiet CPU (40% now, 40% outside pilot");
    }

    // Of a real machine's memory: with a total of a few bytes every row reads as changed, and none would go unpublished.
    private void PutCpu(DateTimeOffset at, double total, double owned = 0) => _state.PutMachine(new MachineRow
    {
        SampledAt = at, CpuPercent = total, OwnedCpuPercent = owned, Cores = 16, MemoryUsed = 8L << 30, MemoryTotal = 32L << 30, Processes = [],
    });

    private void PutCpu(Clock clock, double total, double owned = 0) => PutCpu(clock.GetUtcNow(), total, owned);

    [Fact]
    public async Task AHeldSampleFromBeforeTheLastJobEndedDoesNotBeginTheMinute()
    {
        var (jobs, clock, _, gone) = Idle();
        jobs.MaxRunning = 4;
        PutCpu(clock, 80, owned: 78);
        var first = Hand(jobs, Sleep(30));
        await Until(first, j => j.State == JobState.Running);
        var bench = HandBench(jobs, Echo("bench"));
        var later = Hand(jobs, Sleep(30));

        // The job ends 58 s after the held sample, and the next one, 2 s on, still reads 80%.
        clock.Advance(TimeSpan.FromSeconds(58));
        await gone(first);
        Look(jobs);
        clock.Advance(TimeSpan.FromSeconds(2));
        PutCpu(clock, 80);
        Look(jobs);
        Row(later).State.ShouldBe(JobState.Queued);
        Row(bench).State.ShouldBe(JobState.Queued);

        // A minute of samples all taken since the job ended does start it.
        Pass(jobs, clock, Minute, () => PutCpu(clock, 80));
        await Until(later, j => j.State == JobState.Running);
        await gone(later);
    }

    [Fact]
    public async Task AKeptJobsOwnCpuIsNotLoadThatLasted()
    {
        _cpu = 80;
        var (jobs, clock, _, gone) = Idle(() => _cpu, () => 2);
        jobs.MaxRunning = 4;
        var kept = HandKept(jobs, Sleep(30));
        await Until(kept, j => j.State == JobState.Running);
        Pass(jobs, clock, TimeSpan.FromMinutes(10));
        var bench = HandBench(jobs, Echo("bench"));

        await gone(kept);
        var later = Hand(jobs, Sleep(30));

        Row(later).State.ShouldBe(JobState.Queued);
        Row(bench).State.ShouldBe(JobState.Queued);
    }

    [Fact]
    public async Task AJobThatStartsAndEndsBetweenTwoLooksBeginsTheMinuteAgain()
    {
        var (jobs, clock, _, gone) = Idle();
        jobs.MaxRunning = 4;
        // Pilot's own (its sessions' CPU): outside load would let the job behind start whatever ran meanwhile.
        PutCpu(clock, 80, owned: 78);
        Look(jobs);
        Pass(jobs, clock, TimeSpan.FromSeconds(45), () => PutCpu(clock, 80, owned: 78));

        // The look that starts it is the last one before it ends, so none sees it running.
        var brief = Hand(jobs, Sleep(30));
        await Until(brief, j => j.State == JobState.Running);
        clock.Advance(TimeSpan.FromSeconds(12));
        await gone(brief);
        clock.Advance(TimeSpan.FromSeconds(3));
        PutCpu(clock, 80, owned: 78);
        var bench = HandBench(jobs, Echo("bench"));
        var later = Hand(jobs, Sleep(30));
        Row(later).State.ShouldBe(JobState.Queued);
        Row(bench).State.ShouldBe(JobState.Queued);

        // A minute of samples all taken since it ended does start the job behind.
        Pass(jobs, clock, Minute, () => PutCpu(clock, 80, owned: 78));
        await Until(later, j => j.State == JobState.Running);
        await gone(later);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASampleFromBeforeTheNodeStartedDoesNotBeginTheMinute(bool restored)
    {
        // Close enough before the start that the time without samples does not end the span by itself.
        PutCpu(new Clock().GetUtcNow() - TimeSpan.FromSeconds(40), 80);
        if (restored)
        {
            // A restart restores the held row from the store and no sample beside it.
            _state.TakeMachineSamples().ShouldHaveSingleItem();
        }
        var (jobs, clock, _, gone) = Idle();
        jobs.MaxRunning = 4;
        var bench = HandBench(jobs, Echo("bench"));
        var later = Hand(jobs, Sleep(30));

        clock.Advance(TimeSpan.FromSeconds(5));
        PutCpu(clock, 80);
        Look(jobs);
        Pass(jobs, clock, TimeSpan.FromSeconds(45), () => PutCpu(clock, 80));
        Row(later).State.ShouldBe(JobState.Queued);
        Row(bench).State.ShouldBe(JobState.Queued);

        Pass(jobs, clock, Step, () => PutCpu(clock, 80));
        await Until(later, j => j.State == JobState.Running);
        await gone(later);
    }

    [Fact]
    public async Task TimeTheMachineSleptIsNotLoadThatLasted()
    {
        var (jobs, clock, _, gone) = Idle();
        jobs.MaxRunning = 4;
        PutCpu(clock, 80);
        var bench = HandBench(jobs, Echo("bench"));
        Pass(jobs, clock, Minute, () => PutCpu(clock, 80));
        Row(bench).Step.ShouldNotBeNull().ShouldContain("other jobs run meanwhile");

        // The first look after the sleep comes before the first sample, then with one sample either side of it.
        clock.Advance(TimeSpan.FromMinutes(10));
        var later = Hand(jobs, Sleep(30));
        Row(later).State.ShouldBe(JobState.Queued);
        PutCpu(clock, 80);
        Look(jobs);
        Row(later).State.ShouldBe(JobState.Queued);
        Pass(jobs, clock, TimeSpan.FromSeconds(45), () => PutCpu(clock, 80));
        Row(later).State.ShouldBe(JobState.Queued);

        Pass(jobs, clock, Step, () => PutCpu(clock, 80));
        await Until(later, j => j.State == JobState.Running);
        await gone(later);
    }

    [Fact]
    public async Task AQuietSampleBetweenTwoLooksBeginsTheMinuteAgainEvenWhenItIsNotPublished()
    {
        var (jobs, clock, _, gone) = Idle();
        jobs.MaxRunning = 4;
        PutCpu(clock, 40, owned: 38);
        var first = Hand(jobs, Sleep(30));
        await Until(first, j => j.State == JobState.Running);
        var bench = HandBench(jobs, Echo("bench"));
        var later = Hand(jobs, Sleep(30));
        // Each busy sample moves enough to be published, so a look that read the held row alone would see every one of them.
        foreach (var total in new[] { 60, 56, 60, 56 })
        {
            Pass(jobs, clock, Step, () => PutCpu(clock, total, owned: 40));
        }

        // 14% outside is within 3 points of the held 16%, so the row is not published; it is a sample all the same.
        clock.Advance(TimeSpan.FromSeconds(5));
        var held = _state.Machine();
        PutCpu(clock, 54, owned: 40);
        _state.Machine().ShouldBeSameAs(held);

        // A minute after the first busy sample, and busy again.
        clock.Advance(TimeSpan.FromSeconds(10));
        PutCpu(clock, 60, owned: 40);
        Look(jobs);
        Row(later).State.ShouldBe(JobState.Queued);
        Row(bench).State.ShouldBe(JobState.Queued);

        Pass(jobs, clock, Minute, () => PutCpu(clock, 60, owned: 40));
        await Until(later, j => j.State == JobState.Running);
        await gone(later);
        await gone(first);
    }

    [Fact]
    public async Task ASecondQueuedBenchCountsTheJobsThatStartedAheadOfBoth()
    {
        var (jobs, clock, told, gone) = Overtaken();
        var first = HandBench(jobs, Echo("first"));
        var second = HandBench(jobs, Echo("second"));
        Pass(jobs, clock, Minute);
        var run = await StartAhead(jobs);

        // No dispatcher loop runs here, so the test hands it the withdrawal of the queued benchmark itself.
        jobs.Dispatch(new JobRunner.Withdrawn(first, "controller"));
        Row(first).State.ShouldBe(JobState.Cancelled);
        Pass(jobs, clock, TimeSpan.FromMinutes(31));

        BenchCards().ShouldHaveSingleItem().Subject.ShouldBe(Verbs.JobTarget(second));
        told.ShouldHaveSingleItem().ShouldContain($"1 job started ahead of it: {run}.");
        await gone(run);
    }

    [Fact]
    public async Task ACardHeldForAnInvestigatorStaysHeldWhenToldAgain()
    {
        var (jobs, clock, told, gone) = Overtaken();
        var bench = HandBench(jobs, Echo("bench"));
        Pass(jobs, clock, TimeSpan.FromMinutes(31));
        var raised = BenchCards().ShouldHaveSingleItem();
        raised.Subject.ShouldBe(Verbs.JobTarget(bench));
        _state.UpdateCard(raised.Id, raised.Title, Investigator.HeldLead + raised.Detail, raised.Choices, raised.Link);
        var run = await StartAhead(jobs);

        Pass(jobs, clock, TimeSpan.FromMinutes(31));

        told.Count.ShouldBe(2);
        var card = BenchCards().ShouldHaveSingleItem();
        Investigator.IsHeld(card.Detail).ShouldBeTrue();
        card.Detail.ShouldNotBeNull().ShouldContain($"1 job started ahead of it: {run}.");
        await gone(run);
    }
}
