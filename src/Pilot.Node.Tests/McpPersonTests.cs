using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The person's own token on the node's MCP endpoint (PIL1385): it maps to no session, no session name can mint it, each initialize gets
/// its own Mcp-Session-Id, the calls run in the first root the client names (else the home folder), and an id the node does not know
/// is taken as that connection again. In memory: no socket, no process, no wait on a clock.
/// </summary>
public sealed class McpPersonTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("pilot-mcp-person-");
    private readonly string _home;
    private readonly Lines _log = new();
    private readonly NodeState _state = new(new InMemoryJournal(), TimeProvider.System);
    private readonly McpHttp _http;

    public McpPersonTests()
    {
        _home = Directory.CreateDirectory(Path.Combine(_folder.FullName, "home")).FullName;
        _http = new McpHttp(new NodeOptions(Path.Combine(_folder.FullName, "node.sock"), _folder.FullName, McpPort: NodeWire.DefaultMcpPort), _state, _log) { Home = _home };
    }

    public void Dispose() => _folder.Delete(recursive: true);

    private sealed class Lines : ILogger<McpHttp>
    {
        public List<string> Written { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => Written.Add(formatter(state, exception));
    }

    /// <summary>A clock a second later at each read, so connections made one after the other have distinct, ordered creation times.</summary>
    private sealed class SteppingClock : TimeProvider
    {
        private long _ticks = new DateTimeOffset(2026, 12, 18, 0, 0, 0, TimeSpan.Zero).UtcTicks;

        public override DateTimeOffset GetUtcNow() => new(Interlocked.Add(ref _ticks, TimeSpan.TicksPerSecond), TimeSpan.Zero);
    }

    [Fact]
    public void AConnectionMadeForAnIdAlreadyHeldEvictsNothingAndANewOneAtTheLimitEvictsOnlyTheOldestAndLogsOnce()
    {
        var log = new Lines();
        var http = new McpHttp(new NodeOptions(Path.Combine(_folder.FullName, "node.sock"), _folder.FullName, McpPort: NodeWire.DefaultMcpPort), _state, log) { Home = _home, Time = new SteppingClock() };
        var held = Enumerable.Range(0, 256).Select(i => http.Connect($"c{i}", roots: false, why: "test")).ToList();
        http.ConnectionCount.ShouldBe(256);
        log.Written.Clear();

        // The same unknown id twice (two first calls after a restart): one connection, one eviction, one log line (R1.7).
        var first = http.Connect("restarted", roots: true, why: "an id this node did not issue (it restarted?)");
        var second = http.Connect("restarted", roots: true, why: "an id this node did not issue (it restarted?)");

        second.ShouldBeSameAs(first);
        http.ConnectionCount.ShouldBe(256);
        // Only the oldest went: every other connection is still the one held, and taking it again logs nothing.
        foreach (var kept in held.Skip(1))
        {
            http.Connect(kept.Id, roots: false, why: "test").ShouldBeSameAs(kept);
        }
        http.ConnectionCount.ShouldBe(256);
        log.Written.Count(l => l.Contains("person connection restarted", StringComparison.Ordinal)).ShouldBe(1);
        log.Written.Count(l => l.Contains("person connection", StringComparison.Ordinal)).ShouldBe(1);
    }

    private const string CallStatus ="""{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"status","arguments":{}}}""";

    private static string InitializeWith(string capabilities) =>
        "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-06-18\",\"capabilities\":" + capabilities
        + ",\"clientInfo\":{\"name\":\"claude-code\",\"version\":\"test\"}}}";

    private static DefaultHttpContext Post(string body, string token, string? connection = null)
    {
        var context = new DefaultHttpContext { RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider() };
        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        context.Request.Method = HttpMethods.Post;
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        context.Request.Headers.Authorization = $"Bearer {token}";
        if (connection is not null)
        {
            context.Request.Headers[McpHttp.SessionIdHeader] = connection;
        }
        context.Response.Body = new MemoryStream();
        return context;
    }

    private async Task<(int Status, string Body, string? Id)> SendAsync(string body, string token, string? connection = null)
    {
        var context = Post(body, token, connection);
        await (await _http.AnswerAsync(context, Ct)).ExecuteAsync(context);
        context.Response.Body.Position = 0;
        var id = context.Response.Headers[McpHttp.SessionIdHeader].ToString();
        return (context.Response.StatusCode, await new StreamReader(context.Response.Body).ReadToEndAsync(Ct), id.Length == 0 ? null : id);
    }

    /// <summary>The folder and the session id a call to the status tool is made with, by a stand-in for the command.</summary>
    private async Task<(string Cwd, string? Id)> CallAsync(string token, string connection)
    {
        (string, string?) seen = default;
        var context = Post(CallStatus, token, connection);
        _http.ConnectionFor(context).Session.Invoker = (_, cwd, _, _, _, _, _, _, _, id, _, _, _, _, _, _, _) => { seen = (cwd, id); return Task.FromResult(0); };
        await (await _http.AnswerAsync(context, Ct)).ExecuteAsync(context);
        context.Response.StatusCode.ShouldBe(StatusCodes.Status200OK);
        return seen;
    }

    [Fact]
    public async Task ThePersonTokenIsAcceptedAndRunsAsNoSessionInTheHomeFolder()
    {
        var (status, body, id) = await SendAsync(InitializeWith("{}"), _http.PersonToken);

        status.ShouldBe(StatusCodes.Status200OK);
        using (var reply = JsonDocument.Parse(body))
        {
            reply.RootElement.GetProperty("result").GetProperty("serverInfo").GetProperty("name").GetString().ShouldBe("pilot");
        }
        var connection = id.ShouldNotBeNull();
        var (cwd, sessionId) = await CallAsync(_http.PersonToken, connection);
        cwd.ShouldBe(_home);
        sessionId.ShouldBe("");
        _http.NameOf(_http.PersonToken).ShouldBeNull();
        _http.IsPerson(_http.PersonToken).ShouldBeTrue();
        _http.IsPerson(null).ShouldBeFalse();
        _http.IsPerson("~person.00").ShouldBeFalse();
    }

    [Fact]
    public async Task NoSessionNameWhateverARenameMakesItCanMintThePersonToken()
    {
        var mac = _http.PersonToken.Split('.')[1];
        foreach (var name in new[] { "person", "~person", "\0person", "\0person\0", "se1-watchtower", "", "person.", "se1-pil1385-endpoint (renamed)" })
        {
            // A session's token for the name is not the person's, and the person's MAC under the name's own token shape names no session.
            _http.IsPerson(_http.TokenFor(name)).ShouldBeFalse(name);
            var forged = Convert.ToBase64String(Encoding.UTF8.GetBytes(name)).TrimEnd('=').Replace('+', '-').Replace('/', '_') + "." + mac;
            _http.NameOf(forged).ShouldBeNull(name);
            _http.IsPerson(forged).ShouldBeFalse(name);
        }
        // A session's token never gets a connection id, as phase 1 chose.
        var (_, _, id) = await SendAsync(InitializeWith("{}"), _http.TokenFor("se1-x"));
        id.ShouldBeNull();
    }

    [Fact]
    public async Task TwoConnectionsGetDistinctIdsAndEachItsOwnFolderFromItsRootsAnswer()
    {
        var a = Directory.CreateDirectory(Path.Combine(_folder.FullName, "repo-a")).FullName;
        var b = Directory.CreateDirectory(Path.Combine(_folder.FullName, "repo-b")).FullName;
        var roots = """{"roots":{"listChanged":true}}""";
        var idA = (await SendAsync(InitializeWith(roots), _http.PersonToken)).Id.ShouldNotBeNull();
        var idB = (await SendAsync(InitializeWith(roots), _http.PersonToken)).Id.ShouldNotBeNull();
        idA.ShouldNotBe(idB);
        _http.ConnectionCount.ShouldBe(2);

        // Before its client answers roots/list a call runs from the home folder.
        (await CallAsync(_http.PersonToken, idA)).Cwd.ShouldBe(_home);

        using var streamA = new Open(_http, idA);
        using var streamB = new Open(_http, idB);
        (await streamA.NextAsync()).ShouldBe(": open\n\n");
        (await streamB.NextAsync()).ShouldBe(": open\n\n");
        var askA = JsonDocument.Parse(DataOf(await streamA.NextAsync())).RootElement;
        var askB = JsonDocument.Parse(DataOf(await streamB.NextAsync())).RootElement;
        askA.GetProperty("method").GetString().ShouldBe("roots/list");
        askB.GetProperty("method").GetString().ShouldBe("roots/list");

        (await SendAsync(RootsReply(askA, new Uri(a).AbsoluteUri), _http.PersonToken, idA)).Status.ShouldBe(StatusCodes.Status202Accepted);
        (await SendAsync(RootsReply(askB, new Uri(b).AbsoluteUri), _http.PersonToken, idB)).Status.ShouldBe(StatusCodes.Status202Accepted);

        (await CallAsync(_http.PersonToken, idA)).Cwd.ShouldBe(new Uri(a).LocalPath);
        (await CallAsync(_http.PersonToken, idB)).Cwd.ShouldBe(new Uri(b).LocalPath);
        await streamA.CloseAsync();
        await streamB.CloseAsync();
    }

    [Fact]
    public async Task TheFirstRootThatIsAFolderHereIsTheOneAndNoneLeavesTheHomeFolder()
    {
        var real = Directory.CreateDirectory(Path.Combine(_folder.FullName, "real")).FullName;
        var roots = """{"roots":{}}""";
        var first = (await SendAsync(InitializeWith(roots), _http.PersonToken)).Id.ShouldNotBeNull();
        using (var stream = new Open(_http, first))
        {
            await stream.NextAsync();
            var ask = JsonDocument.Parse(DataOf(await stream.NextAsync())).RootElement;
            // A web URL, a file on another host and a missing folder are skipped; a reply to some other request is ignored.
            await SendAsync(RootsReply(ask, "https://example.test/x", "file://elsewhere/share", new Uri(Path.Combine(_folder.FullName, "missing")).AbsoluteUri, new Uri(real).AbsoluteUri), _http.PersonToken, first);
            (await CallAsync(_http.PersonToken, first)).Cwd.ShouldBe(new Uri(real).LocalPath);
            await stream.CloseAsync();
        }

        var second = (await SendAsync(InitializeWith(roots), _http.PersonToken)).Id.ShouldNotBeNull();
        using (var stream = new Open(_http, second))
        {
            await stream.NextAsync();
            var ask = JsonDocument.Parse(DataOf(await stream.NextAsync())).RootElement;
            await SendAsync("""{"jsonrpc":"2.0","id":"someone-else","result":{"roots":[]}}""", _http.PersonToken, second);
            await SendAsync(RootsReply(ask, "https://example.test/x"), _http.PersonToken, second);
            (await CallAsync(_http.PersonToken, second)).Cwd.ShouldBe(_home);
            await stream.CloseAsync();
        }
    }

    [Fact]
    public async Task ACallWithAnIdTheNodeDoesNotKnowIsServedAsThatConnectionAgain()
    {
        var (status, body, id) = await SendAsync(CallStatus, _http.PersonToken, "issued-before-the-restart");

        status.ShouldBe(StatusCodes.Status200OK);
        body.ShouldContain("result");
        id.ShouldBe("issued-before-the-restart");
        (await CallAsync(_http.PersonToken, "issued-before-the-restart")).Cwd.ShouldBe(_home);
        // A call with no id at all, or one that is not an id, is served too.
        (await SendAsync("""{"jsonrpc":"2.0","id":4,"method":"tools/list"}""", _http.PersonToken)).Status.ShouldBe(StatusCodes.Status200OK);
        (await SendAsync("""{"jsonrpc":"2.0","id":4,"method":"tools/list"}""", _http.PersonToken, "bad id; drop")).Status.ShouldBe(StatusCodes.Status200OK);
        // And its stream opens telling the client its tool list may be another node's.
        using var stream = new Open(_http, "issued-before-the-restart");
        DataOf(await stream.NextAsync()).ShouldBe(McpEndpointSessionNotice);
        await stream.CloseAsync();
    }

    [Fact]
    public async Task AConnectionTakenAgainAfterARestartGetsItsFolderBackFromTheRootsItIsAskedForAgain()
    {
        var repo = Directory.CreateDirectory(Path.Combine(_folder.FullName, "repo-after-restart")).FullName;
        const string Id = "issued-before-the-restart";
        (await CallAsync(_http.PersonToken, Id)).Cwd.ShouldBe(_home);

        using var stream = new Open(_http, Id);
        JsonElement? ask = null;
        for (var read = 0; read < 4 && ask is null; read++)
        {
            var evt = await stream.NextAsync();
            if (evt.StartsWith("data: ", StringComparison.Ordinal) && JsonDocument.Parse(DataOf(evt)).RootElement is { } message
                && message.TryGetProperty("method", out var method) && method.GetString() == "roots/list")
            {
                ask = message.Clone();
            }
        }
        ask.ShouldNotBeNull("the stream of a connection taken again asks roots/list");
        await SendAsync(RootsReply(ask.Value, new Uri(repo).AbsoluteUri), _http.PersonToken, Id);

        (await CallAsync(_http.PersonToken, Id)).Cwd.ShouldBe(new Uri(repo).LocalPath);
        await stream.CloseAsync();
    }

    [Fact]
    public async Task NoLineTheEndpointLogsHoldsAToken()
    {
        var roots = """{"roots":{}}""";
        var id = (await SendAsync(InitializeWith(roots), _http.PersonToken)).Id.ShouldNotBeNull();
        using (var stream = new Open(_http, id))
        {
            await stream.NextAsync();
            var ask = JsonDocument.Parse(DataOf(await stream.NextAsync())).RootElement;
            await SendAsync(RootsReply(ask, new Uri(_home).AbsoluteUri), _http.PersonToken, id);
            await stream.CloseAsync();
        }
        await SendAsync(CallStatus, _http.PersonToken, "unknown");
        await SendAsync(CallStatus, "~person.00", "unknown");

        _log.Written.ShouldNotBeEmpty();
        _log.Written.ShouldAllBe(line => !line.Contains(_http.PersonToken.Split('.')[1], StringComparison.Ordinal));
    }

    private static string McpEndpointSessionNotice => Pilot.Commands.McpEndpointSession.ToolsListChanged;

    private static string RootsReply(JsonElement ask, params string[] uris) =>
        JsonSerializer.Serialize(new { jsonrpc = "2.0", id = ask.GetProperty("id").GetString(), result = new { roots = uris.Select(u => new { uri = u }) } });

    private static string DataOf(string evt) => evt.StartsWith("data: ", StringComparison.Ordinal) ? evt["data: ".Length..].TrimEnd('\n') : throw new InvalidOperationException($"not a data event: {evt}");

    /// <summary>A GET held open on a person's connection, read one write at a time, with no socket.</summary>
    private sealed class Open : IDisposable
    {
        private readonly CancellationTokenSource _goes = new();
        private readonly Events _body = new();

        public Open(McpHttp http, string connection)
        {
            var context = new DefaultHttpContext { RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider() };
            context.Connection.RemoteIpAddress = IPAddress.Loopback;
            context.Request.Method = HttpMethods.Get;
            context.Request.Headers.Authorization = $"Bearer {http.PersonToken}";
            context.Request.Headers.Accept = "text/event-stream";
            context.Request.Headers[McpHttp.SessionIdHeader] = connection;
            context.Response.Body = _body;
            Done = Task.Run(() => http.StreamAsync(context, _goes.Token));
        }

        private Task Done { get; }

        public async Task<string> NextAsync() => await _body.NextAsync();

        public async Task CloseAsync()
        {
            await _goes.CancelAsync();
            await Done.WaitAsync(TimeSpan.FromSeconds(25), Ct);
        }

        public void Dispose() => _goes.Cancel();
    }

    private sealed class Events : Stream
    {
        private readonly Channel<string> _writes = Channel.CreateUnbounded<string>();

        public async Task<string> NextAsync() => await _writes.Reader.ReadAsync(Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(25), Ct);

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            _writes.Writer.TryWrite(Encoding.UTF8.GetString(buffer.Span));
            return ValueTask.CompletedTask;
        }

        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override void Write(byte[] buffer, int offset, int count) => _writes.Writer.TryWrite(Encoding.UTF8.GetString(buffer, offset, count));
        public override void Flush() { }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
