using Microsoft.AspNetCore.Http.Features;
using Node.Lib.Hosting;
using Pilot.Contracts;

namespace Pilot.Node.Remote;

/// <summary>
/// The first thing a remote request meets (<see cref="RemotePeer"/>). It goes on to the LAN's own gate only when its device may still connect, its route is open remotely, the device has not asked for too
/// much, and the request has its line in the audit log.
/// <para><b>A route is closed remotely unless the word is on it</b> (<see cref="OpenRemotely"/>), as one is closed to the LAN unless it is mapped on what opens it (<see cref="OpenRoutes"/>).</para>
/// </summary>
internal static class RemoteGate
{
    /// <summary>In the place of what a request is called: it is a command, and gets its line in the audit log once it is read (<see cref="RemoteAccess.Take"/>).</summary>
    public const string Commands = "";

    // The longest body that is read: a message to the watchtower is far shorter.
    private const int MostInBody = 64 * 1024;

    private static readonly object HasLine = new();

    private sealed record Open(string What);

    /// <summary>Opens the route remotely. <paramref name="what"/> is what the audit log says of a request for it.</summary>
    public static RouteHandlerBuilder OpenRemotely(this RouteHandlerBuilder route, string what) => route.WithMetadata(new Open(what));

    /// <summary>What a request for <paramref name="route"/> is called, for one that is open remotely; else null.</summary>
    public static string? WhatOf(Endpoint? route) => route?.Metadata.GetMetadata<Open>()?.What;

    /// <summary>Stands before the LAN's gate, which looks at a remote request as well.</summary>
    public static IApplicationBuilder UseRemoteGate(this IApplicationBuilder app) => app.Use(static async (context, next) =>
    {
        if (context.Features.Get<RemotePeer>() is not { } peer)
        {
            await next(context);
            return;
        }
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } body)
        {
            body.MaxRequestBodySize = MostInBody;
        }
        var access = context.RequestServices.GetRequiredService<RemoteAccess>();
        var entered = access.Enter(peer, context);
        if (entered.Refused is { } why)
        {
            if (entered.Ends)
            {
                EndAfterThis(context);
            }
            await RefuseAsync(context, entered.Status, why);
            return;
        }
        context.Response.Headers[RemoteStart.TicketHeader] = access.Ticket(peer);
        var failed = true;
        try
        {
            await next(context);
            failed = false;
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            // The device is gone, which has its own line.
            failed = false;
            throw;
        }
        finally
        {
            // A command's own line says how it ended. Whatever else was sent there, or refused further on, has one from here.
            if (!context.Items.ContainsKey(HasLine) && (entered.No == 0 || failed || context.Response.StatusCode >= StatusCodes.Status400BadRequest))
            {
                access.Left(peer, entered.No, failed, context.Response.StatusCode, context);
            }
        }
    });

    /// <summary>Has the server end the connection once this answer is out.</summary>
    public static void EndAfterThis(HttpContext context) => context.Response.Headers.Connection = "close";

    /// <summary>Has a request count as one that has its line, which says how it ends: a command that was taken or refused.</summary>
    public static void SaysItself(HttpContext context) => context.Items[HasLine] = true;

    /// <summary>
    /// What a remote request may do at the LAN's gate: nothing where its route is not open remotely, and else what a machine with a pairing may, for a route too that the LAN has open to anybody. What is
    /// this machine's alone stays so, whatever word is on it.
    /// </summary>
    public static NodeRouteAccess AccessOf(Endpoint? route) =>
        WhatOf(route) is not null && OpenRoutes.ToWhom(route) is Callers.Granted or Callers.Anybody ? NodeRouteAccess.Command : NodeRouteAccess.ThisMachineOnly;

    private static Task RefuseAsync(HttpContext context, int status, string why) =>
        Results.Json(ResponseEnvelope<CommandResult>.Fail(why, status), PilotJsonContext.Default.ResponseEnvelopeCommandResult, statusCode: status).ExecuteAsync(context);
}
