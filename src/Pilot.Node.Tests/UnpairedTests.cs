using System.Net;
using System.Text.Json;
using LAN.Lib;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Node.Lib.Hosting;
using Pilot.Commands;
using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// What a machine on the network learns of a node that it is not paired with: which node it is and how the two are paired, and nothing of what goes on there. The nodes are on the network as
/// people run them, and give no tokens; a client on loopback stands in for another machine, as in <see cref="LanTests"/>.
/// </summary>
[Collection(ClientGrantsCollection.Name)]
public sealed class UnpairedTests : IDisposable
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

    /// <summary>Every route the node has is looked at, so one that is added is closed until somebody opens it here.</summary>
    [Fact]
    public async Task OnlyWhatAPairingNeedsIsOpenToIt()
    {
        await using var node = await StartAsync();
        var routes = node.App.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .SelectMany(e => e.Metadata.GetRequiredMetadata<IHttpMethodMetadata>().HttpMethods.Select(m => (Method: m, Path: e.RoutePattern.RawText.ShouldNotBeNull().Replace("{id}", "1", StringComparison.Ordinal))))
            .ToList();

        var open = routes.Where(r => NodeApp.Classify(r.Path, r.Method, NodeWire.DefaultLanPort, IPAddress.Parse("192.168.1.20"), mcpPort: 0) == NodeRouteAccess.Open);

        routes.Count.ShouldBeGreaterThan(30);
        open.Select(r => $"{r.Method} {r.Path}").Order(StringComparer.Ordinal)
            .ShouldBe(["GET /api/v1/grants/1", "GET /api/v1/node", "POST /api/v1/fleet", "POST /api/v1/grants", "POST /api/v1/grants/1/key", "POST /api/v1/pair-back"]);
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
        lines[..2].ShouldBe([$"{At(other)}  SE1 {Environment.MachineName}  (SE1)", $"  not paired with this machine: pilot connect {At(other)}"]);
        lines[2].ShouldBe($"{At(own)}  DE1 {Environment.MachineName}  (DE1)");
        lines[3].ShouldBe("  no watchtower kept");
        lines[4..].ShouldNotContain(l => l.Contains("not paired", StringComparison.Ordinal));

        NodeTargets.Held().SaveNamed("SE1", At(other), await _laptop.PairWithAsync(other, "DE1"));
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
        string AsItToo(int i) => $"  127.77.0.{i}:1 announces itself as SE1 (SE1 LAPTOP-3) and did not prove to be it: when SE1 was set up anew, pilot connect 127.77.0.{i}:1 pairs the two again";
        try
        {
            // Its first look for a machine that is nowhere on record tries some of them: again until it was among those.
            while (NodeTargets.Held().Entries.ShouldHaveSingleItem().Address.Length == 0)
            {
                await NodesAsync();
            }
            var lines = await NodesAsync();
            lines[0].ShouldBe($"{At(other)}  SE1 {Environment.MachineName}  (SE1)");
            lines[1].ShouldBe("  no watchtower kept");
            lines.Where(l => l.Contains("announces itself as SE1", StringComparison.Ordinal)).ShouldBe([AsItToo(1), AsItToo(2), AsItToo(3)]);
            lines.ShouldContain("  and so do 2 more");
            lines.Count(l => l.Contains("SE1 ", StringComparison.Ordinal) && !l.StartsWith(' ')).ShouldBe(1);
        }
        finally
        {
            await other.DisposeAsync();
        }
        (await NodesAsync())[..2].ShouldBe([$"SE1  not reached, last at {At(other)}", AsItToo(1)]);
    }

    /// <summary>What the network says of <paramref name="node"/>.</summary>
    private static LanPeer Announced(NodeHarness node) =>
        new("p-" + node.Options.Machine, NodeWire.LanService, $"{node.Options.Machine} {Environment.MachineName}", new IPEndPoint(IPAddress.Loopback, node.Options.LanPort), "n-" + node.Options.Machine,
            Environment.MachineName, 1, new Dictionary<string, string> { ["machine"] = node.Options.Machine }, DateTimeOffset.UnixEpoch);
}
