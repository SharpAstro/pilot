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

    private Clock? _clockOrNull;
    private Clock _clock { get => _clockOrNull ?? throw new InvalidOperationException("_clock is read before Full() set it"); set => _clockOrNull = value; }

    private JobRunner Full()
    {
        var (jobs, clock, _, _) = Idle();
        _clock = clock;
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

    [Fact]
    public async Task AReplacementKeepsTheWaitOfTheJobItReplacedSoTheBoundIsNotReset()
    {
        var jobs = Full();
        // The holder gets the longest timeout: JobOrder.WaitBound equals the default timeout, so advancing the fake clock past the
        // bound would otherwise time the holder out, free the slot and let the queued job start before the replacement arrives.
        var running = HandTimed(jobs, Sleep(30), (int)JobRunner.MaxTimeout.TotalSeconds);
        await Until(running, j => j.State == JobState.Running);
        var a = Hand(jobs, "echo fix");
        var queuedAt = Row(a).QueuedAt.ShouldNotBeNull();
        _clock.Advance(JobOrder.WaitBound + TimeSpan.FromMinutes(1));
        var other = Hand(jobs, "echo other");
        var again = Hand(jobs, "echo fix");

        Row(a).State.ShouldBe(JobState.Cancelled);
        Row(a).Error.ShouldNotBeNull().ShouldContain($"replaced by {again}");
        Row(again).QueuedAt.ShouldBe(queuedAt, "the survivor carries the older's wait, not a fresh one");
        Row(again).QueuedAt.ShouldNotBeNull().ShouldBeLessThan(Row(other).QueuedAt.ShouldNotBeNull(), "so it still sorts ahead of the job queued in between");
        (_clock.GetUtcNow() - Row(again).QueuedAt.ShouldNotBeNull()).ShouldBeGreaterThan(JobOrder.WaitBound);
    }

    [Fact]
    public async Task TheSameCommandInAnotherFolderIsNotReplaced()
    {
        var jobs = Full();
        var running = Hand(jobs, Sleep(30));
        await Until(running, j => j.State == JobState.Running);
        var a = Hand(jobs, "echo fix");
        var elsewhere = Row(a) with { Id = "ffff0003", Cwd = Path.Combine(_root, "elsewhere") };
        _state.PutJob(elsewhere);
        jobs.Dispatch(new JobRunner.HandedOver(elsewhere));

        Row(a).State.ShouldBe(JobState.Queued);
        Row("ffff0003").State.ShouldBe(JobState.Queued);
    }
}
