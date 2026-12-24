using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Node.Lib.Hosting;
using Pilot.Commands;
using Pilot.Contracts;
using Pilot.Node.Designs;
using Pilot.Node.Flights;
using Pilot.Node.Sessions;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// Claude Code's HTTP hooks on the node's loopback hooks port (#1811): the token gates the port and the socket needs none, a
/// report is applied and answered at once, and a permission or a held Stop gets the body the socket path gives. In memory: a
/// <see cref="DefaultHttpContext"/>, no port bound and no process started.
/// </summary>
public sealed class HookPortTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const int Port = NodeWire.DefaultHooksPort;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "p2hp-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly NodeState _state = new(new InMemoryJournal(), TimeProvider.System);
    private readonly SeededRepos _repos;
    private readonly TempProfile _profile = new();
    private readonly HookBook _book = new();
    private readonly HookHttp _http;
    private readonly NodeOptions _options;

    public HookPortTests()
    {
        _repos = new SeededRepos(_root);
        _repos.Seed("tianwen", "https://github.com/SharpAstro/tianwen.git", withOrigin: true);
        _repos.Run(Repo, "worktree", "add", "-q", "-b", "flight/tia7", Plane);
        _state.PutFlight(new FlightRow
        {
            Code = "TIA7", Repo = "tianwen", RepoPath = Repo, Issue = 7, Branch = "flight/tia7", Worktree = Plane,
            Base = "origin/main", State = FlightState.Flying, CreatedAt = DateTimeOffset.UnixEpoch,
        });
        _state.PutLeg(new LegRow { Flight = "TIA7", Name = "parser", Order = 1, Goal = "parse", DoneWhen = "it parses", State = LegState.Flying });
        var data = Path.Combine(_root, "data");
        _options = new NodeOptions(Path.Combine(_root, "node.sock"), data, HooksPort: Port);
        var tracker = new SessionTracker(_state, new FakeClaudeAgents(), _profile.Options(), () => false, TimeProvider.System, NullLogger<SessionTracker>.Instance);
        _http = new HookHttp(_options, _book, new StopGate(_state, _repos.Planes(), TimeProvider.System), new PermissionGate(_state),
            new DesignerGuard(_state, new DesignStore(Path.Combine(data, "designs"))), tracker, TimeProvider.System, NullLogger<HookHttp>.Instance);
    }

    private string Repo => Path.Combine(_root, "tianwen");

    private string Plane => Path.Combine(Repo, ".claude", "worktrees", "TIA7");

    private string Token => HookHttp.ReadOrCreateToken(_options.DataFolder);

    public void Dispose()
    {
        _profile.Dispose();
        _repos.Dispose();
    }

    private static string Hook(string name, string cwd, string extra = "") =>
        $$"""{"session_id":"{{AgentRows.SessionA}}","hook_event_name":"{{name}}","cwd":{{JsonSerializer.Serialize(cwd)}}{{extra}}}""";

    private static DefaultHttpContext Request(string body, string? token, int localPort = Port, IPAddress? remote = null, string? origin = null, CommandCallers? callers = null)
    {
        var services = new ServiceCollection().AddLogging();
        if (callers is not null)
        {
            services.AddSingleton(callers);
        }
        var context = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
        context.Request.Method = "POST";
        context.Request.Path = NodeWire.HooksRoute;
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        context.Connection.LocalPort = localPort;
        context.Connection.RemoteIpAddress = remote ?? IPAddress.Loopback;
        if (token is not null)
        {
            context.Request.Headers.Authorization = "Bearer " + token;
        }
        if (origin is not null)
        {
            context.Request.Headers.Origin = origin;
        }
        context.Response.Body = new MemoryStream();
        return context;
    }

    private async Task<(int Status, string Body)> AnswerAsync(DefaultHttpContext context)
    {
        var answer = await _http.AnswerAsync(context, Ct);
        await answer.ExecuteAsync(context);
        context.Response.Body.Position = 0;
        return (context.Response.StatusCode, await new StreamReader(context.Response.Body).ReadToEndAsync(Ct));
    }

    private static string Notification => Hook("Notification", "/work", ",\"notification_type\":\"permission_prompt\",\"message\":\"needs you\"");

    [Fact]
    public async Task ANoTokenOrAWrongTokenIs401AndNothingIsApplied()
    {
        (await AnswerAsync(Request(Notification, token: null))).Status.ShouldBe(StatusCodes.Status401Unauthorized);
        (await AnswerAsync(Request(Notification, token: "0000"))).Status.ShouldBe(StatusCodes.Status401Unauthorized);
        (await AnswerAsync(Request(Notification, token: Token + "0"))).Status.ShouldBe(StatusCodes.Status401Unauthorized);

        _book.Of(AgentRows.SessionA).ShouldBeNull();
    }

    /// <summary>
    /// A data folder that cannot keep the token file (the path is a folder here) still gives the port, what setup writes into
    /// Claude's settings and the designer's guard one token: the node's <see cref="HookHttp.Token"/>, made once. Each call of
    /// <see cref="HookHttp.ReadOrCreateToken"/> would make its own and every hook would answer 401.
    /// </summary>
    [Fact]
    public async Task AnUnwritableTokenFileStillGivesThePortTheSetupAndTheDesignerOneToken()
    {
        var data = Path.Combine(_root, "stuck");
        Directory.CreateDirectory(Path.Combine(data, HookHttp.TokenFile));
        var options = _options with { DataFolder = data };
        var tracker = new SessionTracker(_state, new FakeClaudeAgents(), _profile.Options(), () => false, TimeProvider.System, NullLogger<SessionTracker>.Instance);
        var http = new HookHttp(options, _book, new StopGate(_state, _repos.Planes(), TimeProvider.System), new PermissionGate(_state),
            new DesignerGuard(_state, new DesignStore(Path.Combine(data, "designs"))), tracker, TimeProvider.System, NullLogger<HookHttp>.Instance) { Serving = true };

        var token = http.Token;
        http.Token.ShouldBe(token);
        HookHttp.ReadOrCreateToken(data).ShouldNotBe(token);

        var claude = Path.Combine(_root, "claude");
        Directory.CreateDirectory(claude);
        var settings = Path.Combine(claude, "settings.json");
        File.WriteAllText(settings, "{}");
        var setup = new NodeSetup(options, "/opt/pilot-node", claude)
        {
            SettingsFile = settings, FindRunawayAgent = () => null, Run = (_, _, _) => (1, ""),
            HooksServing = () => http.Serving, HooksToken = () => http.Token,
            // The checklist reads the start at logon from fake Run values, never this machine's registry or systemd unit.
            Runs = new AutostartTests.FakeRuns(), RunKeyApplies = true, StartsNodeNow = false,
        };
        (await setup.FixAsync(NodeSetup.HooksKey, Ct)).ShouldBeNull();
        File.ReadAllText(settings).ShouldContain("Bearer " + token);
        setup.Checks().Single(c => c.Key == NodeSetup.HooksKey).Ok.ShouldBeTrue();

        var designer = NodeApp.DesignerGuardSettings(http, options);
        File.ReadAllText(designer).ShouldContain("Bearer " + token);

        var context = Request(Notification, token);
        await (await http.AnswerAsync(context, Ct)).ExecuteAsync(context);
        context.Response.StatusCode.ShouldBe(StatusCodes.Status204NoContent);
    }

    [Fact]
    public async Task ARefusedHookIsCountedAsHooksRefused()
    {
        var callers = new CommandCallers(new FakeProcessTable(), TimeProvider.System);

        await AnswerAsync(Request(Notification, token: null, callers: callers));
        await AnswerAsync(Request(Notification, token: Token, origin: "https://evil.example", callers: callers));

        callers.Rows().Single(r => r.Name == "hooks refused").Count.ShouldBe(2);
    }

    [Fact]
    public async Task ACallFromOffThisMachineOrFromABrowserIs403EvenWithTheToken()
    {
        (await AnswerAsync(Request(Notification, Token, remote: IPAddress.Parse("192.168.1.20")))).Status.ShouldBe(StatusCodes.Status403Forbidden);
        (await AnswerAsync(Request(Notification, Token, origin: "http://evil.example"))).Status.ShouldBe(StatusCodes.Status403Forbidden);

        _book.Of(AgentRows.SessionA).ShouldBeNull();
    }

    [Fact]
    public async Task WithTheTokenAReportIsAppliedAndAnswered204()
    {
        var (status, body) = await AnswerAsync(Request(Notification, Token));

        status.ShouldBe(StatusCodes.Status204NoContent);
        body.ShouldBeEmpty();
        var state = _book.Of(AgentRows.SessionA).ShouldNotBeNull();
        state.State.ShouldBe(SessionState.Waiting);
    }

    [Fact]
    public async Task TheSocketNeedsNoToken()
    {
        var (status, _) = await AnswerAsync(Request(Notification, token: null, localPort: 0, remote: null));

        status.ShouldBe(StatusCodes.Status204NoContent);
        _book.Of(AgentRows.SessionA).ShouldNotBeNull();
    }

    [Fact]
    public async Task APermissionTheGateAllowsGetsTheBodyTheSocketGives()
    {
        var hook = Hook("PermissionRequest", Plane, $",\"tool_name\":\"Read\",\"tool_input\":{{\"file_path\":{JsonSerializer.Serialize(Path.Combine(Plane, "a.cs"))}}}");

        var (status, body) = await AnswerAsync(Request(hook, Token));
        var (socketStatus, socketBody) = await AnswerAsync(Request(hook, token: null, localPort: 0, remote: null));

        status.ShouldBe(StatusCodes.Status200OK);
        JsonDocument.Parse(body).RootElement.GetProperty("hookSpecificOutput").GetProperty("decision").GetProperty("behavior").GetString().ShouldBe("allow");
        (socketStatus, socketBody).ShouldBe((status, body));
    }

    [Fact]
    public async Task AStopTheGateHoldsGetsTheBodyTheSocketGives()
    {
        File.WriteAllText(Path.Combine(Plane, "stray.txt"), "left\n");
        var hook = Hook("Stop", Plane, ",\"stop_hook_active\":false");

        var (status, body) = await AnswerAsync(Request(hook, Token));

        status.ShouldBe(StatusCodes.Status200OK);
        JsonDocument.Parse(body).RootElement.GetProperty("decision").GetString().ShouldBe("block");
        // The gate lets a second stop of the turn through, so the socket's own answer is read from a gate of its own.
        var gate = new StopGate(_state, _repos.Planes(), TimeProvider.System);
        (await gate.DecideAsync(JsonDocument.Parse(hook).RootElement, Ct)).ShouldBe(body);
    }

    [Fact]
    public void TheGateOpensOnlyTheHooksRouteOnTheHooksPort()
    {
        NodeApp.Classify(NodeWire.HooksRoute, "POST", Port, IPAddress.Loopback, 0, Port).ShouldBe(NodeRouteAccess.Open);
        foreach (var path in new[] { NodeWire.NodeRoute, NodeWire.SessionsRoute, NodeWire.EventsRoute, NodeWire.CommandsRoute, NodeWire.McpRoute })
        {
            NodeApp.Classify(path, "GET", Port, IPAddress.Loopback, 0, Port).ShouldBe(NodeRouteAccess.ThisMachineOnly, path);
            NodeApp.Classify(path, "POST", Port, IPAddress.Loopback, 0, Port).ShouldBe(NodeRouteAccess.ThisMachineOnly, path);
        }
        NodeApp.Classify(NodeWire.HooksRoute, "GET", Port, IPAddress.Loopback, 0, Port).ShouldBe(NodeRouteAccess.ThisMachineOnly);
        NodeApp.Classify(NodeWire.HooksRoute, "POST", Port, IPAddress.Parse("192.168.1.20"), 0, Port).ShouldBe(NodeRouteAccess.ThisMachineOnly);
        // Off the hooks port the route is this machine's only, as before, and socket requests keep their access.
        NodeApp.Classify(NodeWire.HooksRoute, "POST", 47731, IPAddress.Loopback, 0, Port).ShouldBe(NodeRouteAccess.ThisMachineOnly);
        NodeApp.Classify(NodeWire.HooksRoute, "POST", Port, IPAddress.Loopback, 0, 0).ShouldBe(NodeRouteAccess.ThisMachineOnly);
        // The LAN port keeps its own rules.
        NodeApp.Classify(NodeWire.NodeRoute, "GET", 47731, IPAddress.Parse("192.168.1.20"), 0, Port).ShouldBe(NodeRouteAccess.Open);
        NodeApp.Classify(NodeWire.SessionsRoute, "GET", 47731, IPAddress.Parse("192.168.1.20"), 0, Port).ShouldBe(NodeRouteAccess.Command);
    }

    [Fact]
    public void ALocalOnlyNodeTakesNoHooksPort()
    {
        var confined = NodeCommandLine.Confined(new NodeOptions("s", "d", Lan: true, HooksPort: NodeWire.DefaultHooksPort));

        confined.HooksPort.ShouldBe(0);
    }

    [Fact]
    public void TheTokenIsKeptAcrossARestartAndIsOwnerOnlyOnUnix()
    {
        var first = HookHttp.ReadOrCreateToken(_options.DataFolder);
        var again = HookHttp.ReadOrCreateToken(_options.DataFolder);

        first.Length.ShouldBeGreaterThanOrEqualTo(32);
        again.ShouldBe(first);
        var path = Path.Combine(_options.DataFolder, HookHttp.TokenFile);
        File.Exists(path).ShouldBeTrue();
        if (!OperatingSystem.IsWindows())
        {
            File.GetUnixFileMode(path).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }
}
