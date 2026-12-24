using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>The cores a job's tree used, worked out from its CPU time at each look (PIL986): in memory, on a fake clock, with no process.</summary>
[Collection(JobsCollection.Name)]
public sealed class JobCpuTests : JobTestsBase
{
    private static readonly DateTimeOffset Start = new(2026, 12, 18, 9, 0, 0, TimeSpan.Zero);

    private static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);

    public JobCpuTests() : base(fakeLauncher: true)
    {
    }

    [Fact]
    public void TheAverageIsAllTheCpuOverAllTheTimeAndThePeakTheHighestDifference()
    {
        var meter = new JobCpuMeter();
        meter.Look(Start, S(0), TimeSpan.Zero);
        meter.Look(Start + S(2), S(1), TimeSpan.Zero);   // 0.5 cores
        meter.Look(Start + S(4), S(5), TimeSpan.Zero);   // 2 cores
        meter.Look(Start + S(8), S(6), TimeSpan.Zero);   // 0.25 cores

        meter.CoresAverage.ShouldBe(6.0 / 8);
        meter.CoresPeak.ShouldBe(2.0);
    }

    [Fact]
    public void TimeSpentPausedCountsForNeitherTheCpuNorTheTime()
    {
        var meter = new JobCpuMeter();
        meter.Look(Start, S(0), TimeSpan.Zero);
        meter.Look(Start + S(2), S(2), TimeSpan.Zero);                // 1 core
        // Paused for 10 of the next 12 seconds: only the 2 seconds it ran are time, and it used 2 seconds of CPU in them.
        meter.Look(Start + S(14), S(4), S(10));

        meter.CoresAverage.ShouldBe(1.0);
        meter.CoresPeak.ShouldBe(1.0);

        // A look while it is still paused sees no time, so it adds none and divides by none.
        meter.Look(Start + S(20), S(4), S(16));
        meter.CoresAverage.ShouldBe(1.0);
    }

    [Fact]
    public void AJobTakenOverAfterARestartIsMeasuredFromItsFirstLook()
    {
        // The tree has used 500 s of CPU by the time the new node first looks: none of that is in the figure.
        var meter = new JobCpuMeter();
        meter.Look(Start + S(3600), S(500), S(30));
        meter.CoresAverage.ShouldBeNull();
        meter.CoresPeak.ShouldBeNull();

        meter.Look(Start + S(3602), S(503), S(30));
        meter.CoresAverage.ShouldBe(1.5);
        meter.CoresPeak.ShouldBe(1.5);
    }

    [Fact]
    public void AJobTooShortToMeasureHasNoCores()
    {
        var once = new JobCpuMeter();
        once.Look(Start, S(1), TimeSpan.Zero);
        once.CoresAverage.ShouldBeNull();

        var none = new JobCpuMeter();
        none.CoresAverage.ShouldBeNull();
        none.CoresPeak.ShouldBeNull();

        // Two looks at the same instant see no time either.
        var same = new JobCpuMeter();
        same.Look(Start, S(0), TimeSpan.Zero);
        same.Look(Start, S(1), TimeSpan.Zero);
        same.CoresAverage.ShouldBeNull();
    }

    [Fact]
    public void AReadingThatFellOrCouldNotBeTakenIsSkipped()
    {
        var meter = new JobCpuMeter();
        meter.Look(Start, S(10), TimeSpan.Zero);
        meter.Look(Start + S(2), null, TimeSpan.Zero);   // could not be read: no base moved
        meter.Look(Start + S(4), S(12), TimeSpan.Zero);  // 2 s over the 4 s since the last reading: 0.5 cores
        meter.Look(Start + S(6), S(3), TimeSpan.Zero);   // fell: skipped, and the next difference starts from it
        meter.Look(Start + S(8), S(5), TimeSpan.Zero);   // 1 core

        meter.CoresAverage.ShouldBe(4.0 / 6);
        meter.CoresPeak.ShouldBe(1.0);
    }

    // A meter looked at every 2 s from Start: each call adds `seconds` of a job using `cores`, on a machine at `machine` percent.
    private sealed class Metered
    {
        private DateTimeOffset _now = Start;
        private double _cpu;
        private TimeSpan _paused;

        public JobCpuMeter Meter { get; } = new();

        public Metered() => Meter.Look(_now, S(0), _paused, 10);

        public void Run(double seconds, double cores, double? machine = 10)
        {
            for (var i = 0; i < seconds / 2; i++)
            {
                _now += S(2);
                _cpu += 2 * cores;
                Meter.Look(_now, S(_cpu), _paused, machine);
            }
        }

        public void Pause(double seconds)
        {
            _now += S(seconds);
            _paused += S(seconds);
            Meter.Look(_now, S(_cpu), _paused, 10);
        }

        public void Fall()
        {
            _now += S(2);
            _cpu = 0;
            Meter.Look(_now, S(_cpu), _paused, 10);
        }
    }

    [Fact]
    public void ThereIsNoRecentFigureBeforeThreeMinutesWithRoomAndThenItIsTheHighestSliceNotTheSpike()
    {
        var job = new Metered();
        job.Run(2, 12);     // one 2 s spike
        job.Run(8, 1);      // the rest of its slice: 3.2 cores over the 10 s
        job.Run(160, 1.5);
        job.Meter.CoresRecent.ShouldBeNull();

        job.Run(10, 1.5);
        job.Meter.CoresRecent.ShouldNotBeNull().ShouldBe(3.2, 1e-9);
        job.Meter.CoresPeak.ShouldBe(12);

        // The slice that held the spike leaves the last 18.
        job.Run(10, 1.5);
        job.Meter.CoresRecent.ShouldNotBeNull().ShouldBe(1.5, 1e-9);
    }

    [Theory]
    [InlineData(95.0)]
    [InlineData(80.5)]
    [InlineData(null)]
    public void LooksWithoutRoomNeverGiveARecentFigure(double? machine)
    {
        var job = new Metered();
        job.Run(600, 1.5, machine);

        job.Meter.CoresRecent.ShouldBeNull();
    }

    [Fact]
    public void OneLookWithoutRoomTakesItsWholeSliceOutOfTheCount()
    {
        var job = new Metered();
        job.Run(170, 1.5, 80);
        job.Run(8, 1.5);
        job.Run(2, 1.5, 81);
        job.Meter.CoresRecent.ShouldBeNull();

        job.Run(10, 1.5);
        job.Meter.CoresRecent.ShouldNotBeNull().ShouldBe(1.5, 1e-9);
    }

    [Fact]
    public void LooksWithoutRoomNeverLowerAFigureHeld()
    {
        var job = new Metered();
        job.Run(180, 4);
        job.Run(600, 0.5, 95);
        job.Run(600, 0.5, null);

        job.Meter.CoresRecent.ShouldNotBeNull().ShouldBe(4, 1e-9);
    }

    [Fact]
    public void ABusySliceRaisesTheFigureAtOnceOnAFullCpuTooAndAgesOutBehindEighteenWithRoom()
    {
        var job = new Metered();
        job.Run(180, 1);
        job.Run(10, 6);
        job.Meter.CoresRecent.ShouldNotBeNull().ShouldBe(6, 1e-9);
        job.Run(10, 9, 95);
        job.Meter.CoresRecent.ShouldNotBeNull().ShouldBe(9, 1e-9);

        // 17 newer slices with room: the busy ones are still among what is held.
        job.Run(170, 1);
        job.Meter.CoresRecent.ShouldNotBeNull().ShouldBe(9, 1e-9);
        job.Run(10, 1);
        job.Meter.CoresRecent.ShouldNotBeNull().ShouldBe(1, 1e-9);
    }

    [Fact]
    public void APauseAndAFallenReadingCountForNothing()
    {
        var job = new Metered();
        job.Run(90, 1.5);
        job.Pause(3600);
        job.Fall();
        job.Run(80, 1.5);
        job.Meter.CoresRecent.ShouldBeNull();

        job.Run(10, 1.5);
        job.Meter.CoresRecent.ShouldNotBeNull().ShouldBe(1.5, 1e-9);
    }

    // #2117: the seam the watch's looks go through. A test woken by the tell adds the next step's CPU, so the tell must come after the read:
    // here the add is made inside the tell itself, which needs no thread to show the order.
    [Fact]
    public void ALookIsGivenTheCpuFromBeforeTheTestIsToldOfIt()
    {
        Action<string>? raise = null;
        var (jobs, _, cpu, _) = Idle(cpuRead: (id, _) => raise.ShouldNotBeNull()(id));
        raise = id => cpu[id] += S(15);
        cpu["j1"] = S(1);

        jobs.JobCpu.ShouldNotBeNull()("j1").ShouldBe(S(1));
        cpu["j1"].ShouldBe(S(16));
    }

    [Theory]
    [InlineData(10, 1.5)]
    [InlineData(95, null)]
    public async Task TheWatchGivesTheMeterTheMachinesCpuForAnyJob(double machine, double? recent)
    {
        UseFake();
        var (jobs, clock, cpu, gone) = Idle(machineCpu: () => machine, cpuRead: NoteLook);
        jobs.TreeEvery = JobCpuMeter.SliceAtLeast;
        Fake.ShouldNotBeNull().On(_ => true, FakeScript.Holds());
        var id = Hand(jobs, "dotnet build");
        cpu[id] = TimeSpan.Zero;
        // A slice lies between two readings a look apart, so RecentSlices (18) slices take 19 readings at different times. One more look, since
        // the last one is told before its load is written (20). The 21st is a spare: a first look that starts before the first advance can be
        // followed by one at the same time on the clock, which adds no slice.
        for (var i = 0; i < JobCpuMeter.RecentSlices + 3; i++)
        {
            (await LookAgain(jobs, clock, id)).ShouldBeTrue("the job ended before its watch looked at it");
            cpu[id] += jobs.TreeEvery * 1.5;
        }

        var said = jobs.LoadOf(id).ShouldNotBeNull().CoresRecent;
        if (recent is { } expected)
        {
            said.ShouldNotBeNull().ShouldBe(expected, 0.01);
        }
        else
        {
            said.ShouldBeNull();
        }
        await gone(id);
        await jobs.StopAsync(CancellationToken.None);
    }

    // Slow: it runs a whole job through the runner and waits for its row to be told, which took 15 s on SE1 (the rest of the class is in milliseconds).
    [Fact]
    [Trait("Category", "Slow")]
    public async Task ARunningJobReadsItsLoadAndTheReadingIsGoneOnceItEnds()
    {
        var clock = new Clock();
        var looks = new SemaphoreSlim(0);
        var reads = 0;
        var launcher = new FakeJobLauncher(clock);
        var jobs = new JobRunner(_state, new NodeOptions(Path.Combine(_root, "n.sock"), Path.Combine(_root, "data")), clock)
        {
            Launcher = launcher,
            FreeMemory = () => null,
            // One more second of CPU at each read, as a tree that keeps one core busy.
            JobCpu = _ =>
            {
                var cpu = S(Interlocked.Increment(ref reads));
                looks.Release();
                return cpu;
            },
            MemorySample = _ => 2L << 30,
        };
        clock.Advanced = jobs.NudgeWatches;

        var id = Hand(jobs, Sleep(30));
        await Until(id, j => j.State == JobState.Running);
        await looks.WaitAsync(WaitCeiling, Ct);
        // The dispatcher reads the same hook for its idle check, so a read is not always the watch's look: the clock moves past a look
        // and a read is waited for, three times, and the watch has then looked at least twice with time between.
        for (var i = 0; i < 3; i++)
        {
            clock.Advance(jobs.TreeEvery + S(1));
            await looks.WaitAsync(WaitCeiling, Ct);
        }

        launcher.Finish(id);
        var ended = await Ended(id);

        ended.CoresAverage.ShouldNotBeNull().ShouldBeGreaterThan(0);
        ended.CoresPeak.ShouldNotBeNull().ShouldBeGreaterThanOrEqualTo(ended.CoresAverage.Value);
        jobs.LoadOf(id).ShouldBeNull();
    }
}
