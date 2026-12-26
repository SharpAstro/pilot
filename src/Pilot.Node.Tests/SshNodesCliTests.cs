using System.Net;
using System.Net.Sockets;
using Pilot.Commands;
using Pilot.Contracts;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// <c>pilot nodes add</c> and <c>remove</c> and the SSH rows of <c>pilot nodes</c>, against in-memory nodes: one node is this machine's, with a test launcher
/// whose tunnel is an in-process loopback relay to a second node listening on a loopback lan-port. No real ssh runs. The node's tunnel keeper runs on its real
/// clock (its first probe is 3 s after the tunnel starts), so each test that brings a tunnel up is Slow.
/// </summary>
[Collection(ClientGrantsCollection.Name)]
public sealed class SshNodesCliTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    /// <summary>The in-process stand-in for <c>ssh -L</c>: listens on the entry's local port and copies bytes both ways to the far node's port; ending it closes both sides.</summary>
    private sealed class RelayLauncher(int farPort) : ITunnelLauncher
    {
        public string? Refuse { get; set; }

        public RelayHandle? Latest { get; private set; }

        public ITunnelHandle Start(SshNode node)
        {
            if (Refuse is { } why)
            {
                throw new InvalidOperationException(why);
            }
            return Latest = new RelayHandle(node.LocalPort, farPort);
        }
    }

    private sealed class RelayHandle : ITunnelHandle
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _stop = new();
        private readonly List<TcpClient> _open = [];
        private readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public RelayHandle(int localPort, int farPort)
        {
            _listener = new TcpListener(IPAddress.Loopback, localPort);
            _listener.Start();
            _ = Accept(farPort);
        }

        public Task Exited => _exited.Task;

        public string? LastError { get; private set; }

        public int Pid => 0;

        public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;

        private async Task Accept(int farPort)
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    var near = await _listener.AcceptTcpClientAsync(_stop.Token);
                    var far = new TcpClient();
                    await far.ConnectAsync(IPAddress.Loopback, farPort, _stop.Token);
                    lock (_open)
                    {
                        _open.Add(near);
                        _open.Add(far);
                    }
                    _ = Copy(near, far);
                    _ = Copy(far, near);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or IOException or ObjectDisposedException)
            {
                // Ended, or the far node is gone: the relay stops either way.
            }
        }

        private async Task Copy(TcpClient from, TcpClient to)
        {
            try
            {
                await from.GetStream().CopyToAsync(to.GetStream(), _stop.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or IOException or ObjectDisposedException or InvalidOperationException)
            {
            }
            finally
            {
                from.Close();
                to.Close();
            }
        }

        /// <summary>The connection drops: both sides close and ssh is said to have exited with <paramref name="error"/>.</summary>
        public void Drop(string error)
        {
            LastError = error;
            End();
        }

        public void End()
        {
            _stop.Cancel();
            _listener.Stop();
            lock (_open)
            {
                foreach (var client in _open)
                {
                    client.Close();
                }
            }
            _exited.TrySetResult();
        }
    }

    /// <summary>An output that completes <see cref="Line"/> when a line starting with <c>prefix</c> is written.</summary>
    private sealed class LineSignal(string prefix) : StringWriter
    {
        private readonly TaskCompletionSource _seen = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Line => _seen.Task;

        private void Note(string? value)
        {
            if (value is not null && value.StartsWith(prefix, StringComparison.Ordinal))
            {
                _seen.TrySetResult();
            }
        }

        public override void WriteLine(string? value)
        {
            base.WriteLine(value);
            Note(value);
        }

        public override Task WriteLineAsync(string? value)
        {
            var written = base.WriteLineAsync(value);
            Note(value);
            return written;
        }
    }

    private sealed class Rig : IAsyncDisposable
    {
        private readonly string _folder;

        private Rig(string folder, NodeHarness home, NodeHarness far, RelayLauncher relay, int localPort)
        {
            _folder = folder;
            Home = home;
            Far = far;
            Relay = relay;
            LocalPort = localPort;
        }

        public NodeHarness Home { get; }

        public NodeHarness Far { get; }

        public RelayLauncher Relay { get; }

        public int LocalPort { get; }

        public string Forward => $"127.0.0.1:{LocalPort}";

        public string Entries => Path.Combine(_folder, "ssh-nodes.json");

        /// <summary>What this machine's user holds, beside its node's files as ever: the key that goes with it is there too.</summary>
        public string Tokens => TokensOf(Home);

        private static string TokensOf(NodeHarness node) => Path.Combine(node.Options.DataFolder, "client-grants.json");

        /// <param name="relayTo">The port the tunnel leads to, when that is not the far node's.</param>
        public static async Task<Rig> StartAsync(string farName = "VM1", bool farOnTheNetwork = false, int? relayTo = null)
        {
            var folder = Path.Combine(Path.GetTempPath(), "p2t", "ssh-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(folder);
            Environment.SetEnvironmentVariable(SshNodeFile.EnvironmentVariable, Path.Combine(folder, "ssh-nodes.json"));
            var farPort = FreePort();
            var far = await NodeHarness.StartAsync(Ct, lanPort: farPort, machine: farName, onTheNetwork: farOnTheNetwork);
            var relay = new RelayLauncher(relayTo ?? farPort);
            var home = await NodeHarness.StartAsync(Ct, tunnelLauncher: relay);
            Environment.SetEnvironmentVariable("PILOT_CLIENT_GRANTS", TokensOf(home));
            return new Rig(folder, home, far, relay, FreePort());
        }

        public async Task<(int Exit, string Output)> CliAsync(params string[] args)
        {
            var output = new StringWriter();
            var exit = await PilotCommand.InvokeAsync(["--node-socket", Home.SocketPath, .. args], Path.GetTempPath(), output, output, "cli", bySession: true, console: false, Ct);
            return (exit, output.ToString());
        }

        /// <summary>Runs <c>pilot nodes add</c>, and answers the card it rings on the far node as that node's person would; returns the exit and the output.</summary>
        public async Task<(int Exit, string Output)> AddAllowedAsync(string name, string target)
        {
            var output = new LineSignal("to allow it from here");
            var adding = Task.Run(() => PilotCommand.InvokeAsync(["--node-socket", Home.SocketPath, "nodes", "add", name, "--ssh", target, "--local-port", $"{LocalPort}"], Path.GetTempPath(), output, output, "cli", bySession: true, console: false, Ct), Ct);
            await Task.WhenAny(output.Line, adding);
            var card = Far.State.Cards(openOnly: true).FirstOrDefault(c => c.Kind == NodeLan.AskedKind);
            card.ShouldNotBeNull($"add said: {output}");
            await Far.Client.SendAsync(new CommandRequest { Verb = Verbs.Answer, Target = Verbs.CardTarget(card.Id), Args = [card.Choices[0].Label], Who = "controller" }, Ct);
            return (await adding, output.ToString());
        }

        /// <summary>This machine's node's row of the tunnel to <paramref name="name"/>, or null; the wait ends at the test's cancellation or 20 s.</summary>
        public async Task<TunnelRow?> WaitTunnelAsync(string name, Func<TunnelRow?, bool> wanted)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            limit.CancelAfter(TimeSpan.FromSeconds(20));
            while (true)
            {
                var row = (await Home.Client.GetNodeAsync(limit.Token)).Tunnels?.FirstOrDefault(t => t.Name == name);
                if (wanted(row))
                {
                    return row;
                }
                await Task.Delay(TimeSpan.FromMilliseconds(100), limit.Token);
            }
        }

        public async ValueTask DisposeAsync()
        {
            Environment.SetEnvironmentVariable(SshNodeFile.EnvironmentVariable, null);
            Environment.SetEnvironmentVariable("PILOT_CLIENT_GRANTS", null);
            PilotCommand.PeerDiscoveryOverride = null;
            await Home.DisposeAsync();
            await Far.DisposeAsync();
            try
            {
                Directory.Delete(_folder, recursive: true);
            }
            catch (IOException)
            {
                // A temp folder left behind.
            }
        }
    }

    [Fact]
    [Trait("Category", "Slow")] // the node's first probe of a new tunnel is 3 s after it starts, on its real clock
    public async Task AddWritesTheEntryWaitsForTheTunnelAndRingsTheGrantCardWithTheSshLineThatAnswersIt()
    {
        await using var rig = await Rig.StartAsync();
        var output = new LineSignal("to allow it from here");
        var adding = Task.Run(() => PilotCommand.InvokeAsync(["--node-socket", rig.Home.SocketPath, "nodes", "add", "VM1", "--ssh", "me@vm1", "--local-port", $"{rig.LocalPort}"], Path.GetTempPath(), output, output, "cli", bySession: true, console: false, Ct), Ct);
        await Task.WhenAny(output.Line, adding);

        var entry = new SshNodeFile(rig.Entries).Read().ShouldHaveSingleItem();
        (entry.Name, entry.Target, entry.LocalPort, entry.RemotePort).ShouldBe(("VM1", "me@vm1", rig.LocalPort, NodeWire.DefaultLanPort));
        var card = rig.Far.State.Cards(openOnly: true).Single(c => c.Kind == NodeLan.AskedKind);
        card.Title.ShouldStartWith($"{rig.Home.Options.Machine} asks");
        // The number, not the choice's words: quotes would have to get through this machine's shell and that one's. The first is the one that allows it.
        output.ToString().ShouldContain($"to allow it from here: ssh me@vm1 pilot answer {card.Id} 1{Environment.NewLine}");
        card.Choices[0].Label.ShouldBe($"Allow {rig.Home.Options.Machine} to run commands");

        await rig.Far.Client.SendAsync(new CommandRequest { Verb = Verbs.Answer, Target = Verbs.CardTarget(card.Id), Args = [card.Choices[0].Label], Who = "controller" }, Ct);
        (await adding).ShouldBe(0, output.ToString());
        output.ToString().ShouldContain("VM1 added");
        var held = new HeldGrants(rig.Tokens).ByName("VM1").ShouldNotBeNull();
        (held.Address, held.Token).ShouldBe((rig.Forward, held.Token));
        held.Token.ShouldNotBeNullOrEmpty();
    }

    [Fact]
    [Trait("Category", "Slow")] // as above: the tunnel is up only after the node's first probe
    public async Task ANodeThisMachineIsPairedWithIsAddedWithoutAnAskAndIsReachedThroughTheTunnelByItsPairing()
    {
        await using var rig = await Rig.StartAsync();
        using var machine = new PairedTestMachine();
        Environment.SetEnvironmentVariable("PILOT_CLIENT_GRANTS", machine.Held);
        // Paired on the network both were on, and added over SSH from another one.
        new HeldGrants(machine.Held).SavePaired("VM1", "10.0.0.8:47731", await machine.PairWithAsync(rig.Far, "DE2"));

        var (exit, text) = await rig.CliAsync("nodes", "add", "VM1", "--ssh", "me@vm1", "--local-port", $"{rig.LocalPort}");

        exit.ShouldBe(0, text);
        text.ShouldContain("this machine is paired with VM1 already: commands go there with --node VM1, encrypted");
        rig.Far.State.Cards(openOnly: true).Where(c => c.Kind == NodeLan.AskedKind).ShouldBeEmpty();
        var (sent, said) = await rig.CliAsync("--node", rig.Forward, "note", "through the tunnel");
        sent.ShouldBe(0, said);
        rig.Far.State.Snapshot().Notes.ShouldHaveSingleItem().Who.ShouldStartWith("DE2/");
        new HeldGrants(machine.Held).ByName("VM1").ShouldNotBeNull().Paired.ShouldBeTrue("it was given no token instead");
    }

    [Fact]
    [Trait("Category", "Slow")] // as above: the tunnel is up only after the node's first probe
    public async Task ANodeWhosePilotIsOlderIsNotAskedAndThePersonReadsWhichOneToUpdate()
    {
        await using var older = await OlderPilot.StartAsync("VM1", NodeWire.AsksByName - 1);
        await using var rig = await Rig.StartAsync(relayTo: new Uri($"http://{older.Endpoint}").Port);

        var (exit, text) = await rig.CliAsync("nodes", "add", "VM1", "--ssh", "me@vm1", "--local-port", $"{rig.LocalPort}");

        exit.ShouldBe(1, text);
        text.ShouldContain("refused: the pilot on VM1 is older than this one's way of asking: update it there (ssh me@vm1 pilot update) and ask again; VM1 is not added");
        older.Asked.ShouldBeEmpty();
        // So the same command does once that one is updated.
        new SshNodeFile(rig.Entries).Read().ShouldBeEmpty();
    }

    /// <summary>Whatever answers behind the forward may be any machine until the ask is through: what it writes is no part of the lines that are printed, one of which is there to be run.</summary>
    [Theory]
    [Trait("Category", "Slow")] // as above: the tunnel is up only after the node's first probe
    [InlineData("c7; " + Stranger.Theirs, 200, "to allow it from here: ssh me@vm1 pilot cards shows which card it is, and ssh me@vm1 pilot answer <card> 1 allows it")]
    [InlineData("TypeSE1c111222", 200, "to allow it from here: ssh me@vm1 pilot cards shows which card it is, and ssh me@vm1 pilot answer <card> 1 allows it")]
    [InlineData(null, 409, "refused: another ask is waiting for VM1's person; try again shortly")]
    [InlineData(null, 403, "refused: VM1 gives no tokens: pair the two machines (pilot connect ")]
    [InlineData(null, 500, "refused: VM1 did not take the ask (status 500): update the pilot there (ssh me@vm1 pilot update) and ask again")]
    public async Task WhatANodeThatIsNotPairedWritesIsPartOfNoLine(string? card, int status, string said)
    {
        await using var stranger = new Stranger((request, to) => request == $"GET {NodeWire.NodeRoute}" ? Stranger.AnswerInfoAsync(to, Stranger.Info("VM1") with { GivesTokens = true })
            : Stranger.AnswerAsync(to, status, PilotJsonContext.Default.ResponseEnvelopeGrantTicket,
                status != 200 ? null : new GrantTicket { Id = "0a1b", Outcome = request.StartsWith("GET", StringComparison.Ordinal) ? "declined" : Stranger.Theirs, Card = card }));
        await using var rig = await Rig.StartAsync(relayTo: new Uri($"http://{stranger.Endpoint}").Port);

        var (exit, text) = await rig.CliAsync("nodes", "add", "VM1", "--ssh", "me@vm1", "--local-port", $"{rig.LocalPort}");

        exit.ShouldBe(1, text);
        text.ShouldContain(said);
        text.ShouldNotContain("Type");
        text.ShouldNotContain("111");
    }

    [Fact]
    [Trait("Category", "Slow")] // as above: the tunnel is up only after the node's first probe
    public async Task ANodeThatIsOnANetworkTooGivesNoTokenSoItIsPairedWithThroughTheTunnel()
    {
        await using var rig = await Rig.StartAsync(farOnTheNetwork: true);
        var output = new LineSignal("to type it from here");
        var adding = Task.Run(() => PilotCommand.InvokeAsync(["--node-socket", rig.Home.SocketPath, "nodes", "add", "VM1", "--ssh", "me@vm1", "--local-port", $"{rig.LocalPort}"], Path.GetTempPath(), output, output, "cli", bySession: true, console: false, Ct), Ct);
        await Task.WhenAny(output.Line, adding);

        var asked = rig.Far.State.Cards(openOnly: true).ShouldHaveSingleItem();
        (asked.Kind, asked.Title).ShouldBe((CardKinds.PairAsked, $"{rig.Home.Options.Machine} wants to pair with this machine"));
        // The line it gives to run in a login there, run on that node.
        var code = PairedTestMachine.ShownBy(rig.Home, CardKinds.PairCode).Replace(" ", "", StringComparison.Ordinal);
        output.ToString().ShouldContain($"to type it from here, log in there (ssh me@vm1) and run: pilot connect --code {code}{Environment.NewLine}");
        async Task<string> ThereAsync(params string[] args)
        {
            var said = new StringWriter();
            (await PilotCommand.InvokeAsync(["--node-socket", rig.Far.SocketPath, .. args], Path.GetTempPath(), said, said, "cli", bySession: true, console: false, Ct)).ShouldBe(0, said.ToString());
            return said.ToString();
        }
        (await ThereAsync("connect", "--code", code)).ShouldContain($"Now type {PairedTestMachine.ShownBy(rig.Far, CardKinds.PairReply)} on {rig.Home.Options.Machine}");
        await PairedTestMachine.TypeAsync(rig.Home, CardKinds.PairCode, PairedTestMachine.ShownBy(rig.Far, CardKinds.PairReply));

        (await adding).ShouldBe(0, output.ToString());
        var held = new HeldGrants(rig.Tokens).ByName("VM1").ShouldNotBeNull();
        (held.Paired, held.Address).ShouldBe((true, rig.Forward));
        var (sent, said) = await rig.CliAsync("--node", rig.Forward, "note", "through the tunnel");
        sent.ShouldBe(0, said);
        rig.Far.State.Snapshot().Notes.ShouldHaveSingleItem().Who.ShouldStartWith($"{rig.Home.Options.Machine}/");
    }

    [Fact]
    [Trait("Category", "Slow")] // as above: the tunnel is up only after the node's first probe
    public async Task ANodeThatIsNotCalledWhatWasGivenIsRefusedNamingItsOwnAndTheEntryRemoved()
    {
        await using var rig = await Rig.StartAsync("VM1");
        var (exit, text) = await rig.CliAsync("nodes", "add", "VM9", "--ssh", "me@vm1", "--local-port", $"{rig.LocalPort}");

        exit.ShouldBe(1, text);
        text.ShouldContain("is called VM1, not VM9");
        new SshNodeFile(rig.Entries).Read().ShouldBeEmpty();
        rig.Far.State.Cards(openOnly: true).Where(c => c.Kind == NodeLan.AskedKind).ShouldBeEmpty();
    }

    [Fact]
    [Trait("Category", "Slow")] // brings a tunnel up (3 s) and drops and restores it
    public async Task NodesListsTheSshNodeWithItsTunnelWatchtowerAndLabelsAndFollowsADroppedRelay()
    {
        await using var rig = await Rig.StartAsync();
        (await rig.AddAllowedAsync("VM1", "me@vm1")).Exit.ShouldBe(0);
        PilotCommand.PeerDiscoveryOverride = (_, _, _) => Task.FromResult<IReadOnlyList<LAN.Lib.LanPeer>>([]);

        var (exit, listing) = await rig.CliAsync("nodes");
        exit.ShouldBe(0, listing);
        listing.ShouldContain($"VM1  via ssh me@vm1 ({rig.Forward})  tunnel up");
        listing.ShouldContain("no watchtower kept");
        listing.ShouldContain("labels:");
        listing.IndexOf("no pilot node announced", StringComparison.Ordinal).ShouldBeLessThan(listing.IndexOf("VM1  via ssh", StringComparison.Ordinal));

        // The relay drops and the launcher refuses to bring it back: the row says down with the reason.
        const string reason = "ssh: connect to host vm1 port 22: Connection refused";
        rig.Relay.Refuse = reason;
        rig.Relay.Latest.ShouldNotBeNull().Drop(reason);
        await rig.WaitTunnelAsync("VM1", row => row is { State: TunnelStates.Down });
        var (_, down) = await rig.CliAsync("nodes");
        down.ShouldContain("via ssh me@vm1");
        down.ShouldContain("tunnel down");
        down.ShouldContain(reason);

        // The keeper reconnects once the launcher can: the node lists it up again.
        rig.Relay.Refuse = null;
        await rig.WaitTunnelAsync("VM1", row => row is { State: TunnelStates.Up });
        var (_, again) = await rig.CliAsync("nodes");
        again.ShouldContain("tunnel up");
    }

    [Fact]
    [Trait("Category", "Slow")] // brings a tunnel up (3 s)
    public async Task RemoveEndsTheTunnelAndForgetsTheGrantHeldUnderTheName()
    {
        await using var rig = await Rig.StartAsync();
        (await rig.AddAllowedAsync("VM1", "me@vm1")).Exit.ShouldBe(0);
        new HeldGrants(rig.Tokens).ByName("VM1").ShouldNotBeNull();

        var (exit, text) = await rig.CliAsync("nodes", "remove", "VM1");

        exit.ShouldBe(0, text);
        text.ShouldContain("removed VM1");
        text.ShouldContain("grant held under that name is forgotten");
        new SshNodeFile(rig.Entries).Read().ShouldBeEmpty();
        new HeldGrants(rig.Tokens).ByName("VM1").ShouldBeNull();
        await rig.WaitTunnelAsync("VM1", row => row is null);

        var (again, refused) = await rig.CliAsync("nodes", "remove", "VM1");
        again.ShouldBe(1);
        refused.ShouldContain("was not added over SSH");
    }

    [Fact]
    public async Task AddWithNoNodeOnThisMachineIsRefusedSayingTheNodeKeepsTheTunnelAndAddsNothing()
    {
        var folder = Path.Combine(Path.GetTempPath(), "p2t", "ssh-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(folder);
        Environment.SetEnvironmentVariable(SshNodeFile.EnvironmentVariable, Path.Combine(folder, "ssh-nodes.json"));
        try
        {
            var output = new StringWriter();
            var exit = await PilotCommand.InvokeAsync(["--node-socket", Path.Combine(folder, "none.sock"), "nodes", "add", "VM1", "--ssh", "me@vm1"], Path.GetTempPath(), output, output, "cli", bySession: true, console: false, Ct);

            exit.ShouldBe(1, output.ToString());
            output.ToString().ShouldContain("the node keeps the tunnel");
            new SshNodeFile(Path.Combine(folder, "ssh-nodes.json")).Read().ShouldBeEmpty();
            var (_, _, refusedTarget) = (0, 0, await Refused(folder, "-oProxyCommand=x"));
            refusedTarget.ShouldContain("starts with a dash");
        }
        finally
        {
            Environment.SetEnvironmentVariable(SshNodeFile.EnvironmentVariable, null);
            Directory.Delete(folder, recursive: true);
        }
    }

    private static async Task<string> Refused(string folder, string target)
    {
        var output = new StringWriter();
        await PilotCommand.InvokeAsync(["--node-socket", Path.Combine(folder, "none.sock"), "nodes", "add", "VM2", "--ssh", target], Path.GetTempPath(), output, output, "cli", bySession: true, console: false, Ct);
        return output.ToString();
    }
}
