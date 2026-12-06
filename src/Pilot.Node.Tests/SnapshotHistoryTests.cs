using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The history a client asks for after an in-play first snapshot (pilot #1723): paged, unnumbered, filling only what the mirror does not hold,
/// so a mirror holding both equals one built from the whole snapshot, and a delta made between the two is never undone.
/// </summary>
public sealed class SnapshotHistoryTests
{
    [Fact]
    public void TheHistoryArrivesInBoundedPagesWithTheSeqUnmovedAndTheMirrorEqualsOneBuiltFromTheWhole()
    {
        var state = InPlaySnapshotTests.BuildSe1State();
        var whole = new InPlaySnapshotTests.MirrorSink();
        using var wholeSubscription = state.Subscribe(since: null, stream: null, whole);

        var sink = new InPlaySnapshotTests.MirrorSink();
        using var subscription = state.Subscribe(since: null, stream: null, sink, SnapshotScopes.InPlay, ClientKinds.Gui);
        var seqAfterSnapshot = sink.Mirror.Seq;
        sink.Mirror.Sessions.Count.ShouldBeLessThan(whole.Mirror.Sessions.Count, "the in-play snapshot left the history out");

        state.SendHistory(sink);

        var pages = sink.Events.OfType<SnapshotHistoryEvent>().ToList();
        pages.Count.ShouldBeGreaterThan(3);
        pages.Select(p => p.Page).ShouldBe(Enumerable.Range(0, pages.Count));
        pages.Take(pages.Count - 1).ShouldAllBe(p => !p.Last);
        pages[^1].Last.ShouldBeTrue();
        pages.ShouldAllBe(p => p.Sessions.Length + p.Cards.Length + p.Jobs.Length <= NodeState.HistoryPageRows);
        pages.ShouldAllBe(p => p.Seq == seqAfterSnapshot);
        sink.Mirror.Seq.ShouldBe(seqAfterSnapshot, "history is unnumbered");

        sink.Mirror.Sessions.Keys.ShouldBe(whole.Mirror.Sessions.Keys, ignoreOrder: true);
        sink.Mirror.Cards.Keys.ShouldBe(whole.Mirror.Cards.Keys, ignoreOrder: true);
        sink.Mirror.Jobs.Keys.ShouldBe(whole.Mirror.Jobs.Keys, ignoreOrder: true);
        sink.Mirror.Flights.Keys.ShouldBe(whole.Mirror.Flights.Keys, ignoreOrder: true);
    }

    [Fact]
    public void ADeltaMadeBetweenTheSnapshotAndTheHistoryIsNotUndoneByIt()
    {
        var state = InPlaySnapshotTests.BuildSe1State();
        var sink = new InPlaySnapshotTests.MirrorSink();
        using var subscription = state.Subscribe(since: null, stream: null, sink, SnapshotScopes.InPlay, ClientKinds.Gui);

        // An ended session that is history, and a card closed long ago that a delta then changes.
        var old = state.Sessions().First(s => s.Id == $"s{InPlaySnapshotTests.Sessions - 1:00000}");
        sink.Mirror.Sessions.ContainsKey(old.Id).ShouldBeFalse();
        state.PutSession(old with { Name = "renamed-after-the-snapshot" });
        sink.Mirror.Sessions[old.Id].Name.ShouldBe("renamed-after-the-snapshot", "the delta put the row into the mirror");

        state.SendHistory(sink);

        sink.Mirror.Sessions[old.Id].Name.ShouldBe("renamed-after-the-snapshot", "a newer delta wins over the history's older row");
        sink.Mirror.Sessions.Count.ShouldBe(InPlaySnapshotTests.Sessions);
        sink.Mirror.Seq.ShouldBe(state.Seq);
    }

    [Fact]
    public void ASessionRemovedBetweenTheCopyAndTheWriteOfTheHistoryStaysGone()
    {
        var state = InPlaySnapshotTests.BuildSe1State();
        var sink = new InPlaySnapshotTests.MirrorSink();
        using var subscription = state.Subscribe(since: null, stream: null, sink, SnapshotScopes.InPlay, ClientKinds.Gui);
        var old = state.Sessions().First(s => s.Id == $"s{InPlaySnapshotTests.Sessions - 1:00000}");
        var copies = 0;
        // The first copy holds the session; a removal lands before its pages are written, which would put it back.
        state.HistoryCopied = () =>
        {
            if (++copies == 1)
            {
                state.RemoveSession(old.Id);
            }
        };

        state.SendHistory(sink);

        copies.ShouldBe(2, "the copy was made again once a delta had moved the node");
        sink.Mirror.Sessions.ContainsKey(old.Id).ShouldBeFalse("the history did not bring the removed session back");
        sink.Events.OfType<SnapshotHistoryEvent>().Last().Last.ShouldBeTrue();
    }

    [Fact]
    public void HistoryOfAStateWithNoneIsOneEmptyLastPage()
    {
        var state = new NodeState(new InMemoryJournal(), new InPlaySnapshotTests.Clock(InPlaySnapshotTests.Now));
        var sink = new InPlaySnapshotTests.MirrorSink();
        using var subscription = state.Subscribe(since: null, stream: null, sink, SnapshotScopes.InPlay);

        state.SendHistory(sink);

        var page = sink.Events.OfType<SnapshotHistoryEvent>().ShouldHaveSingleItem();
        page.Last.ShouldBeTrue();
        page.Sessions.ShouldBeEmpty();
    }
}
