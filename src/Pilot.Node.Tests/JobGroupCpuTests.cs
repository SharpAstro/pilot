using Node.Lib.Processes;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// #2093 (PIL2093): the idle check reads a job's CPU from its group, and walks the process table only where there is none. In
/// memory, on the fake clock, launcher and CPU table, with <see cref="JobRunner.JobCpu"/> left unset so the node's own reading runs.
/// </summary>
[Collection(JobsCollection.Name)]
public sealed class JobGroupCpuTests : JobTestsBase
{
    public JobGroupCpuTests() : base(fakeLauncher: true)
    {
    }

    private static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);

    private static DetachedGroupMembers Used(double seconds) => new() { Found = true, CpuTime = S(seconds) };

    // The CPU table the walk reads: one row, the job's wrapper. Swapped whole, since the dispatcher and the watch both read it.
    private volatile SystemProcess[] _table = [];

    private void Walked(int pid, double seconds) => _table = [new SystemProcess(pid, 0, "pwsh.exe", S(seconds), 0, 1)];

    // A runner whose dispatcher is the test, with one job running and a second waiting behind it.
    private (JobRunner Jobs, Clock Clock, FakeJobLauncher Fake, string First, int Pid) Running()
    {
        var clock = new Clock();
        var fake = new FakeJobLauncher(clock);
        var jobs = new JobRunner(_state, new NodeOptions(Path.Combine(_root, "n.sock"), Path.Combine(_root, "data")), clock)
        {
            Launcher = fake,
            FreeMemory = () => null,
            IdleWindow = TimeSpan.FromMinutes(15),
            IdleCpu = S(5),
            MaxRunning = 1,
            SiblingsOf = _ => [],
            CpuTable = into =>
            {
                into.Clear();
                into.AddRange(_table);
                return true;
            },
        };
        clock.Advanced = jobs.NudgeWatches;
        var first = Hand(jobs, Sleep(60));
        Hand(jobs, Echo("later"));
        return (jobs, clock, fake, first, fake.Job(first).Pid);
    }

    private static void Look(JobRunner jobs) => jobs.Dispatch(JobRunner.LookAgain.Instance);

    private async Task Stop(JobRunner jobs, string first)
    {
        await CancelAll(jobs, first);
        await jobs.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task AJobBusyByItsGroupIsNotCalledIdleThoughTheWalkStaysFlat()
    {
        var (jobs, clock, fake, first, pid) = Running();
        Walked(pid, 0.05);
        fake.Group(first, Used(1));
        Look(jobs);
        clock.Advance(TimeSpan.FromMinutes(16));
        fake.Group(first, Used(7));
        Look(jobs);

        IdleCards().ShouldBeEmpty();
        await Stop(jobs, first);
    }

    [Fact]
    public async Task AJobWhoseGroupStaysFlatIsCalledIdleThoughTheWalkRises()
    {
        var (jobs, clock, fake, first, pid) = Running();
        Walked(pid, 100);
        fake.Group(first, Used(1));
        Look(jobs);
        clock.Advance(TimeSpan.FromMinutes(16));
        Walked(pid, 200);
        fake.Group(first, Used(2));
        Look(jobs);

        IdleCards().ShouldHaveSingleItem().Subject.ShouldBe(Verbs.JobTarget(first));
        await Stop(jobs, first);
    }

    [Theory]
    [InlineData(2, true)]
    [InlineData(60, false)]
    public async Task AJobWithNoGroupReadingIsReadByTheWalk(double after, bool idle)
    {
        var (jobs, clock, _, first, pid) = Running();
        Walked(pid, 1);
        Look(jobs);
        clock.Advance(TimeSpan.FromMinutes(16));
        Walked(pid, after);
        Look(jobs);

        IdleCards().Length.ShouldBe(idle ? 1 : 0);
        await Stop(jobs, first);
    }

    [Fact]
    public async Task AJobWhoseGroupCanNoLongerBeReadIsNotReadAsTheWalksLowerTotal()
    {
        var (jobs, clock, fake, first, pid) = Running();
        fake.Group(first, Used(100));
        Look(jobs);
        clock.Advance(TimeSpan.FromMinutes(16));
        // The wrapper has ended and the group's name with it: the walk would say 1 s, a fall that reads as work.
        Walked(pid, 1);
        fake.Group(first, null);
        Look(jobs);
        fake.Group(first, Used(101));
        Look(jobs);

        IdleCards().ShouldHaveSingleItem();
        await Stop(jobs, first);
    }

    [Fact]
    public async Task TheRunningJobsGroupsAreListedByJobAndOneWithNoReadingIsLeftOut()
    {
        var (jobs, _, fake, first, _) = Running();

        jobs.RunningGroups().ShouldBeEmpty();
        fake.Group(first, Used(3));
        var read = jobs.RunningGroups().ShouldHaveSingleItem();

        read.Id.ShouldBe(first);
        read.Group.CpuTime.ShouldBe(S(3));
        await Stop(jobs, first);
    }

    [Fact]
    public void ATallyThatReadItsGroupSaysNothingWhenTheGroupIsGone()
    {
        static bool Table(List<SystemProcess> into)
        {
            into.Add(new SystemProcess(100, 0, "pwsh.exe", S(1), 0, 1));
            return true;
        }
        var tally = new ProcessTreeCpu.Tally();

        ProcessTreeCpu.Of(100, tally, () => null, Table).ShouldBe(S(1));
        ProcessTreeCpu.Of(100, tally, () => Used(30), Table).ShouldBe(S(30));
        ProcessTreeCpu.Of(100, tally, () => null, Table).ShouldBeNull();
        ProcessTreeCpu.Of(100, tally, () => new DetachedGroupMembers { Found = true }, Table).ShouldBeNull("a group read with no CPU time is no reading");
    }
}
