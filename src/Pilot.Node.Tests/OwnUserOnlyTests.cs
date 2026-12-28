using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Pilot.Contracts;
using Pilot.Node.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The loopback ports that sessions talk to (<see cref="OwnUserOnly"/>): a session's token stays good across a restart of the node, and it is good for a program of the node's own user alone.
/// </summary>
public sealed class OwnUserOnlyTests
{
    private const string SessionId = "a1b2c3d4-0000-4000-8000-000000000000";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    internal static (int Mcp, int Hooks) FreePorts()
    {
        var (first, second) = (new TcpListener(IPAddress.Loopback, 0), new TcpListener(IPAddress.Loopback, 0));
        first.Start();
        second.Start();
        var ports = (((IPEndPoint)first.LocalEndpoint).Port, ((IPEndPoint)second.LocalEndpoint).Port);
        first.Stop();
        second.Stop();
        return ports;
    }

    /// <summary>Posts as a session does, with the token of its configuration, over a connection of its own; the status, or null when the node took none.</summary>
    internal static async Task<HttpStatusCode?> PostAsync(int port, string route, string token, string body)
    {
        using var http = new HttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}{route}") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        try
        {
            using var response = await http.SendAsync(request, Ct);
            return response.StatusCode;
        }
        catch (HttpRequestException)
        {
            return null;
        }
    }

    private static Task<HttpStatusCode?> InitializeAsync(NodeHarness node, string token) =>
        PostAsync(node.Options.McpPort, NodeWire.McpRoute, token, """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"t","version":"1"}}}""");

    private static Task<HttpStatusCode?> HookAsync(NodeHarness node, string token) =>
        PostAsync(node.Options.HooksPort, NodeWire.HooksRoute, token, $$"""{"session_id":"{{SessionId}}","hook_event_name":"UserPromptSubmit","cwd":"/work","prompt":"x"}""");

    [Fact]
    public async Task ASessionReachesBothPortsWithTheTokenItHasAlsoOnTheNextNode()
    {
        var ports = FreePorts();
        var node = await NodeHarness.StartAsync(Ct, sessionPorts: ports);
        var token = node.App.Services.GetRequiredService<McpHttp>().TokenFor("du1-helper");
        var hooks = node.App.Services.GetRequiredService<HookHttp>().Token;
        try
        {
            (await InitializeAsync(node, token), await HookAsync(node, hooks)).ShouldBe((HttpStatusCode.OK, HttpStatusCode.NoContent));
            await node.StopKeepingFolderAsync();
            node = await NodeHarness.StartAsync(Ct, folder: node.Folder, sessionPorts: ports);

            (await InitializeAsync(node, token), await HookAsync(node, hooks)).ShouldBe((HttpStatusCode.OK, HttpStatusCode.NoContent));
        }
        finally
        {
            await node.DisposeAsync();
        }
    }

    [Fact]
    public async Task ATokenIsWorthNothingToAnybodyElse()
    {
        await using var node = await NodeHarness.StartAsync(Ct, sessionPorts: FreePorts(), services: services => services.AddSingleton<IsOwnUsers>((_, _) => false));

        (await InitializeAsync(node, node.App.Services.GetRequiredService<McpHttp>().TokenFor("du1-helper"))).ShouldBeNull();
        (await HookAsync(node, node.App.Services.GetRequiredService<HookHttp>().Token)).ShouldBeNull();

        node.App.Services.GetRequiredService<HookBook>().Of(SessionId).ShouldBeNull("the hook was not taken in");
    }

    // Where others have an account nothing new is pointed at a port that the node holds only while it runs; what began with one is answered until it ends.
    [Fact]
    public async Task OnAComputerWhereOthersHaveAnAccountNothingIsPointedAtThePortsAndTheNodeHoldsThem()
    {
        await using var node = await NodeHarness.StartAsync(Ct, sessionPorts: FreePorts(), shared: true);
        var mcp = node.App.Services.GetRequiredService<McpHttp>();
        var hooks = node.App.Services.GetRequiredService<HookHttp>();

        (mcp.Serving, hooks.Serving).ShouldBe((false, false));
        (await InitializeAsync(node, mcp.TokenFor("du1-helper")), await HookAsync(node, hooks.Token)).ShouldBe((HttpStatusCode.OK, HttpStatusCode.NoContent));
    }

    /// <summary>The system's own word, for a connection that this very process made: over an address of either kind, as clients differ in that.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheSystemSaysWhoseAConnectionIs(bool dualMode)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() || OperatingSystem.IsLinux(), "it is not asked elsewhere");
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var server = (IPEndPoint)listener.LocalEndpoint;
        using var client = dualMode ? new Socket(SocketType.Stream, ProtocolType.Tcp) : new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await client.ConnectAsync(IPAddress.Loopback, server.Port, Ct);
        using var accepted = await listener.AcceptSocketAsync(Ct);
        var from = (IPEndPoint)accepted.RemoteEndPoint.ShouldNotBeNull();

        OwnUserOnly.Asked(from, server).ShouldBeTrue();
        // A connection that there is not is nobody's.
        OwnUserOnly.Asked(new IPEndPoint(IPAddress.Loopback, from.Port), new IPEndPoint(IPAddress.Loopback, 1)).ShouldBeFalse();
    }

    [Fact]
    public void LinuxListsAConnectionWithItsUser()
    {
        string[] v4 =
        [
            "  sl  local_address rem_address   st tx_queue rx_queue tr tm->when retrnsmt   uid  timeout inode",
            "   0: 0100007F:BA74 00000000:0000 0A 00000000:00000000 00:00000000 00000000  1000        0 31000 1 0000000000000000 100 0 0 10 0",
            "   1: 0100007F:BA74 0100007F:C350 01 00000000:00000000 00:00000000 00000000  1000        0 31002 1 0000000000000000 20 4 30 10 -1",
            "   2: 0100007F:C350 0100007F:BA74 01 00000000:00000000 00:00000000 00000000  1001        0 31001 1 0000000000000000 20 4 30 10 -1",
        ];
        string[] v6 =
        [
            "  sl  local_address                         remote_address                        st tx_queue rx_queue tr tm->when retrnsmt   uid  timeout inode",
            "   0: 0000000000000000FFFF00000100007F:C351 0000000000000000FFFF00000100007F:BA74 01 00000000:00000000 00:00000000 00000000  1002        0 31003 1 0000000000000000 20 4 30 10 -1",
        ];
        static IPEndPoint At(int port) => new(IPAddress.Loopback, port);

        // The client's end of the connection, never the node's own, which is this user's in any case.
        OwnUserOnly.OwnerIn(v4, At(50000), At(47732)).ShouldBe(1001u);
        OwnUserOnly.OwnerIn(v6, At(50001), At(47732)).ShouldBe(1002u);
        OwnUserOnly.OwnerIn(v4, At(50001), At(47732)).ShouldBeNull();
        OwnUserOnly.OwnerIn(v4, At(50000), At(47733)).ShouldBeNull();
    }
}
