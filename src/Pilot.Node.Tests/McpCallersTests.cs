using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Logging.Abstractions;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>A call over MCP is the session's whose process sent it (<see cref="McpCallers"/>), whichever session's token it came with. In memory; the processes are made up.</summary>
public sealed class McpCallersTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const int Worker = 4001;
    private const int Reviewer = 4002;
    private const int Unknown = 4003;

    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("pilot-mcp-callers-");
    // Each a Claude Code that has run since before the clock's start.
    private readonly FakeProcessTable _table = new FakeProcessTable()
        .Add(Worker, 1, "claude.exe", Started, "claude.exe").Add(Reviewer, 1, "claude.exe", Started, "claude.exe").Add(Unknown, 1, "claude.exe", Started, "claude.exe");
    private static readonly DateTimeOffset Now = new(2026, 12, 27, 8, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Started = Now.AddMinutes(-1);
    private readonly List<ListedSession> _live = [new(Worker, "se1-tia1-parser", Now)];
    private readonly McpHttp _http;
    private int? _peer = Worker;
    private readonly ManualTime _clock = new(Now);
    private int _looks;
    private Action? _onLook;

    public McpCallersTests() => _http = new McpHttp(new NodeOptions(Path.Combine(_folder.FullName, "node.sock"), _folder.FullName, McpPort: NodeWire.DefaultMcpPort),
        new NodeState(new InMemoryJournal(), TimeProvider.System), NullLogger<McpHttp>.Instance) { Callers = Callers() };

    public void Dispose() => _folder.Delete(recursive: true);

    private McpCallers Callers() => new(_table, () => _live, new SessionLooks(_ =>
    {
        _looks++;
        _onLook?.Invoke();
        return Task.CompletedTask;
    }, time: _clock)) { CanLook = true, ProcessOf = (_, _, _) => _peer };

    private static DefaultHttpContext Request(string token, string body)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        context.Connection.LocalIpAddress = IPAddress.Loopback;
        context.Request.Headers.Authorization = $"Bearer {token}";
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        context.RequestServices = NoServices.Instance;
        return context;
    }

    private sealed class NoServices : IServiceProvider
    {
        public static readonly NoServices Instance = new();

        public object? GetService(Type serviceType) => null;
    }

    [Fact]
    public async Task TheSessionIsTheOneWhoseProcessItIsWhateverTokenItGives()
    {
        _live.Add(new(Reviewer, "se1-tia1-review", Now));

        // A worker that sends the reviewer's token is still the worker.
        (await Callers().SessionAtAsync(Request("x", ""), "se1-tia1-review", Ct)).ShouldBe("se1-tia1-parser");
        _peer = Reviewer;
        (await Callers().SessionAtAsync(Request("x", ""), "se1-tia1-review", Ct)).ShouldBe("se1-tia1-review");
        _looks.ShouldBe(0);
    }

    [Fact]
    public async Task ASessionThatHasJustStartedIsFoundByLookingAgainAndAnotherProgramIsNone()
    {
        var callers = Callers();
        async Task<string?> At(int? peer)
        {
            _peer = peer;
            return await callers.SessionAtAsync(Request("x", ""), "se1-tia1-review", Ct);
        }

        _onLook = () => _live.Add(new(Reviewer, "se1-tia1-review", Now));
        (await At(Reviewer)).ShouldBe("se1-tia1-review");
        _looks.ShouldBe(1);

        // A look starts a program, so one that was found to be nobody's is not looked for at each call.
        _onLook = null;
        (await At(Unknown)).ShouldBeNull();
        (await At(Unknown)).ShouldBeNull();
        _looks.ShouldBe(2);
        _onLook = () => _live.Add(new(Unknown, "se1-tia1-plan", Now));
        _clock.Advance(SessionLooks.Holds);
        (await At(Unknown)).ShouldBe("se1-tia1-plan");
        _looks.ShouldBe(3);

        (await At(null)).ShouldBeNull("its process is gone");
        (await At(Environment.ProcessId)).ShouldBe("se1-tia1-review", "the node's own call is what it says");
        _looks.ShouldBe(3);
    }

    /// <summary>The id of a session that is over goes to whatever starts next: a shell, or a Claude Code that no listing has named.</summary>
    [Theory]
    [InlineData("bash.exe", -1)]
    [InlineData("claude.exe", 1)]
    public async Task AProcessThatHasTheIdOfAnEndedSessionIsNotThatSessionAndIsLookedFor(string name, int startedAfterListing)
    {
        _table.Remove(Worker).Add(Worker, 1, name, Now.AddMinutes(startedAfterListing), name);

        (await Callers().SessionAtAsync(Request("x", ""), "se1-tia1-parser", Ct)).ShouldBeNull();
        _looks.ShouldBe(1);
    }

    [Fact]
    public async Task AToolIsCalledForTheSessionThatCallsAndForNobodyElse()
    {
        const string call = """{"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"no_such_tool","arguments":{}}}""";
        _live.Add(new(Reviewer, "se1-tia1-review", Now));
        var token = _http.TokenFor("se1-tia1-review");
        async Task<string> Answered(string body) => (await _http.AnswerAsync(Request(token, body), Ct)).ShouldBeOfType<ContentHttpResult>().ResponseContent.ShouldNotBeNull();

        _peer = Unknown;
        var refused = await Answered(call);
        refused.ShouldContain("\"id\":7");
        refused.ShouldContain("\"isError\":true");
        refused.ShouldContain("refused: this call came in the name of se1-tia1-review, from a process that pilot does not know");
        _http.ServerCount.ShouldBe(0, "no session's server was asked");

        // What tells nothing of a session is answered: a client asks it before the node knows its process.
        (await Answered("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""")).ShouldContain("\"tools\"");

        // The reviewer's own call goes to its server, which has no such tool.
        _peer = Reviewer;
        (await Answered(call)).ShouldNotContain("refused: this call");
    }

    /// <summary>
    /// The person's token is every session's that they start, and it says no name. A call with it is the session's whose process sent it, whatever that calls itself and wherever it works; one of no session's that is known goes out as
    /// nobody's.
    /// </summary>
    [Fact]
    public async Task ACallWithThePersonsTokenIsTheSessionsWhoseProcessSentIt()
    {
        const string status = """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"status","arguments":{}}}""";
        const string initialize = """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"se1-watchtower","version":"1"}}}""";
        await _http.AnswerAsync(Request(_http.PersonToken, initialize), Ct);
        async Task<(string Who, bool BySession)> Called(int peer, string connection)
        {
            _peer = peer;
            (string, bool) seen = default;
            var context = Request(_http.PersonToken, status);
            context.Request.Headers[McpHttp.SessionIdHeader] = connection;
            _http.ConnectionFor(context).Session.Invoker = (_, _, _, _, who, bySession, _, _, _, _, _, _, _, _, _, _, _) => { seen = (who, bySession); return Task.FromResult(0); };
            (await _http.AnswerAsync(context, Ct)).ShouldBeOfType<ContentHttpResult>().ResponseContent.ShouldNotBeNull().ShouldNotContain("refused");
            return seen;
        }

        // By the name alone: with bySession the command would look for one by the folder it runs in.
        (await Called(Worker, "a")).ShouldBe(("se1-tia1-parser", false));
        (await Called(Unknown, "a")).ShouldBe((McpCallers.Nobody, false));
        (await Called(Worker, "a")).ShouldBe(("se1-tia1-parser", false));

        // And the node takes that name for one that nobody was seen to have.
        var command = new CommandRequest { Verb = Verbs.Set, Target = Verbs.NodeTarget, Args = ["maintenance", "on"], Who = McpCallers.Nobody, Agent = true };
        var chain = new CallerChain(new FakeProcessTable()) { PeerOf = _ => 77, Self = 77, CanLook = true };
        var node = await chain.AsSeenAsync(command, new DefaultHttpContext(), Ct);
        (node.Agent, node.Unseen, node.NameNotSeen).ShouldBe((true, true, false));
        var known = command with { Who = "se1-tia1-parser" };
        (await chain.AsSeenAsync(known, new DefaultHttpContext(), Ct)).ShouldBeSameAs(known);
    }

    /// <summary>The watchtower's own tools speak on the person's desktop: they are for its process alone.</summary>
    [Fact]
    public async Task TheWatchtowersToolsAreItsProcessesAlone()
    {
        const string call = """{"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"no_such_tool","arguments":{}}}""";
        var state = new NodeState(new InMemoryJournal(), TimeProvider.System);
        state.PutSession(new SessionRow
        {
            Id = "w1", SessionId = "w1-0", Name = "se1-watchtower", Kind = SessionKind.Background, Role = SessionRole.Watchtower, State = SessionState.Idle, Cwd = "/w", StartedAt = _clock.GetUtcNow(),
            ContextTokens = 0, ContextWindow = 200_000, SpendWeighted = 0,
        });
        var http = new McpHttp(new NodeOptions(Path.Combine(_folder.FullName, "node.sock"), _folder.FullName, McpPort: NodeWire.DefaultMcpPort), state, NullLogger<McpHttp>.Instance) { Callers = Callers() };
        _live.Add(new(Reviewer, "se1-watchtower", Now));
        async Task<string> Answered(int peer)
        {
            _peer = peer;
            return (await http.AnswerBuddyAsync(Request(http.TokenFor("se1-watchtower"), call), Ct)).ShouldBeOfType<ContentHttpResult>().ResponseContent.ShouldNotBeNull();
        }

        (await Answered(Worker)).ShouldContain("refused: this call came in the name of se1-watchtower");
        (await Answered(Unknown)).ShouldContain("refused: this call came in the name of se1-watchtower");
        (await Answered(Reviewer)).ShouldContain("unknown tool");
    }

    /// <summary>The system's own word on which process made a connection, for one that this very process made, over an address of either kind.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheSystemSaysWhichProcessMadeAConnection(bool dualMode)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() || OperatingSystem.IsLinux(), "it is not asked elsewhere");
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var server = (IPEndPoint)listener.LocalEndpoint;
        using var client = dualMode ? new Socket(SocketType.Stream, ProtocolType.Tcp) : new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await client.ConnectAsync(IPAddress.Loopback, server.Port, Ct);
        using var accepted = await listener.AcceptSocketAsync(Ct);
        var from = (IPEndPoint)accepted.RemoteEndPoint.ShouldNotBeNull();

        OwnUserOnly.ProcessOf(from, server, []).ShouldBe(Environment.ProcessId);
        OwnUserOnly.ProcessOf(from, server, [Environment.ProcessId]).ShouldBe(Environment.ProcessId);
        OwnUserOnly.ProcessOf(new IPEndPoint(IPAddress.Loopback, from.Port), new IPEndPoint(IPAddress.Loopback, 1), []).ShouldBeNull("there is no such connection");
    }
}
