using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The node's LAN port with machines it was paired with: all they say and are told is encrypted, the node knows each by its key and by nothing else, and an older
/// pilot on the same port is served as before. A client on loopback stands in for another machine, as in <see cref="LanTests"/>.
/// </summary>
public sealed class SealedLanTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly PairedTestMachine _laptop = new();

    public void Dispose() => _laptop.Dispose();

    private static CommandRequest Note(string text) => new() { Verb = Verbs.Note, Target = Verbs.NodeTarget, Args = [text], Who = "tests" };

    private static Task<NodeHarness> StartAsync() => NodeHarness.StartAsync(Ct, lanPort: PairedTestMachine.FreePort(), machine: "SE1");

    private NodeClient Connect(string endpoint, string held) => NodeClient.Remote(endpoint, held, "SE1", _laptop.Keys);

    private NodeClient Connect(NodeHarness node, string held) => Connect($"127.0.0.1:{node.Options.LanPort}", held);

    [Fact]
    public async Task NothingAPairedMachineSaysOrIsToldCanBeReadOnTheWay()
    {
        await using var node = await StartAsync();
        var held = await _laptop.PairWithAsync(node, "LE2");
        await using var relay = new RecordingRelay(node.Options.LanPort);
        using var paired = Connect(relay.Endpoint, held);
        const string Said = "a word that only the two of them know";
        var picture = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("a picture of something ", 20_000)));

        // A request, the event stream with what the request changed, and an upload and the download of it.
        (await paired.GetNodeAsync(Ct)).MachinePrefix.ShouldBe("SE1");
        await using (var events = await paired.OpenEventsAsync(null, null, Ct))
        {
            (await events.ReadAsync(Ct)).ShouldBeOfType<SnapshotEvent>();
            (await paired.SendAsync(Note(Said), Ct)).Success.ShouldBeTrue();
            while (await events.ReadAsync(Ct) is { } told)
            {
                if (told is NoteAddedEvent note)
                {
                    (note.Note.Text, note.Note.Who).ShouldBe((Said, "LE2/tests"));
                    break;
                }
            }
        }
        var kept = await paired.UploadAttachmentAsync(picture, "png", Ct);
        kept.Success.ShouldBeTrue(kept.Error);
        (await paired.GetAttachmentAsync(kept.Response.ShouldNotBeNull(), Ct)).Bytes.ShouldBe(picture);

        relay.Passed.Length.ShouldBeGreaterThan(2 * picture.Length);
        // Nothing shorter: among a million random bytes three given letters turn up by chance.
        foreach (var plain in new[] { "HTTP/1.1", "/api/v1", "machinePrefix", "snapshot", Said, "a picture of something" })
        {
            relay.Passed.ShouldNotContain(plain, Case.Insensitive, "it passed in the clear");
        }
    }

    [Fact]
    public async Task AMachineTheNodeDoesNotKnowSeesAndCommandsNothingNotEvenWithATokenThatIsGood()
    {
        await using var node = await StartAsync();
        var held = await _laptop.PairWithAsync(node, "LE2");
        var token = await PairedTestMachine.TokenAsync(node, "VM2");
        using var stranger = new PairedTestMachine();
        await stranger.Keys.ReadOrMakeAsync(Ct);
        using var asking = NodeClient.Remote($"127.0.0.1:{node.Options.LanPort}", held, "SE1", stranger.Keys);

        var told = await asking.GetNodeAsync(Ct);
        (told.MachinePrefix, told.Unpaired).ShouldBe(("SE1", true));
        (await Should.ThrowAsync<NotPairedException>(() => asking.OpenEventsAsync(null, null, Ct))).Message.ShouldBe(NodeClient.RefusedHeldGrant("SE1"));
        (await asking.SendAsync(Note("from a stranger"), Ct)).Error.ShouldBe(NodeClient.RefusedHeldGrant("SE1"));
        // A token that is good, for whoever comes over SSH, opens nothing from another machine, and is not ended by it either.
        (await asking.CompletePairingAsync("none", token, Ct)).Response.ShouldNotBeNull().Outcome.ShouldBe("unknown");

        node.State.Snapshot().Notes.ShouldBeEmpty();
        using var overSsh = NodeClient.Remote($"127.0.0.1:{node.Options.LanPort}", token);
        (await overSsh.SendAsync(Note("over SSH"), Ct)).Success.ShouldBeTrue();
        node.State.Snapshot().Notes.ShouldHaveSingleItem().Who.ShouldBe("VM2/tests");
    }

    [Fact]
    public async Task ARevokedMachineIsRefusedAtOnceOnTheConnectionItHas()
    {
        await using var node = await StartAsync();
        using var paired = Connect(node, await _laptop.PairWithAsync(node, "LE2"));
        (await paired.SendAsync(Note("before"), Ct)).Success.ShouldBeTrue();
        var grant = (await node.Client.GrantsAsync(Ct)).Response.ShouldNotBeNull().ShouldHaveSingleItem();
        (grant.Name, grant.Paired).ShouldBe(("LE2", true));

        (await node.Client.SendAsync(new CommandRequest { Verb = Verbs.RevokeGrant, Target = Verbs.NodeTarget, Args = [grant.Id], Who = "gui" }, Ct)).Success.ShouldBeTrue();

        (await paired.SendAsync(Note("after"), Ct)).Error.ShouldBe(NodeClient.RefusedHeldGrant("SE1"));
        node.State.Snapshot().Notes.ShouldHaveSingleItem().Text.ShouldBe("before");
    }

    [Fact]
    public async Task APairedNodeIsNeverTalkedToInTheClearWhateverAnswersAtItsAddress()
    {
        await using var node = await StartAsync();
        var held = await _laptop.PairWithAsync(node, "LE2");
        // What answers here is no paired node: an older pilot, or a machine that hopes to be told something in the clear.
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var heard = Task.Run(async () =>
            {
                using var connection = await listener.AcceptTcpClientAsync(Ct);
                var stream = connection.GetStream();
                var buffer = new byte[4096];
                var count = await stream.ReadAsync(buffer, Ct);
                await stream.WriteAsync("HTTP/1.1 400 Bad Request\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), Ct);
                return Encoding.Latin1.GetString(buffer, 0, count);
            }, Ct);
            using var paired = Connect(listener.LocalEndpoint.ToString().ShouldNotBeNull(), held);

            var refused = await Should.ThrowAsync<HttpRequestException>(() => paired.SendAsync(Note("a secret"), Ct));

            refused.GetBaseException().ShouldBeOfType<SealedRefusedException>().Message.ShouldStartWith("SE1 answered without encryption");
            refused.Message.ShouldStartWith("SE1 answered without encryption", customMessage: "whoever shows the message of what failed shows why");
            (await heard).ShouldNotContain("secret");
            listener.Pending().ShouldBeFalse("it was not tried again another way");
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task ANodeThatWasNeverPairedClosesAnEncryptedConnectionAndServesTheNext()
    {
        await using var never = await StartAsync();
        using var other = new PairedTestMachine();
        var elsewhere = PairedNode.Held((await other.Keys.ReadOrMakeAsync(Ct)).Public, DateTimeOffset.UtcNow);
        await _laptop.Keys.ReadOrMakeAsync(Ct);
        using var paired = Connect(never, elsewhere);

        (await Should.ThrowAsync<HttpRequestException>(() => paired.GetNodeAsync(Ct))).GetBaseException().ShouldBeOfType<SealedRefusedException>();

        File.Exists(Path.Combine(never.Options.DataFolder, "device-key.json")).ShouldBeFalse("being asked makes no key: only a pairing does");
        using var plain = NodeClient.Remote($"127.0.0.1:{never.Options.LanPort}");
        (await plain.GetNodeAsync(Ct)).MachinePrefix.ShouldBe("SE1");
    }

    [Fact]
    public async Task AConnectionThatBeginsLikeAnEncryptedOneAndIsNoneIsClosed()
    {
        await using var node = await StartAsync();
        await _laptop.PairWithAsync(node, "LE2");
        using var connection = new TcpClient();
        await connection.ConnectAsync(IPAddress.Loopback, node.Options.LanPort, Ct);

        await connection.GetStream().WriteAsync(new byte[1024], Ct);

        (await ReadToEndAsync(connection.GetStream())).ShouldBe(0, "nothing is said to it");
    }

    // Once so many connections are there that the node has not let in.
    private static async Task TakenAsync(LanPlaces places, int count)
    {
        for (var i = 0; i < 1000 && places.Taken != count; i++)
        {
            await Task.Delay(10, Ct);
        }
        places.Taken.ShouldBe(count);
    }

    private static async Task<int> ReadToEndAsync(NetworkStream stream)
    {
        var (count, buffer) = (0, new byte[1024]);
        try
        {
            while (await stream.ReadAsync(buffer, Ct) is > 0 and var read)
            {
                count += read;
            }
        }
        catch (IOException)
        {
            // Closed with some of what was sent not read: a reset.
        }
        return count;
    }

    [Fact]
    public async Task TheNodeStopsWithoutWaitingForConnectionsThatSayNothing()
    {
        var node = await StartAsync();
        try
        {
            using var paired = Connect(node, await _laptop.PairWithAsync(node, "LE2"));
            (await paired.GetNodeAsync(Ct)).MachinePrefix.ShouldBe("SE1");
            // One that has not said yet what it is, beside the paired client's, which is idle. It is the node's to close once the node has it: the system connects a client before that, and what
            // comes in the moment in which the node stops listening is closed by the end of its process, which this one here outlives.
            var places = node.App.Services.GetRequiredService<LanPlaces>();
            await TakenAsync(places, 0);
            using var silent = new TcpClient();
            await silent.ConnectAsync(IPAddress.Loopback, node.Options.LanPort, Ct);
            await TakenAsync(places, 1);

            var started = TimeProvider.System.GetTimestamp();
            await node.StopKeepingFolderAsync();

            TimeProvider.System.GetElapsedTime(started).ShouldBeLessThan(NodeHarness.StopCap, "the stop waited for a connection until it was cut off");
            (await ReadToEndAsync(silent.GetStream())).ShouldBe(0);
        }
        finally
        {
            TestDirs.DeleteTree(node.Folder);
        }
    }
}
