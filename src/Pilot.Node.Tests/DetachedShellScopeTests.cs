using System.Diagnostics;
using Node.Lib.Processes;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>What pilot hands Node.Lib's DetachedProcess for a job (its argv is Node.Lib's own tests), and a Linux job's scope (#367).</summary>
public sealed class DetachedShellScopeTests
{
    [Fact]
    public async Task TheUnitOverrideSetInOneFlowIsNotSeenInAnotherStartedBeside()
    {
        var set = new TaskCompletionSource();
        var seen = new TaskCompletionSource();
        var setter = Task.Run(async () =>
        {
            NodeRestarter.UnitMainProcessOverride = true;
            set.SetResult();
            await seen.Task;
            var own = NodeRestarter.UnitMainProcessOverride;
            NodeRestarter.UnitMainProcessOverride = null;
            return own;
        });
        await set.Task;
        var beside = await Task.Run(() => NodeRestarter.UnitMainProcessOverride);
        seen.SetResult();

        beside.ShouldBeNull();
        (await setter).ShouldBe(true);
    }

    [Fact]
    public void TheGroupNameIsPilotJobIdAndTwelveHexOfTheLogPath()
    {
        var name = DetachedShell.JobName("j1", "/home/a b/jobs/it's.log");

        name.ShouldMatch("^pilot-job-j1-[0-9A-F]{12}$");
        DetachedShell.JobName("j1", "/home/a b/jobs/it's.log").ShouldBe(name);
        DetachedShell.JobName("j1", "/other.log").ShouldNotBe(name);
    }

    [Fact]
    public void TheOptionsOfAnAwkwardIdAndPathAreValid()
    {
        var options = DetachedShell.OptionsOf("j 1/é$", "/home/a b/jobs/it's.log", JobPriority.Idle);

        Should.NotThrow(options.Validate);
        options.GroupName.ShouldBe(DetachedShell.JobName("j 1/é$", "/home/a b/jobs/it's.log"));
    }

    [Theory]
    [InlineData(JobPriority.Idle, DetachedPriority.Idle)]
    [InlineData(JobPriority.BelowNormal, DetachedPriority.BelowNormal)]
    [InlineData(JobPriority.Normal, DetachedPriority.Normal)]
    public void EachJobPriorityMapsToItsDetachedPriority(JobPriority priority, DetachedPriority expected)
    {
        priority.Detached().ShouldBe(expected);
        DetachedShell.OptionsOf("j1", "/x.log", priority).Priority.ShouldBe(expected);
    }

    [Fact]
    public void TheLogIsTheOutput()
    {
        DetachedShell.OptionsOf("j1", "/jobs/j1.log", JobPriority.BelowNormal).OutputPath.ShouldBe("/jobs/j1.log");
    }

    [Fact]
    [Trait("Category", "Slow")] // a real systemd transient scope (Linux with a user bus, probed by a real systemctl): no fake stands in for it
    public void ARealScopedJobHasItsPidInAPilotJobScopeCgroup()
    {
        if (!OperatingSystem.IsLinux() || !UserBusAnswers())
        {
            Assert.Skip("needs Linux with a systemd user bus that answers `systemctl --user`");
        }
        var dir = Path.Combine(Path.GetTempPath(), $"pilot-scope-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var log = Path.Combine(dir, "j1.log");
        var exit = log + ".exit";
        try
        {
            using var shell = DetachedShell.For("j1", "sleep 30", dir, log, exit);
            using var process = shell.Start();
            try
            {
                var cgroup = "";
                for (var i = 0; i < 50 && !cgroup.Contains("pilot-job-", StringComparison.Ordinal); i++)
                {
                    cgroup = File.ReadAllText($"/proc/{process.Id}/cgroup");
                    Thread.Sleep(100);
                }
                cgroup.ShouldContain("pilot-job-");
                cgroup.ShouldContain(".scope");
            }
            finally
            {
                process.Kill(entireProcessTree: true);
            }
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    private const string ServiceCgroup = "0::/user.slice/user-1000.slice/user@1000.service/app.slice/pilot-node.service\n";

    [Fact]
    public void TheMainProcessOfAServiceIsTheUnit()
    {
        NodeRestarter.IsUnitMainProcess("abc", ServiceCgroup, null, 42).ShouldBeTrue();
        NodeRestarter.IsUnitMainProcess("abc", ServiceCgroup, "42", 42).ShouldBeTrue();
    }

    [Fact]
    public void AnInheritedInvocationIdIsNotTheUnit()
    {
        // A node or test started from a job: the id is inherited, but the job's scope is its cgroup.
        var scope = "0::/user.slice/user-1000.slice/user@1000.service/app.slice/pilot-job-j1-ABC.scope\n";
        NodeRestarter.IsUnitMainProcess("abc", scope, null, 42).ShouldBeFalse();
        // A child of the node inside the unit's own cgroup: the exec pid is the node's, not its own.
        NodeRestarter.IsUnitMainProcess("abc", ServiceCgroup, "41", 42).ShouldBeFalse();
        NodeRestarter.IsUnitMainProcess(null, ServiceCgroup, null, 42).ShouldBeFalse();
        NodeRestarter.IsUnitMainProcess("abc", null, null, 42).ShouldBeFalse();
    }

    private static bool UserBusAnswers()
    {
        try
        {
            using var probe = Process.Start(new ProcessStartInfo("systemctl", "--user show-environment")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            });
            return probe is not null && probe.WaitForExit(5000) && probe.ExitCode == 0
                && File.Exists("/usr/bin/systemd-run");
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }
}
