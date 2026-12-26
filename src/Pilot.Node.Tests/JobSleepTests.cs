using System.Collections.Concurrent;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>#1889: the time the machine slept is given back to the local jobs that ran across it, so a job is not killed at its timeout on wake.</summary>
[Collection(JobsCollection.Name)]
public sealed class JobSleepTests() : JobTestsBase(fakeLauncher: true)
{
    private static readonly TimeSpan TwoHours = TimeSpan.FromHours(2);

    // A tick of an hour keeps the awake stretches of these tests one step each: a jump past an hour and a minute is a sleep.
    private async Task<(JobRunner Jobs, Clock Clock, SleepClock Sleep, string Id)> Running()
    {
        UseFake();
        var (jobs, clock, cpu, gone) = Idle(cpuRead: NoteLook);
        _gone = gone;
        _cpu = cpu;
        var sleep = new SleepClock(_state, clock) { Tick = TimeSpan.FromHours(1) };
        jobs.Sleep = sleep;
        // A job stopped on wake ends LookAgain at once (false), not at its two-minute ceiling.
        jobs.BeforeEndedRow = ended => NoteEnded(ended.Id, clock.GetUtcNow());
        Fake.ShouldNotBeNull().On(_ => true, FakeScript.Holds());
        var id = HandTimed(jobs, "dotnet build", (int)TwoHours.TotalSeconds);
        (await LookAgain(jobs, clock, id)).ShouldBeTrue("the job ended before its watch looked at it");
        sleep.Observe();
        return (jobs, clock, sleep, id);
    }

    // The CPU time each job's tree has used, as the runner reads it at each look.
    private ConcurrentDictionary<string, TimeSpan> _cpu = new();

    // Ends a held job as the other job tests do, so the stop at the end of a test has nothing running to wait for.
    private Func<string, Task>? _gone;

    private async Task End(string id) => await _gone.ShouldNotBeNull()(id);

    private JobRow Row(string id) => _state.Jobs().Single(j => j.Id == id);

    [Fact]
    public async Task TenAwakeMinutesAndTwoSleptHoursOnATwoHourTimeoutIsStillRunningWithTwoHoursSlept()
    {
        var (jobs, clock, sleep, id) = await Running();

        clock.Advance(TimeSpan.FromMinutes(10));
        sleep.Observe();
        // Nobody observes the clock after the jump: the job loop has to record the span itself, or it is killed on wake.
        clock.Advance(TimeSpan.FromHours(3));
        (await LookAgain(jobs, clock, id)).ShouldBeTrue("the job was stopped on wake");
        // The loop's look is what records the span here, right before its cpu look or its timeout read; the wait still steps the clock
        // a second at a time should a pass come later, so the credit may be the span plus those seconds.
        await When(() =>
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            return Row(id).SleptFor >= TwoHours;
        }, "the job loop did not record the span itself");

        var row = Row(id);
        row.State.ShouldBe(JobState.Running);
        row.SleptFor.ShouldBeInRange(TwoHours, TwoHours + TimeSpan.FromMinutes(1));
        await End(id);
        await jobs.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task ASleepBetweenTheLoopsSleepLookAndItsTimeoutReadDoesNotStopTheJob()
    {
        UseFake();
        // Two reads of the CPU follow the hand-over, in either order: the dispatch's idle check and the watch's first look at its tree.
        var reads = 0;
        var looked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (jobs, clock, _, gone) = Idle(cpuRead: (_, _) =>
        {
            if (Interlocked.Increment(ref reads) == 2)
            {
                looked.TrySetResult();
            }
        });
        var sleep = new SleepClock(_state, clock);
        jobs.Sleep = sleep;
        // No further look at the tree: the loop's only sleep look from here is the one before its timeout.
        jobs.TreeEvery = TimeSpan.FromDays(1);
        Fake.ShouldNotBeNull().On(_ => true, FakeScript.Holds());
        var id = Hand(jobs, "dotnet build");
        await looked.Task.WaitAsync(WaitCeiling, Ct);
        sleep.Observe();
        sleep.Error = new JumpOnFirstLine(() => clock.Advance(TwoHours));

        // The watch alone records this one, and the machine sleeps two hours more before it reads the time left (#2158).
        clock.Advance(TimeSpan.FromMinutes(10));
        await When(() => Row(id).EndedAt is not null || Row(id).SleptFor >= TimeSpan.FromHours(1.9), "the job neither ended nor was given the sleep back");

        var row = Row(id);
        row.State.ShouldBe(JobState.Running, $"error={row.Error}, slept {row.SleptFor}");
        await gone(id);
        await jobs.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task TwoHoursAndAMinuteAwakeIsStoppedAfterItsTimeoutWhateverItSlept()
    {
        var (jobs, clock, sleep, id) = await Running();

        clock.Advance(TimeSpan.FromMinutes(10));
        sleep.Observe();
        clock.Advance(TimeSpan.FromHours(3));
        sleep.Observe();
        (await LookAgain(jobs, clock, id)).ShouldBeTrue("the job was stopped on wake");
        clock.Advance(TimeSpan.FromMinutes(48));
        sleep.Observe();
        (await LookAgain(jobs, clock, id)).ShouldBeTrue("the job was stopped before its awake time was up");

        clock.Advance(TimeSpan.FromMinutes(2));
        await When(() => Row(id).EndedAt is not null, "the job was not stopped once it had run its timeout awake");

        var row = Row(id);
        row.State.ShouldBe(JobState.Failed);
        row.Error.ShouldNotBeNull().ShouldStartWith("stopped after its timeout of ");
        row.SleptFor.ShouldBe(TwoHours);
        await jobs.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task AJobPausedAcrossTheSleepGetsNoDoubleCredit()
    {
        var (jobs, clock, sleep, id) = await Running();

        clock.Advance(TimeSpan.FromMinutes(10));
        sleep.Observe();
        _state.PutJob(Row(id) with { PausedAt = clock.GetUtcNow(), Step = "paused" });
        clock.Advance(TimeSpan.FromHours(3));
        sleep.Observe();

        var row = Row(id);
        row.SleptFor.ShouldBe(TimeSpan.Zero, "the span is already given back as paused time");
        row.PausedAt.ShouldNotBeNull();
        // Thawed before the stop, as a resume would: the fake process is never frozen, so there is nothing for the stop to thaw.
        _state.PutJob(row with { PausedAt = null });
        await End(id);
        await jobs.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task AJobPausedInsideTheSleepIsCreditedOnlyTheTimeBeforeItsPause()
    {
        var (jobs, clock, sleep, id) = await Running();

        clock.Advance(TimeSpan.FromMinutes(10));
        sleep.Observe();
        // The span runs from an hour after the last look to now; the job was frozen from 90 minutes into it, so only the first 30 minutes are the sleep's.
        _state.PutJob(Row(id) with { PausedAt = clock.GetUtcNow().AddHours(1).AddMinutes(30), Step = "paused" });
        clock.Advance(TimeSpan.FromHours(3));
        sleep.Observe();

        Row(id).SleptFor.ShouldBe(TimeSpan.FromMinutes(30));
        _state.PutJob(Row(id) with { PausedAt = null });
        await End(id);
        await jobs.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task ACheckSleptAcrossItsLimitIsNotStopped()
    {
        UseFake();
        var (jobs, clock, _, gone) = Idle(cpuRead: NoteLook);
        var sleep = new SleepClock(_state, clock) { Tick = TimeSpan.FromHours(1) };
        jobs.Sleep = sleep;
        jobs.BeforeEndedRow = ended => NoteEnded(ended.Id, clock.GetUtcNow());
        Fake.ShouldNotBeNull().On(_ => true, FakeScript.Holds());
        var check =jobs.RunCheckAsync("TIA1", "parser", Sleep(60), _root, TwoHours, Ct);
        var row = _state.Jobs().Single(j => j.Kind == JobKind.Check);
        jobs.Dispatch(new JobRunner.HandedOver(row));
        (await LookAgain(jobs, clock, row.Id)).ShouldBeTrue("the check ended before its watch looked at it");
        sleep.Observe();

        clock.Advance(TimeSpan.FromMinutes(10));
        sleep.Observe();
        // No Observe after the jump: the job loop records the span itself.
        clock.Advance(TimeSpan.FromHours(3));
        (await LookAgain(jobs, clock, row.Id)).ShouldBeTrue($"the check was stopped on wake: {Row(row.Id).State} step={Row(row.Id).Step} error={Row(row.Id).Error} exit={Row(row.Id).ExitCode} ended={Row(row.Id).EndedAt:O} now={clock.GetUtcNow():O}, slept {Row(row.Id).SleptFor}");

        check.IsCompleted.ShouldBeFalse();
        await When(() =>
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            return Row(row.Id).SleptFor >= TwoHours;
        }, "the job loop did not record the span itself");
        Row(row.Id).SleptFor.ShouldBeInRange(TwoHours, TwoHours + TimeSpan.FromMinutes(1));
        await gone(row.Id);
        await jobs.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task TheCpuAverageAcrossASleepIsTakenOverTheAwakeTimeOnly()
    {
        var (jobs, clock, sleep, id) = await Running();
        // One core all along while awake: the tree's CPU time grows with the awake time, and not at all while the machine sleeps.
        _cpu[id] = TimeSpan.Zero;
        (await LookAgain(jobs, clock, id)).ShouldBeTrue("the job ended before its first CPU look");
        var used = TimeSpan.Zero;

        used += TimeSpan.FromMinutes(10);
        _cpu[id] = used;
        clock.Advance(TimeSpan.FromMinutes(10));
        sleep.Observe();
        (await LookAgain(jobs, clock, id)).ShouldBeTrue("the job ended before its look after ten awake minutes");
        // The sleep: the clock's tick is an hour, so of three hours the first is awake and the last two slept. Nobody observes the clock but the job loop.
        used += TimeSpan.FromHours(1);
        _cpu[id] = used;
        clock.Advance(TimeSpan.FromHours(3));
        (await LookAgain(jobs, clock, id)).ShouldBeTrue("the job was stopped on wake");

        Row(id).SleptFor.ShouldBeGreaterThanOrEqualTo(TwoHours);
        // Counted over the whole three hours the average would read about a third of a core; over the awake time it is about one.
        jobs.LoadOf(id).ShouldNotBeNull().CoresAverage.ShouldNotBeNull().ShouldBeInRange(0.95, 1.01);
        await End(id);
        await jobs.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task ASleepBetweenTheCpuLooksSleepLookAndItsTimeDoesNotCountAsAwake()
    {
        UseFake();
        var (jobs, clock, cpu, gone) = Idle();
        var sleep = new SleepClock(_state, clock) { Tick = TimeSpan.FromHours(1) };
        jobs.Sleep = sleep;
        // Only the test wakes the watch, so it takes one turn a step: a look at its tree (every turn), then a wait of four hours.
        var fourHours = TimeSpan.FromHours(4);
        using var parked = new SemaphoreSlim(0);
        jobs.TreeEvery = TimeSpan.Zero;
        jobs.FollowEvery = fourHours;
        clock.Advanced = null;
        clock.VirtualTimers = true;
        clock.TimerMade = due =>
        {
            if (due == fourHours)
            {
                parked.Release();
            }
        };
        async Task Parked() => (await parked.WaitAsync(WaitCeiling, Ct)).ShouldBeTrue("the watch did not sit down on its wait");
        async Task Look(string job, TimeSpan used, TimeSpan after)
        {
            cpu[job] = used;
            clock.Advance(after);
            jobs.NudgeWatches();
            await Parked();
        }

        Fake.ShouldNotBeNull().On(_ => true, FakeScript.Holds());
        var id = HandTimed(jobs, "stack M42", (int)JobRunner.MaxTimeout.TotalSeconds);
        await Parked();
        // One core all along while awake.
        await Look(id, TimeSpan.Zero, TimeSpan.Zero);
        sleep.Observe();
        await Look(id, TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(10));

        // Of three hours the first is awake and two slept. The CPU look records that, and the machine sleeps two hours more before it goes on (#2158).
        sleep.Error = new JumpOnFirstLine(() => clock.Advance(TwoHours));
        await Look(id, TimeSpan.FromMinutes(70), TimeSpan.FromHours(3));

        Row(id).SleptFor.ShouldBeGreaterThan(TwoHours, "the second sleep was not seen");
        jobs.LoadOf(id).ShouldNotBeNull().CoresAverage.ShouldNotBeNull().ShouldBeInRange(0.99, 1.01);
        await gone(id);
        await jobs.StopAsync(CancellationToken.None);
    }

    [Fact]
    public void AMirrorOfAnotherNodesJobAndAQueuedJobGetNoSleptTime()
    {
        var time = new Clock();
        var sleep = new SleepClock(_state, time) { Tick = TimeSpan.FromHours(1) };
        var start = time.GetUtcNow();
        _state.PutJob(new JobRow
        {
            Id = "j900", Command = "dotnet build", Cwd = _root, State = JobState.Running, LogPath = "x.log", Timeout = TwoHours, StartedAt = start,
            Node = "DE1", RemoteId = "j7",
        });
        _state.PutJob(new JobRow
        {
            Id = "j901", Command = "dotnet build", Cwd = _root, State = JobState.Queued, LogPath = "y.log", Timeout = TwoHours, StartedAt = start,
        });
        _state.PutJob(new JobRow
        {
            Id = "j902", Command = "dotnet build", Cwd = _root, State = JobState.Running, LogPath = "z.log", Timeout = TwoHours, StartedAt = start,
        });

        sleep.Observe(start);
        sleep.Observe(start.AddHours(3));

        Row("j900").SleptFor.ShouldBe(TimeSpan.Zero, "its process ran on, on the other node");
        Row("j901").SleptFor.ShouldBe(TimeSpan.Zero, "it had not started");
        Row("j902").SleptFor.ShouldBe(TwoHours, "a local running job is given the span back");
    }
}
