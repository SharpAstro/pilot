using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>PIL1816: what Node.Lib reported held when a job started reaches its row, and the node's log names a hold that did not apply once.</summary>
[Collection(JobsCollection.Name)]
public sealed class JobHeldTests() : JobTestsBase(fakeLauncher: true)
{
    private const string Priority = "priority: applied (the whole tree)";
    private const string NoScope = "scope: not available (no user bus)";

    [Fact]
    public async Task ALaunchersReportReachesTheRow()
    {
        Fake.ShouldNotBeNull().Report = ([Priority, NoScope], [NoScope]);

        var id = Run("echo one").Made.ShouldNotBeNull();
        var job = await Until(id, j => j.Pid is not null);

        job.Held.ShouldBe([Priority, NoScope]);
    }

    [Fact]
    public async Task ANotAppliedHoldIsLoggedOnceAcrossTwoJobs()
    {
        Fake.ShouldNotBeNull().Report = ([Priority, NoScope], [NoScope]);

        var first = Run("echo one").Made.ShouldNotBeNull();
        await Until(first, j => j.Pid is not null);
        var second = Run("echo two").Made.ShouldNotBeNull();
        await Until(second, j => j.Pid is not null);

        var lines = LogText().ReplaceLineEndings("\n").Split('\n').Where(l => l.Contains(NoScope)).ToArray();
        lines.ShouldBe([$"jobs: {first}: {NoScope}"]);
        LogText().ShouldNotContain(Priority);
    }

    [Fact]
    public async Task ARowWithNoReportReadsAsBefore()
    {
        var id = Run("echo one").Made.ShouldNotBeNull();
        var job = await Until(id, j => j.Pid is not null);

        job.Held.ShouldBeNull();
        LogText().ShouldNotContain("jobs: " + id);
    }

    [Fact]
    [Trait("Category", "Slow")] // a real detached start through Node.Lib
    public async Task ARealWindowsStartSaysItsGroupApplied()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "the group is a Windows job object here");
        RealLauncher();

        var id = Run("echo held").Made.ShouldNotBeNull();
        var job = await Until(id, j => j.Held is not null);

        job.Held.ShouldNotBeNull().ShouldContain(l => l.StartsWith("group: applied", StringComparison.Ordinal));
    }
}
