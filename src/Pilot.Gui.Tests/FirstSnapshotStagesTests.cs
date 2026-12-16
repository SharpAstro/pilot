using System.Diagnostics;
using Pilot.Contracts;
using Pilot.Ui;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// The window side of a fresh GUI's first snapshot (pilot #1716), on a snapshot the size of SE1's (3,423 sessions, 117 flights, its cards): the feed
/// applying it, and the pages built from it, each with its time and its allocation written to the test output; and the order of a connection's start:
/// the first snapshot is read and applied without waiting for the node-info and page asks that used to sit in front of its read.
/// </summary>
public sealed class FirstSnapshotStagesTests(Xunit.ITestOutputHelper output)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 500 && !done(); i++)
        {
            await Task.Delay(10, Ct);
        }
        done().ShouldBeTrue();
    }

    private static NodeInfo Info() => new()
    {
        WireVersion = 1, Version = "2.0.9", MachineName = "DESKTOP-7", MachinePrefix = "SE1", ProcessId = 1, StartedAt = Live.At,
        DataFolder = "/d", SocketPath = "/s", Stream = "s-se1",
    };

    private static SnapshotEvent Se1Snapshot()
    {
        var sessions = new SessionRow[3423];
        for (var i = 0; i < sessions.Length; i++)
        {
            sessions[i] = Live.Row($"s{i:00000}", $"se1-pil{i}-worker", i < 12 ? SessionState.Working : SessionState.Ended) with { Flight = $"PIL{i % 117}" };
        }
        var flights = new FlightRow[117];
        for (var i = 0; i < flights.Length; i++)
        {
            flights[i] = new FlightRow { Code = $"PIL{i}", Repo = "pilot", RepoPath = "/r", Issue = i + 1, Branch = $"flight/pil{i}", Worktree = "/r/w", Base = "main", State = FlightState.Flying, CreatedAt = Live.At };
        }
        var cards = new CardRow[400];
        for (var i = 0; i < cards.Length; i++)
        {
            cards[i] = new CardRow { Id = $"c{i}", Bin = CardBin.ForYou, Kind = "landed", Subject = $"flight/PIL{i % 117}", Title = $"PIL{i % 117} landed", Detail = new string('d', 400), At = Live.At, State = i < 40 ? CardState.Open : CardState.Closed };
        }
        return new SnapshotEvent { Seq = 1, At = Live.At, Stream = "s-se1", Sessions = sessions, Flights = flights, Cards = cards, Notes = [] };
    }

    [Fact]
    public async Task AnSe1SizedFirstSnapshotIsAppliedAndItsPagesBuiltAndEachStageIsTimedAndCounted()
    {
        var node = new FakeNode();
        await using var feed = new NodeFeed(node.Open, "node.sock", TimeSpan.FromMilliseconds(20), nodeInfo: _ => Task.FromResult(Info()));
        feed.Start();
        await Until(() => node.OpenCount == 1);
        var snapshot = Se1Snapshot();

        var before = GC.GetTotalAllocatedBytes(precise: false);
        var gen2 = GC.CollectionCount(2);
        var applying = Stopwatch.StartNew();
        var seen = feed.Version;
        node.Send(snapshot);
        await Until(() => feed.Version > seen && feed.Connected);
        var appliedMs = applying.Elapsed.TotalMilliseconds;
        var appliedBytes = GC.GetTotalAllocatedBytes(precise: false) - before;

        // The first build of each page the builder makes, the first of them cold.
        var stages = new List<string>();
        T Timed<T>(string name, Func<T> build)
        {
            var bytesBefore = GC.GetAllocatedBytesForCurrentThread();
            var watch = Stopwatch.StartNew();
            var built = build();
            stages.Add($"{name} {watch.Elapsed.TotalMilliseconds:0.#} ms, {(GC.GetAllocatedBytesForCurrentThread() - bytesBefore) / 1024} KB");
            return built;
        }
        var screen = Timed("sessions page", () => feed.Screen(Live.At));
        var flights = Timed("flights page", () => feed.Flights(Live.At));
        var cards = Timed("cards", feed.Cards);
        var again = Timed("sessions page again (kept)", () => feed.Screen(Live.At));

        output.WriteLine($"apply of the first snapshot {appliedMs:0.#} ms, about {appliedBytes / 1024} KB allocated, {GC.CollectionCount(2) - gen2} gen2 collections");
        foreach (var stage in stages)
        {
            output.WriteLine(stage);
        }

        screen.Lines.Count.ShouldBe(3423);
        flights.Lines.Count.ShouldBe(117);
        cards.Open.Count.ShouldBe(40);
        again.ShouldBeSameAs(screen);
    }

    [Fact]
    public async Task TheFirstSnapshotIsAppliedWhileTheNodeInfoAskIsStillOutstanding()
    {
        // Before: the feed asked the node what it is (an HTTP call, a cold process's first) and told it the page before it read anything, so a slow
        // answer held the first snapshot back by that long. Now the read starts at once and the answer lands beside it.
        var node = new FakeNode();
        var infoAsked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var infoAnswer = new TaskCompletionSource<NodeInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var feed = new NodeFeed(node.Open, "node.sock", TimeSpan.FromMilliseconds(20), nodeInfo: async ct =>
        {
            infoAsked.TrySetResult();
            return await infoAnswer.Task.WaitAsync(ct);
        });
        feed.Start();
        await Until(() => node.OpenCount == 1);
        await infoAsked.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);

        node.Send(Live.Snapshot(1, "s-se1", Live.Row("a", "alpha"), Live.Row("b", "beta")));
        await Until(() => feed.Screen(Live.At).Lines.Count == 2);
        feed.Connected.ShouldBeTrue();
        infoAnswer.Task.IsCompleted.ShouldBeFalse("the snapshot was applied with the node-info ask still waiting");
        feed.Node.ShouldBeNull();

        var seen = feed.Version;
        infoAnswer.SetResult(Info());
        await Until(() => feed.Version > seen && feed.Node is not null);
        feed.Node.ShouldNotBeNull().MachinePrefix.ShouldBe("SE1");
    }
}
