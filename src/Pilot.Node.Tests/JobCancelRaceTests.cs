using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// pilot #1433: a cancel that met its job's start between its two looks (the process table, then the row) found no process, then a
/// Running row, answered "job j2 is not running", and the job ran on. ReviewerJobAdoptionTests.Release cancelled j2 just as j1's end
/// started it, and waited 20 s for an end that never came. The cancel reads the row first now: a job read Queued is withdrawn through
/// the dispatcher, which stops it if it has started since. The seam starts the job between the two looks, so the race runs every time.
/// </summary>
[Collection(JobsCollection.Name)]
public sealed class JobCancelRaceTests : JobTestsBase
{
    public JobCancelRaceTests() : base(fakeLauncher: true)
    {
    }

    [Fact]
    public async Task ACancelThatMeetsTheJobsStartBetweenItsLooksStopsIt()
    {
        _jobs.MaxRunning = 1;
        _jobs.SiblingsOf = _ => [];
        _jobs.OneHeavyAtATime = false;
        var holder = Run(Sleep(60)).Made.ShouldNotBeNull();
        await Until(holder, j => j.State == JobState.Running);
        var next = Run(Sleep(60)).Made.ShouldNotBeNull();
        await Until(next, j => j.State == JobState.Queued && j.Step is not null);
        // Between the cancel's looks the holder ends and the dispatcher starts the next job, as j1's end started j2 in the failed run.
        _jobs.CancelLooked = id =>
        {
            if (id != next)
            {
                return;
            }
            Fake.ShouldNotBeNull().Exit(holder, 0);
            Task.Run(() => Until(next, j => j.State == JobState.Running)).Wait(WaitCeiling).ShouldBeTrue("the next job started");
        };

        var cancelled = _jobs.Cancel(new CommandRequest { Verb = Verbs.CancelJob, Target = Verbs.JobTarget(next), Who = "controller" });

        cancelled.Error.ShouldBeNull();
        var job = await Ended(next);
        job.State.ShouldBe(JobState.Cancelled);
    }
}
