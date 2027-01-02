using Pilot.Contracts;
using Pilot.Ui;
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
        var down = RowOf(Remote with { Connected = false, DownSince = Live.At, NotRemotely = "not on this network, and not reached remotely: No network" });

        down.StateLines.ShouldBe([$"last heard {Live.At.ToLocalTime():HH:mm}", "(not on this network, and not reached remotely: No network)"]);
        // The two are paired as before.
        down.ConnectWord.ShouldBeNull();
        (down.ThroughRelay, down.WhereWords).ShouldBe((false, "192.168.1.20:47731"));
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
        (summary.NotRemotely, summary.Refused).ShouldBe(("not on this network, and not reached remotely: No network", null));
    }
}
