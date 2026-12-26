using Console.Lib;
using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using SharpAstro.Png;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// The Fleet page over SSH (PIL672): a node reached through a forward of <c>ssh-nodes.json</c> is watched as a LAN node is, its row says it is reached
/// via ssh, and a tunnel that is not up shows the node unreachable with the tunnel's own words, then live again once it is back.
/// </summary>
public sealed class SshFleetTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string LongTarget = "someone@a-very-long-host-name.eu-west-1.compute.amazonaws.com";

    private static readonly DateTimeOffset Since = new(2026, 12, 21, 10, 12, 0, TimeSpan.Zero);

    private static readonly SshNode Vm1 = new("VM1", LongTarget, 47731, 50123);

    private static NodeSummary Summary(string stream, bool connected = true, bool heard = true) => new()
    {
        Connected = connected, Status = connected ? "live" : "waiting for the node on 127.0.0.1:50123; retrying every 2s", Stream = stream,
        Account = "ada@example.org", LiveSessions = 2, Places = new FlightPlaceCounts(1, 0, 0, 0, 0, 0),
        Node = heard ? new NodeInfo { WireVersion = 1, Version = "2.0.9", MachineName = "ip-10-0-0-4", MachinePrefix = "VM1", ProcessId = 1, StartedAt = Live.At, DataFolder = "/d", SocketPath = "/s", Stream = stream } : null,
    };

    private static TunnelRow Tunnel(string state, string? error = null) => new("VM1", LongTarget, Vm1.Local, state, Since, error);

    private static string Hhmm => Since.ToLocalTime().ToString("HH:mm");

    [Fact]
    public void TheKnownListHoldsEachSshEntryAtItsForwardWithOrWithoutAGrant()
    {
        HeldView.Known([], [], [Vm1]).ShouldBe([("127.0.0.1:50123", null, "VM1")]);

        // A held grant of the same name is not watched a second time at its hint: the forward wins.
        HeldView.Known([new HeldGrant("vm1", "10.0.0.8:47731", PairedFleetTests.Pairing)], [], [Vm1]).ShouldBe([("127.0.0.1:50123", null, "VM1")]);

        // Another name's grant is watched at its own hint beside the forward.
        HeldView.Known([new HeldGrant("SE2", "10.0.0.9:47731", PairedFleetTests.Pairing)], [], [Vm1]).Select(k => k.Endpoint).ShouldBe(["10.0.0.9:47731", "127.0.0.1:50123"]);

        // The LAN announces VM1 now: held by nothing it is known where the LAN says, and the forward is left out. Paired, it is known as before, and its connection finds it: what is announced is only somewhere to look.
        LanNode[] lan = [new("10.0.0.4:47731", "VM1 ip-10-0-0-4", "VM1")];
        HeldView.Known([], lan, [Vm1]).Select(k => k.Endpoint).ShouldBe(["10.0.0.4:47731"]);
        HeldView.Known([new HeldGrant("VM1", "10.0.0.8:47731", PairedFleetTests.Pairing)], lan, [Vm1]).ShouldBe([("127.0.0.1:50123", null, "VM1"), ("10.0.0.4:47731", "VM1 ip-10-0-0-4", "VM1")]);
    }

    /// <summary>A token goes to the forward and nowhere else, so its node is watched there and commanded there, whatever the LAN announces under its name.</summary>
    [Fact]
    public void ANodeHeldByATokenIsWatchedAndHeldAtItsForwardOnly()
    {
        LanNode[] lan = [new("10.0.0.4:47731", "VM1 ip-10-0-0-4", "VM1"), new("10.0.0.5:47731", "NA1 DESKTOP-7", "NA1")];
        var token = new HeldGrant("VM1", Vm1.Local, "tok");

        HeldView.Known([token], lan, [Vm1]).Select(k => k.Endpoint).ShouldBe([Vm1.Local, "10.0.0.5:47731"]);
        // Its own forward's port has another node's name on it now, and its entry says where it is.
        HeldView.Known([token with { Address = "" }], lan, [Vm1]).Select(k => k.Endpoint).ShouldBe([Vm1.Local, "10.0.0.5:47731"]);
        // With no forward to it any more it is one of the LAN's, to pair with.
        HeldView.Known([token with { Address = "" }], lan).Select(k => k.Endpoint).ShouldBe(["10.0.0.4:47731", "10.0.0.5:47731"]);

        var view = new HeldView([token]);
        view.Holds(Vm1.Local, "VM1").ShouldBeTrue();
        view.Holds("10.0.0.4:47731", "VM1").ShouldBeFalse();
        view.TokenFor("10.0.0.4:47731", "VM1").ShouldBeNull();
    }

    /// <summary>A node held only by a token that went over the network, and not heard on the LAN (over a VPN, say), keeps a row to pair from, and is sent nothing.</summary>
    [Fact]
    public void ANodeHeldOnlyByATokenOutOfUseKeepsARowToPairFrom()
    {
        var old = new HeldGrant("SE2", "100.64.0.7:47731", "tok");

        HeldView.Known([], [], outOfUse: [old]).ShouldBe([("100.64.0.7:47731", null, "SE2")]);
        // Heard on the LAN at another address, its row is there.
        HeldView.Known([], [new LanNode("10.0.0.4:47731", "SE2 DESKTOP-7", "SE2")], outOfUse: [old]).Select(k => k.Endpoint).ShouldBe(["10.0.0.4:47731"]);

        var view = new HeldView([], [old]);
        view.Holds(old.Address, "SE2").ShouldBeFalse();
        view.TokenFor(old.Address, "SE2").ShouldBeNull();
        view.KeptOutOfUse(old.Address, null).ShouldBeTrue();
    }

    /// <summary>
    /// The page itself says it of that row, until the two are paired, and asks once for each row whether its node may be commanded: PageBuilderTests counts the
    /// window's builds by that question.
    /// </summary>
    [Fact]
    public async Task ThePageMarksTheRowOfATokenOutOfUseAndAsksOnceWhetherItsNodeMayBeCommanded()
    {
        var old = new HeldGrant("SE2", "100.64.0.7:47731", "tok");
        var node = new FakeNode();
        await using var watch = new FleetWatch((endpoint, held) => held is null ? null : new NodeFeed(node.Open, endpoint, TimeSpan.FromMilliseconds(20)));
        var asked = new List<(string Where, string? Name)>();
        FleetLine Row(params HeldGrant[] paired)
        {
            var held = new HeldView(paired, paired.Length == 0 ? [old] : []);
            watch.KnowHeld(held);
            watch.Know(HeldView.Known(held.Entries, [], outOfUse: held.OutOfUse));
            return watch.Screen("node.sock", Summary("laptop"), (where, name) =>
            {
                asked.Add((where, name));
                return held.Holds(where, name);
            }, held.Entries, Live.At).Lines.Single(l => !l.Here);
        }

        var kept = Row();

        (kept.Where, kept.Machine, kept.Unpaired, kept.KeptOutOfUse, kept.ConnectWord, kept.CanForget).ShouldBe((old.Address, "SE2", true, true, "Pair", true));
        asked.ShouldBeEmpty("it is not paired, so there is nothing to ask");
        var paired = Row(new HeldGrant("SE2", old.Address, PairedFleetTests.Pairing));
        (paired.Unpaired, paired.KeptOutOfUse, paired.ConnectWord).ShouldBe((false, false, null));
        asked.ShouldBe([(old.Address, "SE2")]);

        watch.Forget(old.Address);
        watch.Screen("node.sock", Summary("laptop"), (_, _) => true, [], Live.At).Lines.ShouldHaveSingleItem();
        Row().Unpaired.ShouldBeTrue();
        watch.Forget(old.Address);
        watch.Screen("node.sock", Summary("laptop"), (_, _) => true, [], Live.At).Lines.ShouldHaveSingleItem().Here.ShouldBeTrue("a row that is let go is gone at once");
    }

    /// <summary>A node over SSH that nothing is held for yet: a row that says how it is reached and how its tunnel is, and no more.</summary>
    [Fact]
    public async Task ANodeOverSshThatNothingIsHeldForIsARowToPairFrom()
    {
        await using var watch = new FleetWatch();
        watch.KnowSsh([Vm1]);
        watch.Know(HeldView.Known([], [], [Vm1]));
        FleetLine Row(TunnelRow tunnel) => watch.Screen("node.sock", Summary("laptop") with { Node = Summary("laptop").Node.ShouldNotBeNull() with { Tunnels = [tunnel] } }, (_, _) => false, [], Live.At).Lines[^1];

        var row = Row(Tunnel(TunnelStates.Up));

        (row.Unpaired, row.Machine, row.WhereWords, row.State, row.ConnectWord, row.CanForget).ShouldBe((true, "VM1", "ssh " + LongTarget, "pair with it to see and command it", "Pair", false));
        Row(Tunnel(TunnelStates.Down, "Permission denied (publickey)")).State.ShouldBe($"tunnel down since {Hhmm}: Permission denied (publickey)");
    }

    [Fact]
    public void TheRowSaysViaSshAndAnUpTunnelAddsNoWords()
    {
        var up = FleetLine.From(Vm1.Local, here: false, canCommand: true, null, Summary("vm1"), Live.At, Vm1, Tunnel(TunnelStates.Up));

        up.Where.ShouldBe("127.0.0.1:50123");
        up.WhereWords.ShouldBe("ssh " + LongTarget);
        up.Via.ShouldBe(LongTarget);
        up.Forward.ShouldBe("127.0.0.1:50123");
        up.State.ShouldBe("live");
        up.Held.ShouldBeTrue();
        up.CanCommand.ShouldBeTrue();
        FleetLine.From("10.0.0.9:47731", here: false, canCommand: false, null, Summary("s2"), Live.At).WhereWords.ShouldBe("10.0.0.9:47731");

        // Connecting is the plain retrying words, with the tunnel's up or starting state adding nothing.
        FleetLine.From(Vm1.Local, here: false, canCommand: true, null, Summary("vm1", connected: false, heard: false), Live.At, Vm1, Tunnel(TunnelStates.Connecting))
            .State.ShouldBe("waiting for the node on 127.0.0.1:50123; retrying every 2s".Insert(0, "no answer yet: "));
    }

    [Fact]
    public void ADownTunnelAndANoNodeTunnelSayTheirWordsWithTheirErrorInTheStatusLine()
    {
        var down = FleetLine.From(Vm1.Local, here: false, canCommand: true, null, Summary("vm1", connected: false, heard: false), Live.At, Vm1, Tunnel(TunnelStates.Down, "Permission denied (publickey)"));
        down.State.ShouldBe($"tunnel down since {Hhmm}: Permission denied (publickey)");
        down.Connected.ShouldBeFalse();
        down.NeverReached.ShouldBeTrue();
        down.Machine.ShouldBe("VM1", "a node over ssh never heard is called by its entry's name, not its forward");

        var noNode = FleetLine.From(Vm1.Local, here: false, canCommand: true, null, Summary("vm1", connected: false, heard: false), Live.At, Vm1, Tunnel(TunnelStates.NoNode));
        noNode.State.ShouldBe($"no node at the far end since {Hhmm}");

        // A node heard before keeps its last words, and the tunnel's words stand in for the retrying ones.
        var last = FleetLine.From(Vm1.Local, here: false, canCommand: true, null, Summary("vm1", connected: false), Live.At, Vm1, Tunnel(TunnelStates.Down, "Connection timed out"));
        last.LastKnown.ShouldBeTrue();
        last.StateLines.ShouldBe([$"last heard earlier", $"(tunnel down since {Hhmm}: Connection timed out)"]);

        // A node that answers is live whatever the tunnel row says.
        FleetLine.From(Vm1.Local, here: false, canCommand: true, null, Summary("vm1"), Live.At, Vm1, Tunnel(TunnelStates.Down, "stale")).State.ShouldBe("live");
    }

    [Fact]
    public async Task AFeedWhoseStreamDropsReadsUnreachableThenLiveOnceItComesBack()
    {
        var node = new FakeNode();
        await using var watch = new FleetWatch(_ => new NodeFeed(node.Open, Vm1.Local, TimeSpan.FromMilliseconds(20)));
        watch.KnowSsh([Vm1]);
        watch.Know(HeldView.Known([], [], [Vm1]));
        var here = Summary("laptop") with
        {
            Node = Summary("laptop").Node.ShouldNotBeNull() with { Tunnels = [Tunnel(TunnelStates.Up)] },
        };
        FleetLine Line() => watch.Screen("node.sock", here, (_, _) => true, [], Live.At).Lines.Single(l => l.Where == Vm1.Local);

        await node.Opened(1).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await node.SendApplied(Live.Snapshot(1, "vm1"));
        await Until(() => Line().Connected);
        Line().WhereWords.ShouldBe("ssh " + LongTarget);

        // The forward drops: ssh is gone, and the reopen is refused until the tunnel is back.
        node.Refuse = new IOException("Connection refused");
        node.Close();
        await Until(() => !Line().Connected);

        // This window's node now says why.
        var downHere = here with { Node = here.Node.ShouldNotBeNull() with { Tunnels = [Tunnel(TunnelStates.Down, "Connection closed by remote host")] } };
        watch.Screen("node.sock", downHere, (_, _) => true, [], Live.At).Lines.Single(l => l.Where == Vm1.Local).State
            .ShouldContain($"tunnel down since {Hhmm}: Connection closed by remote host");

        node.Refuse = null;
        // The feed reopens within its retry; a snapshot sent until it reads one (those sent before the reopen go nowhere) makes it live again.
        await Until(() =>
        {
            node.Send(Live.Snapshot(1, "vm1"));
            return Line().Connected;
        });
        Line().State.ShouldBe("live");
    }

    private static async Task Until(Func<bool> condition)
    {
        // Waits on a timer with a deadline of five seconds, never on the CPU.
        for (var i = 0; i < 500 && !condition(); i++)
        {
            await Task.Delay(10, Ct);
        }
        condition().ShouldBeTrue();
    }

    private static FleetScreen Screen(bool downTunnel)
    {
        var here = FleetLine.From("node.sock", here: true, canCommand: true, null, Summary("laptop") with { Node = Summary("laptop").Node.ShouldNotBeNull() with { MachinePrefix = "SE1", MachineName = "DESKTOP-7" } }, Live.At);
        var up = FleetLine.From(Vm1.Local, here: false, canCommand: true, null, Summary("vm1"), Live.At, Vm1, Tunnel(TunnelStates.Up));
        var second = new SshNode("VM2", LongTarget, 47731, 50124);
        var downSummary = Summary("vm2", connected: false, heard: false);
        var down = FleetLine.From(second.Local, here: false, canCommand: true, null, downSummary, Live.At, second,
            new TunnelRow("VM2", LongTarget, second.Local, TunnelStates.Down, Since, "ssh: connect to host a-very-long-host-name.eu-west-1.compute.amazonaws.com port 22: Connection timed out"));
        return new FleetScreen(downTunnel ? [here, up, down] : [here, up], Since.AddMinutes(30));
    }

    /// <summary>
    /// The Fleet page with one SSH node up and one down, at 760 and 1600 wide in the standard and night palettes, the target a long one: no text over
    /// text. The frames are written where the other Fleet captures are (PILOT_TEST_CAPTURE_DIR, or a GUI job's PILOT_JOB_ARTIFACTS).
    /// </summary>
    [Theory]
    [InlineData(760, false)]
    [InlineData(760, true)]
    [InlineData(1600, false)]
    [InlineData(1600, true)]
    public void ThePageWithAnSshNodeUpAndOneDownNeverOverlapsAndIsCaptured(int width, bool night)
    {
        const int height = 520;
        using var renderer = new RgbaImageRenderer((uint)width, height);
        var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
        chrome.LinkFleet();
        chrome.Night.On = night;
        chrome.Show(PilotPage.Fleet);
        var screen = Screen(downTunnel: true);

        // Twice, as a window does: the columns are fitted to the width the frame before knew.
        chrome.Render(new SessionsScreen([], "test", Since), null, null, null, screen, new RectF32(0, 0, width, height));
        chrome.Render(new SessionsScreen([], "test", Since), null, null, null, screen, new RectF32(0, 0, width, height));
        var arranged = Layout.Engine.Arrange(chrome.Fleet.Tree(screen), new Rect<float>(0, 0, width, height), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f));
        TextOverlap.Faults(arranged).ShouldBeEmpty();
        // A narrow page wraps a text into a leaf per word, so the words are read joined.
        var text = string.Concat(arranged.Select(a => a.Node).OfType<Layout.Node.Leaf>().Select(l => l.Content).OfType<Layout.Content.Text>().Select(t => t.Value));
        text.ShouldContain("ssh " + LongTarget);
        // On a narrow page the account column is dropped and the words stand under the node's name; a long error ends in an ellipsis, the whole on hover.
        text.ShouldContain("tunnel down since " + Hhmm);

        if ((Environment.GetEnvironmentVariable("PILOT_TEST_CAPTURE_DIR") ?? Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS")) is { Length: > 0 } capture)
        {
            Directory.CreateDirectory(capture);
            File.WriteAllBytes(Path.Combine(capture, $"fleet-ssh-{(night ? "night" : "standard")}-{width}.png"), PngWriter.Encode(renderer.Surface.Pixels, width, height));
        }
    }
}
