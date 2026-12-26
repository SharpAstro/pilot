using System.Net;
using System.Net.Sockets;
using LAN.Lib;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The keeper of SSH tunnels, on fakes: a launcher whose handles a test ends, a probe a test answers, a clock a test moves and a temp data folder. The keeper is
/// stepped by the test (StepAsync), so nothing here starts ssh, waits on the wall clock or watches a file.
/// </summary>
public sealed class SshTunnelsTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "p2t", "sst-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly TimerTime _clock = new(new DateTimeOffset(2026, 12, 21, 9, 0, 0, TimeSpan.Zero));
    private readonly FakeLauncher _launcher;
    private readonly List<string> _log = [];
    private Func<SshNode, string?> _answer = _ => null;
    private readonly List<string> _asked = [];
    private int _nextPid = 1000;

    public SshTunnelsTests()
    {
        _launcher = new FakeLauncher(_clock, () => _nextPid++);
    }

    public void Dispose() => TestDirs.DeleteTree(_folder);

    private SshNodeFile Nodes => new(Path.Combine(_folder, "ssh-nodes.json"));

    private string PidFile => Path.Combine(_folder, "ssh-tunnels.pids.json");

    private SshTunnels Keeper(Func<int, DateTimeOffset?>? startOf = null, Action<int>? kill = null, IWakeSignal? wake = null) =>
        new(Nodes, _launcher, (node, _) => { _asked.Add(node.Name); return Task.FromResult(_answer(node)); }, _clock, PidFile, wake, _log.Add)
        {
            StartOf = startOf ?? (_ => null),
            Kill = kill ?? (_ => { }),
        };

    private void Entries(params SshNode[] nodes) => Nodes.Update(e => { e.Clear(); e.AddRange(nodes); return true; });

    private static readonly SshNode Vm1 = new("VM1", "me@vm1", 50001);

    private static readonly SshNode Vm2 = new("VM2", "vm2-alias", 2222, 50002);

    private sealed class FakeHandle(DateTimeOffset startedAt, int pid) : ITunnelHandle
    {
        private readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Exited => _exited.Task;

        public string? LastError { get; set; }

        public int Pid { get; } = pid;

        public DateTimeOffset StartedAt { get; } = startedAt;

        public bool Ended { get; private set; }

        public void End()
        {
            Ended = true;
            _exited.TrySetResult();
        }

        /// <summary>ssh exits by itself, saying <paramref name="error"/> last.</summary>
        public void Exit(string? error)
        {
            LastError = error;
            _exited.TrySetResult();
        }
    }

    private sealed class FakeLauncher(TimeProvider clock, Func<int> pid) : ITunnelLauncher
    {
        public List<(SshNode Node, FakeHandle Handle)> Started { get; } = [];

        public ITunnelHandle Start(SshNode node)
        {
            var handle = new FakeHandle(clock.GetUtcNow(), pid());
            Started.Add((node, handle));
            return handle;
        }

        public FakeHandle Latest(string name) => Started.Last(s => s.Node.Name == name).Handle;
    }

    private sealed class FakeWake : IWakeSignal
    {
        public Action? OnWake { get; private set; }

        public TaskCompletionSource Subscribed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IDisposable Subscribe(Action onWake)
        {
            OnWake = onWake;
            Subscribed.TrySetResult();
            return new Gone();
        }

        private sealed class Gone : IDisposable
        {
            public void Dispose()
            {
            }
        }
    }

    [Fact]
    public async Task OneTunnelIsStartedPerEntryAndRowsSayConnecting()
    {
        Entries(Vm1, Vm2);
        var keeper = Keeper();

        await keeper.StepAsync(Ct);

        _launcher.Started.Select(s => s.Node.Name).ShouldBe(["VM1", "VM2"]);
        var rows = keeper.Rows().ShouldNotBeNull();
        rows.Select(r => (r.Name, r.Target, r.Local, r.State)).ShouldBe([("VM1", "me@vm1", "127.0.0.1:50001", "connecting"), ("VM2", "vm2-alias", "127.0.0.1:50002", "connecting")]);
        // No entry, no row; a step with nothing changed starts nothing more.
        await keeper.StepAsync(Ct);
        _launcher.Started.Count.ShouldBe(2);
    }

    [Fact]
    public async Task NoEntriesMeansNoRowsAndNoSsh()
    {
        var keeper = Keeper();

        (await keeper.StepAsync(Ct)).ShouldBeNull();

        keeper.Rows().ShouldBeNull();
        _launcher.Started.ShouldBeEmpty();
    }

    [Fact]
    public async Task AnExitRestartsAfterABackOffThatGrowsAndResetsOnceUpAMinute()
    {
        Entries(Vm1);
        var keeper = Keeper();
        await keeper.StepAsync(Ct);

        // 1 s, then 2 s, then 5 s.
        foreach (var delay in new[] { 1, 2, 5 })
        {
            _launcher.Latest("VM1").Exit("ssh: connect to host vm1 port 22: Connection refused");
            var started = _launcher.Started.Count;
            var next = await keeper.StepAsync(Ct);
            keeper.Rows().ShouldHaveSingleItem().State.ShouldBe("down");
            next.ShouldBe(_clock.GetUtcNow() + TimeSpan.FromSeconds(delay));
            _clock.Advance(TimeSpan.FromSeconds(delay) - TimeSpan.FromMilliseconds(1));
            await keeper.StepAsync(Ct);
            _launcher.Started.Count.ShouldBe(started);
            _clock.Advance(TimeSpan.FromMilliseconds(1));
            await keeper.StepAsync(Ct);
            _launcher.Started.Count.ShouldBe(started + 1);
        }

        // Up for more than a minute, then it exits: the back-off starts over at 1 s.
        _clock.Advance(TimeSpan.FromSeconds(61));
        await keeper.StepAsync(Ct);
        _launcher.Latest("VM1").Exit("Connection reset");
        var before = _launcher.Started.Count;
        await keeper.StepAsync(Ct);
        _clock.Advance(TimeSpan.FromSeconds(1));
        await keeper.StepAsync(Ct);
        _launcher.Started.Count.ShouldBe(before + 1);
    }

    [Fact]
    public async Task TheBackOffEndsAtAMinute()
    {
        Entries(Vm1);
        var keeper = Keeper();
        await keeper.StepAsync(Ct);

        DateTimeOffset? next = null;
        foreach (var _ in Enumerable.Range(0, 9))
        {
            _launcher.Latest("VM1").Exit("down");
            next = await keeper.StepAsync(Ct);
            _clock.Advance(next.ShouldNotBeNull() - _clock.GetUtcNow());
            await keeper.StepAsync(Ct);
        }

        _launcher.Latest("VM1").Exit("down");
        (await keeper.StepAsync(Ct)).ShouldBe(_clock.GetUtcNow() + TimeSpan.FromSeconds(60));
    }

    [Fact]
    public async Task ANetworkWakeEndsAndRestartsEveryTunnelAtOnceEvenOneWaitingOutABackOff()
    {
        Entries(Vm1, Vm2);
        var wake = new FakeWake();
        var keeper = Keeper(wake: wake);
        await keeper.StepAsync(Ct);
        var first = _launcher.Latest("VM1");
        // VM2 exited and waits for its back-off.
        _launcher.Latest("VM2").Exit("Connection refused");
        await keeper.StepAsync(Ct);
        _launcher.Started.Count.ShouldBe(2);

        keeper.Wake();
        await keeper.StepAsync(Ct);

        first.Ended.ShouldBeTrue();
        _launcher.Started.Select(s => s.Node.Name).ShouldBe(["VM1", "VM2", "VM1", "VM2"]);
        keeper.Rows().ShouldNotBeNull().ShouldAllBe(r => r.State == "connecting");
    }

    [Fact]
    public async Task TheWakeSignalIsSubscribedByTheService()
    {
        var wake = new FakeWake();
        var keeper = Keeper(wake: wake);
        using var stopping = new CancellationTokenSource();

        // The subscription is made before the loop's first await, but the host may run the loop on another thread, so the test waits for the
        // subscription itself (with a deadline). With no entry the loop then waits on its signal alone (no timer), and the stop ends the wait.
        await keeper.StartAsync(stopping.Token);
        try
        {
            await wake.Subscribed.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            wake.OnWake.ShouldNotBeNull();
        }
        finally
        {
            await keeper.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task TwoFailedProbesInARowEndAndRestartARunningTunnel()
    {
        Entries(Vm1);
        var keeper = Keeper();
        await keeper.StepAsync(Ct);
        var first = _launcher.Latest("VM1");
        _answer = _ => "VM1 did not answer through 127.0.0.1:50001 within 5 s";

        _clock.Advance(SshTunnels.FirstProbe);
        await keeper.StepAsync(Ct);
        var row = keeper.Rows().ShouldHaveSingleItem();
        (row.State, row.Error).ShouldBe(("no-node", "VM1 did not answer through 127.0.0.1:50001 within 5 s"));
        first.Ended.ShouldBeFalse();

        _clock.Advance(SshTunnels.ProbeEvery);
        await keeper.StepAsync(Ct);
        first.Ended.ShouldBeTrue();
        await keeper.StepAsync(Ct);
        _launcher.Started.Count.ShouldBe(2);
        keeper.Rows().ShouldHaveSingleItem().State.ShouldBe("connecting");
    }

    [Fact]
    public async Task AFailedProbeFollowedByAnAnswerIsNotTwoInARow()
    {
        Entries(Vm1);
        var keeper = Keeper();
        await keeper.StepAsync(Ct);
        var first = _launcher.Latest("VM1");

        _answer = _ => "no answer";
        _clock.Advance(SshTunnels.FirstProbe);
        await keeper.StepAsync(Ct);
        _answer = _ => null;
        _clock.Advance(SshTunnels.ProbeEvery);
        await keeper.StepAsync(Ct);
        keeper.Rows().ShouldHaveSingleItem().State.ShouldBe("up");
        _answer = _ => "no answer";
        _clock.Advance(SshTunnels.ProbeEvery);
        await keeper.StepAsync(Ct);

        first.Ended.ShouldBeFalse();
        _launcher.Started.Count.ShouldBe(1);
    }

    /// <summary>ssh has done its part when something answers, and to pair the two anew takes the forward: only what answers is wrong, and the row says what.</summary>
    [Fact]
    public async Task ATunnelAtWhoseEndSomethingElseAnswersSaysSoAndIsLeftAsItIs()
    {
        Entries(Vm1);
        var keeper = Keeper();
        await keeper.StepAsync(Ct);
        var first = _launcher.Latest("VM1");
        _answer = _ => throw new HttpRequestException("wrapped", new SealedRefusedException("VM1 did not prove the key it was paired with"));

        _clock.Advance(SshTunnels.FirstProbe);
        for (var i = 0; i < 3; i++)
        {
            await keeper.StepAsync(Ct);
            _clock.Advance(SshTunnels.ProbeEvery);
        }

        var row = keeper.Rows().ShouldHaveSingleItem();
        (row.State, row.Error).ShouldBe(("no-node", "VM1 did not prove the key it was paired with"));
        (first.Ended, _launcher.Started.Count).ShouldBe((false, 1));
        _answer = _ => null;
        await keeper.StepAsync(Ct);
        keeper.Rows().ShouldHaveSingleItem().State.ShouldBe("up");
    }

    [Fact]
    public async Task ANodeThatThisMachineIsPairedWithProvesItToTheProbeAndNothingElseIsTakenForIt()
    {
        using var machine = new PairedTestMachine();
        await using var node = await NodeHarness.StartAsync(Ct, lanPort: PairedTestMachine.FreePort(), machine: "VM1");
        await using var other = await NodeHarness.StartAsync(Ct, lanPort: PairedTestMachine.FreePort(), machine: "VM1");
        var held = new HeldGrantFile(machine.Held);
        static SshNode To(NodeHarness there) => new("VM1", "me@vm1", there.Options.LanPort);

        (await SshTunnels.AskNodeAsync(To(other), held, Ct)).ShouldBeNull("nothing is held for it yet, and a node answers");
        new Pilot.Commands.HeldGrants(machine.Held).SavePaired("VM1", To(node).Local, await machine.PairWithAsync(node, "DE1"));

        (await SshTunnels.AskNodeAsync(To(node), held, Ct)).ShouldBeNull();
        SealedRefusedException.In(await Should.ThrowAsync<Exception>(() => SshTunnels.AskNodeAsync(To(other), held, Ct))).ShouldNotBeNull();
    }

    /// <summary>ssh takes a connection for a node that is not running, and ends it: the node is away, and a command waits for it as for one whose port is closed.</summary>
    [Fact]
    public async Task ANodeThatIsNotRunningAtTheFarEndIsAwayAndNotAnotherOne()
    {
        using var machine = new PairedTestMachine();
        await machine.Keys.ReadOrMakeAsync(Ct);
        using var ssh = new TcpListener(IPAddress.Loopback, 0);
        ssh.Start();
        var ends = Task.Run(async () =>
        {
            while (true)
            {
                (await ssh.AcceptTcpClientAsync(Ct)).Dispose();
            }
        }, Ct);
        var node = new SshNode("VM1", "me@vm1", ((IPEndPoint)ssh.LocalEndpoint).Port);
        var pairing = PairedTestMachine.PairingWithSomebody();
        var held = new HeldGrantFile(machine.Held);
        held.Update(entries => { entries.Add(new HeldGrant("VM1", node.Local, pairing)); return true; });

        (await SshTunnels.AskNodeAsync(node, held, Ct)).ShouldNotBeNull().ShouldStartWith($"VM1 did not answer through {node.Local}: ");
        using var client = NodeClient.Remote(node.Local, pairing, "VM1", machine.Keys);
        Pilot.Commands.NodeWait.IsRefused(await Should.ThrowAsync<HttpRequestException>(() => client.GetNodeAsync(Ct))).ShouldBeTrue();

        ssh.Stop();
        await Should.ThrowAsync<Exception>(ends);
    }

    [Fact]
    public async Task ARunningTunnelIsAskedEveryThirtySecondsAndNotBetween()
    {
        Entries(Vm1);
        var keeper = Keeper();
        await keeper.StepAsync(Ct);

        _clock.Advance(SshTunnels.FirstProbe);
        await keeper.StepAsync(Ct);
        _clock.Advance(TimeSpan.FromSeconds(29));
        await keeper.StepAsync(Ct);
        _asked.Count.ShouldBe(1);
        _clock.Advance(TimeSpan.FromSeconds(1));
        await keeper.StepAsync(Ct);

        _asked.ShouldBe(["VM1", "VM1"]);
    }

    [Fact]
    public async Task AnEntryRemovedFromTheFileHasItsTunnelEnded()
    {
        Entries(Vm1, Vm2);
        var keeper = Keeper();
        await keeper.StepAsync(Ct);

        Entries(Vm2);
        await keeper.StepAsync(Ct);

        _launcher.Latest("VM1").Ended.ShouldBeTrue();
        _launcher.Latest("VM2").Ended.ShouldBeFalse();
        keeper.Rows().ShouldHaveSingleItem().Name.ShouldBe("VM2");
        _log.ShouldContain(l => l.Contains("VM1") && l.Contains("no longer in ssh-nodes.json"));
    }

    [Fact]
    public async Task AChangedEntryRestartsItsTunnelOnTheNewTargetAtOnce()
    {
        Entries(Vm1);
        var keeper = Keeper();
        await keeper.StepAsync(Ct);

        Entries(Vm1 with { Target = "other@vm1" });
        await keeper.StepAsync(Ct);

        _launcher.Started.Select(s => s.Node.Target).ShouldBe(["me@vm1", "other@vm1"]);
        _launcher.Started[0].Handle.Ended.ShouldBeTrue();
    }

    [Fact]
    public async Task StoppingEndsEveryTunnel()
    {
        Entries(Vm1, Vm2);
        var keeper = Keeper();
        await keeper.StepAsync(Ct);

        keeper.EndAll();

        _launcher.Started.ShouldAllBe(s => s.Handle.Ended);
        File.ReadAllText(PidFile).Trim().ShouldBe("[]");
    }

    [Fact]
    public async Task EachSshPidAndStartTimeIsRecordedAndForgottenWhenItEnds()
    {
        Entries(Vm1);
        var keeper = Keeper();
        await keeper.StepAsync(Ct);

        var recorded = File.ReadAllText(PidFile);
        recorded.ShouldContain("\"pid\": 1000");
        recorded.ShouldContain("VM1");

        Entries();
        await keeper.StepAsync(Ct);
        File.ReadAllText(PidFile).Trim().ShouldBe("[]");
    }

    [Fact]
    public async Task ALeftoverSshIsEndedOnlyWhenItsStartTimeMatchesTheRecord()
    {
        var started = new DateTimeOffset(2026, 12, 21, 7, 30, 0, TimeSpan.Zero);
        Directory.CreateDirectory(_folder);
        File.WriteAllText(PidFile, $$"""
            [
              { "name": "VM1", "pid": 4242, "startedAt": "{{started:O}}" },
              { "name": "VM2", "pid": 4343, "startedAt": "{{started:O}}" },
              { "name": "VM3", "pid": 4444, "startedAt": "{{started:O}}" }
            ]
            """);
        var killed = new List<int>();
        var keeper = Keeper(
            startOf: pid => pid switch
            {
                4242 => started.AddMilliseconds(400),
                // Another process now holds the pid: it started at another time.
                4343 => started.AddHours(1),
                _ => null,
            },
            kill: killed.Add);

        await keeper.StepAsync(Ct);

        killed.ShouldBe([4242]);
        _log.ShouldContain(l => l.Contains("VM1") && l.Contains("4242"));
        _log.ShouldNotContain(l => l.Contains("4343"));
        // Once: a later step does not read the record again.
        await keeper.StepAsync(Ct);
        killed.ShouldBe([4242]);
    }

    [Fact]
    public async Task TheRowSaysUpOnceTheNodeAnswersAndSaysWhatToDoForAKnownError()
    {
        Entries(Vm1);
        var keeper = Keeper();
        await keeper.StepAsync(Ct);

        _clock.Advance(SshTunnels.FirstProbe);
        await keeper.StepAsync(Ct);
        var up = keeper.Rows().ShouldHaveSingleItem();
        (up.State, up.Error).ShouldBe(("up", null));
        up.Since.ShouldBe(_clock.GetUtcNow());

        _launcher.Latest("VM1").Exit("me@vm1: Permission denied (publickey).");
        await keeper.StepAsync(Ct);
        var down = keeper.Rows().ShouldHaveSingleItem();
        down.State.ShouldBe("down");
        down.Error.ShouldNotBeNull().ShouldContain("Permission denied (publickey)");
        down.Error.ShouldContain("use a key or an agent");
    }

    [Theory]
    [InlineData("Host key verification failed.", "Run ssh me@vm1 once by hand to accept its host key")]
    [InlineData("Permission denied (publickey,password).", "BatchMode asks no password: use a key or an agent")]
    [InlineData("bind [127.0.0.1]:50001: Address already in use", "Another program holds local port 50001: remove the node and add it again")]
    public void KnownErrorsSayWhatToDo(string said, string advice)
    {
        var line = SshTunnels.Explain(said, Vm1);

        line.ShouldStartWith(said);
        line.ShouldContain(advice);
    }

    [Fact]
    public void AnUnknownErrorIsSshsOwnLine() => SshTunnels.Explain("Connection timed out", Vm1).ShouldBe("Connection timed out");

    [Fact]
    public async Task AnExitWithNoWordSaysSshExited()
    {
        Entries(Vm1);
        var keeper = Keeper();
        await keeper.StepAsync(Ct);

        _launcher.Latest("VM1").Exit(null);
        await keeper.StepAsync(Ct);

        keeper.Rows().ShouldHaveSingleItem().Error.ShouldBe("ssh exited");
    }

    [Fact]
    public async Task TheLogHasOneLineWhenATunnelGoesUpOrDownNeverPerProbe()
    {
        Entries(Vm1);
        var keeper = Keeper();
        await keeper.StepAsync(Ct);
        _clock.Advance(SshTunnels.FirstProbe);
        await keeper.StepAsync(Ct);
        for (var i = 0; i < 5; i++)
        {
            _clock.Advance(SshTunnels.ProbeEvery);
            await keeper.StepAsync(Ct);
        }
        _log.Count(l => l.Contains("up at 127.0.0.1:50001")).ShouldBe(1);
        _log.Count.ShouldBe(1);

        _launcher.Latest("VM1").Exit("Connection reset");
        await keeper.StepAsync(Ct);

        _log.Count.ShouldBe(2);
        _log[1].ShouldContain("down");
    }

    [Fact]
    public async Task ARowChangeIsToldButTheTimeAloneIsNot()
    {
        Entries(Vm1);
        var told = 0;
        var counting = new SshTunnels(Nodes, _launcher, (node, _) => Task.FromResult(_answer(node)), _clock, PidFile, null, _log.Add) { Changed = () => told++ };
        await counting.StepAsync(Ct);
        told.ShouldBe(1);

        await counting.StepAsync(Ct);
        told.ShouldBe(1);
        _clock.Advance(SshTunnels.FirstProbe);
        await counting.StepAsync(Ct);
        told.ShouldBe(2);
    }

    [Fact]
    public void NodeRowCountsAChangeOfATunnelStateOrErrorButNotItsSinceAlone()
    {
        var at = DateTimeOffset.UnixEpoch;
        NodeRow Row(string state, string? error, DateTimeOffset since) => new() { Tunnels = [new TunnelRow("VM1", "me@vm1", "127.0.0.1:50001", state, since, error)] };

        NodeRow.Differs(Row("up", null, at), Row("up", null, at.AddHours(1))).ShouldBeFalse();
        NodeRow.Differs(Row("up", null, at), Row("no-node", null, at)).ShouldBeTrue();
        NodeRow.Differs(Row("down", "a", at), Row("down", "b", at)).ShouldBeTrue();
        NodeRow.Differs(new NodeRow(), new NodeRow { Tunnels = [] }).ShouldBeFalse();
        NodeRow.Differs(new NodeRow(), Row("up", null, at)).ShouldBeTrue();
    }

    // ---- HeldTokenFleet ----

    private string Tokens => Path.Combine(_folder, "client-grants.json");

    private static LanPeer Heard(string prefix, int port) =>
        new("p-" + prefix, NodeWire.LanService, $"{prefix} HOST", new IPEndPoint(IPAddress.Loopback, port), "n-" + prefix, "HOST", 1,
            new Dictionary<string, string> { ["machine"] = prefix }, DateTimeOffset.UnixEpoch);

    private static readonly string Pairing = PairedTestMachine.PairingWithSomebody();

    [Fact]
    public void TheFleetTakesTheForwardOverAStaleHint()
    {
        Directory.CreateDirectory(_folder);
        new HeldGrantFile(Tokens).Update(e => { e.Add(new HeldGrant("VM1", "192.168.1.50:47731", Pairing)); return true; });
        Entries(Vm1);

        var peer = new HeldTokenFleet(Tokens, () => [], ssh: Nodes).Peers().ShouldHaveSingleItem();

        peer.Endpoint.ShouldBe("127.0.0.1:50001");
        // The forward is never made the hint: the grant keeps the node's own address.
        new HeldGrantFile(Tokens).Read().ShouldHaveSingleItem().Address.ShouldBe("192.168.1.50:47731");
    }

    [Fact]
    public void TheFleetTakesTheLanAddressOverTheForwardForAPairedNode()
    {
        Directory.CreateDirectory(_folder);
        new HeldGrantFile(Tokens).Update(e => { e.Add(new HeldGrant("VM1", "192.168.1.50:47731", Pairing)); return true; });
        Entries(Vm1);

        var peer = new HeldTokenFleet(Tokens, () => [Heard("VM1", 47731)], ssh: Nodes).Peers().ShouldHaveSingleItem();

        peer.Endpoint.ShouldBe("127.0.0.1:47731");
        peer.Endpoint.ShouldNotBe("127.0.0.1:50001");
    }

    [Fact]
    public void ANodeThatWasPairedThroughItsForwardIsReachedThereWhateverIsAnnouncedUnderItsName()
    {
        Directory.CreateDirectory(_folder);
        new HeldGrantFile(Tokens).Update(e => { e.Add(new HeldGrant("VM1", "127.0.0.1:50001", Pairing)); return true; });
        Entries(Vm1);

        new HeldTokenFleet(Tokens, () => [Heard("VM1", 47731)], ssh: Nodes).Peers().ShouldHaveSingleItem().Endpoint.ShouldBe("127.0.0.1:50001");
    }

    [Fact]
    public void TheFleetTakesTheHintForAGrantWithNoSshEntryAndReadsTheFileEachCall()
    {
        Directory.CreateDirectory(_folder);
        new HeldGrantFile(Tokens).Update(e => { e.Add(new HeldGrant("VM1", "192.168.1.50:47731", Pairing)); return true; });
        var fleet = new HeldTokenFleet(Tokens, () => [], ssh: Nodes);

        fleet.Peers().ShouldHaveSingleItem().Endpoint.ShouldBe("192.168.1.50:47731");

        Entries(Vm1);
        fleet.Peers().ShouldHaveSingleItem().Endpoint.ShouldBe("127.0.0.1:50001");
        Entries(Vm2);
        fleet.Peers().ShouldHaveSingleItem().Endpoint.ShouldBe("192.168.1.50:47731");
    }

    [Fact]
    public void AGrantWithNoHintIsStillReachedThroughItsForward()
    {
        Directory.CreateDirectory(_folder);
        new HeldGrantFile(Tokens).Update(e => { e.Add(new HeldGrant("VM1", "", Pairing)); return true; });
        Entries(Vm1);

        new HeldTokenFleet(Tokens, () => [], ssh: Nodes).Peers().ShouldHaveSingleItem().Endpoint.ShouldBe("127.0.0.1:50001");
    }
}
