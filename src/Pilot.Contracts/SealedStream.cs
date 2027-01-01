using System.Buffers;
using System.Buffers.Binary;
using LAN.Lib;

namespace Pilot.Contracts;

/// <summary>What arrived on an encrypted connection is not what the other machine sealed: it was changed on the way, left out or sent twice. Nothing after it is read.</summary>
public sealed class SealedAlteredException(string message) : IOException(message);

/// <summary>
/// A connection between two paired machines, encrypted with their <see cref="LanSession"/>: what is written goes out sealed, and
/// only what opens is read. HTTP and its WebSockets run over it as over a plain connection, so no route and no caller knows of it.
/// <para><b>On the wire</b> everything is a frame: four bytes of length, big endian, and that many bytes. The hello and its answer
/// come first (<see cref="SealedConnection"/>), then sealed pieces that carry at most <see cref="MostInOne"/> bytes each.</para>
/// <para><b>A cancelled read loses nothing</b>, since Kestrel and HttpClient both cancel reads on connections they go on using: what
/// arrived is kept for the next one. A write that was cancelled or failed is the last, as nobody can say how much of its frame went out.</para>
/// <para><b>A cut</b> inside a frame is an error here. One between two frames looks like an end, and HTTP's lengths and a WebSocket's
/// closing message say whether it came too early.</para>
/// </summary>
public sealed class SealedStream : Stream
{
    /// <summary>How much one frame carries at most. LAN.Lib makes an array for every message, and this size keeps them off the large object heap.</summary>
    public const int MostInOne = 64 * 1024;

    private const int LengthBytes = sizeof(int);

    private readonly Stream _from;
    private readonly Stream _to;
    private readonly LanSession _session;
    private readonly long _mostBytes;
    private readonly SemaphoreSlim _writing = new(1, 1);

    // What arrived and is not opened yet: _sealed[_start.._end]. A field, so that it outlives a cancelled read.
    private readonly byte[] _sealed = new byte[LengthBytes + LanSession.Overhead + MostInOne];
    private int _start;
    private int _end;

    // What was opened and not handed out yet.
    private ReadOnlyMemory<byte> _plain;
    private volatile bool _isOver;
    private bool _cut;
    private Exception? _broke;

    /// <param name="from">Where the other machine's frames arrive.</param>
    /// <param name="to">Where this one's go; the same stream as <paramref name="from"/> for a socket.</param>
    /// <param name="session">What both ends agreed on; disposed with this stream, as are the two streams.</param>
    public SealedStream(Stream from, Stream to, LanSession session)
        : this(from, to, session, LanSession.MostBytes)
    {
    }

    internal SealedStream(Stream from, Stream to, LanSession session, long mostBytes)
    {
        _from = from;
        _to = to;
        _session = session;
        _mostBytes = mostBytes;
    }

    /// <summary>The machine at the other end, which proved that it holds this key.</summary>
    public LanPeerKey Peer => _session.Peer;

    /// <summary>
    /// What broke it, for whoever only hears that it is over: a <see cref="SealedAlteredException"/>, or what went wrong on the way. Null while it holds, and when one of the two ended it: what was just being
    /// written to a machine that has ended it fails too.
    /// </summary>
    public Exception? Broke => _isOver ? null : Volatile.Read(ref _broke);

    public override bool CanRead => true;

    public override bool CanWrite => true;

    public override bool CanSeek => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    /// <summary>Reads what the other machine sent, or 0 once it has ended the connection. An empty <paramref name="buffer"/> waits until there is something to read.</summary>
    /// <exception cref="SealedAlteredException">What arrived does not open.</exception>
    /// <exception cref="IOException">The connection was cut inside a frame.</exception>
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        try
        {
            while (_plain.IsEmpty)
            {
                if (_isOver)
                {
                    // Kestrel reads on after the end, and a web socket that is closed answers that with an error.
                    return 0;
                }
                if (TryOpenNext())
                {
                    continue;
                }
                // The rest of a frame needs the room of those before it.
                if (_start > 0)
                {
                    _sealed.AsSpan(_start, _end - _start).CopyTo(_sealed);
                    _end -= _start;
                    _start = 0;
                }
                var arrived = await _from.ReadAsync(_sealed.AsMemory(_end), cancellationToken).ConfigureAwait(false);
                if (arrived == 0)
                {
                    _isOver = _end == 0;
                    return _isOver ? 0 : throw new IOException("The encrypted connection was cut in the middle of a message");
                }
                _end += arrived;
            }
        }
        catch (Exception ex) when (IsBreak(ex))
        {
            Interlocked.CompareExchange(ref _broke, ex, null);
            throw;
        }
        var count = Math.Min(buffer.Length, _plain.Length);
        _plain[..count].CopyTo(buffer);
        _plain = _plain[count..];
        return count;
    }

    // Not a read or write that was called off, nor one on a connection that this end has closed.
    private static bool IsBreak(Exception ex) => ex is not (OperationCanceledException or ObjectDisposedException);

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    /// <summary>Opens the first frame that arrived; false when it is not whole yet. One that does not open stays the first, so nothing after it is ever read.</summary>
    private bool TryOpenNext()
    {
        var arrived = _sealed.AsSpan(_start, _end - _start);
        if (arrived.Length < LengthBytes)
        {
            return false;
        }
        var length = BinaryPrimitives.ReadInt32BigEndian(arrived);
        if (length is < 0 or > LanSession.Overhead + MostInOne)
        {
            throw new SealedAlteredException("What arrived on the encrypted connection is no message of it");
        }
        if (arrived.Length < LengthBytes + length)
        {
            return false;
        }
        if (!_session.TryOpen(arrived.Slice(LengthBytes, length), out var message, out var why))
        {
            throw new SealedAlteredException($"A message on the encrypted connection does not open ({why})");
        }
        _start += LengthBytes + length;
        _plain = message;
        return true;
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        // Messages open in the order they were sealed, so they have to go out in it.
        await _writing.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            while (!buffer.IsEmpty)
            {
                if (_cut)
                {
                    throw new IOException("An earlier write to the encrypted connection was cut short");
                }
                var piece = buffer[..Math.Min(buffer.Length, MostInOne)];
                if (_session.BytesSealed > _mostBytes - piece.Length)
                {
                    // To HTTP this is a connection that ended, and the next one has keys of its own.
                    throw new IOException("The encrypted connection has carried as much as its keys are good for");
                }
                _cut = true;
                await WriteFrameAsync(_to, _session.Seal(piece.Span), cancellationToken).ConfigureAwait(false);
                _cut = false;
                buffer = buffer[piece.Length..];
            }
        }
        catch (Exception ex) when (IsBreak(ex))
        {
            Interlocked.CompareExchange(ref _broke, ex, null);
            throw;
        }
        finally
        {
            _writing.Release();
        }
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    /// <summary>Writes <paramref name="message"/> as a frame, in one write, so that its length is not a packet of its own.</summary>
    internal static async ValueTask WriteFrameAsync(Stream to, ReadOnlyMemory<byte> message, CancellationToken cancellationToken)
    {
        var frame = ArrayPool<byte>.Shared.Rent(LengthBytes + message.Length);
        try
        {
            BinaryPrimitives.WriteInt32BigEndian(frame, message.Length);
            message.CopyTo(frame.AsMemory(LengthBytes));
            await to.WriteAsync(frame.AsMemory(0, LengthBytes + message.Length), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(frame);
        }
    }

    public override Task FlushAsync(CancellationToken cancellationToken) => _to.FlushAsync(cancellationToken);

    public override void Flush() => _to.Flush();

    // HTTP reads and writes asynchronously on both ends, and a thread blocked here would only hide a mistake.
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException("An encrypted connection is read asynchronously");

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException("An encrypted connection is written asynchronously");

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _from.Dispose();
            _to.Dispose();
            _session.Dispose();
        }
        base.Dispose(disposing);
    }
}
