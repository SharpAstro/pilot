using Shouldly;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Pilot.Node.Tests;

/// <summary>
/// What this process has asked of the disk and of paging so far (cumulative; a reading the OS does not give is null). Hard
/// faults are the page faults that needed the disk; Windows does not report them per process, so they stay null there.
/// </summary>
public readonly record struct ProcessIo(long? ReadOps = null, long? WriteOps = null, long? ReadBytes = null, long? WriteBytes = null,
    long? PageFaults = null, long? HardFaults = null);

/// <summary>
/// What the machine's disks have done so far, averaged over <paramref name="Devices"/> whole disks. <paramref name="At"/> is
/// the sampler's clock when it was read, so two readings give a busy share of their own span. <paramref name="Busy"/> is the
/// time the disks spent with a request in flight (summed over the disks), <paramref name="Transfers"/> the requests completed
/// and <paramref name="TransferTime"/> the time they took, queueing included.
/// </summary>
public readonly record struct DiskActivity(TimeSpan At, TimeSpan Busy, long Transfers, TimeSpan TransferTime, int Devices = 1);

/// <summary>The difference of two <see cref="ProcessIo"/> and <see cref="DiskActivity"/> readings over a span; a part either end lacks is null.</summary>
public readonly record struct IoDelta(long? ReadOps, long? WriteOps, long? ReadBytes, long? WriteBytes, long? PageFaults, long? HardFaults,
    double? DiskBusy, TimeSpan? PerTransfer, long? DiskTransfers)
{
    public bool IsEmpty => ReadOps is null && WriteOps is null && PageFaults is null && DiskBusy is null;

    /// <summary>The span's difference between <paramref name="a"/> (earlier) and <paramref name="b"/>.</summary>
    public static IoDelta Between(ProcessIo a, DiskActivity? da, ProcessIo b, DiskActivity? db)
    {
        double? busy = null;
        TimeSpan? perTransfer = null;
        long? transfers = null;
        if (da is { } x && db is { } y && y.At > x.At)
        {
            var devices = Math.Max(1, y.Devices);
            busy = Math.Clamp((y.Busy - x.Busy).TotalSeconds / ((y.At - x.At).TotalSeconds * devices), 0, 1);
            transfers = Math.Max(0, y.Transfers - x.Transfers);
            perTransfer = transfers > 0 ? (y.TransferTime - x.TransferTime) / transfers.Value : null;
        }

        return new IoDelta(Diff(a.ReadOps, b.ReadOps), Diff(a.WriteOps, b.WriteOps), Diff(a.ReadBytes, b.ReadBytes),
            Diff(a.WriteBytes, b.WriteBytes), Diff(a.PageFaults, b.PageFaults), Diff(a.HardFaults, b.HardFaults), busy, perTransfer, transfers);
    }

    private static long? Diff(long? a, long? b) => a is { } x && b is { } y ? Math.Max(0, y - x) : null;

    /// <summary>The sum of spans (the stalled spans of a window): a part is null only when no span had it.</summary>
    public static IoDelta Sum(IReadOnlyList<(IoDelta Delta, TimeSpan Length)> parts)
    {
        long? Add(Func<IoDelta, long?> get) => parts.Select(p => get(p.Delta)).Where(v => v is not null).Aggregate((long?)null, (s, v) => (s ?? 0) + v);
        var disk = parts.Where(p => p.Delta.DiskBusy is not null).ToList();
        double? busy = disk.Count == 0 ? null : disk.Sum(p => p.Delta.DiskBusy.ShouldNotBeNull() * p.Length.TotalSeconds) / disk.Sum(p => p.Length.TotalSeconds);
        var timed = parts.Where(p => p.Delta.PerTransfer is not null && p.Delta.DiskTransfers > 0).ToList();
        TimeSpan? per = timed.Count == 0 ? null
            : TimeSpan.FromTicks((long)(timed.Sum(p => p.Delta.PerTransfer.ShouldNotBeNull().Ticks * (double)p.Delta.DiskTransfers.ShouldNotBeNull()) / timed.Sum(p => p.Delta.DiskTransfers.ShouldNotBeNull())));
        return new IoDelta(Add(d => d.ReadOps), Add(d => d.WriteOps), Add(d => d.ReadBytes), Add(d => d.WriteBytes),
            Add(d => d.PageFaults), Add(d => d.HardFaults), busy, per, Add(d => d.DiskTransfers));
    }
}

/// <summary>
/// Reads the process's disk and paging counters and the machine's disk activity (pilot #1794): the readings that tell a stall
/// on the disk or paging from one on loopback networking. Windows: GetProcessIoCounters, K32GetProcessMemoryInfo and the
/// PhysicalDisk(_Total) counters as PDH raw values. Linux: /proc/self/io, /proc/self/stat and /proc/diskstats.
/// </summary>
public static class StallIo
{
    /// <summary>The machine-wide disk reading is repeated no more often than this: it asks the OS for the disks' counters, the dearest part of a sample.</summary>
    public static readonly TimeSpan DiskEvery = TimeSpan.FromSeconds(1);

    private static readonly object DiskGate = new();
    private static long _diskReadAt = long.MinValue;
    private static DiskActivity? _disk;
    private static WindowsDisk? _windowsDisk;
    private static bool _windowsDiskFailed;

    /// <summary>The process's counters now; each the OS cannot give is null.</summary>
    public static ProcessIo ReadProcess()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                return ReadProcessWindows();
            }
            if (OperatingSystem.IsLinux())
            {
                return Combine(ParseProcIo(File.ReadAllText("/proc/self/io")), ParseProcStat(File.ReadAllText("/proc/self/stat")));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DllNotFoundException or EntryPointNotFoundException)
        {
        }
        return default;
    }

    /// <summary>
    /// The machine's disks now on <paramref name="now"/>'s clock, or the reading made less than <see cref="DiskEvery"/> ago
    /// (its own <see cref="DiskActivity.At"/> says when); null where the OS gives none.
    /// </summary>
    public static DiskActivity? ReadDisk(TimeSpan now)
    {
        lock (DiskGate)
        {
            var tick = Stopwatch.GetTimestamp();
            if (_diskReadAt != long.MinValue && Stopwatch.GetElapsedTime(_diskReadAt, tick) < DiskEvery)
            {
                return _disk;
            }

            _diskReadAt = tick;
            _disk = ReadDiskNow(now);
            return _disk;
        }
    }

    /// <summary>The machine's disks now, whatever was read a moment ago (<see cref="ReadDisk"/> caches); null where the OS gives none.</summary>
    public static DiskActivity? ReadDiskNow(TimeSpan now)
    {
        try
        {
            return OperatingSystem.IsWindows() ? ReadDiskWindows()
                : OperatingSystem.IsLinux() ? ParseDiskStats(File.ReadAllText("/proc/diskstats"), IsWholeDisk, now)
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    private static ProcessIo Combine(ProcessIo io, ProcessIo faults)
        => io with { PageFaults = faults.PageFaults, HardFaults = faults.HardFaults };

    /// <summary>The counters in <c>/proc/self/io</c> text: syscr, syscw (operations) and read_bytes, write_bytes (what reached the disk).</summary>
    public static ProcessIo ParseProcIo(string text)
    {
        long? syscr = null, syscw = null, readBytes = null, writeBytes = null;
        foreach (var line in text.Split('\n'))
        {
            var colon = line.IndexOf(':');
            if (colon < 0 || !long.TryParse(line[(colon + 1)..].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var value))
            {
                continue;
            }

            switch (line[..colon])
            {
                case "syscr": syscr = value; break;
                case "syscw": syscw = value; break;
                case "read_bytes": readBytes = value; break;
                case "write_bytes": writeBytes = value; break;
            }
        }

        return new ProcessIo(syscr, syscw, readBytes, writeBytes);
    }

    /// <summary>The page faults in <c>/proc/self/stat</c> text: minflt (field 10) and majflt (field 12); the process name in parentheses may hold spaces, so fields count from the last ')'.</summary>
    public static ProcessIo ParseProcStat(string text)
    {
        var close = text.LastIndexOf(')');
        if (close < 0)
        {
            return default;
        }

        // After ") " the fields start at 3 (state), so minflt (10) is index 7 and majflt (12) index 9.
        var fields = text[(close + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length > 9
            && long.TryParse(fields[7], NumberStyles.None, CultureInfo.InvariantCulture, out var minor)
            && long.TryParse(fields[9], NumberStyles.None, CultureInfo.InvariantCulture, out var major))
        {
            return new ProcessIo(PageFaults: minor + major, HardFaults: major);
        }

        return default;
    }

    /// <summary>
    /// The disks' activity in <c>/proc/diskstats</c> text, summed over the lines <paramref name="isWholeDisk"/> accepts (not
    /// partitions, loop or ram devices). Per line, after major, minor and name: reads completed, merged, sectors, ms reading,
    /// writes completed, merged, sectors, ms writing, in flight, ms doing I/O. Null when no disk is listed.
    /// </summary>
    public static DiskActivity? ParseDiskStats(string text, Func<string, bool> isWholeDisk, TimeSpan at)
    {
        long busyMs = 0, transfers = 0, transferMs = 0;
        var devices = 0;
        foreach (var line in text.Split('\n'))
        {
            var f = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (f.Length < 13 || !isWholeDisk(f[2]))
            {
                continue;
            }

            if (!TryLong(f[3], out var reads) || !TryLong(f[6], out var readMs) || !TryLong(f[7], out var writes)
                || !TryLong(f[10], out var writeMs) || !TryLong(f[12], out var ioMs))
            {
                continue;
            }

            devices++;
            busyMs += ioMs;
            transfers += reads + writes;
            transferMs += readMs + writeMs;
        }

        return devices == 0 ? null
            : new DiskActivity(at, TimeSpan.FromMilliseconds(busyMs), transfers, TimeSpan.FromMilliseconds(transferMs), devices);

        static bool TryLong(string s, out long value) => long.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }

    /// <summary>A whole physical disk under /sys/block, not a partition, loop, ram, zram, device-mapper or md device (those sit on the disks that are counted).</summary>
    private static bool IsWholeDisk(string name)
        => !name.StartsWith("loop", StringComparison.Ordinal) && !name.StartsWith("ram", StringComparison.Ordinal)
           && !name.StartsWith("zram", StringComparison.Ordinal) && !name.StartsWith("dm-", StringComparison.Ordinal)
           && !name.StartsWith("md", StringComparison.Ordinal) && Directory.Exists("/sys/block/" + name);

    // ---- Windows ----

    private static ProcessIo ReadProcessWindows()
    {
        var process = NativeWindows.GetCurrentProcess();
        long? readOps = null, writeOps = null, readBytes = null, writeBytes = null, faults = null;
        if (NativeWindows.GetProcessIoCounters(process, out var io))
        {
            readOps = (long)io.ReadOperationCount;
            writeOps = (long)io.WriteOperationCount;
            readBytes = (long)io.ReadTransferCount;
            writeBytes = (long)io.WriteTransferCount;
        }

        var memory = new NativeWindows.ProcessMemoryCounters { Size = (uint)Marshal.SizeOf<NativeWindows.ProcessMemoryCounters>() };
        if (NativeWindows.K32GetProcessMemoryInfo(process, ref memory, memory.Size))
        {
            faults = memory.PageFaultCount;
        }

        return new ProcessIo(readOps, writeOps, readBytes, writeBytes, faults);
    }

    private static DiskActivity? ReadDiskWindows()
    {
        if (_windowsDiskFailed)
        {
            return null;
        }

        _windowsDisk ??= WindowsDisk.Open();
        if (_windowsDisk is null)
        {
            _windowsDiskFailed = true;
            return null;
        }

        return _windowsDisk.Read();
    }

    /// <summary>
    /// PhysicalDisk(_Total) through PDH raw values, which need no admin rights. "% Idle Time" is an inverse timer: its first
    /// value is the idle time and its second the clock, both in 100 ns, so busy time is the clock minus the idle time. "Avg.
    /// Disk sec/Transfer" is an average timer: its first value is the time all transfers took (in the counter's timebase) and
    /// its second the number of transfers. Raw values only grow, so any two give a span; no rate is computed by PDH.
    /// </summary>
    private sealed class WindowsDisk
    {
        private readonly nint _query;
        private readonly nint _idle;
        private readonly nint _transfer;
        private readonly double _timebase;

        private WindowsDisk(nint query, nint idle, nint transfer, double timebase)
        {
            _query = query;
            _idle = idle;
            _transfer = transfer;
            _timebase = timebase;
        }

        public static WindowsDisk? Open()
        {
            if (NativeWindows.PdhOpenQueryW(null, 0, out var query) != 0)
            {
                return null;
            }

            if (NativeWindows.PdhAddEnglishCounterW(query, @"\PhysicalDisk(_Total)\% Idle Time", 0, out var idle) != 0
                || NativeWindows.PdhAddEnglishCounterW(query, @"\PhysicalDisk(_Total)\Avg. Disk sec/Transfer", 0, out var transfer) != 0
                || NativeWindows.PdhGetCounterTimeBase(transfer, out var timebase) != 0 || timebase <= 0)
            {
                NativeWindows.PdhCloseQuery(query);
                return null;
            }

            return new WindowsDisk(query, idle, transfer, timebase);
        }

        public DiskActivity? Read()
        {
            if (NativeWindows.PdhCollectQueryData(_query) != 0
                || NativeWindows.PdhGetRawCounterValue(_idle, out _, out var idle) != 0
                || NativeWindows.PdhGetRawCounterValue(_transfer, out _, out var transfer) != 0)
            {
                return null;
            }

            // The idle counter's second value is the counter's own clock (a FILETIME, 100 ns), so the span between two readings is
            // measured on it, not on the sampler's clock: busy time (clock minus idle) and the clock grow together.
            var busy = TimeSpan.FromTicks(Math.Max(0, idle.SecondValue - idle.FirstValue));
            var time = TimeSpan.FromSeconds(transfer.FirstValue / _timebase);
            return new DiskActivity(TimeSpan.FromTicks(idle.SecondValue), busy, transfer.SecondValue, time);
        }
    }

    private static class NativeWindows
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct IoCounters
        {
            public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct ProcessMemoryCounters
        {
            public uint Size;
            public uint PageFaultCount;
            public nuint PeakWorkingSetSize, WorkingSetSize, QuotaPeakPagedPoolUsage, QuotaPagedPoolUsage,
                QuotaPeakNonPagedPoolUsage, QuotaNonPagedPoolUsage, PagefileUsage, PeakPagefileUsage;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct PdhRawCounter
        {
            public uint Status;
            public uint TimeLow, TimeHigh;
            public long FirstValue;
            public long SecondValue;
            public uint MultiCount;
        }

        [DllImport("kernel32.dll")]
        public static extern nint GetCurrentProcess();

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetProcessIoCounters(nint process, out IoCounters counters);

        [DllImport("kernel32.dll", EntryPoint = "K32GetProcessMemoryInfo", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool K32GetProcessMemoryInfo(nint process, ref ProcessMemoryCounters counters, uint size);

        [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
        public static extern uint PdhOpenQueryW(string? source, nint userData, out nint query);

        [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
        public static extern uint PdhAddEnglishCounterW(nint query, string path, nint userData, out nint counter);

        [DllImport("pdh.dll")]
        public static extern uint PdhCollectQueryData(nint query);

        [DllImport("pdh.dll")]
        public static extern uint PdhGetRawCounterValue(nint counter, out uint type, out PdhRawCounter value);

        [DllImport("pdh.dll")]
        public static extern uint PdhGetCounterTimeBase(nint counter, out long timebase);

        [DllImport("pdh.dll")]
        public static extern uint PdhCloseQuery(nint query);
    }
}
