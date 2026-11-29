using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>PIL1396: a job queued again by its owner (same command, same folder) while the first still waits replaces it.</summary>
[Collection(JobsCollection.Name)]
public sealed class CoalesceQueuedJobTests : JobTestsBase
{
    public CoalesceQueuedJobTests() : base(fakeLauncher: true)
    {
    }

    private JobRunner Full()
    {
        var (jobs, _, _, _) = Idle();
        jobs.MaxRunning = 1;
        jobs.SiblingsOf = _ => [];
        jobs.OneHeavyAtATime = false;
        return jobs;
    }

    private JobRow Row(string id) => _state.Jobs().Single(j => j.Id == id);

    [Fact]
    public async Task ThreeQuickSubmissionsRunOnceAndTheFirstTwoEndCancelledNamingTheNewer()
    {
        var jobs = Full();
        var running = Hand(jobs, Sleep(30));
        await Until(running, j => j.State == JobState.Running);
        var a = Hand(jobs, "echo fix");
        var b = Hand(jobs, "echo fix");
        var c = Hand(jobs, "echo fix");

        Row(a).State.ShouldBe(JobState.Cancelled);
        Row(a).Error.ShouldNotBeNull().ShouldContain($"replaced by {b}");
        Row(b).State.ShouldBe(JobState.Cancelled);
        Row(b).Error.ShouldNotBeNull().ShouldContain($"replaced by {c}");
        Row(a).Told.ShouldBeTrue("a replaced job wakes nobody");
        Row(b).Told.ShouldBeTrue();
        Row(c).State.ShouldBe(JobState.Queued);
    }

    [Fact]
    public async Task ARunningJobIsNeverReplaced()
    {
        var jobs = Full();
        var first = Hand(jobs, Sleep(30));
        await Until(first, j => j.State == JobState.Running);
        var second = Hand(jobs, Sleep(30));

        Row(first).State.ShouldBe(JobState.Running);
        Row(second).State.ShouldBe(JobState.Queued);
    }

    [Fact]
    public async Task AnotherCommandStaysQueued()
    {
        var jobs = Full();
        var running = Hand(jobs, Sleep(30));
        await Until(running, j => j.State == JobState.Running);
        var a = Hand(jobs, "echo one");
        var b = Hand(jobs, "echo two");

        Row(a).State.ShouldBe(JobState.Queued);
        Row(b).State.ShouldBe(JobState.Queued);
    }

    [Fact]
    public async Task AnotherSessionsJobStaysQueued()
    {
        var jobs = Full();
        var running = Hand(jobs, Sleep(30));
        await Until(running, j => j.State == JobState.Running);
        var a = Hand(jobs, "echo fix");
        var other = Row(a) with { Id = "ffff0001", Owner = "someone-else" };
        _state.PutJob(other);
        jobs.Dispatch(new JobRunner.HandedOver(other));

        Row(a).State.ShouldBe(JobState.Queued, "another owner's job does not replace it");
        Row("ffff0001").State.ShouldBe(JobState.Queued);
    }

    [Fact]
    public async Task ALegCheckIsNotCoalesced()
    {
        var jobs = Full();
        var running = Hand(jobs, Sleep(30));
        await Until(running, j => j.State == JobState.Running);
        var a = Hand(jobs, "echo fix");
        var check = Row(a) with { Id = "ffff0002", Kind = JobKind.Check };
        _state.PutJob(check);
        jobs.Dispatch(new JobRunner.HandedOver(check));

        Row(a).State.ShouldBe(JobState.Queued);
        Row("ffff0002").State.ShouldBe(JobState.Queued);
    }
}
