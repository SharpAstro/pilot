using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using LAN.Lib;
using Pilot.Contracts;
using Pilot.Node.Flights;

namespace Pilot.Node.Remote;

/// <summary>A connection to another machine through the relay, on which HTTP can begin; or why there is none.</summary>
internal sealed class RemoteCall(Stream? connection, RelayPlace? place, string? why, CancellationToken network = default) : IAsyncDisposable
{
    public Stream? Connection => connection;

    /// <summary>Cancelled once the network is another one than when this began.</summary>
    public CancellationToken Network => network;

    /// <summary>Why there is no connection, in words for the person.</summary>
    public string? Why => why;

    public async ValueTask DisposeAsync()
    {
        if (connection is not null)
        {
            await connection.DisposeAsync();
        }
        place?.Dispose();
    }
}

/// <summary>
/// Connects this machine to a paired one that is not on its network, through the relay (#774): the other end of what <see cref="RelayLine"/> and <see cref="RemoteAccess"/> do. The windows and the command line of this machine ask
/// their own node for it (<see cref="NodeWire.RemoteToRoute"/>), as that has the login and the certificate. It hands on what the two say and looks at none of it.
/// <para>Nobody is connected to by this alone: the other machine lets in whom its person has paired and allowed, and shows and does what is open remotely there.</para>
/// <para><b>It is asked often and asks seldom.</b> A window looks for a machine that is away every two seconds. So each failure is the answer for a while, for all programs of this machine, until the network changes.</para>
/// </summary>
internal sealed class RemoteCaller : IDisposable
{
    private static readonly TimeSpan FirstPause = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan LongestPause = TimeSpan.FromSeconds(60);

    /// <summary>The same after a refusal: a person has to do something first. Each try is a line in the other machine's audit log as well.</summary>
    private static readonly TimeSpan FirstPauseRefused = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan LongestPauseRefused = TimeSpan.FromMinutes(3);

    private sealed record Failed(string Why, long At, TimeSpan For);

    private readonly RelayDoor _door;
    private readonly NodeOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<RemoteCaller>? _logger;
    private readonly ConcurrentDictionary<LanPeerKey, Failed> _failed = new();
    private readonly Lock _gate = new();
    private readonly IDisposable? _waking;
    private CancellationTokenSource _network = new();
    private bool _disposed;

    /// <param name="wake">Says that the network changed: what is open is most likely dead, or the other machine is on this network now.</param>
    public RemoteCaller(RelayDoor door, NodeOptions options, TimeProvider time, IWakeSignal? wake = null, ILogger<RemoteCaller>? logger = null)
    {
        (_door, _options, _time, _logger) = (door, options, time, logger);
        _waking = wake?.Subscribe(OnNetworkChanged);
    }

    /// <summary>Whether this machine can connect to others remotely: it is signed in and registered with the relay. Whether it allows remote connections itself is another matter.</summary>
    public bool IsSetUp => _door.IsSetUp;

    /// <summary>Connects to the machine that holds <paramref name="node"/> and is called <paramref name="name"/> here. Never throws for what goes wrong on the way: that is <see cref="RemoteCall.Why"/>.</summary>
    public async Task<RemoteCall> OpenAsync(LanPeerKey node, string name, CancellationToken cancellationToken)
    {
        if (_failed.TryGetValue(node, out var before) && _time.GetElapsedTime(before.At) < before.For)
        {
            return new RemoteCall(null, null, before.Why);
        }
        // From the beginning: the network may change in the middle of this, as when the laptop wakes.
        var network = Network;
        RelayPlace? place = null;
        Stream? connection = null;
        string why;
        var refused = false;
        try
        {
            place = await _door.OpenAsync(_ => $"to/{RemoteStart.NameOf(node)}", cancellationToken);
            if (place.Socket is null)
            {
                refused = place.State == RemoteStates.Refused;
                why = place.Status == HttpStatusCode.NotFound ? $"{name} is off, or does not allow remote connections" : place.Line;
            }
            else
            {
                var own = DeviceKeys.For(_options.DataFolder).Read() ?? throw new DeviceKeyException($"this machine has no key, so {name} would not know it: pair the two again");
                connection = await SealedConnection.AskAsync(place.Stream(), own, node, name, cancellationToken);
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                limit.CancelAfter(RemoteStart.Limit);
                var answer = await RemoteStart.AskAsync(connection, new RemoteGreeting { Login = place.Login }, limit.Token);
                if (answer.Refused is not { } no)
                {
                    _failed.TryRemove(node, out _);
                    _logger?.LogInformation("remote: connected to {Name} through the relay, until {Until} at the latest", name, answer.Until?.ToLocalTime());
                    var made = new RemoteCall(connection, place, null, network);
                    (connection, place) = (null, null);
                    return made;
                }
                (refused, why) = (true, PlainText.Line(no));
            }
        }
        catch (DeviceKeyException ex)
        {
            (refused, why) = (true, ex.Message);
        }
        catch (SealedRefusedException ex)
        {
            (refused, why) = (true, ex.Message);
        }
        catch (Exception ex) when (ex is IOException or WebSocketException or ObjectDisposedException || ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            why = ex is OperationCanceledException ? $"{name} did not answer in time" : "the connection broke off as it began";
        }
        finally
        {
            if (connection is not null)
            {
                await connection.DisposeAsync();
            }
            place?.Dispose();
        }
        // One that was given up did not fail.
        cancellationToken.ThrowIfCancellationRequested();
        Keep(node, name, network, before, why, refused);
        return new RemoteCall(null, null, why);
    }

    private void Keep(LanPeerKey node, string name, CancellationToken network, Failed? before, string why, bool refused)
    {
        var (first, longest) = refused ? (FirstPauseRefused, LongestPauseRefused) : (FirstPause, LongestPause);
        // It goes on from the pause before, though not from one of another kind that is longer than any of this.
        var pause = before is null ? first : TimeSpan.FromTicks(Math.Clamp(before.For.Ticks * 2, first.Ticks, longest.Ticks));
        lock (_gate)
        {
            // What failed on the network before says nothing of this one.
            if (_disposed || network != _network.Token)
            {
                return;
            }
            _failed[node] = new Failed(why, _time.GetTimestamp(), pause);
        }
        if (before?.Why != why)
        {
            // Once for each reason, and not at every try.
            _logger?.LogInformation("remote: {Name} was not reached: {Why}", name, why);
        }
    }

    /// <summary>Hands on what <paramref name="program"/>, a window or the command line of this machine, and the other machine say, until one of them ends it or the network changes.</summary>
    public async Task PassOnAsync(RemoteCall call, Stream program, CancellationToken cancellationToken)
    {
        using var over = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, call.Network);
        var other = call.Connection ?? throw new ArgumentException("there is no connection", nameof(call));
        Task[] both = [HandOnAsync(other, program, over.Token), HandOnAsync(program, other, over.Token)];
        await Task.WhenAny(both);
        await over.CancelAsync();
        await Task.WhenAll(both);
    }

    // Ends when from does, and when either breaks. It throws nothing: whoever is at the other end sees that it is over.
    private static async Task HandOnAsync(Stream from, Stream to, CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            while (await from.ReadAsync(buffer, cancellationToken) is > 0 and var read)
            {
                await to.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                await to.FlushAsync(cancellationToken);
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or WebSocketException or InvalidOperationException)
        {
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private CancellationToken Network
    {
        get
        {
            lock (_gate)
            {
                return _disposed ? new CancellationToken(canceled: true) : _network.Token;
            }
        }
    }

    private void OnNetworkChanged()
    {
        CancellationTokenSource before;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }
            (before, _network) = (_network, new CancellationTokenSource());
            _failed.Clear();
        }
        before.Cancel();
        before.Dispose();
    }

    public void Dispose()
    {
        _waking?.Dispose();
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
        }
        _network.Cancel();
        _network.Dispose();
    }
}
