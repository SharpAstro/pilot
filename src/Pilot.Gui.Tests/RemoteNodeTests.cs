using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using Pilot.Ui;
using SharpAstro.Png;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>A node that is connected through the relay (#774) in this window: it stands among the others, is marked, and offers only what works there.</summary>
public sealed class RemoteNodeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly NodeInfo Info = new()
    {
        WireVersion = NodeWire.Version, Version = "2.2.0", MachineName = "DESKTOP-1", MachinePrefix = "DU1", ProcessId = 1, StartedAt = Live.At, DataFolder = "", SocketPath = "", Stream = "s1",
    };

    private static readonly NodeSummary Remote = new() { Connected = true, ThroughRelay = true, Status = "live", Node = Info, Stream = "s1", At = "192.168.1.20:47731", LiveSessions = 2 };

    private static FleetLine RowOf(NodeSummary summary) => FleetLine.From("192.168.1.20:47731", here: false, canCommand: true, null, summary, Live.At) with { Encrypted = true };

    private static async Task Until(Func<bool> condition)
    {
        for (var i = 0; i < 500 && !condition(); i++)
        {
            await Task.Delay(10, Ct);
        }
        condition().ShouldBeTrue();
    }

    [Fact]
    public void ItsRowSaysHowItIsConnectedAndOffersWhatWorksThere()
    {
        var remote = RowOf(Remote);
        // Not the address that it has at home: nobody reaches it there from here.
        (remote.WhereWords, remote.State).ShouldBe(("connected remotely", "live"));
        // What it does not tell remotely is no word on how it is.
        (remote.Account, remote.Jobs).ShouldBe(("account not shown remotely", "—"));
        (remote.CanSetMaintenance, remote.CanReboot, remote.ConnectWord).ShouldBe((false, false, null));

        var near = RowOf(Remote with { ThroughRelay = false });
        (near.WhereWords, near.CanSetMaintenance, near.CanReboot, near.Jobs).ShouldBe(("192.168.1.20:47731", true, true, "none"));
    }

    [Fact]
    public void WhyItIsNotReachedRemotelyEitherIsInItsRow()
    {
        var down = RowOf(Remote with { Connected = false, DownSince = Live.At, NotRemotely = "remotely: No network" });

        down.StateLines.ShouldBe([$"last heard {Live.At.ToLocalTime():HH:mm}", "(remotely: No network)"]);
        // The two are paired as before.
        down.ConnectWord.ShouldBeNull();
        (down.ThroughRelay, down.WhereWords).ShouldBe((false, "192.168.1.20:47731"));
    }

    /// <summary>Connected remotely, and out of reach on both ways, as the Fleet page has them. PILOT_TEST_CAPTURE_DIR keeps the frames.</summary>
    [Theory]
    [InlineData(760, false)]
    [InlineData(1280, false)]
    [InlineData(1280, true)]
    public void BothAreReadInFullOnTheFleetPage(int width, bool night)
    {
        const int Height = 420;
        const string Why = "remotely: SE1 is off, or does not allow remote connections";
        var here = FleetLine.From("node.sock", here: true, canCommand: true, null, Remote with { ThroughRelay = false, Node = Info with { MachinePrefix = "LE1", MachineName = "LAPTOP-1" }, Account = "ada@example.org", Stream = "s0" }, Live.At);
        var away = RowOf(Remote with { Connected = false, DownSince = Live.At, NotRemotely = Why, Node = Info with { MachinePrefix = "SE1", MachineName = "LAPTOP-2" } });
        using var renderer = new RgbaImageRenderer((uint)width, Height);
        var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
        chrome.Show(PilotPage.Fleet);
        chrome.Night.On = night;
        chrome.Nodes.Choices = [NodeMark.For("a", here: true, Remote with { Node = Info with { MachinePrefix = "LE1" } }), NodeMark.For("b", here: false, Remote)];
        var screen = new FleetScreen([here, RowOf(Remote), away], Live.At);

        var arranged = Layout.Engine.Arrange(chrome.Fleet.Tree(screen), new Rect<float>(0, 0, width, Height), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f));
        var texts = arranged.Select(a => a.Node).OfType<Layout.Node.Leaf>().Select(leaf => leaf.Content).OfType<Layout.Content.Text>().Select(text => text.Value).ToArray();
        texts.ShouldContain("connected remotely · encrypted");
        texts.ShouldContain($"({Why})");
        TextOverlap.Faults(arranged).Select(f => f.Line).Where(f => f.Contains("remotely", StringComparison.Ordinal)).ShouldBeEmpty();

        if (Environment.GetEnvironmentVariable("PILOT_TEST_CAPTURE_DIR") is { Length: > 0 } folder)
        {
            chrome.Render(new SessionsScreen([], "test", Live.At), null, null, null, screen, new RectF32(0, 0, width, Height));
            File.WriteAllBytes(Path.Combine(folder, $"remote-fleet-{width}{(night ? "-night" : "")}.png"), PngWriter.Encode(renderer.Surface.Pixels, width, Height));
        }
    }

    [Fact]
    public void ItsPillSaysItOnEveryPage()
    {
        NodeFilter.Label(NodeMark.For("192.168.1.20:47731", here: false, Remote)).ShouldBe("DU1 (remote)");
        NodeFilter.Label(NodeMark.For("192.168.1.20:47731", here: false, Remote with { ThroughRelay = false })).ShouldBe("DU1");
    }

    [Fact]
    public void WhatWaitsForApprovalThereIsSaidWhereItWasPressed()
    {
        static ResponseEnvelope<CommandResult> Answer(string? way) =>
            ResponseEnvelope<CommandResult>.Ok(new CommandResult { Seq = 1, Verb = Verbs.Merge, Target = "flight/TIA1", Who = "gui", Ok = true, Way = way, Waiting = "it waits for your approval at DU1 until 14:30" });

        DashboardCommands.RefusalOf(Answer(RemoteOpen.WaitsForApproval)).ShouldBe("it waits for your approval at DU1 until 14:30");
        // One that only takes long is done all the same.
        DashboardCommands.RefusalOf(Answer(null)).ShouldBeNull();
    }

    [Fact]
    public async Task WhatCameTheOtherWayIsReadAnew()
    {
        var node = new FakeNode();
        await using var feed = new NodeFeed(node.Open, "node.sock", TimeSpan.FromMilliseconds(5), nodeInfo: _ => Task.FromResult(Info), inPlay: true);
        feed.Start();
        await node.Opened(1);
        await node.SendApplied(Live.Snapshot(4, "s1", Live.Row("aaaa1111", "one")));
        feed.Summary(Live.At).ThroughRelay.ShouldBeFalse();

        // Away from home: it asks for what changed, hears which way it is connected now, and asks for all of it.
        node.ThroughRelay = true;
        node.Close();
        await node.Opened(3);
        node.Opens.ShouldBe([(null, null), (4L, "s1"), (null, null)]);
        await node.SendApplied(Live.Snapshot(7, "s1"));
        feed.Summary(Live.At).ThroughRelay.ShouldBeTrue();
        feed.Screen(Live.At).Lines.ShouldBeEmpty();

        // The same way again it goes on from where it was. History there is none remotely, so nothing says that it is coming.
        feed.WantHistory(true);
        node.Close();
        await node.Opened(4);
        node.Opens[3].ShouldBe((7L, "s1"));
        await Until(() => !feed.HistoryComing);
        node.HistoryAsks.ShouldBeEmpty();
    }

    [Fact]
    public async Task WhyItIsNotReachedRemotelyIsKeptForItsRow()
    {
        var node = new FakeNode { Refuse = new HttpRequestException("no connection", new RemoteWayException("DU1 is not on this network, and cannot be reached remotely: No network") { Remotely = "No network" }) };
        await using var feed = new NodeFeed(node.Open, "node.sock", TimeSpan.FromMinutes(5));
        feed.Start();
        await Until(() => feed.Summary(Live.At).NotRemotely is not null);

        var summary = feed.Summary(Live.At);
        (summary.NotRemotely, summary.Refused).ShouldBe(("remotely: No network", null));
    }
}
