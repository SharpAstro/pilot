using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// Recovery takes up the running jobs before it hands over the queued ones (PIL737, #755): every live job holds its slot in the
/// runner before a queued one reaches the dispatcher. The runner is not started, so the channel only fills and nothing depends on timing (PIL762).
/// </summary>
[Collection(JobsCollection.Name)]
public sealed class JobRecoveryOrderTests : JobTestsBase
{
    public JobRecoveryOrderTests() : base(fakeLauncher: true)
    {
    }

    [Fact]
    public async Task ARunningJobIsAttachedBeforeAnyQueuedJobIsHandedToTheDispatcher()
    {
        // A previous node left one job running (its fake process alive) and one queued behind it.
        var (previous, clock, _, _) = Idle();
        previous.MaxRunning = 1;
        previous.SiblingsOf = _ => [];
        var running = Hand(previous, Sleep(30));
        await Until(running, j => j.State == JobState.Running);
        var queued = Hand(previous, Sleep(30));
        _state.Jobs().Single(j => j.Id == queued).State.ShouldBe(JobState.Queued);

        // The next node: a runner that has not started, over the same rows and the same processes, knowing none of them.
        var launcher = Fake.ShouldNotBeNull();
        using var next = new JobRunner(_state, new NodeOptions(Path.Combine(_root, "n.sock"), Path.Combine(_root, "data")), clock) { Launcher = launcher };
        var handedOverWhenAttached = new List<int>();
        launcher.Attached = _ => handedOverWhenAttached.Add(next.HandedOverWaiting);

        await next.RecoverAsync(Ct);

        handedOverWhenAttached.ShouldNotBeEmpty();
        handedOverWhenAttached.ShouldAllBe(waiting => waiting == 0, "a queued job was handed to the dispatcher before the running one was attached");
        next.HandedOverWaiting.ShouldBe(1);
    }
}
