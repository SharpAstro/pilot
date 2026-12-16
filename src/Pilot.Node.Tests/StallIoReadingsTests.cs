using System.Diagnostics;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The disk and paging readings of a test over its limit (pilot #1794), from fake counter values and fixed /proc text: no real
/// disk is read for the readings and nothing waits on a clock.
/// </summary>
public class StallIoReadingsTests
{
    private static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);

    private static StallSample Sample(double at, ProcessIo io = default, DiskActivity? disk = null, double lag = 0)
        => new(S(at), S(lag), 4, 0, TimeSpan.Zero, Io: io, Disk: disk);

    private static DiskActivity Disk(double at, double busy, long transfers, double transferSeconds, int devices = 1)
        => new(S(at), S(busy), transfers, S(transferSeconds), devices);

    private static string Message(StallReadings readings)
    {
        var ex = Should.Throw<TestTooSlowException>(() => TestTimeLimitAttribute.Check("C", "M", false, S(20), S(5), TestTimeMode.Enforce, null, readings));
        return ex.Message;
    }

    [Fact]
    public void EveryCounterGivenIsInTheMessageInWords()
    {
        var start = Sample(0, new ProcessIo(100, 50, 1_000_000, 2_000_000, 1000, 2), Disk(0, 0, 0, 0));
        var end = Sample(10, new ProcessIo(1304, 439, 1_000_000 + 5_872_025, 2_000_000 + 12_582_912, 5321, 14), Disk(10, 8.7, 1000, 340));

        var readings = ProcessStall.Summarise([], start, end, []);

        readings.Io.ShouldNotBeNull();
        var message = Message(readings);
        message.ShouldContain("disk by this process: 1,204 reads (5.6 MB), 389 writes (12.0 MB); page faults 4,321 (12 hard); the machine's disks busy 87% of the window, 340 ms a transfer");
    }

    [Fact]
    public void ACounterTheOsDoesNotGiveIsLeftOutNotShownAsZero()
    {
        // Windows: no hard faults, no disks given.
        var start = Sample(0, new ProcessIo(0, 0, 0, 0, 100));
        var end = Sample(10, new ProcessIo(10, 5, 4096, 0, 150));
        var message = Message(ProcessStall.Summarise([], start, end, []));

        message.ShouldContain("disk by this process: 10 reads (4.0 KB), 5 writes (0 B); page faults 50");
        message.ShouldNotContain("hard");
        message.ShouldNotContain("the machine's disks");
    }

    [Fact]
    public void NoReadingAtAllAddsNothingToTheMessage()
    {
        var message = Message(ProcessStall.Summarise([], Sample(0), Sample(10), []));

        message.ShouldNotContain("disk by this process");
        message.ShouldNotContain("page faults");
        message.ShouldNotContain("the machine's disks");
        ProcessStall.Summarise([], Sample(0), Sample(10), []).Io.ShouldNotBeNull().IsEmpty.ShouldBeTrue();
    }

    [Fact]
    public void AMissingEndMeansNoDifference()
    {
        // The start has the page faults, the end does not: no difference can be given.
        var readings = ProcessStall.Summarise([], Sample(0, new ProcessIo(PageFaults: 5)), Sample(10, new ProcessIo(ReadOps: 3)), []);

        readings.Io.ShouldNotBeNull().PageFaults.ShouldBeNull();
        readings.Io.ShouldNotBeNull().ReadOps.ShouldBeNull();
    }

    [Fact]
    public void ADiskBusyAllWindowSaysSo()
    {
        var io = ProcessStall.Summarise([], Sample(0, disk: Disk(0, 0, 0, 0)), Sample(10, disk: Disk(10, 10, 500, 100)), []).Io.ShouldNotBeNull();

        io.DiskBusy.ShouldNotBeNull().ShouldBe(1.0, 0.0001);
        io.PerTransfer.ShouldNotBeNull().TotalMilliseconds.ShouldBe(200, 0.5);
        TestTimeLimitAttribute.IoText(io).ShouldBe("the machine's disks busy 100% of the window, 200 ms a transfer");
    }

    [Fact]
    public void AQuietDiskIsNearZeroAndWithNoTransfersGivesNoTimePerTransfer()
    {
        var io = ProcessStall.Summarise([], Sample(0, disk: Disk(0, 5, 100, 1)), Sample(10, disk: Disk(10, 5, 100, 1)), []).Io.ShouldNotBeNull();

        io.DiskBusy.ShouldNotBeNull().ShouldBe(0.0);
        io.PerTransfer.ShouldBeNull();
        TestTimeLimitAttribute.IoText(io).ShouldBe("the machine's disks busy 0% of the window");
    }

    [Fact]
    public void SeveralDisksAreAveragedSoTheShareStaysWithinAWhole()
    {
        var io = ProcessStall.Summarise([], Sample(0, disk: Disk(0, 0, 0, 0, devices: 2)), Sample(10, disk: Disk(10, 10, 0, 0, devices: 2)), []).Io.ShouldNotBeNull();

        io.DiskBusy.ShouldNotBeNull().ShouldBe(0.5, 0.0001);
    }

    [Fact]
    public void TheShareIsOfTheDiskReadingsOwnSpanNotTheMarksSoACachedReadingStillGivesTheRightShare()
    {
        // The disks were read at 0 and at 9 (cached for the end mark at 10): busy 4.5 s of 9 s is half, not 45%.
        var io = ProcessStall.Summarise([], Sample(0, disk: Disk(0, 0, 0, 0)), Sample(10, disk: Disk(9, 4.5, 0, 0)), []).Io.ShouldNotBeNull();

        io.DiskBusy.ShouldNotBeNull().ShouldBe(0.5, 0.0001);
    }

    [Fact]
    public void TheSpansWhilePoolLaggedGetTheirOwnDifferencesBesideTheCpuReadings()
    {
        // Disk idle until 2 s, then 3 s of a lagging pool (2 to 5 s) with the disks busy all of it and 30 reads.
        var samples = new List<StallSample>
        {
            Sample(1, new ProcessIo(0, 0, 0, 0, 0, 0), Disk(1, 0, 0, 0)),
            Sample(2, new ProcessIo(10, 0, 0, 0, 10, 0), Disk(2, 0, 0, 0)),
            Sample(5, new ProcessIo(40, 0, 3000, 0, 40, 1), Disk(5, 3, 30, 3), lag: 3),
        };
        var readings = ProcessStall.Summarise(samples, Sample(0, new ProcessIo(0, 0, 0, 0, 0, 0), Disk(0, 0, 0, 0)),
            Sample(10, new ProcessIo(40, 0, 3000, 0, 40, 1), Disk(10, 3, 30, 3)), []);

        readings.Io.ShouldNotBeNull().DiskBusy.ShouldNotBeNull().ShouldBe(0.3, 0.0001);
        readings.StallIo.ShouldNotBeNull();
        readings.StallIo.ShouldNotBeNull().ReadOps.ShouldBe(30);
        readings.StallIo.ShouldNotBeNull().DiskBusy.ShouldNotBeNull().ShouldBe(1.0, 0.0001);
        readings.StallIo.ShouldNotBeNull().PerTransfer.ShouldNotBeNull().TotalMilliseconds.ShouldBe(100, 0.5);

        var text = Message(readings);
        text.ShouldContain("while the pool lagged: process CPU");
        text.ShouldContain("process starts begun (disk by this process: 30 reads (2.9 KB)");
    }

    [Fact]
    public void WithNoLagThereIsNoStallReading()
        => ProcessStall.Summarise([], Sample(0), Sample(10), []).StallIo.ShouldBeNull();

    [Fact]
    public void TheSamplerKeepsTheCountersOfEachTickAndOfAMark()
    {
        var now = TimeSpan.Zero;
        var io = new ProcessIo(ReadOps: 7);
        var disk = Disk(0, 1, 2, 3);
        var sampler = new StallSampler(() => now, _ => { }, () => new StallRuntime(4, 0, TimeSpan.Zero, Io: io, Disk: disk), 10);

        sampler.Tick();

        sampler.Samples()[0].Io.ShouldBe(io);
        sampler.Samples()[0].Disk.ShouldBe(disk);
        sampler.Take().Io.ShouldBe(io);
        sampler.Take().Disk.ShouldBe(disk);
    }

    [Fact]
    public void ProcIoTextGivesOperationsAndBytes()
    {
        const string text = "rchar: 323934931\nwchar: 323929600\nsyscr: 632687\nsyscw: 632675\nread_bytes: 0\nwrite_bytes: 323932160\ncancelled_write_bytes: 0\n";

        StallIo.ParseProcIo(text).ShouldBe(new ProcessIo(632687, 632675, 0, 323932160));
    }

    [Fact]
    public void ProcIoTextWithoutACounterLeavesItNull()
        => StallIo.ParseProcIo("syscr: 5\nsyscw: abc\n").ShouldBe(new ProcessIo(ReadOps: 5));

    [Fact]
    public void ProcStatGivesMinorAndMajorFaultsEvenWhenTheNameHasSpacesAndParentheses()
    {
        // pid (comm) state ppid pgrp session tty tpgid flags minflt cminflt majflt ...
        const string text = "1234 (my (odd) name) S 1 1234 1234 0 -1 4194560 4321 0 12 0 5 6 0 0 20 0 1 0 100 1000 200";

        StallIo.ParseProcStat(text).ShouldBe(new ProcessIo(PageFaults: 4333, HardFaults: 12));
    }

    [Fact]
    public void ProcStatThatIsCutShortGivesNothing()
        => StallIo.ParseProcStat("1 (x) S 1 1").ShouldBe(default);

    private const string DiskStats = """
           7       0 loop0 100 0 800 50 0 0 0 0 0 40 50 0 0 0 0
         259       0 nvme0n1 1000 0 80000 4000 500 0 40000 2000 0 3000 6000 0 0 0 0
         259       1 nvme0n1p1 900 0 70000 3500 400 0 30000 1500 0 2500 5000 0 0 0 0
           8       0 sda 10 0 80 40 5 0 40 20 0 30 60 0 0 0 0
         253       0 dm-0 1 0 8 4 1 0 8 4 0 3 8 0 0 0 0
        """;

    [Fact]
    public void DiskStatsAreSummedOverWholeDisksOnly()
    {
        var wholeDisks = new HashSet<string> { "nvme0n1", "sda" };

        var disk = StallIo.ParseDiskStats(DiskStats, wholeDisks.Contains, S(3));

        disk.ShouldNotBeNull();
        disk.ShouldNotBeNull().At.ShouldBe(S(3));
        disk.Value.Devices.ShouldBe(2);
        disk.Value.Busy.ShouldBe(TimeSpan.FromMilliseconds(3030));
        disk.Value.Transfers.ShouldBe(1000 + 500 + 10 + 5);
        disk.Value.TransferTime.ShouldBe(TimeSpan.FromMilliseconds(4000 + 2000 + 40 + 20));
    }

    [Fact]
    public void DiskStatsWithNoWholeDiskGiveNothing()
        => StallIo.ParseDiskStats(DiskStats, _ => false, S(1)).ShouldBeNull();

    [Fact]
    public void ARealSampleStaysCheapSoTheSamplerCanTakeItEvery100Ms()
    {
        // Not a wall-clock wait: a few hundred reads of counters the OS keeps in memory. The machine-wide disk reading is made at most once a second,
        // so the loop's average is the reading's cost on the sampler's 100 ms tick, with a bound far above what it costs (see the PR for the numbers).
        const int Reads = 300;
        ProcessStall.ReadRuntime();
        var start = Stopwatch.GetTimestamp();
        for (var i = 0; i < Reads; i++)
        {
            ProcessStall.ReadRuntime();
        }

        var each = Stopwatch.GetElapsedTime(start) / Reads;
        each.ShouldBeLessThan(TimeSpan.FromMilliseconds(5));
    }
}
