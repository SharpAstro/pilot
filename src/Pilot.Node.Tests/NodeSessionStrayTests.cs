using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A node session's own claude process is never left spinning (se1-fix-tianwen-2480, SE1, 2026-11-23 to 11-25: an idle PR fixer's
/// claude.exe, renamed claude.exe.old.* by a Claude Code self-update and hanging below Claude Code's launcher, not the node, span a core for
/// 33 h while its row read ended). The sweep finds it by the session id and name its command line starts, and by its own CPU while the session
/// is idle, and ends it; a person's session is never touched. In-memory state, a fake process table and a fake clock: nothing real is read,
/// ended or waited on.
/// </summary>
public sealed class NodeSessionStrayTests
{
    private static readonly DateTimeOffset Began = new(2026, 11, 23, 10, 56, 0, TimeSpan.Zero);
    private const string Plane = @"C:\repos\tianwen\.claude\worktrees\fix-tianwen-2480";
    private const string Name = "se1-fix-tianwen-2480";
    private const string SessionId = "aa79e66e-428e-45f7-bbbf-d72cf91bf1f0";
    private const string Forked = "de01c934-3e93-45a3-a507-09842a33e9e5";

    private sealed class FakeTable : IProcessTable
    {
        public List<ProcessEntry> Entries { get; } = [];
        public Dictionary<int, DateTimeOffset> Starts { get; } = [];
        public Dictionary<int, TimeSpan> Cpu { get; } = [];
        public Dictionary<int, ProcessDetail> Details { get; } = [];
        public List<int> Killed { get; } = [];

        public void Add(int pid, int parent, string name, DateTimeOffset start, string? commandLine = null, TimeSpan? cpu = null)
        {
            Entries.Add(new ProcessEntry(pid, parent, name));
            Starts[pid] = start;
            Details[pid] = new ProcessDetail(commandLine, null);
            if (cpu is { } used)
            {
                Cpu[pid] = used;
            }
        }

        public IReadOnlyList<ProcessEntry> Snapshot() => [.. Entries];

        public DateTimeOffset? StartOf(int pid) => Starts.TryGetValue(pid, out var start) ? start : null;

        public void Kill(int pid) => Killed.Add(pid);

        public TimeSpan? CpuTimeOf(int pid) => Cpu.TryGetValue(pid, out var used) ? used : null;

        public ProcessDetail? DetailsOf(int pid) => Details.TryGetValue(pid, out var detail) ? detail : null;
    }

    // The node's own process in the made-up table: above any pid an OS gives out (Linux's ceiling is 4194304), so the test host's real pid never meets it.
    private const int NodePid = 5_000_000;

    private readonly FakeTable _table = new();
    private readonly ManualTime _time = new(Began.AddHours(33));
    private readonly NodeState _state;
    private readonly StraySweep _sweep;
    private readonly List<(string Id, int Pid)> _live = [];

    public NodeSessionStrayTests()
    {
        _state = new NodeState(new InMemoryJournal(), _time);
        _table.Add(1, 0, "System", Began.AddDays(-1));
        // Claude Code's own launcher: alive, and nothing of the node's.
        _table.Add(29784, 1, "claude.exe", Began.AddDays(-1));
        _sweep = new StraySweep(_state, _table, _time) { Windows = true, SelfPid = NodePid, LivePids = () => [.. _live] };
    }

    // How the node launches a PR fixer's compaction: the new session id, the one it forks, and the session's name.
    private static string NodeCommandLine(string name = Name) =>
        $@"C:\Users\me\.local\bin\claude.exe --session-id {SessionId} --fork-session --resume {Forked} -n {name} --permission-mode auto --model sonnet -- ""/compact Keep your task""";

    private void PutSession(SessionState state, string? startReason = SessionStartReasons.PrFix, DateTimeOffset? ended = null, DateTimeOffset? answered = null) => _state.PutSession(new SessionRow
    {
        Id = SessionId[..8], SessionId = SessionId, Name = Name, Kind = SessionKind.Background, Cwd = Plane, Role = SessionRole.Fixer,
        ContextTokens = 0, ContextWindow = 200_000, State = state, SpendWeighted = 0, StartedAt = Began, StartReason = startReason,
        EndedAt = ended, LastResponseAt = answered,
    });

    [Fact]
    public void A_node_sessions_claude_that_outlived_its_row_and_spins_is_ended_with_its_children()
    {
        // The row turned ended a moment before the process it launched was even listed; the process lives on below Claude Code's launcher.
        PutSession(SessionState.Ended, ended: Began);
        _table.Add(34212, 29784, "claude.exe.old.1795472384929.35552", Began.AddSeconds(7), NodeCommandLine(), TimeSpan.FromHours(17));
        _table.Add(20388, 34212, "pilot.exe~old-3", Began.AddSeconds(10), "pilot.exe mcp", TimeSpan.FromSeconds(7));

        // The first look has no earlier CPU reading to tell spinning from quiet: both are only named.
        _sweep.SweepOnce().Count.ShouldBe(2);
        _table.Killed.ShouldBeEmpty();

        _time.Advance(TimeSpan.FromMinutes(5));
        _table.Cpu[34212] += TimeSpan.FromMinutes(5);
        _sweep.SweepOnce().ShouldBeEmpty();

        // The MCP server below it goes with it, though it is quiet itself.
        _table.Killed.ShouldBe([20388, 34212], ignoreOrder: true);
        var handled = _state.Cards().Where(c => c.Kind == StraySweep.KilledKind).ToList();
        handled.Count.ShouldBe(2);
        handled.ShouldAllBe(c => (c.Detail ?? "").Contains("its row has ended, and the session's own process, found by its session id and name, still computes"));
    }

    [Fact]
    public void A_quiet_claude_of_an_ended_row_is_only_named()
    {
        // The row may have ended wrongly while the session still works (#1355): quiet, it is named on a card and never ended.
        PutSession(SessionState.Ended, ended: Began);
        _table.Add(34212, 29784, "claude.exe", Began.AddSeconds(7), NodeCommandLine(), TimeSpan.FromMinutes(3));

        _sweep.SweepOnce();
        _time.Advance(TimeSpan.FromMinutes(5));
        _table.Cpu[34212] += TimeSpan.FromSeconds(2);
        var named = _sweep.SweepOnce().ShouldHaveSingleItem();

        named.Pid.ShouldBe(34212);
        _table.Killed.ShouldBeEmpty();
        var card = _state.Cards(openOnly: true).ShouldHaveSingleItem();
        card.Kind.ShouldBe(StraySweep.Kind);
        (card.Detail ?? "").ShouldContain("it is quiet, so the node only names it");
        // Nor does the node's own press end it: it is the person's.
        _sweep.NodeMayEnd(card.Subject).ShouldBeFalse();
    }

    [Fact]
    public void A_resume_only_command_line_is_the_session_it_resumes()
    {
        var session = new StraySession(Name, NodeLaunched: true, Pid: null, Start: null, Folder: null, EndedAt: Began, SessionIds: [SessionId]);
        _table.Add(800, 29784, "claude.exe", Began.AddSeconds(5), $"claude.exe --resume {SessionId} -n {Name} --permission-mode auto");

        var stray = new StrayFinder(_table, _time, windows: true).Find([], [session], StrayHistory.Empty).Strays.ShouldHaveSingleItem();

        stray.BySession.ShouldBeTrue();
        stray.Reason.ShouldContain($"its command line runs session {SessionId}");
    }

    [Fact]
    public void An_ended_session_owns_a_process_started_up_to_its_grace_and_not_after()
    {
        var session = new StraySession(Name, NodeLaunched: true, Pid: null, Start: null, Folder: null, EndedAt: Began, SessionIds: [SessionId]);
        _table.Add(801, 29784, "claude.exe", Began + StrayFinder.EndedGrace, NodeCommandLine());
        _table.Add(802, 29784, "claude.exe", Began + StrayFinder.EndedGrace + TimeSpan.FromSeconds(1), NodeCommandLine());

        var strays = new StrayFinder(_table, _time, windows: true).Find([], [session], StrayHistory.Empty).Strays;

        strays.Select(s => s.Pid).ShouldBe([801]);
    }

    [Fact]
    public void A_live_row_with_no_recorded_pid_is_found_by_identity_and_ended_when_it_spins_while_idle()
    {
        // The tracker gives the row no pid (the incident: the row lost its process), yet the session is live and idle.
        PutSession(SessionState.Idle, answered: _time.GetUtcNow() - TimeSpan.FromHours(1));
        _table.Add(34212, 29784, "claude.exe", Began.AddSeconds(7), NodeCommandLine(), TimeSpan.FromHours(17));

        _sweep.SweepOnce();
        _time.Advance(TimeSpan.FromMinutes(5));
        _table.Cpu[34212] += TimeSpan.FromMinutes(5);
        _sweep.SweepOnce();

        _table.Killed.ShouldBe([34212]);
    }

    [Fact]
    public void A_session_that_answered_between_two_sweeps_is_not_idle_for_the_cpu_its_turn_used()
    {
        PutSession(SessionState.Idle, answered: _time.GetUtcNow() - TimeSpan.FromHours(1));
        _table.Add(34212, 29784, "claude.exe", Began.AddSeconds(7), NodeCommandLine(), TimeSpan.FromHours(1));
        _live.Add((SessionId[..8], 34212));
        _sweep.SweepOnce();

        // A compaction between the sweeps: a whole core for its turn, idle again at both looks, answered a minute ago.
        _time.Advance(TimeSpan.FromMinutes(5));
        _table.Cpu[34212] += TimeSpan.FromMinutes(5);
        PutSession(SessionState.Idle, answered: _time.GetUtcNow() - TimeSpan.FromMinutes(1));
        _sweep.SweepOnce();

        _table.Killed.ShouldBeEmpty();
    }

    [Fact]
    public void The_watchtowers_claude_is_never_ended_for_spinning()
    {
        // The watchtower is a stream session: no tracker pid, found by its command line, `claude -p --session-id <id> -n <name>`.
        _state.PutSession(new SessionRow
        {
            Id = SessionId[..8], SessionId = SessionId, Name = "se1-watchtower", Kind = SessionKind.Background, Cwd = Plane, Role = SessionRole.Watchtower,
            ContextTokens = 0, ContextWindow = 200_000, State = SessionState.Idle, SpendWeighted = 0, StartedAt = Began,
            StartReason = SessionStartReasons.WatchtowerStart, LastResponseAt = _time.GetUtcNow() - TimeSpan.FromHours(1),
        });
        _table.Add(900, 29784, "claude.exe", Began.AddSeconds(3), $"claude.exe -p --input-format stream-json --output-format stream-json --verbose --session-id {SessionId} -n se1-watchtower", TimeSpan.FromHours(1));

        _sweep.SweepOnce();
        _time.Advance(TimeSpan.FromMinutes(5));
        _table.Cpu[900] += TimeSpan.FromMinutes(5);
        _sweep.SweepOnce();

        _table.Killed.ShouldBeEmpty();
        _state.Cards(openOnly: true).ShouldContain(c => c.Kind == StraySweep.Kind && c.Subject.StartsWith("process:900@", StringComparison.Ordinal));
    }

    [Fact]
    public void Of_two_rows_of_one_name_the_process_belongs_to_the_live_one_it_starts()
    {
        // The old row ended, and it lists the process's session id among its earlier ones (a resume moved on from it); the live one runs under
        // it now. The process starts SessionId: the live row wins, so a working session is never ended as the ended row's leftover.
        _state.PutSession(new SessionRow
        {
            Id = "da69e46a", SessionId = "da69e46a-d055-4256-ab6a-ea221f151290", Name = Name, Kind = SessionKind.Background, Cwd = Plane, Role = SessionRole.Fixer,
            ContextTokens = 0, ContextWindow = 200_000, State = SessionState.Ended, SpendWeighted = 0, StartedAt = Began, StartReason = SessionStartReasons.PrFix,
            EndedAt = Began, EarlierSessionIds = [SessionId],
        });
        PutSession(SessionState.Working);
        _table.Add(34212, 29784, "claude.exe", Began.AddSeconds(7), NodeCommandLine(), TimeSpan.FromHours(1));

        _sweep.SweepOnce();
        _time.Advance(TimeSpan.FromMinutes(5));
        _table.Cpu[34212] += TimeSpan.FromMinutes(5);

        _sweep.SweepOnce().ShouldBeEmpty();
        _table.Killed.ShouldBeEmpty();
    }

    [Fact]
    public void The_finder_ties_the_process_by_its_session_id_not_its_parent()
    {
        var session = new StraySession(Name, NodeLaunched: true, Pid: null, Start: null, Folder: null, EndedAt: Began, SessionIds: [SessionId]);
        _table.Add(34212, 29784, "claude.exe.old.1", Began.AddSeconds(7), NodeCommandLine());

        var stray = new StrayFinder(_table, _time, windows: true).Find([], [session], StrayHistory.Empty).Strays.ShouldHaveSingleItem();

        stray.Pid.ShouldBe(34212);
        stray.BySession.ShouldBeTrue();
        stray.OwnerEnded.ShouldBeTrue();
        stray.Reason.ShouldContain($"its command line runs session {SessionId}");
    }

    [Fact]
    public void A_person_resuming_a_node_session_by_hand_is_never_taken_for_it()
    {
        // Same session id, but no node name: a person's own `claude --resume`.
        PutSession(SessionState.Ended, ended: Began);
        _table.Add(500, 29784, "claude.exe", Began.AddSeconds(30), $"claude.exe --resume {SessionId}");
        _table.Add(501, 29784, "claude.exe", Began.AddSeconds(30), $"claude.exe --resume {SessionId} -n my-own-look");

        _sweep.SweepOnce().ShouldBeEmpty();

        _table.Killed.ShouldBeEmpty();
    }

    [Fact]
    public void A_later_resume_of_an_ended_session_is_a_new_process_and_left_alone()
    {
        // The row ended long before this process started: a resume the node or a person made since, not the ended session's leftover.
        PutSession(SessionState.Ended, ended: Began);
        _table.Add(700, 29784, "claude.exe", Began.AddHours(2), NodeCommandLine());

        _sweep.SweepOnce().ShouldBeEmpty();

        _table.Killed.ShouldBeEmpty();
    }

    [Fact]
    public void A_live_node_sessions_claude_that_spins_while_idle_is_ended()
    {
        // Listed as idle, last answered an hour ago, its own process using a whole core between two sweeps.
        PutSession(SessionState.Idle, answered: _time.GetUtcNow() - TimeSpan.FromHours(1));
        _table.Add(34212, 29784, "claude.exe", Began.AddSeconds(7), NodeCommandLine(), TimeSpan.FromHours(17));
        _live.Add((SessionId[..8], 34212));

        _sweep.SweepOnce();
        _table.Killed.ShouldBeEmpty();

        _time.Advance(TimeSpan.FromMinutes(5));
        _table.Cpu[34212] += TimeSpan.FromMinutes(5);
        _sweep.SweepOnce();

        _table.Killed.ShouldBe([34212]);
        _state.Cards().ShouldContain(c => c.Kind == StraySweep.KilledKind && (c.Detail ?? "").Contains("computes while the session is idle"));
    }

    [Fact]
    public void A_live_node_sessions_claude_at_rest_is_left_alone()
    {
        PutSession(SessionState.Idle, answered: _time.GetUtcNow() - TimeSpan.FromHours(1));
        _table.Add(34212, 29784, "claude.exe", Began.AddSeconds(7), NodeCommandLine(), TimeSpan.FromMinutes(2));
        _live.Add((SessionId[..8], 34212));

        _sweep.SweepOnce();
        _time.Advance(TimeSpan.FromMinutes(5));
        _table.Cpu[34212] += TimeSpan.FromSeconds(1);

        _sweep.SweepOnce().ShouldBeEmpty();
        _table.Killed.ShouldBeEmpty();
    }

    [Fact]
    public void A_working_sessions_claude_may_use_the_cpu()
    {
        PutSession(SessionState.Working);
        _table.Add(34212, 29784, "claude.exe", Began.AddSeconds(7), NodeCommandLine(), TimeSpan.FromHours(1));
        _live.Add((SessionId[..8], 34212));

        _sweep.SweepOnce();
        _time.Advance(TimeSpan.FromMinutes(5));
        _table.Cpu[34212] += TimeSpan.FromMinutes(5);

        _sweep.SweepOnce().ShouldBeEmpty();
        _table.Killed.ShouldBeEmpty();
    }

    // Sweeps every 5 minutes for the given span, the process using the given cores in each interval.
    private void SweepFor(TimeSpan span, int pid, double cores)
    {
        for (var at = TimeSpan.Zero; at < span; at += TimeSpan.FromMinutes(5))
        {
            _time.Advance(TimeSpan.FromMinutes(5));
            _table.Cpu[pid] += TimeSpan.FromMinutes(5 * cores);
            _sweep.SweepOnce();
        }
    }

    [Fact]
    public void A_process_that_computes_without_a_break_for_half_an_hour_rings_with_its_kill_command()
    {
        // Nothing of the node's: a process the machine runs, one thread spinning.
        _table.Add(5000, 29784, "spinner.exe", Began, "spinner.exe --wait-for-a-flag", TimeSpan.Zero);
        _sweep.SweepOnce();

        SweepFor(TimeSpan.FromMinutes(25), 5000, 1.0);
        _state.Cards(openOnly: true).ShouldNotContain(c => c.Kind == StraySweep.BusyKind);

        SweepFor(TimeSpan.FromMinutes(5), 5000, 1.0);

        var card = _state.Cards(openOnly: true).ShouldHaveSingleItem();
        card.Kind.ShouldBe(StraySweep.BusyKind);
        card.Bin.ShouldBe(CardBin.Ring);
        card.Title.ShouldBe("spinner.exe 5000 has computed without a break for 30 min");
        // One sentence a toast or a phone can show whole (it read "of no job or session of the node's it has used", DE1, 2026-11-26).
        card.Summary.ShouldBe("Process 5000 (spinner.exe), of no job or session of the node's: it has used 1.0 cores without a break for 30 min, and nothing that waits computes.");
        (card.Detail ?? "").ShouldContain("spinner.exe --wait-for-a-flag");
        (card.Detail ?? "").ShouldContain("Stop-Process -Id 5000 -Force");
        (card.Detail ?? "").ShouldContain("no job or session of the node's");
        card.Choices.ShouldHaveSingleItem().Verb.ShouldBe(Verbs.EndStray);
        // The node only names it: a person presses End.
        _table.Killed.ShouldBeEmpty();
    }

    private const string DotnetBuild = @"""C:\Program Files\dotnet\dotnet.exe"" build src\Pilot.slnx -c Release";

    // The shared compiler server as a build leaves it behind: its parent is gone, and it computes for whichever build asks next.
    private void AddCompilerServer() => _table.Add(7000, 4242, "VBCSCompiler.exe", Began, @"""C:\sdk\Roslyn\bincore\VBCSCompiler.exe"" -pipename:abc", TimeSpan.Zero);

    private IReadOnlyList<CardRow> BusyCards() => [.. _state.Cards(openOnly: true).Where(c => c.Kind == StraySweep.BusyKind)];

    private void AddRunningJob(string command)
    {
        _state.PutJob(new JobRow { Id = "j7", Command = command, Cwd = Plane, Pid = 6000, StartedAt = Began, Timeout = TimeSpan.FromHours(2), State = JobState.Running, LogPath = "C:/data/jobs/j7.log" });
        _table.Add(6000, 29784, "pwsh.exe", Began, $"pwsh -c {command}", TimeSpan.Zero);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_compiler_server_is_left_alone_while_a_build_is_alive(bool underAJob)
    {
        AddCompilerServer();
        if (underAJob)
        {
            AddRunningJob("dotnet build");
        }
        _table.Add(6001, underAJob ? 6000 : 29784, "dotnet.exe", Began, DotnetBuild, TimeSpan.Zero);
        _sweep.SweepOnce();

        SweepFor(TimeSpan.FromMinutes(40), 7000, 3.0);

        BusyCards().ShouldBeEmpty();
    }

    [Fact]
    public void The_compiler_server_rings_half_an_hour_after_the_last_sweep_that_saw_a_build()
    {
        AddCompilerServer();
        _table.Add(6001, 29784, "dotnet.exe", Began, DotnetBuild, TimeSpan.Zero);
        _sweep.SweepOnce();
        SweepFor(TimeSpan.FromMinutes(20), 7000, 3.0);
        _table.Entries.RemoveAll(e => e.Pid == 6001);

        SweepFor(TimeSpan.FromMinutes(25), 7000, 3.0);
        BusyCards().ShouldBeEmpty();
        SweepFor(TimeSpan.FromMinutes(5), 7000, 3.0);

        var card = BusyCards().ShouldHaveSingleItem();
        card.Summary.ShouldBe("Process 7000 (VBCSCompiler.exe), of no job or session of the node's: it has used 3.0 cores without a break for 30 min, and no build is running that it could be compiling for.");
    }

    [Theory]
    [InlineData("a job that does not build")]
    [InlineData("an idle MSBuild worker")]
    [InlineData("a dotnet run whose program is up")]
    public void The_compiler_server_rings_when_nothing_alive_is_a_build(string alive)
    {
        AddCompilerServer();
        switch (alive)
        {
            case "a job that does not build":
                AddRunningJob("python train.py");
                _table.Add(6001, 6000, "python.exe", Began, "python train.py", TimeSpan.Zero);
                break;
            case "an idle MSBuild worker":
                _table.Add(6001, 4242, "dotnet.exe", Began, @"""C:\Program Files\dotnet\dotnet.exe"" ""C:\sdk\MSBuild.dll"" /nologo /nodemode:1 /nodeReuse:true", TimeSpan.Zero);
                break;
            default:
                _table.Add(6001, 29784, "dotnet.exe", Began, "dotnet run --project MCPs/ProjectsAdminMCP", TimeSpan.Zero);
                _table.Add(6002, 6001, "ProjectsAdminMCP.exe", Began.AddSeconds(30), "ProjectsAdminMCP.exe", TimeSpan.Zero);
                break;
        }
        _sweep.SweepOnce();

        SweepFor(TimeSpan.FromMinutes(30), 7000, 3.0);

        BusyCards().ShouldHaveSingleItem();
    }

    [Fact]
    public void A_spinner_still_rings_while_a_build_is_alive()
    {
        _table.Add(5000, 29784, "spinner.exe", Began, "spinner.exe", TimeSpan.Zero);
        _table.Add(6001, 29784, "dotnet.exe", Began, DotnetBuild, TimeSpan.Zero);
        _sweep.SweepOnce();

        SweepFor(TimeSpan.FromMinutes(30), 5000, 1.0);

        BusyCards().ShouldHaveSingleItem().Title.ShouldBe("spinner.exe 5000 has computed without a break for 30 min");
    }

    [Fact]
    public void The_servers_open_card_closes_for_a_build_without_claiming_it_stopped_computing()
    {
        AddCompilerServer();
        _sweep.SweepOnce();
        SweepFor(TimeSpan.FromMinutes(30), 7000, 3.0);
        var card = BusyCards().ShouldHaveSingleItem();

        _table.Add(6001, 29784, "dotnet.exe", _time.GetUtcNow(), DotnetBuild, TimeSpan.Zero);
        SweepFor(TimeSpan.FromMinutes(5), 7000, 3.0);

        BusyCards().ShouldBeEmpty();
        _state.Cards().Single(c => c.Id == card.Id).Outcome.ShouldBe(StraySweep.BuildRunningOutcome);

        // The same process computing on after the build is one event, not a repeat for an investigator.
        _table.Entries.RemoveAll(e => e.Pid == 6001);
        SweepFor(TimeSpan.FromMinutes(30), 7000, 3.0);
        var again = BusyCards().ShouldHaveSingleItem();
        new RepeatDetector(_state, new FailureLedger(), _time).IsSecondOccurrence(StraySweep.BusyKind, again.Subject, again).ShouldBeFalse();
    }

    [Fact]
    public void A_break_in_the_computing_starts_the_half_hour_again_and_closes_the_card()
    {
        _table.Add(5000, 29784, "spinner.exe", Began, "spinner.exe", TimeSpan.Zero);
        _sweep.SweepOnce();
        SweepFor(TimeSpan.FromMinutes(20), 5000, 1.0);
        SweepFor(TimeSpan.FromMinutes(5), 5000, 0.1);
        SweepFor(TimeSpan.FromMinutes(25), 5000, 1.0);
        _state.Cards(openOnly: true).ShouldBeEmpty();

        SweepFor(TimeSpan.FromMinutes(5), 5000, 1.0);
        _state.Cards(openOnly: true).ShouldHaveSingleItem().Kind.ShouldBe(StraySweep.BusyKind);

        SweepFor(TimeSpan.FromMinutes(5), 5000, 0.0);
        _state.Cards(openOnly: true).ShouldBeEmpty();
    }

    [Fact]
    public void End_on_a_busy_card_ends_that_one_process()
    {
        _table.Add(5000, 29784, "spinner.exe", Began, "spinner.exe", TimeSpan.Zero);
        _sweep.SweepOnce();
        SweepFor(TimeSpan.FromMinutes(30), 5000, 1.0);
        var card = _state.Cards(openOnly: true).ShouldHaveSingleItem();

        var result = _sweep.EndOnWord(new CommandRequest { Verb = Verbs.EndStray, Target = card.Subject, Who = "owner" });

        result.Error.ShouldBeNull();
        _table.Killed.ShouldBe([5000]);
        _state.Cards(openOnly: true).ShouldNotContain(c => c.Kind == StraySweep.BusyKind);
    }

    [Fact]
    public void A_busy_process_of_the_node_itself_or_the_desktop_has_no_end_press()
    {
        _table.Add(NodePid, 29784, "pilot-node.exe", Began, "pilot-node.exe", TimeSpan.Zero);
        _table.Add(5001, 29784, "explorer.exe", Began, "explorer.exe", TimeSpan.Zero);
        _sweep.SweepOnce();
        for (var i = 0; i < 6; i++)
        {
            _time.Advance(TimeSpan.FromMinutes(5));
            _table.Cpu[NodePid] += TimeSpan.FromMinutes(5);
            _table.Cpu[5001] += TimeSpan.FromMinutes(5);
            _sweep.SweepOnce();
        }

        var cards = _state.Cards(openOnly: true).Where(c => c.Kind == StraySweep.BusyKind).ToList();
        cards.Count.ShouldBe(2);
        cards.ShouldAllBe(c => c.Choices.Length == 0);
    }

    [Fact]
    public void End_on_the_nodes_own_busy_card_is_refused()
    {
        _table.Add(NodePid, 29784, "pilot-node.exe", Began, "pilot-node.exe", TimeSpan.Zero);
        _sweep.SweepOnce();
        SweepFor(TimeSpan.FromMinutes(30), NodePid, 1.0);
        var card = _state.Cards(openOnly: true).ShouldHaveSingleItem();

        var result = _sweep.EndOnWord(new CommandRequest { Verb = Verbs.EndStray, Target = card.Subject, Who = "owner" });

        (result.Error ?? "").ShouldContain("is the node itself");
        _table.Killed.ShouldBeEmpty();
    }

    [Fact]
    public void A_sweep_built_as_production_builds_it_takes_this_process_for_the_node_itself()
    {
        // NodeApp builds the sweep without SelfPid, so the default must be the real process id; every other test sets a made-up one.
        var production = new StraySweep(_state, _table, _time) { Windows = true, LivePids = () => [.. _live] };
        var pid = Environment.ProcessId;
        _table.Add(pid, 29784, "pilot-node.exe", Began, "pilot-node.exe", TimeSpan.Zero);
        production.SweepOnce();
        for (var at = TimeSpan.Zero; at < TimeSpan.FromMinutes(30); at += TimeSpan.FromMinutes(5))
        {
            _time.Advance(TimeSpan.FromMinutes(5));
            _table.Cpu[pid] += TimeSpan.FromMinutes(5);
            production.SweepOnce();
        }

        var card = _state.Cards(openOnly: true).ShouldHaveSingleItem();
        card.Choices.ShouldBeEmpty();
        card.Title.ShouldStartWith("The node itself");
        (production.EndOnWord(new CommandRequest { Verb = Verbs.EndStray, Target = card.Subject, Who = "owner" }).Error ?? "").ShouldContain("is the node itself");
        _table.Killed.ShouldBeEmpty();
    }

    [Fact]
    public void A_process_whose_pid_is_the_test_hosts_is_not_taken_for_the_node()
    {
        // The made-up process 5100 was refused as "the node itself" when the test host on a CI runner was process 5100 (run 49911410886).
        var pid = Environment.ProcessId;
        _table.Add(pid, 29784, "spinner.exe", Began, "spinner.exe --wait", TimeSpan.Zero);
        _sweep.SweepOnce();
        SweepFor(TimeSpan.FromMinutes(30), pid, 1.0);
        var card = _state.Cards(openOnly: true).ShouldHaveSingleItem();

        _sweep.EndOnWord(new CommandRequest { Verb = Verbs.EndStray, Target = card.Subject, Who = "owner" }).Error.ShouldBeNull();

        _table.Killed.ShouldBe([pid]);
    }

    [Fact]
    public void The_nodes_own_busy_card_names_the_node_and_asks_for_a_trace_not_a_kill()
    {
        // DE1, 2026-11-26: the node spun a core for 4 h and its card read as a stranger's ("of no job or session of the node's"), with a kill command.
        var pid = NodePid;
        _table.Add(pid, 29784, "pilot-node.exe", Began, "pilot-node.exe --after 68668", TimeSpan.Zero);
        _sweep.SweepOnce();
        SweepFor(TimeSpan.FromMinutes(30), pid, 1.0);

        var card = _state.Cards(openOnly: true).ShouldHaveSingleItem();
        card.Title.ShouldBe("The node itself has computed without a break for 30 min");
        card.Summary.ShouldBe($"The node itself (pilot-node.exe {pid}): it has used 1.0 cores without a break for 30 min; that is the node's own work, which is a bug in the node.");
        var detail = card.Detail ?? "";
        detail.ShouldContain("of the node itself");
        detail.ShouldContain($"dotnet-trace collect -p {pid}");
        detail.ShouldContain("Kill command: pilot node restart");
        detail.ShouldNotContain("Stop-Process");
        detail.ShouldNotContain("no job or session of the node's");
        card.Choices.ShouldBeEmpty();
    }

    [Fact]
    public void A_busy_process_of_a_live_session_names_that_session()
    {
        PutSession(SessionState.Working);
        _table.Add(34212, 29784, "claude.exe", Began, NodeCommandLine(), TimeSpan.Zero);
        _table.Add(5002, 34212, "dotnet.exe", Began, "dotnet build", TimeSpan.Zero);
        _live.Add((SessionId[..8], 34212));
        _sweep.SweepOnce();

        SweepFor(TimeSpan.FromMinutes(30), 5002, 1.0);

        var card = _state.Cards(openOnly: true).Where(c => c.Kind == StraySweep.BusyKind).ShouldHaveSingleItem();
        (card.Detail ?? "").ShouldContain($"of session {Name}");
    }

    [Fact]
    public void A_busy_stream_sessions_claude_names_its_session_by_session_id_and_name()
    {
        // The watchtower is a stream session: the tracker gives it no pid, so its process is known by its command line.
        PutSession(SessionState.Working);
        _table.Add(5003, 29784, "claude.exe", Began, $"claude.exe -p --input-format stream-json --session-id {SessionId} -n {Name}", TimeSpan.Zero);
        _sweep.SweepOnce();

        SweepFor(TimeSpan.FromMinutes(30), 5003, 1.0);

        var card = _state.Cards(openOnly: true).Where(c => c.Kind == StraySweep.BusyKind).ShouldHaveSingleItem();
        (card.Detail ?? "").ShouldContain($"of session {Name}");
    }

    [Fact]
    public void A_busy_claude_whose_id_or_name_is_no_live_sessions_has_no_owner()
    {
        PutSession(SessionState.Working);
        _table.Add(5004, 29784, "claude.exe", Began, $"claude.exe --session-id {SessionId} -n someone-else", TimeSpan.Zero);
        _table.Add(5005, 29784, "claude.exe", Began, $"claude.exe --session-id 0bad0bad-0000-4000-8000-000000000000 -n {Name}", TimeSpan.Zero);
        _sweep.SweepOnce();
        for (var i = 0; i < 6; i++)
        {
            _time.Advance(TimeSpan.FromMinutes(5));
            _table.Cpu[5004] += TimeSpan.FromMinutes(5);
            _table.Cpu[5005] += TimeSpan.FromMinutes(5);
            _sweep.SweepOnce();
        }

        var cards = _state.Cards(openOnly: true).Where(c => c.Kind == StraySweep.BusyKind).ToList();
        cards.Count.ShouldBe(2);
        cards.ShouldAllBe(c => (c.Detail ?? "").Contains("of no job or session of the node's"));
    }

    [Fact]
    public void A_process_the_finder_named_is_not_rung_again_as_busy()
    {
        // A node session's leftover that spins after its row ended is the finder's stray (ended by the node), never also a busy card.
        PutSession(SessionState.Ended, ended: Began);
        _table.Add(34212, 29784, "claude.exe", Began.AddSeconds(7), NodeCommandLine(), TimeSpan.Zero);
        _sweep.SweepOnce();

        SweepFor(TimeSpan.FromMinutes(35), 34212, 1.0);

        _state.Cards(openOnly: true).ShouldNotContain(c => c.Kind == StraySweep.BusyKind);
    }

    [Fact]
    public void A_running_jobs_busy_process_is_left_to_its_time_limit()
    {
        _state.PutJob(new JobRow { Id = "j7", Command = "dotnet test", Cwd = Plane, Pid = 6000, StartedAt = Began, Timeout = TimeSpan.FromHours(2), State = JobState.Running, LogPath = "C:/data/jobs/j7.log" });
        _table.Add(6000, 29784, "pwsh.exe", Began, "pwsh -c dotnet test", TimeSpan.Zero);
        _table.Add(6001, 6000, "testhost.exe", Began, "testhost.exe", TimeSpan.Zero);
        _sweep.SweepOnce();

        SweepFor(TimeSpan.FromMinutes(40), 6001, 1.0);

        _state.Cards(openOnly: true).ShouldNotContain(c => c.Kind == StraySweep.BusyKind);
    }

    [Fact]
    public void A_persons_spinning_session_is_never_ended_nor_named()
    {
        // No start reason: the node did not launch it.
        PutSession(SessionState.Idle, startReason: null, answered: _time.GetUtcNow() - TimeSpan.FromHours(1));
        _table.Add(34212, 29784, "claude.exe", Began.AddSeconds(7), "claude.exe", TimeSpan.FromHours(1));
        _live.Add((SessionId[..8], 34212));

        _sweep.SweepOnce();
        _time.Advance(TimeSpan.FromMinutes(5));
        _table.Cpu[34212] += TimeSpan.FromMinutes(5);

        _sweep.SweepOnce().ShouldBeEmpty();
        _table.Killed.ShouldBeEmpty();
    }
}
