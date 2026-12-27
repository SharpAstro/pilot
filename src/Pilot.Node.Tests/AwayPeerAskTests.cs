using System.Net.WebSockets;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>How a peer behind <see cref="AskedPeer"/> answers now.</summary>
internal enum PeerMood
{
    /// <summary>It answers every call.</summary>
    Answers,

    /// <summary>It is silent: a node read fails as a host that is off does.</summary>
    Silent,

    /// <summary>It answers its node read but refuses the grant held for it (its repos read says null).</summary>
    RefusesGrant,
}

/// <summary>A fake peer that counts its calls and answers as <see cref="Mood"/> says, over a peer that answers as the test needs.</summary>
internal sealed class AskedPeer(IFleetPeer inner) : IFleetPeer
{
    public PeerMood Mood { get; set; } = PeerMood.Silent;

    /// <summary>What a silent peer's failed read says.</summary>
    public string Error { get; set; } = "Unable to connect to the remote server";

    public int NodeCalls { get; private set; }

    private readonly List<(int Count, TaskCompletionSource Done)> _reached = [];

    /// <summary>Completes once at least <paramref name="count"/> node reads were made, so a test needs no poll.</summary>
    public Task CallsReached(int count)
    {
        lock (_reached)
        {
            if (NodeCalls >= count)
            {
                return Task.CompletedTask;
            }
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _reached.Add((count, done));
            return done.Task;
        }
    }

    public string Name => inner.Name;

    public string Endpoint => inner.Endpoint;

    public bool HasGrant => inner.HasGrant;

    public bool InFleet => inner.InFleet;

    public Task<NodeInfo> NodeAsync(CancellationToken cancellationToken)
    {
        lock (_reached)
        {
            NodeCalls++;
            foreach (var waiter in _reached.Where(w => w.Count <= NodeCalls).ToList())
            {
                _reached.Remove(waiter);
                waiter.Done.TrySetResult();
            }
        }
        return Mood == PeerMood.Silent ? Task.FromException<NodeInfo>(new WebSocketException(Error)) : inner.NodeAsync(cancellationToken);
    }

    public Task<RepoInfo[]?> ReposAsync(CancellationToken cancellationToken) =>
        Mood == PeerMood.RefusesGrant ? Task.FromResult<RepoInfo[]?>(null) : inner.ReposAsync(cancellationToken);

    public Task<FleetLoad> LoadAsync(CancellationToken cancellationToken) => inner.LoadAsync(cancellationToken);

    public Task<CommandResult> SendAsync(CommandRequest command, CancellationToken cancellationToken) => inner.SendAsync(command, cancellationToken);
}

/// <summary>A peer that answers its reads from the repos it is given and makes a flight for every create-flight.</summary>
internal sealed class StubPeer(string name, params RepoInfo[] repos) : IFleetPeer
{
    public string Name => name;

    public string Endpoint => $"{name.ToLowerInvariant()}.local:47731";

    public bool HasGrant => true;

    public List<CommandRequest> Sent { get; } = [];

    public Task<NodeInfo> NodeAsync(CancellationToken cancellationToken) => Task.FromResult(new NodeInfo
    {
        WireVersion = NodeWire.Version, Version = "0", MachineName = name, MachinePrefix = name, ProcessId = 1, StartedAt = DateTimeOffset.UnixEpoch,
        DataFolder = "/data", SocketPath = "/sock", Stream = "s", Maintenance = false, AcceptsFleetFlights = true,
    });

    public Task<RepoInfo[]?> ReposAsync(CancellationToken cancellationToken) => Task.FromResult<RepoInfo[]?>(repos);

    public Task<FleetLoad> LoadAsync(CancellationToken cancellationToken) => Task.FromResult(new FleetLoad(null, []));

    public Task<CommandResult> SendAsync(CommandRequest command, CancellationToken cancellationToken)
    {
        Sent.Add(command);
        return Task.FromResult(new CommandResult { Verb = command.Verb, Target = command.Target, Who = command.Who, Ok = true, Made = "PIL180", Seq = 1 });
    }
}

/// <summary>One peer as an IFleet, behind a real <see cref="PresenceFleet"/> whose peer has been silent past the bound, so it is away (#1890).</summary>
internal sealed class AwayRig
{
    private static readonly DateTimeOffset Noon = new(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);

    private static readonly TimeSpan Bound = TimeSpan.FromHours(1);

    private sealed class One(IFleetPeer peer) : IFleet
    {
        public IReadOnlyList<IFleetPeer> Peers() => [peer];
    }

    public List<(string Kind, string Title)> Said { get; } = [];

    public List<string> Logged { get; } = [];

    public TimerTime Clock { get; }

    public PeerPresence Presence { get; }

    public PresenceFleet Fleet { get; }

    /// <param name="peer">The peer that is away.</param>
    /// <param name="kept">Given, the peer is away only by this file, as after a restart of the node (#2211): no call failed in this life.</param>
    public AwayRig(AskedPeer peer, PeerPresenceFile? kept = null)
    {
        var clock = Clock = new TimerTime(Noon);
        kept?.Save([new KeptPeer(peer.Name, Noon - Bound - Bound, Noon - Bound, peer.Endpoint, true)]);
        Presence = new PeerPresence(clock, () => Bound, (kind, title, _) => Said.Add((kind, title)), Logged.Add, kept);
        Fleet = new PresenceFleet(new One(peer), Presence);
        if (kept is null)
        {
            Presence.Failed(peer.Name, peer.Endpoint, "Unable to connect");
            clock.Advance(Bound + TimeSpan.FromMinutes(1));
        }
        Presence.IsAway(peer.Name).ShouldBeTrue();
        if (kept is null)
        {
            Said.ShouldHaveSingleItem().Kind.ShouldBe(PeerAway.Kind);
        }
        else
        {
            Said.ShouldBeEmpty();
        }
        Said.Clear();
        Logged.Clear();
    }

    /// <summary>The peer is a peer again, said once as answering again.</summary>
    public void ShouldBeBack(string name)
    {
        Presence.IsAway(name).ShouldBeFalse();
        Said.ShouldHaveSingleItem().ShouldBe((PeerAway.Returned, $"{name} answers again"));
    }
}

/// <summary>
/// A command a person waits on asks an away peer once, within the read budget, before it judges it (#1890): a move by hand, the sweep's move
/// excepted. An answer makes the peer a peer again; a refusal is judged for what it says; silence keeps the mark after one call.
/// </summary>
public sealed class AwayPeerAskTests : FlightMoveTestsBase
{
    private (AwayRig Rig, AskedPeer Peer) AwayDe1(PeerMood mood)
    {
        var peer = new AskedPeer(_peer) { Mood = mood };
        var rig = new AwayRig(peer);
        _senderFlights.Fleet = rig.Fleet;
        return (rig, peer);
    }

    private Task<CommandResult> MoveByHand() => _senderLegs.RunAsync(new CommandRequest { Verb = Verbs.MoveFlight, Target = "flight/TIA900", Who = "tests" }, Ct);

    [Fact]
    public async Task AMoveByHandToAnAwayPeerThatAnswersMovesTheFlightThereAndClearsTheMark()
    {
        Fly(LegState.Done);
        var (rig, peer) = AwayDe1(PeerMood.Answers);

        var moved = await MoveByHand();

        moved.Ok.ShouldBeTrue(moved.Error);
        MovedAway();
        peer.NodeCalls.ShouldBe(1);
        rig.ShouldBeBack("DE1");
    }

    [Fact]
    public async Task AMoveByHandToAnAwayPeerThatAnswersButRefusesTheGrantIsRefusedForThat()
    {
        Fly(LegState.Done);
        var (rig, peer) = AwayDe1(PeerMood.RefusesGrant);

        var refused = await MoveByHand();

        refused.Ok.ShouldBeFalse();
        refused.Error.ShouldNotBeNull().ShouldContain("DE1 no longer lets this machine in: pair the two again");
        refused.Error.ShouldContain("Pair again with DE1.");
        refused.Error.ShouldNotContain("unreachable");
        refused.Error.ShouldNotContain("maintenance");
        refused.Error.ShouldNotContain("accept-fleet-flights");
        peer.NodeCalls.ShouldBe(1);
        rig.ShouldBeBack("DE1");
        _peer.Sent.ShouldBeEmpty();
    }

    [Fact]
    public async Task AMoveByHandToAnAwayPeerThatIsStillSilentIsRefusedAsUnreachableAfterOneCall()
    {
        Fly(LegState.Done);
        var (rig, peer) = AwayDe1(PeerMood.Silent);

        var refused = await MoveByHand();

        refused.Ok.ShouldBeFalse();
        refused.Error.ShouldNotBeNull().ShouldContain("DE1: unreachable since 2026-12-19 12:00 UTC, last asked 2026-12-19 13:01 UTC (Unable to connect to the remote server)");
        refused.Error.ShouldContain("try again once DE1 answers");
        refused.Error.ShouldNotContain("maintenance");
        refused.Error.ShouldNotContain("accept-fleet-flights");
        refused.Error.ShouldNotContain("pair ", Case.Insensitive);
        peer.NodeCalls.ShouldBe(1);
        // The error differs from the one logged when it went away, so one more line says so; a second ask with the same error adds none.
        rig.Logged.ShouldBe([PeerPresence.LogLine("DE1", peer.Endpoint, "Unable to connect to the remote server")]);
        rig.Presence.IsAway("DE1").ShouldBeTrue();
        rig.Said.ShouldBeEmpty();
        _peer.Sent.ShouldBeEmpty();
    }

    // #2211: after a restart the peer is away only by what the file kept, and a command a person waits on still asks it once.
    [Fact]
    public async Task AMoveByHandAsksAPeerAwayOnlyByTheKeptFileOnce()
    {
        Fly(LegState.Done);
        var peer = new AskedPeer(_peer) { Mood = PeerMood.Answers };
        var folder = Directory.CreateTempSubdirectory("p2k-");
        try
        {
            var rig = new AwayRig(peer, new PeerPresenceFile(PeerPresenceFile.FileIn(folder.FullName)));
            _senderFlights.Fleet = rig.Fleet;

            var moved = await MoveByHand();

            moved.Ok.ShouldBeTrue(moved.Error);
            MovedAway();
            peer.NodeCalls.ShouldBe(1);
            rig.ShouldBeBack("DE1");
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task TheSweepsMoveNeverCallsAnAwayPeer()
    {
        Fly(LegState.Done);
        SenderMaintenance(true);
        var (rig, peer) = AwayDe1(PeerMood.Answers);

        var (movedTo, failure) = await _senderLegs.MoveAsync(Code, Ct, sweep: true);

        (movedTo, failure).ShouldBe((null, null));
        peer.NodeCalls.ShouldBe(0);
        rig.Presence.IsAway("DE1").ShouldBeTrue();
        StayedQuietly();
    }
}

/// <summary>Create-flight routing in maintenance asks an away peer once and routes to it when it answers (#1890).</summary>
public sealed class AwayPeerAskTestsRouting : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string GitHub = "SharpAstro/tianwen";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "p2a-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly NodeState _state = new(new InMemoryJournal(), TimeProvider.System);
    private readonly SeededRepos _repos;
    private readonly RoleModels _models = new(null);
    private readonly FlightCommander _flights;

    public AwayPeerAskTestsRouting()
    {
        _repos = new SeededRepos(_root);
        _repos.Seed("tianwen", $"https://github.com/{GitHub}.git", withOrigin: true);
        _flights = new FlightCommander(_state, _repos.Planes(), TimeProvider.System) { Models = _models, Machine = "SE1" };
        _models.Apply(NodeSettings.With(new NodeSettings(), NodeSettings.MaintenanceKey, ["on"]).Settings.ShouldNotBeNull());
    }

    public void Dispose() => _repos.Dispose();

    [Fact]
    public async Task ACreateFlightInMaintenanceGoesToAnAwayPeerThatNowAnswers()
    {
        var stub = new StubPeer("DE1", new RepoInfo { Name = "tianwen", Path = "D:/src/tianwen", GitHub = GitHub });
        var peer = new AskedPeer(stub) { Mood = PeerMood.Answers };
        var rig = new AwayRig(peer);
        _flights.Fleet = rig.Fleet;

        var result = await _flights.RunAsync(new CommandRequest { Verb = Verbs.CreateFlight, Target = Verbs.RepoTarget(Path.Combine(_root, "tianwen")), Args = ["1611", "Parser"], Who = "tests" }, Ct);

        result.Ok.ShouldBeTrue(result.Error);
        result.Way.ShouldBe("PIL180 is flying on DE1: SE1 is in maintenance");
        stub.Sent.ShouldHaveSingleItem().Target.ShouldBe("repo/D:/src/tianwen");
        peer.NodeCalls.ShouldBe(1);
        rig.ShouldBeBack("DE1");
    }
}

/// <summary>A follow-up flight whose repo only an away peer holds is made on it once it answers (#1890).</summary>
public sealed class AwayPeerAskTestsFollowUp : PackageWaitTestsBase
{
    [Fact]
    public async Task AFollowUpFlightIsMadeOnAnAwayPeerThatNowAnswers()
    {
        var stub = new StubPeer("DE1", new RepoInfo { Name = "ghostapp", Path = "D:/src/ghostapp", GitHub = "SharpAstro/ghostapp" });
        var peer = new AskedPeer(stub) { Mood = PeerMood.Answers };
        var rig = new AwayRig(peer);
        var node = NewRig();
        node.Flights.Machine = "SE1";
        (await Drive(node, Verbs.CreateFlight, Verbs.RepoTarget(Repo), "1", "Issue 1")).Ok.ShouldBeTrue();
        node.State.PutFlight(Flight(node, "TIA1") with { RepoFollowUps = [new CrossRepoFollowUp { Repo = "SharpAstro/ghostapp", Issue = 9, Title = "Use the new thing", At = Start }] });
        node.Flights.Fleet = rig.Fleet;
        _github.UnclonedRepos.Add("ghostapp");

        await LandProducer(node);

        stub.Sent.ShouldHaveSingleItem().Target.ShouldBe("repo/D:/src/ghostapp");
        var row = Flight(node, "TIA1").RepoFollowUps.ShouldHaveSingleItem();
        (row.Flight, row.Node).ShouldBe(("PIL180", "DE1"));
        peer.NodeCalls.ShouldBe(1);
        rig.ShouldBeBack("DE1");
    }
}
