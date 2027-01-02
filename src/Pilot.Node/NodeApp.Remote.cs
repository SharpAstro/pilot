using LAN.Lib;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Http.Features;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Remote;

namespace Pilot.Node;

public static partial class NodeApp
{
    /// <summary>The remote connections (#774): what lets them in and serves them, and what waits at the relay while the person allows them.</summary>
    private static void AddRemote(WebApplicationBuilder builder, NodeOptions options)
    {
        builder.Services.AddSingleton<RemoteListener>();
        builder.Services.AddSingleton<IConnectionListenerFactory>(services => services.GetRequiredService<RemoteListener>());
        builder.Services.AddSingleton(services => new RemoteAudit(options.DataFolder, services.GetRequiredService<TimeProvider>()));
        builder.Services.AddSingleton(new RemoteDevices(options.DataFolder));
        builder.Services.AddSingleton(services => new LoginCheck(
            new HttpClient(new CountingHandler(NodeTraffic.Shared) { InnerHandler = new HttpClientHandler() }) { Timeout = Timeout.InfiniteTimeSpan }, services.GetRequiredService<TimeProvider>()));
        builder.Services.AddSingleton(services => new RelayPass(Path.Combine(options.DataFolder, "remote"), options.Machine, RelayKeys.For(options.DataFolder), services.GetRequiredService<TimeProvider>()));
        builder.Services.AddSingleton<RemoteAccess>();
        builder.Services.AddSingleton(services => new RelayDoor(new Uri(RemoteStart.Relay), options, services.GetRequiredService<GitHubSignIn>(), services.GetRequiredService<RelayPass>()));
        builder.Services.AddSingleton(services => new RemoteCaller(services.GetRequiredService<RelayDoor>(), options, services.GetRequiredService<TimeProvider>(), services.GetService<IWakeSignal>() ?? new NetworkWake(),
            services.GetRequiredService<ILogger<RemoteCaller>>()));
        builder.Services.AddSingleton(services => new RelayLine(new Uri(RemoteStart.Relay), options, services.GetRequiredService<RemoteAccess>(), services.GetRequiredService<GitHubSignIn>(),
            services.GetRequiredService<RelayPass>(), services.GetRequiredService<TimeProvider>(), services.GetService<IWakeSignal>() ?? new NetworkWake(), services.GetRequiredService<ILogger<RelayLine>>()));
        builder.Services.AddHostedService(services => services.GetRequiredService<RelayLine>());
        builder.Services.AddSingleton<RemoteSettings>();
    }

    // Who may connect remotely and what they did, for this machine's person alone: mapped on the app itself, and so open to nobody who comes from elsewhere, whatever they were allowed.
    private static void MapRemoteRoutes(WebApplication app)
    {
        app.MapGet(NodeWire.RemoteRoute, async (int? audit, RemoteAccess access, RelayLine line, CancellationToken cancellationToken) =>
            Results.Json(ResponseEnvelope<RemotePage>.Ok(await access.PageAsync(line, Math.Clamp(audit ?? 4, 0, 100), cancellationToken)), PilotJsonContext.Default.ResponseEnvelopeRemotePage));

        // The other way round: a window or the command line of this machine is connected to another one (RemoteCaller).
        app.MapGet(NodeWire.RemoteToRoute, async (string? node, string? name, HttpContext context, RemoteCaller caller, IHostApplicationLifetime lifetime) =>
        {
            // Before the rest: a program asks without an upgrade whether this computer is set up for it at all (OwnNodeWay).
            if (!caller.IsSetUp)
            {
                return No(StatusCodes.Status412PreconditionFailed, $"{context.RequestServices.GetRequiredService<NodeOptions>().Machine} is not signed in, or not registered with the relay");
            }
            if (context.Features.Get<IHttpUpgradeFeature>() is not { IsUpgradableRequest: true } upgrade)
            {
                return No(StatusCodes.Status426UpgradeRequired, $"this is asked for as an upgrade to {NodeWire.RemoteToProtocol}");
            }
            if (node is null || !LanPeerKey.TryParse(node, out var peer))
            {
                return No(StatusCodes.Status400BadRequest, "node is the key of the other computer");
            }
            using var either = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, lifetime.ApplicationStopping);
            try
            {
                await using var call = await caller.OpenAsync(peer, PlainText.Line(name ?? "the other computer", 60), either.Token);
                if (call.Connection is null)
                {
                    return No(StatusCodes.Status502BadGateway, call.Why ?? "it did not come about");
                }
                context.Response.Headers.Upgrade = NodeWire.RemoteToProtocol;
                await using var program = await upgrade.UpgradeAsync();
                await caller.PassOnAsync(call, program, either.Token);
            }
            catch (OperationCanceledException) when (either.IsCancellationRequested)
            {
                // It was found on this network meanwhile, or the program is gone.
            }
            return Results.Empty;

            static IResult No(int status, string why) =>
                Results.Json(ResponseEnvelope<CommandResult>.Fail(why, status), PilotJsonContext.Default.ResponseEnvelopeCommandResult, statusCode: status);
        });

        app.MapGet(NodeWire.RemoteAuditRoute, (long? before, int? take, string? search, string? only, RemoteAudit audit) =>
        {
            try
            {
                return only is null or RemoteAuditResults.Refused or RemoteAuditKinds.Change
                    ? Results.Json(ResponseEnvelope<RemoteAuditPage>.Ok(audit.Read(before, Math.Clamp(take ?? 100, 1, 1000), search, only)), PilotJsonContext.Default.ResponseEnvelopeRemoteAuditPage)
                    : Results.Json(ResponseEnvelope<RemoteAuditPage>.Fail($"only is {RemoteAuditResults.Refused} or {RemoteAuditKinds.Change}, not {only}", 400), PilotJsonContext.Default.ResponseEnvelopeRemoteAuditPage, statusCode: 400);
            }
            catch (RemoteAuditException ex)
            {
                return Results.Json(ResponseEnvelope<RemoteAuditPage>.Fail(ex.Message, 500), PilotJsonContext.Default.ResponseEnvelopeRemoteAuditPage, statusCode: 500);
            }
        });
    }
}
