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
    public static (double Clock, double Cpu) Time(Action work)
    {
        var (cpu, clock) = (Used, Stopwatch.GetTimestamp());
        work();
        return (Stopwatch.GetElapsedTime(clock).TotalMilliseconds, (Used - cpu).TotalMilliseconds);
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
    /// <summary>Work counts: a frame that turned slow cannot hide behind this clock.</summary>
    [Fact]
    public void WorkOnTheThreadIsCounted()
    {
        var from = ThreadCpu.Used;
        var spun = 0L;
        var (_, cpu) = ThreadCpu.Time(() =>
        {
            while ((ThreadCpu.Used - from).TotalMilliseconds < 100)
            {
                spun++;
            }
        });

        spun.ShouldBeGreaterThan(0);
        cpu.ShouldBeInRange(80d, 1000d);
    }

    /// <summary>Time the thread does not run is not: what the machine gave to others was the frame's by the Stopwatch.</summary>
    [Fact]
    public void TimeTheThreadDoesNotRunIsNotCounted()
    {
        using var never = new ManualResetEventSlim();

        var (clock, cpu) = ThreadCpu.Time(() => never.Wait(300, TestContext.Current.CancellationToken));

        clock.ShouldBeGreaterThan(250d);
        cpu.ShouldBeLessThan(150d);
    }
}
