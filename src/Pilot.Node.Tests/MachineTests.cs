using System.Text.Json;
using System.Text.Json.Nodes;
using Node.Lib.Processes;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>The machine's sample: CPU and process shares from fixed tick figures, the GPU out of the counters and nvidia-smi, whose processes are the node's, and the row on the stream.</summary>
public sealed class MachineTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset Now = new DateTimeOffset(2026, 10, 27, 12, 0, 0, TimeSpan.Zero);

    // ---- CPU ----

    [Fact]
    public void MachineCpuIsTheNonIdleShareOfTheTicksBetweenTwoReadings()
    {
        MachineSampler.CpuPercent(idleDelta: 75, totalDelta: 100).ShouldBe(25);
        MachineSampler.CpuPercent(idleDelta: 0, totalDelta: 400).ShouldBe(100);
        MachineSampler.CpuPercent(idleDelta: 400, totalDelta: 400).ShouldBe(0);
        // No time passed, or the counter went back: nothing to say rather than a division by zero or a negative share.
        MachineSampler.CpuPercent(0, 0).ShouldBe(0);
        MachineSampler.CpuPercent(0, -5).ShouldBe(0);
    }

    [Fact]
    public void MachineProcStatLinesGiveIdleAndTotalWithIoWaitCountedAsIdle()
    {
        var first = MachineSampler.ParseProcStat("cpu  100 0 50 800 50 0 0 0 0 0").ShouldNotBeNull();
        var second = MachineSampler.ParseProcStat("cpu  160 0 70 860 60 0 10 0 0 0").ShouldNotBeNull();

        first.ShouldBe((850L, 1000L));
        second.ShouldBe((920L, 1160L));
        // 160 ticks passed, 70 of them idle.
        MachineSampler.CpuPercent(second.Idle - first.Idle, second.Total - first.Total).ShouldBe(56.25);

        // A per-core line, a missing one, and a line of another shape are not the aggregate.
        MachineSampler.ParseProcStat("cpu0 1 2 3 4").ShouldBeNull();
        MachineSampler.ParseProcStat(null).ShouldBeNull();
        MachineSampler.ParseProcStat("cpu  1 x 3 4").ShouldBeNull();
    }

    [Fact]
    public void MachineMeminfoGivesTotalAndAvailableInBytes()
    {
        MachineMemory.ParseMeminfo(["MemTotal:       32768000 kB", "MemFree:         1000 kB", "MemAvailable:   16384000 kB", "Buffers: 5 kB"])
            .ShouldBe((32768000L * 1024, 16384000L * 1024));
        MachineMemory.ParseMeminfo(["MemTotal:       32768000 kB"]).ShouldBeNull();
    }

    // ---- Processes ----

    [Fact]
    public void MachineAProcessIsTheShareOfAllCoresItsCpuTimeGrewBy()
    {
        // 2 s of CPU in 5 s on 4 cores: 2 of the 20 core-seconds on offer.
        MachineSampler.ProcessPercent(TimeSpan.FromSeconds(12), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(5), 4).ShouldBe(10);
        // One core's worth, flat out, on a 4-core machine is a quarter of it.
        MachineSampler.ProcessPercent(TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(5), 4).ShouldBe(25);
        // Not seen before and young enough to have started in the interval: what it used counts.
        MachineSampler.ProcessPercent(TimeSpan.FromSeconds(1), null, TimeSpan.FromSeconds(5), 4).ShouldBe(5);
        // Not seen before and having used hours: it was only unreadable until now, so its time is not this interval's.
        MachineSampler.ProcessPercent(TimeSpan.FromHours(3), null, TimeSpan.FromSeconds(5), 4).ShouldBe(0);
        // Its time went back: the pid is another process's now.
        MachineSampler.ProcessPercent(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(5), 4).ShouldBe(0);
        MachineSampler.ProcessPercent(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), TimeSpan.Zero, 4).ShouldBe(0);
    }

    [Fact]
    public void MachineTheTopProcessesAreTheBusiestFirstAndTheBiggerOnATie()
    {
        var processes = new List<MachineSampler.ProcessSample>
        {
            new(1, "idle-big", TimeSpan.FromSeconds(100), 900),
            new(2, "busy", TimeSpan.FromSeconds(110), 100),
            new(3, "busiest", TimeSpan.FromSeconds(120), 100),
            new(4, "idle-small", TimeSpan.FromSeconds(100), 10),
            new(5, "new", TimeSpan.FromSeconds(1), 50),
        };
        var previous = new Dictionary<int, TimeSpan>
        {
            [1] = TimeSpan.FromSeconds(100), [2] = TimeSpan.FromSeconds(100), [3] = TimeSpan.FromSeconds(100), [4] = TimeSpan.FromSeconds(100),
        };

        var top = MachineSampler.Top(processes, previous, TimeSpan.FromSeconds(20), cores: 1, count: 3);

        top.Select(p => p.Name).ShouldBe(["busiest", "busy", "new"]);
        top.Select(p => p.CpuPercent).ShouldBe([100, 50, 5]);
        top[0].ShouldBe(new MachineProcess { Pid = 3, Name = "busiest", CpuPercent = 100, MemoryBytes = 100 });

        // Fewer processes than the top asks for: only those there are, and a tie goes to the bigger working set.
        var few = MachineSampler.Top(processes[..2], previous, TimeSpan.FromSeconds(20), cores: 1, count: 5);
        few.Select(p => p.Pid).ShouldBe([2, 1]);
        MachineSampler.Top(processes.Where(p => p.Pid is 1 or 4).ToList(), previous, TimeSpan.FromSeconds(20), 1, 5).Select(p => p.Pid).ShouldBe([1, 4]);
    }

    [Fact]
    public void MachineACommandLineIsItsArgumentsJoinedAndCut()
    {
        // /proc's NULs between the arguments and after the last, an argument with a space quoted.
        ProcessDetails.JoinArguments("dotnet\0test\0/home/se/my repo\0"u8).ShouldBe("dotnet test \"/home/se/my repo\"");
        ProcessDetails.JoinArguments(""u8).ShouldBe("");

        ProcessDetails.Cap("  dotnet build  ").ShouldBe("dotnet build");
        // A kernel thread has none: nothing to show rather than an empty line.
        ProcessDetails.Cap("").ShouldBeNull();
        ProcessDetails.Cap(null).ShouldBeNull();
        var cut = ProcessDetails.Cap(new string('a', 5000)).ShouldNotBeNull();
        cut.Length.ShouldBe(ProcessDetails.CommandLineCap);
        cut.ShouldEndWith("…");
    }

    [Fact]
    public void MachineThisProcessSaysHowItWasStartedAndWhereItWorks()
    {
        var (commandLine, folder) = ProcessDetails.Read(Environment.ProcessId);

        commandLine.ShouldNotBeNullOrWhiteSpace();
        Path.GetFullPath(folder.ShouldNotBeNull()).TrimEnd(Path.DirectorySeparatorChar)
            .ShouldBe(Path.GetFullPath(Environment.CurrentDirectory).TrimEnd(Path.DirectorySeparatorChar), StringCompareShould.IgnoreCase);
        // One that is not there says nothing, and does not throw.
        ProcessDetails.Read(int.MaxValue).ShouldBe((null, null));
    }

    [Fact]
    public void MachineTheTopProcessesCarryTheirCommandLineAndFolder()
    {
        var sampler = new MachineSampler(new NodeState(new InMemoryJournal(), new ManualTime(Now)), TimeProvider.System)
        {
            Details = pid => ($"cmd {pid}", $"/work/{pid}"),
        };
        sampler.Baseline();

        var row = sampler.Sample().ShouldNotBeNull();

        row.Processes.ShouldNotBeEmpty();
        row.Processes.ShouldAllBe(p => p.CommandLine == $"cmd {p.Pid}" && p.WorkingDirectory == $"/work/{p.Pid}");
        sampler.Dispose();
    }

    // ---- GPU counters ----

    private const string Adapter = "0x00000000_0x0000D1B2";

    private static string Engine(int pid, string type, string luid = Adapter, int eng = 0) => $"pid_{pid}_luid_{luid}_phys_0_eng_{eng}_engtype_{type}";

    private static string Memory(string luid = Adapter) => $"luid_{luid}_phys_0";

    [Fact]
    public void MachineGpuEngineInstancesAreSummedPerAdapterAndTheBusiestEngineTypeIsTheShare()
    {
        var gpu = MachineSampler.ParseGpu(
            [(Engine(1234, "3D"), 20), (Engine(5678, "3D"), 15.5), (Engine(1234, "Copy", eng: 1), 4), (Engine(42, "VideoDecode", eng: 2), 30)],
            [(Memory(), 2L << 30)],
            new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase) { [Adapter.ToLowerInvariant()] = 8L << 30 });

        // The 3D engines sum to 35.5, more than the decoder's 30 and the copy engine's 4.
        gpu.ShouldBe(new MachineGpu { Percent = 35.5, MemoryUsed = 2L << 30, MemoryTotal = 8L << 30 });
    }

    [Fact]
    public void MachineGpuTheAdapterWithTheMostMemoryIsTheOneReportedAndASumIsCapped()
    {
        const string integrated = "0x00000000_0x00001111";
        var gpu = MachineSampler.ParseGpu(
            [(Engine(1, "3D", integrated), 70), (Engine(2, "3D", integrated), 60), (Engine(3, "3D"), 8)],
            [(Memory(integrated), 1L << 28), (Memory(), 3L << 30), (Memory(), 1L << 30)],
            new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase) { [integrated] = 1L << 29, [Adapter] = 12L << 30 });

        gpu.ShouldBe(new MachineGpu { Percent = 8, MemoryUsed = 4L << 30, MemoryTotal = 12L << 30 });
        MachineSampler.ParseGpu([(Engine(1, "3D", integrated), 70), (Engine(2, "3D", integrated), 60)], [], new Dictionary<string, long>()).ShouldNotBeNull().Percent.ShouldBe(100);
    }

    [Fact]
    public void MachineGpuWithNoTotalOrNoCountersSaysWhatItKnows()
    {
        // The adapter's total is DXGI's to say: without it the used memory still shows.
        MachineSampler.ParseGpu([], [(Memory(), 512L << 20)], new Dictionary<string, long>())
            .ShouldBe(new MachineGpu { Percent = 0, MemoryUsed = 512L << 20, MemoryTotal = null });
        MachineSampler.ParseGpu([], [], new Dictionary<string, long>()).ShouldBeNull();
        // A name that is not an adapter's is no adapter.
        MachineSampler.ParseGpu([("_Total", 50)], [], new Dictionary<string, long>()).ShouldBeNull();
    }

    [Fact]
    public void MachineCounterInstanceNamesGiveTheirAdapterAndEngineType()
    {
        MachineSampler.LuidOf("pid_1234_luid_0x00000000_0x0000D1B2_phys_0_eng_0_engtype_3D").ShouldBe("0x00000000_0x0000d1b2");
        MachineSampler.LuidOf("luid_0x00000000_0x0000D1B2_phys_0").ShouldBe("0x00000000_0x0000d1b2");
        MachineSampler.LuidOf("_Total").ShouldBeNull();
        MachineSampler.EngineTypeOf("pid_1234_luid_0x00000000_0x0000D1B2_phys_0_eng_3_engtype_VideoEncode").ShouldBe("VideoEncode");
        MachineSampler.EngineTypeOf("luid_0x00000000_0x0000D1B2_phys_0").ShouldBe("");
    }

    // ---- nvidia-smi ----

    [Fact]
    public void MachineNvidiaSmiOneGpuIsItsUtilisationAndMemoryInMebibytes()
    {
        MachineSampler.ParseNvidiaSmi("34, 1024, 8192\n").ShouldBe(new MachineGpu { Percent = 34, MemoryUsed = 1024L << 20, MemoryTotal = 8192L << 20 });
    }

    [Fact]
    public void MachineNvidiaSmiTwoGpusReportTheOneWithMostMemory()
    {
        MachineSampler.ParseNvidiaSmi("5, 300, 4096\r\n90, 20000, 24576\r\n").ShouldBe(new MachineGpu { Percent = 90, MemoryUsed = 20000L << 20, MemoryTotal = 24576L << 20 });
    }

    [Fact]
    public void MachineNvidiaSmiNotAvailableFiguresAreNullAndAnEmptyAnswerIsNoGpu()
    {
        MachineSampler.ParseNvidiaSmi("12, [N/A], [N/A]").ShouldBe(new MachineGpu { Percent = 12, MemoryUsed = null, MemoryTotal = null });
        // No utilisation, no reading.
        MachineSampler.ParseNvidiaSmi("[N/A], 100, 200").ShouldBeNull();
        MachineSampler.ParseNvidiaSmi("").ShouldBeNull();
        MachineSampler.ParseNvidiaSmi(null).ShouldBeNull();
        MachineSampler.ParseNvidiaSmi("NVIDIA-SMI has failed because it couldn't communicate with the NVIDIA driver.").ShouldBeNull();
    }

    // ---- Owners ----

    [Fact]
    public void MachineOwnProcessesAreMarkedWithTheirSessionJobOrWatchtower()
    {
        // 100 is a session's claude, 200 a job's shell, with the test run (210) its child and the compiler (211) its grandchild; 300 a watchtower; 900 someone else's.
        var parents = new Dictionary<int, int> { [100] = 1, [200] = 1, [210] = 200, [211] = 210, [300] = 1, [900] = 1, [901] = 900 };
        var roots = new Dictionary<int, string> { [100] = "se1-pil232-machine-sampler", [200] = "j7", [300] = MachineSampler.WatchtowerOwner };

        MachineSampler.OwnerOf(100, parents, roots).ShouldBe("se1-pil232-machine-sampler");
        MachineSampler.OwnerOf(210, parents, roots).ShouldBe("j7");
        MachineSampler.OwnerOf(211, parents, roots).ShouldBe("j7");
        MachineSampler.OwnerOf(300, parents, roots).ShouldBe("watchtower");
        MachineSampler.OwnerOf(900, parents, roots).ShouldBeNull();
        MachineSampler.OwnerOf(901, parents, roots).ShouldBeNull();
        MachineSampler.OwnerOf(5555, parents, roots).ShouldBeNull();
    }

    [Fact]
    public void MachineTheNodesOwnProcessIsPilotsWhileASessionOrJobKeepsItsOwnOwner()
    {
        // 10 is the node, 11 a stray child of it under no session or job, 100 a session under the node, 200 a job under it, 210 the job's child; 900 someone else's.
        var parents = new Dictionary<int, int> { [10] = 1, [11] = 10, [100] = 10, [200] = 10, [210] = 200, [900] = 1 };
        var owners = MachineSampler.BuildOwners([("se1-x", 100)], [("j7", 200)], 10);
        var roots = owners.ToDictionary(o => o.Pid, o => o.Owner);

        owners.ShouldContain((MachineSampler.NodeOwner, 10));
        MachineSampler.OwnerOf(10, parents, roots).ShouldBe(MachineSampler.NodeOwner);
        MachineSampler.OwnerOf(11, parents, roots).ShouldBe(MachineSampler.NodeOwner);
        MachineSampler.OwnerOf(100, parents, roots).ShouldBe("se1-x");
        MachineSampler.OwnerOf(210, parents, roots).ShouldBe("j7");
        MachineSampler.OwnerOf(900, parents, roots).ShouldBeNull();
    }

    [Fact]
    public void MachineOwnedCpuSumsEveryOwnedProcessBeyondTheTopFive()
    {
        // A job (200) with eight small children at 5% each of one core's 20 s, a big outsider (900), and an unrelated idle one.
        var processes = new List<MachineSampler.ProcessSample> { new(200, "pwsh", TimeSpan.FromSeconds(100), 1), new(900, "outsider", TimeSpan.FromSeconds(120), 1) };
        var parents = new Dictionary<int, int> { [200] = 1, [900] = 1 };
        var previous = new Dictionary<int, TimeSpan> { [200] = TimeSpan.FromSeconds(100), [900] = TimeSpan.FromSeconds(100) };
        for (var pid = 301; pid <= 308; pid++)
        {
            processes.Add(new(pid, "testhost", TimeSpan.FromSeconds(101), 1));
            previous[pid] = TimeSpan.FromSeconds(100);
            parents[pid] = 200;
        }
        var roots = new Dictionary<int, string> { [200] = "j7" };
        var wall = TimeSpan.FromSeconds(20);

        // Each child 1 s of 20 s on one core is 5%; eight make 40, and the top five would have shown only 25 of them.
        MachineSampler.OwnedPercent(processes, previous, wall, 1, parents, roots).ShouldBe(40);
        MachineSampler.Top(processes, previous, wall, 1, MachineSampler.TopCount).Count(p => p.Name == "testhost").ShouldBe(4);
        MachineSampler.OwnedPercent(processes, previous, wall, 1, parents, new Dictionary<int, string>()).ShouldBe(0);
    }

    [Fact]
    public void MachineScannerAndCompilerServerCpuOfOtherProcessesIsSummedBeyondTheTopFive()
    {
        // Each at 1 s of one core's 20 s: 5% apiece. 401 is a compiler server a job started (under root 200), 402 one in a job's group.
        var names = new[] { "MsMpEng", "MpDefenderCoreService", "NisSrv", "SearchIndexer", "VBCSCompiler", "vbcscompiler", "TiWorker" };
        var processes = names.Select((n, i) => new MachineSampler.ProcessSample(300 + i, n, Seconds(1), 1)).ToList();
        processes.Add(new(401, "VBCSCompiler", Seconds(1), 1));
        processes.Add(new(402, "VBCSCompiler", Seconds(1), 1));
        var previous = processes.ToDictionary(p => p.Pid, _ => TimeSpan.Zero);
        var parents = new Dictionary<int, int> { [401] = 200 };
        var roots = new Dictionary<int, string> { [200] = "j7" };

        MachineSampler.ServingPercent(processes, previous, Seconds(20), 1, parents, roots, [("j8", JobGroup(1, 402))]).ShouldBe(30);
    }

    [Fact]
    public void MachineSystemProcessCpuIsSummedByItsPidAndNameOnly()
    {
        // 1 s of one core's 20 s is 5%. A program called System.exe reads as System too, and is not the kernel's.
        List<MachineSampler.ProcessSample> processes = [new(4, "System", Seconds(2), 1), new(300, "System", Seconds(1), 1)];
        var previous = processes.ToDictionary(p => p.Pid, _ => TimeSpan.Zero);

        MachineSampler.ServingPercent(processes, previous, Seconds(20), 1, new Dictionary<int, int>(), new Dictionary<int, string>()).ShouldBe(10);
    }

    // ---- Owned CPU by a job's group (#2114). All over 20 s on one core, so 1 s of CPU time is 5%. ----

    private static TimeSpan Seconds(double seconds) => TimeSpan.FromSeconds(seconds);

    private static DetachedGroupMembers JobGroup(double? seconds, params int[] members) =>
        new() { Found = true, CpuTime = seconds is { } s ? Seconds(s) : null, ProcessIds = [.. members] };

    private static double OwnedByGroup(List<MachineSampler.ProcessSample> processes, Dictionary<int, TimeSpan> previous, Dictionary<int, int> parents,
        DetachedGroupMembers group, double? groupBefore) =>
        MachineSampler.OwnedPercent(processes, previous, Seconds(20), 1, parents, new Dictionary<int, string> { [200] = "j7", [100] = "se1-x" },
            [("j7", group)], groupBefore is { } was ? new Dictionary<string, TimeSpan> { ["j7"] = Seconds(was) } : []);

    [Fact]
    public void MachineAJobProcessThatEndedBetweenTwoSamplesIsOwnedByItsGroupsTime()
    {
        // Only the job's idle shell is left in the table: what ran and ended is in the group's time alone.
        var processes = new List<MachineSampler.ProcessSample> { new(200, "pwsh", Seconds(1), 1) };
        var previous = new Dictionary<int, TimeSpan> { [200] = Seconds(1) };

        OwnedByGroup(processes, previous, new() { [200] = 1 }, JobGroup(18, 200), 10).ShouldBe(40);
    }

    [Fact]
    public void MachineNothingAJobsGroupHoldsIsCountedTwice()
    {
        // 200 the job's shell, 210 its child in the group, 220 a descendant the group does not hold, 230 a member whose parent is gone; 100 a session.
        var processes = new List<MachineSampler.ProcessSample>
        {
            new(200, "pwsh", Seconds(1), 1), new(210, "dotnet", Seconds(4), 1), new(220, "broke-away", Seconds(2), 1), new(230, "orphan", Seconds(2), 1), new(100, "claude", Seconds(3), 1),
        };
        var previous = processes.ToDictionary(p => p.Pid, _ => Seconds(0));
        var parents = new Dictionary<int, int> { [200] = 1, [210] = 200, [220] = 200, [230] = 999, [100] = 1 };

        // The group's 8 s (40%) and the session's own 3 s (15%).
        OwnedByGroup(processes, previous, parents, JobGroup(8, 200, 210, 230), 0).ShouldBe(55);
    }

    [Fact]
    public void MachineAJobWithNoGroupTimeIsCountedByTheWalk()
    {
        var processes = new List<MachineSampler.ProcessSample> { new(200, "pwsh", Seconds(1), 1), new(210, "dotnet", Seconds(4), 1) };
        var previous = processes.ToDictionary(p => p.Pid, _ => Seconds(0));
        var parents = new Dictionary<int, int> { [200] = 1, [210] = 200 };

        OwnedByGroup(processes, previous, parents, JobGroup(null, 200, 210), null).ShouldBe(25);
    }

    [Fact]
    public void MachineAGroupFirstReadCountsItsTotalOnlyWhenItFitsInTheInterval()
    {
        var processes = new List<MachineSampler.ProcessSample> { new(200, "pwsh", Seconds(2), 1) };
        var previous = new Dictionary<int, TimeSpan> { [200] = Seconds(0) };
        var parents = new Dictionary<int, int> { [200] = 1 };

        // Started in the interval: the group says all of it.
        OwnedByGroup(processes, previous, parents, JobGroup(12, 200), null).ShouldBe(60);
        // A job a restarted node found again has hours in its group: the walk counts this sample.
        OwnedByGroup(processes, previous, parents, JobGroup(3600, 200), null).ShouldBe(10);
        // And the sum stays within the machine.
        OwnedByGroup(processes, previous, parents, JobGroup(100, 200), 0).ShouldBe(100);
    }

    [Fact]
    public void MachineLineNamesTheOutsideLoadOnlyWhenItIsARealShareOfABusyCpu()
    {
        MachineRow Row(double cpu, double? owned, params MachineProcess[] processes) => new()
        {
            SampledAt = Now, CpuPercent = cpu, Cores = 16, MemoryUsed = 21L << 30, MemoryTotal = 32L << 30, OwnedCpuPercent = owned, Processes = processes,
        };
        var tests = new MachineProcess { Pid = 1, Name = "TianWen.Lib.Tests", CpuPercent = 60, MemoryBytes = 1, WorkingDirectory = @"C:\work\grade-sky-trend\" };
        var build = new MachineProcess { Pid = 2, Name = "msbuild", CpuPercent = 20, MemoryBytes = 1 };
        var ours = new MachineProcess { Pid = 3, Name = "dotnet", CpuPercent = 90, MemoryBytes = 1, Owner = "j7" };

        Row(100, 5, tests, ours, build).Line().ShouldBe("cpu 100%, 95% of it outside pilot: TianWen.Lib.Tests in grade-sky-trend, msbuild · mem 21/32 GB");
        Row(100, 5, tests, ours, build).OutsideProcesses.Select(p => p.Name).ShouldBe(["TianWen.Lib.Tests", "msbuild"]);
        Row(100, 5).OutsideCpuPercent.ShouldBe(95);
        Row(10, 30).OutsideCpuPercent.ShouldBe(0);

        // Mostly pilot's own, not busy, or an older node's row: as before.
        Row(100, 90, tests).Line().ShouldBe("cpu 100% · mem 21/32 GB");
        Row(40, 0, tests).Line().ShouldBe("cpu 40% · mem 21/32 GB");
        Row(100, null, tests).Line().ShouldBe("cpu 100% · mem 21/32 GB");
        Row(100, null).OutsideCpuPercent.ShouldBeNull();
        Row(100, null, tests).Gauges().Select(g => g.Figure).ShouldBe(["100%", "21/32 GB"]);
        Row(100, 5, tests).Gauges().Select(g => g.Figure).ShouldBe(["100%", "21/32 GB"]);
    }

    [Fact]
    public void MachineAParentChainThatLoopsMarksNothingAndNeverHangs()
    {
        // Reused ids can point two processes at each other.
        var parents = new Dictionary<int, int> { [10] = 11, [11] = 10, [12] = 12 };

        MachineSampler.OwnerOf(10, parents, new Dictionary<int, string> { [99] = "j1" }).ShouldBeNull();
        MachineSampler.OwnerOf(12, parents, new Dictionary<int, string> { [99] = "j1" }).ShouldBeNull();
    }

    // ---- What changed ----

    private static MachineRow Row(double cpu = 20, long used = 8L << 30, MachineGpu? gpu = null, DateTimeOffset? at = null, params MachineProcess[] processes) => new()
    {
        SampledAt = at ?? Now,
        CpuPercent = cpu,
        Cores = 8,
        MemoryUsed = used,
        MemoryTotal = 32L << 30,
        Gpu = gpu,
        Processes = processes,
    };

    private static MachineProcess Proc(int pid, double cpu, string name = "p", string? owner = null, long memory = 500L << 20) =>
        new() { Pid = pid, Name = name, CpuPercent = cpu, MemoryBytes = memory, Owner = owner };

    [Fact]
    public void MachineJitterIsNotAChangeButARealMoveIs()
    {
        var held = Row(20, 8L << 30, new MachineGpu { Percent = 10, MemoryUsed = 1L << 30, MemoryTotal = 8L << 30 }, Now, Proc(1, 12), Proc(2, 0.3, "idle"));

        // The CPU a point off, a little memory more, the GPU a point off, the idle process gone, the busy one a point off.
        var same = Row(21, (8L << 30) + (50L << 20), new MachineGpu { Percent = 11, MemoryUsed = 1L << 30, MemoryTotal = 8L << 30 }, Now.AddSeconds(5), Proc(1, 13));
        MachineSampler.Differs(held, same).ShouldBeFalse();

        MachineSampler.Differs(held, Row(40, 8L << 30, held.Gpu, Now.AddSeconds(5), Proc(1, 12))).ShouldBeTrue();
        MachineSampler.Differs(held, Row(20, 10L << 30, held.Gpu, Now.AddSeconds(5), Proc(1, 12))).ShouldBeTrue();
        // The scanner's share moved, with the total where it was.
        MachineSampler.Differs(held, Row(20, 8L << 30, held.Gpu, Now.AddSeconds(5), Proc(1, 12)) with { ServingCpuPercent = 2 }).ShouldBeFalse();
        MachineSampler.Differs(held, Row(20, 8L << 30, held.Gpu, Now.AddSeconds(5), Proc(1, 12)) with { ServingCpuPercent = 3 }).ShouldBeTrue();
        // Load that went to a lower priority, at the same total.
        MachineSampler.Differs(held, Row(20, 8L << 30, held.Gpu, Now.AddSeconds(5), Proc(1, 12)) with { OutsideIdleCpuPercent = 2, OutsideBelowNormalCpuPercent = 2 }).ShouldBeFalse();
        MachineSampler.Differs(held, Row(20, 8L << 30, held.Gpu, Now.AddSeconds(5), Proc(1, 12)) with { OutsideIdleCpuPercent = 3 }).ShouldBeTrue();
        MachineSampler.Differs(held, Row(20, 8L << 30, held.Gpu, Now.AddSeconds(5), Proc(1, 12)) with { OutsideBelowNormalCpuPercent = 3 }).ShouldBeTrue();
        MachineSampler.Differs(held, Row(20, 8L << 30, null, Now.AddSeconds(5), Proc(1, 12))).ShouldBeTrue();
        MachineSampler.Differs(held, Row(20, 8L << 30, held.Gpu.ShouldNotBeNull() with { Percent = 50 }, Now.AddSeconds(5), Proc(1, 12))).ShouldBeTrue();
        // A busy process came, one went, one took over, or one is now the node's.
        MachineSampler.Differs(held, Row(20, 8L << 30, held.Gpu, Now.AddSeconds(5), Proc(1, 12), Proc(3, 5))).ShouldBeTrue();
        MachineSampler.Differs(held, Row(20, 8L << 30, held.Gpu, Now.AddSeconds(5))).ShouldBeTrue();
        MachineSampler.Differs(held, Row(20, 8L << 30, held.Gpu, Now.AddSeconds(5), Proc(4, 12))).ShouldBeTrue();
        MachineSampler.Differs(held, Row(20, 8L << 30, held.Gpu, Now.AddSeconds(5), Proc(1, 12, owner: "j1"))).ShouldBeTrue();
        // Its working set grew by a gigabyte.
        MachineSampler.Differs(held, Row(20, 8L << 30, held.Gpu, Now.AddSeconds(5), Proc(1, 12, memory: 1500L << 20))).ShouldBeTrue();
        // It moved to another folder.
        MachineSampler.Differs(held, Row(20, 8L << 30, held.Gpu, Now.AddSeconds(5), Proc(1, 12) with { WorkingDirectory = "/elsewhere" })).ShouldBeTrue();
    }

    [Fact]
    public void MachineTheSameSampleIsPutAgainOnceItIsAHeartbeatOld()
    {
        var held = Row(20, at: Now);

        MachineSampler.Differs(held, Row(20, at: Now.AddSeconds(59))).ShouldBeFalse();
        MachineSampler.Differs(held, Row(20, at: Now.AddSeconds(60))).ShouldBeTrue();
    }

    // ---- Network ----

    private static MachineSampler.NetReading Net(int seconds, long received, long sent, int interfaces = 2) =>
        new(Now.AddSeconds(seconds), received, sent, interfaces);

    [Fact]
    public void MachineNetCountsTheCarrierNicOnceAndTakesItsSpeedNotATunnels()
    {
        const long gig = 1_000_000_000, tunnel = 100_000_000_000;
        const long rx = 329_362_941_393, tx = 9_000_000_000;
        MachineSampler.NicSnapshot Filter(string name) => new(name, true, false, 0, gig, rx, tx);
        var nics = new[]
        {
            new MachineSampler.NicSnapshot("Loopback Pseudo-Interface 1", true, true, 0, 1_073_741_824, 5, 5),
            new MachineSampler.NicSnapshot("Ethernet", true, false, 1, gig, rx, tx),
            Filter("Ethernet-WFP Native MAC Layer LightWeight Filter-0000"),
            Filter("Ethernet-QoS Packet Scheduler-0000"),
            Filter("Ethernet-WFP 802.3 MAC Layer LightWeight Filter-0000"),
            new MachineSampler.NicSnapshot("vEthernet (Default Switch)", true, false, 0, tunnel, 111, 222),
            new MachineSampler.NicSnapshot("vEthernet (WSL)", true, false, 0, tunnel, 333, 444),
            new MachineSampler.NicSnapshot("Twingate Tunnel", true, false, 0, tunnel, 555, 666),
            new MachineSampler.NicSnapshot("Wi-Fi", false, false, 1, 300_000_000, 777, 888),
        };

        var sum = MachineSampler.SumCarriers(nics).ShouldNotBeNull();

        sum.Received.ShouldBe(rx);
        sum.Sent.ShouldBe(tx);
        sum.Interfaces.ShouldBe(1);
        sum.LinkBits.ShouldBe(gig);
        MachineSampler.SumCarriers([nics[0], nics[2]]).ShouldBeNull();
    }

    [Fact]
    public void MachineNetRateIsTheCountersGrowthOverTheWindow()
    {
        // 6 000 000 bytes in and 1 200 000 out over a minute: 100 000 and 20 000 a second.
        var rate = MachineSampler.NetRate([Net(0, 1_000_000, 500_000), Net(30, 4_000_000, 1_100_000), Net(60, 7_000_000, 1_700_000)]).ShouldNotBeNull();
        rate.In.ShouldBe(100_000d);
        rate.Out.ShouldBe(20_000d);
    }

    [Fact]
    public void MachineNetRateIsNoneRatherThanNegativeWhenACounterResetsOrAnInterfaceGoes()
    {
        MachineSampler.NetRate([]).ShouldBeNull();
        MachineSampler.NetRate([Net(0, 10, 10)]).ShouldBeNull();
        MachineSampler.NetRate([Net(5, 10, 10), Net(5, 20, 20)]).ShouldBeNull();
        // A counter that went back (a reset, an adapter restarted).
        MachineSampler.NetRate([Net(0, 9_000_000, 100), Net(30, 1_000, 200)]).ShouldBeNull();
        MachineSampler.NetRate([Net(0, 100, 9_000_000), Net(30, 200, 1_000)]).ShouldBeNull();
        // An interface that went away, or came up, changes the sum without being traffic.
        MachineSampler.NetRate([Net(0, 9_000_000, 9_000_000, 2), Net(30, 4_000_000, 4_000_000, 1)]).ShouldBeNull();
        MachineSampler.NetRate([Net(0, 1_000, 1_000, 1), Net(30, 9_000_000, 9_000_000, 2)]).ShouldBeNull();
    }

    [Fact]
    public void MachineNetWindowKeepsAMinuteAndStartsOverAfterABreak()
    {
        var window = new List<MachineSampler.NetReading>();
        for (var s = 0; s <= 120; s += 5)
        {
            MachineSampler.KeepNetWindow(window, Net(s, s * 1000L, s * 100L));
        }
        // The oldest reading kept is the last at or before a minute ago, so the span is a minute and no longer than a step more.
        (window[^1].At - window[0].At).ShouldBe(TimeSpan.FromSeconds(60));
        MachineSampler.NetRate(window).ShouldNotBeNull().In.ShouldBe(1000d);

        // A reset leaves only the reading after it; the next one makes a rate again.
        MachineSampler.KeepNetWindow(window, Net(125, 10, 10));
        window.Count.ShouldBe(1);
        MachineSampler.NetRate(window).ShouldBeNull();
        MachineSampler.KeepNetWindow(window, Net(130, 5_010, 10));
        MachineSampler.NetRate(window).ShouldNotBeNull().In.ShouldBe(1000d);
    }

    [Fact]
    public void MachineNetLineAppearsAfterMemWithMbpsAndIsLeftOutWithoutFigures()
    {
        var row = Row(34, 21L << 30) with { NetInBytesPerSecond = 287_500, NetOutBytesPerSecond = 50_000, NetLinkBitsPerSecond = 1_000_000_000 };

        row.Line().ShouldBe("cpu 34% · mem 21/32 GB · net 2.3/0.4 Mbps (in/out)");
        var net = row.Gauges().Last();
        net.Label.ShouldBe("net");
        // The larger rate, 2.3 Mbit/s, of a gigabit link.
        net.Fraction.ShouldBe(0.0023, 1e-9);
        (row with { NetLinkBitsPerSecond = null }).Gauges().Last().Fraction.ShouldBe(0);
        // Nothing sent (an older node, or too few readings): no net part.
        Row(34, 21L << 30).Line().ShouldBe("cpu 34% · mem 21/32 GB");
        (row with { NetOutBytesPerSecond = null }).Line().ShouldBe("cpu 34% · mem 21/32 GB");
    }

    [Fact]
    public void MachineDiskGaugeAppearsLastOnlyWhenTheDriveIsSet()
    {
        var row = Row(34, 21L << 30) with { DiskFree = 120L << 30, DiskTotal = 480L << 30, DiskName = "C:" };

        row.Line().ShouldBe("cpu 34% · mem 21/32 GB · disk 120/480 GB free on C:");
        var disk = row.Gauges().Last();
        disk.Label.ShouldBe("disk");
        disk.Fraction.ShouldBe(0.75, 1e-9);
        // An older node's row, or a drive not read: no disk part.
        Row(34, 21L << 30).Gauges().ShouldNotContain(g => g.Label == "disk");
        (row with { DiskTotal = null }).Line().ShouldBe("cpu 34% · mem 21/32 GB");
        (row with { DiskName = null }).Line().ShouldBe("cpu 34% · mem 21/32 GB · disk 120/480 GB free");
    }

    [Fact]
    public void MachineNetJitterIsNotAChangeButARealMoveIs()
    {
        var held = Row(20, at: Now) with { NetInBytesPerSecond = 1_000_000, NetOutBytesPerSecond = 100_000 };
        MachineRow Next(double? @in, double? @out) => Row(20, at: Now.AddSeconds(5)) with { NetInBytesPerSecond = @in, NetOutBytesPerSecond = @out };

        // 5 percent on the big one, 10 000 bytes (under 0.1 Mbps) on the small one.
        MachineSampler.Differs(held, Next(1_050_000, 110_000)).ShouldBeFalse();
        MachineSampler.Differs(held, Next(1_200_000, 100_000)).ShouldBeTrue();
        MachineSampler.Differs(held, Next(1_000_000, 200_000)).ShouldBeTrue();
        MachineSampler.Differs(held, Next(null, null)).ShouldBeTrue();
        // Idle readings of a few bytes are no change.
        var idle = Row(20, at: Now) with { NetInBytesPerSecond = 10, NetOutBytesPerSecond = 0 };
        MachineSampler.Differs(idle, Next(900, 500)).ShouldBeFalse();
    }

    // ---- On the node ----

    [Fact]
    public void MachineTheNodePutsAChangedRowAndKeepsAnUnchangedOneOff()
    {
        var time = new ManualTime(Now);
        var state = new NodeState(new InMemoryJournal(), time);
        state.Machine().ShouldBeNull();

        state.PutMachine(Row(20, at: Now));
        var seq = state.Seq;
        state.PutMachine(Row(21, at: Now.AddSeconds(5)));
        state.Seq.ShouldBe(seq);
        state.PutMachine(Row(60, at: Now.AddSeconds(10)));

        state.Seq.ShouldBe(seq + 1);
        state.Machine().ShouldNotBeNull().CpuPercent.ShouldBe(60);
        state.Snapshot().Machine.ShouldBe(state.Machine());
    }

    [Fact]
    public async Task MachineARowArrivesOnTheEventStreamAndInTheSnapshot()
    {
        await using var node = await NodeHarness.StartAsync(Ct);
        node.State.PutMachine(Row(35, 12L << 30, new MachineGpu { Percent = 7 }, Now, Proc(4242, 30, "dotnet", "j1")));

        await using var events = await node.Client.OpenEventsAsync(since: null, stream: null, Ct);
        var mirror = new NodeMirror();
        // A client arriving after the row is told it in the snapshot...
        var snapshot = (await ReadAsync(events)).ShouldBeOfType<SnapshotEvent>();
        mirror.Apply(snapshot);
        snapshot.Machine.ShouldNotBeNull().CpuPercent.ShouldBe(35);
        Json(mirror.Machine).ShouldBe(Json(node.State.Machine()));

        // ...and one already there, in a delta.
        node.State.PutMachine(Row(80, 12L << 30, null, Now.AddSeconds(5), Proc(4242, 75, "dotnet", "j1")));
        var delta = (await ReadAsync(events)).ShouldBeOfType<MachineChangedEvent>();
        mirror.Apply(delta);

        delta.Seq.ShouldBe(snapshot.Seq + 1);
        delta.Machine.Processes.ShouldHaveSingleItem().Owner.ShouldBe("j1");
        Json(mirror.Machine).ShouldBe(Json(node.State.Machine()));
        mirror.Machine.ShouldNotBeNull().CpuPercent.ShouldBe(80);
        mirror.Machine.Gpu.ShouldBeNull();
        mirror.Machine.Line().ShouldBe("cpu 80% · mem 12/32 GB");
    }

    [Fact]
    public void MachineAnOlderNodesSnapshotWithoutOneReadsAsNull()
    {
        var state = new NodeState(new InMemoryJournal(), new ManualTime(Now));
        state.PutMachine(Row(20, at: Now));
        var json = JsonSerializer.SerializeToNode<NodeEvent>(state.Snapshot(), PilotJsonContext.Default.NodeEvent).ShouldNotBeNull().AsObject();
        json.ContainsKey("machine").ShouldBeTrue();
        json.Remove("machine");

        var snapshot = json.Deserialize(PilotJsonContext.Default.NodeEvent).ShouldBeOfType<SnapshotEvent>();

        snapshot.Machine.ShouldBeNull();
        var mirror = new NodeMirror();
        mirror.Apply(snapshot);
        mirror.Machine.ShouldBeNull();
    }

    [Fact]
    public void MachineTheRowSurvivesTheWire()
    {
        var sent = new MachineChangedEvent
        {
            Seq = 9,
            At = Now,
            Machine = Row(42, 12L << 30, new MachineGpu { Percent = 7, MemoryUsed = 1L << 30 }, Now, Proc(4242, 30, "dotnet", "watchtower")),
        };

        var read = JsonSerializer.Deserialize(JsonSerializer.SerializeToUtf8Bytes<NodeEvent>(sent, PilotJsonContext.Default.NodeEvent), PilotJsonContext.Default.NodeEvent);

        var machine = read.ShouldBeOfType<MachineChangedEvent>();
        machine.Seq.ShouldBe(9);
        Json(machine.Machine).ShouldBe(Json(sent.Machine));
        machine.Machine.Processes.ShouldHaveSingleItem().ShouldBe(sent.Machine.Processes[0]);
        machine.Machine.Gpu.ShouldBe(sent.Machine.Gpu);
    }

    // ---- This machine ----

    [Fact]
    public void MachineTheSamplerReadsThisMachine()
    {
        var sampler = new MachineSampler(new NodeState(new InMemoryJournal(), new ManualTime(Now)), TimeProvider.System);
        sampler.Baseline();
        // Some work to see, and the time for the tick counters to move.
        var spin = System.Diagnostics.Stopwatch.StartNew();
        while (spin.ElapsedMilliseconds < 300)
        {
        }

        var row = sampler.Sample().ShouldNotBeNull();

        row.Cores.ShouldBeGreaterThan(0);
        row.MemoryTotal.ShouldBeGreaterThan(0);
        row.MemoryUsed.ShouldBeInRange(1, row.MemoryTotal);
        row.CpuPercent.ShouldBeInRange(0, 100);
        row.Processes.Length.ShouldBeInRange(1, MachineSampler.TopCount);
        row.Processes.ShouldAllBe(p => p.CpuPercent >= 0 && p.CpuPercent <= 100 && p.MemoryBytes >= 0 && p.Name.Length > 0);
        row.Processes.Select(p => p.CpuPercent).ShouldBe(row.Processes.Select(p => p.CpuPercent).OrderDescending());
        row.Gpu?.Percent.ShouldBeInRange(0, 100);
        sampler.Dispose();
    }

    private static string Json(MachineRow? row) => JsonSerializer.Serialize(row, PilotJsonContext.Default.MachineRow);

    private static async Task<NodeEvent> ReadAsync(NodeEventStream events)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        budget.CancelAfter(TimeSpan.FromSeconds(25));
        return await events.ReadAsync(budget.Token) ?? throw new InvalidOperationException("The node closed the stream");
    }
}
