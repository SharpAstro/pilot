using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// pilot #943: right after a restart SE1's status listed 154 strays (wininit, csrss, lsass), the previous node's reading kept on its stored
/// machine row, while `pilot strays` said none. A node started on the store another wrote shows no stray until its own sweep names one.
/// </summary>
public sealed class StrayRestartTests
{
    private static MachineStray Stray(int pid) => new()
    {
        Pid = pid, Name = "lsass", AgeSeconds = 0, Owner = "job j2356", Reason = "still running 33 min after job j2356 ended", KillCommand = $"pilot strays end {pid}",
    };

    private static MachineRow Sample() => new() { SampledAt = DateTimeOffset.UtcNow, CpuPercent = 5, Cores = 16, MemoryUsed = 1L << 30, MemoryTotal = 16L << 30 };

    [Fact]
    public void ARestartedNodeShowsNoStrayThePreviousNodeNamedUntilItsOwnSweepNamesOne()
    {
        var journal = new InMemoryJournal();
        var before = new NodeState(journal, TimeProvider.System);
        before.PutMachine(Sample());
        before.PutStrays([Stray(4242)]);
        before.Snapshot().Machine.ShouldNotBeNull().Strays.ShouldHaveSingleItem();

        var restarted = new NodeState(journal, TimeProvider.System);

        restarted.Strays().ShouldBeEmpty();
        restarted.Snapshot().Machine.ShouldNotBeNull().Strays.ShouldBeEmpty();
        // A sample before the first sweep carries none either; the sweep's own reading is shown once it is made.
        restarted.PutMachine(Sample() with { SampledAt = DateTimeOffset.UtcNow.AddMinutes(5) });
        restarted.Snapshot().Machine.ShouldNotBeNull().Strays.ShouldBeEmpty();
        restarted.PutStrays([Stray(77)]);
        restarted.Strays().ShouldHaveSingleItem().Pid.ShouldBe(77);
        restarted.Snapshot().Machine.ShouldNotBeNull().Strays.ShouldHaveSingleItem().Pid.ShouldBe(77);
    }
}
