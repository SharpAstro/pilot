using System.Net;
using System.Net.Http.Json;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json;
using Pilot.Commands;
using Pilot.Contracts;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The node on the LAN: whoever reaches the port is told which node it is, to see more and to command it takes a grant this machine's person allows on
/// a card, and a granted command goes out under the grant's label. A client on loopback stands in for another machine:
/// over TCP is over TCP, and the node tells the LAN from its socket by that alone.
/// </summary>
[Collection(ClientGrantsCollection.Name)]
public sealed class LanTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static CommandRequest Note(string text) => new() { Verb = Verbs.Note, Target = Verbs.NodeTarget, Args = [text], Who = "tests" };

    [Fact]
    public async Task ALocalOnlyNodeAskedForTheLanBindsNoTcpPort()
    {
        var port = FreePort();
        await using var node = await NodeHarness.StartAsync(Ct, lanPort: port, localOnly: true);

        // Nothing listens on the port: a free port can be taken by anyone, which is what the bind not happening means.
        // Probed on loopback, where the test node would bind: a listener on any address would itself ask the firewall.
        foreach (var address in LoopbackAddresses())
        {
            using var probe = new TcpListener(address, port);
            probe.Start();
            probe.Stop();
        }
    }

    [Fact]
    public async Task ATestNodeOnTheLanListensOnLoopbackOnlySoNoFirewallAsks()
    {
        var port = FreePort();
        await using var node = await NodeHarness.StartAsync(Ct, lanPort: port);

        node.Options.LanLoopbackOnly.ShouldBeTrue();
        // The node's own listeners, read from the OS: none on the port may be on an address another machine reaches.
        var listening = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Where(e => e.Port == port).ToList();
        listening.ShouldNotBeEmpty();
        listening.ShouldAllBe(e => IPAddress.IsLoopback(e.Address));
        // And a client on loopback still reaches it, as the remote-request tests rely on.
        using var remote = NodeClient.Remote($"127.0.0.1:{port}");
        (await remote.GetNodeAsync(Ct)).MachinePrefix.ShouldBe(node.Options.Machine);
    }

    [Fact]
    public void ANodeListensOnTheNetworkUnlessToldItIsATest() => new NodeOptions("/s", "/d", Lan: true).LanLoopbackOnly.ShouldBeFalse();

    private static IEnumerable<IPAddress> LoopbackAddresses() => Socket.OSSupportsIPv6 ? [IPAddress.Loopback, IPAddress.IPv6Loopback] : [IPAddress.Loopback];

    [Fact]
    public async Task WhatGoesOnThereAndACommandNeedAGrantAllowedOnACard()
    {
        var port = FreePort();
        await using var node = await NodeHarness.StartAsync(Ct, lanPort: port);
        using var remote = NodeClient.Remote($"127.0.0.1:{port}");

        // Which node it is, to ask it for a grant: nothing else is open, neither what goes on there, nor a command, nor the grants.
        var open = await remote.GetNodeAsync(Ct);
        (open.MachinePrefix, open.Unpaired).ShouldBe((node.Options.Machine, true));
        await Should.ThrowAsync<NotPairedException>(async () => await remote.OpenEventsAsync(null, null, Ct));
        (await remote.SendAsync(Note("from afar"), Ct)).Error.ShouldNotBeNull().ShouldContain("nothing was sent to it");
        // Whoever sends it all the same is refused there.
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        async Task<string> RefusalAsync(Task<HttpResponseMessage> asking)
        {
            using var answer = await asking;
            return JsonSerializer.Deserialize(await answer.Content.ReadAsStringAsync(Ct), PilotJsonContext.Default.ResponseEnvelopeCommandResult).ShouldNotBeNull().Error.ShouldNotBeNull();
        }
        (await RefusalAsync(http.PostAsJsonAsync(NodeWire.CommandsRoute, Note("from afar"), PilotJsonContext.Default.CommandRequest, Ct))).ShouldContain("needs a grant");
        (await RefusalAsync(http.GetAsync(NodeWire.GrantsRoute, Ct))).ShouldBe("this route is for this machine only");
        node.State.Snapshot().Notes.ShouldBeEmpty();

        // The ask rings here; a second waits its turn.
        var ticket = (await remote.AskGrantAsync("SE2", Ct)).Response.ShouldNotBeNull();
        ticket.Outcome.ShouldBe("pending");
        (await remote.AskGrantAsync("SE3", Ct)).StatusCode.ShouldBe(409);
        (await RefusalAsync(http.PostAsJsonAsync(NodeWire.GrantsRoute, new GrantRequest { Name = "SE3" }, PilotJsonContext.Default.GrantRequest, Ct))).ShouldContain("Another ask is waiting");
        var card = node.State.Cards(openOnly: true).ShouldHaveSingleItem();
        (card.Bin, card.Kind, card.Title).ShouldBe((CardBin.Ring, NodeLan.AskedKind, "SE2 asks to fly flights on this node"));
        card.Choices.Select(c => c.Label).ShouldBe(["Allow SE2 to run commands", "Refuse SE2"]);
        (await remote.GrantTicketAsync(ticket.Id, Ct)).Response.ShouldNotBeNull().Token.ShouldBeNull();

        // This machine's person allows it; the token comes back once.
        (await node.Client.SendAsync(new CommandRequest { Verb = Verbs.Answer, Target = Verbs.CardTarget(card.Id), Args = [card.Choices[0].Label], Who = "controller" }, Ct)).Success.ShouldBeTrue();
        var allowed = (await remote.GrantTicketAsync(ticket.Id, Ct)).Response.ShouldNotBeNull();
        (allowed.Outcome, allowed.Token).ShouldSatisfyAllConditions(t => t.Outcome.ShouldBe("accepted"), t => t.Token.ShouldNotBeNullOrEmpty());
        (await remote.GrantTicketAsync(ticket.Id, Ct)).Response.ShouldNotBeNull().Token.ShouldBeNull();

        // With it, it sees the node.
        using var granted = NodeClient.Remote($"127.0.0.1:{port}", allowed.Token);
        (await granted.GetNodeAsync(Ct)).Unpaired.ShouldBeNull();
        await using var watching = await granted.OpenEventsAsync(null, null, Ct);
        (await watching.ReadAsync(Ct)).ShouldBeOfType<SnapshotEvent>();
        // And commands go through, under the grant's label: it passes for nobody here.
        (await granted.SendAsync(Note("from afar"), Ct)).Success.ShouldBeTrue();
        node.State.Snapshot().Notes.ShouldHaveSingleItem().Who.ShouldBe("SE2/tests");
        (await granted.SendAsync(new CommandRequest { Verb = Verbs.Land, Target = "flight/TIA1", Who = $"{node.Options.Machine.ToLowerInvariant()}-watchtower" }, Ct))
            .Response.ShouldNotBeNull().Who.ShouldBe($"SE2/{node.Options.Machine.ToLowerInvariant()}-watchtower");
        // The person at the other node's GUI answers what this node's watchtower asks (no watchtower runs here, so there is nothing to
        // answer: what is pinned is that the verb is reached); a session there does not, by the verb or by the ask's card.
        var ask = node.State.RaiseCard(CardBin.ForYou, CardKinds.WatchtowerAsk, "watchtower/ask/p1", "The watchtower asks you: which one?", null,
            [new CardChoice { Label = "Allow", Verb = Verbs.AnswerAsk, Target = Verbs.WatchtowerTarget, Args = ["p1", "allow"] }]);
        (await granted.SendAsync(new CommandRequest { Verb = Verbs.AnswerAsk, Target = Verbs.WatchtowerTarget, Args = ["p1", "allow"], Who = "gui" }, Ct))
            .Error.ShouldNotBeNull().ShouldContain("no running process");
        (await granted.SendAsync(new CommandRequest { Verb = Verbs.AnswerAsk, Target = Verbs.WatchtowerTarget, Args = ["p1", "allow"], Who = "se2-watchtower", Agent = true }, Ct))
            .Error.ShouldBe(Standing.AskIsThePersons);
        (await granted.SendAsync(new CommandRequest { Verb = Verbs.Answer, Target = Verbs.CardTarget(ask.Id), Args = ["Allow"], Who = "se2-watchtower", Agent = true }, Ct))
            .Error.ShouldBe(Standing.AskIsThePersons);
        // Nor does a session there make the person's answer a lasting one, or drop a rule they keep; the person at that GUI reaches both.
        (await granted.SendAsync(new CommandRequest { Verb = Verbs.AnswerAsk, Target = Verbs.WatchtowerTarget, Args = ["p1", "always"], Who = "se2-watchtower", Agent = true }, Ct))
            .Error.ShouldBe(Standing.AskIsThePersons);
        (await granted.SendAsync(new CommandRequest { Verb = Verbs.RevokeAllow, Target = Verbs.WatchtowerTarget, Args = ["r1"], Who = "se2-watchtower", Agent = true }, Ct))
            .Error.ShouldBe(Standing.AllowListIsThePersons);
        (await granted.SendAsync(new CommandRequest { Verb = Verbs.AnswerAsk, Target = Verbs.WatchtowerTarget, Args = ["p1", "always"], Who = "gui" }, Ct))
            .Error.ShouldNotBeNull().ShouldContain("no running process");
        (await granted.SendAsync(new CommandRequest { Verb = Verbs.RevokeAllow, Target = Verbs.WatchtowerTarget, Args = ["r1"], Who = "gui" }, Ct))
            .Error.ShouldNotBeNull().ShouldContain("none is kept");
        // Nor does it hand out grants.
        (await granted.SendAsync(new CommandRequest { Verb = Verbs.AnswerGrant, Target = Verbs.NodeTarget, Args = ["x", "allow"], Who = "tests" }, Ct))
            .Error.ShouldBe(Standing.OnlyAt(node.Options.Machine, Verbs.AnswerGrant));
        (await granted.SendAsync(new CommandRequest { Verb = Verbs.Pair, Target = Verbs.NodeTarget, Args = ["10.0.0.2:47731"], Who = "tests" }, Ct))
            .Error.ShouldBe(Standing.OnlyAt(node.Options.Machine, Verbs.Pair));
        // Nor change this node's settings or setup, nor read them.
        (await granted.SendAsync(new CommandRequest { Verb = Verbs.Set, Target = Verbs.NodeTarget, Args = ["lan", "off"], Who = "tests" }, Ct))
            .Error.ShouldBe(Standing.OnlyAt(node.Options.Machine, Verbs.Set));
        (await granted.SendAsync(new CommandRequest { Verb = Verbs.Setup, Target = Verbs.NodeTarget, Args = ["firewall"], Who = "tests" }, Ct))
            .Error.ShouldBe(Standing.OnlyAt(node.Options.Machine, Verbs.Setup));
        (await granted.SendAsync(new CommandRequest { Verb = Verbs.SetupRepo, Target = Verbs.RepoTarget("tianwen"), Who = "tests" }, Ct))
            .Error.ShouldBe(Standing.OnlyAt(node.Options.Machine, Verbs.SetupRepo));
        (await granted.GetSettingsAsync(Ct)).Error.ShouldBe("this route is for this machine only");

        // Revoked, it sees and commands nothing: what it was watching ends too.
        var grant = (await node.Client.GrantsAsync(Ct)).Response.ShouldNotBeNull().ShouldHaveSingleItem();
        grant.Name.ShouldBe("SE2");
        (await node.Client.SendAsync(new CommandRequest { Verb = Verbs.RevokeGrant, Target = Verbs.NodeTarget, Args = [grant.Id], Who = "controller" }, Ct)).Success.ShouldBeTrue();
        (await granted.SendAsync(Note("again"), Ct)).Error.ShouldNotBeNull().ShouldContain("needs a grant");
        await Should.ThrowAsync<WebSocketException>(async () =>
        {
            // What was said before it was taken back is still on its way.
            while (await watching.ReadAsync(Ct) is not null)
            {
            }
        });
        await Should.ThrowAsync<NotPairedException>(async () => await granted.OpenEventsAsync(null, null, Ct));
    }

    [Fact]
    public async Task ANameResolveListensForTheWindowItIsGivenOnTheDiscoveryItIsGivenAndSaysSo()
    {
        // A name this user holds no grant under; PILOT_CLIENT_GRANTS names an empty file, so nothing real is read.
        var tokens = Path.Combine(Path.GetTempPath(), "p2t", "rs-" + Guid.NewGuid().ToString("N")[..8], "client-grants.json");
        Environment.SetEnvironmentVariable("PILOT_CLIENT_GRANTS", tokens);
        try
        {
            TimeSpan? heardFor = null;
            var (node, here, why) = await NodeTargets.ResolveAsync("NoSuchNodeAnywhere", Ct, listen: TimeSpan.FromSeconds(1.5), discover: (window, _, _) =>
            {
                heardFor = window;
                return Task.FromResult<IReadOnlyList<LAN.Lib.LanPeer>>([]);
            }, socket: Path.Combine(Path.GetTempPath(), "p2t", "nobody.sock"));

            heardFor.ShouldBe(TimeSpan.FromSeconds(1.5));
            (node, here).ShouldBe(((string?)null, false));
            why.ShouldNotBeNull().ShouldContain("NoSuchNodeAnywhere");
            why.ShouldContain("within 1.5 s");
        }
        finally
        {
            Environment.SetEnvironmentVariable("PILOT_CLIENT_GRANTS", null);
        }
    }

    [Fact]
    public async Task ADenyGivesNoTokenAndTheAskLapsesWithoutItsAsker()
    {
        var port = FreePort();
        await using var node = await NodeHarness.StartAsync(Ct, lanPort: port);
        using var remote = NodeClient.Remote($"127.0.0.1:{port}");
        var ticket = (await remote.AskGrantAsync("SE2", Ct)).Response.ShouldNotBeNull();
        var card = node.State.Cards(openOnly: true).Single();

        (await node.Client.SendAsync(new CommandRequest { Verb = Verbs.Answer, Target = Verbs.CardTarget(card.Id), Args = [card.Choices[1].Label], Who = "controller" }, Ct)).Success.ShouldBeTrue();

        var read = (await remote.GrantTicketAsync(ticket.Id, Ct)).Response.ShouldNotBeNull();
        (read.Outcome, read.Token).ShouldBe(("declined", (string?)null));
        (await node.Client.GrantsAsync(Ct)).Response.ShouldBeEmpty();
    }

    [Fact]
    public async Task TheCliReadsANodeAndCommandsItWithTheGrantItHolds()
    {
        var port = FreePort();
        await using var node = await NodeHarness.StartAsync(Ct, lanPort: port);
        var tokens = Path.Combine(node.Options.DataFolder, "client-grants.json");
        Environment.SetEnvironmentVariable("PILOT_CLIENT_GRANTS", tokens);
        try
        {
            // stdout and stderr kept apart, so a failed exit assertion says what the CLI said.
            async Task<(int Exit, string Output, string Error)> Pilot(params string[] args)
            {
                var output = new StringWriter();
                var error = new StringWriter();
                var exit = await PilotCommand.RunAsync(["--node", $"127.0.0.1:{port}", .. args], Path.GetTempPath(), output, error, Ct);
                return (exit, output.ToString(), error.ToString());
            }

            var unread = await Pilot("status");
            (unread.Exit, unread.Output, unread.Error.TrimEnd()).ShouldBe((3, "", $"pilot: this machine is not paired with the node at 127.0.0.1:{port}. To pair: pilot connect 127.0.0.1:{port}"));
            var refused = await Pilot("note", "hi");
            (refused.Output + refused.Error).ShouldContain("this machine is not paired with the node at");

            NodeTargets.Save($"127.0.0.1:{port}", await GrantTokenAsync(node, port, "SE2"), tokens);

            var status = await Pilot("status");
            status.Exit.ShouldBe(0, $"stderr: {status.Error}stdout: {status.Output}");
            var noted = await Pilot("note", "hi");
            noted.Exit.ShouldBe(0, $"stderr: {noted.Error}stdout: {noted.Output}");
            node.State.Snapshot().Notes.Single().Who.ShouldStartWith("SE2/");
        }
        finally
        {
            Environment.SetEnvironmentVariable("PILOT_CLIENT_GRANTS", null);
        }
    }

    private static async Task<NodeClient> GrantedAsync(NodeHarness node, int port, string label) =>
        NodeClient.Remote($"127.0.0.1:{port}", await GrantTokenAsync(node, port, label));

    private static async Task<string> GrantTokenAsync(NodeHarness node, int port, string label)
    {
        using var asking = NodeClient.Remote($"127.0.0.1:{port}");
        var ticket = (await asking.AskGrantAsync(label, Ct)).Response.ShouldNotBeNull();
        var card = node.State.Cards(openOnly: true).First(c => c.Kind == NodeLan.AskedKind);
        (await node.Client.SendAsync(new CommandRequest { Verb = Verbs.Answer, Target = Verbs.CardTarget(card.Id), Args = [card.Choices[0].Label], Who = "controller" }, Ct)).Success.ShouldBeTrue();
        var token = (await asking.GrantTicketAsync(ticket.Id, Ct)).Response.ShouldNotBeNull().Token;
        token.ShouldNotBeNullOrEmpty();
        return token.ShouldNotBeNull();
    }

    /// <summary>Lists <paramref name="name"/> as a session the fake Claude reports, and waits for the node's event that shows its row.</summary>
    private static async Task WatchtowerRowAsync(NodeHarness node, string name, string sessionId = AgentRows.SessionA)
    {
        await using var events = await node.Client.OpenEventsAsync(since: null, stream: null, Ct);
        node.Agents.Json = AgentRows.List(AgentRows.Interactive(sessionId, 4242, name, status: "busy"));
        while (!node.State.Sessions().Any(s => s.Name == name))
        {
            // Blocks on the node's stream until its next event; the test's cancellation ends it.
            (await events.ReadAsync(Ct)).ShouldNotBeNull("the node's event stream ended before the session row showed");
        }
        node.State.Sessions().Single(s => s.Name == name);
    }

    [Fact]
    public async Task ATellFromAnotherNodesWatchtowerArrivesMarkedAsItsAndIsNotThePersonsAndTheTellBackIsMarkedAsTheSeconds()
    {
        var (portA, portB) = (FreePort(), FreePort());
        await using var a = await NodeHarness.StartAsync(Ct, lanPort: portA);
        await using var b = await NodeHarness.StartAsync(Ct, lanPort: portB);
        var name = $"{a.Options.Machine.ToLowerInvariant()}-watchtower";
        await WatchtowerRowAsync(a, name);
        await WatchtowerRowAsync(b, name);
        // Grants carry the label `pilot connect` defaults to, user@machine, which is no node's name: the marker names the
        // node from the sending watchtower's own session name.
        using var toB = await GrantedAsync(b, portB, "DE2");
        using var toA = await GrantedAsync(a, portA, "SE2");

        // DE1's watchtower asks SE1's: it arrives marked with the sending node.
        (await toB.SendAsync(new CommandRequest { Verb = Verbs.Tell, Target = Verbs.WatchtowerTarget, Args = ["how is PIL411?"], Who = "de1-watchtower" }, Ct)).Success.ShouldBeTrue();
        var told = b.Delivery.Relays.ShouldHaveSingleItem();
        told.Text.ShouldStartWith("[From the watchtower of node DE1] ");
        told.Text.ShouldContain("how is PIL411?");

        // SE1's watchtower tells back through its grant on DE1: marked as from the second.
        (await toA.SendAsync(new CommandRequest { Verb = Verbs.Tell, Target = Verbs.WatchtowerTarget, Args = ["PIL411 is at review"], Who = "se1-watchtower" }, Ct)).Success.ShouldBeTrue();
        a.Delivery.Relays.ShouldHaveSingleItem().Text.ShouldStartWith("[From the watchtower of node SE1] ");
    }

    [Fact]
    public async Task AWatchtowersTellThroughTheCliOverNodeIsNamedByThisMachinesNodeSoItArrivesMarked()
    {
        var (portA, portB) = (FreePort(), FreePort());
        await using var a = await NodeHarness.StartAsync(Ct, lanPort: portA, machine: "DE1");
        await using var b = await NodeHarness.StartAsync(Ct, lanPort: portB, machine: "SE1");
        await WatchtowerRowAsync(a, "de1-watchtower", AgentRows.SessionA);
        await WatchtowerRowAsync(b, "se1-watchtower", AgentRows.SessionB);
        var tokens = Path.Combine(a.Options.DataFolder, "client-grants.json");
        NodeTargets.Save($"127.0.0.1:{portB}", await GrantTokenAsync(b, portB, "DE2"), tokens);
        NodeTargets.Save($"127.0.0.1:{portA}", await GrantTokenAsync(a, portA, "SE2"), tokens);
        Environment.SetEnvironmentVariable("PILOT_CLIENT_GRANTS", tokens);
        try
        {
            // The watchtower's own CLI: --node is the other node, --node-socket this machine's, where the session runs.
            async Task Tell(NodeHarness from, int to, string sessionId, string words)
            {
                var output = new StringWriter();
                var exit = await PilotCommand.RunAsync(["--node", $"127.0.0.1:{to}", "--node-socket", from.SocketPath, "tell", words], Path.GetTempPath(), output, output, Ct, agent: true, sessionId: sessionId);
                exit.ShouldBe(0, output.ToString());
            }

            // DE1's watchtower asks SE1's: SE1's node has no session of that id, so DE1's node names it.
            await Tell(a, portB, AgentRows.SessionA, "how is PIL411?");
            var told = b.Delivery.Relays.ShouldHaveSingleItem();
            told.Text.ShouldStartWith("[From the watchtower of node DE1] ");
            told.Text.ShouldContain("how is PIL411?");

            // SE1's watchtower tells back the same way: marked as SE1's.
            await Tell(b, portA, AgentRows.SessionB, "PIL411 is at review");
            a.Delivery.Relays.ShouldHaveSingleItem().Text.ShouldStartWith("[From the watchtower of node SE1] ");
        }
        finally
        {
            Environment.SetEnvironmentVariable("PILOT_CLIENT_GRANTS", null);
        }
    }

    [Fact]
    public void ARepoOnANodeOnTheLanIsThatMachinesPathSentAsGiven()
    {
        using var remote = NodeClient.Remote("172.27.11.241:47731");
        using var local = new NodeClient(Path.Combine(Path.GetTempPath(), "x.sock"));

        PilotCommand.RepoPath(remote, "/home/sebgod/src/pilot", Path.GetTempPath()).ShouldBe("/home/sebgod/src/pilot");
        Should.Throw<PilotCommand.UsageException>(() => PilotCommand.RepoPath(remote, null, Path.GetTempPath()));
        PilotCommand.RepoPath(local, null, Path.GetTempPath()).ShouldBe(Path.GetFullPath(Path.GetTempPath()));
        // A repo's name needs no remote path (PIL1862): the node on the LAN finds it among its own repos.
        PilotCommand.RepoPath(remote, "SharpAstro/pilot", Path.GetTempPath()).ShouldBe("SharpAstro/pilot");
    }

    [Theory]
    [InlineData("127.0.0.1:47731", true)]
    [InlineData("tcp://laptop:47731", true)]
    [InlineData("laptop.local:1", true)]
    [InlineData(@"C:\Users\x\node.sock", false)]
    [InlineData("/run/user/1000/pilot2/node.sock", false)]
    [InlineData("laptop", false)]
    public void ANodeOnTheLanIsNamedHostColonPort(string target, bool isEndpoint) => NodeClient.IsEndpoint(target, out _).ShouldBe(isEndpoint);

    [Theory]
    [InlineData("SE1@10.0.0.9:47731", "SE1", "10.0.0.9:47731")]
    [InlineData("tcp://SE1@laptop:47731", "SE1", "laptop:47731")]
    [InlineData("10.0.0.9:47731", null, "10.0.0.9:47731")]
    public void APairedNodesNameIsNoPartOfItsAddress(string target, string? name, string address)
    {
        NodeClient.IsEndpoint(target, out var endpoint, out var named).ShouldBeTrue();
        (named, endpoint).ShouldBe((name, address));
    }
}

/// <summary>An ask's card lives as long as its ask: closed when its asker gives up, and never reused by a newer ask.</summary>
public sealed class GrantAskCardTests : IDisposable
{
    private readonly string _data = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "p2g-" + Guid.NewGuid().ToString("N")[..8])).FullName;

    public void Dispose() => TestDirs.DeleteTree(_data);

    [Fact]
    public void AnAskThatLapsedClosesItsCardAndANewerAskGetsACardOfItsOwn()
    {
        var time = new Pilot.Node.Tests.Sessions.ManualTime(new DateTimeOffset(2026, 10, 23, 9, 25, 0, TimeSpan.Zero));
        var state = new NodeState(new InMemoryJournal(), time);
        using var lan = new NodeLan(state, new NodeOptions("/s", _data, LanLoopbackOnly: true), time);
        CardRow AskCard() => state.Cards(openOnly: true).ShouldHaveSingleItem();

        var first = lan.Ask("SE2").Response.ShouldNotBeNull();
        AskCard().Choices.First().Args[0].ShouldBe(first.Id);

        // Its asker reads the ticket, so it waits; then it gives up (pilot connect stopped), and the sweep closes its card.
        time.Advance(TimeSpan.FromSeconds(20));
        lan.Ticket(first.Id);
        lan.Sweep();
        AskCard();
        time.Advance(NodeLan.PresenceLapse + TimeSpan.FromSeconds(1));
        lan.Sweep();
        state.Cards(openOnly: true).ShouldBeEmpty();
        state.Cards().Single().Outcome.ShouldBe("the asker went away");

        // A newer ask, the earlier card's sweep not yet run: the earlier card closes, and the new one names the new ask.
        var second = lan.Ask("SE2").Response.ShouldNotBeNull();
        time.Advance(NodeLan.PresenceLapse + TimeSpan.FromSeconds(1));
        var third = lan.Ask("SE2").Response.ShouldNotBeNull();
        third.Id.ShouldNotBe(second.Id);
        AskCard().Choices.Select(c => c.Args[0]).ShouldAllBe(id => id == third.Id);
        state.Cards().Count(c => c.Kind == NodeLan.AskedKind).ShouldBe(3);
    }

    /// <summary>A dismissed card was one ask's. When the same machine asks again over SSH, a card rings again, though its title is the same.</summary>
    [Fact]
    public void AMachineWhoseSshAskWasDismissedMayAskAgain()
    {
        var time = new Pilot.Node.Tests.Sessions.ManualTime(new DateTimeOffset(2026, 12, 26, 9, 0, 0, TimeSpan.Zero));
        var state = new NodeState(new InMemoryJournal(), time);
        using var lan = new NodeLan(state, new NodeOptions("/s", _data, LanLoopbackOnly: true), time);
        var first = lan.Ask("SE2").Response.ShouldNotBeNull();
        state.CloseCard(state.Cards(openOnly: true).ShouldHaveSingleItem().Id, "dismissed", "gui").ShouldBeTrue();
        time.Advance(NodeLan.PresenceLapse + TimeSpan.FromSeconds(1));
        lan.Sweep();

        var again = lan.Ask("SE2").Response.ShouldNotBeNull();

        again.Id.ShouldNotBe(first.Id);
        var card = state.Cards(openOnly: true).ShouldHaveSingleItem();
        card.Id.ShouldBe(again.Card);
        card.Choices.Select(c => c.Args[0]).ShouldAllBe(id => id == again.Id);
    }
}

/// <summary>Which node <c>--node</c> names: a node's prefix, its announced name or its host; this machine's own is its socket.</summary>
public sealed class NodeTargetsTests
{
    private static LAN.Lib.LanPeer Peer(string prefix, string host, string ip) =>
        new("p-" + prefix, NodeWire.LanService, $"{prefix} {host}", new IPEndPoint(IPAddress.Parse(ip), 47731), "n-" + prefix, host, 1,
            new Dictionary<string, string> { ["machine"] = prefix }, DateTimeOffset.UnixEpoch);

    [Fact]
    public void ANodeIsNamedByItsPrefixItsAnnouncedNameOrItsHost()
    {
        IReadOnlyList<LAN.Lib.LanPeer> peers = [Peer("DE1", "DESKTOP-U74IF48", "192.168.0.79"), Peer("SE1", "SEB-SURFACE", "192.168.0.70")];

        // From DE1: SE1 by its prefix, its whole announced name or its bare host is SE1's endpoint.
        NodeTargets.Match(peers, "SE1").ShouldBe(("192.168.0.70:47731", (string?)null));
        NodeTargets.Match(peers, "se1 seb-surface").ShouldBe(("192.168.0.70:47731", (string?)null));
        NodeTargets.Match(peers, "SEB-SURFACE").ShouldBe(("192.168.0.70:47731", (string?)null));
        // A name nobody announces is refused with the names heard.
        var (node, why) = NodeTargets.Match(peers, "LE1");
        node.ShouldBeNull();
        why.ShouldNotBeNull().ShouldContain("heard: DE1 DESKTOP-U74IF48, SE1 SEB-SURFACE");
    }

    [Fact]
    public async Task ANameWithAnSshEntryResolvesToItsForwardWithoutListeningOnTheLan()
    {
        var file = new SshNodeFile(Path.Combine(Path.GetTempPath(), "p2t", "ssh-" + Guid.NewGuid().ToString("N")[..8], "ssh-nodes.json"));
        file.Update(list =>
        {
            list.Add(new SshNode("VM1", "me@vm1", 47745));
            return true;
        });
        try
        {
            var resolved = await NodeTargets.ResolveAsync("vm1", TestContext.Current.CancellationToken, ssh: file,
                discover: (_, _, _) => throw new InvalidOperationException("the LAN was listened to for a node that has an ssh entry"));

            resolved.ShouldBe(("VM1@127.0.0.1:47745", false, (string?)null));
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(file.Path) ?? throw new InvalidOperationException("the ssh file has no folder"), recursive: true);
        }
    }

    [Fact]
    public async Task ThisMachinesOwnHostIsItsSocketWithoutListeningOnTheLan()
    {
        var started = DateTimeOffset.UtcNow;
        (await NodeTargets.ResolveAsync(Environment.MachineName.ToLowerInvariant(), TestContext.Current.CancellationToken))
            .ShouldBe(((string?)null, true, (string?)null));
        (DateTimeOffset.UtcNow - started).ShouldBeLessThan(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public void ANameFoundToBeThisMachinesConnectsToItsSocketWhateverPilotNodeSays()
    {
        // Not tried with PILOT_NODE set: the variable is the process's, and CLI tests running beside this one would follow it to
        // a real node. Here is read before the variable is, so a node it names is never reached.
        var socket = Path.Combine(Path.GetTempPath(), "here.sock");
        using var client = NodeTargets.Connect("192.168.0.70:47731", socket, here: true);
        Path.GetFullPath(client.SocketPath).ShouldBe(Path.GetFullPath(socket));
    }
}
