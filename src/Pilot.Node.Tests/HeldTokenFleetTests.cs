using System.Net;
using System.Net.Sockets;
using LAN.Lib;
using Microsoft.Extensions.DependencyInjection;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The node's fleet takes its peers from the grants held by machine name: one peer per name, reached at the address the node announces
/// now and else at its last address, and a peer that refuses its held token says so by name. Nodes on temporary loopback ports stand in
/// for the machines.
/// </summary>
public sealed class HeldTokenFleetTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "p2t", "htf-" + Guid.NewGuid().ToString("N")[..8]);

    private string Tokens => Path.Combine(_folder, "client-grants.json");

    public void Dispose() => TestDirs.DeleteTree(_folder);

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static LanPeer Heard(string prefix, int port, IPAddress? at = null) =>
        new("p-" + prefix, NodeWire.LanService, $"{prefix} HOST", new IPEndPoint(at ?? IPAddress.Loopback, port), "n-" + prefix, "HOST", 1,
            new Dictionary<string, string> { ["machine"] = prefix }, DateTimeOffset.UnixEpoch);

    /// <summary>Asks the node for control and has its person Allow it, as a card there; the token.</summary>
    private static async Task<string> GrantTokenAsync(NodeHarness node, int port)
    {
        using var asking = NodeClient.Remote($"127.0.0.1:{port}");
        var ticket = (await asking.AskGrantAsync("tests@fleet", Ct)).Response.ShouldNotBeNull();
        var card = node.State.Cards(openOnly: true).First(c => c.Kind == NodeLan.AskedKind);
        (await node.Client.SendAsync(new CommandRequest { Verb = Verbs.Answer, Target = Verbs.CardTarget(card.Id), Args = [card.Choices[0].Label], Who = "controller" }, Ct)).Success.ShouldBeTrue();
        var token = (await asking.GrantTicketAsync(ticket.Id, Ct)).Response.ShouldNotBeNull().Token;
        token.ShouldNotBeNullOrEmpty();
        return token;
    }

    private static CommandRequest Note() => new() { Verb = Verbs.Note, Target = Verbs.NodeTarget, Args = ["hi"], Who = "tests" };

    [Fact]
    public async Task APeerWhoseHintIsStaleButWhichIsHeardAtANewAddressIsReachedThereByItsPairing()
    {
        var (stale, now) = (FreePort(), FreePort());
        await using var node = await NodeHarness.StartAsync(Ct, lanPort: now, machine: "SE7");
        using var machine = new PairedTestMachine();
        var pairing = await machine.PairWithAsync(node, "tests@fleet");
        new HeldGrantFile(machine.Held).Update(e => { e.Add(new HeldGrant("SE7", $"127.0.0.1:{stale}", pairing)); return true; });

        var peer = new HeldTokenFleet(machine.Held, () => [Heard("SE7", now)]).Peers().ShouldHaveSingleItem();

        peer.Name.ShouldBe("SE7");
        peer.Endpoint.ShouldBe($"127.0.0.1:{now}");
        (await peer.NodeAsync(Ct)).MachinePrefix.ShouldBe("SE7");
        // The judgement a route or a move makes of it: reached, and granted.
        var (_, facts) = await FlightCommander.ReadPeerAsync(peer, null, DateTimeOffset.UtcNow, Ct);
        (facts.Name, facts.Reached, facts.Granted).ShouldBe(("SE7", true, true));
        (await peer.SendAsync(Note(), Ct)).Ok.ShouldBeTrue();
        // The address it answered at is its hint now.
        new HeldGrantFile(machine.Held).Read().ShouldHaveSingleItem().Address.ShouldBe($"127.0.0.1:{now}");
    }

    [Fact]
    public async Task APeerNotHeardIsReachedAtItsLastAddress()
    {
        var port = FreePort();
        await using var node = await NodeHarness.StartAsync(Ct, lanPort: port, machine: "SE7");
        var token = await GrantTokenAsync(node, port);
        new HeldGrantFile(Tokens).Update(e => { e.Add(new HeldGrant("SE7", $"127.0.0.1:{port}", token)); return true; });

        var peer = new HeldTokenFleet(Tokens, () => []).Peers().ShouldHaveSingleItem();

        peer.Endpoint.ShouldBe($"127.0.0.1:{port}");
        (await peer.SendAsync(Note(), Ct)).Ok.ShouldBeTrue();
    }

    [Fact]
    public void TheFleetHasOnePeerPerHeldNameAndOnlyThoseWithAnAddressToTry()
    {
        var pairing = PairedTestMachine.PairingWithSomebody();
        new HeldGrantFile(Tokens).Update(e =>
        {
            e.Add(new HeldGrant("SE1", "10.0.0.1:47731", pairing));
            e.Add(new HeldGrant("DE1", "", pairing));
            e.Add(new HeldGrant("LE1", "", pairing));
            e.Add(new HeldGrant("VM1", "127.0.0.1:50123", "a"));
            e.Add(new HeldGrant("VM2", "", "b"));
            e.Add(new HeldGrant(null, "127.0.0.1:50124", "c"));
            return true;
        });

        // What is announced under the name of a node held by a token is not where the token goes.
        var peers = new HeldTokenFleet(Tokens, () => [Heard("LE1", 5, IPAddress.Parse("10.0.0.3")), Heard("VM1", 5, IPAddress.Parse("10.0.0.4")), Heard("VM2", 5, IPAddress.Parse("10.0.0.5"))]).Peers();

        peers.Select(p => (p.Name, p.Endpoint)).ShouldBe([("127.0.0.1:50124", "127.0.0.1:50124"), ("LE1", "10.0.0.3:5"), ("SE1", "10.0.0.1:47731"), ("VM1", "127.0.0.1:50123")]);
    }

    [Fact]
    public void AMachineIsOfTheFleetByItsKeyAndAskedAnewEachTime()
    {
        var (one, other) = (PairedTestMachine.PairingWithSomebody(), PairedTestMachine.PairingWithSomebody());
        new HeldGrantFile(Tokens).Update(e =>
        {
            e.Add(new HeldGrant("SE1", "10.0.0.1:47731", one));
            e.Add(new HeldGrant("LE1", "10.0.0.2:47731", other));
            e.Add(new HeldGrant("VM1", "127.0.0.1:50123", "a-token"));
            return true;
        });
        PairedNode.TryRead(one, out var key).ShouldBeTrue();
        var isIn = new HashSet<LanPeerKey> { key };
        var peers = new PresenceFleet(new HeldTokenFleet(Tokens, ofFleet: isIn.Contains), new PeerPresence(TimeProvider.System, () => TimeSpan.FromHours(1))).Peers();

        // LE1 is paired one way, and VM1 is reached over SSH: both are held, and neither is in the fleet.
        peers.ShouldAllBe(p => p.HasGrant);
        peers.Where(p => p.InFleet).Select(p => p.Name).ShouldBe(["SE1"]);

        // Taken out, it is out for whoever has it at hand already.
        isIn.Clear();
        peers.ShouldAllBe(p => !p.InFleet);
        new HeldTokenFleet(Tokens).Peers().ShouldAllBe(p => !p.InFleet);
    }

    [Fact]
    public async Task APeerThatRefusesItsHeldTokenIsNamedAsHavingRefusedItAndNoOtherTokenIsTried()
    {
        var port = FreePort();
        await using var node = await NodeHarness.StartAsync(Ct, lanPort: port, machine: "SE7");
        var good = await GrantTokenAsync(node, port);
        new HeldGrantFile(Tokens).Update(e =>
        {
            e.Add(new HeldGrant("SE7", $"127.0.0.1:{port}", "not-the-token"));
            // Another node's valid token under another name must never be offered to SE7.
            e.Add(new HeldGrant("DE7", "127.0.0.1:1", good));
            return true;
        });

        var peer = new HeldTokenFleet(Tokens, () => []).Peers().Single(p => p.Name == "SE7");

        (await peer.ReposAsync(Ct)).ShouldBeNull();
        // Said by every read as what it is, so that nothing waits for the node as for one that is down.
        (await Should.ThrowAsync<NotPairedException>(() => peer.LoadAsync(Ct))).Message.ShouldBe("SE7 no longer lets this machine in: pair the two again");
        await Should.ThrowAsync<NotPairedException>(async () => await peer.JobsAsync(Ct).GetAsyncEnumerator(Ct).MoveNextAsync());
        await Should.ThrowAsync<NotPairedException>(async () => await peer.PullRequestsAsync(Ct).GetAsyncEnumerator(Ct).MoveNextAsync());
        var refused = await peer.SendAsync(Note(), Ct);
        refused.Ok.ShouldBeFalse();
        refused.Error.ShouldBe("SE7 no longer lets this machine in: pair the two again");
        var (_, facts) = await FlightCommander.ReadPeerAsync(peer, null, DateTimeOffset.UtcNow, Ct);
        FleetChoice.Reason(facts, null).ShouldBe("SE7 no longer lets this machine in: pair the two again");
        FleetChoice.Judge([facts], null).Single().Said.ShouldBe("SE7 no longer lets this machine in: pair the two again");
    }

    private static CommandRequest Create() => new() { Verb = Verbs.CreateFlight, Target = "SharpAstro/alpha", Who = "tests", RequestId = "r@SE7" };

    /// <summary>
    /// A write sent to a port nobody listens on (pilot #2067) is a connection never made: the peer cannot have taken it, so a route calls it
    /// unreachable and tries the next node. A change to the client that let a refused connection through as a late answer would say "took it and
    /// has not answered" of a peer that never saw the command.
    /// </summary>
    [Fact]
    public async Task AWriteToAClosedPortIsNeverDelivered()
    {
        var closed = FreePort();
        new HeldGrantFile(Tokens).Update(e => { e.Add(new HeldGrant("SE7", $"127.0.0.1:{closed}", "held")); return true; });
        var peer = new HeldTokenFleet(Tokens, () => []).Peers().ShouldHaveSingleItem();

        var thrown = await ThrownByAsync(peer.SendAsync(Create(), Ct));

        var never = thrown.ShouldBeOfType<PeerNeverDeliveredException>();
        never.Peer.ShouldBe("SE7");
        PeerCommands.IsNeverDelivered(never).ShouldBeTrue();
    }

    /// <summary>
    /// The other side of it: a peer that took the request and dropped the connection without an answer was connected, so it may have done the
    /// write. It is never said as a connection never made (which would send the create on to the next node, a second flight there).
    /// </summary>
    [Fact]
    public async Task AWriteWhoseConnectionDropsAfterTheRequestIsNotNeverDelivered()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var drop = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(Ct);
            // No second connection is taken: one would be refused, not left waiting out the write budget.
            listener.Stop();
            using var reader = new StreamReader(client.GetStream());
            while (await reader.ReadLineAsync(Ct) is { Length: > 0 })
            {
                // The request's lines up to the blank one; each read awaits the socket, bounded by the test's token. Then the connection closes unanswered.
            }
        }, Ct);
        new HeldGrantFile(Tokens).Update(e => { e.Add(new HeldGrant("SE7", $"127.0.0.1:{port}", "held")); return true; });
        var peer = new HeldTokenFleet(Tokens, () => []).Peers().ShouldHaveSingleItem();

        var thrown = await ThrownByAsync(peer.SendAsync(Create(), Ct));
        await drop.WaitAsync(TimeSpan.FromSeconds(5), Ct);

        thrown.ShouldNotBeOfType<PeerNeverDeliveredException>();
        PeerCommands.IsNeverDelivered(thrown).ShouldBeFalse($"{thrown.GetType().Name}: {thrown.Message}");
    }

    private static async Task<Exception> ThrownByAsync(Task send)
    {
        try
        {
            await send;
        }
        catch (Exception ex)
        {
            return ex;
        }
        throw new InvalidOperationException("the send was expected to fail and it answered");
    }

    /// <summary>
    /// The repo GitHub read route end to end (#1503): a granted peer's whole read of a repo crosses the wire through PilotJsonContext and comes
    /// back as the node kept it; a refused held token and an older node's 404 (it has no such route) read as none, so the asker reads the repo itself.
    /// </summary>
    [Fact]
    public async Task ARepoGitHubReadCrossesTheWireAndARefusalOrAnOlderNodesNotFoundReadAsNone()
    {
        var root = Path.Combine(_folder, "repos");
        using var repos = new SeededRepos(root);
        repos.Seed("alpha", remoteUrl: "https://github.com/SharpAstro/alpha.git", files: new Dictionary<string, string> { [RepoCatalog.MarkerFile] = "# PILOT.md\n" });
        var port = FreePort();
        await using var node = await NodeHarness.StartAsync(Ct, lanPort: port, machine: "SE7", repoRoots: [root], git: repos.Git);
        node.GitHub.AddIssue(Path.Combine(root, "alpha"), "Open one", null);
        var watch = node.App.Services.GetRequiredService<RepoWatch>();
        await watch.RefreshAsync(Ct, strict: true);
        var kept = watch.RawReadsOf(["SharpAstro/alpha"]).ShouldHaveSingleItem();
        var token = await GrantTokenAsync(node, port);
        new HeldGrantFile(Tokens).Update(e =>
        {
            e.Add(new HeldGrant("SE7", $"127.0.0.1:{port}", token));
            e.Add(new HeldGrant("DE7", $"127.0.0.1:{port}", "not-the-token"));
            return true;
        });
        var peers = new HeldTokenFleet(Tokens, () => []).Peers();

        var read = (await peers.Single(p => p.Name == "SE7").RepoGitHubReadsAsync(["SharpAstro/alpha", "SharpAstro/nowhere"], Ct)).ShouldNotBeNull().ShouldHaveSingleItem();
        (read.Repo, read.Machine, read.ReadAt, read.PrioritiesReadAt, read.IssuesOff).ShouldBe((kept.Repo, kept.Machine, kept.ReadAt, kept.PrioritiesReadAt, false));
        read.Issues.Select(i => i.Title).ShouldBe(["Open one"]);

        (await peers.Single(p => p.Name == "DE7").RepoGitHubReadsAsync(["SharpAstro/alpha"], Ct)).ShouldBeNull("a refused token reads as none");

        // An older node: every route it lacks is a 404 with no body.
        await AnsweredWithAsync("OL7", "404 Not Found", "an older node's 404 reads as none");
        // A node that knows the token but forbids the read (a 403) reads as none too, as Fleet's mapping of 401, 403 and 404 says.
        await AnsweredWithAsync("FB7", "403 Forbidden", "a 403 reads as none");
    }

    /// <summary>
    /// Holds <paramref name="machine"/> at a loopback listener that answers its one request with <paramref name="status"/> and no body,
    /// and asks it for a repo GitHub read through the held-token fleet: none, with <paramref name="why"/> said if not.
    /// </summary>
    private async Task AnsweredWithAsync(string machine, string status, string why)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var answer = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(Ct);
            using var stream = client.GetStream();
            using var reader = new StreamReader(stream);
            while (await reader.ReadLineAsync(Ct) is { Length: > 0 })
            {
                // The request's lines up to the blank one; each read awaits the socket, bounded by the test's token.
            }
            await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), Ct);
        }, Ct);
        new HeldGrantFile(Tokens).Update(e => { e.Add(new HeldGrant(machine, $"127.0.0.1:{port}", "held")); return true; });
        var peer = new HeldTokenFleet(Tokens, () => []).Peers().Single(p => p.Name == machine);

        (await peer.RepoGitHubReadsAsync(["SharpAstro/alpha"], Ct)).ShouldBeNull(why);
        await answer.WaitAsync(TimeSpan.FromSeconds(5), Ct);
    }
}
