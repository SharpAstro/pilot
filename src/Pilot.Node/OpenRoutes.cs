using System.Net;
using Node.Lib.Hosting;

namespace Pilot.Node;

/// <summary>Who may use a route beside this machine's own programs, which come over the node's socket and may use every one.</summary>
internal enum Callers
{
    /// <summary>Whoever reaches the LAN port: what it takes to know which node this is and to be paired with it.</summary>
    Anybody,

    /// <summary>A machine that proved its key (<see cref="SealedPeer"/>), whether this node knows it or not: the route looks that up before it reads anything.</summary>
    Proven,

    /// <summary>A machine that this node lets in (<see cref="NodeLan.VerifyAsync"/>).</summary>
    Granted,

    /// <summary>Claude Code's hooks, at their own loopback port (<see cref="NodeOptions.HooksPort"/>): the route checks their token before it reads anything.</summary>
    Hooks,

    /// <summary>The clients of pilot's MCP server, at its own loopback port (<see cref="NodeOptions.McpPort"/>): the route checks their token before it reads anything.</summary>
    Mcp,
}

/// <summary>
/// Which routes of the node are open, and to whom. <b>A route is closed unless it is mapped on what opens it</b> (<see cref="OpenTo"/>): one that is mapped on the app itself is this machine's alone, over
/// the node's socket. The word is kept with the route, and it is the route that will answer which is asked for it (<see cref="AccessOf"/>), never the path as it was written: many spellings lead to one
/// route, and they all get the same answer.
/// </summary>
internal static class OpenRoutes
{
    private sealed record Open(Callers To);

    /// <summary>What is mapped on the result is open to <paramref name="callers"/>, at the port they come in at and at no other.</summary>
    public static RouteGroupBuilder OpenTo(this IEndpointRouteBuilder routes, Callers callers) => routes.MapGroup("").WithMetadata(new Open(callers));

    /// <summary>Who <paramref name="route"/> is open to beside this machine: null for one that is not, and where there is no route at all.</summary>
    public static Callers? ToWhom(Endpoint? route) => route?.Metadata.GetMetadata<Open>()?.To;

    /// <summary>
    /// What a request may do that came over TCP from <paramref name="remote"/> to the node's port <paramref name="port"/>, and that <paramref name="route"/> will answer. The two loopback ports take their own
    /// callers from this machine's loopback, and nobody else.
    /// </summary>
    public static NodeRouteAccess AccessOf(Endpoint? route, int port, IPAddress? remote, NodeOptions options)
    {
        var here = remote is not null && IPAddress.IsLoopback(remote);
        return ToWhom(route) switch
        {
            Callers.Anybody when options.Lan && port == options.LanPort => NodeRouteAccess.Open,
            Callers.Proven or Callers.Granted when options.Lan && port == options.LanPort => NodeRouteAccess.Command,
            Callers.Hooks when options.HooksPort > 0 && port == options.HooksPort && here => NodeRouteAccess.Open,
            Callers.Mcp when options.McpPort > 0 && port == options.McpPort && here => NodeRouteAccess.Open,
            _ => NodeRouteAccess.ThisMachineOnly,
        };
    }
}
