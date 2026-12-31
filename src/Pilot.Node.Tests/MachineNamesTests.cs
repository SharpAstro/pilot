using System.Collections.Concurrent;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Pilot.Commands;
using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>What a machine may be called, and what is shown of what a node says that this machine is not paired with.</summary>
[Collection(ClientGrantsCollection.Name)]
public sealed class MachineNamesTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("de1", "DE1")]
    [InlineData("SL123", "SL123")]
    [InlineData("SL1234", null)]
    [InlineData("DE945451", null)]
    [InlineData("DE", null)]
    [InlineData("D1", null)]
    [InlineData("DEX", null)]
    [InlineData("DE1 ", null)]
    [InlineData("DE1-2", null)]
    [InlineData("ÄÖ1", null)]
    [InlineData("DE\u0661", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void ANameIsTwoLettersAndUpToThreeDigitsSoThatACodeHasNoRoomInIt(string? said, string? name) => MachinePrefixes.Normalise(said).ShouldBe(name);

    [Fact]
    public void TextFromAnotherMachineIsShownWithoutWhatATerminalWouldActOn()
    {
        PlainText.Of("one\u001b[2J\ttwo\r\nthree\u009b\u202e.").ShouldBe("one\ttwo\r\nthree  .");
        // The colours of a build's log go as a whole; half of a sequence is a character like any other, and none comes about by what was taken out.
        PlainText.Of("\u001b[1;31merror\u001b[0m: \u001b\u001b[31m[2J \u001b[31").ShouldBe("error:  [2J  [31");
        PlainText.Row("one\u001b[2J\ttwo\r\nthree\u009b\u202e.").ShouldBe("one two  three  .");
        foreach (var words in new[] { "one two", "Grüße 日本 😀 · …", "" })
        {
            PlainText.Row(words).ShouldBeSameAs(words);
        }
        PlainText.Of($"{'\u001b'}]0;title\u0007 \u001bc").ShouldBe(" ]0;title   c");
        PlainText.Line(" one\r\ntwo\u2028three ").ShouldBe("one two three");
        PlainText.Line(new string('x', 50), 10).ShouldBe("xxxxxxxxxx...");
        // A line end is one that ends a line: by itself it has what follows written over what stands there.
        PlainText.Of("ok: 3 files\rno\r\n\r\r\n").ShouldBe("ok: 3 files no\r\n \r\n");
        // What is not seen itself and does nothing to the rest stays, such as what makes one emoji of two.
        PlainText.Of("Grüße, 日本 😀 👩\u200d💻 \ufeffa\u00adb").ShouldBe("Grüße, 日本 😀 👩\u200d💻 \ufeffa\u00adb");
        PlainText.Of("a\u200eb\u200fc\u061cd\u2067e\u2069").ShouldBe("a b c d e ");
    }

    [Fact]
    public void ALineThatIsApprovedByReadingItHasNothingInItThatIsNotSeen()
    {
        PlainText.IsAllSeen("git log --format=\"%h\" -- 'Grüße.md' 日本 😀 e\u0301 € ~").ShouldBeTrue();
        PlainText.IsAllSeen("").ShouldBeTrue();
        foreach (var hidden in new[] { 0x07, 0x09, 0x0A, 0xA0, 0xAD, 0x034F, 0x061C, 0x115F, 0x180E, 0x2003, 0x200B, 0x200D, 0x2028, 0x202E, 0x2060, 0x2800, 0x3000, 0x3164, 0xE000, 0xFE0F, 0xFEFF, 0xFFA0, 0xE0041, 0xE0101 })
        {
            PlainText.IsAllSeen($"a{char.ConvertFromUtf32(hidden)}b").ShouldBeFalse($"U+{hidden:X4}");
        }
        PlainText.IsAllSeen("a\ud83db").ShouldBeFalse("half of a pair");
    }

    /// <summary>A node that this machine knows nothing of: it says of itself what the test has it say, refuses every ask with the test's words, and keeps what it was asked.</summary>
    private sealed class Stranger : IAsyncDisposable
    {
        private readonly WebApplication _app;

        private Stranger(string prefix, string host, string refusal)
        {
            var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0));
            _app = builder.Build();
            var info = new NodeInfo
            {
                Unpaired = true, WireVersion = NodeWire.Version, Version = "", MachineName = host, MachinePrefix = prefix, CanPair = true, LanPort = 47731,
                ProcessId = 0, StartedAt = default, DataFolder = "", SocketPath = "", Stream = "",
            };
            _app.Run(async http =>
            {
                Asked.Enqueue($"{http.Request.Method} {http.Request.Path}");
                if (http.Request.Path == NodeWire.NodeRoute)
                {
                    await http.Response.WriteAsJsonAsync(ResponseEnvelope<NodeInfo>.Ok(info), PilotJsonContext.Default.ResponseEnvelopeNodeInfo, cancellationToken: http.RequestAborted);
                    return;
                }
                http.Response.StatusCode = 409;
                await http.Response.WriteAsJsonAsync(ResponseEnvelope<GrantTicket>.Fail(refusal, 409), PilotJsonContext.Default.ResponseEnvelopeGrantTicket, cancellationToken: http.RequestAborted);
            });
        }

        public static async Task<Stranger> StartAsync(string prefix, string host = "HOST", string refusal = "no")
        {
            var stranger = new Stranger(prefix, host, refusal);
            await stranger._app.StartAsync(Ct);
            return stranger;
        }

        public string Endpoint => new Uri(_app.Urls.First()).Authority;

        public ConcurrentQueue<string> Asked { get; } = new();

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync(CancellationToken.None);
            await _app.DisposeAsync();
        }
    }

    [Fact]
    public async Task OfANodeThatNothingIsHeldForOnlyWhoItIsAndAPairingAreAsked()
    {
        await using var stranger = await Stranger.StartAsync("SE1");
        using var client = NodeClient.Remote(stranger.Endpoint);

        (await client.GetNodeAsync(Ct)).MachinePrefix.ShouldBe("SE1");
        (await client.AskPairingAsync("DE1", bothWays: true, Ct)).Success.ShouldBeFalse();
        await client.ShowPairingKeyAsync("a1", [1, 2, 3], Ct);
        await client.GrantTicketAsync("a1", Ct);
        string[] pairing = ["GET /api/v1/node", "POST /api/v1/grants", "POST /api/v1/grants/a1/key", "GET /api/v1/grants/a1"];
        stranger.Asked.ShouldBe(pairing);

        var said = await client.SendAsync(new CommandRequest { Verb = Verbs.Say, Target = "session/x", Args = ["for SE1 only"], Who = "cli" }, Ct);
        (said.StatusCode, said.Error).ShouldBe((403, $"this machine is not paired with the node at {stranger.Endpoint}, so nothing was sent to it: pilot connect {stranger.Endpoint} pairs the two"));
        (await client.UploadAttachmentAsync([1, 2, 3], "png", Ct)).Success.ShouldBeFalse();
        (await client.TellFleetAsync(new FleetWord { Paired = [], TakenOut = [] }, Ct)).Success.ShouldBeFalse();
        (await client.GetTranscriptAsync("a session", -1, Ct)).StatusCode.ShouldBe(403);
        await Should.ThrowAsync<NotPairedException>(client.GetSessionsAsync(Ct));
        await Should.ThrowAsync<NotPairedException>(client.OpenEventsAsync(null, null, Ct));

        string.Join(", ", stranger.Asked).ShouldBe(string.Join(", ", pairing), "nothing else has left this machine");
    }

    [Fact]
    public async Task WhatANodeSaysInTheClearIsShownAsPlainTextAndItsNameOnlyWhenItIsOne()
    {
        await using var stranger = await Stranger.StartAsync("SE1 shows 111 222 too? [y/N] \u001b[8m", host: "HOST\u001b[2J");
        using var client = NodeClient.Remote(stranger.Endpoint);

        var info = await client.GetNodeAsync(Ct);

        (info.MachinePrefix, info.CallsItself, info.MachineName).ShouldBe(("", "", ""));
        HeldGrants.NameOf(info).ShouldBeNull();
    }

    [Theory]
    [InlineData("SE1 shows 111 222 too? [y/N] \u001b[8m", "gives no name (two letters and a number of up to three digits, as in DE1), so it is not paired with")]
    [InlineData("SE1", "refused: SE1 did not begin a pairing: ")]
    public async Task PilotConnectPrintsNothingThatItWrote(string name, string said)
    {
        await using var stranger = await Stranger.StartAsync(name, refusal: "no\u001b[2J\r\nType 111 222 on SE1");
        await using var own = await NodeHarness.StartAsync(Ct, machine: "DE1");
        Environment.SetEnvironmentVariable("PILOT_CLIENT_GRANTS", Path.Combine(own.Options.DataFolder, "client-grants.json"));
        try
        {
            var output = new StringWriter();
            var exit = await PilotCommand.InvokeCoreAsync(["connect", stranger.Endpoint, "--node-socket", own.SocketPath], own.Options.DataFolder, output, output, "cli", bySession: true, console: false, Ct,
                agent: false, prompt: new StringReader("123456"));

            exit.ShouldBe(1);
            output.ToString().ShouldContain(said);
            output.ToString().ShouldNotContain("\u001b");
            output.ToString().ShouldNotContain("111 222");
            own.State.Cards(openOnly: true).ShouldNotContain(c => c.Kind == CardKinds.PairCode, "no pairing has begun, so there is no code to type anywhere");
        }
        finally
        {
            Environment.SetEnvironmentVariable("PILOT_CLIENT_GRANTS", null);
        }
    }
}
