using Node.Lib.Processes;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// What a machine sample costs (#794): every process's CPU time, memory and parent in ONE read of the OS's table, a handle
/// opened only on the few the row names, a sample every 15 s while no client shows the machine and every 5 s while one
/// does, and the GPU's counters read at most every 30 s.
/// </summary>
public sealed class MachineSamplerCostTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset Now = new(2026, 11, 8, 12, 0, 0, TimeSpan.Zero);

    /// <summary>A table of many processes that counts how often it is read whole.</summary>
    private sealed class CountingTable(int count) : ISystemProcesses
    {
        private int _reads;
        private long _tick;

        public int Reads => Volatile.Read(ref _reads);

        private readonly TaskCompletionSource _read3 = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _read4 = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Completes when the third read is done, and the fourth: the test waits on them, not on the clock.</summary>
        public Task Read3 => _read3.Task;

        public Task Read4 => _read4.Task;

        public bool Read(List<SystemProcess> into)
        {
            var reads = Interlocked.Increment(ref _reads);
            (reads == 3 ? _read3 : reads == 4 ? _read4 : null)?.TrySetResult();
            var tick = Interlocked.Increment(ref _tick);
            into.Clear();
            into.Add(new SystemProcess(0, 0, "Idle", TimeSpan.FromHours(tick), 0));
            for (var pid = 1; pid <= count; pid++)
            {
                // The higher the pid, the busier: each read adds pid milliseconds of CPU.
                into.Add(new SystemProcess(pid, pid == 1 ? 0 : 1, $"p{pid}.exe", TimeSpan.FromMilliseconds(pid * tick), pid * 1024L));
            }
            return true;
        }
    }

    /// <summary>What the sampler logged: a sample that failed says so here.</summary>
    private sealed class ListLogger : Microsoft.Extensions.Logging.ILogger<MachineSampler>
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> Lines { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Enqueue($"{formatter(state, exception)} {exception}");
    }

    private static MachineSampler NewSampler(ISystemProcesses table, TimeProvider? time = null, PageViews? views = null,
        Func<int, (string?, string?)>? details = null, Func<MachineGpu?>? gpu = null, Func<IReadOnlyList<(string, int)>>? owners = null) =>
        new(new NodeState(new InMemoryJournal(), new ManualTime(Now)), time ?? new ManualTime(Now))
        {
            Processes = table,
            Views = views,
            Details = details ?? (_ => (null, null)),
            Gpu = gpu ?? (() => null),
            Owners = owners ?? (() => []),
        };

    [Fact]
    public void OneSampleReadsEveryProcessesCpuAndMemoryInOneReadAndOpensOnlyTheTopFew()
    {
        var table = new CountingTable(1000);
        var opened = new List<int>();
        using var sampler = NewSampler(table, details: pid =>
        {
            opened.Add(pid);
            return ($"cmd {pid}", null);
        });

        sampler.Baseline();
        table.Reads.ShouldBe(1);
        var row = sampler.Sample().ShouldNotBeNull();

        // One read of the whole table for the sample, a thousand processes in it, and a handle only on the five named.
        table.Reads.ShouldBe(2);
        opened.Count.ShouldBe(MachineSampler.TopCount);
        row.Processes.Select(p => p.Pid).ShouldBe([1000, 999, 998, 997, 996]);
        row.Processes.ShouldAllBe(p => p.Name == $"p{p.Pid}" && p.CommandLine == $"cmd {p.Pid}" && p.MemoryBytes == p.Pid * 1024L);
        opened.ShouldBe(row.Processes.Select(p => p.Pid));

        // A second sample is one more read, never one per process.
        sampler.Sample();
        table.Reads.ShouldBe(3);
    }

    [Fact]
    public void WhoseAProcessIsComesFromTheParentsOfTheSameRead()
    {
        // Every process's parent is 1, so a root at 1 owns them all: no second walk of the table is needed to say so.
        var table = new CountingTable(50);
        using var sampler = NewSampler(table, owners: () => [("job-7", 1)]);

        sampler.Baseline();
        var row = sampler.Sample().ShouldNotBeNull();

        row.Processes.ShouldAllBe(p => p.Owner == "job-7");
        row.OwnedCpuPercent.ShouldNotBeNull().ShouldBeGreaterThan(0);
        table.Reads.ShouldBe(2);
    }

    /// <summary>A clock whose timestamps move with it, so a sample's interval is exact.</summary>
    private sealed class TickClock : TimeProvider
    {
        private DateTimeOffset _now = Now;

        public override DateTimeOffset GetUtcNow() => _now;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _now.UtcTicks;

        public void Advance(TimeSpan by) => _now += by;
    }

    /// <summary>A table a test fills anew before each read.</summary>
    private sealed class SetTable : ISystemProcesses
    {
        public int Reads { get; private set; }

        public List<SystemProcess> Rows { get; } = [];

        public void Set(params SystemProcess[] rows)
        {
            Rows.Clear();
            Rows.AddRange(rows);
        }

        public bool Read(List<SystemProcess> into)
        {
            Reads++;
            into.Clear();
            into.AddRange(Rows);
            return true;
        }
    }

    // A share of the whole machine over the ten seconds a test's sample spans, as CPU time.
    private static TimeSpan Share(double percent) => TimeSpan.FromSeconds(percent / 10 * Environment.ProcessorCount);

    private static SystemProcess Proc(int pid, int parent, double percent) => new(pid, parent, $"p{pid}.exe", Share(percent), 1024);

    private static DetachedGroupMembers Group(double percent, params int[] members) => new() { Found = true, CpuTime = Share(percent), ProcessIds = [.. members] };

    [Fact]
    public void AJobsProcessWhoseParentIsGoneIsCountedFromItsGroupAndNotAsOutsideLoad()
    {
        var clock = new TickClock();
        var table = new SetTable();
        DetachedGroupMembers group = Group(0, 200, 210);
        using var sampler = new MachineSampler(new NodeState(new InMemoryJournal(), clock), clock)
        {
            Processes = table,
            Details = _ => (null, null),
            Gpu = () => null,
            Owners = () => [("j7", 200)],
            Groups = () => [("j7", group)],
        };

        // 210 names a parent (999) that is not in the table, as a child of a git-bash that ended does.
        table.Set(Proc(200, 1, 0), Proc(210, 999, 0));
        sampler.Baseline();
        clock.Advance(TimeSpan.FromSeconds(10));
        table.Set(Proc(200, 1, 0), Proc(210, 999, 50));
        group = Group(50, 200, 210);
        var row = sampler.Sample().ShouldNotBeNull();

        row.OwnedCpuPercent.ShouldNotBeNull().ShouldBe(50, 0.001);
        row.Processes.Single(p => p.Pid == 210).Owner.ShouldBe("j7");
        table.Reads.ShouldBe(2);
    }

    [Fact]
    public void AGroupsTimeIsReadAgainstTheSampleBeforeSoAJobChildThatEndedIsOwned()
    {
        var clock = new TickClock();
        var table = new SetTable();
        DetachedGroupMembers group = Group(400, 200);
        using var sampler = new MachineSampler(new NodeState(new InMemoryJournal(), clock), clock)
        {
            Processes = table,
            Details = _ => (null, null),
            Gpu = () => null,
            Owners = () => [("j7", 200)],
            Groups = () => [("j7", group)],
        };
        table.Set(Proc(200, 1, 0));
        sampler.Baseline();

        clock.Advance(TimeSpan.FromSeconds(10));
        group = Group(430, 200);
        sampler.Sample().ShouldNotBeNull().OwnedCpuPercent.ShouldNotBeNull().ShouldBe(30, 0.001);

        clock.Advance(TimeSpan.FromSeconds(10));
        group = Group(450, 200);
        sampler.Sample().ShouldNotBeNull().OwnedCpuPercent.ShouldNotBeNull().ShouldBe(20, 0.001);
        table.Reads.ShouldBe(3);
    }

    [Fact]
    public void TheOutsideLoadAtIdleAndAtBelowNormalIsSummedOverEveryProcessAndNotPilotsOwn()
    {
        var clock = new TickClock();
        var table = new SetTable();
        var group = Group(0, 300);
        using var sampler = new MachineSampler(new NodeState(new InMemoryJournal(), clock), clock)
        {
            Processes = table,
            Details = _ => (null, null),
            Gpu = () => null,
            Owners = () => [("j7", 200)],
            Groups = () => [("j8", group)],
        };
        SystemProcess At(int pid, int parent, double percent, int priority) => Proc(pid, parent, percent) with { BasePriority = priority };
        SystemProcess[] Table(double scale) =>
        [
            // Five busy ones at normal fill the top, so every lower one is below it.
            .. Enumerable.Range(1, 5).Select(pid => At(pid, 0, 10 * scale, 8)),
            At(10, 0, 3 * scale, 4), At(11, 0, 2 * scale, 1), At(12, 0, 4 * scale, 6), At(13, 0, 1 * scale, 5), At(14, 0, 5 * scale, 10),
            // Pilot's own: a root, its child, and a member of a job's group.
            At(200, 1, 1 * scale, 4), At(201, 200, 1 * scale, 6), At(300, 999, 1 * scale, 4),
        ];
        table.Set(Table(0));
        sampler.Baseline();
        clock.Advance(TimeSpan.FromSeconds(10));
        table.Set(Table(1));
        var row = sampler.Sample().ShouldNotBeNull();

        row.Processes.Select(p => p.Pid).Order().ShouldBe([1, 2, 3, 4, 5]);
        row.OutsideIdleCpuPercent.ShouldNotBeNull().ShouldBe(5, 0.001);
        row.OutsideBelowNormalCpuPercent.ShouldNotBeNull().ShouldBe(5, 0.001);
        table.Reads.ShouldBe(2);
    }

    [Fact]
    public void ATableThatGivesNoPriorityLeavesBothLowerSharesUnsaid()
    {
        var clock = new TickClock();
        var table = new SetTable();
        using var sampler = NewSampler(table, clock);
        table.Set(Proc(1, 0, 0));
        sampler.Baseline();
        clock.Advance(TimeSpan.FromSeconds(10));
        table.Set(Proc(1, 0, 10));
        var row = sampler.Sample().ShouldNotBeNull();

        row.OutsideIdleCpuPercent.ShouldBeNull();
        row.OutsideBelowNormalCpuPercent.ShouldBeNull();
    }

    [Fact]
    public void TheIntervalIsFifteenSecondsWithNoWatcherAndFiveWhileAClientShowsHome()
    {
        var views = new PageViews();
        using var sampler = NewSampler(new CountingTable(1), views: views);
        var gui = new object();
        var tui = new object();

        sampler.CurrentInterval.ShouldBe(TimeSpan.FromSeconds(15));
        sampler.Watched.ShouldBeFalse();

        // Another page shows no machine.
        views.Say(gui, ClientPages.PullRequests);
        sampler.CurrentInterval.ShouldBe(TimeSpan.FromSeconds(15));

        views.Say(gui, ClientPages.Home);
        sampler.Watched.ShouldBeTrue();
        sampler.CurrentInterval.ShouldBe(TimeSpan.FromSeconds(5));
        views.Say(tui, ClientPages.Home);
        views.Forget(gui);
        sampler.CurrentInterval.ShouldBe(TimeSpan.FromSeconds(5));

        views.Forget(tui);
        sampler.CurrentInterval.ShouldBe(TimeSpan.FromSeconds(15));

        // A sampler told of no pages is never watched.
        using var alone = NewSampler(new CountingTable(1));
        alone.CurrentInterval.ShouldBe(TimeSpan.FromSeconds(15));
    }

    [Fact]
    public void TheGpuIsReadAtMostEveryThirtySeconds()
    {
        var time = new ManualTime(Now);
        var reads = 0;
        using var sampler = NewSampler(new CountingTable(3), time, gpu: () => new MachineGpu { Percent = ++reads });

        sampler.Baseline();
        reads.ShouldBe(0);
        sampler.Sample().ShouldNotBeNull().Gpu.ShouldNotBeNull().Percent.ShouldBe(1);
        reads.ShouldBe(1);

        // Two samples at the watched pace, and one at the idle pace: the last reading is held.
        time.Advance(TimeSpan.FromSeconds(5));
        sampler.Sample().ShouldNotBeNull().Gpu.ShouldNotBeNull().Percent.ShouldBe(1);
        time.Advance(TimeSpan.FromSeconds(15));
        sampler.Sample().ShouldNotBeNull().Gpu.ShouldNotBeNull().Percent.ShouldBe(1);
        reads.ShouldBe(1);

        time.Advance(TimeSpan.FromSeconds(10));
        sampler.Sample().ShouldNotBeNull().Gpu.ShouldNotBeNull().Percent.ShouldBe(2);
        reads.ShouldBe(2);
    }

    /// <summary>A clock a test moves, which tells when a timer is set: the test waits for the sampler's sleep to begin, then moves it on.</summary>
    private sealed class SignalingTime(DateTimeOffset start) : TimeProvider
    {
        private readonly TimerTime _inner = new(start);

        public SemaphoreSlim TimerSet { get; } = new(0);

        public override DateTimeOffset GetUtcNow() => _inner.GetUtcNow();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = _inner.CreateTimer(callback, state, dueTime, period);
            TimerSet.Release();
            return timer;
        }

        public void Advance(TimeSpan by) => _inner.Advance(by);
    }

    [Fact]
    public async Task AClientOpeningHomeWakesTheIdleWait()
    {
        // The sampler's own sleeps run on a clock the test moves and the test waits on events (a read, a timer set), never on the wall clock.
        var time = new SignalingTime(Now);
        var views = new PageViews();
        var table = new CountingTable(3);
        var logged = new ListLogger();
        using var sampler = new MachineSampler(new NodeState(new InMemoryJournal(), time), time)
        {
            Processes = table,
            Views = views,
            Details = _ => (null, null),
            Gpu = () => null,
            FirstAfter = TimeSpan.Zero,
            Interval = TimeSpan.FromSeconds(5),
            IdleInterval = TimeSpan.FromHours(1),
            Logger = logged,
        };
        await sampler.StartAsync(Ct);
        try
        {
            // The baseline and the first sample, then the idle wait of an hour (its timer set).
            await time.TimerSet.WaitAsync(Deadline, Ct);
            table.Reads.ShouldBe(2, string.Join('\n', logged.Lines));

            // A client opens Home: the hour's wait ends, and the watched pace (5 s since the last sample) is waited out instead.
            views.Say(new object(), ClientPages.Home);
            await time.TimerSet.WaitAsync(Deadline, Ct);
            table.Reads.ShouldBe(2);

            time.Advance(TimeSpan.FromSeconds(5));
            await table.Read3.WaitAsync(Deadline, Ct);
            await time.TimerSet.WaitAsync(Deadline, Ct);
            time.Advance(TimeSpan.FromSeconds(5));
            await table.Read4.WaitAsync(Deadline, Ct);
        }
        finally
        {
            await sampler.StopAsync(Ct);
        }
        logged.Lines.ShouldBeEmpty();
    }

    /// <summary>The longest a wait for an event may take before the test fails: a limit, not a pace.</summary>
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(60);

    // ---- The real table ----

    [Fact]
    public void TheRealTableReadsThisProcessWithItsCpuMemoryAndParentInOneSystemCall()
    {
        using var table = new SystemProcesses();
        var read = new List<SystemProcess>();

        // The first read may grow the buffer once; after it, a read is one call.
        table.Read(read).ShouldBeTrue();
        var before = table.Calls;
        table.Read(read).ShouldBeTrue();
        if (OperatingSystem.IsWindows())
        {
            (table.Calls - before).ShouldBe(1);
        }

        read.Count.ShouldBeGreaterThan(1);
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        var me = read.Single(p => p.Pid == Environment.ProcessId);
        me.Cpu.ShouldBeGreaterThan(TimeSpan.Zero);
        me.Cpu.ShouldBeLessThanOrEqualTo(self.TotalProcessorTime + TimeSpan.FromSeconds(1));
        me.Memory.ShouldBeGreaterThan(0);
        read.ShouldContain(p => p.Pid == me.ParentPid);
        if (OperatingSystem.IsWindows())
        {
            // Linux's comm is cut at 15 characters, where .NET may read the program's file instead.
            MachineSampler.NameOf(me.Image).ShouldBe(self.ProcessName);
            // Its start, a FILETIME at the table's CreateTime: what .NET reads through a handle, with no handle opened.
            me.Started.ShouldBe(self.StartTime.ToUniversalTime().ToFileTimeUtc());
        }
        me.Started.ShouldBeGreaterThan(0);
        // The priority came with the same read; on Linux none is given (ParseStat says why).
        me.BasePriority.ShouldBe(OperatingSystem.IsWindows() ? self.BasePriority : null);
    }

    [Fact]
    public void TheProcessTableReadsOneProcesssMemoryAndTheWholeTable()
    {
        OsProcessTable.Instance.MemoryOf(Environment.ProcessId).ShouldNotBeNull().ShouldBeGreaterThan(0);
        OsProcessTable.Instance.MemoryOf(int.MaxValue).ShouldBeNull();
        OsProcessTable.Instance.Snapshot().ShouldContain(p => p.Pid == Environment.ProcessId);
    }

    [Fact]
    public void AProcStatLineGivesTheParentCpuAndMemory()
    {
        // utime 250 and stime 50 ticks at 100 a second; rss 300 pages. The comm holds a space and a parenthesis.
        const string stat = "4242 (my (odd) proc) S 17 4242 4242 0 -1 4194560 100 0 0 0 250 50 0 0 20 0 1 0 1000 10000000 300 18446744073709551615";
        var p = SystemProcesses.ParseStat(4242, stat, 4096).ShouldNotBeNull();

        p.ParentPid.ShouldBe(17);
        p.Image.ShouldBe("my (odd) proc");
        p.Cpu.ShouldBe(TimeSpan.FromSeconds(3));
        p.Memory.ShouldBe(300 * 4096L);
        SystemProcesses.ParseStat(1, "1 (x) S 0", 4096).ShouldBeNull();
    }
}
