using System.Diagnostics;
using System.Runtime.InteropServices;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// The CPU time the calling thread has used: what a frame-time test holds its bound against. On a busy machine a thread is not run for up to a second
/// at a time, and a Stopwatch counts that as the frame's: a frame of 917 ms on the clock had used under 16 ms of CPU, with 20 ms of garbage
/// collection, while compilers held the machine at 100% (2026-12-17). Work that turned quadratic uses CPU, however busy the machine.
/// Windows counts it in steps of about 16 ms, so it is for a bound and not for a report: the reports keep the Stopwatch's times.
/// </summary>
internal static class ThreadCpu
{
    public static TimeSpan Used
    {
        get
        {
            if (OperatingSystem.IsWindows())
            {
                return GetThreadTimes(GetCurrentThread(), out _, out _, out var kernel, out var user)
                    ? TimeSpan.FromTicks(kernel + user) : throw new InvalidOperationException("GetThreadTimes: " + Marshal.GetLastPInvokeErrorMessage());
            }
            return clock_gettime(OperatingSystem.IsMacOS() ? 16 : 3, out var at) == 0
                ? TimeSpan.FromSeconds(at.Seconds) + TimeSpan.FromMicroseconds(at.Nanoseconds / 1000d) : throw new InvalidOperationException("clock_gettime: " + Marshal.GetLastPInvokeErrorMessage());
        }
    }

    /// <summary>Runs <paramref name="work"/> on this thread: the milliseconds it took on the clock, and the CPU milliseconds this thread used for it.</summary>
    public static (double Clock, double Cpu) Time(Action work) => Time(work, () => Used, Stopwatch.GetTimestamp);

    /// <summary>The same with the CPU reader and the clock (Stopwatch ticks) handed in, so the arithmetic is testable without running or waiting.</summary>
    internal static (double Clock, double Cpu) Time(Action work, Func<TimeSpan> cpuUsed, Func<long> timestamp)
    {
        var (cpu, clock) = (cpuUsed(), timestamp());
        work();
        return (Stopwatch.GetElapsedTime(clock, timestamp()).TotalMilliseconds, (cpuUsed() - cpu).TotalMilliseconds);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Timespec
    {
        public long Seconds;
        public long Nanoseconds;
    }

    [DllImport("kernel32")]
    private static extern nint GetCurrentThread();

    [DllImport("kernel32", SetLastError = true)]
    private static extern bool GetThreadTimes(nint thread, out long created, out long exited, out long kernel, out long user);

    // CLOCK_THREAD_CPUTIME_ID: 3 on Linux, 16 on macOS.
    [DllImport("libc", SetLastError = true)]
    private static extern int clock_gettime(int clock, out Timespec at);
}

public sealed class ThreadCpuTests
{
    /// <summary>Work counts: CPU the thread used is the CPU reported, whatever the clock says.</summary>
    [Fact]
    public void CpuUsedIsReportedAsTheCpu()
    {
        var (clock, cpu) = Fake(clockMs: 40, cpuMs: 38);

        clock.ShouldBe(40d, 0.001);
        cpu.ShouldBe(38d, 0.001);
    }

    /// <summary>Time the thread does not run is not: a frame whose clock advanced a lot and whose CPU did not.</summary>
    [Fact]
    public void ClockTimeTheThreadDoesNotRunIsNotCounted()
    {
        var (clock, cpu) = Fake(clockMs: 900, cpuMs: 5);

        clock.ShouldBe(900d, 0.001);
        cpu.ShouldBe(5d, 0.001);
    }

    /// <summary>The real read binds on this platform and does not go backwards.</summary>
    [Fact]
    public void TheRealReadBindsAndDoesNotGoBackwards()
    {
        var first = ThreadCpu.Used;
        var second = ThreadCpu.Used;

        second.ShouldBeGreaterThanOrEqualTo(first);
    }

    private static (double Clock, double Cpu) Fake(double clockMs, double cpuMs)
    {
        var cpuReads = new Queue<TimeSpan>([TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10) + TimeSpan.FromMilliseconds(cpuMs)]);
        var clockReads = new Queue<long>([1_000, 1_000 + (long)(clockMs / 1000d * Stopwatch.Frequency)]);

        return ThreadCpu.Time(() => { }, cpuReads.Dequeue, clockReads.Dequeue);
    }
}
