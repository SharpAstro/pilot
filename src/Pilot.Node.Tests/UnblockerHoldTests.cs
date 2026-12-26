using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A flight made to unblock a flying flight's leg in the same repo (<c>flight create &lt;issue&gt; --unblocks &lt;code&gt;/&lt;leg&gt;</c>, #1721) gets the repo
/// ahead of the holder: the holder's leg is held for it as a failed leg is held for a follow-up, the holder is connected to it (so it is Held and holds no
/// repo), and when the unblocker lands the leg starts again. The node's own state, fake workers, fake git and a fake clock; no real process.
/// </summary>
public sealed class UnblockerHoldTests : LegHoldTestsBase
{
    public UnblockerHoldTests()
    {
        _flights.HoldForUnblocker = _legs.HoldForUnblockerAsync;
    }

    private FlightRow Holder => _state.Flights().Single(f => f.Code == "TIA1");

    private async Task<CommandResult> Unblocker(string issue = "2", string target = "TIA1/parser") =>
        await _flights.RunAsync(new CommandRequest { Verb = Verbs.CreateFlight, Target = Verbs.RepoTarget(Repo), Args = [issue, "Fix the thing", $"{Verbs.UnblocksFlag}={target}"], Who = "tests" }, Ct);

    [Fact]
    public async Task CreatingAnUnblockerEndsTheWorkerPutsTheLegBackToPlannedWithAHeldLineAndConnectsTheHolder()
    {
        await FlyingParser();
        var job = L("parser").WorkerJob.ShouldNotBeNull();

        var made = await Unblocker();

        made.Ok.ShouldBeTrue(made.Error);
        var code = made.Made.ShouldNotBeNull();
        _state.Flights().Single(f => f.Code == code).Unblocks.ShouldBe("TIA1/parser");
        _workers.Stopped.ShouldContain(job);
        var leg = L("parser");
        (leg.State, leg.WorkerJob, leg.TickerJob, leg.Hold, leg.Wait).ShouldBe((LegState.Planned, null, null, null, null));
        var report = leg.Report.ShouldNotBeNull();
        report.ShouldStartWith($"held for unblocker {code}");
        report.ShouldContain("merges origin/main before its first step");
        Holder.State.ShouldBe(FlightState.Held);
        Holder.Connections.ShouldBe([code]);
        var card = _state.Cards().Single(c => c.Kind == LegCommander.UnblockerHoldKind);
        card.Bin.ShouldBe(CardBin.Handled);
        card.Title.ShouldContain(code);
        // Nothing starts for the held flight.
        var started = _workers.Started.Count;
        await _legs.AdvanceAllAsync(Ct);
        _workers.Started.Count.ShouldBe(started);
    }

    [Fact]
    public async Task AdmissionAdmitsTheUnblockersWorkerWhileTheHolderIsHeldAndWaitsForIt()
    {
        var models = new RoleModels(null);
        models.Apply(NodeSettings.With(new NodeSettings(), NodeSettings.OneFlightPerRepoKey, ["on"]).Settings.ShouldNotBeNull());
        _legs.Models = models;
        await FlyingParser();
        var code = (await Unblocker()).Made.ShouldNotBeNull();

        var input = _legs.Slots.Input(code);

        Admission.Decide(input, new AdmissionRequest(AdmissionRole.Worker, null, "DU1", code)).ShouldBeOfType<AdmissionDecision.Admit>();
        Admission.Decide(input, new AdmissionRequest(AdmissionRole.Planner, null, "DU1", code)).ShouldBeOfType<AdmissionDecision.Admit>();
        input.Flights.Single(f => f.Code == "TIA1").Waits.ShouldContain(w => w.Code == code);
    }

    [Fact]
    public async Task LandingTheUnblockerReleasesTheHolderAndItsPlannedLegStartsAgain()
    {
        _legs.Models = new RoleModels(null);
        await FlyingParser();
        var code = (await Unblocker()).Made.ShouldNotBeNull();

        _state.PutFlight(_state.Flights().Single(f => f.Code == code) with { State = FlightState.Landed });
        (await _flights.ReleaseLandedConnectionsAsync(Ct)).ShouldBe(1);
        Holder.Connections.ShouldBeEmpty();
        Holder.State.ShouldBe(FlightState.Flying);

        var started = _workers.Started.Count;
        await _legs.AdvanceAllAsync(Ct);

        _workers.Started.Count.ShouldBe(started + 1);
        L("parser").State.ShouldBe(LegState.Flying);
        L("parser").WorkerJob.ShouldNotBeNull();
    }

    [Fact]
    public async Task AHoldingFlightWhoseLegIsHeldForAnUnblockerSaysWhatItWaitsForAndSaysMakingFixesAgainOnceTheLegStarts()
    {
        _legs.Models = new RoleModels(null);
        await FlyingParser();
        _state.PutFlight(Holder with { Holding = new FlightHolding { Reason = LegCommander.LegHoldingReason("parser"), Since = DateTimeOffset.UnixEpoch, By = "parser" } });

        var code = (await Unblocker()).Made.ShouldNotBeNull();

        var reason = Holder.Holding.ShouldNotBeNull().Reason;
        reason.ShouldContain(code);
        reason.ShouldNotContain("making the review's fixes");
        FlightWaiting.HoldingText(Holder).ShouldBe($"holding: {reason}");

        _state.PutFlight(_state.Flights().Single(f => f.Code == code) with { State = FlightState.Landed });
        await _flights.ReleaseLandedConnectionsAsync(Ct);
        await _legs.AdvanceAllAsync(Ct);

        L("parser").State.ShouldBe(LegState.Flying);
        Holder.Holding.ShouldNotBeNull().Reason.ShouldBe(LegCommander.LegHoldingReason("parser"));
    }

    [Fact]
    public async Task TheHoldLookNamesTheUnblockerOfAPlannedHeldLegUntilItLandsAndOtherwiseSaysMakingFixes()
    {
        await FlyingParser();
        var code = (await Unblocker()).Made.ShouldNotBeNull();

        // The path of HoldForLeg with no reason: the leg is planned with a held line, so the hold waits for the unblocker.
        _legs.HoldReasonOfLeg("TIA1", "parser").ShouldContain(code);
        _legs.HoldReasonOfLeg("TIA1", "parser").ShouldNotContain("making the review's fixes");
        _legs.HoldReasonOfLeg("TIA1", "no-such-leg").ShouldBe(LegCommander.LegHoldingReason("no-such-leg"));

        _state.PutFlight(_state.Flights().Single(f => f.Code == code) with { State = FlightState.Landed });
        _legs.HoldReasonOfLeg("TIA1", "parser").ShouldBe(LegCommander.LegHoldingReason("parser"));
    }

    [Fact]
    public async Task AnUnblockerThatAlreadyWaitsForTheHolderIsRefusedBeforeAnythingChanges()
    {
        await FlyingParser();
        var job = L("parser").WorkerJob.ShouldNotBeNull();
        _state.PutFlight(Holder with { Code = "TIA9", Issue = 9, Branch = "flight/tia9", Worktree = Path.Combine(Repo, "TIA9"), Connections = ["TIA1"] });

        var error = await Should.ThrowAsync<FlightException>(() => _legs.HoldForUnblockerAsync("TIA1/parser", "TIA9", Ct));

        error.Message.ShouldContain("already waits for TIA1");
        _workers.Stopped.ShouldNotContain(job);
        L("parser").State.ShouldBe(LegState.Flying);
        Holder.Connections.ShouldBeEmpty();
        _state.Cards().ShouldNotContain(c => c.Kind == LegCommander.UnblockerHoldKind);
    }

    [Fact]
    public async Task AHolderOfAnotherRepoIsHeldForTheUnblockerAndStartsAgainOnceItLands()
    {
        _legs.Models = new RoleModels(null);
        await FlyingParser();
        _state.PutFlight(Holder with { Repo = "Other.Repo" });
        var job = L("parser").WorkerJob.ShouldNotBeNull();

        var made = await Unblocker();

        made.Ok.ShouldBeTrue(made.Error);
        var code = made.Made.ShouldNotBeNull();
        _state.Flights().Single(f => f.Code == code).Unblocks.ShouldBe("TIA1/parser");
        _workers.Stopped.ShouldContain(job);
        var leg = L("parser");
        (leg.State, leg.WorkerJob).ShouldBe((LegState.Planned, null));
        var report = leg.Report.ShouldNotBeNull();
        report.ShouldStartWith($"held for unblocker {code}");
        report.ShouldContain(LegCommander.OtherRepoMarker);
        report.ShouldContain("Other.Repo");
        report.ShouldNotContain("merges origin/main");
        Holder.State.ShouldBe(FlightState.Held);
        Holder.Connections.ShouldBe([code]);

        _state.PutFlight(_state.Flights().Single(f => f.Code == code) with { State = FlightState.Landed });
        (await _flights.ReleaseLandedConnectionsAsync(Ct)).ShouldBe(1);
        var started = _workers.Started.Count;
        await _legs.AdvanceAllAsync(Ct);
        _workers.Started.Count.ShouldBe(started + 1);
        L("parser").State.ShouldBe(LegState.Flying);
    }

    [Fact]
    public async Task ASecondUnblocksForTheSameLegAndFlightChangesNothing()
    {
        await FlyingParser();
        var code = (await Unblocker()).Made.ShouldNotBeNull();
        var cards = _state.Cards().Count();
        var stopped = _workers.Stopped.Count;

        var again = await _legs.HoldForUnblockerAsync("TIA1/parser", code, Ct);

        again.ShouldNotBeNull().ShouldContain("already held");
        _state.Cards().Count().ShouldBe(cards);
        _workers.Stopped.Count.ShouldBe(stopped);
        Holder.Connections.ShouldBe([code]);

        // A second flight made for the same leg is refused too: the leg is planned now, not flying.
        var second = await Unblocker("3");
        second.Ok.ShouldBeFalse();
        second.Error.ShouldNotBeNull().ShouldContain("planned");
        _state.Flights().Count().ShouldBe(2);
    }

    [Fact]
    public async Task ALegThatIsPlannedMissingOrOfALandedFlightIsRefusedAndNoFlightIsMade()
    {
        await FlyingParser();

        // A leg that is only planned.
        var planned = await Unblocker("2", "TIA1/render");
        planned.Ok.ShouldBeFalse();
        planned.Error.ShouldNotBeNull().ShouldContain("only a flying or failed leg");
        // A leg that does not exist, a flight that does not exist.
        (await Unblocker("2", "TIA1/nope")).Error.ShouldNotBeNull().ShouldContain("no leg nope");
        (await Unblocker("2", "TIA77/parser")).Error.ShouldNotBeNull().ShouldContain("no flight TIA77");
        // A landed flight.
        _state.PutFlight(Holder with { Repo = "tianwen", State = FlightState.Landed });
        (await Unblocker()).Error.ShouldNotBeNull().ShouldContain("has landed");

        _state.Flights().Count().ShouldBe(1);
        L("parser").State.ShouldBe(LegState.Flying);
    }

    [Theory]
    [InlineData("held for unblocker PIL1: the next worker", "PIL1", true)]
    [InlineData("held for unblocker PIL10: the next worker", "PIL1", false)]
    [InlineData("held for unblocker PIL1", "PIL1", true)]
    [InlineData(null, "PIL1", false)]
    public void TheAlreadyHeldCheckMatchesTheWholeCodeNotAPrefixOfIt(string? report, string code, bool held)
        => LegCommander.HeldForLine(report, code).ShouldBe(held);

    private sealed class FakeFleet(params IFleetPeer[] peers) : IFleet
    {
        IReadOnlyList<IFleetPeer> IFleet.Peers() => peers;
    }

    /// <summary>A peer that lists <see cref="Flights"/> and answers every command.</summary>
    private sealed class FakePeer(string name) : IFleetPeer
    {
        public string Name => name;

        public string Endpoint => $"{name.ToLowerInvariant()}.local:47731";

        public bool HasGrant => true;

        public bool InFleet => true;

        public RepoInfo[] Repos { get; init; } = [];

        public FlightRow[] Flights { get; init; } = [];

        public Task<NodeInfo> NodeAsync(CancellationToken cancellationToken) => Task.FromResult(new NodeInfo
        {
            WireVersion = NodeWire.Version, Version = "0", MachineName = name, MachinePrefix = name, ProcessId = 1, StartedAt = Start,
            DataFolder = "/data", SocketPath = "/sock", Stream = "s", Maintenance = false, AcceptsFleetFlights = true,
        });

        public Task<RepoInfo[]?> ReposAsync(CancellationToken cancellationToken) => Task.FromResult<RepoInfo[]?>(Repos);

        public Task<FleetLoad> LoadAsync(CancellationToken cancellationToken) => Task.FromResult(new FleetLoad(null, Flights, []));

        public Task<CommandResult> SendAsync(CommandRequest command, CancellationToken cancellationToken) =>
            Task.FromResult(new CommandResult { Verb = command.Verb, Target = command.Target, Who = command.Who, Ok = true, Seq = 1 });
    }
}
