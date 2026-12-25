using Microsoft.Extensions.DependencyInjection;
using Pilot.Commands;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A job a session hands to another node (pilot #229): the node hands it to that peer as a node-owned job and keeps a mirror row, which no local path runs,
/// recovers, counts or kills and which the owner's wait counts. Two in-memory nodes: the peer is a <see cref="NodeHarness"/> on an in-memory launcher, wrapped as an
/// <see cref="IFleetPeer"/> as the admission tests wrap theirs. No real process, network or wall clock.
/// </summary>
[Collection(JobsCollection.Name)]
public sealed class RemoteJobTests : JobTestsBase
{
    private const string Owner = "a1b2c3d4";
    private const string OwnerName = "se1-tia1-parser";

    public RemoteJobTests() : base(fakeLauncher: true)
    {
    }

    private static Task<NodeHarness> PeerNodeAsync() =>
        NodeHarness.StartAsync(Ct, machine: "BB1", jobLauncher: new FakeJobLauncher(TimeProvider.System));

    private CommandRequest HandOver(NodeHarness peer, string cwd, string line, string[]? flags = null, string? requestId = null, string target = "session/" + Owner) => new()
    {
        Verb = Verbs.Run, Target = target, Args = [Verbs.PeerArg, peer.Options.Machine, .. flags ?? [], cwd, "0", line], Who = OwnerName, RequestId = requestId,
    };

    private static JobRow Mirror(string id, JobState state, DateTimeOffset? ended = null) => new()
    {
        Id = id, Node = "BB1", RemoteId = "j9", Command = "dotnet test", Cwd = "/data/tia", Owner = Owner, OwnerName = OwnerName, Flight = "TIA1", Leg = "parser",
        State = state, Step = "handed to BB1, which runs it as j9", LogPath = "", Timeout = JobRunner.DefaultTimeout, StartedAt = DateTimeOffset.UtcNow, EndedAt = ended,
    };

    /// <summary>The peer path to a harness node: what the LAN would carry, handed to that node's own commands.</summary>
    private sealed class TestPeer(NodeHarness node) : IFleetPeer
    {
        public string Name => node.Options.Machine;

        public string Endpoint => $"{node.Options.Machine.ToLowerInvariant()}.local:47731";

        public bool HasGrant { get; init; } = true;

        public Task<NodeInfo> NodeAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<RepoInfo[]?> ReposAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<FleetLoad> LoadAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<CommandResult> SendAsync(CommandRequest command, CancellationToken cancellationToken) =>
            node.App.Services.GetRequiredService<NodeCommands>().RunAsync(command, cancellationToken);
    }

    private sealed class ListFleet(params IFleetPeer[] peers) : IFleet
    {
        public IReadOnlyList<IFleetPeer> Peers() => peers;
    }

    [Fact]
    public async Task ARunWithThePeerNamedMakesTheJobOnThePeerAndTheMirrorRowHere()
    {
        await using var x = await PeerNodeAsync();
        await using var a = await NodeHarness.StartAsync(Ct, machine: "AA1", jobLauncher: new FakeJobLauncher(TimeProvider.System));
        a.App.Services.GetRequiredService<FlightCommander>().Fleet = new ListFleet(new TestPeer(x));
        a.State.PutSession(_state.Sessions().Single());
        var folder = x.Folder;

        var result = await a.App.Services.GetRequiredService<NodeCommands>().RunAsync(HandOver(x, folder, Echo("on x")), Ct);

        result.Ok.ShouldBeTrue(result.Error);
        var remote = x.State.Jobs().ShouldHaveSingleItem();
        // The peer runs it as a job of its own: no session of ours to wake there, and the folder is the one named.
        (remote.Owner, remote.OwnerName, remote.Node, remote.Cwd).ShouldBe((null, null, null, folder));
        remote.Command.ShouldContain("on x");
        var mirror = a.State.Jobs().ShouldHaveSingleItem();
        (mirror.Id, result.Made).ShouldBe((mirror.Id, mirror.Id));
        (mirror.Node, mirror.RemoteId, mirror.Owner, mirror.OwnerName, mirror.Flight, mirror.Leg, mirror.State, mirror.Cwd)
            .ShouldBe(("BB1", remote.Id, Owner, OwnerName, "TIA1", "parser", JobState.Queued, folder));
        mirror.LogPath.ShouldBeEmpty();
        mirror.Step.ShouldNotBeNull().ShouldContain("BB1");
        result.Way.ShouldNotBeNull().ShouldContain("BB1");
        result.Way.ShouldContain(remote.Id);
    }

    [Fact]
    public async Task ARunForAPeerThatCameOverTheLanWithAGrantIsRefusedAndMakesNoMirrorRow()
    {
        await using var x = await PeerNodeAsync();
        await using var a = await NodeHarness.StartAsync(Ct, machine: "AA1", jobLauncher: new FakeJobLauncher(TimeProvider.System));
        a.App.Services.GetRequiredService<FlightCommander>().Fleet = new ListFleet(new TestPeer(x));
        a.State.PutSession(_state.Sessions().Single());

        var result = await a.App.Services.GetRequiredService<NodeCommands>().RunAsync(HandOver(x, x.Folder, Echo("never")) with { Grant = "grant-of-b" }, Ct);

        result.Ok.ShouldBeFalse();
        result.Error.ShouldNotBeNull().ShouldContain("own sessions");
        x.State.Jobs().ShouldBeEmpty();
        a.State.Jobs().ShouldBeEmpty();
    }

    [Fact]
    public async Task TheJobLogRouteForAMirrorRowRefusesNamingWhereToReadIt()
    {
        await using var a = await NodeHarness.StartAsync(Ct, machine: "AA1", jobLauncher: new FakeJobLauncher(TimeProvider.System));
        a.State.PutJob(Mirror("j4", JobState.Running));

        var log = await a.Client.GetJobLogAsync("j4", Ct);

        log.Success.ShouldBeFalse();
        log.Error.ShouldContain("pilot job j9 log --node BB1");
    }

    [Fact]
    public async Task ARetryOfTheSameCommandMakesNoSecondJobOnThePeer()
    {
        await using var x = await PeerNodeAsync();
        var fleet = new ListFleet(new TestPeer(x));

        var first = await _jobs.HandOverAsync(HandOver(x, x.Folder, Echo("once"), requestId: "req-1"), fleet, Ct);
        var again = await _jobs.HandOverAsync(HandOver(x, x.Folder, Echo("once"), requestId: "req-1"), fleet, Ct);

        (first.Ok, again.Ok).ShouldBe((true, true), first.Error + again.Error);
        x.State.Jobs().ShouldHaveSingleItem();
    }

    /// <summary>A peer whose first <paramref name="late"/> sends run on the harness node and then throw the late-answer exception, as a peer that took the command does past the write budget.</summary>
    private sealed class LatePeer(NodeHarness node, int late) : IFleetPeer
    {
        private readonly TestPeer _inner = new(node);

        public List<string?> Ids { get; } = [];

        public string Name => _inner.Name;

        public string Endpoint => _inner.Endpoint;

        public bool HasGrant => true;

        public Task<NodeInfo> NodeAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<RepoInfo[]?> ReposAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<FleetLoad> LoadAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public async Task<CommandResult> SendAsync(CommandRequest command, CancellationToken cancellationToken)
        {
            Ids.Add(command.RequestId);
            var answer = await _inner.SendAsync(command, cancellationToken);
            if (Ids.Count <= late)
            {
                throw new PeerAnswerLateException(Name, TimeSpan.FromSeconds(8));
            }
            return answer;
        }
    }

    [Fact]
    public async Task ARunWhoseAnswerIsLateIsAskedAgainByItsIdAndMakesOneJobThereAndOneMirrorRowHere()
    {
        await using var x = await PeerNodeAsync();
        var peer = new LatePeer(x, late: 1);

        var result = await _jobs.HandOverAsync(HandOver(x, x.Folder, Echo("late"), requestId: "req-late"), new ListFleet(peer), Ct);

        result.Ok.ShouldBeTrue(result.Error);
        peer.Ids.ShouldBe(["req-late@BB1", "req-late@BB1"]);
        x.State.Jobs().ShouldHaveSingleItem();
        _state.Jobs().ShouldHaveSingleItem().Node.ShouldBe("BB1");
    }

    [Fact]
    public async Task ARunWhosePeerIsSilentOnTheRepeatSaysItTookTheRunAndNamesPilotJobsAndMakesNoMirrorRow()
    {
        await using var x = await PeerNodeAsync();
        var peer = new LatePeer(x, late: 2);

        var result = await _jobs.HandOverAsync(HandOver(x, x.Folder, Echo("silent"), requestId: "req-silent"), new ListFleet(peer), Ct);

        result.Ok.ShouldBeFalse();
        result.Error.ShouldNotBeNull().ShouldContain("took the run");
        result.Error.ShouldContain("pilot jobs --node BB1");
        result.Error.ShouldNotContain("Nothing is known to be running");
        _state.Jobs().ShouldBeEmpty();
        x.State.Jobs().ShouldHaveSingleItem();
    }

    [Fact]
    public async Task ARunSentWithNoRequestIdReachesThePeerWithAMintedIdEndingAtThePeer()
    {
        await using var x = await PeerNodeAsync();
        var peer = new LatePeer(x, late: 0);

        var result = await _jobs.HandOverAsync(HandOver(x, x.Folder, Echo("minted")), new ListFleet(peer), Ct);

        result.Ok.ShouldBeTrue(result.Error);
        peer.Ids.ShouldHaveSingleItem().ShouldNotBeNull().ShouldEndWith("@BB1");
    }

    [Fact]
    public async Task ThePeersRefusalForAMissingFolderNamesTheMachineAndCwdAndLeavesNoMirrorRow()
    {
        await using var x = await PeerNodeAsync();

        var result = await _jobs.HandOverAsync(HandOver(x, Path.Combine(x.Folder, "no-plane-here"), Echo("x")), new ListFleet(new TestPeer(x)), Ct);

        result.Ok.ShouldBeFalse();
        result.Error.ShouldNotBeNull().ShouldContain("there is no folder");
        result.Error.ShouldContain("--cwd");
        result.Error.ShouldContain("BB1");
        _state.Jobs().ShouldBeEmpty();
        x.State.Jobs().ShouldBeEmpty();
    }

    [Fact]
    public async Task APeerWithNoGrantOrNoNameIsRefusedNamingPilotConnect()
    {
        await using var x = await PeerNodeAsync();

        var none = await _jobs.HandOverAsync(HandOver(x, x.Folder, Echo("x")), new ListFleet(new TestPeer(x) { HasGrant = false }), Ct);
        var unknown = await _jobs.HandOverAsync(HandOver(x, x.Folder, Echo("x")), new ListFleet(), Ct);

        none.Error.ShouldNotBeNull().ShouldContain("pilot connect BB1");
        unknown.Error.ShouldNotBeNull().ShouldContain("pilot connect BB1");
        _state.Jobs().ShouldBeEmpty();
    }

    [Fact]
    public async Task AFlightsSessionCannotApproveItsOwnWholeSuiteOrKeepAJobOnAPeer()
    {
        await using var x = await PeerNodeAsync();
        var fleet = new ListFleet(new TestPeer(x));

        var suite = await _jobs.HandOverAsync(HandOver(x, x.Folder, "dotnet test src/Pilot.Node.Tests", [Verbs.WholeSuiteArg, "all of it"]), fleet, Ct);
        var keep = await _jobs.HandOverAsync(HandOver(x, x.Folder, Echo("night"), [Verbs.KeepArg]), fleet, Ct);

        suite.Error.ShouldNotBeNull().ShouldContain("can't approve its own whole suite");
        keep.Error.ShouldNotBeNull().ShouldContain(Verbs.KeepArg);
        x.State.Jobs().ShouldBeEmpty();
        _state.Jobs().ShouldBeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFlightsSessionWhoseLegWasPlannedForItHandsAWholeSuiteToAPeer(bool mark)
    {
        await using var x = await PeerNodeAsync();
        _state.PutLeg(new LegRow
        {
            Flight = "TIA1", Name = "parser", Order = 1, Goal = "g", State = LegState.Flying,
            DoneWhen = mark ? $"d\n{CheckScope.LegRunsMark}emitter change" : "d",
            Checklist = mark ? [] : [new CheckItem { Text = "the whole unit suite once, because the emitter changed (--whole-suite \"emitter change\")" }],
        });

        var result = await _jobs.HandOverAsync(HandOver(x, x.Folder, "dotnet test src/Pilot.Node.Tests", [Verbs.WholeSuiteArg, "emitter change"]), new ListFleet(new TestPeer(x)), Ct);

        result.Ok.ShouldBeTrue(result.Error);
        x.State.Jobs().ShouldHaveSingleItem().WholeSuite.ShouldBe("emitter change");
    }

    [Fact]
    public async Task AQueuedMirrorRowIsNeverStartedHereAndARunningOneTakesNoSlotAndIsLeftUntouchedByRecovery()
    {
        _state.PutJob(Mirror("j50", JobState.Queued));
        _state.PutJob(Mirror("j51", JobState.Running));
        var before = _state.Jobs().OrderBy(j => j.Id).ToArray();

        await _jobs.RecoverAsync(Ct);

        _state.Jobs().OrderBy(j => j.Id).ShouldBe(before);
        // One slot (MaxRunning 1): a running mirror that counted would hold this job queued behind it.
        var local = Run(Echo("here")).Made.ShouldNotBeNull();
        await Until(local, j => j.EndedAt is not null);

        Fake.ShouldNotBeNull().Starts.Select(s => s.JobId).ShouldBe([local]);
        _state.Jobs().Single(j => j.Id == "j50").State.ShouldBe(JobState.Queued);
        _state.Jobs().Single(j => j.Id == "j51").State.ShouldBe(JobState.Running);
        _jobs.CountedRunning().ShouldBeEmpty();
        JobQueue.HolderLine(_state.Jobs(), DateTimeOffset.UtcNow).ShouldBeNull();
        JobQueue.SlotsLine(_state.Jobs()).ShouldBeNull();
    }

    [Fact]
    public async Task ACancelOfAMirrorRowEndsNoLocalProcessAndWithNoGrantForItsPeerSaysWhatToDo()
    {
        _state.PutJob(Mirror("j50", JobState.Queued));

        var result = await _jobs.CancelAsync(new CommandRequest { Verb = Verbs.CancelJob, Target = Verbs.JobTarget("j50"), Who = "controller" }, Ct);

        result.Error.ShouldNotBeNull().ShouldContain("no grant for BB1");
        result.Error.ShouldContain("pilot job j9 cancel --node BB1");
        _state.Jobs().Single().State.ShouldBe(JobState.Queued);
    }

    [Theory]
    [InlineData(JobState.Queued)]
    [InlineData(JobState.Running)]
    public async Task AnIdleWorkerWithAMirrorRowQueuedOrRunningIsNotNudgedAndIsOnceItHasEnded(JobState open)
    {
        var start = new DateTimeOffset(2026, 10, 20, 9, 0, 0, TimeSpan.Zero);
        var time = new ManualTime(start);
        var state = new NodeState(new InMemoryJournal(), time);
        var said = new List<CommandRequest>();
        var watch = new LegWatch(state, (command, _) => { said.Add(command); return Task.FromResult(state.Complete(command, null)); }, time) { Pilot = "pilot --node-socket \"/tmp/n.sock\"" };
        state.PutLeg(new LegRow
        {
            Flight = "TIA1", Name = "parser", Order = 1, Goal = "Parse it", DoneWhen = "It parses", Checklist = [new CheckItem { Text = "Test it" }],
            State = LegState.Flying, Worker = OwnerName, WorkerJob = Owner, StartedAt = start,
        });
        state.PutSession(new SessionRow
        {
            Id = Owner, SessionId = Owner + "-0000-4000-8000-000000000000", Name = OwnerName, Kind = SessionKind.Background, Cwd = "/work/tia1", Role = SessionRole.Worker,
            Flight = "TIA1", Leg = "parser", ContextTokens = 0, ContextWindow = 200_000, State = SessionState.Idle, SpendWeighted = 0, LastResponseAt = start, StartedAt = start,
        });
        state.PutJob(Mirror("j2", open) with { StartedAt = start });

        foreach (var _ in Enumerable.Range(0, 4))
        {
            time.Advance(TimeSpan.FromMinutes(5));
            await watch.LookAsync(Ct);
        }
        said.ShouldBeEmpty();
        state.Cards(openOnly: true).ShouldBeEmpty();

        // It ended and was told: the idle clock starts from then, and the worker is nudged as any idle one.
        var now = time.GetUtcNow();
        state.PutJob(state.Jobs().Single() with { State = JobState.Succeeded, EndedAt = now, Told = true, ToldAt = now });
        time.Advance(TimeSpan.FromMinutes(10));
        await watch.LookAsync(Ct);

        said.ShouldNotBeEmpty();
    }

    [Fact]
    public async Task TheCliRefusesARelativeCwdWithNodeFromASessionOfThisMachinesNode()
    {
        await using var here = await NodeHarness.StartAsync(Ct, machine: "AA1", jobLauncher: new FakeJobLauncher(TimeProvider.System));
        var port = FreePort();
        await using var there = await NodeHarness.StartAsync(Ct, machine: "BB1", lanPort: port, jobLauncher: new FakeJobLauncher(TimeProvider.System));
        var sessionId = Owner + "-0000-4000-8000-000000000000";
        here.State.PutSession(_state.Sessions().Single() with { SessionId = sessionId, Cwd = here.Folder });
        var tokens = Path.Combine(here.Options.DataFolder, "client-grants.json");
        Environment.SetEnvironmentVariable("PILOT_CLIENT_GRANTS", tokens);
        try
        {
            async Task<(int Exit, string Error, string Output)> Pilot(params string[] args)
            {
                var output = new StringWriter();
                var error = new StringWriter();
                var exit = await PilotCommand.RunAsync(["--node", $"127.0.0.1:{port}", "--node-socket", here.SocketPath, .. args], here.Folder, output, error, Ct, sessionId: sessionId);
                return (exit, error.ToString(), output.ToString());
            }

            var relative = await Pilot("run", "--cwd", "plane", "--", "dotnet", "build");
            relative.Exit.ShouldBe(2, relative.Error + relative.Output);
            relative.Error.ShouldContain("--cwd");
            relative.Error.ShouldContain("full path");
            here.State.Jobs().ShouldBeEmpty();
            there.State.Jobs().ShouldBeEmpty();
        }
        finally
        {
            Environment.SetEnvironmentVariable("PILOT_CLIENT_GRANTS", null);
        }
    }

    [Theory]
    [InlineData(@"C:\work\plane", true)]
    [InlineData("c:/work/plane", true)]
    [InlineData("/home/seb/plane", true)]
    [InlineData(@"\\nas\share\plane", true)]
    [InlineData("plane", false)]
    [InlineData(@"..\plane", false)]
    [InlineData("./plane", false)]
    [InlineData("", false)]
    public void AFullPathOnAnyMachineIsToldFromARelativeOne(string path, bool full) => PilotCommand.IsFullPath(path).ShouldBe(full);

    private static int FreePort()
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        return ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
    }
}
