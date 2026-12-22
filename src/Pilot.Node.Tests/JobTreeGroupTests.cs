using Node.Lib.Processes;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// #2093 (PIL2093): the tree of a job holds the members of its group that no walk by parent id reaches, as MSYS leaves a
/// parent id that names an ended process. On a fake process table and a set member list: no process is started.
/// </summary>
[Collection(JobsCollection.Name)]
public sealed class JobTreeGroupTests : JobTestsBase
{
    public JobTreeGroupTests() : base(fakeLauncher: true)
    {
    }

    private const int Wrapper = 100;

    private static readonly DateTimeOffset Began = new(2026, 10, 27, 9, 0, 0, TimeSpan.Zero);

    // The wrapper (100) with its child (101), and, under a parent id that names an ended process (999), a dotnet (300)
    // with a testhost (301) and its git (302).
    private static JobTreeTests.FakeTable Table()
    {
        var table = new JobTreeTests.FakeTable();
        table.Add(1, 0, "systemd");
        table.Add(Wrapper, 1, "bash.exe", Began);
        table.Add(101, Wrapper, "bash.exe", Began.AddSeconds(1));
        table.Add(300, 999, "dotnet.exe", Began.AddSeconds(2));
        table.Add(301, 300, "testhost.exe", Began.AddSeconds(3));
        table.Add(302, 301, "git.exe", Began.AddSeconds(4));
        return table;
    }

    private static readonly JobProcess Process = new(Wrapper, Began);

    private static (int Pid, int Depth)[] Read(JobTreeTests.FakeTable table, params int[]? members) =>
        [.. new JobTree(table, _ => members).Read("j1", Process).Tree.Select(p => (p.Pid, p.Depth))];

    [Fact]
    public void AMemberTheWalkDoesNotReachIsAtDepthOneWithItsChildrenUnderIt()
    {
        Read(Table(), Wrapper, 101, 300).ShouldBe([(Wrapper, 0), (101, 1), (300, 1), (301, 2), (302, 3)]);
    }

    [Fact]
    public void MembersAreTakenOldestFirstSoAParentComesBeforeItsChild()
    {
        Read(Table(), 302, 301, 300).ShouldBe([(Wrapper, 0), (101, 1), (300, 1), (301, 2), (302, 3)]);
    }

    [Fact]
    public void AMemberTheWalkFoundIsListedOnce()
    {
        Read(Table(), Wrapper, 101, 101).ShouldBe([(Wrapper, 0), (101, 1)]);
    }

    [Fact]
    public void AMemberNotInTheTableOrWithNoStartIsLeftOut()
    {
        var table = Table();
        table.Entries.Add(new ProcessEntry(400, 999, "wininit.exe"));

        Read(table, 400, 500).ShouldBe([(Wrapper, 0), (101, 1)]);
    }

    [Fact]
    public void AMemberNeedNotStartAfterTheProcessItsParentIdNamesButItsChildrenMust()
    {
        var table = Table();
        table.Add(400, 101, "sh.exe", Began);
        table.Add(401, 400, "old.exe", Began.AddSeconds(-1));

        Read(table, 400).ShouldBe([(Wrapper, 0), (101, 1), (400, 1)]);
    }

    [Fact]
    public void AMemberGoneFromTheGroupByTheSecondReadIsLeftOut()
    {
        // 300 ended after the first read and its pid went to a process that is not the job's.
        var reads = 0;
        var tree = new JobTree(Table(), _ => reads++ == 0 ? [Wrapper, 300] : [Wrapper]);

        tree.Read("j1", Process).Tree.Select(p => p.Pid).ShouldBe([Wrapper, 101]);
        tree.KnownOf("j1").Select(p => p.Pid).ShouldBe([Wrapper, 101], ignoreOrder: true);
    }

    [Fact]
    public void WithNoMemberListTheReadingIsTheWalks()
    {
        Read(Table(), members: null).ShouldBe([(Wrapper, 0), (101, 1)]);
    }

    [Fact]
    public void AMemberSeenWhileTheWrapperLivedIsStillKnownAfterItEnded()
    {
        var table = Table();
        int[]? members = [300];
        var tree = new JobTree(table, _ => members);
        tree.Read("j1", Process);
        // The wrapper ends and the group's name with it.
        table.Remove(Wrapper);
        table.Remove(101);
        members = null;

        var reading = tree.Read("j1", Process);

        reading.Held.Select(p => p.Pid).ShouldBe([300, 301, 302]);
        tree.KnownOf("j1").Select(p => p.Pid).ShouldBe([300, 301, 302], ignoreOrder: true);
        tree.Forget("j1");
        tree.KnownOf("j1").Select(p => p.Pid).ShouldBe([300, 301, 302], ignoreOrder: true);
    }

    [Fact]
    public void AGroupStillReadAfterTheWrapperEndedShowsWhatWasNeverSeen()
    {
        var table = Table();
        table.Remove(Wrapper);
        table.Remove(101);

        Read(table, 300).ShouldBe([(300, 1), (301, 2), (302, 3)]);
    }

    [Fact]
    public async Task ThroughTheRunnerAMemberIsPausedResumedAndInTheMemorySample()
    {
        var clock = new Clock();
        var fake = new FakeJobLauncher(clock);
        var table = new JobTreeTests.FakeTable();
        var sampled = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var jobs = new JobRunner(_state, new NodeOptions(Path.Combine(_root, "n.sock"), Path.Combine(_root, "data")), clock)
        {
            Launcher = fake,
            ProcessTable = table,
            FreeMemory = () => null,
            SiblingsOf = _ => [],
            CpuTable = _ => false,
            MemorySample = tree =>
            {
                var held = tree.Sum(p => table.MemoryOf(p.Pid) ?? 0);
                if (tree.Any(p => p.Pid == 300))
                {
                    sampled.TrySetResult(held);
                }
                return held;
            },
        };
        clock.Advanced = jobs.NudgeWatches;
        var id = Hand(jobs, Sleep(60));
        var wrapper = fake.Job(id);
        table.Add(wrapper.Pid, 1, "bash.exe", wrapper.StartedAt);
        table.Add(300, 999, "dotnet.exe", wrapper.StartedAt);
        table.Memory[wrapper.Pid] = 1;
        table.Memory[300] = 1000;
        fake.Group(id, new DetachedGroupMembers { Found = true, ProcessIds = [wrapper.Pid, 300] });

        clock.Advance(TimeSpan.FromMinutes(1));
        (await sampled.Task.WaitAsync(WaitCeiling, Ct)).ShouldBe(1001);

        jobs.Pause(new CommandRequest { Verb = Verbs.PauseJob, Target = Verbs.JobTarget(id), Who = "controller" }).Ok.ShouldBeTrue();
        table.Suspended.ShouldBe([wrapper.Pid, 300], ignoreOrder: true);
        jobs.Resume(new CommandRequest { Verb = Verbs.ResumeJob, Target = Verbs.JobTarget(id), Who = "controller" }).Ok.ShouldBeTrue();
        table.Suspended.ShouldBeEmpty();

        await CancelAll(jobs, id);
        await jobs.StopAsync(CancellationToken.None);
    }
}
