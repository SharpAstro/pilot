using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests.Remote;

/// <summary>
/// The relay on this machine, as SharpAstro/cloud-ops describes it (<c>pilot/relay/README.md</c>) and without what it checks of a certificate: a node waits at it, a device asks for the node, and from the word
/// <c>joined</c> on it hands on what each says. It keeps all of that, as anybody could who runs it.
/// </summary>
internal sealed class FakeRelay : IAsyncDisposable
{
    // A node that waits. It says nothing until a device is joined with it, so what it is read for ends when it goes.
    private sealed class Waiting(string node, WebSocket socket, CancellationToken stop)
    {
        public string Node => node;

        public WebSocket Socket => socket;

        public byte[] Buffer { get; } = new byte[64 * 1024];

        public TaskCompletionSource Joined { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Over { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<ValueWebSocketReceiveResult> First => field ??= socket.ReceiveAsync(Buffer.AsMemory(), stop).AsTask();
    }

    private readonly WebApplication _app;
    private readonly List<Waiting> _waiting = [];
    private readonly MemoryStream _passed = new();
    private readonly CancellationTokenSource _stop = new();

    private FakeRelay()
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0));
        _app = builder.Build();
        _app.UseWebSockets();
        _app.Map("/wait/{node}", WaitAsync);
        _app.Map("/to/{node}", ToAsync);
    }

    public static async Task<FakeRelay> StartAsync()
    {
        var relay = new FakeRelay();
        await relay._app.StartAsync(TestContext.Current.CancellationToken);
        return relay;
    }

    public Uri Address => new($"ws://{new Uri(_app.Urls.First()).Authority}/");

    /// <summary>The status with which it refuses a node; null when it lets it wait.</summary>
    public int? Refuses { get; set; }

    /// <summary>Whether it ends each connection as soon as it is open.</summary>
    public bool EndsAtOnce { get; set; }

    /// <summary>The status with which it refuses a device; null when it joins it with its node.</summary>
    public int? RefusesDevices { get; set; }

    /// <summary>Done each time that a device asks, before it is answered.</summary>
    public Action? Asking { get; set; }

    /// <summary>For which node each device asked, in order, and what it showed as its login.</summary>
    public ConcurrentQueue<(string Node, string Login)> Asked { get; } = [];

    /// <summary>What each node that came showed as its login, in order.</summary>
    public ConcurrentQueue<string> Shown { get; } = [];

    /// <summary>How many of a node's connections wait here now.</summary>
    public int Has
    {
        get
        {
            lock (_waiting)
            {
                return _waiting.Count;
            }
        }
    }

    /// <summary>Everything that passed, in both directions, a byte a character.</summary>
    public string Passed
    {
        get
        {
            lock (_passed)
            {
                return Encoding.Latin1.GetString(_passed.GetBuffer(), 0, (int)_passed.Length);
            }
        }
    }

    /// <summary>Ends the connections that wait, as when it is made anew or a machine is taken off its list.</summary>
    public async Task EndWaitingAsync(int with)
    {
        Waiting[] all;
        lock (_waiting)
        {
            all = [.. _waiting];
            _waiting.Clear();
        }
        foreach (var waits in all)
        {
            waits.Joined.TrySetResult();
            await waits.Socket.CloseOutputAsync((WebSocketCloseStatus)with, null, TestContext.Current.CancellationToken);
            waits.Over.TrySetResult();
        }
    }

    private async Task WaitAsync(HttpContext http)
    {
        Shown.Enqueue(http.Request.Headers.Authorization.ToString());
        if (Refuses is { } status)
        {
            http.Response.StatusCode = status;
            return;
        }
        using var socket = await http.WebSockets.AcceptWebSocketAsync();
        if (EndsAtOnce)
        {
            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, _stop.Token);
            return;
        }
        var waits = new Waiting(http.Request.RouteValues["node"]?.ToString() ?? "", socket, _stop.Token);
        var goes = waits.First;
        lock (_waiting)
        {
            _waiting.Add(waits);
        }
        await Task.WhenAny(goes, waits.Joined.Task);
        bool isJoined;
        lock (_waiting)
        {
            isJoined = !_waiting.Remove(waits);
        }
        if (isJoined)
        {
            await waits.Over.Task.WaitAsync(_stop.Token).ContinueWith(_ => { }, TaskScheduler.Default);
        }
    }

    private async Task ToAsync(HttpContext http)
    {
        var asked = http.Request.RouteValues["node"]?.ToString() ?? "";
        Asked.Enqueue((asked, http.Request.Headers.Authorization.ToString()));
        Asking?.Invoke();
        if (RefusesDevices is { } status)
        {
            http.Response.StatusCode = status;
            return;
        }
        Waiting? node;
        lock (_waiting)
        {
            node = _waiting.FirstOrDefault(w => w.Node == asked && !w.First.IsCompleted);
            if (node is null)
            {
                http.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            _waiting.Remove(node);
        }
        node.Joined.TrySetResult();
        using var device = await http.WebSockets.AcceptWebSocketAsync();
        await node.Socket.SendAsync("joined"u8.ToArray(), WebSocketMessageType.Text, endOfMessage: true, _stop.Token);
        await Task.WhenAny(HandOnAsync(device, node.Socket), HandOnAsync(node.Socket, device, node));
        foreach (var end in new[] { device, node.Socket })
        {
            try
            {
                await end.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, _stop.Token);
            }
            catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException or ObjectDisposedException)
            {
            }
        }
        node.Over.TrySetResult();
    }

    private async Task HandOnAsync(WebSocket from, WebSocket to, Waiting? begun = null)
    {
        var buffer = begun?.Buffer ?? new byte[64 * 1024];
        try
        {
            for (var next = begun?.First; await (next ?? from.ReceiveAsync(buffer.AsMemory(), _stop.Token).AsTask()) is { MessageType: WebSocketMessageType.Binary } part; next = null)
            {
                lock (_passed)
                {
                    _passed.Write(buffer, 0, part.Count);
                }
                await to.SendAsync(buffer.AsMemory(0, part.Count), WebSocketMessageType.Binary, part.EndOfMessage, _stop.Token);
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException or ObjectDisposedException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await _app.StopAsync(CancellationToken.None);
        await _app.DisposeAsync();
        _stop.Dispose();
        _passed.Dispose();
    }
}
