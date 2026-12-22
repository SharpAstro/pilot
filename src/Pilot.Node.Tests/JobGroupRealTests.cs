using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// #2093 (PIL2093): a real git-bash job through <see cref="DetachedShell"/> whose work is in a background subshell. MSYS leaves
/// parent ids that name ended processes, so the walk by parent id misses processes the job object holds.
/// </summary>
[Collection(JobsCollection.Name)]
public sealed class JobGroupRealTests : IDisposable
{
    private const string Line = "bash -c '( git --version; git --version; git --version; echo pilot-group-ready; sleep 20 ) & wait'";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "p2jg-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        try
        {
            TestDirs.DeleteTree(_root);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    [Trait("Category", "Slow")] // a real pwsh and Git Bash job in a Windows job object
    public async Task TheGroupOfAGitBashJobHoldsWhatTheParentWalkMissesAndItsCpuTimeDoesNotFall()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "the group is read on Windows only, where MSYS loses the parent ids");
        Assert.SkipUnless(GitBash.Resolve() is not null, "no Git Bash on this machine");
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(_root);
        var log = Path.Combine(_root, "j1.log");
        using var shell = DetachedShell.For("j1", Line, _root, log, log + ".exit");
        using var process = shell.Start();
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(60));
            while (!LogHolds(log, "pilot-group-ready"))
            {
                process.HasExited.ShouldBeFalse("the job ended before it said it was ready");
                await Task.Delay(TimeSpan.FromMilliseconds(100), deadline.Token);
            }

            var group = RealJobLauncher.Instance.ReadGroup("j1", log, process.Id).ShouldNotBeNull();
            var walk = new ProcessTreeCpu.Tally();
            ProcessTreeCpu.Of(process.Id, walk).ShouldNotBeNull();

            group.ProcessIds.Except(walk.Pids).ShouldNotBeEmpty($"the walk reached every member: {group}");
            var used = group.CpuTime.ShouldNotBeNull(group.ToString());
            used.ShouldBeGreaterThan(TimeSpan.Zero);
            RealJobLauncher.Instance.ReadGroup("j1", log, process.Id).ShouldNotBeNull().CpuTime.ShouldNotBeNull().ShouldBeGreaterThanOrEqualTo(used);
        }
        finally
        {
            RealJobLauncher.Instance.TerminateJob("j1", log, process.Id);
            using var ending = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await process.WaitForExitAsync(ending.Token);
        }
    }

    private static bool LogHolds(string path, string text)
    {
        if (!File.Exists(path))
        {
            return false;
        }
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Contains(text, StringComparison.Ordinal);
    }
}
