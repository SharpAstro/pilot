using Pilot.Commands;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A flight's needs follow it when it moves (#255): <c>pilot flight move &lt;code&gt; [&lt;node&gt;]</c>, the maintenance sweep and a reboot's move go only to a node that
/// meets them and whose taints they tolerate, and the receiver checks its own labels and records the placement. In memory, as <see cref="FlightMoveTests1"/>: two nodes
/// (SE1 sends, DE1 receives, a third that only answers is a stub), fake git, no process and no wait.
/// </summary>
public sealed class MoveByNeedTests : FlightMoveTestsBase
{
    private const string Need = "data/star-removal";
    private const string Label = "data/star-removal=C:/temp/e2";

    /// <summary>DE1's labels and taints, as its own settings hold them and as it tells its peers.</summary>
    private void De1(string[]? labels = null, string[]? taints = null)
    {
        _peer.Labels = labels ?? [];
        _peer.Taints = taints ?? [];
        _models.Apply(NodeSettings.With(new NodeSettings { Labels = labels, Taints = taints }, NodeSettings.AcceptFleetFlightsKey, ["on"]).Settings.ShouldNotBeNull());
    }

    /// <summary>The flight on SE1 as placed there for a need: a pushed branch, an open PR, its legs and an open card.</summary>
    private void FlyNeeding(string[] needs, bool unpushedCommit = false)
    {
        Fly(LegState.Done, unpushedCommit);
        _sender.PutFlight(OnSender with
        {
            PullRequest = 41, PullRequestUrl = $"https://github.com/{GitHub}/pull/41",
            Placement = needs.Length == 0 ? null : new FlightPlacement { Node = "SE1", Needs = needs, Source = FlightPlacement.NeedsOption },
        });
    }

    private Task<CommandResult> Move(string? to = null) =>
        _senderLegs.RunAsync(new CommandRequest { Verb = Verbs.MoveFlight, Target = "flight/TIA900", Args = to is null ? [] : [$"{Verbs.ToFlag}={to}"], Who = "tests" }, Ct);

    private Stub Other(string name = "AB2", string[]? labels = null)
    {
        var other = new Stub(name) { Labels = labels ?? [] };
        _senderFlights.Fleet = new MoveFleet(_peer, other);
        return other;
    }

    [Fact]
    public async Task MoveWithANodeNamedHandsTheFlightItsBranchPrLegsAndOpenCardsToThatNodeOnly()
    {
        FlyNeeding([Need]);
        De1([Label]);
        var other = Other(labels: [Label]);
        var pushed = OriginHead();

        var result = await Move("DE1");

        result.Ok.ShouldBeTrue(result.Error);
        MovedAway();
        other.Sent.ShouldBeEmpty();
        _peer.Sent.ShouldHaveSingleItem();
        var there = _state.Flights().Single();
        (there.PullRequest, there.Branch).ShouldBe((41, Branch));
        OriginHead().ShouldBe(pushed);
        _state.Legs(Code).Select(l => l.Name).ShouldBe(["parser", "render"]);
        _state.Cards(openOnly: true).ShouldContain(c => c.Kind == "next-step" && c.Subject == "flight/TIA900");
    }

    [Fact]
    public async Task ANamedNodeThatMissesANeedIsRefusedNamingTheLabelBeforeAnythingIsPushed()
    {
        FlyNeeding([Need], unpushedCommit: true);
        De1();
        var before = OriginHead();

        var result = await Move("DE1");

        result.Ok.ShouldBeFalse();
        result.Error.ShouldNotBeNull().ShouldContain($"DE1: no label {Need}");
        _peer.Sent.ShouldBeEmpty();
        OriginHead().ShouldBe(before, "the plane's own commit was not pushed: the node was judged first");
        StayedWith(result.Error);
    }

    [Fact]
    public async Task ANamedNodeNoOneKnowsIsRefusedBeforeTheLockAndNothingIsSent()
    {
        FlyNeeding([Need]);
        De1([Label]);

        var result = await Move("ZZ9");

        result.Ok.ShouldBeFalse();
        result.Error.ShouldNotBeNull().ShouldContain("no such node ZZ9 among DE1");
        _peer.Sent.ShouldBeEmpty();
        _sender.Cards().ShouldNotContain(c => c.Kind == LegCommander.MoveFailedKind);
        OnSender.State.ShouldBe(FlightState.Flying);
    }

    [Fact]
    public async Task WithNoNodeNamedTheBestWillingNodeThatMeetsTheNeedsIsChosen()
    {
        FlyNeeding([Need]);
        De1([Label]);
        var other = Other();

        var result = await Move();

        result.Ok.ShouldBeTrue(result.Error);
        MovedAway();
        other.Sent.ShouldBeEmpty();
    }

    [Fact]
    public async Task ANodeWithoutTheLabelIsPassedOverWithItsReasonInTheFailureWhenNoOtherTakesTheFlight()
    {
        FlyNeeding([Need]);
        De1([Label]);
        _peer.Maintenance = true;
        Other();

        var result = await Move();

        result.Ok.ShouldBeFalse();
        var said = result.Error.ShouldNotBeNull();
        // DE1 has the label and is only in maintenance, so it is no willing node that has it, not no node at all; each node's own reason follows.
        said.ShouldContain($"no willing node has {Need}");
        said.ShouldNotContain("no node has");
        said.ShouldContain("AB2: no label " + Need);
        said.ShouldContain("DE1: in maintenance");
        _peer.Sent.ShouldBeEmpty();
        OnSender.MoveFailure.ShouldBe(said);
    }

    [Fact]
    public async Task WhenEveryNodeLacksTheLabelTheFailureSaysNoNodeHasIt()
    {
        FlyNeeding([Need]);
        De1();
        Other();

        var result = await Move();

        result.Ok.ShouldBeFalse();
        var said = result.Error.ShouldNotBeNull();
        said.ShouldContain($"no node has {Need} (");
        said.ShouldContain("AB2: no label " + Need);
        said.ShouldContain("DE1: no label " + Need);
        _peer.Sent.ShouldBeEmpty();
    }

    [Fact]
    public async Task ATaintTheFlightDoesNotToleratePassesANodeOverUnlessTheNodeIsNamed()
    {
        FlyNeeding([Need]);
        De1([Label], ["gpu-training=true:NoSchedule"]);

        var chosen = await Move();
        chosen.Ok.ShouldBeFalse();
        chosen.Error.ShouldNotBeNull().ShouldContain("DE1: tainted gpu-training=true (NoSchedule)");
        _peer.Sent.ShouldBeEmpty();

        // The person naming the node takes it over the taint, as --on does.
        var named = await Move("DE1");
        named.Ok.ShouldBeTrue(named.Error);
        MovedAway();
    }

    [Fact]
    public async Task ReceiveFlightRefusesAFlightWhoseNeedsItsLabelsDoNotMeetNamingTheLabelAndTakesNothing()
    {
        FlyNeeding([Need]);
        De1(["gpu=rtx4090"]);
        var move = FlightMoves.Gather(_sender, Code, "SE1");

        var result = await Receive(move);

        result.Ok.ShouldBeFalse();
        var said = result.Error.ShouldNotBeNull();
        said.ShouldContain($"needs {Need}");
        said.ShouldContain($"no label {Need}");
        NothingTaken();
    }

    [Fact]
    public async Task TheReceivedFlightsPlacementNamesTheReceiverAndKeepsItsNeedsAndSourceBesideMovedFrom()
    {
        FlyNeeding([Need]);
        De1([Label]);

        var result = await Receive(FlightMoves.Gather(_sender, Code, "SE1"));

        result.Ok.ShouldBeTrue(result.Error);
        var there = _state.Flights().Single();
        var placement = there.Placement.ShouldNotBeNull();
        placement.Node.ShouldBe("DE1");
        placement.Needs.ShouldBe([Need]);
        placement.Source.ShouldBe(FlightPlacement.NeedsOption);
        there.MovedFrom.ShouldNotBeNull().From.ShouldBe("SE1");
    }

    [Fact]
    public async Task TheMaintenanceSweepLeavesAFlightNoNodeMeetsHereAndTheMoveFailedCardNamesTheMissingLabel()
    {
        FlyNeeding([Need]);
        De1();
        SenderMaintenance(true);

        await _senderLegs.AdvanceAllAsync(Ct);

        var failure = OnSender.MoveFailure.ShouldNotBeNull();
        failure.ShouldContain($"no label {Need}");
        StayedWith(failure).Choices.Single().Verb.ShouldBe(Verbs.MoveFlight);
        _senderModels.Maintenance.ShouldBeTrue();
        _sender.Cards(openOnly: true).Single(c => c.Kind == LegCommander.MoveFailedKind).Detail.ShouldNotBeNull().ShouldContain($"DE1: no label {Need}");
        _peer.Sent.ShouldBeEmpty();
    }

    [Fact]
    public async Task AnUnlabelledNodeKeepsAFlightThatNeedsAThingEvenFromTheSweepWhenALabelledOneAppears()
    {
        FlyNeeding([Need]);
        De1();
        SenderMaintenance(true);
        await _senderLegs.AdvanceAllAsync(Ct);
        OnSender.MoveFailure.ShouldNotBeNull();

        De1([Label]);
        var retry = await Move();

        retry.Ok.ShouldBeTrue(retry.Error);
        MovedAway();
    }

    [Fact]
    public async Task ARebootsMoveLeavesAFlightNoNodeMeetsHereSayingWhichLabelIsMissing()
    {
        FlyNeeding([Need]);
        De1();

        var outcome = await _senderLegs.RebootMoveAsync(Code, new RebootMove(), Ct);

        outcome.MovedTo.ShouldBeNull();
        outcome.Stays.ShouldNotBeNull().ShouldContain($"no label {Need}");
        OnSender.State.ShouldBe(FlightState.Flying);
        _peer.Sent.ShouldBeEmpty();
        NothingTaken();
    }

    [Fact]
    public async Task AFlightWithNoNeedsMovesAsBeforeAndCarriesNoPlacement()
    {
        FlyNeeding([]);
        De1();

        var result = await Move();

        result.Ok.ShouldBeTrue(result.Error);
        MovedAway();
        _state.Flights().Single().Placement.ShouldBeNull();
    }

    [Fact]
    public void NamingTheNodeToMoveToNeedsTheWireThatTakesIt()
    {
        PlacementWire.MoveWireProblem(new NodeInfo { WireVersion = PlacementWire.MinWire - 1, Version = "0", MachineName = "x", MachinePrefix = "X", ProcessId = 1, StartedAt = DateTimeOffset.UtcNow, DataFolder = "/d", SocketPath = "/s", Stream = "s" })
            .ShouldNotBeNull().ShouldContain("would ignore it and move the flight to another node");
        PlacementWire.MoveWireProblem(new NodeInfo { WireVersion = PlacementWire.MinWire, Version = "0", MachineName = "x", MachinePrefix = "X", ProcessId = 1, StartedAt = DateTimeOffset.UtcNow, DataFolder = "/d", SocketPath = "/s", Stream = "s" }).ShouldBeNull();
    }

    /// <summary>A third node that answers what it is and never takes a flight: it records what it is sent.</summary>
    private sealed class Stub(string name) : IFleetPeer
    {
        public string Name => name;

        public string Endpoint => $"{name.ToLowerInvariant()}.local:47731";

        public bool HasGrant => true;

        public string[] Labels { get; init; } = [];

        public List<CommandRequest> Sent { get; } = [];

        public Task<NodeInfo> NodeAsync(CancellationToken cancellationToken) => Task.FromResult(new NodeInfo
        {
            WireVersion = NodeWire.Version, Version = "0", MachineName = name, MachinePrefix = name, ProcessId = 1, StartedAt = DateTimeOffset.UtcNow,
            DataFolder = "/data", SocketPath = "/sock", Stream = "s", AcceptsFleetFlights = true, Labels = Labels,
        });

        public Task<RepoInfo[]?> ReposAsync(CancellationToken cancellationToken) =>
            Task.FromResult<RepoInfo[]?>([new RepoInfo { Name = "tianwen", Path = "/work/tianwen", GitHub = GitHub }]);

        public Task<FleetLoad> LoadAsync(CancellationToken cancellationToken) => Task.FromResult(new FleetLoad(null, []));

        public Task<CommandResult> SendAsync(CommandRequest command, CancellationToken cancellationToken)
        {
            Sent.Add(command);
            return Task.FromResult(new CommandResult { Verb = command.Verb, Target = command.Target, Who = command.Who, Ok = false, Seq = 0, Error = "refused by the stub" });
        }
    }
}
