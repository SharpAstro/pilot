using System.Diagnostics;
using Pilot.Node.Flights;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>The bounded output reads of a maintenance child (#1511): the grace after the exit on fakes, and one real child whose grandchild holds its stdout.</summary>
public sealed class MaintenanceProcessTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A capture a test finishes (or leaves pending) by hand.</summary>
    private sealed class FakeCapture(string text = "") : MaintenanceProcess.IOutputCapture
    {
        private readonly TaskCompletionSource _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private string _text = text;

        public Task Done => _done.Task;

        public string Text => _text;

        public void Add(string more) => _text += more;

        public void Finish() => _done.TrySetResult();
    }

    private static Task<MaintenanceProcess.Outcome> Collect(
        TimerTime time,
        Task exit,
        FakeCapture output,
        FakeCapture error,
        Action? kill = null,
        Action? release = null) =>
        MaintenanceProcess.CollectAsync(_ => exit, () => 7, output, error, kill ?? (() => { }), release ?? (() => { }), time, Ct);

    [Fact]
    public async Task AnExitTheAsyncWaitNeverSeesIsConfirmedOnTheHandleOnceBothPipesEnded()
    {
        // #1511: WaitForExitAsync was seen never completing for a child already gone; the pipes ended, so the handle wait settles it.
        var output = new FakeCapture();
        var error = new FakeCapture();
        var never = new TaskCompletionSource();
        var run = MaintenanceProcess.WaitForExitAsync(_ => never.Task, () => true, output, error, Ct);

        run.IsCompleted.ShouldBeFalse();
        output.Finish();
        error.Finish();
        await run.WaitAsync(TimeSpan.FromSeconds(10), Ct);
    }

    [Fact]
    public async Task PipesEndedButTheHandleSaysNotExitedFallsBackToTheAsyncWait()
    {
        // A child that closed its stdio and lives on: the handle wait returns false, so the run waits on for the real exit.
        var output = new FakeCapture();
        var error = new FakeCapture();
        var exit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = MaintenanceProcess.WaitForExitAsync(_ => exit.Task, () =>
        {
            asked.TrySetResult();
            return false;
        }, output, error, Ct);

        output.Finish();
        error.Finish();
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        // The handle has answered false; the run still waits for the exit.
        await Task.Yield();
        run.IsCompleted.ShouldBeFalse();
        exit.SetResult();
        await run.WaitAsync(TimeSpan.FromSeconds(10), Ct);
    }

    [Fact]
    public async Task AnExitTheAsyncWaitSeesEndsTheWaitWithoutTheHandle()
    {
        var exit = new TaskCompletionSource();
        var run = MaintenanceProcess.WaitForExitAsync(_ => exit.Task, () => throw new InvalidOperationException("the handle must not be asked"), new FakeCapture(), new FakeCapture(), Ct);

        exit.SetResult();
        await run.WaitAsync(TimeSpan.FromSeconds(10), Ct);
    }

    [Fact]
    public async Task ReadsThatFinishAfterTheExitReturnTheirText()
    {
        var time = new TimerTime(Start);
        var output = new FakeCapture("out");
        var error = new FakeCapture("err");
        output.Finish();
        error.Finish();

        var outcome = await Collect(time, Task.CompletedTask, output, error);

        outcome.ExitCode.ShouldBe(7);
        outcome.Output.ShouldBe("out");
        outcome.Error.ShouldBe("err");
    }

    [Fact]
    public async Task AReadStillPendingAtTheGraceReturnsWithTheNoteAndDoesNotWaitLonger()
    {
        var time = new TimerTime(Start);
        var output = new FakeCapture("partial");
        var error = new FakeCapture("warn\n");
        error.Finish();
        var released = 0;
        // As Process.ExitCode does on a disposed process: the exit code must be read before release runs.
        int ExitCode() => released == 0 ? 7 : throw new InvalidOperationException("No process is associated with this object.");

        var run = MaintenanceProcess.CollectAsync(_ => Task.CompletedTask, ExitCode, output, error, () => { }, () => released++, time, Ct);
        await time.WhenWaiting(1);
        run.IsCompleted.ShouldBeFalse();
        time.Advance(MaintenanceProcess.ReadGrace);
        var outcome = await run.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        released.ShouldBe(1);
        outcome.ExitCode.ShouldBe(7);
        outcome.Output.ShouldBe("partial");
        outcome.Error.ShouldBe("warn\n" + MaintenanceProcess.HeldOpenNote);
    }

    [Fact]
    public async Task DataArrivingWithinTheGraceIsKept()
    {
        var time = new TimerTime(Start);
        var output = new FakeCapture("a");
        var error = new FakeCapture();
        error.Finish();
        var released = 0;

        var run = Collect(time, Task.CompletedTask, output, error, release: () => released++);
        await time.WhenWaiting(1);
        time.Advance(MaintenanceProcess.ReadGrace - TimeSpan.FromSeconds(1));
        output.Add("b");
        output.Finish();
        var outcome = await run.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        released.ShouldBe(0);
        outcome.Output.ShouldBe("ab");
        outcome.Error.ShouldBe("");
    }

    [Fact]
    public async Task CancelBeforeTheExitStillThrowsOperationCanceledAfterKillingTheTree()
    {
        var time = new TimerTime(Start);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var exit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var killed = 0;
        Task WaitForExit(CancellationToken token) => token.CanBeCanceled ? exit.Task.WaitAsync(token) : exit.Task;

        var run = MaintenanceProcess.CollectAsync(WaitForExit, () => 0, new FakeCapture(), new FakeCapture(), () =>
        {
            killed++;
            exit.TrySetResult();
        }, () => { }, time, cts.Token);
        await cts.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => run);
        killed.ShouldBe(1);
    }

    [Fact]
    public async Task CancelWhoseTreeNeverEndsIsBoundedByTheGraceToo()
    {
        var time = new TimerTime(Start);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task WaitForExit(CancellationToken token) => token.CanBeCanceled ? never.Task.WaitAsync(token) : never.Task;

        var run = MaintenanceProcess.CollectAsync(WaitForExit, () => 0, new FakeCapture(), new FakeCapture(), () => { }, () => { }, time, cts.Token);
        await cts.CancelAsync();
        await time.WhenWaiting(1);
        time.Advance(MaintenanceProcess.ReadGrace);

        await Should.ThrowAsync<OperationCanceledException>(() => run);
    }

    // Slow: a real child exits at once while a sleeping grandchild holds its stdout, which is what hung MaintenanceGitTests on windows-latest (#1511). It needs real processes and
    // spends the 5 s grace, so it cannot be a unit test.
    [Fact]
    [Trait("Category", "Slow")]
    public async Task ARealChildWhoseGrandchildHoldsItsStdoutReturnsWithinTheGrace()
    {
        var folder = Path.Combine(Path.GetTempPath(), "pilot-held-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var pidFile = Path.Combine(folder, "pid.txt");
        string file;
        string[] args;
        if (OperatingSystem.IsWindows())
        {
            // The grandchild writes its pid, then sleeps holding the stdout it inherited from cmd.
            var script = Path.Combine(folder, "sleeper.ps1");
            await File.WriteAllTextAsync(script, $"$PID | Set-Content -LiteralPath '{pidFile}'\r\nStart-Sleep -Seconds 30\r\n", Ct);
            file = "cmd.exe";
            args = ["/c", $"start /b pwsh -NoProfile -File \"{script}\" & echo held"];
        }
        else
        {
            file = "sh";
            args = ["-c", $"sleep 30 & echo $! > '{pidFile}'; echo held"];
        }

        var watch = Stopwatch.StartNew();
        try
        {
            var outcome = await MaintenanceProcess.RunAsync(file, args, folder, JobPriority.Normal, Ct);
            watch.Stop();

            outcome.ExitCode.ShouldBe(0);
            outcome.Output.ShouldContain("held");
            watch.Elapsed.ShouldBeLessThan(MaintenanceProcess.ReadGrace + TimeSpan.FromSeconds(20));
            // Windows: Node.Lib's ending read stream closes the read about 2 s after exit, so pilot's grace is never reached and this proves only the bound.
            // Linux and macOS: the grace is the only thing that frees the read (sleep 30 against the 25 s bound), so the held-open note must be there.
            if (!OperatingSystem.IsWindows())
            {
                outcome.Error.ShouldContain(MaintenanceProcess.HeldOpenNote);
            }
        }
        finally
        {
            EndGrandchild(pidFile);
            TestDirs.DeleteTree(folder);
        }
    }

    // Ends the sleeping grandchild's tree by the pid it wrote, so nothing is left running.
    private static void EndGrandchild(string pidFile)
    {
        try
        {
            if (File.Exists(pidFile) && int.TryParse(File.ReadAllText(pidFile).Trim(), out var pid))
            {
                using var process = Process.GetProcessById(pid);
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or System.ComponentModel.Win32Exception)
        {
            // Already gone.
        }
    }
}
