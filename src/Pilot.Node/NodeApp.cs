using System.Globalization;
using System.Reflection;
using System.Text.Json;
using LAN.Lib;
using Pilot.Commands;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Remote;
using Pilot.Node.Sessions;
using Pilot.Node.Updates;

namespace Pilot.Node;

/// <summary>The node's host: Kestrel on the socket and nothing else, and the three routes of the wire.</summary>
public static partial class NodeApp
{
    /// <summary>
    /// Builds the node for the socket <paramref name="held"/> admits it to. The caller runs it, and keeps the lock until
    /// it has stopped.
    /// </summary>
    /// <param name="configure">Registers services last, over the node's own (a test's journal, its logging).</param>
    public static WebApplication Build(NodeOptions options, NodeLock held, Action<WebApplicationBuilder>? configure = null)
    {
        Directory.CreateDirectory(options.DataFolder);

        // No args: the command line is the node's own (NodeOptions), not configuration for the host to read.
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [], ContentRootPath = AppContext.BaseDirectory });
        // pilot's MCP server over loopback HTTP (#1385), on its own port: checked first, as a port another program holds would
        // fail the whole host; then the sessions stay on stdio.
        string? mcpTaken = null;
        // A local-only node binds nothing, so it has no port to name as taken either.
        var mcpWanted = options.McpPort > 0 && !options.LocalOnly;
        var mcpBound = mcpWanted && McpHttp.TryBind(options.McpPort, out mcpTaken);
        // Claude Code's HTTP hooks (#1811), the same way: a port another program holds is logged and skipped, never a failed host.
        string? hooksTaken = null;
        var hooksWanted = options.HooksPort > 0 && !options.LocalOnly;
        var hooksBound = hooksWanted && McpHttp.TryBind(options.HooksPort, out hooksTaken);
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            SealedLan.Listen(kestrel, options);
            kestrel.ListenOnNodeSocket(held);
            if (hooksBound)
            {
                kestrel.ListenForOwnUser(options.HooksPort);
            }
            if (mcpBound)
            {
                kestrel.ListenForOwnUser(options.McpPort);
            }
            // Where remote connections come out of the relay, once the person allows them. It binds no port.
            kestrel.Listen(RemoteEndPoint.Only);
            if (options.Lan)
            {
                // Every address, as a LAN client may come by any of this machine's: what it may do there is NodeLan's.
                // Node.Lib.Hosting binds nothing when the node is local-only, so that holds where the bind happens.
                if (!options.LanLoopbackOnly)
                {
                    NetworkBinds.Check($"the node's LAN port {options.LanPort}, every address");
                    kestrel.ListenOnNodeNetwork(options.LanPort, new LocalOnlyMode(options.LocalOnly));
                }
                else if (!options.LocalOnly)
                {
                    // A test node, or a node reached over SSH (lan-loopback): loopback only, and a loopback listener never asks the firewall.
                    kestrel.ListenLocalhost(options.LanPort);
                }
            }
        });
        var logWriter = AddLogging(builder, options);
        AddCore(builder, options);
        AddState(builder, options, logWriter);
        AddSessionBooks(builder, options);
        AddPlanes(builder, options, logWriter);
        AddPackages(builder, logWriter);
        AddFlights(builder, options);
        AddRepos(builder, options, logWriter);
        AddIdeas(builder, options, logWriter);
        AddNodePress(builder, logWriter);
        AddWakes(builder);
        AddInvestigator(builder, options, logWriter);
        AddWorkers(builder, options, logWriter);
        AddAdmission(builder, options);
        AddFailureInvestigations(builder, logWriter, options);
        AddLegs(builder);
        AddPrReviews(builder, logWriter);
        AddCommands(builder, options);
        AddRemote(builder, options);
        AddLegWatch(builder, logWriter);
        AddWatchtower(builder, logWriter);
        AddUsage(builder);
        AddMachine(builder, options);
        AddJobs(builder);
        AddCardSettler(builder);
        AddFlightAdvance(builder, logWriter);
        AddPrChecks(builder, logWriter);
        AddSummaries(builder, options, logWriter);
        AddScriptReview(builder, options, logWriter);
        AddUpdates(builder, options);
        AddSettings(builder, options);
        AddSessions(builder, options, logWriter);
        builder.Services.AddSingleton(services => new SessionLooks(ct => services.GetRequiredService<SessionTracker>().PollAsync(ct), services.GetRequiredService<ILogger<SessionLooks>>(), services.GetRequiredService<TimeProvider>()));
        builder.Services.AddSingleton(services => new McpCallers(OsProcessTable.Instance, LiveSessions(services), services.GetRequiredService<SessionLooks>()));
        builder.Services.AddSingleton(services => new McpHttp(options, services.GetRequiredService<NodeState>(), services.GetRequiredService<ILogger<McpHttp>>()) { Callers = services.GetRequiredService<McpCallers>() });
        // The guard's git call: bounded at 2 s and run off the request thread by HookHttp; a test replaces it.
        builder.Services.AddSingleton<MergeGuard.GitQuery>(MergeGuard.RunGit);
        builder.Services.AddSingleton<ShellLines>();
        builder.Services.AddSingleton(SearchPlaces.Real());
        builder.Services.AddSingleton(services =>
        {
            var tracker = services.GetRequiredService<SessionTracker>();
            var asks = new SessionAsks(services.GetRequiredService<HookBook>(), services.GetRequiredService<TimeProvider>(), SessionAsks.FileIn(options.DataFolder), logWriter)
            {
                IdsOf = id => services.GetRequiredService<NodeState>().Sessions().FirstOrDefault(r => r.SessionId == id || r.EarlierSessionIds?.Contains(id) == true)
                    is { } row ? [row.SessionId, .. row.EarlierSessionIds ?? []] : [id],
                Kick = tracker.Kick,
                IsWatchtower = id => services.GetRequiredService<Watchtower>().IsWatchtowerSession(id),
            };
            tracker.ListingApplied += asks.Looked;
            // One card per held ask (SessionAskCards).
            asks.Changed += change => services.GetRequiredService<SessionAskCards>().Changed(change);
            // A held request is answered as the node begins to stop, so its shutdown waits for none.
            services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.Register(asks.Stop);
            return asks;
        });
        builder.Services.AddSingleton(services => new SessionAskCards(services.GetRequiredService<NodeState>(), services.GetRequiredService<SessionAsks>(), services.GetRequiredService<TimeProvider>()));
        builder.Services.AddSingleton<HookHttp>();
        builder.Services.AddSingleton<IsOwnUsers>(OwnUserOnly.Asked);
        configure?.Invoke(builder);

        var app = builder.Build();
        var mcp = app.Services.GetRequiredService<McpHttp>();
        // Where others have an account on this computer nothing is pointed at the two ports: they are held for the sessions that began with them.
        mcp.Answers = mcpBound;
        mcp.Serving = mcpBound && !options.Shared;
        app.Services.GetRequiredService<HookHttp>().Serving = hooksBound && !options.Shared;
        if (options.Shared)
        {
            OffThePorts.Files(options, app.Services.GetRequiredService<HookHttp>(), app.Services.GetRequiredService<ILogger<OffThePorts>>());
        }
        if (mcpWanted && !mcpBound)
        {
            app.Services.GetRequiredService<ILogger<McpHttp>>().LogWarning("{Message}", McpHttp.TakenMessage(options.McpPort, mcpTaken));
        }
        if (mcpBound)
        {
            app.Services.GetRequiredService<ILogger<McpHttp>>().LogInformation("mcp: serving pilot's MCP server on {Url}", mcp.Url);
        }
        if (hooksWanted && !hooksBound)
        {
            app.Services.GetRequiredService<ILogger<HookHttp>>().LogWarning("hooks: loopback port {Port} is taken ({Reason}): the node serves no HTTP hooks, and the hooks stay on pilot-node hook", options.HooksPort, hooksTaken);
        }
        if (hooksBound)
        {
            app.Services.GetRequiredService<ILogger<HookHttp>>().LogInformation("hooks: serving Claude Code's HTTP hooks on 127.0.0.1:{Port}", options.HooksPort);
        }
        app.UseWebSockets();
        app.RestrictNodeSocketToItsOwner(held);
        // Around the gate, as it is mostly a refusal of the gate that leaves a body unread.
        app.UseNoReadingOn();
        app.UseRemoteGate();
        app.UseNodeAccessGate(LanPolicy);
        // Every request that got past the gate, counted by its caller before any route runs (commands, GETs, hooks, the stream's connect).
        app.UseCommandCallers();
        // Every gh call a route makes names the route as its outer caller (#1403).
        UseGhRouteScope(app);
        app.UseBodyRefusals();
        MapRoutes(app);
        return app;
    }

    /// <summary>The node's log: <c>logs/node.log</c> under its data folder, so a test node's lives in its temp folder.</summary>
    public static RollingLog NodeLog(NodeOptions options) => new("node", folder: Path.Combine(options.DataFolder, "logs"));

    /// <summary>
    /// What a request from the LAN may do: ask who the node is (<see cref="NodeInfo.Unpaired"/>), ask for a grant and read its
    /// ticket; and, with a grant, see everything (the sessions, the event stream and the rest) and send commands, which go out under what its machine is called. Hooks and the list of
    /// grants are this machine's alone. A request on the socket passes untouched: its owner is this machine's person.
    /// Node.Lib's gate applies it.
    /// <para>Which route is whose is said where the routes are mapped (<see cref="OpenRoutes"/>).</para>
    /// </summary>
    private static readonly NodeAccessPolicy LanPolicy = new NodeAccessPolicy
    {
        Classify = context => context.Features.Get<RemotePeer>() is not null ? RemoteGate.AccessOf(context.GetEndpoint())
            : OpenRoutes.AccessOf(context.GetEndpoint(), context.Connection.LocalPort, context.Connection.RemoteIpAddress, context.RequestServices.GetRequiredService<NodeOptions>()),
        MayCommand = async context =>
        {
            var lan = context.RequestServices.GetRequiredService<NodeLan>();
            if (await (HttpMethods.IsGet(context.Request.Method) ? lan.VerifyReadAsync(context) : lan.VerifyAsync(context)) is not { } grant)
            {
                return OpenRoutes.ToWhom(context.GetEndpoint()) is Callers.Proven && context.Features.Get<SealedPeer>() is not null;
            }
            context.Items[NodeLan.GrantNameKey] = lan.NameOf(grant);
            context.Items[NodeLan.GrantMachineKey] = grant.PeerKey?.ToString();
            return true;
        },
        RefuseAsync = (context, access) =>
        {
            var overSsh = context.RequestServices.GetRequiredService<NodeLan>().OverSshAlone;
            var why = access is not NodeRouteAccess.Command ? NodeWire.HereOnly
                : overSsh ? "another machine needs a grant to see this node and to command it: pilot nodes add <name> --ssh <user@host> asks this node's person for one"
                : "another machine needs a grant to see this node and to command it: pilot connect <host:port> asks this node's person for one";
            return Results.Json(ResponseEnvelope<CommandResult>.Fail(why, 403), PilotJsonContext.Default.ResponseEnvelopeCommandResult, statusCode: 403).ExecuteAsync(context);
        },
    };

    /// <summary>How long <c>GET /api/v1/sessions</c> waits for the tracker's first poll.</summary>
    private static readonly TimeSpan FirstPollBudget = TimeSpan.FromSeconds(10);

    // What is mapped on the app itself is this machine's alone. Everything that goes on here is read for a grant, as a command is made with one: the sessions and the stream say what is worked on, the
    // repos and their issues name this machine's folders, and a transcript is a session's words.
    private static void MapRoutes(WebApplication app)
    {
        var (toAnybody, toGranted, toHooks, toMcp) = (app.OpenTo(Callers.Anybody), app.OpenTo(Callers.Granted), app.OpenTo(Callers.Hooks), app.OpenTo(Callers.Mcp));

        // pilot's MCP server for the sessions the node starts (#1385): one JSON-RPC message a POST; a GET is the session's notice stream, held open until the client goes or the node stops.
        toMcp.MapPost(NodeWire.McpRoute, (HttpContext context, McpHttp mcp) => mcp.AnswerAsync(context, context.RequestAborted));
        toMcp.MapGet(NodeWire.McpRoute, async (HttpContext context, McpHttp mcp, IHostApplicationLifetime lifetime) =>
        {
            using var ends = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, lifetime.ApplicationStopping);
            return await mcp.StreamAsync(context, ends.Token);
        });

        // The desktop cat's tools for the watchtower (PIL1385): one JSON-RPC message a POST, served to the watchtower's token alone; a GET is refused (405), the cat's tools send no notices.
        toMcp.MapPost(NodeWire.McpBuddyRoute, (HttpContext context, McpHttp mcp) => mcp.AnswerBuddyAsync(context, context.RequestAborted));
        toMcp.MapGet(NodeWire.McpBuddyRoute, () => Results.StatusCode(StatusCodes.Status405MethodNotAllowed));
        // Nor does a client end its session here, which MCP has a DELETE for, and a 405 where there is none.
        toMcp.MapDelete(NodeWire.McpRoute, () => Results.StatusCode(StatusCodes.Status405MethodNotAllowed));
        toMcp.MapDelete(NodeWire.McpBuddyRoute, () => Results.StatusCode(StatusCodes.Status405MethodNotAllowed));

        // A hook's stdin, forwarded by `pilot-node hook` over the socket, or posted by Claude Code's HTTP hook on the hooks port (#1811).
        toHooks.MapPost(NodeWire.HooksRoute, (HttpContext context, HookHttp hooks) => hooks.AnswerAsync(context, context.RequestAborted));

        toHooks.MapPost(NodeWire.HooksGuardRoute, (HttpContext context, HookHttp hooks) => hooks.GuardAsync(context, context.RequestAborted));

        var startedAt = DateTimeOffset.UtcNow;
        var version = typeof(NodeApp).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";

        // For whoever wants to pair with it: without a grant it says no more than that takes.
        toAnybody.MapGet(NodeWire.NodeRoute, async (HttpContext context, NodeOptions options, NodeLan lan, NodeState state, RoleModels models, Watchtower watchtower, AdmissionGate slots, NodeTraffic traffic, SendTimings timings, CommandTimings commandTimings, Func<NodeHeapRow> heap, RebootPrep reboot, JobRunner jobRunner, CiCountReader ciReader, CiReservations ciReservations, TimeProvider timeProvider, IServiceProvider services) => Results.Json(
            ResponseEnvelope<NodeInfo>.Ok(NodeLan.IsRemote(context) && await lan.VerifyAsync(context) is null ? lan.OpenInfo() : context.Features.Get<RemotePeer>() is not null ? lan.OpenInfo() with
            {
                // Over a remote connection: which node it is and how its watch stands. Nobody pairs with it that way, and what it has on this machine is not told.
                Unpaired = false, CanPair = false, LanPort = null, Version = version, StartedAt = startedAt, Stream = state.Stream, Autopilot = models.Autopilot, Watchtower = watchtower.Health(),
            } : new NodeInfo
            {
                WireVersion = NodeWire.Version,
                Version = version,
                MachineName = Environment.MachineName,
                MachinePrefix = options.Machine,
                ProcessId = Environment.ProcessId,
                StartedAt = startedAt,
                DataFolder = options.DataFolder,
                SocketPath = options.SocketPath,
                Stream = state.Stream,
                Maintenance = models.Maintenance,
                Labels = NodeLabels.Say(models.Labels),
                Taints = NodeLabels.Say(models.Taints),
                Reboot = reboot.Headline,
                RebootRequest = reboot.Row(),
                Autopilot = models.Autopilot,
                AcceptsFleetFlights = models.AcceptsFleetFlights,
                Account = state.Usage()?.Account,
                CanRunGui = jobRunner.GuiWhy() is null,
                GuiReason = jobRunner.GuiWhy(),
                Watchtower = watchtower.Health(),
                OpusCap = models.OpusCap,
                OneFlightPerRepo = models.OneFlightPerRepo,
                Ranges = models.Ranges(),
                CountedSessions = slots.Publish().Counted,
                Leases = slots.Fleet.Leases() is { Length: > 0 } leases ? leases : null,
                Traffic = traffic.LastHourRow(),
                // The node's own count, and GitHub's word on what is left of the account's budget (#1403).
                GhCalls = GhStatusLine(traffic),
                CiCapacity = jobRunner.AutoJobs ? ciReader.Latest is { } ciCount ? Flights.CiCapacity.Line(ciCount, timeProvider.GetUtcNow(), models.FlightCiJobs, ciReservations.ReservedJobs) : null : null,
                SendTimings = timings.Rows(),
                CommandTimings = commandTimings.Rows(),
                Heap = heap(),
                Tunnels = services.GetService<SshTunnels>()?.Rows(),
                CanPair = options.Lan,
                LanPort = lan.Port,
            }),
            PilotJsonContext.Default.ResponseEnvelopeNodeInfo)).OpenRemotely("Asked which computer this is");

        // Answers once the tracker's first poll is done, so a client asking right after starting the node gets every
        // session, not the first few a poll had put; a poll that never ends leaves it the rows there are after 10 s.
        toGranted.MapGet(NodeWire.SessionsRoute, async (HttpContext context, NodeState state, SessionTracker tracker, CancellationToken cancellationToken) =>
        {
            try
            {
                await tracker.FirstPoll.WaitAsync(FirstPollBudget, cancellationToken);
            }
            catch (TimeoutException)
            {
            }
            return Results.Json(ResponseEnvelope<SessionRow[]>.Ok(context.Features.Get<RemotePeer>() is null ? state.Sessions() : [.. state.SessionsInPlay().Select(NodeState.ForDevice)]), PilotJsonContext.Default.ResponseEnvelopeSessionRowArray);
        }).OpenRemotely("Viewed the sessions");

        toGranted.MapGet(NodeWire.EventsRoute, async (HttpContext context, EventHub hub, IHostApplicationLifetime lifetime) =>
        {
            if (!context.WebSockets.IsWebSocketRequest)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await context.Response.WriteAsync("The event stream is a WebSocket");
                return;
            }

            long? since = null;
            if (context.Request.Query["since"] is { Count: > 0 } sinceValue)
            {
                if (!long.TryParse(sinceValue.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n))
                {
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    await context.Response.WriteAsync("since is the number of the last event applied");
                    return;
                }
                since = n;
            }
            var stream = context.Request.Query["stream"].ToString();
            var scope = context.Request.Query["scope"].ToString();
            var kind = context.Request.Query["client"].ToString();

            // Packed for a device that is connected remotely. What is called dangerous about it: whoever sees only how long the messages are, as the relay does, and can have words of their own put beside a secret over and over,
            // may guess that secret. The live view has none for a device to begin with (NodeState.ForDevice).
            using var socket = await context.WebSockets.AcceptWebSocketAsync(new WebSocketAcceptContext { DangerousEnableCompression = context.Features.Get<RemotePeer>() is not null });
            using var stopping = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, lifetime.ApplicationStopping);
            await hub.ServeAsync(socket, since, stream is { Length: > 0 } ? stream : null, stopping.Token, scope, kind, NodeLan.IsRemote(context), context.Features.Get<RemotePeer>()?.Name, context.Items[NodeLan.GrantMachineKey] as string);
        }).OpenRemotely("Opened the live view of flights, cards and sessions");

        MapGrantRoutes(app);
        MapRemoteRoutes(app);

        // Who speaks, for a program of this machine whose command goes to another machine's node: this one can look at it, that one cannot.
        app.MapGet(NodeWire.CallerRoute, (HttpContext context, CallerChain callers) =>
            Results.Json(ResponseEnvelope<CallerInfo>.Ok(new CallerInfo { Agent = callers.Look(context) is not null }), PilotJsonContext.Default.ResponseEnvelopeCallerInfo));

        // A session's transcript, for the transcript page: by its row, read on from where the last read stopped; with
        // ?agent=, one of its subagents', named only as the row lists them.
        toGranted.MapGet(NodeWire.TranscriptPattern, (string id, int? after, string? agent, NodeState state, TranscriptBook transcripts) =>
            state.Sessions().FirstOrDefault(r => r.Id == id) is not { } row
                ? Results.Json(ResponseEnvelope<TranscriptPage>.Fail($"There is no session {id}", 404), PilotJsonContext.Default.ResponseEnvelopeTranscriptPage, statusCode: 404)
                : agent is not null && row.Subagents?.Any(s => s.Id == agent) != true
                    ? Results.Json(ResponseEnvelope<TranscriptPage>.Fail($"{row.Name} has no subagent {agent}", 404), PilotJsonContext.Default.ResponseEnvelopeTranscriptPage, statusCode: 404)
                : transcripts.Read(row.SessionId, after ?? -1, agent) is { } page
                    ? Results.Json(ResponseEnvelope<TranscriptPage>.Ok(page), PilotJsonContext.Default.ResponseEnvelopeTranscriptPage)
                    : Results.Json(ResponseEnvelope<TranscriptPage>.Fail($"{row.Name} has no transcript yet", 404), PilotJsonContext.Default.ResponseEnvelopeTranscriptPage, statusCode: 404));

        // The copy of an image an artifact names, as the file; the artifact (a leg's or a session's) says whose it is.
        IdeaImageRoutes.Map(toGranted);
        toGranted.MapGet(NodeWire.AttachmentPattern, async (string id, NodeState state, Attachments attachments, RepoCatalog repos, IGitHub github, CancellationToken cancellationToken) =>
        {
            using var ghScope = Pilot.Node.Flights.GhCallCounter.Scope("NodeApp.Attachment");
            var found = state.Flights().SelectMany(f => state.Legs(f.Code).SelectMany(l => l.Artifacts).Select(a => (Owner: f.Code, Artifact: a)))
                .Concat(state.Sessions().SelectMany(s => (s.Artifacts ?? []).Select(a => (Owner: s.Id, Artifact: a))))
                .FirstOrDefault(x => x.Artifact?.Attachment == id);
            if (found.Artifact?.AttachmentExt is not { } ext || attachments.PathOf(found.Owner, id, ext) is not { } path || !File.Exists(path))
            {
                return await IdeaImageRoutes.ServeAsync(id, state, attachments, repos, github, cancellationToken);
            }
            return Results.File(path, Attachments.ContentType(ext));
        });

        // The conversation with the watchtower as one feed, across every watchtower there has been, read on from where the last read stopped.
        toGranted.MapGet(NodeWire.ChatRoute, (int? after, WatchtowerChat chat) =>
            Results.Json(ResponseEnvelope<ChatPage>.Ok(chat.Page(after ?? -1)), PilotJsonContext.Default.ResponseEnvelopeChatPage)).OpenRemotely("Read the chat with the watchtower");

        // What the token ledger says was spent over a window (5h, today, week): pilot spend, here and from a paired machine (#2023). The four spend routes read one
        // ledger, so a window on another node is not left half filled.
        toGranted.MapGet(NodeWire.SpendRoute, (string? window, SpendLedger ledger, NodeState state, TimeProvider time, NodeOptions options) =>
            ledger.Report(window ?? "today", time.GetUtcNow(), time.LocalTimeZone, state.Usage()) is { } report
                ? Results.Json(ResponseEnvelope<SpendReport>.Ok(report with { Bench = Flights.BenchSpend.For(state.Jobs(), NodeSettings.Read(options.SettingsFile), time.GetUtcNow()) }), PilotJsonContext.Default.ResponseEnvelopeSpendReport)
                : Results.Json(ResponseEnvelope<SpendReport>.Fail($"There is no window {window}; use {string.Join(", ", SpendWindows.Names)}", 400), PilotJsonContext.Default.ResponseEnvelopeSpendReport, statusCode: 400));

        // The end of this node's own rolling logs, read from its data folder: pilot logs, here and from a paired machine (#2023). Only in this answer, never in the snapshot.
        toGranted.MapGet(NodeWire.LogsRoute, async (string? which, string? tail, NodeOptions options, CancellationToken cancellationToken) =>
        {
            var lines = NodeLogs.DefaultTail;
            var wrong = which is not null && !NodeLogs.Names.Contains(which) ? $"which is {string.Join(" or ", NodeLogs.Names)}, not {which}"
                : tail is not null && !(int.TryParse(tail, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out lines) && lines >= 1) ? $"tail is a number of lines, 1 or more, not {tail}"
                : null;
            return wrong is not null
                ? Results.Json(ResponseEnvelope<NodeLogs>.Fail(wrong, 400), PilotJsonContext.Default.ResponseEnvelopeNodeLogs, statusCode: 400)
                : Results.Json(ResponseEnvelope<NodeLogs>.Ok(new NodeLogs
                {
                    Machine = options.Machine,
                    Logs = await LogTail.ReadAsync(which is null ? NodeLogs.Names : [which], lines, Path.Combine(options.DataFolder, "logs"), cancellationToken),
                }), PilotJsonContext.Default.ResponseEnvelopeNodeLogs);
        });

        // The black box's decisions, oldest first: pilot decisions, open to a paired machine as spend is.
        toGranted.MapGet(NodeWire.DecisionsRoute, (HttpContext context, string? flight, string? kind, string? since, NodeState state) =>
            since is { Length: > 0 } && !DateTimeOffset.TryParse(since, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeLocal, out _)
                ? Results.Json(ResponseEnvelope<DecisionReport>.Fail($"since is a time, not {since}", 400), PilotJsonContext.Default.ResponseEnvelopeDecisionReport, statusCode: 400)
                : Results.Json(ResponseEnvelope<DecisionReport>.Ok(new DecisionReport
                {
                    // Over a remote connection the last ones: it is no way to take the whole book along.
                    Decisions = [.. state.Decisions(flight, kind, since is { Length: > 0 } ? DateTimeOffset.Parse(since, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeLocal) : null)
                        // What was decided on a card of this machine only stays here, as on the live view.
                        .Where(d => !d.ThisMachineOnly || !NodeLan.IsRemote(context))
                        .TakeLast(context.Features.Get<RemotePeer>() is null ? int.MaxValue : 200)],
                }), PilotJsonContext.Default.ResponseEnvelopeDecisionReport)).OpenRemotely("Viewed the decisions");

        // What of that was spent for nothing kept: pilot spend --waste.
        toGranted.MapGet(NodeWire.SpendWasteRoute, (string? window, SpendLedger ledger, NodeState state, TimeProvider time) =>
            ledger.Waste(window ?? "today", time.GetUtcNow(), time.LocalTimeZone, state.Usage()) is { } waste
                ? Results.Json(ResponseEnvelope<SpendWasteReport>.Ok(waste), PilotJsonContext.Default.ResponseEnvelopeSpendWasteReport)
                : Results.Json(ResponseEnvelope<SpendWasteReport>.Fail($"There is no window {window}; use {string.Join(", ", SpendWindows.Names)}", 400), PilotJsonContext.Default.ResponseEnvelopeSpendWasteReport, statusCode: 400));

        // One flight's spend so far, per leg and round: the flight's page.
        toGranted.MapGet(NodeWire.SpendFlightRoute, (string? code, SpendLedger ledger, TimeProvider time) =>
            !string.IsNullOrWhiteSpace(code)
                ? Results.Json(ResponseEnvelope<SpendFlightReport>.Ok(ledger.FlightReport(code, time.GetUtcNow()) ?? new SpendFlightReport { Flight = code, From = time.GetUtcNow(), To = time.GetUtcNow(), Messages = 0, Tokens = 0, Weighted = 0, Legs = [] }), PilotJsonContext.Default.ResponseEnvelopeSpendFlightReport)
                : Results.Json(ResponseEnvelope<SpendFlightReport>.Fail("Give a flight code: ?code=PIL515", 400), PilotJsonContext.Default.ResponseEnvelopeSpendFlightReport, statusCode: 400));

        // Every flight's tokens so far in one read: the Flights page's rows, kept current between snapshots.
        toGranted.MapGet(NodeWire.SpendTokensRoute, (SpendLedger ledger) =>
            Results.Json(ResponseEnvelope<Dictionary<string, long>>.Ok(new Dictionary<string, long>(ledger.TokensByFlight(), StringComparer.OrdinalIgnoreCase)), PilotJsonContext.Default.ResponseEnvelopeDictionaryStringInt64));

        // A job's output, its end, for the Background tasks page; the whole is in its log, on this machine.
        // With its pid, the process tree under it and, when its wrapper has exited while a process it started holds it, that fact.
        // With ?all=1 its whole output instead (bounded), optionally only the lines matching ?grep=<regex> with ?context=<n> around each.
        // A job the node took out of its live state (#2038) is found here too: FindJob reads its row from the disk, where its log is.
        // A device that is connected remotely gets the jobs that it asked for, and is told of no other.
        static JobRow? JobFor(HttpContext http, NodeState state, string id) =>
            state.FindJob(id) is { } job && (http.Features.Get<RemotePeer>() is null || RemoteRules.IsOf(job, http.Items[NodeLan.GrantMachineKey] as string)) ? job : null;
        toGranted.MapGet(NodeWire.JobPattern, (HttpContext http, string id, NodeState state) =>
            JobFor(http, state, id) is { } job
                ? Results.Json(ResponseEnvelope<JobRow>.Ok(job), PilotJsonContext.Default.ResponseEnvelopeJobRow)
                : Results.Json(ResponseEnvelope<JobRow>.Fail($"There is no job {id}", 404), PilotJsonContext.Default.ResponseEnvelopeJobRow, statusCode: 404)).OpenRemotely("Viewed a job of its own");
        toGranted.MapGet(NodeWire.JobLogPattern, (HttpContext http, string id, string? all, string? grep, int? context, NodeState state, JobRunner jobs) =>
        {
            if (JobFor(http, state, id) is not { } job)
            {
                return Results.Json(ResponseEnvelope<JobLog>.Fail($"There is no job {id}", 404), PilotJsonContext.Default.ResponseEnvelopeJobLog, statusCode: 404);
            }
            // A mirror row has no log on this node: the job runs on its peer, where its log is.
            if (job.IsMirror)
            {
                return Results.Json(ResponseEnvelope<JobLog>.Fail($"Job {id} runs {job.RunsOn}: its log is there, read it with pilot job {job.RemoteId} log --node {job.Node}", 409), PilotJsonContext.Default.ResponseEnvelopeJobLog, statusCode: 409);
            }
            if (all is null && grep is null)
            {
                return Results.Json(ResponseEnvelope<JobLog>.Ok(jobs.Describe(job, JobLogs.Tail(job.LogPath) ?? new JobLog { Lines = [], Length = 0 })), PilotJsonContext.Default.ResponseEnvelopeJobLog);
            }
            System.Text.RegularExpressions.Regex? pattern = null;
            if (grep is { Length: > 0 })
            {
                try
                {
                    pattern = new System.Text.RegularExpressions.Regex(grep, System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
                }
                catch (ArgumentException ex)
                {
                    return Results.Json(ResponseEnvelope<JobLog>.Fail($"--grep {grep} is not a regular expression: {ex.Message}", 400), PilotJsonContext.Default.ResponseEnvelopeJobLog, statusCode: 400);
                }
            }
            try
            {
                return Results.Json(ResponseEnvelope<JobLog>.Ok(JobLogs.Read(job.LogPath, pattern, context ?? 0) ?? new JobLog { Lines = [], Length = 0 }), PilotJsonContext.Default.ResponseEnvelopeJobLog);
            }
            catch (System.Text.RegularExpressions.RegexMatchTimeoutException)
            {
                return Results.Json(ResponseEnvelope<JobLog>.Fail($"--grep {grep} took too long to match; make it simpler", 400), PilotJsonContext.Default.ResponseEnvelopeJobLog, statusCode: 400);
            }
        }).OpenRemotely("Read the output of a job of its own");

        // One file a job left in its artifacts directory; a name that is not a plain file of that folder is refused.
        toGranted.MapGet(NodeWire.JobArtifactPattern, (string id, string name, NodeState state) =>
        {
            if (state.FindJob(id) is not { } job)
            {
                return Results.NotFound();
            }
            return JobArtifacts.Resolve(JobRunner.ArtifactsOf(job), name) is { } path
                ? Results.File(path, Attachments.ContentType(Path.GetExtension(name).TrimStart('.').ToLowerInvariant()))
                : Results.BadRequest();
        });

        // The settings and setup checks are read by a paired machine too (#2023): a secret's row says only that it is set. Changing them stays this machine's (Standing).
        // Then the new-flight wizard's reads: the repos a flight can be made in, and a repo's open issues (through gh).
        toGranted.MapGet(NodeWire.SettingsRoute, async (NodeSettingsCommands settings, CancellationToken cancellationToken) =>
            Results.Json(ResponseEnvelope<SettingsPage>.Ok(await settings.PageAsync(cancellationToken)), PilotJsonContext.Default.ResponseEnvelopeSettingsPage));
        // The setup checks run programs (netsh, gh): their own route, cached with the time they were measured, and at once as last measured where a page asks for those that are held.
        toGranted.MapGet(NodeWire.SettingsChecksRoute, async (NodeSettingsCommands settings, bool? refresh, string? only, bool? held, CancellationToken cancellationToken) =>
            Results.Json(ResponseEnvelope<SetupChecks>.Ok(held == true ? settings.HeldChecks() : await settings.SetupChecksAsync(refresh ?? false, cancellationToken, only)), PilotJsonContext.Default.ResponseEnvelopeSetupChecks));
        toGranted.MapGet(NodeWire.ReposRoute, (RepoCatalog repos) =>
            Results.Json(ResponseEnvelope<RepoInfo[]>.Ok(repos.Repos()), PilotJsonContext.Default.ResponseEnvelopeRepoInfoArray));
        toGranted.MapGet(NodeWire.RepoStatusRoute, async (RepoWatch watch, bool? refresh, CancellationToken cancellationToken) =>
            Results.Json(ResponseEnvelope<RepoStatus[]>.Ok(await watch.StatusAsync(refresh ?? false, cancellationToken)), PilotJsonContext.Default.ResponseEnvelopeRepoStatusArray));
        // This node's last whole GitHub read of the repos asked, for a granted peer to take instead of reading them again (#1503); changes and journals nothing.
        toGranted.MapGet(NodeWire.RepoGitHubReadsRoute, (RepoWatch watch, string? repos) =>
            Results.Json(ResponseEnvelope<RepoGitHubRead[]>.Ok(watch.RawReadsOf((repos ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries))), PilotJsonContext.Default.ResponseEnvelopeRepoGitHubReadArray));
        toGranted.MapGet(NodeWire.IssuesRoute, async (string? path, IGitHub github, CancellationToken cancellationToken) =>
        {
            using var ghScope = Pilot.Node.Flights.GhCallCounter.Scope("NodeApp.Issues");
            if (path is not { Length: > 0 } || !Directory.Exists(path))
            {
                return Results.Json(ResponseEnvelope<IssueInfo[]>.Fail("path names no checkout on this machine"), PilotJsonContext.Default.ResponseEnvelopeIssueInfoArray, statusCode: 400);
            }
            try
            {
                return Results.Json(ResponseEnvelope<IssueInfo[]>.Ok(await github.IssuesAsync(path, cancellationToken)), PilotJsonContext.Default.ResponseEnvelopeIssueInfoArray);
            }
            catch (FlightException ex)
            {
                return Results.Json(ResponseEnvelope<IssueInfo[]>.Fail(ex.Message, 502), PilotJsonContext.Default.ResponseEnvelopeIssueInfoArray, statusCode: 502);
            }
        });

        // Read by hand rather than bound, so a body that is not a command gets the envelope like any other refusal.
        toGranted.MapPost(NodeWire.CommandsRoute, async (HttpContext context, NodeState state, NodeCommands commands, CallerChain callers, RunningCommands running, IHostApplicationLifetime lifetime, ILogger<NodeCommands> logger) =>
        {
            CommandRequest? command;
            try
            {
                command = await JsonSerializer.DeserializeAsync(context.Request.Body, PilotJsonContext.Default.CommandRequest, context.RequestAborted);
            }
            catch (JsonException ex)
            {
                return Refuse($"The body is not a command: {ex.Message}");
            }

            if (command is null || string.IsNullOrWhiteSpace(command.Verb) || string.IsNullOrWhiteSpace(command.Target) || string.IsNullOrWhiteSpace(command.Who))
            {
                return Refuse("A command needs a verb, a target and who sends it");
            }

            // From the LAN, under its grant: named by it, so it can pass for nobody here (the watchtower least). Whether an assistant sent it is the other machine's to say, and stays as it says it
            // (Standing.Of). What no other machine may do is refused where the command runs, by hand and by a card's button alike (Standing.IsForThisMachineOnly).
            if (context.Items[NodeLan.GrantNameKey] is string grant)
            {
                var from = context.Features.Get<RemotePeer>()?.Name;
                command = command with { Who = from is null ? $"{grant}/{command.Who}" : RemoteWho.Of(from, command.Who), Grant = grant, Machine = context.Items[NodeLan.GrantMachineKey] as string, Remote = from };
            }
            // From this machine: before anybody counts as its person, the process is looked at.
            else if (Standing.AsksWhoSpeaks(command))
            {
                command = await callers.AsSeenAsync(command, context, context.RequestAborted);
            }

            // A say takes seconds and runs off the state's lock. It is not cut short when its client goes: a session
            // stopped and never resumed would be worse than a result nobody reads, which the stream carries anyway.
            // A flight verb runs git, off the lock too, and is not cut short either: a half-made worktree helps nobody.
            // The reply is always an envelope: a handler that throws is a 500 naming the verb and the error (ASP.NET would answer
            // 500 with no body, which a client could only call a crash), and one that outlasts the reply deadline is answered
            // queued (Waiting) while it goes on, its outcome following on the stream.
            // Whether it comes from a machine of the fleet goes along, for what those alone do together.
            command = command with { OfFleet = context.RequestServices.GetRequiredService<NodeLan>().IsOfFleet(context) };
            // Over a remote connection (#774): it has its line in the audit log before it runs, or it does not run, and what comes of it is written there too, however long it takes.
            Func<Task<CommandResult>, Task>? settle = null;
            if (context.Features.Get<RemotePeer>() is { } device)
            {
                var remotely = context.RequestServices.GetRequiredService<RemoteAccess>();
                var taken = remotely.Take(device, command, context.Request.Headers[RemoteStart.TicketHeader]);
                RemoteGate.SaysItself(context);
                if (taken.Refused is { } refused)
                {
                    if (taken.Status == StatusCodes.Status503ServiceUnavailable)
                    {
                        RemoteGate.EndAfterThis(context);
                    }
                    return Results.Json(ResponseEnvelope<CommandResult>.Fail(refused, taken.Status), PilotJsonContext.Default.ResponseEnvelopeCommandResult, statusCode: taken.Status);
                }
                // What is the person's alone is not done now: they are asked here, and what they say comes on the live view.
                if (taken.Waits is { } waits)
                {
                    return Answer(remotely.Approvals.Ask(device, command, taken.No, waits));
                }
                command = taken.Command;
                settle = ran => remotely.SettleAsync(device, taken, ran);
            }
            var run = commands.RunAsync(command, lifetime.ApplicationStopping);
            _ = settle?.Invoke(run);
            try
            {
                await Task.WhenAny(run, Task.Delay(commands.ReplyDeadline, lifetime.ApplicationStopping));
                // The node's stop ends that wait too, and is no reply deadline (#2126): the command gets a moment to end with its own result,
                // and a resume it has begun the time the stop waits for resumes.
                if (!run.IsCompleted && lifetime.ApplicationStopping.IsCancellationRequested
                    && await running.AtStopAsync(command, run, state) is { } cutOff)
                {
                    return Answer(cutOff);
                }
                if (!run.IsCompleted)
                {
                    _ = run.ContinueWith(t => logger.LogError(t.Exception, "{Verb} {Target} failed after its reply deadline", command.Verb, command.Target), TaskContinuationOptions.OnlyOnFaulted);
                    // A finish's wait is its check being rerun, recorded on the leg (pilot status shows it, with since when): its worker has
                    // nothing to check or retry, the node tells it the outcome (pilot #487).
                    var after = $"still running after {commands.ReplyDeadline.TotalSeconds:0} s; its outcome follows on the stream";
                    var waiting = state.Complete(command, null, waiting: command.Verb == Verbs.FinishLeg
                        ? $"{after}; the leg's check is rerunning (pilot status shows since when); end your turn: the node tells you the outcome"
                        : $"{after}, check pilot status");
                    return Results.Json(ResponseEnvelope<CommandResult>.Ok(waiting), PilotJsonContext.Default.ResponseEnvelopeCommandResult, statusCode: 202);
                }
                var result = await run;
                return result.Ok
                    ? Results.Json(ResponseEnvelope<CommandResult>.Ok(result), PilotJsonContext.Default.ResponseEnvelopeCommandResult)
                    : Results.Json(ResponseEnvelope<CommandResult>.Fail(result.Error ?? "refused", 400, result), PilotJsonContext.Default.ResponseEnvelopeCommandResult, statusCode: 400);
            }
            catch (OperationCanceledException) when (lifetime.ApplicationStopping.IsCancellationRequested)
            {
                return Answer(await running.AfterStopAsync(command, state));
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "{Verb} {Target} threw", command.Verb, command.Target);
                var failed = state.Complete(command, $"{command.Verb} failed on the node: {ex.GetType().Name}: {ex.Message}");
                return Results.Json(ResponseEnvelope<CommandResult>.Fail(failed.Error ?? $"{command.Verb} failed on the node", 500, failed), PilotJsonContext.Default.ResponseEnvelopeCommandResult, statusCode: 500);
            }
        }).OpenRemotely(RemoteGate.Commands);
    }

    // What a command came to as the node stopped: cut off, refused with 503; carried on by the next node (a finish's check, a say's words),
    // accepted as any waiting one is; or, for a retry of one that ended by itself, that one's own result.
    private static IResult Answer(CommandResult result)
    {
        var status = result.Ok ? (result.Waiting is null ? 200 : 202) : result.Way == RefusalWays.CutOff ? 503 : 400;
        return Results.Json(result.Ok ? ResponseEnvelope<CommandResult>.Ok(result) : ResponseEnvelope<CommandResult>.Fail(result.Error ?? "refused", status, result),
            PilotJsonContext.Default.ResponseEnvelopeCommandResult, statusCode: status);
    }

    /// <summary>Whether <paramref name="command"/> is <c>set node maintenance on|off</c>, the one setting a LAN grant may change.</summary>
    internal static bool MaintenanceSwitch(CommandRequest command) =>
        command.Verb == Verbs.Set && command.Args is [{ } key, { } value] && key.Trim().Equals(NodeSettings.MaintenanceKey, StringComparison.OrdinalIgnoreCase)
        && value.Trim().ToLowerInvariant() is "on" or "off";

    private static void MapGrantRoutes(WebApplication app)
    {
        var toAnybody = app.OpenTo(Callers.Anybody);
        toAnybody.MapPost(NodeWire.GrantsRoute, async (HttpContext context, NodeLan lan) =>
        {
            GrantRequest? ask;
            try
            {
                ask = await JsonSerializer.DeserializeAsync(context.Request.Body, PilotJsonContext.Default.GrantRequest, context.RequestAborted);
            }
            catch (JsonException ex)
            {
                return Results.Json(ResponseEnvelope<GrantTicket>.Fail($"The body is not an ask: {ex.Message}"), PilotJsonContext.Default.ResponseEnvelopeGrantTicket, statusCode: 400);
            }
            // An ask is for a pairing. One from an older pilot, which may be for a token, is told the same whatever it is for.
            return Ticket(ask?.Wire >= NodeWire.PairsByTyping ? await lan.AskPairingAsync(ask.Name, ask.BothWays == true, context.RequestAborted)
                : ResponseEnvelope<GrantTicket>.Fail(NodeLan.PairsByTyping, 409));
        });
        toAnybody.MapPost(NodeWire.GrantKeyPattern, async (string id, HttpContext context, NodeLan lan) =>
            Ticket(await ReadAsync(context, PilotJsonContext.Default.PairingKey) is { } shown ? await OneAtATimeAsync(() => lan.ShowKey(id, shown.Key), context.RequestAborted)
                : ResponseEnvelope<GrantTicket>.Fail("The body is no key")));
        toAnybody.MapGet(NodeWire.GrantsRoute + "/{id}", (string id, NodeLan lan) => Ticket(ResponseEnvelope<GrantTicket>.Ok(lan.Ticket(id))));
        // It has no grant yet: this is what gives it one, when its code was typed here.
        app.OpenTo(Callers.Proven).MapPost(NodeWire.PairBackRoute, async (HttpContext context, NodeLan lan) =>
        {
            var kept = await ReadAsync(context, PilotJsonContext.Default.PairBack) is { } back
                ? await lan.FinishAsync(context.Features.Get<SealedPeer>()?.Key, context.Connection.RemoteIpAddress, back, context.RequestAborted)
                : ResponseEnvelope<PairedBack>.Fail("The end of a pairing needs the ask it ends, and what the asker's machine is called");
            return Results.Json(kept, PilotJsonContext.Default.ResponseEnvelopePairedBack, statusCode: kept.Success ? StatusCodes.Status200OK : kept.StatusCode);
        }).ReadsAtMost(OpenRoutes.MostInAsk);
        // Not only for those that are let in: one that was taken out has no grant any more, and is told so here.
        app.OpenTo(Callers.Proven).MapPost(NodeWire.FleetRoute, async (HttpContext context, NodeLan lan) =>
        {
            var word = await lan.AnswerFleetAsync(context.Features.Get<SealedPeer>()?.Key, context.Connection.RemoteIpAddress is { } from && System.Net.IPAddress.IsLoopback(from),
                () => ReadAsync(context, PilotJsonContext.Default.FleetWord), context.RequestAborted);
            return Results.Json(word, PilotJsonContext.Default.ResponseEnvelopeFleetWord, statusCode: word.Success ? StatusCodes.Status200OK : word.StatusCode);
        }).ReadsAtMost(FleetRoll.MostInWord);
        app.MapGet(NodeWire.GrantsRoute, async (NodeLan lan, CancellationToken cancellationToken) =>
            Results.Json(ResponseEnvelope<GrantInfo[]>.Ok(await lan.GrantsAsync(cancellationToken)), PilotJsonContext.Default.ResponseEnvelopeGrantInfoArray));
    }

    private static readonly SemaphoreSlim OneKey = new(1, 1);

    // To check a key costs a few milliseconds of a core, for whoever sends one, and one ask waits at a time: so its key has no need of more than one core.
    private static async Task<ResponseEnvelope<GrantTicket>> OneAtATimeAsync(Func<ResponseEnvelope<GrantTicket>> check, CancellationToken cancellationToken)
    {
        await OneKey.WaitAsync(cancellationToken);
        try
        {
            return check();
        }
        finally
        {
            OneKey.Release();
        }
    }

    private static IResult Ticket(ResponseEnvelope<GrantTicket> ticket) =>
        Results.Json(ticket, PilotJsonContext.Default.ResponseEnvelopeGrantTicket, statusCode: ticket.Success ? StatusCodes.Status200OK : ticket.StatusCode);

    /// <summary>A request's body, or null when it is none of its kind.</summary>
    private static async Task<T?> ReadAsync<T>(HttpContext context, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type) where T : class
    {
        try
        {
            return await JsonSerializer.DeserializeAsync(context.Request.Body, type, context.RequestAborted);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static IResult Refuse(string error) =>
        Results.Json(ResponseEnvelope<CommandResult>.Fail(error), PilotJsonContext.Default.ResponseEnvelopeCommandResult, statusCode: 400);
}

/// <summary>Says the node's start (version, socket, data folder, LAN port) and its stop in <c>logs/node.log</c> (pilot #416), and keeps the run record (#1377).</summary>
internal sealed class NodeLifecycleLog(NodeOptions options, RollingLog log, IServiceProvider services) : IHostedService
{
    public const string DownKind = "node-down";
    public const string MachineRestartKind = "machine-restart";
    public const string JobKind = "node-in-job";
    public const string RestartLoopKind = "node-restart-loop";

    public Task StartAsync(CancellationToken cancellationToken)
    {
        var exit = NodeExitRecord.For(options.DataFolder);
        if (!exit.Begun)
        {
            // A host a test builds, or any start that did not come through NodeProgram: the record starts here.
            var facts = services.GetService<Func<string, NodeRunFacts>>() ?? NodeEnds.Facts;
            exit.Begin(facts(FileJournal.RunningVersion), log.Path);
        }
        if (ClaudeWorkerLauncher.SweepBriefs(ClaudeWorkerLauncher.BriefFolderIn(options.DataFolder), ClaudeWorkerLauncher.BriefFileLife, DateTime.UtcNow) is > 0 and var swept)
        {
            log.Write($"pilot-node: removed {swept} brief file(s) older than {ClaudeWorkerLauncher.BriefFileLife.TotalDays:0} days");
        }
        log.Write($"pilot-node: start, version {FileJournal.RunningVersion}, socket {options.SocketPath}, data folder {options.DataFolder}, LAN {(options.Lan ? $"port {options.LanPort}" : "off")}");
        exit.RaiseCards(services.GetService<NodeState>(), line => log.Write(line));
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        // The reason a restart, an update or a signal gave stays; a plain stop says so.
        NodeExitRecord.For(options.DataFolder).Planned("stop");
        log.Write("pilot-node: stop");
        return Task.CompletedTask;
    }
}
