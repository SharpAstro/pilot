using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// What a landing does with the follow-ups a flight recorded in other repos (PIL1340): each gets a flight with no one touching it, held on a
/// PackageWait when the landing releases a package its repo uses, made on a peer when only a peer holds the repo, and a failed create never
/// refuses the land and is retried without making a second flight. In memory: the model of git, a fake GitHub, a fake feed and a fake peer.
/// </summary>
public sealed class FollowUpLandTests : PackageWaitTestsBase
{
    private async Task<Rig> ProducerWithFollowUp(CrossRepoFollowUp followUp, string machine = "SE1")
    {
        var node = NewRig();
        node.Flights.Machine = machine;
        (await Drive(node, Verbs.CreateFlight, Verbs.RepoTarget(Repo), "1", "Issue 1")).Ok.ShouldBeTrue();
        var producer = Flight(node, "TIA1");
        node.State.PutFlight(producer with { RepoFollowUps = [followUp] });
        return node;
    }

    private static CrossRepoFollowUp Record(string repo = "SharpAstro/sdlapp", int issue = 5, bool package = false) =>
        new() { Repo = repo, Issue = issue, Title = "Use the new thing", Package = package, At = Start };

    private static FakePeer Peer(string name, string repo, string checkout) => new(name)
    {
        Repos = [new RepoInfo { Name = repo[(repo.IndexOf('/') + 1)..], Path = checkout, GitHub = repo }],
    };

    [Fact]
    public async Task ALandedFlightsFollowUpGetsAFlightOnItsIssueNamedOnTheRowAndCommentedOnTheIssue()
    {
        var node = await ProducerWithFollowUp(Record());

        await LandProducer(node);

        var made = node.State.Flights().Single(f => f.Repo == "sdlapp");
        made.Issue.ShouldBe(5);
        made.Title.ShouldBe("Use the new thing");
        var row = Flight(node, "TIA1").RepoFollowUps.ShouldHaveSingleItem();
        (row.Flight, row.Node, row.Problem).ShouldBe((made.Code, "SE1", null));
        row.Line().ShouldContain($"flight {made.Code} on SE1");
        var comment = _github.IssueComments.ShouldHaveSingleItem();
        comment.Number.ShouldBe(5);
        comment.Body.ShouldContain(made.Code);
        // The landing released nothing the repo uses, so the flight is free to fly.
        made.State.ShouldBe(FlightState.Flying);
        made.Connections.ShouldBeEmpty();
    }

    [Fact]
    public async Task AFollowUpOfARepoThatUsesTheReleasedPackageIsHeldOnAPackageWaitAndFliesOnceItIsOnTheFeed()
    {
        MakeRepoAReleaser();
        _feed.Publish("Drawboard.Core", "1.2.5");
        var node = await ProducerWithFollowUp(Record());

        await LandProducer(node);
        _github.Runs[MergeCommit] = [RunOf("success", Start.AddMinutes(1))];

        var made = node.State.Flights().Single(f => f.Repo == "sdlapp");
        made.State.ShouldBe(FlightState.Held);
        var wait = made.PackageWaits.ShouldHaveSingleItem();
        (wait.Id, wait.Line, wait.Above, wait.Producer).ShouldBe(("Drawboard.Core", "1.2", "1.2.5", "TIA1"));

        _feed.Publish("Drawboard.Core", "1.2.6");
        _time.Advance(TimeSpan.FromMinutes(11));
        await node.Watch.LookAsync(Ct);

        var flying = node.State.Flights().Single(f => f.Code == made.Code);
        flying.State.ShouldBe(FlightState.Flying);
        flying.PackageWaits.ShouldBeEmpty();
    }

    [Fact]
    public async Task AFollowUpRecordedAsNeededAsAPackageGetsNoWaitForPackagesItsProjectsDoNotNameAtLand()
    {
        // (d) The old direction is gone: a --package follow-up made at land is a consumer through ConsumesAsync only (PIL1552, #1544 defect 2).
        MakeRepoAReleaser();
        _feed.Publish("Drawboard.Core", "1.2.5");
        _repos.Seed("plainapp");
        var node = await ProducerWithFollowUp(Record("SharpAstro/plainapp", package: true));

        await LandProducer(node);

        var made = node.State.Flights().Single(f => f.Repo == "plainapp");
        made.PackageWaits.ShouldBeEmpty();
        made.Connections.ShouldBeEmpty();
        made.State.ShouldBe(FlightState.Flying);
    }

    [Fact]
    public async Task AFollowUpWhoseRepoOnlyAPeerHoldsIsMadeOnThatPeerThroughItsCreateFlight()
    {
        var peer = Peer("DE1", "SharpAstro/ghostapp", "D:/src/ghostapp");
        var node = await ProducerWithFollowUp(Record("SharpAstro/ghostapp", 9));
        node.Flights.Fleet = new FakeFleet(peer);
        _github.UnclonedRepos.Add("ghostapp");

        await LandProducer(node);

        var sent = peer.Sent.ShouldHaveSingleItem();
        (sent.Verb, sent.Target).ShouldBe((Verbs.CreateFlight, "repo/D:/src/ghostapp"));
        sent.Args.ShouldBe(["#9", "Use the new thing"]);
        node.State.Flights().ShouldNotContain(f => f.Repo == "ghostapp");
        var row = Flight(node, "TIA1").RepoFollowUps.ShouldHaveSingleItem();
        (row.Flight, row.Node).ShouldBe(("PIL180", "DE1"));
    }

    private static FakePeer LatePeer(string name, int late) => new(name)
    {
        Repos = [new RepoInfo { Name = "ghostapp", Path = "D:/src/ghostapp", GitHub = "SharpAstro/ghostapp" }],
        LateCreates = late,
    };

    [Fact]
    public async Task AFollowUpWhosePeerMadeItAndAnsweredLateIsRecordedByTheRepeatAndNoOtherNodeIsSentTheCreate()
    {
        var first = LatePeer("DE1", 1);
        var second = LatePeer("DE2", 0);
        var node = await ProducerWithFollowUp(Record("SharpAstro/ghostapp", 9));
        node.Flights.Fleet = new FakeFleet(first, second);
        _github.UnclonedRepos.Add("ghostapp");

        await LandProducer(node);

        var row = Flight(node, "TIA1").RepoFollowUps.ShouldHaveSingleItem();
        (row.Flight, row.Node, row.Problem).ShouldBe(("PIL180", "DE1", null));
        first.Sent.Count(c => c.Verb == Verbs.CreateFlight).ShouldBe(2);
        second.Sent.ShouldNotContain(c => c.Verb == Verbs.CreateFlight);
        first.Sent.Where(c => c.Verb == Verbs.CreateFlight).Select(c => c.RequestId).Distinct().ShouldHaveSingleItem().ShouldNotBeNull().ShouldEndWith("@DE1");
    }

    [Fact]
    public async Task AFollowUpWhosePeerIsSilentOnTheRepeatIsLeftForTheNextTryNamingTheNodeAndSentToNoOther()
    {
        var first = LatePeer("DE1", 2);
        var second = LatePeer("DE2", 0);
        var node = await ProducerWithFollowUp(Record("SharpAstro/ghostapp", 9));
        node.Flights.Fleet = new FakeFleet(first, second);
        _github.UnclonedRepos.Add("ghostapp");

        await LandProducer(node);

        var row = Flight(node, "TIA1").RepoFollowUps.ShouldHaveSingleItem();
        row.Flight.ShouldBeNull();
        row.Problem.ShouldNotBeNull().ShouldContain("DE1 took it");
        row.Problem.ShouldContain("pilot status --node DE1");
        second.Sent.ShouldNotContain(c => c.Verb == Verbs.CreateFlight);
    }

    [Fact]
    public async Task APeerFollowUpNeededAsAPackageIsMadeAtLandWithNoCardAndNoGround()
    {
        MakeRepoAReleaser();
        _feed.Publish("Drawboard.Core", "1.2.5");
        var peer = Peer("DE1", "SharpAstro/ghostapp", "D:/src/ghostapp");
        var node = await ProducerWithFollowUp(Record("SharpAstro/ghostapp", 9, package: true));
        node.Flights.Fleet = new FakeFleet(peer);
        _github.UnclonedRepos.Add("ghostapp");

        await LandProducer(node);

        node.State.Cards().ShouldNotContain(c => c.Kind == FlightCommander.FollowUpPackageKind);
        peer.Sent.ShouldNotContain(c => c.Verb == Verbs.Ground);
        Flight(node, "TIA1").RepoFollowUps.ShouldHaveSingleItem().Flight.ShouldBe("PIL180");
    }

    [Fact]
    public async Task ACreateThatFailsNeverRefusesTheLandAndIsRetriedWithoutMakingASecondFlight()
    {
        // The folder is no git checkout, so its PILOT.md cannot be read: nothing can make the flight yet, and the row keeps the read's words.
        Directory.CreateDirectory(Path.Combine(_root, "brokenapp"));
        var node = await ProducerWithFollowUp(Record("SharpAstro/brokenapp", 3));

        await LandProducer(node);

        Flight(node, "TIA1").State.ShouldBe(FlightState.Landed);
        node.State.Flights().ShouldNotContain(f => f.Repo == "brokenapp");
        var row = Flight(node, "TIA1").RepoFollowUps.ShouldHaveSingleItem();
        row.Flight.ShouldBeNull();
        row.Problem.ShouldNotBeNull().ShouldContain("PILOT.md could not be read");
        row.Line().ShouldContain("last try:");

        _repos.Seed("brokenapp");
        await node.Flights.EnsureFollowUpFlightsAsync("TIA1", Ct);
        await node.Flights.EnsureFollowUpFlightsAsync("TIA1", Ct);

        var made = node.State.Flights().Single(f => f.Repo == "brokenapp");
        var done = Flight(node, "TIA1").RepoFollowUps.ShouldHaveSingleItem();
        (done.Flight, done.Problem).ShouldBe((made.Code, null));
    }

    [Fact]
    public async Task AFollowUpIssueThatAlreadyHasAFlightRecordsThatFlightAndMakesNoSecond()
    {
        var node = await ProducerWithFollowUp(Record());
        (await Drive(node, Verbs.CreateFlight, Verbs.RepoTarget(Consumer), "5", "Already flying")).Ok.ShouldBeTrue();
        var existing = node.State.Flights().Single(f => f.Repo == "sdlapp");

        await LandProducer(node);

        node.State.Flights().Count(f => f.Repo == "sdlapp").ShouldBe(1);
        Flight(node, "TIA1").RepoFollowUps.ShouldHaveSingleItem().Flight.ShouldBe(existing.Code);
        Flight(node, existing.Code).Connections.ShouldBeEmpty();
    }

    [Fact]
    public async Task ASecondEnsureWhileAPeerCreateIsStillAnsweringStartsNoSecondRunAndMakesOneFlight()
    {
        var peer = Peer("DE1", "SharpAstro/ghostapp", "D:/src/ghostapp");
        peer.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var node = await ProducerWithFollowUp(Record("SharpAstro/ghostapp", 9));
        node.Flights.Fleet = new FakeFleet(peer);
        _github.UnclonedRepos.Add("ghostapp");
        // Landing with the peer's answer held back: the run for the flight is in flight, off the lock.
        var landing = LandProducer(node);
        await peer.Reached.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);

        await node.Flights.EnsureFollowUpFlightsAsync("TIA1", Ct);

        peer.Sent.Count(c => c.Verb == Verbs.CreateFlight).ShouldBe(1);
        peer.Gate.SetResult();
        await landing;
        peer.Sent.Count(c => c.Verb == Verbs.CreateFlight).ShouldBe(1);
        Flight(node, "TIA1").RepoFollowUps.ShouldHaveSingleItem().Flight.ShouldBe("PIL180");
    }

    // PIL1552: a --package follow-up is the other direction. SDL2 (sdlapp, whose project names Drawboard.Core) waits for the release of tianwen's
    // flight, which is made when the follow-up is recorded; the feed and the land are the ones PackageWait already reads.

    private async Task<Rig> FilingFlight()
    {
        MakeRepoAReleaser();
        _feed.Publish("Drawboard.Core", "1.2.5");
        var node = NewRig();
        node.Flights.Machine = "SE1";
        (await Drive(node, Verbs.CreateFlight, Verbs.RepoTarget(Consumer), "2", "Issue 2")).Ok.ShouldBeTrue();
        return node;
    }

    private Task<CommandResult> RecordFollowUp(Rig node, bool package, string repo = "SharpAstro/tianwen") =>
        Drive(node, Verbs.FlightFollowUp, "flight/SDL2", package ? [repo, "Release the thing", "The thing is needed.", Verbs.PackageFlag] : [repo, "Release the thing", "The thing is needed."]);

    private async Task LandByMerge(Rig node, string code, int number)
    {
        var flight = Flight(node, code);
        var head = Git(flight.Worktree, "rev-parse", "HEAD");
        _github.Pr = GhAnswers.PullRequestByBranch("merged", number: number, head: head, url: $"https://github.com/x/r/pull/{number}", mergeCommit: MergeCommit, mergedAt: null);
        await node.Flights.LandAfterMergeAsync(code, head, Ct);
        Flight(node, code).State.ShouldBe(FlightState.Landed);
    }

    [Fact]
    public async Task APackageRecordOnAFlyingFlightMakesTheFollowUpsFlightAtOnceAndHoldsTheFilingFlightOnIt()
    {
        var node = await FilingFlight();

        var result = await RecordFollowUp(node, package: true);

        result.Ok.ShouldBeTrue(result.Error);
        var made = node.State.Flights().Single(f => f.Repo == "tianwen");
        made.Code.ShouldBe("TIA1");
        made.State.ShouldBe(FlightState.Flying);
        made.Connections.ShouldBeEmpty();
        var filing = Flight(node, "SDL2");
        filing.State.ShouldBe(FlightState.Held);
        filing.Connections.ShouldBe(["TIA1"]);
        var row = filing.RepoFollowUps.ShouldHaveSingleItem();
        (row.Flight, row.Node, row.Problem).ShouldBe(("TIA1", "SE1", null));
        _github.IssueComments.ShouldHaveSingleItem().Body.ShouldContain("needs it as a published package");
    }

    [Fact]
    public async Task ThatFollowUpFlightLandingGivesTheFilingFlightAWaitOnlyForAPackageItsProjectsNameAndItFliesWithAPin()
    {
        var node = await FilingFlight();
        // tianwen releases a second package that sdlapp's projects do not name.
        Directory.CreateDirectory(Path.Combine(Repo, "src", "Other"));
        File.WriteAllText(Path.Combine(Repo, "src", "Other", "Other.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><PackageId>Other.Pkg</PackageId></PropertyGroup></Project>\n");
        Commit(Repo, "another package");
        (await RecordFollowUp(node, package: true)).Ok.ShouldBeTrue();

        await LandProducer(node);
        _github.Runs[MergeCommit] = [RunOf("success", Start.AddMinutes(1))];

        var waiting = Flight(node, "SDL2");
        waiting.State.ShouldBe(FlightState.Held);
        waiting.PackageWaits.ShouldHaveSingleItem().Id.ShouldBe("Drawboard.Core");

        _feed.Publish("Drawboard.Core", "1.2.6");
        _time.Advance(TimeSpan.FromMinutes(11));
        await node.Watch.LookAsync(Ct);

        var flying = Flight(node, "SDL2");
        flying.State.ShouldBe(FlightState.Flying);
        flying.PackageWaits.ShouldBeEmpty();
        var pin = flying.PackagePins.ShouldHaveSingleItem();
        (pin.Id, pin.Version, pin.Producer).ShouldBe(("Drawboard.Core", "1.2.6", "TIA1"));
    }

    [Fact]
    public async Task ARecordWithoutPackageMakesNoFlightUntilTheFilingFlightLandsAndThenMakesItAsBefore()
    {
        var node = await FilingFlight();

        (await RecordFollowUp(node, package: false)).Ok.ShouldBeTrue();

        node.State.Flights().ShouldNotContain(f => f.Repo == "tianwen");
        var filing = Flight(node, "SDL2");
        (filing.State, filing.Connections).ShouldBe((FlightState.Flying, []));
        filing.RepoFollowUps.ShouldHaveSingleItem().Flight.ShouldBeNull();
        // The step cannot be run for it by hand either: its flight is for the landing.
        (await Drive(node, Verbs.EnsureFollowUps, "flight/SDL2")).Ok.ShouldBeFalse();

        await LandByMerge(node, "SDL2", 8);

        var made = node.State.Flights().Single(f => f.Repo == "tianwen");
        Flight(node, "SDL2").RepoFollowUps.ShouldHaveSingleItem().Flight.ShouldBe(made.Code);
    }

    [Fact]
    public async Task ACreateThatFailsAtTheRecordIsOnTheRowAndMadeByTheNextEnsureWhileTheFlightFlies()
    {
        var node = await FilingFlight();
        // Another node's label on the follow-up issue: not made here, and no peer to make it on.
        _github.SetIssueLabels(1, "pilot node: DE1");

        var result = await RecordFollowUp(node, package: true);

        result.Ok.ShouldBeTrue(result.Error);
        node.State.Flights().ShouldNotContain(f => f.Repo == "tianwen");
        var row = Flight(node, "SDL2").RepoFollowUps.ShouldHaveSingleItem();
        row.Flight.ShouldBeNull();
        row.Problem.ShouldNotBeNull().ShouldContain("not made here");
        Flight(node, "SDL2").State.ShouldBe(FlightState.Flying);

        _github.SetIssueLabels(1);
        await node.Flights.EnsureFollowUpFlightsAsync("SDL2", Ct);
        await node.Flights.EnsureFollowUpFlightsAsync("SDL2", Ct);

        var made = node.State.Flights().Single(f => f.Repo == "tianwen");
        var filing = Flight(node, "SDL2");
        filing.RepoFollowUps.ShouldHaveSingleItem().Flight.ShouldBe(made.Code);
        filing.State.ShouldBe(FlightState.Held);
        filing.Connections.ShouldBe([made.Code]);
    }

    private static FlightRow PeerFlight(string code, string repo, string path, int issue, FlightState state = FlightState.Flying) => new()
    {
        Code = code, Repo = repo, RepoPath = path, Issue = issue, Branch = $"flight/{code.ToLowerInvariant()}", Worktree = $"{path}/{code}", Base = "main", State = state, CreatedAt = Start,
    };

    [Fact]
    public async Task APackageRecordMadeOnAPeerConnectsTheFilingFlightToItThroughAPeerConnection()
    {
        var node = await FilingFlight();
        var peer = new FakePeer("DE1")
        {
            Repos = [new RepoInfo { Name = "tianwen", Path = "D:/src/tianwen", GitHub = "SharpAstro/tianwen" }],
            Flights = [PeerFlight("PIL180", "tianwen", "D:/src/tianwen", 1)],
        };
        node.Flights.Fleet = new FakeFleet(peer);
        _github.SetIssueLabels(1, "pilot node: DE1");

        var result = await RecordFollowUp(node, package: true);

        result.Ok.ShouldBeTrue(result.Error);
        peer.Sent.ShouldContain(c => c.Verb == Verbs.CreateFlight);
        var filing = Flight(node, "SDL2");
        filing.State.ShouldBe(FlightState.Held);
        var wait = filing.PeerConnections.ShouldHaveSingleItem();
        (wait.Code, wait.Node).ShouldBe(("PIL180", "DE1"));
        var row = filing.RepoFollowUps.ShouldHaveSingleItem();
        (row.Flight, row.Node, row.Problem).ShouldBe(("PIL180", "DE1", null));
    }

    [Fact]
    public async Task APackageRecordFindingALiveFlightOnAPeerConnectsToItAndCreatesNoSecond()
    {
        var node = await FilingFlight();
        var peer = new FakePeer("DE1")
        {
            Repos = [new RepoInfo { Name = "tianwen", Path = "D:/src/tianwen", GitHub = "SharpAstro/tianwen" }],
            Flights = [PeerFlight("PIL181", "tianwen", "D:/src/tianwen", 1)],
            CreateError = "tianwen already has PIL181, which flies #1",
        };
        node.Flights.Fleet = new FakeFleet(peer);
        _github.SetIssueLabels(1, "pilot node: DE1");

        var result = await RecordFollowUp(node, package: true);

        result.Ok.ShouldBeTrue(result.Error);
        peer.Sent.Count(c => c.Verb == Verbs.CreateFlight).ShouldBe(1);
        var filing = Flight(node, "SDL2");
        filing.PeerConnections.ShouldHaveSingleItem().Code.ShouldBe("PIL181");
        filing.State.ShouldBe(FlightState.Held);
    }

    [Fact]
    public async Task APackageRecordFindingALiveFlightHereConnectsToItAndCreatesNoSecond()
    {
        var node = await FilingFlight();
        // tianwen already flies the issue the follow-up opens.
        (await Drive(node, Verbs.CreateFlight, Verbs.RepoTarget(Repo), "1", "Already flying")).Ok.ShouldBeTrue();
        var existing = node.State.Flights().Single(f => f.Repo == "tianwen");

        var result = await RecordFollowUp(node, package: true);

        result.Ok.ShouldBeTrue(result.Error);
        node.State.Flights().Count(f => f.Repo == "tianwen").ShouldBe(1);
        var filing = Flight(node, "SDL2");
        filing.Connections.ShouldBe([existing.Code]);
        filing.RepoFollowUps.ShouldHaveSingleItem().Flight.ShouldBe(existing.Code);
    }

    [Fact]
    public async Task AConnectThatFailsIsSaidInTheAnswerAndOnTheRowAndTheNextEnsureConnectsAgain()
    {
        var node = await FilingFlight();
        var peer = new FakePeer("DE1")
        {
            Repos = [new RepoInfo { Name = "tianwen", Path = "D:/src/tianwen", GitHub = "SharpAstro/tianwen" }],
        };
        node.Flights.Fleet = new FakeFleet(peer);
        var stderr = new StringWriter();
        node.Flights.Error = stderr;
        _github.SetIssueLabels(1, "pilot node: DE1");

        // The peer made the flight but does not list it yet: the connect fails.
        var result = await RecordFollowUp(node, package: true);
        // The flight exists, so stderr says the connect failed, not that there is no flight.
        stderr.ToString().ShouldContain("has flight PIL180 but is not connected to it");
        stderr.ToString().ShouldNotContain("has no flight yet");

        result.Ok.ShouldBeTrue(result.Error);
        result.Made.ShouldNotBeNull().ShouldContain("not connected");
        var row = Flight(node, "SDL2").RepoFollowUps.ShouldHaveSingleItem();
        row.Flight.ShouldBe("PIL180");
        row.Problem.ShouldNotBeNull();
        row.Line().ShouldContain("not connected");
        Flight(node, "SDL2").PeerConnections.ShouldBeEmpty();

        var listed = new FakePeer("DE1") { Repos = peer.Repos, Flights = [PeerFlight("PIL180", "tianwen", "D:/src/tianwen", 1)] };
        node.Flights.Fleet = new FakeFleet(listed);
        await node.Flights.EnsureFollowUpFlightsAsync("SDL2", Ct);

        var filing = Flight(node, "SDL2");
        filing.PeerConnections.ShouldHaveSingleItem().Code.ShouldBe("PIL180");
        filing.RepoFollowUps.ShouldHaveSingleItem().Problem.ShouldBeNull();
        listed.Sent.ShouldNotContain(c => c.Verb == Verbs.CreateFlight);
    }

    private sealed class FakeFleet(params IFleetPeer[] peers) : IFleet
    {
        IReadOnlyList<IFleetPeer> IFleet.Peers() => peers;
    }

    private sealed class FakePeer(string name) : IFleetPeer
    {
        public string Name => name;

        public string Endpoint => $"{name.ToLowerInvariant()}.local:47731";

        public bool HasToken => true;

        public bool HasGrant => true;

        public bool InFleet => true;

        public RepoInfo[] Repos { get; init; } = [];

        /// <summary>The flights this peer lists, of any repo.</summary>
        public FlightRow[] Flights { get; init; } = [];

        public List<CommandRequest> Sent { get; } = [];

        /// <summary>When set, a create-flight is refused with it (the peer's "already has PIL181, ..." for an issue it flies).</summary>
        public string? CreateError { get; init; }

        /// <summary>When set, a create-flight waits on it (an event, no spin) after raising <see cref="Reached"/>.</summary>
        public TaskCompletionSource? Gate { get; set; }

        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>When set, a ground waits on it (an event, no spin) after raising <see cref="GroundReached"/>.</summary>
        public TaskCompletionSource? GroundGate { get; set; }

        public TaskCompletionSource GroundReached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<NodeInfo> NodeAsync(CancellationToken cancellationToken) => Task.FromResult(new NodeInfo
        {
            WireVersion = NodeWire.Version, Version = "0", MachineName = name, MachinePrefix = name, ProcessId = 1, StartedAt = Start,
            DataFolder = "/data", SocketPath = "/sock", Stream = "s", Maintenance = false, AcceptsFleetFlights = true,
        });

        public Task<RepoInfo[]?> ReposAsync(CancellationToken cancellationToken) => Task.FromResult<RepoInfo[]?>(Repos);

        public Task<FleetLoad> LoadAsync(CancellationToken cancellationToken) => Task.FromResult(new FleetLoad(null, Flights, []));

        public async Task<CommandResult> SendAsync(CommandRequest command, CancellationToken cancellationToken)
        {
            Sent.Add(command);
            if (Gate is { } gate && command.Verb == Verbs.CreateFlight)
            {
                Reached.TrySetResult();
                await gate.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            }
            if (GroundGate is { } groundGate && command.Verb == Verbs.Ground)
            {
                GroundReached.TrySetResult();
                await groundGate.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            }
            if (command.Verb == Verbs.CreateFlight && CreateError is { } error)
            {
                return new CommandResult { Verb = command.Verb, Target = command.Target, Who = command.Who, Ok = false, Error = error, Seq = 1 };
            }
            var made = new CommandResult { Verb = command.Verb, Target = command.Target, Who = command.Who, Ok = true, Made = "PIL180", Seq = 1 };
            if (command.Verb == Verbs.CreateFlight && Sent.Count(c => c.Verb == Verbs.CreateFlight) <= LateCreates)
            {
                // The peer made the flight, and its answer came past the write budget.
                throw new PeerAnswerLateException(name, TimeSpan.FromSeconds(8));
            }
            return made;
        }

        /// <summary>The first this many create-flights are taken and then answered late.</summary>
        public int LateCreates { get; init; }
    }
}
