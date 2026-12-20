using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A flight is made on a node that has what it needs (#255): <c>--on</c> names the node, <c>--needs</c> is a selector, and with neither the repo property
/// <c>pilot-needs</c> and the issue's <c>pilot needs:</c> labels give the needs. The row says where it was placed and why. In memory, on fake peers and a
/// fake GitHub; no real process, no network, no wall-clock wait.
/// </summary>
public sealed class FlightPlacementTests : LegHoldTestsBase
{
    private const string GitHub = "SharpAstro/tianwen";

    private readonly Fleet _fleet = new();
    private readonly RoleModels _models = new(null);

    public FlightPlacementTests() : base(flightsGitHub: true)
    {
        _flights.Machine = "SE1";
        _flights.Models = _models;
        _flights.Fleet = _fleet;
        // The repo is matched by its GitHub remote: a line in the checkout's config, as git writes it, with no process.
        Directory.CreateDirectory(Path.Combine(Repo, ".git"));
        File.AppendAllText(Path.Combine(Repo, ".git", "config"), $"[remote \"origin\"]\n\turl = https://github.com/{GitHub}.git\n");
    }

    private void Node(string[]? labels = null, string[]? taints = null, bool maintenance = false)
    {
        var settings = new NodeSettings { Labels = labels, Taints = taints };
        _models.Apply(maintenance ? NodeSettings.With(settings, NodeSettings.MaintenanceKey, ["on"]).Settings.ShouldNotBeNull() : settings);
    }

    private Task<CommandResult> Create(int issue, params string[] flags) =>
        _flights.RunAsync(new CommandRequest { Verb = Verbs.CreateFlight, Target = Verbs.RepoTarget(Repo), Args = [issue.ToString(), "Work", .. flags], Who = "tests" }, Ct);

    private FlightRow Row(string code) => _state.Flights().Single(f => f.Code == code);

    private static Peer Willing(string name, string[]? labels = null, string[]? taints = null) =>
        new(name) { Labels = labels ?? [], Taints = taints ?? [], AcceptsFleetFlights = true };

    /// <summary>What a peer does with a routed create: it is the same code, on a commander of its own that shares the state (as the real peer's would its own).</summary>
    private async Task<CommandResult> ArriveOn(string node, string[]? labels, string[]? taints, CommandRequest sent, bool maintenance = false)
    {
        var peer = new FlightCommander(_state, new Planes(_git), _time, github: _github) { Machine = node, Models = new RoleModels(null) };
        peer.Models.Apply(maintenance ? NodeSettings.With(new NodeSettings { Labels = labels, Taints = taints }, NodeSettings.MaintenanceKey, ["on"]).Settings.ShouldNotBeNull() : new NodeSettings { Labels = labels, Taints = taints });
        return await peer.RunAsync(sent with { Target = Verbs.RepoTarget(Repo) }, Ct);
    }

    [Fact]
    public async Task ANeedOnlyAPeerCarriesIsMadeThereAndItsRowSaysSo()
    {
        Node(labels: ["os=windows"]);
        var de1 = Willing("DE1", labels: ["data/star-removal=C:/temp/e2"]);
        _fleet.Peers.Add(de1);

        var result = await Create(5, $"{Verbs.NeedsFlag}=data/star-removal");

        result.Ok.ShouldBeTrue(result.Error);
        result.Way.ShouldNotBeNull().ShouldContain("DE1");
        var sent = de1.Sent.ShouldHaveSingleItem();
        // No --on: the person named no node, so DE1 judges its own labels and taints against the need, as it would a create made on it.
        sent.Args.ShouldBe(["#5", "Work", $"{Verbs.NeedsFlag}=data/star-removal", $"{Verbs.PlacedFromFlag}=SE1", $"{Verbs.PlacedByFlag}={FlightPlacement.NeedsOption}"]);
        _state.Flights().ShouldBeEmpty();

        // DE1 takes it: its own labels meet the need, and it records where the create was asked.
        var made = await ArriveOn("DE1", ["data/star-removal=C:/temp/e2"], [], sent);
        made.Ok.ShouldBeTrue(made.Error);
        var placement = Row(made.Made.ShouldNotBeNull()).Placement.ShouldNotBeNull();
        placement.Text.ShouldBe("placed on DE1: needs data/star-removal");
        (placement.Node, placement.From, placement.Source).ShouldBe(("DE1", "SE1", FlightPlacement.NeedsOption));
    }

    [Fact]
    public async Task ANeedThisNodeMeetsIsMadeHereWithItsPlacement()
    {
        Node(labels: ["gpu=rtx4090"]);
        var de1 = Willing("DE1", labels: ["gpu=a100"]);
        _fleet.Peers.Add(de1);

        var result = await Create(5, $"{Verbs.NeedsFlag}=gpu");

        result.Ok.ShouldBeTrue(result.Error);
        result.Way.ShouldBeNull();
        de1.Sent.ShouldBeEmpty();
        var placement = Row("TIA5").Placement.ShouldNotBeNull();
        placement.Text.ShouldBe("placed on SE1: needs gpu");
        placement.From.ShouldBeNull();
    }

    [Fact]
    public async Task ANeedNoNodeMeetsIsRefusedNamingTheMissingLabelAndEachNodesReason()
    {
        Node();
        _fleet.Peers.Add(new Peer("DE1") { AcceptsFleetFlights = false });

        var result = await Create(5, $"{Verbs.NeedsFlag}=data/star-removal");

        result.Ok.ShouldBeFalse();
        // DE1 is not willing, so whether it has the label is not what kept it: no willing node has it, and each node's own reason follows.
        result.Error.ShouldBe("no willing node has data/star-removal: SE1: no label data/star-removal; DE1: not willing (accept-fleet-flights is off). Turn accept-fleet-flights on for DE1.");
        _state.Flights().ShouldBeEmpty();
    }

    [Fact]
    public async Task APeerThatLacksTheLabelIsToldToBeLabelled()
    {
        Node();
        _fleet.Peers.Add(Willing("DE1"));

        var result = await Create(5, $"{Verbs.NeedsFlag}=gpu");

        result.Error.ShouldNotBeNull().ShouldContain("SE1: no label gpu; DE1: no label gpu");
        // Every node lacks it, so no node has it.
        result.Error.ShouldStartWith("no node has gpu: ");
        result.Error.ShouldContain("Label DE1");
    }

    [Fact]
    public async Task ATaintedNodeTakesNoFlightThatDoesNotNeedItAndTakesOneThatDoes()
    {
        Node(taints: ["gpu-training=true:NoSchedule"]);
        var de1 = Willing("DE1");
        _fleet.Peers.Add(de1);

        // No need: sent on to DE1, which is told it was routed (so it never sends it on again) and records no placement.
        var plain = await Create(5);
        plain.Ok.ShouldBeTrue(plain.Error);
        plain.Way.ShouldBe("PIL180 is flying on DE1: SE1 is tainted gpu-training=true (NoSchedule)");
        de1.Sent.ShouldHaveSingleItem().Args.ShouldBe(["#5", "Work", $"{Verbs.PlacedFromFlag}=SE1"]);
        _state.Flights().ShouldBeEmpty();

        // A need that names the taint's key: made here.
        var needing = await Create(6, $"{Verbs.NeedsFlag}=gpu-training");
        needing.Ok.ShouldBeTrue(needing.Error);
        Row("TIA6").Placement.ShouldNotBeNull().Text.ShouldBe("placed on SE1: needs gpu-training");
    }

    [Fact]
    public async Task AnUntaintedPeerArrivalAndATaintedOneRefuses()
    {
        var sent = new CommandRequest { Verb = Verbs.CreateFlight, Target = "", Args = ["#5", "Work", $"{Verbs.PlacedFromFlag}=SE1"], Who = "tests" };

        var refused = await ArriveOn("DE1", [], ["gpu-training=true:NoSchedule"], sent);

        refused.Ok.ShouldBeFalse();
        refused.Error.ShouldBe("DE1 cannot take this flight: tainted gpu-training=true (NoSchedule)");
        _state.Flights().ShouldBeEmpty();
    }

    [Fact]
    public async Task OnNamesANodeAndPlacesItThereOverItsTaints()
    {
        Node();
        var de1 = Willing("DE1", taints: ["gpu-training=true:NoSchedule"]);
        _fleet.Peers.Add(de1);

        var result = await Create(5, $"{Verbs.OnFlag}=DE1");

        result.Ok.ShouldBeTrue(result.Error);
        result.Way.ShouldBe("PIL180 is flying on DE1: placed there by --on");
        var sent = de1.Sent.ShouldHaveSingleItem();
        sent.Args.ShouldBe(["#5", "Work", $"{Verbs.OnFlag}=DE1", $"{Verbs.PlacedFromFlag}=SE1", $"{Verbs.PlacedByFlag}={FlightPlacement.OnOption}"]);

        var made = await ArriveOn("DE1", [], ["gpu-training=true:NoSchedule"], sent);
        made.Ok.ShouldBeTrue(made.Error);
        Row(made.Made.ShouldNotBeNull()).Placement.ShouldNotBeNull().Text.ShouldBe("placed on DE1 by --on");
    }

    [Fact]
    public async Task OnANodeThatIsNotWillingIsRefusedAlone()
    {
        Node();
        _fleet.Peers.Add(new Peer("DE1") { AcceptsFleetFlights = false });
        _fleet.Peers.Add(Willing("FH1"));

        var result = await Create(5, $"{Verbs.OnFlag}=DE1");

        result.Error.ShouldBe("--on DE1: DE1: not willing (accept-fleet-flights is off). Turn accept-fleet-flights on for DE1.");
        _fleet.Peers.OfType<Peer>().Single(p => p.Name == "FH1").Sent.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("property", "placed on DE1: needs gpu (repo property pilot-needs)")]
    [InlineData("label", "placed on DE1: needs gpu (issue label)")]
    public async Task WithNoOnOrNeedsTheRepoPropertyAndAnIssueLabelGiveTheNeedsAndTheSource(string from, string text)
    {
        Node();
        var de1 = Willing("DE1", labels: ["gpu=rtx4090"]);
        _fleet.Peers.Add(de1);
        if (from == "property")
        {
            _github.RepoProperties[GitHub] = new Dictionary<string, string> { [RepoNeeds.PropertyName] = "gpu" };
        }
        else
        {
            _github.SetIssueLabels(5, PilotMarks.NeedsLabelPrefix + "gpu");
        }

        var result = await Create(5);

        result.Ok.ShouldBeTrue(result.Error);
        var sent = de1.Sent.ShouldHaveSingleItem();
        sent.Args.ShouldContain($"{Verbs.NeedsFlag}=gpu");
        var made = await ArriveOn("DE1", ["gpu=rtx4090"], [], sent);
        Row(made.Made.ShouldNotBeNull()).Placement.ShouldNotBeNull().Text.ShouldBe(text);
    }

    [Fact]
    public async Task TheNeedsOptionOverridesTheRepoPropertyAndTheLabels()
    {
        Node(labels: ["os=windows"]);
        _github.RepoProperties[GitHub] = new Dictionary<string, string> { [RepoNeeds.PropertyName] = "gpu" };
        _github.SetIssueLabels(5, PilotMarks.NeedsLabelPrefix + "data/star-removal");

        var result = await Create(5, $"{Verbs.NeedsFlag}=os=windows");

        result.Ok.ShouldBeTrue(result.Error);
        Row("TIA5").Placement.ShouldNotBeNull().Needs.ShouldBe(["os=windows"]);
        _github.RepoPropertiesRead.ShouldBe(0);
    }

    [Fact]
    public async Task AFailedPropertyReadIsNoNeedsAndARateLimitIsNotSwallowed()
    {
        Node();
        _github.RepoPropertiesFail = new FlightException("gh could not say");
        (await Create(5)).Ok.ShouldBeTrue();
        Row("TIA5").Placement.ShouldBeNull();

        _github.RepoPropertiesFail = new RateLimitedException("limited", null);
        // The first read is kept for a minute as unknown; a rate limit is thrown on the next read, which a fresh repo makes.
        var cache = new RepoNeedsCache(_github, _time);
        await Should.ThrowAsync<RateLimitedException>(() => cache.NeedsAsync("o/other", [], Ct));
    }

    [Fact]
    public async Task AFailedPropertyReadIsSaidInTheReplyAndOnACardForEveryCreateWhileItIsKept()
    {
        Node();
        _github.RepoPropertiesFail = new FlightException("gh could not say");
        var unread = $"the repo property {RepoNeeds.PropertyName} of {GitHub} could not be read, so the flight is made with no needs from it: gh could not say";

        var first = await Create(5);

        first.Ok.ShouldBeTrue(first.Error);
        first.Way.ShouldBeNull("it was made here, and planned here");
        first.Output.ShouldBe($"TIA5 was made without all its needs: {unread}");
        var card = _state.Cards().Single(c => c.Kind == FlightCommander.NeedsUnreadKind);
        (card.Bin, card.Subject, card.Title).ShouldBe((CardBin.ForYou, Verbs.FlightTarget("TIA5"), $"TIA5 was made without all its needs: {RepoNeeds.PropertyName} could not be read"));
        card.Detail.ShouldNotBeNull().ShouldContain(unread);
        card.Detail.ShouldContain("pilot flight move TIA5 <node>");
        // What the person can do with it: withdraw it while it has done no work, to make it again with --needs, or keep it.
        card.Choices.Select(c => (c.Label, c.Verb, c.Target)).ShouldBe([("Withdraw TIA5", Verbs.WithdrawFlight, Verbs.FlightTarget("TIA5")), ("Keep it as made", Verbs.Dismiss, "")]);

        // The read is kept as unknown for a minute: the next create asks GitHub nothing and still says it, in its reply and on its own card.
        var second = await Create(6);

        second.Ok.ShouldBeTrue(second.Error);
        _github.RepoPropertiesRead.ShouldBe(1);
        second.Output.ShouldBe($"TIA6 was made without all its needs: {unread}");
        _state.Cards().Where(c => c.Kind == FlightCommander.NeedsUnreadKind).Select(c => c.Subject).ShouldBe([Verbs.FlightTarget("TIA5"), Verbs.FlightTarget("TIA6")], ignoreOrder: true);
    }

    [Fact]
    public async Task AReadThatAnsweredSaysNothingAndAMalformedNeedIsSaid()
    {
        Node(labels: ["gpu=a100"]);
        _github.RepoProperties[GitHub] = new Dictionary<string, string> { [RepoNeeds.PropertyName] = "gpu" };

        var read = await Create(5);

        read.Ok.ShouldBeTrue(read.Error);
        read.Output.ShouldBeNull();
        _state.Cards().ShouldNotContain(c => c.Kind == FlightCommander.NeedsUnreadKind);

        _github.SetIssueLabels(6, PilotMarks.NeedsLabelPrefix + "bad need!");
        var malformed = await Create(6);

        malformed.Ok.ShouldBeTrue(malformed.Error);
        malformed.Output.ShouldNotBeNull().ShouldStartWith($"TIA6 was made without all its needs: the issue label '{PilotMarks.NeedsLabelPrefix}bad need!' is left out");
        _state.Cards().ShouldContain(c => c.Kind == FlightCommander.NeedsUnreadKind && c.Subject == Verbs.FlightTarget("TIA6"));
    }

    [Fact]
    public async Task ARoutedCreateIsJudgedByTheReceiversOwnTaintsAndPlacedByTakesItOverNone()
    {
        // SE1's view of DE1 is stale: no taint. DE1's own settings carry one, and it judges the create by them.
        Node();
        var de1 = Willing("DE1", labels: ["gpu=a100"]);
        _fleet.Peers.Add(de1);

        var result = await Create(5, $"{Verbs.NeedsFlag}=gpu");

        result.Ok.ShouldBeTrue(result.Error);
        var sent = de1.Sent.ShouldHaveSingleItem();
        var refused = await ArriveOn("DE1", ["gpu=a100"], ["gpu-training=true:NoSchedule"], sent);
        refused.Ok.ShouldBeFalse();
        refused.Error.ShouldBe("DE1 cannot take this flight: tainted gpu-training=true (NoSchedule)");

        // A sender's --placed-by=--on is provenance, never an override: without an --on naming DE1 its taint still keeps the flight away.
        var forged = new CommandRequest { Verb = Verbs.CreateFlight, Target = "", Args = ["#6", "Work", $"{Verbs.NeedsFlag}=gpu", $"{Verbs.PlacedFromFlag}=SE1", $"{Verbs.PlacedByFlag}={FlightPlacement.OnOption}"], Who = "tests" };
        (await ArriveOn("DE1", ["gpu=a100"], ["gpu-training=true:NoSchedule"], forged)).Error.ShouldBe("DE1 cannot take this flight: tainted gpu-training=true (NoSchedule)");

        // An --on naming another node is refused, never routed again.
        var elsewhere = forged with { Args = ["#6", "Work", $"{Verbs.OnFlag}=FH1", $"{Verbs.PlacedFromFlag}=SE1", $"{Verbs.PlacedByFlag}={FlightPlacement.OnOption}"] };
        (await ArriveOn("DE1", [], [], elsewhere)).Error.ShouldBe("DE1 cannot take this flight: --on names FH1");
        _state.Flights().ShouldBeEmpty();
    }

    [Fact]
    public async Task ALabelledPeerInMaintenanceMakesTheRefusalSayNoWillingNodeNotNoNode()
    {
        Node();
        _fleet.Peers.Add(new Peer("DE1") { Labels = ["data/star-removal=C:/temp/e2"], AcceptsFleetFlights = true, Maintenance = true });

        var result = await Create(5, $"{Verbs.NeedsFlag}=data/star-removal");

        result.Ok.ShouldBeFalse();
        result.Error.ShouldNotBeNull().ShouldStartWith("no willing node has data/star-removal: SE1: no label data/star-removal; DE1: in maintenance");
        result.Error.ShouldNotContain("no node has");
    }

    [Fact]
    public async Task AMaintenanceRouteHonoursTheNeeds()
    {
        Node(maintenance: true);
        var plain = Willing("AA1");
        var gpu = Willing("BB1", labels: ["gpu=a100"]);
        _fleet.Peers.AddRange([plain, gpu]);

        var result = await Create(5, $"{Verbs.NeedsFlag}=gpu");

        result.Ok.ShouldBeTrue(result.Error);
        result.Way.ShouldBe("PIL180 is flying on BB1: SE1 is in maintenance");
        plain.Sent.ShouldBeEmpty();
        var sent = gpu.Sent.ShouldHaveSingleItem();
        sent.Args.ShouldContain($"{Verbs.NeedsFlag}=gpu");
        sent.Args.ShouldNotContain($"{Verbs.OnFlag}=BB1", "the person named no node, so BB1 is not taken over its taints");
    }

    [Fact]
    public async Task APeerBelowWire46IsNeverSentOnOrNeeds()
    {
        Node();
        var old = Willing("DE1", labels: ["gpu=a100"]);
        old.Wire = 45;
        _fleet.Peers.Add(old);

        var result = await Create(5, $"{Verbs.NeedsFlag}=gpu");

        result.Ok.ShouldBeFalse();
        result.Error.ShouldNotBeNull().ShouldContain("DE1: runs an older pilot (wire 45, --on and --needs need 46)");
        old.Sent.ShouldBeEmpty();
    }

    [Fact]
    public async Task AFlightWithNoNeedsAndNoOnIsMadeAsBeforeWithNoPlacement()
    {
        Node(labels: ["gpu=rtx4090"]);

        (await Create(5)).Ok.ShouldBeTrue();

        Row("TIA5").Placement.ShouldBeNull();
    }

    [Fact]
    public void ThePlacementTextSaysWhereAndWhy()
    {
        new FlightPlacement { Node = "DE1", Needs = ["a", "b=c"], Source = FlightPlacement.NeedsOption }.Text.ShouldBe("placed on DE1: needs a, b=c");
        new FlightPlacement { Node = "DE1", Needs = ["a"], Source = "repo property pilot-needs, issue label" }.Text.ShouldBe("placed on DE1: needs a (repo property pilot-needs, issue label)");
        new FlightPlacement { Node = "DE1", Needs = ["a"], Source = FlightPlacement.OnOption }.Text.ShouldBe("placed on DE1 by --on");
    }

    public static TheoryData<string[], string[], string[], string?> FitTable => new()
    {
        { ["gpu"], ["gpu=rtx"], [], null },
        { ["gpu=rtx"], ["gpu=RTX"], [], null },
        { ["gpu=a100"], ["gpu=rtx"], [], "no label gpu=a100" },
        { ["data/star-removal"], ["gpu=rtx"], [], "no label data/star-removal" },
        { [], ["gpu=rtx"], ["gpu-training=true:NoSchedule"], "tainted gpu-training=true (NoSchedule)" },
        { ["gpu-training"], [], ["gpu-training=true:NoSchedule"], null },
        { ["gpu"], ["gpu=rtx"], ["gpu-training=true:NoSchedule"], "tainted gpu-training=true (NoSchedule)" },
        { ["gpu", "x"], ["gpu=rtx"], ["a:NoSchedule"], "no label x" },
    };

    [Theory]
    [MemberData(nameof(FitTable))]
    public void TheFleetChoiceJudgesNeedsAndTaints(string[] needs, string[] labels, string[] taints, string? reason)
    {
        var ask = new FleetAsk([.. needs.Select(n => NodeLabels.TryParseNeed(n, out var need, out _) ? need : throw new InvalidOperationException(n))], true);
        var facts = new FleetPeerFacts("DE1", true, true, false, true, "/w/tianwen", null, 0, WireVersion: NodeWire.Version, Labels: labels, Taints: taints);

        FleetChoice.Reason(facts, GitHub, ask).ShouldBe(reason);
        // --on takes a node over its taints, never over a label it lacks.
        FleetChoice.Reason(facts, GitHub, ask with { OverTaints = true }).ShouldBe(reason is { } r && r.StartsWith("tainted", StringComparison.Ordinal) ? null : reason);
    }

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

        public bool AcceptsFleetFlights { get; set; }

        public bool Maintenance { get; init; }

        public string[] Labels { get; init; } = [];

        public string[] Taints { get; init; } = [];

        public int Wire { get; set; } = NodeWire.Version;

        public List<CommandRequest> Sent { get; } = [];

        public Task<NodeInfo> NodeAsync(CancellationToken cancellationToken) => Task.FromResult(new NodeInfo
        {
            WireVersion = Wire, Version = "0", MachineName = name, MachinePrefix = name, ProcessId = 1, StartedAt = DateTimeOffset.UtcNow,
            DataFolder = "/data", SocketPath = "/sock", Stream = "s", AcceptsFleetFlights = AcceptsFleetFlights, Maintenance = Maintenance, Labels = Labels, Taints = Taints,
        });

        public Task<RepoInfo[]?> ReposAsync(CancellationToken cancellationToken) =>
            Task.FromResult<RepoInfo[]?>([new RepoInfo { Name = "tianwen", Path = "/work/tianwen", GitHub = GitHub }]);

        public Task<FleetLoad> LoadAsync(CancellationToken cancellationToken) => Task.FromResult(new FleetLoad(null, []));

        public Task<CommandResult> SendAsync(CommandRequest command, CancellationToken cancellationToken)
        {
            Sent.Add(command);
            return Task.FromResult(new CommandResult { Verb = command.Verb, Target = command.Target, Who = command.Who, Ok = true, Made = "PIL180", Seq = 1 });
        }
    }
}
