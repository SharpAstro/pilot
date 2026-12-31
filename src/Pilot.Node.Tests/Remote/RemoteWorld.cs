using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using LAN.Lib;
using Microsoft.Extensions.DependencyInjection;
using Pilot.Contracts;
using Pilot.Node.Remote;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests.Remote;

/// <summary>A node that is signed in with GitHub and waits at a relay on this machine, and the devices that a test pairs with it.</summary>
internal sealed class RemoteWorld : IAsyncDisposable
{
    public const string Account = "4711";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly List<PairedTestMachine> _with = [];

    private RemoteWorld(FakeRelay relay, FakeLogins google, FakeSignInServers servers, MemoryCredentialStore secrets, TimeProvider time) =>
        (Relay, Google, Servers, Secrets, Time, Jobs) = (relay, google, servers, secrets, time, new FakeJobLauncher(time));

    public FakeRelay Relay { get; }

    public FakeLogins Google { get; }

    public FakeSignInServers Servers { get; }

    public MemoryCredentialStore Secrets { get; }

    public TimeProvider Time { get; }

    /// <summary>What the node's jobs run on: no process.</summary>
    public FakeJobLauncher Jobs { get; }

    private NodeHarness? _node;

    public NodeHarness Node => _node ?? throw new InvalidOperationException("the node is not started yet");

    public T Get<T>() where T : notnull => Node.App.Services.GetRequiredService<T>();

    /// <param name="on">Whether the person allowed remote connections before the node started.</param>
    /// <param name="signedIn">Whether this machine is signed in with GitHub.</param>
    /// <param name="folder">The folder of a node that was here before.</param>
    /// <param name="keyIsGone">Whether the key it was paired with cannot be read any more.</param>
    /// <param name="signInTime">The clock of the node's own sign-in, which asks GitHub every five seconds; the world's unless given.</param>
    public static async Task<RemoteWorld> StartAsync(bool on = true, bool signedIn = true, TimeProvider? time = null, string? folder = null, bool keyIsGone = false, TimeProvider? signInTime = null)
    {
        time ??= TimeProvider.System;
        var secrets = new MemoryCredentialStore();
        var servers = new FakeSignInServers { Account = Account };
        if (signedIn)
        {
            secrets.Kept[GitHubSignIn.KeyEntry] = "AIza-the-key";
            secrets.Kept[GitHubSignIn.LoginEntry] = $$"""{"token":"{{servers.RefreshToken}}","number":"{{Account}}","name":"ada","since":"2026-12-31T00:00:00+00:00"}""";
        }
        var world = new RemoteWorld(await FakeRelay.StartAsync(), new FakeLogins(time), servers, secrets, time);
        // It has a key, as every node that was made known to the relay: it waits there under a name made of that.
        folder ??= Path.Combine(Path.GetTempPath(), "p2t", Guid.NewGuid().ToString("N")[..8]);
        var data = Path.Combine(folder, "data");
        if (keyIsGone)
        {
            // The note says that there was one, and nothing else has it.
            Directory.CreateDirectory(data);
            await File.WriteAllTextAsync(Path.Combine(data, "device-key.json"), "{}", Ct);
        }
        else
        {
            await DeviceKeys.For(data).ReadOrMakeAsync(Ct);
        }
        world._node = await NodeHarness.StartAsync(Ct, lanPort: PairedTestMachine.FreePort(), machine: "DU1", folder: folder, time: time == TimeProvider.System ? null : time, saved: new NodeSettings { RemoteConnections = on }, jobLauncher: world.Jobs,
            services: services =>
            {
                // The harness reads each command before the node does, and then the node sets no limit any more to how long one may be.
                services.Remove(services.Single(s => s.ImplementationInstance?.GetType().Name == "SentFilter"));
                services.AddSingleton(FakeSignIn.With(secrets, servers, signInTime ?? time));
                services.AddSingleton(world.Google.Check());
                services.AddSingleton(provider => new RelayLine(world.Relay.Address, provider.GetRequiredService<NodeOptions>(), provider.GetRequiredService<RemoteAccess>(),
                    provider.GetRequiredService<GitHubSignIn>(), provider.GetRequiredService<RelayPass>(), time));
            });
        if (on)
        {
            // It writes that beside all else as it starts, and whatever a test does comes after it.
            await world.AuditSaysAsync("pilot started");
        }
        return world;
    }

    /// <summary>Pairs a device with the node, called <paramref name="name"/>, as its person does at home.</summary>
    /// <param name="again">One that was paired before; null for a new one.</param>
    public async Task<RemoteTestDevice> PairAsync(string name = "LE1", RemoteTestDevice? again = null)
    {
        var machine = again?.Machine ?? New();
        await machine.PairWithAsync(Node, name);
        return again ?? await DeviceOfAsync(machine);
    }

    /// <summary>Takes the pairing of the device called <paramref name="name"/> back, as the person at the node does.</summary>
    public async Task UnpairAsync(string name)
    {
        var grants = (await Node.Client.GrantsAsync(Ct)).Response.ShouldNotBeNull();
        (await AtNodeAsync(Verbs.RevokeGrant, grants.Single(g => g.Name == name).Id)).Error.ShouldBeNull();
    }

    /// <summary>A device that was never paired with the node, and knows its key all the same.</summary>
    public Task<RemoteTestDevice> StrangerAsync() => DeviceOfAsync(New());

    private PairedTestMachine New()
    {
        var machine = new PairedTestMachine();
        _with.Add(machine);
        return machine;
    }

    private async Task<RemoteTestDevice> DeviceOfAsync(PairedTestMachine machine)
    {
        var node = (await DeviceKeys.For(Node.Options.DataFolder).ReadOrMakeAsync(Ct)).Public;
        return new RemoteTestDevice(this, machine, await machine.Keys.ReadOrMakeAsync(Ct), node);
    }

    /// <summary>Waits until the node waits at the relay.</summary>
    public Task WaitsAsync() => UntilAsync(() => Relay.Has > 0, () => $"the node does not wait at the relay: {Get<RelayLine>().Status}, {string.Join(", ", Relay.Shown)}");

    /// <summary>The audit log so far, the oldest first: what each entry says, how it ended and why.</summary>
    public string[] Audit => [.. Get<RemoteAudit>().Read(most: 1000).Entries.Reverse().Select(e => $"{e.Device ?? (e.Key is null || e.Kind == RemoteAuditKinds.Change ? "-" : "?")}: {e.What} ({e.Result}{(e.Why is null ? "" : $", {e.Why}")})")];

    /// <summary>Waits until the audit log says <paramref name="what"/>.</summary>
    public Task AuditSaysAsync(string what) => UntilAsync(() => Audit.Any(e => e.Contains(what, StringComparison.Ordinal)), () => $"no \"{what}\" in the audit log:\n{string.Join('\n', Audit)}");

    public static async Task UntilAsync(Func<bool> so, Func<string> else_)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        while (!so())
        {
            try
            {
                await Task.Delay(10, limit.Token);
            }
            catch (OperationCanceledException) when (!Ct.IsCancellationRequested)
            {
                throw new ShouldAssertException(else_());
            }
        }
    }

    /// <summary>How the remote connections stand, as the node's own person is told.</summary>
    public async Task<RemotePage> PageAsync()
    {
        var said = await Node.Client.GetRemoteAsync(4, Ct);
        said.Success.ShouldBeTrue(said.Error);
        return said.Response.ShouldNotBeNull();
    }

    /// <summary>Sends a command as the person at the node does.</summary>
    public async Task<CommandResult> AtNodeAsync(string verb, params string[] args) =>
        (await Node.Client.SendAsync(new CommandRequest { Verb = verb, Target = Verbs.NodeTarget, Args = args, Who = "gui" }, Ct)).Response.ShouldNotBeNull();

    public async ValueTask DisposeAsync()
    {
        foreach (var one in _with)
        {
            one.Dispose();
        }
        await Node.DisposeAsync();
        await Relay.DisposeAsync();
        Google.Dispose();
        Servers.Dispose();
    }
}

/// <summary>A device on another network, which reaches the node through the relay: what a pilot on it does.</summary>
internal sealed class RemoteTestDevice(RemoteWorld world, PairedTestMachine machine, LanDeviceKey own, LanPeerKey node)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public PairedTestMachine Machine => machine;

    public LanPeerKey Key => own.Public;

    /// <summary>The login that it shows; that of the node's own person unless the test gives another.</summary>
    public string? Login { get; set; }

    /// <summary>Connects as far as the node's answer: whether it may go on.</summary>
    public async Task<(Stream Connection, RemoteAnswer Answer)> AskAsync(LanPeerKey? to = null) => await GreetAsync(await ProveAsync(await JoinAsync(), to));

    /// <summary>Proves its key on <paramref name="way"/>, and says nothing more.</summary>
    public Task<SealedStream> ProveAsync(Stream way, LanPeerKey? to = null) => SealedConnection.AskAsync(way, own, to ?? node, "DU1", Ct);

    /// <summary>Shows its login on <paramref name="connection"/>, and hears what the node says to it.</summary>
    public async Task<(Stream Connection, RemoteAnswer Answer)> GreetAsync(Stream connection) =>
        (connection, await RemoteStart.AskAsync(connection, new RemoteGreeting { Login = Login ?? world.Google.Of() }, Ct));

    /// <summary>Connects as far as the relay: from here on what it says is the node's to hear.</summary>
    public async Task<Stream> JoinAsync()
    {
        await world.WaitsAsync();
        var socket = new ClientWebSocket();
        await socket.ConnectAsync(new Uri(world.Relay.Address, $"to/{RemoteStart.NameOf(node)}"), Ct);
        return WebSocketStream.Create(socket, WebSocketMessageType.Binary, ownsWebSocket: true);
    }

    /// <summary>Why the node does not let it in.</summary>
    public async Task<string?> RefusedAsync()
    {
        var (connection, answer) = await AskAsync();
        await connection.DisposeAsync();
        return answer.Refused;
    }

    /// <summary>Connects and talks HTTP from then on.</summary>
    public async Task<RemoteTestClient> ConnectAsync()
    {
        var (connection, answer) = await AskAsync();
        answer.Refused.ShouldBeNull();
        return new RemoteTestClient(connection, answer);
    }
}

/// <summary>One remote connection with HTTP on it, and nothing in its place once it is over.</summary>
internal sealed class RemoteTestClient : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly SocketsHttpHandler _handler;
    private readonly HttpClient _http;
    private Stream? _connection;

    public RemoteTestClient(Stream connection, RemoteAnswer answer)
    {
        (_connection, Answer) = (connection, answer);
        _handler = new SocketsHttpHandler
        {
            MaxConnectionsPerServer = 1,
            ConnectCallback = (_, _) => Interlocked.Exchange(ref _connection, null) is { } first ? ValueTask.FromResult(first) : throw new IOException("the connection is over"),
        };
        _http = new HttpClient(_handler) { BaseAddress = new Uri("http://du1"), Timeout = TimeSpan.FromSeconds(30) };
    }

    public RemoteAnswer Answer { get; }

    /// <summary>What the node said to the last <see cref="PostAsync"/>.</summary>
    public string? LastBody { get; private set; }

    /// <summary>The ticket of the node's last answer.</summary>
    public string? Ticket { get; set; }

    public async Task<HttpResponseMessage> GetAsync(string route)
    {
        var answer = await _http.GetAsync(route, Ct);
        Keep(answer.Headers);
        return answer;
    }

    /// <summary>What the node says of <paramref name="route"/> with the status it answers it with.</summary>
    public async Task<(int Status, string Body)> SeeAsync(string route)
    {
        using var answer = await GetAsync(route);
        return ((int)answer.StatusCode, await answer.Content.ReadAsStringAsync(Ct));
    }

    /// <summary>Whether nobody answers on it any more.</summary>
    public async Task<bool> IsOverAsync()
    {
        try
        {
            await SeeAsync(NodeWire.NodeRoute);
            return false;
        }
        catch (Exception ex) when (ex is HttpRequestException or WebSocketException or IOException)
        {
            return true;
        }
    }

    public async Task<(int Status, CommandResult? Result, string? Error)> SendAsync(CommandRequest command, string? ticket = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, NodeWire.CommandsRoute) { Content = JsonContent.Create(command, PilotJsonContext.Default.CommandRequest) };
        if ((ticket ?? Ticket) is { } shown)
        {
            request.Headers.Add(RemoteStart.TicketHeader, shown);
        }
        using var answer = await _http.SendAsync(request, Ct);
        Keep(answer.Headers);
        var said = (await answer.Content.ReadFromJsonAsync(PilotJsonContext.Default.ResponseEnvelopeCommandResult, Ct)).ShouldNotBeNull();
        return ((int)answer.StatusCode, said.Response, said.Error);
    }

    /// <summary>Sends <paramref name="body"/> in the place of a command; the status it is answered with.</summary>
    public async Task<int> PostAsync(string body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, NodeWire.CommandsRoute) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Add(RemoteStart.TicketHeader, Ticket);
        using var answer = await _http.SendAsync(request, Ct);
        Keep(answer.Headers);
        LastBody = await answer.Content.ReadAsStringAsync(Ct);
        return (int)answer.StatusCode;
    }

    public Task<(int Status, CommandResult? Result, string? Error)> SendAsync(string verb, string target, params string[] args) =>
        SendAsync(new CommandRequest { Verb = verb, Target = target, Args = args, Who = "gui" });

    /// <summary>Opens the live view on this connection.</summary>
    public async Task<ClientWebSocket> WatchAsync(string query = "")
    {
        var socket = new ClientWebSocket();
        await socket.ConnectAsync(new Uri($"ws://du1{NodeWire.EventsRoute}{query}"), new HttpMessageInvoker(_handler, disposeHandler: false), Ct);
        return socket;
    }

    /// <summary>The next message of the live view.</summary>
    public static async Task<string> NextAsync(WebSocket socket)
    {
        var (buffer, message) = (new byte[64 * 1024], new MemoryStream());
        while (true)
        {
            var part = await socket.ReceiveAsync(buffer, Ct).WaitAsync(TimeSpan.FromSeconds(20), Ct);
            message.Write(buffer, 0, part.Count);
            if (part.EndOfMessage)
            {
                return Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
            }
        }
    }

    private void Keep(HttpResponseHeaders headers) => Ticket = headers.TryGetValues(RemoteStart.TicketHeader, out var given) ? given.Single() : null;

    public void Dispose()
    {
        _http.Dispose();
        _handler.Dispose();
        _connection?.Dispose();
    }
}
