using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Node.Lib.Hosting;
using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// Who may use which route of the node, at which of its ports. A route is closed unless it is opened where it is mapped, and here is the list of those that are: one comes on it only by hand. What a
/// machine is told that asks for the others is in <see cref="UnpairedTests"/>.
/// </summary>
public sealed class OpenRoutesTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    internal static readonly string[] Anybody = ["GET /api/v1/grants/{id}", "GET /api/v1/node", "POST /api/v1/grants", "POST /api/v1/grants/{id}/key"];

    // Each answers one that it knows the key of, from the fleet or from a pairing whose code was typed here, and nobody else.
    internal static readonly string[] Proven = ["POST /api/v1/fleet", "POST /api/v1/pair-back"];

    private static readonly string[] Granted =
    [
        "GET /api/v1/attachments/{id}", "GET /api/v1/chat", "GET /api/v1/decisions", "GET /api/v1/events", "GET /api/v1/jobs/{id}", "GET /api/v1/jobs/{id}/artifacts/{name}", "GET /api/v1/jobs/{id}/log", "GET /api/v1/logs",
        "GET /api/v1/repos", "GET /api/v1/repos/github", "GET /api/v1/repos/issues", "GET /api/v1/repos/status", "GET /api/v1/sessions", "GET /api/v1/sessions/{id}/transcript", "GET /api/v1/settings",
        "GET /api/v1/settings/checks", "GET /api/v1/spend", "GET /api/v1/spend/flight", "GET /api/v1/spend/tokens", "GET /api/v1/spend/waste", "POST /api/v1/attachments", "POST /api/v1/commands",
    ];

    private static readonly string[] Hooks = ["POST /api/v1/hooks", "POST /api/v1/hooks/guard"];

    // A client may ask for the cat's notices, or to end its session: it is told that there is neither, as MCP has it.
    private static readonly string[] Mcp = ["DELETE /mcp", "DELETE /mcp/buddy", "GET /mcp", "GET /mcp/buddy", "POST /mcp", "POST /mcp/buddy"];

    private static IEnumerable<(string Method, string Path, RouteEndpoint Route)> Mapped(NodeHarness node) => node.App.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
        .SelectMany(e => e.Metadata.GetRequiredMetadata<IHttpMethodMetadata>().HttpMethods.Select(m => (m, e.RoutePattern.RawText.ShouldNotBeNull(), e)));

    /// <summary>Every route that <paramref name="node"/> has, by its method and its pattern.</summary>
    internal static IReadOnlyList<(string Method, string Path)> RoutesOf(NodeHarness node) => [.. Mapped(node).Select(m => (m.Method, m.Path))];

    /// <summary>What <paramref name="node"/> has written into its log so far, which it goes on writing.</summary>
    internal static string LogOf(NodeHarness node)
    {
        using var log = new StreamReader(new FileStream(NodeApp.NodeLog(node.Options).Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        return log.ReadToEnd();
    }

    [Fact]
    [Trait("Category", "Invariant")]
    public async Task EachPortTakesItsOwnCallersAndWhatIsNotListedIsThisMachinesAlone()
    {
        await using var node = await NodeHarness.StartAsync(Ct);
        var routes = Mapped(node).ToList();
        foreach (var (callers, listed) in new[] { (Callers.Anybody, Anybody), (Callers.Proven, Proven), (Callers.Granted, Granted), (Callers.Hooks, Hooks), (Callers.Mcp, Mcp) })
        {
            routes.Where(r => OpenRoutes.ToWhom(r.Route) == callers).Select(r => $"{r.Method} {r.Path}").Order(StringComparer.Ordinal).ShouldBe(listed, ignoreOrder: false, customMessage: $"open to {callers}");
        }
        var options = new NodeOptions("/s", "/d", Lan: true, LanPort: 47731, McpPort: 47732, HooksPort: 47733);
        var (here, there) = (IPAddress.Loopback, IPAddress.Parse("192.168.1.20"));

        string[] Those(NodeRouteAccess access, int port, IPAddress? from, NodeOptions? of = null) =>
            [.. routes.Where(r => OpenRoutes.AccessOf(r.Route, port, from, of ?? options) == access).Select(r => $"{r.Method} {r.Path}").Order(StringComparer.Ordinal)];

        // The LAN port, for a machine on the network and for one that comes over a forward of SSH alike.
        foreach (var from in new[] { there, here })
        {
            Those(NodeRouteAccess.Open, options.LanPort, from).ShouldBe(Anybody);
            Those(NodeRouteAccess.Command, options.LanPort, from).ShouldBe(Proven.Concat(Granted).Order(StringComparer.Ordinal));
        }
        // The two loopback ports: open there, as their routes check a token, to this machine's own loopback.
        Those(NodeRouteAccess.Open, options.HooksPort, here).ShouldBe(Hooks);
        Those(NodeRouteAccess.Open, options.McpPort, here).ShouldBe(Mcp);
        foreach (var (port, from) in new[] { (options.HooksPort, there), (options.McpPort, there), (options.HooksPort, (IPAddress?)null), (options.McpPort, null), (5000, here), (0, here), (5000, there) })
        {
            Those(NodeRouteAccess.Open, port, from).ShouldBeEmpty($"port {port}, from {from}");
        }
        foreach (var port in new[] { options.HooksPort, options.McpPort, 5000, 0 })
        {
            Those(NodeRouteAccess.Command, port, here).ShouldBeEmpty($"port {port}");
        }
        // A node that has none of the ports, and a request that no route answers.
        foreach (var port in new[] { options.LanPort, options.HooksPort, options.McpPort, 0 })
        {
            Those(NodeRouteAccess.ThisMachineOnly, port, here, new NodeOptions("/s", "/d", LanPort: port)).Length.ShouldBe(routes.Count);
            OpenRoutes.AccessOf(null, port, here, options).ShouldBe(NodeRouteAccess.ThisMachineOnly);
        }
        // Whatever is read before it is known who asks is short, and so is the end of a pairing, of which a key that anybody can make is all that is known. The fleet's word is read from a machine that is out as well.
        foreach (var (method, path, route) in routes)
        {
            var most = route.Metadata.GetMetadata<IRequestSizeLimitMetadata>()?.MaxRequestBodySize;
            most.ShouldBe(Anybody.Contains($"{method} {path}") || path == NodeWire.PairBackRoute ? 4096 : path == NodeWire.FleetRoute ? FleetRoll.MostInWord : null, $"{method} {path}");
        }
    }

    [Fact]
    public async Task WhatAnMcpClientIsNotOfferedIsAnsweredAsMcpHasIt()
    {
        await using var node = await NodeHarness.StartAsync(Ct);
        using var http = new HttpClient(NodeSocket.CreateHandler(node.SocketPath)) { BaseAddress = NodeSocket.BaseAddress };

        foreach (var (method, route) in new[] { (HttpMethod.Get, NodeWire.McpBuddyRoute), (HttpMethod.Delete, NodeWire.McpBuddyRoute), (HttpMethod.Delete, NodeWire.McpRoute) })
        {
            using var answer = await http.SendAsync(new HttpRequestMessage(method, route), Ct);
            answer.StatusCode.ShouldBe(HttpStatusCode.MethodNotAllowed, $"{method} {route}");
        }
    }

    [Fact]
    public async Task TheFleetsRouteAnswersAMachineThatProvedItsKeyAndNoOther()
    {
        await using var node = await NodeHarness.StartAsync(Ct, lanPort: PairedTestMachine.FreePort(), machine: "SE1", onTheNetwork: true);
        using var laptop = new PairedTestMachine();
        var at = $"127.0.0.1:{node.Options.LanPort}";
        var word = new FleetWord { Paired = [], TakenOut = [] };

        using var plain = new HttpClient { BaseAddress = new Uri($"http://{at}") };
        using var refused = await plain.PostAsJsonAsync(NodeWire.FleetRoute, word, PilotJsonContext.Default.FleetWord, Ct);
        refused.StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        // It is let as far as the route, which looks up whether the two are of one fleet: a machine that was taken out, and may do nothing here any more, is told so there.
        using var paired = NodeClient.Remote(at, await laptop.PairWithAsync(node, "LE2"), "SE1", laptop.Keys);
        var told = await paired.TellFleetAsync(word, Ct);
        (told.StatusCode, told.Error).ShouldBe((409, "this node is not paired both ways with that machine"));
        var grant = (await node.Client.GrantsAsync(Ct)).Response.ShouldNotBeNull().ShouldHaveSingleItem();
        (await node.Client.SendAsync(new CommandRequest { Verb = Verbs.RevokeGrant, Target = Verbs.NodeTarget, Args = [grant.Id], Who = "gui" }, Ct)).Success.ShouldBeTrue();
        told = await paired.TellFleetAsync(word, Ct);
        (told.StatusCode, told.Error).ShouldBe((409, "this node is not paired both ways with that machine"));
        (await paired.SendAsync(new CommandRequest { Verb = Verbs.Note, Target = Verbs.NodeTarget, Args = ["not let in"], Who = "tests" }, Ct)).StatusCode.ShouldBe(403);
    }
}
