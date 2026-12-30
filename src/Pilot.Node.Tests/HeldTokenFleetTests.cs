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
/// The node's fleet takes its peers from the pairings held by machine name: one peer per name, reached at its last address or, when it has moved, where it is
/// announced now (<see cref="WhereaboutsTests"/> has the rules of that), and a peer that lets this machine in no more says so by name. Nodes on temporary loopback ports stand in
/// for the machines.
/// </summary>
public sealed class HeldTokenFleetTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly PairedTestMachine _machine = new();

    private string HeldFile => _machine.Held;

    public void Dispose() => _machine.Dispose();

    private void Hold(string name, string address, string pairing) => new HeldGrantFile(HeldFile).Update(e => { e.Add(new HeldGrant(name, address, pairing)); return true; });

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static LanPeer Heard(string prefix, int port, IPAddress? at = null) =>
        new("p-" + prefix, NodeWire.LanService, $"{prefix} HOST", new IPEndPoint(at ?? IPAddress.Loopback, port), "n-" + prefix, "HOST", 1,
            new Dictionary<string, string> { ["machine"] = prefix }, DateTimeOffset.UnixEpoch);

    private static CommandRequest Note() => new() { Verb = Verbs.Note, Target = Verbs.NodeTarget, Args = ["hi"], Who = "tests" };

    // What was kept of a silent peer is dropped only when no grant names it (#2211), so one not yet announced is still a peer of the fleet.
    [Fact]
    public void APeerWithNowhereToLookIsStillNamed()
    {
        Hold("SE7", "", PairedTestMachine.PairingWithSomebody());
        var fleet = new HeldTokenFleet(HeldFile, () => []);

        fleet.Peers().ShouldBeEmpty();
        fleet.Names().ShouldNotBeNull().ShouldBe(["SE7"]);
    }

    // #2211: a file that cannot be opened says nothing of who is in the fleet, so nothing kept of a silent peer is dropped on it.
    [Fact]
    public void AGrantFileThatCannotBeOpenedNamesNobodyKnownRatherThanNobody()
    {
        Hold("SE7", "", PairedTestMachine.PairingWithSomebody());
        var fleet = new HeldTokenFleet(HeldFile, () => []);

        using (new FileStream(HeldFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            fleet.Names().ShouldBeNull();
        }
    }

    [Fact]
    public async Task APeerWhoseHintIsStaleButWhichIsHeardAtANewAddressIsReachedThereByItsPairing()
    {
        var (stale, now) = (FreePort(), FreePort());
        await using var node = await NodeHarness.StartAsync(Ct, lanPort: now, machine: "SE7");
        Hold("SE7", $"127.0.0.1:{stale}", await _machine.PairWithAsync(node, "TE2"));

        var peer = new HeldTokenFleet(HeldFile, () => [Heard("SE7", now)]).Peers().ShouldHaveSingleItem();

        (peer.Name, peer.Endpoint).ShouldBe(("SE7", $"127.0.0.1:{stale}"));
        (await peer.NodeAsync(Ct)).MachinePrefix.ShouldBe("SE7");
        peer.Endpoint.ShouldBe($"127.0.0.1:{now}");
        // The judgement a route or a move makes of it: reached, and granted.
        var (_, facts) = await FlightCommander.ReadPeerAsync(peer, null, DateTimeOffset.UtcNow, Ct);
        (facts.Name, facts.Reached, facts.Granted).ShouldBe(("SE7", true, true));
        (await peer.SendAsync(Note(), Ct)).Ok.ShouldBeTrue();
        // The address it answered at is its hint now.
        new HeldGrantFile(HeldFile).Read().ShouldHaveSingleItem().Address.ShouldBe($"127.0.0.1:{now}");
    }

    [Fact]
    public async Task APeerNotHeardIsReachedAtItsLastAddress()
    {
        var port = FreePort();
        await using var node = await NodeHarness.StartAsync(Ct, lanPort: port, machine: "SE7");
        Hold("SE7", $"127.0.0.1:{port}", await _machine.PairWithAsync(node, "TE2"));

        var peer = new HeldTokenFleet(HeldFile, () => []).Peers().ShouldHaveSingleItem();

        peer.Endpoint.ShouldBe($"127.0.0.1:{port}");
        (await peer.SendAsync(Note(), Ct)).Ok.ShouldBeTrue();
    }

    [Fact]
    public void TheFleetHasOnePeerPerHeldNameAndOnlyThoseWithAnAddressToTry()
    {
        var pairing = PairedTestMachine.PairingWithSomebody();
        Hold("SE1", "10.0.0.1:47731", pairing);
        Hold("DE1", "", pairing);
        Hold("LE1", "", pairing);
        Hold("VM1", "127.0.0.1:50123", "what an older pilot held");

        var peers = new HeldTokenFleet(HeldFile, () => [Heard("LE1", 5, IPAddress.Parse("10.0.0.3")), Heard("VM1", 5, IPAddress.Parse("10.0.0.4"))]).Peers();

        peers.Select(p => (p.Name, p.Endpoint)).ShouldBe([("LE1", "10.0.0.3:5"), ("SE1", "10.0.0.1:47731")]);
    }

    [Fact]
    public void AMachineIsOfTheFleetByItsKeyAndAskedAnewEachTime()
    {
        var (one, other) = (PairedTestMachine.PairingWithSomebody(), PairedTestMachine.PairingWithSomebody());
        new HeldGrantFile(HeldFile).Update(e =>
        {
            e.Add(new HeldGrant("SE1", "10.0.0.1:47731", one));
            e.Add(new HeldGrant("LE1", "10.0.0.2:47731", other));
            e.Add(new HeldGrant("VM1", "127.0.0.1:50123", PairedTestMachine.PairingWithSomebody()));
            return true;
        });
        PairedNode.TryRead(one, out var key).ShouldBeTrue();
        var isIn = new HashSet<LanPeerKey> { key };
        var peers = new PresenceFleet(new HeldTokenFleet(HeldFile, ofFleet: isIn.Contains), new PeerPresence(TimeProvider.System, () => TimeSpan.FromHours(1))).Peers();

        // LE1 is paired one way, and VM1 is reached over SSH: both are held, and neither is in the fleet.
        peers.ShouldAllBe(p => p.HasGrant);
        peers.Where(p => p.InFleet).Select(p => p.Name).ShouldBe(["SE1"]);

        // Taken out, it is out for whoever has it at hand already.
        isIn.Clear();
        peers.ShouldAllBe(p => !p.InFleet);
        new HeldTokenFleet(HeldFile).Peers().ShouldAllBe(p => !p.InFleet);
    }

    [Fact]
    public async Task APeerThatLetsThisMachineInNoMoreIsNamedInEveryReadOfIt()
    {
        var port = FreePort();
        await using var node = await NodeHarness.StartAsync(Ct, lanPort: port, machine: "SE7");
        Hold("SE7", $"127.0.0.1:{port}", await _machine.PairWithAsync(node, "TE2"));
        await TakeBackAsync(node);

        var peer = new HeldTokenFleet(HeldFile, () => []).Peers().ShouldHaveSingleItem();

        (await peer.ReposAsync(Ct)).ShouldBeNull();
        // Said by every read as what it is, so that nothing waits for the node as for one that is down.
        (await Should.ThrowAsync<NotPairedException>(() => peer.LoadAsync(Ct))).Message.ShouldBe("SE7 no longer lets this machine in: pair the two again");
        await Should.ThrowAsync<NotPairedException>(async () => await peer.JobsAsync(after: null, Ct).GetAsyncEnumerator(Ct).MoveNextAsync());
        await Should.ThrowAsync<NotPairedException>(async () => await peer.PullRequestsAsync(Ct).GetAsyncEnumerator(Ct).MoveNextAsync());
        var refused = await peer.SendAsync(Note(), Ct);
        refused.Ok.ShouldBeFalse();
        refused.Error.ShouldBe("SE7 no longer lets this machine in: pair the two again");
        var (_, facts) = await FlightCommander.ReadPeerAsync(peer, null, DateTimeOffset.UtcNow, Ct);
        FleetChoice.Reason(facts, null).ShouldBe("SE7 no longer lets this machine in: pair the two again");
        FleetChoice.Judge([facts], null).Single().Said.ShouldBe("SE7 no longer lets this machine in: pair the two again");
    }

    private static JobRow Job(string id) => new()
    {
        Id = id, Command = "dotnet test", Cwd = "/w", Kind = JobKind.Run, State = JobState.Running, LogPath = "", Timeout = TimeSpan.FromMinutes(5),
        QueuedAt = DateTimeOffset.UnixEpoch, StartedAt = DateTimeOffset.UnixEpoch,
    };

    /// <summary>The place the node's job stream is at, read off a stream that is then closed.</summary>
    private static async Task<PeerStreamPoint> PlaceAsync(IFleetPeer peer)
    {
        await using var rows = peer.JobsAsync(after: null, Ct).GetAsyncEnumerator(Ct);
        (await rows.MoveNextAsync()).ShouldBeTrue();
        rows.Current.Snapshot.ShouldBeTrue();
        return rows.Current.At.ShouldNotBeNull();
    }

    /// <summary>The first rows that say something of a job after <paramref name="after"/>.</summary>
    private static async Task<PeerJobRows> RowsAfterAsync(IFleetPeer peer, PeerStreamPoint after)
    {
        // A quiet stream goes on saying it is there, so a change that never comes ends the wait here.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        await using var rows = peer.JobsAsync(after, deadline.Token).GetAsyncEnumerator(deadline.Token);
        while (await rows.MoveNextAsync())
        {
            if (rows.Current.Snapshot || rows.Current.Rows.Length > 0)
            {
                return rows.Current;
            }
        }
        throw new InvalidOperationException("the node closed its stream");
    }

    // #2265: a reopen with the last place gets what changed since, not the whole snapshot again.
    [Fact]
    public async Task AJobStreamOpenedAfterAPlaceGivesOnlyWhatChangedSince()
    {
        var port = FreePort();
        await using var node = await NodeHarness.StartAsync(Ct, lanPort: port, machine: "SE7");
        Hold("SE7", $"127.0.0.1:{port}", await _machine.PairWithAsync(node, "TE2"));
        var peer = new HeldTokenFleet(HeldFile, () => []).Peers().ShouldHaveSingleItem();
        node.State.PutJob(Job("j1"));
        var place = await PlaceAsync(peer);

        node.State.PutJob(Job("j2"));
        var since = await RowsAfterAsync(peer, place);

        since.Snapshot.ShouldBeFalse();
        since.Rows.ShouldHaveSingleItem().Id.ShouldBe("j2");
    }

    [Fact]
    public async Task AJobStreamOpenedAfterAPlaceTheNodeNoLongerHoldsGivesASnapshot()
    {
        var port = FreePort();
        await using var node = await NodeHarness.StartAsync(Ct, retainedDeltas: 3, lanPort: port, machine: "SE7");
        Hold("SE7", $"127.0.0.1:{port}", await _machine.PairWithAsync(node, "TE2"));
        var peer = new HeldTokenFleet(HeldFile, () => []).Peers().ShouldHaveSingleItem();
        node.State.PutJob(Job("j1"));
        var place = await PlaceAsync(peer);

        foreach (var id in new[] { "j2", "j3", "j4", "j5", "j6" })
        {
            node.State.PutJob(Job(id));
        }
        var since = await RowsAfterAsync(peer, place);

        since.Snapshot.ShouldBeTrue();
        since.Rows.Select(j => j.Id).Order().ShouldBe(["j1", "j2", "j3", "j4", "j5", "j6"]);
    }

    /// <summary>Takes back what the one machine was let in by that <paramref name="node"/> knows.</summary>
    private static async Task TakeBackAsync(NodeHarness node)
    {
        var grant = (await node.Client.GrantsAsync(Ct)).Response.ShouldNotBeNull().ShouldHaveSingleItem();
        (await node.Client.SendAsync(new CommandRequest { Verb = Verbs.RevokeGrant, Target = Verbs.NodeTarget, Args = [grant.Id], Who = "gui" }, Ct)).Success.ShouldBeTrue();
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
        await _machine.Keys.ReadOrMakeAsync(Ct);
        Hold("SE7", $"127.0.0.1:{FreePort()}", PairedTestMachine.PairingWithSomebody());
        var peer = new HeldTokenFleet(HeldFile, () => []).Peers().ShouldHaveSingleItem();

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
        // The connection closes unanswered once the request is there.
        var (peer, drop) = await OnceAsync("SE7", (_, _) => Task.CompletedTask);

        var thrown = await ThrownByAsync(peer.SendAsync(Create(), Ct));
        await drop.WaitAsync(TimeSpan.FromSeconds(5), Ct);

        thrown.ShouldNotBeOfType<PeerNeverDeliveredException>();
        PeerCommands.IsNeverDelivered(thrown).ShouldBeFalse($"{thrown.GetType().Name}: {thrown.Message}");
    }

    /// <summary>
    /// A peer called <paramref name="machine"/>, held here as one that this machine is paired with, which proves its key, reads one request and has <paramref name="answer"/> say something to it before the
    /// connection closes. The task ends with that.
    /// </summary>
    private async Task<(IFleetPeer Peer, Task Done)> OnceAsync(string machine, Func<Stream, CancellationToken, Task> answer)
    {
        await _machine.Keys.ReadOrMakeAsync(Ct);
        var key = LanDeviceKey.Create();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        Hold(machine, listener.LocalEndpoint.ToString().ShouldNotBeNull(), PairedNode.Held(key.Public, DateTimeOffset.UnixEpoch));
        var done = Task.Run(async () =>
        {
            using var own = key;
            using var client = await listener.AcceptTcpClientAsync(Ct);
            // No second connection is taken: one would be refused, not left waiting out the budget.
            listener.Dispose();
            await using var stream = (await SealedConnection.AnswerAsync(client.GetStream(), client.GetStream(), own, Ct)).ShouldNotBeNull();
            using var reader = new StreamReader(stream);
            while (await reader.ReadLineAsync(Ct) is { Length: > 0 })
            {
                // The request's lines up to the blank one; each read awaits the socket, bounded by the test's token.
            }
            await answer(stream, Ct);
        }, Ct);
        return (new HeldTokenFleet(HeldFile, () => []).Peers().Single(p => p.Name == machine), done);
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
    /// back as the node kept it; a refusal and an older node's 404 (it has no such route) read as none, so the asker reads the repo itself.
    /// </summary>
    [Fact]
    public async Task ARepoGitHubReadCrossesTheWireAndARefusalOrAnOlderNodesNotFoundReadAsNone()
    {
        var root = Path.Combine(_machine.Folder, "repos");
        using var repos = new SeededRepos(root);
        repos.Seed("alpha", remoteUrl: "https://github.com/SharpAstro/alpha.git", files: new Dictionary<string, string> { [RepoCatalog.MarkerFile] = "# PILOT.md\n" });
        var port = FreePort();
        await using var node = await NodeHarness.StartAsync(Ct, lanPort: port, machine: "SE7", repoRoots: [root], git: repos.Git);
        node.GitHub.AddIssue(Path.Combine(root, "alpha"), "Open one", null);
        var watch = node.App.Services.GetRequiredService<RepoWatch>();
        await watch.RefreshAsync(Ct, strict: true);
        var kept = watch.RawReadsOf(["SharpAstro/alpha"]).ShouldHaveSingleItem();
        Hold("SE7", $"127.0.0.1:{port}", await _machine.PairWithAsync(node, "TE2"));
        var peer = new HeldTokenFleet(HeldFile, () => []).Peers().ShouldHaveSingleItem();

        var read = (await peer.RepoGitHubReadsAsync(["SharpAstro/alpha", "SharpAstro/nowhere"], Ct)).ShouldNotBeNull().ShouldHaveSingleItem();
        (read.Repo, read.Machine, read.ReadAt, read.PrioritiesReadAt, read.IssuesOff).ShouldBe((kept.Repo, kept.Machine, kept.ReadAt, kept.PrioritiesReadAt, false));
        read.Issues.Select(i => i.Title).ShouldBe(["Open one"]);

        await TakeBackAsync(node);
        (await peer.RepoGitHubReadsAsync(["SharpAstro/alpha"], Ct)).ShouldBeNull("a refusal reads as none");

        // An older node: every route it lacks is a 404 with no body.
        await AnsweredWithAsync("OL7", "404 Not Found", "an older node's 404 reads as none");
        // A node that lets this machine in but forbids the read (a 403) reads as none too, as Fleet's mapping of 401, 403 and 404 says.
        await AnsweredWithAsync("FB7", "403 Forbidden", "a 403 reads as none");
    }

    /// <summary>
    /// Holds <paramref name="machine"/> as a node that answers its one request with <paramref name="status"/> and no body,
    /// and asks it for a repo GitHub read through the held fleet: none, with <paramref name="why"/> said if not.
    /// </summary>
    private async Task AnsweredWithAsync(string machine, string status, string why)
    {
        var (peer, answer) = await OnceAsync(machine, (stream, ct) =>
            stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), ct).AsTask());

        (await peer.RepoGitHubReadsAsync(["SharpAstro/alpha"], Ct)).ShouldBeNull(why);
        await answer.WaitAsync(TimeSpan.FromSeconds(5), Ct);
    }
}
