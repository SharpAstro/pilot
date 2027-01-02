using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json;
using LAN.Lib;

namespace Pilot.Contracts;

/// <summary>
/// A typed client of one node: over its socket on this machine, or over TCP to one on another machine, encrypted when the two were paired (<see cref="PairedNode"/>); to any other goes only what two
/// machines say to be paired (<see cref="Remote(string)"/>). The HTTP routes, and the event stream as a WebSocket over the same connection. What the GUI, the TUI and the CLI talk to the node through.
/// </summary>
public sealed class NodeClient : IDisposable
{
    private readonly SocketsHttpHandler _handler;
    // What the requests go through: the handler itself, or for a node that nothing is held for what lets only the pairing's by.
    private readonly HttpMessageHandler _sends;
    private readonly HttpClient _http;
    private readonly Uri _events;
    private readonly bool _held;
    private readonly string? _heldName;
    private readonly string _given;
    // Where a paired node proved its key last, on a connection of this client.
    private string? _provedAt;
    // Whether this client has a way to the node when it is not on this network; how its last connection came about (null before the first); and what the node gave it for the next command, with when.
    private readonly bool _hasRemoteWay;
    private volatile Way _way;
    private (string Ticket, long At)? _ticket;
    private readonly Lock _ticketGate = new();

    private enum Way { None, Here, Remote }

    /// <summary>How long this machine's node has to say who is speaking: a busy machine's takes its time, and one that does not run refuses at once.</summary>
    private static readonly TimeSpan SpeakerLimit = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The socket of this machine's node, which a window of pilot's sets once as it starts: each command it sends to another machine's node then says who this one saw at the window (<see cref="SeesAssistantAsync"/>).
    /// Null in a program that asks by itself, as the CLI does.
    /// </summary>
    public static string? WindowSocket { get; set; }

    /// <summary>The node asked who is speaking before a command goes to another machine (<see cref="WindowSocket"/>).</summary>
    public string? SpeakerSocket { get; set; } = WindowSocket;

    /// <summary>
    /// Whether this machine's node, at <paramref name="socket"/>, takes this program for an assistant's (<c>GET /api/v1/caller</c>). Null where it does not say, as none answers there, or an older one: a command then goes
    /// out as an assistant's (<see cref="CommandRequest.Agent"/>), since nobody saw a person send it.
    /// </summary>
    public static async Task<bool?> SeesAssistantAsync(string socket, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(SpeakerLimit);
        try
        {
            using var own = new NodeClient(socket);
            return (await own.CallerAsync(limit.Token).ConfigureAwait(false)).Response?.Agent;
        }
        catch (Exception ex) when (ex is HttpRequestException or SocketException or IOException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>How long a node has to take a connection.</summary>
    internal static readonly TimeSpan ConnectLimit = TimeSpan.FromSeconds(5);

    /// <summary>How long a remote connection has to come about, with the time that the node is looked for on this network before.</summary>
    private static readonly TimeSpan RemoteLimit = TimeSpan.FromSeconds(60);

    /// <summary>How long a ticket of the node's is used for a command. It is good for two minutes there, and the command is on its way for a part of them.</summary>
    private static readonly TimeSpan TicketLasts = TimeSpan.FromSeconds(90);

    /// <summary>How long a node has for an answer that nothing is held for.</summary>
    private static readonly TimeSpan UnpairedLimit = TimeSpan.FromSeconds(30);

    /// <summary>The most that is read of one answer or event of a node, in bytes. The largest, a snapshot, are some tens of MB; one without an end would fill this machine's memory.</summary>
    internal const int MostOfAnswer = 256 * 1024 * 1024;

    /// <summary>The most that is read of an answer before the two machines are paired, in bytes: those of a pairing are far below one KB, and what an older node says of itself some KB.</summary>
    internal const int MostUnpaired = 64 * 1024;

    /// <param name="socketPath">The node's socket; <see cref="NodeSocket.Resolve"/> finds the one to use.</param>
    public NodeClient(string socketPath)
    {
        _given = socketPath;
        _sends = _handler = NodeSocket.CreateHandler(socketPath);
        // A command may run for minutes on the node (finish reruns the leg's check), so HttpClient's 100 s default is off.
        _http = new HttpClient(_sends, disposeHandler: false) { BaseAddress = NodeSocket.BaseAddress, Timeout = Timeout.InfiniteTimeSpan };
        _events = new Uri("ws://localhost" + NodeWire.EventsRoute);
    }

    private NodeClient(string endpoint, string? pairing, string? heldName = null, DeviceKeys? keys = null, IPairedPlaces? places = null)
    {
        _given = endpoint;
        _heldName = heldName;
        // The connection to a paired node goes where that is proved, whatever stands here: one that is nowhere on record goes by its name.
        var baseAddress = new Uri(Address(IsAddress(endpoint) ? endpoint : $"{MachinePrefixes.Normalise(heldName) ?? "node"}:{NodeWire.DefaultLanPort}"));
        if (PairedNode.Is(pairing))
        {
            _held = true;
            _hasRemoteWay = places?.Remotely is not null;
            _handler = PairedHandler(pairing, heldName ?? endpoint, keys ?? DeviceKeys.OfUser, places ?? new OnlyAt(endpoint));
        }
        else
        {
            // To the node itself: a proxy that the environment names has no part in a pairing, and leads to no forward on this machine. And a node sends nobody elsewhere. Whatever answers in its place could, and would have this
            // machine ask there and name that place in what it says of it.
            _handler = new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false, ConnectTimeout = ConnectLimit };
            if (!IsAddress(endpoint))
            {
                _handler.ConnectCallback = (_, _) => throw new NoAddressException(endpoint);
            }
        }
        _sends = !_held ? new PairingOnly(_handler, NothingSent(endpoint)) : _hasRemoteWay ? new RemoteManners(this, _handler) : _handler;
        // Before the two are paired nothing is asked that takes long, and whatever answers there may let this machine wait.
        _http = new HttpClient(_sends, disposeHandler: false) { BaseAddress = baseAddress, Timeout = _held ? Timeout.InfiniteTimeSpan : UnpairedLimit, MaxResponseContentBufferSize = MostOfAnswer };
        _events = new Uri($"ws://{baseAddress.Authority}{NodeWire.EventsRoute}");
        IsRemote = true;
    }

    /// <summary>A node at <c>host:port</c> that nothing is held for: it says only who it is and how the two are paired.</summary>
    public static NodeClient Remote(string endpoint) => new(endpoint, null);

    /// <summary>
    /// A node reached under the machine name <paramref name="heldName"/> (<c>SE1</c>) with what is held for it, its <paramref name="pairing"/> (<see cref="PairedNode"/>). That is not sent: every connection is
    /// encrypted to the machine it names, or there is none. A 401 or 403 in answer is reported as that name letting this machine in no more, to be paired again. With anything that is no pairing it is
    /// a node that nothing is held for.
    /// </summary>
    /// <param name="keys">This machine's key for a paired node: the user's own when null.</param>
    public static NodeClient Remote(string endpoint, string? pairing, string? heldName, DeviceKeys? keys = null) => new(endpoint, pairing, heldName, keys);

    /// <summary>
    /// The paired node <paramref name="held"/> (<see cref="PairedNode"/>) is of, called <paramref name="name"/>, wherever it is: each connection looks for it at <paramref name="places"/>, and goes to the first
    /// at which it proves its key.
    /// </summary>
    /// <param name="keys">This machine's key.</param>
    /// <param name="at">Where it is said to be until it has proved its key somewhere (<see cref="SocketPath"/>); null when no address of it is known. Nothing is asked for that here: a window makes its clients as it draws.</param>
    public static NodeClient Paired(string held, string name, DeviceKeys keys, IPairedPlaces places, string? at) => new(at ?? name, held, name, keys, places);

    // The one address a client was given, for a paired node that is asked for there and nowhere else.
    private sealed class OnlyAt(string address) : IPairedPlaces
    {
        public IReadOnlyList<string> Recorded() => [address];

        public Task<IReadOnlyList<string>> AnnouncedAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<string>>([]);

        public void Proved(string address)
        {
        }
    }

    /// <summary>
    /// What connects to the paired node <paramref name="held"/> is of: each connection starts with <see cref="SealedConnection.AskAsync"/>, at the address where that comes about (<see cref="PairedSearch"/>), and HTTP runs inside
    /// it. One that is not on this network is connected to by this machine's node in the same way (<see cref="IRemoteWay"/>). There is no way from here to a plain connection: whoever could make this machine fall back to one would
    /// read and change what it says.
    /// </summary>
    private SocketsHttpHandler PairedHandler(string held, string name, DeviceKeys keys, IPairedPlaces places) => new()
    {
        // What goes over it is no HTTP to anybody in between.
        UseProxy = false,
        // All have limits of their own; this one only has to be the longest.
        ConnectTimeout = _hasRemoteWay ? RemoteLimit : ConnectLimit + SealedConnection.StartLimit + TimeSpan.FromSeconds(1),
        // A remote connection takes seconds to come about, so it is kept for what is asked next. The node ends one after 130 s without a request.
        PooledConnectionIdleTimeout = TimeSpan.FromMinutes(_hasRemoteWay ? 2 : 1),
        ConnectCallback = async (_, cancellationToken) =>
        {
            if (!PairedNode.TryRead(held, out var peer))
            {
                throw new SealedRefusedException($"{name} was paired by a newer pilot than this one, which cannot read its key");
            }
            var (connection, address) = await PairedSearch.ReachAsync(places, OwnKey(keys, name), peer, name, cancellationToken).ConfigureAwait(false);
            _way = address is null ? Way.Remote : Way.Here;
            if (address is not null)
            {
                Volatile.Write(ref _provedAt, address);
                places.Proved(address);
            }
            return connection;
        },
    };

    /// <summary>This machine's key, which the node <paramref name="name"/> knows it by. Without it the reason is said as any other refusal's is: the node may well be there, and starting it would help nobody.</summary>
    private static LanDeviceKey OwnKey(DeviceKeys keys, string name)
    {
        try
        {
            return keys.Read() ?? throw new SealedRefusedException($"This machine has no key, so {name} would not know it: pair the two again");
        }
        catch (DeviceKeyException ex)
        {
            throw new SealedRefusedException(ex.Message, ex);
        }
    }

    // What is said in the place of a node that nothing is held for, of anything but the pairing with it.
    private static string NothingSent(string endpoint) => $"this machine is not paired with the node at {endpoint}, so nothing was sent to it: pilot connect {endpoint} pairs the two";

    /// <summary>
    /// What goes to a node that nothing is held for: the question who it is, and the pairing, which are said in the clear as neither knows the other yet. The rest is refused here, in the way that node would
    /// refuse it. It would be read on the way, and anybody can answer to a node's name and address.
    /// </summary>
    /// <remarks>
    /// What comes back is anybody's too, and a person follows what pilot shows while they pair. So no sentence of it goes any further than this client: a refusal is worded here by its status
    /// (<see cref="SaidNo"/>), a failure by its kind (<see cref="WhyNot"/>), and only what the pairing needs is taken of what a node says of itself (<see cref="OpenPart"/>).
    /// </remarks>
    private sealed class PairingOnly(HttpMessageHandler inner, string why) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (!NodeWire.IsOfPairing(request.Method, request.RequestUri?.AbsolutePath ?? ""))
            {
                return new NotSent
                {
                    RequestMessage = request,
                    Content = JsonContent.Create(ResponseEnvelope<CommandResult>.Fail(why, 403), PilotJsonContext.Default.ResponseEnvelopeCommandResult),
                };
            }
            HttpResponseMessage? response = null;
            try
            {
                response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
                await response.Content.LoadIntoBufferAsync(MostUnpaired, cancellationToken).ConfigureAwait(false);
            }
            // Nothing was read when no connection came about, and what says so may be asked for its kind (whether to wait for that node, NodeWait).
            catch (Exception ex) when (ex is HttpRequestException or IOException && SocketIn(ex) is null && NoAddressException.In(ex) is null)
            {
                response?.Dispose();
                throw new HttpRequestException(ex is HttpRequestException { HttpRequestError: var kind } ? kind : HttpRequestError.InvalidResponse, WhyNot(ex));
            }
            catch
            {
                response?.Dispose();
                throw;
            }
            // The status by its own name, not by the one that came with it.
            response.ReasonPhrase = null;
            return response;
        }
    }

    // The answer to a request that went nowhere, which is this machine's own.
    private sealed class NotSent(HttpStatusCode status = HttpStatusCode.Forbidden) : HttpResponseMessage(status);

    /// <summary>
    /// What this client does when the node is reached remotely (<see cref="IsThroughRelay"/>). It asks for nothing that the node would refuse anyway (<see cref="RemoteOpen"/>), and keeps the ticket that comes with each answer for the
    /// next command (<see cref="RemoteStart.TicketHeader"/>). A node on this network gives none, and is asked for everything.
    /// </summary>
    private sealed class RemoteManners(NodeClient of, HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (!RemoteOpen.Takes(request.Method, request.RequestUri?.AbsolutePath ?? "") && await of.IsStillRemoteAsync(cancellationToken).ConfigureAwait(false))
            {
                return new NotSent(HttpStatusCode.BadRequest)
                {
                    RequestMessage = request,
                    Content = JsonContent.Create(ResponseEnvelope<CommandResult>.Fail(of.NotRemotely, 400), PilotJsonContext.Default.ResponseEnvelopeCommandResult),
                };
            }
            var answer = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (answer.Headers.TryGetValues(RemoteStart.TicketHeader, out var given))
            {
                of.KeepTicket(given.First());
            }
            return answer;
        }
    }

    /// <summary>What is said of what only works where the node is on the same network.</summary>
    private string NotRemotely => $"{_heldName} is connected remotely, and this works only on the same network";

    private void KeepTicket(string ticket)
    {
        lock (_ticketGate)
        {
            _ticket = (ticket, Environment.TickCount64);
        }
    }

    // The ticket for one command, which uses it up; null when there is none that is fresh.
    private string? TakeTicket()
    {
        lock (_ticketGate)
        {
            var kept = _ticket;
            _ticket = null;
            return kept is { } one && Environment.TickCount64 - one.At < (long)TicketLasts.TotalMilliseconds ? one.Ticket : null;
        }
    }

    // Whether what answers has not proved who it is, as nothing is held for it: it may be any machine.
    private bool IsAnybody => IsRemote && !_held;

    private static string SaidNo(int status) => $"the node there refused (status {status}). What it says itself is shown once the two are paired";

    private static SocketException? SocketIn(Exception? ex)
    {
        while (ex is not null and not SocketException)
        {
            ex = ex.InnerException;
        }
        return ex as SocketException;
    }

    /// <summary>
    /// Why a request to another machine's node came to nothing, in words of this machine. An exception's own may quote what came: a status line, a header, a name in the JSON that cannot be read.
    /// </summary>
    public static string WhyNot(Exception ex) =>
        SealedRefusedException.In(ex) is { } refused ? refused.Message
        : RemoteWayException.In(ex) is { } remotely ? remotely.Message
        : NotPairedException.In(ex) is { } unpaired ? unpaired.Message
        : NoAddressException.In(ex) is { } none ? none.Message
        // The system's words for its error code.
        : SocketIn(ex) is { } socket ? socket.Message
        : ex is OperationCanceledException or TimeoutException ? "it did not answer in time"
        : ex is HttpRequestException { StatusCode: { } status } ? $"it answered with status {(int)status}"
        : ex is HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError } ? "no machine of that name is known here"
        : ex is HttpRequestException { HttpRequestError: HttpRequestError.ConfigurationLimitExceeded } ? "its answer was longer than a node's is"
        : "what answers there is no node of pilot's, or the connection was cut";

    /// <summary>What a refusal of the grant held under <paramref name="name"/> says: it was taken back there.</summary>
    public static string RefusedHeldGrant(string name) => $"{name} no longer lets this machine in: pair the two again";

    // The node's 401 or 403 to a read that has no envelope to say it in.
    private Exception NotPaired(Exception refusal) => IsThroughRelay
        ? new RemoteWayException($"{_heldName} does not let this machine in remotely", refusal)
        : new NotPairedException(_held ? RefusedHeldGrant(_heldName ?? SocketPath) : $"this machine is not paired with the node at {SocketPath}", refusal);

    /// <summary>
    /// Whether <paramref name="target"/> names a node on the LAN (<c>host:port</c>, <c>tcp://host:port</c>, or <see cref="Named"/>'s <c>SE1@host:port</c>) rather
    /// than a socket path; the <c>host:port</c> alone when it does, without the scheme or the name.
    /// </summary>
    public static bool IsEndpoint(string target, out string endpoint) => IsEndpoint(target, out endpoint, out _);

    /// <summary><see cref="IsEndpoint(string, out string)"/>, with the node's <paramref name="name"/> when the target carries one: what decides which pairing is used there.</summary>
    public static bool IsEndpoint(string target, out string endpoint, out string? name)
    {
        endpoint = target.StartsWith("tcp://", StringComparison.OrdinalIgnoreCase) ? target[6..].TrimEnd('/') : target;
        name = null;
        // A socket path may have an @ in a folder's name: what stands before it is a node's name only with no separator in it.
        if (endpoint.LastIndexOf('@') is > 0 and var at && endpoint.AsSpan(0, at).IndexOfAny('\\', '/') < 0)
        {
            (name, endpoint) = (endpoint[..at], endpoint[(at + 1)..]);
        }
        // One letter before the colon is a drive's.
        return IsAddress(endpoint) && !(endpoint[1] == ':' && char.IsAsciiLetter(endpoint[0]));
    }

    /// <summary>
    /// Whether <paramref name="text"/> is an address, <c>host:port</c>: a host's name or an IP address (one of IPv6 in brackets), and a port from 1 to 65535. The one check for every address that is taken in, be it from a file, from
    /// another machine, from an announcement or from whoever typed it: whatever uses one that has passed can fail to reach anybody there, and cannot fail by its form.
    /// </summary>
    public static bool IsAddress([NotNullWhen(true)] string? text)
    {
        if (text is null || text.LastIndexOf(':') is not (> 0 and var colon))
        {
            return false;
        }
        var (host, port) = (text[..colon], text[(colon + 1)..]);
        return port.Length is >= 1 and <= 5 && port.All(char.IsAsciiDigit) && int.Parse(port, CultureInfo.InvariantCulture) is >= 1 and <= IPEndPoint.MaxPort
            && (host[0] == '[' ? Uri.CheckHostName(host) == UriHostNameType.IPv6
                : Uri.CheckHostName(host) is UriHostNameType.Dns or UriHostNameType.IPv4 && host.All(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.'))
            // Read as whoever connects reads it.
            && Uri.TryCreate(Address(text), UriKind.Absolute, out _);
    }

    /// <summary>What to connect to for <paramref name="address"/>, which <see cref="IsAddress"/> has passed.</summary>
    internal static DnsEndPoint EndPointOf(string address)
    {
        var at = new Uri(Address(address));
        return new DnsEndPoint(at.IdnHost, at.Port);
    }

    /// <summary>
    /// Whether <paramref name="endpoint"/> (<c>host:port</c>) is this machine's own loopback, where the forward to a node reached over SSH starts (<see cref="SshNode"/>):
    /// what is sent there goes over no network but inside SSH. Read as the address that the requests go to is read.
    /// </summary>
    public static bool IsLoopback(string endpoint) => Uri.TryCreate(Address(endpoint), UriKind.Absolute, out var at)
        && (at.IdnHost.Equals("localhost", StringComparison.OrdinalIgnoreCase) || (System.Net.IPAddress.TryParse(at.IdnHost, out var ip) && System.Net.IPAddress.IsLoopback(ip)));

    private static string Address(string endpoint) => $"http://{endpoint.TrimEnd('/')}/";

    /// <summary>The node called <paramref name="name"/> at <paramref name="endpoint"/> (<c>SE1@host:port</c>): the name travels with the address it was found at.</summary>
    public static string Named(string name, string endpoint) => $"{name}@{endpoint}";

    /// <summary>The socket path, or for a node on the LAN its <c>host:port</c>: where a paired one proved its key last, and before it has, where it is looked for first.</summary>
    public string SocketPath => Volatile.Read(ref _provedAt) ?? _given;

    /// <summary>Whether this client talks to a node on another machine, over TCP.</summary>
    public bool IsRemote { get; }

    /// <summary>Whether the node was not on this network when this client connected to it last, and is reached through the relay (#774). It then shows less and does less (<see cref="RemoteOpen"/>).</summary>
    public bool IsThroughRelay => _way == Way.Remote;

    /// <summary>Whether the node is on another machine that nothing is held for, so only who it is and the pairing are said to it.</summary>
    public bool IsUnpaired => IsAnybody;

    /// <summary><c>POST /api/v1/grants</c>: asks a node to be paired with this machine, called <paramref name="name"/>; its ticket has the node's first message.</summary>
    /// <param name="bothWays">Whether that node is to be let in here as well (<see cref="GrantRequest.BothWays"/>).</param>
    public async Task<ResponseEnvelope<GrantTicket>> AskPairingAsync(string name, bool bothWays, CancellationToken cancellationToken)
    {
        using var response = await _http.PostAsJsonAsync(NodeWire.GrantsRoute, new GrantRequest { Name = name, Pair = true, BothWays = bothWays ? true : null, Wire = NodeWire.Version }, PilotJsonContext.Default.GrantRequest, cancellationToken)
            .ConfigureAwait(false);
        return await ReadEnvelopeAsync(response, PilotJsonContext.Default.ResponseEnvelopeGrantTicket, cancellationToken).ConfigureAwait(false);
    }

    /// <summary><c>POST /api/v1/pair-back</c>, encrypted, to the node this machine is pairing with: both codes were typed, so it lets this machine in now.</summary>
    public async Task<ResponseEnvelope<PairedBack>> PairBackAsync(PairBack back, CancellationToken cancellationToken)
    {
        using var response = await _http.PostAsJsonAsync(NodeWire.PairBackRoute, back, PilotJsonContext.Default.PairBack, cancellationToken).ConfigureAwait(false);
        return await ReadEnvelopeAsync(response, PilotJsonContext.Default.ResponseEnvelopePairedBack, cancellationToken).ConfigureAwait(false);
    }

    /// <summary><c>POST /api/v1/fleet</c>: tells the node whom this machine was paired with and who was taken out, and gets the same of it. A node from before that refuses.</summary>
    public async Task<ResponseEnvelope<FleetWord>> TellFleetAsync(FleetWord word, CancellationToken cancellationToken)
    {
        using var response = await _http.PostAsJsonAsync(NodeWire.FleetRoute, word, PilotJsonContext.Default.FleetWord, cancellationToken).ConfigureAwait(false);
        return await ReadEnvelopeAsync(response, PilotJsonContext.Default.ResponseEnvelopeFleetWord, cancellationToken).ConfigureAwait(false);
    }

    /// <summary><c>POST /api/v1/grants/&lt;id&gt;/key</c>: this machine's <paramref name="key"/> for the pairing it asked for; the ticket has the node's.</summary>
    public async Task<ResponseEnvelope<GrantTicket>> ShowPairingKeyAsync(string id, byte[] key, CancellationToken cancellationToken)
    {
        using var response = await _http.PostAsJsonAsync(NodeWire.GrantKeyRoute(id), new PairingKey { Key = key }, PilotJsonContext.Default.PairingKey, cancellationToken).ConfigureAwait(false);
        return await ReadEnvelopeAsync(response, PilotJsonContext.Default.ResponseEnvelopeGrantTicket, cancellationToken).ConfigureAwait(false);
    }

    /// <summary><c>GET /api/v1/grants/&lt;id&gt;</c>: where an ask stands. Each read also says the asker is still there.</summary>
    public Task<ResponseEnvelope<GrantTicket>> GrantTicketAsync(string id, CancellationToken cancellationToken) =>
        GetEnvelopeAsync($"{NodeWire.GrantsRoute}/{Uri.EscapeDataString(id)}", PilotJsonContext.Default.ResponseEnvelopeGrantTicket, cancellationToken);

    /// <summary><c>GET /api/v1/grants</c>: the grants this node has given; this machine only.</summary>
    public Task<ResponseEnvelope<GrantInfo[]>> GrantsAsync(CancellationToken cancellationToken) =>
        GetEnvelopeAsync(NodeWire.GrantsRoute, PilotJsonContext.Default.ResponseEnvelopeGrantInfoArray, cancellationToken);

    /// <summary><c>GET /api/v1/caller</c>: whom the node takes this program for; this machine only, and a node from before it answers with no response.</summary>
    public Task<ResponseEnvelope<CallerInfo>> CallerAsync(CancellationToken cancellationToken) =>
        GetEnvelopeAsync(NodeWire.CallerRoute, PilotJsonContext.Default.ResponseEnvelopeCallerInfo, cancellationToken);

    /// <summary>A GET's envelope whatever its status: a refusal (403 from the LAN) says why in it, as a command's does.</summary>
    private async Task<ResponseEnvelope<T>> GetEnvelopeAsync<T>(string path, System.Text.Json.Serialization.Metadata.JsonTypeInfo<ResponseEnvelope<T>> type, CancellationToken cancellationToken)
    {
        using var response = await _http.GetAsync(path, cancellationToken).ConfigureAwait(false);
        return await ReadEnvelopeAsync(response, type, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// A reply's envelope, or a failed one when the node sent no JSON (an empty body, or text): never a throw, so a caller
    /// prints a refusal. A command may have run before the node went quiet, so the error says to check.
    /// </summary>
    private async Task<ResponseEnvelope<T>> ReadEnvelopeAsync<T>(HttpResponseMessage response, System.Text.Json.Serialization.Metadata.JsonTypeInfo<ResponseEnvelope<T>> type, CancellationToken cancellationToken)
    {
        var status = (int)response.StatusCode;
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var excerpt = "";
        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                if (JsonSerializer.Deserialize(body, type) is { } envelope)
                {
                    // The number in the envelope is as much what somebody wrote as the sentence is: the status is HTTP's own, of three digits.
                    if (IsAnybody && response is not NotSent)
                    {
                        return envelope.Success ? envelope with { Error = "", StatusCode = status } : ResponseEnvelope<T>.Fail(SaidNo(status), status);
                    }
                    // A pairing that was taken back ends the remote connection, and is said as the next one is refused. So this is what the node does not do remotely, and the pairing stands.
                    if (!envelope.Success && envelope.StatusCode is 401 or 403 && IsThroughRelay)
                    {
                        return envelope with { Error = $"{_heldName}: {PlainText.Of(envelope.Error ?? SaidNo(status))}", StatusCode = 400 };
                    }
                    return !envelope.Success && envelope.StatusCode is 401 or 403 && _heldName is not null && _held && envelope.Error != NodeWire.HereOnly
                        ? envelope with { Error = RefusedHeldGrant(_heldName) }
                        : IsRemote && envelope.Error is { } error ? envelope with { Error = _held ? PlainText.Of(error) : PlainText.Line(error) }
                        : envelope;
                }
            }
            catch (JsonException)
            {
                excerpt = ": " + PlainText.Line(body, 200);
            }
        }
        if (IsAnybody)
        {
            return ResponseEnvelope<T>.Fail($"what answers there is no node of pilot's (status {status})", status);
        }
        return ResponseEnvelope<T>.Fail($"status {status}: the node sent no answer; the command may have run: check pilot status{excerpt}", status);
    }

    /// <summary><c>GET /api/v1/jobs/&lt;id&gt;/artifacts/&lt;name&gt;</c>: a file a job left: its status, content type and bytes (none unless 200).</summary>
    public async Task<(System.Net.HttpStatusCode Status, string? ContentType, byte[] Bytes)> GetJobArtifactAsync(string jobId, string name, CancellationToken cancellationToken)
    {
        // However long it is: a file is asked for by its name, and the list beside it says how large it is.
        using var response = await _http.GetAsync(NodeWire.JobArtifactRoute(jobId, name), HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        var bytes = response.IsSuccessStatusCode ? await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false) : [];
        return (response.StatusCode, response.Content.Headers.ContentType?.MediaType, bytes);
    }

    /// <summary><c>GET /api/v1/attachments/&lt;id&gt;</c>: the copy the node keeps of an image: its status, content type and bytes (none unless 200).</summary>
    public async Task<(System.Net.HttpStatusCode Status, string? ContentType, byte[] Bytes)> GetAttachmentAsync(string id, CancellationToken cancellationToken)
    {
        using var response = await _http.GetAsync(NodeWire.AttachmentRoute(id), cancellationToken).ConfigureAwait(false);
        var bytes = response.IsSuccessStatusCode ? await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false) : [];
        return (response.StatusCode, response.Content.Headers.ContentType?.MediaType, bytes);
    }

    /// <summary>
    /// <c>POST /api/v1/attachments?ext=</c>: keeps <paramref name="bytes"/> as an idea's image; the id it is served by
    /// (<see cref="NodeWire.AttachmentRoute"/>) and written as <see cref="IdeaImages.Marker"/> is the envelope's response.
    /// </summary>
    public async Task<ResponseEnvelope<string>> UploadAttachmentAsync(byte[] bytes, string ext, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{NodeWire.AttachmentsRoute}?ext={Uri.EscapeDataString(ext)}") { Content = new ByteArrayContent(bytes) };
        request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
        // Offered first, and sent once the node reads them: one that does not let this machine in ends the connection on a long body, and its answer, which says so, could go with that.
        request.Headers.ExpectContinue = true;
        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        return await ReadEnvelopeAsync(response, PilotJsonContext.Default.ResponseEnvelopeString, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// <c>GET /api/v1/node</c>: which node this is; only its open part when it does not let this machine in (<see cref="NodeInfo.Unpaired"/>). One on another machine is called what it is held under here, and
    /// until something is held for it what it says of itself, in the form of a name or not at all.
    /// </summary>
    public async Task<NodeInfo> GetNodeAsync(CancellationToken cancellationToken)
    {
        if (IsAnybody)
        {
            return OpenPart(await GetEnvelopeAsync(NodeWire.NodeRoute, PilotJsonContext.Default.ResponseEnvelopeNodeInfo, cancellationToken).ConfigureAwait(false) is { Success: true, Response: { } said } ? said
                : throw new HttpRequestException(HttpRequestError.InvalidResponse, "what answers there does not say that it is a node of pilot's"));
        }
        var envelope = await _http.GetFromJsonAsync(NodeWire.NodeRoute, PilotJsonContext.Default.ResponseEnvelopeNodeInfo, cancellationToken).ConfigureAwait(false);
        if (envelope is not { Success: true, Response: { } info })
        {
            throw new HttpRequestException($"The node did not say what it is: {PlainText.Line(envelope?.Error ?? "")}");
        }
        if (!IsRemote)
        {
            return info;
        }
        var says = MachinePrefixes.Normalise(info.MachinePrefix) ?? "";
        return info with { MachinePrefix = _heldName ?? says, CallsItself = says, MachineName = PlainText.Line(info.MachineName, 80) };
    }

    // What is taken of what a machine says that has not proved who it is: a name in its form, and what the pairing with it needs. It could say anything in the rest, and that it lets this machine in.
    private static NodeInfo OpenPart(NodeInfo info)
    {
        var says = MachinePrefixes.Normalise(info.MachinePrefix) ?? "";
        return new NodeInfo
        {
            Unpaired = true,
            WireVersion = info.WireVersion is > 0 and < 10_000 ? info.WireVersion : 0,
            MachinePrefix = says,
            CallsItself = says,
            MachineName = MachinePrefixes.ShownHost(info.MachineName),
            CanPair = info.CanPair,
            LanPort = info.LanPort,
            Version = "",
            ProcessId = 0,
            StartedAt = default,
            DataFolder = "",
            SocketPath = "",
            Stream = "",
        };
    }

    /// <summary>A session's transcript: the entries after <paramref name="after"/>, or its last ones for a negative one.</summary>
    public Task<ResponseEnvelope<TranscriptPage>> GetTranscriptAsync(string rowId, int after, CancellationToken cancellationToken, string? agent = null) =>
        GetEnvelopeAsync($"{NodeWire.TranscriptRoute(rowId)}?after={after.ToString(System.Globalization.CultureInfo.InvariantCulture)}{(agent is null ? "" : $"&agent={Uri.EscapeDataString(agent)}")}",
            PilotJsonContext.Default.ResponseEnvelopeTranscriptPage, cancellationToken);

    /// <summary><see cref="GetTranscriptAsync"/> for whoever follows one: the page, or why there is none, as the node or this client said it.</summary>
    /// <exception cref="ClosedRemotelyException">The node is reached remotely, where no transcript is shown: to ask again is of no use.</exception>
    /// <exception cref="InvalidOperationException">There is none for another reason.</exception>
    public async Task<TranscriptPage> ReadTranscriptAsync(string rowId, int after, CancellationToken cancellationToken, string? agent = null)
    {
        var envelope = await GetTranscriptAsync(rowId, after, cancellationToken, agent).ConfigureAwait(false);
        if (envelope is { Success: true, Response: { } page })
        {
            return page;
        }
        var why = envelope.Error ?? "the node has no transcript for this session";
        throw IsThroughRelay ? new ClosedRemotelyException(why) : new InvalidOperationException(why);
    }

    /// <summary>The watchtower's chat: the entries after <paramref name="after"/>, or the last ones for a negative one, across every watchtower there has been.</summary>
    public Task<ResponseEnvelope<ChatPage>> GetChatAsync(int after, CancellationToken cancellationToken) =>
        GetEnvelopeAsync($"{NodeWire.ChatRoute}?after={after.ToString(System.Globalization.CultureInfo.InvariantCulture)}",
            PilotJsonContext.Default.ResponseEnvelopeChatPage, cancellationToken);

    /// <summary>What the token ledger says was spent over <paramref name="window"/> (<c>5h</c>, <c>today</c> or <c>week</c>).</summary>
    public Task<ResponseEnvelope<SpendReport>> GetSpendAsync(string window, CancellationToken cancellationToken) =>
        GetEnvelopeAsync($"{NodeWire.SpendRoute}?window={Uri.EscapeDataString(window)}", PilotJsonContext.Default.ResponseEnvelopeSpendReport, cancellationToken);

    /// <summary>What the token ledger says bought nothing kept over <paramref name="window"/>, worst first.</summary>
    public Task<ResponseEnvelope<SpendWasteReport>> GetSpendWasteAsync(string window, CancellationToken cancellationToken) =>
        GetEnvelopeAsync($"{NodeWire.SpendWasteRoute}?window={Uri.EscapeDataString(window)}", PilotJsonContext.Default.ResponseEnvelopeSpendWasteReport, cancellationToken);

    /// <summary>One flight's spend so far, per leg and round.</summary>
    public Task<ResponseEnvelope<Dictionary<string, long>>> GetSpendTokensAsync(CancellationToken cancellationToken) =>
        GetEnvelopeAsync(NodeWire.SpendTokensRoute, PilotJsonContext.Default.ResponseEnvelopeDictionaryStringInt64, cancellationToken);

    public Task<ResponseEnvelope<SpendFlightReport>> GetSpendFlightAsync(string code, CancellationToken cancellationToken) =>
        GetEnvelopeAsync($"{NodeWire.SpendFlightRoute}?code={Uri.EscapeDataString(code)}", PilotJsonContext.Default.ResponseEnvelopeSpendFlightReport, cancellationToken);

    /// <summary><c>GET /api/v1/logs</c>: the last <paramref name="tail"/> lines of the node's log named <paramref name="which"/> (<c>gui</c> or <c>node</c>), or of both when null. A node from before the route refuses it (403 or 404).</summary>
    public Task<ResponseEnvelope<NodeLogs>> GetLogsAsync(string? which, int tail, CancellationToken cancellationToken) =>
        GetEnvelopeAsync($"{NodeWire.LogsRoute}?tail={tail.ToString(System.Globalization.CultureInfo.InvariantCulture)}{(which is null ? "" : $"&which={Uri.EscapeDataString(which)}")}",
            PilotJsonContext.Default.ResponseEnvelopeNodeLogs, cancellationToken);

    /// <summary>The decisions in the black box, oldest first, narrowed by flight, kind and a time they were made at or after.</summary>
    public Task<ResponseEnvelope<DecisionReport>> GetDecisionsAsync(string? flight, string? kind, DateTimeOffset? since, CancellationToken cancellationToken)
    {
        List<string> query = [];
        if (flight is { Length: > 0 })
        {
            query.Add($"flight={Uri.EscapeDataString(flight)}");
        }
        if (kind is { Length: > 0 })
        {
            query.Add($"kind={Uri.EscapeDataString(kind)}");
        }
        if (since is { } at)
        {
            query.Add($"since={Uri.EscapeDataString(at.ToString("O", System.Globalization.CultureInfo.InvariantCulture))}");
        }
        return GetEnvelopeAsync(query.Count == 0 ? NodeWire.DecisionsRoute : $"{NodeWire.DecisionsRoute}?{string.Join('&', query)}",
            PilotJsonContext.Default.ResponseEnvelopeDecisionReport, cancellationToken);
    }

    /// <summary>The end of a job's output: its last lines, and how long the whole of it is.</summary>
    public Task<ResponseEnvelope<JobLog>> GetJobLogAsync(string jobId, CancellationToken cancellationToken) =>
        GetEnvelopeAsync(NodeWire.JobLogRoute(jobId), PilotJsonContext.Default.ResponseEnvelopeJobLog, cancellationToken);

    /// <summary><c>GET /api/v1/jobs/{id}</c>: one job's row, live or kept on the node's disk after it left the live state (#2038). A node older than wire 44 answers 404.</summary>
    public Task<ResponseEnvelope<JobRow>> GetJobAsync(string jobId, CancellationToken cancellationToken) =>
        GetEnvelopeAsync(NodeWire.JobRoute(jobId), PilotJsonContext.Default.ResponseEnvelopeJobRow, cancellationToken);

    /// <summary>A job's whole output, or with <paramref name="grep"/> only the matching lines (numbered) with <paramref name="context"/> lines around each.</summary>
    public Task<ResponseEnvelope<JobLog>> GetJobLogWholeAsync(string jobId, string? grep, int context, CancellationToken cancellationToken)
    {
        var query = "?all=1" + (grep is { Length: > 0 } ? $"&grep={Uri.EscapeDataString(grep)}" : "") + (context > 0 ? $"&context={context}" : "");
        return GetEnvelopeAsync(NodeWire.JobLogRoute(jobId) + query, PilotJsonContext.Default.ResponseEnvelopeJobLog, cancellationToken);
    }

    /// <summary><c>GET /api/v1/repos/github</c>: the node's last whole GitHub read of <paramref name="repos"/> (<c>owner/name</c>), those it has one of (#1503).</summary>
    public Task<ResponseEnvelope<RepoGitHubRead[]>> GetRepoGitHubReadsAsync(IEnumerable<string> repos, CancellationToken cancellationToken) =>
        GetEnvelopeAsync($"{NodeWire.RepoGitHubReadsRoute}?repos={Uri.EscapeDataString(string.Join(',', repos))}", PilotJsonContext.Default.ResponseEnvelopeRepoGitHubReadArray, cancellationToken);

    /// <summary><c>GET /api/v1/settings</c>: the node's settings, from its file alone; a paired machine reads them too, and no secret's value is in them.</summary>
    public Task<ResponseEnvelope<SettingsPage>> GetSettingsAsync(CancellationToken cancellationToken) =>
        GetEnvelopeAsync(NodeWire.SettingsRoute, PilotJsonContext.Default.ResponseEnvelopeSettingsPage, cancellationToken);

    /// <summary><c>GET /api/v1/settings/checks</c>: the setup checklist as the node last measured it; <paramref name="refresh"/> runs the checks again. A paired machine reads it too.</summary>
    public Task<ResponseEnvelope<SetupChecks>> GetSetupChecksAsync(CancellationToken cancellationToken, bool refresh = false, string? only = null) =>
        GetEnvelopeAsync(NodeWire.SettingsChecksRoute + (only is not null ? $"?only={Uri.EscapeDataString(only)}" : refresh ? "?refresh=true" : ""), PilotJsonContext.Default.ResponseEnvelopeSetupChecks, cancellationToken);

    /// <summary>
    /// The same checklist as last measured, however long ago: at once, with nothing run, and with no checks where the node never measured them. A node from before this measures them for it, as for <see cref="GetSetupChecksAsync"/>.
    /// </summary>
    public Task<ResponseEnvelope<SetupChecks>> GetHeldSetupChecksAsync(CancellationToken cancellationToken) =>
        GetEnvelopeAsync(NodeWire.SettingsChecksRoute + "?held=true", PilotJsonContext.Default.ResponseEnvelopeSetupChecks, cancellationToken);

    /// <summary>The settings page with the setup checklist filled in from its own route, for a host that shows both.</summary>
    public async Task<ResponseEnvelope<SettingsPage>> GetSettingsWithChecksAsync(CancellationToken cancellationToken)
    {
        var page = await GetSettingsAsync(cancellationToken).ConfigureAwait(false);
        if (page is not { Success: true, Response: { } settings })
        {
            return page;
        }
        var checks = await GetSetupChecksAsync(cancellationToken).ConfigureAwait(false);
        return checks is { Success: true, Response: { } measured }
            ? ResponseEnvelope<SettingsPage>.Ok(settings with { Checks = measured.Checks })
            : ResponseEnvelope<SettingsPage>.Fail(checks.Error ?? "the node did not send its setup checks", 502);
    }

    /// <summary><c>GET /api/v1/remote</c>: how the remote connections stand, with the newest <paramref name="audit"/> entries of their log. This machine's own window and terminal alone read it.</summary>
    public Task<ResponseEnvelope<RemotePage>> GetRemoteAsync(int audit, CancellationToken cancellationToken) =>
        GetEnvelopeAsync($"{NodeWire.RemoteRoute}?audit={audit.ToString(System.Globalization.CultureInfo.InvariantCulture)}", PilotJsonContext.Default.ResponseEnvelopeRemotePage, cancellationToken);

    /// <summary><c>GET /api/v1/remote/audit</c>: the entries of the audit log before <paramref name="before"/> (the newest when null), the newest first.</summary>
    public Task<ResponseEnvelope<RemoteAuditPage>> GetRemoteAuditAsync(CancellationToken cancellationToken, long? before = null, int take = 100, string? search = null, string? only = null)
    {
        var query = $"?take={take.ToString(System.Globalization.CultureInfo.InvariantCulture)}"
            + (before is { } from ? $"&before={from.ToString(System.Globalization.CultureInfo.InvariantCulture)}" : "")
            + (search is { Length: > 0 } ? $"&search={Uri.EscapeDataString(search)}" : "")
            + (only is { Length: > 0 } ? $"&only={Uri.EscapeDataString(only)}" : "");
        return GetEnvelopeAsync(NodeWire.RemoteAuditRoute + query, PilotJsonContext.Default.ResponseEnvelopeRemoteAuditPage, cancellationToken);
    }

    /// <summary><c>GET /api/v1/repos</c>: the repos a flight can be made in.</summary>
    public Task<ResponseEnvelope<RepoInfo[]>> GetReposAsync(CancellationToken cancellationToken) =>
        GetEnvelopeAsync(NodeWire.ReposRoute, PilotJsonContext.Default.ResponseEnvelopeRepoInfoArray, cancellationToken);

    /// <summary><c>GET /api/v1/repos/status</c>: every repo's worktrees and open PRs, as the node last read them; <paramref name="refresh"/> waits for a fresh read.</summary>
    public Task<ResponseEnvelope<RepoStatus[]>> GetRepoStatusAsync(CancellationToken cancellationToken, bool refresh = false) =>
        GetEnvelopeAsync(refresh ? $"{NodeWire.RepoStatusRoute}?refresh=true" : NodeWire.RepoStatusRoute, PilotJsonContext.Default.ResponseEnvelopeRepoStatusArray, cancellationToken);

    /// <summary><c>GET /api/v1/repos/issues?path=</c>: the open issues of the repo checked out at <paramref name="path"/>.</summary>
    public Task<ResponseEnvelope<IssueInfo[]>> GetIssuesAsync(string path, CancellationToken cancellationToken) =>
        GetEnvelopeAsync($"{NodeWire.IssuesRoute}?path={Uri.EscapeDataString(path)}", PilotJsonContext.Default.ResponseEnvelopeIssueInfoArray, cancellationToken);

    /// <summary><c>GET /api/v1/sessions</c>: every session row as of now, newest start first. A node that does not let this machine in throws <see cref="NotPairedException"/>.</summary>
    public async Task<SessionRow[]> GetSessionsAsync(CancellationToken cancellationToken)
    {
        try
        {
            var envelope = await _http.GetFromJsonAsync(NodeWire.SessionsRoute, PilotJsonContext.Default.ResponseEnvelopeSessionRowArray, cancellationToken).ConfigureAwait(false);
            return envelope is { Success: true, Response: { } rows }
                ? rows
                : throw new HttpRequestException($"The node did not list its sessions: {envelope?.Error}");
        }
        catch (HttpRequestException ex) when (NotPairedException.Is(ex.StatusCode))
        {
            throw NotPaired(ex);
        }
    }

    /// <summary>One card by id, open or closed, read with the <c>card-show</c> verb (PIL1716): no snapshot is built or sent. <see cref="CardLookup.Refusal"/> says what to do when the node does not know it.</summary>
    public async Task<CardLookup> ShowCardAsync(string id, CancellationToken cancellationToken)
    {
        var answer = await SendAsync(new CommandRequest { Verb = Verbs.CardShow, Target = Verbs.CardTarget(id), Who = "card-show" }, cancellationToken).ConfigureAwait(false);
        if (answer is { Success: true, Response: { Ok: true, Card: { } card } })
        {
            return new CardLookup(card, null, false);
        }
        // Only the node's own answer that it does not hold the card is a refusal: a command result whose way is RefusalWays.NotHere. The node sends a
        // refused command as a failed envelope (status 400) that still carries its CommandResult, so the result's way is what counts, not Success nor
        // Ok alone. Every other failure is no answer about the card, and the caller keeps waiting for the snapshot: an envelope with no result (a refused
        // connection, a 401 or 403, a bad gateway, a body that is not JSON), an older node's "knows no verb card-show" (a 400 with an Ok: false result and
        // no way), and a handler that threw (a 500, the same).
        return answer.Response is { Ok: false, Way: RefusalWays.NotHere } refused
            ? new CardLookup(null, refused.Error ?? $"the node does not know card {id}", true)
            : new CardLookup(null, answer.Response?.Error ?? answer.Error ?? $"the node did not answer for card {id}", false);
    }


    /// <summary>
    /// <c>POST /api/v1/commands</c>: the command's result, whether the node did it or refused it. The same result
    /// arrives on the event stream.
    /// </summary>
    public async Task<ResponseEnvelope<CommandResult>> SendAsync(CommandRequest command, CancellationToken cancellationToken)
    {
        // The node there sees no process of this machine; a window does not know by itself who opened it.
        if (IsRemote && !command.Agent && SpeakerSocket is { } speaker && await SeesAssistantAsync(speaker, cancellationToken).ConfigureAwait(false) != false)
        {
            command = command with { Agent = true };
        }
        if (_hasRemoteWay && _way == Way.None)
        {
            // Which way the node is reached says what it does and what a command has to bring, so it is asked something first.
            await AskWhoAsync(cancellationToken).ConfigureAwait(false);
        }
        var never = command.Agent ? $"{_heldName} is connected remotely, and then only a person may command it" : RemoteOpen.Commands.Contains(command.Verb) ? null : NotRemotely;
        if (never is not null && await IsStillRemoteAsync(cancellationToken).ConfigureAwait(false))
        {
            return ResponseEnvelope<CommandResult>.Fail(never, 400);
        }
        var response = await PostAsync(command, cancellationToken).ConfigureAwait(false);
        try
        {
            // It was too late for its ticket, or another program of this machine has used a later one since. It was not done, and the refusal brings a new ticket.
            if (IsThroughRelay && response.StatusCode == HttpStatusCode.Conflict)
            {
                response.Dispose();
                response = await PostAsync(command, cancellationToken).ConfigureAwait(false);
            }
            return await ReadEnvelopeAsync(response, PilotJsonContext.Default.ResponseEnvelopeCommandResult, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            response.Dispose();
        }
    }

    private async Task<HttpResponseMessage> PostAsync(CommandRequest command, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, NodeWire.CommandsRoute) { Content = JsonContent.Create(command, PilotJsonContext.Default.CommandRequest) };
        if (IsThroughRelay)
        {
            var ticket = TakeTicket();
            if (ticket is null)
            {
                await AskWhoAsync(cancellationToken).ConfigureAwait(false);
                ticket = TakeTicket();
            }
            if (ticket is not null)
            {
                request.Headers.Add(RemoteStart.TicketHeader, ticket);
            }
        }
        return await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    // Whether the node is reached remotely now, before something is refused for that. It is known from the last connection, which has ended when this machine is on another network since: a window's buttons have a client of their own,
    // which hears nothing of the live view's. False too when the node does not answer, so that what was asked goes out and says why.
    private async Task<bool> IsStillRemoteAsync(CancellationToken cancellationToken) => IsThroughRelay && await AskWhoAsync(cancellationToken).ConfigureAwait(false) && IsThroughRelay;

    // The smallest question there is, for what every answer brings: which way the node is reached, and remotely a ticket. Without an answer the command goes out all the same, and says itself what is wrong.
    private async Task<bool> AskWhoAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var answer = await _http.GetAsync(NodeWire.NodeRoute, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            return false;
        }
    }

    /// <summary>
    /// Opens the event stream. With no <paramref name="since"/> the first event is a snapshot; with one, the deltas
    /// after it if the node still holds them (and <paramref name="stream"/> is still its stream), else a snapshot.
    /// A node that does not let this machine in throws <see cref="NotPairedException"/>.
    /// </summary>
    /// <param name="scope">
    /// <see cref="SnapshotScopes.InPlay"/> for a first snapshot of only what is in play (a node at NodeWire 35 or newer; an older one ignores it and
    /// sends the whole), whose rest comes by <see cref="NodeEventStream.AskHistoryAsync"/>; null for the whole, as before.
    /// </param>
    /// <param name="client">The client's kind (<see cref="ClientKinds"/>), which the node names in its log; null is unknown.</param>
    /// <param name="keepAlive">
    /// When set, a ping this often and the stream ended when no pong comes within it again (.NET's <c>KeepAliveTimeout</c>): a reader that
    /// keeps the stream open (a fleet peer's load, #1445) learns of a peer that stopped answering, where a quiet stream would read as live.
    /// </param>
    public async Task<NodeEventStream> OpenEventsAsync(long? since, string? stream, CancellationToken cancellationToken, TimeSpan? keepAlive = null, string? scope = null, string? client = null)
    {
        var parts = new List<string>();
        if (since is { } n)
        {
            parts.Add("since=" + n.ToString(CultureInfo.InvariantCulture));
            if (stream is { Length: > 0 })
            {
                parts.Add("stream=" + Uri.EscapeDataString(stream));
            }
        }
        if (scope is { Length: > 0 })
        {
            parts.Add("scope=" + Uri.EscapeDataString(scope));
        }
        if (client is { Length: > 0 })
        {
            parts.Add("client=" + Uri.EscapeDataString(client));
        }
        var query = parts.Count == 0 ? "" : "?" + string.Join('&', parts);
        var socket = new ClientWebSocket();
        // Without this a refusal's status is only in the words of the exception.
        socket.Options.CollectHttpResponseDetails = true;
        if (_hasRemoteWay)
        {
            // Taken up by a node that is reached remotely, where the first copy of some MB may go over a phone. On one network it is not worth the work.
            socket.Options.DangerousDeflateOptions = new WebSocketDeflateOptions();
        }
        if (keepAlive is { } every)
        {
            socket.Options.KeepAliveInterval = every;
            socket.Options.KeepAliveTimeout = every;
        }
        try
        {
            using var invoker = new HttpMessageInvoker(_sends, disposeHandler: false);
            await socket.ConnectAsync(new Uri(_events + query), invoker, cancellationToken).ConfigureAwait(false);
            return new NodeEventStream(socket);
        }
        catch (WebSocketException ex) when (NotPairedException.Is(socket.HttpStatusCode))
        {
            socket.Dispose();
            throw NotPaired(ex);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        _http.Dispose();
        _handler.Dispose();
    }
}

/// <summary>The node's events as they arrive on one connection, in order.</summary>
public sealed class NodeEventStream : IAsyncDisposable
{
    private readonly ClientWebSocket _socket;

    // A message is read into pooled segments and parsed as one sequence, never grown into one array: a snapshot of tens of MB
    // grew a single buffer by doubling to 64 MiB (four arrays on the large object heap for every snapshot read), and the stream
    // kept the biggest for its life. A fleet peer read one every five seconds (pilot #1443).
    private const int SegmentSize = 64 * 1024;

    private readonly int _most;

    /// <param name="most">The most that is read of one event, in bytes.</param>
    internal NodeEventStream(ClientWebSocket socket, int most = NodeClient.MostOfAnswer) => (_socket, _most) = (socket, most);

    /// <summary>The next event, or null once the node has closed the stream (a client that fell behind is closed and resyncs).</summary>
    public async ValueTask<NodeEvent?> ReadAsync(CancellationToken cancellationToken)
    {
        var segments = new List<byte[]>();
        var last = 0;
        try
        {
            while (true)
            {
                if (segments.Count == 0 || last == SegmentSize)
                {
                    if ((long)segments.Count * SegmentSize >= _most)
                    {
                        throw new IOException($"the node sent an event of more than {_most / (1024 * 1024)} MB, which is not read");
                    }
                    segments.Add(ArrayPool<byte>.Shared.Rent(SegmentSize));
                    last = 0;
                }
                var result = await _socket.ReceiveAsync(segments[^1].AsMemory(last, SegmentSize - last), cancellationToken).ConfigureAwait(false);
                if (result.MessageType is WebSocketMessageType.Close)
                {
                    return null;
                }

                last += result.Count;
                if (result.EndOfMessage)
                {
                    return Parse(segments, last);
                }
            }
        }
        finally
        {
            foreach (var segment in segments)
            {
                ArrayPool<byte>.Shared.Return(segment);
            }
        }
    }

    // The segments as one sequence: all full but the last, which holds lastLength bytes.
    private static NodeEvent? Parse(List<byte[]> segments, int lastLength)
    {
        if (segments.Count == 1)
        {
            return JsonSerializer.Deserialize(segments[0].AsSpan(0, lastLength), PilotJsonContext.Default.NodeEvent);
        }
        var first = new Segment(segments[0].AsMemory(0, SegmentSize), 0);
        var tail = first;
        for (var i = 1; i < segments.Count; i++)
        {
            tail = tail.Append(segments[i].AsMemory(0, i == segments.Count - 1 ? lastLength : SegmentSize));
        }
        var reader = new Utf8JsonReader(new ReadOnlySequence<byte>(first, 0, tail, tail.Memory.Length));
        return JsonSerializer.Deserialize(ref reader, PilotJsonContext.Default.NodeEvent);
    }

    private sealed class Segment : ReadOnlySequenceSegment<byte>
    {
        public Segment(ReadOnlyMemory<byte> memory, long runningIndex)
        {
            Memory = memory;
            RunningIndex = runningIndex;
        }

        public Segment Append(ReadOnlyMemory<byte> memory)
        {
            var next = new Segment(memory, RunningIndex + Memory.Length);
            Next = next;
            return next;
        }
    }

    /// <summary>Asks the node for the history an in-play snapshot left out (a node at NodeWire 35 or newer): paged <see cref="SnapshotHistoryEvent"/>s follow on this stream.</summary>
    public async ValueTask AskHistoryAsync(CancellationToken cancellationToken)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new ClientPage { History = true }, PilotJsonContext.Default.ClientPage);
        await _socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Tells the node which page this client shows (<see cref="ClientPages"/>), or none with null; it holds until the stream closes or this says another.</summary>
    public async ValueTask SayPageAsync(string? page, CancellationToken cancellationToken, bool? showsCards = null)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new ClientPage { Page = page, ShowsCards = showsCards }, PilotJsonContext.Default.ClientPage);
        await _socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await _socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, budget.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException)
        {
            // The node went first; nothing to close.
        }
        finally
        {
            _socket.Dispose();
        }
    }
}

/// <summary>
/// What <see cref="NodeClient.ShowCardAsync"/> read: the card, or why there is none. <paramref name="NodeRefused"/> is true only when the node itself
/// answered that it does not hold the card (a final no, <see cref="RefusalWays.NotHere"/>); a transport failure, a timeout, a 401/403, an older node
/// that knows no <c>card-show</c> or a handler that threw leaves it false and the link keeps waiting.
/// </summary>
public sealed record CardLookup(CardRow? Card, string? Refusal, bool NodeRefused = false);
