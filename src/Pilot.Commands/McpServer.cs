using System.CommandLine;
using System.CommandLine.Completions;
using System.CommandLine.Help;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Pilot.Contracts;

namespace Pilot.Commands;

/// <summary>
/// <c>pilot mcp</c>: the CLI's commands as MCP tools and the node's snapshot as resources, over stdio. A hand-written
/// JSON-RPC 2.0 loop, one message a line each way, on source-generated JSON so the AOT binary carries it.
/// </summary>
/// <remarks>
/// The tools are the command tree itself: every command with an action is one, named by its path (<c>flight_review</c>,
/// <c>leg_plan</c>), its arguments and options its input schema, and a call is spelled back into a command line and run
/// by the same handler as the CLI, so a new verb lands here with no change. A call is from the client by the name it gave
/// in <c>initialize</c> (else <c>mcp</c>), or from the Claude session running the server where the node knows it, as a
/// CLI command is, so the watchtower's own merge or land is still refused when it comes this way.
/// <para>Every tool also takes an optional <c>node</c> (a name, a host or <c>host:port</c>): that call runs on that node,
/// resolved as the server's own is (kept per name, a name not heard tried again, an unknown one a tool error pointing to the
/// <c>nodes</c> tool); without it a call runs on the node the server started with. Resources stay on the server's node.
/// The one command with its own <c>node</c> argument, <c>connect</c>, keeps its meaning: there the key is connect's host:port.
/// A command that is about its own node (<see cref="PilotCommand.OwnNodeCommand"/>: <c>nodes</c> and its two, <c>connect</c>,
/// <c>gui overlaps</c>, <c>node label</c> and <c>node taint</c>) offers no node and is handed this machine's socket, whatever node the server started with.</para>
/// <para>A server lives as long as its host session, so it outlives an update, and a host never restarts a stdio server
/// it lost (Claude Code does not), so ending on an update would drop pilot's tools from the session until it is
/// restarted by hand. The server the client started therefore watches the version installed beside it, after each message
/// and on a quiet timer between them, and when that is newer than the one it (or its current child) runs it hands the
/// session over: it starts the new binary's <c>pilot mcp --handed-over</c> (same node, no window), replays the client's
/// <c>initialize</c> to it (discarding the reply) and <c>notifications/initialized</c>, tells the client
/// <c>notifications/tools/list_changed</c> once, and relays every line both ways until either end closes, so
/// <see cref="RunAsync"/> ends only when the client or the child does.</para>
/// <para>The relay is one level deep, however many updates there are: a server started as a hand-over child never looks at
/// the installed version nor hands over, and the client-started server stays the only relay. A server whose parent process is
/// itself a <c>pilot mcp</c> counts as a hand-over child too, whatever flags it was started with, so a root from before the
/// flag existed cannot grow a chain; the remedy for a chain already running is <c>/mcp</c> reconnect in the owning session. On a later update it swaps: it
/// starts the newest binary's server the same way, sends the client's lines to it from then on, still passes on the old
/// child's replies to requests already sent to it (for a bounded wait), then disposes the old child. A swap is not started
/// while the current child owes a reply to a request sent within <c>OwedLimit</c> (8 h): it waits for the last reply, so a
/// call in flight across an update is answered; the bounded wait only drains requests older than that. A swap that fails (the
/// binary cannot start, or the new child ends or does not answer <c>initialize</c>) disposes the half-started child, keeps
/// the current one serving and logs why once; the same version is not tried again, a later one is. An install moves running
/// binaries aside, so a process staying alive blocks nothing.</para>
/// </remarks>
/// <param name="installed">The version installed now (null: unknown); by default the <c>VERSION</c> marker of the folder this runs from.</param>
/// <param name="watch">How long a quiet input waits before the installed version is looked at again.</param>
/// <param name="log">Where the line saying what it did about a new version goes (default: standard error, as stdout is the protocol's).</param>
/// <param name="startChild">Starts the new binary's <c>pilot mcp</c> with these arguments (default: the <c>pilot</c> beside this process); throws when it cannot.</param>
/// <param name="handedOver">True for a server started by another one's hand-over: it never looks at the installed version nor hands over.</param>
/// <param name="parentIsMcp">Whether this process's parent is a <c>pilot mcp</c> (default: <see cref="McpParent.IsPilotMcp()"/>); a server whose parent is one counts as a hand-over child too.</param>
/// <param name="notices">Whether this server can push notices to its client (stdio can, and the HTTP endpoint while a GET stream is open), so initialize advertises list-changed and subscribe only then.</param>
/// <param name="sessionId">The Claude session the calls come from, where the host knows it (the node's HTTP endpoint, #1385); null reads <c>CLAUDE_CODE_SESSION_ID</c> from the environment, as a stdio server started by that session has it.</param>
/// <param name="discover">How the nodes on the LAN are heard when a name is resolved (default <see cref="NodeTargets.DiscoverAsync"/>); a test hands a fixed list, so no UDP port is bound. The default listens on this server's own <c>time</c>, the same clock the server's other waits read, which is what lets a test move the 3 s window; live, that clock is <see cref="TimeProvider.System"/>.</param>
/// <param name="listen">How long a name is listened for (default 3 s).</param>
/// <param name="drainWait">How long a swap passes on the replies the old child still owes before it disposes it (default 3 s); a test shortens it.</param>
internal sealed partial class McpServer(string cwd, string? node, string? socket,
    Func<CancellationToken, Task<string?>>? installed = null, TimeSpan? watch = null, TextWriter? log = null,
    Func<string[], McpChild>? startChild = null, bool handedOver = false, Func<bool>? parentIsMcp = null, string? sessionId = null, bool notices = true, TimeSpan? nodeWait = null, TimeProvider? time = null, TimeSpan? drainWait = null,
    NodeTargets.PeerDiscovery? discover = null, TimeSpan? listen = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    private readonly TimeSpan _drainWait = drainWait ?? DrainWait;

    /// <summary>How long a tool call or a resource read waits for a node that refuses the connect (it is restarting): <see cref="NodeWait"/>'s budget, which a test shortens.</summary>
    private readonly NodeWait _nodeWait = new(nodeWait ?? NodeWait.DefaultBudget);

    /// <summary>The version this process runs as, without the commit after it (2.0.12+3969354 is 2.0.12).</summary>
    internal static string Running { get; } = Plain(typeof(McpServer).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0");

    private static readonly TimeSpan DefaultWatch = TimeSpan.FromSeconds(30);

    /// <summary>The newest protocol this speaks; a client asking for an older one it also speaks gets that.</summary>
    internal const string Protocol = "2025-11-25";

    private static readonly string[] Protocols = ["2024-11-05", "2025-03-26", "2025-06-18", Protocol];

    private const int ParseError = -32700;
    private const int InvalidRequest = -32600;
    private const int MethodNotFound = -32601;
    private const int InvalidParams = -32602;
    internal const int InternalError = -32603;
    internal const int ResourceNotFound = -32002;

    private const string Json = "application/json";

    private static readonly McpResource[] Resources =
    [
        new("pilot://flights", "flights", "Every flight the node has, landed ones included", Json),
        new("pilot://legs", "legs", "Every leg of every flight, with its checklist and artifacts", Json),
        new("pilot://cards", "cards", "Every card, closed ones and Handled lines included", Json),
        new("pilot://sessions", "sessions", "Every Claude session the node knows", Json),
    ];

    private readonly Dictionary<string, (string[] Path, Command[] Chain)> _tools = Tools(PilotCommand.Build(cwd, TextWriter.Null, TextWriter.Null, "mcp", agent: true));

    private (string? Node, bool Here, string? Why)? _resolved;

    /// <summary>The client's <c>initialize</c> request as it came, to replay to a server it is handed over to.</summary>
    private string? _initialize;

    /// <summary>The version a swap to failed: not tried again (a later version is).</summary>
    private string? _failed;

    private static readonly TimeSpan InitializeWait = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan DrainWait = TimeSpan.FromSeconds(3);

    /// <summary>
    /// How long a reply the current child owes holds a swap back. A swap waits until the child owes none, as a call it is still
    /// running would otherwise outlast <see cref="DrainWait"/> and be dropped with the child; past this it swaps all the same, so one
    /// call that never answers cannot keep a session on an old binary for good. Eight hours is a backstop, not a bound on what a
    /// call may ask for: <c>session wait --timeout</c> takes any duration, so one longer than this is still dropped at the swap
    /// after eight hours, as every call was before the swap waited at all. (<c>run</c>'s own <c>--timeout</c> bounds the node job,
    /// not the call, which returns once the job is handed over.)
    /// </summary>
    private static readonly TimeSpan OwedLimit = TimeSpan.FromHours(8);

    /// <summary>A hand-over child: its stdio ends, its pending requests, and the version it runs.</summary>
    private sealed class Link(McpChild child, string version)
    {
        public McpChild Child { get; } = child;
        public string Version { get; } = version;
        /// <summary>The requests sent to it that it has not answered yet, by id, with when each was sent.</summary>
        public Dictionary<string, DateTime> Pending { get; } = [];
        public Task<string?> Reading { get; set; } = Task.FromResult<string?>(null);
    }

    private const string Initialized = """{"jsonrpc":"2.0","method":"notifications/initialized"}""";
    private const string ToolsChanged = """{"jsonrpc":"2.0","method":"notifications/tools/list_changed"}""";

    /// <summary>Who the calls are from: the client by its name from <c>initialize</c>, until then <c>mcp</c>.</summary>
    internal string Who { get; private set; } = "mcp";

    /// <summary>Whom the calls go out for, as the host found it; null where they go by the session's id, else by the plane they run in, else by the client's own name (<see cref="Who"/>).</summary>
    internal string? Caller { get; set; }

    /// <summary>
    /// Answers each line of <paramref name="input"/> on <paramref name="output"/> until the input ends, or hands the session
    /// over to the installed binary's server when that is newer (checked after the reply in hand, and while the input is
    /// quiet), relaying to it, and swapping it for a newer one on a later update, until either end closes.
    /// </summary>
    public async Task RunAsync(TextReader input, TextWriter output, CancellationToken cancellationToken)
    {
        var source = installed ?? InstalledMarkerAsync;
        var isChild = handedOver;
        if (!isChild && (parentIsMcp ?? McpParent.IsPilotMcp)())
        {
            isChild = true;
            Say("the parent process is a pilot mcp: serving as a hand-over child, never handing over");
        }
        var every = watch ?? DefaultWatch;
        _output = output;
        _run = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var reading = input.ReadLineAsync(cancellationToken).AsTask();
        Link? link = null;
        try
        {
            while (true)
            {
                using var tick = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var quietFor = Task.Delay(every, tick.Token);
                var first = await Task.WhenAny(link is null ? [reading, quietFor] : [reading, link.Reading, quietFor]);
                await tick.CancelAsync();
                if (first == quietFor)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }
                else if (first == reading)
                {
                    if (await reading is not { } line)
                    {
                        return;
                    }
                    reading = input.ReadLineAsync(cancellationToken).AsTask();
                    if (link is not null)
                    {
                        if (!string.IsNullOrWhiteSpace(line))
                        {
                            if (Ids(line) is { Id: { } id, HasMethod: true })
                            {
                                link.Pending[id] = _time.GetUtcNow().UtcDateTime;
                            }
                            await link.Child.Input.WriteLineAsync(line);
                            await link.Child.Input.FlushAsync(cancellationToken);
                        }
                    }
                    else if (!string.IsNullOrWhiteSpace(line) && await AnswerAsync(line, cancellationToken) is { } reply)
                    {
                        await WriteAsync(output, reply, cancellationToken);
                    }
                }
                else
                {
                    if (link is null || await link.Reading is not { } line)
                    {
                        return;
                    }
                    await PassOnAsync(link, line, output, cancellationToken);
                    link.Reading = link.Child.Output.ReadLineAsync(cancellationToken).AsTask();
                }
                // Not while the child owes a reply: the swap drains it for DrainWait only, then disposes it, and a call still waiting out
                // a node restart or running a long command was dropped, its caller left hanging until its own MCP timeout (DE1,
                // 2026-12-01: a review-pr sent across the 02:39 update was answered by the node in 13.7 s and never by this server; the
                // client gave up after 1,800 s). The look after the last reply swaps.
                if (!isChild && !Owes(link) && await ReplacedAsync(source, link?.Version ?? Running, cancellationToken) is { } now && now != _failed)
                {
                    if (await SwapAsync(now, link, output, cancellationToken) is { } swapped)
                    {
                        link = swapped;
                    }
                    else
                    {
                        _failed = now;
                    }
                }
            }
        }
        finally
        {
            link?.Child.Dispose();
            await StopNoticesAsync();
        }
    }

    private void Say(string message) => (log ?? Console.Error).WriteLine($"pilot mcp: {message}");

    /// <summary>Whether the current child owes a reply sent less than <see cref="OwedLimit"/> ago, which holds a swap back.</summary>
    private bool Owes(Link? link) => link is { Pending.Count: > 0 } && link.Pending.Values.Max() > _time.GetUtcNow().UtcDateTime - OwedLimit;

    /// <summary>Writes a line of a child's to the client, and settles the request it answers.</summary>
    private async Task PassOnAsync(Link link, string line, TextWriter output, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return;
        }
        if (Ids(line) is { Id: { } id, HasMethod: false })
        {
            link.Pending.Remove(id);
        }
        await WriteAsync(output, line, cancellationToken);
    }

    /// <summary>The id of a message (its raw JSON) and whether it names a method (a request, not a reply); null id for a notification or anything unreadable.</summary>
    private static (string? Id, bool HasMethod) Ids(string line)
    {
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object && root.TryGetProperty("id", out var id) && id.ValueKind != JsonValueKind.Null
                ? (id.GetRawText(), root.TryGetProperty("method", out _))
                : (null, false);
        }
        catch (JsonException)
        {
            return (null, false);
        }
    }

    /// <summary>
    /// Starts the newest binary's server and makes it the one the client talks to, the previous child (if any) drained of the
    /// replies it still owes, then disposed. Null when it could not be brought up: the current server keeps serving, the
    /// client has heard nothing.
    /// </summary>
    private async Task<Link?> SwapAsync(string now, Link? old, TextWriter output, CancellationToken cancellationToken)
    {
        var running = old?.Version ?? Running;
        McpChild child;
        try
        {
            child = (startChild ?? StartBinary)(ChildArgs());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Say($"pilot {now} is installed and this server runs {running}, but its pilot mcp cannot start ({ex.Message}): serving on as {running}");
            return null;
        }
        try
        {
            if (_initialize is { } hello)
            {
                await child.Input.WriteLineAsync(hello);
                await child.Input.FlushAsync(cancellationToken);
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                wait.CancelAfter(InitializeWait);
                if (await child.Output.ReadLineAsync(wait.Token) is null)
                {
                    throw new IOException("it ended before it answered initialize");
                }
                await child.Input.WriteLineAsync(Initialized);
                await child.Input.FlushAsync(cancellationToken);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException
            || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            child.Dispose();
            Say($"pilot {now} is installed and this server runs {running}, but its pilot mcp did not come up ({ex.Message}): serving on as {running}");
            return null;
        }
        catch
        {
            child.Dispose();
            throw;
        }
        Say($"pilot {now} is installed and this server runs {running}: handing the session over to its pilot mcp");
        var link = new Link(child, now);
        link.Reading = child.Output.ReadLineAsync(cancellationToken).AsTask();
        await WriteAsync(output, ToolsChanged, cancellationToken);
        if (old is not null)
        {
            await DrainAsync(old, output, cancellationToken);
            old.Child.Dispose();
        }
        return link;
    }

    /// <summary>Passes on the replies the old child still owes to requests already sent to it, for a bounded wait.</summary>
    private async Task DrainAsync(Link old, TextWriter output, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(_drainWait);
        try
        {
            while (old.Pending.Count > 0 && await old.Reading.WaitAsync(limit.Token) is { } line)
            {
                await PassOnAsync(old, line, output, cancellationToken);
                old.Reading = old.Child.Output.ReadLineAsync(cancellationToken).AsTask();
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException
            || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
        }
    }

    /// <summary>The root options that name the node, then <c>mcp</c> marked as a hand-over child: what the new server is started with.</summary>
    private string[] ChildArgs() =>
        [.. node is null ? [] : new[] { "--node", node }, .. socket is null ? [] : new[] { "--node-socket", socket }, "mcp", "--handed-over"];

    /// <summary>The <c>pilot</c> beside this process, not <see cref="Environment.ProcessPath"/>: an install moves the running binary aside under another name.</summary>
    private McpChild StartBinary(string[] args)
    {
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        var info = new System.Diagnostics.ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "pilot.exe" : "pilot"))
        {
            WorkingDirectory = Folder,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            StandardInputEncoding = utf8,
            StandardOutputEncoding = utf8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in args)
        {
            info.ArgumentList.Add(arg);
        }
        var process = System.Diagnostics.Process.Start(info) ?? throw new IOException("no process started");
        return new McpChild(process.StandardInput, process.StandardOutput, () =>
        {
            try
            {
                process.StandardInput.Close();
                if (!process.WaitForExit(2000))
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
            }
            process.Dispose();
        });
    }

    /// <summary>The installed version when it is another one than <paramref name="current"/>, else null (also when it cannot be told).</summary>
    private static async Task<string?> ReplacedAsync(Func<CancellationToken, Task<string?>> source, string current, CancellationToken cancellationToken)
    {
        string? now;
        try
        {
            now = await source(cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        return now is { Length: > 0 } && Plain(now) != current ? Plain(now) : null;
    }

    /// <summary>The version the <c>VERSION</c> marker of this binary's folder says (its first line: version, then runtime); null for a build that has none.</summary>
    private static Task<string?> InstalledMarkerAsync(CancellationToken cancellationToken)
    {
        try
        {
            var head = File.ReadLines(Path.Combine(AppContext.BaseDirectory, "VERSION")).FirstOrDefault()?.TrimStart('﻿').Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return Task.FromResult(head is { Length: 2 } ? head[0] : null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Task.FromResult<string?>(null);
        }
    }

    private static string Plain(string version) => version.Split('+')[0].Trim();

    /// <summary>The reply to one message, or null for a notification, which gets none.</summary>
    internal async Task<string?> AnswerAsync(string line, CancellationToken cancellationToken)
    {
        JsonRpcRequest? request;
        try
        {
            request = JsonSerializer.Deserialize(line, McpJsonContext.Default.JsonRpcRequest);
        }
        catch (JsonException ex)
        {
            return Reply(null, ParseError, $"not a JSON-RPC message: {ex.Message}");
        }
        var id = request?.Id is { ValueKind: not JsonValueKind.Null } given ? given : (JsonElement?)null;
        if (request is not { Method: { } method })
        {
            return Reply(id, InvalidRequest, "a request names its method");
        }
        if (method == "initialize" && id is not null)
        {
            _initialize = line;
        }
        if (id is not { } answering)
        {
            // notifications/initialized, notifications/cancelled: nothing to say back. Calls run one at a time, so a
            // cancellation finds none still running to stop.
            return null;
        }
        try
        {
            return method switch
            {
                "initialize" => Reply(answering, Initialize(Params(request, McpJsonContext.Default.InitializeParams)), McpJsonContext.Default.InitializeResult),
                "ping" => Reply(answering, new EmptyResult(), McpJsonContext.Default.EmptyResult),
                "tools/list" => Reply(answering, new ToolsListResult([.. _tools.Select(t => Describe(t.Key, t.Value.Path, t.Value.Chain))]), McpJsonContext.Default.ToolsListResult),
                "tools/call" => Reply(answering, await CallAsync(Params(request, McpJsonContext.Default.ToolCallParams), cancellationToken), McpJsonContext.Default.ToolCallResult),
                "resources/list" => Reply(answering, new ResourcesListResult(await ListedAsync(cancellationToken)), McpJsonContext.Default.ResourcesListResult),
                "resources/templates/list" => Reply(answering, new ResourceTemplatesListResult(McpDesigns.Templates), McpJsonContext.Default.ResourceTemplatesListResult),
                "resources/subscribe" when !notices => Reply(answering, MethodNotFound, "this pilot MCP server sends no notices, so there is nothing to subscribe to; read the resource again"),
                "resources/subscribe" => await SubscribeAsync(answering, Params(request, McpJsonContext.Default.ResourceReadParams), cancellationToken),
                "resources/unsubscribe" => Unsubscribe(answering, Params(request, McpJsonContext.Default.ResourceReadParams)),
                "resources/read" => Reply(answering, await ReadAsync(Params(request, McpJsonContext.Default.ResourceReadParams), cancellationToken), McpJsonContext.Default.ResourceReadResult),
                _ => Reply(answering, MethodNotFound, $"pilot's MCP server has no method {method}"),
            };
        }
        catch (McpException ex)
        {
            return Reply(answering, ex.Code, ex.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // A node dropping mid-call (a closed socket, a disposed or cancelled request) or anything unforeseen is an answer,
            // never the end of the server: the host would have to restart it by hand.
            var said = $"{Restarting} ({ex.GetType().Name}: {ex.Message})";
            return method == "tools/call"
                ? Reply(answering, new ToolCallResult([McpContent.OfText($"pilot: {said}")], IsError: true), McpJsonContext.Default.ToolCallResult)
                : Reply(answering, InternalError, said);
        }
    }

    /// <summary>What a call or read says when the node is not there: it may be restarting, so the next call may well work.</summary>
    private const string Restarting = "the node is restarting (or not running): try again in a moment";

    /// <summary>The command a tool call runs, with the arguments <see cref="PilotCommand.InvokeAsync"/> takes: a test's stand-in sees what the real command would get, the session's own folder and id among them.</summary>
    internal delegate Task<int> ToolInvoker(string[] args, string cwd, TextWriter output, TextWriter error, string who, bool bySession, bool console, CancellationToken cancellationToken, bool? agent = null, string? sessionId = null, RichOutput? rich = null, string? requestId = null, TimeSpan? commandTimeout = null, PictureSink? pictures = null, TimeSpan? nodeWait = null, TimeProvider? nodeClock = null, NodeWaitSink? waiting = null);

    internal ToolInvoker? Invoker { get; set; }

    /// <summary>The folder a call runs in: the constructor's, until the person's client names a root (PIL1385).</summary>
    internal string Folder { get; set; } = cwd;

    private InitializeResult Initialize(InitializeParams given)
    {
        if (given.ClientInfo?.Name is { Length: > 0 } name)
        {
            Who = name;
        }
        var protocol = given.ProtocolVersion is { } asked && Protocols.Contains(asked) ? asked : Protocol;
        var version = typeof(McpServer).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";
        return new InitializeResult(protocol, new ServerCapabilities(new ListCapability(ListChanged: notices), new ResourcesCapability(Subscribe: notices, ListChanged: notices)), new McpImplementation("pilot", version),
            "pilot's node. The tools are pilot's commands, named by their path (flight_create, leg_plan, check, cards, answer), and do what "
            + "the CLI does: a refusal says why. Inside a flight's plane a leg's tools need no leg named. The resources are the node's flights, "
            + "legs, cards and sessions as JSON; the designs are resources too (pilot://designs, and per design its record, DESIGN.md, screen renders as PNG and chat; resources/templates/list has the URIs; " + (notices ? "resources/subscribe on any of a design's URIs gets notifications/resources/updated when a version is published, the draft changes or its chat gets an entry, and notifications/resources/list_changed when a design is added or removed" : "read them again to see a change; there is no subscribing here") + "). Every tool takes an optional node (a name like DE1, a host, or host:port, as the nodes tool lists "
            + "them) to run that call on another node; without it a call runs on the node this server started with, and the resources are always that node's. "
            + "The exceptions take no node: nodes, nodes_add, nodes_remove and gui_overlaps are about the machine this server runs on, connect's node argument is the node to pair with, and node_label and node_taint name their node in their target argument.");
    }

    /// <summary>Runs the tool's command through the CLI's own handler, with what it printed as the result.</summary>
    private async Task<ToolCallResult> CallAsync(ToolCallParams call, CancellationToken cancellationToken)
    {
        if (call.Name is not { } name || !_tools.TryGetValue(name, out var tool))
        {
            throw new McpException(InvalidParams, $"there is no tool {call.Name}; tools/list lists them");
        }
        var given = call.Arguments;
        string? named = null;
        if (!TakesNoNode(tool.Chain) && !OwnsNode(tool.Chain) && given is not null && given.TryGetValue(NodeKey, out var nodeValue))
        {
            given = new Dictionary<string, JsonElement>(given);
            given.Remove(NodeKey);
            if (nodeValue.ValueKind == JsonValueKind.String && nodeValue.GetString() is { Length: > 0 } text)
            {
                named = text;
            }
            else if (nodeValue.ValueKind is not (JsonValueKind.Null or JsonValueKind.String))
            {
                return new ToolCallResult([McpContent.OfText($"pilot: {NodeKey} takes a node as a string (a name, host or host:port; the nodes tool lists them)")], IsError: true);
            }
        }
        string[] args;
        try
        {
            args = Spell(tool.Path, tool.Chain, given);
        }
        catch (PilotCommand.UsageException ex)
        {
            return new ToolCallResult([McpContent.OfText($"pilot: {ex.Message}")], IsError: true);
        }
        var output = new StringWriter();
        var error = new StringWriter();
        // The node wait's "waiting for it" line, kept apart from the command's stderr (#1470).
        var waited = new StringWriter();
        // A command that is about its own node is handed this machine's socket alone, never the node the server started with.
        var (target, here, unknown) = TakesNoNode(tool.Chain) ? (null, true, null)
            : named is null ? await ResolvedAsync(cancellationToken) : await ResolvedNamedAsync(named, cancellationToken);
        if (unknown is not null)
        {
            return new ToolCallResult([McpContent.OfText($"pilot: {unknown}")], IsError: true);
        }
        // Pictures a command hands over (design renders) travel as image items: the bytes come from the node asked, a path on
        // another machine would be no use to this session.
        List<(byte[] Bytes, string Mime, string Line)> pictures = [];
        // One call path, with or without a test's stand-in: the arguments below are the ones the real command gets.
        var exit = await (Invoker ?? PilotCommand.InvokeAsync)([.. NodeArgs(target, here), .. args], Folder, output, error, Caller ?? Who, bySession: Caller is null, console: false, cancellationToken, agent: true, sessionId: sessionId,
            pictures: (mime, bytes, line) => { pictures.Add((bytes, mime, line)); return Task.CompletedTask; }, nodeWait: _nodeWait.Budget,
            waiting: line => waited.WriteLineAsync(line));
        // The command's stderr is always part of the result: a command can exit 0 and still say on stderr why something did not happen
        // (gui_overlaps when the node refused the card). The wait line is not: once the call went through it says nothing, and on a
        // failure it goes where stderr would have had it, ahead of the command's own error, to say how long the call waited.
        var said = (exit == 0 ? output.ToString() + error.ToString() : output.ToString() + waited.ToString() + error.ToString()).TrimEnd();
        if (exit == 3)
        {
            // The CLI's "no node answers": for a server that stays up, the node is coming back, not to be started by hand.
            said = $"pilot: {Restarting} ({said.Replace("pilot: ", "")})";
        }
        // Each picture's line goes beside its image, so the printed text drops it rather than saying it twice.
        if (pictures.Count > 0)
        {
            var lines = pictures.Select(x => x.Line).ToHashSet(StringComparer.Ordinal);
            said = string.Join('\n', said.Split('\n').Where(l => !lines.Contains(l.TrimEnd('\r')))).Trim();
        }
        List<McpContent> content = [McpContent.OfText(said.Length > 0 ? said : exit == 0 ? "ok" : $"exit {exit}")];
        foreach (var (bytes, mime, line) in pictures)
        {
            content.Add(McpContent.OfText(line));
            content.Add(McpContent.OfImage(bytes, mime));
        }
        return new ToolCallResult([.. content], IsError: exit != 0);
    }

    /// <summary>One piece of the node's snapshot as JSON, each row as the node's wire writes it.</summary>
    private async Task<ResourceReadResult> ReadAsync(ResourceReadParams read, CancellationToken cancellationToken)
    {
        var design = McpDesigns.Is(read.Uri);
        var resource = Resources.FirstOrDefault(r => r.Uri == read.Uri);
        if (!design && resource is null)
        {
            throw new McpException(ResourceNotFound, $"there is no resource {read.Uri}; resources/list lists them");
        }
        // The node named as the tools resolve it: a name read raw went to this machine's socket, so one server read resources
        // from this node while its tools ran on another. Resolved once, as it listens on the LAN for a few seconds.
        var (target, here, unknown) = await ResolvedAsync(cancellationToken);
        if (unknown is not null)
        {
            throw new McpException(InternalError, unknown);
        }
        using var client = await NodeTargets.ConnectAsync(target, socket, cancellationToken, here: here);
        SnapshotEvent snapshot;
        try
        {
            // A refused connect is waited on (a node restarting) before it is the error below; a read is safe to send again.
            var (designRead, taken) = await _nodeWait.RunAsync(client.SocketPath, client.IsRemote, async token =>
            {
                if (design)
                {
                    return (await McpDesigns.ReadAsync(read.Uri ?? throw new InvalidOperationException("a design resource read carries no uri"), client, remote: !here && target is not null, target, Who, token), (SnapshotEvent?)null);
                }
                // The flights and legs are all in the in-play snapshot; the cards and sessions resources list the ended ones too, which is history.
                var withHistory = resource?.Name is "cards" or "sessions";
                return ((ResourceReadResult?)null, await PilotCommand.SnapshotAsync(client, token, history: withHistory, kind: ClientKinds.Mcp));
            }, _ => Task.CompletedTask, cancellationToken);
            if (designRead is not null)
            {
                return designRead;
            }
            snapshot = taken ?? throw new InvalidOperationException("the node answered a resource read with no snapshot");
        }
        catch (Exception ex) when (ex is HttpRequestException or SocketException or IOException or WebSocketException or ObjectDisposedException
            || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw new McpException(InternalError, $"{Restarting} (no node answers on {client.SocketPath}: {ex.Message})");
        }
        var text = (resource ?? throw new InvalidOperationException($"no resource for {read.Uri}")).Name switch
        {
            "flights" => Rows(snapshot.Flights, PilotJsonContext.Default.FlightRow),
            "legs" => Rows(snapshot.Legs, PilotJsonContext.Default.LegRow),
            "cards" => Rows(snapshot.Cards, PilotJsonContext.Default.CardRow),
            _ => Rows(snapshot.Sessions, PilotJsonContext.Default.SessionRow),
        };
        return new ResourceReadResult([new ResourceContents(resource.Uri, Json, text)]);
    }

    /// <summary>The four snapshot resources, then the designs the node has (the list, and for each its record, current document and chat); only the four when the node does not answer.</summary>
    private async Task<McpResource[]> ListedAsync(CancellationToken cancellationToken)
    {
        try
        {
            var (target, here, unknown) = await ResolvedAsync(cancellationToken);
            if (unknown is not null)
            {
                return Resources;
            }
            using var client = await NodeTargets.ConnectAsync(target, socket, cancellationToken, here: here);
            return [.. Resources, .. McpDesigns.Listed(await McpDesigns.ListAsync(client, Who, cancellationToken) ?? [])];
        }
        catch (Exception ex) when (ex is HttpRequestException or SocketException or IOException or WebSocketException or ObjectDisposedException
            || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return Resources;
        }
    }

    /// <summary>The node this server was started against, passed on to every command it runs.</summary>
    // The node resolved once, as a host:port or this machine's socket: a name passed on would be looked up again on the LAN
    // by every tool call, and tools and resources could find different nodes.
    private static string[] NodeArgs(string? target, bool here, string? socket) => here || target is null
        ? ["--node-socket", NodeSocket.Resolve(socket)]
        : ["--node", target, .. socket is null ? [] : new[] { "--node-socket", socket }];

    private string[] NodeArgs(string? target, bool here) => NodeArgs(target, here, socket);

    /// <summary>The node named, resolved on first use and kept; a name not heard is tried again next time.</summary>
    private async Task<(string? Node, bool Here, string? Why)> ResolvedAsync(CancellationToken cancellationToken)
    {
        // _time also drives the default discovery's listen window when no discover is given (TimeProvider.System live).
        _resolved ??= await NodeTargets.ResolveAsync(node, cancellationToken, listen, _time, discover, socket: socket, byName: true);
        var resolved = _resolved.Value;
        if (resolved.Why is not null)
        {
            _resolved = null;
        }
        return resolved;
    }

    /// <summary>A call's node, by name, resolved as <see cref="ResolvedAsync"/> does the server's: kept per name, a name not heard tried again.</summary>
    private async Task<(string? Node, bool Here, string? Why)> ResolvedNamedAsync(string name, CancellationToken cancellationToken)
    {
        if (!_resolvedNamed.TryGetValue(name, out var resolved))
        {
            resolved = await NodeTargets.ResolveAsync(name, cancellationToken, listen, _time, discover, socket: socket, byName: true);
            if (resolved.Why is null)
            {
                _resolvedNamed[name] = resolved;
            }
        }
        return resolved.Why is null ? resolved : (null, false, $"{resolved.Why}; the nodes tool lists the nodes that can be named");
    }

    private readonly Dictionary<string, (string? Node, bool Here, string? Why)> _resolvedNamed = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The property every tool takes to name the node it runs on.</summary>
    internal const string NodeKey = "node";

    /// <summary>Whether a command of the chain has its own argument or option named <c>node</c> (connect's): then that is what the key means, and the call stays on the server's node.</summary>
    private static bool OwnsNode(Command[] chain) =>
        chain.Any(command => command.Arguments.Any(a => !a.Hidden && a.Name == NodeKey) || OwnOptions(command).Any(o => Key(o) == NodeKey));

    /// <summary>Whether the command does not go where a node key would send it (<see cref="PilotCommand.OwnNodeCommand"/>): its tool offers none.</summary>
    private static bool TakesNoNode(Command[] chain) => chain[^1] is PilotCommand.OwnNodeCommand;

    /// <summary>Every command with an action, by its tool name: its path from the root, joined with <c>_</c>, and the chain of commands along it (root excluded, the command itself last).</summary>
    internal static Dictionary<string, (string[] Path, Command[] Chain)> Tools(RootCommand root)
    {
        var tools = new Dictionary<string, (string[], Command[])>(StringComparer.Ordinal);
        void Walk(Command command, string[] path, Command[] chain)
        {
            foreach (var sub in command.Subcommands.Where(c => !c.Hidden))
            {
                string[] at = [.. path, sub.Name];
                Command[] below = [.. chain, sub];
                if (sub.Action is not null)
                {
                    tools.Add(string.Join('_', at), (at, below));
                }
                Walk(sub, at, below);
            }
        }
        Walk(root, [], []);
        return tools;
    }

    /// <summary>A command's own options, as a tool takes them: the root's (the node, help) are the server's, not a call's.</summary>
    private static IEnumerable<Option> OwnOptions(Command command) =>
        command.Options.Where(o => !o.Hidden && o is not (HelpOption or VersionOption));

    /// <summary>
    /// The arguments and options of an ancestor command that scope its subcommands, as <c>command:key</c>: <c>job</c>'s id is read by
    /// <c>artifact</c> from its parent's closure. Another parent's own are the input of its own action (<c>order</c>'s text, <c>repos</c>'s
    /// <c>--all</c>) that a subcommand ignores, so a tool does not carry or require them.
    /// </summary>
    internal static readonly string[] ScopingKeys = ["job:job"];

    /// <summary>The visible arguments of a command of the chain as the tool takes them: all of the leaf's, only the scoping ones of an ancestor.</summary>
    private static IEnumerable<Argument> ArgumentsOf(Command[] chain, Command command) =>
        command.Arguments.Where(a => !a.Hidden && (command == chain[^1] || ScopingKeys.Contains($"{command.Name}:{a.Name}")));

    /// <summary>The own options of a command of the chain as the tool takes them: all of the leaf's, only the scoping ones of an ancestor.</summary>
    private static IEnumerable<Option> OptionsOf(Command[] chain, Command command) =>
        OwnOptions(command).Where(o => command == chain[^1] || ScopingKeys.Contains($"{command.Name}:{Key(o)}"));

    /// <summary>A property's name for an option: its long name without the dashes, as <c>done-when</c>.</summary>
    private static string Key(Option option) => option.Name.TrimStart('-');

    /// <summary>The tool for a command: its description and path, and an input schema from its arguments and options.</summary>
    internal static McpTool Describe(string name, string[] path, Command[] chain)
    {
        var properties = new Dictionary<string, PropertySchema>(StringComparer.Ordinal);
        var required = new List<string>();
        // The leaf's own arguments and options come first, so on a name clash the leaf's is the one kept.
        foreach (var command in chain.Reverse())
        {
            foreach (var argument in ArgumentsOf(chain, command))
            {
                if (!properties.TryAdd(argument.Name, Schema(argument.ValueType, argument.Description, argument.GetCompletions(CompletionContext.Empty))))
                {
                    continue;
                }
                if (argument.Arity.MinimumNumberOfValues > 0)
                {
                    required.Add(argument.Name);
                }
            }
            foreach (var option in OptionsOf(chain, command))
            {
                if (!properties.TryAdd(Key(option), Schema(option.ValueType, option.Description, option.GetCompletions(CompletionContext.Empty))))
                {
                    continue;
                }
                if (option.Required)
                {
                    required.Add(Key(option));
                }
            }
        }
        if (!TakesNoNode(chain) && !OwnsNode(chain))
        {
            properties[NodeKey] = new PropertySchema("string", "The node to run on: a name like DE1, a host, or host:port, as the nodes tool lists them (default: the node pilot mcp started with)");
        }
        return new McpTool(name, $"{chain[^1].Description} (pilot {string.Join(' ', path)})", new ToolSchema(properties, [.. required]));
    }

    private static PropertySchema Schema(Type type, string? description, IEnumerable<CompletionItem> completions)
    {
        if (type == typeof(bool))
        {
            return new PropertySchema("boolean", description);
        }
        if (type == typeof(string[]))
        {
            return new PropertySchema("array", description, new PropertySchema("string"));
        }
        // A command that takes only some values says which (AcceptOnlyFromAmong), and the schema says so too.
        string[] among = [.. completions.Select(c => c.Label)];
        return new PropertySchema("string", description, Enum: among.Length > 0 ? among : null);
    }

    /// <summary>
    /// A call's arguments spelled back into the command line the CLI parses, command by command: each command word, then
    /// that command's own options as <c>--name=value</c> (a value that starts with a dash stays a value). The leaf's
    /// arguments follow after <c>--</c>, so a word like <c>-x</c> in a report is a word; an ancestor's arguments go right
    /// after its name, before the next command word, as <c>job j6006 artifact --out=x -- shot.png</c>. A name an ancestor
    /// shares with the leaf belongs to the leaf.
    /// </summary>
    internal static string[] Spell(string[] path, Command[] chain, Dictionary<string, JsonElement>? given)
    {
        given ??= [];
        var keys = chain.SelectMany(c => ArgumentsOf(chain, c).Select(a => a.Name).Concat(OptionsOf(chain, c).Select(Key))).Distinct(StringComparer.Ordinal).ToList();
        if (given.Keys.FirstOrDefault(k => !keys.Contains(k, StringComparer.Ordinal)) is { } unknown)
        {
            throw new PilotCommand.UsageException($"{string.Join(' ', path)} takes no {unknown}; it takes {string.Join(", ", keys)}");
        }
        var args = new List<string>();
        var claimed = new HashSet<string>(StringComparer.Ordinal);
        // The leaf claims its names first.
        var owned = new Dictionary<Command, (List<Option> Options, List<Argument> Arguments)>();
        foreach (var command in chain.Reverse())
        {
            owned[command] = ([.. OptionsOf(chain, command).Where(o => claimed.Add(Key(o)))], [.. ArgumentsOf(chain, command).Where(a => claimed.Add(a.Name))]);
        }
        for (var i = 0; i < chain.Length; i++)
        {
            var command = chain[i];
            var (options, arguments) = owned[command];
            args.Add(path[i]);
            foreach (var option in options)
            {
                var key = Key(option);
                if (!given.TryGetValue(key, out var value))
                {
                    continue;
                }
                if (option.ValueType == typeof(bool))
                {
                    if (value.ValueKind == JsonValueKind.True || (value.ValueKind == JsonValueKind.String && bool.TryParse(value.GetString(), out var on) && on))
                    {
                        args.Add(option.Name);
                    }
                    continue;
                }
                args.AddRange(Values(key, value).Select(v => $"{option.Name}={v}"));
            }
            var words = arguments.Where(a => given.ContainsKey(a.Name)).SelectMany(a => Values(a.Name, given[a.Name])).ToList();
            if (i < chain.Length - 1)
            {
                // No "--" can protect an ancestor's value (words after it are all values, and the next command word would be one),
                // so a value that starts with a dash would parse as an option: refuse it.
                // An ancestor's required argument or option is not checked by the parse of the leaf, so a call without it is refused here.
                if (arguments.FirstOrDefault(x => x.Arity.MinimumNumberOfValues > 0 && !given.ContainsKey(x.Name)) is { } missing)
                {
                    throw new PilotCommand.UsageException($"{string.Join(' ', path)} needs {missing.Name}");
                }
                if (options.FirstOrDefault(x => x.Required && !given.ContainsKey(Key(x))) is { } missingOption)
                {
                    throw new PilotCommand.UsageException($"{string.Join(' ', path)} needs {Key(missingOption)}");
                }
                if (words.FirstOrDefault(w => w.StartsWith('-')) is { } dashed)
                {
                    throw new PilotCommand.UsageException($"{string.Join(' ', path)}: {string.Join('/', arguments.Select(a => a.Name))} of {command.Name} cannot start with a dash ({dashed})");
                }
                args.AddRange(words);
            }
            else if (words.Count > 0)
            {
                args.Add("--");
                args.AddRange(words);
            }
        }
        return [.. args];
    }

    /// <summary>A value as words: a string is one, an array each of its items; a number or a boolean as JSON writes it.</summary>
    private static IEnumerable<string> Values(string key, JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString() is { } text ? [text] : [],
        JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => [value.GetRawText()],
        JsonValueKind.Null => [],
        JsonValueKind.Array => value.EnumerateArray().SelectMany(item => item.ValueKind == JsonValueKind.Array
            ? throw new PilotCommand.UsageException($"{key} takes words, not arrays of them")
            : Values(key, item)).ToList(),
        _ => throw new PilotCommand.UsageException($"{key} takes a string or an array of strings"),
    };

    private static T Params<T>(JsonRpcRequest request, JsonTypeInfo<T> type) where T : new()
    {
        if (request.Params is not { ValueKind: JsonValueKind.Object } given)
        {
            return new T();
        }
        try
        {
            return given.Deserialize(type) ?? new T();
        }
        catch (JsonException ex)
        {
            throw new McpException(InvalidParams, $"{request.Method}'s params: {ex.Message}");
        }
    }

    private static string Rows<T>(IEnumerable<T> rows, JsonTypeInfo<T> type) => Write(writer =>
    {
        writer.WriteStartArray();
        foreach (var row in rows)
        {
            JsonSerializer.Serialize(writer, row, type);
        }
        writer.WriteEndArray();
    });

    private static string Reply<T>(JsonElement id, T result, JsonTypeInfo<T> type) => Write(writer =>
    {
        writer.WriteStartObject();
        writer.WriteString("jsonrpc", "2.0");
        writer.WritePropertyName("id");
        id.WriteTo(writer);
        writer.WritePropertyName("result");
        JsonSerializer.Serialize(writer, result, type);
        writer.WriteEndObject();
    });

    private static string Reply(JsonElement? id, int code, string message) => Write(writer =>
    {
        writer.WriteStartObject();
        writer.WriteString("jsonrpc", "2.0");
        writer.WritePropertyName("id");
        if (id is { } known)
        {
            known.WriteTo(writer);
        }
        else
        {
            writer.WriteNullValue();
        }
        writer.WritePropertyName("error");
        JsonSerializer.Serialize(writer, new JsonRpcError(code, message), McpJsonContext.Default.JsonRpcError);
        writer.WriteEndObject();
    });

    private static string Write(Action<Utf8JsonWriter> write)
    {
        using var buffer = new MemoryStream();
        // Relaxed escaping: a client reads it as JSON either way, and a person reading the stream reads it as it was said.
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            write(writer);
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    /// <summary>A JSON-RPC error to answer with, where a tool's own failure is a result instead.</summary>
    internal sealed class McpException(int code, string message) : Exception(message)
    {
        public int Code { get; } = code;
    }
}

/// <summary>A server started to take over a session: where to write its lines, where to read them, and how to end it.</summary>
internal sealed class McpChild(TextWriter input, TextReader output, Action? stop = null) : IDisposable
{
    public TextWriter Input { get; } = input;

    public TextReader Output { get; } = output;

    public void Dispose() => stop?.Invoke();
}
