using System.Diagnostics;
using System.Text.RegularExpressions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// <see cref="TestProcesses"/>: a test ends a process it remembers by pid only when it is still the one it learned (#1990).
/// </summary>
public sealed partial class TestProcessesTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void AProcessThatStartedAfterThePidWasLearnedIsLeftAlone()
    {
        // The test host itself stands in for a later process that took the pid: it started a minute after the moment the pid was "learned".
        using var host = Process.GetCurrentProcess();
        var learned = new DateTimeOffset(host.StartTime).AddMinutes(-1);

        TestProcesses.KillTree(Environment.ProcessId, learned).ShouldBeFalse();

        // Still here to say so.
        Process.GetCurrentProcess().HasExited.ShouldBeFalse();
    }

    [Fact]
    [Trait("Category", "Slow")] // starts a real sleeping pwsh stand-in
    public async Task AProcessLearnedAfterItsStartIsKilled()
    {
        using var stand = Process.Start(new ProcessStartInfo("pwsh", ["-NoProfile", "-NonInteractive", "-Command", "Start-Sleep -Seconds 120"])
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        }).ShouldNotBeNull();
        try
        {
            var learned = DateTimeOffset.UtcNow;

            TestProcesses.KillTree(stand.Id, learned).ShouldBeTrue();

            await ExitWait.ForAsync(stand, "the sleeping stand-in", Ct);
        }
        finally
        {
            if (!stand.HasExited)
            {
                stand.Kill(entireProcessTree: true);
            }
        }
    }

    [Fact]
    [Trait("Category", "Slow")] // starts a real sleeping pwsh stand-in
    public void AHeldPidCannotBeHandedOnWhileHeld()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "pid reuse through an open handle is a Windows rule");

        int pid;
        using (var start = Process.Start(new ProcessStartInfo("pwsh", ["-NoProfile", "-NonInteractive", "-Command", "Start-Sleep -Seconds 120"])
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        }).ShouldNotBeNull())
        {
            pid = start.Id; // the start's own handle goes with this block, so only Hold keeps the pid
        }

        var held = TestProcesses.Hold(pid);
        try
        {
            held.ShouldNotBeNull();

            // End it from another Process object, as a cleanup does, and let that one go too.
            TestProcesses.KillTree(pid, DateTimeOffset.UtcNow).ShouldBeTrue();

            // The proof that the pid cannot be handed on while held: a dead process is still openable by its pid only while a handle is open.
            CanOpen(pid).ShouldBeTrue("Hold keeps a kernel handle open, so Windows cannot give the pid to another process");

            // Taken only now: reading SafeHandle opens the handle when Hold did not.
            // Only Hold's own handle is checked. The pid may stay taken, since any program that lists processes may have the ended process open for a moment (#2098).
            var handle = held.SafeHandle;
            handle.IsClosed.ShouldBeFalse("Hold's own handle is open until Dispose");
            held.Dispose();
            held = null;
            handle.IsClosed.ShouldBeTrue("Dispose closes Hold's own handle");
        }
        finally
        {
            held?.Dispose();
        }
    }

    private static bool CanOpen(int pid)
    {
        const uint QueryLimitedInformation = 0x1000;
        var handle = OpenProcess(QueryLimitedInformation, false, pid);
        if (handle == IntPtr.Zero)
        {
            return false;
        }
        CloseHandle(handle);
        return true;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [Fact]
    [Trait("Category", "Invariant")]
    public void NoTestKillsAProcessItOpenedByPidOutsideTheHelper()
    {
        var root = AppContext.BaseDirectory;
        while (root is not null && !File.Exists(Path.Combine(root, "src", "Pilot.slnx")))
        {
            root = Path.GetDirectoryName(root.TrimEnd(Path.DirectorySeparatorChar));
        }
        root.ShouldNotBeNull("the folder holding src/Pilot.slnx");

        var offenders = new List<string>();
        foreach (var project in new[] { "Pilot.Node.Tests", "Pilot.Gui.Tests" })
        {
            foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "src", project), "*.cs", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(root, file);
                if (Path.GetFileName(file) == "TestProcesses.cs" || relative.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")
                    || relative.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
                {
                    continue;
                }

                var lines = File.ReadAllLines(file);
                for (var i = 0; i < lines.Length; i++)
                {
                    if (!lines[i].Contains("GetProcessById(", StringComparison.Ordinal))
                    {
                        continue;
                    }
                    for (var j = i; j <= Math.Min(i + 3, lines.Length - 1); j++)
                    {
                        if (KillCall().IsMatch(lines[j]))
                        {
                            offenders.Add($"{relative.Replace('\\', '/')}:{i + 1}");
                            break;
                        }
                    }
                }
            }
        }

        offenders.ShouldBeEmpty("a pid reused by another process is killed by a cleanup that opens it by pid (#1990); use TestProcesses.KillTree(pid, knownBy)");
    }

    [GeneratedRegex(@"\.Kill\(")]
    private static partial Regex KillCall();
}
