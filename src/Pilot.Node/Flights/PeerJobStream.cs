using System.Threading.Channels;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// One connection to a fleet peer's stream, read for its job rows (pilot #2265). Reading never waits for the applying: one task reads the
/// stream and queues the rows with their place (<see cref="PeerStreamPoint"/>), and the reader of <see cref="RowsAsync"/> takes them as it
/// can. A row whose apply takes long (a history read, up to <see cref="HeldTokenFleet.HistoryBudget"/>) would otherwise stop the reading,
/// and with it the reading of the pongs: .NET reads a pong only while a receive runs, so the keep-alive would end a stream whose peer answered.
/// Only rows and places are queued, never an event, so a slow reader holds no snapshot.
/// </summary>
/// <param name="open">
/// Opens the peer's stream after the event numbered <c>since</c> of <c>stream</c>, or from a snapshot when both are null, with the WebSocket
/// keep-alive given.
/// </param>
/// <param name="time">The clock of the quiet time.</param>
public sealed class PeerJobStream(Func<long?, string?, TimeSpan, CancellationToken, Task<IPeerEvents>> open, TimeProvider time)
{
    /// <summary>
    /// The WebSocket keep-alive of this stream: a ping this often, and the stream ended when no pong comes within it again. It is
    /// <c>NodeFeed.KeepAlive</c>'s, not <see cref="PeerLoadStream.KeepAlive"/>'s 3 s: that one keeps the load's asks inside
    /// <see cref="HeldTokenFleet.ReadBudget"/>, and this stream has no ask, so a pong a few seconds late (a busy peer, a big message
    /// ahead of it) must not end it, while a peer that is gone is still noticed.
    /// </summary>
    public static readonly TimeSpan KeepAlive = TimeSpan.FromSeconds(15);

    /// <summary>
    /// How long with no event until a stream still open is said to be heard from (40 s). .NET's heartbeat ticks every quarter of
    /// <see cref="KeepAlive"/>, and both the ping and its deadline can slip a tick, so it ends a stream whose ping is unanswered within
    /// 2.5 times <see cref="KeepAlive"/> (37.5 s): one still open after this has had a ping answered.
    /// </summary>
    public static readonly TimeSpan QuietAfter = KeepAlive * 8 / 3;

    /// <summary>
    /// The peer's job rows: its snapshot's, then each added or changed one, and for every other numbered event none, so the place keeps up with
    /// a peer whose jobs are quiet. After <see cref="QuietAfter"/> with no event, none again, with the place as it is; a stream with no
    /// place yet (its snapshot has not come) says nothing, as nothing has been heard from it. Ends where the peer
    /// closes the stream, or throws what ended it, after the rows read before. A number that is not the next one, or a delta before any
    /// place, ends it with an <see cref="InvalidDataException"/>, which is no lost connection: the reader has to take a snapshot.
    /// </summary>
    /// <param name="after">The place to open after; null to take a snapshot.</param>
    public async IAsyncEnumerable<PeerJobRows> RowsAsync(PeerStreamPoint? after, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var events = await open(after?.Seq, after?.Stream, KeepAlive, cancellationToken).ConfigureAwait(false);
        await using (events.ConfigureAwait(false))
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var rows = Channel.CreateUnbounded<PeerJobRows>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
            var reading = Task.Run(() => ReadAsync(events, after, rows.Writer, stop.Token), CancellationToken.None);
            try
            {
                await foreach (var next in rows.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
                {
                    yield return next;
                }
            }
            finally
            {
                await stop.CancelAsync().ConfigureAwait(false);
                await reading.ConfigureAwait(false);
            }
        }
    }

    // Reads until the stream ends, which it says through the queue: what it threw is thrown to the reader after the rows before it.
    private async Task ReadAsync(IPeerEvents events, PeerStreamPoint? at, ChannelWriter<PeerJobRows> rows, CancellationToken stop)
    {
        try
        {
            while (true)
            {
                var read = events.ReadAsync(stop).AsTask();
                NodeEvent? next;
                while (true)
                {
                    try
                    {
                        // The read honours stop, so the wait ends with it.
                        next = await read.WaitAsync(QuietAfter, time, CancellationToken.None).ConfigureAwait(false);
                        break;
                    }
                    catch (TimeoutException)
                    {
                        // An event that landed as the quiet time ran out is taken as any other, and a read that itself timed out throws here.
                        if (read.IsCompleted)
                        {
                            next = await read.ConfigureAwait(false);
                            break;
                        }
                        if (at is not null)
                        {
                            rows.TryWrite(new PeerJobRows([], Snapshot: false, at));
                        }
                    }
                }
                if (next is null)
                {
                    rows.TryComplete();
                    return;
                }
                if (!NodeEvent.IsNumbered(next))
                {
                    continue;
                }
                if (next is SnapshotEvent snapshot)
                {
                    at = new PeerStreamPoint(snapshot.Stream, snapshot.Seq);
                    rows.TryWrite(new PeerJobRows(snapshot.Jobs ?? [], Snapshot: true, at));
                    continue;
                }
                if (at is null)
                {
                    throw new InvalidDataException($"the peer's stream sent a delta ({next.Seq}) before any snapshot");
                }
                if (next.Seq != at.Seq + 1)
                {
                    throw new InvalidDataException($"the peer's stream went out of order: {next.Seq} arrived after {at.Seq}");
                }
                at = at with { Seq = next.Seq };
                JobRow[] changed = next switch
                {
                    JobAddedEvent added => [added.Job],
                    JobChangedEvent job => [job.Job],
                    _ => [],
                };
                rows.TryWrite(new PeerJobRows(changed, Snapshot: false, at));
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            rows.TryComplete();
        }
        catch (Exception ex)
        {
            // Not swallowed: the reader of the rows throws it.
            rows.TryComplete(ex);
        }
    }
}
