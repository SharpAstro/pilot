using System.Buffers;
using System.IO.Pipelines;
using System.Net;
using LAN.Lib;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Pilot.Contracts;

namespace Pilot.Node;

/// <summary>The machine at the other end of an encrypted connection, by the key it proved: a feature of the connection, so of every request that comes over it.</summary>
public sealed record SealedPeer(LanPeerKey Key);

/// <summary>
/// The encrypted connections of the LAN port (<see cref="SealedConnection"/>): the first byte of a connection says whether it is one, and one that is not
/// goes on as it always did. An encrypted one is opened here, below HTTP, so every route, the event stream and an upload run over it unchanged, and
/// <see cref="NodeLan.VerifyAsync"/> knows by <see cref="SealedPeer"/> which machine it is from.
/// <para>A machine whose key this node does not know gets a connection all the same, on which it may ask to be paired and sees nothing else, as anyone on the LAN
/// may without one. So the connection itself tells nobody who is paired.</para>
/// <para>Every connection, encrypted or not, takes one of the <see cref="LanPlaces"/> until a request over it is let in (<see cref="NodeLan.VerifyAsync"/>).</para>
/// </summary>
internal sealed class SealedLan(NodeOptions options, LanPlaces places, TimeProvider time, ILogger<SealedLan> logger)
{
    /// <summary>How often a closed connection is worth a line in the log: whoever opens them decides how many there are.</summary>
    private static readonly TimeSpan SayEvery = TimeSpan.FromMinutes(1);

    private long _saidAt;

    /// <summary>
    /// Has the LAN port take encrypted connections beside plain ones. Before the port's Listen: Kestrel applies this to the endpoints that follow. The
    /// node's socket and the loopback ports of the hooks and the MCP server are left as they are.
    /// </summary>
    public static void Listen(KestrelServerOptions kestrel, NodeOptions options) => kestrel.ConfigureEndpointDefaults(listen =>
    {
        if (options.Lan && listen.IPEndPoint?.Port == options.LanPort)
        {
            listen.Use(next => connection => kestrel.ApplicationServices.GetRequiredService<SealedLan>().RunAsync(connection, next, kestrel.Limits.RequestHeadersTimeout));
        }
    });

    /// <summary>Serves one connection: finds out what it is, starts it when it is an encrypted one, and hands it on to HTTP.</summary>
    /// <param name="silent">How long it may be there and say nothing: as long as Kestrel waits for the headers of a request.</param>
    internal async Task RunAsync(ConnectionContext connection, ConnectionDelegate next, TimeSpan silent)
    {
        using var place = places.Take((connection.RemoteEndPoint as IPEndPoint)?.Address, from =>
        {
            Say(LogLevel.Warning, $"a connection from {from}, from where most of those come that this node has not let in: it takes {LanPlaces.Places} of them");
            connection.Abort(new ConnectionAbortedException("Another connection has its place now"));
        });
        connection.Features.Set(place);
        var closing = connection.Features.Get<IConnectionLifetimeNotificationFeature>()?.ConnectionClosedRequested ?? CancellationToken.None;
        SealedStream? stream = null;
        // A client that opened a connection before it had a request for it opens another when it has one. A node that stops does not wait.
        using (var limit = new CancellationTokenSource(silent, time))
        using (var ends = CancellationTokenSource.CreateLinkedTokenSource(connection.ConnectionClosed, closing, limit.Token))
        {
            if (await FirstByteAsync(connection.Transport.Input, ends.Token) is not { } first)
            {
                return;
            }
            if (first == SealedConnection.FirstByte)
            {
                limit.CancelAfter(SealedConnection.StartLimit);
                stream = await AnswerAsync(connection.Transport, ends.Token);
                if (stream is null)
                {
                    return;
                }
            }
        }
        if (stream is null)
        {
            await next(connection);
            return;
        }
        await using (stream)
        {
            var plain = connection.Transport;
            var opened = new Opened(
                PipeReader.Create(stream, new StreamPipeReaderOptions(leaveOpen: true, useZeroByteReads: true)),
                PipeWriter.Create(stream, new StreamPipeWriterOptions(leaveOpen: true, minimumBufferSize: 16 * 1024)));
            connection.Features.Set(new SealedPeer(stream.Peer));
            connection.Transport = opened;
            try
            {
                await next(connection);
            }
            finally
            {
                connection.Transport = plain;
                await EndAsync(opened);
            }
        }
    }

    private sealed record Opened(PipeReader Input, PipeWriter Output) : IDuplexPipe;

    /// <summary>The first byte of a connection, left there for whoever reads next; null when none came.</summary>
    private static async Task<byte?> FirstByteAsync(PipeReader input, CancellationToken cancellationToken)
    {
        try
        {
            var read = await input.ReadAsync(cancellationToken);
            byte? first = read.Buffer.IsEmpty ? null : read.Buffer.Slice(0, 1).ToArray()[0];
            input.AdvanceTo(read.Buffer.Start);
            return first;
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException)
        {
            return null;
        }
    }

    private async Task<SealedStream?> AnswerAsync(IDuplexPipe transport, CancellationToken cancellationToken)
    {
        try
        {
            var own = OwnKey();
            var stream = await SealedConnection.AnswerAsync(transport.Input.AsStream(leaveOpen: true), transport.Output.AsStream(leaveOpen: true), own, cancellationToken);
            if (stream is null && own is not null)
            {
                Say(LogLevel.Information, "an encrypted connection: it was meant for another key than this node's, or was none");
            }
            return stream;
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException)
        {
            // The other end went away in the middle, or was too slow.
            return null;
        }
    }

    // Null when this node has none that it can use: whoever asks for it by a key is told that it has another one, as it is there.
    private LanDeviceKey? OwnKey()
    {
        try
        {
            if (DeviceKeys.For(options.DataFolder).Read() is { } own)
            {
                return own;
            }
            Say(LogLevel.Information, "an encrypted connection: this node was never paired, so it has no key to answer with");
        }
        catch (DeviceKeyException ex)
        {
            Say(LogLevel.Warning, $"an encrypted connection: {ex.Message}");
        }
        return null;
    }

    private void Say(LogLevel level, string what)
    {
        var now = time.GetTimestamp();
        var last = Interlocked.Read(ref _saidAt);
        if ((last == 0 || time.GetElapsedTime(last, now) >= SayEvery) && Interlocked.CompareExchange(ref _saidAt, now, last) == last)
        {
            logger.Log(level, "lan: closed {What} (said once a minute at most)", what);
        }
    }

    /// <summary>What is still to be written goes out, when there is somebody to take it.</summary>
    private static async Task EndAsync(Opened opened)
    {
        try
        {
            await opened.Input.CompleteAsync();
            await opened.Output.CompleteAsync();
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or InvalidOperationException)
        {
            // The connection was cut: there is nobody left.
        }
    }
}
