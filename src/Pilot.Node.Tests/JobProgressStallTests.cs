using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// #262: a job whose progress moves is not taken for stalled. The job-idle card neither rises nor stays open while the reading moves inside the
/// window, whatever the CPU; a reading that only repeats does not count. Fake launcher, the test's clock and CPU, no real process.
/// </summary>
[Collection(JobsCollection.Name)]
public sealed class JobProgressStallTests() : JobTestsBase(fakeLauncher: true)
{
    private void Read(string id, double done, DateTimeOffset movedAt) =>
        _state.PutJob(_state.Jobs().Single(j => j.Id == id) with
        {
            Progress = new JobProgress { Done = done, Total = 512, Unit = "frames", State = "stacking M42", Source = JobProgress.SourceJob, MovedAt = movedAt },
        });

    [Fact]
    public async Task ANearIdleJobWhoseReadingMovesInsideTheWindowRaisesNoIdleCard()
    {
        UseFake();
        var (jobs, clock, cpu, gone) = Idle();
        var first = Hand(jobs, "stack M42");
        Hand(jobs, "later");
        cpu[first] = TimeSpan.Zero;
        jobs.Dispatch(JobRunner.LookAgain.Instance);

        for (var i = 1; i <= 5; i++)
        {
            clock.Advance(TimeSpan.FromMinutes(10));
            Read(first, i * 100, clock.GetUtcNow());
            jobs.Dispatch(JobRunner.LookAgain.Instance);
        }

        IdleCards(openOnly: false).ShouldBeEmpty("50 minutes at no CPU, but the reading moved in every window");
        await gone(first);
        await jobs.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task AnOpenIdleCardClosesWhenTheReadingMoves()
    {
        UseFake();
        var (jobs, clock, cpu, gone) = Idle();
        var first = Hand(jobs, "stack M42");
        Hand(jobs, "later");
        cpu[first] = TimeSpan.Zero;
        jobs.Dispatch(JobRunner.LookAgain.Instance);
        clock.Advance(TimeSpan.FromMinutes(16));
        jobs.Dispatch(JobRunner.LookAgain.Instance);
        IdleCards().ShouldHaveSingleItem();

        Read(first, 100, clock.GetUtcNow());
        jobs.Dispatch(JobRunner.LookAgain.Instance);

        IdleCards().ShouldBeEmpty();
        IdleCards(openOnly: false).ShouldHaveSingleItem().Outcome.ShouldNotBeNull().ShouldContain("reported progress");
        await gone(first);
        await jobs.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task AReadingThatOnlyRepeatsStillLetsTheCardRiseAndTheCardNamesTheLastReadingAndWhenItMoved()
    {
        UseFake();
        var (jobs, clock, cpu, gone) = Idle();
        var first = Hand(jobs, "stack M42");
        Hand(jobs, "later");
        cpu[first] = TimeSpan.Zero;
        Read(first, 100, clock.GetUtcNow());
        jobs.Dispatch(JobRunner.LookAgain.Instance);

        // The same values again: the reader keeps MovedAt, so nothing moved.
        clock.Advance(TimeSpan.FromMinutes(16));
        jobs.Dispatch(JobRunner.LookAgain.Instance);

        var card = IdleCards().ShouldHaveSingleItem();
        (card.Detail ?? "").ShouldContain("100/512 frames · stacking M42");
        (card.Detail ?? "").ShouldContain("moved 16m");
        await gone(first);
        await jobs.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task TheCardSaysWhenTheJobReportedNoProgress()
    {
        UseFake();
        var (jobs, clock, cpu, gone) = Idle();
        var first = Hand(jobs, "stack M42");
        Hand(jobs, "later");
        cpu[first] = TimeSpan.Zero;
        jobs.Dispatch(JobRunner.LookAgain.Instance);

        clock.Advance(TimeSpan.FromMinutes(16));
        jobs.Dispatch(JobRunner.LookAgain.Instance);

        (IdleCards().ShouldHaveSingleItem().Detail ?? "").ShouldContain("reported no progress");
        await gone(first);
        await jobs.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task AJobThatOnlyPrintsReportLinesCarriesItsReadingOnTheRowAndRaisesNoIdleCard()
    {
        UseFake();
        var (jobs, clock, cpu, gone) = Idle(cpuRead: NoteLook);
        clock.VirtualTimers = true;
        jobs.Say = (command, _) => Task.FromResult(_state.Complete(command, null));
        // The job prints nothing until the test has seen the state each line follows, so no order of the watch's look, its Follow, the fake's
        // print and the test's advance can change what a line meets: no assertion depends on where an advance lands.
        Fake.ShouldNotBeNull().On(_ => true, FakeScript.Holds());
        var first = Hand(jobs, "stack M42");
        Hand(jobs, "later");
        cpu[first] = TimeSpan.Zero;
        // The window's mark is set before any reading (at the start), so the no-card assertion below needs the reading to have moved it.
        jobs.Dispatch(JobRunner.LookAgain.Instance);
        var mark = clock.GetUtcNow();

        // The watch sets its step clock before its first look: past this the step limit counts from a time the test knows, and no advance
        // below can land before the watch has looked.
        (await LookAgain(jobs, clock, first)).ShouldBeTrue($"job {first} ended before its watch looked at it: {_state.Jobs().Single(j => j.Id == first).State}");

        var job = Fake.Job(first);
        job.Print("pilot: progress 100/512 frames: stacking M42");
        await AdvanceUntil(clock, When(() => _state.Jobs().Single(j => j.Id == first).ProgressSoFar() == "100/512 frames · stacking M42", "the first report line never wrote its reading to the row"), TimeSpan.FromSeconds(11));
        (_state.Jobs().Single(j => j.Id == first).Step ?? "").ShouldNotContain("pilot: progress", Case.Insensitive, "a report line is never the step");

        // The running row carries the latest reading.
        job.Print("pilot: progress 412/512 frames: stacking M42");
        await AdvanceUntil(clock, When(() => _state.Jobs().Single(j => j.Id == first).ProgressSoFar() == "412/512 frames · stacking M42", "the second report line never wrote its reading to the row"), TimeSpan.FromSeconds(11));

        // The reading moved after the mark, so the window starts again at the first look past it: 16 minutes on, no card.
        _state.Jobs().Single(j => j.Id == first).Progress.ShouldNotBeNull().MovedAt.ShouldNotBeNull().ShouldBeGreaterThan(mark);
        clock.Advance(mark.AddMinutes(16) - clock.GetUtcNow());
        jobs.Dispatch(JobRunner.LookAgain.Instance);

        IdleCards(openOnly: false).ShouldBeEmpty("the job's reading moved since the window began, whatever its CPU");
        await gone(first);
        await jobs.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task AReadingReadWhileTheRowIsPausedIsKeptAndWrittenAtTheFirstLookPastTheLimitAfterTheResume()
    {
        UseFake();
        var (jobs, clock, cpu, gone) = Idle(cpuRead: NoteLook);
        clock.VirtualTimers = true;
        jobs.Say = (command, _) => Task.FromResult(_state.Complete(command, null));
        Fake.ShouldNotBeNull().On(_ => true, FakeScript.Holds());
        var first = Hand(jobs, "stack M42");
        Hand(jobs, "later");
        cpu[first] = TimeSpan.Zero;
        jobs.Dispatch(JobRunner.LookAgain.Instance);
        (await LookAgain(jobs, clock, first)).ShouldBeTrue($"job {first} ended before its watch looked at it");

        var job = Fake.Job(first);
        job.Print("pilot: progress 100/512 frames: stacking M42");
        await AdvanceUntil(clock, When(() => _state.Jobs().Single(j => j.Id == first).ProgressSoFar() == "100/512 frames · stacking M42", "reading A never reached the row"), TimeSpan.FromSeconds(11));

        // Paused as BenchSlotTests.Freeze does it, then a report line read while paused. Printed after the pause and past the limit, so
        // this test takes the path where the line is read past the limit on the paused row (the next test takes the inside-the-limit one).
        var pausedAt = clock.GetUtcNow();
        _state.PutJob(_state.Jobs().Single(j => j.Id == first) with { PausedAt = pausedAt, Step = "paused" });
        job.Print("pilot: progress 412/512 frames: stacking M42");

        // Past the step limit, two looks of the watch: its turn past the limit has run. The paused row still carries A.
        clock.Advance(jobs.StepEvery);
        (await LookAgain(jobs, clock, first)).ShouldBeTrue();
        (await LookAgain(jobs, clock, first)).ShouldBeTrue();
        _state.Jobs().Single(j => j.Id == first).ProgressSoFar().ShouldBe("100/512 frames · stacking M42", "a paused row is not written");

        // Resumed: the first look past the limit writes the kept reading, though the job printed nothing since.
        // No further StepEvery is added: the looks move the clock only a few seconds, so a write here comes at the first look after the
        // resume (lastStep stayed put on the skipped write), not at a fresh limit counted from the pause.
        _state.PutJob(_state.Jobs().Single(j => j.Id == first) with { PausedAt = null, PausedFor = clock.GetUtcNow() - pausedAt });
        (await LookAgain(jobs, clock, first)).ShouldBeTrue();
        (await LookAgain(jobs, clock, first)).ShouldBeTrue();
        _state.Jobs().Single(j => j.Id == first).ProgressSoFar().ShouldBe("412/512 frames · stacking M42", "the reading read while paused was dropped");

        await gone(first);
        await jobs.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task AReadingReadInsideTheLimitAndPausedBeforeTheLimitPassesIsWrittenAtTheFirstLookAfterTheResume()
    {
        UseFake();
        var (jobs, clock, cpu, gone) = Idle(cpuRead: NoteLook);
        clock.VirtualTimers = true;
        jobs.Say = (command, _) => Task.FromResult(_state.Complete(command, null));
        Fake.ShouldNotBeNull().On(_ => true, FakeScript.Holds());
        var first = Hand(jobs, "stack M42");
        Hand(jobs, "later");
        cpu[first] = TimeSpan.Zero;
        jobs.Dispatch(JobRunner.LookAgain.Instance);
        (await LookAgain(jobs, clock, first)).ShouldBeTrue($"job {first} ended before its watch looked at it");

        // Reading A is printed only once the clock is one StepEvery past the watch's step clock (set before its first look, so at or
        // before now minus StepEvery), so whichever turn reads it is past the limit and writes it at once, at the time it read it. Two looks
        // later its turn has run and the clock is exactly 2 * TreeEvery past that advance: no AdvanceUntil, which can step over the limit
        // again after A's write and leave B read past it on a running row (j15907).
        var job = Fake.Job(first);
        clock.Advance(jobs.StepEvery);
        job.Print("pilot: progress 100/512 frames: stacking M42");
        (await LookAgain(jobs, clock, first)).ShouldBeTrue();
        (await LookAgain(jobs, clock, first)).ShouldBeTrue();
        var a = _state.Jobs().Single(j => j.Id == first);
        a.ProgressSoFar().ShouldBe("100/512 frames · stacking M42", "reading A never reached the row");
        var aMoved = a.Progress.ShouldNotBeNull().MovedAt.ShouldNotBeNull();
        (clock.GetUtcNow() - aMoved).ShouldBeLessThan(jobs.StepEvery - 2 * jobs.TreeEvery, "the clock ran ahead of A's write, so B would be read past the limit");

        // Line B is read inside the limit (at most 4 TreeEvery past A's write, under StepEvery) and kept pending; only then is the row paused.
        job.Print("pilot: progress 412/512 frames: stacking M42");
        (await LookAgain(jobs, clock, first)).ShouldBeTrue();
        (await LookAgain(jobs, clock, first)).ShouldBeTrue();
        var pausedAt = clock.GetUtcNow();
        _state.PutJob(_state.Jobs().Single(j => j.Id == first) with { PausedAt = pausedAt, Step = "paused" });

        clock.Advance(jobs.StepEvery);
        (await LookAgain(jobs, clock, first)).ShouldBeTrue();
        (await LookAgain(jobs, clock, first)).ShouldBeTrue();
        _state.Jobs().Single(j => j.Id == first).ProgressSoFar().ShouldBe("100/512 frames · stacking M42", "a paused row is not written");

        _state.PutJob(_state.Jobs().Single(j => j.Id == first) with { PausedAt = null, PausedFor = clock.GetUtcNow() - pausedAt });
        (await LookAgain(jobs, clock, first)).ShouldBeTrue();
        (await LookAgain(jobs, clock, first)).ShouldBeTrue();
        _state.Jobs().Single(j => j.Id == first).ProgressSoFar().ShouldBe("412/512 frames · stacking M42", "the reading kept pending was dropped by the paused look");

        await gone(first);
        await jobs.StopAsync(CancellationToken.None);
    }

    [Fact]
    public void TheWorkerBriefNamesTheReportLine()
    {
        var text = Briefs.WorkerVerbsSection("pilot");
        text.ShouldContain("pilot: progress <done>/<total> <unit>: <state>");
        text.ShouldContain("pilot: state <words>");
    }
}
