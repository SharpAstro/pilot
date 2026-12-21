using System.Diagnostics;
using Pilot.Node.Flights;
using Pilot.Node.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>The one build environment (#326): a job and a worker session both start with it.</summary>
public sealed class BuildEnvironmentTests
{
    private static void ShouldCarryBuildEnvironment(ProcessStartInfo start)
    {
        start.Environment["MSBUILDDISABLENODEREUSE"].ShouldBe("1");
        start.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"].ShouldBe("0");
        start.Environment["UseSharedCompilation"].ShouldBe("false");
        start.Environment["DOTNET_PROCESSOR_COUNT"].ShouldBe("4");
        BuildEnvironment.MaxNodes.ShouldBe(4);
    }

    [Fact]
    public void TheClaudeStartInfoOfAWorkerSessionCarriesIt()
    {
        var start = ClaudeCli.StartInfo("claude", ["-p", "hi"], Path.GetTempPath());

        ShouldCarryBuildEnvironment(start);
        start.ArgumentList.ShouldBe(["-p", "hi"]);
        start.WorkingDirectory.ShouldBe(Path.GetTempPath());
    }

    [Fact]
    public void TheClaudeStartInfoStillDropsTheNodesOwnSessionVariables()
    {
        var before = Environment.GetEnvironmentVariable("CLAUDE_PILOT_TEST_SESSION");
        try
        {
            Environment.SetEnvironmentVariable("CLAUDE_PILOT_TEST_SESSION", "x");
            ClaudeCli.StartInfo("claude", [], null).Environment.ContainsKey("CLAUDE_PILOT_TEST_SESSION").ShouldBeFalse();
        }
        finally
        {
            Environment.SetEnvironmentVariable("CLAUDE_PILOT_TEST_SESSION", before);
        }
    }

    [Fact]
    public void ACheckOrJobCarriesIt()
    {
        using var check = ShellScript.For("dotnet test", Path.GetTempPath());
        ShouldCarryBuildEnvironment(check.Start);
    }

    [Fact]
    public void ADetachedJobsWrapperCarriesItToo()
    {
        if (OperatingSystem.IsWindows())
        {
            // The wrapper is started with the node's own environment (it inherits only the log and NUL), so it sets the build environment itself.
            var wrapper = DetachedShell.WindowsWrapper("inner.ps1", "outer.ps1", "j1.log.exit");
            foreach (var (name, value) in BuildEnvironment.Variables)
            {
                wrapper.ShouldContain($"$env:{name} = '{value}'");
            }
            wrapper.IndexOf("$env:", StringComparison.Ordinal).ShouldBeLessThan(wrapper.IndexOf("& pwsh", StringComparison.Ordinal));
            return;
        }
        var log = Path.Combine(Path.GetTempPath(), $"pilot-env-{Guid.NewGuid():N}.log");
        ShouldCarryBuildEnvironment(DetachedShell.UnixStart("dotnet test", Path.GetTempPath(), log, log + ".exit"));
    }

    private static readonly KeptLoop Loop = new("test -f go", 4, "j1.log.stop", "night/stop.txt", TimeSpan.FromSeconds(30));

    [Fact]
    public void AWrapperWithNoLoopRunsTheLineOnceAndWritesItsExitCodeAtOnce()
    {
        var wrapper = DetachedShell.WindowsWrapper("inner.ps1", "outer.ps1", "j1.log.exit");
        wrapper.ShouldNotContain("while");
        wrapper.ShouldNotContain("restart");
        var unix = DetachedShell.UnixStart("dotnet test", Path.GetTempPath(), "j1.log", "j1.log.exit").ArgumentList[1];
        unix.ShouldNotContain("while");
        unix.ShouldNotContain("restart");
    }

    [Fact]
    public void TheWindowsWrapperLoopsInItselfAndWritesTheExitFileOnlyAfterTheLastRun()
    {
        var wrapper = DetachedShell.WindowsWrapper("inner.ps1", "outer.ps1", "j1.log.exit", loop: Loop, condition: "cond.ps1");

        wrapper.ShouldContain("while ($true)");
        wrapper.ShouldContain("-File 'cond.ps1'");
        wrapper.ShouldContain("Test-Path -LiteralPath 'j1.log.stop'");
        wrapper.ShouldContain("Test-Path -LiteralPath 'night/stop.txt'");
        wrapper.ShouldContain("$restarts -ge 4");
        wrapper.ShouldContain("pilot: kept job restart $restarts of 4 after exit $code");
        wrapper.ShouldContain("Start-Sleep -Milliseconds 30000");
        // The run is a pwsh child of this one wrapper, and the exit file follows the loop, never inside it.
        wrapper.IndexOf("Move-Item", StringComparison.Ordinal).ShouldBeGreaterThan(wrapper.LastIndexOf("Start-Sleep", StringComparison.Ordinal));
        wrapper.IndexOf("WriteAllText", StringComparison.Ordinal).ShouldBeGreaterThan(wrapper.LastIndexOf("Start-Sleep", StringComparison.Ordinal));
        wrapper.ShouldContain("'cond.ps1', 'cond.sh' -Force");
    }

    [Fact]
    public void TheUnixWrapperLoopsInItselfSleepsBetweenRunsAndWritesTheExitFileLast()
    {
        var log = Path.Combine(Path.GetTempPath(), "j1.log");
        var script = DetachedShell.UnixStart("train.sh", Path.GetTempPath(), log, log + ".exit", loop: Loop with { Pause = TimeSpan.FromMilliseconds(250) }).ArgumentList[1];

        script.ShouldContain("while :; do");
        script.ShouldContain("train.sh");
        script.ShouldContain("( test -f go");
        script.ShouldContain("[ -e 'j1.log.stop' ] || [ -e 'night/stop.txt' ]");
        script.ShouldContain("[ \"$restarts\" -ge 4 ]");
        script.ShouldContain("pilot: kept job restart $restarts of 4 after exit $code");
        script.ShouldContain("sleep 0.25");
        script.IndexOf("mv -f", StringComparison.Ordinal).ShouldBeGreaterThan(script.LastIndexOf("done", StringComparison.Ordinal));
    }
}
