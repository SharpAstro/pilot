using System.Net;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Sessions;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The node knows its own watchtower by the process it started (pilot #2221): the listing leaves its stream session out, so the list of the live
/// sessions' processes takes it from the watchtower. On a node built by NodeApp, with its real session tracker and watchtower and a fake stream
/// launcher; the list is the one the node wired, and the processes are made up. No claude runs.
/// </summary>
public sealed class WatchtowerCallsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const int Other = 4003;
    private const int Shell = 4100;
    private const int Command = 4101;
    private const string Call = """{"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"no_such_tool","arguments":{}}}""";

    private sealed class NoServices : IServiceProvider
    {
        public static readonly NoServices Instance = new();

        public object? GetService(Type serviceType) => null;
    }

    private static DefaultHttpContext Request(string token)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        context.Connection.LocalIpAddress = IPAddress.Loopback;
        context.Request.Headers.Authorization = $"Bearer {token}";
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(Call));
        context.RequestServices = NoServices.Instance;
        return context;
    }

    private static string Text(IResult result) => result.ShouldBeOfType<ContentHttpResult>().ResponseContent.ShouldNotBeNull();

    [Fact]
    public async Task TheWatchtowersOwnProcessCallsItsToolsAndAShellBelowItIsItsAndAnyOtherProcessIsRefused()
    {
        await using var node = await NodeHarness.StartAsync(Ct, watchtower: true);
        var services = node.App.Services;
        var tower = services.GetRequiredService<Watchtower>();
        var launcher = new WatchtowerStreamTests.FakeLauncher();
        // Before anything is there to watch, so that no look starts a real claude.
        tower.Streams = launcher;
        var started = DateTimeOffset.UtcNow.AddMinutes(-1);
        node.State.PutFlight(new FlightRow
        {
            Code = "TIA9", Repo = "tianwen", RepoPath = "/r", Issue = 9, Branch = "flight/tia9", Worktree = "/r/w", Base = "main",
            State = FlightState.Flying, CreatedAt = started,
        });
        node.State.PutLeg(new LegRow { Flight = "TIA9", Name = "parser", Order = 1, Goal = "g", DoneWhen = "d", State = LegState.Flying });
        await tower.LookAsync(Ct);
        var process = launcher.Started.ShouldHaveSingleItem().Process;
        var row = tower.Current().ShouldNotBeNull();
        // Claude Code may list the stream session: the tracker leaves it out all the same.
        node.Agents.Json = AgentRows.List(AgentRows.Background(row.SessionId, row.Name, "working", pid: process.Id, status: "busy"));
        await services.GetRequiredService<SessionTracker>().PollAsync(Ct);
        services.GetRequiredService<SessionTracker>().ListedPids().ShouldBeEmpty();

        var wired = services.GetRequiredService<CallerChain>().Sessions;
        var table = new FakeProcessTable()
            .Add(process.Id, 1, "claude.exe", started, "claude.exe").Add(Other, 1, "claude.exe", started, "claude.exe")
            .Add(Shell, process.Id, "bash.exe", started, "bash.exe -c \"pilot answer c1 1\"").Add(Command, Shell, "pilot.exe", started, "pilot answer c1 1");
        var peer = process.Id;
        var http = new McpHttp(node.Options, node.State, NullLogger<McpHttp>.Instance)
        {
            Callers = new McpCallers(table, wired, new SessionLooks(_ => Task.CompletedTask)) { CanLook = true, ProcessOf = (_, _, _) => peer },
        };
        var token = http.TokenFor(row.Name);

        Text(await http.AnswerAsync(Request(token), Ct)).ShouldNotContain("refused: this call");
        Text(await http.AnswerBuddyAsync(Request(token), Ct)).ShouldContain("unknown tool");
        peer = Other;
        Text(await http.AnswerAsync(Request(token), Ct)).ShouldContain($"refused: this call came in the name of {row.Name}");
        Text(await http.AnswerBuddyAsync(Request(token), Ct)).ShouldContain($"refused: this call came in the name of {row.Name}");

        var chain = new CallerChain(table) { PeerOf = _ => Command, Self = 7, CanLook = true, Sessions = wired };
        chain.Look(new DefaultHttpContext()).ShouldNotBeNull().Session.ShouldBe(row.Name);

        // Once the node has ended it, its process is nobody's.
        await tower.StopAsync(row, "the test ended it", Ct);
        wired().ShouldBeEmpty();
    }
}
