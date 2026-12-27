using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Pilot.Commands;
using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A node lets another machine in by its key and by nothing that a request says of itself, on a network and over SSH alike, and no machine sends anything that would let it in. What an older pilot gave and held in the
/// way of tokens ends as the node starts, and the person reads how the two machines are paired.
/// </summary>
[Collection(ClientGrantsCollection.Name)]
public sealed class NoTokensTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static CommandRequest Note(string text) => new() { Verb = Verbs.Note, Target = Verbs.NodeTarget, Args = [text], Who = "tests" };

    private static string At(NodeHarness node) => $"127.0.0.1:{node.Options.LanPort}";

    private static Task<NodeHarness> StartAsync(bool onTheNetwork, string? folder = null) =>
        NodeHarness.StartAsync(Ct, lanPort: PairedTestMachine.FreePort(), machine: "SE7", folder: folder, onTheNetwork: onTheNetwork);

    /// <summary>The members of a JSON object that say something.</summary>
    private static string[] Said(JsonElement of) =>
        [.. of.EnumerateObject().Where(p => p.Value.ValueKind is not (JsonValueKind.Null or JsonValueKind.False) && p.Value.ToString() is not ("" or "0" or "0001-01-01T00:00:00+00:00")).Select(p => p.Name).Order(StringComparer.Ordinal)];

    /// <summary>Whoever logs in to the machine of a node over SSH reaches its port as well, so an ask there is for a pairing too, and for nothing else.</summary>
    [Theory]
    [InlineData(false, """{"name":"NA2"}""")]
    [InlineData(false, """{"label":"me@desktop"}""")]
    [InlineData(false, """{"name":"NA2","pair":true,"bothWays":true}""")]
    [InlineData(true, """{"name":"NA2"}""")]
    public async Task AnAskThatIsNotForAPairingIsTurnedAwayAndRingsNothing(bool onTheNetwork, string body)
    {
        await using var node = await StartAsync(onTheNetwork);
        using var http = new HttpClient();

        using var answer = await http.PostAsync($"http://{At(node)}{NodeWire.GrantsRoute}", new StringContent(body, Encoding.UTF8, "application/json"), Ct);

        answer.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await answer.Content.ReadFromJsonAsync(PilotJsonContext.Default.ResponseEnvelopeGrantTicket, Ct)).ShouldNotBeNull().Error.ShouldBe(NodeLan.PairsByTyping);
        node.State.Cards().ShouldBeEmpty();
    }

    /// <summary>What it says is what the pairing takes, and nothing that lets anybody in by itself.</summary>
    [Fact]
    public async Task WhatANodeOverSshSaysToAMachineThatIsNotLetInIsWhatThePairingTakes()
    {
        await using var node = await StartAsync(onTheNetwork: false);
        using var http = new HttpClient { BaseAddress = new Uri($"http://{At(node)}") };

        using var who = JsonDocument.Parse(await http.GetStringAsync(NodeWire.NodeRoute, Ct));
        using var asked = await http.PostAsJsonAsync(NodeWire.GrantsRoute, new GrantRequest { Name = "NA2", Wire = NodeWire.Version }, PilotJsonContext.Default.GrantRequest, Ct);
        using var ticket = JsonDocument.Parse(await asked.Content.ReadAsStringAsync(Ct));

        Said(who.RootElement.GetProperty("response")).ShouldBe(["canPair", "machineName", "machinePrefix", "unpaired", "wireVersion"]);
        Said(ticket.RootElement.GetProperty("response")).ShouldBe(["commitment", "id", "outcome"]);
        var reading = $"{NodeWire.GrantsRoute}/{ticket.RootElement.GetProperty("response").GetProperty("id").GetString()}";
        using var read = JsonDocument.Parse(await http.GetStringAsync(reading, Ct));
        Said(read.RootElement.GetProperty("response")).ShouldBe(["id", "outcome"]);
    }

    /// <summary>The files are as releases wrote them: what one machine was let in by and what it held for others, by name and, from the oldest, by address, beside pairings.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhatAnOlderPilotGaveAndHeldEndsAtTheStartAndThePersonReadsHowTheTwoArePaired(bool onTheNetwork)
    {
        using var laptop = new PairedTestMachine();
        var before = await StartAsync(onTheNetwork: false);
        var pairing = await laptop.PairWithAsync(before, "LE2");
        before.State.RaiseCard(CardBin.Ring, "grant-asked", Verbs.NodeTarget, "NA2 asks to fly flights on this node");
        await before.StopKeepingFolderAsync();
        var (given, held) = (Path.Combine(before.Options.DataFolder, "grants.json"), Path.Combine(before.Options.DataFolder, "client-grants.json"));
        const string token = "a-token-from-before";
        var paired = (await File.ReadAllTextAsync(given, Ct)).Trim().TrimStart('[').TrimEnd(']');
        await File.WriteAllTextAsync(given, $$"""
            [
              { "id": "0190a1", "label": "me@surface", "grantedAt": "2026-11-02T09:00:00+00:00", "tokenHash": "{{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)))}}" },
              { "id": "0190a2", "label": "NA2", "grantedAt": "2026-12-20T09:00:00+00:00", "tokenHash": "00", "peerKey": null },{{paired}}
            ]
            """, Ct);
        await File.WriteAllTextAsync(held, $$"""
            {
              "LE1": { "token": "{{PairedTestMachine.PairingWithSomebody()}}", "address": "192.168.1.30:47731", "host": "DESKTOP-LE1" },
              "VM1": { "token": "over-ssh", "address": "127.0.0.1:50123" },
              "VM2": { "token": "over-ssh-too", "address": "", "forwarded": true },
              "DESKTOP 111 222": { "token": "of-the-network", "address": "192.168.1.20:47731" },
              "127.0.0.1:50124": "from-the-oldest"
            }
            """, Ct);
        // The forward has another port by now than when VM1 was asked.
        new SshNodeFile(Path.Combine(before.Options.DataFolder, "ssh-nodes.json")).Update(e => { e.Add(new SshNode("VM1", "me@vm1", 47745)); return true; });

        var node = await StartAsync(onTheNetwork, before.Folder);

        // Ended at the start, with nobody having asked for anything yet.
        (await File.ReadAllTextAsync(given, Ct)).ShouldSatisfyAllConditions(s => s.ShouldNotContain("me@surface"), s => s.ShouldNotContain("NA2"), s => s.ShouldContain("LE2"));
        (await node.Client.GrantsAsync(Ct)).Response.ShouldNotBeNull().ShouldHaveSingleItem().Name.ShouldBe("LE2");
        new HeldGrants(held).Entries.ShouldHaveSingleItem().Name.ShouldBe("LE1");
        (await File.ReadAllTextAsync(held, Ct)).ShouldSatisfyAllConditions(s => s.ShouldNotContain("over-ssh"), s => s.ShouldNotContain("of-the-network"), s => s.ShouldNotContain("from-the-oldest"));
        var lines = node.State.Cards().Where(c => c.Kind == CardKinds.PairAgain).ToList();
        lines.ShouldAllBe(l => l.Bin == CardBin.Handled && l.State == CardState.Closed);
        const string Then = ": each then shows a code to type on the other, and all that they say to each other is encrypted.";
        lines.Select(l => (l.Title, l.Detail)).ShouldBe(
        [
            ("SU1 and this machine have to be paired now", "SU1 commanded this machine by a token, which no node takes any more. Pair the two on SU1, with Pair on this machine's row of its Fleet page or with pilot connect <host:port>" + Then),
            ("NA2 and this machine have to be paired now", "NA2 commanded this machine by a token, which no node takes any more. Pair the two on NA2, with Pair on this machine's row of its Fleet page or with pilot connect <host:port>" + Then),
            ("VM1 and this machine have to be paired now", "This machine commanded VM1 by a token, which no node takes any more. Pair the two here, with Pair on its row of the Fleet page or with pilot connect 127.0.0.1:47745" + Then),
            ("VM2 and this machine have to be paired now", "This machine commanded VM2 by a token, which no node takes any more. Pair the two here, with Pair on its row of the Fleet page or with pilot connect <host:port>" + Then),
            ("The node at 192.168.1.20:47731 and this machine have to be paired now", "This machine commanded the node at 192.168.1.20:47731 by a token, which no node takes any more. Pair the two here, with Pair on its row of the Fleet page or with pilot connect 192.168.1.20:47731" + Then),
            ("The node at 127.0.0.1:50124 and this machine have to be paired now", "This machine commanded the node at 127.0.0.1:50124 by a token, which no node takes any more. Pair the two here, with Pair on its row of the Fleet page or with pilot connect 127.0.0.1:50124" + Then),
        ], ignoreOrder: true);
        node.State.Cards(openOnly: true).ShouldNotContain(c => c.Kind == "grant-asked", "a click on it would come to nothing");

        // As an older pilot sends it.
        using (var older = new HttpClient { BaseAddress = new Uri($"http://{At(node)}/") })
        {
            older.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var answer = await older.PostAsJsonAsync(NodeWire.CommandsRoute, Note("with the old token"), PilotJsonContext.Default.CommandRequest, Ct);
            answer.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        }
        using (var stays = NodeClient.Remote(At(node), pairing, "SE7", laptop.Keys))
        {
            (await stays.SendAsync(Note("encrypted"), Ct)).Success.ShouldBeTrue();
        }
        node.State.Snapshot().Notes.ShouldHaveSingleItem().Who.ShouldBe("LE2/tests");

        // Once and for all: the next start says nothing more.
        await node.StopKeepingFolderAsync();
        await using var after = await StartAsync(onTheNetwork, before.Folder);
        after.State.Cards().Count(c => c.Kind == CardKinds.PairAgain).ShouldBe(lines.Count);
    }

    [Fact]
    public async Task ADamagedGrantsFileDoesNotStopTheNodeAndIsReadAgain()
    {
        using var laptop = new PairedTestMachine();
        var before = await StartAsync(onTheNetwork: true);
        var pairing = await laptop.PairWithAsync(before, "LE2");
        await before.StopKeepingFolderAsync();
        var file = Path.Combine(before.Options.DataFolder, "grants.json");
        var whole = await File.ReadAllTextAsync(file, Ct);
        await File.WriteAllTextAsync(file, "{ not json", Ct);
        await File.WriteAllTextAsync(Path.Combine(before.Options.DataFolder, "client-grants.json"), """{ "VM1": { "token": "over-ssh", "address": "127.0.0.1:50123" } }""", Ct);

        await using var node = await StartAsync(onTheNetwork: true, before.Folder);

        (await node.Client.SendAsync(Note("on the socket"), Ct)).Success.ShouldBeTrue();
        node.State.Cards().ShouldContain(c => c.Kind == CardKinds.PairAgain, "what this machine held is another file");
        await File.WriteAllTextAsync(file, whole, Ct);
        using var paired = NodeClient.Remote(At(node), pairing, "SE7", laptop.Keys);
        (await paired.SendAsync(Note("from the network"), Ct)).Success.ShouldBeTrue();
    }

    /// <summary>On Windows the node's read of grants.json keeps no writer out, and is not kept out by one (SharpAstro/LAN.Lib#26, pilot #2174).</summary>
    [Fact]
    public async Task TheGrantsFileIsReadWhileAnotherProgramHasItOpenToWrite()
    {
        using var laptop = new PairedTestMachine();
        var before = await StartAsync(onTheNetwork: true);
        var pairing = await laptop.PairWithAsync(before, "LE2");
        await before.StopKeepingFolderAsync();
        using var writer = new FileStream(Path.Combine(before.Options.DataFolder, "grants.json"), FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);

        await using var node = await StartAsync(onTheNetwork: true, before.Folder);
        // Closed before the node is disposed, which deletes the folder.
        using var closedFirst = writer;

        using var paired = NodeClient.Remote(At(node), pairing, "SE7", laptop.Keys);
        var answer = await paired.SendAsync(Note("from the network"), Ct);
        answer.Success.ShouldBeTrue(answer.Error);
    }

    [Fact]
    public async Task WhatIsHeldThatIsNoPairingIsSentToNobody()
    {
        await using var node = await StartAsync(onTheNetwork: false);
        await using var relay = new RecordingRelay(node.Options.LanPort);
        using var client = NodeClient.Remote(relay.Endpoint, "a-token-from-before", "SE7");

        (await client.GetNodeAsync(Ct)).Unpaired.ShouldBe(true);
        (await client.SendAsync(Note("hi"), Ct)).Error.ShouldBe($"this machine is not paired with the node at {relay.Endpoint}, so nothing was sent to it: pilot connect {relay.Endpoint} pairs the two");
        await Should.ThrowAsync<NotPairedException>(() => client.OpenEventsAsync(null, null, Ct));

        relay.Passed.ShouldContain(NodeWire.NodeRoute);
        foreach (var said in new[] { "a-token-from-before", "Authorization", NodeWire.CommandsRoute, NodeWire.EventsRoute })
        {
            relay.Passed.ShouldNotContain(said);
        }
    }

    private sealed class ProxyAt(EndPoint at) : IWebProxy
    {
        public ICredentials? Credentials { get; set; }

        public Uri GetProxy(Uri destination) => new($"http://{at}");

        public bool IsBypassed(Uri host) => false;
    }

    /// <summary>.NET sends requests to the proxy that the environment names (<c>http_proxy</c>). What two machines say to each other is for the two, and a forward on this machine is reached from here only.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhatGoesToANodeGoesToItDirectlyAndNotToAProxy(bool isPaired)
    {
        await using var node = await StartAsync(onTheNetwork: false);
        using var laptop = new PairedTestMachine();
        var pairing = isPaired ? await laptop.PairWithAsync(node, "LE2") : null;
        using var proxy = new TcpListener(IPAddress.Loopback, 0);
        proxy.Start();
        var before = HttpClient.DefaultProxy;
        HttpClient.DefaultProxy = new ProxyAt(proxy.LocalEndpoint);
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            limit.CancelAfter(TimeSpan.FromSeconds(10));
            using var client = NodeClient.Remote(At(node), pairing, "SE7", laptop.Keys);

            (await client.GetNodeAsync(limit.Token)).MachinePrefix.ShouldBe("SE7");

            proxy.Pending().ShouldBeFalse();
        }
        finally
        {
            HttpClient.DefaultProxy = before;
        }
    }

    [Theory]
    [InlineData("127.0.0.1:50123", true)]
    [InlineData("127.0.0.1:50123/", true)]
    [InlineData("LocalHost:50123", true)]
    [InlineData("[::1]:50123", true)]
    [InlineData("192.168.1.20:47731", false)]
    [InlineData("100.64.0.7:47731", false)]
    [InlineData("[fe80::1]:47731", false)]
    [InlineData("se1.local:47731", false)]
    [InlineData("localhost.example.org:47731", false)]
    // Where the request goes is what counts, and that is behind the @.
    [InlineData("localhost:1@example.org:47731", false)]
    [InlineData("127.0.0.1:1@example.org:47731", false)]
    public void ThisMachinesLoopbackIsToldFromAnyOtherAddress(string endpoint, bool isHere) => NodeClient.IsLoopback(endpoint).ShouldBe(isHere);
}
