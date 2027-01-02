using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Net;
using System.Threading.Channels;
using LAN.Lib;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Http.Features;
using Pilot.Contracts;

namespace Pilot.Node.Remote;

/// <summary>
/// A device that is connected remotely. It is a feature of the connection, so of every request that comes over it, and says which device that is by the key it proved. <b>A request that has it is a remote
/// one</b>, whatever else it says of itself: the first thing the node looks at (<see cref="RemoteGate"/>).
/// </summary>
/// <param name="name">What the device is called here.</param>
/// <param name="until">When its login is over, and the connection with it.</param>
public sealed class RemotePeer(LanPeerKey key, string name, DateTimeOffset since, DateTimeOffset until)
{
    /// <summary>How long the line of something that was read stands for the same again on this connection: a page that is open, as the chat, reads it every two seconds.</summary>
    internal static readonly TimeSpan LineStandsFor = TimeSpan.FromMinutes(10);

    private const int MostRead = 64;

    private long _requests;
    private long _lastRequest;

    // What was read over the connection, with when its line was written.
    private readonly ConcurrentDictionary<string, long> _read = new(StringComparer.Ordinal);

    public LanPeerKey Key => key;

    public string Name => name;

    /// <summary>The start of the key's fingerprint, as it is shown and logged.</summary>
    public string ShortKey { get; } = RemoteAccess.ShortOf(key);

    public DateTimeOffset Since => since;

    public DateTimeOffset Until => until;

    /// <summary>The number of the line that the connection has in the audit log, which its end names (<see cref="RemoteAuditEntry.Of"/>).</summary>
    public long Line { get; init; }

    /// <summary>How many requests came over the connection.</summary>
    public long Requests => Interlocked.Read(ref _requests);

    /// <summary>When the last one came; null before the first.</summary>
    public DateTimeOffset? LastRequest => Interlocked.Read(ref _lastRequest) is > 0 and var ticks ? new DateTimeOffset(ticks, TimeSpan.Zero) : null;

    /// <summary>Whether <paramref name="what"/> has a line that stands for it now.</summary>
    internal bool HasLineFor(string what, TimeProvider time) => _read.TryGetValue(what, out var at) && time.GetElapsedTime(at) < LineStandsFor;

    /// <summary>The line of <paramref name="what"/> was written.</summary>
    internal void HasLineFrom(string what, TimeProvider time)
    {
        if (_read.Count < MostRead || _read.ContainsKey(what))
        {
            _read[what] = time.GetTimestamp();
        }
    }

    /// <summary>The next time that <paramref name="what"/> is read, it has a line again.</summary>
    internal void HasNoLineFor(string what) => _read.TryRemove(what, out _);

    internal void Count(DateTimeOffset at)
    {
        Interlocked.Increment(ref _requests);
        Interlocked.Exchange(ref _lastRequest, at.UtcTicks);
    }
}

/// <summary>Where remote connections arrive. It is no address: the node opens no port for them.</summary>
internal sealed class RemoteEndPoint : EndPoint
{
    public static RemoteEndPoint Only { get; } = new();

    public override string ToString() => "remote";
}

/// <summary>Hands remote connections to the server, which serves them as it serves those of the LAN port, through the same routes and the same gate.</summary>
internal sealed class RemoteListener : IConnectionListenerFactory, IConnectionListenerFactorySelector, IConnectionListener
{
    private readonly Channel<ConnectionContext> _arrived = Channel.CreateUnbounded<ConnectionContext>();

    public EndPoint EndPoint => RemoteEndPoint.Only;

    public bool CanBind(EndPoint endpoint) => endpoint is RemoteEndPoint;

    public ValueTask<IConnectionListener> BindAsync(EndPoint endpoint, CancellationToken cancellationToken = default) => ValueTask.FromResult<IConnectionListener>(this);

    /// <summary>Has the server take <paramref name="connection"/>; false when it takes none any more.</summary>
    public bool Arrive(ConnectionContext connection) => _arrived.Writer.TryWrite(connection);

    public async ValueTask<ConnectionContext?> AcceptAsync(CancellationToken cancellationToken = default)
    {
        while (await _arrived.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (_arrived.Reader.TryRead(out var connection))
            {
                return connection;
            }
        }
        return null;
    }

    public ValueTask UnbindAsync(CancellationToken cancellationToken = default) => DisposeAsync();

    public ValueTask DisposeAsync()
    {
        _arrived.Writer.TryComplete();
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// One remote connection as the server sees it: what the device sent, opened.
/// <para><b>It has an address, though a useless one.</b> A connection without any is taken for the node's own socket, whose owner is this machine's person and may do everything
/// (<c>NodeAccessGate.CameOverTheSocket</c>).</para>
/// </summary>
internal sealed class RemoteConnection : ConnectionContext, IDuplexPipe
{
    private static readonly IPEndPoint Nowhere = new(IPAddress.None, 0);

    private readonly SealedStream _stream;
    private readonly CancellationTokenSource _closed = new();
    private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private string? _why;

    public RemoteConnection(SealedStream stream, RemotePeer peer)
    {
        _stream = stream;
        Peer = peer;
        Input = PipeReader.Create(stream, new StreamPipeReaderOptions(leaveOpen: true, useZeroByteReads: true));
        Output = PipeWriter.Create(stream, new StreamPipeWriterOptions(leaveOpen: true, minimumBufferSize: 16 * 1024));
        Transport = this;
        ConnectionClosed = _closed.Token;
        // The device by its key, as on the LAN (NodeLan.VerifyAsync), and that it is remote.
        Features.Set(new SealedPeer(stream.Peer));
        Features.Set(peer);
    }

    public RemotePeer Peer { get; }

    public PipeReader Input { get; }

    public PipeWriter Output { get; }

    public override string ConnectionId { get; set; } = $"remote-{Guid.NewGuid():N}"[..19];

    public override IFeatureCollection Features { get; } = new FeatureCollection();

    public override IDictionary<object, object?> Items { get; set; } = new ConnectionItems();

    public override IDuplexPipe Transport { get; set; }

    public override CancellationToken ConnectionClosed { get; set; }

    public override EndPoint? LocalEndPoint { get; set; } = Nowhere;

    public override EndPoint? RemoteEndPoint { get; set; } = Nowhere;

    /// <summary>Completed when it is over, with why this node ended it; null when it was the device, or the way between them.</summary>
    public Task Ended => _ended.Task;

    /// <summary>Why this node ended it; null when it did not.</summary>
    public string? Why => Volatile.Read(ref _why);

    /// <summary>What broke it on the way (<see cref="SealedStream.Broke"/>), which the server tells nobody; null when nothing did.</summary>
    public Exception? Broke => _stream.Broke;

    /// <summary>Ends it now, with what runs on it.</summary>
    public void End(string why)
    {
        Interlocked.CompareExchange(ref _why, why, null);
        Abort(new ConnectionAbortedException(why));
    }

    public override void Abort(ConnectionAbortedException abortReason)
    {
        _closed.Cancel();
        // What waits to read or write ends with it.
        _stream.Dispose();
        _ended.TrySetResult();
    }

    public override void Abort() => Abort(new ConnectionAbortedException());

    public override async ValueTask DisposeAsync()
    {
        try
        {
            await Input.CompleteAsync().ConfigureAwait(false);
            await Output.CompleteAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or InvalidOperationException)
        {
            // It was cut: there is nobody left to write to.
        }
        await _stream.DisposeAsync().ConfigureAwait(false);
        await _closed.CancelAsync().ConfigureAwait(false);
        _ended.TrySetResult();
        await base.DisposeAsync().ConfigureAwait(false);
    }
}
