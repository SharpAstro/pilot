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
        var (jobs, clock, cpu, gone) = Idle();
        clock.VirtualTimers = true;
        jobs.Say = (command, _) => Task.FromResult(_state.Complete(command, null));
        Fake.ShouldNotBeNull().On(_ => true, FakeScript.Holds("pilot: progress 100/512 frames: stacking M42", "pilot: progress 412/512 frames: stacking M42"));
        var first = Hand(jobs, "stack M42");
        Hand(jobs, "later");
        cpu[first] = TimeSpan.Zero;

        await AdvanceUntil(clock, When(() => _state.Jobs().Single(j => j.Id == first).Progress is not null, "a report line never wrote the reading to the row"), TimeSpan.FromSeconds(11));

        var row = _state.Jobs().Single(j => j.Id == first);
        row.ProgressSoFar().ShouldNotBeNull().ShouldContain("frames");
        (row.Step ?? "").ShouldNotContain("pilot: progress", Case.Insensitive, "a report line is never the step");

        // The reading moved after the job's start, so the window starts again at the first look past it.
        clock.Advance(TimeSpan.FromMinutes(14));
        jobs.Dispatch(JobRunner.LookAgain.Instance);
        clock.Advance(TimeSpan.FromMinutes(2));
        jobs.Dispatch(JobRunner.LookAgain.Instance);

        IdleCards(openOnly: false).ShouldBeEmpty("the job's reading moved, whatever its CPU");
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
