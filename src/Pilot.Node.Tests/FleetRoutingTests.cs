using Pilot.Commands;
using System.Diagnostics;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A create-flight at a node in maintenance goes to a willing node of the fleet (#177): one that takes fleet flights, is not in
/// maintenance, is reached with a grant, and has a checkout of the repo's GitHub remote; the one with the most 5-hour headroom
/// then the fewest flights in the air. With none, it is refused, each node named with why it did not qualify.
/// </summary>
public sealed class FleetRoutingTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string GitHub = "SharpAstro/tianwen";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "p2f-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly NodeState _state = new(new InMemoryJournal(), TimeProvider.System);
    private readonly SeededRepos _repos;
    private readonly RoleModels _models = new(null);
    private readonly FakeFleet _fleet = new();
    private readonly FlightCommander _flights;

    public FleetRoutingTests()
    {
        _repos = new SeededRepos(_root);
        // The remote stays GitHub's (a peer's checkout is told apart by it), but a fetch or a plane's base comes from a local bare copy (#462).
        _repos.Seed("tianwen", $"https://github.com/{GitHub}.git", withOrigin: true);
        _flights = new FlightCommander(_state, _repos.Planes(), TimeProvider.System) { Models = _models, Machine = "SE1", Fleet = _fleet };
        Maintenance(true);
    }

    private string Repo => Path.Combine(_root, "tianwen");

    public void Dispose() => _repos.Dispose();

    private void Maintenance(bool on) =>
        _models.Apply(NodeSettings.With(new NodeSettings(), NodeSettings.MaintenanceKey, [on ? "on" : "off"]).Settings.ShouldNotBeNull());

    private Task<CommandResult> Create(params string[] args) =>
        _flights.RunAsync(new CommandRequest { Verb = Verbs.CreateFlight, Target = Verbs.RepoTarget(Repo), Args = args, Who = "tests" }, Ct);

    private static FakePeer Willing(string name, double used = 10, int flying = 0, string checkout = "/work/tianwen") => new(name)
    {
        AcceptsFleetFlights = true,
        Usage = new UsageRow { ReadAt = DateTimeOffset.UtcNow, FiveHour = new UsageWindow { UsedPercent = used, ResetsAt = DateTimeOffset.UtcNow.AddHours(2) } },
        Flights = [.. Enumerable.Range(0, flying).Select(i => Flight($"{name}{i}"))],
        Repos = [new RepoInfo { Name = "tianwen", Path = checkout, GitHub = GitHub }],
    };

    private static FakePeer NoCheckout(string name)
    {
        var peer = Willing(name);
        peer.Repos = [new RepoInfo { Name = "other", Path = "/work/other", GitHub = "SharpAstro/other" }];
        return peer;
    }

    private static FlightRow Flight(string code) => new()
    {
        Code = code, Repo = "tianwen", RepoPath = "/work/tianwen", Issue = 1, Branch = $"flight/{code}", Worktree = $"/work/{code}", Base = "origin/main",
        State = FlightState.Flying, CreatedAt = DateTimeOffset.UtcNow,
    };

    [Fact]
    public async Task ARoutedFlightIsMadeOnTheWillingPeerWithItsOwnCheckoutAndSaysWhere()
    {
        var peer = Willing("DE1", checkout: "D:/src/tianwen");
        _fleet.Peers.Add(peer);

        var result = await Create("1611", "Parser", "fix");

        result.Ok.ShouldBeTrue(result.Error);
        result.Made.ShouldBe("PIL180");
        result.Way.ShouldBe("PIL180 is flying on DE1: SE1 is in maintenance");
        var sent = peer.Sent.ShouldHaveSingleItem();
        (sent.Verb, sent.Target, sent.Who).ShouldBe((Verbs.CreateFlight, "repo/D:/src/tianwen", "tests"));
        sent.Args.ShouldBe(["#1611", "Parser", "fix"]);
        _state.Flights().ShouldBeEmpty();
        var card = _state.Cards().ShouldHaveSingleItem();
        (card.Bin, card.Kind, card.Title).ShouldBe((CardBin.Handled, FlightCommander.RoutedKind, "PIL180 is flying on DE1: SE1 is in maintenance"));
    }

    [Fact]
    public async Task ARoutedBareNumberIsSentAsTheItemThisNodeResolvedItToSoThePeersSettingsCannotReadItDifferently()
    {
        var peer = Willing("DE1");
        _fleet.Peers.Add(peer);
        var withTracker = NodeSettings.With(new NodeSettings(), NodeSettings.MaintenanceKey, ["on"]).Settings.ShouldNotBeNull();
        _models.Apply(NodeSettings.With(withTracker, "repo-trackers", ["tianwen=shortcut"]).Settings.ShouldNotBeNull());

        (await Create("101645", "Story")).Ok.ShouldBeTrue();
        peer.Sent.ShouldHaveSingleItem().Args.ShouldBe(["sc-101645", "Story"]);

        peer.Sent.Clear();
        _models.Apply(NodeSettings.With(withTracker, "repo-trackers", ["tianwen=github"]).Settings.ShouldNotBeNull());
        (await Create("42")).Ok.ShouldBeTrue();
        peer.Sent.ShouldHaveSingleItem().Args.ShouldBe(["#42"]);
    }

    [Fact]
    public async Task TheMostHeadroomWinsThenTheFewestFlightsInTheAir()
    {
        var busy = Willing("AA1", used: 20, flying: 3);
        var idle = Willing("BB1", used: 20, flying: 1);
        var roomy = Willing("CC1", used: 5, flying: 9);
        var tight = Willing("DD1", used: 90, flying: 0);
        _fleet.Peers.AddRange([busy, idle, tight, roomy]);

        (await Create("7")).Way.ShouldBe("PIL180 is flying on CC1: SE1 is in maintenance");
        roomy.Sent.Count.ShouldBe(1);

        _fleet.Peers.Remove(roomy);
        (await Create("7")).Way.ShouldBe("PIL180 is flying on BB1: SE1 is in maintenance");

        _fleet.Peers.Remove(idle);
        (await Create("7")).Way.ShouldBe("PIL180 is flying on AA1: SE1 is in maintenance");

        _fleet.Peers.Remove(busy);
        (await Create("7")).Way.ShouldBe("PIL180 is flying on DD1: SE1 is in maintenance");
    }

    [Fact]
    public async Task WithNoWillingNodeItIsRefusedNamingEachNodeAndWhy()
    {
        var inMaintenance = Willing("AA1");
        inMaintenance.Maintenance = true;
        var unwilling = Willing("BB1");
        unwilling.AcceptsFleetFlights = false;
        var unreachable = Willing("CC1");
        unreachable.Unreachable = true;
        var ungranted = new FakePeer("DD1") { Granted = false };
        var noToken = new FakePeer("EE1") { HasToken = false };
        var noCheckout = NoCheckout("FF1");
        _fleet.Peers.AddRange([inMaintenance, unwilling, unreachable, ungranted, noToken, noCheckout]);

        var result = await Create("1611");

        result.Ok.ShouldBeFalse();
        result.Error.ShouldBe("SE1 is in maintenance: it takes no new flights, and no node of the fleet takes it either: "
            + "AA1: in maintenance; BB1: not willing (accept-fleet-flights is off); CC1: unreachable (connection refused); DD1 no longer lets this machine in: pair the two again; "
            + $"EE1: no grant; FF1: no checkout of {GitHub}. "
            + $"Pair again with DD1; take AA1 out of maintenance; turn accept-fleet-flights on for BB1; try again once CC1 answers; clone {GitHub} on FF1.");
        foreach (var peer in _fleet.Peers.Cast<FakePeer>())
        {
            peer.Sent.ShouldBeEmpty();
        }
        _state.Flights().ShouldBeEmpty();
    }

    [Fact]
    public async Task ARefusalNamesEveryNodeWithItsOwnReason()
    {
        var reasons = new (FakePeer Peer, string Reason)[]
        {
            (new FakePeer("AA1") { Maintenance = true, AcceptsFleetFlights = true }, "AA1: in maintenance"),
            (new FakePeer("BB1"), "BB1: not willing (accept-fleet-flights is off)"),
            (new FakePeer("CC1") { Unreachable = true }, "CC1: unreachable (connection refused)"),
            (new FakePeer("DD1") { Granted = false }, "DD1 no longer lets this machine in: pair the two again"),
            (new FakePeer("EE1") { HasToken = false }, "EE1: no grant"),
            (NoCheckout("FF1"), $"FF1: no checkout of {GitHub}"),
        };
        _fleet.Peers.AddRange(reasons.Select(r => r.Peer));

        var error = (await Create("1611")).Error.ShouldNotBeNull();

        foreach (var (_, reason) in reasons)
        {
            error.ShouldContain(reason);
        }
    }

    [Fact]
    public async Task APeerThatRefusesTheFlightLeavesItToTheNextOne()
    {
        var first = Willing("AA1", used: 1);
        first.Refuse = "no room in its plane folder";
        var second = Willing("BB1", used: 50);
        _fleet.Peers.AddRange([first, second]);

        (await Create("9")).Way.ShouldBe("PIL180 is flying on BB1: SE1 is in maintenance");
        first.Sent.Count.ShouldBe(1);

        _fleet.Peers.Remove(second);
        var refused = (await Create("9")).Error.ShouldNotBeNull();
        refused.ShouldContain("AA1: refused it (no room in its plane folder)");
    }

    [Fact]
    public async Task ANodeWithNoPeerStillRefusesWithTheMaintenanceReasonAlone()
    {
        (await Create("1611")).Error.ShouldBe("SE1 is in maintenance: it takes no new flights");
    }

    [Fact]
    public async Task ANodeNotInMaintenanceNeverRoutes()
    {
        Maintenance(false);
        // A plane is made from origin's main: without the GitHub remote the repo has no network to wait on.
        _repos.Run(Repo, "remote", "remove", "origin");
        var peer = Willing("DE1");
        _fleet.Peers.Add(peer);

        var result = await Create("1611", "Parser");

        result.Ok.ShouldBeTrue(result.Error);
        result.Way.ShouldBeNull();
        result.Made.ShouldBe("TIA1611");
        peer.Sent.ShouldBeEmpty();
        _state.Flights().ShouldHaveSingleItem().Code.ShouldBe("TIA1611");
        _state.Cards().ShouldBeEmpty();
    }

    [Fact]
    public void AWindowThatHasResetIsAllHeadroomAndNoFiguresIsNone()
    {
        var now = DateTimeOffset.UtcNow;
        UsageRow Row(double used, DateTimeOffset resets) => new() { ReadAt = now, FiveHour = new UsageWindow { UsedPercent = used, ResetsAt = resets } };

        FleetChoice.HeadroomOf(Row(30, now.AddHours(1)), now).ShouldBe(70);
        FleetChoice.HeadroomOf(Row(95, now.AddMinutes(-1)), now).ShouldBe(100);
        FleetChoice.HeadroomOf(null, now).ShouldBeNull();
        FleetChoice.HeadroomOf(new UsageRow { ReadAt = now }, now).ShouldBeNull();
    }

    [Fact]
    public void APeerWithNoFiguresRanksAfterOneWithSome()
    {
        var verdicts = FleetChoice.Judge(
        [
            new FleetPeerFacts("AA1", true, true, false, true, "/a", null, 0),
            new FleetPeerFacts("BB1", true, true, false, true, "/b", 3, 5),
        ], GitHub);

        verdicts.Select(v => v.Name).ShouldBe(["BB1", "AA1"]);
        verdicts.ShouldAllBe(v => v.Reason == null);
    }

    [Fact]
    public async Task ARoutedCreateWithAfterSkipsAPeerBelowTheWireThatTakesItAndNamesItAmongTheRefusals()
    {
        var old = Willing("DE1");
        old.Wire = AfterFlagWire.MinWire - 1;
        _fleet.Peers.Add(old);

        var result = await Create("1611", "Parser", $"{Verbs.AfterFlag}=PIL6");

        result.Ok.ShouldBeFalse();
        result.Error.ShouldNotBeNull().ShouldContain("DE1: runs an older pilot");
        old.Sent.ShouldBeEmpty();
    }

    [Fact]
    public async Task ARoutedCreateWithAfterGoesToACurrentPeerWithTheFlagKept()
    {
        var current = Willing("DE1");
        current.Wire = AfterFlagWire.MinWire;
        _fleet.Peers.Add(current);

        (await Create("1611", "Parser", $"{Verbs.AfterFlag}=PIL6")).Ok.ShouldBeTrue();

        current.Sent.ShouldHaveSingleItem().Args.ShouldBe(["#1611", "Parser", $"{Verbs.AfterFlag}=PIL6"]);
    }

    [Fact]
    public async Task APeerThatMadeTheFlightButAnsweredLateIsAskedAgainByTheSameIdAndSaysItsCode()
    {
        var late = Willing("DE1");
        var other = Willing("AA1", used: 50);
        var calls = 0;
        late.Behave = command => ++calls == 1
            ? throw new PeerAnswerLateException("DE1", TimeSpan.FromSeconds(30))
            : new CommandResult { Verb = command.Verb, Target = command.Target, Who = command.Who, Ok = true, Made = "PIL2003", Seq = 1 };
        _fleet.Peers.AddRange([late, other]);

        var result = await Create("1611", "Parser");

        result.Ok.ShouldBeTrue(result.Error);
        result.Made.ShouldBe("PIL2003");
        result.Way.ShouldBe("PIL2003 is flying on DE1: SE1 is in maintenance");
        late.Sent.Count.ShouldBe(2);
        late.Sent.Select(s => s.RequestId).Distinct().ShouldHaveSingleItem().ShouldEndWith("@DE1");
        other.Sent.ShouldBeEmpty();
    }

    [Fact]
    public async Task APeerSilentOnBothTriesIsSaidToHaveTakenItAndNoOtherNodeIsSentIt()
    {
        var silent = Willing("DE1");
        var other = Willing("AA1", used: 50);
        silent.Behave = _ => throw new PeerAnswerLateException("DE1", TimeSpan.FromSeconds(30));
        _fleet.Peers.AddRange([silent, other]);

        var result = await Create("1611", "Parser");

        result.Ok.ShouldBeFalse();
        result.Error.ShouldNotBeNull().ShouldContain("DE1 took create-flight and has not answered within 60 s");
        result.Error.ShouldContain("pilot status --node DE1");
        result.Error.ShouldNotContain("unreachable");
        silent.Sent.Count.ShouldBe(2);
        other.Sent.ShouldBeEmpty();
    }

    [Fact]
    public async Task AWaitingAnswerReadsAsStillRunningAndNoOtherNodeIsSentIt()
    {
        var slow = Willing("DE1");
        var other = Willing("AA1", used: 50);
        slow.Behave = command => new CommandResult { Verb = command.Verb, Target = command.Target, Who = command.Who, Ok = true, Waiting = "still running", Seq = 1 };
        _fleet.Peers.AddRange([slow, other]);

        var result = await Create("1611", "Parser");

        result.Ok.ShouldBeFalse();
        result.Error.ShouldNotBeNull().ShouldContain("still making it");
        result.Error.ShouldContain("pilot status --node DE1");
        result.Error.ShouldNotContain("refused it");
        slow.Sent.ShouldHaveSingleItem();
        other.Sent.ShouldBeEmpty();
    }

    [Fact]
    public async Task APeerWhoseConnectionIsRefusedAtSendIsUnreachableAndTheNextNodeIsTried()
    {
        var down = Willing("DE1");
        var next = Willing("AA1", used: 50);
        down.Behave = _ => throw new PeerNeverDeliveredException("DE1", "connection refused");
        _fleet.Peers.AddRange([down, next]);

        var result = await Create("1611", "Parser");

        result.Ok.ShouldBeTrue(result.Error);
        result.Way.ShouldBe("PIL180 is flying on AA1: SE1 is in maintenance");
        down.Sent.ShouldHaveSingleItem();
    }

    private sealed class FakeFleet : IFleet
    {
        public List<IFleetPeer> Peers { get; } = [];

        IReadOnlyList<IFleetPeer> IFleet.Peers() => [.. Peers];
    }

    private sealed class FakePeer(string name) : IFleetPeer
    {
        public string Name => name;

        public string Endpoint => $"{name.ToLowerInvariant()}.local:47731";

        public bool HasToken { get; init; } = true;

        public bool HasGrant => HasToken;

        public bool Granted { get; init; } = true;

        public bool Unreachable { get; set; }

        public bool Maintenance { get; set; }

        public bool AcceptsFleetFlights { get; set; }

        public UsageRow? Usage { get; init; }

        public FlightRow[] Flights { get; init; } = [];

        public PrReviewRow[] PrReviews { get; init; } = [];

        public RepoInfo[] Repos { get; set; } = [];

        public string? Refuse { get; set; }

        public int Wire { get; set; } = NodeWire.Version;

        public List<CommandRequest> Sent { get; } = [];

        private void Reach()
        {
            if (Unreachable)
            {
                throw new HttpRequestException(HttpRequestError.ConnectionError, "connection refused");
            }
        }

        public Task<NodeInfo> NodeAsync(CancellationToken cancellationToken)
        {
            Reach();
            return Task.FromResult(new NodeInfo
            {
                WireVersion = Wire, Version = "0", MachineName = name, MachinePrefix = name, ProcessId = 1, StartedAt = DateTimeOffset.UtcNow,
                DataFolder = "/data", SocketPath = "/sock", Stream = "s", Maintenance = Maintenance, AcceptsFleetFlights = AcceptsFleetFlights,
            });
        }

        public Task<RepoInfo[]?> ReposAsync(CancellationToken cancellationToken)
        {
            Reach();
            return Task.FromResult(Granted ? Repos : null);
        }

        public Task<FleetLoad> LoadAsync(CancellationToken cancellationToken)
        {
            Reach();
            return Task.FromResult(new FleetLoad(Usage, Flights, PrReviews));
        }

        /// <summary>When set, answers (or throws for) each send, in place of the plain answer.</summary>
        public Func<CommandRequest, CommandResult>? Behave { get; set; }

        public Task<CommandResult> SendAsync(CommandRequest command, CancellationToken cancellationToken)
        {
            Reach();
            Sent.Add(command);
            if (Behave is { } behave)
            {
                return Task.FromResult(behave(command));
            }
            return Task.FromResult(new CommandResult
            {
                Verb = command.Verb, Target = command.Target, Who = command.Who, Ok = Refuse is null, Error = Refuse, Made = Refuse is null ? "PIL180" : null, Seq = 1,
            });
        }
    }
}
