using System.Net;
using System.Net.Sockets;
using LAN.Lib;
using Pilot.Contracts;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>This machine's key, for tests in which a window talks to nodes it was paired with: in a folder of its own, made before the first test of a class and gone after the last.</summary>
public sealed class PairedWindow : IAsyncLifetime
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "p2t", "pw-" + Guid.NewGuid().ToString("N")[..8]);

    private DeviceKeys Keys => DeviceKeys.For(_folder);

    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(_folder);
        await Keys.ReadOrMakeAsync(TestContext.Current.CancellationToken);
    }

    public ValueTask DisposeAsync()
    {
        Directory.Delete(_folder, recursive: true);
        return ValueTask.CompletedTask;
    }

    /// <summary>A client of the node at <paramref name="endpoint"/> with the <paramref name="pairing"/> held for it under <paramref name="name"/>, or with none.</summary>
    public NodeClient Connect(string endpoint, string? pairing, string name) => NodeClient.Remote(endpoint, pairing, name, Keys);
}

/// <summary>An <see cref="HttpListener"/> on a loopback port that nobody else has. It cannot be given just any free port, so one is picked, and another where somebody took that meanwhile.</summary>
internal static class LoopbackHttp
{
    private const int Tries = 20;

    public static HttpListener Start(out int port)
    {
        for (var tried = 1; ; tried++)
        {
            using (var probe = new TcpListener(IPAddress.Loopback, 0))
            {
                probe.Start();
                port = ((IPEndPoint)probe.LocalEndpoint).Port;
            }
            var listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            try
            {
                listener.Start();
                return listener;
            }
            catch (HttpListenerException) when (tried < Tries)
            {
                listener.Close();
            }
        }
    }
}

/// <summary>Makes a listener of a test's own a node that this machine was paired with: it stands in front of it, proves a key of its own on every connection, and hands on what is said over it.</summary>
internal sealed class PairedFront : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly LanDeviceKey _key = LanDeviceKey.Create();

    /// <param name="to">The port on this machine that the test's listener has.</param>
    public PairedFront(int to)
    {
        _listener.Start();
        Endpoint = $"127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";
        _ = Task.Run(async () =>
        {
            while (true)
            {
                try
                {
                    _ = ServeAsync(await _listener.AcceptTcpClientAsync(_stop.Token), to);
                }
                catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
                {
                    return;
                }
            }
        });
    }

    /// <summary>The <c>host:port</c> the node has.</summary>
    public string Endpoint { get; }

    /// <summary>What this machine holds for the node when the two were paired at <paramref name="at"/>: paired anew, it is another one.</summary>
    public string PairedAt(DateTimeOffset at) => PairedNode.Held(_key.Public, at);

    private async Task ServeAsync(TcpClient asker, int to)
    {
        using var from = asker;
        using var node = new TcpClient();
        try
        {
            var plain = from.GetStream();
            await using var said = await SealedConnection.AnswerAsync(plain, plain, _key, _stop.Token);
            if (said is null)
            {
                return;
            }
            await node.ConnectAsync(IPAddress.Loopback, to, _stop.Token);
            await Task.WhenAny(CopyAsync(said, node.GetStream()), CopyAsync(node.GetStream(), said));
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException or IOException)
        {
            // One of the two went away.
        }
    }

    private async Task CopyAsync(Stream from, Stream to)
    {
        try
        {
            var buffer = new byte[16 * 1024];
            while (await from.ReadAsync(buffer, _stop.Token) is > 0 and var count)
            {
                await to.WriteAsync(buffer.AsMemory(0, count), _stop.Token);
                await to.FlushAsync(_stop.Token);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or IOException)
        {
            // One of the two went away.
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
    }
}
