using Pilot.Contracts;
using Pilot.Ui;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// The in-play feed (PIL1723): the first view comes from the in-play snapshot, and the node is asked for the history once per connection, only
/// when a view wants it or a jump names a row the feed lacks. Against a fake node; the page reads of the feed are the real ones.
/// </summary>
public sealed class FeedHistoryTests : IAsyncDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly FakeNode _node = new();
    private readonly List<NodeFeed> _feeds = [];

    public async ValueTask DisposeAsync()
    {
        foreach (var feed in _feeds)
        {
            await feed.DisposeAsync();
        }
    }

    private NodeFeed Feed(int wire = NodeWire.Version)
    {
        var feed = new NodeFeed(_node.Open, "node.sock", TimeSpan.FromMilliseconds(20), nodeInfo: _ => Task.FromResult(Info(wire)), inPlay: true);
        _feeds.Add(feed);
        return feed;
    }

    private static NodeInfo Info(int wire) => new()
    {
        WireVersion = wire, Version = "2.0.9", MachineName = "DESKTOP-7", MachinePrefix = "SE1", ProcessId = 1, StartedAt = Live.At,
        DataFolder = "/d", SocketPath = "/s", Stream = "s-1",
    };

    private static async Task Until(Func<bool> condition)
    {
        for (var i = 0; i < 500 && !condition(); i++)
        {
            await Task.Delay(10, Ct);
        }
        condition().ShouldBeTrue();
    }

    private static SnapshotHistoryEvent History(long seq, bool last, params SessionRow[] sessions) =>
        new() { Seq = seq, At = Live.At, Page = 0, Last = last, Sessions = sessions };

    private async Task Connect(NodeFeed feed, int open = 1)
    {
        feed.Start();
        await Until(() => _node.OpenCount == open);
    }

    [Fact]
    public async Task TheFirstViewIsDrawnFromTheInPlaySnapshotAndNothingIsAskedUntilAViewWantsHistory()
    {
        var feed = Feed();
        await Connect(feed);
        _node.Send(Live.Snapshot(1, "s-1", Live.Row("a", "alpha", SessionState.Working)));
        await Until(() => feed.Node is not null && feed.Screen(Live.At).Lines.Count == 1);

        feed.WantHistory(false);
        await Task.Delay(50, Ct);
        _node.HistoryAsks.ShouldBeEmpty();
        feed.HistoryComing.ShouldBeFalse();
        feed.Screen(Live.At).HistoryComing.ShouldBeFalse();
    }

    [Fact]
    public async Task ChoosingEverythingAsksOnceAndThePageFillsWhenTheHistoryArrives()
    {
        var feed = Feed();
        await Connect(feed);
        _node.Send(Live.Snapshot(1, "s-1", Live.Row("a", "alpha", SessionState.Working)));
        await Until(() => feed.Node is not null && feed.Screen(Live.At).Lines.Count == 1);

        feed.WantHistory(true);
        feed.WantHistory(true);
        feed.WantHistory(true);
        await Until(() => !_node.HistoryAsks.IsEmpty);
        await Task.Delay(50, Ct);
        _node.HistoryAsks.ToArray().ShouldBe([1], "asked once, over the first stream");
        feed.HistoryComing.ShouldBeTrue();
        var waiting = feed.Screen(Live.At);
        waiting.HistoryComing.ShouldBeTrue();
        waiting.Summary.ShouldContain("coming");
        waiting.Lines.Count.ShouldBe(1);

        _node.Send(History(1, last: false, Live.Row("e1", "old one", SessionState.Ended)));
        await Until(() => feed.Screen(Live.At).Lines.Count == 2);
        feed.HistoryComing.ShouldBeTrue("the last page is not in");
        _node.Send(History(1, last: true, Live.Row("e2", "old two", SessionState.Ended)));
        await Until(() => !feed.HistoryComing);
        var filled = feed.Screen(Live.At);
        filled.HistoryComing.ShouldBeFalse();
        filled.Lines.Select(l => l.Name).ShouldBe(["alpha", "old one", "old two"], ignoreOrder: true);
        feed.HistoryHere.ShouldBeTrue();
    }

    [Fact]
    public async Task AJumpToAnEndedSessionTheFeedLacksAsksAndThenHoldsIt()
    {
        var feed = Feed();
        await Connect(feed);
        _node.Send(Live.Snapshot(1, "s-1", Live.Row("a", "alpha", SessionState.Working)));
        await Until(() => feed.Node is not null && feed.Screen(Live.At).Lines.Count == 1);

        feed.WantHistory(false);
        feed.NeedHistory();
        await Until(() => !_node.HistoryAsks.IsEmpty);
        feed.HistoryComing.ShouldBeTrue();
        feed.Screen(Live.At).Lines.Any(l => l.Row.Id == "gone").ShouldBeFalse();

        _node.Send(History(1, last: true, Live.Row("gone", "finished long ago", SessionState.Ended)));
        await Until(() => feed.Screen(Live.At).Lines.Any(l => l.Row.Id == "gone"));
        feed.HistoryComing.ShouldBeFalse("a jump's need ends with the history");
    }

    [Fact]
    public async Task AReconnectThatResumesDoesNotAskAgainAndOneThatGetsASnapshotAsksWhileAViewStillWantsIt()
    {
        var feed = Feed();
        await Connect(feed);
        _node.Send(Live.Snapshot(1, "s-1", Live.Row("a", "alpha", SessionState.Working)));
        await Until(() => feed.Node is not null && feed.Screen(Live.At).Lines.Count == 1);
        feed.WantHistory(true);
        await Until(() => !_node.HistoryAsks.IsEmpty);
        _node.Send(History(1, last: true, Live.Row("e", "ended", SessionState.Ended)));
        await Until(() => !feed.HistoryComing);

        // The stream drops and resumes with since: the mirror holds the history, so nothing is asked.
        _node.Close();
        await Until(() => _node.OpenCount == 2);
        _node.Opens[1].Since.ShouldBe(1);
        _node.Send(Live.Changed(2, Live.Row("a", "alpha", SessionState.Idle)));
        await Until(() => feed.Screen(Live.At).Lines.Any(l => l.Row.State == SessionState.Idle));
        feed.WantHistory(true);
        await Task.Delay(50, Ct);
        _node.HistoryAsks.Count.ShouldBe(1);

        // A snapshot on the next reconnect is in play only again: the feed asks, as a view still wants it.
        _node.Close();
        await Until(() => _node.OpenCount == 3);
        _node.Send(Live.Snapshot(9, "s-2", Live.Row("a", "alpha", SessionState.Working)));
        await Until(() => _node.HistoryAsks.Count == 2);
        _node.HistoryAsks.ToArray().ShouldBe([1, 3]);
    }

    [Fact]
    public async Task AnOlderNodeIsNeverAskedAndItsWholeSnapshotIsTheViewAsToday()
    {
        var feed = Feed(wire: 34);
        await Connect(feed);
        _node.Send(Live.Snapshot(1, "s-1", Live.Row("a", "alpha", SessionState.Working), Live.Row("e", "ended", SessionState.Ended)));
        await Until(() => feed.Node is not null && feed.Screen(Live.At).Lines.Count == 2);

        feed.WantHistory(true);
        feed.NeedHistory();
        await Task.Delay(50, Ct);
        _node.HistoryAsks.ShouldBeEmpty();
        feed.HistoryComing.ShouldBeFalse();
        feed.HistoryHere.ShouldBeTrue();
        feed.Screen(Live.At).HistoryComing.ShouldBeFalse();
    }
}
