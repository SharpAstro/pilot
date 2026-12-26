using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A flight made with <c>--after &lt;code&gt;</c> (PIL1853) is born Held on that flight: connected and settled in the one write that makes its row, its planner kept
/// Queued by the PIL1222 wait until the flight before has landed, and then started by the sweep. An unknown code or a cycle with <c>--unblocks</c> makes nothing.
/// The node's own state, fake workers, fake git, a fake fleet and a fake clock; no real process.
/// </summary>
public sealed class ChainOnCreateTests : LegHoldTestsBase
{
    private const string GitHub = "SharpAstro/tianwen";

    private readonly Fleet _fleet = new();

    public ChainOnCreateTests()
    {
        // As NodeApp wires it: the create runs plan-flight on the new flight, as whoever made it.
        _flights.Plan = (code, who, token) =>
            _legs.RunAsync(new CommandRequest { Verb = Verbs.PlanFlight, Target = Verbs.FlightTarget(code), Who = who }, token);
        _flights.HoldForUnblocker = _legs.HoldForUnblockerAsync;
        _flights.Fleet = _fleet;
        _legs.Models = new RoleModels(null);
    }

    private FlightRow Row(string code) => _state.Flights().Single(f => f.Code == code);

    private async Task<CommandResult> Create(int issue, params string[] flags)
    {
        var result = await _flights.RunAsync(new CommandRequest { Verb = Verbs.CreateFlight, Target = Verbs.RepoTarget(Repo), Args = [issue.ToString(), "Work", .. flags], Who = "tests" }, Ct);
        await _flights.WhenAdvancedAsync();
        return result;
    }

    private Task<CommandResult> Land(string code) =>
        _flights.RunAsync(new CommandRequest { Verb = Verbs.Land, Target = Verbs.FlightTarget(code), Who = "tests" }, Ct);

    private static bool Planning(FakeWorkers workers, string code) => workers.Started.Any(w => w.Name == $"du1-{code.ToLowerInvariant()}-plan");

    [Fact]
    public async Task AFlightMadeAfterAnotherIsHeldAtBirthWithItsPlannerQueuedAndStartsItOnceTheOtherHasLanded()
    {
        (await Create(1)).Ok.ShouldBeTrue();

        var made = await Create(2, $"{Verbs.AfterFlag}=TIA1");

        made.Ok.ShouldBeTrue(made.Error);
        made.Made.ShouldBe("TIA2");
        var held = Row("TIA2");
        held.State.ShouldBe(FlightState.Held);
        held.Connections.ShouldBe(["TIA1"]);
        held.Title.ShouldBe("Work");
        // The flag is no title word, and nothing of the flight starts: its planner is answered in words and waits.
        held.Queued.ShouldBe("TIA2 waits for TIA1: its planner starts when that has landed");
        Planning(_workers, "TIA1").ShouldBeTrue();
        Planning(_workers, "TIA2").ShouldBeFalse();
        await _legs.AdvanceAllAsync(Ct);
        Planning(_workers, "TIA2").ShouldBeFalse();

        (await Land("TIA1")).Ok.ShouldBeTrue();
        Row("TIA2").State.ShouldBe(FlightState.Flying);
        await _legs.AdvanceAllAsync(Ct);

        Planning(_workers, "TIA2").ShouldBeTrue();
        Row("TIA2").Queued.ShouldBeNull();
    }

    [Fact]
    public async Task ACodeNoFlightHasMakesNothing()
    {
        (await Create(1)).Ok.ShouldBeTrue();
        var before = _state.Flights().Length;

        var made = await Create(2, $"{Verbs.AfterFlag}=NOPE9");

        made.Ok.ShouldBeFalse();
        made.Error.ShouldNotBeNull().ShouldContain("NOPE9");
        _state.Flights().Length.ShouldBe(before);
        _state.Flights().ShouldNotContain(f => f.Issue == 2);
        Directory.Exists(Path.Combine(Repo, ".claude", "worktrees", "tia2")).ShouldBeFalse();
        Planning(_workers, "TIA2").ShouldBeFalse();
    }

    [Fact]
    public async Task AnEmptyCodeIsRefusedInWords()
    {
        var made = await Create(1, $"{Verbs.AfterFlag}=");

        made.Ok.ShouldBeFalse();
        made.Error.ShouldNotBeNull().ShouldContain("takes the code of the flight to wait for");
        _state.Flights().ShouldBeEmpty();
    }

    [Fact]
    public async Task AFlightOfAPeerHoldsTheNewFlightAsAPeerConnectionAndNamesTheNode()
    {
        (await Create(1)).Ok.ShouldBeTrue();
        // The peer is matched by the repo's GitHub remote: a line in the checkout's config, as git writes it, with no process.
        File.AppendAllText(Path.Combine(Repo, ".git", "config"), $"[remote \"origin\"]\n\turl = https://github.com/{GitHub}.git\n");
        _fleet.Peers.Add(new Peer("DE1") { Flights = [Theirs("PIL294", 294, FlightState.Flying)], GitHubRepo = GitHub });

        var made = await Create(2, $"{Verbs.AfterFlag}=PIL294");

        made.Ok.ShouldBeTrue(made.Error);
        var held = Row("TIA2");
        held.State.ShouldBe(FlightState.Held);
        held.Connections.ShouldBeEmpty();
        var wait = held.PeerConnections.ShouldHaveSingleItem();
        (wait.Code, wait.Node).ShouldBe(("PIL294", "DE1"));
        held.Queued.ShouldNotBeNull().ShouldContain("PIL294");
        Planning(_workers, "TIA2").ShouldBeFalse();
    }

    [Fact]
    public async Task AFlightOfAPeerThatHasLandedIsNothingToWaitFor()
    {
        (await Create(1)).Ok.ShouldBeTrue();
        File.AppendAllText(Path.Combine(Repo, ".git", "config"), $"[remote \"origin\"]\n\turl = https://github.com/{GitHub}.git\n");
        _fleet.Peers.Add(new Peer("DE1") { Flights = [Theirs("PIL294", 294, FlightState.Landed)], GitHubRepo = GitHub });

        (await Create(2, $"{Verbs.AfterFlag}=PIL294")).Ok.ShouldBeTrue();

        var row = Row("TIA2");
        row.State.ShouldBe(FlightState.Flying);
        row.Connections.ShouldBeEmpty();
        row.PeerConnections.ShouldBeEmpty();
        Planning(_workers, "TIA2").ShouldBeTrue();
    }

    [Fact]
    public async Task AFlightThatHasLandedIsNothingToWaitForAndTheNewFlightFliesAtOnce()
    {
        (await Create(1)).Ok.ShouldBeTrue();
        (await Land("TIA1")).Ok.ShouldBeTrue();

        var made = await Create(2, $"{Verbs.AfterFlag}=TIA1");

        made.Ok.ShouldBeTrue(made.Error);
        var row = Row("TIA2");
        row.State.ShouldBe(FlightState.Flying);
        row.Connections.ShouldBeEmpty();
        Planning(_workers, "TIA2").ShouldBeTrue();
        row.Queued.ShouldBeNull();
    }

    [Fact]
    public async Task WaitingForTheFlightWhoseLegItUnblocksIsRefusedAsACycleBeforeAnythingIsMade()
    {
        await FlyingParser();
        var job = L("parser").WorkerJob.ShouldNotBeNull();

        var made = await Create(2, $"{Verbs.UnblocksFlag}=TIA1/parser", $"{Verbs.AfterFlag}=TIA1");

        made.Ok.ShouldBeFalse();
        made.Error.ShouldNotBeNull().ShouldContain("neither would leave");
        _state.Flights().ShouldNotContain(f => f.Issue == 2);
        _workers.Stopped.ShouldNotContain(job);
        L("parser").State.ShouldBe(LegState.Flying);
        Row("TIA1").Connections.ShouldBeEmpty();
    }

    [Fact]
    public async Task AnUnblockerMayWaitForAnotherFlightThatDoesNotWaitForTheHolder()
    {
        await FlyingParser();
        _state.PutFlight(Row("TIA1") with { Code = "TIA7", Issue = 7, Branch = "flight/tia7", Worktree = Path.Combine(Repo, "TIA7") });

        var made = await Create(2, $"{Verbs.UnblocksFlag}=TIA1/parser", $"{Verbs.AfterFlag}=TIA7");

        made.Ok.ShouldBeTrue(made.Error);
        var code = made.Made.ShouldNotBeNull();
        Row(code).Connections.ShouldBe(["TIA7"]);
        Row(code).State.ShouldBe(FlightState.Held);
        Row("TIA1").Connections.ShouldBe([code]);
    }

    private static FlightRow Theirs(string code, int issue, FlightState state) => new()
    {
        Code = code, Repo = "tianwen", RepoPath = "D:/src/tianwen", Issue = issue, Branch = $"flight/{code.ToLowerInvariant()}", Worktree = $"D:/src/tianwen/.claude/worktrees/{code.ToLowerInvariant()}",
        Base = "origin/main", State = state, CreatedAt = DateTimeOffset.UtcNow,
    };

    private sealed class Fleet : IFleet
    {
        public List<IFleetPeer> Peers { get; } = [];

        IReadOnlyList<IFleetPeer> IFleet.Peers() => [.. Peers];
    }

    private sealed class Peer(string name) : IFleetPeer
    {
        public string Name => name;

        public string Endpoint => $"{name.ToLowerInvariant()}.local:47731";

        public bool HasGrant => true;

        public bool InFleet => true;

        public FlightRow[] Flights { get; init; } = [];

        public required string GitHubRepo { get; init; }

        public Task<NodeInfo> NodeAsync(CancellationToken cancellationToken) => Task.FromResult(new NodeInfo
        {
            WireVersion = NodeWire.Version, Version = "0", MachineName = name, MachinePrefix = name, ProcessId = 1, StartedAt = DateTimeOffset.UtcNow,
            DataFolder = "/data", SocketPath = "/sock", Stream = "s",
        });

        public Task<RepoInfo[]?> ReposAsync(CancellationToken cancellationToken) =>
            Task.FromResult<RepoInfo[]?>([new RepoInfo { Name = "tianwen", Path = "D:/src/tianwen", GitHub = GitHubRepo }]);

        public Task<FleetLoad> LoadAsync(CancellationToken cancellationToken) => Task.FromResult(new FleetLoad(null, Flights));

        public Task<CommandResult> SendAsync(CommandRequest command, CancellationToken cancellationToken) =>
            Task.FromResult(new CommandResult { Verb = command.Verb, Target = command.Target, Who = command.Who, Seq = 0, Ok = false, Error = "nothing archived here" });
    }
}
