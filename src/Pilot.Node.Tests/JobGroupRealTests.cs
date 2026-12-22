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
    // The hash is real work in children that have ended before the job says it is ready: CPU the walk cannot see.
    private const string Line = "bash -c '( head -c 200000000 /dev/zero | sha256sum; echo pilot-group-ready; sleep 20 ) & wait'";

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
            deadline.CancelAfter(TimeSpan.FromSeconds(20));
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
            // The wrapper's own start is in the walk's total too, so only the ended work can put the group above it.
            used.ShouldBeGreaterThan(walk.Total, $"the group counted no more than the walk: {group}");
            RealJobLauncher.Instance.ReadGroup("j1", log, process.Id).ShouldNotBeNull().CpuTime.ShouldNotBeNull().ShouldBeGreaterThanOrEqualTo(used);
        }
        finally
        {
            RealJobLauncher.Instance.TerminateJob("j1", log, process.Id);
            await ExitWait.ForAsync(process, Line, TestContext.Current.CancellationToken);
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
