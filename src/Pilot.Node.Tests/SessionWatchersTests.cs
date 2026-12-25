using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Sessions;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>A session's stop ends the background shells under its process (#870), never one whose pid was reused and never a person's interactive session's.</summary>
public sealed class SessionWatchersTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset T0 = new(2026, 11, 11, 8, 0, 0, TimeSpan.Zero);

    /// <summary>A table that lives in memory and records its kills, which remove the process.</summary>
    private sealed class Table : IProcessTable
    {
        public readonly List<ProcessEntry> Entries = [];
        public readonly Dictionary<int, DateTimeOffset> Starts = [];
        public readonly Dictionary<int, string> Lines = [];
        public readonly List<int> Killed = [];

        /// <summary>A process with no <paramref name="commandLine"/> is one whose command line cannot be read.</summary>
        public Table Add(int pid, int parent, string name, DateTimeOffset start, string? commandLine = null)
        {
            Entries.Add(new ProcessEntry(pid, parent, name));
            Starts[pid] = start;
            if (commandLine is not null)
            {
                Lines[pid] = commandLine;
            }
            return this;
        }

        public ProcessDetail? DetailsOf(int pid) => Lines.TryGetValue(pid, out var line) ? new ProcessDetail(line, null) : null;

        public IReadOnlyList<ProcessEntry> Snapshot() => [.. Entries];
        public DateTimeOffset? StartOf(int pid) => Starts.TryGetValue(pid, out var s) ? s : null;

        public void Kill(int pid)
        {
            Killed.Add(pid);
            Entries.RemoveAll(e => e.Pid == pid);
            Starts.Remove(pid);
            Lines.Remove(pid);
        }
    }

    private readonly TempProfile _profile = new TempProfile();
    private readonly FakeClaudeAgents _agents = new FakeClaudeAgents();
    private readonly NodeState _state = new NodeState(new InMemoryJournal(), TimeProvider.System);
    private readonly SynchronizedLog _log = new SynchronizedLog();
    private readonly Table _table = new Table();
    private readonly SessionTracker _tracker;
    private readonly FakeSessionDelivery _delivery;
    private readonly SessionMessenger _messenger;

    public SessionWatchersTests()
    {
        _tracker = new SessionTracker(_state, _agents, _profile.Options(), () => false, TimeProvider.System, NullLogger<SessionTracker>.Instance);
        _delivery = new FakeSessionDelivery(_agents);
        _messenger = new SessionMessenger(_state, _tracker, _delivery, _log) { Watchers = new SessionWatchers(_table) };
    }

    public void Dispose() => _profile.Dispose();

    private static CommandRequest Stop(string id) => new() { Verb = Verbs.Stop, Target = Verbs.SessionTarget(id), Who = "cli" };

    [Fact]
    public void CaptureReadsEveryDescendantAndNothingElse()
    {
        _table.Add(1, 0, "claude", T0, "claude").Add(2, 1, "pwsh", T0).Add(3, 2, "sleep", T0).Add(9, 0, "other", T0);

        var captured = new SessionWatchers(_table).Capture(1);

        captured.Select(w => w.Pid).ShouldBe([2, 3]);
    }

    [Fact]
    public void ASurvivorIsEndedAndAGoneOneIsNot()
    {
        _table.Add(1, 0, "claude", T0, "claude").Add(2, 1, "pwsh", T0).Add(3, 1, "sh", T0);
        var watchers = new SessionWatchers(_table);
        var captured = watchers.Capture(1);
        _table.Kill(3);
        _table.Killed.Clear();

        var ended = watchers.EndSurvivors(captured);

        ended.Select(w => w.Pid).ShouldBe([2]);
        _table.Killed.ShouldBe([2]);
    }

    [Fact]
    public void AReusedPidIsSpared()
    {
        _table.Add(1, 0, "claude", T0, "claude").Add(2, 1, "pwsh", T0);
        var watchers = new SessionWatchers(_table);
        var captured = watchers.Capture(1);
        _table.Kill(2);
        _table.Killed.Clear();
        _table.Add(2, 77, "notepad", T0.AddMinutes(5));

        watchers.EndSurvivors(captured).ShouldBeEmpty();

        _table.Killed.ShouldBeEmpty();
    }

    [Fact]
    public void ABrokenTableEndsNothingAndThrowsNothing()
    {
        var watchers = new SessionWatchers(new FakeProcessTable { Broken = true });

        watchers.Capture(1).ShouldBeEmpty();
        watchers.EndSurvivors([new SessionWatcher(2, "sh", T0)]).ShouldBeEmpty();
    }

    private int[] CapturedUnder(int pid) => [.. new SessionWatchers(_table).Capture(pid).Select(w => w.Pid).Order()];

    [Fact]
    public void AProcessStartedBeforeTheRootIsNotItsChildAndNothingBelowItIsTaken()
    {
        _table.Add(1, 0, "claude", T0, "claude").Add(2, 1, "old", T0.AddDays(-1)).Add(3, 2, "later", T0.AddHours(1)).Add(4, 1, "pwsh", T0.AddSeconds(1));

        CapturedUnder(1).ShouldBe([4]);
    }

    [Fact]
    public void AProcessStartedBeforeItsParentOneLevelDownIsNotTaken()
    {
        _table.Add(1, 0, "claude", T0, "claude").Add(2, 1, "pwsh", T0.AddMinutes(2)).Add(3, 2, "old", T0.AddMinutes(1)).Add(4, 3, "later", T0.AddMinutes(3));

        CapturedUnder(1).ShouldBe([2]);
    }

    [Fact]
    public void AChildStartedAfterItsParentOrAtTheSameInstantIsTaken()
    {
        _table.Add(1, 0, "claude", T0, "claude").Add(2, 1, "pwsh", T0).Add(3, 2, "sleep", T0.AddSeconds(1));

        CapturedUnder(1).ShouldBe([2, 3]);
    }

    [Fact]
    public void AProcessStartedOneTickBeforeItsParentIsNotTaken()
    {
        _table.Add(1, 0, "claude", T0, "claude").Add(2, 1, "old", T0.AddTicks(-1));

        CapturedUnder(1).ShouldBeEmpty();
    }

    [Fact]
    public void AChildWhoseStartCannotBeReadIsNotTakenAndNothingBelowItIs()
    {
        _table.Add(1, 0, "claude", T0, "claude").Add(2, 1, "gone", T0).Add(3, 2, "later", T0.AddSeconds(1)).Add(4, 1, "pwsh", T0);
        _table.Starts.Remove(2);

        CapturedUnder(1).ShouldBe([4]);
    }

    [Fact]
    public void ARootWhoseStartCannotBeReadCapturesNothing()
    {
        _table.Add(1, 0, "claude", T0, "claude").Add(2, 1, "pwsh", T0);
        _table.Starts.Remove(1);

        CapturedUnder(1).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("claude.exe daemon run")]
    [InlineData("claude.exe --bg-pty-host pipe")]
    public void ARootThatIsADaemonOrAHostCapturesNothing(string commandLine)
    {
        _table.Add(1, 0, "claude", T0, commandLine).Add(2, 1, "pwsh", T0);

        CapturedUnder(1).ShouldBeEmpty();
    }

    [Fact]
    public void ADaemonBelowTheSessionIsSparedWithEverythingUnderIt()
    {
        _table.Add(1, 0, "claude", T0, "claude")
            .Add(2, 1, "claude.exe", T0.AddMinutes(1), "\"C:\\Program Files\\claude.exe\" daemon run --origin x")
            .Add(3, 2, "claude.exe", T0.AddMinutes(2), "claude.exe --bg-pty-host pipe")
            .Add(4, 3, "claude.exe", T0.AddMinutes(3), "claude.exe --session-id abc")
            .Add(5, 4, "pwsh", T0.AddMinutes(4), "pwsh")
            .Add(6, 1, "pwsh", T0.AddMinutes(1), "pwsh");

        CapturedUnder(1).ShouldBe([6]);
    }

    [Theory]
    [InlineData("claude.exe", "claude.exe --bg-pty-host pipe")]
    [InlineData("2.1.0", "/home/x/.local/share/claude/versions/2.1.0 daemon run")]
    public void ALoneHostOrDaemonIsSparedWhateverItsProgramIsCalled(string name, string commandLine)
    {
        _table.Add(1, 0, "claude", T0, "claude").Add(2, 1, name, T0, commandLine).Add(3, 2, "sh", T0);

        CapturedUnder(1).ShouldBeEmpty();
    }

    [Fact]
    public void EndSurvivorsSparesADaemonHandedToIt()
    {
        _table.Add(2, 1, "claude.exe", T0, "claude.exe daemon run");

        new SessionWatchers(_table).EndSurvivors([new SessionWatcher(2, "claude.exe", T0)]).ShouldBeEmpty();

        _table.Killed.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("claude.exe --ant-search-server")]
    [InlineData("claude.exe -p \"why did claude daemon run stop\"")]
    [InlineData("claude.exe -p \"daemon run\"")]
    [InlineData("claude.exe --append-system-prompt \"never --bg-pty-host\"")]
    public void AClaudeThatOnlyMentionsTheWordsIsStillTaken(string commandLine)
    {
        _table.Add(1, 0, "claude", T0, "claude").Add(2, 1, "claude.exe", T0, commandLine);

        CapturedUnder(1).ShouldBe([2]);
    }

    [Fact]
    public void AClaudeWhoseCommandLineCannotBeReadIsSparedAndAnyOtherProgramIsNot()
    {
        _table.Add(1, 0, "claude", T0, "claude").Add(2, 1, "claude.exe", T0).Add(3, 2, "sh", T0).Add(4, 1, "sh", T0);

        CapturedUnder(1).ShouldBe([4]);
    }

    /// <summary>DE1, 2026-12-25 (#2144): the session got the pid an ended process had left on the daemon, started a day before it.</summary>
    [Fact]
    public async Task AStopDoesNotEndTheDaemonThatStillCarriesTheSessionsPidAsItsParent()
    {
        var daemonStart = T0.AddDays(-1);
        _table.Add(1, 0, "claude", T0, "claude")
            .Add(20, 1, "claude.exe", daemonStart, "claude.exe daemon run")
            .Add(21, 20, "claude.exe", daemonStart.AddMinutes(1), "claude.exe --bg-pty-host pipe")
            .Add(22, 21, "claude.exe", daemonStart.AddMinutes(2), "claude.exe --session-id other")
            .Add(23, 20, "conhost.exe", daemonStart.AddMinutes(1))
            .Add(30, 1, "rg", T0.AddMinutes(1), "rg x");
        await StartBackgroundAsync();
        var id = _state.Sessions().Single().Id;

        (await _messenger.StopAsync(Stop(id), Ct)).Ok.ShouldBeTrue();

        _table.Killed.ShouldBe([30]);
        _log.ToString().ShouldContain("watchers: ended 1 of pil5-end: rg 30");
    }

    private async Task StartBackgroundAsync(bool interactive = false)
    {
        _agents.Json = AgentRows.List(interactive
            ? AgentRows.Interactive(AgentRows.SessionA, 1, "mine")
            : AgentRows.Background(AgentRows.SessionA, "pil5-end", "working", pid: 1, status: "busy"));
        await _tracker.PollAsync(Ct);
    }

    [Fact]
    public async Task StoppingABackgroundSessionEndsItsWatchersAndLogsThem()
    {
        _table.Add(1, 0, "claude", T0, "claude").Add(2, 1, "pwsh", T0).Add(3, 2, "sleep", T0);
        await StartBackgroundAsync();
        var id = _state.Sessions().Single().Id;

        (await _messenger.StopAsync(Stop(id), Ct)).Ok.ShouldBeTrue();

        _table.Killed.ShouldBe([2, 3]);
        _log.ToString().ShouldContain("watchers: ended 2 of pil5-end: pwsh 2, sleep 3");
    }

    [Fact]
    public async Task AResumeThatReplacesAnIdleBackgroundSessionEndsItsWatchersAndLogsThem()
    {
        _table.Add(1, 0, "claude", T0, "claude").Add(2, 1, "pwsh", T0).Add(3, 2, "sleep", T0);
        var cwd = _profile.Folder.Replace("\\", "\\\\", StringComparison.Ordinal);
        _agents.Json = AgentRows.List(AgentRows.Background(AgentRows.SessionA, "pil5-end", "done", pid: 1, status: "idle", cwd: cwd));
        await _tracker.PollAsync(Ct);
        var id = _state.Sessions().Single().Id;

        var said = await _messenger.SayAsync(new CommandRequest { Verb = Verbs.Say, Target = Verbs.SessionTarget(id), Args = ["go on"], Who = "tests" }, Ct);

        said.Ok.ShouldBeTrue(said.Error);
        _table.Killed.ShouldBe([2, 3]);
        _log.ToString().ShouldContain("watchers: ended 2 of pil5-end: pwsh 2, sleep 3");
    }

    [Fact]
    public async Task AStopWithNothingUnderTheSessionEndsNothingAndLogsNoWatchersLine()
    {
        _table.Add(1, 0, "claude", T0, "claude");
        await StartBackgroundAsync();
        var id = _state.Sessions().Single().Id;

        (await _messenger.StopAsync(Stop(id), Ct)).Ok.ShouldBeTrue();

        _table.Killed.ShouldBeEmpty();
        _log.ToString().ShouldNotContain("watchers:");
    }

    [Fact]
    public async Task AnInteractiveSessionIsRefusedAndItsProcessesAreNotTouched()
    {
        _table.Add(1, 0, "claude", T0, "claude").Add(2, 1, "pwsh", T0);
        await StartBackgroundAsync(interactive: true);
        var id = _state.Sessions().Single().Id;

        (await _messenger.StopAsync(Stop(id), Ct)).Ok.ShouldBeFalse();

        _table.Killed.ShouldBeEmpty();
    }

    /// <summary>The real thing, with no fake: a parent shell starts a child that loops with its own deadline, the parent is killed as a stop does, and the child goes with <see cref="SessionWatchers"/>.</summary>
    [Fact]
    [Trait("Category", "Slow")]
    public async Task ARealChildLoopOfAStoppedParentEndsWithIt()
    {
        // Slow because it starts a real shell and a real child, and waits for the child's exit.
        var windows = OperatingSystem.IsWindows();
        var parentInfo = windows
            ? new ProcessStartInfo("pwsh", ["-NoProfile", "-Command", "$c = Start-Process pwsh -ArgumentList '-NoProfile','-Command','for ($i = 0; $i -lt 60; $i++) { Start-Sleep 1 }' -PassThru -NoNewWindow; $c.Id; Start-Sleep 60"])
            : new ProcessStartInfo("sh", ["-c", "sh -c 'i=0; while [ $i -lt 60 ]; do sleep 1; i=$((i+1)); done' & echo $!; wait"]);
        parentInfo.RedirectStandardOutput = true;
        parentInfo.UseShellExecute = false;
        parentInfo.CreateNoWindow = true;

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));
        using var parent = Process.Start(parentInfo).ShouldNotBeNull();
        var childPid = int.Parse((await parent.StandardOutput.ReadLineAsync(deadline.Token)).ShouldNotBeNull().Trim());
        using var child = Process.GetProcessById(childPid);
        try
        {
            var watchers = new SessionWatchers(OsProcessTable.Instance);
            var captured = watchers.Capture(parent.Id);
            captured.ShouldContain(w => w.Pid == childPid);

            parent.Kill();
            await ExitWait.ForAsync(parent, "the parent process", deadline.Token);
            watchers.EndSurvivors(captured).ShouldContain(w => w.Pid == childPid);

            await ExitWait.ForAsync(child, "the child process", deadline.Token);
            child.HasExited.ShouldBeTrue();
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill();
            }
        }
    }
}
