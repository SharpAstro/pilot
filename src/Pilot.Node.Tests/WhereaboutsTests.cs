using System.Net;
using System.Net.Sockets;
using LAN.Lib;
using Microsoft.Extensions.DependencyInjection;
using Pilot.Commands;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A paired machine is found by its key at whichever of its addresses is the right one, whatever else is announced under its name: by the node's peers, the command line and <c>pilot mcp</c> alike. SE7 is a node on a loopback port,
/// DE7 the machine that looks for it, and what is announced is handed to the discovery by the test: no socket listens for it.
/// </summary>
[Collection(ClientGrantsCollection.Name)]
public sealed class WhereaboutsTests : IAsyncLifetime
{
    /// <summary>What an HTTP server says to the start of an encrypted connection.</summary>
    private const string AsHttp = "HTTP/1.1 400 Bad Request\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly PairedTestMachine _de7 = new();
    private readonly List<Stranger> _strangers = [];
    private NodeHarness? _node;

    private NodeHarness Se7 => _node.ShouldNotBeNull();

    private string There => $"127.0.0.1:{Se7.Options.LanPort}";

    private HeldGrants Held => new(_de7.Held);

    public async ValueTask InitializeAsync()
    {
        HeldGrants.ForgetNames();
        _node = await NodeHarness.StartAsync(Ct, lanPort: PairedTestMachine.FreePort(), machine: "SE7");
        Environment.SetEnvironmentVariable("PILOT_CLIENT_GRANTS", _de7.Held);
        Environment.SetEnvironmentVariable(SshNodeFile.EnvironmentVariable, Path.Combine(_de7.Folder, "ssh-nodes.json"));
    }

    public async ValueTask DisposeAsync()
    {
        LanTransports.Factory = _ => new LanTransports.Silent();
        Environment.SetEnvironmentVariable("PILOT_CLIENT_GRANTS", null);
        Environment.SetEnvironmentVariable(SshNodeFile.EnvironmentVariable, null);
        HeldGrants.ForgetNames();
        foreach (var stranger in _strangers)
        {
            await stranger.DisposeAsync();
        }
        await Se7.DisposeAsync();
        _de7.Dispose();
    }

    /// <summary>What is at an address and is not SE7. With nothing to say it takes connections and keeps them waiting; with null nobody is there.</summary>
    private sealed class Stranger : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _running = Task.CompletedTask;

        public Stranger(string? says)
        {
            _listener.Start();
            At = _listener.LocalEndpoint.ToString() ?? "";
            if (says is null)
            {
                _listener.Stop();
                return;
            }
            _running = Task.Run(async () =>
            {
                var taken = new List<TcpClient>();
                try
                {
                    while (true)
                    {
                        taken.Add(await _listener.AcceptTcpClientAsync(_stop.Token));
                        await taken[^1].GetStream().WriteAsync(System.Text.Encoding.ASCII.GetBytes(says), _stop.Token);
                    }
                }
                catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException or IOException or SocketException)
                {
                    taken.ForEach(t => t.Dispose());
                }
            });
        }

        public string At { get; }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Stop();
            await _running;
            _stop.Dispose();
        }
    }

    private string Somebody(string? says)
    {
        _strangers.Add(new Stranger(says));
        return _strangers[^1].At;
    }

    private static LanPeer Announced(string at, string shown = "SE7 HOST", string name = "SE7", string host = "HOST") =>
        new("p-" + shown + at, NodeWire.LanService, shown, IPEndPoint.Parse(at), "n-" + at, host, 1, new Dictionary<string, string> { ["machine"] = name }, DateTimeOffset.UnixEpoch);

    /// <summary>Pairs DE7 with SE7, whose address on record is <paramref name="at"/> from then on.</summary>
    private async Task PairAsync(string at, string? host = null) => Held.SavePaired("SE7", at, await _de7.PairWithAsync(Se7, "DE7"), host);

    private string OnRecord => Held.Entries.ShouldHaveSingleItem().Address;

    private IFleetPeer Peer(params LanPeer[] announced) => new HeldTokenFleet(_de7.Held, () => announced).Peers().ShouldHaveSingleItem();

    private static CommandRequest Note(string text) => new() { Verb = Verbs.Note, Target = Verbs.NodeTarget, Args = [text], Who = "tests" };

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(AsHttp)]
    public async Task AMachineThatIsWhereItWasIsReachedWhateverIsAnnouncedUnderItsName(string? says)
    {
        await PairAsync(There);
        // Announcements are listed by the name they show, so this one is first.
        var peer = Peer(Announced(Somebody(says), "!"), Announced(There));

        (await peer.NodeAsync(Ct)).MachinePrefix.ShouldBe("SE7");
        (await peer.SendAsync(Note("hi"), Ct)).Ok.ShouldBeTrue();
        // Its event streams, and the word to the fleet, which throws when nobody is reached.
        (await peer.LoadAsync(Ct)).Flights.ShouldBeEmpty();
        await using var jobs = peer.JobsAsync(after: null, Ct).GetAsyncEnumerator(Ct);
        (await jobs.MoveNextAsync()).ShouldBeTrue();
        await peer.TellFleetAsync(new FleetWord { Paired = [], TakenOut = [] }, Ct);
        (peer.Endpoint, OnRecord).ShouldBe((There, There));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(AsHttp)]
    public async Task AMachineThatHasMovedIsFoundAmongAllThatIsAnnouncedUnderItsName(string? atItsLastAddress)
    {
        await PairAsync(Somebody(atItsLastAddress));
        var peer = Peer(Announced(Somebody(""), "!"), Announced(Somebody(AsHttp), "!!"), Announced(Somebody(null), "!!!"), Announced(There));

        (await peer.NodeAsync(Ct)).MachinePrefix.ShouldBe("SE7");

        // Where it proved its key is on record from then on, for whoever looks for it next, with no announcement either.
        (peer.Endpoint, OnRecord).ShouldBe((There, There));
        (await Peer().SendAsync(Note("hi"), Ct)).Ok.ShouldBeTrue();
        Se7.State.Snapshot().Notes.ShouldHaveSingleItem().Who.ShouldBe("DE7/tests");
    }

    [Fact]
    public async Task AMachineIsFoundByItsComputerWhenItIsAnnouncedUnderAnotherName()
    {
        await PairAsync(Somebody(null), host: "SURFACE-7");

        (await Peer(Announced(There, name: "SE8", host: "surface-7")).NodeAsync(Ct)).MachinePrefix.ShouldBe("SE7");

        OnRecord.ShouldBe(There);
    }

    [Fact]
    public async Task ThousandsOfAnnouncementsDoNotTakeThePlaceOfTheLastAddress()
    {
        await PairAsync(There);
        // All of 127.0.0.0/8 is this machine, and nothing listens on port 1.
        var others = Enumerable.Range(1, 2000).Select(i => Announced($"127.77.{i / 250}.{(i % 250) + 1}:1", $"!{i:0000}")).ToArray();

        (await Peer([.. others, Announced(There)]).NodeAsync(Ct)).MachinePrefix.ShouldBe("SE7");

        OnRecord.ShouldBe(There);
    }

    [Fact]
    public async Task AnotherMachineUnderItsNameIsNotTakenForItAndItsAddressIsNotKept()
    {
        // The SE7 that DE7 is paired with here is another one than the node that runs.
        await _de7.Keys.ReadOrMakeAsync(Ct);
        var last = Somebody(null);
        Held.SavePaired("SE7", last, PairedTestMachine.PairingWithSomebody());

        var thrown = await Should.ThrowAsync<HttpRequestException>(() => Peer(Announced(There)).SendAsync(Note("hi"), Ct));

        // It is SE7 that is away: nobody at its address refused anything, whoever has its name.
        SealedRefusedException.In(thrown).ShouldBeNull();
        thrown.Message.ShouldContain($"what is announced as SE7 at {There} did not prove the key it was paired with. If SE7 was set up anew, pair the two again: pilot connect {There}");
        OnRecord.ShouldBe(last);
        Se7.State.Snapshot().Notes.ShouldBeEmpty();
    }

    [Fact]
    public async Task AMachineBehindAnSshForwardIsReachedThroughItWhenItIsNotOnTheNetwork()
    {
        var last = Somebody(null);
        await PairAsync(last);
        var ssh = new SshNodeFile(Path.Combine(_de7.Folder, "ssh-nodes.json"));
        ssh.Update(all => { all.Add(new SshNode("SE7", "me@vm", Se7.Options.LanPort)); return true; });
        var peer = new HeldTokenFleet(_de7.Held, () => [Announced(Somebody(""), "!")], ssh: ssh).Peers().ShouldHaveSingleItem();

        (await peer.NodeAsync(Ct)).MachinePrefix.ShouldBe("SE7");

        // A forward starts here: it is no address of the machine.
        (peer.Endpoint, OnRecord).ShouldBe((There, last));
    }

    /// <summary>A network on which these are announced again and again, as nodes announce themselves.</summary>
    private sealed class Announcing(params LanPeer[] all) : ILanTransport
    {
        private readonly CancellationTokenSource _stop = new();

        public event Action<DiscoveryDatagram>? DatagramReceived
        {
            add => _ = Task.Run(async () =>
            {
                while (!_stop.IsCancellationRequested)
                {
                    foreach (var peer in all)
                    {
                        value?.Invoke(new DiscoveryDatagram(LanProtocol.EncodeAnnounce(peer.PeerId.Replace(" ", "-", StringComparison.Ordinal), peer.Service, peer.EndPoint.Port, peer.Name,
                            new Dictionary<string, string>(peer.Properties) { [LanProtocol.PropMachineName] = peer.MachineName }), peer.EndPoint.Address));
                    }
                    await Task.Delay(50);
                }
            });
            remove => _stop.Cancel();
        }

        public Task BroadcastAsync(string text, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public ValueTask DisposeAsync()
        {
            _stop.Cancel();
            return ValueTask.CompletedTask;
        }
    }

    private static async Task<(int Exit, string Said)> CliAsync(params string[] args)
    {
        var said = new StringWriter();
        return (await PilotCommand.InvokeAsync(args, Path.GetTempPath(), said, said, "cli", bySession: true, console: false, Ct, nodeWait: TimeSpan.Zero), said.ToString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACommandForAPairedMachinesNameGoesToThatMachine(bool hasMoved)
    {
        await PairAsync(hasMoved ? Somebody(null) : There);
        var (first, second) = (Somebody(AsHttp), Somebody(""));
        LanTransports.Factory = _ => new Announcing(Announced(first, "!"), Announced(second, "!!"), Announced(There));

        var (exit, said) = await CliAsync("--node", "SE7", "note", "for SE7");

        exit.ShouldBe(0, said);
        Se7.State.Snapshot().Notes.ShouldHaveSingleItem().Text.ShouldBe("for SE7");
        OnRecord.ShouldBe(There);
    }

    /// <summary>A server lives for days, and keeps what a name was resolved to.</summary>
    [Fact]
    public async Task AServersCallsFindAMachineThatMovesWhileItRuns()
    {
        LanTransports.Factory = _ => new Announcing(Announced(Somebody(AsHttp), "!"), Announced(There));
        var server = new McpServer(_de7.Folder, node: "SE7", socket: Path.Combine(_de7.Folder, "none.sock"), nodeWait: TimeSpan.Zero);
        async Task NoteAsync(string text)
        {
            var (isError, said) = McpTests.Result((await McpTests.Serve(server, McpTests.Call(1, "note", $$"""{"text":["{{text}}"]}"""))).ShouldHaveSingleItem());
            isError.ShouldBeFalse(said);
        }
        await using (var before = new RecordingRelay(Se7.Options.LanPort))
        {
            await PairAsync(before.Endpoint);
            await NoteAsync("the first");
            OnRecord.ShouldBe(before.Endpoint);
        }

        await NoteAsync("the second");

        Se7.State.Snapshot().Notes.Select(n => n.Text).ShouldBe(["the first", "the second"], ignoreOrder: true);
        OnRecord.ShouldBe(There);
    }

    [Theory]
    [InlineData("127.77.0.5:99999")]
    [InlineData("127.77.0.5:0")]
    [InlineData("a b:1")]
    [InlineData("127.77.0.5")]
    [InlineData("http://127.77.0.5:1")]
    public async Task WhatIsNoAddressIsNotTakenForOneAndHoldsUpNoSession(string address)
    {
        await PairAsync(There);
        File.WriteAllText(_de7.Held, File.ReadAllText(_de7.Held).Replace($"\"{There}\"", $"\"{address}\"", StringComparison.Ordinal));
        File.ReadAllText(_de7.Held).ShouldContain(address);

        // Who else runs a session is asked before each start.
        var alone = new FleetAdmission("DE7", TimeProvider.System) { Fleet = new HeldTokenFleet(_de7.Held, ofFleet: _ => true) }.Current();
        (alone.Known, alone.Peers.Count).ShouldBe((0, 0));

        // It is nowhere on record, and found where it is announced.
        OnRecord.ShouldBe("");
        var announced = new FleetAdmission("DE7", TimeProvider.System) { Fleet = new HeldTokenFleet(_de7.Held, () => [Announced(There)], ofFleet: _ => true), Budget = TimeSpan.FromSeconds(20) }.Current();
        announced.Peers.ShouldHaveSingleItem().Name.ShouldBe("SE7");
        OnRecord.ShouldBe(There);
    }
}
