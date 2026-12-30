using System.Threading.Channels;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// pilot #1445: a fleet peer's load comes from a stream kept open, not a whole snapshot read every 5 s. The first ask reads the snapshot; the
/// asks after it are answered from the mirror its deltas keep; a dropped stream resumes from the mirror's number, and an ask waits for it; a
/// peer that cannot be opened fails the ask; nobody asking closes the stream. A fake peer whose events the test writes.
/// </summary>
public sealed class PeerLoadStreamTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset T0 = new(2026, 12, 2, 9, 0, 0, TimeSpan.Zero);

    private readonly TimerTime _time = new(T0);
    private readonly List<(long? Since, string? Stream)> _opens = [];
    private readonly List<FakeEvents> _connections = [];
    private Exception? _refuse;

    private PeerLoadStream Loads() => new((since, stream, _) =>
    {
        if (_refuse is { } refused)
        {
            throw refused;
        }
        var events = new FakeEvents();
        lock (_connections)
        {
            _opens.Add((since, stream));
            _connections.Add(events);
        }
        return Task.FromResult<IPeerEvents>(events);
    }, _time) { ResumeAfter = TimeSpan.Zero };

    private FakeEvents Connection(int index)
    {
        lock (_connections)
        {
            return _connections[index];
        }
    }

    private static FlightRow Flight(string code, FlightState state = FlightState.Flying) => new()
    {
        Code = code, Repo = "pilot", RepoPath = "/r/pilot", Issue = 1, Branch = $"flight/{code.ToLowerInvariant()}", Worktree = "/r/plane",
        Base = "origin/main", State = state, CreatedAt = T0,
    };

    private static SnapshotEvent Snapshot(long seq, params FlightRow[] flights) =>
        new() { Seq = seq, At = T0, Stream = "s1", Notes = [], Flights = flights, Sessions = [], Cards = [], Usage = new UsageRow { ReadAt = T0 } };

    private sealed class FakeEvents : IPeerEvents
    {
        private readonly Channel<NodeEvent?> _events = Channel.CreateUnbounded<NodeEvent?>();

        public bool Disposed { get; private set; }

        public void Send(NodeEvent? next) => _events.Writer.TryWrite(next);

        public void Fail(Exception ex) => _events.Writer.TryComplete(ex);

        public async ValueTask<NodeEvent?> ReadAsync(CancellationToken cancellationToken) => await _events.Reader.ReadAsync(cancellationToken);

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task TheFirstAskReadsTheSnapshotAndLaterAsksAreAnsweredFromItsDeltasOnOneStream()
    {
        await using var loads = Loads();
        var first = loads.LoadAsync(Ct);
        await Eventually.Holds(() => loads.Opens == 1, Ct);
        Connection(0).Send(Snapshot(10, Flight("PIL1")));

        (await first).Flights.Select(f => f.Code).ShouldBe(["PIL1"]);

        Connection(0).Send(new FlightAddedEvent { Seq = 11, At = T0, Flight = Flight("PIL2") });
        Connection(0).Send(new FlightChangedEvent { Seq = 12, At = T0, Flight = Flight("PIL1", FlightState.Landed) });
        // Wait for BOTH deltas: the add (two flights) and the change (PIL1 landed) are applied one after the other, so waiting for the
        // count alone let the assertion below race the change on a slow runner (merge-queue run 46841953636, PR #1672).
        await Eventually.Holds(() => loads.LoadAsync(Ct).Result.Flights is { Length: 2 } flights
            && flights.Single(f => f.Code == "PIL1").State == FlightState.Landed, Ct);

        var load = await loads.LoadAsync(Ct);
        load.Flights.Single(f => f.Code == "PIL1").State.ShouldBe(FlightState.Landed);
        load.Usage.ShouldNotBeNull();
        loads.Opens.ShouldBe(1, "one stream, not a snapshot an ask");
        _opens.ShouldBe([(null, null)]);
    }

    [Fact]
    public async Task ADroppedStreamResumesFromTheMirrorsNumberAndAnAskWaitsForIt()
    {
        await using var loads = Loads();
        var first = loads.LoadAsync(Ct);
        await Eventually.Holds(() => loads.Opens == 1, Ct);
        Connection(0).Send(Snapshot(10, Flight("PIL1")));
        await first;
        Connection(0).Send(new FlightAddedEvent { Seq = 11, At = T0, Flight = Flight("PIL2") });

        // The peer drops the connection (its keep-alive got no pong, say): the next ask waits for the resume, asked after event 11 of s1.
        Connection(0).Fail(new System.Net.WebSockets.WebSocketException("The remote party closed the WebSocket connection"));
        await Eventually.Holds(() => loads.Opens == 2, Ct);
        _opens[1].ShouldBe((11L, "s1"));
        var waiting = loads.LoadAsync(Ct);
        await Task.Delay(50, Ct);
        waiting.IsCompleted.ShouldBeFalse("a mirror whose stream is down is not read");

        Connection(1).Send(new FlightAddedEvent { Seq = 12, At = T0, Flight = Flight("PIL3") });
        (await waiting).Flights.Select(f => f.Code).Order().ShouldBe(["PIL1", "PIL2", "PIL3"]);
        Connection(0).Disposed.ShouldBeTrue();
    }

    [Fact]
    public async Task APeerThatCannotBeOpenedFailsTheAskAndTheNextAskTriesAgain()
    {
        await using var loads = Loads();
        _refuse = new HttpRequestException("No connection could be made because the target machine actively refused it");

        (await Should.ThrowAsync<HttpRequestException>(() => loads.LoadAsync(Ct))).Message.ShouldContain("refused");

        _refuse = null;
        var again = loads.LoadAsync(Ct);
        await Eventually.Holds(() => loads.Opens == 1, Ct);
        Connection(0).Send(Snapshot(3, Flight("PIL9")));
        (await again).Flights.Single().Code.ShouldBe("PIL9");
    }

    [Fact]
    public async Task AStreamThatSkipsANumberIsDroppedAndTheNextOpenTakesASnapshot()
    {
        await using var loads = Loads();
        var first = loads.LoadAsync(Ct);
        await Eventually.Holds(() => loads.Opens == 1, Ct);
        Connection(0).Send(Snapshot(10, Flight("PIL1")));
        await first;

        Connection(0).Send(new FlightAddedEvent { Seq = 13, At = T0, Flight = Flight("PIL2") });

        await Eventually.Holds(() => loads.Opens == 2, Ct);
        _opens[1].ShouldBe((null, null), "the mirror missed events, so it starts again from a snapshot");
    }

    [Fact]
    public async Task NobodyAskingForTheIdleTimeClosesTheStreamAndAnAskAfterOpensItAgain()
    {
        await using var loads = Loads();
        var first = loads.LoadAsync(Ct);
        await Eventually.Holds(() => loads.Opens == 1, Ct);
        Connection(0).Send(Snapshot(10, Flight("PIL1")));
        await first;

        await _time.WhenWaiting(1);
        _time.Advance(PeerLoadStream.Idle + TimeSpan.FromSeconds(1));
        await Eventually.Holds(() => Connection(0).Disposed, Ct);

        var again = loads.LoadAsync(Ct);
        await Eventually.Holds(() => loads.Opens == 2, Ct);
        _opens[1].ShouldBe((10L, "s1"), "it resumes after what it had, and the peer sends a snapshot if it no longer holds that");
        Connection(1).Send(new FlightAddedEvent { Seq = 11, At = T0, Flight = Flight("PIL2") });
        (await again).Flights.Length.ShouldBe(2);
    }

    [Fact]
    public async Task AStreamWhosePeerStopsAnsweringIsDroppedWithinTheReadBudgetAndNoAskReadsItsMirror()
    {
        var opened = Channel.CreateUnbounded<KeptAlivePeerEvents>();
        var connections = 0;
        await using var loads = new PeerLoadStream((_, _, _) =>
        {
            // The first peer stops answering pings; the one the stream is resumed with answers.
            var events = new KeptAlivePeerEvents(_time, PeerLoadStream.KeepAlive) { PongDelay = connections++ == 0 ? null : TimeSpan.FromSeconds(1) };
            opened.Writer.TryWrite(events);
            return Task.FromResult<IPeerEvents>(events);
        }, _time) { ResumeAfter = TimeSpan.Zero };
        var first = loads.LoadAsync(Ct);
        var silent = await opened.Reader.ReadAsync(Ct);
        silent.Send(Snapshot(10, Flight("PIL1")));
        await first;
        await silent.WhenReading(2).WaitAsync(Ct);

        for (var passed = TimeSpan.Zero; passed < HeldTokenFleet.ReadBudget - TimeSpan.FromSeconds(1); passed += TimeSpan.FromSeconds(1))
        {
            _time.Advance(TimeSpan.FromSeconds(1));
        }

        var dropped = silent.FailedAt.ShouldNotBeNull();
        (dropped - T0).ShouldBeLessThan(HeldTokenFleet.ReadBudget);
        // The next open follows the drop, so the mirror's stream is known down once it is asked for.
        var answering = await opened.Reader.ReadAsync(Ct);
        var waiting = loads.LoadAsync(Ct);
        waiting.IsCompleted.ShouldBeFalse("a mirror whose stream is down is not read");

        answering.Send(new FlightAddedEvent { Seq = 11, At = T0, Flight = Flight("PIL2") });
        (await waiting).Flights.Length.ShouldBe(2);
    }

    // .NET ends a stream whose ping is unanswered within twice the keep-alive and the quarter of it its heartbeat may add.
    [Fact]
    public void TheKeepAliveEndsASilentPeersStreamInsideTheReadBudget()
    {
        PeerLoadStream.KeepAlive.ShouldBe(TimeSpan.FromSeconds(3));
        (PeerLoadStream.KeepAlive * 2 + PeerLoadStream.KeepAlive / 4).ShouldBeLessThan(HeldTokenFleet.ReadBudget);
    }

    [Fact]
    public void TheFleetMirrorKeepsWhatTheLoadReadsAndNothingElse()
    {
        var mirror = new NodeMirror { Fleet = true };
        mirror.Apply(Snapshot(1, Flight("PIL1")) with
        {
            Cards = [new CardRow { Id = "c1", Bin = CardBin.Ring, Kind = "x", Subject = "flight/PIL1", Title = "t", At = T0, State = CardState.Open }],
            Notes = [new NodeNote { Text = "n", At = T0, Who = "w" }],
        });
        mirror.Apply(new CardAddedEvent { Seq = 2, At = T0, Card = new CardRow { Id = "c2", Bin = CardBin.Ring, Kind = "x", Subject = "s", Title = "t", At = T0, State = CardState.Open } });
        mirror.Apply(new FlightAddedEvent { Seq = 3, At = T0, Flight = Flight("PIL2") });

        mirror.Cards.ShouldBeEmpty();
        mirror.Notes.ShouldBeEmpty();
        mirror.Flights.Count.ShouldBe(2);
        mirror.Usage.ShouldNotBeNull();
        mirror.Seq.ShouldBe(3);
    }
}
