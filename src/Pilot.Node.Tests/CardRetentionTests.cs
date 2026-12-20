using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// #2038: closed cards older than forget-ended-after leave the live state through journaled events, are kept on disk where a card asked for by id is still found,
/// and their ids never come back. In memory against a fake clock: no process, no wall-clock wait. The scale test keeps the dropped cards in memory (the disk store is proved by the small tests here and by StateBoundTests (Slow), which is the production-scale run); the tests that read a card back by id use the kept cards in a temp folder the test removes.
/// </summary>
public sealed class CardRetentionTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset Start = new(2026, 10, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Window = TimeSpan.FromDays(3);
    private const int CardCount = 30_000;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "p2cr-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    // A clock the test moves, so the cards are raised and closed over sixty days without a wait.
    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    // Keeps every event in order, as a journal does, so the test can replay them and feed a mirror.
    private sealed class MemoryJournal : INodeJournal
    {
        public List<NodeEvent> Deltas { get; } = [];

        public SnapshotEvent? Snapshot { get; set; }

        public NodeHistory Load() => new("stream", Snapshot, [.. Deltas]);

        public void Append(NodeEvent nodeEvent, ReadOnlyMemory<byte> json)
        {
            if (nodeEvent is not SnapshotEvent)
            {
                Deltas.Add(nodeEvent);
            }
        }
    }

    private static readonly string[] Kinds = ["pr-fix-left", "watchtower-stopped", "session-compacted", "usage-high", "disk-swept", "update", "autopilot-ran"];

    private NodeState Open(INodeJournal journal, Clock clock, ICardRecords? records = null) => new(journal, clock) { CardRecords = records ?? new CardRecords(_root) };

    private static FlightRow Flight(string code) => new()
    {
        Code = code, Repo = "pilot", RepoPath = "/r", Issue = 1, Title = "t", Branch = "flight/x", Worktree = "/w", Base = "main", State = FlightState.Flying,
        CreatedAt = Start, PullRequest = null, ReviewRounds = [],
    };

    private static bool ShouldStay(CardRow c, DateTimeOffset now) =>
        c.State == CardState.Open || (c.ClosedAt ?? c.At) > now - Window || c.Subject.StartsWith("flight/KEEP1", StringComparison.Ordinal);

    [Fact]
    public async Task AfterTheSweepsTheStateHoldsOnlyOpenRecentOrFlightCardsAndNoIdComesBackAfterAReplayOrASnapshotReload()
    {
        var journal = new MemoryJournal();
        var clock = new Clock(Start);
        var records = new MemoryCardRecords();
        var state = Open(journal, clock, records);
        var mirror = new NodeMirror();
        mirror.Apply(state.Snapshot());
        state.PutFlight(Flight("KEEP1"));

        // 30,000 node-wide cards over 60 days, a few left open, a few about a flight that is still in the state.
        var step = TimeSpan.FromDays(60) / CardCount;
        for (var i = 1; i <= CardCount; i++)
        {
            clock.Now = Start + (step * i);
            var kind = Kinds[i % Kinds.Length];
            var about = i % 997 == 0 ? "flight/KEEP1" : $"node/{kind}/{i}";
            var card = state.RaiseCard(CardBin.ForYou, kind, about, $"{kind} {i}");
            if (i % 1000 != 0)
            {
                state.CloseCard(card.Id, i % 3 == 0 ? "dismissed" : "handled", "cli").ShouldBeTrue();
            }
        }
        var now = Start + TimeSpan.FromDays(60) + TimeSpan.FromHours(1);
        clock.Now = now;
        var fed = journal.Deltas.Count;
        foreach (var delta in journal.Deltas)
        {
            mirror.Apply(delta);
        }
        var all = state.Cards().ToArray();
        all.Length.ShouldBe(CardCount);
        mirror.Cards.Count.ShouldBe(all.Length);

        var sweep = new CardRetentionSweep(state, clock) { Pause = TimeSpan.Zero, After = () => Window };
        var removed = await sweep.SweepAsync(Ct);
        (await sweep.SweepAsync(Ct)).ShouldBe(0);

        var expected = all.Where(c => ShouldStay(c, now)).Select(c => c.Id).Order().ToArray();
        removed.ShouldBe(all.Length - expected.Length);
        removed.ShouldBeGreaterThan(20_000);
        state.Cards().Select(c => c.Id).Order().ToArray().ShouldBe(expected);
        state.Cards().All(c => ShouldStay(c, now)).ShouldBeTrue();

        // Batches of a few hundred, never one event per card.
        var events = journal.Deltas.Skip(fed).OfType<CardsRemovedEvent>().ToList();
        events.Count.ShouldBe((int)Math.Ceiling(removed / 300.0));
        events.ShouldAllBe(e => e.Ids.Length <= 300);
        // Every id a removal event names is in the store by the end; that each was saved before its event is the Save-then-drop order in the code, proved with the disk store by the small tests.
        events.SelectMany(e => e.Ids).ShouldAllBe(id => records.Has(id));

        foreach (var delta in journal.Deltas.Skip(fed))
        {
            mirror.Apply(delta);
        }
        mirror.Cards.Keys.Order().ToArray().ShouldBe(expected);

        // Ids never come back: after the drop, after a journal replay and after a snapshot reload.
        var highest = all.Where(c => c.Id[0] == 'c').Max(c => int.Parse(c.Id[1..]));
        string NextNodeWide(NodeState s) => s.RaiseCard(CardBin.ForYou, "update", "node/fresh", "fresh").Id;
        var snapshot = state.Snapshot();
        var replayed = Open(journal, clock, records);
        replayed.Cards().Select(c => c.Id).Order().ToArray().ShouldBe(expected);
        var reloaded = Open(new MemoryJournal { Snapshot = snapshot }, clock, records);
        reloaded.Cards().Select(c => c.Id).Order().ToArray().ShouldBe(expected);
        foreach (var each in new[] { state, replayed, reloaded })
        {
            NextNodeWide(each).ShouldBe($"c{highest + 1}");
        }
    }

    [Fact]
    public async Task AFlightsCardIdsAreNotReusedAfterTheCardsLeaveEvenWithTheFlightGone()
    {
        var clock = new Clock(Start);
        var journal = new MemoryJournal();
        // A closed card of a flight the node no longer holds, replayed from the journal: its flight number 7 is the highest given.
        journal.Deltas.Add(new CardChangedEvent
        {
            Seq = 1, At = Start,
            Card = new CardRow
            {
                Id = "GONE1c7", Bin = CardBin.ForYou, Kind = "leg-failed", Subject = "session/old", Title = "old", At = Start, Choices = [],
                State = CardState.Closed, Outcome = "handled", ClosedBy = "cli", ClosedAt = Start,
            },
        });
        clock.Now = Start + TimeSpan.FromDays(30);
        var state = Open(journal, clock);
        (await new CardRetentionSweep(state, clock) { Pause = TimeSpan.Zero, After = () => Window }.SweepAsync(Ct)).ShouldBe(1);
        state.Cards().ShouldBeEmpty();

        void Check(NodeState s)
        {
            s.PutFlight(Flight("GONE1"));
            s.RaiseCard(CardBin.ForYou, "leg-failed", "flight/GONE1/leg", "again").Id.ShouldBe("GONE1c8");
        }
        Check(state);
        var replayed = Open(journal, clock);
        Check(replayed);
        var snapshotJournal = new MemoryJournal { Snapshot = replayed.Snapshot() };
        snapshotJournal.Snapshot.ShouldNotBeNull().FlightCardHighWater.ShouldNotBeNull().ShouldContainKeyAndValue("GONE1", 8);
    }

    [Fact]
    public async Task ACauseAPersonDismissedIsNotRaisedAgainInsideTheHoldAndTheSweepDoesNotTakeItEarly()
    {
        var clock = new Clock(Start);
        var journal = new MemoryJournal();
        var state = Open(journal, clock);
        var first = state.RaiseCard(CardBin.ForYou, "watchtower-stopped", "node/watchtower", "Watchtower stopped");
        clock.Now = Start + TimeSpan.FromHours(1);
        state.CloseCard(first.Id, "dismissed", "cli").ShouldBeTrue();

        // Shorter than the hold: the dismissal is still read, so the card stays however short the setting is asked to be.
        clock.Now = Start + TimeSpan.FromHours(12);
        (await new CardRetentionSweep(state, clock) { Pause = TimeSpan.Zero, After = () => TimeSpan.FromMinutes(1) }.SweepAsync(Ct)).ShouldBe(0);
        state.RaiseCard(CardBin.ForYou, "watchtower-stopped", "node/watchtower", "Watchtower stopped").Id.ShouldBe(first.Id);
        state.Cards().Length.ShouldBe(1);

        // Past the hold and the setting it goes, and the cause rings again with a new id.
        clock.Now = Start + TimeSpan.FromDays(10);
        (await new CardRetentionSweep(state, clock) { Pause = TimeSpan.Zero, After = () => Window }.SweepAsync(Ct)).ShouldBe(1);
        state.RaiseCard(CardBin.ForYou, "watchtower-stopped", "node/watchtower", "Watchtower stopped").Id.ShouldBe("c2");
    }

    [Fact]
    public async Task ACardTheSweepTookOutIsFoundOnDiskByIdAndAnUnknownOneIsNot()
    {
        var clock = new Clock(Start);
        var state = Open(new MemoryJournal(), clock);
        var old = state.RaiseCard(CardBin.ForYou, "update", "node/update", "Update 1");
        state.CloseCard(old.Id, "handled", "cli").ShouldBeTrue();
        clock.Now = Start + TimeSpan.FromDays(30);
        var fresh = state.RaiseCard(CardBin.ForYou, "update", "node/update/2", "Update 2");

        (await new CardRetentionSweep(state, clock) { Pause = TimeSpan.Zero, After = () => Window }.SweepAsync(Ct)).ShouldBe(1);

        state.FindCard(old.Id).ShouldBeNull();
        var kept = state.FindDroppedCard(old.Id).ShouldNotBeNull();
        kept.Card.Title.ShouldBe("Update 1");
        kept.Card.State.ShouldBe(CardState.Closed);
        kept.DroppedAt.ShouldBe(clock.Now);
        state.FindDroppedCard(fresh.Id).ShouldBeNull("a live card is not read from disk");
        state.FindDroppedCard("c999").ShouldBeNull();
        state.NoCardText(old.Id).ShouldContain("closed");
        state.NoCardText(old.Id).ShouldContain("dropped");
        state.NoCardText("c999").ShouldBe("There is no card c999");
        Directory.EnumerateFiles(Path.Combine(_root, "cards"), "*.jsonl").ShouldHaveSingleItem();
    }

    [Fact]
    public async Task OffKeepsEveryCardAndAnOpenCardIsNeverTaken()
    {
        var clock = new Clock(Start);
        var state = Open(new MemoryJournal(), clock);
        var open = state.RaiseCard(CardBin.ForYou, "update", "node/a", "open");
        var closed = state.RaiseCard(CardBin.ForYou, "update", "node/b", "closed");
        state.CloseCard(closed.Id, "handled", "cli").ShouldBeTrue();
        clock.Now = Start + TimeSpan.FromDays(90);

        (await new CardRetentionSweep(state, clock) { Pause = TimeSpan.Zero, After = () => null }.SweepAsync(Ct)).ShouldBe(0);
        state.Cards().Length.ShouldBe(2);
        (await new CardRetentionSweep(state, clock) { Pause = TimeSpan.Zero, After = () => Window }.SweepAsync(Ct)).ShouldBe(1);
        state.Cards().Select(c => c.Id).ShouldBe([open.Id]);
        state.RemoveCards([open.Id], clock.Now).ShouldBe(0);
    }

    [Fact]
    public void TheSettingCannotBeSetBelowTheLongestHoldAndSaysSo()
    {
        var refused = NodeSettings.With(new NodeSettings(), "forget-ended-after", ["12h"]);
        refused.Settings.ShouldBeNull();
        refused.Error.ShouldNotBeNull().ShouldContain("1 day");
        NodeSettings.With(new NodeSettings(), "forget-ended-after", ["1d"]).Settings.ShouldNotBeNull();
    }
}
