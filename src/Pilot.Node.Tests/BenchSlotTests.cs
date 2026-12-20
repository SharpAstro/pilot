using System.Threading.Channels;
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

    // What the watches did, in order: a look at a job's tree (and the idle check's read of a running job not paused), at the clock's time,
    // and a job's end.
    private readonly Channel<(string Id, DateTimeOffset At, bool Ended)> _looks = Channel.CreateUnbounded<(string Id, DateTimeOffset At, bool Ended)>();

    /// <summary>The runner of <see cref="JobTestsBase.Idle"/>, four slots, its watches' looks and its jobs' ends told to <see cref="LookAgain"/>.</summary>
    private (JobRunner Jobs, Clock Clock, Func<string, Task> Gone) Watched()
    {
        var (jobs, clock, _, gone) = Idle(() => _cpu, cpuRead: (id, at) => _looks.Writer.TryWrite((id, at, false)));
        jobs.BeforeEndedRow = row => _looks.Writer.TryWrite((row.Id, clock.GetUtcNow(), true));
        jobs.MaxRunning = 4;
        return (jobs, clock, gone);
    }

    /// <summary>
    /// Moves the clock on by the watch's tree interval and waits until <paramref name="id"/>'s watch has looked at its tree at that time or
    /// later (true), or the job has ended (false). A watch checks the job's timeout after each look, so two looks in a row prove the turn of
    /// the first found time left. Bounded by <see cref="JobTestsBase.WaitCeiling"/>, failing naming the job.
    /// </summary>
    private async Task<bool> LookAgain(JobRunner jobs, Clock clock, string id)
    {
        clock.Advance(jobs.TreeEvery);
        var since = clock.GetUtcNow();
        using var ceiling = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        ceiling.CancelAfter(WaitCeiling);
        try
        {
            await foreach (var (seen, at, ended) in _looks.Reader.ReadAllAsync(ceiling.Token))
            {
                if (seen == id && (ended || at >= since))
                {
                    return !ended;
                }
            }
        }
        catch (OperationCanceledException) when (!Ct.IsCancellationRequested)
        {
        }
        throw new TimeoutException($"job {id}'s watch did not look at its tree at {since:O} or later within {WaitCeiling}, nor did the job end");
    }

    private static void Look(JobRunner jobs) => jobs.Dispatch(JobRunner.LookAgain.Instance);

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
        var (jobs, _, _, gone) = Idle(() => _cpu, () => outside);
        jobs.MaxRunning = 4;
        var first = Hand(jobs, Sleep(30));
        await Until(first, j => j.State == JobState.Running);
        var bench = HandBench(jobs, Echo("bench"));

        Row(bench).State.ShouldBe(JobState.Queued);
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
        var (jobs, _, _, gone) = Idle(() => _cpu, () => outside);
        jobs.MaxRunning = 4;
        var bench = HandBench(jobs, Echo("bench"));
        Row(bench).State.ShouldBe(JobState.Queued);
        Row(bench).Step.ShouldNotBeNull().ShouldContain("quiet CPU");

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

        clock.Advance(TimeSpan.FromMinutes(31));
        Look(jobs);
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
        var (jobs, _, _, gone) = Idle(() => _cpu, () => outside);
        jobs.MaxRunning = 1;
        var dirLib = Path.Combine(Path.GetTempPath(), "org-fake", "DIR.Lib");
        jobs.SiblingsOf = job => job.Command.Contains("shared") ? [dirLib] : [];
        var first = Hand(jobs, Sleep(30));
        await Until(first, j => j.State == JobState.Running);
        var bench = HandBench(jobs, "echo 'shared'; sleep 30");
        Row(bench).Step.ShouldNotBeNull().ShouldContain("waits for a quiet CPU");

        var later = Hand(jobs, "echo 'shared'; sleep 30");

        Row(later).State.ShouldBe(JobState.Queued);
        Row(later).Step.ShouldNotBeNull().ShouldNotContain($"waits behind job {bench}");
        await gone(first);
    }
}
