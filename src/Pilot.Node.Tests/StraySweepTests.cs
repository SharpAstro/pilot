using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The stray sweep (pilot #909) over an in-memory node state, a fake process table and a fake clock: no real process is read or ended, and
/// nothing waits.
/// </summary>
public sealed class StraySweepTests
{
    private static readonly DateTimeOffset Began = new(2026, 11, 9, 8, 0, 0, TimeSpan.Zero);
    private const string Plane = @"C:\repos\pilot\.claude\worktrees\pil909";

    private sealed class FakeTable : IProcessTable
    {
        public List<ProcessEntry> Entries { get; } = [];
        public Dictionary<int, DateTimeOffset> Starts { get; } = [];
        public Dictionary<int, TimeSpan> Cpu { get; } = [];
        public Dictionary<int, ProcessDetail> Details { get; } = [];
        public List<int> Killed { get; } = [];

        public void Add(int pid, int parent, string name, DateTimeOffset start, TimeSpan? cpu = null, string? commandLine = null, string? folder = null)
        {
            Entries.Add(new ProcessEntry(pid, parent, name));
            Starts[pid] = start;
            if (cpu is { } used)
            {
                Cpu[pid] = used;
            }
            Details[pid] = new ProcessDetail(commandLine, folder);
        }

        public void Remove(int pid)
        {
            Entries.RemoveAll(e => e.Pid == pid);
            Starts.Remove(pid);
        }

        public IReadOnlyList<ProcessEntry> Snapshot() => [.. Entries];

        public DateTimeOffset? StartOf(int pid) => Starts.TryGetValue(pid, out var start) ? start : null;

        // A kill is recorded; the process stays, as one that would not die does.
        public void Kill(int pid) => Killed.Add(pid);

        public TimeSpan? CpuTimeOf(int pid) => Cpu.TryGetValue(pid, out var used) ? used : null;

        public ProcessDetail? DetailsOf(int pid) => Details.TryGetValue(pid, out var detail) ? detail : null;
    }

    // The node's own process in the made-up table, so the test host's real pid, which can be any number, plays no part.
    private const int NodePid = 5_000_000;

    private readonly FakeTable _table = new();
    private readonly ManualTime _time = new(Began.AddHours(3));
    private readonly NodeState _state;
    private readonly StraySweep _sweep;
    private readonly List<(string Id, int Pid)> _live = [];
    private readonly Dictionary<string, List<ProcessIdentity>> _known = [];

    public StraySweepTests()
    {
        _state = new NodeState(new InMemoryJournal(), _time);
        _table.Add(1, 0, "systemd", Began.AddDays(-1));
        _sweep = new StraySweep(_state, _table, _time)
        {
            Windows = true,
            SelfPid = NodePid,
            LivePids = () => [.. _live],
            KnownOf = id => _known.TryGetValue(id, out var known) ? known : [],
        };
    }

    private void Job(string id, int wrapper, DateTimeOffset started, TimeSpan timeout, DateTimeOffset? ended = null) => _state.PutJob(new JobRow
    {
        Id = id, Command = "dotnet test", Cwd = Plane, State = ended is null ? JobState.Running : JobState.Succeeded, LogPath = @"C:\data\" + id + ".log",
        Timeout = timeout, StartedAt = started, Pid = wrapper, ProcessStartedAt = started, EndedAt = ended,
    });

    private void Session(string id, string name, SessionState state, string? startReason, DateTimeOffset? ended = null, string cwd = Plane, string? subagent = null) => _state.PutSession(new SessionRow
    {
        Id = id, SessionId = id + "-0000-4000-8000-000000000000", Name = name, Kind = SessionKind.Background, Cwd = cwd,
        Role = SessionRole.Worker, ContextTokens = 0, ContextWindow = 200_000, State = state, SpendWeighted = 0, StartedAt = Began,
        StartReason = startReason, EndedAt = ended, EndReason = ended is null ? null : SessionEndReasons.Finished,
        Subagents = subagent is null ? null : [new SubagentRow { Id = subagent }],
    });

    // A job j7 that has run three hours of a ten-minute limit, with a test host below its wrapper that has used three hours of CPU.
    private void OverLimitJob()
    {
        Job("j7", 500, Began, TimeSpan.FromMinutes(10));
        _table.Add(500, 1, "pwsh.exe", Began);
        _table.Add(501, 500, "testhost.exe", Began.AddMinutes(1), cpu: TimeSpan.FromHours(3), commandLine: @"testhost.exe --port 5000 C:\repos\pilot\Pilot.Node.Tests.dll");
    }

    private CardRow[] Open(string kind) => [.. _state.Cards(openOnly: true).Where(c => c.Kind == kind)];

    [Fact]
    public void AJobThatSleptIsNotOverItsLimitForTheTimeTheMachineSlept()
    {
        // #1889: three hours in, a ten-minute limit, but the machine slept 2 h 55 m of them: the job is 5 minutes in, not over.
        _state.PutJob(new JobRow
        {
            Id = "j7", Command = "dotnet test", Cwd = Plane, State = JobState.Running, LogPath = @"C:\data\j7.log",
            Timeout = TimeSpan.FromMinutes(10), StartedAt = Began, Pid = 500, ProcessStartedAt = Began, SleptFor = TimeSpan.FromMinutes(175),
        });
        _table.Add(500, 1, "pwsh.exe", Began);
        _table.Add(501, 500, "testhost.exe", Began.AddMinutes(1), cpu: TimeSpan.FromHours(3), commandLine: @"testhost.exe --port 5000 C:\repos\pilot\Pilot.Node.Tests.dll");

        _sweep.SweepOnce();

        Open(StraySweep.Kind).ShouldBeEmpty();

        _state.PutJob(_state.Jobs().Single(j => j.Id == "j7") with { SleptFor = TimeSpan.Zero });
        _sweep.SweepOnce();
        Open(StraySweep.Kind).ShouldNotBeEmpty("without the slept time the same job is over its limit");
    }

    [Fact]
    public void ASweepThatRunsOnWakeBeforeTheSleepClockLookedCountsTheSleepFirst()
    {
        // #2158: the machine slept three hours of a job's ten-minute limit, and the sweep is the first to run after it.
        var clock = new SleepClock(_state, _time);
        _state.BeforeSleptRead = clock.Observe;
        var started = _time.GetUtcNow();
        Job("j7", 500, started, TimeSpan.FromMinutes(10));
        _table.Add(500, 1, "pwsh.exe", started);
        _table.Add(501, 500, "testhost.exe", started, cpu: TimeSpan.FromMinutes(1), commandLine: @"testhost.exe --port 5000 C:\repos\pilot\Pilot.Node.Tests.dll");
        clock.Observe();

        _time.Advance(TimeSpan.FromHours(3));
        _sweep.SweepOnce();

        Open(StraySweep.Kind).ShouldBeEmpty();
    }

    [Fact]
    public void TheCardsEndButtonEndsTheNamedStrayOnThePersonsWordAndNeverAPidReusedSince()
    {
        OverLimitJob();
        _sweep.SweepOnce();
        var cards = Open(StraySweep.Kind);
        var host = cards.Single(c => c.Subject.StartsWith("process:501@", StringComparison.Ordinal));
        var wrapper = cards.Single(c => c.Subject.StartsWith("process:500@", StringComparison.Ordinal));
        var end = host.Choices.ShouldHaveSingleItem();

        var result = _sweep.EndOnWord(new CommandRequest { Verb = end.Verb, Target = end.Target, Who = "gui" });

        result.Error.ShouldBeNull();
        _table.Killed.ShouldBe([501]);
        Open(StraySweep.Kind).ShouldNotContain(c => c.Id == host.Id);
        _state.Cards().Single(c => c.Kind == StraySweep.KilledKind).Title.ShouldContain("501");

        // Pid 500 now starts at another time: another process has it, and it is never ended.
        _table.Starts[500] = _table.Starts[500].AddMinutes(1);
        var reused = _sweep.EndOnWord(new CommandRequest { Verb = Verbs.EndStray, Target = wrapper.Subject, Who = "gui" });
        reused.Error.ShouldNotBeNull().ShouldContain("may be another by now");
        _table.Killed.ShouldBe([501]);

        // Nothing the sweep did not name on an open card is ended.
        _sweep.EndOnWord(new CommandRequest { Verb = Verbs.EndStray, Target = "process:999@1", Who = "gui" }).Error.ShouldNotBeNull();
        _table.Killed.ShouldBe([501]);
    }

    [Fact]
    public void AStrayWhoseCardWasDismissedCanStillBeEndedOnTheWordAndTheCardStaysDismissed()
    {
        OverLimitJob();
        _sweep.SweepOnce();
        var host = Open(StraySweep.Kind).Single(c => c.Subject.StartsWith("process:501@", StringComparison.Ordinal));
        _state.CloseCard(host.Id, "dismissed", "gui").ShouldBeTrue();
        _sweep.SweepOnce();
        Open(StraySweep.Kind).ShouldNotContain(c => c.Subject == host.Subject);

        var result = _sweep.EndOnWord(new CommandRequest { Verb = Verbs.EndStray, Target = host.Subject, Who = "gui" });

        result.Error.ShouldBeNull();
        _table.Killed.ShouldBe([501]);
        Open(StraySweep.Kind).ShouldNotContain(c => c.Subject == host.Subject);
        _state.Cards().Single(c => c.Kind == StraySweep.KilledKind).Detail.ShouldNotBeNull().ShouldContain("gui");
    }

    [Fact]
    public void ANeverEndNameAndAChangedStartAreRefusedEvenWithTheCardDismissed()
    {
        OverLimitJob();
        _table.Add(502, 500, "explorer.exe", Began.AddMinutes(2), cpu: TimeSpan.FromHours(3));
        _sweep.SweepOnce();
        var wrapper = Open(StraySweep.Kind).Single(c => c.Subject.StartsWith("process:500@", StringComparison.Ordinal));
        _state.CloseCard(wrapper.Id, "dismissed", "gui");
        _table.Starts[500] = _table.Starts[500].AddMinutes(1);

        _sweep.EndOnWord(new CommandRequest { Verb = Verbs.EndStray, Target = wrapper.Subject, Who = "gui" })
            .Error.ShouldNotBeNull().ShouldContain("may be another by now");
        _sweep.EndOnWord(new CommandRequest { Verb = Verbs.EndStray, Target = StraySweep.KeyOf(502, Began.AddMinutes(2)), Who = "gui" })
            .Error.ShouldNotBeNull().ShouldContain("names no stray");  // the sweep drops a NeverEnd name before it is named, so it is never in the named set
        _table.Killed.ShouldBeEmpty();
    }

    [Fact]
    public void AStrayWhoseStartWasNeverReadIsNamedByHandAndNeverEnded()
    {
        // A leftover tied to an ended session by its plane folder, whose start the OS will not tell.
        Session("w1", "se1-pil909-old", SessionState.Ended, SessionStartReasons.LegLaunch, ended: _time.GetUtcNow().AddMinutes(-10));
        _table.Add(710, 1, "dotnet.exe", Began.AddHours(1), commandLine: "dotnet.exe", folder: Plane);
        _table.Starts.Remove(710);
        _sweep.SweepOnce().ShouldContain(s => s.Pid == 710);

        _sweep.EndOnWord(new CommandRequest { Verb = Verbs.EndStray, Target = "process:710@12345", Who = "gui" })
            .Error.ShouldNotBeNull().ShouldContain("never read");
        _table.Killed.ShouldBeEmpty();
    }

    [Fact]
    public void EndingAStrayIsThePersonsAlone() => Pilot.Node.Standing.YourOnlyVerbs.ShouldContain(Verbs.EndStray);

    [Fact]
    public void OneCardPerStrayNamesTheProcessItsOwnerAndTheKillCommand()
    {
        OverLimitJob();

        var named = _sweep.SweepOnce();

        // The wrapper and the test host below it are both over the job's limit: a card each, the stray's pid and start its subject.
        named.Select(s => s.Pid).ShouldBe([500, 501]);
        var cards = Open(StraySweep.Kind);
        cards.Length.ShouldBe(2);
        cards.ShouldAllBe(c => c.Bin == CardBin.ForYou);
        var host = cards.Single(c => c.Subject.StartsWith("process:501@", StringComparison.Ordinal));
        host.Title.ShouldContain("testhost.exe");
        host.Title.ShouldContain("501");
        host.Title.ShouldContain("job j7");
        // The golden card (#797): the first line says what to do, and the one button ends the process on the person's word (end-stray);
        // leaving it running is the panel's own Dismiss, not a second button.
        host.Summary.ShouldNotBeNull().ShouldStartWith("Press the button if this process should not be running: ");
        host.Choices.Select(c => (c.Label, c.Verb, c.Target)).ShouldBe([("End process 501", Verbs.EndStray, host.Subject)]);
        host.Detail.ShouldNotBeNull();
        host.Detail.ShouldContain("Process 501 (testhost.exe) of job j7");
        host.Detail.ShouldContain("running 2 h 59 min");
        host.Detail.ShouldContain("CPU time 3 h 0 min");
        host.Detail.ShouldContain("Command line: testhost.exe --port 5000 C:\\repos\\pilot\\Pilot.Node.Tests.dll");
        host.Detail.ShouldContain("over its time limit of 10 min");
        host.Detail.ShouldContain("Kill command: Stop-Process -Id 501 -Force");
        // The same sweep again is the same cards, not more.
        _sweep.SweepOnce();
        Open(StraySweep.Kind).Length.ShouldBe(2);
        _table.Killed.ShouldBeEmpty();
    }

    [Fact]
    public void ADismissedCardIsNotRaisedAgainForTheSamePidAndStartButAProcessThatReusedThePidIs()
    {
        OverLimitJob();
        _sweep.SweepOnce();
        foreach (var card in Open(StraySweep.Kind))
        {
            _state.CloseCard(card.Id, "dismissed", "gui").ShouldBeTrue();
        }

        _time.Advance(TimeSpan.FromMinutes(5));
        _sweep.SweepOnce();

        Open(StraySweep.Kind).ShouldBeEmpty();

        // The test host ends and another process takes its pid, started later: another cause, so a card again.
        _table.Remove(501);
        _table.Add(501, 500, "testhost.exe", Began.AddHours(2), commandLine: "testhost.exe");
        _sweep.SweepOnce();

        Open(StraySweep.Kind).Select(c => c.Subject).ShouldHaveSingleItem().ShouldStartWith("process:501@");
    }

    [Fact]
    public void TheCardClosesOnceTheProcessIsGoneAndTheMachineRowNamesNoStray()
    {
        _state.PutMachine(new MachineRow { SampledAt = Began, CpuPercent = 5, Cores = 8, MemoryUsed = 1, MemoryTotal = 100 });
        OverLimitJob();
        _sweep.SweepOnce();
        _state.Machine().ShouldNotBeNull().Strays.Select(s => s.Pid).ShouldBe([500, 501]);

        _table.Remove(501);
        _table.Remove(500);
        _sweep.SweepOnce();

        Open(StraySweep.Kind).ShouldBeEmpty();
        _state.Cards().Where(c => c.Kind == StraySweep.Kind).ShouldAllBe(c => c.State == CardState.Closed && c.Outcome == "the process is gone");
        _state.Machine().ShouldNotBeNull().Strays.ShouldBeEmpty();
    }

    [Fact]
    public void ExplorerUnderAReusedParentIdIsNeverTheJobsAndNothingOfItIsEnded()
    {
        // SE1, 2026-11-09 22:04: Explorer restarted, its parent (userinit) exited, and a process of job j2356 took that pid a second
        // later. Within the old 2 s tolerance Explorer read as the job process's child, and the sweep ended Explorer, Edge and the rest.
        Job("j9", 600, Began, TimeSpan.FromHours(2), ended: _time.GetUtcNow().AddMinutes(-10));
        _table.Add(650, 1, "testhost.exe", Began.AddMinutes(1), commandLine: "testhost.exe");
        _known["j9"] = [new ProcessIdentity(650, Began.AddMinutes(1))];
        _table.Add(26484, 650, "explorer.exe", Began.AddMinutes(1) - TimeSpan.FromSeconds(1), commandLine: "explorer.exe");
        _table.Add(26700, 26484, "msedge.exe", Began.AddMinutes(2), commandLine: "msedge.exe");

        _sweep.SweepOnce();

        _table.Killed.ShouldBeEmpty("the sweep ends nothing: it names, the person decides");
    }

    [Fact]
    public void AShellOrBrowserProcessIsNeverEndedWhateverTheAttributionSays()
    {
        // Even attributed cleanly (started after the job's process, below it), the desktop's own processes are neither ended nor named:
        // one read as a stray is a misattribution, and a card would offer its kill command.
        Job("j9", 600, Began, TimeSpan.FromHours(2), ended: _time.GetUtcNow().AddMinutes(-10));
        _table.Add(660, 1, "pwsh.exe", Began.AddMinutes(1), commandLine: "pwsh.exe");
        _known["j9"] = [new ProcessIdentity(660, Began.AddMinutes(1))];
        _table.Add(661, 660, "msedgewebview2.exe", Began.AddMinutes(2), commandLine: "msedgewebview2.exe");
        _table.Add(662, 660, "explorer.exe", Began.AddMinutes(2), commandLine: "explorer.exe");

        var named = _sweep.SweepOnce();

        _table.Killed.ShouldBeEmpty("the sweep ends nothing: it names, the person decides");
        named.Select(s => s.Pid).ShouldBe([660], "pwsh, the job's own; never msedgewebview2 or explorer");
        StraySweep.NeverEnded("Explorer.EXE").ShouldBeTrue();
        StraySweep.NeverEnded("testhost.exe").ShouldBeFalse();
    }

    [Fact]
    public void AProcessOfAnEndedJobTheNodeLaunchedIsKilledThroughTheTableAndNothingElseIs()
    {
        // 1. j9 ended ten minutes ago; a test host it started while it ran lives on, its wrapper long gone: the node ends it.
        Job("j9", 600, Began, TimeSpan.FromHours(2), ended: _time.GetUtcNow().AddMinutes(-10));
        _table.Add(601, 600, "testhost.exe", Began.AddMinutes(1), commandLine: "testhost.exe");
        _known["j9"] = [new ProcessIdentity(601, Began.AddMinutes(1))];
        // 2. j7 still runs, over its limit: named, never ended (the job runner stops its own jobs).
        OverLimitJob();
        // 3. A session the node launched ended ten minutes ago; a process only works in its plane, which may be a person's editor: named, never ended.
        Session("w1", "se1-pil909-old", SessionState.Ended, SessionStartReasons.LegLaunch, ended: _time.GetUtcNow().AddMinutes(-10));
        _table.Add(700, 1, "Code.exe", Began.AddHours(1), commandLine: "Code.exe", folder: Plane);
        // 4. A person's own session, and a process in its folder: not a stray at all.
        Session("p1", "se1-sebastian", SessionState.Idle, startReason: null, cwd: @"C:\repos\other");
        _live.Add(("p1", 800));
        _table.Add(800, 1, "claude.exe", Began.AddHours(1), commandLine: "claude.exe");
        _table.Add(801, 800, "dotnet.exe", Began.AddHours(1), commandLine: "dotnet.exe");

        var named = _sweep.SweepOnce();

        // Nothing is ended: each stray is named on a card with its kill command, and the person decides (SE1, 2026-11-09 22:04).
        _table.Killed.ShouldBeEmpty("the sweep ends nothing: it names, the person decides");
        // 700 is Code.exe, a person's editor in the plane: on the never-named list, so no card offers its kill command.
        named.Select(s => s.Pid).Order().ShouldBe([500, 501, 601]);
        _state.Cards().ShouldNotContain(c => c.Kind == StraySweep.KilledKind);
        Open(StraySweep.Kind).Single(c => c.Subject.StartsWith("process:601@", StringComparison.Ordinal)).Detail.ShouldNotBeNull().ShouldContain("Stop-Process -Id 601 -Force");
        Open(StraySweep.Kind).ShouldNotContain(c => c.Subject.StartsWith("process:700@", StringComparison.Ordinal));

        _sweep.SweepOnce();
        _table.Killed.ShouldBeEmpty();
    }

    [Fact]
    public void TheNodeMayEndByItselfOnlyAStrayItLaunchedWhoseOwnerEndedAndIsNotTiedByFolderOnly()
    {
        // Allowed: j9 ended, the test host it started lives on.
        Job("j9", 600, Began, TimeSpan.FromHours(2), ended: _time.GetUtcNow().AddMinutes(-10));
        _table.Add(601, 600, "testhost.exe", Began.AddMinutes(1), commandLine: "testhost.exe");
        _known["j9"] = [new ProcessIdentity(601, Began.AddMinutes(1))];
        // Refused: owner alive (j7 over its limit).
        OverLimitJob();
        // Refused: tied to an ended node-launched session by its folder only.
        Session("w1", "se1-pil909-old", SessionState.Ended, SessionStartReasons.LegLaunch, ended: _time.GetUtcNow().AddMinutes(-10));
        _table.Add(710, 1, "dotnet.exe", Began.AddHours(1), commandLine: "dotnet.exe", folder: Plane);
        // Refused: an owner the node did not launch (a person's session ended).
        Session("p1", "se1-sebastian", SessionState.Ended, startReason: null, ended: _time.GetUtcNow().AddMinutes(-10), cwd: @"C:\repos\other");
        _table.Add(810, 1, "dotnet.exe", Began.AddHours(1), commandLine: "dotnet.exe", folder: @"C:\repos\other");

        var named = _sweep.SweepOnce();

        var keys = Open(StraySweep.Kind).ToDictionary(c => int.Parse(c.Subject.Split(':', '@')[1]), c => c.Subject);
        _sweep.NodeMayEnd(keys[601]).ShouldBeTrue();
        foreach (var pid in new[] { 500, 501, 710, 810 }.Where(keys.ContainsKey))
        {
            _sweep.NodeMayEnd(keys[pid]).ShouldBeFalse($"pid {pid}");
        }
        keys.Keys.ShouldContain(501, "the live owner's stray is named, and refused");
        _sweep.NodeMayEnd("process:12345@1").ShouldBeFalse("a key the sweep never named");
        named.ShouldNotBeEmpty();
        _table.Killed.ShouldBeEmpty();
    }

    [Fact]
    public void AnEndedJobsWrapperPidReusedByALaterParentThatDiedDoesNotMakeItsOrphanTheJobsStray()
    {
        // j100's wrapper (pid 12345) ended thirty minutes after it started. Later a person's terminal got pid 12345, started an editor and closed:
        // the editor is an orphan whose lost parent has the wrapper's pid, but it started after the job ended, so it is not the job's.
        Job("j100", 12345, Began, TimeSpan.FromHours(2), ended: Began.AddMinutes(30));
        _table.Add(900, 12345, "Code.exe", Began.AddHours(2), commandLine: "Code.exe .");

        var named = _sweep.SweepOnce();

        named.ShouldBeEmpty();
        _table.Killed.ShouldBeEmpty();
        Open(StraySweep.Kind).ShouldBeEmpty();
    }

    [Fact]
    public void AnEndedNodeLaunchedSessionsChildReparentedWithTheSessionsPidAsItsLostParentIsKilledThroughTheTable()
    {
        // 1. The session lives, with a process the sweep sees and records.
        Session("w2", "se1-pil909-worker", SessionState.Working, SessionStartReasons.LegLaunch, cwd: @"C:\elsewhere");
        _live.Add(("w2", 950));
        _table.Add(950, 1, "claude.exe", Began.AddMinutes(10), commandLine: "claude.exe");
        _sweep.SweepOnce().ShouldBeEmpty();

        // 2. It ends and its process goes; its MCP server lives on, re-parented, working outside any plane: only the lost parent's pid ties it.
        _time.Advance(TimeSpan.FromMinutes(20));
        Session("w2", "se1-pil909-worker", SessionState.Ended, SessionStartReasons.LegLaunch, ended: _time.GetUtcNow().AddMinutes(-10), cwd: @"C:\elsewhere");
        _live.Clear();
        _table.Remove(950);
        _table.Add(951, 950, "node.exe", Began.AddMinutes(11), commandLine: "node.exe mcp-server.js");
        // A process that started after the session ended and lost the same pid's later owner is not ended.
        _table.Add(952, 950, "Code.exe", _time.GetUtcNow().AddMinutes(-5), commandLine: "Code.exe");

        var named = _sweep.SweepOnce();

        _table.Killed.ShouldBeEmpty("the sweep ends nothing: it names, the person decides");
        named.Select(s => s.Pid).ShouldBe([951], "named on a card, not ended");
        _state.Cards(openOnly: true).Single(c => c.Kind == StraySweep.Kind && c.Subject.StartsWith("process:951@", StringComparison.Ordinal)).Detail.ShouldNotBeNull().ShouldContain("Stop-Process -Id 951 -Force");
    }

    [Fact]
    public void ALivePidThatAnotherProcessTookIsNotTakenForTheSessionsOwnWhenTheRowEndsAndItsChildIsLeftAlone()
    {
        // 1. The session's process is seen.
        Session("w3", "se1-pil909-worker", SessionState.Working, SessionStartReasons.LegLaunch, cwd: @"C:\elsewhere");
        _live.Add(("w3", 960));
        _table.Add(960, 1, "claude.exe", Began.AddMinutes(10), commandLine: "claude.exe");
        _sweep.SweepOnce().ShouldBeEmpty();

        // 2. It dies and a person's process takes the pid before the tracker drops it; a sweep reads the other start.
        _time.Advance(TimeSpan.FromMinutes(5));
        _table.Remove(960);
        _table.Add(960, 1, "Code.exe", _time.GetUtcNow(), commandLine: "Code.exe");
        _sweep.SweepOnce().ShouldBeEmpty();

        // 3. The row ends; the person's process has a child, which is no leftover of the session.
        _time.Advance(TimeSpan.FromMinutes(20));
        Session("w3", "se1-pil909-worker", SessionState.Ended, SessionStartReasons.LegLaunch, ended: _time.GetUtcNow().AddMinutes(-10), cwd: @"C:\elsewhere");
        _live.Clear();
        _table.Add(961, 960, "node.exe", _time.GetUtcNow().AddMinutes(-13), commandLine: "node.exe server.js");

        _sweep.SweepOnce();

        _table.Killed.ShouldBeEmpty();
    }

    [Fact]
    public void OneUnreadableStartOfALiveSessionsProcessDoesNotClearItsRememberedStart()
    {
        // 1. The session's process is seen with its start.
        Session("w4", "se1-pil909-worker", SessionState.Working, SessionStartReasons.LegLaunch, cwd: @"C:\elsewhere");
        _live.Add(("w4", 970));
        _table.Add(970, 1, "claude.exe", Began.AddMinutes(10), commandLine: "claude.exe");
        _sweep.SweepOnce().ShouldBeEmpty();

        // 2. One sweep cannot read its start (the process is still there): that says nothing about the pid being reused.
        _time.Advance(TimeSpan.FromMinutes(5));
        _table.Starts.Remove(970);
        _sweep.SweepOnce().ShouldBeEmpty();
        _table.Starts[970] = Began.AddMinutes(10);
        _sweep.SweepOnce().ShouldBeEmpty();

        // 3. The row ends and the process goes; its MCP server lives on, re-parented: the remembered start still ties it to the session.
        _time.Advance(TimeSpan.FromMinutes(20));
        Session("w4", "se1-pil909-worker", SessionState.Ended, SessionStartReasons.LegLaunch, ended: _time.GetUtcNow().AddMinutes(-10), cwd: @"C:\elsewhere");
        _live.Clear();
        _table.Remove(970);
        _table.Add(971, 970, "node.exe", Began.AddMinutes(11), commandLine: "node.exe mcp-server.js");

        _sweep.SweepOnce().Select(s => s.Pid).ShouldBe([971], "named on a card, not ended");

        _table.Killed.ShouldBeEmpty("the sweep ends nothing: it names, the person decides");
    }

    private const string Repo = @"C:\repos\tianwen";
    private const string AgentPlane = Repo + @"\.claude\worktrees\agent-afb87d6ebf5fe422a";

    // pilot #1758: a fixer ended in the subagent's worktree; a training probe works there, its parent gone.
    private void AgentProbe(string? liveStartReason, bool listed)
    {
        Session("f1", "de1-fix-tianwen-2700", SessionState.Ended, SessionStartReasons.PrFix, ended: _time.GetUtcNow().AddMinutes(-10), cwd: AgentPlane);
        Session("c3", "de1-tianwen-c3", SessionState.Idle, liveStartReason, cwd: Repo, subagent: listed ? "afb87d6ebf5fe422a" : null);
        _live.Add(("c3", 800));
        _table.Add(800, 1, "claude.exe", Began.AddHours(1), commandLine: "claude.exe");
        _table.Add(69424, 128492, "pwsh.exe", Began.AddHours(1), commandLine: "pwsh -NoProfile", folder: AgentPlane);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(SessionStartReasons.LegLaunch)]
    public void AProcessInASubagentsWorktreeIsItsLiveSessionsAndNotAnEndedFixersOfTheSameFolder(string? liveStartReason)
    {
        AgentProbe(liveStartReason, listed: true);

        _sweep.SweepOnce().ShouldBeEmpty();

        Open(StraySweep.Kind).ShouldBeEmpty();
    }

    [Fact]
    public void WithNoRowListingTheSubagentTheEndedFixerIsStillNamedForItsFolder()
    {
        AgentProbe(null, listed: false);

        _sweep.SweepOnce().Select(s => s.Pid).ShouldBe([69424]);
    }

    [Fact]
    public void AnEndedNodeLaunchedSessionsListedSubagentDoesNotClaimItsWorktree()
    {
        // The guard `launched ? null : row.Subagents`: the ended fixer works in another plane, so only its listed subagent could tie the process to it, and a node-launched session's listing does not.
        Session("f1", "de1-fix-tianwen-2700", SessionState.Ended, SessionStartReasons.PrFix, ended: _time.GetUtcNow().AddMinutes(-10), cwd: Plane, subagent: "afb87d6ebf5fe422a");
        _table.Add(69424, 128492, "pwsh.exe", Began.AddHours(1), commandLine: "pwsh -NoProfile", folder: AgentPlane);

        _sweep.SweepOnce().ShouldBeEmpty();
    }

    private string[] ClosedOutcomes() => [.. _state.Cards(openOnly: false).Where(c => c.Kind == StraySweep.Kind && c.State == CardState.Closed).Select(c => c.Outcome ?? "")];

    // pilot #1759: an ended fixer's leftover, then a live round of the same fixer in the same plane, then that round ends.
    [Fact]
    public void AProcessThatRunsOnWhenALiveOwnerTakesItIsNotClosedGoneAndItsReRaiseIsNoRepeat()
    {
        Session("f1", "de1-fix-tianwen-2700", SessionState.Ended, SessionStartReasons.PrFix, ended: _time.GetUtcNow().AddMinutes(-10), cwd: Plane);
        _table.Add(69424, 128492, "pwsh.exe", Began.AddHours(1), commandLine: "pwsh -NoProfile", folder: Plane);
        _sweep.SweepOnce().Select(s => s.Pid).ShouldBe([69424]);
        var key = StraySweep.KeyOf(69424, Began.AddHours(1));
        Open(StraySweep.Kind).ShouldHaveSingleItem().Subject.ShouldBe(key);

        // A live row of the same plane and name under a new id starts: it claims the process.
        Session("f2", "de1-fix-tianwen-2700", SessionState.Working, SessionStartReasons.PrFix, cwd: Plane);
        _live.Add(("f2", 801));
        _table.Add(801, 1, "claude.exe", Began.AddHours(2), commandLine: "claude.exe");
        _time.Advance(TimeSpan.FromMinutes(5));
        _sweep.SweepOnce().ShouldBeEmpty();

        var closed = ClosedOutcomes().ShouldHaveSingleItem();
        closed.ShouldStartWith(StraySweep.StillRunningOutcome);
        closed.ShouldNotContain("the process is gone");

        // The live row ends; the same process is named again.
        Session("f2", "de1-fix-tianwen-2700", SessionState.Ended, SessionStartReasons.PrFix, ended: _time.GetUtcNow(), cwd: Plane);
        _live.Clear();
        _table.Remove(801);
        _time.Advance(TimeSpan.FromMinutes(5));
        _sweep.SweepOnce().Select(s => s.Pid).ShouldBe([69424]);
        Open(StraySweep.Kind).ShouldHaveSingleItem().Subject.ShouldBe(key);

        new RepeatDetector(_state, new FailureLedger(), _time).Look().ShouldBeEmpty();
        _state.Cards().ShouldNotContain(c => c.Kind == CardKinds.RepeatTask);
    }

    [Fact]
    public void AProcessThatReallyWentStillClosesTheProcessIsGone()
    {
        Session("f1", "de1-fix-tianwen-2700", SessionState.Ended, SessionStartReasons.PrFix, ended: _time.GetUtcNow().AddMinutes(-10), cwd: Plane);
        _table.Add(69424, 128492, "pwsh.exe", Began.AddHours(1), commandLine: "pwsh -NoProfile", folder: Plane);
        _sweep.SweepOnce().ShouldNotBeEmpty();

        _table.Remove(69424);
        _sweep.SweepOnce().ShouldBeEmpty();

        ClosedOutcomes().ShouldHaveSingleItem().ShouldBe("the process is gone");
    }

    private const string VcTip = @"C:\VS\VC\Tools\MSVC\14.52.37025\bin\HostX64\x64\VCTIP.EXE";
    private const string Server = "VBCSCompiler.exe -pipename:qd8bAHHkPqoN";
    private const string Worker = "MSBuild.exe /nologo /nodemode:8";
    private const string DotnetWorker = @"dotnet.exe ""C:\dotnet\sdk\10.0.302\MSBuild.dll"" /nodemode:1 /nodeReuse:false";

    // Job j9, ended ten minutes ago, and what it started while it ran: each process's parent is its long gone wrapper (pid 600) unless given.
    private void Left(int pid, string name, string commandLine, int parent = 600, TimeSpan? cpu = null)
    {
        Job("j9", 600, Began, TimeSpan.FromHours(2), ended: Began.AddHours(3).AddMinutes(-10));
        _table.Add(pid, parent, name, Began.AddMinutes(1), cpu: cpu, commandLine: commandLine);
        _known.TryAdd("j9", []);
        _known["j9"].Add(new ProcessIdentity(pid, Began.AddMinutes(1)));
    }

    // A build that someone else runs, outside every job and session.
    private void BuildAlive() => _table.Add(900, 1, "dotnet.exe", Began.AddHours(2), commandLine: "dotnet build");

    private CardRow[] Ended() => [.. _state.Cards().Where(c => c.Kind == StraySweep.KilledKind)];

    [Fact]
    public void AVcTipOfAnEndedJobIsEndedWithAHandledLineAndNoCardEvenWhileABuildIsAlive()
    {
        Left(601, "VCTIP.EXE", VcTip);
        BuildAlive();

        _sweep.SweepOnce().ShouldBeEmpty();

        _table.Killed.ShouldBe([601]);
        Ended().ShouldHaveSingleItem().Detail.ShouldNotBeNull().ShouldContain("toolchain helper");
        Open(StraySweep.Kind).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("VBCSCompiler.exe", Server)]
    [InlineData("MSBuild.exe", Worker)]
    [InlineData("dotnet.exe", DotnetWorker)]
    public void ASharedHelperIsEndedWhenNoBuildIsAliveAndHeldWithNoCardOrRowWhileOneIs(string name, string commandLine)
    {
        _state.PutMachine(new MachineRow { SampledAt = Began, CpuPercent = 5, Cores = 8, MemoryUsed = 1, MemoryTotal = 100 });
        Left(601, name, commandLine);
        BuildAlive();

        _sweep.SweepOnce().ShouldBeEmpty();

        _table.Killed.ShouldBeEmpty();
        _state.Cards().ShouldBeEmpty();
        _state.Machine().ShouldNotBeNull().Strays.ShouldBeEmpty();

        _table.Remove(900);
        _sweep.SweepOnce().ShouldBeEmpty();

        _table.Killed.ShouldBe([601]);
        Ended().ShouldHaveSingleItem();
        Open(StraySweep.Kind).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("VCTIP.EXE", VcTip, false)]
    [InlineData("VBCSCompiler.exe", Server, true)]
    public void TheConsoleOfAHelperGetsNoCardWhetherTheHelperIsEndedOrHeld(string name, string commandLine, bool building)
    {
        // The conhost has the lower pid, so it comes first.
        Left(602, name, commandLine);
        Left(601, "conhost.exe", @"\??\C:\WINDOWS\system32\conhost.exe 0x4", parent: 602);
        if (building)
        {
            BuildAlive();
        }

        _sweep.SweepOnce().ShouldBeEmpty();

        _table.Killed.ShouldBe(building ? [] : [602]);
        Open(StraySweep.Kind).ShouldBeEmpty();

        // With its parent gone a conhost that is still there is named as any other leftover.
        _table.Remove(602);
        _sweep.SweepOnce().Select(s => s.Pid).ShouldBe([601]);
    }

    [Fact]
    public void TheConsoleOfAProcessThatIsNoHelperIsStillNamed()
    {
        Left(601, "testhost.exe", "testhost.exe");
        Left(602, "conhost.exe", "conhost.exe 0x4", parent: 601);

        _sweep.SweepOnce().Select(s => s.Pid).ShouldBe([601, 602]);
    }

    [Fact]
    public void AHeldHelperThatComputesWithoutABreakStillRingsAsBusy()
    {
        Left(601, "MSBuild.exe", Worker, cpu: TimeSpan.Zero);
        BuildAlive();

        for (var sweep = 0; sweep < 9; sweep++)
        {
            _sweep.SweepOnce();
            _time.Advance(TimeSpan.FromMinutes(5));
            _table.Cpu[601] += TimeSpan.FromMinutes(5);
        }

        Open(StraySweep.BusyKind).ShouldHaveSingleItem().Subject.ShouldStartWith("process:601@");
        Open(StraySweep.Kind).ShouldBeEmpty();
        _table.Killed.ShouldBeEmpty();
    }

    [Fact]
    public void ATestHostOfTheSameEndedJobIsStillNamedAndNotEnded()
    {
        Left(601, "VCTIP.EXE", VcTip);
        Left(602, "testhost.exe", "testhost.exe");

        _sweep.SweepOnce().Select(s => s.Pid).ShouldBe([602]);

        _table.Killed.ShouldBe([601]);
    }

    [Fact]
    public void AHelperOfARunningJobIsNamedAndNotEnded()
    {
        OverLimitJob();
        _table.Add(502, 500, "VCTIP.EXE", Began.AddMinutes(1), commandLine: VcTip);

        _sweep.SweepOnce().Select(s => s.Pid).ShouldContain(502);

        _table.Killed.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AHelperTiedByItsFolderOnlyIsNamedAndNotEndedWithOrWithoutAStart(bool start)
    {
        Session("w1", "se1-pil909-old", SessionState.Ended, SessionStartReasons.LegLaunch, ended: _time.GetUtcNow().AddMinutes(-10));
        _table.Add(710, 1, "VCTIP.EXE", Began.AddHours(1), commandLine: VcTip, folder: Plane);
        if (!start)
        {
            _table.Starts.Remove(710);
        }

        _sweep.SweepOnce().Select(s => s.Pid).ShouldBe([710]);

        _table.Killed.ShouldBeEmpty();
    }

    [Fact]
    public void AHelperOfASessionTheNodeDidNotStartIsNeitherNamedNorEnded()
    {
        Session("p1", "se1-sebastian", SessionState.Ended, startReason: null, ended: _time.GetUtcNow().AddMinutes(-10), cwd: Plane);
        _table.Add(810, 1, "VCTIP.EXE", Began.AddHours(1), commandLine: VcTip, folder: Plane);

        _sweep.SweepOnce().ShouldBeEmpty();

        _table.Killed.ShouldBeEmpty();
    }

    [Fact]
    public void AHelperThatSurvivesItsEndIsNamedOnACardAtTheNextSweep()
    {
        Left(601, "VCTIP.EXE", VcTip);
        _sweep.SweepOnce().ShouldBeEmpty();

        // The fake table's kill leaves the process there, as one that would not die does.
        _sweep.SweepOnce().Select(s => s.Pid).ShouldBe([601]);

        _table.Killed.ShouldBe([601]);
        Open(StraySweep.Kind).ShouldHaveSingleItem().Subject.ShouldStartWith("process:601@");
    }

    [Fact]
    public void TheConsoleOfAHelperThatSurvivesItsEndIsStillNotNamed()
    {
        Left(601, "VCTIP.EXE", VcTip);
        Left(602, "conhost.exe", "conhost.exe 0x4", parent: 601);
        _sweep.SweepOnce().ShouldBeEmpty();

        _sweep.SweepOnce().Select(s => s.Pid).ShouldBe([601]);

        _table.Killed.ShouldBe([601]);
    }

    [Fact]
    public void AnOpenCardOfAHelperNowHeldForABuildClosesSayingSo()
    {
        OverLimitJob();
        _table.Add(502, 500, "VBCSCompiler.exe", Began.AddMinutes(1), commandLine: Server);
        _known["j7"] = [new ProcessIdentity(502, Began.AddMinutes(1))];
        _sweep.SweepOnce().Select(s => s.Pid).ShouldContain(502);

        Job("j7", 500, Began, TimeSpan.FromMinutes(10), ended: _time.GetUtcNow().AddMinutes(-10));
        _table.Remove(500);
        BuildAlive();
        _sweep.SweepOnce();

        _state.Cards().Single(c => c.Kind == StraySweep.Kind && c.Subject.StartsWith("process:502@", StringComparison.Ordinal))
            .Outcome.ShouldBe(StraySweep.HeldOutcome);
        _table.Killed.ShouldNotContain(502);
    }

    [Fact]
    public void ADifferentProcessAtTheSamePidIsNotTheOneTheCardNamed()
    {
        _table.Add(70, 1, "pwsh.exe", Began.AddHours(1));
        _sweep.ProcessGone(StraySweep.KeyOf(70, Began.AddHours(1))).ShouldBeFalse();
        _table.Starts[70] = Began.AddHours(2);
        _sweep.ProcessGone(StraySweep.KeyOf(70, Began.AddHours(1))).ShouldBeTrue();
        _sweep.ProcessGone(StraySweep.KeyOf(70, null)).ShouldBeFalse();
        _table.Remove(70);
        _sweep.ProcessGone(StraySweep.KeyOf(70, null)).ShouldBeTrue();
    }
}
