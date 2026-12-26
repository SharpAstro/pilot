using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using LAN.Lib;
using Pilot.Commands;
using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// What a machine on the network learns of a node that it is not paired with: which node it is and how the two are paired, and nothing of what goes on there. The nodes are on the network as
/// people run them; a client on loopback stands in for another machine, as in <see cref="LanTests"/>.
/// </summary>
[Collection(ClientGrantsCollection.Name)]
public sealed partial class UnpairedTests : IDisposable
{
    private const string PairFirst = "another machine needs a grant to see this node and to command it: pilot connect <host:port> asks this node's person for one";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly PairedTestMachine _laptop = new();

    public UnpairedTests() => HeldGrants.ForgetNames();

    public void Dispose()
    {
        PilotCommand.PeerDiscoveryOverride = null;
        Environment.SetEnvironmentVariable("PILOT_CLIENT_GRANTS", null);
        Environment.SetEnvironmentVariable(SshNodeFile.EnvironmentVariable, null);
        HeldGrants.ForgetNames();
        _laptop.Dispose();
    }

    private static Task<NodeHarness> StartAsync(string machine = "SE1") => NodeHarness.StartAsync(Ct, lanPort: PairedTestMachine.FreePort(), machine: machine, onTheNetwork: true);

    private static string At(NodeHarness node) => $"127.0.0.1:{node.Options.LanPort}";

    private static NodeClient Connect(NodeHarness node, PairedTestMachine from, string held) => NodeClient.Remote(At(node), held, node.Options.Machine, from.Keys);

    private static CommandRequest Note(string text) => new() { Verb = Verbs.Note, Target = Verbs.NodeTarget, Args = [text], Who = "tests" };

    private static async Task RevokeAsync(NodeHarness node, string name)
    {
        var grant = (await node.Client.GrantsAsync(Ct)).Response.ShouldNotBeNull().Single(g => g.Name == name);
        (await node.Client.SendAsync(new CommandRequest { Verb = Verbs.RevokeGrant, Target = Verbs.NodeTarget, Args = [grant.Id], Who = "gui" }, Ct)).Success.ShouldBeTrue();
    }

    /// <summary>The text of the next note <paramref name="events"/> brings.</summary>
    private static async Task<string> NextNoteAsync(NodeEventStream events)
    {
        while (await events.ReadAsync(Ct) is { } told)
        {
            if (told is NoteAddedEvent note)
            {
                return note.Note.Text;
            }
        }
        throw new InvalidOperationException("the stream ended and brought no note");
    }

    [Fact]
    public async Task ItIsToldWhichNodeItIsAndHowToPairWithItAndNothingElse()
    {
        await using var node = await StartAsync();
        using var http = new HttpClient();

        using var said = JsonDocument.Parse(await http.GetStringAsync($"http://{At(node)}{NodeWire.NodeRoute}", Ct));

        // Everything in the answer that has a value: what the node says to whom it lets in is not in it, whatever is added to that later.
        var told = said.RootElement.GetProperty("response").EnumerateObject()
            .Where(p => p.Value.ValueKind is not (JsonValueKind.Null or JsonValueKind.False) && p.Value.ToString() is not ("" or "0" or "0001-01-01T00:00:00+00:00"))
            .ToDictionary(p => p.Name, p => p.Value.ToString());
        told.OrderBy(t => t.Key, StringComparer.Ordinal).Select(t => (t.Key, t.Value)).ShouldBe(
        [
            ("canPair", "True"), ("lanPort", $"{node.Options.LanPort}"), ("machineName", Environment.MachineName), ("machinePrefix", "SE1"), ("unpaired", "True"),
            ("wireVersion", $"{NodeWire.Version}"),
        ]);
        // Paired, it is told the rest.
        using var paired = Connect(node, _laptop, await _laptop.PairWithAsync(node, "LE2"));
        var all = await paired.GetNodeAsync(Ct);
        (all.Unpaired, all.DataFolder, all.ProcessId).ShouldBe((null, node.Options.DataFolder, Environment.ProcessId));
    }

    [GeneratedRegex(@"\{\w+\}")]
    private static partial Regex Named();

    /// <summary>One path in the ways it can be written: as it is, with a slash at its end, in capitals, and with a letter of its last word as that letter's code.</summary>
    private static string[] Spellings(string path)
    {
        var last = path.LastIndexOf('/') + 1;
        return [path, path + "/", path.ToUpperInvariant(), $"{path[..last]}%{(int)path[last]:X2}{path[(last + 1)..]}"];
    }

    /// <summary>What talks encrypted to the node with the key <paramref name="node"/>, as a machine that has a key of its own can, whoever it is.</summary>
    private static SocketsHttpHandler WithAKey(LanDeviceKey own, LanPeerKey node) => new()
    {
        ConnectCallback = async (context, cancellationToken) =>
        {
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            await socket.ConnectAsync(context.DnsEndPoint, cancellationToken);
            return await SealedConnection.AskAsync(new NetworkStream(socket, ownsSocket: true), own, node, "SE1", cancellationToken);
        },
    };

    /// <summary>
    /// Every route the node has is asked for, so one that is added is closed until somebody opens it. A key that the node does not know opens one more, the one the machines of a fleet talk over, which tells
    /// such a machine only that the two are not paired.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlyWhatAPairingNeedsIsOpenToItHoweverItIsWritten(bool withAKey)
    {
        await using var node = await StartAsync();
        using var own = LanDeviceKey.Create();
        PairedNode.TryRead(await _laptop.PairWithAsync(node, "LE2"), out var key).ShouldBeTrue();
        using var http = new HttpClient(withAKey ? WithAKey(own, key.ShouldNotBeNull()) : new SocketsHttpHandler());
        var routes = OpenRoutesTests.RoutesOf(node);
        routes.Count.ShouldBeGreaterThan(30);
        var (open, uneven) = (new List<string>(), new List<string>());

        foreach (var (method, path) in routes)
        {
            var answers = new List<HttpStatusCode>();
            foreach (var written in Spellings(Named().Replace(path, "1")))
            {
                // As it is written: Uri would put a letter for its code.
                using var asking = new HttpRequestMessage(new HttpMethod(method), new Uri($"http://{At(node)}{written}", new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization = true }));
                using var answer = await http.SendAsync(asking, Ct);
                answers.Add(answer.StatusCode);
            }
            if (answers.Distinct().Count() > 1)
            {
                uneven.Add($"{method} {path}: {string.Join(", ", answers)}");
            }
            if (answers.Any(a => a != HttpStatusCode.Forbidden))
            {
                open.Add($"{method} {path}");
            }
        }

        uneven.ShouldBeEmpty();
        open.Order(StringComparer.Ordinal).ShouldBe([.. OpenRoutesTests.Anybody, .. withAKey ? OpenRoutesTests.Proven : []], ignoreOrder: true);
    }

    /// <summary>A connection that has said what the test gives it and says no more, and what the node answers until it closes it.</summary>
    private static async Task<(TcpClient Connection, Task<string> Answer)> SayAsync(NodeHarness node, string said)
    {
        var connection = new TcpClient();
        await connection.ConnectAsync(IPAddress.Loopback, node.Options.LanPort, Ct);
        var stream = connection.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(said), Ct);
        return (connection, HearAsync(stream));
    }

    private static async Task<string> HearAsync(Stream stream)
    {
        var heard = new MemoryStream();
        try
        {
            await stream.CopyToAsync(heard, Ct);
        }
        catch (IOException)
        {
            // Closed with some of what was sent not read: a reset.
        }
        return Encoding.UTF8.GetString(heard.ToArray());
    }

    /// <summary>One answer of the node's, to its end: they come in pieces, the last of which is empty.</summary>
    private static async Task<string> AnswerAsync(Stream stream)
    {
        var (heard, buffer) = (new StringBuilder(), new byte[4096]);
        while (!heard.ToString().EndsWith("\r\n0\r\n\r\n", StringComparison.Ordinal))
        {
            var read = await stream.ReadAsync(buffer, Ct);
            read.ShouldBeGreaterThan(0, $"the connection ended after: {heard}");
            heard.Append(Encoding.ASCII.GetString(buffer, 0, read));
        }
        return heard.ToString();
    }

    public enum Asker
    {
        WithoutAKey,
        WithAKeyNobodyKnows,
        Paired,
        ThisMachine,
    }

    /// <summary>
    /// A refusal goes out before anybody has looked at the body. After a short one the connection goes on, and the next request over it is answered. A long one is not read on, and the connection ends. For this
    /// machine and for one that is let in it goes on all the same, so they get to read why they are refused, however much they are still sending.
    /// </summary>
    [Theory]
    // With a slash, as the test's node reads what comes to the route without one before its gate does.
    [InlineData(NodeWire.CommandsRoute + "/", Asker.WithoutAKey, false, 10_000, 403, false)]
    [InlineData(NodeWire.CommandsRoute + "/", Asker.WithoutAKey, true, 10_000, 403, false)]
    [InlineData(NodeWire.CommandsRoute + "/", Asker.WithoutAKey, false, 1_000, 403, true)]
    [InlineData(NodeWire.CommandsRoute + "/", Asker.WithoutAKey, true, 1_000, 403, true)]
    [InlineData(NodeWire.HooksRoute, Asker.WithAKeyNobodyKnows, false, 10_000, 403, false)]
    [InlineData(NodeWire.FleetRoute, Asker.WithAKeyNobodyKnows, false, 10_000, 409, false)]
    [InlineData(NodeWire.PairBackRoute, Asker.WithAKeyNobodyKnows, false, 10_000, 413, false)]
    [InlineData(NodeWire.AttachmentsRoute + "?ext=txt", Asker.Paired, false, 10_000, 400, true)]
    [InlineData(NodeWire.AttachmentsRoute + "?ext=txt", Asker.ThisMachine, false, 10_000, 400, true)]
    public async Task AfterARefusalALongBodyIsReadOnOnlyFromWhoIsLetIn(string route, Asker asker, bool inPieces, int bytes, int status, bool goesOn)
    {
        await using var node = await StartAsync();
        using var unknown = LanDeviceKey.Create();
        PairedNode.TryRead(await _laptop.PairWithAsync(node, "LE2"), out var key).ShouldBeTrue();
        var here = asker is Asker.ThisMachine;
        using var socket = here ? new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified) : new Socket(SocketType.Stream, ProtocolType.Tcp);
        await socket.ConnectAsync(here ? new UnixDomainSocketEndPoint(node.SocketPath) : new IPEndPoint(IPAddress.Loopback, node.Options.LanPort), Ct);
        await using var plain = new NetworkStream(socket);
        await using Stream stream = asker switch
        {
            Asker.WithAKeyNobodyKnows => await SealedConnection.AskAsync(plain, unknown, key.ShouldNotBeNull(), "SE1", Ct),
            Asker.Paired => await SealedConnection.AskAsync(plain, await _laptop.Keys.ReadOrMakeAsync(Ct), key.ShouldNotBeNull(), "SE1", Ct),
            _ => plain,
        };
        var (said, body) = inPieces ? ("Transfer-Encoding: chunked", $"{bytes:x}\r\n{new string('a', bytes)}\r\n0\r\n\r\n") : ($"Content-Length: {bytes}", new string('a', bytes));

        // Where the connection is to end, the body is sent once the answer is there, which could go with it otherwise.
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"POST {route} HTTP/1.1\r\nHost: x\r\n{said}\r\n\r\n{(goesOn ? body : "")}"), Ct);
        (await AnswerAsync(stream).WaitAsync(TimeSpan.FromSeconds(20), Ct)).ShouldStartWith($"HTTP/1.1 {status} ");
        try
        {
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"{(goesOn ? "" : body)}GET {NodeWire.NodeRoute} HTTP/1.1\r\nHost: x\r\nConnection: close\r\n\r\n"), Ct);
        }
        catch (IOException)
        {
            // It has ended.
        }

        var next = await HearAsync(stream).WaitAsync(TimeSpan.FromSeconds(20), Ct);
        (next.Length > 0 ? next[..13] : next).ShouldBe(goesOn ? "HTTP/1.1 200 " : "");
        OpenRoutesTests.LogOf(node).ShouldNotContain("An unhandled exception was thrown by the application");
    }

    /// <summary>Whether a body says how long it is or comes in pieces, whoever sends it is told at once and has nothing kept here: it is refused before the rest of it is sent, which here never is.</summary>
    [Theory]
    [InlineData(NodeWire.GrantsRoute, "Content-Length: 29000000\r\n\r\n{\"label\":\"")]
    [InlineData(NodeWire.GrantsRoute + "/1/key", "Content-Length: 4097\r\n\r\n{\"key\":\"")]
    [InlineData(NodeWire.GrantsRoute, "Transfer-Encoding: chunked\r\n\r\nffff\r\n{\"label\":\"*")]
    [InlineData(NodeWire.GrantsRoute + "/1/key", "Transfer-Encoding: chunked\r\n\r\nffff\r\n{\"key\":\"*")]
    public async Task WhatItSendsIsShortOrRefusedBeforeItHasArrived(string route, string sent)
    {
        await using var node = await StartAsync();

        var (connection, answer) = await SayAsync(node, $"POST {route} HTTP/1.1\r\nHost: x\r\n{sent.Replace("*", new string('a', 4096), StringComparison.Ordinal)}");

        using (connection)
        {
            var said = await answer.WaitAsync(TimeSpan.FromSeconds(20), Ct);
            said.ShouldStartWith("HTTP/1.1 413 ");
            said.ShouldContain("The body is too long: this route reads 4096 bytes at most");
        }
        node.State.Cards().ShouldBeEmpty();
        // What anybody can do as often as they like is no line in the log.
        OpenRoutesTests.LogOf(node).ShouldNotContain("An unhandled exception was thrown by the application");
        // The next one asks as if it had not been there.
        await _laptop.AskAsync(node, "LE2");
    }

    [Fact]
    public async Task WhatGoesOnThereIsRefusedToItWithTheWayToPair()
    {
        await using var node = await StartAsync();
        using var http = new HttpClient { BaseAddress = new Uri($"http://{At(node)}") };

        foreach (var route in new[] { NodeWire.SessionsRoute, NodeWire.EventsRoute, NodeWire.ReposRoute, NodeWire.ChatRoute, NodeWire.TranscriptRoute("s1"), $"{NodeWire.JobsRoute}/j1/log" })
        {
            using var answer = await http.GetAsync(route, Ct);
            answer.StatusCode.ShouldBe(HttpStatusCode.Forbidden, route);
            var refusal = JsonSerializer.Deserialize(await answer.Content.ReadAsStringAsync(Ct), PilotJsonContext.Default.ResponseEnvelopeCommandResult).ShouldNotBeNull();
            (refusal.Error, refusal.Response).ShouldBe((PairFirst, null), route);
        }
        // And in the words of the program that asked.
        using var stranger = NodeClient.Remote(At(node));
        (await Should.ThrowAsync<NotPairedException>(() => stranger.GetSessionsAsync(Ct))).Message.ShouldBe($"this machine is not paired with the node at {At(node)}");
        (await Should.ThrowAsync<NotPairedException>(() => stranger.OpenEventsAsync(null, null, Ct))).Message.ShouldBe($"this machine is not paired with the node at {At(node)}");
    }

    [Fact]
    public async Task APairingTakenBackEndsAtOnceWhatThatMachineWatchesAndNobodyElses()
    {
        await using var node = await StartAsync();
        using var desk = new PairedTestMachine();
        using var laptop = Connect(node, _laptop, await _laptop.PairWithAsync(node, "LE2"));
        using var desktop = Connect(node, desk, await desk.PairWithAsync(node, "DE2"));
        await using var ended = await laptop.OpenEventsAsync(null, null, Ct);
        await using var goesOn = await desktop.OpenEventsAsync(null, null, Ct);
        (await node.Client.SendAsync(Note("while both are let in"), Ct)).Success.ShouldBeTrue();
        (await NextNoteAsync(ended), await NextNoteAsync(goesOn)).ShouldBe(("while both are let in", "while both are let in"));

        await RevokeAsync(node, "LE2");
        (await node.Client.SendAsync(Note("not for the laptop"), Ct)).Success.ShouldBeTrue();

        // It ends, whichever way a connection that was cut off shows it, and the note never comes.
        (await Should.ThrowAsync<Exception>(async () => await NextNoteAsync(ended))).ShouldNotBeOfType<OperationCanceledException>();
        (await NextNoteAsync(goesOn)).ShouldBe("not for the laptop");
        (await Should.ThrowAsync<NotPairedException>(() => laptop.OpenEventsAsync(null, null, Ct))).Message.ShouldBe("SE1 no longer lets this machine in: pair the two again");
    }

    [Fact]
    public async Task AMachineThatIsPairedAnewWatchesOn()
    {
        await using var node = await StartAsync();
        using var laptop = Connect(node, _laptop, await _laptop.PairWithAsync(node, "LE2"));
        await using var events = await laptop.OpenEventsAsync(null, null, Ct);
        (await events.ReadAsync(Ct)).ShouldBeOfType<SnapshotEvent>();

        await _laptop.PairWithAsync(node, "LE2");

        (await node.Client.GrantsAsync(Ct)).Response.ShouldNotBeNull().ShouldHaveSingleItem().Name.ShouldBe("LE2");
        (await node.Client.SendAsync(Note("still there"), Ct)).Success.ShouldBeTrue();
        (await NextNoteAsync(events)).ShouldBe("still there");
        // Taken back, it ends as the first one would have.
        await RevokeAsync(node, "LE2");
        await Should.ThrowAsync<Exception>(async () => await NextNoteAsync(events));
    }

    [Fact]
    public async Task PilotNodesSaysWhichNodeIsNotPairedAndReadsThisMachinesOwnOverItsSocket()
    {
        // A computer's name with as many digits as a code has, as a rented machine's, is not shown.
        var computer = MachinePrefixes.ShownHost(Environment.MachineName) is { Length: > 0 } shown ? " " + shown : "";
        await using var other = await StartAsync();
        await using var own = await StartAsync("DE1");
        Environment.SetEnvironmentVariable("PILOT_CLIENT_GRANTS", _laptop.Held);
        Environment.SetEnvironmentVariable(SshNodeFile.EnvironmentVariable, Path.Combine(_laptop.Folder, "ssh-nodes.json"));
        // The other one runs in WSL here, say: the computer's name is the same.
        PilotCommand.PeerDiscoveryOverride = (_, _, _) => Task.FromResult<IReadOnlyList<LanPeer>>([Announced(other), Announced(own)]);

        async Task<string[]> NodesAsync()
        {
            var said = new StringWriter();
            (await PilotCommand.InvokeAsync(["nodes", "--node-socket", own.SocketPath], Path.GetTempPath(), said, said, "cli", bySession: true, console: false, Ct)).ShouldBe(0, said.ToString());
            return said.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        }

        var lines = await NodesAsync();

        // The other one is only named, with how to pair with it; this machine's own is not told to pair with itself.
        lines[..2].ShouldBe([$"{At(other)}  SE1{computer}  (SE1)", $"  not paired with this machine: pilot connect {At(other)}"]);
        lines[2].ShouldBe($"{At(own)}  DE1{computer}  (DE1)");
        lines[3].ShouldBe("  no watchtower kept");
        lines[4..].ShouldNotContain(l => l.Contains("not paired", StringComparison.Ordinal));

        NodeTargets.Held().SavePaired("SE1", At(other), await _laptop.PairWithAsync(other, "DE1"));
        (await NodesAsync())[1].ShouldBe("  no watchtower kept", "paired, it says what it has");
    }

    [Fact]
    public async Task PilotNodesListsAPairedMachineOnceWhereItWasProvedWhateverIsAnnouncedAsIt()
    {
        var other = await StartAsync();
        await using var own = await StartAsync("DE1");
        Environment.SetEnvironmentVariable("PILOT_CLIENT_GRANTS", _laptop.Held);
        Environment.SetEnvironmentVariable(SshNodeFile.EnvironmentVariable, Path.Combine(_laptop.Folder, "ssh-nodes.json"));
        // All of 127.0.0.0/8 is this machine, and nothing listens on port 1.
        LanPeer[] asIt = [.. Enumerable.Range(1, 5).Select(i => Announced(other) with { PeerId = $"x{i}", Name = $"!{i}", MachineName = "LAPTOP-3", EndPoint = new IPEndPoint(IPAddress.Parse($"127.77.0.{i}"), 1) })];
        PilotCommand.PeerDiscoveryOverride = (_, _, _) => Task.FromResult<IReadOnlyList<LanPeer>>([.. asIt, Announced(other), Announced(own)]);
        NodeTargets.Held().SavePaired("SE1", "", await _laptop.PairWithAsync(other, "DE1"));
        async Task<string[]> NodesAsync()
        {
            var said = new StringWriter();
            (await PilotCommand.InvokeAsync(["nodes", "--node-socket", own.SocketPath], Path.GetTempPath(), said, said, "cli", bySession: true, console: false, Ct)).ShouldBe(0, said.ToString());
            return said.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        }
        string AsItToo(int i, string which) => $"  127.77.0.{i}:1 is announced as SE1 too (SE1 LAPTOP-3), {which}: when SE1 was set up anew, pilot connect 127.77.0.{i}:1 pairs the two again";
        const string NotThere = "which is not where it was proved";
        try
        {
            // SE1 is nowhere on record, and as few as these are all looked at.
            var lines = await NodesAsync();
            NodeTargets.Held().Entries.ShouldHaveSingleItem().Address.ShouldBe(At(other));
            lines[0].ShouldBe($"{At(other)}  SE1 {Environment.MachineName}  (SE1)");
            lines[1].ShouldBe("  no watchtower kept");
            lines.Where(l => l.Contains("is announced as SE1", StringComparison.Ordinal)).ShouldBe([AsItToo(1, NotThere), AsItToo(2, NotThere), AsItToo(3, NotThere)]);
            lines.ShouldContain("  and so do 2 more");
            lines.Count(l => l.Contains("SE1 ", StringComparison.Ordinal) && !l.StartsWith(' ')).ShouldBe(1);
        }
        finally
        {
            await other.DisposeAsync();
        }
        (await NodesAsync())[..2].ShouldBe([$"SE1  not reached, last at {At(other)}", AsItToo(1, "and nobody proved to be it")]);
    }

    /// <summary>What the network says of <paramref name="node"/>.</summary>
    private static LanPeer Announced(NodeHarness node) =>
        new("p-" + node.Options.Machine, NodeWire.LanService, $"{node.Options.Machine} {Environment.MachineName}", new IPEndPoint(IPAddress.Loopback, node.Options.LanPort), "n-" + node.Options.Machine,
            Environment.MachineName, 1, new Dictionary<string, string> { ["machine"] = node.Options.Machine }, DateTimeOffset.UnixEpoch);
}
