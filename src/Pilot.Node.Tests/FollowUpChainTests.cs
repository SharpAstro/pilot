using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A follow-up's own follow-up passes the wait on (pilot #1718, gap 2): SDL2 waits on tianwen's TIA1 for a <c>--package</c> follow-up; when TIA1
/// lands having follow-ups of its own, SDL2 waits on those flights too (a chained row, connected), and its failed leg is restarted only once the
/// whole chain has landed. In memory: the model of git, a fake GitHub, a fake clock, a fake peer; no real process and no wall-clock wait.
/// </summary>
public sealed class FollowUpChainTests : PackageWaitTestsBase
{
    private static CrossRepoFollowUp Record(string repo, int issue, bool package = false) =>
        new() { Repo = repo, Issue = issue, Title = "Next thing", Package = package, At = Start };

    private async Task<Rig> FilingFlight()
    {
        var node = NewRig();
        node.Flights.Machine = "SE1";
        _repos.Seed("plainapp");
        _repos.Seed("lastapp");
        (await Drive(node, Verbs.CreateFlight, Verbs.RepoTarget(Consumer), "2", "Issue 2")).Ok.ShouldBeTrue();
        var result = await Drive(node, Verbs.FlightFollowUp, "flight/SDL2", "SharpAstro/tianwen", "Release the thing", "Needed.", Verbs.PackageFlag);
        result.Ok.ShouldBeTrue(result.Error);
        Flight(node, "TIA1").Repo.ShouldBe("tianwen");
        return node;
    }

    private async Task LandByMerge(Rig node, string code, int number)
    {
        var flight = Flight(node, code);
        var head = Git(flight.Worktree, "rev-parse", "HEAD");
        _github.Pr = GhAnswers.PullRequestByBranch("merged", number: number, head: head, url: $"https://github.com/x/r/pull/{number}", mergeCommit: MergeCommit, mergedAt: null);
        await node.Flights.LandAfterMergeAsync(code, head, Ct);
        Flight(node, code).State.ShouldBe(FlightState.Landed);
    }

    private void Follows(Rig node, string code, params CrossRepoFollowUp[] followUps) =>
        node.State.PutFlight(Flight(node, code) with { RepoFollowUps = [.. Flight(node, code).RepoFollowUps, .. followUps] });

    private static string CodeOf(Rig node, string repo) => node.State.Flights().Single(f => f.Repo == repo).Code;

    private static void FailParser(Rig node) =>
        node.State.PutLeg(new LegRow
        {
            Flight = "SDL2", Name = "parser", Order = 1, Goal = "Parse", DoneWhen = "It parses", State = LegState.Failed, FinishedAt = Start.AddMinutes(1),
        });

    private (LegWatch Watch, List<CommandRequest> Sent) Watcher(Rig node)
    {
        var sent = new List<CommandRequest>();
        return (new LegWatch(node.State, (c, _) =>
        {
            sent.Add(c);
            return Task.FromResult(new CommandResult { Verb = c.Verb, Target = c.Target, Who = c.Who, Ok = true, Seq = 1 });
        }, _time), sent);
    }

    [Fact]
    public async Task AFollowUpOfTheFollowUpIsWaitedOnAtItsLandingAndTheFailedLegIsNotRestartedOnTheFirstAlone()
    {
        var node = await FilingFlight();
        Follows(node, "TIA1", Record("SharpAstro/plainapp", 5));
        FailParser(node);
        var (watch, sent) = Watcher(node);

        await LandByMerge(node, "TIA1", 7);

        var y = CodeOf(node, "plainapp");
        var filing = Flight(node, "SDL2");
        var chained = filing.RepoFollowUps.Single(u => u.Via is not null);
        (chained.Flight, chained.Via, chained.Package).ShouldBe((y, "TIA1", true));
        chained.Line().ShouldContain("via TIA1");
        filing.Connections.ShouldBe([y]);
        filing.State.ShouldBe(FlightState.Held);

        await watch.LookAsync(Ct);

        sent.ShouldBeEmpty();
        Flight(node, "SDL2").State.ShouldBe(FlightState.Held);
    }

    [Fact]
    public async Task TheLegIsSentRoundOnceWhenTheWholeChainHasLandAndTheReasonNamesBoth()
    {
        var node = await FilingFlight();
        Follows(node, "TIA1", Record("SharpAstro/plainapp", 5));
        FailParser(node);
        var (watch, sent) = Watcher(node);
        await LandByMerge(node, "TIA1", 7);
        await watch.LookAsync(Ct);
        sent.ShouldBeEmpty();

        await LandByMerge(node, CodeOf(node, "plainapp"), 8);
        Flight(node, "SDL2").State.ShouldBe(FlightState.Flying);
        await watch.LookAsync(Ct);
        await watch.LookAsync(Ct);

        var round = sent.ShouldHaveSingleItem();
        round.Verb.ShouldBe(Verbs.GoAround);
        round.Args.ShouldNotBeNull()[0].ShouldContain($"TIA1 landed, {CodeOf(node, "plainapp")} landed");
    }

    [Fact]
    public async Task AChainTwoDeepWaitsForTheThirdFlightToo()
    {
        var node = await FilingFlight();
        Follows(node, "TIA1", Record("SharpAstro/plainapp", 5));
        FailParser(node);
        var (watch, sent) = Watcher(node);
        await LandByMerge(node, "TIA1", 7);
        var y = CodeOf(node, "plainapp");
        Follows(node, y, Record("SharpAstro/lastapp", 6));

        await LandByMerge(node, y, 8);

        var z = CodeOf(node, "lastapp");
        var filing = Flight(node, "SDL2");
        filing.RepoFollowUps.Single(u => u.Flight == z).Via.ShouldBe(y);
        filing.Connections.ShouldBe([z]);
        filing.State.ShouldBe(FlightState.Held);
        await watch.LookAsync(Ct);
        sent.ShouldBeEmpty();

        await LandByMerge(node, z, 9);
        await watch.LookAsync(Ct);

        var round = sent.ShouldHaveSingleItem();
        round.Args.ShouldNotBeNull()[0].ShouldContain($"TIA1 landed, {y} landed, {z} landed");
    }

    [Fact]
    public async Task AChainedFlightThatIsTheWaiterItselfOrOneItAlreadyWaitsOnAddsNothingAndRefusesNoLanding()
    {
        var node = await FilingFlight();
        // TIA1's follow-ups: SDL2's own issue (the waiter itself), and plainapp#5, which SDL2 already waits on.
        (await Drive(node, Verbs.CreateFlight, Verbs.RepoTarget(Path.Combine(_root, "plainapp")), "5", "Already flying")).Ok.ShouldBeTrue();
        var y = CodeOf(node, "plainapp");
        (await Drive(node, Verbs.Connect, "flight/SDL2", y)).Ok.ShouldBeTrue();
        Follows(node, "TIA1", Record("SharpAstro/sdlapp", 2), Record("SharpAstro/plainapp", 5));
        var before = Flight(node, "SDL2").RepoFollowUps.Length;

        await LandByMerge(node, "TIA1", 7);

        var filing = Flight(node, "SDL2");
        filing.RepoFollowUps.Length.ShouldBe(before);
        filing.RepoFollowUps.Count(u => u.Via != null).ShouldBe(0);
        filing.Connections.ShouldBe([y]);
    }

    [Fact]
    public async Task AChainedFlightOnAPeerBecomesAPeerConnectionAndTheLegDoesNotResumeOnTheFirstAlone()
    {
        var node = await FilingFlight();
        var peer = new FakePeer("DE1")
        {
            Repos = [new RepoInfo { Name = "ghostapp", Path = "D:/src/ghostapp", GitHub = "SharpAstro/ghostapp" }],
            Flights = [new FlightRow
            {
                Code = "PIL180", Repo = "ghostapp", RepoPath = "D:/src/ghostapp", Issue = 9, Branch = "flight/pil180", Worktree = "D:/src/ghostapp/PIL180", Base = "main",
                State = FlightState.Flying, CreatedAt = Start,
            }],
        };
        node.Flights.Fleet = new FakeFleet(peer);
        _github.UnclonedRepos.Add("ghostapp");
        Follows(node, "TIA1", Record("SharpAstro/ghostapp", 9));
        FailParser(node);
        var (watch, sent) = Watcher(node);

        await LandByMerge(node, "TIA1", 7);

        var filing = Flight(node, "SDL2");
        var chained = filing.RepoFollowUps.Single(u => u.Via is not null);
        (chained.Flight, chained.Node).ShouldBe(("PIL180", "DE1"));
        filing.PeerConnections.ShouldHaveSingleItem().Code.ShouldBe("PIL180");
        filing.State.ShouldBe(FlightState.Held);
        await watch.LookAsync(Ct);
        sent.ShouldBeEmpty();
    }

    private static FlightRow PeerFlight(FlightState state, string repo = "ghostapp", int issue = 9) => new()
    {
        Code = "PIL180", Repo = repo, RepoPath = $"D:/src/{repo}", Issue = issue, Branch = "flight/pil180", Worktree = $"D:/src/{repo}/PIL180", Base = "main",
        State = state, CreatedAt = Start,
    };

    [Fact]
    public async Task ASweepAfterThePeersFlightIsRecordedAndBeforeTheChainSendsNothing()
    {
        var node = await FilingFlight();
        // plainapp is cloned here but its issue carries DE1's label: DE1 makes the flight, and the issue is commented once it is recorded, with the
        // lock let go. DE1 lists the flight once it made it, so the chain's connect finds it.
        _github.SetIssueLabels(5, "pilot node: DE1");
        var peer = new FakePeer("DE1") { Repos = [new RepoInfo { Name = "plainapp", Path = "D:/src/plainapp", GitHub = "SharpAstro/plainapp" }] };
        peer.OnSend = () =>
        {
            peer.Flights = [PeerFlight(FlightState.Flying, "plainapp", 5)];
            return Task.CompletedTask;
        };
        node.Flights.Fleet = new FakeFleet(peer);
        Follows(node, "TIA1", Record("SharpAstro/plainapp", 5));
        FailParser(node);
        var (watch, sent) = Watcher(node);
        var swept = 0;
        // The window of the review: TIA1 landed, SDL2 released, PIL180 recorded on TIA1's row, the chained row on SDL2 not made yet.
        _github.OnCall = async call =>
        {
            if (call == nameof(FakeGitHub.CommentIssueAsync) && Flight(node, "TIA1").RepoFollowUps.Any(u => u.Flight == "PIL180")
                && !Flight(node, "SDL2").RepoFollowUps.Any(u => u.Via != null))
            {
                Flight(node, "SDL2").State.ShouldBe(FlightState.Flying);
                await watch.LookAsync(Ct);
                swept++;
            }
        };

        await LandByMerge(node, "TIA1", 7);

        swept.ShouldBeGreaterThan(0);
        sent.ShouldBeEmpty();
        var filing = Flight(node, "SDL2");
        (filing.RepoFollowUps.Single(u => u.Via is not null).Flight, filing.State).ShouldBe(("PIL180", FlightState.Held));
        // The look in the window marked nothing, so the restart is still to come once PIL180 lands.
        filing.RepoFollowUps.ShouldAllBe(u => u.Resumed == null);
    }

    [Fact]
    public async Task ASweepRunFromInsideThePeerAskSendsNothingBecauseTheChainIsNotPassedOnYet()
    {
        var node = await FilingFlight();
        var peer = new FakePeer("DE1") { Repos = [new RepoInfo { Name = "ghostapp", Path = "D:/src/ghostapp", GitHub = "SharpAstro/ghostapp" }], Flights = [PeerFlight(FlightState.Flying)] };
        node.Flights.Fleet = new FakeFleet(peer);
        _github.UnclonedRepos.Add("ghostapp");
        Follows(node, "TIA1", Record("SharpAstro/ghostapp", 9));
        FailParser(node);
        var (watch, sent) = Watcher(node);
        var swept = 0;
        // The window of the review: TIA1 is landed, SDL2 released, the chained row not made yet, the lock let go while the peer is asked.
        peer.OnSend = async () =>
        {
            Flight(node, "SDL2").RepoFollowUps.ShouldNotContain(u => u.Via != null);
            await watch.LookAsync(Ct);
            swept++;
        };

        await LandByMerge(node, "TIA1", 7);

        swept.ShouldBeGreaterThan(0);
        sent.ShouldBeEmpty();
    }

    [Fact]
    public async Task APeerReportingTheChainedFlightLandedMarksTheRowAndTheLegIsSentRoundOnceNamingBoth()
    {
        var node = await FilingFlight();
        var peer = new FakePeer("DE1") { Repos = [new RepoInfo { Name = "ghostapp", Path = "D:/src/ghostapp", GitHub = "SharpAstro/ghostapp" }], Flights = [PeerFlight(FlightState.Flying)] };
        node.Flights.Fleet = new FakeFleet(peer);
        _github.UnclonedRepos.Add("ghostapp");
        Follows(node, "TIA1", Record("SharpAstro/ghostapp", 9));
        FailParser(node);
        var (watch, sent) = Watcher(node);
        await LandByMerge(node, "TIA1", 7);
        await watch.LookAsync(Ct);
        sent.ShouldBeEmpty();

        peer.Flights = [PeerFlight(FlightState.Landed)];
        await node.Flights.LookAtPeerConnectionsAsync(Ct);

        Flight(node, "SDL2").RepoFollowUps.Single(u => u.Via is not null).Landed.ShouldNotBeNull();
        await watch.LookAsync(Ct);
        await watch.LookAsync(Ct);
        var around = sent.Where(c => c.Verb == Verbs.GoAround).ToList();
        around.ShouldHaveSingleItem().Args[0].ShouldContain("PIL180 landed");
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

        public FlightRow[] Flights { get; set; } = [];

        public Func<Task>? OnSend { get; set; }

        public Task<NodeInfo> NodeAsync(CancellationToken cancellationToken) => Task.FromResult(new NodeInfo
        {
            WireVersion = NodeWire.Version, Version = "0", MachineName = name, MachinePrefix = name, ProcessId = 1, StartedAt = Start,
            DataFolder = "/data", SocketPath = "/sock", Stream = "s", Maintenance = false, AcceptsFleetFlights = true,
        });

        public Task<RepoInfo[]?> ReposAsync(CancellationToken cancellationToken) => Task.FromResult<RepoInfo[]?>(Repos);

        public Task<FleetLoad> LoadAsync(CancellationToken cancellationToken) => Task.FromResult(new FleetLoad(null, Flights, []));

        public async Task<CommandResult> SendAsync(CommandRequest command, CancellationToken cancellationToken)
        {
            if (OnSend is { } on)
            {
                await on();
            }
            return new CommandResult { Verb = command.Verb, Target = command.Target, Who = command.Who, Ok = true, Made = "PIL180", Seq = 1 };
        }
    }
}
