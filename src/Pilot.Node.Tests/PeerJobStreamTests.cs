using System.Net.WebSockets;
using System.Threading.Channels;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// pilot #2265: a fleet peer's job stream lives through a pong that is several seconds late, ends when a ping gets none, goes on being read while
/// its reader is busy, says where it is so it can be opened there again, and says the peer was heard from while nothing happens. A fake peer
/// that pings and ends a stream as .NET does, on a fake clock.
/// </summary>
public sealed class PeerJobStreamTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset T0 = new(2026, 12, 2, 9, 0, 0, TimeSpan.Zero);

    private readonly TimerTime _time = new(T0);
    private readonly List<(long? Since, string? Stream, TimeSpan KeepAlive)> _opens = [];
    private readonly TaskCompletionSource<KeptAlivePeerEvents> _opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TimeSpan? _pongDelay = TimeSpan.FromSeconds(1);

    private PeerJobStream Jobs() => new((since, stream, keepAlive, _) =>
    {
        _opens.Add((since, stream, keepAlive));
        var events = new KeptAlivePeerEvents(_time, keepAlive) { PongDelay = _pongDelay };
        _opened.SetResult(events);
        return Task.FromResult<IPeerEvents>(events);
    }, _time);

    private static JobRow Job(string id, JobState state = JobState.Running) => new()
    {
        Id = id, Command = "dotnet test", Cwd = "/w", Kind = JobKind.Run, State = state, LogPath = "", Timeout = TimeSpan.FromMinutes(5),
        QueuedAt = T0, StartedAt = T0,
    };

    private static SnapshotEvent Snapshot(long seq, params JobRow[] jobs) =>
        new() { Seq = seq, At = T0, Stream = "s1", Notes = [], Flights = [], Sessions = [], Cards = [], Jobs = jobs, Usage = new UsageRow { ReadAt = T0 } };

    private static JobAddedEvent Added(long seq, string id) => new() { Seq = seq, At = T0, Job = Job(id) };

    /// <summary>Takes the next rows the stream hands out; they are there or about to be, so the wait is on the test's own token.</summary>
    private static async Task<PeerJobRows> NextAsync(IAsyncEnumerator<PeerJobRows> rows)
    {
        (await rows.MoveNextAsync()).ShouldBeTrue();
        return rows.Current;
    }

    /// <summary>Opens the stream and takes the rows of a snapshot numbered 10.</summary>
    private async Task<KeptAlivePeerEvents> UpAsync(IAsyncEnumerator<PeerJobRows> rows)
    {
        var first = NextAsync(rows);
        var events = await _opened.Task.WaitAsync(Ct);
        events.Send(Snapshot(10, Job("j1")));
        (await first).At.ShouldBe(new PeerStreamPoint("s1", 10));
        // The next read runs, so a pong is taken when it arrives.
        await events.WhenReading(2).WaitAsync(Ct);
        return events;
    }

    // A second at a time, so that each timer is fired about when it is due.
    private void Pass(TimeSpan time)
    {
        for (var passed = TimeSpan.Zero; passed < time; passed += TimeSpan.FromSeconds(1))
        {
            _time.Advance(TimeSpan.FromSeconds(1));
        }
    }

    [Fact]
    public async Task APongFiveSecondsLateLeavesTheStreamOpen()
    {
        _pongDelay = TimeSpan.FromSeconds(5);
        // A quiet stream goes on saying it is there, so rows that never come end the wait here.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        await using var rows = Jobs().RowsAsync(after: null, deadline.Token).GetAsyncEnumerator(deadline.Token);
        var events = await UpAsync(rows);

        Pass(TimeSpan.FromSeconds(100));
        events.FailedAt.ShouldBeNull();
        events.Pongs.ShouldBeGreaterThanOrEqualTo(5);
        events.Send(Added(11, "j2"));

        var next = await NextAsync(rows);
        while (next.Rows.Length == 0)
        {
            next = await NextAsync(rows);
        }
        next.Rows.ShouldHaveSingleItem().Id.ShouldBe("j2");
        _opens.ShouldBe([(null, null, TimeSpan.FromSeconds(15))]);
    }

    [Fact]
    public async Task APeerThatNeverAnswersAPingEndsTheStreamWithinFortySeconds()
    {
        _pongDelay = null;
        await using var rows = Jobs().RowsAsync(after: null, Ct).GetAsyncEnumerator(Ct);
        var events = await UpAsync(rows);

        Pass(PeerJobStream.QuietAfter - TimeSpan.FromSeconds(1));

        var ended = events.FailedAt.ShouldNotBeNull();
        (ended - T0).ShouldBeLessThanOrEqualTo(TimeSpan.FromSeconds(40));
        await Should.ThrowAsync<WebSocketException>(async () => await rows.MoveNextAsync());
    }

    [Fact]
    public async Task AReaderThatTakesNothingForTwoKeepAlivesDoesNotStopTheReading()
    {
        await using var rows = Jobs().RowsAsync(after: null, Ct).GetAsyncEnumerator(Ct);
        var events = await UpAsync(rows);
        var sent = 0;

        // Nothing is taken for a minute, while events and pongs go on arriving.
        for (var second = 1; second <= 60; second++)
        {
            _time.Advance(TimeSpan.FromSeconds(1));
            if (second % 10 == 0)
            {
                sent++;
                events.Send(Added(10 + sent, $"j{sent + 1}"));
                await events.WhenReading(2 + sent).WaitAsync(Ct);
            }
        }

        events.FailedAt.ShouldBeNull();
        for (var taken = 1; taken <= sent; taken++)
        {
            var next = await NextAsync(rows);
            next.At.ShouldBe(new PeerStreamPoint("s1", 10 + taken));
            next.Rows.ShouldHaveSingleItem().Id.ShouldBe($"j{taken + 1}");
        }
    }

    [Fact]
    public async Task AQuietStreamSaysTheSamePlaceWithNoRowsEveryFortySeconds()
    {
        PeerJobStream.QuietAfter.ShouldBe(TimeSpan.FromSeconds(40));
        await using var rows = Jobs().RowsAsync(after: null, Ct).GetAsyncEnumerator(Ct);
        await UpAsync(rows);

        for (var quiet = 0; quiet < 2; quiet++)
        {
            var next = NextAsync(rows);
            // The ping's timer and the quiet time's.
            await _time.WhenWaiting(2).WaitAsync(Ct);
            Pass(PeerJobStream.QuietAfter - TimeSpan.FromSeconds(1));
            next.IsCompleted.ShouldBeFalse();
            Pass(TimeSpan.FromSeconds(1));

            var said = await next;
            said.Rows.ShouldBeEmpty();
            said.Snapshot.ShouldBeFalse();
            said.At.ShouldBe(new PeerStreamPoint("s1", 10));
        }
    }

    [Fact]
    public async Task AStreamThatHasSentNoSnapshotSaysNothingHoweverLongItIsQuiet()
    {
        await using var rows = Jobs().RowsAsync(after: null, Ct).GetAsyncEnumerator(Ct);
        var first = NextAsync(rows);
        var events = await _opened.Task.WaitAsync(Ct);
        await events.WhenReading(1).WaitAsync(Ct);

        Pass(PeerJobStream.QuietAfter * 3);
        first.IsCompleted.ShouldBeFalse();
        events.FailedAt.ShouldBeNull();
        events.Send(Snapshot(10, Job("j1")));

        (await first).Snapshot.ShouldBeTrue();
    }

    [Fact]
    public async Task AnEventThatLandsAsTheQuietTimeRunsOutIsTakenAndTheStreamGoesOn()
    {
        var events = new QuietAsItLands();
        var stream = new PeerJobStream((_, _, _, _) => Task.FromResult<IPeerEvents>(events), events);
        await using var rows = stream.RowsAsync(after: null, Ct).GetAsyncEnumerator(Ct);
        var first = NextAsync(rows);
        await events.Waiting.WaitAsync(Ct);

        events.Land(Snapshot(10, Job("j1")));

        (await first).At.ShouldBe(new PeerStreamPoint("s1", 10));
    }

    /// <summary>
    /// A clock and a stream in one, for the one order a test cannot reach by passing time: the quiet time's timer fires after the read has its
    /// event and before the wait on the read has seen it.
    /// </summary>
    private sealed class QuietAsItLands : TimeProvider, IPeerEvents
    {
        private readonly TaskCompletionSource<NodeEvent?> _first = new();
        private readonly TaskCompletionSource _waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Action? _quiet;
        private int _reads;

        /// <summary>Completes once the quiet time of a read is being waited for.</summary>
        public Task Waiting => _waiting.Task;

        public void Land(NodeEvent next) => _first.SetResult(next);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _quiet ??= () => callback(state);
            _waiting.TrySetResult();
            return new Unfired();
        }

        public ValueTask<NodeEvent?> ReadAsync(CancellationToken cancellationToken)
        {
            if (_reads++ > 0)
            {
                var never = new TaskCompletionSource<NodeEvent?>(TaskCreationOptions.RunContinuationsAsynchronously);
                cancellationToken.Register(() => never.TrySetCanceled(cancellationToken));
                return new(never.Task);
            }
            // Registered before the reader's wait, so it runs first when the event lands.
            _ = _first.Task.ContinueWith(_ => _quiet?.Invoke(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return new(_first.Task);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private sealed class Unfired : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task EveryNumberedEventMovesThePlaceAndAnUnnumberedOneDoesNot()
    {
        await using var rows = Jobs().RowsAsync(after: null, Ct).GetAsyncEnumerator(Ct);
        var first = NextAsync(rows);
        var events = await _opened.Task.WaitAsync(Ct);
        events.Send(Snapshot(10, Job("j1")));
        var snapshot = await first;
        snapshot.Snapshot.ShouldBeTrue();
        snapshot.Rows.ShouldHaveSingleItem().Id.ShouldBe("j1");

        events.Send(Added(11, "j2"));
        events.Send(new ChatChangedEvent { Seq = 0, At = T0 });
        events.Send(new OthersShowCardsEvent { Seq = 0, At = T0, Shown = true });
        events.Send(new SnapshotHistoryEvent { Seq = 0, At = T0, Page = 0, Last = true });
        events.Send(new FlightAddedEvent
        {
            Seq = 12, At = T0,
            Flight = new FlightRow
            {
                Code = "PIL1", Repo = "pilot", RepoPath = "/r/pilot", Issue = 1, Branch = "flight/pil1", Worktree = "/r/plane", Base = "origin/main",
                State = FlightState.Flying, CreatedAt = T0,
            },
        });
        events.Send(new JobChangedEvent { Seq = 13, At = T0, Job = Job("j2", JobState.Succeeded) });
        events.Send(null);

        var added = await NextAsync(rows);
        added.Rows.ShouldHaveSingleItem().Id.ShouldBe("j2");
        added.At.ShouldBe(new PeerStreamPoint("s1", 11));
        var other = await NextAsync(rows);
        other.Rows.ShouldBeEmpty();
        other.At.ShouldBe(new PeerStreamPoint("s1", 12));
        var changed = await NextAsync(rows);
        changed.Rows.ShouldHaveSingleItem().State.ShouldBe(JobState.Succeeded);
        changed.At.ShouldBe(new PeerStreamPoint("s1", 13));
        changed.Snapshot.ShouldBeFalse();
        (await rows.MoveNextAsync()).ShouldBeFalse("the peer closed it");
    }

    [Fact]
    public async Task ASkippedNumberEndsTheStreamAfterTheRowsBeforeIt()
    {
        await using var rows = Jobs().RowsAsync(after: null, Ct).GetAsyncEnumerator(Ct);
        var events = await UpAsync(rows);

        events.Send(Added(11, "j2"));
        events.Send(Added(13, "j3"));

        (await NextAsync(rows)).Rows.ShouldHaveSingleItem().Id.ShouldBe("j2");
        await Should.ThrowAsync<InvalidDataException>(async () => await rows.MoveNextAsync());
    }

    [Fact]
    public async Task ADeltaBeforeAnyPlaceEndsTheStream()
    {
        await using var rows = Jobs().RowsAsync(after: null, Ct).GetAsyncEnumerator(Ct);
        var first = rows.MoveNextAsync().AsTask();
        var events = await _opened.Task.WaitAsync(Ct);

        events.Send(Added(11, "j2"));

        await Should.ThrowAsync<InvalidDataException>(() => first);
    }

    [Fact]
    public async Task GivenAPlaceItOpensAfterItAndTakesTheNextNumber()
    {
        await using var rows = Jobs().RowsAsync(new PeerStreamPoint("s1", 10), Ct).GetAsyncEnumerator(Ct);
        var first = NextAsync(rows);
        var events = await _opened.Task.WaitAsync(Ct);

        events.Send(Added(11, "j2"));

        var next = await first;
        next.Snapshot.ShouldBeFalse();
        next.At.ShouldBe(new PeerStreamPoint("s1", 11));
        next.Rows.ShouldHaveSingleItem().Id.ShouldBe("j2");
        _opens.ShouldBe([(10L, "s1", PeerJobStream.KeepAlive)]);
    }

    [Fact]
    public async Task DisposingTheReaderEndsTheReadingAndClosesTheStream()
    {
        KeptAlivePeerEvents events;
        await using (var rows = Jobs().RowsAsync(after: null, Ct).GetAsyncEnumerator(Ct))
        {
            events = await UpAsync(rows);
        }

        events.ReadCancelled.ShouldBeTrue();
        events.Disposed.ShouldBeTrue();
    }
}

/// <summary>
/// A peer's stream on a fake clock that keeps itself alive as .NET's WebSocket does: a ping every keep-alive while none is unanswered, the pong
/// read only while a read runs, and the stream ended with a <see cref="WebSocketException"/> when none was read within the keep-alive again.
/// The test writes the events.
/// </summary>
internal sealed class KeptAlivePeerEvents : IPeerEvents
{
    private readonly object _gate = new();
    private readonly Channel<NodeEvent?> _events = Channel.CreateUnbounded<NodeEvent?>();
    private readonly List<(int Count, TaskCompletionSource Done)> _waiters = [];
    private readonly TimeProvider _time;
    private readonly TimeSpan _keepAlive;
    private readonly ITimer _ping;
    private ITimer? _pong;
    private ITimer? _deadline;
    private bool _awaited;
    private bool _arrived;
    private bool _reading;
    private int _reads;

    public KeptAlivePeerEvents(TimeProvider time, TimeSpan keepAlive)
    {
        _time = time;
        _keepAlive = keepAlive;
        _ping = time.CreateTimer(_ => Ping(), null, keepAlive, keepAlive);
    }

    /// <summary>How long after a ping its pong arrives; null when the peer answers none.</summary>
    public TimeSpan? PongDelay { get; init; }

    /// <summary>When the stream was ended for want of a pong; null while it was not.</summary>
    public DateTimeOffset? FailedAt { get; private set; }

    /// <summary>How many pongs were read.</summary>
    public int Pongs { get; private set; }

    public bool ReadCancelled { get; private set; }

    public bool Disposed { get; private set; }

    public void Send(NodeEvent? next) => _events.Writer.TryWrite(next);

    /// <summary>Completes once a read has been started <paramref name="count"/> times.</summary>
    public Task WhenReading(int count)
    {
        lock (_gate)
        {
            if (_reads >= count)
            {
                return Task.CompletedTask;
            }
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Add((count, done));
            return done.Task;
        }
    }

    public async ValueTask<NodeEvent?> ReadAsync(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            _reading = true;
            _reads++;
            Take();
            foreach (var waiter in _waiters.Where(w => w.Count <= _reads).ToList())
            {
                _waiters.Remove(waiter);
                waiter.Done.TrySetResult();
            }
        }
        try
        {
            // WaitToReadAsync throws what completed the channel, as it is.
            while (await _events.Reader.WaitToReadAsync(cancellationToken))
            {
                if (_events.Reader.TryRead(out var next))
                {
                    return next;
                }
            }
            return null;
        }
        catch (OperationCanceledException)
        {
            ReadCancelled = true;
            throw;
        }
        finally
        {
            lock (_gate)
            {
                _reading = false;
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            Disposed = true;
            Stop();
        }
        return ValueTask.CompletedTask;
    }

    private void Ping()
    {
        lock (_gate)
        {
            if (_awaited || Disposed || FailedAt is not null)
            {
                return;
            }
            _awaited = true;
            _arrived = false;
            _deadline = _time.CreateTimer(_ => Expire(), null, _keepAlive, Timeout.InfiniteTimeSpan);
            if (PongDelay is { } delay)
            {
                _pong = _time.CreateTimer(_ => Arrive(), null, delay, Timeout.InfiniteTimeSpan);
            }
        }
    }

    private void Arrive()
    {
        lock (_gate)
        {
            _arrived = true;
            if (_reading)
            {
                Take();
            }
        }
    }

    // Under the gate: a pong that has arrived is read.
    private void Take()
    {
        if (!_awaited || !_arrived)
        {
            return;
        }
        _awaited = false;
        Pongs++;
        _pong?.Dispose();
        _deadline?.Dispose();
    }

    private void Expire()
    {
        lock (_gate)
        {
            if (!_awaited || Disposed)
            {
                return;
            }
            FailedAt = _time.GetUtcNow();
            Stop();
        }
        _events.Writer.TryComplete(new WebSocketException(WebSocketError.Faulted, "The WebSocket didn't receive a Pong frame in response to a Ping frame"));
    }

    private void Stop()
    {
        _ping.Dispose();
        _pong?.Dispose();
        _deadline?.Dispose();
    }
}
