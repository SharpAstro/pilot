using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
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
            To = farPort;
            _listener = new TcpListener(IPAddress.Loopback, localPort);
            _listener.Start();
            _ = Accept();
        }

        /// <summary>The port over there that the next connection leads to.</summary>
        public int To { get; set; }

        public Task Exited => _exited.Task;

        public string? LastError { get; private set; }

        public int Pid => 0;

        public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;

        private async Task Accept()
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    var near = await _listener.AcceptTcpClientAsync(_stop.Token);
                    var far = new TcpClient();
                    await far.ConnectAsync(IPAddress.Loopback, To, _stop.Token);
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

        /// <summary><c>pilot nodes add</c>, up to where it says how to go on from here over ssh, or to its end when it comes to none.</summary>
        public async Task<(Task<int> Exit, StringWriter Said)> AddingAsync(string name, string target)
        {
            var said = new LineSignal("to ");
            var exit = Task.Run(() => PilotCommand.InvokeAsync(["--node-socket", Home.SocketPath, "nodes", "add", name, "--ssh", target, "--local-port", $"{LocalPort}"], Path.GetTempPath(), said, said, "cli", bySession: true, console: false, Ct), Ct);
            await Task.WhenAny(said.Line, exit);
            return (exit, said);
        }

        /// <summary>The same to its end, a person typing the code of each machine on the other; returns the exit and the output.</summary>
        public async Task<(int Exit, string Output)> AddPairedAsync(string name, string target)
        {
            var (exit, said) = await AddingAsync(name, target);
            Home.State.Cards(openOnly: true).ShouldContain(c => c.Kind == CardKinds.PairCode, $"add said: {said}");
            await ThereAsync("connect", "--code", CodeHere);
            await PairedTestMachine.TypeAsync(Home, CardKinds.PairCode, PairedTestMachine.ShownBy(Far, CardKinds.PairReply));
            return (await exit, said.ToString());
        }

        /// <summary>The code that this machine shows, as it is typed.</summary>
        public string CodeHere => PairedTestMachine.ShownBy(Home, CardKinds.PairCode).Replace(" ", "", StringComparison.Ordinal);

        /// <summary>What a command says that ssh runs on the far machine.</summary>
        public async Task<string> ThereAsync(params string[] args)
        {
            var said = new StringWriter();
            (await PilotCommand.InvokeAsync(["--node-socket", Far.SocketPath, .. args], Path.GetTempPath(), said, said, "cli", bySession: true, console: false, Ct)).ShouldBe(0, said.ToString());
            return said.ToString();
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

    /// <summary>A program in the place of a node: it says that it is VM1, and to every ask what the test gives it.</summary>
    private sealed class SaidThere : IAsyncDisposable
    {
        private readonly WebApplication _app;

        private SaidThere(string answer, int status)
        {
            var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0));
            _app = builder.Build();
            var node = $$"""
                {"response":{"unpaired":true,"wireVersion":{{NodeWire.Version}},"version":"","machineName":"HOST","machinePrefix":"VM1","processId":0,"startedAt":"0001-01-01T00:00:00+00:00",
                 "dataFolder":"","socketPath":"","stream":"","canPair":true,"givesTokens":true},"statusCode":200,"success":true}
                """;
            _app.Run(http =>
            {
                var asksWho = http.Request.Path == NodeWire.NodeRoute;
                (http.Response.ContentType, http.Response.StatusCode) = ("application/json", asksWho ? 200 : status);
                return http.Response.WriteAsync(asksWho ? node : answer, http.RequestAborted);
            });
        }

        public static async Task<SaidThere> StartAsync(string answer = "{}", int status = 200)
        {
            var there = new SaidThere(answer, status);
            await there._app.StartAsync(Ct);
            return there;
        }

        public int Port => new Uri(_app.Urls.First()).Port;

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync(CancellationToken.None);
            await _app.DisposeAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Slow")] // the node's first probe of a new tunnel is 3 s after it starts, on its real clock
    public async Task AddPairsTheTwoOneWayWithTheCodeOfEachTypedOnTheOther(bool farOnTheNetwork)
    {
        await using var rig = await Rig.StartAsync(farOnTheNetwork: farOnTheNetwork);
        var home = rig.Home.Options.Machine;

        var (exit, said) = await rig.AddingAsync("VM1", "me@vm1");

        var entry = new SshNodeFile(rig.Entries).Read().ShouldHaveSingleItem();
        (entry.Name, entry.Target, entry.LocalPort, entry.RemotePort).ShouldBe(("VM1", "me@vm1", rig.LocalPort, NodeWire.DefaultLanPort));
        var asked = rig.Far.State.Cards(openOnly: true).ShouldHaveSingleItem();
        (asked.Kind, asked.Title).ShouldBe((CardKinds.PairAsked, $"{home} wants to pair with this machine"));
        // The line it gives to run there over ssh, run on that node.
        var code = rig.CodeHere;
        said.ToString().ShouldContain($"to type it from here, log in there (ssh me@vm1) and run: pilot connect --code {code}{Environment.NewLine}");
        (await rig.ThereAsync("connect", "--code", code)).ShouldContain($"Now type {PairedTestMachine.ShownBy(rig.Far, CardKinds.PairReply)} on {home}");
        (await rig.Far.Client.GrantsAsync(Ct)).Response.ShouldNotBeNull().ShouldBeEmpty("one code lets nobody in");
        new HeldGrants(rig.Tokens).Entries.ShouldBeEmpty();
        await PairedTestMachine.TypeAsync(rig.Home, CardKinds.PairCode, PairedTestMachine.ShownBy(rig.Far, CardKinds.PairReply));

        (await exit).ShouldBe(0, said.ToString());
        said.ToString().ShouldContain("VM1 added: ssh me@vm1");
        said.ToString().ShouldContain("One way only: VM1 is reached over SSH, which does not lead back here");
        var held = new HeldGrants(rig.Tokens).Entries.ShouldHaveSingleItem();
        (held.Name, held.Address, PairedNode.Is(held.Token)).ShouldBe(("VM1", rig.Forward, true));
        var (sent, noted) = await rig.CliAsync("--node", "VM1", "note", "through the tunnel");
        sent.ShouldBe(0, noted);
        rig.Far.State.Snapshot().Notes.ShouldHaveSingleItem().Who.ShouldStartWith($"{home}/");
        // It commands nothing here, and the two are no fleet.
        var grant = (await rig.Far.Client.GrantsAsync(Ct)).Response.ShouldNotBeNull().ShouldHaveSingleItem();
        (grant.Name, grant.Key is not null, grant.Fleet).ShouldBe((home, true, null));
        (await rig.Home.Client.GrantsAsync(Ct)).Response.ShouldNotBeNull().ShouldBeEmpty();
        new HeldGrants(Path.Combine(rig.Far.Options.DataFolder, "client-grants.json")).Entries.ShouldBeEmpty();
    }

    /// <summary>A line that is meant to be copied runs what stands in it, so it has the person's own words and this machine's code. What the other end says is in no line at all before the two are paired.</summary>
    [Theory]
    [InlineData(200, """{"response":{"id":"a1","outcome":"pending","card":"c1 1; echo from there"},"statusCode":200,"success":true}""", "refused: VM1 did not begin a pairing (status 200): update the pilot there (pilot update) and ask again")]
    [InlineData(409, """{"error":"busy\r\nto type it from here: ssh me@vm1 echo from there\u001b[8m","statusCode":409,"success":false}""",
        "refused: VM1 did not begin a pairing: another machine is asking it just now, or it is called as this one is. Look at pilot's window there, and ask again shortly")]
    [Trait("Category", "Slow")] // as above: the tunnel is up only after the node's first probe
    public async Task WhatTheNodeThereSaysIsInNoLineToCopyNorInAnyOther(int status, string answer, string last)
    {
        await using var there = await SaidThere.StartAsync(answer, status);
        await using var rig = await Rig.StartAsync(relayTo: there.Port);

        var (exit, said) = await rig.AddingAsync("VM1", "me@vm1");

        var lines = said.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        lines.ShouldNotContain(l => l.StartsWith("to ", StringComparison.Ordinal), $"there is no code to type yet: {said}");
        (await exit).ShouldBe(1, said.ToString());
        lines[^1].ShouldBe(last);
        said.ToString().ShouldNotContain("from there");
    }

    /// <summary>While ssh is down the forward's port is any program's here, and while the node restarts its port is any program's there.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Category", "Slow")] // as above: the tunnel is up only after the node's first probe
    public async Task WhoeverHasThePortInItsPlaceIsToldNothingAndIsNotTakenForTheNode(bool here)
    {
        await using var rig = await Rig.StartAsync();
        var (added, text) = await rig.AddPairedAsync("VM1", "me@vm1");
        added.ShouldBe(0, text);
        var tunnel = rig.Relay.Latest.ShouldNotBeNull();
        if (here)
        {
            rig.Relay.Refuse = "ssh: connect to host vm1 port 22: Connection refused";
            tunnel.Drop(rig.Relay.Refuse);
            await rig.WaitTunnelAsync("VM1", row => row is { State: TunnelStates.Down });
        }
        await using var other = await SaidThere.StartAsync();
        await using var heard = new RecordingRelay(other.Port, at: here ? rig.LocalPort : 0);
        tunnel.To = heard.Port;

        var (exit, said) = await rig.CliAsync("--node", "VM1", "note", "for VM1 only");
        var (_, listed) = await rig.CliAsync("nodes");

        exit.ShouldBe(3, said);
        said.ShouldContain("VM1 answered without encryption");
        listed.ShouldContain("watchtower: not reached (the node did not answer)");
        heard.Passed.ShouldNotBeEmpty();
        foreach (var plain in new[] { "for VM1 only", "Bearer", "/api/" })
        {
            heard.Passed.ShouldNotContain(plain);
        }
        rig.Far.State.Snapshot().Notes.ShouldBeEmpty();
    }

    [Fact]
    [Trait("Category", "Slow")] // as above: the tunnel is up only after the node's first probe
    public async Task AnotherNodeOfThatNameIsSentNothingAndTakesNoPlace()
    {
        await using var rig = await Rig.StartAsync();
        var (added, text) = await rig.AddPairedAsync("VM1", "me@vm1");
        added.ShouldBe(0, text);
        await using var other = await NodeHarness.StartAsync(Ct, lanPort: FreePort(), machine: "VM1");
        await using var heard = new RecordingRelay(other.Options.LanPort);

        var (exit, said) = await rig.CliAsync("--node", heard.Endpoint, "note", "for the first VM1 only");

        exit.ShouldBe(3, said);
        said.ShouldContain("VM1 did not prove the key it was paired with");
        heard.Passed.ShouldNotContain("for the first VM1 only");
        heard.Passed.ShouldNotContain("Bearer");
        other.State.Snapshot().Notes.ShouldBeEmpty();
        new HeldGrants(rig.Tokens).ByName("VM1").ShouldNotBeNull().Address.ShouldBe(rig.Forward);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Slow")] // as above: the tunnel is up only after the node's first probe
    public async Task ANodeThatIsNotTheOneHeldUnderItsNameIsPairedAnewAndThePersonReadsWhosePlaceItTakes(bool overTheSameForward)
    {
        await using var rig = await Rig.StartAsync();
        var before = PairedTestMachine.PairingWithSomebody();
        new HeldGrants(rig.Tokens).SavePaired("VM1", overTheSameForward ? rig.Forward : "10.0.0.8:47731", before);

        var (exit, text) = await rig.AddPairedAsync("VM1", "me@vm1");

        exit.ShouldBe(0, text);
        text.ShouldContain("This one takes the place of the VM1 that is paired here now, which this machine then commands no more");
        text.ShouldNotContain("already");
        var held = new HeldGrants(rig.Tokens).Entries.ShouldHaveSingleItem();
        (held.Address, held.Token == before).ShouldBe((rig.Forward, false));
    }

    /// <summary>The port of a node that was dropped is given to the next one, while the pairing with the first may still be held (<c>nodes remove</c> keeps one of the fleet).</summary>
    [Fact]
    [Trait("Category", "Slow")] // as above: the tunnel is up only after the node's first probe
    public async Task ANodeIsAddedOverTheForwardThatAnotherOneHadBeforeIt()
    {
        await using var rig = await Rig.StartAsync();
        var before = PairedTestMachine.PairingWithSomebody();
        new HeldGrants(rig.Tokens).SavePaired("VM2", rig.Forward, before);

        var (exit, text) = await rig.AddPairedAsync("VM1", "me@vm1");

        exit.ShouldBe(0, text);
        text.ShouldNotContain("takes the place of");
        new HeldGrants(rig.Tokens).Entries.Select(e => (e.Name, e.Address, e.Token == before)).ShouldBe([("VM1", rig.Forward, false), ("VM2", "", true)]);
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
        rig.Far.State.Cards(openOnly: true).ShouldBeEmpty();
        var (sent, said) = await rig.CliAsync("--node", rig.Forward, "note", "through the tunnel");
        sent.ShouldBe(0, said);
        rig.Far.State.Snapshot().Notes.ShouldHaveSingleItem().Who.ShouldStartWith("DE2/");
    }

    [Fact]
    [Trait("Category", "Slow")] // as above: the tunnel is up only after the node's first probe
    public async Task ANodeWhosePilotIsOlderIsNotAskedAndThePersonReadsWhichOneToUpdate()
    {
        await using var older = await OlderPilot.StartAsync("VM1", NodeWire.PairsByTyping - 1);
        await using var rig = await Rig.StartAsync(relayTo: new Uri($"http://{older.Endpoint}").Port);

        var (exit, text) = await rig.CliAsync("nodes", "add", "VM1", "--ssh", "me@vm1", "--local-port", $"{rig.LocalPort}");

        exit.ShouldBe(1, text);
        text.ShouldContain("refused: the pilot on VM1 is older than this one's way of pairing: update it there (ssh me@vm1 pilot update) and ask again; VM1 is not added");
        older.Asked.ShouldBeEmpty();
        // So the same command does once that one is updated.
        new SshNodeFile(rig.Entries).Read().ShouldBeEmpty();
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
        text.ShouldNotContain("nodes add VM1", Case.Sensitive, "what it calls itself is not in a line to copy");
        rig.Far.State.Cards(openOnly: true).ShouldBeEmpty();
    }

    [Fact]
    [Trait("Category", "Slow")] // brings a tunnel up (3 s) and drops and restores it
    public async Task NodesListsTheSshNodeWithItsTunnelWatchtowerAndLabelsAndFollowsADroppedRelay()
    {
        await using var rig = await Rig.StartAsync();
        (await rig.AddPairedAsync("VM1", "me@vm1")).Exit.ShouldBe(0);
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
    public async Task RemoveEndsTheTunnelAndForgetsThePairing()
    {
        await using var rig = await Rig.StartAsync();
        (await rig.AddPairedAsync("VM1", "me@vm1")).Exit.ShouldBe(0);
        new HeldGrants(rig.Tokens).ByName("VM1").ShouldNotBeNull();

        var (exit, text) = await rig.CliAsync("nodes", "remove", "VM1");

        exit.ShouldBe(0, text);
        text.ShouldContain("removed VM1");
        text.ShouldContain("the pairing with it is forgotten here");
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
