using System.Globalization;
using System.Net.Sockets;
using System.Text.Json;
using Pilot.Contracts;

namespace Pilot.Commands;

/// <summary>
/// Where a command says it is waiting for a node that refuses the connect (<see cref="NodeWait"/>), apart from its stderr: null writes the
/// line to the command's error writer, as the CLI shows it; the MCP server collects it, so a call that went through does not carry it and
/// one that failed still says how long it waited, while the command's own stderr stays in the result either way (#1470).
/// </summary>
internal delegate Task NodeWaitSink(string line);

/// <summary>
/// The wait a command makes for a node that is not there yet (pilot #1470): a node restarting or swapping itself for an update is
/// down for seconds, and a command sent in that gap used to fail with "no node answers". A refused connect (the request never
/// left) is tried again with a short backoff until the node answers or the budget ends; a drop in the middle of a request is not,
/// since the node's request-id dedupe lives in memory and does not outlive a restart, so a command that may have run is never sent twice.
/// The retry wraps a command's whole action, not one request: a command that sends several requests (<c>flight archive --landed</c>) and is
/// refused part way runs again from its start, repeating the lines it printed and the requests that went through before the refusal.
/// </summary>
internal sealed class NodeWait(TimeSpan budget, TimeSpan? restartBudget = null, TimeProvider? time = null)
{
    /// <summary>How long a command waits for a node that is simply not there.</summary>
    public static readonly TimeSpan DefaultBudget = TimeSpan.FromSeconds(60);

    /// <summary>How long it waits while <c>node-run.json</c> says the node is restarting or swapping itself for an update.</summary>
    public static readonly TimeSpan DefaultRestartBudget = TimeSpan.FromMinutes(3);

    /// <summary>How recent a restart's end must be to extend the wait: an older one with no successor is a node that never came back.</summary>
    private static readonly TimeSpan RestartIsRecent = TimeSpan.FromMinutes(10);

    private static readonly TimeSpan FirstDelay = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan LongestDelay = TimeSpan.FromSeconds(2);

    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>The longest wait for a node that is not there, with no restart on record.</summary>
    public TimeSpan Budget { get; } = budget;

    /// <summary>The longest wait while a restart is on record; zero when the budget is zero, so a caller that does not wait never does.</summary>
    public TimeSpan RestartBudget { get; } = budget <= TimeSpan.Zero ? TimeSpan.Zero : restartBudget ?? (budget > DefaultRestartBudget ? budget : DefaultRestartBudget);

    /// <summary>
    /// Whether <paramref name="ex"/> says the request never reached the node: the connect was refused, or the socket file is not there.
    /// A closed or reset connection after the request began is not that, and neither is a paired node that did not prove itself: it answers, and waiting does not change what it says.
    /// </summary>
    public static bool IsRefused(Exception ex)
    {
        if (SealedRefusedException.In(ex) is not null)
        {
            return false;
        }
        for (var e = ex; e is not null; e = e.InnerException)
        {
            switch (e)
            {
                case HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError }:
                    return true;
                case SocketException { SocketErrorCode: SocketError.ConnectionRefused or SocketError.AddressNotAvailable or SocketError.HostUnreachable or SocketError.NetworkUnreachable }:
                    return true;
                case FileNotFoundException or DirectoryNotFoundException:
                    return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Why the node beside <paramref name="socketPath"/> is expected back, from its <c>node-run.json</c>: the stopping node writes an exit
    /// reason starting <c>restart</c> or <c>update swap</c> with its end time, and its successor's start replaces that record with one that has
    /// no reason. Null when the record says anything else (a plain stop, a signal), has no reason (a successor is up or the node vanished),
    /// is too old, or cannot be read.
    /// The record is looked for beside the socket only. On Windows a node started with defaults keeps both in <c>%LOCALAPPDATA%\pilot2</c>, so
    /// it is found there. Where they part (on Linux by default, the socket under <c>$XDG_RUNTIME_DIR/pilot2</c> and the data under
    /// <c>$XDG_DATA_HOME/pilot2</c>; anywhere a node is run with <c>--data</c> apart from <c>--node-socket</c>) no record is found, so a restart is
    /// not seen and the wait stays at the plain budget.
    /// </summary>
    public static string? RestartOnRecord(string socketPath, DateTimeOffset now)
    {
        try
        {
            var folder = Path.GetDirectoryName(socketPath);
            var path = folder is { Length: > 0 } ? Path.Combine(folder, "node-run.json") : null;
            if (path is null || !File.Exists(path))
            {
                return null;
            }
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("exitReason", out var reasonElement) || reasonElement.ValueKind != JsonValueKind.String
                || reasonElement.GetString() is not { } reason
                || !(reason.StartsWith("restart", StringComparison.OrdinalIgnoreCase) || reason.StartsWith("update swap", StringComparison.OrdinalIgnoreCase)))
            {
                return null;
            }
            if (root.TryGetProperty("endedAt", out var endedElement) && endedElement.ValueKind == JsonValueKind.String
                && endedElement.TryGetDateTimeOffset(out var ended) && now - ended > RestartIsRecent)
            {
                return null;
            }
            return reason;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// Runs <paramref name="attempt"/> until it does not fail with a refused connect or the budget ends, then lets that failure through
    /// as it always was. <paramref name="remote"/> is a node on the LAN: its disk is not ours, so it gets the plain budget.
    /// <paramref name="say"/> is told once, when the wait begins, what it waits for.
    /// </summary>
    public async Task<T> RunAsync<T>(string socketPath, bool remote, Func<CancellationToken, Task<T>> attempt, Func<string, Task> say, CancellationToken cancellationToken)
    {
        var started = _time.GetTimestamp();
        var delay = FirstDelay;
        var told = false;
        while (true)
        {
            try
            {
                return await attempt(cancellationToken);
            }
            catch (Exception ex) when (IsRefused(ex))
            {
                var restart = remote ? null : RestartOnRecord(socketPath, _time.GetUtcNow());
                var allowed = restart is null ? Budget : RestartBudget;
                if (_time.GetElapsedTime(started) + delay > allowed)
                {
                    throw;
                }
                if (!told)
                {
                    told = true;
                    await say(restart is null
                        ? $"pilot: {RemoteWayException.In(ex)?.Message ?? $"no node answers on {socketPath}"}; waiting for it (up to {Seconds(allowed)} s)"
                        : $"pilot: no node answers on {socketPath}; it is restarting ({restart}); waiting for it (up to {Seconds(allowed)} s)");
                }
                await Task.Delay(delay, _time, cancellationToken);
                delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, LongestDelay.Ticks));
            }
        }
    }

    private static string Seconds(TimeSpan span) => Math.Round(span.TotalSeconds).ToString(CultureInfo.InvariantCulture);
}
