using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Console.Lib;
using DIR.Lib;
using LAN.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Commands;
using Pilot.Contracts;
using SharpAstro.Png;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// The windows and the nodes this machine was paired with: such a node is watched and commanded encrypted, and in no other way, also by a window that was open before the
/// pairing. The Fleet and Settings pages say which nodes are encrypted, and offer to pair one that is not commanded.
/// </summary>
public sealed class PairedFleetTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string There = "10.0.0.9:47731";

    /// <summary>What is held for a node this machine was paired with.</summary>
    internal static readonly string Pairing = PairingWithSomebody();

    private readonly string _folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "p2t", "pf-" + Guid.NewGuid().ToString("N")[..8])).FullName;

    private HeldGrants Store => new(Path.Combine(_folder, "client-grants.json"));

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    internal static string PairingWithSomebody()
    {
        using var key = LanDeviceKey.Create();
        return PairedNode.Held(key.Public, Live.At);
    }

    private static NodeInfo Info(string prefix, bool? canPair = null) => new()
    {
        WireVersion = 1, Version = "2.0.9", MachineName = "DESKTOP-7", MachinePrefix = prefix, ProcessId = 1, StartedAt = Live.At, DataFolder = "/d", SocketPath = "/s", Stream = "s-" + prefix, CanPair = canPair,
    };

    private static NodeSummary Here => new() { Connected = true, Status = "live", Stream = "s-DE1", Node = Info("DE1") };

    private static async Task Until(Func<bool> condition)
    {
        // Waits on a timer with a deadline of ten seconds, never on the CPU.
        for (var i = 0; i < 1000 && !condition(); i++)
        {
            await Task.Delay(10, Ct);
        }
        condition().ShouldBeTrue();
    }

    [Fact]
    public void WhatIsSaidOfAConnectThatIsOverIsWhatCameOfItAndNotWhereItsCardsWere()
    {
        FleetCommands.Paired("asked 10.0.0.5:47731 as me: a card rings on SE1\r\npaired both ways: commands go to SE1\r\n").ShouldBe("paired both ways: commands go to SE1");
        FleetCommands.Paired("refused: another ask waits").ShouldBe("refused: another ask waits");
        FleetCommands.Paired("").ShouldBe("");
    }

    [Fact]
    public async Task ANodePairedWhileTheWindowIsOpenIsWatchedEncryptedFromThenOnAndInNoOtherWay()
    {
        var node = new FakeNode();
        var (made, ended) = (new List<string?>(), new List<CancellationToken>());
        await using var watch = new FleetWatch((endpoint, held) =>
        {
            made.Add(held?.Token);
            return new NodeFeed((since, stream, stop) => { ended.Add(stop); return node.Open(since, stream, stop); }, endpoint, TimeSpan.FromMilliseconds(20));
        });
        void Know(params HeldGrant[] held)
        {
            watch.KnowHeld(new HeldView(held));
            watch.Know([(There, "SE1 DESKTOP-7", "SE1")]);
        }

        Know();
        await node.Opened(1).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Know(new HeldGrant("SE1", There, "a-token"));
        made.ShouldBe([null], "watching needs no token, so one makes no difference to it");

        Know(new HeldGrant("SE1", There, Pairing));
        await node.Opened(2).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        made.ShouldBe([null, Pairing]);
        ended[0].IsCancellationRequested.ShouldBeTrue("what the window sent in the clear until now has ended");
        watch.Screen("node.sock", Here, (_, _) => true, [], Live.At).Lines.Select(l => l.Where).ShouldBe(["node.sock", There]);
        Know(new HeldGrant("SE1", There, Pairing));
        made.Count.ShouldBe(2);

        Know();
        made.ShouldBe([null, Pairing, null], "forgotten, it is watched as anyone on the LAN may watch it");
    }

    [Fact]
    public async Task ANodeWhoseNameComesOnlyWithItsAnswerIsWatchedEncryptedOnceItIsKnown()
    {
        var node = new FakeNode();
        var feeds = new List<(NodeFeed Feed, string? Held)>();
        await using var watch = new FleetWatch((endpoint, held) =>
        {
            feeds.Add((new NodeFeed(node.Open, endpoint, TimeSpan.FromMilliseconds(20), nodeInfo: _ => Task.FromResult(Info("SE1"))), held?.Token));
            return feeds[^1].Feed;
        });
        // It was paired at another address, and nothing announces who is at this one.
        watch.KnowHeld(new HeldView([new HeldGrant("SE1", "10.0.0.1:47731", Pairing)]));
        watch.Know([(There, (string?)null)]);
        await node.Opened(1).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await node.SendApplied(Live.Snapshot(1, "s-SE1"));
        await Until(() => feeds[0].Feed.Node is not null);

        // At every look, before the new feed has heard anything as well as after.
        for (var look = 0; look < 3; look++)
        {
            watch.Know([(There, (string?)null)]);
        }

        feeds.Select(f => f.Held).ShouldBe([null, Pairing]);
    }

    [Fact]
    public void WhatIsHeldForOneNodeIsNotAskedOfAnotherThatHasItsAddressNow()
    {
        var se1 = new HeldGrant("SE1", There, Pairing);
        var view = new HeldView([se1]);

        view.Find(There, null).ShouldBe(se1);
        view.Find("10.0.0.5:47731", "se1").ShouldBe(se1);
        view.Find(There, "DE2").ShouldBeNull();
        // Its address is watched as the node's that announces itself there, and only as that one's.
        HeldView.Known([se1], [new LanNode(There, "DE2 DESKTOP-8", "DE2")]).ShouldBe([(There, "DE2 DESKTOP-8", "DE2")]);
        HeldView.Known([se1], []).ShouldBe([(There, null, "SE1")]);
    }

    [Fact]
    public async Task WhoeverElseIsAtAPairedNodesAddressIsToldNothingInTheClearAndTheRowSaysSo()
    {
        await using var stranger = new Stranger();
        await Store.Keys.ReadOrMakeAsync(Ct);
        Store.SavePaired("SE1", stranger.Endpoint, Pairing);
        var held = new HeldView(Store.Entries);
        await using var watch = new FleetWatch((endpoint, grant) => FleetWatch.OfItsOwn(endpoint, grant, Store));
        watch.KnowHeld(held);
        watch.Know(HeldView.Known(held.Entries, []));
        FleetLine Line() => watch.Screen("node.sock", Here, held.Holds, held.Entries, Live.At).Lines.Single(l => l.Where == stranger.Endpoint);

        await Until(() => Line().Refused is not null);

        Line().State.ShouldStartWith("SE1 answered without encryption");
        (Line().EncryptedWord, Line().ConnectWord).ShouldBe(("encrypted", "Pair again"));
        using var here = NodeClient.Remote("127.0.0.1:1");
        using var clients = new FleetClients(here, _ => true, store: Store);
        var command = new CommandRequest { Verb = Verbs.Note, Target = Verbs.NodeTarget, Args = ["a secret"], Who = "gui" };
        var refused = await Should.ThrowAsync<HttpRequestException>(() =>
            clients.For(new NodeMark(stranger.Endpoint, stranger.Endpoint, "SE1", Here: false) { HeldName = "SE1" }).ShouldNotBeNull().SendAsync(command, Ct));
        refused.Message.ShouldContain("SE1 answered without encryption", customMessage: "a page shows the message of what failed");
        stranger.Heard.ShouldNotBeEmpty();
        stranger.Heard.ShouldAllBe(bytes => bytes.Length > 0 && bytes[0] == SealedConnection.FirstByte);
        stranger.Heard.ShouldAllBe(bytes => !Encoding.Latin1.GetString(bytes).Contains("HTTP", StringComparison.Ordinal));
    }

    private static readonly SshNode Vm1 = new("VM1", "me@vm1", 47731, 50123);

    /// <summary>The Fleet page of a window on DE1: a paired node, one held by a token over SSH, and two that are only watched, of which one has an older pilot.</summary>
    private static async Task<(FleetWatch Watch, FleetScreen Screen)> FleetAsync()
    {
        HeldGrant[] held = [new("SE1", "10.0.0.1:47731", Pairing), new("VM1", Vm1.Local, "tok")];
        var infos = new Dictionary<string, NodeInfo>
        {
            ["10.0.0.1:47731"] = Info("SE1", canPair: true), ["10.0.0.3:47731"] = Info("LE1"), [Vm1.Local] = Info("VM1", canPair: true), ["10.0.0.4:47731"] = Info("NA1", canPair: true),
        };
        var nodes = infos.Keys.ToDictionary(e => e, _ => new FakeNode());
        var watch = new FleetWatch(e => new NodeFeed(nodes[e].Open, e, TimeSpan.FromMilliseconds(20), nodeInfo: _ => Task.FromResult(infos[e])));
        watch.KnowSsh([Vm1]);
        watch.KnowHeld(new HeldView(held));
        watch.Know(HeldView.Known(held, [new LanNode("10.0.0.3:47731", "LE1 DESKTOP-7", "LE1"), new LanNode("10.0.0.4:47731", "NA1 DESKTOP-7", "NA1")], [Vm1]));
        foreach (var (endpoint, node) in nodes)
        {
            await node.Opened(1).WaitAsync(TimeSpan.FromSeconds(10), Ct);
            await node.SendApplied(Live.Snapshot(1, infos[endpoint].Stream));
        }
        FleetScreen Screen() => watch.Screen("node.sock", Here, new HeldView(held).Holds, held, Live.At);
        await Until(() => Screen().Lines.All(l => l.Connected && l.HeldName is not null || l.Here));
        return (watch, Screen());
    }

    [Fact]
    public async Task ARowSaysThatItsNodeIsEncryptedAndOffersToPairOneThatIsOnlyWatched()
    {
        var (watch, screen) = await FleetAsync();
        await using var _ = watch;

        screen.Lines.Select(l => (l.Machine.Split(' ')[0], l.EncryptedWord, l.ConnectWord)).ShouldBe(
        [
            ("DE1", null, null),
            ("SE1", "encrypted", null),
            ("LE1", null, "Connect"),
            ("NA1", null, "Connect"),
            ("VM1", null, null),
        ]);
        screen.Lines[1].ToDumpLine().ShouldContain("can command (encrypted)");
        screen.Lines[4].ToDumpLine().ShouldNotContain("encrypted");

        var asked = new List<string>();
        using var vessel = new RgbaImageRenderer(1, 1);
        var fleet = new PilotChrome<RgbaImage>(vessel, new SessionsView<RgbaImage>(vessel)).Fleet;
        fleet.OnConnect = line => { asked.Add(line.HeldName ?? ""); return Task.FromResult<string?>("not now"); };
        var arranged = Layout.Engine.Arrange(fleet.Tree(screen), new Rect<int>(0, 0, 240, 80), CellMeasureContext.PixelAuthored);
        CellLayout.Describe(arranged).ShouldContain("10.0.0.1:47731 · encrypted");
        string[] connects = [.. arranged.Select(a => a.Node.Hit).OfType<HitResult.ButtonHit>().Select(b => b.Action).Where(a => a.EndsWith(":connect", StringComparison.Ordinal))];
        connects.ShouldBe(["fleet:10.0.0.3:47731:connect", "fleet:10.0.0.4:47731:connect"]);
        var pair = arranged.First(a => a.Node.Hit is HitResult.ButtonHit { Action: "fleet:10.0.0.4:47731:connect" });
        CellLayout.HitTest(arranged, pair.Bounds.X + 1, pair.Bounds.Y);
        asked.ShouldBe(["NA1"]);
    }

    [Fact]
    public void ATokenThatWasRefusedOverSshStaysRefusedUntilAnotherIsHeld()
    {
        Store.SaveNamed("VM1", Vm1.Local, "a-token");
        using var here = NodeClient.Remote("127.0.0.1:1");
        using var clients = new FleetClients(here, _ => true, store: Store);
        var node = new NodeMark(Vm1.Local, Vm1.Local, "VM1", Here: false) { HeldName = "VM1" };

        clients.NoteRefusal(node, ResponseEnvelope<int>.Fail("unauthorized", 401)).ShouldBeTrue();
        clients.Refresh();
        clients.CanSteer(node).ShouldBeFalse("the token held is the one that was refused");

        Store.SaveNamed("VM1", Vm1.Local, "another-token");
        clients.Refresh();
        clients.CanSteer(node).ShouldBeTrue();
    }

    /// <summary>
    /// The words and the Connect button stand clear of what is beside them, narrow and wide. The frames are written where the other Fleet captures are
    /// (PILOT_TEST_CAPTURE_DIR, or a GUI job's PILOT_JOB_ARTIFACTS).
    /// </summary>
    [Theory]
    [InlineData(760, false)]
    [InlineData(1280, false)]
    [InlineData(1600, true)]
    public async Task ThePageWithPairedAndUnpairedNodesNeverDrawsTextOverText(int width, bool night)
    {
        const int height = 900;
        var (watch, screen) = await FleetAsync();
        await using var _ = watch;
        using var renderer = new RgbaImageRenderer((uint)width, height);
        var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
        chrome.Fleet.OnConnect = _ => Task.FromResult<string?>(null);
        chrome.Night.On = night;
        chrome.Show(PilotPage.Fleet);

        // Twice, as a window does: the columns are fitted to the width the frame before knew.
        chrome.Render(new SessionsScreen([], "test", Live.At), null, null, null, screen, new RectF32(0, 0, width, height));
        chrome.Render(new SessionsScreen([], "test", Live.At), null, null, null, screen, new RectF32(0, 0, width, height));

        var arranged = Layout.Engine.Arrange(chrome.Fleet.Tree(screen), new Rect<float>(0, 0, width, height), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f));
        TextOverlap.Faults(arranged).ShouldBeEmpty();

        if ((Environment.GetEnvironmentVariable("PILOT_TEST_CAPTURE_DIR") ?? Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS")) is { Length: > 0 } capture)
        {
            Directory.CreateDirectory(capture);
            File.WriteAllBytes(Path.Combine(capture, $"fleet-paired-{(night ? "night" : "standard")}-{width}.png"), PngWriter.Encode(renderer.Surface.Pixels, width, height));
        }
    }

    /// <summary>What has a paired node's address now and is not that node: it keeps what each connection sends first, and answers as an HTTP server does.</summary>
    private sealed class Stranger : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _running;

        public Stranger()
        {
            _listener.Start();
            Endpoint = _listener.LocalEndpoint.ToString().ShouldNotBeNull();
            _running = Task.Run(RunAsync);
        }

        public string Endpoint { get; }

        public ConcurrentQueue<byte[]> Heard { get; } = new();

        private async Task RunAsync()
        {
            var buffer = new byte[4096];
            while (!_stop.IsCancellationRequested)
            {
                try
                {
                    using var connection = await _listener.AcceptTcpClientAsync(_stop.Token);
                    var stream = connection.GetStream();
                    var count = await stream.ReadAsync(buffer, _stop.Token);
                    Heard.Enqueue(buffer[..count]);
                    await stream.WriteAsync("HTTP/1.1 400 Bad Request\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), _stop.Token);
                }
                catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException)
                {
                    // That one is over; the next is told the same.
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Stop();
            await _running;
            _stop.Dispose();
        }
    }
}
