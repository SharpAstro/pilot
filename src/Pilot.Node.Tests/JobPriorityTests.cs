using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Node.Lib.Processes;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>#629: a job and a check run below normal by default, and so does a process they start; Idle gives idle; Normal changes nothing.</summary>
[Collection(JobsCollection.Name)]
[Trait("Category", "Slow")] // each case starts pwsh twice at below-normal priority: over the limit whenever other flights load the machine
public sealed partial class JobPriorityTests : JobTestsBase
{
    // The line prints its own priority and that of a child it starts, as parent=<x> and child=<x>.
    private static string Probe => OperatingSystem.IsWindows()
        ? "'parent=' + (Get-Process -Id $PID).PriorityClass; pwsh -NoProfile -c '\"child=\" + (Get-Process -Id $PID).PriorityClass'"
        : "echo \"parent=$(nice)\"; sh -c 'echo child=$(nice)'";

    public static TheoryData<JobPriority> Priorities => new() { JobPriority.BelowNormal, JobPriority.Idle, JobPriority.Normal };

    // What a process of this priority reads: Windows names the class; Linux is the test host's niceness plus the priority's, up to 19.
    private static string Expected(JobPriority priority)
    {
        if (OperatingSystem.IsWindows())
        {
            return priority switch
            {
                JobPriority.Normal => Process.GetCurrentProcess().PriorityClass.ToString(),
                _ => priority.ToString(),
            };
        }
        var baseline = int.Parse(Output("nice"), CultureInfo.InvariantCulture);
        return (NiceOf(priority) is { } nice ? Math.Min(19, baseline + nice) : baseline).ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>The nice value Node.Lib sets: 19 for Idle, 10 for BelowNormal, none for Normal. Only the test reads it back, so it lives here.</summary>
    private static int? NiceOf(JobPriority priority) => priority switch
    {
        JobPriority.Idle => 19,
        JobPriority.BelowNormal => 10,
        _ => null,
    };

    private static string Output(string shellLine)
    {
        using var process = Process.Start(new ProcessStartInfo("/bin/sh") { ArgumentList = { "-c", shellLine }, RedirectStandardOutput = true, UseShellExecute = false }).ShouldNotBeNull();
        var text = process.StandardOutput.ReadToEnd().Trim();
        process.WaitForExit();
        return text;
    }

    private static void ShouldRunAt(string output, JobPriority priority)
    {
        var lines = output.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var expected = Expected(priority);
        lines.ShouldContain("parent=" + expected, output);
        lines.ShouldContain("child=" + expected, output);
    }

    [Theory]
    [MemberData(nameof(Priorities))]
    public async Task AJobAndAProcessItStartsRunAtTheRunnersPriority(JobPriority priority)
    {
        _jobs.Priority = priority;

        var job = await Ended(Run(Probe).Made.ShouldNotBeNull());

        job.State.ShouldBe(Pilot.Contracts.JobState.Succeeded);
        ShouldRunAt(ReadLog(job.LogPath), priority);
    }

    [Fact]
    public void AJobRunnerRunsBelowNormalUnlessToldOtherwise() => _jobs.Priority.ShouldBe(JobPriority.BelowNormal);

    [Theory]
    [MemberData(nameof(Priorities))]
    public async Task ACheckRunAsAJobAndAProcessItStartsRunAtTheRunnersPriority(JobPriority priority)
    {
        _jobs.Priority = priority;

        var run = await new JobCheckRunner(_jobs).RunAsync(Probe, _root, Ct, "TIA1", "parser").WaitAsync(WaitCeiling, Ct);

        run.Passed.ShouldBeTrue(run.Tail);
        ShouldRunAt(run.Tail, priority);
    }

    [Theory]
    [MemberData(nameof(Priorities))]
    public async Task ACheckRunDirectlyAndAProcessItStartsRunAtTheRunnersPriority(JobPriority priority)
    {
        var run = await new ShellCheckRunner { Priority = priority }.RunAsync(Probe, _root, Ct);

        run.Passed.ShouldBeTrue(run.Tail);
        ShouldRunAt(run.Tail, priority);
    }

    // PIL1799: the Idle switch read back from the containment report and from the processes themselves, not assumed.
    [Theory]
    [InlineData(JobPriority.Idle)]
    [InlineData(JobPriority.BelowNormal)]
    public async Task ACheckReportsOnlyThePriorityLimitItAskedForAndItsShellReadsBackAtThatPriority(JobPriority priority)
    {
        ContainmentReport? report = null;
        using var log = new StringWriter();
        var run = await new ShellCheckRunner { Priority = priority, Log = log, Contained = r => report = r }.RunAsync(Probe, _root, Ct);

        run.Passed.ShouldBeTrue(run.Tail);
        report.ShouldNotBeNull();
        var asked = priority == JobPriority.Idle ? ContainedLimit.Idle : ContainedLimit.Background;
        var other = priority == JobPriority.Idle ? ContainedLimit.Background : ContainedLimit.Idle;
        report.Of(asked).ShouldNotBeNull().Status.ShouldBe(LimitStatus.Applied);
        report.Of(other).ShouldBeNull();
        ShouldRunAt(run.Tail, priority);
        log.ToString().ShouldNotContain(priority == JobPriority.Idle ? "idle priority" : "background priority");
    }

    // JobRunner holds a check job's wrapper only off Linux (its two Contain sites), so Linux has no hold to read back.
    [Fact]
    public async Task ACheckJobAtIdleHasItsWrapperAtIdleOnceTheHoldIsMade()
    {
        Assert.SkipWhen(OperatingSystem.IsLinux(), "JobRunner contains a check job only off Linux; on Linux the wrapper is started at idle by DetachedShell alone");
        Assert.SkipUnless(OperatingSystem.IsWindows(), "the wrapper's class is read back by pid on Windows only; macOS has no class to read");
        // A runner of its own, so its Log is the test's: a hold whose Idle limit came back not applied would log a containment line for the job.
        // The launcher starts the wrapper at Normal while the runner's Priority stays Idle, so only the hold can put it at Idle.
        var state = new NodeState(new InMemoryJournal(), TimeProvider.System);
        var log = new StringWriter();
        var launcher = new NormalStartLauncher();
        var runner = new JobRunner(state, new NodeOptions(Path.Combine(_root, "n2.sock"), Path.Combine(_root, "data2")), TimeProvider.System)
        {
            Launcher = launcher,
            FreeMemory = () => null,
            Priority = JobPriority.Idle,
            Log = log,
        };
        state.PutSession(new SessionRow
        {
            Id = "a1b2c3d4", SessionId = "a1b2c3d4-0000-4000-8000-000000000000", Name = "se1-tia1-parser", Kind = SessionKind.Background, Cwd = _root,
            Role = SessionRole.Worker, Flight = "TIA1", Leg = "parser", ContextTokens = 0, ContextWindow = 200_000, State = SessionState.Idle,
            SpendWeighted = 0, StartedAt = DateTimeOffset.UtcNow,
        });
        await runner.StartAsync(CancellationToken.None);
        await runner.Recovered.WaitAsync(WaitCeiling, Ct);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        Task? check = null;
        try
        {
            check = runner.RunCheckAsync("TIA1", "parser", "Start-Sleep -Seconds 120", _root, TimeSpan.FromMinutes(10), cancel.Token);
            // The hold is made before the Running row with a Pid is put.
            var deadline = DateTime.UtcNow + WaitCeiling;
            JobRow? job = null;
            while (job is null && DateTime.UtcNow < deadline)
            {
                job = state.Jobs().FirstOrDefault(j => j is { Kind: JobKind.Check, State: JobState.Running, Pid: not null });
                if (job is null)
                {
                    await Task.Delay(50, Ct);
                }
            }
            job.ShouldNotBeNull("a Running check row with a pid");
            launcher.StartedAt.ShouldNotBeNull().ShouldNotBe(ProcessPriorityClass.Idle, "the wrapper as launched, before the hold");
            using var wrapper = Process.GetProcessById(job.Pid.ShouldNotBeNull());
            wrapper.PriorityClass.ShouldBe(ProcessPriorityClass.Idle);
            log.ToString().ShouldNotContain("containment:");
        }
        finally
        {
            await cancel.CancelAsync();
            if (check is not null)
            {
                await Task.WhenAny(check, Task.Delay(WaitCeiling, Ct));
            }
            await runner.StopAsync(CancellationToken.None);
        }
    }

    // Starts the job at Normal whatever the runner asked, and reads the wrapper's class as launched, before JobRunner's hold.
    private sealed class NormalStartLauncher : IJobLauncher
    {
        public ProcessPriorityClass? StartedAt { get; private set; }

        public LaunchedJob Start(JobLaunch launch)
        {
            var launched = RealJobLauncher.Instance.Start(launch with { Priority = JobPriority.Normal });
            if (OperatingSystem.IsWindows())
            {
                using var wrapper = Process.GetProcessById(launched.Process.Pid);
                StartedAt = wrapper.PriorityClass;
            }
            return launched;
        }

        public JobProcess Attach(int pid, DateTimeOffset startedAt) => RealJobLauncher.Instance.Attach(pid, startedAt);

        public void TerminateJob(string jobId, string logPath, int? pid = null) => RealJobLauncher.Instance.TerminateJob(jobId, logPath, pid);

        public void DeleteScripts(string? script) => RealJobLauncher.Instance.DeleteScripts(script);
    }

    [Fact]
    public async Task ACheckRunDirectlyRunsBelowNormalByDefault()
    {
        var run = await new ShellCheckRunner().RunAsync(Probe, _root, Ct);

        run.Passed.ShouldBeTrue(run.Tail);
        ShouldRunAt(run.Tail, JobPriority.BelowNormal);
    }

    // A job the node's own runner runs, after a set through the node's client: a node of its own, so the runner is the one the set reached.
    private static async Task<string> JobOutputOnAsync(NodeHarness node)
    {
        var runner = node.App.Services.GetRequiredService<JobRunner>();
        node.State.PutSession(new SessionRow
        {
            Id = "a1b2c3d4", SessionId = "a1b2c3d4-0000-4000-8000-000000000000", Name = "se1-tia1-parser", Kind = SessionKind.Background, Cwd = node.Folder,
            Role = SessionRole.Worker, Flight = "TIA1", Leg = "parser", ContextTokens = 0, ContextWindow = 200_000, State = SessionState.Idle,
            SpendWeighted = 0, StartedAt = DateTimeOffset.UtcNow,
        });
        var id = runner.Run(new CommandRequest { Verb = Verbs.Run, Target = "session/a1b2c3d4", Args = [node.Folder, "0", Probe], Who = "se1-tia1-parser" }).Made.ShouldNotBeNull();
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < WaitCeiling)
        {
            if (node.State.Jobs().Single(j => j.Id == id) is { EndedAt: not null } job)
            {
                return ReadLog(job.LogPath);
            }
            await Task.Delay(100, Ct);
        }
        throw new TimeoutException($"job {id} did not end within {WaitCeiling}");
    }

    // Starts a node of its own and runs a job at Idle priority, which a busy machine starves: it took 19 to 23 s under load.
    [Fact]
    public async Task SettingJobPriorityOnTheNodeChangesTheNextJobAndNormalRestoresNormal()
    {
        await using var node = await NodeHarness.StartAsync(Ct);
        var runner = node.App.Services.GetRequiredService<JobRunner>();
        runner.Priority.ShouldBe(JobPriority.BelowNormal);

        var idle = (await node.Client.SendAsync(new CommandRequest { Verb = Verbs.Set, Target = Verbs.NodeTarget, Args = ["job-priority", "idle"], Who = "tests" }, Ct)).Response.ShouldNotBeNull();
        idle.Error.ShouldBeNull();
        runner.Priority.ShouldBe(JobPriority.Idle);
        ShouldRunAt(await JobOutputOnAsync(node), JobPriority.Idle);

        var normal = (await node.Client.SendAsync(new CommandRequest { Verb = Verbs.Set, Target = Verbs.NodeTarget, Args = ["job-priority", "normal"], Who = "tests" }, Ct)).Response.ShouldNotBeNull();
        normal.Error.ShouldBeNull();
        runner.Priority.ShouldBe(JobPriority.Normal);
        ShouldRunAt(await JobOutputOnAsync(node), JobPriority.Normal);
    }
}
