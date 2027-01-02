using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// #2299: the number of whatever started a node, a job or the window stays taken while that runs (<see cref="StarterNumber"/>).
/// The starters are stand-ins: a quiet <c>ping</c> that sleeps. Whether a number is taken is asked of Windows, which refuses to open a free
/// one, and by the start time, so a process that got it since does not count.
/// </summary>
[Collection(JobsCollection.Name)]
public sealed class StarterNumberTests : JobTestsBase
{
    private const string Sleeps = "Start-Sleep 60";
    private static readonly string Ping = Path.Combine(Environment.SystemDirectory, "ping.exe");
    private static readonly string[] PingArgs = ["-n", "60", "127.0.0.1"];

    // Windows frees a number a moment after the last handle to its process closes.
    private static readonly TimeSpan FreeWithin = TimeSpan.FromSeconds(20);

    [Fact]
    [Trait("Category", "Slow")] // real processes, and a wait for Windows to free a number
    public async Task TheNumberOfTheNodeTakenOverFromStaysTakenAfterItEnded()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "only Windows picks a tree by parent number alone");
        using var predecessor = StandIn.Start();
        using var unheld = StandIn.Start();

        // This process acts as the successor, which started after both stand-ins.
        var waiting = NodeCommandLine.WaitForPredecessorAsync(predecessor.Id, Ct, DateTimeOffset.UtcNow);
        await predecessor.EndAsync(Ct);
        await waiting;
        await unheld.EndAsync(Ct);

        (await IsFreedAsync(unheld)).ShouldBeTrue("the control: a number nobody holds is free again");
        IsTaken(predecessor).ShouldBeTrue();
    }

    [Fact]
    [Trait("Category", "Slow")] // three real processes, each the next one's parent
    public async Task WithTheParentEndedAndItsNumberHeldNoWalkByParentReachesTheChildFromAbove()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "only Windows picks a tree by parent number alone");
        var pids = Path.Combine(_root, "pids.txt");
        // The parent starts the child and says both numbers, whole or not at all; the grandparent only starts the parent.
        var parentScript = Path.Combine(_root, "parent.ps1");
        File.WriteAllText(parentScript, $"""
            $child = Start-Process -NoNewWindow -PassThru -FilePath '{Ping}' -ArgumentList '-n','60','127.0.0.1' -RedirectStandardOutput '{Path.Combine(_root, "ping.out")}'
            Set-Content -LiteralPath '{pids}.new' -Value "$PID $($child.Id)"
            Move-Item -LiteralPath '{pids}.new' -Destination '{pids}'
            Start-Sleep 60
            """);
        var grandparentScript = Path.Combine(_root, "grandparent.ps1");
        File.WriteAllText(grandparentScript, $"""
            Start-Process -NoNewWindow -FilePath pwsh -ArgumentList '-NoProfile','-File','"{parentScript}"'
            Start-Sleep 60
            """);

        var start = new ProcessStartInfo("pwsh") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        foreach (var arg in (string[])["-NoProfile", "-File", grandparentScript])
        {
            start.ArgumentList.Add(arg);
        }
        using var grandparent = Process.Start(start).ShouldNotBeNull();
        var grandparentStarted = new DateTimeOffset(grandparent.StartTime.ToUniversalTime(), TimeSpan.Zero);
        Process? parent = null;
        Process? child = null;
        try
        {
            var waited = Stopwatch.StartNew();
            while (!File.Exists(pids))
            {
                waited.Elapsed.ShouldBeLessThan(FreeWithin, "the parent did not say who it and its child are");
                await Task.Delay(TimeSpan.FromMilliseconds(100), Ct);
            }
            var said = File.ReadAllText(pids).Split(' ', StringSplitOptions.TrimEntries);
            var parentPid = int.Parse(said[0], CultureInfo.InvariantCulture);
            var childPid = int.Parse(said[1], CultureInfo.InvariantCulture);
            parent = TestProcesses.Hold(parentPid).ShouldNotBeNull();
            child = TestProcesses.Hold(childPid).ShouldNotBeNull();
            var parentStarted = parent.StartTime.ToUniversalTime();
            int[] Below() => [.. new JobTree(OsProcessTable.Instance).Read("g", new JobProcess(grandparent.Id, grandparentStarted)).Tree.Select(p => p.Pid)];
            Below().ShouldContain(childPid, "the control: with the parent alive the walk from above reaches the child");

            HoldsHandleTo(childPid, parentPid).ShouldBeFalse("the control: nobody has put the hold there yet");
            StarterNumber.KeepParentIn(child);
            HoldsHandleTo(childPid, parentPid).ShouldBeTrue("the child itself now holds its parent's number");
            parent.Kill();
            await ExitWait.ForAsync(parent, "pwsh", Ct);
            parent.Dispose();
            parent = null;

            Below().ShouldNotContain(childPid);
            IsTaken(parentPid, parentStarted).ShouldBeTrue("a sanity check only: what shares the parent's console can keep the number taken too, so the handle above is the proof of the hold");
            child.HasExited.ShouldBeFalse();
        }
        finally
        {
            foreach (var process in (Process?[])[child, parent, grandparent])
            {
                if (process is not null)
                {
                    TestProcesses.KillTree(process, DateTimeOffset.UtcNow);
                }
            }
            child?.Dispose();
            parent?.Dispose();
        }
    }

    [Fact]
    [Trait("Category", "Slow")] // a real pwsh job in a Windows job object
    public async Task TheNumberOfAJobsStarterStaysTakenUntilTheJobEnds()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "only Windows picks a tree by parent number alone");
        using var starter = StandIn.Start();
        var log = Path.Combine(_root, "j1.log");
        using var shell = DetachedShell.For("j1", Sleeps, _root, log, log + ".exit");
        shell.Starter = starter.Handle;
        using var job = shell.Start();
        try
        {
            // Two nodes in turn hold it as well, and let go: what is left is the job's own hold.
            using (var first = StarterNumber.Hold(starter.Id, DateTimeOffset.UtcNow))
            using (var second = StarterNumber.Hold(starter.Id, DateTimeOffset.UtcNow))
            {
                first.ShouldNotBeNull();
                second.ShouldNotBeNull();
                await starter.EndAsync(Ct);
            }

            IsTaken(starter).ShouldBeTrue("the job runs, so its starter's number is not handed on");
        }
        finally
        {
            RealJobLauncher.Instance.TerminateJob("j1", log, job.Id);
            await ExitWait.ForAsync(job, Sleeps, Ct);
        }

        (await IsFreedAsync(starter)).ShouldBeTrue("the job ended, and nobody else holds the number");
    }

    [Fact]
    [Trait("Category", "Slow")] // a real process the node takes up
    public async Task AJobStartedWithoutTheHoldHasItOnceANodeTookItUpAgain()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "only Windows picks a tree by parent number alone");
        // A child of this process that nobody put a handle into, as a node of an older release started its jobs.
        using var wrapper = StandIn.Start();
        var startedAt = new DateTimeOffset(wrapper.Started, TimeSpan.Zero);
        HoldsHandleToThisProcess(wrapper.Id).ShouldBeFalse();
        RealJobLauncher.Instance.KeepStarter(wrapper.Id, startedAt.AddHours(-3));
        HoldsHandleToThisProcess(wrapper.Id).ShouldBeFalse("a process with another start is not the job's wrapper");
        _state.PutJob(new JobRow
        {
            Id = "j1", Command = Sleeps, Cwd = _root, Owner = "a1b2c3d4", State = JobState.Running, LogPath = Path.Combine(_root, "j1.log"),
            Pid = wrapper.Id, ProcessStartedAt = startedAt, Timeout = JobRunner.DefaultTimeout, StartedAt = startedAt,
        });

        await _jobs.RecoverAsync(Ct);

        HoldsHandleToThisProcess(wrapper.Id).ShouldBeTrue();
    }

    [Fact]
    [Trait("Category", "Slow")] // a real process started outside this one's job object
    public void ABreakawayStartLeavesAHandleToItsStarterInTheChild()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "the breakaway start is Windows only");

        BreakawayStart.TryStart(Ping, PingArgs, out var pid).ShouldBeTrue();

        using var child = TestProcesses.Hold(pid).ShouldNotBeNull();
        try
        {
            HoldsHandleToThisProcess(pid).ShouldBeTrue();
        }
        finally
        {
            TestProcesses.KillTree(child, DateTimeOffset.UtcNow);
        }
    }

    [Fact]
    [Trait("Category", "Slow")] // a real pwsh job in a Windows job object
    public async Task AJobStartLeavesAHandleToItsStarterInTheJob()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "only Windows picks a tree by parent number alone");
        var log = Path.Combine(_root, "j1.log");
        using var shell = DetachedShell.For("j1", Sleeps, _root, log, log + ".exit");
        using var job = shell.Start();
        try
        {
            HoldsHandleToThisProcess(job.Id).ShouldBeTrue();
        }
        finally
        {
            RealJobLauncher.Instance.TerminateJob("j1", log, job.Id);
            await ExitWait.ForAsync(job, Sleeps, Ct);
        }
    }

    /// <summary>A process standing in for a starter, or for a job's wrapper: it sleeps until it is ended.</summary>
    private sealed class StandIn : IDisposable
    {
        private Process? _process;

        private StandIn(Process process)
        {
            _process = process;
            Id = process.Id;
            Started = process.StartTime.ToUniversalTime();
        }

        public int Id { get; }

        public DateTime Started { get; }

        public nint Handle => _process.ShouldNotBeNull("it has ended").Handle;

        public static StandIn Start()
        {
            var start = new ProcessStartInfo(Ping) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
            foreach (var arg in PingArgs)
            {
                start.ArgumentList.Add(arg);
            }
            return new StandIn(Process.Start(start).ShouldNotBeNull());
        }

        /// <summary>Ends it and closes every handle this test has to it, so its number is held only by whoever else does.</summary>
        public async Task EndAsync(CancellationToken cancellationToken)
        {
            var process = _process.ShouldNotBeNull();
            process.Kill();
            await ExitWait.ForAsync(process, Ping, cancellationToken);
            process.Dispose();
            _process = null;
        }

        public void Dispose()
        {
            if (_process is { } process)
            {
                TestProcesses.KillTree(process, DateTimeOffset.UtcNow);
                process.Dispose();
            }
        }
    }

    private static bool IsTaken(StandIn ended) => IsTaken(ended.Id, ended.Started);

    private static bool IsTaken(int pid, DateTime started)
    {
        var handle = OpenProcess(StarterNumber.Access, false, pid);
        if (handle == 0)
        {
            return false;
        }
        try
        {
            return GetProcessTimes(handle, out var creation, out _, out _, out _) && DateTime.FromFileTimeUtc(creation) == started;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    private static async Task<bool> IsFreedAsync(StandIn ended)
    {
        var waited = Stopwatch.StartNew();
        while (IsTaken(ended))
        {
            if (waited.Elapsed > FreeWithin)
            {
                return false;
            }
            await Task.Delay(TimeSpan.FromMilliseconds(100), Ct);
        }
        return true;
    }

    // Reads the holder's handles by copying each one out of it: a handle to a process says which by its number.
    private static bool HoldsHandleToThisProcess(int holder) => HoldsHandleTo(holder, Environment.ProcessId);

    private static bool HoldsHandleTo(int holder, int pid)
    {
        using var process = Process.GetProcessById(holder);
        var source = process.Handle;
        for (nint handle = 4; handle <= 0x4000; handle += 4)
        {
            if (!DuplicateHandle(source, handle, GetCurrentProcess(), out var copy, 0, false, SameAccess))
            {
                continue;
            }
            var found = GetProcessId(copy) == pid;
            CloseHandle(copy);
            if (found)
            {
                return true;
            }
        }
        return false;
    }

    private const uint SameAccess = 2;

    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(nint process, out long creation, out long exit, out long kernel, out long user);

    [DllImport("kernel32.dll")]
    private static extern int GetProcessId(nint process);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateHandle(nint sourceProcess, nint source, nint targetProcess, out nint target, uint access,
        [MarshalAs(UnmanagedType.Bool)] bool inherit, uint options);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint handle);
}
