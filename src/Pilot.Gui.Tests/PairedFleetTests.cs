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
/// pairing. The Fleet and Settings pages say which nodes are encrypted. One it is not paired with is a row on the Fleet page that offers to pair the two, and nothing else.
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

    private static NodeInfo Info(string prefix) => new()
    {
        WireVersion = 1, Version = "2.0.9", MachineName = "DESKTOP-7", MachinePrefix = prefix, ProcessId = 1, StartedAt = Live.At, DataFolder = "/d", SocketPath = "/s", Stream = "s-" + prefix,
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
    public void WhatIsSaidOfAConnectThatIsOverIsWhatCameOfItAndNotWhatWasToBeTyped()
    {
        FleetCommands.Paired("asked SE1 at 10.0.0.5:47731: type 945 451 there\r\npaired both ways: commands go to SE1\r\n").ShouldBe("paired both ways: commands go to SE1");
        FleetCommands.Paired("refused: another ask waits").ShouldBe("refused: another ask waits");
        FleetCommands.Paired("").ShouldBe("");
    }

    [Fact]
    public async Task ANodePairedWhileTheWindowIsOpenIsWatchedFromThenOnAndUntilItIsForgotten()
    {
        var node = new FakeNode();
        var (made, ended) = (new List<string>(), new List<CancellationToken>());
        await using var watch = new FleetWatch((endpoint, held) =>
        {
            if (held is null)
            {
                return null;
            }
            made.Add(held.Token);
            return new NodeFeed((since, stream, stop) => { ended.Add(stop); return node.Open(since, stream, stop); }, endpoint, TimeSpan.FromMilliseconds(20));
        });
        var raised = 0;
        watch.Changed += () => raised++;
        (string Where, bool Unpaired)[] Rows() => [.. watch.Screen("node.sock", Here, (_, _) => made.Count > 0, [], Live.At).Lines.Skip(1).Select(l => (l.Where, l.Unpaired))];
        void Know(params HeldGrant[] held)
        {
            watch.KnowHeld(new HeldView(held));
            watch.Know([(There, "SE1 DESKTOP-7", "SE1")]);
        }

        Know();
        made.ShouldBeEmpty("nothing is held for it");
        Rows().ShouldBe([(There, true)]);
        (raised, watch.Feeds("node.sock", new NodeFeed(node.Open, "node.sock"), Live.At).Count).ShouldBe((1, 1), "its row is drawn once it is known, and it is on no other page");

        var before = watch.Version;
        Know(new HeldGrant("SE1", There, Pairing));
        await node.Opened(1).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        made.ShouldBe([Pairing]);
        Rows().ShouldBe([(There, false)]);
        (raised, watch.Version).ShouldBe((2, before + 1));
        Know(new HeldGrant("SE1", There, Pairing));
        (made.Count, raised).ShouldBe((1, 2), "a look that finds nothing new changes nothing");

        Know();
        ended.ShouldHaveSingleItem().IsCancellationRequested.ShouldBeTrue("forgotten, it is asked nothing more");
        Rows().ShouldBe([(There, true)]);
        watch.Know(HeldView.Known([], []));
        Rows().ShouldBeEmpty("heard no more, it is none to pair with");
    }

    /// <summary>The rule itself is the window's own, whatever a test's feeds do: nothing is asked of a node that nothing is held for.</summary>
    [Fact]
    public async Task AWindowAsksNothingOfANodeThatNothingIsHeldFor()
    {
        await using var stranger = new Stranger();
        await using var watch = new FleetWatch();

        watch.Know([(stranger.Endpoint, "SE1 DESKTOP-7", "SE1")]);

        var row = watch.Screen("node.sock", Here, (_, _) => throw new InvalidOperationException("no node that is not paired is asked about"), [], Live.At).Lines[^1];
        (row.Unpaired, row.Machine, row.Where, row.Account, row.State, row.ConnectWord, row.CanForget)
            .ShouldBe((true, "SE1 · DESKTOP-7", stranger.Endpoint, "not paired", "pair to see and command each other", "Pair", false));
        row.ToDumpLine().ShouldBe($"SE1 · DESKTOP-7 | {stranger.Endpoint} | not paired: pair to see and command each other");
        await using var here = new NodeFeed(new FakeNode().Open, "node.sock");
        watch.Feeds("node.sock", here, Live.At).Select(f => f.Mark.Where).ShouldBe(["node.sock"]);
        stranger.Heard.ShouldBeEmpty();
    }

    [Fact]
    public async Task ThePageNeverOffersToPairThisMachineWithItselfNorANodeTwice()
    {
        await using var watch = new FleetWatch();
        string[] Rows(string where, NodeSummary here) => [.. watch.Screen(where, here, (_, _) => false, [], Live.At).Lines.Skip(1).Select(l => l.Where)];
        var own = $"DE1 {Environment.MachineName}";
        watch.Know(
        [
            ("10.0.0.1:47731", own, "DE1"), ("10.0.0.2:47731", own, "DE1"), ("10.0.0.3:47731", "SE1 DESKTOP-7", "SE1"), ("10.0.0.4:47731", "se1 desktop-7", "SE1"),
            ("10.0.0.5:47731", "SE2 DESKTOP-7", "SE2"), ("10.0.0.6:47731", $"WS1 {Environment.MachineName}", "WS1"),
        ]);
        var here = Here with { Node = Info("DE1") with { MachineName = Environment.MachineName } };

        // A node of its own name on this computer (in WSL, say) is another one, and SE2 only has its computer's name in common with SE1.
        Rows("node.sock", here).ShouldBe(["10.0.0.3:47731", "10.0.0.5:47731", "10.0.0.6:47731"]);
        // Before this window's node has said who it is, and in a window on another machine's node, this computer's name is all there is to go by.
        Rows("node.sock", here with { Node = null }).ShouldBe(["10.0.0.3:47731", "10.0.0.5:47731"]);
        Rows("10.0.0.3:47731", Here with { Node = Info("SE1") }).ShouldBe(["10.0.0.5:47731"]);
    }

    /// <summary>A computer's name with as many digits as a code has is not shown, and tells its machine from another all the same.</summary>
    [Fact]
    public async Task ThePageKnowsThisMachineAndTellsTwoApartByAComputersNameThatItDoesNotShow()
    {
        await using var watch = new FleetWatch();
        watch.Know([("10.0.0.1:47731", "DE1 ip-10-0-135-122", "DE1"), ("10.0.0.2:47731", "SE1 ip-10-0-135-123", "SE1"), ("10.0.0.3:47731", "SE1 ip-10-0-135-124", "SE1"), ("10.0.0.4:47731", "NA1 type 111 222 there", "NA1")]);

        var lines = watch.Screen("node.sock", Here with { Node = Info("DE1") with { MachineName = "ip-10-0-135-122" } }, (_, _) => false, [], Live.At).Lines.Skip(1).ToArray();

        lines.Select(l => (l.Where, l.Machine)).ShouldBe([("10.0.0.2:47731", "SE1"), ("10.0.0.3:47731", "SE1"), ("10.0.0.4:47731", "NA1")]);
    }

    /// <summary>What a paired node calls itself has changed: it still lets this machine in, so it stays, and is not dropped and found again at every look.</summary>
    [Fact]
    public async Task APairedNodeWithANewNameKeepsItsFeedWhileItLetsThisMachineIn()
    {
        var node = new FakeNode();
        var feeds = new List<NodeFeed>();
        await using var watch = new FleetWatch((endpoint, held) =>
        {
            if (held is null)
            {
                return null;
            }
            feeds.Add(new NodeFeed(node.Open, endpoint, TimeSpan.FromMilliseconds(20), nodeInfo: _ => Task.FromResult(Info("SE9"))));
            return feeds[^1];
        });
        var se1 = new HeldGrant("SE1", There, Pairing);
        watch.KnowHeld(new HeldView([se1]));
        watch.Know(HeldView.Known([se1], []));
        await node.Opened(1).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await node.SendApplied(Live.Snapshot(1, "s-SE9"));
        await Until(() => feeds[0].Node is not null && feeds[0].Reach.Connected);

        for (var look = 0; look < 3; look++)
        {
            watch.Know(HeldView.Known([se1], []));
        }

        feeds.Count.ShouldBe(1);
        watch.Screen("node.sock", Here, new HeldView([se1]).Holds, [se1], Live.At).Lines[^1].ToDumpLine().ShouldStartWith("SE9 · DESKTOP-7 | " + There + " | live");
        watch.KnowHeld(HeldView.None);
        watch.Know([(There, (string?)null)]);
        watch.Screen("node.sock", Here, (_, _) => false, [], Live.At).Lines[^1].Unpaired.ShouldBeTrue("and until it is forgotten");
    }

    /// <summary>A node that takes this machine's grant back shows it nothing from then on: not its last words either.</summary>
    [Fact]
    public async Task WhatANodeShowedIsGoneFromEveryPageOnceItLetsThisMachineInNoMore()
    {
        var node = new FakeNode();
        await using var watch = new FleetWatch((endpoint, _) => new NodeFeed(node.Open, endpoint, TimeSpan.FromMilliseconds(20), nodeInfo: _ => Task.FromResult(Info("SE1"))));
        var se1 = new HeldGrant("SE1", There, Pairing);
        watch.KnowHeld(new HeldView([se1]));
        watch.Know(HeldView.Known([se1], []));
        await using var own = new NodeFeed(new FakeNode().Open, "node.sock");
        FleetLine Line() => watch.Screen("node.sock", Here, (_, _) => true, [se1], Live.At).Lines[^1];
        IEnumerable<string> Sessions() => watch.Pages("node.sock", own, new NodeFilter(), Live.At).Sessions.Lines.Select(l => l.Name);
        await node.Opened(1).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await node.SendApplied(Live.Snapshot(1, "s-SE1", Live.Row("a1b2c3d4", "se1-fix", SessionState.Working)));
        await Until(() => Line().Connected && Line().HeldName is not null);
        Sessions().ShouldBe(["se1-fix"]);

        // Away for a moment, it keeps its last words.
        node.Refuse = new IOException("connection refused");
        node.Close();
        await Until(() => Line().LastKnown);
        Sessions().ShouldBe(["se1-fix"]);

        node.Refuse = new System.Net.WebSockets.WebSocketException("the server refused", new NotPairedException("SE1 no longer lets this machine in: pair the two again"));
        await Until(() => Line().Refused is not null);

        (Line().LastKnown, Line().ConnectWord, Line().CanForget).ShouldBe((false, "Pair again", true));
        Line().State.ShouldBe("SE1 no longer lets this machine in: pair the two again; retrying every 0s");
        Line().Machine.ShouldBe(There, "it has said nothing that this window still knows");
        Sessions().ShouldBeEmpty();
    }

    /// <summary>Every retry of a node that lets this machine in no more says so anew, and whoever looks in the middle of that finds it said still.</summary>
    [Fact]
    public async Task ANodeThatLetsThisMachineInNoMoreIsAtNoTimeShownWithoutSayingSo()
    {
        var node = new FakeNode { Refuse = new System.Net.WebSockets.WebSocketException("the server refused", new NotPairedException("SE1 no longer lets this machine in: pair the two again")) };
        var seen = new System.Collections.Concurrent.ConcurrentQueue<string?>();
        NodeFeed? feed = null;
        // The feed reads its clock while it says that it was refused.
        await using var own = new NodeFeed(node.Open, There, TimeSpan.FromMilliseconds(1), clock: () =>
        {
            seen.Enqueue(Volatile.Read(ref feed)?.Summary(Live.At).Refused);
            return Live.At;
        });
        Volatile.Write(ref feed, own);
        own.Start();

        await node.Opened(4).WaitAsync(TimeSpan.FromSeconds(10), Ct);

        // The first time it had nothing to say yet.
        var said = seen.Skip(1).ToArray();
        said.Length.ShouldBeGreaterThanOrEqualTo(2);
        said.ShouldAllBe(refused => refused == "SE1 no longer lets this machine in: pair the two again");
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
        await using var watch = new FleetWatch((endpoint, grant) => FleetWatch.OfItsOwn(endpoint, grant.ShouldNotBeNull(), Store));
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

    /// <summary>The Fleet page of a window on DE1: a paired node, one that was paired over SSH, and two that it is not paired with.</summary>
    private static async Task<(FleetWatch Watch, FleetScreen Screen)> FleetAsync()
    {
        HeldGrant[] held = [new("SE1", "10.0.0.1:47731", Pairing), new("VM1", Vm1.Local, PairingWithSomebody())];
        var infos = new Dictionary<string, NodeInfo> { ["10.0.0.1:47731"] = Info("SE1"), [Vm1.Local] = Info("VM1") };
        var nodes = infos.Keys.ToDictionary(e => e, _ => new FakeNode());
        var watch = new FleetWatch((e, grant) => grant is null ? null : new NodeFeed(nodes[e].Open, e, TimeSpan.FromMilliseconds(20), nodeInfo: _ => Task.FromResult(infos[e])));
        watch.KnowSsh([Vm1]);
        watch.KnowHeld(new HeldView(held));
        watch.Know(HeldView.Known(held, [new LanNode("10.0.0.3:47731", "LE1 DESKTOP-7", "LE1"), new LanNode("10.0.0.4:47731", "NA1 DESKTOP-7", "NA1")], [Vm1]));
        foreach (var (endpoint, node) in nodes)
        {
            await node.Opened(1).WaitAsync(TimeSpan.FromSeconds(10), Ct);
            await node.SendApplied(Live.Snapshot(1, infos[endpoint].Stream));
        }
        FleetScreen Screen() => watch.Screen("node.sock", Here, new HeldView(held).Holds, held, Live.At);
        await Until(() => Screen().Lines.All(l => l.Connected && l.HeldName is not null || l.Here || l.Unpaired));
        return (watch, Screen());
    }

    [Fact]
    public async Task ARowSaysThatItsNodeIsEncryptedOverSshTooAndOffersToPairOneThatIsNot()
    {
        var (watch, screen) = await FleetAsync();
        await using var _ = watch;

        screen.Lines.Select(l => (l.Machine.Split(' ')[0], l.EncryptedWord, l.ConnectWord)).ShouldBe(
        [
            ("DE1", null, null),
            ("SE1", "encrypted", null),
            ("VM1", "encrypted", null),
            ("LE1", null, "Pair"),
            ("NA1", null, "Pair"),
        ]);
        screen.Summary.ShouldBe("3 nodes · 3 live · 2 more not paired");
        screen.Lines[1].ToDumpLine().ShouldContain("can command (encrypted)");
        screen.Lines[2].ToDumpLine().ShouldContain("can command (encrypted)");

        var asked = new List<string>();
        using var vessel = new RgbaImageRenderer(1, 1);
        var fleet = new PilotChrome<RgbaImage>(vessel, new SessionsView<RgbaImage>(vessel)).Fleet;
        fleet.OnConnect = line => { asked.Add(line.HeldName ?? ""); return Task.FromResult<string?>("not now"); };
        var arranged = Layout.Engine.Arrange(fleet.Tree(screen), new Rect<int>(0, 0, 240, 80), CellMeasureContext.PixelAuthored);
        CellLayout.Describe(arranged).ShouldSatisfyAllConditions(s => s.ShouldContain("10.0.0.1:47731 · encrypted"), s => s.ShouldContain("ssh me@vm1 · encrypted"));
        string[] connects = [.. arranged.Select(a => a.Node.Hit).OfType<HitResult.ButtonHit>().Select(b => b.Action).Where(a => a.EndsWith(":connect", StringComparison.Ordinal))];
        connects.ShouldBe(["fleet:10.0.0.3:47731:connect", "fleet:10.0.0.4:47731:connect"]);
        var pair = arranged.First(a => a.Node.Hit is HitResult.ButtonHit { Action: "fleet:10.0.0.4:47731:connect" });
        CellLayout.HitTest(arranged, pair.Bounds.X + 1, pair.Bounds.Y);
        asked.ShouldBe(["NA1"]);
    }

    [Fact]
    public void APairingThatWasRefusedStaysRefusedUntilAnotherIsHeld()
    {
        Store.SavePaired("VM1", Vm1.Local, Pairing);
        using var here = NodeClient.Remote("127.0.0.1:1");
        using var clients = new FleetClients(here, _ => true, store: Store);
        var node = new NodeMark(Vm1.Local, Vm1.Local, "VM1", Here: false) { HeldName = "VM1" };

        clients.NoteRefusal(node, ResponseEnvelope<int>.Fail("unauthorized", 401)).ShouldBeTrue();
        clients.Refresh();
        clients.CanSteer(node).ShouldBeFalse("the pairing held is the one that was refused");

        Store.SavePaired("VM1", Vm1.Local, PairingWithSomebody());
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
        // No line hangs over the edge of its row: a page too narrow for the account column has what it said there under the node's name.
        var rows = arranged.Where(a => a.Node.Hit is HitResult.ListItemHit).ToList();
        rows.Count.ShouldBe(screen.Lines.Count);
        var texts = arranged.Where(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text { Value.Length: > 0 } } && a.Bounds.Height > 0f).ToList();
        foreach (var row in rows)
        {
            texts.Where(t => t.Bounds.Y >= row.Bounds.Y && t.Bounds.Y < row.Bounds.Y + row.Bounds.Height).ShouldAllBe(t => t.Bounds.Y + t.Bounds.Height <= row.Bounds.Y + row.Bounds.Height);
        }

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
                catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
                {
                    // That one is over; the next is told the same. The listener is disposed only once this is to end.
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
