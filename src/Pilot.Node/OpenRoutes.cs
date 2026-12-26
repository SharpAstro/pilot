using System.Net;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.Metadata;
using Node.Lib.Hosting;
using Pilot.Contracts;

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
    /// <summary>The longest body that is read from anybody. An ask to be paired has less than 1 KB, and so have the key that follows it and the end of the pairing.</summary>
    public const int MostInAsk = 4 * 1024;

    private sealed record Open(Callers To);

    private sealed class BodyLimit(long bytes) : IRequestSizeLimitMetadata
    {
        public long? MaxRequestBodySize => bytes;
    }

    /// <summary>
    /// What is mapped on the result is open to <paramref name="callers"/>, at the port they come in at and at no other. What is open to anybody reads a short body only (<see cref="MostInAsk"/>).
    /// </summary>
    public static RouteGroupBuilder OpenTo(this IEndpointRouteBuilder routes, Callers callers)
    {
        var open = routes.MapGroup("").WithMetadata(new Open(callers));
        return callers is Callers.Anybody ? open.WithMetadata(new BodyLimit(MostInAsk)) : open;
    }

    /// <summary>Has the route read no longer body than that, as one that is open to a proven key alone has to: whoever wants a key can make one.</summary>
    public static RouteHandlerBuilder ReadsAtMost(this RouteHandlerBuilder route, long bytes) => route.WithMetadata(new BodyLimit(bytes));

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

    /// <summary>
    /// Refuses in the node's words a body that is longer than its route reads, and one that ends too early or comes too slowly. One that says how long it is, is refused before any of it is read; of one that
    /// does not say, no more than the limit is read. The server would refuse them too, but without a word to whoever sent them, and with a failure of the node's in the log for each.
    /// </summary>
    public static IApplicationBuilder UseBodyRefusals(this IApplicationBuilder app) => app.Use(static async (context, next) =>
    {
        var most = context.Features.Get<IHttpMaxRequestBodySizeFeature>()?.MaxRequestBodySize;
        if (context.Request.ContentLength > most)
        {
            await RefuseAsync(context, StatusCodes.Status413PayloadTooLarge, most);
            return;
        }
        try
        {
            await next(context);
        }
        catch (BadHttpRequestException ex) when (!context.Response.HasStarted)
        {
            await RefuseAsync(context, ex.StatusCode, most);
        }
    });

    /// <summary>
    /// Ends the connection after the answer when whoever asks is not let in and sent a longer body than is read from anybody (<see cref="MostInAsk"/>), which nobody here has looked at. The server would read it
    /// on, up to the 30 MB that most routes take, to answer the next request over the same connection.
    /// <para>What comes over the node's socket is read on, and so is what a machine sends on a request whose grant the node read: who finds the connection closed while still sending may not get to read the answer, which says why they are refused.</para>
    /// </summary>
    public static IApplicationBuilder UseNoReadingOn(this IApplicationBuilder app) => app.Use(static async (context, next) =>
    {
        try
        {
            await next(context);
        }
        finally
        {
            if (!NodeAccessGate.CameOverTheSocket(context) && context.Items[NodeLan.GrantNameKey] is null && context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } body)
            {
                body.MaxRequestBodySize = MostInAsk;
            }
        }
    });

    private static Task RefuseAsync(HttpContext context, int status, long? most) => Results.Json(
        ResponseEnvelope<CommandResult>.Fail(status == StatusCodes.Status413PayloadTooLarge ? $"The body is too long: this route reads {most} bytes at most" : "The body did not arrive whole", status),
        PilotJsonContext.Default.ResponseEnvelopeCommandResult, statusCode: status).ExecuteAsync(context);
}
