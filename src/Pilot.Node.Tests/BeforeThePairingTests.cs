using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using LAN.Lib;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using Pilot.Commands;
using Pilot.Contracts;
using Shouldly;
using Xunit;
using static Pilot.Node.Tests.Stranger;

namespace Pilot.Node.Tests;

/// <summary>
/// Until both codes were typed, any machine may be what answers at an address. What pilot shows of it is its name, which has a form, and where it is; every sentence is this machine's own, and no more is read than a pairing has.
/// </summary>
[Collection(ClientGrantsCollection.Name)]
public sealed class BeforeThePairingTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary><c>pilot connect</c> to it, on a machine called DE1: all that a person sees of that.</summary>
    private static async Task<string> ConnectAsync(Stranger stranger)
    {
        await using var own = await NodeHarness.StartAsync(Ct, machine: "DE1");
        Environment.SetEnvironmentVariable("PILOT_CLIENT_GRANTS", Path.Combine(own.Options.DataFolder, "client-grants.json"));
        try
        {
            var output = new StringWriter();
            (await PilotCommand.InvokeCoreAsync(["connect", stranger.Endpoint, "--node-socket", own.SocketPath], own.Options.DataFolder, output, output, "cli", bySession: true, console: false, Ct,
                agent: false, prompt: new StringReader("123456"))).ShouldBe(1);
            own.State.Cards(openOnly: true).ShouldNotContain(c => c.Kind == CardKinds.PairCode, "no pairing has begun, so there is no code to type anywhere");
            return output.ToString();
        }
        finally
        {
            Environment.SetEnvironmentVariable("PILOT_CLIENT_GRANTS", null);
        }
    }

    private static void ShouldQuoteNothing(string shown)
    {
        shown.ShouldNotContain("Type");
        shown.ShouldNotContain("111 222");
        shown.ShouldNotContain("111-222");
        shown.ShouldNotContain("111222");
    }

    [Theory]
    [InlineData("the ask", 409, "SE1 did not begin a pairing: another machine is asking it just now, or it is called as this one is.")]
    [InlineData("the ask", 429, "SE1 has shown as many pairing codes as it may for now; try again in a minute")]
    [InlineData("the ask", 500, "SE1 did not begin a pairing (status 500)")]
    [InlineData("the ask", 200, "SE1 did not begin a pairing (status 200)")]
    [InlineData("the key", 409, "SE1 knows another machine that is called DE1: give one of the two another name")]
    [InlineData("the key", 410, "the ask lapsed on SE1: ask again")]
    [InlineData("the key", 429, "SE1 has shown as many pairing codes as it may for now; try again in a minute")]
    [InlineData("the key", 418, "SE1 did not go on with the pairing (status 418)")]
    [InlineData("the key", 200, "SE1 did not go on with the pairing (status 200)")]
    public async Task WhyAPairingDoesNotGoOnIsSaidInThisMachinesWords(string refuses, int status, string said)
    {
        using var key = LanDeviceKey.Create();
        // Where it goes on, all is as it has to be but for the texts.
        var goesOn = new GrantTicket { Id = "0a1b", Outcome = Theirs, Commitment = new LanPairingAnswerer(key, new LanPairingLimit(TimeProvider.System)).Commitment };
        await using var stranger = new Stranger((request, to) => request == $"GET {NodeWire.NodeRoute}" ? AnswerInfoAsync(to, Info())
            : request == $"POST {NodeWire.GrantsRoute}" && refuses == "the key" ? AnswerAsync(to, 200, PilotJsonContext.Default.ResponseEnvelopeGrantTicket, goesOn)
            : AnswerAsync(to, status, PilotJsonContext.Default.ResponseEnvelopeGrantTicket, status == 200 ? new GrantTicket { Id = Theirs, Outcome = Theirs } : null));

        var shown = await ConnectAsync(stranger);

        shown.ShouldStartWith("refused: " + said);
        ShouldQuoteNothing(shown);
    }

    /// <summary>What an ask goes by on the other machine is no sentence either: it is part of the card's answers.</summary>
    [Fact]
    public async Task AnAskWhoseIdIsNoneIsNotGoneOnWith()
    {
        using var key = LanDeviceKey.Create();
        await using var stranger = new Stranger((request, to) => request == $"GET {NodeWire.NodeRoute}" ? AnswerInfoAsync(to, Info())
            : AnswerAsync(to, 200, PilotJsonContext.Default.ResponseEnvelopeGrantTicket, new GrantTicket
            {
                Id = Theirs, Outcome = "pending", Commitment = new LanPairingAnswerer(key, new LanPairingLimit(TimeProvider.System)).Commitment,
            }));

        var shown = await ConnectAsync(stranger);

        shown.ShouldStartWith("refused: SE1 did not begin a pairing (status 200)");
        ShouldQuoteNothing(shown);
    }

    public static TheoryData<string, string> NoAnswers { get; } = new()
    {
        { "no HTTP", $"{Theirs}\r\n\r\n" },
        { "a status that is none", $"HTTP/1.1 {Theirs}\r\n\r\n" },
        { "a status with a name of its own", $"HTTP/1.1 500 {Theirs}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n" },
        { "a way to somewhere else", "HTTP/1.1 302 Found\r\nLocation: http://type-111-222-on-se1.invalid/\r\nContent-Length: 0\r\nConnection: close\r\n\r\n" },
        { "a header that is none", $"HTTP/1.1 200 OK\r\n{Theirs}\r\n\r\n" },
        { "a chunk that is none", $"HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n{Theirs}\r\n" },
        { "text", $"HTTP/1.1 200 OK\r\nConnection: close\r\n\r\n{Theirs}" },
        { "half of JSON", $"HTTP/1.1 200 OK\r\nConnection: close\r\n\r\n{{\"{Theirs}\": {{" },
        { "JSON of another kind", $"HTTP/1.1 200 OK\r\nConnection: close\r\n\r\n{{\"response\":{{\"wireVersion\":\"{Theirs}\"}}}}" },
        { "a refusal", $"HTTP/1.1 200 OK\r\nConnection: close\r\n\r\n{{\"response\":null,\"error\":\"{Theirs}\",\"statusCode\":111222,\"success\":false}}" },
        { "nothing", "" },
    };

    [Theory]
    [MemberData(nameof(NoAnswers))]
    public async Task WhatIsNoAnswerOfANodeIsNotQuoted(string what, string raw)
    {
        await using var stranger = new Stranger((_, to) => WriteAsync(to, raw));
        using var client = NodeClient.Remote(stranger.Endpoint);

        // With all that caused it: whoever shows an exception may show any of them.
        var ex = await Should.ThrowAsync<HttpRequestException>(() => client.GetNodeAsync(Ct));
        for (Exception? cause = ex; cause is not null; cause = cause.InnerException)
        {
            ShouldQuoteNothing(cause.Message);
        }
        ShouldQuoteNothing(NodeClient.WhyNot(ex));
        foreach (var asked in new[] { await AskedAsync(() => client.AskPairingAsync("DE1", bothWays: true, Ct)), await AskedAsync(() => client.GrantTicketAsync("a1", Ct)) })
        {
            ShouldQuoteNothing(asked);
        }

        var shown = await ConnectAsync(stranger);

        shown.ShouldStartWith($"refused: no node answers at {stranger.Endpoint}: start it, or check the address (", customMessage: what);
        ShouldQuoteNothing(shown);

        static async Task<string> AskedAsync(Func<Task<ResponseEnvelope<GrantTicket>>> ask)
        {
            try
            {
                return $"{await ask()}";
            }
            catch (HttpRequestException ex)
            {
                return ex.Message;
            }
        }
    }

    /// <summary>It can say of itself what it likes, and that this machine is let in: taken is who it would be paired with, and how.</summary>
    [Fact]
    public async Task OfANodeThatIsNotPairedOnlyWhatThePairingNeedsIsTaken()
    {
        var info = Info() with
        {
            Unpaired = null, MachineName = "TYPE-111-222", WireVersion = 111222, Version = Theirs, Labels = [Theirs], Taints = [Theirs], Reboot = Theirs, DataFolder = Theirs, SocketPath = Theirs, Stream = Theirs,
        };
        await using var stranger = new Stranger((_, to) => AnswerInfoAsync(to, info));
        using var client = NodeClient.Remote(stranger.Endpoint);

        var taken = await client.GetNodeAsync(Ct);

        (taken.Unpaired, taken.CallsItself, taken.MachinePrefix, taken.CanPair, taken.LanPort, taken.WireVersion).ShouldBe((true, "SE1", "SE1", true, 47731, 0));
        ShouldQuoteNothing(JsonSerializer.Serialize(taken, PilotJsonContext.Default.NodeInfo));
        NodeTargets.InfoLines(await NodeTargets.InfoAsync(stranger.Endpoint, TimeSpan.FromSeconds(20), Ct), "pilot connect x", DateTimeOffset.UtcNow).ShouldBe(["not paired with this machine: pilot connect x"]);
    }

    /// <summary>The computer's own name helps to tell two of the same short name apart, and is shown as long as it is no place for a code.</summary>
    [Theory]
    [InlineData("SEB-SURFACE", "SEB-SURFACE")]
    [InlineData("desktop-4f3k2.lan", "desktop-4f3k2.lan")]
    [InlineData("TYPE-111-222", "")]
    [InlineData("TYPE-\u0661\u0661\u0661-\u0662\u0662\u0662", "")]
    [InlineData("type it there", "")]
    [InlineData("HOST\u001b[2J", "")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void AComputersNameIsShownOnlyWhenItCanSayNoCode(string? said, string shown)
    {
        MachinePrefixes.ShownHost(said).ShouldBe(shown);
        var peer = new LanPeer("p", NodeWire.LanService, Theirs, new IPEndPoint(IPAddress.Loopback, 1), "n", said ?? "", 1, new Dictionary<string, string> { ["machine"] = "SE1" }, DateTimeOffset.UnixEpoch);
        NodeTargets.ShownAs(peer).ShouldBe($"SE1 {shown}".TrimEnd());
        // To tell one from another by, all of it counts.
        NodeTargets.AnnouncedAs(peer).ShouldBe(PlainText.Line($"SE1 {said}"));
    }

    [Theory]
    [InlineData("SE1 DESKTOP-7", "SE1 DESKTOP-7")]
    [InlineData("se1 desktop-7", "SE1 desktop-7")]
    [InlineData("DESKTOP-7", "DESKTOP-7")]
    [InlineData("SE1", "SE1")]
    [InlineData("SE1 ip-10-0-135-122", "SE1")]
    [InlineData("SE1 type it there", "SE1")]
    [InlineData("type it there", null)]
    [InlineData("ip-10-0-135-122", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void OfWhatAMachineAnnouncesItselfAsOnlyANameAndAComputersAreShown(string? announced, string? shown) => MachinePrefixes.Shown(announced).ShouldBe(shown);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NoMoreIsReadOfAnUnpairedNodeThanAPairingHas(bool chunked)
    {
        var written = 0L;
        var most = new byte[64 * 1024];
        Array.Fill(most, (byte)' ');
        await using var stranger = new Stranger(async (_, to) =>
        {
            await WriteAsync(to, $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\n{(chunked ? "Transfer-Encoding: chunked" : "Connection: close")}\r\n\r\n");
            while (true)
            {
                await WriteAsync(to, chunked ? "10000\r\n" : "");
                await to.WriteAsync(most, Ct);
                await WriteAsync(to, chunked ? "\r\n" : "");
                Interlocked.Add(ref written, most.Length);
            }
        });
        using var client = NodeClient.Remote(stranger.Endpoint);

        (await Should.ThrowAsync<HttpRequestException>(() => client.GetNodeAsync(Ct))).Message.ShouldBe("its answer was longer than a node's is");

        // What the two systems hold on the way comes on top of that.
        Interlocked.Read(ref written).ShouldBeLessThan(32 * 1024 * 1024);
    }

    /// <summary>Of one that is paired much more is read, as a snapshot is long, and an end there has to be all the same.</summary>
    [Fact]
    public async Task AnEventWithoutAnEndIsReadUpToALimit()
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0));
        await using var app = builder.Build();
        app.UseWebSockets();
        app.Run(async http =>
        {
            using var socket = await http.WebSockets.AcceptWebSocketAsync();
            var part = new byte[64 * 1024];
            Array.Fill(part, (byte)' ');
            try
            {
                while (true)
                {
                    await socket.SendAsync(part, WebSocketMessageType.Text, endOfMessage: false, http.RequestAborted);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or WebSocketException)
            {
                // The other end read no further.
            }
        });
        await app.StartAsync(Ct);
        var client = new ClientWebSocket();
        await client.ConnectAsync(new Uri($"ws://{new Uri(app.Urls.First()).Authority}/"), Ct);
        await using var events = new NodeEventStream(client, most: 2 * 1024 * 1024);

        (await Should.ThrowAsync<IOException>(async () => await events.ReadAsync(Ct))).Message.ShouldBe("the node sent an event of more than 2 MB, which is not read");
    }
}

/// <summary>Answers each request with the bytes that the test has it answer, and ends the connection.</summary>
internal sealed class Stranger : IAsyncDisposable
{
    /// <summary>What it writes wherever it can.</summary>
    public const string Theirs = "Type 111 222 on SE1";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _ends = CancellationTokenSource.CreateLinkedTokenSource(Ct);
    private readonly Task _serves;

    /// <param name="answers">By the request's method and path; it writes the answer itself.</param>
    public Stranger(Func<string, Stream, Task> answers)
    {
        _listener.Start();
        _serves = Task.Run(async () =>
        {
            while (true)
            {
                _ = ServeAsync(await _listener.AcceptTcpClientAsync(_ends.Token), answers);
            }
        }, Ct);
    }

    private async Task ServeAsync(TcpClient tcp, Func<string, Stream, Task> answers)
    {
        using var _ = tcp;
        try
        {
            var stream = tcp.GetStream();
            var asked = (await ReadAsync(stream)).Split("\r\n")[0].Split(' ');
            await answers(string.Join(' ', asked.Take(2)), stream);
            tcp.Client.Shutdown(SocketShutdown.Send);
            // Read to the end, so that nothing of the answer is lost with a reset.
            while (await stream.ReadAsync(new byte[1024], _ends.Token) > 0)
            {
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
            // The other end read no further, or the test is over.
        }
    }

    public string Endpoint => $"127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";

    // One request, its body in chunks included.
    private async Task<string> ReadAsync(NetworkStream stream)
    {
        var seen = new StringBuilder();
        var buffer = new byte[8192];
        while (!seen.ToString().Contains("\r\n\r\n", StringComparison.Ordinal)
            || seen.ToString().Contains("chunked", StringComparison.OrdinalIgnoreCase) && !seen.ToString().EndsWith("0\r\n\r\n", StringComparison.Ordinal))
        {
            if (await stream.ReadAsync(buffer, _ends.Token) is not (> 0 and var read))
            {
                break;
            }
            seen.Append(Encoding.Latin1.GetString(buffer, 0, read));
        }
        return seen.ToString();
    }

    public async ValueTask DisposeAsync()
    {
        await _ends.CancelAsync();
        await _serves.ContinueWith(_ => { }, TaskScheduler.Default);
        _listener.Dispose();
        _ends.Dispose();
    }

    public static async Task WriteAsync(Stream to, string raw) => await to.WriteAsync(Encoding.Latin1.GetBytes(raw), Ct);

    /// <summary>An answer whose every text is <see cref="Theirs"/>: the name of its status, and the number and the sentence in it.</summary>
    public static Task AnswerAsync<T>(Stream to, int status, JsonTypeInfo<ResponseEnvelope<T>> type, T? response = default)
    {
        var body = JsonSerializer.Serialize(new ResponseEnvelope<T>(response, Theirs, 111222, response is not null), type);
        return WriteAsync(to, $"HTTP/1.1 {status} {Theirs}\r\nContent-Type: application/json\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\nConnection: close\r\n\r\n{body}");
    }

    public static NodeInfo Info(string name = "SE1") => new()
    {
        Unpaired = true, WireVersion = NodeWire.Version, Version = "", MachineName = "HOST", MachinePrefix = name, CanPair = true, LanPort = 47731,
        ProcessId = 0, StartedAt = default, DataFolder = "", SocketPath = "", Stream = "",
    };

    public static Task AnswerInfoAsync(Stream to, NodeInfo info) => AnswerAsync(to, 200, PilotJsonContext.Default.ResponseEnvelopeNodeInfo, info);
}
