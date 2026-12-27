using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Pilot.Buddy;
using Pilot.Commands;
using Pilot.Contracts;

namespace Pilot.Node;

/// <summary>
/// pilot's MCP server, served by the node itself over loopback HTTP (#1385), so a session the node starts needs no
/// <c>pilot mcp</c> process of its own, and no relay to a newer one after an update: the node is always the installed version.
/// </summary>
/// <remarks>
/// <para>Who calls is told by a bearer token, written into the session's own MCP config when the node starts it
/// (<see cref="Flights.SessionMcpConfig"/>): the session's name and an HMAC of it under a secret kept in the data folder, so a
/// token holds across node restarts and updates (a session outlives both) and no table of tokens has to be kept. The name
/// gives the session's folder and id from the node's state, which is what <c>pilot mcp</c> over stdio reads from its own
/// process: inside a plane a leg's tools need no leg named, and a command is from that session.</para>
/// <para>The transport is the plain half of Streamable HTTP: a POST carries one JSON-RPC message and its answer comes back
/// as <c>application/json</c> (202 with no body for a notification). A GET opens the server-sent-events stream back to the client, which
/// carries the session's notices (<see cref="StreamAsync"/>); no <c>Mcp-Session-Id</c> is issued to a session, so a node that restarted between two
/// calls answers the second as it answered the first, and the stream and the kept subscriptions are keyed by the session's name.
/// A tool is called for the session whose process sent the call (<see cref="McpCallers"/>), as a token stands in a file that every program of this user's can read.
/// The person's own token (<see cref="PersonToken"/>, PIL1385) is for the sessions they start themselves: it maps to no session, each initialize
/// gets an <c>Mcp-Session-Id</c> (an id the node does not know is that connection again), and the calls run in the first root the client's
/// roots/list names, or the home folder.
/// The listener is bound to loopback and takes a connection from this user's programs alone (<see cref="OwnUserOnly"/>), so a token that anybody else was sent is worth nothing to them. The route refuses a call from
/// anywhere else, one with an <c>Origin</c> (a browser), and one without a valid token.</para>
/// </remarks>
public sealed class McpHttp(NodeOptions options, NodeState state, ILogger<McpHttp> logger)
{
    /// <summary>The file in the data folder that holds the secret the tokens are signed with.</summary>
    public const string SecretFile = "mcp-secret";

    /// <summary>How often an open stream gets a keep-alive comment.</summary>
    internal static readonly TimeSpan KeepAlive = TimeSpan.FromSeconds(25);

    /// <summary>The clock the keep-alive timer runs on; a test hands a fake.</summary>
    internal TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>The node version a stream is opened under; a test sets another to stand for an update.</summary>
    internal string Version { get; set; } = McpEndpointSession.NodeVersion;

    /// <summary>Tests only: replaces the notice loop's wait, so a test lets one read run at a time.</summary>
    internal Func<CancellationToken, Task>? NoticePause { get; set; }

    /// <summary>Tests only: called after each round of the notice loop.</summary>
    internal Action? NoticeTicked { get; set; }

    /// <summary>The deadline the cat's pipe gets, as the cat's stdio server gives it.</summary>
    internal static readonly TimeSpan BuddyDeadline = TimeSpan.FromSeconds(3);

    /// <summary>Tests only: the road to the cat, in place of its named pipe.</summary>
    internal IBuddyLink? BuddyLink { get; init; }

    private IBuddyLink _pipeLink => BuddyLink ?? (_pipe ??= new PipeBuddyLink(BuddyPipeName.Current, BuddyDeadline, Time));

    private IBuddyLink? _pipe;

    /// <summary>Whose process is at the other end; null (a test without one) goes by the token.</summary>
    public McpCallers? Callers { get; init; }

    private readonly McpStreamStore _store = new(options.DataFolder);

    private readonly Lazy<byte[]> _secret = new(() => LoadSecret(options.DataFolder));

    // One server per session (name and id): its tools are built once, and its calls run one at a time.
    private readonly ConcurrentDictionary<(string Name, string? Id), McpEndpointSession> _sessions = new();

    /// <summary>The URL a session's config names.</summary>
    public string Url => UrlFor(options.McpPort);

    /// <summary>The endpoint's URL on <paramref name="port"/>, as <c>pilot-node setup</c> (another process) writes it.</summary>
    public static string UrlFor(int port) => $"http://127.0.0.1:{port.ToString(System.Globalization.CultureInfo.InvariantCulture)}{NodeWire.McpRoute}";

    /// <summary>The URL the watchtower's config names for the cat's tools.</summary>
    public string BuddyUrl => $"http://127.0.0.1:{options.McpPort.ToString(System.Globalization.CultureInfo.InvariantCulture)}{NodeWire.McpBuddyRoute}";

    /// <summary>
    /// Whether sessions are pointed at the endpoint: a port to serve it on was given and could be bound, and nobody else has an account on this computer
    /// (<see cref="NodeOptions.Shared"/>), where it only answers the sessions that began with it.
    /// </summary>
    public bool Serving { get; internal set; }

    /// <summary>Whether the node answers on the endpoint: its port is bound, for the sessions pointed at it or, with <see cref="Serving"/> off, for those that began with it.</summary>
    public bool Answers { get; internal set; }

    /// <summary>The token of the session named <paramref name="name"/>: its name, a dot, and the HMAC of the name.</summary>
    public string TokenFor(string name) => $"{Convert.ToBase64String(Encoding.UTF8.GetBytes(name)).TrimEnd('=').Replace('+', '-').Replace('/', '_')}.{Mac(name)}";

    /// <summary>The session name a token was made for, or null when it is not one of this node's.</summary>
    public string? NameOf(string? token)
    {
        if (token is not { Length: > 0 } || token.Split('.') is not [var encoded, var mac])
        {
            return null;
        }
        string name;
        try
        {
            var base64 = encoded.Replace('-', '+').Replace('_', '/');
            name = Encoding.UTF8.GetString(Convert.FromBase64String(base64.PadRight(base64.Length + ((4 - (base64.Length % 4)) % 4), '=')));
        }
        catch (FormatException)
        {
            return null;
        }
        // A NUL never stands in a session's name, so no name can reach the text the person's token is signed over (PersonText).
        return name.Length > 0 && !name.Contains('\0') && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Mac(name)), Encoding.ASCII.GetBytes(mac)) ? name : null;
    }

    private string Mac(string name) => Mac(_secret.Value, name);

    private static string Mac(byte[] secret, string text) => Convert.ToHexStringLower(HMACSHA256.HashData(secret, Encoding.UTF8.GetBytes(text)));

    /// <summary>Drops the kept rows of every session name not in <paramref name="keep"/> (the disk sweep passes the names that have a row); returns how many went.</summary>
    internal int PruneStreams(IReadOnlySet<string> keep) => _store.Prune(keep);

    /// <summary>
    /// The person's token as <paramref name="dataFolder"/>'s secret signs it, for <c>pilot-node setup</c> (a process that is not the node); null when the node has
    /// kept no secret there yet, which only reads and never makes one, so setup cannot sign with a secret the node does not hold.
    /// </summary>
    public static string? PersonTokenIn(string dataFolder)
    {
        try
        {
            var path = Path.Combine(dataFolder, SecretFile);
            return File.Exists(path) && Convert.FromHexString(File.ReadAllText(path).Trim()) is { Length: >= 32 } secret ? PersonPrefix + Mac(secret, PersonText) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
        {
            return null;
        }
    }

    /// <summary>The text the person's token is signed over: it starts with a NUL, which <see cref="NameOf"/> refuses in a session's name.</summary>
    private const string PersonText = "\0person";

    /// <summary>The prefix of the person's token, which is not base64, so <see cref="NameOf"/> never reads it as a session's.</summary>
    private const string PersonPrefix = "~person.";

    /// <summary>
    /// The person's own token (PIL1385): what <c>pilot-node setup</c> writes into the user-level Claude Code entry. It maps to no session, so its
    /// calls are the person's, as a CLI command is. Signed under the node's secret, so it holds across restarts and updates.
    /// </summary>
    public string PersonToken => PersonPrefix + Mac(PersonText);

    /// <summary>Whether <paramref name="token"/> is the person's token.</summary>
    public bool IsPerson(string? token) =>
        token is { } given && given.StartsWith(PersonPrefix, StringComparison.Ordinal)
        && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Mac(PersonText)), Encoding.ASCII.GetBytes(given[PersonPrefix.Length..]));

    /// <summary>
    /// Answers one POST: 403 for a call that is not from this machine or comes from a browser, 401 without a valid token,
    /// 400 for a body that is not one message, else the server's answer (202 when there is none).
    /// </summary>
    public async Task<IResult> AnswerAsync(HttpContext context, CancellationToken cancellationToken)
    {
        if (Gate(context, out var name, out var person) is { } refused)
        {
            return refused;
        }
        string message;
        using (var reader = new StreamReader(context.Request.Body, Encoding.UTF8))
        {
            message = await reader.ReadToEndAsync(cancellationToken);
        }
        if (message.TrimStart().StartsWith('['))
        {
            // A batch: the protocol versions pilot speaks after 2025-03-26 have none, and the client sends one message a POST.
            return Refused(context, Results.BadRequest("one JSON-RPC message per request"));
        }
        string? caller = null;
        if (Callers is { CanLook: true } callers && CallOf(message) is { } call)
        {
            // What a call does goes out in a session's name, so in that of the one whose process sent it. The rest is the same for everybody.
            caller = await callers.SessionAtAsync(context, person ? null : name, cancellationToken) ?? (person ? McpCallers.Nobody : null);
            if (caller is null)
            {
                return NotItsSession(context, call, name);
            }
        }
        if (person)
        {
            return await AnswerPersonAsync(context, message, caller, cancellationToken);
        }
        name = caller ?? name;
        // Counted under the session's name (UseCommandCallers sees only the socket or the address), so the hourly line names who calls.
        context.RequestServices.GetService<CommandCallers>()?.CountLan($"mcp {name}");
        if (IsInitialize(message))
        {
            // The version the session spoke to, for the stream it opens next: after an update that differs, it is told the tool list changed.
            _store.SetVersion(name, Version);
        }
        var reply = await SessionFor(name).AnswerAsync(message, cancellationToken);
        return reply is null ? Results.StatusCode(StatusCodes.Status202Accepted) : Results.Text(reply, "application/json", Encoding.UTF8);
    }

    /// <summary>
    /// Answers one POST on the cat's route (PIL1385): the same gate as <see cref="AnswerAsync"/>, then only the session whose row is the watchtower's is
    /// served (found by its row's role, never by its name); any other valid token gets 403 and a log line. The five buddy tools are
    /// <see cref="BuddyMcpServer"/>'s, relayed to the running cat over its pipe; with no cat listening a call answers "no buddy on this desktop" at once.
    /// </summary>
    public async Task<IResult> AnswerBuddyAsync(HttpContext context, CancellationToken cancellationToken)
    {
        if (Gate(context, out var name, out var person) is { } refused)
        {
            return refused;
        }
        if (person)
        {
            logger.LogWarning("mcp: refused the buddy's tools to the person's token: they are the watchtower's");
            return Refused(context, Results.StatusCode(StatusCodes.Status403Forbidden));
        }
        var row = state.Sessions().Where(s => s.Name == name).OrderBy(s => s.Archived).ThenByDescending(s => s.StartedAt).FirstOrDefault();
        if (row is not { Role: SessionRole.Watchtower })
        {
            logger.LogWarning("mcp: refused the buddy's tools to session {Session}: its row is not the watchtower's", name);
            return Refused(context, Results.StatusCode(StatusCodes.Status403Forbidden));
        }
        string message;
        using (var reader = new StreamReader(context.Request.Body, Encoding.UTF8))
        {
            message = await reader.ReadToEndAsync(cancellationToken);
        }
        if (message.TrimStart().StartsWith('['))
        {
            return Refused(context, Results.BadRequest("one JSON-RPC message per request"));
        }
        if (Callers is { CanLook: true } callers && CallOf(message) is { } call && await callers.SessionAtAsync(context, name, cancellationToken) != name)
        {
            return NotItsSession(context, call, name);
        }
        context.RequestServices.GetService<CommandCallers>()?.CountLan($"mcp {name} buddy");
        var reply = await new BuddyMcpServer(_pipeLink).HandleAsync(message, cancellationToken);
        return reply is null ? Results.StatusCode(StatusCodes.Status202Accepted) : Results.Text(reply, "application/json", Encoding.UTF8);
    }

    /// <summary>The header Streamable HTTP names a connection by; issued to the person's connections only (a session's token keeps none).</summary>
    public const string SessionIdHeader = "Mcp-Session-Id";

    /// <summary>Most person connections kept; the oldest goes first, and a client that still holds its id is taken again as a new one.</summary>
    private const int MaxConnections = 256;

    /// <summary>The folder a person's call runs in before the client names a root: the person's home folder. Tests set another.</summary>
    internal string Home { get; set; } = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) is { Length: > 0 } home ? home : options.DataFolder;

    /// <summary>Whether a root the client named is a folder on this machine; tests hand a fake.</summary>
    internal Func<string, bool> FolderExists { get; set; } = Directory.Exists;

    private readonly ConcurrentDictionary<string, PersonConnection> _connections = new();

    private string Socket => options.SocketPath;

    private ILogger Log => logger;

    /// <summary>The number of person connections held now.</summary>
    internal int ConnectionCount => _connections.Count;

    /// <summary>The person's connection a call belongs to (<see cref="SessionIdHeader"/>); an id the node does not know (it restarted) is that connection again, with no roots known.</summary>
    internal PersonConnection ConnectionFor(HttpContext context)
    {
        var given = context.Request.Headers[SessionIdHeader].ToString();
        var id = given.Length is > 0 and <= 100 && given.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ? given : "-";
        // Its initialize went to the node that restarted, so whether it declared roots is not known: the stream it opens asks again, and a client with
        // none answers an error, which leaves the home folder. The folder it had before the restart comes back that way, not by a file kept per id.
        return Connect(id, roots: true, why: "an id this node did not issue (it restarted?)");
    }

    /// <summary>
    /// The connection held for <paramref name="id"/>, made if there is none. Only the caller whose connection is the one stored evicts the oldest
    /// (at <see cref="MaxConnections"/>) and writes the log line, so two first calls racing on one id drop one connection and log once (R1.7):
    /// a <see cref="ConcurrentDictionary{TKey,TValue}"/> factory may run more than once for a key, so nothing with a side effect runs in one.
    /// </summary>
    internal PersonConnection Connect(string id, bool roots, string why)
    {
        if (_connections.TryGetValue(id, out var known))
        {
            return known;
        }
        var made = new PersonConnection(this, id, roots, Time.GetUtcNow());
        var stored = _connections.GetOrAdd(id, made);
        if (!ReferenceEquals(stored, made))
        {
            return stored;
        }
        if (_connections.Count > MaxConnections && _connections.Values.Where(c => c.Id != id).OrderBy(c => c.Created).FirstOrDefault() is { } oldest)
        {
            _connections.TryRemove(oldest.Id, out _);
        }
        logger.LogInformation("mcp: person connection {Id} ({Why}) runs from the home folder {Folder} {Until}", id, why, Home,
            roots ? "until its roots/list answer names a folder" : "(it declared no roots)");
        return made;
    }

    /// <param name="caller">Whom a call is from, by its process; null for what is no call, and where the system does not say.</param>
    private async Task<IResult> AnswerPersonAsync(HttpContext context, string message, string? caller, CancellationToken cancellationToken)
    {
        context.RequestServices.GetService<CommandCallers>()?.CountLan("mcp person");
        PersonConnection connection;
        if (IsInitialize(message))
        {
            // Each initialize is its own connection with its own id; the client sends the id back on every call after it.
            connection = Connect(Guid.NewGuid().ToString("N"), RootsDeclared(message), "initialized");
            connection.Version = Version;
        }
        else
        {
            connection = ConnectionFor(context);
        }
        context.Response.Headers[SessionIdHeader] = connection.Id;
        if (RootsAnswer(message) is { } answered)
        {
            connection.TakeRoots(answered.Id, answered.Uris);
            return Results.StatusCode(StatusCodes.Status202Accepted);
        }
        var reply = await connection.Session.AnswerAsync(message, cancellationToken, caller);
        return reply is null ? Results.StatusCode(StatusCodes.Status202Accepted) : Results.Text(reply, "application/json", Encoding.UTF8);
    }

    /// <summary>Whether an initialize declares the roots capability.</summary>
    private static bool RootsDeclared(string message)
    {
        try
        {
            using var doc = JsonDocument.Parse(message);
            return doc.RootElement.TryGetProperty("params", out var p) && p.TryGetProperty("capabilities", out var c) && c.TryGetProperty("roots", out var r) && r.ValueKind == JsonValueKind.Object;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>The id and root URIs of a JSON-RPC response (no method, a result or an error); null for anything else. An error reply has no URIs.</summary>
    private static (string Id, IReadOnlyList<string> Uris)? RootsAnswer(string message)
    {
        try
        {
            using var doc = JsonDocument.Parse(message);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.TryGetProperty("method", out _) || !root.TryGetProperty("id", out var id)
                || !(root.TryGetProperty("result", out var result) || root.TryGetProperty("error", out _)))
            {
                return null;
            }
            List<string> uris = [];
            if (root.TryGetProperty("result", out result) && result.ValueKind == JsonValueKind.Object && result.TryGetProperty("roots", out var roots) && roots.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in roots.EnumerateArray())
                {
                    if (entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty("uri", out var uri) && uri.ValueKind == JsonValueKind.String && uri.GetString() is { } text)
                    {
                        uris.Add(text);
                    }
                }
            }
            return (id.ToString(), uris);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// One connection of the person's (PIL1385): its own server and so its own folder, subscriptions and stream. The folder is the home folder
    /// until the client's roots/list answer names a root that is a folder here.
    /// </summary>
    internal sealed class PersonConnection
    {
        private readonly McpHttp _host;
        private string? _pending;
        private int _asked;
        private bool _answered;

        internal PersonConnection(McpHttp host, string id, bool roots, DateTimeOffset created)
        {
            _host = host;
            Id = id;
            Roots = roots;
            Created = created;
            Session = new McpEndpointSession(host.Home, host.Socket, sessionId: null);
        }

        public string Id { get; }

        public bool Roots { get; }

        public DateTimeOffset Created { get; }

        public McpEndpointSession Session { get; }

        /// <summary>The node version this connection last spoke to; null for one taken again after a restart.</summary>
        public string? Version { get; set; }

        /// <summary>Asks the client for its roots on the stream that just opened, unless it has answered or declared none.</summary>
        internal async Task AskRootsAsync(TextWriter stream)
        {
            if (!Roots || _answered)
            {
                return;
            }
            var id = $"pilot-roots-{Interlocked.Increment(ref _asked).ToString(System.Globalization.CultureInfo.InvariantCulture)}";
            _pending = id;
            await stream.WriteLineAsync($$"""{"jsonrpc":"2.0","id":"{{id}}","method":"roots/list"}""");
        }

        /// <summary>Takes the answer to the roots request: the first file:// root that is a folder on this machine becomes the calls' folder, else the home folder stays.</summary>
        internal void TakeRoots(string id, IReadOnlyList<string> uris)
        {
            if (id != _pending)
            {
                return;
            }
            _pending = null;
            _answered = true;
            foreach (var text in uris)
            {
                if (Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.IsFile && uri.Host is "" or "localhost" && _host.FolderExists(uri.LocalPath))
                {
                    Session.Cwd = uri.LocalPath;
                    _host.Log.LogInformation("mcp: person connection {Id} runs from its first root {Folder}", Id, uri.LocalPath);
                    return;
                }
            }
            _host.Log.LogInformation("mcp: person connection {Id} runs from the home folder {Folder}: its roots named no folder here", Id, _host.Home);
        }
    }

    /// <summary>The id of a message that calls a tool, as it stands there; null for any other message.</summary>
    private static string? CallOf(string message)
    {
        try
        {
            using var doc = JsonDocument.Parse(message);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("method", out var method) && method.ValueEquals("tools/call")
                ? doc.RootElement.TryGetProperty("id", out var id) ? id.GetRawText() : "null" : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // The refusal of a call in the name of a session whose process did not send it, as a tool's own error and not the protocol's: the model reads it.
    private IResult NotItsSession(HttpContext context, string id, string name)
    {
        logger.LogWarning("mcp: refused a call in the name of {Session}: the process that sent it is not known as that session's", name);
        Refused(context, Results.Empty);
        var text = JsonEncodedText.Encode($"refused: this call came in the name of {name}, from a process that pilot does not know as that session's. A session that has just started is known within seconds: call again then");
        return Results.Text($$$"""{"jsonrpc":"2.0","id":{{{id}}},"result":{"content":[{"type":"text","text":"{{{text}}}"}],"isError":true}}""", "application/json", Encoding.UTF8);
    }

    private static bool IsInitialize(string message)
    {
        try
        {
            using var doc = JsonDocument.Parse(message);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("method", out var method) && method.ValueEquals("initialize");
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>The gate a POST and a GET share: null when the call may go on, else the refusal: 403 off this machine or from a browser, 401 without a valid token. The person's token passes with <paramref name="person"/> set and the name empty.</summary>
    private IResult? Gate(HttpContext context, out string name, out bool person)
    {
        name = "";
        person = false;
        if (context.Connection.RemoteIpAddress is not { } remote || !IPAddress.IsLoopback(remote) || context.Request.Headers.Origin.Count > 0)
        {
            return Refused(context, Results.StatusCode(StatusCodes.Status403Forbidden));
        }
        var authorization = context.Request.Headers.Authorization.ToString();
        var token = authorization.StartsWith("Bearer ", StringComparison.Ordinal) ? authorization["Bearer ".Length..].Trim() : null;
        if (IsPerson(token))
        {
            person = true;
            return null;
        }
        if ((token is null ? null : NameOf(token)) is not { } given)
        {
            // Said, so a session whose config carries a token from another secret (a data folder wiped) is seen losing its tools.
            logger.LogWarning("mcp: refused a call without a valid session token ({Reason})", authorization.Length == 0 ? "no token" : "a token not signed here");
            return Refused(context, Results.StatusCode(StatusCodes.Status401Unauthorized));
        }
        name = given;
        return null;
    }

    /// <summary>
    /// Answers a GET: the session's server-sent-events stream. The same gate as a POST (403, 401), 405 for a client that does not accept
    /// <c>text/event-stream</c>. The response stays open for the session's endpoint server until the client goes or the node stops
    /// (<paramref name="cancellationToken"/>); a stream opened on a node of another version than the session last spoke to starts with
    /// <c>notifications/tools/list_changed</c>. A second GET for the same session replaces the first: only the newest gets the notices.
    /// </summary>
    public async Task<IResult> StreamAsync(HttpContext context, CancellationToken cancellationToken)
    {
        if (Gate(context, out var name, out var person) is { } refused)
        {
            return refused;
        }
        if (!context.Request.Headers.Accept.Any(a => a?.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase) == true))
        {
            return Refused(context, Results.StatusCode(StatusCodes.Status405MethodNotAllowed));
        }
        if (person)
        {
            context.RequestServices.GetService<CommandCallers>()?.CountLan("mcp person");
            var connection = ConnectionFor(context);
            var stale = connection.Version != Version;
            connection.Version = Version;
            context.Response.ContentType = "text/event-stream";
            context.Response.Headers.CacheControl = "no-cache";
            context.Response.Headers[SessionIdHeader] = connection.Id;
            await connection.Session.StreamAsync(context.Response.Body, Time, KeepAlive, stale, cancellationToken, connection.AskRootsAsync);
            return Results.Empty;
        }
        context.RequestServices.GetService<CommandCallers>()?.CountLan($"mcp {name}");
        var session = SessionFor(name);
        var changed = _store.Version(name) != Version;
        _store.SetVersion(name, Version);
        context.Response.ContentType = "text/event-stream";
        context.Response.Headers.CacheControl = "no-cache";
        await session.StreamAsync(context.Response.Body, Time, KeepAlive, changed, cancellationToken);
        return Results.Empty;
    }

    /// <summary>A call refused before it was counted under a session: counted as one label, so a local process looping on a bad token shows in the hourly line, not only in node.log.</summary>
    private static IResult Refused(HttpContext context, IResult answer)
    {
        context.RequestServices.GetService<CommandCallers>()?.CountLan("mcp refused");
        return answer;
    }

    /// <summary>
    /// Drops the servers of sessions whose row ended, failed or is gone (called as the tracker sees a row end or go, and at each
    /// <see cref="SessionFor"/>). The subscription store keeps a name's subscriptions while a row of the name lives, so a resumed
    /// session gets them back; a name with no row left is forgotten. A call from a session after its server went makes a new one.
    /// </summary>
    public void Sweep()
    {
        var live = state.Sessions().Where(s => s.State is not (SessionState.Ended or SessionState.Failed)).ToList();
        var all = state.Sessions();
        foreach (var key in _sessions.Keys)
        {
            var running = live.Any(s => s.Name == key.Name && s.SessionId == key.Id);
            if (!running && (key.Id is not null || live.Any(s => s.Name == key.Name)))
            {
                _sessions.TryRemove(key, out _);
                if (!all.Any(s => s.Name == key.Name))
                {
                    _store.Forget(key.Name);
                }
            }
        }
    }

    /// <summary>How many servers are held now (a test reads it).</summary>
    internal int ServerCount => _sessions.Count;

    /// <summary>Whether a server is held for the session id (a test reads it).</summary>
    internal bool HoldsServerOf(string sessionId) => _sessions.Keys.Any(k => k.Id == sessionId);

    /// <summary>
    /// The server for the session named <paramref name="name"/>, in its folder and as its id, as the node knows them now. The name is the calling
    /// process's row's for a tool call where the system says whose it is (so a rename keeps the session's own row), else the token's (after a rename
    /// that name has no row). While two sessions share a name, the newest row of the name answers; a name with no row runs from the data folder with
    /// no session id, without a plane.
    /// </summary>
    internal McpEndpointSession SessionFor(string name)
    {
        var session = state.Sessions().Where(s => s.Name == name).OrderBy(s => s.Archived).ThenByDescending(s => s.StartedAt).FirstOrDefault();
        // A session that is gone leaves no server behind: its row ended, failed or was removed, or another now answers to its name.
        Sweep();
        // A PR's fixer or reviewer works in its review's worktree (pilot #1933), whatever its row's Cwd reads: Claude Code records the main checkout for a
        // 'claude --bg -w' start, and a second fixer round under the same name asks before its own row exists. The worktree wins over the row, and a
        // server made earlier with another folder is moved to it, not kept.
        var kept = PrReviewRow.WorktreeOfSession(state.PrReviews(), name) is { Length: > 0 } worktree && Directory.Exists(worktree) ? worktree : null;
        var cwd = kept ?? (session?.Cwd is { Length: > 0 } folder ? folder : options.DataFolder);
        var server = _sessions.GetOrAdd((name, session?.SessionId), key => new McpEndpointSession(cwd, options.SocketPath, key.Id, _store.Subscriptions(name), uris => _store.SetSubscriptions(name, uris), NoticePause, NoticeTicked));
        if (!string.Equals(server.Cwd, cwd, StringComparison.Ordinal) && kept is not null)
        {
            server.Cwd = cwd;
        }
        return server;
    }

    /// <summary>
    /// Whether <paramref name="port"/> can be bound on loopback now: the node checks before it asks Kestrel, which would fail
    /// the whole host over a port another program holds. The sessions then stay on stdio, and the log says why.
    /// </summary>
    public static bool CanBind(int port, ILogger? logger)
    {
        if (TryBind(port, out var reason))
        {
            return true;
        }
        logger?.LogWarning("{Message}", TakenMessage(port, reason));
        return false;
    }

    /// <summary>Whether <paramref name="port"/> can be bound on loopback now; when not, <paramref name="reason"/> says why.</summary>
    public static bool TryBind(int port, out string? reason)
    {
        try
        {
            using var probe = new TcpListener(IPAddress.Loopback, port);
            probe.Start();
            probe.Stop();
            reason = null;
            return true;
        }
        catch (SocketException ex)
        {
            reason = ex.Message;
            return false;
        }
    }

    /// <summary>The log line for a port that could not be bound.</summary>
    public static string TakenMessage(int port, string? reason) =>
        $"mcp: loopback port {port} is taken ({reason}): the node serves no MCP endpoint, and its sessions use pilot mcp over stdio";

    private static byte[] LoadSecret(string dataFolder)
    {
        var path = Path.Combine(dataFolder, SecretFile);
        try
        {
            if (File.Exists(path) && Convert.FromHexString(File.ReadAllText(path).Trim()) is { Length: >= 32 } kept)
            {
                return kept;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
        {
        }
        var made = RandomNumberGenerator.GetBytes(32);
        try
        {
            Directory.CreateDirectory(dataFolder);
            OwnerOnlyFile.WriteAllText(path, Convert.ToHexString(made));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Kept in memory only: the tokens of this run hold until the node restarts.
        }
        return made;
    }
}
