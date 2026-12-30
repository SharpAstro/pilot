using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// One order for admission and the clients (pilot #2188): the same flights (a given place, dependents, a review-next one, one pulled up a level
/// and a peer's flight waiting for one of ours) come out of admission's order and of <see cref="QueuedFlight.Of"/> the same way round. In memory:
/// the peer is a fake that only answers reads.
/// </summary>
public sealed class OneQueueOrderTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly NodeState _state = new(new InMemoryJournal(), TimeProvider.System);
    private readonly MergedHoldCrossRepoTests.FakeFleet _fleet = new();
    private readonly AdmissionGate _gate;

    public OneQueueOrderTests()
    {
        var models = new RoleModels(null);
        _gate = new AdmissionGate(_state, () => models, "DE1") { FreeMemory = () => null };
        _gate.Fleet.Fleet = _fleet;
    }

    private static FlightRow Row(string code, IssuePriority? level, int age, int? place = null, string[]? connections = null, PeerConnection[]? peers = null) => new()
    {
        Code = code, Repo = "tianwen", RepoPath = "/r/tianwen", Issue = 1, Branch = "flight/" + code, Worktree = "/w/" + code, Base = "origin/main",
        State = connections is null && peers is null ? FlightState.Flying : FlightState.Held, CreatedAt = T0.AddMinutes(-age),
        HasPriorityField = true, IssuePriority = level, Queued = "waiting for an Opus slot",
        QueuePlace = place is { } rank ? new QueuePlace(level, rank) { Given = true } : null,
        Connections = connections ?? [], PeerConnections = peers ?? [],
    };

    private static PeerConnection On(string node, string code) => new() { Node = node, Code = code, Since = T0 };

    // DE1: TIA1 given first of High; TIA2 old, TIA3 young with TIA4 waiting for it; TIA5 review-next; TIA6 Low, which a peer's Urgent flight waits for;
    // TIA7 Low, which a chain of two peer flights waits for. SE1: an unrelated flight, and the ones that wait.
    private void World(bool withPeer = true)
    {
        foreach (var row in new[]
        {
            Row("TIA1", IssuePriority.High, 1, place: 0), Row("TIA2", IssuePriority.High, 90), Row("TIA3", IssuePriority.High, 2),
            Row("TIA4", IssuePriority.Medium, 3, connections: ["TIA3"]), Row("TIA5", IssuePriority.High, 4) with { PullRequest = 9 },
            Row("TIA6", IssuePriority.Low, 50), Row("TIA7", IssuePriority.Low, 40), Row("TIA8", null, 30),
        })
        {
            _state.PutFlight(row);
        }
        _state.PutLeg(new LegRow { Flight = "TIA5", Name = "only", Order = 1, Goal = "g", DoneWhen = "d", State = LegState.Done });
        if (withPeer)
        {
            _fleet.Peers.Add(new MergedHoldCrossRepoTests.FakePeer("SE1")
            {
                Flights =
                [
                    Row("SEA1", IssuePriority.Urgent, 1, peers: [On("DE1", "TIA6")]),
                    Row("SEA2", IssuePriority.Medium, 1, peers: [On("DE1", "TIA7")]),
                    Row("SEA3", IssuePriority.High, 1, connections: ["SEA2"]),
                    Row("SEA9", IssuePriority.Urgent, 1),
                ],
            });
        }
    }

    private async Task<AdmissionRow> PublishAsync()
    {
        await _gate.Fleet.RefreshAsync(Ct);
        _gate.PublishState();
        return _state.Admission() ?? new AdmissionRow();
    }

    private string[] Listed(AdmissionRow? admission) => [.. QueuedFlight.Of(_state.Flights(), _state.Legs(), admission).Select(q => q.Code)];

    private IReadOnlyList<string> Admitted() => _gate.Order(_state.Flights().Select(f => f.Code));

    [Fact]
    public async Task AdmissionAndTheQueueListTakeTheSameFlightsInTheSameOrder()
    {
        World();

        var listed = Listed(await PublishAsync());

        listed.ShouldBe(Admitted());
        // The peer's Urgent flight pulls TIA6 to the front; TIA1 is where the person put it, first of High; the chain SEA3, SEA2 pulls TIA7 from Low
        // into High, where SEA3 is the youngest of the flights nothing waits for.
        listed.ShouldBe(["TIA6", "TIA1", "TIA3", "TIA5", "TIA2", "TIA7", "TIA4", "TIA8"]);
    }

    [Fact]
    public async Task TheSnapshotListsThePeersFlightsThatWaitForOursDirectlyOrThroughOthersAndNoOther()
    {
        World();

        var admission = await PublishAsync();

        admission.PeerWaiters.Select(w => (w.Node, w.Code)).ShouldBe([("SE1", "SEA1"), ("SE1", "SEA2"), ("SE1", "SEA3")]);
        admission.PeerWaiters[0].Waits.ShouldBe([new QueueWait("", "TIA6")]);
        admission.PeerWaiters[2].Waits.ShouldBe([new QueueWait("SE1", "SEA2")]);

        var sequence = _state.Seq;
        await PublishAsync();
        _state.Seq.ShouldBe(sequence, "the same list adds no delta");
    }

    [Fact]
    public async Task WithNoPeerTheListIsOrderedByTheRowsAloneAsAdmissionIs()
    {
        World(withPeer: false);

        var admission = await PublishAsync();

        admission.PeerWaiters.ShouldBeEmpty();
        Listed(admission).ShouldBe(Admitted());
        Listed(null).ShouldBe(Admitted());
    }

    [Fact]
    public async Task WithTwoReposBothKeepTheGivenFlightsPlaceInItsReposLine()
    {
        // Three older flights of dir numbered ahead of the given TIA1; TIA2, numbered behind it, has a dependent. A peer's pilot flight waits for one of dir.
        static FlightRow Numbered(string code, int age, int rank) => Row(code, IssuePriority.High, age) with { QueuePlace = new QueuePlace(IssuePriority.High, rank) };
        foreach (var row in new[]
        {
            Numbered("DIR1", 90, 0) with { Repo = "dir" }, Numbered("DIR2", 89, 1) with { Repo = "dir" }, Numbered("DIR3", 88, 2) with { Repo = "dir" },
            Row("TIA1", IssuePriority.High, 3, place: 3), Numbered("TIA2", 2, 4),
            Row("TIA3", IssuePriority.High, 1, connections: ["TIA2"]) with { QueuePlace = new QueuePlace(IssuePriority.High, 5) },
        })
        {
            _state.PutFlight(row);
        }
        _fleet.Peers.Add(new MergedHoldCrossRepoTests.FakePeer("SE1") { Flights = [Row("SEA1", IssuePriority.High, 1, peers: [On("DE1", "DIR3")]) with { Repo = "pilot" }] });

        var admission = await PublishAsync();

        admission.PeerWaiters.ShouldHaveSingleItem().Repo.ShouldBe("pilot");
        var listed = Listed(admission);
        listed.ShouldBe(Admitted());
        listed.Where(c => c.StartsWith("TIA", StringComparison.Ordinal)).ShouldBe(["TIA1", "TIA2", "TIA3"]);
    }

    [Fact]
    public void AnAdmissionWrittenWithoutTheListReadsAsAnEmptyOne() =>
        System.Text.Json.JsonSerializer.Deserialize("""{"OpusCount":1,"OpusCap":3}""", PilotJsonContext.Default.AdmissionRow).ShouldNotBeNull().PeerWaiters.ShouldBeEmpty();
}
