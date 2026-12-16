using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// PIL1709 (pid 94112: 12 runs, c36661 to c36694): a busy-process card an investigator settles as wanted work was raised again on the
/// next 5-minute sweep, and a fresh investigator started each time. The quiet outcome of an action or issue on a card about a process now
/// holds that cause for <see cref="NodeState.DismissalHolds"/> as a person's dismissal does; another process still rings, and a quieted
/// card about a flight is raised again as before (true of every kind but a worker's settled wait, PIL1768, see SettledWorkerWaitTests). In-memory state, a fake process table and a manual clock: nothing real is read or waited on.
/// </summary>
public sealed class SettledProcessCardTests
{
    private static readonly DateTimeOffset Began = new(2026, 12, 6, 8, 0, 0, TimeSpan.Zero);

    private sealed class FakeTable : IProcessTable
    {
        public List<ProcessEntry> Entries { get; } = [];
        public Dictionary<int, DateTimeOffset> Starts { get; } = [];
        public Dictionary<int, TimeSpan> Cpu { get; } = [];
        public Dictionary<int, ProcessDetail> Details { get; } = [];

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

        public List<int> Killed { get; } = [];

        public void Kill(int pid) => Killed.Add(pid);

        public TimeSpan? CpuTimeOf(int pid) => Cpu.TryGetValue(pid, out var used) ? used : null;

        public ProcessDetail? DetailsOf(int pid) => Details.TryGetValue(pid, out var detail) ? detail : null;
    }

    // The node's own process in the made-up table, so the test host's real pid, which can be any number, plays no part.
    private const int NodePid = 5_000_000;

    private readonly FakeTable _table = new();
    private readonly ManualTime _time = new(Began.AddHours(33));
    private readonly NodeState _state;
    private readonly StraySweep _sweep;
    private readonly FakeWorkers _workers = new();
    // Every process that has been made to spin keeps spinning, so one swept for a while does not make another look idle.
    private readonly HashSet<int> _spinning = [];
    private readonly Investigator _investigator;

    public SettledProcessCardTests()
    {
        _state = new NodeState(new InMemoryJournal(), _time);
        var settings = NodeSettings.With(new NodeSettings(), NodeSettings.AutopilotKey, ["on"]).Settings.ShouldNotBeNull();
        _investigator = new Investigator(_state, _workers, new RoleModels(settings), new StartGate(_state, _time), new FailureLedger(), _time)
        {
            Machine = "DE1",
            DefaultFolder = "C:/watchtower",
            Pilot = "pilot",
            RepoOf = code => code == "PIL1" ? "C:/r/pilot" : null,
        };
        _state.Investigations = _investigator;
        _table.Add(1, 0, "System", Began.AddDays(-1));
        _table.Add(29784, 1, "claude.exe", Began.AddDays(-1));
        _sweep = new StraySweep(_state, _table, _time) { Windows = true, SelfPid = NodePid, LivePids = () => [] };
    }

    private void SweepFor(TimeSpan span, int pid, double cores = 1.0)
    {
        for (var at = TimeSpan.Zero; at < span; at += TimeSpan.FromMinutes(5))
        {
            _time.Advance(TimeSpan.FromMinutes(5));
            _spinning.Add(pid);
            foreach (var spinning in _spinning)
            {
                _table.Cpu[spinning] += TimeSpan.FromMinutes(5 * cores);
            }
            _sweep.SweepOnce();
        }
    }

    private void Busy(int pid, DateTimeOffset? start = null)
    {
        _table.Add(pid, 29784, "spinner.exe", start ?? Began, "spinner.exe --wait", TimeSpan.Zero);
        _sweep.SweepOnce();
        SweepFor(TimeSpan.FromMinutes(30), pid);
    }

    private List<CardRow> BusyCards() => [.. _state.Cards().Where(c => c.Kind == StraySweep.BusyKind)];

    // A process card has no flight, so its run is keyed by the card id it holds.
    private InvestigationRun RunOf(string cardId) => _investigator.Runs.Single(r => r.Held.Contains(cardId));

    private void Settle(InvestigationRun run, string outcome, string why) =>
        _investigator.Outcome(run.Name, run.Key, outcome, why).ShouldBeNull();

    [Theory]
    [InlineData(Investigator.ActionOutcome, "left it running, job j962, card {0}: a build the person started")]
    [InlineData(Investigator.IssueOutcome, "issue #1709 and flight PIL1709, card {0}: the cause")]
    public async Task ASettledBusyProcessIsNotRaisedOrInvestigatedAgain(string outcome, string why)
    {
        Busy(5000);
        var card = BusyCards().ShouldHaveSingleItem();
        _workers.Started.Count.ShouldBe(1);

        Settle(RunOf(card.Id), outcome, string.Format(why, card.Id));
        await _investigator.SettledAsync();
        Card(card.Id).Outcome.ShouldBe(Investigator.QuietOutcome);

        SweepFor(TimeSpan.FromHours(1), 5000);

        BusyCards().ShouldHaveSingleItem().Id.ShouldBe(card.Id);
        _state.Cards(openOnly: true).ShouldNotContain(c => c.Kind == StraySweep.BusyKind);
        _workers.Started.Count.ShouldBe(1);
    }

    [Fact]
    public async Task PastTheDismissalHoldTheStillBusyProcessIsHeldAgain()
    {
        Busy(5000);
        var first = BusyCards().Single();
        Settle(RunOf(first.Id), Investigator.ActionOutcome, $"left it running, job j962, card {first.Id}: wanted work");
        await _investigator.SettledAsync();

        _time.Advance(_state.DismissalHolds + TimeSpan.FromMinutes(1));
        SweepFor(TimeSpan.FromMinutes(40), 5000);

        BusyCards().Count.ShouldBe(2);
        _workers.Started.Count.ShouldBe(2);
    }

    [Fact]
    public async Task AnotherProcessRingsOnItsOwnCardWhileTheFirstIsSettled()
    {
        Busy(5000);
        var first = BusyCards().Single();
        Settle(RunOf(first.Id), Investigator.ActionOutcome, $"left it running, job j962, card {first.Id}: wanted work");
        await _investigator.SettledAsync();

        Busy(5001);
        // The same pid with a new start is another process too.
        _table.Starts[5000] = Began.AddHours(20);
        _sweep.SweepOnce();
        SweepFor(TimeSpan.FromMinutes(35), 5000);

        BusyCards().Select(c => c.Subject).Distinct().Count().ShouldBe(3);
        BusyCards().Count(c => c.State == CardState.Open).ShouldBe(2);
        _workers.Started.Count.ShouldBe(3);
    }

    [Fact]
    public async Task AQuietedFlightCardIsRaisedAgain()
    {
        _state.PutFlight(new FlightRow
        {
            Code = "PIL1", Repo = "pilot", RepoPath = "C:/r/pilot", Issue = 1, Branch = "flight/pil1", Worktree = "C:/r/pilot/.claude/worktrees/PIL1",
            Base = "origin/main", State = FlightState.Flying, CreatedAt = _time.GetUtcNow() - TimeSpan.FromHours(1),
        });
        var first = _state.RaiseCard(CardBin.Ring, "worker-idle", "flight/PIL1/node", "PIL1's worker is idle", "its session sat idle 40 m (job j962)");
        _investigator.Look();
        _workers.Started.Count.ShouldBe(1);
        var run = _investigator.Runs.Single();
        Settle(run, Investigator.ActionOutcome, $"nudged it, card {first.Id}, job j962");
        await _investigator.SettledAsync();
        Card(first.Id).Outcome.ShouldBe(Investigator.QuietOutcome);

        var again = _state.RaiseCard(CardBin.Ring, "worker-idle", "flight/PIL1/node", "PIL1's worker is idle", "its session sat idle 40 m (job j962)");
        _investigator.Look();

        again.Id.ShouldNotBe(first.Id);
        _workers.Started.Count.ShouldBe(2);
    }

    [Fact]
    public void ASettlingReplayedFromTheJournalStillHolds()
    {
        var folder = Path.Combine(Path.GetTempPath(), "p2d-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            string subject = StraySweep.KeyOf(94112, Began);
            using (var journal = new FileJournal(folder))
            {
                var state = new NodeState(journal, TimeProvider.System);
                var first = state.RaiseCard(CardBin.Ring, StraySweep.BusyKind, subject, "spinner.exe 94112 has computed for 30 min", cause: subject);
                state.CloseCard(first.Id, Investigator.QuietOutcome, "node");
            }

            using var again = new FileJournal(folder);
            var restored = new NodeState(again, TimeProvider.System);

            restored.RaiseCard(CardBin.Ring, StraySweep.BusyKind, subject, "spinner.exe 94112 has computed for 35 min", cause: subject).State.ShouldBe(CardState.Closed);
            restored.Cards().ShouldHaveSingleItem();
        }
        finally
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
    }

    // A chain (PIL1884, tianwen's r24: python < pwsh gpu-run.ps1, new per arm < pwsh chain.ps1, alive for the whole chain < a terminal).
    private const int Terminal = 100;
    private const int Runner = 200;
    private const int Shared = 400;
    private static readonly DateTimeOffset ArmOneStart = Began.AddHours(2);
    private static readonly DateTimeOffset ArmTwoStart = Began.AddHours(30);

    private void Chain(string parentName = "WindowsTerminal.exe", string? parentCommand = null)
    {
        _table.Add(Terminal, 1, parentName, Began.AddDays(-1), parentCommand);
        _table.Add(Runner, Terminal, "pwsh.exe", Began.AddDays(-1), "\"C:\\Program Files\\PowerShell\\7\\pwsh.exe\" -NoProfile -File D:/temp/chain.ps1");
    }

    private void BusyArm(int python, int wrapper, DateTimeOffset start, string name = "python.exe", int under = Runner)
    {
        _table.Add(wrapper, under, "pwsh.exe", start, $"pwsh.exe -NoProfile -File C:/temp/gpu-run.ps1 python arm{python}.py");
        _table.Add(python, wrapper, name, start, $"{name} train.py", TimeSpan.Zero);
        _sweep.SweepOnce();
        SweepFor(TimeSpan.FromMinutes(35), python);
    }

    private void EndArm(int python, int wrapper)
    {
        _table.Entries.RemoveAll(e => e.Pid == python || e.Pid == wrapper);
        _spinning.Remove(python);
    }

    private CardRow SettledArmOne(string how)
    {
        Chain();
        BusyArm(5000, 5001, ArmOneStart);
        var card = BusyCards().ShouldHaveSingleItem();
        if (how == "dismissed")
        {
            _state.CloseCard(card.Id, "dismissed", "gui").ShouldBeTrue();
        }
        else
        {
            Settle(RunOf(card.Id), Investigator.ActionOutcome, $"left it running, job j962, card {card.Id}: wanted work");
            _investigator.SettledAsync().GetAwaiter().GetResult();
        }
        EndArm(5000, 5001);
        return card;
    }

    [Theory]
    [InlineData("settled")]
    [InlineData("dismissed")]
    public void TheNextArmOfASettledOrDismissedChainRingsNothingAndStaysEndable(string how)
    {
        var first = SettledArmOne(how);

        BusyArm(5100, 5101, ArmTwoStart);

        BusyCards().ShouldHaveSingleItem().Id.ShouldBe(first.Id);
        _workers.Started.Count.ShouldBe(1);
        var listed = _state.Strays().ShouldHaveSingleItem();
        listed.Pid.ShouldBe(5100);
        listed.Reason.ShouldContain($"no card: {first.Id}, {(how == "settled" ? "settled" : "dismissed")} for another process of the same chain");
        var key = StraySweep.KeyOf(5100, ArmTwoStart);
        _sweep.EndOnWord(new CommandRequest { Verb = Verbs.EndStray, Target = key, Who = "owner" }).Error.ShouldBeNull();
        _table.Killed.ShouldContain(5100);
    }

    [Fact]
    public void ASiblingWithAnotherImageNameRings()
    {
        SettledArmOne("settled");

        BusyArm(5100, 5101, ArmTwoStart, name: "ffmpeg.exe");

        BusyCards().Count.ShouldBe(2);
        _workers.Started.Count.ShouldBe(2);
    }

    [Theory]
    [InlineData("WindowsTerminal.exe", null)]
    [InlineData("pwsh.exe", "\"C:\\Program Files\\PowerShell\\7\\pwsh.exe\"")]
    [InlineData("pwsh.exe", "pwsh.exe -NoProfile -NoExit -Command Write-Host hi")]
    [InlineData("cmd.exe", "cmd.exe /k title x")]
    [InlineData("claude.exe", "claude.exe --resume abc -n flight-x")]
    [InlineData("claude.exe.old.1234", null)]
    public void AProcessThatSharesOnlyATerminalAShellOrASessionRings(string name, string? command)
    {
        _table.Add(Shared, 1, name, Began.AddDays(-1), command);
        BusyArm(5000, 5001, ArmOneStart, under: Shared);
        var first = BusyCards().ShouldHaveSingleItem();
        _state.CloseCard(first.Id, "dismissed", "gui").ShouldBeTrue();
        EndArm(5000, 5001);

        BusyArm(5100, 5101, ArmTwoStart, under: Shared);

        BusyCards().Count.ShouldBe(2);
    }

    [Fact]
    public void AProcessThatSharesOnlyTheNodeRings()
    {
        _table.Add(NodePid, 1, "dotnet.exe", Began.AddDays(-1), "dotnet node.dll");
        BusyArm(5000, 5001, ArmOneStart, under: NodePid);
        _state.CloseCard(BusyCards().Single().Id, "dismissed", "gui").ShouldBeTrue();
        EndArm(5000, 5001);

        BusyArm(5100, 5101, ArmTwoStart, under: NodePid);

        BusyCards().Count.ShouldBe(2);
    }

    [Fact]
    public void AChainThatEndedRings()
    {
        SettledArmOne("settled");
        _table.Entries.RemoveAll(e => e.Pid == Runner);

        BusyArm(5100, 5101, ArmTwoStart);

        BusyCards().Count.ShouldBe(2);
        _workers.Started.Count.ShouldBe(2);
    }

    [Fact]
    public void AChainPidThatNowHasAnotherStartRings()
    {
        SettledArmOne("dismissed");
        _table.Starts[Runner] = Began.AddHours(25);

        BusyArm(5100, 5101, ArmTwoStart);

        BusyCards().Count.ShouldBe(2);
    }

    [Fact]
    public void PastTheDismissalHoldTheNextArmRingsAgain()
    {
        SettledArmOne("settled");
        _time.Advance(_state.DismissalHolds + TimeSpan.FromMinutes(1));

        BusyArm(5100, 5101, ArmTwoStart);

        BusyCards().Count.ShouldBe(2);
        _workers.Started.Count.ShouldBe(2);
    }

    [Fact]
    public void ASettledCardReplayedFromTheJournalStillHoldsTheNextArm()
    {
        var folder = Path.Combine(Path.GetTempPath(), "p2d-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var chain = new CardProcess { Name = "python.exe", Ancestors = [new CardAncestor { Pid = Runner, Start = Began.AddDays(-1) }] };
            var one = StraySweep.KeyOf(5000, ArmOneStart);
            using (var journal = new FileJournal(folder))
            {
                var state = new NodeState(journal, TimeProvider.System);
                var first = state.RaiseCard(CardBin.Ring, StraySweep.BusyKind, one, "python.exe 5000 has computed for 30 min", cause: one, process: chain);
                state.CloseCard(first.Id, Investigator.QuietOutcome, "node");
            }

            using var again = new FileJournal(folder);
            var restored = new NodeState(again, TimeProvider.System);

            var next = restored.RaiseCard(CardBin.Ring, StraySweep.BusyKind, StraySweep.KeyOf(5100, ArmTwoStart), "python.exe 5100 has computed for 30 min", process: chain);

            next.State.ShouldBe(CardState.Closed);
            next.Subject.ShouldBe(one);
            restored.Cards().ShouldHaveSingleItem();
        }
        finally
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
    }

    private CardRow Card(string id) => _state.Cards().Single(c => c.Id == id);
}
