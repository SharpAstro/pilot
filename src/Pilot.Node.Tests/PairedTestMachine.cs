using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using LAN.Lib;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>A machine of a test's own that can be paired with a test node: a folder with its key in it, which goes when the test is over.</summary>
internal sealed class PairedTestMachine : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public PairedTestMachine() => Directory.CreateDirectory(Folder);

    public string Folder { get; } = Path.Combine(Path.GetTempPath(), "p2t", "pm-" + Guid.NewGuid().ToString("N")[..8]);

    /// <summary>What it holds for the nodes it was paired with, as this user's own file does.</summary>
    public string Held => Path.Combine(Folder, "client-grants.json");

    public DeviceKeys Keys => DeviceKeys.Beside(Held);

    public void Dispose() => TestDirs.DeleteTree(Folder);

    /// <summary>
    /// Pairs it with <paramref name="node"/> called <paramref name="name"/>, one way, over the node's own routes and with a person typing the code of each on the other; what it then holds
    /// for that node (<see cref="PairedNode"/>).
    /// </summary>
    public async Task<string> PairWithAsync(NodeHarness node, string name)
    {
        var (id, who) = await AskAsync(node, name);
        await TypeAsync(node, CardKinds.PairAsked, who.Code);
        ShownBy(node, CardKinds.PairReply).ShouldBe(PairedNode.ShowCode(who.Reply));
        var held = PairedNode.Held(who.Peer, DateTimeOffset.UtcNow);
        using var paired = NodeClient.Remote($"127.0.0.1:{node.Options.LanPort}", held, node.Options.Machine, Keys);
        (await paired.PairBackAsync(new PairBack { Id = id, Name = name, Host = "HOST" }, Ct)).ShouldSatisfyAllConditions(r => r.Success.ShouldBeTrue(r.Error));
        return held;
    }

    /// <summary>Asks <paramref name="node"/> to pair with it, up to where that one's card says so: the ask, and the node's key with the two codes.</summary>
    public async Task<(string Id, LanPairingCandidate Who)> AskAsync(NodeHarness node, string name)
    {
        using var plain = NodeClient.Remote($"127.0.0.1:{node.Options.LanPort}");
        var ticket = (await plain.AskPairingAsync(name, bothWays: false, Ct)).Response.ShouldNotBeNull();
        var asker = new LanPairingAsker(await Keys.ReadOrMakeAsync(Ct), new LanPairingLimit(TimeProvider.System));
        asker.TryShowKey(ticket.Commitment.ShouldNotBeNull(), out var key, out _).ShouldBeTrue();
        var shown = (await plain.ShowPairingKeyAsync(ticket.Id, key.ShouldNotBeNull(), Ct)).Response.ShouldNotBeNull();
        asker.TryFinish(shown.Reveal.ShouldNotBeNull(), out var candidate, out _).ShouldBeTrue();
        return (ticket.Id, candidate.ShouldNotBeNull());
    }

    /// <summary>What is held for a node this machine was paired with, whichever: for a test in which nobody answers.</summary>
    public static string PairingWithSomebody()
    {
        using var key = LanDeviceKey.Create();
        return PairedNode.Held(key.Public, DateTimeOffset.UnixEpoch);
    }

    /// <summary>A token of <paramref name="node"/>'s for the machine called <paramref name="name"/>, as one gets one that reaches it over SSH: asked for, and allowed by its person on the card.</summary>
    public static async Task<string> TokenAsync(NodeHarness node, string name)
    {
        using var asking = NodeClient.Remote($"127.0.0.1:{node.Options.LanPort}");
        var ticket = (await asking.AskGrantAsync(name, Ct)).Response.ShouldNotBeNull();
        await AllowAsync(node, NodeLan.AskedKind);
        return (await asking.GrantTicketAsync(ticket.Id, Ct)).Response.ShouldNotBeNull().Token.ShouldNotBeNull();
    }

    /// <summary>Presses the first choice of the open card of <paramref name="kind"/>, as that machine's person: yes.</summary>
    public static async Task AllowAsync(NodeHarness node, string kind) =>
        (await AnswerAsync(node, kind, 0)).Response.ShouldNotBeNull().Error.ShouldBeNull();

    /// <summary>The code that <paramref name="node"/> shows for the other machine, on its open card of <paramref name="kind"/>.</summary>
    public static string ShownBy(NodeHarness node, string kind) => node.State.Cards(openOnly: true).Single(c => c.Kind == kind).Pairing.ShouldNotBeNull().Show.ShouldNotBeNull();

    /// <summary>Types <paramref name="code"/> into the pairing of the open card of <paramref name="kind"/>, as that machine's person does in its window, and it is right.</summary>
    public static async Task TypeAsync(NodeHarness node, string kind, string code) =>
        (await AnswerAsync(node, kind, 0, words: code)).Response.ShouldNotBeNull().Error.ShouldBeNull();

    /// <summary>A person types the code of <paramref name="asker"/>, which has asked, on <paramref name="asked"/>, and then that one's on the asker.</summary>
    public static async Task TypeBothAsync(NodeHarness asker, NodeHarness asked)
    {
        await TypeAsync(asked, CardKinds.PairAsked, ShownBy(asker, CardKinds.PairCode));
        await TypeAsync(asker, CardKinds.PairCode, ShownBy(asked, CardKinds.PairReply));
    }

    public static Task<ResponseEnvelope<CommandResult>> AnswerAsync(NodeHarness node, string kind, int choice, string who = "gui", bool agent = false, string? words = null)
    {
        var card = node.State.Cards(openOnly: true).Single(c => c.Kind == kind);
        return node.Client.SendAsync(new CommandRequest { Verb = Verbs.Answer, Target = Verbs.CardTarget(card.Id), Args = [card.Choices[choice].Label, .. words is null ? [] : new[] { words }], Who = who, Agent = agent }, Ct);
    }

    public static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}

/// <summary>A node whose pilot is from before the pairing, as far as somebody who connects to it sees: it says what it is, without a word on pairing, and keeps what it is asked for.</summary>
internal sealed class OlderPilot : IAsyncDisposable
{
    private readonly WebApplication _app;

    private OlderPilot(string name, int wire)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0));
        _app = builder.Build();
        var info = new NodeInfo
        {
            WireVersion = wire, Version = "2.0.1", MachineName = name, MachinePrefix = name, ProcessId = 1, StartedAt = DateTimeOffset.UnixEpoch, DataFolder = "/d", SocketPath = "/s", Stream = "s",
        };
        _app.Run(async http =>
        {
            if (http.Request.Path == NodeWire.NodeRoute)
            {
                await http.Response.WriteAsJsonAsync(ResponseEnvelope<NodeInfo>.Ok(info), PilotJsonContext.Default.ResponseEnvelopeNodeInfo, cancellationToken: http.RequestAborted);
                return;
            }
            Asked.Enqueue((await http.Request.ReadFromJsonAsync(PilotJsonContext.Default.GrantRequest, http.RequestAborted)).ShouldNotBeNull());
            await http.Response.WriteAsJsonAsync(ResponseEnvelope<GrantTicket>.Ok(new GrantTicket { Id = "a1", Outcome = "pending" }), PilotJsonContext.Default.ResponseEnvelopeGrantTicket,
                cancellationToken: http.RequestAborted);
        });
    }

    public static async Task<OlderPilot> StartAsync(string name, int wire = NodeWire.Version)
    {
        var older = new OlderPilot(name, wire);
        await older._app.StartAsync(TestContext.Current.CancellationToken);
        return older;
    }

    /// <summary>The <c>host:port</c> it listens on.</summary>
    public string Endpoint => new Uri(_app.Urls.First()).Authority;

    /// <summary>What it was asked for control with.</summary>
    public ConcurrentQueue<GrantRequest> Asked { get; } = new();

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync(CancellationToken.None);
        await _app.DisposeAsync();
    }
}

/// <summary>A machine on the way between two others: it hands on what each says, unchanged, and keeps all of it.</summary>
internal sealed class RecordingRelay : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly MemoryStream _passed = new();
    private readonly Task _running;

    public RecordingRelay(int to)
    {
        _listener.Start();
        Endpoint = _listener.LocalEndpoint.ToString() ?? "";
        _running = RunAsync(to);
    }

    public string Endpoint { get; }

    /// <summary>Everything that passed so far, in both directions, a byte a character.</summary>
    public string Passed
    {
        get
        {
            lock (_passed)
            {
                return System.Text.Encoding.Latin1.GetString(_passed.GetBuffer(), 0, (int)_passed.Length);
            }
        }
    }

    private async Task RunAsync(int to)
    {
        var connections = new List<Task>();
        try
        {
            while (true)
            {
                connections.Add(RelayAsync(await _listener.AcceptTcpClientAsync(_stop.Token), to));
            }
        }
        // What an accept says of a listener that was stopped depends on when: one that begins after it calls it not started.
        catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException or SocketException)
        {
            await Task.WhenAll(connections);
        }
    }

    private async Task RelayAsync(TcpClient from, int to)
    {
        using var asker = from;
        using var node = new TcpClient();
        try
        {
            await node.ConnectAsync(IPAddress.Loopback, to, _stop.Token);
            await Task.WhenAny(CopyAsync(asker.GetStream(), node.GetStream()), CopyAsync(node.GetStream(), asker.GetStream()));
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or IOException)
        {
        }
    }

    private async Task CopyAsync(NetworkStream from, NetworkStream to)
    {
        var buffer = new byte[64 * 1024];
        try
        {
            while (await from.ReadAsync(buffer, _stop.Token) is > 0 and var count)
            {
                lock (_passed)
                {
                    _passed.Write(buffer, 0, count);
                }
                await to.WriteAsync(buffer.AsMemory(0, count), _stop.Token);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        await _running;
        _stop.Dispose();
        _passed.Dispose();
    }
}
