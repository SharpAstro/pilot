using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Pilot.Buddy;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Node.Lib.Hosting;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The node's own MCP endpoint (#1385): a session's token names it and nothing else does, a call from off this machine, from
/// a browser or without a token is refused, and an answered call is the same server <c>pilot mcp</c> runs over stdio. In
/// memory: no socket, no process; the calls tried (<c>initialize</c>, <c>tools/list</c>) never reach a node.
/// </summary>
public sealed class McpHttpTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("pilot-mcp-http-");
    private readonly NodeState _state = new(new InMemoryJournal(), TimeProvider.System);
    private readonly McpHttp _http;

    public McpHttpTests()
    {
        _http = new McpHttp(new NodeOptions(Path.Combine(_folder.FullName, "node.sock"), _folder.FullName, McpPort: NodeWire.DefaultMcpPort), _state, NullLogger<McpHttp>.Instance);
    }

    public void Dispose() => _folder.Delete(recursive: true);

    [Fact]
    public void ATokenNamesItsSessionAndATamperedOneNamesNone()
    {
        var token = _http.TokenFor("se1-pil1385-endpoint");

        _http.NameOf(token).ShouldBe("se1-pil1385-endpoint");
        // Another session's name with this session's MAC, a MAC cut short, and junk: none passes.
        var mac = token.Split('.')[1];
        _http.NameOf(_http.TokenFor("se1-watchtower").Split('.')[0] + "." + mac).ShouldBeNull();
        _http.NameOf(token[..^1]).ShouldBeNull();
        _http.NameOf("not-a-token").ShouldBeNull();
        _http.NameOf(null).ShouldBeNull();
    }

    [Fact]
    public void TheSecretIsKeptSoATokenHoldsAcrossARestart()
    {
        var token = _http.TokenFor("se1-watchtower");
        var restarted = new McpHttp(new NodeOptions(Path.Combine(_folder.FullName, "node.sock"), _folder.FullName, McpPort: NodeWire.DefaultMcpPort), _state, NullLogger<McpHttp>.Instance);

        restarted.NameOf(token).ShouldBe("se1-watchtower");
        File.Exists(Path.Combine(_folder.FullName, McpHttp.SecretFile)).ShouldBeTrue();
    }

    [Fact]
    public async Task ACallWithoutAValidTokenIsUnauthorizedAndOneFromABrowserOrTheLanIsForbidden()
    {
        (await StatusAsync(Request(Initialize, token: null))).ShouldBe(StatusCodes.Status401Unauthorized);
        (await StatusAsync(Request(Initialize, token: "se1-x.00"))).ShouldBe(StatusCodes.Status401Unauthorized);
        (await StatusAsync(Request(Initialize, token: _http.TokenFor("se1-x"), origin: "http://evil.example"))).ShouldBe(StatusCodes.Status403Forbidden);
        (await StatusAsync(Request(Initialize, token: _http.TokenFor("se1-x"), remote: IPAddress.Parse("192.168.1.20")))).ShouldBe(StatusCodes.Status403Forbidden);
    }

    [Fact]
    public async Task AnAuthorizedCallIsAnsweredByPilotsOwnServerAndANotificationGetsNoBody()
    {
        _state.PutSession(new SessionRow
        {
            Id = "ab000000", SessionId = "ab000000-0000-4000-8000-000000000000", Name = "se1-pil1385-endpoint", Kind = SessionKind.Background, Cwd = _folder.FullName,
            Role = SessionRole.Worker, Flight = "PIL1385", State = SessionState.Working, StartedAt = DateTimeOffset.UnixEpoch,
            ContextTokens = 1_000, ContextWindow = 200_000, SpendWeighted = 0,
        });
        var token = _http.TokenFor("se1-pil1385-endpoint");

        var (status, body) = await AnswerAsync(Request(Initialize, token));
        status.ShouldBe(StatusCodes.Status200OK);
        using (var reply = JsonDocument.Parse(body))
        {
            reply.RootElement.GetProperty("result").GetProperty("serverInfo").GetProperty("name").GetString().ShouldBe("pilot");
        }

        (await StatusAsync(Request("""{"jsonrpc":"2.0","method":"notifications/initialized"}""", token))).ShouldBe(StatusCodes.Status202Accepted);

        (status, body) = await AnswerAsync(Request("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""", token));
        status.ShouldBe(StatusCodes.Status200OK);
        using (var tools = JsonDocument.Parse(body))
        {
            tools.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("name").GetString()).ShouldContain("flight_create");
        }
    }

    private sealed class FakeBuddyLink(BuddyAnswer? answer = null) : IBuddyLink
    {
        public List<BuddyCall> Calls { get; } = [];

        public Task<BuddyAnswer> CallAsync(BuddyCall call, CancellationToken cancellationToken)
        {
            Calls.Add(call);
            return Task.FromResult(answer ?? new BuddyAnswer(true, "the cat is up and said it"));
        }
    }

    private McpHttp BuddyHttp(IBuddyLink link) =>
        new(new NodeOptions(Path.Combine(_folder.FullName, "node.sock"), _folder.FullName, McpPort: NodeWire.DefaultMcpPort), _state, NullLogger<McpHttp>.Instance) { BuddyLink = link };

    private void PutRow(string id, string name, SessionRole role) => _state.PutSession(new SessionRow
    {
        Id = id, SessionId = id + "-0000-4000-8000-000000000000", Name = name, Kind = SessionKind.Background, Cwd = _folder.FullName,
        Role = role, State = SessionState.Working, StartedAt = DateTimeOffset.UnixEpoch, ContextTokens = 1_000, ContextWindow = 200_000, SpendWeighted = 0,
    });

    private static async Task<(int Status, string Body)> BuddyAnswerAsync(McpHttp http, DefaultHttpContext context)
    {
        var result = await http.AnswerBuddyAsync(context, TestContext.Current.CancellationToken);
        await result.ExecuteAsync(context);
        context.Response.Body.Position = 0;
        return (context.Response.StatusCode, new StreamReader(context.Response.Body).ReadToEnd());
    }

    [Fact]
    public async Task TheWatchtowersTokenListsTheFiveBuddyToolsAndACallReachesTheLinkWithItsArguments()
    {
        PutRow("aa000000", "se1-watchtower", SessionRole.Watchtower);
        var link = new FakeBuddyLink();
        var http = BuddyHttp(link);
        var token = http.TokenFor("se1-watchtower");

        var (status, body) = await BuddyAnswerAsync(http, Request("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""", token));
        status.ShouldBe(StatusCodes.Status200OK);
        using (var tools = JsonDocument.Parse(body))
        {
            tools.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("name").GetString())
                .ShouldBe(["buddy_say", "buddy_point", "buddy_state", "buddy_sleep", "buddy_memory"]);
        }

        (status, body) = await BuddyAnswerAsync(http, Request("""{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"buddy_say","arguments":{"text":"CI is red","urgency":"urgent"}}}""", token));
        status.ShouldBe(StatusCodes.Status200OK);
        link.Calls.ShouldBe([new BuddyCall(BuddyCall.Say, "CI is red", "urgent", null)]);
        using var reply = JsonDocument.Parse(body);
        reply.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString().ShouldBe("the cat is up and said it");
    }

    [Fact]
    public async Task AWorkersValidTokenIsRefusedOnTheBuddyRouteAndTheLinkIsNeverCalled()
    {
        PutRow("bb000000", "se1-pil1385-endpoint", SessionRole.Worker);
        PutRow("aa000000", "se1-watchtower", SessionRole.Watchtower);
        var link = new FakeBuddyLink();
        var http = BuddyHttp(link);

        (await BuddyAnswerAsync(http, Request("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""", http.TokenFor("se1-pil1385-endpoint")))).Status.ShouldBe(StatusCodes.Status403Forbidden);
        // A name with no row at all is no watchtower either, and the gate's own refusals apply as on /mcp.
        (await BuddyAnswerAsync(http, Request("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""", http.TokenFor("se1-ghost")))).Status.ShouldBe(StatusCodes.Status403Forbidden);
        (await BuddyAnswerAsync(http, Request("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""", token: null))).Status.ShouldBe(StatusCodes.Status401Unauthorized);
        (await BuddyAnswerAsync(http, Request("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""", http.TokenFor("se1-watchtower"), origin: "http://evil.example"))).Status.ShouldBe(StatusCodes.Status403Forbidden);
        (await BuddyAnswerAsync(http, Request("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""", http.TokenFor("se1-watchtower"), remote: IPAddress.Parse("192.168.1.20")))).Status.ShouldBe(StatusCodes.Status403Forbidden);
        link.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task WithNoCatListeningACallAnswersNoBuddyOnThisDesktopAtOnce()
    {
        PutRow("aa000000", "se1-watchtower", SessionRole.Watchtower);
        var http = BuddyHttp(new FakeBuddyLink(BuddyAnswer.NoBuddy));

        var (status, body) = await BuddyAnswerAsync(http, Request("""{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"buddy_state","arguments":{}}}""", http.TokenFor("se1-watchtower")));

        status.ShouldBe(StatusCodes.Status200OK);
        using var reply = JsonDocument.Parse(body);
        reply.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString().ShouldBe("no buddy on this desktop");
    }

    [Fact]
    public void TheGateOpensTheBuddyRouteOnTheMcpPortFromLoopbackOnly()
    {
        var port = NodeWire.DefaultMcpPort;
        NodeApp.Classify(NodeWire.McpBuddyRoute, "POST", port, IPAddress.Loopback, port).ShouldBe(NodeRouteAccess.Open);
        NodeApp.Classify(NodeWire.McpBuddyRoute, "POST", port, IPAddress.Parse("192.168.1.20"), port).ShouldBe(NodeRouteAccess.ThisMachineOnly);
        NodeApp.Classify(NodeWire.McpBuddyRoute, "POST", 47731, IPAddress.Loopback, port).ShouldBe(NodeRouteAccess.ThisMachineOnly);
    }

    [Fact]
    public async Task ABatchIsRefused()
    {
        (await StatusAsync(Request("[" + Initialize + "]", _http.TokenFor("se1-x")))).ShouldBe(StatusCodes.Status400BadRequest);
    }

    [Fact]
    public void AnHttpConfigNamesTheEndpointAndTheTokenInAFileOfTheSessionsOwn()
    {
        var entry = new McpHttpEntry(_http.Url, "se1-pil1385-endpoint", _http.TokenFor("se1-pil1385-endpoint"));

        var path = SessionMcpConfig.Ensure(_folder.FullName, "pilot.exe", null, _folder.FullName, http: entry);

        path.ShouldStartWith(Path.Combine(_folder.FullName, SessionMcpConfig.SessionsFolder));
        Path.GetFileName(path).ShouldStartWith("se1-pil1385-endpoint-");
        using var config = JsonDocument.Parse(File.ReadAllText(path));
        var pilot = config.RootElement.GetProperty("mcpServers").GetProperty(SessionMcpConfig.ServerName);
        pilot.GetProperty("type").GetString().ShouldBe("http");
        pilot.GetProperty("url").GetString().ShouldBe($"http://127.0.0.1:{NodeWire.DefaultMcpPort}/mcp");
        pilot.GetProperty("headers").GetProperty("Authorization").GetString().ShouldBe($"Bearer {entry.Token}");
        pilot.TryGetProperty("command", out _).ShouldBeFalse();
    }

    [Fact]
    public void TheTransportSettingTakesStdioOrHttpAndNothingElse()
    {
        NodeSettings.Keys.ShouldContain(NodeSettings.McpTransportKey);
        NodeSettings.McpTransports.ShouldBe(["http", "stdio"]);
        NodeSettings.With(new NodeSettings(), NodeSettings.McpTransportKey, ["http"]).Settings.ShouldNotBeNull().McpTransport.ShouldBe("http");
        var (settings, error) = NodeSettings.With(new NodeSettings(), NodeSettings.McpTransportKey, ["carrier-pigeon"]);
        settings.ShouldBeNull();
        error.ShouldNotBeNull().ShouldContain("mcp-transport takes");
    }

    [Fact]
    public void TheGateOpensMcpOnItsLoopbackPortAndNothingElseThereAndRefusesItOffThatPort()
    {
        const int port = NodeWire.DefaultMcpPort;
        NodeApp.Classify(NodeWire.McpRoute, "POST", port, IPAddress.Loopback, port).ShouldBe(NodeRouteAccess.Open);
        // Every other route on that port is this machine's only, which a TCP request never is.
        foreach (var path in new[] { NodeWire.NodeRoute, NodeWire.SessionsRoute, NodeWire.EventsRoute, NodeWire.GrantsRoute, NodeWire.CommandsRoute })
        {
            NodeApp.Classify(path, "GET", port, IPAddress.Loopback, port).ShouldBe(NodeRouteAccess.ThisMachineOnly, path);
            NodeApp.Classify(path, "POST", port, IPAddress.Loopback, port).ShouldBe(NodeRouteAccess.ThisMachineOnly, path);
        }
        // /mcp from off this machine, and /mcp on another port or with no MCP port at all.
        NodeApp.Classify(NodeWire.McpRoute, "POST", port, IPAddress.Parse("192.168.1.20"), port).ShouldBe(NodeRouteAccess.ThisMachineOnly);
        NodeApp.Classify(NodeWire.McpRoute, "POST", 47731, IPAddress.Loopback, port).ShouldBe(NodeRouteAccess.ThisMachineOnly);
        NodeApp.Classify(NodeWire.McpRoute, "POST", port, IPAddress.Loopback, 0).ShouldBe(NodeRouteAccess.ThisMachineOnly);
        // The LAN port keeps its own rules.
        NodeApp.Classify(NodeWire.NodeRoute, "GET", 47731, IPAddress.Parse("192.168.1.20"), port).ShouldBe(NodeRouteAccess.Open);
        NodeApp.Classify(NodeWire.SessionsRoute, "GET", 47731, IPAddress.Parse("192.168.1.20"), port).ShouldBe(NodeRouteAccess.Command);
    }

    [Fact]
    public void ALocalOnlyNodeTakesNoMcpPort()
    {
        var confined = NodeCommandLine.Confined(new NodeOptions("s", "d", Lan: true, McpPort: NodeWire.DefaultMcpPort));

        confined.McpPort.ShouldBe(0);
        confined.Lan.ShouldBeFalse();
        confined.LocalOnly.ShouldBeTrue();
    }

    [Fact]
    public void WorkersGetTheHttpConfigOnlyWhenTheEndpointServesAndTheSettingSaysHttp()
    {
        _http.Serving = true;
        ClaudeWorkerLauncher.HttpFor(_http, "http", "w").ShouldNotBeNull().Session.ShouldBe("w");
        ClaudeWorkerLauncher.HttpFor(_http, "stdio", "w").ShouldBeNull();
        // The setting unset reads http (RoleModels.McpTransport), so a null here is a launcher with no setting: stdio.
        ClaudeWorkerLauncher.HttpFor(_http, null, "w").ShouldBeNull();
        _http.Serving = false;
        ClaudeWorkerLauncher.HttpFor(_http, "http", "w").ShouldBeNull();
        ClaudeWorkerLauncher.HttpFor(null, "http", "w").ShouldBeNull();
    }

    [Fact]
    public async Task AToolsCallIsServedOverHttp()
    {
        var token = _http.TokenFor("se1-x");
        var (status, body) = await AnswerAsync(Request(Initialize, token));
        status.ShouldBe(StatusCodes.Status200OK);
        // The node's socket is not there: the call is made, as the CLI makes it, and its refusal comes back as a tool result.
        (status, body) = await AnswerAsync(Request("""{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"status","arguments":{}}}""", token));
        status.ShouldBe(StatusCodes.Status200OK);
        using var called = JsonDocument.Parse(body);
        called.RootElement.GetProperty("result").GetProperty("isError").GetBoolean().ShouldBeTrue();
        // The refusal names the socket the endpoint was given, which an unknown failure would not.
        called.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString().ShouldNotBeNull().ShouldContain("node.sock");
    }

    [Fact]
    public async Task ToolsListAndResourceTemplatesListOverHttpNameTheSameItemsAsTheStdioServerOfTheSameFolder()
    {
        var token = _http.TokenFor("se1-same");
        var stdio = new Pilot.Commands.McpServer(_folder.FullName, node: null, socket: Path.Combine(_folder.FullName, "node.sock"));

        foreach (var (method, listKey, nameKey) in new[] { ("tools/list", "tools", "name"), ("resources/templates/list", "resourceTemplates", "uriTemplate") })
        {
            var line = $$$"""{"jsonrpc":"2.0","id":9,"method":"{{{method}}}","params":{}}""";
            var (status, body) = await AnswerAsync(Request(line, token));
            status.ShouldBe(StatusCodes.Status200OK);
            var viaStdio = await stdio.AnswerAsync(line, TestContext.Current.CancellationToken);

            Names(body, listKey, nameKey).ShouldNotBeEmpty(method);
            Names(body, listKey, nameKey).ShouldBe(Names(viaStdio.ShouldNotBeNull(), listKey, nameKey), method);
        }
    }

    private static string[] Names(string reply, string listKey, string nameKey)
    {
        using var doc = JsonDocument.Parse(reply);
        return [.. doc.RootElement.GetProperty("result").GetProperty(listKey).EnumerateArray().Select(i => i.GetProperty(nameKey).GetString() ?? "").Order(StringComparer.Ordinal)];
    }

    [Fact]
    public async Task ARefusedCallIsCountedAsMcpRefusedAndAnAnsweredOneUnderTheSession()
    {
        var callers = new CommandCallers(new FakeProcessTable(), TimeProvider.System);
        DefaultHttpContext With(DefaultHttpContext context)
        {
            context.RequestServices = new ServiceCollection().AddLogging().AddSingleton(callers).BuildServiceProvider();
            return context;
        }

        await AnswerAsync(With(Request(Initialize, "not-a-token")));
        await AnswerAsync(With(Request(Initialize, _http.TokenFor("se1-x"), origin: "https://evil.example")));
        await AnswerAsync(With(Request(Initialize, _http.TokenFor("se1-x"))));

        var rows = callers.Rows().ToDictionary(r => r.Name, r => r.Count);
        rows["mcp refused"].ShouldBe(2);
        rows["mcp se1-x"].ShouldBe(1);
    }

    [Fact]
    public async Task AGetWithoutAValidTokenIs401AndOneThatDoesNotAcceptAnEventStreamIs405()
    {
        (await GetStatusAsync(Get(token: null))).ShouldBe(StatusCodes.Status401Unauthorized);
        (await GetStatusAsync(Get(token: "se1-x.00"))).ShouldBe(StatusCodes.Status401Unauthorized);
        (await GetStatusAsync(Get(_http.TokenFor("se1-x"), origin: "http://evil.example"))).ShouldBe(StatusCodes.Status403Forbidden);
        (await GetStatusAsync(Get(_http.TokenFor("se1-x"), accept: "application/json"))).ShouldBe(StatusCodes.Status405MethodNotAllowed);
        (await GetStatusAsync(Get(_http.TokenFor("se1-x"), accept: null))).ShouldBe(StatusCodes.Status405MethodNotAllowed);
    }

    [Fact]
    public async Task AGetCountsLikeAPostAndAnswersAnEventStreamHeldOpenUntilTheClientGoes()
    {
        var callers = new CommandCallers(new FakeProcessTable(), TimeProvider.System);
        var time = new TimerTime(DateTimeOffset.UnixEpoch);
        var http = new McpHttp(new NodeOptions(Path.Combine(_folder.FullName, "node.sock"), _folder.FullName, McpPort: NodeWire.DefaultMcpPort), _state, NullLogger<McpHttp>.Instance) { Time = time };
        // A session that has initialized: its stream starts with no tools/list_changed, as the node has not changed.
        await PostAsync(http, Initialize, http.TokenFor("se1-x"));
        using var open = new Open(http, "se1-x", callers);

        (await open.NextAsync()).ShouldBe(": open\n\n");
        open.Context.Response.ContentType.ShouldBe("text/event-stream");
        open.Done.IsCompleted.ShouldBeFalse();
        callers.Rows().ToDictionary(r => r.Name, r => r.Count)["mcp se1-x"].ShouldBe(1);

        // The keep-alive rides the timer, not a loop: nothing goes out until the clock passes it.
        await time.WhenWaiting(1);
        time.Advance(McpHttp.KeepAlive);
        (await open.NextAsync()).ShouldBe(": keep-alive\n\n");

        await open.CloseAsync();
    }

    [Fact]
    public async Task ASecondGetForTheSameSessionReplacesTheFirstAndOnlyTheNewestIsHeldOpen()
    {
        await AnswerAsync(Request(Initialize, _http.TokenFor("se1-x")));
        using var first = new Open(_http, "se1-x");
        await first.NextAsync();
        using var second = new Open(_http, "se1-x");
        await second.NextAsync();

        // The first ended when the second took over; the second is still held.
        await first.Done.WaitAsync(TimeSpan.FromSeconds(25), TestContext.Current.CancellationToken);
        second.Done.IsCompleted.ShouldBeFalse();
        await second.CloseAsync();
    }

    [Fact]
    public async Task InitializeOverHttpAdvertisesSubscribeAndListChangedAndAPostCarriesNoSessionId()
    {
        var token = _http.TokenFor("se1-x");
        var context = Request(Initialize, token);
        var (_, body) = await AnswerAsync(context);

        using var reply = JsonDocument.Parse(body);
        var capabilities = reply.RootElement.GetProperty("result").GetProperty("capabilities");
        capabilities.GetProperty("resources").GetProperty("subscribe").GetBoolean().ShouldBeTrue();
        capabilities.GetProperty("resources").GetProperty("listChanged").GetBoolean().ShouldBeTrue();
        capabilities.GetProperty("tools").GetProperty("listChanged").GetBoolean().ShouldBeTrue();
        context.Response.Headers.ContainsKey("Mcp-Session-Id").ShouldBeFalse();
    }

    [Fact]
    public async Task AStreamReopenedAfterAVersionChangeGetsToolsListChangedOnce()
    {
        _http.Version = "1.0.0";
        await AnswerAsync(Request(Initialize, _http.TokenFor("se1-x")));
        await using (var same = new Open(_http, "se1-x"))
        {
            (await same.NextAsync()).ShouldBe(": open\n\n");
            await same.CloseAsync();
        }

        // The node updated: the session's next stream starts by saying its tool list is the new node's.
        _http.Version = "2.0.0";
        await using (var updated = new Open(_http, "se1-x"))
        {
            (await updated.NextAsync()).ShouldBe($"data: {Pilot.Commands.McpEndpointSession.ToolsListChanged}\n\n");
            (await updated.NextAsync()).ShouldBe(": open\n\n");
            await updated.CloseAsync();
        }
        await using (var again = new Open(_http, "se1-x"))
        {
            (await again.NextAsync()).ShouldBe(": open\n\n");
            await again.CloseAsync();
        }
    }

    [Fact]
    public async Task ASubscribeMadeOverPostGivesTheSessionsStreamItsNoticesAndNoOtherSessionsAndOutlivesANodeRestart()
    {
        await using var node = await NodeHarness.StartAsync(TestContext.Current.CancellationToken);
        var release = new SemaphoreSlim(0);
        var ticks = System.Threading.Channels.Channel.CreateUnbounded<bool>();
        McpHttp Serve() => new(node.Options, node.State, NullLogger<McpHttp>.Instance) { NoticePause = ct => release.WaitAsync(ct), NoticeTicked = () => ticks.Writer.TryWrite(true) };
        async Task Tick()
        {
            release.Release();
            await ticks.Reader.ReadAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(TimeSpan.FromSeconds(25), TestContext.Current.CancellationToken);
        }
        async Task Pilot(params string[] args)
        {
            var said = new StringWriter();
            (await Pilot_RunAsync(node, args, said)).ShouldBe(0, said.ToString());
        }
        await Pilot("design", "new", "--", "A fleet screen");
        await Pilot("design", "draft", "DSN-1");

        var http = Serve();
        var token = http.TokenFor("se1-a");
        var (_, subscribed) = await PostAsync(http, """{"jsonrpc":"2.0","id":4,"method":"resources/subscribe","params":{"uri":"pilot://designs/DSN-1/chat"}}""", token);
        JsonDocument.Parse(subscribed).RootElement.TryGetProperty("result", out _).ShouldBeTrue(subscribed);

        // The notice goes to the session that subscribed and to no other one that has a stream open.
        await PostAsync(http, Initialize, token);
        await PostAsync(http, Initialize, http.TokenFor("se1-b"));
        using var a = new Open(http, "se1-a");
        using var b = new Open(http, "se1-b");
        await a.NextAsync();
        await b.NextAsync();
        // The first round after a stream opens only sets what later changes are compared with; the one after the change tells it.
        await Tick();
        await Pilot("design", "say", "DSN-1", "--", "wider please");
        await Tick();
        JsonDocument.Parse(DataOf(await a.NextAsync())).RootElement.GetProperty("params").GetProperty("uri").GetString().ShouldBe("pilot://designs/DSN-1/chat");
        b.Pending.ShouldBe(0);
        await a.CloseAsync();
        await b.CloseAsync();

        // A node restart: a new McpHttp on the same data folder has the subscription again when the session's stream opens.
        var restarted = Serve();
        using var again = new Open(restarted, "se1-a");
        await again.NextAsync();
        // The first round after the restart is what later changes are compared with; the one after it tells the change.
        await Tick();
        await Pilot("design", "say", "DSN-1", "--", "and taller");
        await Tick();
        JsonDocument.Parse(DataOf(await again.NextAsync())).RootElement.GetProperty("params").GetProperty("uri").GetString().ShouldBe("pilot://designs/DSN-1/chat");
        await again.CloseAsync();
        File.Exists(Path.Combine(node.Options.DataFolder, McpStreamStore.FileName)).ShouldBeTrue();
    }

    [Fact]
    public async Task ANoticeWithNoStreamOpenIsDropped()
    {
        await using var node = await NodeHarness.StartAsync(TestContext.Current.CancellationToken);
        var said = new StringWriter();
        (await Pilot_RunAsync(node, ["design", "new", "--", "A fleet screen"], said)).ShouldBe(0, said.ToString());
        var ticked = 0;
        var http = new McpHttp(node.Options, node.State, NullLogger<McpHttp>.Instance) { NoticePause = ct => Task.Delay(Timeout.InfiniteTimeSpan, ct), NoticeTicked = () => Interlocked.Increment(ref ticked) };
        await PostAsync(http, """{"jsonrpc":"2.0","id":4,"method":"resources/subscribe","params":{"uri":"pilot://designs"}}""", http.TokenFor("se1-a"));

        // Subscribed, no stream: no loop runs, so nothing reads or sends.
        ticked.ShouldBe(0);
        http.SessionFor("se1-a").Server.StreamOpen.ShouldBeFalse();
    }

    [Fact]
    public async Task AStreamThatEndsAfterTheNextAttachedLeavesTheNextOnesNoticesRunning()
    {
        // Each notice loop's wait hands over its token, so the test sees which loop runs and whether it was stopped; no clock, no node.
        var loops = System.Threading.Channels.Channel.CreateUnbounded<CancellationToken>();
        var session = new Pilot.Commands.McpEndpointSession(Path.GetTempPath(), socket: null, sessionId: null, kept: ["pilot://designs"],
            pause: ct => { loops.Writer.TryWrite(ct); return Task.Delay(Timeout.InfiniteTimeSpan, ct); });
        async Task<CancellationToken> NextLoop() => await loops.Reader.ReadAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(TimeSpan.FromSeconds(25), TestContext.Current.CancellationToken);
        var server = session.Server;
        var a = new StringWriter();
        var b = new StringWriter();

        await server.AttachStreamAsync(a, TestContext.Current.CancellationToken);
        var loopA = await NextLoop();
        // A reconnect attaches stream B before A's detach runs (R1.6): B's attach ends A's loop and starts B's.
        await server.AttachStreamAsync(b, TestContext.Current.CancellationToken);
        loopA.IsCancellationRequested.ShouldBeTrue();
        var loopB = await NextLoop();

        // A's detach now finds B attached and leaves it alone: B's loop runs on and B stays the stream notices go to.
        await server.DetachStreamAsync(a);
        loopB.IsCancellationRequested.ShouldBeFalse();
        server.StreamOpen.ShouldBeTrue();

        // B's own detach does stop it.
        await server.DetachStreamAsync(b);
        loopB.IsCancellationRequested.ShouldBeTrue();
        server.StreamOpen.ShouldBeFalse();
    }

    private static async Task<int> Pilot_RunAsync(NodeHarness node, string[] args, StringWriter said) =>
        await Pilot.Commands.PilotCommand.RunAsync(["--node-socket", node.SocketPath, .. args], node.Folder, said, said, TestContext.Current.CancellationToken);

    private static string DataOf(string evt) => evt.StartsWith("data: ", StringComparison.Ordinal) ? evt["data: ".Length..].TrimEnd('\n') : throw new InvalidOperationException($"not a data event: {evt}");

    private static async Task<(int Status, string Body)> PostAsync(McpHttp http, string body, string token)
    {
        var context = Request(body, token);
        await (await http.AnswerAsync(context, TestContext.Current.CancellationToken)).ExecuteAsync(context);
        context.Response.Body.Position = 0;
        return (context.Response.StatusCode, await new StreamReader(context.Response.Body).ReadToEndAsync(TestContext.Current.CancellationToken));
    }

    private static DefaultHttpContext Get(string? token, string? origin = null, string? accept = "text/event-stream")
    {
        var context = Request("", token, origin);
        context.Request.Method = HttpMethods.Get;
        if (accept is not null)
        {
            context.Request.Headers.Accept = accept;
        }
        return context;
    }

    private async Task<int> GetStatusAsync(DefaultHttpContext context)
    {
        var result = await _http.StreamAsync(context, TestContext.Current.CancellationToken);
        await result.ExecuteAsync(context);
        return context.Response.StatusCode;
    }

    /// <summary>A GET held open on a stream of events a test reads one write at a time, with no socket.</summary>
    private sealed class Open : IAsyncDisposable, IDisposable
    {
        private readonly CancellationTokenSource _goes = new();
        private readonly Events _body = new();

        public Open(McpHttp http, string name, CommandCallers? callers = null)
        {
            Context = Get(http.TokenFor(name));
            Context.Response.Body = _body;
            if (callers is not null)
            {
                Context.RequestServices = new ServiceCollection().AddLogging().AddSingleton(callers).BuildServiceProvider();
            }
            Done = Task.Run(() => http.StreamAsync(Context, _goes.Token));
        }

        public DefaultHttpContext Context { get; }

        public Task Done { get; }

        public int Pending => _body.Pending;

        public async Task<string> NextAsync() => await _body.NextAsync();

        public async Task CloseAsync()
        {
            await _goes.CancelAsync();
            await Done.WaitAsync(TimeSpan.FromSeconds(25), TestContext.Current.CancellationToken);
        }

        public void Dispose() => _goes.Cancel();

        public async ValueTask DisposeAsync() => await CloseAsync();
    }

    private sealed class Events : Stream
    {
        private readonly System.Threading.Channels.Channel<string> _writes = System.Threading.Channels.Channel.CreateUnbounded<string>();

        public int Pending => _writes.Reader.Count;

        public async Task<string> NextAsync() => await _writes.Reader.ReadAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(TimeSpan.FromSeconds(25), TestContext.Current.CancellationToken);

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

    [Fact]
    public async Task TheCallsOfASessionAreMadeInItsFolderAndAsItsIdAndANameWithNoRowGetsTheDataFolderAndNoId()
    {
        _state.PutSession(Row("ab000000", "se1-has-row", "/work/plane"));
        var seen = new List<(string Cwd, string? Id)>();
        foreach (var name in new[] { "se1-has-row", "se1-no-row" })
        {
            _http.SessionFor(name).Invoker = (_, cwd, _, _, _, _, _, _, _, id, _, _, _, _, _, _, _) => { seen.Add((cwd, id)); return Task.FromResult(0); };
            var (_, body) = await AnswerAsync(Request("""{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"status","arguments":{}}}""", _http.TokenFor(name)));
            body.ShouldContain("result");
        }

        seen.ShouldBe([("/work/plane", "ab000000-0000-4000-8000-000000000000"), (_folder.FullName, "")]);
        _http.SessionFor("se1-has-row").Cwd.ShouldBe("/work/plane");
        _http.SessionFor("se1-has-row").SessionId.ShouldBe("ab000000-0000-4000-8000-000000000000");
    }

    private void Review(string? fixer, string? fixWorktree, string reviewer, string worktree) => _state.PutPrReview(new PrReviewRow
    {
        Repo = "o/r", Number = 1, Url = "https://github.com/o/r/pull/1", Base = "main", Head = "abcdef0", ClonePath = Path.Combine(_folder.FullName, "clone"), Worktree = worktree,
        Reviewer = reviewer, Fixer = fixer, FixWorktree = fixWorktree, State = PrReviewState.Reviewed, StartedAt = DateTimeOffset.UnixEpoch,
    });

    private string Made(string name)
    {
        var path = Path.Combine(_folder.FullName, name);
        Directory.CreateDirectory(path);
        return path;
    }

    // Pilot #1933: round 1 of a fixer got its worktree and round 2 the main checkout. The row of a 'claude --bg -w' start reads the main checkout as its Cwd,
    // and SessionFor took the row's Cwd once into a server cached by name and session id, so whichever row answered first set the folder for good.
    [Fact]
    public void AFixerWhoseRowReadsTheMainCheckoutAndAReviewerRunTheirCallsInTheirWorktrees()
    {
        var clone = Made("clone");
        var fixWorktree = Made("fix-wt");
        var reviewWorktree = Made("review-wt");
        _state.PutSession(Row("ab000000", "se1-fix-o-r-1", clone));
        _state.PutSession(Row("cd000000", "se1-review-o-r-1", clone));
        Review("se1-fix-o-r-1", fixWorktree, "se1-review-o-r-1", reviewWorktree);

        _http.SessionFor("se1-fix-o-r-1").Cwd.ShouldBe(fixWorktree);
        _http.SessionFor("se1-review-o-r-1").Cwd.ShouldBe(reviewWorktree);
    }

    // The Done-when names the folder a call is made in: what the Invoker receives, not only what the server reads.
    [Fact]
    public async Task AFixersToolCallReachesTheInvokerWithItsWorktreeAsTheFolder()
    {
        var clone = Made("clone");
        var fixWorktree = Made("fix-wt");
        _state.PutSession(Row("ab000000", "se1-fix-o-r-1", clone));
        Review("se1-fix-o-r-1", fixWorktree, "se1-review-o-r-1", Made("review-wt"));
        var seen = new List<string>();
        _http.SessionFor("se1-fix-o-r-1").Invoker = (_, cwd, _, _, _, _, _, _, _, _, _, _, _, _, _, _, _) => { seen.Add(cwd); return Task.FromResult(0); };

        var (_, body) = await AnswerAsync(Request("""{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"status","arguments":{}}}""", _http.TokenFor("se1-fix-o-r-1")));

        body.ShouldContain("result");
        seen.ShouldBe([fixWorktree]);
    }

    [Fact]
    public void ASecondFixerRoundUnderTheSameNameGetsTheKeptWorktreeEvenBeforeItsOwnRowExists()
    {
        var clone = Made("clone");
        var fixWorktree = Made("fix-wt");
        _state.PutSession(Row("ab000000", "se1-fix-o-r-1", clone));
        Review("se1-fix-o-r-1", fixWorktree, "se1-review-o-r-1", Made("review-wt"));
        _http.SessionFor("se1-fix-o-r-1").Cwd.ShouldBe(fixWorktree);

        // Round 2: the old row is gone and the new one is not there yet.
        _state.RemoveSession("ab000000");
        _http.SessionFor("se1-fix-o-r-1").Cwd.ShouldBe(fixWorktree);
        // Then its own row arrives, again with the main checkout as its Cwd.
        _state.PutSession(Row("ef000000", "se1-fix-o-r-1", clone));
        var second = _http.SessionFor("se1-fix-o-r-1");
        second.Cwd.ShouldBe(fixWorktree);
        second.SessionId.ShouldBe("ef000000-0000-4000-8000-000000000000");
    }

    [Fact]
    public void AServerMadeWithTheWrongFolderIsMovedToTheWorktreeNotKept()
    {
        var clone = Made("clone");
        var fixWorktree = Made("fix-wt");
        _state.PutSession(Row("ab000000", "se1-fix-o-r-1", clone));
        var server = _http.SessionFor("se1-fix-o-r-1");
        server.Cwd.ShouldBe(clone);

        Review("se1-fix-o-r-1", fixWorktree, "se1-review-o-r-1", Made("review-wt"));

        _http.SessionFor("se1-fix-o-r-1").ShouldBeSameAs(server);
        server.Cwd.ShouldBe(fixWorktree);
    }

    [Fact]
    public void ASessionOfNoPrKeepsItsRowsFolderEvenWhenAReviewNamesOthers()
    {
        Review("se1-fix-o-r-1", Made("fix-wt"), "se1-review-o-r-1", Made("review-wt"));
        _state.PutSession(Row("ab000000", "se1-other", "/work/other"));

        _http.SessionFor("se1-other").Cwd.ShouldBe("/work/other");
        _http.SessionFor("se1-nobody").Cwd.ShouldBe(_folder.FullName);
    }

    [Fact]
    public void ASessionWhoseRowWasRemovedLeavesNoServerAndTheOthersKeepTheirs()
    {
        _state.PutSession(Row("ab000000", "se1-a", "/work/a"));
        _state.PutSession(Row("cd000000", "se1-b", "/work/b"));
        var a = _http.SessionFor("se1-a");
        var b = _http.SessionFor("se1-b");

        _state.RemoveSession("ab000000");

        _http.SessionFor("se1-b").ShouldBeSameAs(b);
        // A new server is made for the name now: the old one was dropped, and with no row it has the data folder.
        var again = _http.SessionFor("se1-a");
        again.ShouldNotBeSameAs(a);
        again.Cwd.ShouldBe(_folder.FullName);
    }

    [Fact]
    public void TheSecretAndASessionConfigAreOwnerOnlyOnUnix()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }
        var token = _http.TokenFor("se1-x");
        var config = SessionMcpConfig.Ensure(_folder.FullName, "pilot", null, _folder.FullName, http: new McpHttpEntry(_http.Url, "se1-x", token));

        File.GetUnixFileMode(Path.Combine(_folder.FullName, McpHttp.SecretFile)).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.GetUnixFileMode(config).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    private static SessionRow Row(string id, string name, string cwd) => new()
    {
        Id = id, SessionId = id + "-0000-4000-8000-000000000000", Name = name, Kind = SessionKind.Background, Cwd = cwd,
        Role = SessionRole.AdHoc, ContextTokens = 0, ContextWindow = 200_000, State = SessionState.Idle, SpendWeighted = 0, StartedAt = DateTimeOffset.UnixEpoch,
    };

    private const string Initialize = """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"claude-code","version":"test"}}}""";

    private static DefaultHttpContext Request(string body, string? token, string? origin = null, IPAddress? remote = null)
    {
        var context = new DefaultHttpContext { RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider() };
        context.Connection.RemoteIpAddress = remote ?? IPAddress.Loopback;
        context.Request.Method = HttpMethods.Post;
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        if (token is not null)
        {
            context.Request.Headers.Authorization = $"Bearer {token}";
        }
        if (origin is not null)
        {
            context.Request.Headers.Origin = origin;
        }
        context.Response.Body = new MemoryStream();
        return context;
    }

    private async Task<int> StatusAsync(DefaultHttpContext context) => (await AnswerAsync(context)).Status;

    private async Task<(int Status, string Body)> AnswerAsync(DefaultHttpContext context)
    {
        var result = await _http.AnswerAsync(context, TestContext.Current.CancellationToken);
        await result.ExecuteAsync(context);
        context.Response.Body.Position = 0;
        return (context.Response.StatusCode, await new StreamReader(context.Response.Body).ReadToEndAsync(TestContext.Current.CancellationToken));
    }
}
