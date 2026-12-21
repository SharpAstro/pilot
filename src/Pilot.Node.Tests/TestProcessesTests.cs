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
                    for (var j = i + 1; j <= Math.Min(i + 3, lines.Length - 1); j++)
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
