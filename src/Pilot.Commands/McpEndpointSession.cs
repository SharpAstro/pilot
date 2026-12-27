namespace Pilot.Commands;

/// <summary>
/// One Claude session's view of pilot's MCP server when the node serves it over HTTP (#1385): the same tools and resources as
/// <c>pilot mcp</c> over stdio, from the same <see cref="McpServer"/>, answering one JSON-RPC message at a time. It never hands
/// over (the node is always the installed version). Its notices go out on the server-sent-events stream a GET opens
/// (<see cref="StreamAsync"/>); a notice with no stream open is dropped, since the notice loop runs only while one is open.
/// </summary>
/// <param name="cwd">The session's working folder: inside a flight's plane a leg's tools need no leg named.</param>
/// <param name="socket">The node's own socket, which the calls go through as a CLI's do.</param>
/// <param name="kept">The URIs this session had subscribed to before the node last restarted: subscribed again when the server is built.</param>
/// <param name="pause">Tests only: replaces the notice loop's wait between reads.</param>
/// <param name="ticked">Tests only: called after each round of reads.</param>
/// <param name="keep">Told every subscribed URI after each subscribe or unsubscribe, so the node can keep them.</param>
/// <param name="sessionId">The Claude session the calls come from, so the node tells who sent them as it does for its stdio server. Null (no session row) is passed on as none: this process is the node, whose own CLAUDE_CODE_SESSION_ID is not the caller's.</param>
public sealed class McpEndpointSession(string cwd, string? socket, string? sessionId, IEnumerable<string>? kept = null, Action<string[]>? keep = null, Func<CancellationToken, Task>? pause = null, Action? ticked = null)
{
    // This machine's own name as the node, so a PILOT_NODE in the node process's environment never sends a session's tools to another node.
    private readonly McpServer _server = Build(cwd, socket, sessionId, kept, keep, pause, ticked);

    private static McpServer Build(string cwd, string? socket, string? sessionId, IEnumerable<string>? kept, Action<string[]>? keep, Func<CancellationToken, Task>? pause, Action? ticked)
    {
        var server = new McpServer(cwd, node: Environment.MachineName, socket, installed: _ => Task.FromResult<string?>(null), handedOver: true, parentIsMcp: () => true, sessionId: sessionId ?? "", notices: true, nodeWait: TimeSpan.Zero) { Pause = pause, Ticked = ticked };
        if (kept is not null)
        {
            server.Restore(kept);
        }
        server.Keep = keep;
        return server;
    }

    private readonly object _streamLock = new();
    private CancellationTokenSource? _stream;

    /// <summary>The notice that tells a client its tool list changed.</summary>
    public static string ToolsListChanged => McpServer.ToolsListChanged;

    /// <summary>The server, for a test that drives its notice seams.</summary>
    internal McpServer Server => _server;

    /// <summary>
    /// Holds a server-sent-events stream open on <paramref name="body"/> for this session until <paramref name="cancellationToken"/> ends
    /// (the client went, or the node stops). A second stream for the same session replaces the first: the first ends and only the
    /// second gets the notices, as a client that reconnects after a dropped connection must not leave the dead stream taking them.
    /// Each message is one event; a keep-alive comment goes out every <paramref name="keepAlive"/> on <paramref name="time"/>'s timer.
    /// </summary>
    /// <param name="toolsChanged">Whether to send <c>notifications/tools/list_changed</c> first: the session last spoke to another node version.</param>
    /// <param name="opened">Called with the stream's writer once it is open: the person's connection asks its client for roots/list there (PIL1385).</param>
    public async Task StreamAsync(Stream body, TimeProvider time, TimeSpan keepAlive, bool toolsChanged, CancellationToken cancellationToken, Func<TextWriter, Task>? opened = null)
    {
        using var mine = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lock (_streamLock)
        {
            _stream?.Cancel();
            _stream = mine;
        }
        var writer = new SseWriter(body);
        try
        {
            if (toolsChanged)
            {
                await writer.WriteLineAsync(McpServer.ToolsListChanged);
            }
            await _server.AttachStreamAsync(writer, mine.Token);
            // Said after the server is attached: the client (and a test) knows from it that notices now reach this stream, and the headers go out with it.
            await writer.CommentAsync("open", mine.Token);
            if (opened is not null)
            {
                await opened(writer);
            }
            using var timer = new PeriodicTimer(keepAlive, time);
            while (await timer.WaitForNextTickAsync(mine.Token))
            {
                await writer.CommentAsync("keep-alive", mine.Token);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or IOException)
        {
            // The client went, the node is stopping or a newer stream took over: the stream ends.
        }
        finally
        {
            lock (_streamLock)
            {
                if (ReferenceEquals(_stream, mine))
                {
                    _stream = null;
                }
            }
            // Detached by this stream's own writer: once another stream has attached (a reconnect landing before this detach runs), this does
            // nothing, so a stream that ended never stops the loop or clears the output of the one that replaced it (R1.6).
            await _server.DetachStreamAsync(writer);
        }
    }

    /// <summary>The version of the node that serves this session now (the one a session's stream compares with the version it last spoke to).</summary>
    public static string NodeVersion => McpServer.Running;

    /// <summary>The folder the calls are made in.</summary>
    public string Cwd { get => _server.Folder; set => _server.Folder = value; }

    /// <summary>The session id the calls are made as; empty for none.</summary>
    internal string SessionId { get; } = sessionId ?? "";

    /// <summary>A test's stand-in for the command a call runs.</summary>
    internal McpServer.ToolInvoker? Invoker { set => _server.Invoker = value; }

    // Calls run one at a time, as the stdio loop runs them: a client that sends two at once waits for the first.
    private readonly SemaphoreSlim _one = new(1, 1);

    /// <summary>The reply to <paramref name="message"/> (one JSON-RPC message), or null for a notification or a response, which get none.</summary>
    /// <param name="caller">Who sent it, where the node knows that by the process and not by what the client says (<see cref="McpServer.Caller"/>).</param>
    public async Task<string?> AnswerAsync(string message, CancellationToken cancellationToken, string? caller = null)
    {
        await _one.WaitAsync(cancellationToken);
        try
        {
            _server.Caller = caller;
            return await _server.AnswerAsync(message, cancellationToken);
        }
        finally
        {
            _one.Release();
        }
    }
}

/// <summary>Writes each line as one server-sent event (<c>data: line</c> and a blank line). Events and comments are written whole, one at a time.</summary>
internal sealed class SseWriter(Stream body) : TextWriter
{
    private readonly SemaphoreSlim _one = new(1, 1);

    public override System.Text.Encoding Encoding => System.Text.Encoding.UTF8;

    public override async Task WriteLineAsync(string? value)
    {
        // JSON-RPC messages are one line, so one data field carries each.
        await WriteRawAsync($"data: {value}\n\n", CancellationToken.None);
    }

    public override Task FlushAsync(CancellationToken cancellationToken) => body.FlushAsync(cancellationToken);

    /// <summary>A comment line, which a client ignores and which keeps the connection from going idle.</summary>
    public Task CommentAsync(string text, CancellationToken cancellationToken) => WriteRawAsync($": {text}\n\n", cancellationToken);

    private async Task WriteRawAsync(string text, CancellationToken cancellationToken)
    {
        await _one.WaitAsync(cancellationToken);
        try
        {
            await body.WriteAsync(System.Text.Encoding.UTF8.GetBytes(text), cancellationToken);
            await body.FlushAsync(cancellationToken);
        }
        finally
        {
            _one.Release();
        }
    }
}
