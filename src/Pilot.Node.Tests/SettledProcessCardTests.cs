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

        public void Kill(int pid)
        {
        }

        public TimeSpan? CpuTimeOf(int pid) => Cpu.TryGetValue(pid, out var used) ? used : null;

        public ProcessDetail? DetailsOf(int pid) => Details.TryGetValue(pid, out var detail) ? detail : null;
    }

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
        _sweep = new StraySweep(_state, _table, _time) { Windows = true, LivePids = () => [] };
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

    private CardRow Card(string id) => _state.Cards().Single(c => c.Id == id);
}
