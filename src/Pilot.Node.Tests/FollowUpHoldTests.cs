using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The leg-failed card of a flight with a <c>--package</c> follow-up offers to hold the flight for it (PIL1552, #1552 defect 2): pressing it makes the
/// follow-up's flight when it has none, connects the failed flight to it and puts the leg back to planned, so it starts again, with the pin bumped, once the
/// package is on nuget.org. The follow-up's flight is a row seeded on this node (its landing is the filing of #1552's first leg, which has its own tests);
/// the node's own state, fake workers, fake GitHub and fake feed, with no real process but where a test says it needs git.
/// </summary>
public sealed class FollowUpHoldTests() : LegHoldTestsBase(flightsGitHub: true)
{
    private const string Failed = "the parser trips on a bug in Drawboard.Core";

    private static CrossRepoFollowUp Record(string? flight = null, string? node = null, bool package = true, int issue = 5) =>
        new() { Repo = "SharpAstro/Drawboard.Core", Issue = issue, Title = "Fix the thing", Package = package, Flight = flight, Node = node, At = Start };

    private FlightRow FollowUpFlight(string code = "COR1", FlightState state = FlightState.Flying)
    {
        var row = new FlightRow
        {
            Code = code, Repo = "Drawboard.Core", RepoPath = Core, Issue = 5, Branch = $"flight/{code.ToLowerInvariant()}", Worktree = Path.Combine(Core, code), Base = "main",
            State = state, CreatedAt = Start,
        };
        _state.PutFlight(row);
        return row;
    }

    private FlightRow Filing => _state.Flights().Single(f => f.Code == "TIA1");

    private void Recorded(CrossRepoFollowUp followUp) => _state.PutFlight(Filing with { RepoFollowUps = [.. Filing.RepoFollowUps, followUp] });

    private async Task<CardRow> FailedCard()
    {
        (await Leg(Verbs.FinishLeg, "flight/TIA1/parser", "failed", Failed)).Ok.ShouldBeTrue();
        L("parser").State.ShouldBe(LegState.Failed);
        return _state.Cards(openOnly: true).Single(c => c.Kind == "leg-failed");
    }

    [Fact]
    public async Task AFailedLegOfAFlightWithNoPackageFollowUpOffersOnlyAFreshWorker()
    {
        await FlyingParser();
        // A follow-up recorded without --package is the landing's, not a release this flight waits for.
        Recorded(Record(package: false));

        var card = await FailedCard();

        card.Choices.Select(c => (c.Label, c.Verb)).ShouldBe([(Verbs.FreshWorker, Verbs.GoAround)]);
    }

    [Fact]
    public async Task AFailedLegOfAFlightWithAPackageFollowUpOffersTheHoldNamingItThenAFreshWorker()
    {
        await FlyingParser();
        Recorded(Record());

        var card = await FailedCard();

        card.Choices.Select(c => (c.Label, c.Verb, c.Target)).ShouldBe(
        [
            ("Hold for SharpAstro/Drawboard.Core#5", Verbs.HoldForFollowUp, "flight/TIA1/parser"),
            (Verbs.FreshWorker, Verbs.GoAround, "flight/TIA1/parser"),
        ]);
        card.Choices.ShouldAllBe(c => c.Status != ChoiceStatus.Unavailable);
    }

    [Fact]
    public async Task PressingTheHoldForAFollowUpWithALiveFlightConnectsAndPutsTheLegBackToPlannedWithItsReportKept()
    {
        await FlyingParser();
        FollowUpFlight();
        Recorded(Record("COR1", "this node"));
        await FailedCard();

        var result = await Leg(Verbs.HoldForFollowUp, "flight/TIA1/parser");

        result.Ok.ShouldBeTrue(result.Error);
        var flight = Filing;
        flight.State.ShouldBe(FlightState.Held);
        flight.Connections.ShouldBe(["COR1"]);
        var leg = L("parser");
        (leg.State, leg.WorkerJob, leg.TickerJob, leg.Hold).ShouldBe((LegState.Planned, null, null, null));
        var report = leg.Report.ShouldNotBeNull();
        report.ShouldStartWith("held waits for SharpAstro/Drawboard.Core#5 (flight COR1");
        report.ShouldContain(Failed);
        _state.Cards(openOnly: true).ShouldNotContain(c => c.Kind == "leg-failed");
        var handled = _state.Cards().Single(c => c.Kind == LegCommander.HoldKind);
        handled.Bin.ShouldBe(CardBin.Handled);
        handled.Title.ShouldContain("SharpAstro/Drawboard.Core#5");
        // Nothing starts: the flight is held, so the sweep leaves the leg.
        var started = _workers.Started.Count;
        await _legs.AdvanceAllAsync(Ct);
        _workers.Started.Count.ShouldBe(started);
    }

    [Fact]
    public async Task AFollowUpWithNoFlightThatCannotBeMadeRefusesTheHoldAndLeavesTheFailedLegAndItsCardAlone()
    {
        await FlyingParser();
        // The repo is cloned nowhere and no peer holds it: nothing can make the flight.
        _github.UnclonedRepos.Add("Drawboard.Core");
        Recorded(Record());
        await FailedCard();

        var result = await Leg(Verbs.HoldForFollowUp, "flight/TIA1/parser");

        result.Ok.ShouldBeFalse();
        result.Error.ShouldNotBeNull().ShouldContain("no flight could be made");
        L("parser").State.ShouldBe(LegState.Failed);
        _state.Cards(openOnly: true).ShouldContain(c => c.Kind == "leg-failed");
        Filing.Connections.ShouldBeEmpty();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task PressingTheHoldForAFollowUpWithNoFlightMakesItsFlightHereAndConnectsTheFailedFlightToIt()
    {
        RealGit();
        MakeSiblingARelease();
        await FlyingParser();
        Recorded(Record());
        await FailedCard();

        var result = await Leg(Verbs.HoldForFollowUp, "flight/TIA1/parser");

        result.Ok.ShouldBeTrue(result.Error);
        var made = _state.Flights().Single(f => f.Repo == "Drawboard.Core");
        var row = Filing.RepoFollowUps.ShouldHaveSingleItem();
        (row.Flight, row.Node).ShouldBe((made.Code, "this node"));
        Filing.State.ShouldBe(FlightState.Held);
        Filing.Connections.ShouldBe([made.Code]);
        L("parser").State.ShouldBe(LegState.Planned);
    }

    [Fact]
    public async Task AFollowUpFlownOnAPeerIsWaitedForThroughItsPeerConnectionAndTheReportNamesWhoseReleaseTheNextWorkerTakes()
    {
        await FlyingParser();
        _state.PutFlight(Filing with
        {
            RepoFollowUps = [Record("PIL180", "DE1")],
            PeerConnections = [new PeerConnection { Code = "PIL180", Node = "DE1", Since = Start, Branch = "flight/pil180", Issue = 5 }],
        });
        await FailedCard();

        var result = await Leg(Verbs.HoldForFollowUp, "flight/TIA1/parser");

        result.Ok.ShouldBeTrue(result.Error);
        Filing.PeerConnections.ShouldHaveSingleItem().Code.ShouldBe("PIL180");
        Filing.PackageWaits.ShouldBeEmpty();
        var leg = L("parser");
        leg.State.ShouldBe(LegState.Planned);
        leg.Report.ShouldNotBeNull().ShouldContain("SharpAstro/Drawboard.Core#5 is flown on DE1: the next worker takes its release");
        _state.Cards().Single(c => c.Kind == LegCommander.HoldKind).Detail.ShouldNotBeNull().ShouldContain("flown on DE1");
    }

    [Fact]
    public async Task PressingTheHoldForAFollowUpFlownOnAPeerWithNoConnectionYetConnectsToItThere()
    {
        await FlyingParser();
        // The record made PIL180 on DE1 but its connect failed (the peer did not list it yet): the row names the flight, the filing flight has no PeerConnection.
        _state.PutFlight(Filing with { RepoFollowUps = [Record("PIL180", "DE1") with { Problem = "PIL180 was made but TIA1 was not connected to it" }] });
        var peer = new FakePeer("DE1")
        {
            Repos = [new RepoInfo { Name = "Drawboard.Core", Path = "D:/src/Drawboard.Core", GitHub = "SharpAstro/Drawboard.Core" }],
            Flights =
            [
                new FlightRow
                {
                    Code = "PIL180", Repo = "Drawboard.Core", RepoPath = "D:/src/Drawboard.Core", Issue = 5, Branch = "flight/pil180", Worktree = "D:/src/Drawboard.Core/PIL180",
                    Base = "main", State = FlightState.Flying, CreatedAt = Start,
                },
            ],
        };
        _flights.Fleet = new FakeFleet(peer);
        Filing.PeerConnections.ShouldBeEmpty();
        await FailedCard();

        var result = await Leg(Verbs.HoldForFollowUp, "flight/TIA1/parser");

        result.Ok.ShouldBeTrue(result.Error);
        var connection = Filing.PeerConnections.ShouldHaveSingleItem();
        (connection.Code, connection.Node).ShouldBe(("PIL180", "DE1"));
        connection.Repo.ShouldBe("Drawboard.Core");
        Filing.RepoFollowUps.ShouldHaveSingleItem().Problem.ShouldBeNull();
        var leg = L("parser");
        leg.State.ShouldBe(LegState.Planned);
        leg.Report.ShouldNotBeNull().ShouldContain("flight PIL180 on DE1");
        leg.Report.ShouldContain("is flown on DE1");
        peer.Sent.ShouldNotContain(c => c.Verb == Verbs.CreateFlight);
    }

    [Fact]
    public async Task AFollowUpWhoseFlightHasLandedIsNoReasonToHoldAndTheCardOffersOnlyAFreshWorker()
    {
        await FlyingParser();
        FollowUpFlight(state: FlightState.Landed);
        Recorded(Record("COR1", "this node"));

        var card = await FailedCard();

        card.Choices.Select(c => c.Verb).ShouldBe([Verbs.GoAround]);
        var result = await Leg(Verbs.HoldForFollowUp, "flight/TIA1/parser");
        result.Ok.ShouldBeFalse();
        result.Error.ShouldNotBeNull().ShouldContain("has landed");
    }

    [Fact]
    public async Task AHoldIsRefusedForALegThatIsNotFailed()
    {
        await FlyingParser();
        Recorded(Record("COR1", "this node"));

        var result = await Leg(Verbs.HoldForFollowUp, "flight/TIA1/parser");

        result.Ok.ShouldBeFalse();
        result.Error.ShouldNotBeNull().ShouldContain("is for a leg that failed");
    }

    [Fact]
    public async Task APackageFollowUpRecordedWhileTheFailedCardIsOpenAddsTheHoldToIt()
    {
        await FlyingParser();
        var card = await FailedCard();
        card.Choices.Select(c => c.Verb).ShouldBe([Verbs.GoAround]);
        // Core flies: it is a repo of the model with a PILOT.md (a plain issue, which one without it gets, is nothing to hold for).
        Directory.CreateDirectory(Core);
        TestGit.Answer(Core, ["init", "-q", "-b", "main"]).ShouldNotBeNull();
        File.WriteAllText(Path.Combine(Core, "PILOT.md"), "# core\n");
        TestGit.Answer(Core, ["add", "."]).ShouldNotBeNull();
        TestGit.Answer(Core, ["-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "first"]).ShouldNotBeNull();

        var recorded = await _flights.RunAsync(new CommandRequest
        {
            Verb = Verbs.FlightFollowUp, Target = "flight/TIA1", Who = "worker", Args = ["SharpAstro/Drawboard.Core", "Fix the thing", "It has a bug.", Verbs.PackageFlag],
        }, Ct);

        recorded.Ok.ShouldBeTrue(recorded.Error);
        var open = _state.Cards(openOnly: true).Single(c => c.Kind == "leg-failed");
        open.Choices.Select(c => c.Verb).ShouldBe([Verbs.HoldForFollowUp, Verbs.GoAround]);
        open.Choices[0].Label.ShouldStartWith("Hold for SharpAstro/Drawboard.Core#");
        open.Detail.ShouldBe(card.Detail);
    }

    [Fact]
    public async Task OnceTheFollowUpFlightHasLandedAndItsPackageIsOnTheFeedTheFlightFliesWithAPinAndTheLegStartsAgainTakingIt()
    {
        await FlyingParser();
        var follow = FollowUpFlight();
        Recorded(Record("COR1", "this node"));
        await FailedCard();
        (await Leg(Verbs.HoldForFollowUp, "flight/TIA1/parser")).Ok.ShouldBeTrue();
        _feed.Publish("Drawboard.Core", "1.2.5");

        // The follow-up's landing, as the land records it for a consumer: its flight lands and the filing flight gets the wait for the package its projects name.
        _state.PutFlight(_state.Flights().Single(f => f.Code == "COR1") with { State = FlightState.Landed });
        _state.PutFlight(Filing with { PackageWaits = [new PackageWait { Id = "Drawboard.Core", Line = "1.2", Above = "1.2.5", Producer = follow.Code, Since = Start, Commit = "abc1234" }] });
        await _flights.ReleaseLandedConnectionsAsync(Ct);
        Filing.State.ShouldBe(FlightState.Held);
        Filing.Connections.ShouldBeEmpty();

        _feed.Publish("Drawboard.Core", "1.2.6");
        _time.Advance(TimeSpan.FromMinutes(11));
        await _watch.LookAsync(Ct);
        // The sweep itself starts the leg again, as the hold promises: no start is pressed by hand.
        _legs.Models = new RoleModels(null);
        var started = _workers.Started.Count;
        await _legs.AdvanceAllAsync(Ct);
        _workers.Started.Count.ShouldBe(started + 1);

        var flying = Filing;
        flying.State.ShouldBe(FlightState.Flying);
        var pin = flying.PackagePins.ShouldHaveSingleItem();
        (pin.Id, pin.Version, pin.Producer).ShouldBe(("Drawboard.Core", "1.2.6", "COR1"));
        L("parser").State.ShouldBe(LegState.Flying);
        var worker = _workers.Started.Last();
        worker.Brief.ShouldContain("## Packages to take");
        worker.Brief.ShouldContain("Drawboard.Core");
    }

    private async Task FinishFailed()
    {
        var stopped = _workers.Stopped.Count;
        var result = await Leg(Verbs.FinishLeg, "flight/TIA1/parser", "failed", Failed);
        result.Ok.ShouldBeTrue(result.Error);
        _workers.Stopped.Count.ShouldBeGreaterThan(stopped);
    }

    [Fact]
    public async Task AFailedFinishOnAFlightHeldOnItsFollowUpHereHoldsTheLegItselfAndRingsNobody()
    {
        await FlyingParser();
        FollowUpFlight();
        _state.PutFlight(Filing with { State = FlightState.Held, RepoFollowUps = [Record("COR1", "this node")], Connections = ["COR1"] });

        await FinishFailed();

        var leg = L("parser");
        leg.State.ShouldBe(LegState.Planned);
        var report = leg.Report.ShouldNotBeNull();
        report.ShouldStartWith("held waits for SharpAstro/Drawboard.Core#5 (flight COR1");
        report.ShouldContain(Failed);
        leg.HeldFinish.ShouldBeNull();
        leg.Recheck.ShouldBeNull();
        _state.Cards().ShouldNotContain(c => c.Kind == "leg-failed");
        _state.Cards().Single(c => c.Kind == LegCommander.HoldKind).Bin.ShouldBe(CardBin.Handled);
        Filing.State.ShouldBe(FlightState.Held);
    }

    [Fact]
    public async Task AFailedFinishOnAFlightHeldOnAFollowUpOnAPeerHoldsTheLegItself()
    {
        await FlyingParser();
        _state.PutFlight(Filing with
        {
            State = FlightState.Held,
            RepoFollowUps = [Record("PIL180", "DE1")],
            PeerConnections = [new PeerConnection { Code = "PIL180", Node = "DE1", Since = Start, Branch = "flight/pil180", Issue = 5 }],
        });

        await FinishFailed();

        L("parser").State.ShouldBe(LegState.Planned);
        _state.Cards().ShouldNotContain(c => c.Kind == "leg-failed");
        _state.Cards().Single(c => c.Kind == LegCommander.HoldKind).Detail.ShouldNotBeNull().ShouldContain("flown on DE1");
    }

    [Fact]
    public async Task AFailedFinishStillRingsWhenTheFollowUpHasLanded()
    {
        // Landed: its release is out or on its way.
        await FlyingParser();
        FollowUpFlight(state: FlightState.Landed);
        _state.PutFlight(Filing with { State = FlightState.Held, RepoFollowUps = [Record("COR1", "this node")], Connections = ["COR1"] });
        (await Leg(Verbs.FinishLeg, "flight/TIA1/parser", "failed", Failed)).Ok.ShouldBeTrue();
        L("parser").State.ShouldBe(LegState.Failed);
        _state.Cards(openOnly: true).ShouldContain(c => c.Kind == "leg-failed");
    }

    [Fact]
    public async Task AFailedFinishStillRingsForAHeldFlightWhoseFollowUpHasNoFlight()
    {
        await FlyingParser();
        _state.PutFlight(Filing with { State = FlightState.Held, RepoFollowUps = [Record()] });
        (await Leg(Verbs.FinishLeg, "flight/TIA1/parser", "failed", Failed)).Ok.ShouldBeTrue();
        L("parser").State.ShouldBe(LegState.Failed);
        _state.Cards(openOnly: true).Single(c => c.Kind == "leg-failed").Choices.Select(c => c.Verb).ShouldBe([Verbs.HoldForFollowUp, Verbs.GoAround]);
    }

    [Fact]
    public async Task AFailedFinishStillRingsForAHeldFlightNotConnectedToItsFollowUpFlight()
    {
        await FlyingParser();
        FollowUpFlight();
        _state.PutFlight(Filing with { State = FlightState.Held, RepoFollowUps = [Record("COR1", "this node")] });
        (await Leg(Verbs.FinishLeg, "flight/TIA1/parser", "failed", Failed)).Ok.ShouldBeTrue();
        L("parser").State.ShouldBe(LegState.Failed);
        _state.Cards(openOnly: true).ShouldContain(c => c.Kind == "leg-failed");
    }

    [Fact]
    public async Task ALegHeldByAFailedFinishStartsAgainWithThePinOnceThePackageIsUp()
    {
        await FlyingParser();
        var follow = FollowUpFlight();
        _state.PutFlight(Filing with { State = FlightState.Held, RepoFollowUps = [Record("COR1", "this node")], Connections = ["COR1"] });
        await FinishFailed();
        _feed.Publish("Drawboard.Core", "1.2.5");
        _state.PutFlight(_state.Flights().Single(f => f.Code == "COR1") with { State = FlightState.Landed });
        _state.PutFlight(Filing with { PackageWaits = [new PackageWait { Id = "Drawboard.Core", Line = "1.2", Above = "1.2.5", Producer = follow.Code, Since = Start, Commit = "abc1234" }] });
        await _flights.ReleaseLandedConnectionsAsync(Ct);

        _feed.Publish("Drawboard.Core", "1.2.6");
        _time.Advance(TimeSpan.FromMinutes(11));
        await _watch.LookAsync(Ct);
        _legs.Models = new RoleModels(null);
        var started = _workers.Started.Count;
        await _legs.AdvanceAllAsync(Ct);

        _workers.Started.Count.ShouldBe(started + 1);
        Filing.PackagePins.ShouldHaveSingleItem().Version.ShouldBe("1.2.6");
        L("parser").State.ShouldBe(LegState.Flying);
        _workers.Started.Last().Brief.ShouldContain("## Resumed after a hold for a follow-up");
        _workers.Started.Last().Brief.ShouldContain(Failed);
    }

    private sealed class FakeFleet(params IFleetPeer[] peers) : IFleet
    {
        IReadOnlyList<IFleetPeer> IFleet.Peers() => peers;
    }

    /// <summary>A peer that lists <see cref="Flights"/> and answers every command; it records what it was sent.</summary>
    private sealed class FakePeer(string name) : IFleetPeer
    {
        public string Name => name;

        public string Endpoint => $"{name.ToLowerInvariant()}.local:47731";

        public bool HasGrant => true;

        public bool InFleet => true;

        public RepoInfo[] Repos { get; init; } = [];

        public FlightRow[] Flights { get; init; } = [];

        public List<CommandRequest> Sent { get; } = [];

        public Task<NodeInfo> NodeAsync(CancellationToken cancellationToken) => Task.FromResult(new NodeInfo
        {
            WireVersion = NodeWire.Version, Version = "0", MachineName = name, MachinePrefix = name, ProcessId = 1, StartedAt = Start,
            DataFolder = "/data", SocketPath = "/sock", Stream = "s", Maintenance = false, AcceptsFleetFlights = true,
        });

        public Task<RepoInfo[]?> ReposAsync(CancellationToken cancellationToken) => Task.FromResult<RepoInfo[]?>(Repos);

        public Task<FleetLoad> LoadAsync(CancellationToken cancellationToken) => Task.FromResult(new FleetLoad(null, Flights, []));

        public Task<CommandResult> SendAsync(CommandRequest command, CancellationToken cancellationToken)
        {
            Sent.Add(command);
            return Task.FromResult(new CommandResult { Verb = command.Verb, Target = command.Target, Who = command.Who, Ok = true, Seq = 1 });
        }
    }
}
