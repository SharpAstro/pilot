using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Pilot.Contracts;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The watchdog of #1377: it waits on the node's exit (no polling of the node), gives a successor a grace to answer, starts the node when none
/// does, never starts a second node when one answers, and stops on the exit codes that must not be retried. Every unit test runs on a fake process
/// table, a fake starter and a fake clock whose timers fire at once, so nothing waits and nothing runs.
/// </summary>
public sealed class NodeWatchdogTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 27, 16, 40, 0, TimeSpan.Zero);

    // A clock whose timers fire at once and move it by their due time: a Task.Delay costs no wall clock and is recorded.
    private sealed class FakeTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = T0;

        public List<TimeSpan> Delays { get; } = [];

        public override DateTimeOffset GetUtcNow() => Now;

        // Task.Delay(.., TimeProvider, ..) hands its due time to CreateTimer and never calls Change, so the timer fires from either.
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new Timer(this, callback, state);
            timer.Change(dueTime, period);
            return timer;
        }

        private sealed class Timer(FakeTime clock, TimerCallback callback, object? state) : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                if (dueTime != Timeout.InfiniteTimeSpan)
                {
                    clock.Delays.Add(dueTime);
                    clock.Now += dueTime;
                    ThreadPool.QueueUserWorkItem(_ => callback(state));
                }
                return true;
            }

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    // The machine: who answers on the socket is a script, a process ends as scripted, and a start hands out the next pid.
    private sealed class FakeHost(CancellationTokenSource stop) : IWatchdogHost
    {
        public Func<int?> Answering { get; set; } = () => null;

        /// <summary>The exit each wait gets, in order; once they run out the watchdog's owner ends (the token is cancelled).</summary>
        public Queue<WatchdogExit?> Exits { get; } = new();

        public List<WatchdogStart> Starts { get; } = [];

        public List<int> Waited { get; } = [];

        public int AnswerCalls { get; private set; }

        /// <summary>How many times the socket had been asked when each start was made.</summary>
        public List<int> AnswerCallsAtStarts { get; } = [];

        public int NextPid { get; set; } = 100;

        public int?[] StartResults { get; set; } = [];

        public bool Wanted { get; set; } = true;

        public List<string> Said { get; } = [];

        public Task<int?> AnsweringPidAsync(CancellationToken cancellationToken)
        {
            AnswerCalls++;
            return Task.FromResult(Answering());
        }

        public Task<WatchdogExit?> WaitForExitAsync(int pid, TimeSpan max, CancellationToken cancellationToken)
        {
            Waited.Add(pid);
            if (Exits.Count == 0)
            {
                stop.Cancel();
                cancellationToken.ThrowIfCancellationRequested();
            }
            return Task.FromResult(Exits.Dequeue());
        }

        public int? StartNode(WatchdogStart how)
        {
            Starts.Add(how);
            AnswerCallsAtStarts.Add(AnswerCalls);
            return Starts.Count <= StartResults.Length ? StartResults[Starts.Count - 1] : NextPid++;
        }

        public bool StillWanted() => Wanted;

        public void Say(string line) => Said.Add(line);

        /// <summary>The real host's look below the node, on a fake table and fake holds; none when unset, as the interface's default.</summary>
        public IWatchdogHost? Below { get; set; }

        public void LookBelow(int nodePid)
        {
            Looked?.Invoke();
            Below?.LookBelow(nodePid);
        }

        public Action? Looked { get; set; }

        public IReadOnlyList<string> EndedWith(int? code) => Below?.EndedWith(code) ?? [];
    }

    // The real host's walk, names and filter, with what each program ended with scripted instead of a handle on a real process.
    private sealed class BelowHost : RealWatchdogHost
    {
        public BelowHost() : base("none", [], "none.sock", "none", () => true)
        {
        }

        /// <summary>The exit code of each program by pid; one that is not here still runs.</summary>
        public Dictionary<int, int> Codes { get; } = [];

        public int Held { get; private set; }

        protected override IHeldProgram? Hold(int pid, DateTimeOffset seenAt)
        {
            Held++;
            return new Program(this, pid);
        }

        private sealed class Program(BelowHost host, int pid) : IHeldProgram
        {
            public int? ExitCode => host.Codes.TryGetValue(pid, out var code) ? code : null;

            public void Dispose() => host.Held--;
        }
    }

    private const string Wrapper = @"pwsh -NoProfile -File C:\data\jobs\j12.run.ps1";

    // A node (pid 10) with a watchtower's claude, a job (its wrapper and the pwsh under it), one more program, and a stranger older than it.
    private static FakeProcessTable NodeTree() => new FakeProcessTable()
        .Add(10, 1, "pilot-node.exe", T0)
        .Add(30, 10, "claude.exe", T0.AddSeconds(1))
        .Add(20, 10, "pwsh.exe", T0.AddSeconds(2), Wrapper)
        .Add(21, 20, "pwsh.exe", T0.AddSeconds(3))
        .Add(40, 10, "git.exe", T0.AddSeconds(4))
        .Add(50, 10, "dotnet.exe", T0.AddSeconds(5))
        .Add(60, 10, "older.exe", T0.AddHours(-1));

    // A watchdog that follows the node 10, sees it end with the given code, and then runs the next node until the owner ends.
    private async Task<FakeHost> EndedNode(int? code, BelowHost below, params WatchdogExit?[] before)
    {
        var host = Host();
        host.Below = below;
        host.Answering = () => host.AnswerCalls == 1 ? 10 : null;
        foreach (var exit in before)
        {
            host.Exits.Enqueue(exit);
        }
        host.Exits.Enqueue(new WatchdogExit(code));
        await Run(host);
        return host;
    }

    private static string EndLine(FakeHost host) => host.Said.First(l => l.Contains("ended with exit code"));

    [Fact]
    public async Task ANodeEndedWith143SaysGitBashAndNamesWhatEndedWithIt()
    {
        var below = new BelowHost { Processes = NodeTree() };
        foreach (var pid in (int[])[20, 21, 30, 60])
        {
            below.Codes[pid] = 143;
        }
        below.Codes[40] = 1;

        var host = await EndedNode(143, below);

        var line = EndLine(host);
        line.ShouldContain("ended with exit code 143 (128 + 15: what Git Bash's kill and timeout leave on every process of a tree they end)");
        line.ShouldContain("ended with it: claude (pid 30), job j12, pwsh (pid 21); waiting up to 30 s for a successor");
        line.ShouldNotContain("git (pid 40)", Case.Sensitive, "it ended with another code");
        line.ShouldNotContain("dotnet", Case.Sensitive, "it still runs");
        line.ShouldNotContain("older", Case.Sensitive, "it started before the node, so it is no child of it");
        host.Said.ShouldContain(l => l.Contains("restarted the node as pid 100") && l.Contains("(previous exit code 143: 128 + 15"));
        below.Held.ShouldBe(0, "every hold is let go of");
    }

    [Fact]
    public async Task ANodeEndedWith143AndNothingElseSaysThatNoProgramWasSeen()
    {
        var below = new BelowHost { Processes = NodeTree() };
        below.Codes[40] = 1;

        var host = await EndedNode(143, below);

        EndLine(host).ShouldContain("no program below it was seen to end with the same code");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(NodeExitCodes.AlreadyRunning)]
    [InlineData(NodeExitCodes.StoreTooNew)]
    public async Task AnotherEndReadsAsBeforeWithNoSuchWords(int code)
    {
        var below = new BelowHost { Processes = NodeTree() };
        below.Codes[30] = code;

        var host = await EndedNode(code, below);

        host.Said.ShouldAllBe(l => !l.Contains("Git Bash") && !l.Contains("ended with it") && !l.Contains("claude") && !l.Contains("no program"));
        below.Held.ShouldBe(0);
    }

    [Fact]
    public async Task TheListIsFromTheLookBeforeTheLastWait_AndPastEightTheRestIsANumber()
    {
        var table = new FakeProcessTable().Add(10, 1, "pilot-node.exe", T0);
        var below = new BelowHost { Processes = table };
        var host = Host();
        host.Below = below;
        host.Answering = () => host.AnswerCalls == 1 ? 10 : null;
        var looks = 0;
        // Nothing below the node at the first look; ten programs have started by the second, a minute later.
        host.Looked = () =>
        {
            if (++looks == 2)
            {
                for (var pid = 31; pid <= 40; pid++)
                {
                    table.Add(pid, 10, "claude.exe", T0.AddSeconds(pid));
                    below.Codes[pid] = 143;
                }
            }
        };
        host.Exits.Enqueue(null);
        host.Exits.Enqueue(new WatchdogExit(143));

        await Run(host);

        EndLine(host).ShouldContain("claude (pid 38) and 2 more;");
        EndLine(host).ShouldNotContain("pid 39");
        host.Waited.Take(2).ShouldBe([10, 10]);
        _time.Delays.ShouldAllBe(d => d == NodeWatchdog.GraceStep, "the looks are made at the waits there are: no timer of their own");
    }

    [Fact]
    public void ATableThatCannotBeReadGivesAnEmptyList()
    {
        var table = NodeTree();
        var below = new BelowHost { Processes = table };
        below.Codes[30] = 143;
        below.LookBelow(10);
        table.Broken = true;

        below.LookBelow(10);

        below.EndedWith(143).ShouldBeEmpty();
        below.Held.ShouldBe(0);
    }

    [Theory]
    [InlineData(@"pwsh -File C:\a\jobs\j12.run.ps1", "j12")]
    [InlineData("pwsh -File \"C:\\a b\\j7.run.ps1\"", "j7")]
    [InlineData(@"pwsh -File C:\a\jobs\j12.ps1", null)]
    [InlineData("claude --bg", null)]
    [InlineData(null, null)]
    public void AJobsWrapperIsKnownByItsCommandLine(string? line, string? job) => Pilot.Node.Flights.DetachedShell.JobOfWrapperLine(line).ShouldBe(job);

    /// <summary>The real host on real stand-ins: a node (pwsh) with three sleeping children, ended through handles with chosen exit codes.</summary>
    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Category", "Slow")]
    public async Task TheRealHostNamesAChildThatEndedWithTheNodesCodeAndNotOneThatEndedOtherwise()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "the watchdog runs on Windows only");
        var data = Directory.CreateTempSubdirectory("p2x-wd-").FullName;
        var held = new List<Process>();
        var knownBy = DateTimeOffset.UtcNow;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(60)); // budget: four real pwsh starts, below normal on a loaded machine
        try
        {
            foreach (var job in (string[])["j7", "j8", "j9"])
            {
                File.WriteAllText(Path.Combine(data, $"{job}.run.ps1"), "Start-Sleep -Seconds 120\n");
            }
            var script = Path.Combine(data, "node.ps1");
            File.WriteAllText(script, """
                $started = foreach ($job in 'j7', 'j8', 'j9') {
                    Start-Process pwsh -NoNewWindow -PassThru -ArgumentList '-NoProfile', '-NonInteractive', '-File', "`"$PSScriptRoot\$job.run.ps1`""
                }
                [Console]::Out.WriteLine(($started.Id -join ' '))
                Start-Sleep -Seconds 120
                """);
            var start = new ProcessStartInfo("pwsh") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
            foreach (var arg in (string[])["-NoProfile", "-NonInteractive", "-File", script])
            {
                start.ArgumentList.Add(arg);
            }
            var node = Process.Start(start).ShouldNotBeNull();
            held.Add(node);
            var line = (await node.StandardOutput.ReadLineAsync(deadline.Token)).ShouldNotBeNull();
            knownBy = DateTimeOffset.UtcNow;
            foreach (var pid in line.Split(' ').Select(int.Parse))
            {
                held.Add(TestProcesses.Hold(pid).ShouldNotBeNull());
            }
            var host = new RealWatchdogHost("none", [], Path.Combine(data, "none.sock"), data, () => true);

            host.LookBelow(node.Id);
            // j7 and then the node end with Git Bash's code, j8 with another; j9 still runs.
            foreach (var (process, code) in new[] { (held[1], 143u), (held[2], 1u), (node, 143u) })
            {
                TerminateProcess(process.SafeHandle, code).ShouldBeTrue();
                await ExitWait.ForAsync(process, "a stand-in", deadline.Token);
            }
            var names = host.EndedWith(143);

            names.ShouldContain("job j7");
            names.ShouldNotContain("job j8");
            names.ShouldNotContain("job j9");
        }
        finally
        {
            foreach (var process in held)
            {
                TestProcesses.KillTree(process, knownBy);
                process.Dispose();
            }
            Directory.Delete(data, recursive: true);
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(SafeProcessHandle process, uint exitCode);

    private readonly FakeTime _time = new();
    private readonly CancellationTokenSource _stop = new();

    private FakeHost Host() => new(_stop);

    // A deadline so a watchdog stuck on a fake fails the test in seconds instead of holding the run.
    private Task<int> Run(IWatchdogHost host) => new NodeWatchdog(host, _time).RunAsync(_stop.Token).WaitAsync(TimeSpan.FromSeconds(10));

    [Fact]
    public async Task ItWaitsOnTheNodesExitAndDoesNotAskTheSocketWhileItRuns()
    {
        var host = Host();
        host.Answering = () => host.AnswerCalls == 1 ? 10 : null;
        // Two waits end with the node still running (the entry's timer wake); the third finds the owner gone.
        host.Exits.Enqueue(null);
        host.Exits.Enqueue(null);

        await Run(host);

        host.Waited.ShouldBe([10, 10, 10], "every wait is on the process itself");
        host.AnswerCalls.ShouldBe(1, "the socket is asked once, to find the node, and never while the node runs");
        host.Starts.ShouldBeEmpty();
        _time.Delays.ShouldBeEmpty("no timer, no poll: the clock never moved");
    }

    [Fact]
    public async Task ASuccessorThatAnswersWithinTheGraceIsFollowedAndNoNodeIsStarted()
    {
        var host = Host();
        // 10 answers at the start; after its exit the socket is silent for 3 asks (the update's successor waits for --after), then pid 20 answers.
        var asks = 0;
        host.Answering = () => ++asks == 1 ? 10 : asks >= 5 ? 20 : null;
        host.Exits.Enqueue(new WatchdogExit(0));

        await Run(host);

        host.Starts.ShouldBeEmpty();
        host.Waited.ShouldBe([10, 20]);
        host.AnswerCalls.ShouldBe(5);
        _time.Delays.ShouldAllBe(d => d == NodeWatchdog.GraceStep, "the grace waits a step at a time, on the clock");
    }

    [Fact]
    public async Task WhenNoSuccessorAnswersWithinTheGraceTheNodeIsStartedAgainAndSaysHowLongItWasDown()
    {
        var host = Host();
        var asks = 0;
        host.Answering = () => ++asks == 1 ? 10 : null;
        host.Exits.Enqueue(new WatchdogExit(137));

        await Run(host);

        var start = host.Starts.ShouldHaveSingleItem();
        start.SecondsDown.ShouldBe((int)NodeWatchdog.Grace.TotalSeconds);
        start.PreviousExit.ShouldBe(137);
        start.FastDeaths.ShouldBe(1);
        _time.Delays.Sum(d => d.TotalSeconds).ShouldBeGreaterThanOrEqualTo(NodeWatchdog.Grace.TotalSeconds);
        host.Said.ShouldContain(l => l.Contains("restarted the node as pid 100") && l.Contains("30 s down") && l.Contains("137"));
    }

    [Fact]
    public async Task ANodeThatAlreadyAnswersAtTheStartIsNeverJoinedByASecondOne()
    {
        var host = Host();
        host.Answering = () => 10;
        host.Exits.Enqueue(new WatchdogExit(0));

        await Run(host);

        host.Starts.ShouldBeEmpty("another node answers, so a start would only be refused with AlreadyRunning");
    }

    [Fact]
    public async Task NoNodeAtTheStartIsStartedOnce_WithNothingToSayAboutAGap()
    {
        var host = Host();
        host.Exits.Enqueue(new WatchdogExit(1));
        host.Answering = () => host.Starts.Count == 0 ? null : 100;

        await Run(host);

        var first = host.Starts[0];
        (first.SecondsDown, first.PreviousExit, first.FastDeaths).ShouldBe((0, null, 0));
        NodeWatchdog.Encode(first).ShouldBeNull("a first start tells the node nothing");
    }

    [Fact]
    public async Task AFirstStartAsksTheSocketOnceAndARestartAsksNothingPastTheGrace()
    {
        var host = Host();
        // Nobody answers ever; the first node dies once, its successor never comes, and the second node runs until the owner ends.
        host.Exits.Enqueue(new WatchdogExit(1));

        await Run(host);

        host.AnswerCallsAtStarts.Count.ShouldBe(2);
        host.AnswerCallsAtStarts[0].ShouldBe(1, "the ask that found no node is the only one before the first start");
        var graceAsks = (int)(NodeWatchdog.Grace / NodeWatchdog.GraceStep) + 1;
        (host.AnswerCallsAtStarts[1] - host.AnswerCallsAtStarts[0]).ShouldBe(graceAsks, "the grace's own asks, then the start, with no second ask in between");
    }

    [Fact]
    public async Task ANodeAPersonStartedDuringTheRetryDelayIsFollowedAndNoSecondIsStarted()
    {
        var host = Host();
        host.StartResults = [null];
        // Nobody answers until the retry delay after the failed start has been waited; then a node does (pid 55).
        host.Answering = () => _time.Delays.Contains(NodeWatchdog.RetryAfterFailedStart) ? 55 : null;

        await Run(host);

        host.Starts.Count.ShouldBe(1, "the retry asks the socket again after its wait and follows pid 55");
        host.Waited.ShouldBe([55]);
        host.Said.ShouldContain(l => l.Contains("a node answers as pid 55"));
    }

    [Fact]
    public async Task AnExitCodeThatWouldBeRefusedAgainEndsTheWatchdogWithThatCode()
    {
        var host = Host();
        host.Answering = () => host.AnswerCalls == 1 ? 10 : null;
        host.Exits.Enqueue(new WatchdogExit(NodeExitCodes.StoreTooNew));

        (await Run(host)).ShouldBe(NodeExitCodes.StoreTooNew);

        host.Starts.ShouldBeEmpty();
        _time.Delays.ShouldBeEmpty("no grace is waited for a node that must not be restarted");
    }

    [Fact]
    public async Task ANodeAPersonStartedDuringTheBackoffIsFollowedAndNoSecondIsStarted()
    {
        var host = Host();
        // Nobody answers until the back-off has been waited; then a node does (pid 77), and it later exits for good.
        host.Answering = () => _time.Delays.Contains(NodeWatchdog.Backoff) ? 77 : null;
        for (var i = 0; i < 3; i++)
        {
            host.Exits.Enqueue(new WatchdogExit(1));
        }
        host.Exits.Enqueue(new WatchdogExit(NodeExitCodes.StoreTooNew));

        await Run(host);

        host.Starts.Count.ShouldBe(3, "the fourth start never happens: pid 77 answered after the back-off");
        host.Waited.ShouldContain(77);
        host.Said.ShouldContain(l => l.Contains("a node answers as pid 77"));
    }

    [Fact]
    public async Task ARefusedStartIsFollowedByAsksAndTheHolderIsWaitedOnAndReplacedWhenItDies()
    {
        var host = Host();
        // Nobody answers at first, so pid 100 is started and refused; the holder (pid 55) answers on the third ask after that, dies with 9,
        // and nobody answers again.
        var holderGone = false;
        host.Answering = () => !holderGone && host.AnswerCalls >= 4 ? 55 : null;
        host.Exits.Enqueue(new WatchdogExit(NodeExitCodes.AlreadyRunning));
        host.Exits.Enqueue(new WatchdogExit(9));
        var watched = new ExitSeenHost(host, pid => holderGone |= pid == 55);

        await Run(watched);

        host.Waited.ShouldBe([100, 55, 101]);
        host.Said.ShouldContain(l => l.Contains("another node holds the socket"));
        var restart = host.Starts[1];
        (restart.SecondsDown, restart.PreviousExit, restart.FastDeaths).ShouldBe(((int)NodeWatchdog.Grace.TotalSeconds, 9, 1), "counted from the holder's death; the refusal is no death");
    }

    [Fact]
    public async Task AHolderThatNeverAnswersIsAskedAndAStartTriedAgainOnATimerWithNoFastDeathCounted()
    {
        var host = Host();
        // A death before the refusals: its code must not be handed on once another node held the socket.
        host.Exits.Enqueue(new WatchdogExit(137));
        for (var i = 0; i < 3; i++)
        {
            host.Exits.Enqueue(new WatchdogExit(NodeExitCodes.AlreadyRunning));
        }

        (await Run(host)).ShouldBe(NodeExitCodes.Stopped);

        host.Starts.Count.ShouldBe(5);
        host.Starts.Skip(2).ShouldAllBe(s => s.PreviousExit == null && s.FastDeaths == 1, "only the one real death is counted");
        var sinceRefusal = (int)(NodeWatchdog.Grace + NodeWatchdog.RetryAfterFailedStart).TotalSeconds;
        host.Starts.Skip(2).ShouldAllBe(s => s.SecondsDown == sinceRefusal, "counted from the last refusal");
        var asks = (int)(NodeWatchdog.Grace / NodeWatchdog.GraceStep) + 2;
        (host.AnswerCallsAtStarts[4] - host.AnswerCallsAtStarts[3]).ShouldBe(asks, "the grace's asks, and one after the retry delay");
        _time.Delays.Count(d => d == NodeWatchdog.RetryAfterFailedStart).ShouldBe(3);
        _time.Delays.ShouldNotContain(NodeWatchdog.Backoff);
    }

    [Fact]
    public async Task AnAskCancelledByItsOwnTimeLimitIsNoAnswerAndEndsNothing()
    {
        var host = Host();
        // Every ask is cancelled by a limit that is not the watchdog's stop: the first one, and those of a grace.
        host.Answering = () => throw new TaskCanceledException("the socket ask's own time limit");
        host.Exits.Enqueue(new WatchdogExit(NodeExitCodes.AlreadyRunning));

        (await Run(host)).ShouldBe(NodeExitCodes.Stopped);

        host.Starts.Count.ShouldBe(2);
        host.Waited.ShouldBe([100, 101]);
    }

    [Fact]
    public async Task AStopDuringTheFirstAskEndsTheWatchdogQuietly()
    {
        var host = Host();
        host.Answering = () =>
        {
            _stop.Cancel();
            throw new OperationCanceledException(_stop.Token);
        };

        (await Run(host)).ShouldBe(NodeExitCodes.Stopped);

        host.Starts.ShouldBeEmpty();
    }

    // An ask that nothing ever answers, on the real host's own budget.
    private sealed class MuteHost() : RealWatchdogHost("none", [], "none.sock", "none", () => true)
    {
        protected override async Task<int?> AskNodeAsync(CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 1;
        }
    }

    [Fact]
    public async Task AnAskNothingAnswersIsNoAnswerOnceItsBudgetIsOver()
    {
        var time = new TimerTime(T0);
        var host = new MuteHost { Time = time };

        var answer = host.AnsweringPidAsync(TestContext.Current.CancellationToken);
        answer.IsCompleted.ShouldBeFalse();
        time.Advance(host.AskBudget);

        (await answer).ShouldBeNull();
    }

    [Fact]
    public void TheWatchdogStartsItselfAgainOnceWithItsOwnArgumentsAndTheNewOneGoesOn()
    {
        var starts = new List<(string Program, string[] Args, string? Told)>();
        int? Start(string program, IReadOnlyList<string> args)
        {
            starts.Add((program, [.. args], Environment.GetEnvironmentVariable(WatchdogCut.Variable)));
            return 42;
        }
        string[] line = ["pilot-node.dll", Autostart.WatchdogArgument, "--", "--lan"];
        var self = Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture);

        WatchdogCut.StartAgain("pilot-node.exe", line, 7, Start).ShouldBe(42);

        var (program, args, told) = starts.ShouldHaveSingleItem();
        program.ShouldBe("pilot-node.exe");
        args.ShouldBe([Autostart.WatchdogArgument, "--", "--lan"]);
        told.ShouldBe(self);
        Environment.GetEnvironmentVariable(WatchdogCut.Variable).ShouldBeNull("nothing else this one starts inherits it");

        // The new one: told by its own parent, so it goes on, and the node it starts does not inherit the word.
        Environment.SetEnvironmentVariable(WatchdogCut.Variable, self);
        WatchdogCut.StartAgain("pilot-node.exe", line, Environment.ProcessId, Start).ShouldBeNull();
        Environment.GetEnvironmentVariable(WatchdogCut.Variable).ShouldBeNull();
        starts.Count.ShouldBe(1);
    }

    [Fact]
    public void AStartAgainThatDoesNotWorkOrAWordFromAnotherLeavesTheWatchdogAsItIsOrCutsAgain()
    {
        string[] line = ["pilot-node.dll", Autostart.WatchdogArgument];
        WatchdogCut.StartAgain("pilot-node.exe", line, 7, (_, _) => null).ShouldBeNull();

        Environment.SetEnvironmentVariable(WatchdogCut.Variable, "999");
        WatchdogCut.StartAgain("pilot-node.exe", line, 7, (_, _) => 42).ShouldBe(42, "a word left over from another is not this one's");

        // Nobody can say whose the word is: one cut at most, never a chain of watchdogs of which none watches.
        WatchdogCut.StartAgain("pilot-node.exe", line, null, (_, _) => 42).ShouldBe(42);
        Environment.SetEnvironmentVariable(WatchdogCut.Variable, "999");
        WatchdogCut.StartAgain("pilot-node.exe", line, null, (_, _) => 42).ShouldBeNull();

        string[]? underDotnet = null;
        WatchdogCut.StartAgain("dotnet.exe", line, 7, (_, args) => { underDotnet = [.. args]; return 42; });
        underDotnet.ShouldBe(line, "the dotnet host needs the dll");
    }

    // Slow and Integration: it proves the real socket ask ends with its token, so it binds a socket and waits out a short budget on the wall clock.
    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Category", "Slow")]
    public async Task ASocketThatAcceptsAndNeverAnswersIsNoAnswerWithinTheAsksBudget()
    {
        var data = Directory.CreateTempSubdirectory("p2x-wd-").FullName;
        try
        {
            var path = Path.Combine(data, "mute.sock");
            // The backlog takes the connections; nothing ever accepts or answers them.
            using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            listener.Bind(new UnixDomainSocketEndPoint(path));
            listener.Listen(8);
            var host = new RealWatchdogHost("none", [], path, data, () => true) { AskBudget = TimeSpan.FromMilliseconds(200) };

            var answer = await host.AnsweringPidAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(4), TestContext.Current.CancellationToken);

            answer.ShouldBeNull();
        }
        finally
        {
            Directory.Delete(data, recursive: true);
        }
    }

    // Wraps the fake: says which process's wait ended.
    private sealed class ExitSeenHost(FakeHost inner, Action<int> ended) : IWatchdogHost
    {
        public Task<int?> AnsweringPidAsync(CancellationToken cancellationToken) => inner.AnsweringPidAsync(cancellationToken);

        public async Task<WatchdogExit?> WaitForExitAsync(int pid, TimeSpan max, CancellationToken cancellationToken)
        {
            var exit = await inner.WaitForExitAsync(pid, max, cancellationToken);
            ended(pid);
            return exit;
        }

        public int? StartNode(WatchdogStart how) => inner.StartNode(how);

        public bool StillWanted() => inner.StillWanted();

        public void Say(string line) => inner.Say(line);
    }

    [Fact]
    public async Task RepeatedFastDeathsWaitTheBackoffBeforeTheStartAndTellTheNode()
    {
        var host = Host();
        // Nobody answers; each started node dies at once.
        for (var i = 0; i < 3; i++)
        {
            host.Exits.Enqueue(new WatchdogExit(1));
        }

        await Run(host);

        host.Starts.Select(s => s.FastDeaths).ShouldBe([0, 1, 2, 3]);
        _time.Delays.Count(d => d == NodeWatchdog.Backoff).ShouldBe(1, "only the start after the third death waits the back-off");
        host.Said.ShouldContain(l => l.Contains("died within") && l.Contains("waiting 5 min"));
    }

    [Fact]
    public async Task DeathsFarApartAreNotFastAndNeverBackOff()
    {
        var host = Host();
        host.Exits.Enqueue(new WatchdogExit(1));
        host.Exits.Enqueue(new WatchdogExit(1));
        host.Exits.Enqueue(new WatchdogExit(1));
        // Each node runs for ten minutes before it dies: the clock moves while the wait is on.
        host.Answering = () => null;
        var waits = 0;
        var slow = new SlowHost(host, _time, () => ++waits);

        await new NodeWatchdog(slow, _time).RunAsync(_stop.Token);

        host.Starts.Select(s => s.FastDeaths).ShouldBe([0, 1, 1, 1]);
        _time.Delays.ShouldNotContain(NodeWatchdog.Backoff);
    }

    // Wraps the fake: a node that ran ten minutes before it ended.
    private sealed class SlowHost(FakeHost inner, FakeTime time, Func<int> count) : IWatchdogHost
    {
        public Task<int?> AnsweringPidAsync(CancellationToken cancellationToken) => inner.AnsweringPidAsync(cancellationToken);

        public Task<WatchdogExit?> WaitForExitAsync(int pid, TimeSpan max, CancellationToken cancellationToken)
        {
            count();
            time.Now += TimeSpan.FromMinutes(10);
            return inner.WaitForExitAsync(pid, max, cancellationToken);
        }

        public int? StartNode(WatchdogStart how) => inner.StartNode(how);

        public bool StillWanted() => inner.StillWanted();

        public void Say(string line) => inner.Say(line);
    }

    [Fact]
    public async Task AStartThatDidNotHappenIsTriedAgainAfterAWaitAndCountsAsADeath()
    {
        var host = Host();
        host.StartResults = [null, 200];

        await Run(host);

        host.Starts.Count.ShouldBe(2);
        host.Waited.ShouldBe([200]);
        _time.Delays.ShouldContain(NodeWatchdog.RetryAfterFailedStart);
        host.Starts[1].FastDeaths.ShouldBe(1);
    }

    [Fact]
    public async Task WhenTheLogonEntryIsGoneBeforeAStartNothingIsStartedAndTheWatchdogEnds()
    {
        var host = Host();
        host.Wanted = false;

        (await Run(host)).ShouldBe(NodeExitCodes.Stopped);

        host.Starts.ShouldBeEmpty();
        host.Waited.ShouldBeEmpty();
    }

    [Fact]
    public async Task WhenTheEntryIsRemovedWhileTheNodeRunsTheTimerWakeNoticesAndTheWatchdogEnds()
    {
        var host = Host();
        host.Answering = () => 10;
        var wakes = 0;
        // Each wait on the node times out (null) once; the entry goes after the first wake.
        var timed = new TimedOutHost(host, () =>
        {
            if (++wakes == 2)
            {
                host.Wanted = false;
            }
        });

        (await new NodeWatchdog(timed, _time).RunAsync(_stop.Token)).ShouldBe(NodeExitCodes.Stopped);

        wakes.ShouldBe(2);
        host.Starts.ShouldBeEmpty();
        host.Said.ShouldContain(l => l.Contains("logon entry is gone"));
    }

    private sealed class TimedOutHost(FakeHost inner, Action onWait) : IWatchdogHost
    {
        public Task<int?> AnsweringPidAsync(CancellationToken cancellationToken) => inner.AnsweringPidAsync(cancellationToken);

        public Task<WatchdogExit?> WaitForExitAsync(int pid, TimeSpan max, CancellationToken cancellationToken)
        {
            max.ShouldBe(NodeWatchdog.EntryCheck, "every wait on the node has a deadline");
            onWait();
            return Task.FromResult<WatchdogExit?>(null);
        }

        public int? StartNode(WatchdogStart how) => inner.StartNode(how);

        public bool StillWanted() => inner.StillWanted();

        public void Say(string line) => inner.Say(line);
    }

    [Fact]
    public void WhatTheWatchdogTellsTheNodeReadsBackAndIsSaidInTheRunRecordsWords()
    {
        var how = new WatchdogStart(31, 137, 2);

        var back = NodeWatchdog.Decode(NodeWatchdog.Encode(how)).ShouldNotBeNull();

        back.ShouldBe(how);
        NodeWatchdog.Said(back).ShouldNotBeNull().ShouldStartWith("restarted by the watchdog after 31 s");
        NodeWatchdog.Decode(null).ShouldBeNull();
        NodeWatchdog.Decode("junk").ShouldBeNull();
        NodeWatchdog.Said(null).ShouldBeNull();
    }

    [Fact]
    public void ANodeStartedAfterFastDeathsRaisesOneCardNamingThem()
    {
        var data = Directory.CreateTempSubdirectory("p2x-wd-").FullName;
        try
        {
            var record = new NodeExitRecord(data, _time) { WatchdogValue = () => "down=30;exit=1;fast=3" };
            record.Begin(new NodeRunFacts(100, T0, "2.1.1", "pid 7 pilot-node", "restarted by the watchdog after 30 s", null), null);
            var state = new NodeState(new InMemoryJournal(), _time);

            record.RaiseCards(state, _ => { });

            var card = state.Cards(openOnly: true).ShouldHaveSingleItem();
            card.Kind.ShouldBe(NodeLifecycleLog.RestartLoopKind);
            card.Bin.ShouldBe(CardBin.ForYou);
            card.Detail.ShouldNotBeNull().ShouldContain("3 nodes died within 5 min");
        }
        finally
        {
            Directory.Delete(data, recursive: true);
        }
    }

    [Fact]
    public void ARestartAfterOneDeathRaisesNoLoopCard()
    {
        var data = Directory.CreateTempSubdirectory("p2x-wd-").FullName;
        try
        {
            var record = new NodeExitRecord(data, _time) { WatchdogValue = () => "down=30;exit=1;fast=1" };
            record.Begin(new NodeRunFacts(100, T0, "2.1.1", null, "x", null), null);
            var state = new NodeState(new InMemoryJournal(), _time);

            record.RaiseCards(state, _ => { });

            state.Cards().ShouldBeEmpty();
        }
        finally
        {
            Directory.Delete(data, recursive: true);
        }
    }

    [Fact]
    public void TheCrashDumpCheckIsDoneOnceWerHasADumpTypeAndAFolder()
    {
        var setup = new NodeSetup(new NodeOptions("sock", @"C:\data"), @"C:\bin\pilot-node.exe", @"C:\claude") { CrashDumpSetting = () => (1, @"C:\data\crash-dumps") };

        var check = setup.CrashDumpsCheck();

        check.Ok.ShouldBeTrue();
        check.Line.ShouldContain(@"C:\data\crash-dumps");
    }

    /// <summary>
    /// The real watchdog on a sleeping stand-in (pwsh Start-Sleep, never a spinning one): kill it, and a new stand-in is started within a minute.
    /// Out of the default run (Integration and Slow); it ends every process it started.
    /// </summary>
    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Category", "Slow")]
    public async Task KillingTheSleepingStandInStartsANewOneWithinAMinute()
    {
        var data = Directory.CreateTempSubdirectory("p2x-wd-").FullName;
        var started = new System.Collections.Concurrent.ConcurrentQueue<(int Pid, DateTimeOffset KnownBy, Process? Held)>();
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var host = new StandInHost("pwsh", ["-NoProfile", "-NonInteractive", "-Command", "Start-Sleep -Seconds 300"], data, started, firstStarted, second);
        try
        {
            var watchdog = new NodeWatchdog(host, TimeProvider.System).RunAsync(cts.Token);
            await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(30), cts.Token); // budget: a pwsh stand-in starts in about a second
            var clock = Stopwatch.StartNew();
            var (_, firstKnown, firstHeld) = started.First();
            var first = firstHeld.ShouldNotBeNull("the first stand-in was opened when it started");
            TestProcesses.KillTree(first, firstKnown).ShouldBeTrue();
            await ExitWait.ForAsync(first, "the first stand-in node", cts.Token);

            await second.Task.WaitAsync(TimeSpan.FromSeconds(60), cts.Token); // budget: the done-when is a new node within a minute, and the real grace is 30 s

            clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(60)); // budget: the same minute, asserted
            started.Count.ShouldBe(2);
            cts.Cancel();
            await watchdog;
        }
        finally
        {
            // The host set it in this process's environment for the node it starts; nothing else in the test host may inherit it.
            Environment.SetEnvironmentVariable(NodeWatchdog.Variable, null);
            foreach (var (pid, known, held) in started)
            {
                // The handle opened in StartNode keeps the pid from being handed on while it is held (#1990); with none, only a process that is still the one learned.
                if (held is null)
                {
                    TestProcesses.KillTree(pid, known);
                }
                else
                {
                    TestProcesses.KillTree(held, known);
                    held.Dispose();
                }
            }
            Directory.Delete(data, recursive: true);
        }
    }

    private sealed class StandInHost(string path, IReadOnlyList<string> args, string data, System.Collections.Concurrent.ConcurrentQueue<(int Pid, DateTimeOffset KnownBy, Process? Held)> started, TaskCompletionSource firstStarted, TaskCompletionSource second)
        : RealWatchdogHost(path, args, Path.Combine(data, "none.sock"), data, () => true)
    {
        // No node socket in the stand-in's world: nothing ever answers, so the grace runs out and the node is started again.
        public override Task<int?> AnsweringPidAsync(CancellationToken cancellationToken) => Task.FromResult<int?>(null);

        public override int? StartNode(WatchdogStart how)
        {
            var pid = base.StartNode(how);
            if (pid is { } p)
            {
                // Opened at once: a held handle keeps the pid from being reused, so no later kill can reach another process's.
                started.Enqueue((p, DateTimeOffset.UtcNow, TestProcesses.Hold(p)));
                if (started.Count == 1)
                {
                    firstStarted.TrySetResult();
                }
                if (started.Count == 2)
                {
                    second.TrySetResult();
                }
            }
            return pid;
        }
    }
}
