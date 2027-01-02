using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Sessions;
using Pilot.Node.Tests.Sessions;
using Pilot.Node.Updates;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// #1701: the investigator takes an open digest only when it carries news, an item the digest last decided by an investigator did not
/// already list. The c36583 shape (the last run's own lines, a peer back, archive-sweep summaries, a maintenance line, the Autopilot part)
/// has none, so a run no longer feeds the next digest's run. A fake launcher, a clock the test moves and an in-memory journal.
/// </summary>
public sealed class InvestigatorDigestNewsTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 5, 9, 0, 0, TimeSpan.Zero);
    private const string Who = "de1-investigate-digest";

    private readonly ManualTime _time = new(Start);
    private readonly NodeState _state;
    private readonly FailureLedger _failures = new();
    private readonly FakeWorkers _workers = new();
    private readonly RoleModels _models;
    private readonly Investigator _investigator;
    private readonly Digest _digest;
    private readonly List<string> _log = [];

    public InvestigatorDigestNewsTests()
    {
        _state = new NodeState(new InMemoryJournal(), _time);
        var settings = NodeSettings.With(new NodeSettings(), NodeSettings.AutopilotKey, ["on"]).Settings.ShouldNotBeNull();
        _models = new RoleModels(settings);
        _investigator = New(_workers);
        _digest = new Digest(_state, _time) { Autopilot = () => true };
    }

    private Investigator New(FakeWorkers workers)
    {
        var investigator = new Investigator(_state, workers, _models, new StartGate(_state, _time), _failures, _time)
        {
            Machine = "DE1", DefaultFolder = "C:/watchtower", Pilot = "pilot", Log = _log.Add,
        };
        _state.Investigations = investigator;
        return investigator;
    }

    private void Tick() => _time.Advance(TimeSpan.FromMinutes(1));

    private FlightRow Flight(string code, FlightState state, DateTimeOffset? landedAt = null) => new()
    {
        Code = code, Repo = "pilot", RepoPath = "C:/r/pilot", Issue = 1, Branch = $"flight/{code}", Worktree = $"C:/r/pilot/{code}", Base = "origin/main",
        State = state, CreatedAt = Start.AddHours(-1), LandedAt = landedAt, Title = $"Work of {code}",
    };

    private CardRow Parked(string flight, string title = "needs a look")
    {
        if (_state.Flights().All(f => f.Code != flight))
        {
            _state.PutFlight(Flight(flight, FlightState.Flying));
        }
        return _state.RaiseCard(CardBin.ForYou, "ring", $"flight/{flight}", $"{flight} {title}", "detail");
    }

    // The routine lines of the c36583 digest: a peer back, archive-sweep summaries, an idle-maintenance run.
    private void RoutineLines()
    {
        _state.RaiseCard(CardBin.Handled, PeerAway.Returned, Verbs.NodeTarget, "SE1 is answering again", "detail");
        _state.RaiseCard(CardBin.Handled, FlightArchiveSweep.SummaryKind, "archive", "Archive sweep: 3 flights archived, PIL395 kept", "detail");
        _state.RaiseCard(CardBin.Handled, FlightArchiveSweep.SummaryKind, "archive", "Archive sweep: PIL395 kept again", "detail");
        _state.RaiseCard(CardBin.Handled, IdleMaintenance.Kind, Verbs.NodeTarget, "Idle maintenance ran", "detail");
    }

    // A digest with one item (a flight that landed), taken by a run that decides it with an action outcome; returns that digest.
    private async Task<CardRow> DecidedDigest(Action? more = null)
    {
        _state.PutFlight(Flight("PIL4", FlightState.Landed, Start.AddMinutes(-30)));
        more?.Invoke();
        var first = _digest.Raise(_time.GetUtcNow());
        _investigator.Look();
        await _investigator.SettledAsync();
        _workers.Started.ShouldHaveSingleItem();
        Tick();
        _investigator.Outcome(Who, "node", Investigator.ActionOutcome, "sent a go-around, job j962 and card c1 show the cause").ShouldBeNull();
        _log.Clear();
        return first;
    }

    private async Task<CardRow> RoutineDigestAfterADecidedOne(Action? more = null)
    {
        var first = await DecidedDigest();
        Tick();
        RoutineLines();
        more?.Invoke();
        Tick();
        var second = _digest.Raise(_time.GetUtcNow());
        second.Id.ShouldNotBe(first.Id);
        return second;
    }

    // Two self-updates (two version pairs) and a branches line that deleted and failed nothing, as the node writes them.
    private void SelfUpdatesAndBranchesLine()
    {
        _state.RaiseCard(CardBin.Handled, NodeUpdater.Kind, Verbs.NodeTarget, "pilot 2.3.1 -> 2.3.2, installed by the node; the node restarts", null);
        _state.RaiseCard(CardBin.Handled, NodeUpdater.Kind, Verbs.NodeTarget, "pilot 2.3.2 -> 2.3.3, installed by the node; the node restarts", null);
        _state.RaiseCard(CardBin.Handled, LandedBranchSweep.SummaryKind, "branches", "branches: deleted 0, kept 2: 2 repo-gone");
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 2)]
    public async Task SelfUpdatesAndAQuietBranchesLineAreNoNewsButAMergeLineBesideThemIs(bool merged, int runs)
    {
        await DecidedDigest();
        Tick();
        RoutineLines();
        SelfUpdatesAndBranchesLine();
        if (merged)
        {
            _state.RaiseCard(CardBin.Handled, "merge-queued", "flight/PIL9", "PIL9's PR #9 was queued", "detail");
        }
        Tick();
        _digest.Raise(_time.GetUtcNow());

        _investigator.Look();
        await _investigator.SettledAsync();

        _workers.Started.Count.ShouldBe(runs);
    }

    // #2307: a 5-hour window that runs high writes a line per percent, and one more when a read is under the limit again.
    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 2)]
    public async Task AHighFiveHourWindowIsNoNewsButAMergeLineBesideItIs(bool merged, int runs)
    {
        await DecidedDigest();
        Tick();
        RoutineLines();
        string[] titles = ["5-hour usage is at 91%; it resets at 23:20", "5-hour usage now reads 92%; it resets at 23:20",
            "5-hour usage now reads 99%; it resets at 23:20", "5-hour usage now reads 40%; it resets at 23:20"];
        foreach (var title in titles)
        {
            _state.RaiseCard(CardBin.Handled, UsageReader.HighKind, Verbs.NodeTarget, title, "detail");
        }
        if (merged)
        {
            _state.RaiseCard(CardBin.Handled, "merge-queued", "flight/PIL9", "PIL9's PR #9 was queued", "detail");
        }
        Tick();
        _digest.Raise(_time.GetUtcNow());

        _investigator.Look();
        await _investigator.SettledAsync();

        _workers.Started.Count.ShouldBe(runs);
    }

    [Fact]
    public async Task TheC36583ShapeStartsNoInvestigatorAndTheLogNamesBothDigests()
    {
        var first = await DecidedDigest();
        Tick();
        RoutineLines();
        Tick();
        var second = _digest.Raise(_time.GetUtcNow());
        second.Detail.ShouldNotBeNull().ShouldContain("Investigator");
        second.Detail.ShouldContain("Did:");

        _investigator.Look();
        await _investigator.SettledAsync();

        _workers.Started.Count.ShouldBe(1);
        _investigator.Runs.ShouldBeEmpty();
        var line = _log.ShouldHaveSingleItem();
        line.ShouldContain(second.Id);
        line.ShouldContain(first.Id);
        _state.Cards().Count(c => c.Kind == Investigator.StartKind).ShouldBe(1);

        // Judged once: the next look says nothing more.
        _investigator.Look();
        _log.Count.ShouldBe(1);
    }

    // #2236: each sweep's size makes its title a new one, and a fresh watchtower and its wait are the node's own routine.
    [Fact]
    public async Task DiskSweepsAFreshWatchtowerAndItsWaitStartNobodyAndAreStillListed()
    {
        await DecidedDigest();
        Tick();
        string[] titles = ["The disk sweep freed 22 B", "The disk sweep freed 90 B", "Started a fresh watchtower: the last one ended", "The watchtower waits for the usage window"];
        _state.RaiseCard(CardBin.Handled, DiskSweep.Kind, Verbs.NodeTarget, titles[0], "detail");
        _state.RaiseCard(CardBin.Handled, DiskSweep.Kind, Verbs.NodeTarget, titles[1], "detail");
        _state.RaiseCard(CardBin.Handled, "watchtower-started", Verbs.WatchtowerTarget, titles[2]);
        _state.RaiseCard(CardBin.Handled, Watchtower.Waits, Verbs.WatchtowerTarget, titles[3]);
        Tick();
        var second = _digest.Raise(_time.GetUtcNow());
        foreach (var title in titles)
        {
            second.Detail.ShouldNotBeNull().ShouldContain($"- {title}");
        }

        _investigator.Look();
        await _investigator.SettledAsync();

        _workers.Started.Count.ShouldBe(1);
        _investigator.Runs.ShouldBeEmpty();
    }

    [Fact]
    public async Task TheNodeRanLineOfTheDecidedRunsOwnActionStartsNoInvestigator()
    {
        await DecidedDigest();
        Tick();
        RoutineLines();
        _state.RaiseCard(CardBin.Handled, CardKinds.NodeRan, "flight/PIL395", $"The node did for {Who}: went around PIL395", "detail", askedBy: Who);
        Tick();
        _digest.Raise(_time.GetUtcNow());

        _investigator.Look();
        await _investigator.SettledAsync();

        _workers.Started.Count.ShouldBe(1);
        _investigator.Runs.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("handled")]
    [InlineData("parked")]
    [InlineData("landed")]
    public async Task OneNewItemStartsOne(string what)
    {
        await DecidedDigest();
        Tick();
        RoutineLines();
        switch (what)
        {
            case "handled":
                _state.RaiseCard(CardBin.Handled, "merge-queued", "flight/PIL9", "PIL9's PR #9 was queued", "detail");
                break;
            case "parked":
                Parked("PIL6");
                break;
            default:
                _state.PutFlight(Flight("PIL7", FlightState.Landed, _time.GetUtcNow()));
                break;
        }
        Tick();
        var third = _digest.Raise(_time.GetUtcNow());

        _investigator.Look();
        await _investigator.SettledAsync();

        _workers.Started.Count.ShouldBe(2);
        _workers.Started[1].Brief.ShouldContain(third.Id);
    }

    [Fact]
    public async Task AParkedCardTheDecidedDigestListedIsNotNews()
    {
        var open = Parked("PIL6");
        var first = await DecidedDigest();
        first.Detail.ShouldNotBeNull().ShouldContain(open.Id);
        Tick();
        RoutineLines();
        Tick();
        var second = _digest.Raise(_time.GetUtcNow());
        second.Detail.ShouldNotBeNull().ShouldContain(open.Id);

        _investigator.Look();
        await _investigator.SettledAsync();

        _workers.Started.Count.ShouldBe(1);
        _log.ShouldHaveSingleItem().ShouldContain(first.Id);
    }

    [Fact]
    public async Task WithNoDecidedDigestRoutineLinesStartNoneAndAnyItemStartsOne()
    {
        RoutineLines();
        Tick();
        var routine = _digest.Raise(_time.GetUtcNow());

        _investigator.Look();
        await _investigator.SettledAsync();

        _workers.Started.ShouldBeEmpty();
        _log.ShouldHaveSingleItem().ShouldContain(routine.Id);

        Tick();
        _state.RaiseCard(CardBin.Handled, "merge-queued", "flight/PIL9", "PIL9's PR #9 was queued", "detail");
        Tick();
        var news = _digest.Raise(_time.GetUtcNow());

        _investigator.Look();
        await _investigator.SettledAsync();

        _workers.Started.ShouldHaveSingleItem().Brief.ShouldContain(news.Id);
    }

    [Fact]
    public async Task ARestartJudgesTheSameAndStartsNothingForTheC36583Shape()
    {
        var second = await RoutineDigestAfterADecidedOne();
        var workers = new FakeWorkers();
        var next = New(workers);
        _log.Clear();

        next.Look();
        await next.SettledAsync();

        workers.Started.ShouldBeEmpty();
        next.Runs.ShouldBeEmpty();
        _log.ShouldHaveSingleItem().ShouldContain(second.Id);
    }

    [Fact]
    public async Task ARunReleasedWithNoOutcomeDecidedNothingSoTheNextDigestIsComparedWithTheOneBefore()
    {
        var decided = await DecidedDigest();
        Tick();
        var open = Parked("PIL6");
        Tick();
        var middle = _digest.Raise(_time.GetUtcNow());
        _investigator.Look();
        await _investigator.SettledAsync();
        _workers.Started.Count.ShouldBe(2);

        // The run gives no outcome in time: it is released, and decided nothing.
        _time.Advance(_investigator.RunFor + TimeSpan.FromMinutes(1));
        _investigator.Look();
        _investigator.Runs.ShouldBeEmpty();
        _state.Decisions().Count(d => d.Kind == Investigator.DecisionKind).ShouldBe(1);
        _log.Clear();

        // The next digest lists the same open card; against the decided digest (before the middle one) it is news.
        Tick();
        RoutineLines();
        Tick();
        var last = _digest.Raise(_time.GetUtcNow());
        last.Detail.ShouldNotBeNull().ShouldContain(open.Id);
        middle.Id.ShouldNotBe(decided.Id);

        _investigator.Look();
        await _investigator.SettledAsync();

        _workers.Started.Count.ShouldBe(3);
        _workers.Started[2].Brief.ShouldContain(last.Id);
    }
}
