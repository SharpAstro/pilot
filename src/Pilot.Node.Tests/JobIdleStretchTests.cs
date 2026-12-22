using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// #2093: one job-idle card per idle stretch of a job. A card the node closed because the queue emptied does not come back when another
/// job queues; a new stretch (CPU used, progress moved) has a card of its own. Fake launcher, the test's clock and CPU, no real process.
/// </summary>
[Collection(JobsCollection.Name)]
public sealed class JobIdleStretchTests() : JobTestsBase(fakeLauncher: true)
{
    private void Look(JobRunner jobs, Clock clock, TimeSpan after)
    {
        clock.Advance(after);
        jobs.Dispatch(JobRunner.LookAgain.Instance);
    }

    [Fact]
    public async Task ACardClosedBecauseNothingWaitedStaysClosedHoweverOftenAJobQueuesAgain()
    {
        var (jobs, clock, cpu, gone) = Idle();
        var first = Hand(jobs, Sleep(60));
        var waiter = Hand(jobs, Echo("later"));
        cpu[first] = TimeSpan.FromSeconds(1);
        jobs.Dispatch(JobRunner.LookAgain.Instance);
        Look(jobs, clock, TimeSpan.FromMinutes(16));
        IdleCards().ShouldHaveSingleItem();

        for (var i = 0; i < 3; i++)
        {
            jobs.Dispatch(new JobRunner.Withdrawn(waiter, "controller"));
            IdleCards().ShouldBeEmpty();
            waiter = Hand(jobs, Echo($"again {i}"));
            Look(jobs, clock, TimeSpan.FromMinutes(20));
        }

        IdleCards(openOnly: false).ShouldHaveSingleItem().Outcome.ShouldBe(JobRunner.NothingWaitsOutcome);

        await gone(first);
        await jobs.StopAsync(CancellationToken.None);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ANewStretchAfterCpuOrProgressHasACardOfItsOwn(bool byProgress)
    {
        var (jobs, clock, cpu, gone) = Idle();
        var first = Hand(jobs, Sleep(60));
        var waiter = Hand(jobs, Echo("later"));
        cpu[first] = TimeSpan.FromSeconds(1);
        jobs.Dispatch(JobRunner.LookAgain.Instance);
        Look(jobs, clock, TimeSpan.FromMinutes(16));
        jobs.Dispatch(new JobRunner.Withdrawn(waiter, "controller"));
        Hand(jobs, Echo("another"));

        if (byProgress)
        {
            clock.Advance(TimeSpan.FromMinutes(1));
            _state.PutJob(_state.Jobs().Single(j => j.Id == first) with
            {
                Progress = new JobProgress { Done = 1, Total = 2, Unit = "frames", Source = JobProgress.SourceJob, MovedAt = clock.GetUtcNow() },
            });
        }
        else
        {
            cpu[first] = TimeSpan.FromSeconds(60);
        }
        jobs.Dispatch(JobRunner.LookAgain.Instance);
        IdleCards().ShouldBeEmpty("the new window has only begun");
        Look(jobs, clock, TimeSpan.FromMinutes(16));

        IdleCards().ShouldHaveSingleItem();
        IdleCards(openOnly: false).Count().ShouldBe(2);

        await gone(first);
        await jobs.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task AJobIdlePastItsWindowWithNothingQueuedRaisesItsFirstCardWhenAJobQueues()
    {
        var (jobs, clock, cpu, gone) = Idle();
        var first = Hand(jobs, Sleep(60));
        cpu[first] = TimeSpan.FromSeconds(1);
        jobs.Dispatch(JobRunner.LookAgain.Instance);
        Look(jobs, clock, TimeSpan.FromMinutes(16));
        Look(jobs, clock, TimeSpan.FromMinutes(1));
        IdleCards(openOnly: false).ShouldBeEmpty();

        Hand(jobs, Echo("later"));
        jobs.Dispatch(JobRunner.LookAgain.Instance);

        IdleCards().ShouldHaveSingleItem();

        await gone(first);
        await jobs.StopAsync(CancellationToken.None);
    }
}
