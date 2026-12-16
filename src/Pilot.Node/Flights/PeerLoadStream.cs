using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>The events of one connection to a peer's stream, in order; null once the peer closed it.</summary>
public interface IPeerEvents : IAsyncDisposable
{
    ValueTask<NodeEvent?> ReadAsync(CancellationToken cancellationToken);
}

/// <summary>
/// One fleet peer's load, answered from a stream kept open (#1445). Each <see cref="LoadAsync"/> used to open the peer's event stream, read
/// its whole snapshot and close it: about 12 MB parsed here and serialized there every 5 s, per peer, for the six rows <see cref="FleetLoad"/>
/// keeps (DE1, 2026-11-28: 256 MB of stream buffers on the large object heap in 30 s). Now the first ask opens the stream and reads the
/// snapshot into a <see cref="NodeMirror"/> in its fleet mode, and every ask after it is answered from the mirror as the deltas keep it.
/// A dropped stream resumes from the mirror's number (<c>since</c> and <c>stream</c>), and while it is down an ask waits for the resume, so
/// a peer that went away fails the ask as the one-shot read did: the opener's keep-alive (<see cref="KeepAlive"/>) ends a stream whose
/// peer stopped answering within the read budget, and the mirror is never read while its stream is down. Nobody asking for
/// <see cref="Idle"/> closes it.
/// </summary>
/// <param name="open">Opens the peer's stream after the event numbered <c>since</c> of <c>stream</c>, or from a snapshot when both are null.</param>
public sealed class PeerLoadStream(Func<long?, string?, CancellationToken, Task<IPeerEvents>> open, TimeProvider time) : IAsyncDisposable
{
    /// <summary>How long a stream nobody asks of is kept open.</summary>
    public static readonly TimeSpan Idle = TimeSpan.FromMinutes(3);

    /// <summary>
    /// The WebSocket keep-alive the opener sets: a ping this often, and the stream ended when no pong comes within it again, so a peer
    /// that stopped answering ends its stream inside <see cref="HeldTokenFleet.ReadBudget"/>, as a one-shot read would have timed out.
    /// </summary>
    public static readonly TimeSpan KeepAlive = TimeSpan.FromSeconds(3);

    private readonly object _gate = new();
    private NodeMirror _mirror = new() { Fleet = true };
    private bool _live;
    private Task? _loop;
    private CancellationTokenSource? _stop;
    private TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>How long after a drop the stream is opened again.</summary>
    public TimeSpan ResumeAfter { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>How many times the stream was opened: once while it stays up (for tests and the node's log).</summary>
    public int Opens { get; private set; }

    /// <summary>The peer's load: from the mirror while the stream is up, else once the stream is (re)opened, or the open's failure.</summary>
    public async Task<FleetLoad> LoadAsync(CancellationToken cancellationToken)
    {
        Task ready;
        lock (_gate)
        {
            // A loop told to stop (nobody asked for Idle) may still be closing its stream: an ask now starts the next one, and the
            // closing one, a generation behind, touches nothing of it.
            if (_loop is null || _loop.IsCompleted || _stop is null || _stop.IsCancellationRequested)
            {
                var generation = ++_generation;
                _live = false;
                if (_ready.Task.IsCompleted)
                {
                    _ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                }
                var stop = _stop = new CancellationTokenSource(Idle, time);
                _loop = Task.Run(() => RunAsync(stop, generation), CancellationToken.None);
            }
            else
            {
                // Asked again: the stream is kept for another Idle from now.
                _stop.CancelAfter(Idle);
            }
            if (_live)
            {
                return LoadOf(_mirror);
            }
            ready = _ready.Task;
        }
        await ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        lock (_gate)
        {
            return LoadOf(_mirror);
        }
    }

    private static FleetLoad LoadOf(NodeMirror mirror) =>
        new(mirror.Usage, [.. mirror.Flights.Values], [.. mirror.PrReviews.Values], [.. mirror.Sessions.Values], [.. mirror.Legs.Values], mirror.PullRequests);

    // Which loop is the current one: a loop a generation behind (closing after its Idle) changes nothing.
    private int _generation;

    private async Task RunAsync(CancellationTokenSource stopping, int generation)
    {
        var stop = stopping.Token;
        try
        {
            while (!stop.IsCancellationRequested)
            {
                IPeerEvents events;
                long? since;
                string? stream;
                lock (_gate)
                {
                    (since, stream) = _mirror.Stream is { } kept ? (_mirror.Seq, kept) : ((long?)null, (string?)null);
                }
                try
                {
                    events = await open(since, stream, stop).ConfigureAwait(false);
                }
                catch (Exception ex) when (!stop.IsCancellationRequested)
                {
                    // Unreachable: the asks waiting fail with why, and the next ask opens again.
                    Fail(generation, ex);
                    return;
                }
                lock (_gate)
                {
                    Opens++;
                }
                await using (events.ConfigureAwait(false))
                {
                    try
                    {
                        while (await events.ReadAsync(stop).ConfigureAwait(false) is { } next)
                        {
                            lock (_gate)
                            {
                                if (generation != _generation)
                                {
                                    return;
                                }
                                try
                                {
                                    _mirror.Apply(next);
                                }
                                catch (InvalidOperationException ex)
                                {
                                    // The stream skipped or repeated a number: the mirror is not the peer's state, so the next open takes a snapshot.
                                    _mirror = new NodeMirror { Fleet = true };
                                    throw new IOException($"the peer's stream went out of order: {ex.Message}", ex);
                                }
                                if (_mirror.Stream is not null && !_live)
                                {
                                    _live = true;
                                    _ready.TrySetResult();
                                }
                            }
                        }
                    }
                    catch (Exception ex) when (!stop.IsCancellationRequested)
                    {
                        // Dropped, or its keep-alive got no pong: resumed below from the mirror's number. A message that did not read leaves
                        // the mirror short of an event, so the next open takes a snapshot.
                        if (ex is System.Text.Json.JsonException)
                        {
                            lock (_gate)
                            {
                                if (generation == _generation)
                                {
                                    _mirror = new NodeMirror { Fleet = true };
                                }
                            }
                        }
                    }
                }
                Down(generation);
                // Not at once: a peer that closes each stream as it opens is not asked again in a tight loop.
                if (ResumeAfter > TimeSpan.Zero)
                {
                    await Task.Delay(ResumeAfter, time, stop).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // Nobody asked for Idle: the stream closes, and the next ask opens it again.
        }
        finally
        {
            Down(generation);
            stopping.Dispose();
        }
    }

    // The stream is down: no ask reads the mirror until it is up again. An ask already waiting keeps waiting for the resume.
    private void Down(int generation)
    {
        lock (_gate)
        {
            if (generation != _generation)
            {
                return;
            }
            _live = false;
            if (_ready.Task.IsCompleted)
            {
                _ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }
    }

    private void Fail(int generation, Exception ex)
    {
        lock (_gate)
        {
            if (generation != _generation)
            {
                return;
            }
            _live = false;
            _ready.TrySetException(ex);
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task? loop;
        lock (_gate)
        {
            if (_loop is { IsCompleted: false })
            {
                _stop?.Cancel();
            }
            loop = _loop;
        }
        if (loop is not null)
        {
            await loop.ConfigureAwait(false);
        }
    }
}
