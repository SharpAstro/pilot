using System.IO.Pipelines;

namespace Pilot.Node.Tests.Remote;

/// <summary>One end of a way between a device and the node with no relay on it, for what a relay does not do at a test's word: to break at just this point, or to hand on something else than was sent.</summary>
internal sealed class RemoteWay : Stream
{
    private readonly Pipe _from;
    private readonly Pipe _to;
    private readonly Stream _reads;
    private readonly Stream _writes;

    private RemoteWay(Pipe from, Pipe to) => (_from, _to, _reads, _writes) = (from, to, from.Reader.AsStream(), to.Writer.AsStream());

    /// <summary>Both ends of a new one.</summary>
    public static (RemoteWay Device, RemoteWay Node) Make()
    {
        var (there, back) = (new Pipe(), new Pipe());
        return (new RemoteWay(back, there), new RemoteWay(there, back));
    }

    /// <summary>What a write at this end fails with; null while it does not.</summary>
    public Exception? WriteFails { get; set; }

    /// <summary>Has the other end's read fail with <paramref name="with"/>, the one that waits just now too.</summary>
    public void Break(Exception with) => _to.Writer.Complete(with);

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => _reads.ReadAsync(buffer, cancellationToken);

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
        WriteFails is { } why ? ValueTask.FromException(why) : _writes.WriteAsync(buffer, cancellationToken);

    public override Task FlushAsync(CancellationToken cancellationToken) => _writes.FlushAsync(cancellationToken);

    protected override void Dispose(bool disposing)
    {
        _from.Reader.Complete();
        _to.Writer.Complete();
        base.Dispose(disposing);
    }

    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
